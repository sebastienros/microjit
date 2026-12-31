#if NET8_0_OR_GREATER
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Backends.Arm64;

/// <summary>
/// Emits slab-resident native ARM64 (AArch64) NEON 128-bit scan and bulk-copy stubs once per process.
/// Includes a NEON <c>TBL</c> + <c>UQXTN</c> ASCII bitmap scanner for <c>FindCharBitmapU16</c> / <c>SkipCharBitmapU16</c>.
/// Called directly from JIT'd ARM64 code via AAPCS64 with zero GC transition.
/// </summary>
internal static class Arm64ScanStubs
{
    public sealed class StubTable
    {
        public ExecutableCodeBlock CodeBlock { get; }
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

    public static byte[] EmitStubsImage(
        out int offMatchBytes,
        out int offFindCharU16,
        out int offFindCharRange,
        out int offFindCharBmp,
        out int offSkipCharRange,
        out int offSkipCharBmp,
        out int offFindByteU8,
        out int offCopyDataToBuf)
        => EmitStubsImage(
            out offMatchBytes,
            out offFindCharU16,
            out offFindCharRange,
            out offFindCharBmp,
            out offSkipCharRange,
            out offSkipCharBmp,
            out offFindByteU8,
            out offCopyDataToBuf,
            out _);

    public static byte[] EmitStubsImage(
        out int offMatchBytes,
        out int offFindCharU16,
        out int offFindCharRange,
        out int offFindCharBmp,
        out int offSkipCharRange,
        out int offSkipCharBmp,
        out int offFindByteU8,
        out int offCopyDataToBuf,
        out int offWriteBarrierArrayElem)
    {
        var asm = new Arm64Assembler(2048);

        // Embedded 16-byte PC-relative bitmask LUT for NEON TBL bitmap stubs: [1,2,4,8,16,32,64,128, 0..0]
        int lblBitMaskLut = asm.CreateLabel();
        asm.Align(16);
        asm.BindLabel(lblBitMaskLut);
        for (int b = 0; b < 8; b++) asm.Emit8((byte)(1 << b));
        for (int b = 0; b < 8; b++) asm.Emit8(0);

        asm.Align(16); offMatchBytes = asm.Position; EmitMatchBytes(asm);
        asm.Align(16); offFindCharU16 = asm.Position; EmitFindCharU16(asm);
        asm.Align(16); offFindCharRange = asm.Position; EmitCharRangeU16(asm, isSkip: false);
        asm.Align(16); offFindCharBmp = asm.Position; EmitCharBitmapU16(asm, isSkip: false, lblBitMaskLut);
        asm.Align(16); offSkipCharRange = asm.Position; EmitCharRangeU16(asm, isSkip: true);
        asm.Align(16); offSkipCharBmp = asm.Position; EmitCharBitmapU16(asm, isSkip: true, lblBitMaskLut);
        asm.Align(16); offFindByteU8 = asm.Position; EmitFindByteU8(asm);
        asm.Align(16); offCopyDataToBuf = asm.Position; EmitCopyDataToBuf(asm);
        asm.Align(16); offWriteBarrierArrayElem = asm.Position; EmitWriteBarrierArrayElem(asm);

        asm.PatchAllLabels();
        return asm.ToArray();
    }

    public static StubTable Build()
    {
        byte[] image = EmitStubsImage(
            out int offMatchBytes,
            out int offFindCharU16,
            out int offFindCharRange,
            out int offFindCharBmp,
            out int offSkipCharRange,
            out int offSkipCharBmp,
            out int offFindByteU8,
            out int offCopyDataToBuf,
            out int offWriteBarrierArrayElem);
        var block = ExecutableCodeBlock.AllocateAndSeal(image);
        return new StubTable(
            block,
            offMatchBytes,
            offFindCharU16,
            offFindCharRange,
            offFindCharBmp,
            offSkipCharRange,
            offSkipCharBmp,
            offFindByteU8,
            offCopyDataToBuf,
            offWriteBarrierArrayElem);
    }

    // AAPCS64 incoming registers:
    //   X0 = ctx, W1 = bufId, W2 = startCharIdx, X3 = arg2
    // On fallthrough (non-empty valid slice):
    //   X8 = ctx, X5 = curPtr (uint16_t*), W6 = remChars (>= 1), W7 = curCharIdx, X3 = arg2 (preserved).
    // On jump to lblEmpty:
    //   W2 = startCharIdx (preserved).
    private static void EmitU16SlicePreamble(Arm64Assembler asm, int lblEmpty, int lblInvalidBuf)
    {
        asm.Mov64(Arm64Reg.X8, Arm64Reg.X0);
        asm.Ldr32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetBufferCount);
        asm.Cmp(false, Arm64Reg.X1, Arm64Reg.X4);
        asm.BCond(Arm64Cond.Cs, lblInvalidBuf);

        asm.Ldr64(Arm64Reg.X5, Arm64Reg.X8, NativeExecContext.OffsetBuffers);
        asm.Mov32(Arm64Reg.X1, Arm64Reg.X1);
        asm.LslImm(true, Arm64Reg.X1, Arm64Reg.X1, 4);
        asm.Add(true, Arm64Reg.X5, Arm64Reg.X5, Arm64Reg.X1);

        asm.Ldr32(Arm64Reg.X6, Arm64Reg.X5, NativeBufferDescriptor.OffsetByteLength);
        asm.LsrImm(false, Arm64Reg.X6, Arm64Reg.X6, 1); // charLen = ByteLength >>> 1

        asm.CmpImm(false, Arm64Reg.X2, 0);
        asm.BCond(Arm64Cond.Lt, lblEmpty);
        asm.Cmp(false, Arm64Reg.X2, Arm64Reg.X6);
        asm.BCond(Arm64Cond.Ge, lblEmpty);

        asm.Ldr64(Arm64Reg.X5, Arm64Reg.X5, NativeBufferDescriptor.OffsetPtr);
        asm.Sub(false, Arm64Reg.X6, Arm64Reg.X6, Arm64Reg.X2); // remChars
        asm.Sxtw(Arm64Reg.X4, Arm64Reg.X2);
        asm.LslImm(true, Arm64Reg.X4, Arm64Reg.X4, 1);
        asm.Add(true, Arm64Reg.X5, Arm64Reg.X5, Arm64Reg.X4); // ptr + startCharIdx * 2
        asm.Mov32(Arm64Reg.X7, Arm64Reg.X2);                  // curCharIdx
    }

    // 1. FindCharU16: NEON 8 UTF-16 chars/iter (CMEQ 8H + XTN 8B + RBIT/CLZ) + scalar tail
    private static void EmitFindCharU16(Arm64Assembler asm)
    {
        int lblSimdLoop = asm.CreateLabel();
        int lblSimdFound = asm.CreateLabel();
        int lblScalarLoop = asm.CreateLabel();
        int lblScalarFound = asm.CreateLabel();
        int lblNotFound = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();

        EmitU16SlicePreamble(asm, lblNotFound, lblInvalidBuf);
        asm.MovImm32(Arm64Reg.X4, 0xFFFF);
        asm.And(false, Arm64Reg.X3, Arm64Reg.X3, Arm64Reg.X4);

        asm.CmpImm(false, Arm64Reg.X6, 8);
        asm.BCond(Arm64Cond.Lt, lblScalarLoop);
        asm.NeonDup8HFromGpr(Arm64FpReg.D0, Arm64Reg.X3);

        asm.BindLabel(lblSimdLoop);
        asm.LdrQ(Arm64FpReg.D1, Arm64Reg.X5, 0);
        asm.NeonCmeq8H(Arm64FpReg.D1, Arm64FpReg.D1, Arm64FpReg.D0);
        asm.NeonXtn8B(Arm64FpReg.D1, Arm64FpReg.D1);
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D1);
        asm.Cbnz(true, Arm64Reg.X0, lblSimdFound);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 16);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 8);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 8);
        asm.CmpImm(false, Arm64Reg.X6, 8);
        asm.BCond(Arm64Cond.Ge, lblSimdLoop);
        asm.B(lblScalarLoop);

        asm.BindLabel(lblSimdFound);
        asm.Rbit(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.Clz(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.LsrImm(false, Arm64Reg.X0, Arm64Reg.X0, 3);
        asm.Add(false, Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X7);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
        asm.Ret();

        asm.BindLabel(lblScalarLoop);
        asm.Cbz(false, Arm64Reg.X6, lblNotFound);
        asm.LdrU16(Arm64Reg.X4, Arm64Reg.X5, 0);
        asm.Cmp(false, Arm64Reg.X4, Arm64Reg.X3);
        asm.BCond(Arm64Cond.Eq, lblScalarFound);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 2);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 1);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 1);
        asm.B(lblScalarLoop);

        asm.BindLabel(lblScalarFound);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X7);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.InvalidBufferId);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.BindLabel(lblNotFound);
        asm.MovImm64(Arm64Reg.X0, -1);
        asm.Ret();
    }

    // 2. FindByteU8: NEON 16 bytes/iter (CMEQ 16B + SHRN 8B #4 + RBIT/CLZ) + scalar tail
    private static void EmitFindByteU8(Arm64Assembler asm)
    {
        int lblSimdLoop = asm.CreateLabel();
        int lblSimdFound = asm.CreateLabel();
        int lblScalarLoop = asm.CreateLabel();
        int lblScalarFound = asm.CreateLabel();
        int lblNotFound = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();

        asm.Mov64(Arm64Reg.X8, Arm64Reg.X0);
        asm.Ldr32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetBufferCount);
        asm.Cmp(false, Arm64Reg.X1, Arm64Reg.X4);
        asm.BCond(Arm64Cond.Cs, lblInvalidBuf);

        asm.Ldr64(Arm64Reg.X5, Arm64Reg.X8, NativeExecContext.OffsetBuffers);
        asm.Mov32(Arm64Reg.X1, Arm64Reg.X1);
        asm.LslImm(true, Arm64Reg.X1, Arm64Reg.X1, 4);
        asm.Add(true, Arm64Reg.X5, Arm64Reg.X5, Arm64Reg.X1);

        asm.Ldr32(Arm64Reg.X6, Arm64Reg.X5, NativeBufferDescriptor.OffsetByteLength);
        asm.CmpImm(false, Arm64Reg.X2, 0);
        asm.BCond(Arm64Cond.Lt, lblNotFound);
        asm.Cmp(false, Arm64Reg.X2, Arm64Reg.X6);
        asm.BCond(Arm64Cond.Ge, lblNotFound);

        asm.Ldr64(Arm64Reg.X5, Arm64Reg.X5, NativeBufferDescriptor.OffsetPtr);
        asm.Sub(false, Arm64Reg.X6, Arm64Reg.X6, Arm64Reg.X2); // remBytes
        asm.Sxtw(Arm64Reg.X4, Arm64Reg.X2);
        asm.Add(true, Arm64Reg.X5, Arm64Reg.X5, Arm64Reg.X4);
        asm.Mov32(Arm64Reg.X7, Arm64Reg.X2); // curByteIdx
        asm.MovImm32(Arm64Reg.X4, 0xFF);
        asm.And(false, Arm64Reg.X3, Arm64Reg.X3, Arm64Reg.X4);

        asm.CmpImm(false, Arm64Reg.X6, 16);
        asm.BCond(Arm64Cond.Lt, lblScalarLoop);
        asm.NeonDup16BFromGpr(Arm64FpReg.D0, Arm64Reg.X3);

        asm.BindLabel(lblSimdLoop);
        asm.LdrQ(Arm64FpReg.D1, Arm64Reg.X5, 0);
        asm.NeonCmeq16B(Arm64FpReg.D1, Arm64FpReg.D1, Arm64FpReg.D0);
        asm.NeonShrn8B(Arm64FpReg.D1, Arm64FpReg.D1, 4); // 4 bits per byte lane packed into D1
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D1);
        asm.Cbnz(true, Arm64Reg.X0, lblSimdFound);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 16);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 16);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 16);
        asm.CmpImm(false, Arm64Reg.X6, 16);
        asm.BCond(Arm64Cond.Ge, lblSimdLoop);
        asm.B(lblScalarLoop);

        asm.BindLabel(lblSimdFound);
        asm.Rbit(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.Clz(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.LsrImm(false, Arm64Reg.X0, Arm64Reg.X0, 2); // 4 bits per lane -> byte index 0..15
        asm.Add(false, Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X7);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
        asm.Ret();

        asm.BindLabel(lblScalarLoop);
        asm.Cbz(false, Arm64Reg.X6, lblNotFound);
        asm.LdrU8(Arm64Reg.X4, Arm64Reg.X5, 0);
        asm.Cmp(false, Arm64Reg.X4, Arm64Reg.X3);
        asm.BCond(Arm64Cond.Eq, lblScalarFound);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 1);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 1);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 1);
        asm.B(lblScalarLoop);

        asm.BindLabel(lblScalarFound);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X7);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.InvalidBufferId);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.BindLabel(lblNotFound);
        asm.MovImm64(Arm64Reg.X0, -1);
        asm.Ret();
    }

    // 3 & 4. FindCharRangeU16 / SkipCharRangeU16: NEON unsigned 8H SUB + CMHS/CMHI (8 chars/iter) + scalar tail
    private static void EmitCharRangeU16(Arm64Assembler asm, bool isSkip)
    {
        int lblSimdLoop = asm.CreateLabel();
        int lblSimdFound = asm.CreateLabel();
        int lblScalarLoop = asm.CreateLabel();
        int lblScalarFound = asm.CreateLabel();
        int lblEmpty = asm.CreateLabel();
        int lblDoneEnd = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();

        EmitU16SlicePreamble(asm, lblEmpty, lblInvalidBuf);

        asm.MovImm32(Arm64Reg.X4, 0xFFFF);
        asm.And(false, Arm64Reg.X9, Arm64Reg.X3, Arm64Reg.X4);  // W9 = lo
        asm.LsrImm(true, Arm64Reg.X10, Arm64Reg.X3, 16);
        asm.And(false, Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X4); // W10 = hi

        asm.Cmp(false, Arm64Reg.X9, Arm64Reg.X10);
        asm.BCond(Arm64Cond.Gt, isSkip ? lblScalarFound : lblDoneEnd);

        asm.Sub(false, Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X9); // W10 = width = hi - lo

        asm.CmpImm(false, Arm64Reg.X6, 8);
        asm.BCond(Arm64Cond.Lt, lblScalarLoop);
        asm.NeonDup8HFromGpr(Arm64FpReg.D0, Arm64Reg.X9);  // V0.8H = lo
        asm.NeonDup8HFromGpr(Arm64FpReg.D2, Arm64Reg.X10); // V2.8H = width

        asm.BindLabel(lblSimdLoop);
        asm.LdrQ(Arm64FpReg.D1, Arm64Reg.X5, 0);
        asm.NeonSub8H(Arm64FpReg.D1, Arm64FpReg.D1, Arm64FpReg.D0); // diff = (uint16_t)(c - lo)
        if (isSkip)
            asm.NeonCmhi8H(Arm64FpReg.D1, Arm64FpReg.D1, Arm64FpReg.D2); // diff > width
        else
            asm.NeonCmhs8H(Arm64FpReg.D1, Arm64FpReg.D2, Arm64FpReg.D1); // width >= diff
        asm.NeonXtn8B(Arm64FpReg.D1, Arm64FpReg.D1);
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D1);
        asm.Cbnz(true, Arm64Reg.X0, lblSimdFound);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 16);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 8);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 8);
        asm.CmpImm(false, Arm64Reg.X6, 8);
        asm.BCond(Arm64Cond.Ge, lblSimdLoop);
        asm.B(lblScalarLoop);

        asm.BindLabel(lblSimdFound);
        asm.Rbit(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.Clz(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.LsrImm(false, Arm64Reg.X0, Arm64Reg.X0, 3);
        asm.Add(false, Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X7);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
        asm.Ret();

        asm.BindLabel(lblScalarLoop);
        asm.Cbz(false, Arm64Reg.X6, lblDoneEnd);
        asm.LdrU16(Arm64Reg.X4, Arm64Reg.X5, 0);
        asm.Sub(false, Arm64Reg.X4, Arm64Reg.X4, Arm64Reg.X9);
        asm.MovImm32(Arm64Reg.X1, 0xFFFF);
        asm.And(false, Arm64Reg.X4, Arm64Reg.X4, Arm64Reg.X1);
        asm.Cmp(false, Arm64Reg.X4, Arm64Reg.X10);
        asm.BCond(isSkip ? Arm64Cond.Hi : Arm64Cond.Ls, lblScalarFound);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 2);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 1);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 1);
        asm.B(lblScalarLoop);

        asm.BindLabel(lblScalarFound);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X7);
        asm.Ret();

        asm.BindLabel(lblDoneEnd);
        if (isSkip) asm.Sxtw(Arm64Reg.X0, Arm64Reg.X7);
        else asm.MovImm64(Arm64Reg.X0, -1);
        asm.Ret();

        asm.BindLabel(lblEmpty);
        if (isSkip)
        {
            asm.CmpImm(false, Arm64Reg.X2, 0);
            asm.Csel(false, Arm64Reg.X0, Arm64Reg.Xzr, Arm64Reg.X2, Arm64Cond.Lt);
            asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
            asm.Ret();
        }
        else
        {
            asm.MovImm64(Arm64Reg.X0, -1);
            asm.Ret();
        }

        asm.BindLabel(lblInvalidBuf);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.InvalidBufferId);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, isSkip ? 0 : -1);
        asm.Ret();
    }

    // 5 & 6. FindCharBitmapU16 / SkipCharBitmapU16:
    // NEON 32 UTF-16 chars/iter (2x unrolled 16-char UQXTN+UQXTN2 -> TBL.16B -> CMTST.16B -> SHRN.8B),
    // with 16-char and 8-char NEON tails + scalar register-shift tail.
    private static void EmitCharBitmapU16(Arm64Assembler asm, bool isSkip, int lblBitMaskLut)
    {
        int lblSimd32Loop = asm.CreateLabel();
        int lblSimd32Found = asm.CreateLabel();
        int lblSimd16Check = asm.CreateLabel();
        int lblSimd16Found = asm.CreateLabel();
        int lblSimd8Check = asm.CreateLabel();
        int lblSimd8Found = asm.CreateLabel();
        int lblScalarLoop = asm.CreateLabel();
        int lblScalarFound = asm.CreateLabel();
        int lblDoneEnd = asm.CreateLabel();
        int lblEmpty = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();
        int lblDataOob = asm.CreateLabel();

        EmitU16SlicePreamble(asm, lblEmpty, lblInvalidBuf);

        asm.Ldr32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetDataCount);
        asm.Cmp(false, Arm64Reg.X3, Arm64Reg.X4);
        asm.BCond(Arm64Cond.Cs, lblDataOob);

        asm.Ldr64(Arm64Reg.X9, Arm64Reg.X8, NativeExecContext.OffsetData);
        asm.Mov32(Arm64Reg.X3, Arm64Reg.X3);
        asm.LslImm(true, Arm64Reg.X3, Arm64Reg.X3, 4);
        asm.Add(true, Arm64Reg.X9, Arm64Reg.X9, Arm64Reg.X3);
        asm.Ldr32(Arm64Reg.X4, Arm64Reg.X9, NativeDataDescriptor.OffsetByteLength);
        asm.CmpImm(false, Arm64Reg.X4, 16);
        asm.BCond(Arm64Cond.Lt, lblDataOob);
        asm.Ldr64(Arm64Reg.X9, Arm64Reg.X9, NativeDataDescriptor.OffsetPtr); // X9 = 16-byte ASCII bitmap

        asm.CmpImm(false, Arm64Reg.X6, 8);
        asm.BCond(Arm64Cond.Lt, lblScalarLoop);

        // Setup volatile NEON constants (V0..V7 are all caller-saved on AAPCS64):
        // V0.16B = 16-byte ASCII bitmap
        // V4.16B = [1, 2, 4, 8, 16, 32, 64, 128, 0..0]
        // V5.16B = 0x07
        asm.LdrQ(Arm64FpReg.D0, Arm64Reg.X9, 0);
        asm.Adr(Arm64Reg.X4, lblBitMaskLut);
        asm.LdrQ(Arm64FpReg.D4, Arm64Reg.X4, 0);
        asm.MovImm32(Arm64Reg.X4, 0x07);
        asm.NeonDup16BFromGpr(Arm64FpReg.D5, Arm64Reg.X4);

        static void EmitNeon16Chunk(Arm64Assembler a, Arm64FpReg destMask, int dispBytes, bool skip)
        {
            a.LdrQ(Arm64FpReg.D1, Arm64Reg.X5, dispBytes);                  // chars 0..7
            a.LdrQ(Arm64FpReg.D6, Arm64Reg.X5, dispBytes + 16);             // chars 8..15
            a.NeonUqxtn8B(Arm64FpReg.D2, Arm64FpReg.D1);                    // saturate >255 -> 255 (lanes 0..7)
            a.NeonUqxtn2_16B(Arm64FpReg.D2, Arm64FpReg.D6);                 // saturate >255 -> 255 (lanes 8..15)
            a.NeonUshr16B(destMask, Arm64FpReg.D2, 3);                      // c >> 3 (>=16 iff c >= 128)
            a.NeonTbl16B(destMask, Arm64FpReg.D0, destMask);                // bmp[c >> 3] (0x00 if c >= 128!)
            a.NeonAnd16B(Arm64FpReg.D2, Arm64FpReg.D2, Arm64FpReg.D5);      // c & 7
            a.NeonTbl16B(Arm64FpReg.D2, Arm64FpReg.D4, Arm64FpReg.D2);      // 1 << (c & 7)
            a.NeonCmtst16B(destMask, destMask, Arm64FpReg.D2);              // 0xFF if ASCII & in bitmap, else 0x00
            if (skip)
                a.NeonNot16B(destMask, destMask);                           // 0xFF if NOT in bitmap / non-ASCII
        }

        // 2x unrolled 32 UTF-16 chars/iter main loop
        asm.CmpImm(false, Arm64Reg.X6, 32);
        asm.BCond(Arm64Cond.Lt, lblSimd16Check);

        asm.BindLabel(lblSimd32Loop);
        EmitNeon16Chunk(asm, Arm64FpReg.D3, 0, isSkip);                     // chars 0..15 -> V3.16B
        EmitNeon16Chunk(asm, Arm64FpReg.D7, 32, isSkip);                    // chars 16..31 -> V7.16B
        asm.NeonOrr16B(Arm64FpReg.D1, Arm64FpReg.D3, Arm64FpReg.D7);
        asm.NeonShrn8B(Arm64FpReg.D1, Arm64FpReg.D1, 4);                    // 16 nibbles, non-zero iff any hit
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D1);
        asm.Cbnz(true, Arm64Reg.X0, lblSimd32Found);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 64);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 32);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 32);
        asm.CmpImm(false, Arm64Reg.X6, 32);
        asm.BCond(Arm64Cond.Ge, lblSimd32Loop);

        // 16-char NEON tail check
        asm.BindLabel(lblSimd16Check);
        asm.CmpImm(false, Arm64Reg.X6, 16);
        asm.BCond(Arm64Cond.Lt, lblSimd8Check);
        EmitNeon16Chunk(asm, Arm64FpReg.D3, 0, isSkip);
        asm.NeonShrn8B(Arm64FpReg.D3, Arm64FpReg.D3, 4);
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D3);
        asm.Cbnz(true, Arm64Reg.X0, lblSimd16Found);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 32);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 16);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 16);

        // 8-char NEON tail check
        asm.BindLabel(lblSimd8Check);
        asm.CmpImm(false, Arm64Reg.X6, 8);
        asm.BCond(Arm64Cond.Lt, lblScalarLoop);
        asm.LdrQ(Arm64FpReg.D1, Arm64Reg.X5, 0);                           // 8 UTF-16 code units
        asm.NeonUqxtn8B(Arm64FpReg.D2, Arm64FpReg.D1);                     // saturate >255 -> 255
        asm.NeonUshr8B(Arm64FpReg.D3, Arm64FpReg.D2, 3);                   // c >> 3 (>=16 iff c >= 128)
        asm.NeonTbl8B(Arm64FpReg.D3, Arm64FpReg.D0, Arm64FpReg.D3);        // bmp[c >> 3] (0x00 if c >= 128!)
        asm.NeonAnd8B(Arm64FpReg.D2, Arm64FpReg.D2, Arm64FpReg.D5);        // c & 7
        asm.NeonTbl8B(Arm64FpReg.D2, Arm64FpReg.D4, Arm64FpReg.D2);        // 1 << (c & 7)
        asm.NeonCmtst8B(Arm64FpReg.D3, Arm64FpReg.D3, Arm64FpReg.D2);      // 0xFF if in bitmap, else 0x00
        if (isSkip)
            asm.NeonNot8B(Arm64FpReg.D3, Arm64FpReg.D3);                   // 0xFF if NOT in bitmap / non-ASCII
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D3);
        asm.Cbnz(true, Arm64Reg.X0, lblSimd8Found);
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 16);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 8);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 8);
        asm.B(lblScalarLoop);

        asm.BindLabel(lblSimd32Found);
        asm.NeonShrn8B(Arm64FpReg.D3, Arm64FpReg.D3, 4);
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D3);
        asm.Cbnz(true, Arm64Reg.X0, lblSimd16Found);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 16);
        asm.NeonShrn8B(Arm64FpReg.D7, Arm64FpReg.D7, 4);
        asm.FmovToGpr(Arm64Reg.X0, Arm64FpReg.D7);

        asm.BindLabel(lblSimd16Found);
        asm.Rbit(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.Clz(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.LsrImm(false, Arm64Reg.X0, Arm64Reg.X0, 2);                    // 4 bits per char -> exact lane 0..15
        asm.Add(false, Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X7);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
        asm.Ret();

        asm.BindLabel(lblSimd8Found);
        asm.Rbit(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.Clz(true, Arm64Reg.X0, Arm64Reg.X0);
        asm.LsrImm(false, Arm64Reg.X0, Arm64Reg.X0, 3);                    // 8 bits per char -> exact lane 0..7
        asm.Add(false, Arm64Reg.X0, Arm64Reg.X0, Arm64Reg.X7);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
        asm.Ret();

        // Scalar register-shift tail (0..7 remaining chars)
        asm.BindLabel(lblScalarLoop);
        asm.Cbz(false, Arm64Reg.X6, lblDoneEnd);
        asm.Ldr64(Arm64Reg.X10, Arm64Reg.X9, 0);
        asm.Ldr64(Arm64Reg.X11, Arm64Reg.X9, 8);

        int lblTailIter = asm.CreateLabel();
        asm.BindLabel(lblTailIter);
        asm.LdrU16(Arm64Reg.X4, Arm64Reg.X5, 0);
        asm.CmpImm(false, Arm64Reg.X4, 128);
        if (isSkip)
        {
            asm.BCond(Arm64Cond.Cs, lblScalarFound);
            asm.CmpImm(false, Arm64Reg.X4, 64);
            asm.Csel(true, Arm64Reg.X1, Arm64Reg.X10, Arm64Reg.X11, Arm64Cond.Cc);
            asm.Lsrv(true, Arm64Reg.X1, Arm64Reg.X1, Arm64Reg.X4);
            asm.MovImm32(Arm64Reg.X3, 1);
            asm.Tst(true, Arm64Reg.X1, Arm64Reg.X3);
            asm.BCond(Arm64Cond.Eq, lblScalarFound);
        }
        else
        {
            int lblNext = asm.CreateLabel();
            asm.BCond(Arm64Cond.Cs, lblNext);
            asm.CmpImm(false, Arm64Reg.X4, 64);
            asm.Csel(true, Arm64Reg.X1, Arm64Reg.X10, Arm64Reg.X11, Arm64Cond.Cc);
            asm.Lsrv(true, Arm64Reg.X1, Arm64Reg.X1, Arm64Reg.X4);
            asm.MovImm32(Arm64Reg.X3, 1);
            asm.Tst(true, Arm64Reg.X1, Arm64Reg.X3);
            asm.BCond(Arm64Cond.Ne, lblScalarFound);
            asm.BindLabel(lblNext);
        }
        asm.AddImm64(Arm64Reg.X5, Arm64Reg.X5, 2);
        asm.AddImm32(Arm64Reg.X7, Arm64Reg.X7, 1);
        asm.SubImm32(Arm64Reg.X6, Arm64Reg.X6, 1);
        asm.Cbnz(false, Arm64Reg.X6, lblTailIter);
        asm.B(lblDoneEnd);

        asm.BindLabel(lblScalarFound);
        asm.Sxtw(Arm64Reg.X0, Arm64Reg.X7);
        asm.Ret();

        asm.BindLabel(lblDoneEnd);
        if (isSkip) asm.Sxtw(Arm64Reg.X0, Arm64Reg.X7);
        else asm.MovImm64(Arm64Reg.X0, -1);
        asm.Ret();

        asm.BindLabel(lblEmpty);
        if (isSkip)
        {
            asm.CmpImm(false, Arm64Reg.X2, 0);
            asm.Csel(false, Arm64Reg.X0, Arm64Reg.Xzr, Arm64Reg.X2, Arm64Cond.Lt);
            asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0);
            asm.Ret();
        }
        else
        {
            asm.MovImm64(Arm64Reg.X0, -1);
            asm.Ret();
        }

        asm.BindLabel(lblInvalidBuf);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.InvalidBufferId);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, isSkip ? 0 : -1);
        asm.Ret();

        asm.BindLabel(lblDataOob);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.DataOutOfBounds);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, isSkip ? 0 : -1);
        asm.Ret();
    }

    // 7. MatchBytes(ctx, packedBufDataIds, packedOffsets, byteLen) — Native 8-byte compare loop
    private static void EmitMatchBytes(Arm64Assembler asm)
    {
        int lblLoop8 = asm.CreateLabel();
        int lblLoop1 = asm.CreateLabel();
        int lblMatch = asm.CreateLabel();
        int lblMismatch = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();
        int lblDataOob = asm.CreateLabel();

        asm.Mov64(Arm64Reg.X8, Arm64Reg.X0); // ctx

        // 1. Validate bufId < ctx->BufferCount
        asm.Mov32(Arm64Reg.X4, Arm64Reg.X1);
        asm.Ldr32(Arm64Reg.X5, Arm64Reg.X8, NativeExecContext.OffsetBufferCount);
        asm.Cmp(false, Arm64Reg.X4, Arm64Reg.X5);
        asm.BCond(Arm64Cond.Cs, lblInvalidBuf);

        // 2. Validate dataId < ctx->DataCount
        asm.LsrImm(true, Arm64Reg.X6, Arm64Reg.X1, 32);
        asm.Ldr32(Arm64Reg.X5, Arm64Reg.X8, NativeExecContext.OffsetDataCount);
        asm.Cmp(false, Arm64Reg.X6, Arm64Reg.X5);
        asm.BCond(Arm64Cond.Cs, lblDataOob);

        // X9 = &Buffers[bufId], X10 = &Data[dataId]
        asm.Ldr64(Arm64Reg.X9, Arm64Reg.X8, NativeExecContext.OffsetBuffers);
        asm.LslImm(true, Arm64Reg.X4, Arm64Reg.X4, 4);
        asm.Add(true, Arm64Reg.X9, Arm64Reg.X9, Arm64Reg.X4);

        asm.Ldr64(Arm64Reg.X10, Arm64Reg.X8, NativeExecContext.OffsetData);
        asm.LslImm(true, Arm64Reg.X6, Arm64Reg.X6, 4);
        asm.Add(true, Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X6);

        // 3. Validate byteLen >= 0, bufOff >= 0, dataOff >= 0
        asm.Sxtw(Arm64Reg.X3, Arm64Reg.X3);
        asm.CmpImm(true, Arm64Reg.X3, 0);
        asm.BCond(Arm64Cond.Lt, lblMismatch);

        asm.Sxtw(Arm64Reg.X4, Arm64Reg.X2); // bufOff
        asm.CmpImm(true, Arm64Reg.X4, 0);
        asm.BCond(Arm64Cond.Lt, lblMismatch);

        asm.LsrImm(true, Arm64Reg.X5, Arm64Reg.X2, 32);
        asm.Sxtw(Arm64Reg.X5, Arm64Reg.X5); // dataOff
        asm.CmpImm(true, Arm64Reg.X5, 0);
        asm.BCond(Arm64Cond.Lt, lblMismatch);

        // 4. bufOff + byteLen <= buf.ByteLength (mismatch without trap if >)
        asm.Add(true, Arm64Reg.X6, Arm64Reg.X4, Arm64Reg.X3);
        asm.LdrSw(Arm64Reg.X7, Arm64Reg.X9, NativeBufferDescriptor.OffsetByteLength);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Gt, lblMismatch);

        // 5. dataOff + byteLen <= data.ByteLength (trap DataOutOfBounds if >)
        asm.Add(true, Arm64Reg.X6, Arm64Reg.X5, Arm64Reg.X3);
        asm.LdrSw(Arm64Reg.X7, Arm64Reg.X10, NativeDataDescriptor.OffsetByteLength);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Gt, lblDataOob);

        asm.Ldr64(Arm64Reg.X9, Arm64Reg.X9, NativeBufferDescriptor.OffsetPtr);
        asm.Add(true, Arm64Reg.X9, Arm64Reg.X9, Arm64Reg.X4);
        asm.Ldr64(Arm64Reg.X10, Arm64Reg.X10, NativeDataDescriptor.OffsetPtr);
        asm.Add(true, Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X5);

        asm.BindLabel(lblLoop8);
        asm.CmpImm(true, Arm64Reg.X3, 8);
        asm.BCond(Arm64Cond.Lt, lblLoop1);
        asm.Ldr64(Arm64Reg.X4, Arm64Reg.X9, 0);
        asm.Ldr64(Arm64Reg.X5, Arm64Reg.X10, 0);
        asm.Cmp(true, Arm64Reg.X4, Arm64Reg.X5);
        asm.BCond(Arm64Cond.Ne, lblMismatch);
        asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, 8);
        asm.AddImm64(Arm64Reg.X10, Arm64Reg.X10, 8);
        asm.SubImm64(Arm64Reg.X3, Arm64Reg.X3, 8);
        asm.B(lblLoop8);

        asm.BindLabel(lblLoop1);
        asm.Cbz(true, Arm64Reg.X3, lblMatch);
        asm.LdrU8(Arm64Reg.X4, Arm64Reg.X9, 0);
        asm.LdrU8(Arm64Reg.X5, Arm64Reg.X10, 0);
        asm.Cmp(false, Arm64Reg.X4, Arm64Reg.X5);
        asm.BCond(Arm64Cond.Ne, lblMismatch);
        asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, 1);
        asm.AddImm64(Arm64Reg.X10, Arm64Reg.X10, 1);
        asm.SubImm64(Arm64Reg.X3, Arm64Reg.X3, 1);
        asm.B(lblLoop1);

        asm.BindLabel(lblMatch);
        asm.MovImm64(Arm64Reg.X0, 1);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.InvalidBufferId);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();

        asm.BindLabel(lblDataOob);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.DataOutOfBounds);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.BindLabel(lblMismatch);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();
    }

    // 8. CopyDataToBuf(ctx, packedBufDataIds, packedOffsets, byteLen) — NEON 32B/16B + GPR bulk copy
    private static void EmitCopyDataToBuf(Arm64Assembler asm)
    {
        int lblLoop32 = asm.CreateLabel();
        int lblCheck16 = asm.CreateLabel();
        int lblCheck8 = asm.CreateLabel();
        int lblLoop1 = asm.CreateLabel();
        int lblDone = asm.CreateLabel();
        int lblInvalidBuf = asm.CreateLabel();
        int lblDataOob = asm.CreateLabel();
        int lblReadOnly = asm.CreateLabel();
        int lblBufOob = asm.CreateLabel();

        asm.Mov64(Arm64Reg.X8, Arm64Reg.X0); // ctx

        // 1. Validate bufId < ctx->BufferCount
        asm.Mov32(Arm64Reg.X4, Arm64Reg.X1);
        asm.Ldr32(Arm64Reg.X5, Arm64Reg.X8, NativeExecContext.OffsetBufferCount);
        asm.Cmp(false, Arm64Reg.X4, Arm64Reg.X5);
        asm.BCond(Arm64Cond.Cs, lblInvalidBuf);

        // 2. Validate dataId < ctx->DataCount
        asm.LsrImm(true, Arm64Reg.X6, Arm64Reg.X1, 32);
        asm.Ldr32(Arm64Reg.X5, Arm64Reg.X8, NativeExecContext.OffsetDataCount);
        asm.Cmp(false, Arm64Reg.X6, Arm64Reg.X5);
        asm.BCond(Arm64Cond.Cs, lblDataOob);

        // X9 = &Buffers[bufId], X10 = &Data[dataId]
        asm.Ldr64(Arm64Reg.X9, Arm64Reg.X8, NativeExecContext.OffsetBuffers);
        asm.LslImm(true, Arm64Reg.X4, Arm64Reg.X4, 4);
        asm.Add(true, Arm64Reg.X9, Arm64Reg.X9, Arm64Reg.X4);

        asm.Ldr64(Arm64Reg.X10, Arm64Reg.X8, NativeExecContext.OffsetData);
        asm.LslImm(true, Arm64Reg.X6, Arm64Reg.X6, 4);
        asm.Add(true, Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X6);

        // 3. Validate BufferFlags.Writable
        asm.Ldr32(Arm64Reg.X5, Arm64Reg.X9, NativeBufferDescriptor.OffsetFlags);
        asm.MovImm32(Arm64Reg.X6, (int)BufferFlags.Writable);
        asm.Tst(false, Arm64Reg.X5, Arm64Reg.X6);
        asm.BCond(Arm64Cond.Eq, lblReadOnly);

        // 4. Validate byteLen >= 0, dstOff >= 0, dstOff + byteLen <= buf.ByteLength
        asm.Sxtw(Arm64Reg.X3, Arm64Reg.X3);
        asm.CmpImm(true, Arm64Reg.X3, 0);
        asm.BCond(Arm64Cond.Lt, lblBufOob);

        asm.Sxtw(Arm64Reg.X4, Arm64Reg.X2); // dstOff
        asm.CmpImm(true, Arm64Reg.X4, 0);
        asm.BCond(Arm64Cond.Lt, lblBufOob);

        asm.Add(true, Arm64Reg.X6, Arm64Reg.X4, Arm64Reg.X3);
        asm.LdrSw(Arm64Reg.X7, Arm64Reg.X9, NativeBufferDescriptor.OffsetByteLength);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Gt, lblBufOob);

        // 5. Validate srcOff >= 0, srcOff + byteLen <= data.ByteLength
        asm.LsrImm(true, Arm64Reg.X5, Arm64Reg.X2, 32);
        asm.Sxtw(Arm64Reg.X5, Arm64Reg.X5); // srcOff
        asm.CmpImm(true, Arm64Reg.X5, 0);
        asm.BCond(Arm64Cond.Lt, lblDataOob);

        asm.Add(true, Arm64Reg.X6, Arm64Reg.X5, Arm64Reg.X3);
        asm.LdrSw(Arm64Reg.X7, Arm64Reg.X10, NativeDataDescriptor.OffsetByteLength);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Gt, lblDataOob);

        // 6. Fast-exit on byteLen == 0
        asm.Cbz(true, Arm64Reg.X3, lblDone);

        // X9 = buf.Ptr + dstOff, X10 = data.Ptr + srcOff
        asm.Ldr64(Arm64Reg.X9, Arm64Reg.X9, NativeBufferDescriptor.OffsetPtr);
        asm.Add(true, Arm64Reg.X9, Arm64Reg.X9, Arm64Reg.X4);
        asm.Ldr64(Arm64Reg.X10, Arm64Reg.X10, NativeDataDescriptor.OffsetPtr);
        asm.Add(true, Arm64Reg.X10, Arm64Reg.X10, Arm64Reg.X5);

        asm.BindLabel(lblLoop32);
        asm.CmpImm(true, Arm64Reg.X3, 32);
        asm.BCond(Arm64Cond.Lt, lblCheck16);
        asm.LdrQ(Arm64FpReg.D0, Arm64Reg.X10, 0);
        asm.LdrQ(Arm64FpReg.D1, Arm64Reg.X10, 16);
        asm.StrQ(Arm64FpReg.D0, Arm64Reg.X9, 0);
        asm.StrQ(Arm64FpReg.D1, Arm64Reg.X9, 16);
        asm.AddImm64(Arm64Reg.X10, Arm64Reg.X10, 32);
        asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, 32);
        asm.SubImm64(Arm64Reg.X3, Arm64Reg.X3, 32);
        asm.B(lblLoop32);

        asm.BindLabel(lblCheck16);
        asm.CmpImm(true, Arm64Reg.X3, 16);
        asm.BCond(Arm64Cond.Lt, lblCheck8);
        asm.LdrQ(Arm64FpReg.D0, Arm64Reg.X10, 0);
        asm.StrQ(Arm64FpReg.D0, Arm64Reg.X9, 0);
        asm.AddImm64(Arm64Reg.X10, Arm64Reg.X10, 16);
        asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, 16);
        asm.SubImm64(Arm64Reg.X3, Arm64Reg.X3, 16);

        asm.BindLabel(lblCheck8);
        asm.CmpImm(true, Arm64Reg.X3, 8);
        asm.BCond(Arm64Cond.Lt, lblLoop1);
        asm.Ldr64(Arm64Reg.X4, Arm64Reg.X10, 0);
        asm.Str64(Arm64Reg.X4, Arm64Reg.X9, 0);
        asm.AddImm64(Arm64Reg.X10, Arm64Reg.X10, 8);
        asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, 8);
        asm.SubImm64(Arm64Reg.X3, Arm64Reg.X3, 8);

        asm.BindLabel(lblLoop1);
        asm.Cbz(true, Arm64Reg.X3, lblDone);
        asm.LdrU8(Arm64Reg.X4, Arm64Reg.X10, 0);
        asm.Str8(Arm64Reg.X4, Arm64Reg.X9, 0);
        asm.AddImm64(Arm64Reg.X10, Arm64Reg.X10, 1);
        asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, 1);
        asm.SubImm64(Arm64Reg.X3, Arm64Reg.X3, 1);
        asm.B(lblLoop1);

        asm.BindLabel(lblDone);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();

        asm.BindLabel(lblInvalidBuf);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.InvalidBufferId);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();

        asm.BindLabel(lblReadOnly);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.ReadOnlyBuffer);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();

        asm.BindLabel(lblBufOob);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.BufferOutOfBounds);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();

        asm.BindLabel(lblDataOob);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.DataOutOfBounds);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X8, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();
    }

    // AAPCS64: (X0=ctx, X1=arrayObj, X2=slotAddr, X3=valueObj) -> X0=0 (or sets ctx->TrapCode = TypeMismatch)
    // Pure zero-GC-poll native array covariance check + tail-branch into CoreCLR/NativeAOT checked write barrier.
    private static void EmitWriteBarrierArrayElem(Arm64Assembler asm)
    {
        if (!ClrObjectLayout.IsWriteBarrierSupported || !ClrObjectLayout.IsArrayCovarianceSupported)
        {
            asm.MovImm32(Arm64Reg.X4, (int)TrapKind.TypeMismatch);
            asm.Str32(Arm64Reg.X4, Arm64Reg.X0, NativeExecContext.OffsetTrapCode);
            asm.MovImm64(Arm64Reg.X0, 0);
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

        void EmitJumpIfArray(Arm64Reg mtReg, int targetLabel, bool branchIfArray)
        {
            if (cov.ArrayFlagsMask != 0)
            {
                asm.Ldr32(Arm64Reg.X6, mtReg, cov.ArrayFlagsOffset);
                asm.MovImm32(Arm64Reg.X7, unchecked((int)cov.ArrayFlagsMask));
                asm.Tst(false, Arm64Reg.X6, Arm64Reg.X7);
                asm.BCond(branchIfArray ? Arm64Cond.Ne : Arm64Cond.Eq, targetLabel);
            }
            else
            {
                asm.Ldr64(Arm64Reg.X6, mtReg, cov.ParentTypeOffset);
                asm.MovImm64(Arm64Reg.X7, cov.ArrayBaseToken);
                asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
                asm.BCond(branchIfArray ? Arm64Cond.Eq : Arm64Cond.Ne, targetLabel);
            }
        }

        // 0. Null value is always assignable to any reference array (no write barrier needed)
        asm.Cbz(true, Arm64Reg.X3, lblStoreNull);

        // 1. Load arrMt = *(nint*)(arrayObj + typeOff)
        asm.Ldr64(Arm64Reg.X4, Arm64Reg.X1, typeOff);

        // 2. Ultra-fast path: object[] accepts any managed reference
        asm.MovImm64(Arm64Reg.X6, cov.ObjectArrayToken);
        asm.Cmp(true, Arm64Reg.X4, Arm64Reg.X6);
        asm.BCond(Arm64Cond.Eq, lblDoBarrier);

        // 3. Verify arrayObj is an array (CoreCLR: parent == System.Array; NativeAOT: array flag bit)
        EmitJumpIfArray(Arm64Reg.X4, lblTrapMismatch, branchIfArray: false);

        // 4. Load elemMt = *(nint*)(arrMt + elemOff); verify non-null and not a value type
        asm.Ldr64(Arm64Reg.X4, Arm64Reg.X4, cov.ArrayElementTypeOffset);
        asm.Cbz(true, Arm64Reg.X4, lblTrapMismatch);

        asm.MovImm64(Arm64Reg.X6, cov.ObjectToken);
        asm.Cmp(true, Arm64Reg.X4, Arm64Reg.X6);
        asm.BCond(Arm64Cond.Eq, lblDoBarrier);

        if (cov.ArrayFlagsMask != 0)
            EmitJumpIfArray(Arm64Reg.X4, lblElemNotVt, branchIfArray: true);

        asm.Ldr64(Arm64Reg.X6, Arm64Reg.X4, cov.ParentTypeOffset);
        asm.MovImm64(Arm64Reg.X7, cov.EnumToken);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Eq, lblTrapMismatch);
        asm.MovImm64(Arm64Reg.X7, cov.ValueTypeToken);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Ne, lblElemNotVt);
        asm.MovImm64(Arm64Reg.X7, cov.EnumToken);
        asm.Cmp(true, Arm64Reg.X4, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Ne, lblTrapMismatch);

        asm.BindLabel(lblElemNotVt);
        // 5. Load valMt = *(nint*)(valueObj + typeOff)
        asm.Ldr64(Arm64Reg.X5, Arm64Reg.X3, typeOff);

        // Loop invariant at lblCheckAssign: X4 = curElemMt, X5 = curValMt; X6/X7/X9/X10 are volatile scratch
        asm.BindLabel(lblCheckAssign);
        // 6. Fast path: exact element type match (curValMt == curElemMt)
        asm.Cmp(true, Arm64Reg.X5, Arm64Reg.X4);
        asm.BCond(Arm64Cond.Eq, lblDoBarrier);

        // 7. Walk superclass chain of curValMt (on NativeAOT, array MTs share ParentTypeOffset with ElementType; superclass is System.Array)
        if (cov.ArrayFlagsMask != 0)
            EmitJumpIfArray(Arm64Reg.X5, lblValIsArraySuper, branchIfArray: true);

        asm.Mov64(Arm64Reg.X6, Arm64Reg.X5);
        asm.BindLabel(lblParentLoop);
        asm.Ldr64(Arm64Reg.X6, Arm64Reg.X6, cov.ParentTypeOffset);
        asm.Cbz(true, Arm64Reg.X6, lblCheckInterfaces);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X4);
        asm.BCond(Arm64Cond.Eq, lblDoBarrier);
        asm.B(lblParentLoop);

        if (cov.ArrayFlagsMask != 0)
        {
            asm.BindLabel(lblValIsArraySuper);
            asm.MovImm64(Arm64Reg.X6, cov.ArrayBaseToken);
            asm.Cmp(true, Arm64Reg.X4, Arm64Reg.X6);
            asm.BCond(Arm64Cond.Eq, lblDoBarrier);
        }

        // 8. Scan interface map of curValMt
        asm.BindLabel(lblCheckInterfaces);
        asm.LdrU16(Arm64Reg.X6, Arm64Reg.X5, cov.NumInterfacesOffset);
        asm.Cbz(true, Arm64Reg.X6, lblCheckNestedArray);

        if (cov.InterfaceMode == ClrObjectLayout.InterfaceMapLayoutMode.IndirectPointer)
        {
            asm.Ldr64(Arm64Reg.X9, Arm64Reg.X5, cov.InterfaceMapPtrOffset);
            asm.Cbz(true, Arm64Reg.X9, lblCheckNestedArray);
        }
        else
        {
            asm.LdrU16(Arm64Reg.X9, Arm64Reg.X5, cov.NumVtableSlotsOffset);
            asm.LslImm(true, Arm64Reg.X9, Arm64Reg.X9, 3);
            asm.Add(true, Arm64Reg.X9, Arm64Reg.X5, Arm64Reg.X9);
            asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, cov.InterfaceMapHeaderBase);
        }

        asm.BindLabel(lblIfaceLoop);
        asm.Ldr64(Arm64Reg.X10, Arm64Reg.X9, 0);
        asm.Cmp(true, Arm64Reg.X10, Arm64Reg.X4);
        asm.BCond(Arm64Cond.Eq, lblDoBarrier);
        asm.AddImm64(Arm64Reg.X9, Arm64Reg.X9, 8);
        asm.SubImm64(Arm64Reg.X6, Arm64Reg.X6, 1);
        asm.Cbnz(true, Arm64Reg.X6, lblIfaceLoop);

        // 9. Recursive single-dim reference-array covariance (e.g. Dog[] -> Animal[][], string[] -> object[][])
        asm.BindLabel(lblCheckNestedArray);
        EmitJumpIfArray(Arm64Reg.X4, lblTrapMismatch, branchIfArray: false);
        EmitJumpIfArray(Arm64Reg.X5, lblTrapMismatch, branchIfArray: false);

        asm.Ldr64(Arm64Reg.X4, Arm64Reg.X4, cov.ArrayElementTypeOffset);
        asm.Ldr64(Arm64Reg.X5, Arm64Reg.X5, cov.ArrayElementTypeOffset);
        asm.Cbz(true, Arm64Reg.X4, lblTrapMismatch);
        asm.Cbz(true, Arm64Reg.X5, lblTrapMismatch);

        if (cov.ArrayFlagsMask != 0)
            EmitJumpIfArray(Arm64Reg.X5, lblNestedValOk, branchIfArray: true);

        asm.Ldr64(Arm64Reg.X6, Arm64Reg.X5, cov.ParentTypeOffset);
        asm.MovImm64(Arm64Reg.X7, cov.EnumToken);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Eq, lblTrapMismatch);
        asm.MovImm64(Arm64Reg.X7, cov.ValueTypeToken);
        asm.Cmp(true, Arm64Reg.X6, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Ne, lblNestedValOk);
        asm.MovImm64(Arm64Reg.X7, cov.EnumToken);
        asm.Cmp(true, Arm64Reg.X5, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Ne, lblTrapMismatch);

        asm.BindLabel(lblNestedValOk);
        asm.MovImm64(Arm64Reg.X7, cov.ObjectToken);
        asm.Cmp(true, Arm64Reg.X4, Arm64Reg.X7);
        asm.BCond(Arm64Cond.Eq, lblDoBarrier);
        asm.B(lblCheckAssign);

        asm.BindLabel(lblStoreNull);
        asm.Str64(Arm64Reg.Xzr, Arm64Reg.X2, 0);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();

        asm.BindLabel(lblDoBarrier);
        asm.Mov64(Arm64Reg.X0, Arm64Reg.X2);
        asm.Mov64(Arm64Reg.X1, Arm64Reg.X3);
        asm.MovImm64(Arm64Reg.X16, wbPtr);
        asm.Br(Arm64Reg.X16);

        asm.BindLabel(lblTrapMismatch);
        asm.MovImm32(Arm64Reg.X4, (int)TrapKind.TypeMismatch);
        asm.Str32(Arm64Reg.X4, Arm64Reg.X0, NativeExecContext.OffsetTrapCode);
        asm.MovImm64(Arm64Reg.X0, 0);
        asm.Ret();
    }
}
#endif
