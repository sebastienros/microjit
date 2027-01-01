using MicroJit.Ir;

namespace MicroJit.Backends.Arm64;

/// <summary>
/// Auto-vectorizing ARM64 (AArch64) NEON 128-bit SIMD batch compiler for eligible straight-line
/// <see cref="IrType.F64"/> (<c>2 x F64</c>) and <see cref="IrType.F32"/> (<c>4 x F32</c>) functions.
/// <para>
/// Emits AAPCS64 native kernels with signature:
/// <c>void (byte* p0, byte* p1, byte* p2, byte* p3, byte* dst, int count)</c> (<c>X0..X4, W5</c>),
/// using exclusively volatile registers (<c>V0..V7, V16..V31</c>) and safe stack-staged remainder handling.
/// </para>
/// </summary>
internal static class Arm64BatchSimdCompiler
{
    private const Arm64Reg Tmp0 = Arm64Reg.X9;
    private const Arm64Reg Tmp1 = Arm64Reg.X10;
    private const Arm64Reg Tmp2 = Arm64Reg.X11;
    private const Arm64Reg TmpAddr = Arm64Reg.X14;

    private const Arm64FpReg VecTmp0 = Arm64FpReg.D0;
    private const Arm64FpReg VecTmp1 = Arm64FpReg.D1;
    private const Arm64FpReg VecTmp2 = Arm64FpReg.D2;

    // 21 volatile 128-bit NEON registers (skips callee-saved D8..D15 completely!)
    private static readonly Arm64FpReg[] CacheVecs =
    [
        Arm64FpReg.D3, Arm64FpReg.D4, Arm64FpReg.D5, Arm64FpReg.D6, Arm64FpReg.D7,
        Arm64FpReg.D16, Arm64FpReg.D17, Arm64FpReg.D18, Arm64FpReg.D19,
        Arm64FpReg.D20, Arm64FpReg.D21, Arm64FpReg.D22, Arm64FpReg.D23,
        Arm64FpReg.D24, Arm64FpReg.D25, Arm64FpReg.D26, Arm64FpReg.D27,
        Arm64FpReg.D28, Arm64FpReg.D29, Arm64FpReg.D30, Arm64FpReg.D31,
    ];

    private enum ValKind : byte { None, ConstVec, Vec, Stack }
    private enum LocalHomeKind : byte { Stack, PinnedVec }

    private struct LocalHome
    {
        public LocalHomeKind Kind;
        public byte Reg;
        public int SpOffset;
    }

    private struct ValState
    {
        public ValKind Kind;
        public byte Reg;
        public sbyte Slot;
        public int SpOffset;
        public int RemainingUses;
        public long ConstBits;
        public bool IsBoolMaskConst;
    }

    public static void CompileFunction(Arm64Assembler asm, IrFunction fn, IrType elementType, bool isWindows = false)
    {
        bool isF64 = elementType == IrType.F64;
        int elemBytes = isF64 ? 8 : 4;
        const int vecBytes = 16;
        int lanes = isF64 ? 2 : 4;
        int laneShift = isF64 ? 1 : 2;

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

        // Fixed stack frame header (16-byte aligned offsets for LdrQ/StrQ):
        // [0..3]    offTailElems
        // [8..15]   offSavedDst
        // [16..79]  offStageIn (4 * 16 bytes)
        // [80..95]  offStageOut (16 bytes)
        const int offTailElems = 0;
        const int offSavedDst = 8;
        const int offStageIn = 16;
        const int offStageOut = 80;
        int nextSpOff = 96;

        int maxPinnedLocals = Math.Min(6, fn.Locals.Length);
        var localHomes = fn.Locals.Length == 0 ? Array.Empty<LocalHome>() : new LocalHome[fn.Locals.Length];
        int activeCacheLen = CacheVecs.Length - maxPinnedLocals;

        for (int loc = 0; loc < fn.Locals.Length; loc++)
        {
            if (loc < maxPinnedLocals)
            {
                var reg = CacheVecs[activeCacheLen + loc];
                localHomes[loc] = new LocalHome { Kind = LocalHomeKind.PinnedVec, Reg = (byte)reg };
            }
            else
            {
                localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack, SpOffset = nextSpOff };
                nextSpOff += vecBytes;
            }
        }

        for (int v = 0; v < valCount; v++)
        {
            if (vals[v].RemainingUses > 0)
            {
                vals[v].SpOffset = nextSpOff;
                nextSpOff += vecBytes;
            }
        }

        int frameSize = (nextSpOff + 15) & ~15;

        int lblEarlyRet = asm.CreateLabel();
        int lblVecLoop = asm.CreateLabel();
        int lblStartTail = asm.CreateLabel();
        int lblFinishTail = asm.CreateLabel();
        int lblEpilogue = asm.CreateLabel();

        // --- Prologue (X0..X3 = p0..p3, X4 = dst, W5 = count) ---
        asm.CmpImm(false, Arm64Reg.X5, 0);
        asm.BCond(Arm64Cond.Le, lblEarlyRet);

        asm.SubSp(frameSize, isWindows, Tmp0);

        asm.MovImm32(Tmp0, lanes - 1);
        asm.And(false, Tmp0, Arm64Reg.X5, Tmp0);
        asm.Str32(Tmp0, Arm64Reg.Sp, offTailElems);

        asm.LsrImm(false, Arm64Reg.X5, Arm64Reg.X5, laneShift); // vecIters
        asm.MovImm32(Arm64Reg.X6, 0); // inTail = 0
        asm.Cbz(false, Arm64Reg.X5, lblStartTail);

        var vecOwner = activeCacheLen == 0 ? Array.Empty<int>() : new int[activeCacheLen];
        if (vecOwner.Length > 0) Array.Fill(vecOwner, -1);

        void LoadStackVec(Arm64FpReg dst, int spOff)
        {
            if (spOff <= 65520) { asm.LdrQ(dst, Arm64Reg.Sp, spOff); return; }
            asm.MovImm64(TmpAddr, spOff);
            asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr);
            asm.LdrQ(dst, TmpAddr, 0);
        }

        void StoreStackVec(Arm64FpReg src, int spOff)
        {
            if (spOff <= 65520) { asm.StrQ(src, Arm64Reg.Sp, spOff); return; }
            asm.MovImm64(TmpAddr, spOff);
            asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr);
            asm.StrQ(src, TmpAddr, 0);
        }

        void FreeValueIfDead(int v)
        {
            if (v < 0) return;
            vals[v].RemainingUses--;
            if (vals[v].RemainingUses <= 0 && vals[v].Kind == ValKind.Vec)
            {
                int slot = vals[v].Slot;
                if (slot >= 0 && vecOwner[slot] == v)
                    vecOwner[slot] = -1;
            }
        }

        void MaterializeConstInto(ref ValState st, Arm64FpReg target)
        {
            if (st.IsBoolMaskConst)
            {
                if (st.ConstBits == 0) asm.NeonEor16B(target, target, target);
                else asm.NeonCmeq16B(target, target, target);
                return;
            }

            if (isF64)
            {
                if (st.ConstBits == 0)
                {
                    asm.NeonEor16B(target, target, target);
                }
                else
                {
                    asm.MovImm64(Tmp0, st.ConstBits);
                    asm.FmovFromGpr(target, Tmp0);
                    asm.NeonDup2DFromScalar(target, target);
                }
            }
            else
            {
                int b32 = (int)st.ConstBits;
                if (b32 == 0)
                {
                    asm.NeonEor16B(target, target, target);
                }
                else
                {
                    asm.MovImm32(Tmp0, b32);
                    asm.FmovF32FromGpr32(target, Tmp0);
                    asm.NeonDup4SFromScalar(target, target);
                }
            }
        }

        Arm64FpReg LoadVecInto(int v, Arm64FpReg target)
        {
            ref var st = ref vals[v];
            switch (st.Kind)
            {
                case ValKind.ConstVec:
                    MaterializeConstInto(ref st, target);
                    break;
                case ValKind.Vec:
                    asm.NeonMov16B(target, (Arm64FpReg)st.Reg);
                    break;
                case ValKind.Stack:
                    LoadStackVec(target, st.SpOffset);
                    break;
                default:
                    throw new InvalidOperationException($"Arm64BatchSimd value v{v} invalid kind {st.Kind}.");
            }
            FreeValueIfDead(v);
            return target;
        }

        Arm64FpReg GetVecOrLoad(int v, Arm64FpReg fallback)
        {
            ref var st = ref vals[v];
            if (st.Kind == ValKind.Vec)
            {
                var reg = (Arm64FpReg)st.Reg;
                FreeValueIfDead(v);
                return reg;
            }
            return LoadVecInto(v, fallback);
        }

        void DefineVecResult(int dest, Arm64FpReg src)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;

            for (int s = 0; s < activeCacheLen; s++)
            {
                if (vecOwner[s] == -1)
                {
                    vecOwner[s] = dest;
                    asm.NeonMov16B(CacheVecs[s], src);
                    vals[dest].Kind = ValKind.Vec;
                    vals[dest].Reg = (byte)CacheVecs[s];
                    vals[dest].Slot = (sbyte)s;
                    return;
                }
            }

            StoreStackVec(src, vals[dest].SpOffset);
            vals[dest].Kind = ValKind.Stack;
        }

        // --- Hot Vector Loop Body ---
        asm.Align(16);
        asm.BindLabel(lblVecLoop);

        if (localReadBeforeWrite != 0)
        {
            asm.NeonEor16B(VecTmp0, VecTmp0, VecTmp0);
            for (int loc = 0; loc < localHomes.Length && loc < 64; loc++)
            {
                if ((localReadBeforeWrite & (1UL << loc)) != 0)
                {
                    ref readonly var lh = ref localHomes[loc];
                    if (lh.Kind == LocalHomeKind.PinnedVec)
                        asm.NeonEor16B((Arm64FpReg)lh.Reg, (Arm64FpReg)lh.Reg, (Arm64FpReg)lh.Reg);
                    else
                        StoreStackVec(VecTmp0, lh.SpOffset);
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
                        asm.LdrQ(VecTmp0, (Arm64Reg)ins.Src0, 0);
                        DefineVecResult(ins.Dest, VecTmp0);
                    }
                    break;

                case IrOp.LoadLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedVec)
                    {
                        DefineVecResult(ins.Dest, (Arm64FpReg)lh.Reg);
                    }
                    else
                    {
                        LoadStackVec(VecTmp0, lh.SpOffset);
                        DefineVecResult(ins.Dest, VecTmp0);
                    }
                    break;
                }

                case IrOp.StoreLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedVec)
                    {
                        LoadVecInto(ins.Src1, (Arm64FpReg)lh.Reg);
                    }
                    else
                    {
                        var src = GetVecOrLoad(ins.Src1, VecTmp0);
                        StoreStackVec(src, lh.SpOffset);
                    }
                    break;
                }

                case IrOp.AddF64:
                case IrOp.AddF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFadd(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.SubF64:
                case IrOp.SubF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFsub(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.MulF64:
                case IrOp.MulF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFmul(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.DivF64:
                case IrOp.DivF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFdiv(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.MinF64:
                case IrOp.MinF32:
                {
                    // Exact (a < b ? a : b) matching x86 minpd/minps and IrInterpreter on NaN and -0.0/+0.0!
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmgt(isF64, VecTmp2, b, a);
                    asm.NeonBsl16B(VecTmp2, a, b);
                    DefineVecResult(ins.Dest, VecTmp2);
                    break;
                }

                case IrOp.MaxF64:
                case IrOp.MaxF32:
                {
                    // Exact (a > b ? a : b) matching x86 maxpd/maxps and IrInterpreter on NaN and -0.0/+0.0!
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmgt(isF64, VecTmp2, a, b);
                    asm.NeonBsl16B(VecTmp2, a, b);
                    DefineVecResult(ins.Dest, VecTmp2);
                    break;
                }

                case IrOp.NegF64:
                case IrOp.NegF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    asm.NeonFneg(isF64, VecTmp0, a);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.AbsF64:
                case IrOp.AbsF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    asm.NeonFabs(isF64, VecTmp0, a);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.SqrtF64:
                case IrOp.SqrtF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    asm.NeonFsqrt(isF64, VecTmp0, a);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.FloorF64:
                case IrOp.FloorF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    asm.NeonFrintm(isF64, VecTmp0, a);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.CeilF64:
                case IrOp.CeilF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    asm.NeonFrintp(isF64, VecTmp0, a);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.FmaF64:
                case IrOp.FmaF32:
                {
                    // NEON FMLA Vd, Vn, Vm computes Vd = Vd + Vn * Vm (Vd is the addend Src2!)
                    var a = GetVecOrLoad(ins.Src0, VecTmp1);
                    var b = GetVecOrLoad(ins.Src1, VecTmp2);
                    LoadVecInto(ins.Src2, VecTmp0);
                    asm.NeonFmla(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.EqF64:
                case IrOp.EqF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmeq(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.NeF64:
                case IrOp.NeF32:
                {
                    // Unordered != (true when either lane is NaN!)
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmeq(isF64, VecTmp0, a, b);
                    asm.NeonNot16B(VecTmp0, VecTmp0);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.LtF64:
                case IrOp.LtF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmgt(isF64, VecTmp0, b, a);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.LeF64:
                case IrOp.LeF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmge(isF64, VecTmp0, b, a);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.GtF64:
                case IrOp.GtF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmgt(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.GeF64:
                case IrOp.GeF32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonFcmge(isF64, VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.AndI32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonAnd16B(VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.OrI32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonOrr16B(VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.XorI32:
                case IrOp.NeI32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonEor16B(VecTmp0, a, b);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.EqI32:
                {
                    var a = GetVecOrLoad(ins.Src0, VecTmp0);
                    var b = GetVecOrLoad(ins.Src1, VecTmp1);
                    asm.NeonEor16B(VecTmp0, a, b);
                    asm.NeonNot16B(VecTmp0, VecTmp0);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.SelectF64:
                case IrOp.SelectF32:
                case IrOp.SelectI32:
                {
                    LoadVecInto(ins.Src0, VecTmp0);
                    var tVec = GetVecOrLoad(ins.Src1, VecTmp1);
                    var fVec = GetVecOrLoad(ins.Src2, VecTmp2);
                    asm.NeonBsl16B(VecTmp0, tVec, fVec);
                    DefineVecResult(ins.Dest, VecTmp0);
                    break;
                }

                case IrOp.Return:
                {
                    var res = GetVecOrLoad(ins.Src0, VecTmp0);
                    asm.StrQ(res, Arm64Reg.X4, 0);
                    break;
                }

                default:
                    throw new NotSupportedException($"Opcode {ins.Op} is not supported in Arm64BatchSimdCompiler.");
            }
        }

        for (int a = 0; a < 4; a++)
        {
            if ((argUsedMask & (1u << a)) != 0)
                asm.AddImm64((Arm64Reg)a, (Arm64Reg)a, vecBytes);
        }
        asm.AddImm64(Arm64Reg.X4, Arm64Reg.X4, vecBytes);
        asm.SubImm32(Arm64Reg.X5, Arm64Reg.X5, 1);
        asm.Cbnz(false, Arm64Reg.X5, lblVecLoop);

        asm.Cbnz(false, Arm64Reg.X6, lblFinishTail);

        // --- Remainder Tail Staging (1 .. lanes-1 elements) ---
        asm.BindLabel(lblStartTail);
        asm.Ldr32(Tmp0, Arm64Reg.Sp, offTailElems);
        asm.Cbz(false, Tmp0, lblEpilogue);

        asm.Str64(Arm64Reg.X4, Arm64Reg.Sp, offSavedDst);
        asm.NeonEor16B(VecTmp0, VecTmp0, VecTmp0);

        for (int a = 0; a < 4; a++)
        {
            if ((argUsedMask & (1u << a)) == 0)
                continue;

            int stageOff = offStageIn + a * vecBytes;
            asm.StrQ(VecTmp0, Arm64Reg.Sp, stageOff);

            asm.AddImm64(Arm64Reg.X4, Arm64Reg.Sp, stageOff);
            asm.Mov32(Tmp1, Tmp0);
            int lblCopyIn = asm.CreateLabel();
            asm.BindLabel(lblCopyIn);
            if (isF64)
            {
                asm.LdrF64(VecTmp1, (Arm64Reg)a, 0);
                asm.StrF64(VecTmp1, Arm64Reg.X4, 0);
            }
            else
            {
                asm.LdrF32(VecTmp1, (Arm64Reg)a, 0);
                asm.StrF32(VecTmp1, Arm64Reg.X4, 0);
            }
            asm.AddImm64((Arm64Reg)a, (Arm64Reg)a, elemBytes);
            asm.AddImm64(Arm64Reg.X4, Arm64Reg.X4, elemBytes);
            asm.SubImm32(Tmp1, Tmp1, 1);
            asm.Cbnz(false, Tmp1, lblCopyIn);

            asm.AddImm64((Arm64Reg)a, Arm64Reg.Sp, stageOff);
        }

        asm.AddImm64(Arm64Reg.X4, Arm64Reg.Sp, offStageOut);
        asm.MovImm32(Arm64Reg.X5, 1);
        asm.MovImm32(Arm64Reg.X6, 1);
        asm.B(lblVecLoop);

        // --- Remainder Tail Copy-Out ---
        asm.BindLabel(lblFinishTail);
        asm.Ldr32(Tmp0, Arm64Reg.Sp, offTailElems);
        asm.Ldr64(Arm64Reg.X4, Arm64Reg.Sp, offSavedDst);
        asm.AddImm64(Tmp2, Arm64Reg.Sp, offStageOut);
        int lblCopyOut = asm.CreateLabel();
        asm.BindLabel(lblCopyOut);
        if (isF64)
        {
            asm.LdrF64(VecTmp1, Tmp2, 0);
            asm.StrF64(VecTmp1, Arm64Reg.X4, 0);
        }
        else
        {
            asm.LdrF32(VecTmp1, Tmp2, 0);
            asm.StrF32(VecTmp1, Arm64Reg.X4, 0);
        }
        asm.AddImm64(Tmp2, Tmp2, elemBytes);
        asm.AddImm64(Arm64Reg.X4, Arm64Reg.X4, elemBytes);
        asm.SubImm32(Tmp0, Tmp0, 1);
        asm.Cbnz(false, Tmp0, lblCopyOut);

        // --- Epilogue ---
        asm.BindLabel(lblEpilogue);
        if (frameSize <= 4095)
        {
            asm.AddImm64(Arm64Reg.Sp, Arm64Reg.Sp, frameSize);
        }
        else
        {
            asm.MovImm64(Tmp0, frameSize);
            asm.AddSp(Arm64Reg.Sp, Arm64Reg.Sp, Tmp0);
        }

        asm.BindLabel(lblEarlyRet);
        asm.Ret();
    }
}
