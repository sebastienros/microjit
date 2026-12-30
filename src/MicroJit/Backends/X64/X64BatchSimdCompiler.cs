using MicroJit.Ir;

namespace MicroJit.Backends.X64;

/// <summary>
/// Auto-vectorizing x86-64 SIMD batch compiler for eligible straight-line <see cref="IrType.F64"/> and <see cref="IrType.F32"/> functions.
/// <para>
/// Compiles scalar <c>(T * N) -&gt; T</c> (<c>N in 1..4</c>) IR into a packed 256-bit AVX2 (<c>4 x F64</c> / <c>8 x F32</c>)
/// or 128-bit SSE2 (<c>2 x F64</c> / <c>4 x F32</c>) columnar kernel with signature:
/// <c>void (byte* p0, byte* p1, byte* p2, byte* p3, byte* dst, int count)</c>.
/// Remainder elements (<c>count % lanes</c>) are safely staged on the stack and evaluated through the same vector body.
/// </para>
/// </summary>
internal static class X64BatchSimdCompiler
{
    private const X64Xmm VecTmp0 = X64Xmm.Xmm0;
    private const X64Xmm VecTmp1 = X64Xmm.Xmm1;
    private const X64Xmm VecTmp2 = X64Xmm.Xmm2;

    private static readonly X64Xmm[] CacheXmms =
    [
        X64Xmm.Xmm3, X64Xmm.Xmm4, X64Xmm.Xmm5,
        X64Xmm.Xmm6, X64Xmm.Xmm7, X64Xmm.Xmm8, X64Xmm.Xmm9,
        X64Xmm.Xmm10, X64Xmm.Xmm11, X64Xmm.Xmm12, X64Xmm.Xmm13, X64Xmm.Xmm14, X64Xmm.Xmm15,
    ];

    private enum ValKind : byte { None, ConstVec, Xmm, Stack }
    private enum LocalHomeKind : byte { Stack, PinnedXmm }

    private struct LocalHome
    {
        public LocalHomeKind Kind;
        public byte Reg;
        public int StackOff;
    }

    private struct ValState
    {
        public ValKind Kind;
        public byte Reg;
        public sbyte Slot;
        public int StackOff;
        public int RemainingUses;
        public long ConstBits;
        public bool IsBoolMaskConst;
    }

    public static void CompileFunction(
        X64Assembler asm,
        IrFunction fn,
        IrType elementType,
        bool isWindows,
        bool useAvx2)
    {
        bool isF64 = elementType == IrType.F64;
        bool is256 = useAvx2;
        int elemBytes = isF64 ? 8 : 4;
        int vecBytes = is256 ? 32 : 16;
        int lanes = vecBytes / elemBytes; // 4 (AVX2 F64), 8 (AVX2 F32), 2 (SSE2 F64), 4 (SSE2 F32)
        byte laneShift = lanes switch { 8 => 3, 4 => 2, _ => 1 };

        var instrs = fn.Instructions;
        int valCount = fn.ValueTypes.Length;
        var vals = valCount == 0 ? Array.Empty<ValState>() : new ValState[valCount];

        uint argUsedMask = 0;
        ulong localReadBeforeWrite = 0;
        ulong localWritten = 0;

        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.Arg:
                    if ((uint)ins.Src0 < 4)
                        argUsedMask |= 1u << ins.Src0;
                    break;
                case IrOp.LoadLocal:
                    if ((uint)ins.Src0 < 64 && (localWritten & (1UL << ins.Src0)) == 0)
                        localReadBeforeWrite |= 1UL << ins.Src0;
                    break;
                case IrOp.StoreLocal:
                    if ((uint)ins.Src0 < 64)
                        localWritten |= 1UL << ins.Src0;
                    if (ins.Src1 >= 0) vals[ins.Src1].RemainingUses++;
                    break;
                case IrOp.ConstI32:
                case IrOp.ConstF32:
                case IrOp.ConstF64:
                case IrOp.Nop:
                    break;
                case IrOp.Return:
                    if (ins.Src0 >= 0) vals[ins.Src0].RemainingUses++;
                    break;
                default:
                    if (ins.Src0 >= 0) vals[ins.Src0].RemainingUses++;
                    if (ins.Src1 >= 0) vals[ins.Src1].RemainingUses++;
                    if (ins.Src2 >= 0) vals[ins.Src2].RemainingUses++;
                    break;
            }
        }

        // Fixed stack frame header:
        // [0..3]     offTailElems
        // [8..15]    offSavedDst
        // [16..143]  offStageIn (4 * 32 bytes)
        // [144..175] offStageOut (32 bytes)
        const int offTailElems = 0;
        const int offSavedDst = 8;
        const int offStageIn = 16;
        const int offStageOut = 144;
        int nextStackOff = 176;

        // Pin up to 4 locals in the highest cache registers (Xmm12..Xmm15) so Xmm3..Xmm11 remain for SSA values.
        int maxPinnedLocals = Math.Min(4, fn.Locals.Length);
        var localHomes = fn.Locals.Length == 0 ? Array.Empty<LocalHome>() : new LocalHome[fn.Locals.Length];
        uint usedXmmMask = (1u << (int)VecTmp0) | (1u << (int)VecTmp1) | (1u << (int)VecTmp2);

        int activeCacheLen = CacheXmms.Length - maxPinnedLocals;
        for (int loc = 0; loc < fn.Locals.Length; loc++)
        {
            if (loc < maxPinnedLocals)
            {
                var reg = CacheXmms[activeCacheLen + loc];
                localHomes[loc] = new LocalHome { Kind = LocalHomeKind.PinnedXmm, Reg = (byte)reg };
                usedXmmMask |= 1u << (int)reg;
            }
            else
            {
                localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack, StackOff = nextStackOff };
                nextStackOff += vecBytes;
            }
        }

        // Reserve stack spill slots for SSA values only if activeCacheLen could be exceeded.
        for (int v = 0; v < valCount; v++)
        {
            if (vals[v].RemainingUses > 0)
            {
                vals[v].StackOff = nextStackOff;
                nextStackOff += vecBytes;
            }
        }

        for (int s = 0; s < activeCacheLen; s++)
            usedXmmMask |= 1u << (int)CacheXmms[s];

        uint winSaveXmmMask = isWindows ? (usedXmmMask & 0xFFC0u) : 0u; // Xmm6..Xmm15 on Windows x64
        Span<int> winXmmSaveOff = stackalloc int[10];
        if (winSaveXmmMask != 0)
        {
            nextStackOff = (nextStackOff + 15) & ~15;
            for (int r = 6; r <= 15; r++)
            {
                if ((winSaveXmmMask & (1u << r)) != 0)
                {
                    winXmmSaveOff[r - 6] = nextStackOff;
                    nextStackOff += 16;
                }
            }
        }

        // On entry RSP % 16 == 8; adding +8 to a multiple of 16 keeps RSP 16-byte aligned.
        int frameSize = ((nextStackOff + 15) & ~15) + 8;

        Span<X64Reg> regP = isWindows
            ? [X64Reg.Rcx, X64Reg.Rdx, X64Reg.R8, X64Reg.R9]
            : [X64Reg.Rdi, X64Reg.Rsi, X64Reg.Rdx, X64Reg.Rcx];
        X64Reg regDst = isWindows ? X64Reg.R10 : X64Reg.R8;

        int lblEarlyRet = asm.CreateLabel();
        int lblVecLoop = asm.CreateLabel();
        int lblStartTail = asm.CreateLabel();
        int lblFinishTail = asm.CreateLabel();
        int lblEpilogue = asm.CreateLabel();

        // --- Prologue ---
        if (isWindows)
        {
            asm.MovLoad32(X64Reg.Rax, X64Reg.Rsp, 48); // count
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.LE, lblEarlyRet);
        }
        else
        {
            asm.Test32(X64Reg.R9, X64Reg.R9); // count in R9d
            asm.Jcc(X64Cond.LE, lblEarlyRet);
            asm.Mov32(X64Reg.Rax, X64Reg.R9);
        }

        asm.SubRsp(frameSize, isWindows);

        if (winSaveXmmMask != 0)
        {
            for (int r = 6; r <= 15; r++)
            {
                if ((winSaveXmmMask & (1u << r)) != 0)
                    asm.MovupsStore(X64Reg.Rsp, winXmmSaveOff[r - 6], (X64Xmm)r);
            }
        }

        if (isWindows)
            asm.MovLoad64(regDst, X64Reg.Rsp, frameSize + 40); // dst

        // Compute tailElems = count & (lanes - 1) and vecIters = count >> laneShift
        asm.Mov32(X64Reg.R11, X64Reg.Rax);
        asm.AndImm32(X64Reg.R11, lanes - 1);
        asm.MovStore32(X64Reg.Rsp, offTailElems, X64Reg.R11);

        asm.Shr32Imm(X64Reg.Rax, laneShift);
        asm.Xor32(X64Reg.R11, X64Reg.R11); // inTail = 0
        asm.Test32(X64Reg.Rax, X64Reg.Rax);
        asm.Jcc(X64Cond.E, lblStartTail);

        // --- Constant pool tracking ---
        List<(long Bits, int LabelId)>? pendingConst64 = null;
        List<(int Bits, int LabelId)>? pendingConst32 = null;

        int GetConst64Label(long bits)
        {
            if (pendingConst64 is not null)
            {
                for (int k = 0; k < pendingConst64.Count; k++)
                {
                    if (pendingConst64[k].Bits == bits)
                        return pendingConst64[k].LabelId;
                }
            }
            int lbl = asm.CreateLabel();
            pendingConst64 ??= new List<(long, int)>(4);
            pendingConst64.Add((bits, lbl));
            return lbl;
        }

        int GetConst32Label(int bits)
        {
            if (pendingConst32 is not null)
            {
                for (int k = 0; k < pendingConst32.Count; k++)
                {
                    if (pendingConst32[k].Bits == bits)
                        return pendingConst32[k].LabelId;
                }
            }
            int lbl = asm.CreateLabel();
            pendingConst32 ??= new List<(int, int)>(4);
            pendingConst32.Add((bits, lbl));
            return lbl;
        }

        // --- Vector register cache helpers ---
        var xmmOwner = activeCacheLen == 0 ? Array.Empty<int>() : new int[activeCacheLen];
        if (xmmOwner.Length > 0) Array.Fill(xmmOwner, -1);

        void EmitVecMove(X64Xmm dst, X64Xmm src)
        {
            if (dst == src) return;
            if (is256) asm.Vmovaps256(dst, src);
            else asm.Movaps(dst, src);
        }

        void EmitVecLoad(X64Xmm dst, X64Reg baseReg, int disp)
        {
            if (is256)
            {
                if (isF64) asm.VmovupdLoad256(dst, baseReg, disp);
                else asm.VmovupsLoad256(dst, baseReg, disp);
            }
            else
            {
                if (isF64) asm.MovupdLoad(dst, baseReg, disp);
                else asm.MovupsLoad(dst, baseReg, disp);
            }
        }

        void EmitVecStore(X64Reg baseReg, int disp, X64Xmm src)
        {
            if (is256)
            {
                if (isF64) asm.VmovupdStore256(baseReg, disp, src);
                else asm.VmovupsStore256(baseReg, disp, src);
            }
            else
            {
                if (isF64) asm.MovupdStore(baseReg, disp, src);
                else asm.MovupsStore(baseReg, disp, src);
            }
        }

        void EmitVecZero(X64Xmm dst)
        {
            if (is256)
            {
                if (isF64) asm.Vxorpd256(dst, dst, dst);
                else asm.Vxorps256(dst, dst, dst);
            }
            else
            {
                if (isF64) asm.Xorpd(dst, dst);
                else asm.Xorps(dst, dst);
            }
        }

        void EmitVecAllOnes(X64Xmm dst)
        {
            if (is256) asm.Vpcmpeqw256(dst, dst, dst);
            else asm.Pcmpeqw(dst, dst);
        }

        void FreeValueIfDead(int v)
        {
            if (v < 0) return;
            vals[v].RemainingUses--;
            if (vals[v].RemainingUses <= 0 && vals[v].Kind == ValKind.Xmm)
            {
                int slot = vals[v].Slot;
                if (slot >= 0 && xmmOwner[slot] == v)
                    xmmOwner[slot] = -1;
            }
        }

        void MaterializeConstInto(ref ValState st, X64Xmm target)
        {
            if (st.IsBoolMaskConst)
            {
                if (st.ConstBits == 0) EmitVecZero(target);
                else EmitVecAllOnes(target);
                return;
            }

            if (isF64)
            {
                if (st.ConstBits == 0)
                {
                    EmitVecZero(target);
                }
                else if (is256)
                {
                    asm.Vbroadcastsd256RipLabel(target, GetConst64Label(st.ConstBits));
                }
                else
                {
                    asm.MovsdRipLabel(target, GetConst64Label(st.ConstBits));
                    asm.Unpcklpd(target, target);
                }
            }
            else
            {
                int b32 = (int)st.ConstBits;
                if (b32 == 0)
                {
                    EmitVecZero(target);
                }
                else if (is256)
                {
                    asm.Vbroadcastss256RipLabel(target, GetConst32Label(b32));
                }
                else
                {
                    asm.MovssRipLabel(target, GetConst32Label(b32));
                    asm.Pshufd(target, target, 0);
                }
            }
        }

        X64Xmm LoadVecInto(int v, X64Xmm target)
        {
            ref var st = ref vals[v];
            switch (st.Kind)
            {
                case ValKind.ConstVec:
                    MaterializeConstInto(ref st, target);
                    break;
                case ValKind.Xmm:
                    EmitVecMove(target, (X64Xmm)st.Reg);
                    break;
                case ValKind.Stack:
                    EmitVecLoad(target, X64Reg.Rsp, st.StackOff);
                    break;
                default:
                    throw new InvalidOperationException($"X64BatchSimd value v{v} invalid kind {st.Kind}.");
            }
            FreeValueIfDead(v);
            return target;
        }

        X64Xmm GetVecOrLoad(int v, X64Xmm fallback)
        {
            ref var st = ref vals[v];
            if (st.Kind == ValKind.Xmm)
            {
                var reg = (X64Xmm)st.Reg;
                FreeValueIfDead(v);
                return reg;
            }
            return LoadVecInto(v, fallback);
        }

        void DefineVecResult(int dest, X64Xmm src)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;

            for (int s = 0; s < activeCacheLen; s++)
            {
                if (xmmOwner[s] == -1)
                {
                    xmmOwner[s] = dest;
                    EmitVecMove(CacheXmms[s], src);
                    vals[dest].Kind = ValKind.Xmm;
                    vals[dest].Reg = (byte)CacheXmms[s];
                    vals[dest].Slot = (sbyte)s;
                    return;
                }
            }

            EmitVecStore(X64Reg.Rsp, vals[dest].StackOff, src);
            vals[dest].Kind = ValKind.Stack;
        }

        // --- Hot Vector Loop Body ---
        asm.Align(16);
        asm.BindLabel(lblVecLoop);

        // Zero any locals that are read before being written in the straight-line body
        if (localReadBeforeWrite != 0)
        {
            EmitVecZero(VecTmp0);
            for (int loc = 0; loc < localHomes.Length && loc < 64; loc++)
            {
                if ((localReadBeforeWrite & (1UL << loc)) != 0)
                {
                    ref readonly var lh = ref localHomes[loc];
                    if (lh.Kind == LocalHomeKind.PinnedXmm)
                        EmitVecZero((X64Xmm)lh.Reg);
                    else
                        EmitVecStore(X64Reg.Rsp, lh.StackOff, VecTmp0);
                }
            }
        }

        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.Nop:
                    break;

                case IrOp.ConstF64:
                case IrOp.ConstF32:
                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        vals[ins.Dest].Kind = ValKind.ConstVec;
                        vals[ins.Dest].ConstBits = ins.Imm;
                        vals[ins.Dest].IsBoolMaskConst = false;
                    }
                    break;

                case IrOp.ConstI32:
                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        vals[ins.Dest].Kind = ValKind.ConstVec;
                        vals[ins.Dest].ConstBits = (int)ins.Imm != 0 ? -1L : 0L;
                        vals[ins.Dest].IsBoolMaskConst = true;
                    }
                    break;

                case IrOp.Arg:
                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        EmitVecLoad(VecTmp0, regP[ins.Src0], 0);
                        DefineVecResult(ins.Dest, VecTmp0);
                    }
                    break;

                case IrOp.LoadLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedXmm)
                    {
                        DefineVecResult(ins.Dest, (X64Xmm)lh.Reg);
                    }
                    else
                    {
                        EmitVecLoad(VecTmp0, X64Reg.Rsp, lh.StackOff);
                        DefineVecResult(ins.Dest, VecTmp0);
                    }
                    break;
                }

                case IrOp.StoreLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedXmm)
                    {
                        LoadVecInto(ins.Src1, (X64Xmm)lh.Reg);
                    }
                    else
                    {
                        var src = GetVecOrLoad(ins.Src1, VecTmp0);
                        EmitVecStore(X64Reg.Rsp, lh.StackOff, src);
                    }
                    break;
                }

                case IrOp.AddF64:
                case IrOp.AddF32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vaddpd256(VecTmp0, a, b); else asm.Vaddps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Addpd(VecTmp0, b); else asm.Addps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.SubF64:
                case IrOp.SubF32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vsubpd256(VecTmp0, a, b); else asm.Vsubps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Subpd(VecTmp0, b); else asm.Subps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.MulF64:
                case IrOp.MulF32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vmulpd256(VecTmp0, a, b); else asm.Vmulps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Mulpd(VecTmp0, b); else asm.Mulps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.DivF64:
                case IrOp.DivF32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vdivpd256(VecTmp0, a, b); else asm.Vdivps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Divpd(VecTmp0, b); else asm.Divps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.MinF64:
                case IrOp.MinF32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vminpd256(VecTmp0, a, b); else asm.Vminps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Minpd(VecTmp0, b); else asm.Minps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.MaxF64:
                case IrOp.MaxF32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vmaxpd256(VecTmp0, a, b); else asm.Vmaxps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Maxpd(VecTmp0, b); else asm.Maxps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.SqrtF64:
                case IrOp.SqrtF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    if (is256)
                    {
                        if (isF64) asm.Vsqrtpd256(VecTmp0, a); else asm.Vsqrtps256(VecTmp0, a);
                    }
                    else
                    {
                        if (isF64) asm.Sqrtpd(VecTmp0, a); else asm.Sqrtps(VecTmp0, a);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.FloorF64:
                case IrOp.FloorF32:
                case IrOp.CeilF64:
                case IrOp.CeilF32:
                {
                    byte mode = ins.Op is IrOp.FloorF64 or IrOp.FloorF32 ? (byte)1 : (byte)2;
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    if (is256)
                    {
                        if (isF64) asm.Vroundpd256(VecTmp0, a, mode); else asm.Vroundps256(VecTmp0, a, mode);
                    }
                    else
                    {
                        if (isF64) asm.Roundpd(VecTmp0, a, mode); else asm.Roundps(VecTmp0, a, mode);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.AbsF64:
                case IrOp.AbsF32:
                {
                    if (isF64)
                    {
                        int lbl = GetConst64Label(0x7FFF_FFFF_FFFF_FFFFL);
                        if (is256)
                        {
                            var a = GetVecOrLoad(ins.Src0, VecTmp0);
                            asm.Vbroadcastsd256RipLabel(VecTmp1, lbl);
                            asm.Vandpd256(VecTmp0, a, VecTmp1);
                        }
                        else
                        {
                            LoadVecInto(ins.Src0, VecTmp0);
                            asm.MovsdRipLabel(VecTmp1, lbl);
                            asm.Unpcklpd(VecTmp1, VecTmp1);
                            asm.Andpd(VecTmp0, VecTmp1);
                        }
                    }
                    else
                    {
                        int lbl = GetConst32Label(0x7FFF_FFFF);
                        if (is256)
                        {
                            var a = GetVecOrLoad(ins.Src0, VecTmp0);
                            asm.Vbroadcastss256RipLabel(VecTmp1, lbl);
                            asm.Vandps256(VecTmp0, a, VecTmp1);
                        }
                        else
                        {
                            LoadVecInto(ins.Src0, VecTmp0);
                            asm.MovssRipLabel(VecTmp1, lbl);
                            asm.Pshufd(VecTmp1, VecTmp1, 0);
                            asm.Andps(VecTmp0, VecTmp1);
                        }
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.NegF64:
                case IrOp.NegF32:
                {
                    if (isF64)
                    {
                        int lbl = GetConst64Label(unchecked((long)0x8000_0000_0000_0000UL));
                        if (is256)
                        {
                            var a = GetVecOrLoad(ins.Src0, VecTmp0);
                            asm.Vbroadcastsd256RipLabel(VecTmp1, lbl);
                            asm.Vxorpd256(VecTmp0, a, VecTmp1);
                        }
                        else
                        {
                            LoadVecInto(ins.Src0, VecTmp0);
                            asm.MovsdRipLabel(VecTmp1, lbl);
                            asm.Unpcklpd(VecTmp1, VecTmp1);
                            asm.Xorpd(VecTmp0, VecTmp1);
                        }
                    }
                    else
                    {
                        int lbl = GetConst32Label(unchecked((int)0x8000_0000));
                        if (is256)
                        {
                            var a = GetVecOrLoad(ins.Src0, VecTmp0);
                            asm.Vbroadcastss256RipLabel(VecTmp1, lbl);
                            asm.Vxorps256(VecTmp0, a, VecTmp1);
                        }
                        else
                        {
                            LoadVecInto(ins.Src0, VecTmp0);
                            asm.MovssRipLabel(VecTmp1, lbl);
                            asm.Pshufd(VecTmp1, VecTmp1, 0);
                            asm.Xorps(VecTmp0, VecTmp1);
                        }
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.FmaF64:
                case IrOp.FmaF32:
                {
                    LoadVecInto(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    var c = GetVecOrLoad(ins.Src2, VecTmp2);
                    if (is256)
                    {
                        if (isF64) asm.Vfmadd213pd256(VecTmp0, b, c);
                        else asm.Vfmadd213ps256(VecTmp0, b, c);
                    }
                    else
                    {
                        if (isF64) asm.Vfmadd213pd128(VecTmp0, b, c);
                        else asm.Vfmadd213ps128(VecTmp0, b, c);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.EqF64: case IrOp.NeF64: case IrOp.LtF64: case IrOp.LeF64: case IrOp.GtF64: case IrOp.GeF64:
                case IrOp.EqF32: case IrOp.NeF32: case IrOp.LtF32: case IrOp.LeF32: case IrOp.GtF32: case IrOp.GeF32:
                {
                    bool swap = ins.Op is IrOp.GtF64 or IrOp.GeF64 or IrOp.GtF32 or IrOp.GeF32;
                    byte pred = ins.Op switch
                    {
                        IrOp.EqF64 or IrOp.EqF32 => 0x00, // EQ_OQ (ordered: false on NaN)
                        IrOp.NeF64 or IrOp.NeF32 => 0x04, // NEQ_UQ (unordered: true on NaN!)
                        IrOp.LtF64 or IrOp.LtF32 or IrOp.GtF64 or IrOp.GtF32 => 0x01, // LT_OS
                        _ => 0x02, // LE_OS
                    };

                    int lhsId = swap ? ins.Src1 : ins.Src0;
                    int rhsId = swap ? ins.Src0 : ins.Src1;

                    if (is256)
                    {
                        var lhs = GetVecOrLoad(lhsId, VecTmp0);
                        var rhs = GetVecOrLoad(rhsId, VecTmp1);
                        if (isF64) asm.Vcmppd256(VecTmp0, lhs, rhs, pred);
                        else asm.Vcmpps256(VecTmp0, lhs, rhs, pred);
                    }
                    else
                    {
                        LoadVecInto(lhsId, VecTmp0);
                        var rhs = GetVecOrLoad(rhsId, VecTmp1);
                        if (isF64) asm.Cmppd(VecTmp0, rhs, pred);
                        else asm.Cmpps(VecTmp0, rhs, pred);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.AndI32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vandpd256(VecTmp0, a, b); else asm.Vandps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Andpd(VecTmp0, b); else asm.Andps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.OrI32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vorpd256(VecTmp0, a, b); else asm.Vorps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Orpd(VecTmp0, b); else asm.Orps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.XorI32:
                case IrOp.NeI32:
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Vxorpd256(VecTmp0, a, b); else asm.Vxorps256(VecTmp0, a, b);
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        if (isF64) asm.Xorpd(VecTmp0, b); else asm.Xorps(VecTmp0, b);
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.EqI32:
                    // Over {0, ~0} masks, (a == b) is ~(a ^ b)
                    if (is256)
                    {
                        var a = GetVecOrLoad(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        EmitVecAllOnes(VecTmp2);
                        if (isF64) { asm.Vxorpd256(VecTmp0, a, b); asm.Vxorpd256(VecTmp0, VecTmp0, VecTmp2); }
                        else { asm.Vxorps256(VecTmp0, a, b); asm.Vxorps256(VecTmp0, VecTmp0, VecTmp2); }
                    }
                    else
                    {
                        LoadVecInto(ins.Src0, VecTmp0);
                        var b = GetVecOrLoad(ins.Src1, VecTmp1);
                        EmitVecAllOnes(VecTmp2);
                        if (isF64) { asm.Xorpd(VecTmp0, b); asm.Xorpd(VecTmp0, VecTmp2); }
                        else { asm.Xorps(VecTmp0, b); asm.Xorps(VecTmp0, VecTmp2); }
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;

                case IrOp.SelectF64:
                case IrOp.SelectF32:
                case IrOp.SelectI32:
                {
                    if (is256)
                    {
                        var mask = GetVecOrLoad(ins.Src0, VecTmp0);
                        var tVec = GetVecOrLoad(ins.Src1, VecTmp1);
                        var fVec = GetVecOrLoad(ins.Src2, VecTmp2);
                        if (isF64) asm.Vblendvpd256(VecTmp0, fVec, tVec, mask);
                        else asm.Vblendvps256(VecTmp0, fVec, tVec, mask);
                    }
                    else
                    {
                        // Baseline SSE2 blend: (tVec & mask) | ((~mask) & fVec)
                        LoadVecInto(ins.Src0, VecTmp0);
                        LoadVecInto(ins.Src1, VecTmp1);
                        var fVec = GetVecOrLoad(ins.Src2, VecTmp2);
                        if (isF64)
                        {
                            asm.Andpd(VecTmp1, VecTmp0);
                            asm.Andnpd(VecTmp0, fVec);
                            asm.Orpd(VecTmp0, VecTmp1);
                        }
                        else
                        {
                            asm.Andps(VecTmp1, VecTmp0);
                            asm.Andnps(VecTmp0, fVec);
                            asm.Orps(VecTmp0, VecTmp1);
                        }
                    }
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.Return:
                {
                    var res = GetVecOrLoad(ins.Src0, VecTmp0);
                    EmitVecStore(regDst, 0, res);
                    break;
                }

                default:
                    throw new NotSupportedException($"Opcode {ins.Op} is not supported in X64BatchSimdCompiler.");
            }
        }

        // Advance active column pointers and loop counter
        for (int a = 0; a < 4; a++)
        {
            if ((argUsedMask & (1u << a)) != 0)
                asm.AddImm64(regP[a], vecBytes);
        }
        asm.AddImm64(regDst, vecBytes);
        asm.SubImm32(X64Reg.Rax, 1);
        asm.Jcc(X64Cond.NE, lblVecLoop);

        // If we just executed the 1-iteration tail pass, copy out valid tail elements
        asm.Test32(X64Reg.R11, X64Reg.R11);
        asm.Jcc(X64Cond.NE, lblFinishTail);

        // --- Remainder Tail Staging (1 .. lanes-1 elements) ---
        asm.BindLabel(lblStartTail);
        asm.MovLoad32(X64Reg.Rax, X64Reg.Rsp, offTailElems);
        asm.Test32(X64Reg.Rax, X64Reg.Rax);
        asm.Jcc(X64Cond.E, lblEpilogue);

        asm.MovStore64(X64Reg.Rsp, offSavedDst, regDst);
        EmitVecZero(VecTmp0);

        for (int a = 0; a < 4; a++)
        {
            if ((argUsedMask & (1u << a)) == 0)
                continue;

            int stageOff = offStageIn + a * 32;
            EmitVecStore(X64Reg.Rsp, stageOff, VecTmp0);

            asm.Lea(regDst, X64Reg.Rsp, stageOff);
            asm.Mov32(X64Reg.R11, X64Reg.Rax);
            int lblCopyIn = asm.CreateLabel();
            asm.BindLabel(lblCopyIn);
            if (isF64)
            {
                asm.MovsdLoad(VecTmp1, regP[a], 0);
                asm.MovsdStore(regDst, 0, VecTmp1);
            }
            else
            {
                asm.MovssLoad(VecTmp1, regP[a], 0);
                asm.MovssStore(regDst, 0, VecTmp1);
            }
            asm.AddImm64(regP[a], elemBytes);
            asm.AddImm64(regDst, elemBytes);
            asm.SubImm32(X64Reg.R11, 1);
            asm.Jcc(X64Cond.NE, lblCopyIn);

            asm.Lea(regP[a], X64Reg.Rsp, stageOff);
        }

        asm.Lea(regDst, X64Reg.Rsp, offStageOut);
        asm.MovImm32(X64Reg.Rax, 1);
        asm.MovImm32(X64Reg.R11, 1);
        asm.Jmp(lblVecLoop);

        // --- Remainder Tail Copy-Out ---
        asm.BindLabel(lblFinishTail);
        asm.MovLoad32(X64Reg.Rax, X64Reg.Rsp, offTailElems);
        asm.MovLoad64(regDst, X64Reg.Rsp, offSavedDst);
        asm.Lea(X64Reg.Rcx, X64Reg.Rsp, offStageOut);
        int lblCopyOut = asm.CreateLabel();
        asm.BindLabel(lblCopyOut);
        if (isF64)
        {
            asm.MovsdLoad(VecTmp1, X64Reg.Rcx, 0);
            asm.MovsdStore(regDst, 0, VecTmp1);
        }
        else
        {
            asm.MovssLoad(VecTmp1, X64Reg.Rcx, 0);
            asm.MovssStore(regDst, 0, VecTmp1);
        }
        asm.AddImm64(X64Reg.Rcx, elemBytes);
        asm.AddImm64(regDst, elemBytes);
        asm.SubImm32(X64Reg.Rax, 1);
        asm.Jcc(X64Cond.NE, lblCopyOut);

        // --- Epilogue ---
        asm.BindLabel(lblEpilogue);
        if (is256)
            asm.Vzeroupper();

        if (winSaveXmmMask != 0)
        {
            for (int r = 6; r <= 15; r++)
            {
                if ((winSaveXmmMask & (1u << r)) != 0)
                    asm.MovupsLoad((X64Xmm)r, X64Reg.Rsp, winXmmSaveOff[r - 6]);
            }
        }

        asm.AddImm64(X64Reg.Rsp, frameSize);

        asm.BindLabel(lblEarlyRet);
        asm.Ret();

        // --- Constant Pools ---
        if (pendingConst64 is not null)
        {
            asm.Align(8, 0xCC);
            for (int k = 0; k < pendingConst64.Count; k++)
            {
                var (bits, lbl) = pendingConst64[k];
                asm.BindLabel(lbl);
                asm.Emit64(bits);
            }
        }

        if (pendingConst32 is not null)
        {
            asm.Align(4, 0xCC);
            for (int k = 0; k < pendingConst32.Count; k++)
            {
                var (bits, lbl) = pendingConst32[k];
                asm.BindLabel(lbl);
                asm.Emit32(bits);
            }
        }
    }
}
