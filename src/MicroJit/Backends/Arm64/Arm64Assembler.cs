using System.Buffers.Binary;

namespace MicroJit.Backends.Arm64;

internal enum Arm64Reg : byte
{
    X0 = 0, X1 = 1, X2 = 2, X3 = 3, X4 = 4, X5 = 5, X6 = 6, X7 = 7,
    X8 = 8, X9 = 9, X10 = 10, X11 = 11, X12 = 12, X13 = 13, X14 = 14, X15 = 15,
    X16 = 16, X17 = 17, X18 = 18,
    X19 = 19, X20 = 20, X21 = 21, X22 = 22, X23 = 23, X24 = 24, X25 = 25, X26 = 26, X27 = 27, X28 = 28,
    Fp = 29,
    Lr = 30,
    Sp = 31,
    Xzr = 31,
}

internal enum Arm64FpReg : byte
{
    D0 = 0, D1 = 1, D2 = 2, D3 = 3, D4 = 4, D5 = 5, D6 = 6, D7 = 7,
    D8 = 8, D9 = 9, D10 = 10, D11 = 11, D12 = 12, D13 = 13, D14 = 14, D15 = 15,
    D16 = 16, D17 = 17, D18 = 18, D19 = 19, D20 = 20, D21 = 21, D22 = 22, D23 = 23,
    D24 = 24, D25 = 25, D26 = 26, D27 = 27, D28 = 28, D29 = 29, D30 = 30, D31 = 31,
}

internal enum Arm64Cond : byte
{
    Eq = 0x0, // ==
    Ne = 0x1, // !=
    Cs = 0x2, // unsigned >= (HS)
    Cc = 0x3, // unsigned <  (LO)
    Mi = 0x4, // negative / FP <
    Pl = 0x5, // >= 0
    Vs = 0x6, // overflow / FP unordered (NaN)
    Vc = 0x7, // no overflow
    Hi = 0x8, // unsigned >
    Ls = 0x9, // unsigned <= (or FP <= including NaN)
    Ge = 0xA, // signed >= (also FP >= ordered!)
    Lt = 0xB, // signed <
    Gt = 0xC, // signed >  (also FP > ordered!)
    Le = 0xD, // signed <=
    Al = 0xE,
}

/// <summary>
/// Minimal, self-contained pure C# ARM64 (AArch64) machine-code assembler emitting fixed 32-bit instructions.
/// Covers scalar integer, double-precision FP (including FRINTM/FRINTP/FSQRT/FCSEL), loads/stores, and branches.
/// </summary>
internal sealed class Arm64Assembler
{
    private struct LabelEntry
    {
        public int Offset;
        public bool Referenced;
    }

    private byte[] _buf;
    private int _pos;

    private enum FixupKind : byte { B26, BCond19, Adr21 }
    private readonly List<LabelEntry> _labels = new();
    private readonly List<(int PatchOffset, int LabelId, FixupKind Kind)> _fixups = new();

    public Arm64Assembler(int initialCapacity = 1024)
    {
        _buf = new byte[Math.Max(64, initialCapacity)];
    }

    public byte[] Buffer => _buf;
    public int Position => _pos;
    public ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _pos);
    public byte[] ToArray() => _buf.AsSpan(0, _pos).ToArray();

    private void Ensure(int extra)
    {
        if (_pos + extra <= _buf.Length) return;
        Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _pos + extra));
    }

    public void EmitU32(uint insn)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_pos, 4), insn);
        _pos += 4;
    }

    public void EmitI32(int val) => EmitU32((uint)val);

    public void Align(int alignment)
    {
        int rem = _pos % alignment;
        if (rem == 0) return;
        int pad = alignment - rem;
        while (pad >= 4) { Nop(); pad -= 4; }
    }

    // --- Labels & Fixups ---

    public int CreateLabel()
    {
        int id = _labels.Count;
        _labels.Add(new LabelEntry { Offset = -1, Referenced = false });
        return id;
    }

    public void BindLabel(int labelId)
    {
        var entry = _labels[labelId];
        entry.Offset = _pos;
        _labels[labelId] = entry;
    }

    public int GetLabelOffset(int labelId) => _labels[labelId].Offset;
    public bool IsLabelReferenced(int labelId) => _labels[labelId].Referenced;

    private void AddFixup(int patchOff, int labelId, FixupKind kind)
    {
        var entry = _labels[labelId];
        if (!entry.Referenced)
        {
            entry.Referenced = true;
            _labels[labelId] = entry;
        }
        _fixups.Add((patchOff, labelId, kind));
    }

    public void PatchAllLabels()
    {
        for (int i = 0; i < _fixups.Count; i++)
        {
            var (patchOff, labelId, kind) = _fixups[i];
            int target = _labels[labelId].Offset;
            if (target < 0)
                throw new InvalidOperationException($"Unbound ARM64 label {labelId}.");

            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(patchOff, 4));
            int deltaBytes = target - patchOff;

            switch (kind)
            {
                case FixupKind.B26:
                {
                    int imm26 = deltaBytes >> 2;
                    if ((deltaBytes & 3) != 0 || imm26 < -(1 << 25) || imm26 >= (1 << 25))
                        throw new InvalidOperationException($"ARM64 B26 branch offset {deltaBytes} out of range.");
                    insn |= (uint)(imm26 & 0x03FF_FFFF);
                    break;
                }
                case FixupKind.BCond19:
                {
                    int imm19 = deltaBytes >> 2;
                    if ((deltaBytes & 3) != 0 || imm19 < -(1 << 18) || imm19 >= (1 << 18))
                        throw new InvalidOperationException($"ARM64 BCond19 branch offset {deltaBytes} out of range.");
                    insn |= (uint)(imm19 & 0x7_FFFF) << 5;
                    break;
                }
                case FixupKind.Adr21:
                {
                    if (deltaBytes < -(1 << 20) || deltaBytes >= (1 << 20))
                        throw new InvalidOperationException($"ARM64 ADR offset {deltaBytes} out of range.");
                    uint immlo = (uint)(deltaBytes & 0x3);
                    uint immhi = (uint)((deltaBytes >> 2) & 0x7_FFFF);
                    insn |= (immlo << 29) | (immhi << 5);
                    break;
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(patchOff, 4), insn);
        }
        _fixups.Clear();
    }

    // --- Misc / Control ---

    public void Nop() => EmitU32(0xD503_201Fu);
    public void Ret() => EmitU32(0xD65F_03C0u);
    public void Blr(Arm64Reg rn) => EmitU32(0xD63F_0000u | ((uint)rn << 5));
    public void Br(Arm64Reg rn)  => EmitU32(0xD61F_0000u | ((uint)rn << 5));

    public void B(int labelId)
    {
        int off = _pos;
        EmitU32(0x1400_0000u);
        AddFixup(off, labelId, FixupKind.B26);
    }

    public void Bl(int labelId)
    {
        int off = _pos;
        EmitU32(0x9400_0000u);
        AddFixup(off, labelId, FixupKind.B26);
    }

    public void BCond(Arm64Cond cond, int labelId)
    {
        int off = _pos;
        EmitU32(0x5400_0000u | (uint)cond);
        AddFixup(off, labelId, FixupKind.BCond19);
    }

    public void Cbz(bool is64, Arm64Reg rt, int labelId)
    {
        int off = _pos;
        EmitU32((is64 ? 0xB400_0000u : 0x3400_0000u) | (uint)rt);
        AddFixup(off, labelId, FixupKind.BCond19);
    }

    public void Cbnz(bool is64, Arm64Reg rt, int labelId)
    {
        int off = _pos;
        EmitU32((is64 ? 0xB500_0000u : 0x3500_0000u) | (uint)rt);
        AddFixup(off, labelId, FixupKind.BCond19);
    }

    public void Adr(Arm64Reg rd, int labelId)
    {
        int off = _pos;
        EmitU32(0x1000_0000u | (uint)rd);
        AddFixup(off, labelId, FixupKind.Adr21);
    }

    // --- Pair Load/Store (Prologue / Epilogue) ---

    private static uint EncodePairImm7(int byteOffset)
    {
        if ((byteOffset & 7) != 0 || byteOffset < -512 || byteOffset > 504)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), $"ARM64 pair offset {byteOffset} must be 8-byte aligned in [-512..504].");
        return (uint)((byteOffset >> 3) & 0x7F);
    }

    public void StpPre(Arm64Reg t1, Arm64Reg t2, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xA980_0000u | (EncodePairImm7(byteOffset) << 15) | ((uint)t2 << 10) | ((uint)baseReg << 5) | (uint)t1);

    public void Stp(Arm64Reg t1, Arm64Reg t2, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xA900_0000u | (EncodePairImm7(byteOffset) << 15) | ((uint)t2 << 10) | ((uint)baseReg << 5) | (uint)t1);

    public void LdpPost(Arm64Reg t1, Arm64Reg t2, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xA8C0_0000u | (EncodePairImm7(byteOffset) << 15) | ((uint)t2 << 10) | ((uint)baseReg << 5) | (uint)t1);

    public void Ldp(Arm64Reg t1, Arm64Reg t2, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xA940_0000u | (EncodePairImm7(byteOffset) << 15) | ((uint)t2 << 10) | ((uint)baseReg << 5) | (uint)t1);

    public void StpFp(Arm64FpReg t1, Arm64FpReg t2, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0x6D00_0000u | (EncodePairImm7(byteOffset) << 15) | ((uint)t2 << 10) | ((uint)baseReg << 5) | (uint)t1);

    public void LdpFp(Arm64FpReg t1, Arm64FpReg t2, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0x6D40_0000u | (EncodePairImm7(byteOffset) << 15) | ((uint)t2 << 10) | ((uint)baseReg << 5) | (uint)t1);

    public void Emit8(byte b) { Ensure(1); _buf[_pos++] = b; }

    public void Emit64(long val)
    {
        Ensure(8);
        BinaryPrimitives.WriteInt64LittleEndian(_buf.AsSpan(_pos, 8), val);
        _pos += 8;
    }

    // --- Moves & Immediates ---

    public void Mov64(Arm64Reg dst, Arm64Reg src)
    {
        if (dst == src) return;
        if (dst == Arm64Reg.Sp || src == Arm64Reg.Sp)
            AddImm64(dst, src, 0); // ADD Xd, Xn, #0 handles SP
        else
            Orr(true, dst, Arm64Reg.Xzr, src);
    }

    public void Mov32(Arm64Reg dst, Arm64Reg src)
    {
        Orr(false, dst, Arm64Reg.Xzr, src);
    }

    public void Movn(bool is64, Arm64Reg dst, ushort imm16, int hw)
    {
        uint sf = is64 ? 0x8000_0000u : 0u;
        EmitU32(sf | 0x1280_0000u | ((uint)(hw & 3) << 21) | ((uint)imm16 << 5) | (uint)dst);
    }

    public void Movz(bool is64, Arm64Reg dst, ushort imm16, int hw)
    {
        uint sf = is64 ? 0x8000_0000u : 0u;
        EmitU32(sf | 0x5280_0000u | ((uint)(hw & 3) << 21) | ((uint)imm16 << 5) | (uint)dst);
    }

    public void Movk(bool is64, Arm64Reg dst, ushort imm16, int hw)
    {
        uint sf = is64 ? 0x8000_0000u : 0u;
        EmitU32(sf | 0x7280_0000u | ((uint)(hw & 3) << 21) | ((uint)imm16 << 5) | (uint)dst);
    }

    public void MovImm32(Arm64Reg dst, int value)
    {
        uint u = (uint)value;
        ushort lo = (ushort)(u & 0xFFFF);
        ushort hi = (ushort)(u >> 16);
        if (hi == 0xFFFF)
        {
            Movn(false, dst, (ushort)~lo, 0);
            return;
        }
        if (lo == 0 && hi != 0)
        {
            Movz(false, dst, hi, 1);
            return;
        }
        Movz(false, dst, lo, 0);
        if (hi != 0)
            Movk(false, dst, hi, 1);
    }

    public void MovImm64(Arm64Reg dst, long value)
    {
        ulong u = (ulong)value;
        if (u <= uint.MaxValue)
        {
            MovImm32(dst, (int)u);
            return;
        }

        int zeroCount = 0;
        int onesCount = 0;
        for (int hw = 0; hw < 4; hw++)
        {
            ushort chunk = (ushort)((u >> (hw * 16)) & 0xFFFF);
            if (chunk == 0) zeroCount++;
            else if (chunk == 0xFFFF) onesCount++;
        }

        if (onesCount > zeroCount)
        {
            Movn(true, dst, (ushort)~(u & 0xFFFF), 0);
            for (int hw = 1; hw < 4; hw++)
            {
                ushort chunk = (ushort)((u >> (hw * 16)) & 0xFFFF);
                if (chunk != 0xFFFF)
                    Movk(true, dst, chunk, hw);
            }
        }
        else
        {
            Movz(true, dst, (ushort)(u & 0xFFFF), 0);
            for (int hw = 1; hw < 4; hw++)
            {
                ushort chunk = (ushort)((u >> (hw * 16)) & 0xFFFF);
                if (chunk != 0)
                    Movk(true, dst, chunk, hw);
            }
        }
    }

    // --- Memory Loads & Stores (unsigned scaled offsets; validated strictly against silent imm12 wrap) ---

    private static uint EncodeScaledOffset(int byteOffset, int shift)
    {
        int alignMask = (1 << shift) - 1;
        if (byteOffset < 0 || (byteOffset & alignMask) != 0)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), $"ARM64 memory offset {byteOffset} must be non-negative and {1 << shift}-byte aligned.");
        uint scaled = (uint)(byteOffset >> shift);
        if (scaled > 0xFFFu)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), $"ARM64 scaled memory offset {byteOffset} exceeds 12-bit unsigned range (max {0xFFF << shift}).");
        return scaled;
    }

    private static uint EncodeImm12(int imm12)
    {
        if ((uint)imm12 > 0xFFFu)
            throw new ArgumentOutOfRangeException(nameof(imm12), $"ARM64 imm12 value {imm12} must be in [0..4095].");
        return (uint)imm12;
    }

    public void Ldr64(Arm64Reg dst, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xF940_0000u | (EncodeScaledOffset(byteOffset, 3) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void Str64(Arm64Reg src, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xF900_0000u | (EncodeScaledOffset(byteOffset, 3) << 10) | ((uint)baseReg << 5) | (uint)src);

    public void Ldr32(Arm64Reg dst, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xB940_0000u | (EncodeScaledOffset(byteOffset, 2) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void LdrSw(Arm64Reg dst, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xB980_0000u | (EncodeScaledOffset(byteOffset, 2) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void Str32(Arm64Reg src, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xB900_0000u | (EncodeScaledOffset(byteOffset, 2) << 10) | ((uint)baseReg << 5) | (uint)src);

    public void LdrU16(Arm64Reg dst, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0x7940_0000u | (EncodeScaledOffset(byteOffset, 1) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void Str16(Arm64Reg src, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0x7900_0000u | (EncodeScaledOffset(byteOffset, 1) << 10) | ((uint)baseReg << 5) | (uint)src);

    public void LdrU8(Arm64Reg dst, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0x3940_0000u | (EncodeScaledOffset(byteOffset, 0) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void Str8(Arm64Reg src, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0x3900_0000u | (EncodeScaledOffset(byteOffset, 0) << 10) | ((uint)baseReg << 5) | (uint)src);

    public void LdrF32(Arm64FpReg dst, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xBD40_0000u | (EncodeScaledOffset(byteOffset, 2) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void StrF32(Arm64FpReg src, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xBD00_0000u | (EncodeScaledOffset(byteOffset, 2) << 10) | ((uint)baseReg << 5) | (uint)src);

    public void LdrF64(Arm64FpReg dst, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xFD40_0000u | (EncodeScaledOffset(byteOffset, 3) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void StrF64(Arm64FpReg src, Arm64Reg baseReg, int byteOffset)
        => EmitU32(0xFD00_0000u | (EncodeScaledOffset(byteOffset, 3) << 10) | ((uint)baseReg << 5) | (uint)src);

    public void LdrQ(Arm64FpReg dst, Arm64Reg baseReg, int byteOffset = 0)
        => EmitU32(0x3DC0_0000u | (EncodeScaledOffset(byteOffset, 4) << 10) | ((uint)baseReg << 5) | (uint)dst);

    public void StrQ(Arm64FpReg src, Arm64Reg baseReg, int byteOffset = 0)
        => EmitU32(0x3D80_0000u | (EncodeScaledOffset(byteOffset, 4) << 10) | ((uint)baseReg << 5) | (uint)src);

    // Indexed signed 32-bit load: LDRSW Xt, [Xn, Xm, LSL #2]
    public void LdrSwRegLsl2(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg idxReg)
        => EmitU32(0xB8A0_7800u | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)dst);

    // Register-offset loads/stores with 32-bit unsigned zero-extended index: [Xn, Wm, UXTW (#0 | #size)]
    public void LdrU8Reg(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg idxReg)
        => EmitU32(0x3860_4800u | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)dst);
    public void Str8Reg(Arm64Reg src, Arm64Reg baseReg, Arm64Reg idxReg)
        => EmitU32(0x3820_4800u | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)src);
    public void LdrU16Reg(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0x7860_5800u : 0x7860_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)dst);
    public void Str16Reg(Arm64Reg src, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0x7820_5800u : 0x7820_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)src);
    public void Ldr32Reg(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xB860_5800u : 0xB860_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)dst);
    public void Str32Reg(Arm64Reg src, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xB820_5800u : 0xB820_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)src);
    public void Ldr64Reg(Arm64Reg dst, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xF860_5800u : 0xF860_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)dst);
    public void Str64Reg(Arm64Reg src, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xF820_5800u : 0xF820_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)src);
    public void LdrF32Reg(Arm64FpReg dst, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xBC60_5800u : 0xBC60_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)dst);
    public void StrF32Reg(Arm64FpReg src, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xBC20_5800u : 0xBC20_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)src);
    public void LdrF64Reg(Arm64FpReg dst, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xFC60_5800u : 0xFC60_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)dst);
    public void StrF64Reg(Arm64FpReg src, Arm64Reg baseReg, Arm64Reg idxReg, bool scaled = false)
        => EmitU32((scaled ? 0xFC20_5800u : 0xFC20_4800u) | ((uint)idxReg << 16) | ((uint)baseReg << 5) | (uint)src);

    // --- Integer ALU ---

    public void AddImm64(Arm64Reg dst, Arm64Reg src, int imm12)
        => EmitU32(0x9100_0000u | (EncodeImm12(imm12) << 10) | ((uint)src << 5) | (uint)dst);

    public void SubImm64(Arm64Reg dst, Arm64Reg src, int imm12)
        => EmitU32(0xD100_0000u | (EncodeImm12(imm12) << 10) | ((uint)src << 5) | (uint)dst);

    public void SubImm64Shifted12(Arm64Reg dst, Arm64Reg src, int imm12)
        => EmitU32(0xD140_0000u | (EncodeImm12(imm12) << 10) | ((uint)src << 5) | (uint)dst);

    public void AddImm32(Arm64Reg dst, Arm64Reg src, int imm12)
        => EmitU32(0x1100_0000u | (EncodeImm12(imm12) << 10) | ((uint)src << 5) | (uint)dst);

    public void SubImm32(Arm64Reg dst, Arm64Reg src, int imm12)
        => EmitU32(0x5100_0000u | (EncodeImm12(imm12) << 10) | ((uint)src << 5) | (uint)dst);

    public void CmpImm(bool is64, Arm64Reg src, int imm12)
        => EmitU32((is64 ? 0xF100_0000u : 0x7100_0000u) | (EncodeImm12(imm12) << 10) | ((uint)src << 5) | (uint)Arm64Reg.Xzr);

    // Extended-register ADD/SUB (UXTX #0) where register 31 in Rd/Rn denotes SP (unlike shifted-register ADD/SUB where 31 is XZR).
    public void AddSp(Arm64Reg d, Arm64Reg spOrBase, Arm64Reg m)
        => EmitU32(0x8B20_6000u | ((uint)m << 16) | ((uint)spOrBase << 5) | (uint)d);

    public void SubSp(Arm64Reg d, Arm64Reg spOrBase, Arm64Reg m)
        => EmitU32(0xCB20_6000u | ((uint)m << 16) | ((uint)spOrBase << 5) | (uint)d);

    /// <summary>
    /// Subtracts <paramref name="bytes"/> from <see cref="Arm64Reg.Sp"/>, emitting inline Windows 4 KB
    /// stack guard-page probes (<c>__chkstk</c> equivalent using <c>LDR XZR, [SP]</c>) whenever
    /// <paramref name="isWindows"/> is true and <paramref name="bytes"/> approaches or exceeds a 4 KB page
    /// so large stack frames never skip a Windows guard page.
    /// Clobbers <paramref name="scratch"/> (default <see cref="Arm64Reg.X9"/>) only for multi-page or &gt;4095-byte frames.
    /// </summary>
    public void SubSp(int bytes, bool isWindows, Arm64Reg scratch = Arm64Reg.X9)
    {
        if (bytes <= 0)
            return;

        const int pageSize = 4096;
        if (!isWindows)
        {
            if (bytes <= 4095)
            {
                SubImm64(Arm64Reg.Sp, Arm64Reg.Sp, bytes);
            }
            else
            {
                MovImm64(scratch, bytes);
                SubSp(Arm64Reg.Sp, Arm64Reg.Sp, scratch);
            }
            return;
        }

        if (bytes < pageSize)
        {
            SubImm64(Arm64Reg.Sp, Arm64Reg.Sp, bytes);
            // If the frame leaves SP near the next guard page, touch [SP] so a callee's
            // pre-indexed prologue (`stp fp, lr, [sp, #-savedRegsSize]!`) cannot skip over the guard page.
            if (bytes >= pageSize - 512)
                Ldr64(Arm64Reg.Xzr, Arm64Reg.Sp, 0);
            return;
        }

        int pages = bytes / pageSize;
        int rem = bytes % pageSize;

        if (pages <= 3)
        {
            for (int p = 0; p < pages; p++)
            {
                SubImm64Shifted12(Arm64Reg.Sp, Arm64Reg.Sp, 1);
                Ldr64(Arm64Reg.Xzr, Arm64Reg.Sp, 0);
            }
        }
        else
        {
            MovImm32(scratch, pages);
            int lblProbe = CreateLabel();
            BindLabel(lblProbe);
            SubImm64Shifted12(Arm64Reg.Sp, Arm64Reg.Sp, 1);
            Ldr64(Arm64Reg.Xzr, Arm64Reg.Sp, 0);
            SubImm32(scratch, scratch, 1);
            Cbnz(false, scratch, lblProbe);
        }

        if (rem > 0)
        {
            SubImm64(Arm64Reg.Sp, Arm64Reg.Sp, rem);
            Ldr64(Arm64Reg.Xzr, Arm64Reg.Sp, 0);
        }
    }

    // 64-bit ADD with 32-bit unsigned zero-extended shifted index: ADD Xd, Xn, Wm, UXTW #shift (shift 0..4)
    public void Add64Uxtw(Arm64Reg d, Arm64Reg baseReg, Arm64Reg idxReg, int shift = 0)
        => EmitU32(0x8B20_4000u | ((uint)idxReg << 16) | ((uint)(shift & 7) << 10) | ((uint)baseReg << 5) | (uint)d);

    public void Add(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x8B00_0000u : 0x0B00_0000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void AddShifted(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, int shiftType, int shift)
        => EmitU32((is64 ? 0x8B00_0000u : 0x0B00_0000u) | ((uint)(shiftType & 3) << 22) | ((uint)m << 16) | ((uint)(shift & (is64 ? 63 : 31)) << 10) | ((uint)n << 5) | (uint)d);

    public void Sub(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0xCB00_0000u : 0x4B00_0000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void SubShifted(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, int shiftType, int shift)
        => EmitU32((is64 ? 0xCB00_0000u : 0x4B00_0000u) | ((uint)(shiftType & 3) << 22) | ((uint)m << 16) | ((uint)(shift & (is64 ? 63 : 31)) << 10) | ((uint)n << 5) | (uint)d);

    public void Cmp(bool is64, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0xEB00_0000u : 0x6B00_0000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)Arm64Reg.Xzr);

    public void And(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x8A00_0000u : 0x0A00_0000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void AndShifted(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, int shiftType, int shift)
        => EmitU32((is64 ? 0x8A00_0000u : 0x0A00_0000u) | ((uint)(shiftType & 3) << 22) | ((uint)m << 16) | ((uint)(shift & (is64 ? 63 : 31)) << 10) | ((uint)n << 5) | (uint)d);

    public void Orr(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0xAA00_0000u : 0x2A00_0000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void OrrShifted(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, int shiftType, int shift)
        => EmitU32((is64 ? 0xAA00_0000u : 0x2A00_0000u) | ((uint)(shiftType & 3) << 22) | ((uint)m << 16) | ((uint)(shift & (is64 ? 63 : 31)) << 10) | ((uint)n << 5) | (uint)d);

    public void Eor(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0xCA00_0000u : 0x4A00_0000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void EorShifted(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, int shiftType, int shift)
        => EmitU32((is64 ? 0xCA00_0000u : 0x4A00_0000u) | ((uint)(shiftType & 3) << 22) | ((uint)m << 16) | ((uint)(shift & (is64 ? 63 : 31)) << 10) | ((uint)n << 5) | (uint)d);

    public void Tst(bool is64, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0xEA00_0000u : 0x6A00_0000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)Arm64Reg.Xzr);

    public void Mul(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x9B00_7C00u : 0x1B00_7C00u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Smulh(Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32(0x9B40_7C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Umulh(Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32(0x9BC0_7C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Madd(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, Arm64Reg a)
        => EmitU32((is64 ? 0x9B00_0000u : 0x1B00_0000u) | ((uint)m << 16) | ((uint)a << 10) | ((uint)n << 5) | (uint)d);

    public void Msub(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, Arm64Reg a)
        => EmitU32((is64 ? 0x9B00_8000u : 0x1B00_8000u) | ((uint)m << 16) | ((uint)a << 10) | ((uint)n << 5) | (uint)d);

    public void Sdiv(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x9AC0_0C00u : 0x1AC0_0C00u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Udiv(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x9AC0_0800u : 0x1AC0_0800u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Lslv(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x9AC0_2000u : 0x1AC0_2000u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Lsrv(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x9AC0_2400u : 0x1AC0_2400u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Asrv(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m)
        => EmitU32((is64 ? 0x9AC0_2800u : 0x1AC0_2800u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void LslImm(bool is64, Arm64Reg d, Arm64Reg n, int shift)
    {
        int width = is64 ? 64 : 32;
        int s = shift & (width - 1);
        if (s == 0)
        {
            if (is64) Mov64(d, n); else Mov32(d, n);
            return;
        }
        uint immr = (uint)(width - s);
        uint imms = (uint)(width - 1 - s);
        EmitU32((is64 ? 0xD340_0000u : 0x5300_0000u) | (immr << 16) | (imms << 10) | ((uint)n << 5) | (uint)d);
    }

    public void LsrImm(bool is64, Arm64Reg d, Arm64Reg n, int shift)
    {
        int width = is64 ? 64 : 32;
        uint immr = (uint)(shift & (width - 1));
        uint imms = (uint)(width - 1);
        EmitU32((is64 ? 0xD340_0000u : 0x5300_0000u) | (immr << 16) | (imms << 10) | ((uint)n << 5) | (uint)d);
    }

    public void AsrImm(bool is64, Arm64Reg d, Arm64Reg n, int shift)
    {
        int width = is64 ? 64 : 32;
        uint immr = (uint)(shift & (width - 1));
        uint imms = (uint)(width - 1);
        EmitU32((is64 ? 0x9340_0000u : 0x1300_0000u) | (immr << 16) | (imms << 10) | ((uint)n << 5) | (uint)d);
    }

    public void Sxtw(Arm64Reg d, Arm64Reg n)
        => EmitU32(0x9340_7C00u | ((uint)n << 5) | (uint)d);

    public void Cset(Arm64Reg d, Arm64Cond cond)
    {
        uint invCond = (uint)cond ^ 1u;
        EmitU32(0x1A9F_07E0u | (invCond << 12) | (uint)d); // CSINC Wd, WZR, WZR, invert(cond)
    }

    public void Csel(bool is64, Arm64Reg d, Arm64Reg n, Arm64Reg m, Arm64Cond cond)
        => EmitU32((is64 ? 0x9A80_0000u : 0x1A80_0000u) | ((uint)m << 16) | ((uint)cond << 12) | ((uint)n << 5) | (uint)d);

    public void Clz(bool is64, Arm64Reg d, Arm64Reg n)
        => EmitU32((is64 ? 0xDAC0_1000u : 0x5AC0_1000u) | ((uint)n << 5) | (uint)d);

    public void Rbit(bool is64, Arm64Reg d, Arm64Reg n)
        => EmitU32((is64 ? 0xDAC0_0000u : 0x5AC0_0000u) | ((uint)n << 5) | (uint)d);

    // --- Single-precision Floating-Point (F32) ---

    public void FmovF32(Arm64FpReg d, Arm64FpReg n)
    {
        if (d == n) return;
        EmitU32(0x1E20_4000u | ((uint)n << 5) | (uint)d);
    }

    public void FmovF32FromGpr32(Arm64FpReg d, Arm64Reg n) => EmitU32(0x1E27_0000u | ((uint)n << 5) | (uint)d);
    public void FmovGpr32FromF32(Arm64Reg d, Arm64FpReg n) => EmitU32(0x1E26_0000u | ((uint)n << 5) | (uint)d);

    public void FaddF32(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E20_2800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void FsubF32(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E20_3800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void FmulF32(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E20_0800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void FdivF32(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E20_1800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void FnegF32(Arm64FpReg d, Arm64FpReg n)   => EmitU32(0x1E21_4000u | ((uint)n << 5) | (uint)d);
    public void FabsF32(Arm64FpReg d, Arm64FpReg n)   => EmitU32(0x1E20_C000u | ((uint)n << 5) | (uint)d);
    public void FsqrtF32(Arm64FpReg d, Arm64FpReg n)  => EmitU32(0x1E21_C000u | ((uint)n << 5) | (uint)d);
    public void FrintmF32(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x1E25_4000u | ((uint)n << 5) | (uint)d);
    public void FrintpF32(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x1E24_C000u | ((uint)n << 5) | (uint)d);

    public void FcmpF32(Arm64FpReg n, Arm64FpReg m)   => EmitU32(0x1E20_2000u | ((uint)m << 16) | ((uint)n << 5));

    public void FcselF32(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m, Arm64Cond cond)
        => EmitU32(0x1E20_0C00u | ((uint)m << 16) | ((uint)cond << 12) | ((uint)n << 5) | (uint)d);

    public void FmaddF32(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m, Arm64FpReg a)
        => EmitU32(0x1F00_0000u | ((uint)m << 16) | ((uint)a << 10) | ((uint)n << 5) | (uint)d);

    public void ScvtfF32(bool is64, Arm64FpReg d, Arm64Reg n)
        => EmitU32((is64 ? 0x9E22_0000u : 0x1E22_0000u) | ((uint)n << 5) | (uint)d);

    public void FcvtzsF32(bool is64, Arm64Reg d, Arm64FpReg n)
        => EmitU32((is64 ? 0x9E38_0000u : 0x1E38_0000u) | ((uint)n << 5) | (uint)d);

    public void FcvtF32ToF64(Arm64FpReg d, Arm64FpReg n)
        => EmitU32(0x1E22_C000u | ((uint)n << 5) | (uint)d);

    public void FcvtF64ToF32(Arm64FpReg d, Arm64FpReg n)
        => EmitU32(0x1E62_4000u | ((uint)n << 5) | (uint)d);

    // --- Double-precision Floating-Point (F64) ---

    public void Fmov(Arm64FpReg d, Arm64FpReg n)
    {
        if (d == n) return;
        EmitU32(0x1E60_4000u | ((uint)n << 5) | (uint)d);
    }

    public void FmovFromGpr(Arm64FpReg d, Arm64Reg n) => EmitU32(0x9E67_0000u | ((uint)n << 5) | (uint)d);
    public void FmovToGpr(Arm64Reg d, Arm64FpReg n)   => EmitU32(0x9E66_0000u | ((uint)n << 5) | (uint)d);

    public void Fadd(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E60_2800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void Fsub(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E60_3800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void Fmul(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E60_0800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void Fdiv(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x1E60_1800u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void Fneg(Arm64FpReg d, Arm64FpReg n)   => EmitU32(0x1E61_4000u | ((uint)n << 5) | (uint)d);
    public void Fabs(Arm64FpReg d, Arm64FpReg n)   => EmitU32(0x1E60_C000u | ((uint)n << 5) | (uint)d);
    public void Fsqrt(Arm64FpReg d, Arm64FpReg n)  => EmitU32(0x1E61_C000u | ((uint)n << 5) | (uint)d);
    public void Frintm(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x1E65_4000u | ((uint)n << 5) | (uint)d); // Floor
    public void Frintp(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x1E64_C000u | ((uint)n << 5) | (uint)d); // Ceil

    public void Fcmp(Arm64FpReg n, Arm64FpReg m)   => EmitU32(0x1E60_2000u | ((uint)m << 16) | ((uint)n << 5));

    public void Fcsel(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m, Arm64Cond cond)
        => EmitU32(0x1E60_0C00u | ((uint)m << 16) | ((uint)cond << 12) | ((uint)n << 5) | (uint)d);

    public void Fmadd(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m, Arm64FpReg a)
        => EmitU32(0x1F40_0000u | ((uint)m << 16) | ((uint)a << 10) | ((uint)n << 5) | (uint)d);

    public void Scvtf(bool is64, Arm64FpReg d, Arm64Reg n)
        => EmitU32((is64 ? 0x9E62_0000u : 0x1E62_0000u) | ((uint)n << 5) | (uint)d);

    public void Fcvtzs(bool is64, Arm64Reg d, Arm64FpReg n)
        => EmitU32((is64 ? 0x9E78_0000u : 0x1E78_0000u) | ((uint)n << 5) | (uint)d);

    // --- ARMv8.0-A NEON 128-bit / 64-bit SIMD (for Popcnt, Arm64ScanStubs, and Arm64BatchSimdCompiler) ---

    public void NeonCnt8B(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x0E20_5800u | ((uint)n << 5) | (uint)d);
    public void NeonAddv8B(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x0E31_B800u | ((uint)n << 5) | (uint)d);

    public void NeonDup16BFromGpr(Arm64FpReg d, Arm64Reg n) => EmitU32(0x4E01_0C00u | ((uint)n << 5) | (uint)d);
    public void NeonDup8HFromGpr(Arm64FpReg d, Arm64Reg n)  => EmitU32(0x4E02_0C00u | ((uint)n << 5) | (uint)d);
    public void NeonDup4SFromScalar(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x4E04_0400u | ((uint)n << 5) | (uint)d);
    public void NeonDup2DFromScalar(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x4E08_0400u | ((uint)n << 5) | (uint)d);

    public void NeonTbl8B(Arm64FpReg d, Arm64FpReg tbl16B, Arm64FpReg idx8B)
        => EmitU32(0x0E00_0000u | ((uint)idx8B << 16) | ((uint)tbl16B << 5) | (uint)d);

    public void NeonTbl16B(Arm64FpReg d, Arm64FpReg tbl16B, Arm64FpReg idx16B)
        => EmitU32(0x4E00_0000u | ((uint)idx16B << 16) | ((uint)tbl16B << 5) | (uint)d);

    public void NeonXtn8B(Arm64FpReg d, Arm64FpReg n)   => EmitU32(0x0E21_2800u | ((uint)n << 5) | (uint)d);
    public void NeonUqxtn8B(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x2E21_4800u | ((uint)n << 5) | (uint)d);
    public void NeonUqxtn2_16B(Arm64FpReg d, Arm64FpReg n) => EmitU32(0x6E21_4800u | ((uint)n << 5) | (uint)d);
    public void NeonNot8B(Arm64FpReg d, Arm64FpReg n)   => EmitU32(0x2E20_5800u | ((uint)n << 5) | (uint)d);
    public void NeonNot16B(Arm64FpReg d, Arm64FpReg n)  => EmitU32(0x6E20_5800u | ((uint)n << 5) | (uint)d);

    public void NeonUshr8B(Arm64FpReg d, Arm64FpReg n, int shift)
        => EmitU32(0x2F00_0400u | ((uint)(16 - shift) << 16) | ((uint)n << 5) | (uint)d);

    public void NeonUshr16B(Arm64FpReg d, Arm64FpReg n, int shift)
        => EmitU32(0x6F00_0400u | ((uint)(16 - shift) << 16) | ((uint)n << 5) | (uint)d);

    public void NeonShrn8B(Arm64FpReg d, Arm64FpReg n, int shift)
        => EmitU32(0x0F00_8400u | ((uint)(16 - shift) << 16) | ((uint)n << 5) | (uint)d);

    public void NeonAnd8B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)  => EmitU32(0x0E20_1C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonAnd16B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x4E20_1C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonBic16B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x4E60_1C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonOrr16B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x4EA0_1C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonEor16B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x6E20_1C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonBsl16B(Arm64FpReg d, Arm64FpReg trueSrc, Arm64FpReg falseSrc)
        => EmitU32(0x6E60_1C00u | ((uint)falseSrc << 16) | ((uint)trueSrc << 5) | (uint)d);

    public void NeonSub8H(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)   => EmitU32(0x6E60_8400u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonCmeq16B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x6E20_8C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonCmeq8H(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)  => EmitU32(0x6E60_8C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonCmtst8B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x0E20_8C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonCmtst16B(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m) => EmitU32(0x4E20_8C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonCmhi8H(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)  => EmitU32(0x6E60_3400u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonCmhs8H(Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)  => EmitU32(0x6E60_3C00u | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    // Packed NEON 4xF32 (4S) & 2xF64 (2D)
    public void NeonMov16B(Arm64FpReg d, Arm64FpReg n) { if (d != n) NeonOrr16B(d, n, n); }

    public void NeonFadd(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x4E60_D400u : 0x4E20_D400u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonFsub(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x4EE0_D400u : 0x4EA0_D400u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonFmul(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x6E60_DC00u : 0x6E20_DC00u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonFdiv(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x6E60_FC00u : 0x6E20_FC00u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonFmla(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x4E60_CC00u : 0x4E20_CC00u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void NeonFcmeq(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x4E60_E400u : 0x4E20_E400u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonFcmge(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x6E60_E400u : 0x6E20_E400u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);
    public void NeonFcmgt(bool isF64, Arm64FpReg d, Arm64FpReg n, Arm64FpReg m)
        => EmitU32((isF64 ? 0x6EE0_E400u : 0x6EA0_E400u) | ((uint)m << 16) | ((uint)n << 5) | (uint)d);

    public void NeonFabs(bool isF64, Arm64FpReg d, Arm64FpReg n)   => EmitU32((isF64 ? 0x4EE0_F800u : 0x4EA0_F800u) | ((uint)n << 5) | (uint)d);
    public void NeonFneg(bool isF64, Arm64FpReg d, Arm64FpReg n)   => EmitU32((isF64 ? 0x6EE0_F800u : 0x6EA0_F800u) | ((uint)n << 5) | (uint)d);
    public void NeonFsqrt(bool isF64, Arm64FpReg d, Arm64FpReg n)  => EmitU32((isF64 ? 0x6EE1_F800u : 0x6EA1_F800u) | ((uint)n << 5) | (uint)d);
    public void NeonFrintm(bool isF64, Arm64FpReg d, Arm64FpReg n) => EmitU32((isF64 ? 0x4E61_9800u : 0x4E21_9800u) | ((uint)n << 5) | (uint)d);
    public void NeonFrintp(bool isF64, Arm64FpReg d, Arm64FpReg n) => EmitU32((isF64 ? 0x4EE1_8800u : 0x4EA1_8800u) | ((uint)n << 5) | (uint)d);
}
