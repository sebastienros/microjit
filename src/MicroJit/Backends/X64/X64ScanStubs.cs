#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.X86;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Backends.X64;

/// <summary>
/// Emits slab-resident native x86-64 AVX2 (256-bit, 16 UTF-16 chars / 32 UTF-8 bytes per iter)
/// and SSE2 (128-bit fallback) scan stubs once per process.
/// Includes an AVX2 VPSHUFB nibble-LUT ASCII bitmap scanner for FindCharBitmapU16 / SkipCharBitmapU16.
/// Called directly from JIT'd code with ZERO GC transition (~1 ns call overhead).
/// </summary>
internal static class X64ScanStubs
{
    public sealed class StubTable
    {
        public ExecutableCodeBlock CodeBlock { get; }
        public bool UsesAvx2 { get; }
        public nint MatchBytes { get; }
        public nint FindCharU16 { get; }
        public nint FindCharRangeU16 { get; }
        public nint FindCharBitmapU16 { get; }
        public nint SkipCharRangeU16 { get; }
        public nint SkipCharBitmapU16 { get; }
        public nint FindByteU8 { get; }
        public nint CopyDataToBuf { get; }
        public nint WriteBarrierArrayElem { get; }

        public StubTable(
            ExecutableCodeBlock block,
            bool usesAvx2,
            int offMatchBytes,
            int offFindCharU16,
            int offFindCharRangeU16,
            int offFindCharBitmapU16,
            int offSkipCharRangeU16,
            int offSkipCharBitmapU16,
            int offFindByteU8,
            int offCopyDataToBuf,
            int offWriteBarrierArrayElem)
        {
            CodeBlock = block;
            UsesAvx2 = usesAvx2;
            nint b = block.BaseAddress;
            MatchBytes = b + offMatchBytes;
            FindCharU16 = b + offFindCharU16;
            FindCharRangeU16 = b + offFindCharRangeU16;
            FindCharBitmapU16 = b + offFindCharBitmapU16;
            SkipCharRangeU16 = b + offSkipCharRangeU16;
            SkipCharBitmapU16 = b + offSkipCharBitmapU16;
            FindByteU8 = b + offFindByteU8;
            CopyDataToBuf = b + offCopyDataToBuf;
            WriteBarrierArrayElem = b + offWriteBarrierArrayElem;
        }
    }

    public static StubTable Build(bool? forceWindowsAbi = null, bool? forceAvx2 = null)
    {
        bool isWindows = forceWindowsAbi ?? OperatingSystem.IsWindows();
        bool useAvx2 = forceAvx2 ?? X64CpuFeatures.HasAvx2;
        using var asm = new X64Assembler();

        // Embedded 64-byte PC-relative constant block for VEX-128 / AVX2-256 bitmap scan stubs:
        //   +0 : [1, 2, 4, 8, 16, 32, 64, 128, 0..0] (bitMaskLut)
        //   +16: 8 x 0x0080 (unsigned UTF-16 clamp threshold for VPMINUW + VPACKUSWB)
        //   +32: 16 x 0x0F (byte-index mask after VPSRLW #3)
        //   +48: 16 x 0x87 (low-3-bit + bit-7 non-ASCII sentinel mask for VPSHUFB)
        int lblBitMaskLut = asm.CreateLabel();
        asm.Align(16);
        asm.BindLabel(lblBitMaskLut);
        for (int b = 0; b < 8; b++) asm.Emit8((byte)(1 << b));
        for (int b = 0; b < 8; b++) asm.Emit8(0);
        for (int w = 0; w < 8; w++) { asm.Emit8(0x80); asm.Emit8(0x00); }
        for (int b = 0; b < 16; b++) asm.Emit8(0x0F);
        for (int b = 0; b < 16; b++) asm.Emit8(0x87);

        asm.Align(16); int offMatchBytes = asm.Position; EmitMatchBytes(asm, isWindows);
        asm.Align(16); int offFindCharU16 = asm.Position; EmitFindCharU16(asm, isWindows, useAvx2);
        asm.Align(16); int offFindCharRange = asm.Position; EmitCharRangeU16(asm, isWindows, useAvx2, isSkip: false);
        asm.Align(16); int offFindCharBmp = asm.Position; EmitCharBitmapU16(asm, isWindows, useAvx2, isSkip: false, lblBitMaskLut);
        asm.Align(16); int offSkipCharRange = asm.Position; EmitCharRangeU16(asm, isWindows, useAvx2, isSkip: true);
        asm.Align(16); int offSkipCharBmp = asm.Position; EmitCharBitmapU16(asm, isWindows, useAvx2, isSkip: true, lblBitMaskLut);
        asm.Align(16); int offFindByteU8 = asm.Position; EmitFindByteU8(asm, isWindows, useAvx2);
        asm.Align(16); int offCopyDataToBuf = asm.Position; EmitCopyDataToBuf(asm, isWindows, useAvx2);
        asm.Align(16); int offWriteBarrierArrayElem = asm.Position; EmitWriteBarrierArrayElem(asm, isWindows);

        asm.PatchAllLabels();
        var block = ExecutableCodeBlock.AllocateAndSeal(asm.WrittenSpan);
        return new StubTable(block, useAvx2, offMatchBytes, offFindCharU16, offFindCharRange, offFindCharBmp, offSkipCharRange, offSkipCharBmp, offFindByteU8, offCopyDataToBuf, offWriteBarrierArrayElem);
    }

    private static void NormalizeArgs(X64Assembler asm, bool isWindows)
    {
        if (isWindows)
        {
            asm.Mov64(X64Reg.R11, X64Reg.Rcx);
            asm.Mov64(X64Reg.R10, X64Reg.R9);
            asm.Mov64(X64Reg.R9, X64Reg.R8);
            asm.Mov64(X64Reg.R8, X64Reg.Rdx);
        }
        else
        {
            asm.Mov64(X64Reg.R11, X64Reg.Rdi);
            asm.Mov64(X64Reg.R8, X64Reg.Rsi);
            asm.Mov64(X64Reg.R9, X64Reg.Rdx);
            asm.Mov64(X64Reg.R10, X64Reg.Rcx);
        }
    }

    private static void BroadcastU16Sse2(X64Assembler asm, X64Xmm dstXmm, X64Reg srcReg)
    {
        asm.MovdXmmFromGpr32(dstXmm, srcReg);
        asm.Pshuflw(dstXmm, dstXmm, 0x00);
        asm.Pshufd(dstXmm, dstXmm, 0x00);
    }

    private static void BroadcastU16Avx2(X64Assembler asm, X64Xmm dstYmm, X64Reg srcReg)
    {
        asm.VmovdXmmFromGpr32(dstYmm, srcReg);
        asm.Vpbroadcastw256(dstYmm, dstYmm);
    }

    private static void EmitU16SlicePreamble(X64Assembler asm, int lblEmpty, int lblInvalidBuf)
    {
        asm.MovLoad32(X64Reg.Rax, X64Reg.R11, NativeExecContext.OffsetBufferCount);
        asm.Cmp32(X64Reg.R8, X64Reg.Rax);
        asm.Jcc(X64Cond.AE, lblInvalidBuf);

        asm.MovLoad64(X64Reg.Rdx, X64Reg.R11, NativeExecContext.OffsetBuffers);
        asm.Mov32(X64Reg.R8, X64Reg.R8);
        asm.Shl64Imm(X64Reg.R8, 4);
        asm.Add64(X64Reg.Rdx, X64Reg.R8);

        asm.MovLoad32(X64Reg.Rcx, X64Reg.Rdx, NativeBufferDescriptor.OffsetByteLength);
        asm.Shr32Imm(X64Reg.Rcx, 1);

        asm.Test32(X64Reg.R9, X64Reg.R9);
        asm.Jcc(X64Cond.S, lblEmpty);
        asm.Cmp32(X64Reg.R9, X64Reg.Rcx);
        asm.Jcc(X64Cond.GE, lblEmpty);

        asm.MovLoad64(X64Reg.Rdx, X64Reg.Rdx, NativeBufferDescriptor.OffsetPtr);
        asm.Sub32(X64Reg.Rcx, X64Reg.R9);
        asm.Movsxd(X64Reg.Rax, X64Reg.R9);
        asm.Add64(X64Reg.Rax, X64Reg.Rax);
        asm.Add64(X64Reg.Rdx, X64Reg.Rax);
        asm.Mov32(X64Reg.R8, X64Reg.R9);
    }

    // 1. FindCharU16: VEX-128 zero-VZEROUPPER prefix + AVX2 16 chars/iter (or SSE2 8 chars/iter) + scalar tail
    private static void EmitFindCharU16(X64Assembler asm, bool isWindows, bool useAvx2)
    {
        NormalizeArgs(asm, isWindows);
        int lblSimdLoop = asm.CreateLabel();
        int lblSimdFound = asm.CreateLabel();
        int lblScalarLoop = asm.CreateLabel();
        int lblScalarFound = asm.CreateLabel();
        int lblNotFound = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();

        EmitU16SlicePreamble(asm, lblNotFound, lblInvalidBuf);
        asm.AndImm32(X64Reg.R10, 0xFFFF);

        if (useAvx2)
        {
            int lblVex128Loop = asm.CreateLabel();
            int lblVex128Found = asm.CreateLabel();
            int lblAvx2Entry = asm.CreateLabel();

            // Check first 8..23 chars with VEX-128 (L=0 keeps upper YMM clean -> ZERO VZEROUPPER!)
            asm.CmpImm32(X64Reg.Rcx, 8);
            asm.Jcc(X64Cond.L, lblScalarLoop);
            asm.VmovdXmmFromGpr32(X64Xmm.Xmm0, X64Reg.R10);
            asm.Vpbroadcastw128(X64Xmm.Xmm0, X64Xmm.Xmm0);

            asm.BindLabel(lblVex128Loop);
            asm.VmovdquLoad128(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Vpcmpeqw128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Vpmovmskb128(X64Reg.Rax, X64Xmm.Xmm1);
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblVex128Found);
            asm.AddImm64(X64Reg.Rdx, 16);
            asm.AddImm32(X64Reg.R8, 8);
            asm.SubImm32(X64Reg.Rcx, 8);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.GE, lblAvx2Entry);
            asm.CmpImm32(X64Reg.Rcx, 8);
            asm.Jcc(X64Cond.GE, lblVex128Loop);
            asm.Jmp(lblScalarLoop);

            asm.BindLabel(lblVex128Found);
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Shr32Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();

            // Widen Xmm0 -> Ymm0 and run 16-chars/iter AVX2 loop for longer scans
            asm.BindLabel(lblAvx2Entry);
            asm.Vpbroadcastw256(X64Xmm.Xmm0, X64Xmm.Xmm0);

            asm.BindLabel(lblSimdLoop);
            asm.VmovdquLoad256(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Vpcmpeqw256(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Vpmovmskb256(X64Reg.Rax, X64Xmm.Xmm1);
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblSimdFound);
            asm.AddImm64(X64Reg.Rdx, 32);
            asm.AddImm32(X64Reg.R8, 16);
            asm.SubImm32(X64Reg.Rcx, 16);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.GE, lblSimdLoop);
            asm.Vzeroupper();
            asm.Jmp(lblScalarLoop);

            asm.BindLabel(lblSimdFound);
            asm.Vzeroupper();
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Shr32Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
        }
        else
        {
            BroadcastU16Sse2(asm, X64Xmm.Xmm0, X64Reg.R10);
            asm.BindLabel(lblSimdLoop);
            asm.CmpImm32(X64Reg.Rcx, 8);
            asm.Jcc(X64Cond.L, lblScalarLoop);
            asm.MovdquLoad(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Pcmpeqw(X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Pmovmskb(X64Reg.Rax, X64Xmm.Xmm1);
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblSimdFound);
            asm.AddImm64(X64Reg.Rdx, 16);
            asm.AddImm32(X64Reg.R8, 8);
            asm.SubImm32(X64Reg.Rcx, 8);
            asm.Jmp(lblSimdLoop);

            asm.BindLabel(lblSimdFound);
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Shr32Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
        }

        asm.BindLabel(lblScalarLoop);
        asm.Test32(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.LE, lblNotFound);
        asm.MovLoadU16(X64Reg.Rax, X64Reg.Rdx, 0);
        asm.Cmp32(X64Reg.Rax, X64Reg.R10);
        asm.Jcc(X64Cond.E, lblScalarFound);
        asm.AddImm64(X64Reg.Rdx, 2);
        asm.AddImm32(X64Reg.R8, 1);
        asm.SubImm32(X64Reg.Rcx, 1);
        asm.Jmp(lblScalarLoop);

        asm.BindLabel(lblScalarFound);
        asm.Movsxd(X64Reg.Rax, X64Reg.R8);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.InvalidBufferId);
        asm.BindLabel(lblNotFound);
        asm.MovImm64(X64Reg.Rax, -1);
        asm.Ret();
    }

    // 2. FindByteU8: VEX-128 zero-VZEROUPPER prefix + AVX2 32 bytes/iter (or SSE2 16 bytes/iter) + scalar tail
    private static void EmitFindByteU8(X64Assembler asm, bool isWindows, bool useAvx2)
    {
        NormalizeArgs(asm, isWindows);
        int lblSimdLoop = asm.CreateLabel();
        int lblSimdFound = asm.CreateLabel();
        int lblScalarLoop = asm.CreateLabel();
        int lblScalarFound = asm.CreateLabel();
        int lblNotFound = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();

        asm.MovLoad32(X64Reg.Rax, X64Reg.R11, NativeExecContext.OffsetBufferCount);
        asm.Cmp32(X64Reg.R8, X64Reg.Rax);
        asm.Jcc(X64Cond.AE, lblInvalidBuf);

        asm.MovLoad64(X64Reg.Rdx, X64Reg.R11, NativeExecContext.OffsetBuffers);
        asm.Mov32(X64Reg.R8, X64Reg.R8);
        asm.Shl64Imm(X64Reg.R8, 4);
        asm.Add64(X64Reg.Rdx, X64Reg.R8);

        asm.MovLoad32(X64Reg.Rcx, X64Reg.Rdx, NativeBufferDescriptor.OffsetByteLength);
        asm.Test32(X64Reg.R9, X64Reg.R9);
        asm.Jcc(X64Cond.S, lblNotFound);
        asm.Cmp32(X64Reg.R9, X64Reg.Rcx);
        asm.Jcc(X64Cond.GE, lblNotFound);

        asm.MovLoad64(X64Reg.Rdx, X64Reg.Rdx, NativeBufferDescriptor.OffsetPtr);
        asm.Sub32(X64Reg.Rcx, X64Reg.R9);
        asm.Movsxd(X64Reg.Rax, X64Reg.R9);
        asm.Add64(X64Reg.Rdx, X64Reg.Rax);
        asm.Mov32(X64Reg.R8, X64Reg.R9);
        asm.AndImm32(X64Reg.R10, 0xFF);

        if (useAvx2)
        {
            int lblVex128Loop = asm.CreateLabel();
            int lblVex128Found = asm.CreateLabel();
            int lblAvx2Entry = asm.CreateLabel();

            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.L, lblScalarLoop);
            asm.VmovdXmmFromGpr32(X64Xmm.Xmm0, X64Reg.R10);
            asm.Vpbroadcastb128(X64Xmm.Xmm0, X64Xmm.Xmm0);

            asm.BindLabel(lblVex128Loop);
            asm.VmovdquLoad128(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Vpcmpeqb128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Vpmovmskb128(X64Reg.Rax, X64Xmm.Xmm1);
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblVex128Found);
            asm.AddImm64(X64Reg.Rdx, 16);
            asm.AddImm32(X64Reg.R8, 16);
            asm.SubImm32(X64Reg.Rcx, 16);
            asm.CmpImm32(X64Reg.Rcx, 32);
            asm.Jcc(X64Cond.GE, lblAvx2Entry);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.GE, lblVex128Loop);
            asm.Jmp(lblScalarLoop);

            asm.BindLabel(lblVex128Found);
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();

            asm.BindLabel(lblAvx2Entry);
            asm.Vpbroadcastb256(X64Xmm.Xmm0, X64Xmm.Xmm0);

            asm.BindLabel(lblSimdLoop);
            asm.VmovdquLoad256(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Vpcmpeqb256(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Vpmovmskb256(X64Reg.Rax, X64Xmm.Xmm1);
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblSimdFound);
            asm.AddImm64(X64Reg.Rdx, 32);
            asm.AddImm32(X64Reg.R8, 32);
            asm.SubImm32(X64Reg.Rcx, 32);
            asm.CmpImm32(X64Reg.Rcx, 32);
            asm.Jcc(X64Cond.GE, lblSimdLoop);
            asm.Vzeroupper();
            asm.Jmp(lblScalarLoop);

            asm.BindLabel(lblSimdFound);
            asm.Vzeroupper();
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
        }
        else
        {
            asm.MovdXmmFromGpr32(X64Xmm.Xmm0, X64Reg.R10);
            asm.Punpcklbw(X64Xmm.Xmm0, X64Xmm.Xmm0);
            asm.Punpcklwd(X64Xmm.Xmm0, X64Xmm.Xmm0);
            asm.Pshufd(X64Xmm.Xmm0, X64Xmm.Xmm0, 0x00);

            asm.BindLabel(lblSimdLoop);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.L, lblScalarLoop);
            asm.MovdquLoad(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Pcmpeqb(X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Pmovmskb(X64Reg.Rax, X64Xmm.Xmm1);
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblSimdFound);
            asm.AddImm64(X64Reg.Rdx, 16);
            asm.AddImm32(X64Reg.R8, 16);
            asm.SubImm32(X64Reg.Rcx, 16);
            asm.Jmp(lblSimdLoop);

            asm.BindLabel(lblSimdFound);
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
        }

        asm.BindLabel(lblScalarLoop);
        asm.Test32(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.LE, lblNotFound);
        asm.MovLoadU8(X64Reg.Rax, X64Reg.Rdx, 0);
        asm.Cmp32(X64Reg.Rax, X64Reg.R10);
        asm.Jcc(X64Cond.E, lblScalarFound);
        asm.AddImm64(X64Reg.Rdx, 1);
        asm.AddImm32(X64Reg.R8, 1);
        asm.SubImm32(X64Reg.Rcx, 1);
        asm.Jmp(lblScalarLoop);

        asm.BindLabel(lblScalarFound);
        asm.Movsxd(X64Reg.Rax, X64Reg.R8);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.InvalidBufferId);
        asm.BindLabel(lblNotFound);
        asm.MovImm64(X64Reg.Rax, -1);
        asm.Ret();
    }

    // 3 & 4. FindCharRangeU16 / SkipCharRangeU16: VEX-128 zero-VZEROUPPER prefix + AVX2 16 chars/iter (or SSE2 8 chars/iter) + scalar tail
    private static void EmitCharRangeU16(X64Assembler asm, bool isWindows, bool useAvx2, bool isSkip)
    {
        NormalizeArgs(asm, isWindows);
        int lblSimdLoop = asm.CreateLabel();
        int lblSimdFound = asm.CreateLabel();
        int lblScalarLoop = asm.CreateLabel();
        int lblScalarFound = asm.CreateLabel();
        int lblEmpty = asm.CreateLabel();
        int lblDoneEnd = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();

        EmitU16SlicePreamble(asm, lblEmpty, lblInvalidBuf);

        asm.Mov32(X64Reg.R9, X64Reg.R10);
        asm.AndImm32(X64Reg.R9, 0xFFFF);  // lo
        asm.Shr32Imm(X64Reg.R10, 16);
        asm.AndImm32(X64Reg.R10, 0xFFFF); // hi

        asm.Cmp32(X64Reg.R9, X64Reg.R10);
        asm.Jcc(X64Cond.G, isSkip ? lblScalarFound : lblDoneEnd);

        asm.Sub32(X64Reg.R10, X64Reg.R9); // width = hi - lo

        if (useAvx2)
        {
            int lblVex128Loop = asm.CreateLabel();
            int lblVex128Found = asm.CreateLabel();
            int lblAvx2Entry = asm.CreateLabel();

            asm.CmpImm32(X64Reg.Rcx, 8);
            asm.Jcc(X64Cond.L, lblScalarLoop);

            asm.Mov32(X64Reg.Rax, X64Reg.R9);
            asm.AddImm32(X64Reg.Rax, 0x8000);
            asm.VmovdXmmFromGpr32(X64Xmm.Xmm0, X64Reg.Rax);
            asm.Vpbroadcastw128(X64Xmm.Xmm0, X64Xmm.Xmm0);

            asm.Mov32(X64Reg.Rax, X64Reg.R10);
            asm.AddImm32(X64Reg.Rax, 0x8000);
            asm.VmovdXmmFromGpr32(X64Xmm.Xmm2, X64Reg.Rax);
            asm.Vpbroadcastw128(X64Xmm.Xmm2, X64Xmm.Xmm2);

            asm.BindLabel(lblVex128Loop);
            asm.VmovdquLoad128(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Vpsubw128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Vpcmpgtw128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm2);
            asm.Vpmovmskb128(X64Reg.Rax, X64Xmm.Xmm1);
            if (!isSkip)
                asm.XorImm32(X64Reg.Rax, 0xFFFF); // 16-bit invert (8 chars = 16 byte sign bits)
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblVex128Found);
            asm.AddImm64(X64Reg.Rdx, 16);
            asm.AddImm32(X64Reg.R8, 8);
            asm.SubImm32(X64Reg.Rcx, 8);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.GE, lblAvx2Entry);
            asm.CmpImm32(X64Reg.Rcx, 8);
            asm.Jcc(X64Cond.GE, lblVex128Loop);
            asm.Jmp(lblScalarLoop);

            asm.BindLabel(lblVex128Found);
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Shr32Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();

            asm.BindLabel(lblAvx2Entry);
            asm.Vpbroadcastw256(X64Xmm.Xmm0, X64Xmm.Xmm0);
            asm.Vpbroadcastw256(X64Xmm.Xmm2, X64Xmm.Xmm2);

            asm.BindLabel(lblSimdLoop);
            asm.VmovdquLoad256(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Vpsubw256(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Vpcmpgtw256(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm2);
            asm.Vpmovmskb256(X64Reg.Rax, X64Xmm.Xmm1);
            if (!isSkip)
                asm.Not32(X64Reg.Rax); // 32-bit invert (all 16 chars = 32 bits)
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblSimdFound);
            asm.AddImm64(X64Reg.Rdx, 32);
            asm.AddImm32(X64Reg.R8, 16);
            asm.SubImm32(X64Reg.Rcx, 16);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.GE, lblSimdLoop);
            asm.Vzeroupper();
            asm.Jmp(lblScalarLoop);

            asm.BindLabel(lblSimdFound);
            asm.Vzeroupper();
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Shr32Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
        }
        else
        {
            asm.Mov32(X64Reg.Rax, X64Reg.R9);
            asm.AddImm32(X64Reg.Rax, 0x8000);
            BroadcastU16Sse2(asm, X64Xmm.Xmm0, X64Reg.Rax);

            asm.Mov32(X64Reg.Rax, X64Reg.R10);
            asm.AddImm32(X64Reg.Rax, 0x8000);
            BroadcastU16Sse2(asm, X64Xmm.Xmm2, X64Reg.Rax);

            asm.BindLabel(lblSimdLoop);
            asm.CmpImm32(X64Reg.Rcx, 8);
            asm.Jcc(X64Cond.L, lblScalarLoop);
            asm.MovdquLoad(X64Xmm.Xmm1, X64Reg.Rdx, 0);
            asm.Psubw(X64Xmm.Xmm1, X64Xmm.Xmm0);
            asm.Pcmpgtw(X64Xmm.Xmm1, X64Xmm.Xmm2);
            asm.Pmovmskb(X64Reg.Rax, X64Xmm.Xmm1);
            if (!isSkip)
                asm.XorImm32(X64Reg.Rax, 0xFFFF);
            asm.Test32(X64Reg.Rax, X64Reg.Rax);
            asm.Jcc(X64Cond.NE, lblSimdFound);
            asm.AddImm64(X64Reg.Rdx, 16);
            asm.AddImm32(X64Reg.R8, 8);
            asm.SubImm32(X64Reg.Rcx, 8);
            asm.Jmp(lblSimdLoop);

            asm.BindLabel(lblSimdFound);
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Shr32Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
        }

        asm.BindLabel(lblScalarLoop);
        asm.Test32(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.LE, lblDoneEnd);
        asm.MovLoadU16(X64Reg.Rax, X64Reg.Rdx, 0);
        asm.Sub32(X64Reg.Rax, X64Reg.R9);
        asm.AndImm32(X64Reg.Rax, 0xFFFF);
        asm.Cmp32(X64Reg.Rax, X64Reg.R10);
        asm.Jcc(isSkip ? X64Cond.A : X64Cond.BE, lblScalarFound);
        asm.AddImm64(X64Reg.Rdx, 2);
        asm.AddImm32(X64Reg.R8, 1);
        asm.SubImm32(X64Reg.Rcx, 1);
        asm.Jmp(lblScalarLoop);

        asm.BindLabel(lblScalarFound);
        asm.Movsxd(X64Reg.Rax, X64Reg.R8);
        asm.Ret();

        asm.BindLabel(lblDoneEnd);
        if (isSkip) asm.Movsxd(X64Reg.Rax, X64Reg.R8);
        else asm.MovImm64(X64Reg.Rax, -1);
        asm.Ret();

        asm.BindLabel(lblEmpty);
        if (isSkip)
        {
            int lblNonNeg = asm.CreateLabel();
            asm.Test32(X64Reg.R9, X64Reg.R9);
            asm.Jcc(X64Cond.NS, lblNonNeg);
            asm.Xor32(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
            asm.BindLabel(lblNonNeg);
            asm.Movsxd(X64Reg.Rax, X64Reg.R9);
            asm.Ret();
        }
        else
        {
            asm.MovImm64(X64Reg.Rax, -1);
            asm.Ret();
        }

        asm.BindLabel(lblInvalidBuf);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.InvalidBufferId);
        asm.MovImm64(X64Reg.Rax, isSkip ? 0 : -1);
        asm.Ret();
    }

    // 5 & 6. FindCharBitmapU16 / SkipCharBitmapU16:
    // - <16 chars (or SSE2 fallback): 1-cycle register BT + CMOVAE scalar loop (zero VZEROUPPER).
    // - Short runs / slices 16..63 chars (and first 32 chars of long slices): VEX-128 16-char VPMINUW+VPACKUSWB+VPSHUFB
    //   using only volatile Xmm0..Xmm5 (zero Win64 spills, zero VZEROUPPER, overlapping 16-char tail).
    // - Long slices (>= 32 chars remaining): 2x unrolled 64 UTF-16 chars/iter AVX2 VPMINUW+VPACKUSWB+VPSHUFB+VPTEST
    //   (zero cross-lane permute in hot loop; VPERMQ 0xD8 only on cold match) + 32-char & overlapping 32-char tail.
    private static void EmitCharBitmapU16(X64Assembler asm, bool isWindows, bool useAvx2, bool isSkip, int lblBitMaskLut)
    {
        NormalizeArgs(asm, isWindows);
        int lblScalarLoad = asm.CreateLabel();
        int lblLoop = asm.CreateLabel();
        int lblFound = asm.CreateLabel();
        int lblDoneEnd = asm.CreateLabel();
        int lblEmpty = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();
        int lblDataOob = asm.CreateLabel();

        EmitU16SlicePreamble(asm, lblEmpty, lblInvalidBuf);

        asm.MovLoad32(X64Reg.Rax, X64Reg.R11, NativeExecContext.OffsetDataCount);
        asm.Cmp32(X64Reg.R10, X64Reg.Rax);
        asm.Jcc(X64Cond.AE, lblDataOob);

        asm.MovLoad64(X64Reg.R9, X64Reg.R11, NativeExecContext.OffsetData);
        asm.Mov32(X64Reg.R10, X64Reg.R10);
        asm.Shl64Imm(X64Reg.R10, 4);
        asm.Add64(X64Reg.R9, X64Reg.R10);
        asm.MovLoad32(X64Reg.Rax, X64Reg.R9, NativeDataDescriptor.OffsetByteLength);
        asm.CmpImm32(X64Reg.Rax, 16);
        asm.Jcc(X64Cond.L, lblDataOob);
        asm.MovLoad64(X64Reg.R9, X64Reg.R9, NativeDataDescriptor.OffsetPtr); // R9 = 16-byte ASCII bitmap ptr

        if (useAvx2)
        {
            static void EmitVex128ChunkCheck(X64Assembler a, bool skip, int lblHit)
            {
                // Inputs: Xmm0 = bmp, Xmm2 = bitMaskLut, Xmm3 = 0x0080 (clobbered), Xmm4 = 0x0F, Xmm5 = 0x87.
                // Clobbers: Xmm1, Xmm3, Rax. Keeps upper 128 bits of YMM clean (ZERO VZEROUPPER!).
                a.Vpminuw128Mem(X64Xmm.Xmm1, X64Xmm.Xmm3, X64Reg.Rdx, 0);        // chars 0..7, unsigned clamp <= 0x0080
                a.Vpminuw128Mem(X64Xmm.Xmm3, X64Xmm.Xmm3, X64Reg.Rdx, 16);       // chars 8..15, unsigned clamp <= 0x0080
                a.Vpackuswb128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm3);           // 16 bytes in linear order (non-ASCII => 0x80)
                a.Vpsrlw128Imm(X64Xmm.Xmm3, X64Xmm.Xmm1, 3);                     // c >> 3
                a.Vpand128(X64Xmm.Xmm3, X64Xmm.Xmm3, X64Xmm.Xmm4);               // mask to 0..15 (clears cross-byte shift bleed)
                a.Vpshufb128(X64Xmm.Xmm3, X64Xmm.Xmm0, X64Xmm.Xmm3);             // bmp[c >> 3]
                a.Vpand128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm5);               // (c & 7) | (non-ASCII ? 0x80 : 0)
                a.Vpshufb128(X64Xmm.Xmm1, X64Xmm.Xmm2, X64Xmm.Xmm1);             // 1 << (c & 7) for ASCII; 0x00 for 0x80
                a.Vpand128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm3);               // non-zero iff ASCII and in bitmap
                a.Vpxor128(X64Xmm.Xmm3, X64Xmm.Xmm3, X64Xmm.Xmm3);               // 0
                a.Vpcmpeqb128(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm3);            // 0xFF iff NOT in bitmap, 0x00 iff in bitmap
                a.Vpmovmskb128(X64Reg.Rax, X64Xmm.Xmm1);                         // 16-bit mask (upper 16 bits zero)
                if (skip)
                {
                    a.Test32(X64Reg.Rax, X64Reg.Rax);
                    a.Jcc(X64Cond.NE, lblHit);
                }
                else
                {
                    a.XorImm32(X64Reg.Rax, 0xFFFF);                              // 1 bits = MATCH, sets ZF iff no match
                    a.Jcc(X64Cond.NE, lblHit);
                }
            }

            static void EmitAvx256Chunk(X64Assembler a, X64Xmm dst, int dispBytes, bool skip)
            {
                // Inputs: Ymm0 = bmp, Ymm2 = bitMaskLut, Ymm3 = 0x0080, Ymm4 = 0x0F, Ymm5 = 0x87, Ymm8 = 0 (if skip).
                // Outputs: dst = 32-byte result vector in VPACKUSWB qword order [0..7, 16..23, 8..15, 24..31].
                //   For Find: non-zero byte iff ASCII and in bitmap.
                //   For Skip: 0xFF byte iff NOT in bitmap / non-ASCII, else 0x00.
                // Clobbers: Ymm6.
                a.Vpminuw256Mem(dst, X64Xmm.Xmm3, X64Reg.Rdx, dispBytes);        // 16 UTF-16 chars, unsigned clamp <= 0x0080
                a.Vpminuw256Mem(X64Xmm.Xmm6, X64Xmm.Xmm3, X64Reg.Rdx, dispBytes + 32);
                a.Vpackuswb256(dst, dst, X64Xmm.Xmm6);                           // 32 bytes (qwords: 0..7, 16..23 | 8..15, 24..31)
                a.Vpsrlw256Imm(X64Xmm.Xmm6, dst, 3);
                a.Vpand256(X64Xmm.Xmm6, X64Xmm.Xmm6, X64Xmm.Xmm4);               // (c >> 3) & 0x0F
                a.Vpshufb256(X64Xmm.Xmm6, X64Xmm.Xmm0, X64Xmm.Xmm6);             // bmp[c >> 3]
                a.Vpand256(dst, dst, X64Xmm.Xmm5);                               // (c & 7) | (non-ASCII ? 0x80 : 0)
                a.Vpshufb256(dst, X64Xmm.Xmm2, dst);                             // 1 << (c & 7) for ASCII; 0x00 for non-ASCII
                a.Vpand256(dst, dst, X64Xmm.Xmm6);                               // non-zero iff ASCII and in bitmap
                if (skip)
                    a.Vpcmpeqb256(dst, dst, X64Xmm.Xmm8);                        // 0xFF iff STOP, 0x00 iff continue
            }

            static void EmitWin64AvxEpilogue(X64Assembler a, bool win, bool skip)
            {
                if (!win) return;
                a.VmovdquLoad128(X64Xmm.Xmm6, X64Reg.Rsp, 0);
                a.VmovdquLoad128(X64Xmm.Xmm7, X64Reg.Rsp, 16);
                if (skip)
                    a.VmovdquLoad128(X64Xmm.Xmm8, X64Reg.Rsp, 32);
                a.AddImm64(X64Reg.Rsp, skip ? 56 : 40);
            }

            int lblVex128Second = asm.CreateLabel();
            int lblVex128Overlap = asm.CreateLabel();
            int lblVex128Found = asm.CreateLabel();
            int lblAvx64Loop = asm.CreateLabel();
            int lblAvx64Found = asm.CreateLabel();
            int lblAvx32Check = asm.CreateLabel();
            int lblAvx32Found = asm.CreateLabel();
            int lblAvxOverlapCheck = asm.CreateLabel();
            int lblAvxExtractMask = asm.CreateLabel();
            int lblAvxDoneEnd = asm.CreateLabel();

            // Slices < 16 chars go straight to scalar register-BT without touching SIMD!
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.L, lblScalarLoad);

            // VEX-128 prefix (chars 0..15 and 16..31): ZERO VZEROUPPER, ZERO Win64 callee-saved XMM spills!
            asm.LeaRipLabel(X64Reg.R10, lblBitMaskLut);
            asm.VmovdquLoad128(X64Xmm.Xmm0, X64Reg.R9, 0);
            asm.VmovdquLoad128(X64Xmm.Xmm2, X64Reg.R10, 0);
            asm.VmovdquLoad128(X64Xmm.Xmm3, X64Reg.R10, 16);
            asm.VmovdquLoad128(X64Xmm.Xmm4, X64Reg.R10, 32);
            asm.VmovdquLoad128(X64Xmm.Xmm5, X64Reg.R10, 48);

            // Pass 1: chars 0..15
            EmitVex128ChunkCheck(asm, isSkip, lblVex128Found);
            asm.AddImm64(X64Reg.Rdx, 32);
            asm.AddImm32(X64Reg.R8, 16);
            asm.SubImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.E, lblDoneEnd);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.L, lblVex128Overlap);

            // Pass 2: chars 16..31 (and 32..47 when total slice is 48..63 chars) — still zero VZEROUPPER!
            asm.BindLabel(lblVex128Second);
            asm.VmovdquLoad128(X64Xmm.Xmm3, X64Reg.R10, 16);
            EmitVex128ChunkCheck(asm, isSkip, lblVex128Found);
            asm.AddImm64(X64Reg.Rdx, 32);
            asm.AddImm32(X64Reg.R8, 16);
            asm.SubImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.E, lblDoneEnd);
            asm.CmpImm32(X64Reg.Rcx, 16);
            asm.Jcc(X64Cond.L, lblVex128Overlap);
            asm.CmpImm32(X64Reg.Rcx, 32);
            asm.Jcc(X64Cond.L, lblVex128Second);

            // Escalate to 256-bit AVX2 (rcx >= 32): 64 UTF-16 chars/iter unrolled + 32-char + overlapping 32-char tail
            if (isWindows)
            {
                asm.SubImm64(X64Reg.Rsp, isSkip ? 56 : 40);
                asm.VmovdquStore128(X64Reg.Rsp, 0, X64Xmm.Xmm6);
                asm.VmovdquStore128(X64Reg.Rsp, 16, X64Xmm.Xmm7);
                if (isSkip)
                    asm.VmovdquStore128(X64Reg.Rsp, 32, X64Xmm.Xmm8);
            }

            asm.Vbroadcasti128(X64Xmm.Xmm0, X64Reg.R9, 0);
            asm.Vbroadcasti128(X64Xmm.Xmm2, X64Reg.R10, 0);
            asm.Vbroadcasti128(X64Xmm.Xmm3, X64Reg.R10, 16);
            asm.Vbroadcasti128(X64Xmm.Xmm4, X64Reg.R10, 32);
            asm.Vbroadcasti128(X64Xmm.Xmm5, X64Reg.R10, 48);
            if (isSkip)
                asm.Vpxor256(X64Xmm.Xmm8, X64Xmm.Xmm8, X64Xmm.Xmm8);

            asm.CmpImm32(X64Reg.Rcx, 64);
            asm.Jcc(X64Cond.L, lblAvx32Check);

            // Track base pointer in R11 and last-valid 64-char pointer in R9 so the hot loop
            // executes only `add rdx, 128; cmp rdx, r9; jbe` (2 micro-ops instead of 5).
            asm.Mov64(X64Reg.R11, X64Reg.Rdx);
            asm.Mov32(X64Reg.Rax, X64Reg.Rcx);
            asm.SubImm32(X64Reg.Rax, 64);
            asm.Shl64Imm(X64Reg.Rax, 1);
            asm.Mov64(X64Reg.R9, X64Reg.Rdx);
            asm.Add64(X64Reg.R9, X64Reg.Rax);

            asm.Align(16);
            asm.BindLabel(lblAvx64Loop);
            EmitAvx256Chunk(asm, X64Xmm.Xmm1, 0, isSkip);
            EmitAvx256Chunk(asm, X64Xmm.Xmm7, 64, isSkip);
            asm.Vpor256(X64Xmm.Xmm6, X64Xmm.Xmm1, X64Xmm.Xmm7);
            asm.Vptest256(X64Xmm.Xmm6, X64Xmm.Xmm6);
            asm.Jcc(X64Cond.NE, lblAvx64Found);
            asm.AddImm64(X64Reg.Rdx, 128);
            asm.Cmp64(X64Reg.Rdx, X64Reg.R9);
            asm.Jcc(X64Cond.BE, lblAvx64Loop);

            // Recover exact char index (R8) and remaining count (Rcx) once on exit from 64-char loop
            asm.Mov64(X64Reg.Rax, X64Reg.Rdx);
            asm.Sub64(X64Reg.Rax, X64Reg.R11);
            asm.Shr64Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.R8, X64Reg.Rax);
            asm.Sub32(X64Reg.Rcx, X64Reg.Rax);

            // Remaining 32..63 chars -> single 32-char AVX2 check
            asm.BindLabel(lblAvx32Check);
            asm.CmpImm32(X64Reg.Rcx, 32);
            asm.Jcc(X64Cond.L, lblAvxOverlapCheck);
            EmitAvx256Chunk(asm, X64Xmm.Xmm1, 0, isSkip);
            asm.Vptest256(X64Xmm.Xmm1, X64Xmm.Xmm1);
            asm.Jcc(X64Cond.NE, lblAvx32Found);
            asm.AddImm64(X64Reg.Rdx, 64);
            asm.AddImm32(X64Reg.R8, 32);
            asm.SubImm32(X64Reg.Rcx, 32);

            // Remaining 1..31 chars -> single overlapping 32-char AVX2 tail (in-bounds since total slice >= 64 chars)
            asm.BindLabel(lblAvxOverlapCheck);
            asm.Test32(X64Reg.Rcx, X64Reg.Rcx);
            asm.Jcc(X64Cond.LE, lblAvxDoneEnd);
            asm.Mov32(X64Reg.Rax, X64Reg.Rcx);
            asm.SubImm32(X64Reg.Rax, 32);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Add32(X64Reg.R8, X64Reg.Rax);
            asm.Add64(X64Reg.Rdx, X64Reg.Rax);
            asm.Add64(X64Reg.Rdx, X64Reg.Rax);
            EmitAvx256Chunk(asm, X64Xmm.Xmm1, 0, isSkip);
            asm.Vptest256(X64Xmm.Xmm1, X64Xmm.Xmm1);
            asm.Jcc(X64Cond.NE, lblAvx32Found);
            asm.AddImm32(X64Reg.R8, 32);

            asm.BindLabel(lblAvxDoneEnd);
            EmitWin64AvxEpilogue(asm, isWindows, isSkip);
            asm.Vzeroupper();
            if (isSkip) asm.Movsxd(X64Reg.Rax, X64Reg.R8);
            else asm.MovImm64(X64Reg.Rax, -1);
            asm.Ret();

            asm.BindLabel(lblAvx64Found);
            asm.Mov64(X64Reg.Rax, X64Reg.Rdx);
            asm.Sub64(X64Reg.Rax, X64Reg.R11);
            asm.Shr64Imm(X64Reg.Rax, 1);
            asm.Add32(X64Reg.R8, X64Reg.Rax);
            asm.Vptest256(X64Xmm.Xmm1, X64Xmm.Xmm1);
            asm.Jcc(X64Cond.NE, lblAvx32Found);
            asm.AddImm32(X64Reg.R8, 32);
            asm.Vpermq256(X64Xmm.Xmm1, X64Xmm.Xmm7, 0xD8);
            asm.Jmp(lblAvxExtractMask);

            asm.BindLabel(lblAvx32Found);
            asm.Vpermq256(X64Xmm.Xmm1, X64Xmm.Xmm1, 0xD8);

            asm.BindLabel(lblAvxExtractMask);
            if (isSkip)
            {
                asm.Vpmovmskb256(X64Reg.Rax, X64Xmm.Xmm1);
            }
            else
            {
                asm.Vpxor256(X64Xmm.Xmm6, X64Xmm.Xmm6, X64Xmm.Xmm6);
                asm.Vpcmpeqb256(X64Xmm.Xmm1, X64Xmm.Xmm1, X64Xmm.Xmm6);
                asm.Vpmovmskb256(X64Reg.Rax, X64Xmm.Xmm1);
                asm.Not32(X64Reg.Rax);
            }
            EmitWin64AvxEpilogue(asm, isWindows, isSkip);
            asm.Vzeroupper();
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();

            // Overlapping 16-char VEX-128 tail for slices with 1..15 remaining chars (ZERO VZEROUPPER!)
            asm.BindLabel(lblVex128Overlap);
            asm.Mov32(X64Reg.Rax, X64Reg.Rcx);
            asm.SubImm32(X64Reg.Rax, 16);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Add32(X64Reg.R8, X64Reg.Rax);
            asm.Add64(X64Reg.Rdx, X64Reg.Rax);
            asm.Add64(X64Reg.Rdx, X64Reg.Rax);
            asm.VmovdquLoad128(X64Xmm.Xmm3, X64Reg.R10, 16);
            EmitVex128ChunkCheck(asm, isSkip, lblVex128Found);
            asm.AddImm32(X64Reg.R8, 16);
            asm.Jmp(lblDoneEnd);

            asm.BindLabel(lblVex128Found);
            asm.Bsf32(X64Reg.Rax, X64Reg.Rax);
            asm.Add32(X64Reg.Rax, X64Reg.R8);
            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
        }

        // Scalar register-BT fast-path (< 16 chars or non-AVX2 hosts):
        // Load entire 128-bit ASCII bitmap into volatile GPR pair (R10 = bits 0..63, R11 = bits 64..127)
        // to use 1-cycle register BT instead of microcoded ~12-cycle BT [mem], reg!
        asm.BindLabel(lblScalarLoad);
        asm.MovLoad64(X64Reg.R10, X64Reg.R9, 0);
        asm.MovLoad64(X64Reg.R11, X64Reg.R9, 8);

        asm.BindLabel(lblLoop);
        asm.Test32(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.LE, lblDoneEnd);
        asm.MovLoadU16(X64Reg.Rax, X64Reg.Rdx, 0);
        asm.CmpImm32(X64Reg.Rax, 128);
        if (isSkip)
        {
            asm.Jcc(X64Cond.AE, lblFound);
            asm.Mov64(X64Reg.R9, X64Reg.R10);
            asm.CmpImm32(X64Reg.Rax, 64);
            asm.Cmovcc64(X64Cond.AE, X64Reg.R9, X64Reg.R11);
            asm.Bt64(X64Reg.R9, X64Reg.Rax);
            asm.Jcc(X64Cond.AE, lblFound);
        }
        else
        {
            int lblNext = asm.CreateLabel();
            asm.Jcc(X64Cond.AE, lblNext);
            asm.Mov64(X64Reg.R9, X64Reg.R10);
            asm.CmpImm32(X64Reg.Rax, 64);
            asm.Cmovcc64(X64Cond.AE, X64Reg.R9, X64Reg.R11);
            asm.Bt64(X64Reg.R9, X64Reg.Rax);
            asm.Jcc(X64Cond.B, lblFound);
            asm.BindLabel(lblNext);
        }
        asm.AddImm64(X64Reg.Rdx, 2);
        asm.AddImm32(X64Reg.R8, 1);
        asm.SubImm32(X64Reg.Rcx, 1);
        asm.Jmp(lblLoop);

        asm.BindLabel(lblFound);
        asm.Movsxd(X64Reg.Rax, X64Reg.R8);
        asm.Ret();

        asm.BindLabel(lblDoneEnd);
        if (isSkip) asm.Movsxd(X64Reg.Rax, X64Reg.R8);
        else asm.MovImm64(X64Reg.Rax, -1);
        asm.Ret();

        asm.BindLabel(lblEmpty);
        if (isSkip)
        {
            int lblNonNeg = asm.CreateLabel();
            asm.Test32(X64Reg.R9, X64Reg.R9);
            asm.Jcc(X64Cond.NS, lblNonNeg);
            asm.Xor32(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
            asm.BindLabel(lblNonNeg);
            asm.Movsxd(X64Reg.Rax, X64Reg.R9);
            asm.Ret();
        }
        else
        {
            asm.MovImm64(X64Reg.Rax, -1);
            asm.Ret();
        }

        asm.BindLabel(lblInvalidBuf);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.InvalidBufferId);
        asm.MovImm64(X64Reg.Rax, isSkip ? 0 : -1);
        asm.Ret();

        asm.BindLabel(lblDataOob);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.DataOutOfBounds);
        asm.MovImm64(X64Reg.Rax, isSkip ? 0 : -1);
        asm.Ret();
    }

    // 7. MatchBytes(ctx, packedBufDataIds, packedOffsets, byteLen) — Native 8-byte SWAR compare loop
    private static void EmitMatchBytes(X64Assembler asm, bool isWindows)
    {
        NormalizeArgs(asm, isWindows);
        int lblLoop8 = asm.CreateLabel();
        int lblLoop1 = asm.CreateLabel();
        int lblMatch = asm.CreateLabel();
        int lblMismatch = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();
        int lblDataOob = asm.CreateLabel();

        asm.Mov32(X64Reg.Rax, X64Reg.R8);
        asm.MovLoad32(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetBufferCount);
        asm.Cmp32(X64Reg.Rax, X64Reg.Rcx);
        asm.Jcc(X64Cond.AE, lblInvalidBuf);

        asm.Mov64(X64Reg.Rdx, X64Reg.R8);
        asm.Shr64Imm(X64Reg.Rdx, 32);
        asm.MovLoad32(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetDataCount);
        asm.Cmp32(X64Reg.Rdx, X64Reg.Rcx);
        asm.Jcc(X64Cond.AE, lblDataOob);

        asm.MovLoad64(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetBuffers);
        asm.Mov32(X64Reg.Rax, X64Reg.Rax);
        asm.Shl64Imm(X64Reg.Rax, 4);
        asm.Add64(X64Reg.Rcx, X64Reg.Rax);
        asm.Mov64(X64Reg.R8, X64Reg.Rcx);

        asm.MovLoad64(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetData);
        asm.Mov32(X64Reg.Rdx, X64Reg.Rdx);
        asm.Shl64Imm(X64Reg.Rdx, 4);
        asm.Add64(X64Reg.Rdx, X64Reg.Rcx);

        asm.Test32(X64Reg.R10, X64Reg.R10);
        asm.Jcc(X64Cond.S, lblMismatch);

        asm.Movsxd(X64Reg.Rax, X64Reg.R9);
        asm.Test64(X64Reg.Rax, X64Reg.Rax);
        asm.Jcc(X64Cond.S, lblMismatch);

        asm.Shr64Imm(X64Reg.R9, 32);
        asm.Movsxd(X64Reg.R9, X64Reg.R9);
        asm.Test64(X64Reg.R9, X64Reg.R9);
        asm.Jcc(X64Cond.S, lblMismatch);

        asm.Movsxd(X64Reg.R10, X64Reg.R10);
        asm.MovqXmmFromGpr(X64Xmm.Xmm0, X64Reg.Rax);
        asm.Mov64(X64Reg.Rcx, X64Reg.Rax);
        asm.Add64(X64Reg.Rcx, X64Reg.R10);
        asm.MovLoadS32To64(X64Reg.Rax, X64Reg.R8, NativeBufferDescriptor.OffsetByteLength);
        asm.Cmp64(X64Reg.Rcx, X64Reg.Rax);
        asm.Jcc(X64Cond.G, lblMismatch);

        asm.Mov64(X64Reg.Rcx, X64Reg.R9);
        asm.Add64(X64Reg.Rcx, X64Reg.R10);
        asm.MovLoadS32To64(X64Reg.Rax, X64Reg.Rdx, NativeDataDescriptor.OffsetByteLength);
        asm.Cmp64(X64Reg.Rcx, X64Reg.Rax);
        asm.Jcc(X64Cond.G, lblDataOob);

        asm.MovqGprFromXmm(X64Reg.Rax, X64Xmm.Xmm0);
        asm.MovLoad64(X64Reg.R8, X64Reg.R8, NativeBufferDescriptor.OffsetPtr);
        asm.Add64(X64Reg.R8, X64Reg.Rax);

        asm.MovLoad64(X64Reg.Rdx, X64Reg.Rdx, NativeDataDescriptor.OffsetPtr);
        asm.Add64(X64Reg.R9, X64Reg.Rdx);
        asm.Mov64(X64Reg.Rcx, X64Reg.R10);

        asm.BindLabel(lblLoop8);
        asm.CmpImm64(X64Reg.Rcx, 8);
        asm.Jcc(X64Cond.L, lblLoop1);
        asm.MovLoad64(X64Reg.Rax, X64Reg.R8, 0);
        asm.MovLoad64(X64Reg.Rdx, X64Reg.R9, 0);
        asm.Cmp64(X64Reg.Rax, X64Reg.Rdx);
        asm.Jcc(X64Cond.NE, lblMismatch);
        asm.AddImm64(X64Reg.R8, 8);
        asm.AddImm64(X64Reg.R9, 8);
        asm.SubImm64(X64Reg.Rcx, 8);
        asm.Jmp(lblLoop8);

        asm.BindLabel(lblLoop1);
        asm.Test64(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.LE, lblMatch);
        asm.MovLoadU8(X64Reg.Rax, X64Reg.R8, 0);
        asm.MovLoadU8(X64Reg.Rdx, X64Reg.R9, 0);
        asm.Cmp32(X64Reg.Rax, X64Reg.Rdx);
        asm.Jcc(X64Cond.NE, lblMismatch);
        asm.AddImm64(X64Reg.R8, 1);
        asm.AddImm64(X64Reg.R9, 1);
        asm.SubImm64(X64Reg.Rcx, 1);
        asm.Jmp(lblLoop1);

        asm.BindLabel(lblMatch);
        asm.MovImm64(X64Reg.Rax, 1);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.InvalidBufferId);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();

        asm.BindLabel(lblDataOob);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.DataOutOfBounds);
        asm.BindLabel(lblMismatch);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();
    }

    // 8. CopyDataToBuf(ctx, packedBufDataIds, packedOffsets, byteLen) — Native AVX2/SSE2/GPR bulk copy
    private static void EmitCopyDataToBuf(X64Assembler asm, bool isWindows, bool useAvx2)
    {
        NormalizeArgs(asm, isWindows);
        int lblLoop64 = asm.CreateLabel();
        int lblCheck32 = asm.CreateLabel();
        int lblLoop16 = asm.CreateLabel();
        int lblLoop8 = asm.CreateLabel();
        int lblLoop1 = asm.CreateLabel();
        int lblDone = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();
        int lblDataOob = asm.CreateLabel();
        int lblReadOnly = asm.CreateLabel();
        int lblBufOob = asm.CreateLabel();

        // 1. Validate bufId < ctx->BufferCount
        asm.Mov32(X64Reg.Rax, X64Reg.R8);
        asm.MovLoad32(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetBufferCount);
        asm.Cmp32(X64Reg.Rax, X64Reg.Rcx);
        asm.Jcc(X64Cond.AE, lblInvalidBuf);

        // 2. Validate dataId < ctx->DataCount
        asm.Mov64(X64Reg.Rdx, X64Reg.R8);
        asm.Shr64Imm(X64Reg.Rdx, 32);
        asm.MovLoad32(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetDataCount);
        asm.Cmp32(X64Reg.Rdx, X64Reg.Rcx);
        asm.Jcc(X64Cond.AE, lblDataOob);

        // Load descriptor pointers: R8 = &Buffers[bufId], Rdx = &Data[dataId]
        asm.MovLoad64(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetBuffers);
        asm.Mov32(X64Reg.Rax, X64Reg.Rax);
        asm.Shl64Imm(X64Reg.Rax, 4);
        asm.Add64(X64Reg.Rcx, X64Reg.Rax);
        asm.Mov64(X64Reg.R8, X64Reg.Rcx);

        asm.MovLoad64(X64Reg.Rcx, X64Reg.R11, NativeExecContext.OffsetData);
        asm.Mov32(X64Reg.Rdx, X64Reg.Rdx);
        asm.Shl64Imm(X64Reg.Rdx, 4);
        asm.Add64(X64Reg.Rdx, X64Reg.Rcx);

        // 3. Validate BufferFlags.Writable
        asm.MovLoad32(X64Reg.Rcx, X64Reg.R8, NativeBufferDescriptor.OffsetFlags);
        asm.TestImm32(X64Reg.Rcx, (int)BufferFlags.Writable);
        asm.Jcc(X64Cond.E, lblReadOnly);

        // 4. Validate byteLen >= 0, dstOff >= 0, dstOff + byteLen <= buf.ByteLength
        asm.Test32(X64Reg.R10, X64Reg.R10);
        asm.Jcc(X64Cond.S, lblBufOob);

        asm.Movsxd(X64Reg.Rax, X64Reg.R9);
        asm.Test64(X64Reg.Rax, X64Reg.Rax);
        asm.Jcc(X64Cond.S, lblBufOob);

        asm.Movsxd(X64Reg.R10, X64Reg.R10);
        asm.MovqXmmFromGpr(X64Xmm.Xmm0, X64Reg.Rax); // save dstOff
        asm.Mov64(X64Reg.Rcx, X64Reg.Rax);
        asm.Add64(X64Reg.Rcx, X64Reg.R10);
        asm.MovLoadS32To64(X64Reg.Rax, X64Reg.R8, NativeBufferDescriptor.OffsetByteLength);
        asm.Cmp64(X64Reg.Rcx, X64Reg.Rax);
        asm.Jcc(X64Cond.G, lblBufOob);

        // 5. Validate srcOff >= 0, srcOff + byteLen <= data.ByteLength
        asm.Shr64Imm(X64Reg.R9, 32);
        asm.Movsxd(X64Reg.R9, X64Reg.R9);
        asm.Test64(X64Reg.R9, X64Reg.R9);
        asm.Jcc(X64Cond.S, lblDataOob);

        asm.Mov64(X64Reg.Rcx, X64Reg.R9);
        asm.Add64(X64Reg.Rcx, X64Reg.R10);
        asm.MovLoadS32To64(X64Reg.Rax, X64Reg.Rdx, NativeDataDescriptor.OffsetByteLength);
        asm.Cmp64(X64Reg.Rcx, X64Reg.Rax);
        asm.Jcc(X64Cond.G, lblDataOob);

        // 6. Fast-exit on byteLen == 0
        asm.Test64(X64Reg.R10, X64Reg.R10);
        asm.Jcc(X64Cond.LE, lblDone);

        // 7. Compute pointers: R8 = buf.Ptr + dstOff, R9 = data.Ptr + srcOff, Rcx = byteLen
        asm.MovqGprFromXmm(X64Reg.Rax, X64Xmm.Xmm0);
        asm.MovLoad64(X64Reg.R8, X64Reg.R8, NativeBufferDescriptor.OffsetPtr);
        asm.Add64(X64Reg.R8, X64Reg.Rax);

        asm.MovLoad64(X64Reg.Rdx, X64Reg.Rdx, NativeDataDescriptor.OffsetPtr);
        asm.Add64(X64Reg.R9, X64Reg.Rdx);
        asm.Mov64(X64Reg.Rcx, X64Reg.R10);

        if (useAvx2)
        {
            int lblAvx2Done = asm.CreateLabel();
            asm.CmpImm64(X64Reg.Rcx, 64);
            asm.Jcc(X64Cond.L, lblLoop16);

            asm.BindLabel(lblLoop64);
            asm.CmpImm64(X64Reg.Rcx, 64);
            asm.Jcc(X64Cond.L, lblCheck32);
            asm.VmovdquLoad256(X64Xmm.Xmm0, X64Reg.R9, 0);
            asm.VmovdquLoad256(X64Xmm.Xmm1, X64Reg.R9, 32);
            asm.VmovdquStore256(X64Reg.R8, 0, X64Xmm.Xmm0);
            asm.VmovdquStore256(X64Reg.R8, 32, X64Xmm.Xmm1);
            asm.AddImm64(X64Reg.R9, 64);
            asm.AddImm64(X64Reg.R8, 64);
            asm.SubImm64(X64Reg.Rcx, 64);
            asm.Jmp(lblLoop64);

            asm.BindLabel(lblCheck32);
            asm.CmpImm64(X64Reg.Rcx, 32);
            asm.Jcc(X64Cond.L, lblAvx2Done);
            asm.VmovdquLoad256(X64Xmm.Xmm0, X64Reg.R9, 0);
            asm.VmovdquStore256(X64Reg.R8, 0, X64Xmm.Xmm0);
            asm.AddImm64(X64Reg.R9, 32);
            asm.AddImm64(X64Reg.R8, 32);
            asm.SubImm64(X64Reg.Rcx, 32);

            asm.BindLabel(lblAvx2Done);
            asm.Vzeroupper();
        }

        asm.BindLabel(lblLoop16);
        asm.CmpImm64(X64Reg.Rcx, 16);
        asm.Jcc(X64Cond.L, lblLoop8);
        asm.MovdquLoad(X64Xmm.Xmm0, X64Reg.R9, 0);
        asm.MovdquStore(X64Reg.R8, 0, X64Xmm.Xmm0);
        asm.AddImm64(X64Reg.R9, 16);
        asm.AddImm64(X64Reg.R8, 16);
        asm.SubImm64(X64Reg.Rcx, 16);
        asm.Jmp(lblLoop16);

        asm.BindLabel(lblLoop8);
        asm.CmpImm64(X64Reg.Rcx, 8);
        asm.Jcc(X64Cond.L, lblLoop1);
        asm.MovLoad64(X64Reg.Rax, X64Reg.R9, 0);
        asm.MovStore64(X64Reg.R8, 0, X64Reg.Rax);
        asm.AddImm64(X64Reg.R9, 8);
        asm.AddImm64(X64Reg.R8, 8);
        asm.SubImm64(X64Reg.Rcx, 8);
        asm.Jmp(lblLoop8);

        asm.BindLabel(lblLoop1);
        asm.Test64(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.LE, lblDone);
        asm.MovLoadU8(X64Reg.Rax, X64Reg.R9, 0);
        asm.MovStore8(X64Reg.R8, 0, X64Reg.Rax);
        asm.AddImm64(X64Reg.R9, 1);
        asm.AddImm64(X64Reg.R8, 1);
        asm.SubImm64(X64Reg.Rcx, 1);
        asm.Jmp(lblLoop1);

        asm.BindLabel(lblDone);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.InvalidBufferId);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();

        asm.BindLabel(lblReadOnly);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.ReadOnlyBuffer);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();

        asm.BindLabel(lblBufOob);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.BufferOutOfBounds);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();

        asm.BindLabel(lblDataOob);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.DataOutOfBounds);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();
    }

    // (ctx, arrayObj, slotAddr, valueObj) -> 0 (or sets ctx->TrapCode = TypeMismatch)
    // Pure zero-GC-poll native array covariance check + tail-jump into CoreCLR/NativeAOT checked write barrier.
    private static void EmitWriteBarrierArrayElem(X64Assembler asm, bool isWindows)
    {
        NormalizeArgs(asm, isWindows); // R11=ctx, R8=arrayObj, R9=slotAddr, R10=valueObj

        if (!ClrObjectLayout.IsWriteBarrierSupported || !ClrObjectLayout.IsArrayCovarianceSupported)
        {
            asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.TypeMismatch);
            asm.Xor32(X64Reg.Rax, X64Reg.Rax);
            asm.Ret();
            return;
        }

        var cov = ClrObjectLayout.ArrayCovarianceLayout;
        int typeOff = ClrObjectLayout.TypeTokenOffset;
        nint wbPtr = ClrObjectLayout.WriteBarrierFunctionPointer;

        int lblStoreNull = asm.CreateLabel();
        int lblDoBarrier = asm.CreateLabel();
        int lblTrapMismatch = asm.CreateLabel();
        int lblElemNotVt = asm.CreateLabel();
        int lblCheckAssign = asm.CreateLabel();
        int lblParentLoop = asm.CreateLabel();
        int lblValIsArraySuper = cov.ArrayFlagsMask != 0 ? asm.CreateLabel() : -1;
        int lblCheckInterfaces = asm.CreateLabel();
        int lblIfaceLoop = asm.CreateLabel();
        int lblCheckNestedArray = asm.CreateLabel();
        int lblNestedValOk = asm.CreateLabel();

        void EmitJumpIfArray(X64Reg mtReg, X64Reg scratchA, X64Reg scratchB, int targetLabel, bool branchIfArray)
        {
            if (cov.ArrayFlagsMask != 0)
            {
                asm.MovLoad32(scratchA, mtReg, cov.ArrayFlagsOffset);
                asm.TestImm32(scratchA, unchecked((int)cov.ArrayFlagsMask));
                asm.Jcc(branchIfArray ? X64Cond.NE : X64Cond.E, targetLabel);
            }
            else
            {
                asm.MovLoad64(scratchA, mtReg, cov.ParentTypeOffset);
                asm.MovImm64(scratchB, cov.ArrayBaseToken);
                asm.Cmp64(scratchA, scratchB);
                asm.Jcc(branchIfArray ? X64Cond.E : X64Cond.NE, targetLabel);
            }
        }

        // 0. Null value is always assignable to any reference array (no write barrier needed)
        asm.Test64(X64Reg.R10, X64Reg.R10);
        asm.Jcc(X64Cond.E, lblStoreNull);

        // 1. Load arrMt = *(nint*)(arrayObj + typeOff)
        asm.MovLoad64(X64Reg.Rax, X64Reg.R8, typeOff);

        // 2. Ultra-fast path: object[] accepts any managed reference
        asm.MovImm64(X64Reg.Rcx, cov.ObjectArrayToken);
        asm.Cmp64(X64Reg.Rax, X64Reg.Rcx);
        asm.Jcc(X64Cond.E, lblDoBarrier);

        // 3. Verify arrayObj is an array (CoreCLR: parent == System.Array; NativeAOT: array flag bit)
        EmitJumpIfArray(X64Reg.Rax, X64Reg.Rcx, X64Reg.Rdx, lblTrapMismatch, branchIfArray: false);

        // 4. Load elemMt = *(nint*)(arrMt + elemOff); verify non-null and not a value type
        asm.MovLoad64(X64Reg.Rax, X64Reg.Rax, cov.ArrayElementTypeOffset);
        asm.Test64(X64Reg.Rax, X64Reg.Rax);
        asm.Jcc(X64Cond.E, lblTrapMismatch);

        asm.MovImm64(X64Reg.Rcx, cov.ObjectToken);
        asm.Cmp64(X64Reg.Rax, X64Reg.Rcx);
        asm.Jcc(X64Cond.E, lblDoBarrier);

        if (cov.ArrayFlagsMask != 0)
            EmitJumpIfArray(X64Reg.Rax, X64Reg.Rcx, X64Reg.Rdx, lblElemNotVt, branchIfArray: true);

        asm.MovLoad64(X64Reg.Rcx, X64Reg.Rax, cov.ParentTypeOffset);
        asm.MovImm64(X64Reg.Rdx, cov.EnumToken);
        asm.Cmp64(X64Reg.Rcx, X64Reg.Rdx);
        asm.Jcc(X64Cond.E, lblTrapMismatch);
        asm.MovImm64(X64Reg.Rdx, cov.ValueTypeToken);
        asm.Cmp64(X64Reg.Rcx, X64Reg.Rdx);
        asm.Jcc(X64Cond.NE, lblElemNotVt);
        asm.MovImm64(X64Reg.Rdx, cov.EnumToken);
        asm.Cmp64(X64Reg.Rax, X64Reg.Rdx);
        asm.Jcc(X64Cond.NE, lblTrapMismatch);

        asm.BindLabel(lblElemNotVt);
        // 5. Load valMt = *(nint*)(valueObj + typeOff)
        asm.MovLoad64(X64Reg.Rcx, X64Reg.R10, typeOff);

        // Loop invariant at lblCheckAssign: Rax = curElemMt, Rcx = curValMt; R8/Rdx are free volatile scratch
        asm.BindLabel(lblCheckAssign);
        // 6. Fast path: exact element type match (curValMt == curElemMt)
        asm.Cmp64(X64Reg.Rcx, X64Reg.Rax);
        asm.Jcc(X64Cond.E, lblDoBarrier);

        // 7. Walk superclass chain of curValMt (on NativeAOT, array MTs share ParentTypeOffset with ElementType; superclass is System.Array)
        if (cov.ArrayFlagsMask != 0)
            EmitJumpIfArray(X64Reg.Rcx, X64Reg.Rdx, X64Reg.R8, lblValIsArraySuper, branchIfArray: true);

        asm.Mov64(X64Reg.Rdx, X64Reg.Rcx);
        asm.BindLabel(lblParentLoop);
        asm.MovLoad64(X64Reg.Rdx, X64Reg.Rdx, cov.ParentTypeOffset);
        asm.Test64(X64Reg.Rdx, X64Reg.Rdx);
        asm.Jcc(X64Cond.E, lblCheckInterfaces);
        asm.Cmp64(X64Reg.Rdx, X64Reg.Rax);
        asm.Jcc(X64Cond.E, lblDoBarrier);
        asm.Jmp(lblParentLoop);

        if (cov.ArrayFlagsMask != 0)
        {
            asm.BindLabel(lblValIsArraySuper);
            asm.MovImm64(X64Reg.Rdx, cov.ArrayBaseToken);
            asm.Cmp64(X64Reg.Rax, X64Reg.Rdx);
            asm.Jcc(X64Cond.E, lblDoBarrier);
        }

        // 8. Scan interface map of curValMt
        asm.BindLabel(lblCheckInterfaces);
        asm.MovLoadU16(X64Reg.Rdx, X64Reg.Rcx, cov.NumInterfacesOffset);
        asm.Test64(X64Reg.Rdx, X64Reg.Rdx);
        asm.Jcc(X64Cond.E, lblCheckNestedArray);

        if (cov.InterfaceMode == ClrObjectLayout.InterfaceMapLayoutMode.IndirectPointer)
        {
            asm.MovLoad64(X64Reg.R8, X64Reg.Rcx, cov.InterfaceMapPtrOffset);
            asm.Test64(X64Reg.R8, X64Reg.R8);
            asm.Jcc(X64Cond.E, lblCheckNestedArray);
        }
        else
        {
            asm.MovLoadU16(X64Reg.R8, X64Reg.Rcx, cov.NumVtableSlotsOffset);
            asm.LeaSib(X64Reg.R8, X64Reg.Rcx, X64Reg.R8, scaleShift: 3, disp: cov.InterfaceMapHeaderBase);
        }

        asm.BindLabel(lblIfaceLoop);
        asm.CmpMem64Reg(X64Reg.R8, 0, X64Reg.Rax);
        asm.Jcc(X64Cond.E, lblDoBarrier);
        asm.AddImm64(X64Reg.R8, 8);
        asm.SubImm64(X64Reg.Rdx, 1);
        asm.Jcc(X64Cond.NE, lblIfaceLoop);

        // 9. Recursive single-dim reference-array covariance (e.g. Dog[] -> Animal[][], string[] -> object[][])
        asm.BindLabel(lblCheckNestedArray);
        EmitJumpIfArray(X64Reg.Rax, X64Reg.Rdx, X64Reg.R8, lblTrapMismatch, branchIfArray: false);
        EmitJumpIfArray(X64Reg.Rcx, X64Reg.Rdx, X64Reg.R8, lblTrapMismatch, branchIfArray: false);

        asm.MovLoad64(X64Reg.Rax, X64Reg.Rax, cov.ArrayElementTypeOffset);
        asm.MovLoad64(X64Reg.Rcx, X64Reg.Rcx, cov.ArrayElementTypeOffset);
        asm.Test64(X64Reg.Rax, X64Reg.Rax);
        asm.Jcc(X64Cond.E, lblTrapMismatch);
        asm.Test64(X64Reg.Rcx, X64Reg.Rcx);
        asm.Jcc(X64Cond.E, lblTrapMismatch);

        // Value-type arrays (e.g. int[]) are NOT covariant with object[]
        if (cov.ArrayFlagsMask != 0)
            EmitJumpIfArray(X64Reg.Rcx, X64Reg.Rdx, X64Reg.R8, lblNestedValOk, branchIfArray: true);

        asm.MovLoad64(X64Reg.Rdx, X64Reg.Rcx, cov.ParentTypeOffset);
        asm.MovImm64(X64Reg.R8, cov.EnumToken);
        asm.Cmp64(X64Reg.Rdx, X64Reg.R8);
        asm.Jcc(X64Cond.E, lblTrapMismatch);
        asm.MovImm64(X64Reg.R8, cov.ValueTypeToken);
        asm.Cmp64(X64Reg.Rdx, X64Reg.R8);
        asm.Jcc(X64Cond.NE, lblNestedValOk);
        asm.MovImm64(X64Reg.R8, cov.EnumToken);
        asm.Cmp64(X64Reg.Rcx, X64Reg.R8);
        asm.Jcc(X64Cond.NE, lblTrapMismatch);

        asm.BindLabel(lblNestedValOk);
        asm.MovImm64(X64Reg.R8, cov.ObjectToken);
        asm.Cmp64(X64Reg.Rax, X64Reg.R8);
        asm.Jcc(X64Cond.E, lblDoBarrier);
        asm.Jmp(lblCheckAssign);

        asm.BindLabel(lblStoreNull);
        asm.MovStoreMem64Imm32(X64Reg.R9, 0, 0);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();

        asm.BindLabel(lblDoBarrier);
        if (isWindows)
        {
            asm.Mov64(X64Reg.Rcx, X64Reg.R9);
            asm.Mov64(X64Reg.Rdx, X64Reg.R10);
        }
        else
        {
            asm.Mov64(X64Reg.Rdi, X64Reg.R9);
            asm.Mov64(X64Reg.Rsi, X64Reg.R10);
        }
        asm.MovImm64(X64Reg.Rax, wbPtr);
        asm.JmpReg(X64Reg.Rax);

        asm.BindLabel(lblTrapMismatch);
        asm.MovStoreMemImm32(X64Reg.R11, NativeExecContext.OffsetTrapCode, (int)TrapKind.TypeMismatch);
        asm.Xor32(X64Reg.Rax, X64Reg.Rax);
        asm.Ret();
    }
}
#endif
