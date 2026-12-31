using System.Buffers;
using System.Buffers.Binary;

namespace MicroJit.Backends.X64;

internal enum X64Reg : byte
{
    Rax = 0,
    Rcx = 1,
    Rdx = 2,
    Rbx = 3,
    Rsp = 4,
    Rbp = 5,
    Rsi = 6,
    Rdi = 7,
    R8 = 8,
    R9 = 9,
    R10 = 10,
    R11 = 11,
    R12 = 12,
    R13 = 13,
    R14 = 14,
    R15 = 15,
}

internal enum X64Xmm : byte
{
    Xmm0 = 0,
    Xmm1 = 1,
    Xmm2 = 2,
    Xmm3 = 3,
    Xmm4 = 4,
    Xmm5 = 5,
    Xmm6 = 6,
    Xmm7 = 7,
    Xmm8 = 8,
    Xmm9 = 9,
    Xmm10 = 10,
    Xmm11 = 11,
    Xmm12 = 12,
    Xmm13 = 13,
    Xmm14 = 14,
    Xmm15 = 15,
}

internal enum X64Cond : byte
{
    O = 0x0,
    NO = 0x1,
    B = 0x2,   // Below (unsigned <) / CF=1
    AE = 0x3,  // Above or Equal (unsigned >=) / CF=0
    E = 0x4,   // Equal / ZF=1
    NE = 0x5,  // Not Equal / ZF=0
    BE = 0x6,  // Below or Equal (unsigned <=)
    A = 0x7,   // Above (unsigned >)
    S = 0x8,
    NS = 0x9,
    P = 0xA,   // Parity (NaN in UCOMISD)
    NP = 0xB,  // No Parity
    L = 0xC,   // Signed <
    GE = 0xD,  // Signed >=
    LE = 0xE,  // Signed <=
    G = 0xF,   // Signed >
}

/// <summary>
/// Minimal, self-contained pure C# x86-64 machine-code assembler emitting into a managed byte buffer.
/// Handles REX prefixes, SIB bytes for RSP/R12, disp8 for RBP/R13, and label relocations automatically.
/// </summary>
internal sealed class X64Assembler : IDisposable
{
    private struct LabelEntry
    {
        public int Offset;
        public bool Referenced;
    }

    private readonly struct Rel32Fixup
    {
        public readonly int PatchOffset;
        public readonly int LabelId;
        public readonly int RelOriginOffset;

        public Rel32Fixup(int patchOffset, int labelId, int relOriginOffset)
        {
            PatchOffset = patchOffset;
            LabelId = labelId;
            RelOriginOffset = relOriginOffset;
        }
    }

    private byte[] _buf;
    private int _pos;

    private LabelEntry[] _labels;
    private int _labelCount;
    private Rel32Fixup[] _rel32Fixups;
    private int _fixupCount;

    public X64Assembler(int initialCapacity = 1024)
    {
        _buf = new byte[Math.Max(64, initialCapacity)];
        _labels = ArrayPool<LabelEntry>.Shared.Rent(32);
        _rel32Fixups = ArrayPool<Rel32Fixup>.Shared.Rent(64);
    }

    public void Dispose()
    {
        if (_labels.Length > 0)
        {
            ArrayPool<LabelEntry>.Shared.Return(_labels, clearArray: false);
            _labels = Array.Empty<LabelEntry>();
            _labelCount = 0;
        }
        if (_rel32Fixups.Length > 0)
        {
            ArrayPool<Rel32Fixup>.Shared.Return(_rel32Fixups, clearArray: false);
            _rel32Fixups = Array.Empty<Rel32Fixup>();
            _fixupCount = 0;
        }
    }

    public byte[] Buffer => _buf;

    public int Position => _pos;

    public ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _pos);

    public byte[] ToArray() => _buf.AsSpan(0, _pos).ToArray();

    private void Ensure(int extra)
    {
        if (_pos + extra <= _buf.Length) return;
        int newSize = Math.Max(_buf.Length * 2, _pos + extra);
        Array.Resize(ref _buf, newSize);
    }

    public void Emit8(byte b) { Ensure(1); _buf[_pos++] = b; }
    public void Emit16(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_pos, 2), v); _pos += 2; }
    public void Emit32(int v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_pos, 4), v); _pos += 4; }
    public void Emit64(long v) { Ensure(8); BinaryPrimitives.WriteInt64LittleEndian(_buf.AsSpan(_pos, 8), v); _pos += 8; }

    public void Align(int alignment, byte padByte = 0x90)
    {
        int rem = _pos % alignment;
        if (rem == 0) return;
        int pad = alignment - rem;
        Ensure(pad);
        _buf.AsSpan(_pos, pad).Fill(padByte);
        _pos += pad;
    }

    // --- Labels & Fixups ---

    public int CreateLabel()
    {
        int id = _labelCount++;
        if (id == _labels.Length)
        {
            var next = ArrayPool<LabelEntry>.Shared.Rent(_labels.Length * 2);
            Array.Copy(_labels, next, id);
            ArrayPool<LabelEntry>.Shared.Return(_labels, clearArray: false);
            _labels = next;
        }
        _labels[id] = new LabelEntry { Offset = -1, Referenced = false };
        return id;
    }

    public void BindLabel(int labelId)
    {
        _labels[labelId].Offset = _pos;
    }

    public bool IsLabelReferenced(int labelId) => _labels[labelId].Referenced;

    private void AddRel32Fixup(int patchOff, int labelId, int originOff)
    {
        _labels[labelId].Referenced = true;
        int idx = _fixupCount++;
        if (idx == _rel32Fixups.Length)
        {
            var next = ArrayPool<Rel32Fixup>.Shared.Rent(_rel32Fixups.Length * 2);
            Array.Copy(_rel32Fixups, next, idx);
            ArrayPool<Rel32Fixup>.Shared.Return(_rel32Fixups, clearArray: false);
            _rel32Fixups = next;
        }
        _rel32Fixups[idx] = new Rel32Fixup(patchOff, labelId, originOff);
    }

    public void PatchAllLabels()
    {
        for (int i = 0; i < _fixupCount; i++)
        {
            ref readonly var fix = ref _rel32Fixups[i];
            int target = _labels[fix.LabelId].Offset;
            if (target < 0)
                throw new InvalidOperationException($"Unbound x64 label {fix.LabelId}.");
            int rel = target - fix.RelOriginOffset;
            BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(fix.PatchOffset, 4), rel);
        }
        _fixupCount = 0;
    }

    // --- REX & ModRM helpers ---

    private void EmitRex(bool w, int reg, int index, int rm, bool force = false)
    {
        byte rex = 0x40;
        if (w) rex |= 0x08;
        if ((reg & 8) != 0) rex |= 0x04;
        if ((index & 8) != 0) rex |= 0x02;
        if ((rm & 8) != 0) rex |= 0x01;
        if (rex != 0x40 || force)
            Emit8(rex);
    }

    private void EmitModRmReg(int regField, int rmReg)
    {
        Emit8((byte)(0xC0 | ((regField & 7) << 3) | (rmReg & 7)));
    }

    private void EmitModRmMem(int regField, X64Reg baseReg, int disp)
    {
        int r = regField & 7;
        int b = (int)baseReg & 7;

        byte mod;
        if (disp == 0 && b != 5) // RBP/R13 require disp8 even when disp==0
            mod = 0x00;
        else if (disp >= -128 && disp <= 127)
            mod = 0x40;
        else
            mod = 0x80;

        Emit8((byte)(mod | (r << 3) | b));
        if (b == 4) // RSP/R12 require SIB byte
            Emit8(0x24);

        if (mod == 0x40)
            Emit8((byte)(sbyte)disp);
        else if (mod == 0x80)
            Emit32(disp);
    }

    private void EmitModRmSib(int regField, X64Reg baseReg, X64Reg indexReg, int scaleShift, int disp)
    {
        // indexReg cannot be RSP (4)
        int r = regField & 7;
        int b = (int)baseReg & 7;
        int idx = (int)indexReg & 7;

        byte mod;
        if (disp == 0 && b != 5)
            mod = 0x00;
        else if (disp >= -128 && disp <= 127)
            mod = 0x40;
        else
            mod = 0x80;

        Emit8((byte)(mod | (r << 3) | 4)); // rm=4 indicates SIB follows
        Emit8((byte)((scaleShift << 6) | (idx << 3) | b));

        if (mod == 0x40)
            Emit8((byte)(sbyte)disp);
        else if (mod == 0x80)
            Emit32(disp);
    }

    // --- Stack & Prologue/Epilogue ---

    public void Push(X64Reg reg)
    {
        if ((int)reg >= 8) Emit8(0x41);
        Emit8((byte)(0x50 + ((int)reg & 7)));
    }

    public void Pop(X64Reg reg)
    {
        if ((int)reg >= 8) Emit8(0x41);
        Emit8((byte)(0x58 + ((int)reg & 7)));
    }

    public void Ret() => Emit8(0xC3);
    public void Nop() => Emit8(0x90);

    // --- Moves & Loads/Stores ---

    public void Mov64(X64Reg dst, X64Reg src)
    {
        if (dst == src) return;
        EmitRex(true, (int)src, 0, (int)dst);
        Emit8(0x89);
        EmitModRmReg((int)src, (int)dst);
    }

    public void Mov32(X64Reg dst, X64Reg src)
    {
        EmitRex(false, (int)src, 0, (int)dst);
        Emit8(0x89);
        EmitModRmReg((int)src, (int)dst);
    }

    public void MovImm32(X64Reg dst, int imm)
    {
        if (imm == 0)
        {
            Xor32(dst, dst);
            return;
        }
        EmitRex(false, 0, 0, (int)dst);
        Emit8((byte)(0xB8 + ((int)dst & 7)));
        Emit32(imm);
    }

    public void MovImm64(X64Reg dst, long imm)
    {
        if (imm == 0)
        {
            Xor32(dst, dst);
            return;
        }
        if (imm > 0 && imm <= uint.MaxValue)
        {
            EmitRex(false, 0, 0, (int)dst);
            Emit8((byte)(0xB8 + ((int)dst & 7)));
            Emit32((int)imm);
            return;
        }
        if (imm >= int.MinValue && imm <= int.MaxValue)
        {
            // mov r/m64, sign-extended imm32
            EmitRex(true, 0, 0, (int)dst);
            Emit8(0xC7);
            EmitModRmReg(0, (int)dst);
            Emit32((int)imm);
            return;
        }
        EmitRex(true, 0, 0, (int)dst);
        Emit8((byte)(0xB8 + ((int)dst & 7)));
        Emit64(imm);
    }

    public void MovLoad64(X64Reg dst, X64Reg baseReg, int disp = 0)
    {
        EmitRex(true, (int)dst, 0, (int)baseReg);
        Emit8(0x8B);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovLoad32(X64Reg dst, X64Reg baseReg, int disp = 0)
    {
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x8B);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovLoadS32To64(X64Reg dst, X64Reg baseReg, int disp = 0)
    {
        EmitRex(true, (int)dst, 0, (int)baseReg);
        Emit8(0x63);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovLoadU8(X64Reg dst, X64Reg baseReg, int disp = 0)
    {
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0xB6);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovLoadU16(X64Reg dst, X64Reg baseReg, int disp = 0)
    {
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0xB7);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovStore64(X64Reg baseReg, int disp, X64Reg src)
    {
        EmitRex(true, (int)src, 0, (int)baseReg);
        Emit8(0x89);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void MovStore32(X64Reg baseReg, int disp, X64Reg src)
    {
        EmitRex(false, (int)src, 0, (int)baseReg);
        Emit8(0x89);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void MovStore16(X64Reg baseReg, int disp, X64Reg src)
    {
        Emit8(0x66);
        EmitRex(false, (int)src, 0, (int)baseReg);
        Emit8(0x89);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void MovStore8(X64Reg baseReg, int disp, X64Reg src)
    {
        bool forceRex = (int)src >= 4; // SPL/BPL/SIL/DIL require REX
        EmitRex(false, (int)src, 0, (int)baseReg, force: forceRex);
        Emit8(0x88);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void MovStoreMemImm32(X64Reg baseReg, int disp, int imm)
    {
        EmitRex(false, 0, 0, (int)baseReg);
        Emit8(0xC7);
        EmitModRmMem(0, baseReg, disp);
        Emit32(imm);
    }

    public void MovLoadS32Sib(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int scaleShift, int disp = 0)
    {
        EmitRex(true, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x63);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void MovLoadU8Sib(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        EmitRex(false, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x0F);
        Emit8(0xB6);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void MovLoadU16Sib(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        EmitRex(false, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x0F);
        Emit8(0xB7);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void MovLoad32Sib(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        EmitRex(false, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x8B);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void MovLoad64Sib(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        EmitRex(true, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x8B);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void MovStore8Sib(X64Reg baseReg, X64Reg indexReg, X64Reg src, int scaleShift = 0, int disp = 0)
    {
        bool forceRex = (int)src >= 4; // SPL/BPL/SIL/DIL require REX
        EmitRex(false, (int)src, (int)indexReg, (int)baseReg, force: forceRex);
        Emit8(0x88);
        EmitModRmSib((int)src, baseReg, indexReg, scaleShift, disp);
    }

    public void MovStore16Sib(X64Reg baseReg, X64Reg indexReg, X64Reg src, int scaleShift = 0, int disp = 0)
    {
        Emit8(0x66);
        EmitRex(false, (int)src, (int)indexReg, (int)baseReg);
        Emit8(0x89);
        EmitModRmSib((int)src, baseReg, indexReg, scaleShift, disp);
    }

    public void MovStore32Sib(X64Reg baseReg, X64Reg indexReg, X64Reg src, int scaleShift = 0, int disp = 0)
    {
        EmitRex(false, (int)src, (int)indexReg, (int)baseReg);
        Emit8(0x89);
        EmitModRmSib((int)src, baseReg, indexReg, scaleShift, disp);
    }

    public void MovStore64Sib(X64Reg baseReg, X64Reg indexReg, X64Reg src, int scaleShift = 0, int disp = 0)
    {
        EmitRex(true, (int)src, (int)indexReg, (int)baseReg);
        Emit8(0x89);
        EmitModRmSib((int)src, baseReg, indexReg, scaleShift, disp);
    }

    public void Lea(X64Reg dst, X64Reg baseReg, int disp)
    {
        EmitRex(true, (int)dst, 0, (int)baseReg);
        Emit8(0x8D);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void Lea32(X64Reg dst, X64Reg baseReg, int disp)
    {
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x8D);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void LeaSib(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        EmitRex(true, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x8D);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void Lea32Sib(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        EmitRex(false, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x8D);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void LeaRipLabel(X64Reg dst, int labelId)
    {
        EmitRex(true, (int)dst, 0, 0);
        Emit8(0x8D);
        Emit8((byte)((((int)dst & 7) << 3) | 5)); // [RIP + rel32]
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void Movsxd(X64Reg dst, X64Reg src)
    {
        EmitRex(true, (int)dst, 0, (int)src);
        Emit8(0x63);
        EmitModRmReg((int)dst, (int)src);
    }

    // --- Integer ALU ---

    public void Add64(X64Reg dst, X64Reg src) { EmitRex(true, (int)src, 0, (int)dst); Emit8(0x01); EmitModRmReg((int)src, (int)dst); }
    public void Sub64(X64Reg dst, X64Reg src) { EmitRex(true, (int)src, 0, (int)dst); Emit8(0x29); EmitModRmReg((int)src, (int)dst); }
    public void And64(X64Reg dst, X64Reg src) { EmitRex(true, (int)src, 0, (int)dst); Emit8(0x21); EmitModRmReg((int)src, (int)dst); }
    public void Or64(X64Reg dst, X64Reg src)  { EmitRex(true, (int)src, 0, (int)dst); Emit8(0x09); EmitModRmReg((int)src, (int)dst); }
    public void Xor64(X64Reg dst, X64Reg src) { EmitRex(true, (int)src, 0, (int)dst); Emit8(0x31); EmitModRmReg((int)src, (int)dst); }
    public void Cmp64(X64Reg a, X64Reg b)     { EmitRex(true, (int)b, 0, (int)a); Emit8(0x39); EmitModRmReg((int)b, (int)a); }
    public void Test64(X64Reg a, X64Reg b)    { EmitRex(true, (int)b, 0, (int)a); Emit8(0x85); EmitModRmReg((int)b, (int)a); }
    public void Imul64(X64Reg dst, X64Reg src){ EmitRex(true, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xAF); EmitModRmReg((int)dst, (int)src); }
    public void Neg64(X64Reg reg)             { EmitRex(true, 0, 0, (int)reg); Emit8(0xF7); EmitModRmReg(3, (int)reg); }

    public void Add32(X64Reg dst, X64Reg src) { EmitRex(false, (int)src, 0, (int)dst); Emit8(0x01); EmitModRmReg((int)src, (int)dst); }
    public void Sub32(X64Reg dst, X64Reg src) { EmitRex(false, (int)src, 0, (int)dst); Emit8(0x29); EmitModRmReg((int)src, (int)dst); }
    public void And32(X64Reg dst, X64Reg src) { EmitRex(false, (int)src, 0, (int)dst); Emit8(0x21); EmitModRmReg((int)src, (int)dst); }
    public void Or32(X64Reg dst, X64Reg src)  { EmitRex(false, (int)src, 0, (int)dst); Emit8(0x09); EmitModRmReg((int)src, (int)dst); }
    public void Xor32(X64Reg dst, X64Reg src) { EmitRex(false, (int)src, 0, (int)dst); Emit8(0x31); EmitModRmReg((int)src, (int)dst); }
    public void Cmp32(X64Reg a, X64Reg b)     { EmitRex(false, (int)b, 0, (int)a); Emit8(0x39); EmitModRmReg((int)b, (int)a); }
    public void Test32(X64Reg a, X64Reg b)    { EmitRex(false, (int)b, 0, (int)a); Emit8(0x85); EmitModRmReg((int)b, (int)a); }
    public void Imul32(X64Reg dst, X64Reg src){ EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xAF); EmitModRmReg((int)dst, (int)src); }
    public void Neg32(X64Reg reg)             { EmitRex(false, 0, 0, (int)reg); Emit8(0xF7); EmitModRmReg(3, (int)reg); }

    public void ImulImm32(X64Reg dst, X64Reg src, int imm) => ImulImm(false, dst, src, imm);
    public void ImulImm64(X64Reg dst, X64Reg src, int imm) => ImulImm(true, dst, src, imm);

    private void ImulImm(bool is64, X64Reg dst, X64Reg src, int imm)
    {
        EmitRex(is64, (int)dst, 0, (int)src);
        if (imm >= -128 && imm <= 127)
        {
            Emit8(0x6B);
            EmitModRmReg((int)dst, (int)src);
            Emit8((byte)(sbyte)imm);
        }
        else
        {
            Emit8(0x69);
            EmitModRmReg((int)dst, (int)src);
            Emit32(imm);
        }
    }

    public void AddImm64(X64Reg dst, int imm) => AluImm(true, 0, dst, imm);
    public void OrImm64(X64Reg dst, int imm)  => AluImm(true, 1, dst, imm);
    public void AndImm64(X64Reg dst, int imm) => AluImm(true, 4, dst, imm);
    public void SubImm64(X64Reg dst, int imm) => AluImm(true, 5, dst, imm);
    public void XorImm64(X64Reg dst, int imm) => AluImm(true, 6, dst, imm);
    public void CmpImm64(X64Reg dst, int imm) => AluImm(true, 7, dst, imm);
    public void AddImm32(X64Reg dst, int imm) => AluImm(false, 0, dst, imm);
    public void OrImm32(X64Reg dst, int imm)  => AluImm(false, 1, dst, imm);
    public void SubImm32(X64Reg dst, int imm) => AluImm(false, 5, dst, imm);
    public void CmpImm32(X64Reg dst, int imm) => AluImm(false, 7, dst, imm);

    private void AluImm(bool is64, int ext, X64Reg dst, int imm)
    {
        EmitRex(is64, 0, 0, (int)dst);
        if (imm >= -128 && imm <= 127)
        {
            Emit8(0x83);
            EmitModRmReg(ext, (int)dst);
            Emit8((byte)(sbyte)imm);
        }
        else
        {
            Emit8(0x81);
            EmitModRmReg(ext, (int)dst);
            Emit32(imm);
        }
    }

    public void TestImm32(X64Reg reg, int imm)
    {
        EmitRex(false, 0, 0, (int)reg);
        Emit8(0xF7);
        EmitModRmReg(0, (int)reg);
        Emit32(imm);
    }

    public void TestMem8Imm(X64Reg baseReg, int disp, byte imm)
    {
        EmitRex(false, 0, 0, (int)baseReg);
        Emit8(0xF6);
        EmitModRmMem(0, baseReg, disp);
        Emit8(imm);
    }

    /// <summary>
    /// Subtracts <paramref name="bytes"/> from <see cref="X64Reg.Rsp"/>, emitting inline Windows 4 KB
    /// stack guard-page probes (<c>__chkstk</c> equivalent) whenever <paramref name="isWindows"/> is true
    /// and <paramref name="bytes"/> is at least one 4 KB page so large stack frames never skip a guard page.
    /// Clobbers <paramref name="scratch"/> (default <see cref="X64Reg.R11"/>) and flags only when probing.
    /// </summary>
    public void SubRsp(int bytes, bool isWindows, X64Reg scratch = X64Reg.R11)
    {
        if (bytes <= 0)
            return;

        if (!isWindows || bytes < 4096)
        {
            SubImm64(X64Reg.Rsp, bytes);
            return;
        }

        const int pageSize = 4096;
        int pages = bytes / pageSize;
        int rem = bytes % pageSize;

        if (pages <= 3)
        {
            for (int p = 0; p < pages; p++)
            {
                SubImm64(X64Reg.Rsp, pageSize);
                TestMem8Imm(X64Reg.Rsp, 0, 0);
            }
        }
        else
        {
            MovImm32(scratch, pages);
            int lblProbe = CreateLabel();
            BindLabel(lblProbe);
            SubImm64(X64Reg.Rsp, pageSize);
            TestMem8Imm(X64Reg.Rsp, 0, 0);
            SubImm32(scratch, 1);
            Jcc(X64Cond.NE, lblProbe);
        }

        if (rem > 0)
        {
            SubImm64(X64Reg.Rsp, rem);
            TestMem8Imm(X64Reg.Rsp, 0, 0);
        }
    }

    public void SubMem64Imm(X64Reg baseReg, int disp, int imm)
    {
        EmitRex(true, 0, 0, (int)baseReg);
        if (imm >= -128 && imm <= 127)
        {
            Emit8(0x83);
            EmitModRmMem(5, baseReg, disp);
            Emit8((byte)(sbyte)imm);
        }
        else
        {
            Emit8(0x81);
            EmitModRmMem(5, baseReg, disp);
            Emit32(imm);
        }
    }

    public void AddMem32Imm(X64Reg baseReg, int disp, int imm)
    {
        EmitRex(false, 0, 0, (int)baseReg);
        Emit8(0x83);
        EmitModRmMem(0, baseReg, disp);
        Emit8((byte)(sbyte)imm);
    }

    public void AddMem64Imm(X64Reg baseReg, int disp, int imm)
    {
        EmitRex(true, 0, 0, (int)baseReg);
        if (imm >= -128 && imm <= 127)
        {
            Emit8(0x83);
            EmitModRmMem(0, baseReg, disp);
            Emit8((byte)(sbyte)imm);
        }
        else
        {
            Emit8(0x81);
            EmitModRmMem(0, baseReg, disp);
            Emit32(imm);
        }
    }

    public void CmpMem32Imm(X64Reg baseReg, int disp, int imm)
    {
        EmitRex(false, 0, 0, (int)baseReg);
        if (imm >= -128 && imm <= 127)
        {
            Emit8(0x83);
            EmitModRmMem(7, baseReg, disp);
            Emit8((byte)(sbyte)imm);
        }
        else
        {
            Emit8(0x81);
            EmitModRmMem(7, baseReg, disp);
            Emit32(imm);
        }
    }

    public void CmpMem64Imm(X64Reg baseReg, int disp, int imm)
    {
        EmitRex(true, 0, 0, (int)baseReg);
        if (imm >= -128 && imm <= 127)
        {
            Emit8(0x83);
            EmitModRmMem(7, baseReg, disp);
            Emit8((byte)(sbyte)imm);
        }
        else
        {
            Emit8(0x81);
            EmitModRmMem(7, baseReg, disp);
            Emit32(imm);
        }
    }

    public void CmpMem64Reg(X64Reg baseReg, int disp, X64Reg reg)
    {
        EmitRex(true, (int)reg, 0, (int)baseReg);
        Emit8(0x39);
        EmitModRmMem((int)reg, baseReg, disp);
    }

    public void MovStoreMem64Imm32(X64Reg baseReg, int disp, int imm)
    {
        EmitRex(true, 0, 0, (int)baseReg);
        Emit8(0xC7);
        EmitModRmMem(0, baseReg, disp);
        Emit32(imm);
    }

    // --- Division & Shifts ---

    public void Cdq() => Emit8(0x99);
    public void Cqo() { Emit8(0x48); Emit8(0x99); }
    public void Idiv32(X64Reg divisor) { EmitRex(false, 0, 0, (int)divisor); Emit8(0xF7); EmitModRmReg(7, (int)divisor); }
    public void Idiv64(X64Reg divisor) { EmitRex(true, 0, 0, (int)divisor); Emit8(0xF7); EmitModRmReg(7, (int)divisor); }
    public void Div32(X64Reg divisor)  { EmitRex(false, 0, 0, (int)divisor); Emit8(0xF7); EmitModRmReg(6, (int)divisor); }
    public void Div64(X64Reg divisor)  { EmitRex(true, 0, 0, (int)divisor); Emit8(0xF7); EmitModRmReg(6, (int)divisor); }
    public void MulOne64(X64Reg src)   { EmitRex(true, 0, 0, (int)src); Emit8(0xF7); EmitModRmReg(4, (int)src); }
    public void ImulOne64(X64Reg src)  { EmitRex(true, 0, 0, (int)src); Emit8(0xF7); EmitModRmReg(5, (int)src); }

    public void Shl32Cl(X64Reg dst)  { EmitRex(false, 0, 0, (int)dst); Emit8(0xD3); EmitModRmReg(4, (int)dst); }
    public void Shr32Cl(X64Reg dst)  { EmitRex(false, 0, 0, (int)dst); Emit8(0xD3); EmitModRmReg(5, (int)dst); }
    public void Sar32Cl(X64Reg dst)  { EmitRex(false, 0, 0, (int)dst); Emit8(0xD3); EmitModRmReg(7, (int)dst); }
    public void Shl64Cl(X64Reg dst)  { EmitRex(true, 0, 0, (int)dst); Emit8(0xD3); EmitModRmReg(4, (int)dst); }
    public void Shr64Cl(X64Reg dst)  { EmitRex(true, 0, 0, (int)dst); Emit8(0xD3); EmitModRmReg(5, (int)dst); }
    public void Sar64Cl(X64Reg dst)  { EmitRex(true, 0, 0, (int)dst); Emit8(0xD3); EmitModRmReg(7, (int)dst); }

    public void Shl64Imm(X64Reg dst, byte shift) { EmitRex(true, 0, 0, (int)dst); Emit8(0xC1); EmitModRmReg(4, (int)dst); Emit8(shift); }
    public void Sar32Imm(X64Reg dst, byte shift) { EmitRex(false, 0, 0, (int)dst); Emit8(0xC1); EmitModRmReg(7, (int)dst); Emit8(shift); }
    public void Sar64Imm(X64Reg dst, byte shift) { EmitRex(true, 0, 0, (int)dst); Emit8(0xC1); EmitModRmReg(7, (int)dst); Emit8(shift); }

    // --- Setcc, Cmovcc, Bit-Manipulation & Zero-extend ---

    public void Setcc(X64Cond cond, X64Reg dst)
    {
        bool forceRex = (int)dst >= 4;
        EmitRex(false, 0, 0, (int)dst, force: forceRex);
        Emit8(0x0F);
        Emit8((byte)(0x90 + (byte)cond));
        EmitModRmReg(0, (int)dst);
    }

    public void Cmovcc32(X64Cond cond, X64Reg dst, X64Reg src)
    {
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8((byte)(0x40 + (byte)cond));
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cmovcc64(X64Cond cond, X64Reg dst, X64Reg src)
    {
        EmitRex(true, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8((byte)(0x40 + (byte)cond));
        EmitModRmReg((int)dst, (int)src);
    }

    public void Bsr32(X64Reg dst, X64Reg src) { EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xBD); EmitModRmReg((int)dst, (int)src); }
    public void Bsr64(X64Reg dst, X64Reg src) { EmitRex(true, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xBD); EmitModRmReg((int)dst, (int)src); }
    public void Bsf64(X64Reg dst, X64Reg src) { EmitRex(true, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xBC); EmitModRmReg((int)dst, (int)src); }
    public void Lzcnt32(X64Reg dst, X64Reg src) { Emit8(0xF3); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xBD); EmitModRmReg((int)dst, (int)src); }
    public void Lzcnt64(X64Reg dst, X64Reg src) { Emit8(0xF3); EmitRex(true, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xBD); EmitModRmReg((int)dst, (int)src); }
    public void Tzcnt32(X64Reg dst, X64Reg src) { Emit8(0xF3); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xBC); EmitModRmReg((int)dst, (int)src); }
    public void Tzcnt64(X64Reg dst, X64Reg src) { Emit8(0xF3); EmitRex(true, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xBC); EmitModRmReg((int)dst, (int)src); }
    public void Popcnt32(X64Reg dst, X64Reg src) { Emit8(0xF3); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xB8); EmitModRmReg((int)dst, (int)src); }
    public void Popcnt64(X64Reg dst, X64Reg src) { Emit8(0xF3); EmitRex(true, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xB8); EmitModRmReg((int)dst, (int)src); }

    public void Movzx8To32(X64Reg dst, X64Reg src)
    {
        bool forceRex = (int)src >= 4;
        EmitRex(false, (int)dst, 0, (int)src, force: forceRex);
        Emit8(0x0F);
        Emit8(0xB6);
        EmitModRmReg((int)dst, (int)src);
    }

    // --- Branches & Calls ---

    public bool EnableShortBranches { get; set; }

    public void Jmp(int labelId)
    {
        if (EnableShortBranches)
        {
            var entry = _labels[labelId];
            if (entry.Offset >= 0)
            {
                int rel8 = entry.Offset - (_pos + 2);
                if (rel8 >= sbyte.MinValue && rel8 <= sbyte.MaxValue)
                {
                    if (!entry.Referenced)
                    {
                        entry.Referenced = true;
                        _labels[labelId] = entry;
                    }
                    Emit8(0xEB);
                    Emit8((byte)(sbyte)rel8);
                    return;
                }
            }
        }
        Emit8(0xE9);
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void Jcc(X64Cond cond, int labelId)
    {
        if (EnableShortBranches)
        {
            var entry = _labels[labelId];
            if (entry.Offset >= 0)
            {
                int rel8 = entry.Offset - (_pos + 2);
                if (rel8 >= sbyte.MinValue && rel8 <= sbyte.MaxValue)
                {
                    if (!entry.Referenced)
                    {
                        entry.Referenced = true;
                        _labels[labelId] = entry;
                    }
                    Emit8((byte)(0x70 + (byte)cond));
                    Emit8((byte)(sbyte)rel8);
                    return;
                }
            }
        }
        Emit8(0x0F);
        Emit8((byte)(0x80 + (byte)cond));
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void CallLabel(int labelId)
    {
        Emit8(0xE8);
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void JmpReg(X64Reg reg)
    {
        EmitRex(false, 0, 0, (int)reg);
        Emit8(0xFF);
        EmitModRmReg(4, (int)reg);
    }

    public void JmpMem(X64Reg baseReg, int disp)
    {
        EmitRex(false, 0, 0, (int)baseReg);
        Emit8(0xFF);
        EmitModRmMem(4, baseReg, disp);
    }

    public void CallReg(X64Reg reg)
    {
        EmitRex(false, 0, 0, (int)reg);
        Emit8(0xFF);
        EmitModRmReg(2, (int)reg);
    }

    public void CallMem(X64Reg baseReg, int disp)
    {
        EmitRex(false, 0, 0, (int)baseReg);
        Emit8(0xFF);
        EmitModRmMem(2, baseReg, disp);
    }

    public void EmitLabelOffset32(int targetLabelId, int baseLabelId)
    {
        // Patched later in PatchJumpTables
        Emit32(0);
    }

    public void WriteInt32At(int offset, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(offset, 4), value);
    }

    public int GetLabelOffset(int labelId) => _labels[labelId].Offset;

    // --- SSE2 / SSE4.1 Scalar Double (F64) ---

    public void MovqXmmFromGpr(X64Xmm dst, X64Reg src)
    {
        Emit8(0x66);
        EmitRex(true, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x6E);
        EmitModRmReg((int)dst, (int)src);
    }

    public void MovqGprFromXmm(X64Reg dst, X64Xmm src)
    {
        Emit8(0x66);
        EmitRex(true, (int)src, 0, (int)dst);
        Emit8(0x0F);
        Emit8(0x7E);
        EmitModRmReg((int)src, (int)dst);
    }

    public void Movsd(X64Xmm dst, X64Xmm src)
    {
        if (dst == src) return;
        // Emit 128-bit MOVAPS (0F 28 /r) instead of 64-bit-merging MOVSD (F2 0F 10 /r)
        // to break false dependencies on dst[127:64] and enable 0-cycle move elimination.
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x28);
        EmitModRmReg((int)dst, (int)src);
    }

    public void MovsdLoad(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        Emit8(0xF2);
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x10);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovsdLoadSib(X64Xmm dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        Emit8(0xF2);
        EmitRex(false, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x10);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void MovsdStore(X64Reg baseReg, int disp, X64Xmm src)
    {
        Emit8(0xF2);
        EmitRex(false, (int)src, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x11);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void MovsdStoreSib(X64Reg baseReg, X64Reg indexReg, X64Xmm src, int scaleShift = 0, int disp = 0)
    {
        Emit8(0xF2);
        EmitRex(false, (int)src, (int)indexReg, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x11);
        EmitModRmSib((int)src, baseReg, indexReg, scaleShift, disp);
    }

    private void Sse2SdOp(byte op, X64Xmm dst, X64Xmm src)
    {
        Emit8(0xF2);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(op);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Addsd(X64Xmm dst, X64Xmm src) => Sse2SdOp(0x58, dst, src);
    public void Subsd(X64Xmm dst, X64Xmm src) => Sse2SdOp(0x5C, dst, src);
    public void Mulsd(X64Xmm dst, X64Xmm src) => Sse2SdOp(0x59, dst, src);
    public void Divsd(X64Xmm dst, X64Xmm src) => Sse2SdOp(0x5E, dst, src);

    public void Sqrtsd(X64Xmm dst, X64Xmm src)
    {
        if (dst != src) Xorps(dst, dst); // Break false partial-XMM dependency on dst[127:64]
        Sse2SdOp(0x51, dst, src);
    }

    public void Minsd(X64Xmm dst, X64Xmm src) => Sse2SdOp(0x5D, dst, src);
    public void Maxsd(X64Xmm dst, X64Xmm src) => Sse2SdOp(0x5F, dst, src);

    private void Sse2RipLabelOp(byte prefix, byte op, X64Xmm dst, int labelId)
    {
        Emit8(prefix);
        EmitRex(false, (int)dst, 0, 0);
        Emit8(0x0F);
        Emit8(op);
        Emit8((byte)(0x05 | (((int)dst & 7) << 3))); // mod=00, rm=101 -> [rip + disp32]
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void MovsdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF2, 0x10, dst, labelId);
    public void AddsdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF2, 0x58, dst, labelId);
    public void SubsdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF2, 0x5C, dst, labelId);
    public void MulsdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF2, 0x59, dst, labelId);
    public void DivsdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF2, 0x5E, dst, labelId);
    public void MinsdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF2, 0x5D, dst, labelId);
    public void MaxsdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF2, 0x5F, dst, labelId);
    public void AndpdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0x66, 0x54, dst, labelId);
    public void XorpdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0x66, 0x57, dst, labelId);
    public void UcomisdRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0x66, 0x2E, dst, labelId);

    public void Roundsd(X64Xmm dst, X64Xmm src, byte mode)
    {
        if (dst != src) Xorps(dst, dst); // Break false partial-XMM dependency on dst[127:64]
        // SSE4.1: 66 0F 3A 0B /r imm8 (mode 1 = Floor, mode 2 = Ceil)
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x3A);
        Emit8(0x0B);
        EmitModRmReg((int)dst, (int)src);
        Emit8(mode);
    }

    public void Ucomisd(X64Xmm a, X64Xmm b)
    {
        Emit8(0x66);
        EmitRex(false, (int)a, 0, (int)b);
        Emit8(0x0F);
        Emit8(0x2E);
        EmitModRmReg((int)a, (int)b);
    }

    public void Cvtsi2sd32(X64Xmm dst, X64Reg src)
    {
        Xorps(dst, dst); // Break false partial-XMM dependency on dst[127:64]
        Emit8(0xF2);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2A);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvtsi2sd64(X64Xmm dst, X64Reg src)
    {
        Xorps(dst, dst); // Break false partial-XMM dependency on dst[127:64]
        Emit8(0xF2);
        EmitRex(true, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2A);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvttsd2si32(X64Reg dst, X64Xmm src)
    {
        Emit8(0xF2);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2C);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvttsd2si64(X64Reg dst, X64Xmm src)
    {
        Emit8(0xF2);
        EmitRex(true, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2C);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Xorps(X64Xmm dst, X64Xmm src)
    {
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x57);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Xorpd(X64Xmm dst, X64Xmm src)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x57);
        EmitModRmReg((int)dst, (int)src);
    }

    // --- Scalar Bit-Scan / Bit-Test / Immediate Shifts (for SIMD scan stubs) ---

    public void Bsf32(X64Reg dst, X64Reg src)
    {
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0xBC);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Bt64(X64Reg reg, X64Reg bitIndexReg)
    {
        EmitRex(true, (int)bitIndexReg, 0, (int)reg);
        Emit8(0x0F);
        Emit8(0xA3);
        EmitModRmReg((int)bitIndexReg, (int)reg);
    }

    public void BtMem32(X64Reg baseReg, int disp, X64Reg bitIndexReg)
    {
        EmitRex(false, (int)bitIndexReg, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0xA3);
        EmitModRmMem((int)bitIndexReg, baseReg, disp);
    }

    public void Shr32Imm(X64Reg dst, byte shift) { EmitRex(false, 0, 0, (int)dst); Emit8(0xC1); EmitModRmReg(5, (int)dst); Emit8(shift); }
    public void Shl32Imm(X64Reg dst, byte shift) { EmitRex(false, 0, 0, (int)dst); Emit8(0xC1); EmitModRmReg(4, (int)dst); Emit8(shift); }
    public void Shr64Imm(X64Reg dst, byte shift) { EmitRex(true, 0, 0, (int)dst); Emit8(0xC1); EmitModRmReg(5, (int)dst); Emit8(shift); }
    public void XorImm32(X64Reg dst, int imm) => AluImm(false, 6, dst, imm);
    public void AndImm32(X64Reg dst, int imm) => AluImm(false, 4, dst, imm);

    // --- SSE2 128-bit Vector Instructions (baseline on 100% of x86-64 CPUs) ---

    public void MovdXmmFromGpr32(X64Xmm dst, X64Reg src)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x6E);
        EmitModRmReg((int)dst, (int)src);
    }

    public void MovdquLoad(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        Emit8(0xF3);
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x6F);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovdquStore(X64Reg baseReg, int disp, X64Xmm src)
    {
        Emit8(0xF3);
        EmitRex(false, (int)src, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x7F);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void Pcmpeqb(X64Xmm dst, X64Xmm src) { Emit8(0x66); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0x74); EmitModRmReg((int)dst, (int)src); }
    public void Pcmpeqw(X64Xmm dst, X64Xmm src) { Emit8(0x66); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0x75); EmitModRmReg((int)dst, (int)src); }
    public void Pcmpgtw(X64Xmm dst, X64Xmm src) { Emit8(0x66); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0x65); EmitModRmReg((int)dst, (int)src); }
    public void Psubw(X64Xmm dst, X64Xmm src)   { Emit8(0x66); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0xF9); EmitModRmReg((int)dst, (int)src); }
    public void Punpcklbw(X64Xmm dst, X64Xmm src) { Emit8(0x66); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0x60); EmitModRmReg((int)dst, (int)src); }
    public void Punpcklwd(X64Xmm dst, X64Xmm src) { Emit8(0x66); EmitRex(false, (int)dst, 0, (int)src); Emit8(0x0F); Emit8(0x61); EmitModRmReg((int)dst, (int)src); }

    public void Pshuflw(X64Xmm dst, X64Xmm src, byte imm8)
    {
        Emit8(0xF2);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x70);
        EmitModRmReg((int)dst, (int)src);
        Emit8(imm8);
    }

    public void Pshufd(X64Xmm dst, X64Xmm src, byte imm8)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x70);
        EmitModRmReg((int)dst, (int)src);
        Emit8(imm8);
    }

    public void Pmovmskb(X64Reg dst, X64Xmm src)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0xD7);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Not32(X64Reg reg) { EmitRex(false, 0, 0, (int)reg); Emit8(0xF7); EmitModRmReg(2, (int)reg); }

    // --- AVX2 256-bit VEX Instructions (dispatched when Avx2.IsSupported) ---

    private void EmitVex3(int mmmmm, int pp, bool is256, bool w, int reg, int index, int rm, int vvvv)
    {
        Emit8(0xC4);
        byte b1 = (byte)((mmmmm & 0x1F)
            | (((reg & 8) == 0 ? 1 : 0) << 7)
            | (((index & 8) == 0 ? 1 : 0) << 6)
            | (((rm & 8) == 0 ? 1 : 0) << 5));
        byte b2 = (byte)((w ? 0x80 : 0)
            | ((~vvvv & 0xF) << 3)
            | (is256 ? 0x04 : 0)
            | (pp & 3));
        Emit8(b1);
        Emit8(b2);
    }

    public void Vzeroupper() { Emit8(0xC5); Emit8(0xF8); Emit8(0x77); }

    public void VmovdquLoad256(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        EmitVex3(1, 2, true, false, (int)dst, 0, (int)baseReg, 0);
        Emit8(0x6F);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void VmovdquStore256(X64Reg baseReg, int disp, X64Xmm src)
    {
        EmitVex3(1, 2, true, false, (int)src, 0, (int)baseReg, 0);
        Emit8(0x7F);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void VmovdquLoad128(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        EmitVex3(1, 2, false, false, (int)dst, 0, (int)baseReg, 0);
        Emit8(0x6F);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void VmovdquStore128(X64Reg baseReg, int disp, X64Xmm src)
    {
        EmitVex3(1, 2, false, false, (int)src, 0, (int)baseReg, 0);
        Emit8(0x7F);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void Vpbroadcastw256(X64Xmm dst, X64Xmm src)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0x79);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vpbroadcastb256(X64Xmm dst, X64Xmm src)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0x78);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vbroadcasti128(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)baseReg, 0);
        Emit8(0x5A);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void Vpcmpeqb256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x74);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpcmpeqw256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x75);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpcmpgtw256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x65);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpsubw256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0xF9);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpand256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0xDB);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpxor256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0xEF);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpsrlw256Imm(X64Xmm dst, X64Xmm src, byte shift)
    {
        EmitVex3(1, 1, true, false, 0, 0, (int)src, (int)dst);
        Emit8(0x71);
        EmitModRmReg(2, (int)src);
        Emit8(shift);
    }

    public void Vpshufb256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x00);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpmovmskb256(X64Reg dst, X64Xmm src)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0xD7);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vpminuw256Mem(X64Xmm dst, X64Xmm src1, X64Reg baseReg, int disp = 0)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)baseReg, (int)src1);
        Emit8(0x3A);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void Vpackuswb256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x67);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpor256(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0xEB);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vptest256(X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(2, 1, true, false, (int)src1, 0, (int)src2, 0);
        Emit8(0x17);
        EmitModRmReg((int)src1, (int)src2);
    }

    public void Vpermq256(X64Xmm dst, X64Xmm src, byte imm8)
    {
        EmitVex3(3, 1, true, true, (int)dst, 0, (int)src, 0);
        Emit8(0x00);
        EmitModRmReg((int)dst, (int)src);
        Emit8(imm8);
    }

    // --- AVX / AVX2 128-bit VEX Instructions (L=0 keeps upper YMM clean -> ZERO VZEROUPPER!) ---

    public void VmovdXmmFromGpr32(X64Xmm dst, X64Reg src)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src, 0);
        Emit8(0x6E);
        EmitModRmReg((int)dst, (int)src);
    }

    public void VmovqXmmFromGpr(X64Xmm dst, X64Reg src)
    {
        EmitVex3(1, 1, false, true, (int)dst, 0, (int)src, 0);
        Emit8(0x6E);
        EmitModRmReg((int)dst, (int)src);
    }

    public void VmovqGprFromXmm(X64Reg dst, X64Xmm src)
    {
        EmitVex3(1, 1, false, true, (int)src, 0, (int)dst, 0);
        Emit8(0x7E);
        EmitModRmReg((int)src, (int)dst);
    }

    public void Vpbroadcastw128(X64Xmm dst, X64Xmm src)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)src, 0);
        Emit8(0x79);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vpbroadcastb128(X64Xmm dst, X64Xmm src)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)src, 0);
        Emit8(0x78);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vpcmpeqb128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x74);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpcmpeqw128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x75);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpcmpgtw128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x65);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpsubw128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0xF9);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpmovmskb128(X64Reg dst, X64Xmm src)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src, 0);
        Emit8(0xD7);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vpminuw128Mem(X64Xmm dst, X64Xmm src1, X64Reg baseReg, int disp = 0)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)baseReg, (int)src1);
        Emit8(0x3A);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void Vpackuswb128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x67);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpsrlw128Imm(X64Xmm dst, X64Xmm src, byte shift)
    {
        EmitVex3(1, 1, false, false, 0, 0, (int)src, (int)dst);
        Emit8(0x71);
        EmitModRmReg(2, (int)src);
        Emit8(shift);
    }

    public void Vpand128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0xDB);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpxor128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0xEF);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vpshufb128(X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(0x00);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vptest128(X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(2, 1, false, false, (int)src1, 0, (int)src2, 0);
        Emit8(0x17);
        EmitModRmReg((int)src1, (int)src2);
    }

    // --- SSE / SSE2 / SSE4.1 Scalar Single (F32) ---

    public void MovdGpr32FromXmm(X64Reg dst, X64Xmm src)
    {
        Emit8(0x66);
        EmitRex(false, (int)src, 0, (int)dst);
        Emit8(0x0F);
        Emit8(0x7E);
        EmitModRmReg((int)src, (int)dst);
    }

    public void Movss(X64Xmm dst, X64Xmm src)
    {
        if (dst == src) return;
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x28);
        EmitModRmReg((int)dst, (int)src);
    }

    public void MovssLoad(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        Emit8(0xF3);
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x10);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovssLoadSib(X64Xmm dst, X64Reg baseReg, X64Reg indexReg, int scaleShift = 0, int disp = 0)
    {
        Emit8(0xF3);
        EmitRex(false, (int)dst, (int)indexReg, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x10);
        EmitModRmSib((int)dst, baseReg, indexReg, scaleShift, disp);
    }

    public void MovssStore(X64Reg baseReg, int disp, X64Xmm src)
    {
        Emit8(0xF3);
        EmitRex(false, (int)src, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x11);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void MovssStoreSib(X64Reg baseReg, X64Reg indexReg, X64Xmm src, int scaleShift = 0, int disp = 0)
    {
        Emit8(0xF3);
        EmitRex(false, (int)src, (int)indexReg, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x11);
        EmitModRmSib((int)src, baseReg, indexReg, scaleShift, disp);
    }

    private void SseSsOp(byte op, X64Xmm dst, X64Xmm src)
    {
        Emit8(0xF3);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(op);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Addss(X64Xmm dst, X64Xmm src) => SseSsOp(0x58, dst, src);
    public void Subss(X64Xmm dst, X64Xmm src) => SseSsOp(0x5C, dst, src);
    public void Mulss(X64Xmm dst, X64Xmm src) => SseSsOp(0x59, dst, src);
    public void Divss(X64Xmm dst, X64Xmm src) => SseSsOp(0x5E, dst, src);
    public void Minss(X64Xmm dst, X64Xmm src) => SseSsOp(0x5D, dst, src);
    public void Maxss(X64Xmm dst, X64Xmm src) => SseSsOp(0x5F, dst, src);

    public void Sqrtss(X64Xmm dst, X64Xmm src)
    {
        if (dst != src) Xorps(dst, dst);
        SseSsOp(0x51, dst, src);
    }

    private void SseNoPrefixRipLabelOp(byte op, X64Xmm dst, int labelId)
    {
        EmitRex(false, (int)dst, 0, 0);
        Emit8(0x0F);
        Emit8(op);
        Emit8((byte)(0x05 | (((int)dst & 7) << 3)));
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void MovssRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF3, 0x10, dst, labelId);
    public void AddssRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF3, 0x58, dst, labelId);
    public void SubssRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF3, 0x5C, dst, labelId);
    public void MulssRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF3, 0x59, dst, labelId);
    public void DivssRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF3, 0x5E, dst, labelId);
    public void MinssRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF3, 0x5D, dst, labelId);
    public void MaxssRipLabel(X64Xmm dst, int labelId) => Sse2RipLabelOp(0xF3, 0x5F, dst, labelId);
    public void AndpsRipLabel(X64Xmm dst, int labelId) => SseNoPrefixRipLabelOp(0x54, dst, labelId);
    public void XorpsRipLabel(X64Xmm dst, int labelId) => SseNoPrefixRipLabelOp(0x57, dst, labelId);
    public void UcomissRipLabel(X64Xmm dst, int labelId) => SseNoPrefixRipLabelOp(0x2E, dst, labelId);

    public void Roundss(X64Xmm dst, X64Xmm src, byte mode)
    {
        if (dst != src) Xorps(dst, dst);
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x3A);
        Emit8(0x0A);
        EmitModRmReg((int)dst, (int)src);
        Emit8(mode);
    }

    public void Ucomiss(X64Xmm a, X64Xmm b)
    {
        EmitRex(false, (int)a, 0, (int)b);
        Emit8(0x0F);
        Emit8(0x2E);
        EmitModRmReg((int)a, (int)b);
    }

    public void Cvtss2sd(X64Xmm dst, X64Xmm src)
    {
        if (dst != src) Xorps(dst, dst);
        Emit8(0xF3);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x5A);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvtsd2ss(X64Xmm dst, X64Xmm src)
    {
        if (dst != src) Xorps(dst, dst);
        Emit8(0xF2);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x5A);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvtsi2ss32(X64Xmm dst, X64Reg src)
    {
        Xorps(dst, dst);
        Emit8(0xF3);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2A);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvtsi2ss64(X64Xmm dst, X64Reg src)
    {
        Xorps(dst, dst);
        Emit8(0xF3);
        EmitRex(true, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2A);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvttss2si32(X64Reg dst, X64Xmm src)
    {
        Emit8(0xF3);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2C);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Cvttss2si64(X64Reg dst, X64Xmm src)
    {
        Emit8(0xF3);
        EmitRex(true, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x2C);
        EmitModRmReg((int)dst, (int)src);
    }

    // --- 128-bit SSE / SSE2 / SSE4.1 Packed FP (for Win64 XMM save/restore & SSE2 batch SIMD) ---

    public void Movaps(X64Xmm dst, X64Xmm src) => SsePsOp(0x28, dst, src);

    public void MovupsLoad(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x10);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovupsStore(X64Reg baseReg, int disp, X64Xmm src)
    {
        EmitRex(false, (int)src, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x11);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void MovupdLoad(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x10);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void MovupdStore(X64Reg baseReg, int disp, X64Xmm src)
    {
        Emit8(0x66);
        EmitRex(false, (int)src, 0, (int)baseReg);
        Emit8(0x0F);
        Emit8(0x11);
        EmitModRmMem((int)src, baseReg, disp);
    }

    private void SsePsOp(byte op, X64Xmm dst, X64Xmm src)
    {
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(op);
        EmitModRmReg((int)dst, (int)src);
    }

    private void Sse2PdOp(byte op, X64Xmm dst, X64Xmm src)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(op);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Unpcklpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x14, dst, src);
    public void Addpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x58, dst, src);
    public void Subpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x5C, dst, src);
    public void Mulpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x59, dst, src);
    public void Divpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x5E, dst, src);
    public void Sqrtpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x51, dst, src);
    public void Minpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x5D, dst, src);
    public void Maxpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x5F, dst, src);
    public void Andpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x54, dst, src);
    public void Andnpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x55, dst, src);
    public void Orpd(X64Xmm dst, X64Xmm src) => Sse2PdOp(0x56, dst, src);

    public void Addps(X64Xmm dst, X64Xmm src) => SsePsOp(0x58, dst, src);
    public void Subps(X64Xmm dst, X64Xmm src) => SsePsOp(0x5C, dst, src);
    public void Mulps(X64Xmm dst, X64Xmm src) => SsePsOp(0x59, dst, src);
    public void Divps(X64Xmm dst, X64Xmm src) => SsePsOp(0x5E, dst, src);
    public void Sqrtps(X64Xmm dst, X64Xmm src) => SsePsOp(0x51, dst, src);
    public void Minps(X64Xmm dst, X64Xmm src) => SsePsOp(0x5D, dst, src);
    public void Maxps(X64Xmm dst, X64Xmm src) => SsePsOp(0x5F, dst, src);
    public void Andps(X64Xmm dst, X64Xmm src) => SsePsOp(0x54, dst, src);
    public void Andnps(X64Xmm dst, X64Xmm src) => SsePsOp(0x55, dst, src);
    public void Orps(X64Xmm dst, X64Xmm src) => SsePsOp(0x56, dst, src);

    public void Roundpd(X64Xmm dst, X64Xmm src, byte mode)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x3A);
        Emit8(0x09);
        EmitModRmReg((int)dst, (int)src);
        Emit8(mode);
    }

    public void Roundps(X64Xmm dst, X64Xmm src, byte mode)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0x3A);
        Emit8(0x08);
        EmitModRmReg((int)dst, (int)src);
        Emit8(mode);
    }

    public void Cmppd(X64Xmm dst, X64Xmm src, byte imm8)
    {
        Emit8(0x66);
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0xC2);
        EmitModRmReg((int)dst, (int)src);
        Emit8(imm8);
    }

    public void Cmpps(X64Xmm dst, X64Xmm src, byte imm8)
    {
        EmitRex(false, (int)dst, 0, (int)src);
        Emit8(0x0F);
        Emit8(0xC2);
        EmitModRmReg((int)dst, (int)src);
        Emit8(imm8);
    }

    // --- FMA3 Scalar & AVX / AVX2 / FMA3 256-bit Packed FP ---

    public void Vfmadd213sd(X64Xmm dst, X64Xmm mulSrc, X64Xmm addSrc)
    {
        EmitVex3(2, 1, false, true, (int)dst, 0, (int)addSrc, (int)mulSrc);
        Emit8(0xA9);
        EmitModRmReg((int)dst, (int)addSrc);
    }

    public void Vfmadd213sdMem(X64Xmm dst, X64Xmm mulSrc, X64Reg baseReg, int disp)
    {
        EmitVex3(2, 1, false, true, (int)dst, 0, (int)baseReg, (int)mulSrc);
        Emit8(0xA9);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void Vfmadd213sdRipLabel(X64Xmm dst, X64Xmm mulSrc, int labelId)
    {
        EmitVex3(2, 1, false, true, (int)dst, 0, 0, (int)mulSrc);
        Emit8(0xA9);
        Emit8((byte)(0x05 | (((int)dst & 7) << 3)));
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void Vfmadd213ss(X64Xmm dst, X64Xmm mulSrc, X64Xmm addSrc)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)addSrc, (int)mulSrc);
        Emit8(0xA9);
        EmitModRmReg((int)dst, (int)addSrc);
    }

    public void Vfmadd213ssMem(X64Xmm dst, X64Xmm mulSrc, X64Reg baseReg, int disp)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)baseReg, (int)mulSrc);
        Emit8(0xA9);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void Vfmadd213ssRipLabel(X64Xmm dst, X64Xmm mulSrc, int labelId)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, 0, (int)mulSrc);
        Emit8(0xA9);
        Emit8((byte)(0x05 | (((int)dst & 7) << 3)));
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void Vfmadd231sd(X64Xmm dst, X64Xmm mulA, X64Xmm mulB)
    {
        EmitVex3(2, 1, false, true, (int)dst, 0, (int)mulB, (int)mulA);
        Emit8(0xB9);
        EmitModRmReg((int)dst, (int)mulB);
    }

    public void Vfmadd231ss(X64Xmm dst, X64Xmm mulA, X64Xmm mulB)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)mulB, (int)mulA);
        Emit8(0xB9);
        EmitModRmReg((int)dst, (int)mulB);
    }

    public void Vfmadd213pd128(X64Xmm dst, X64Xmm mulSrc, X64Xmm addSrc)
    {
        EmitVex3(2, 1, false, true, (int)dst, 0, (int)addSrc, (int)mulSrc);
        Emit8(0xA8);
        EmitModRmReg((int)dst, (int)addSrc);
    }

    public void Vfmadd213ps128(X64Xmm dst, X64Xmm mulSrc, X64Xmm addSrc)
    {
        EmitVex3(2, 1, false, false, (int)dst, 0, (int)addSrc, (int)mulSrc);
        Emit8(0xA8);
        EmitModRmReg((int)dst, (int)addSrc);
    }

    public void VmovupdLoad256(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)baseReg, 0);
        Emit8(0x10);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void VmovupdStore256(X64Reg baseReg, int disp, X64Xmm src)
    {
        EmitVex3(1, 1, true, false, (int)src, 0, (int)baseReg, 0);
        Emit8(0x11);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void VmovupsLoad256(X64Xmm dst, X64Reg baseReg, int disp = 0)
    {
        EmitVex3(1, 0, true, false, (int)dst, 0, (int)baseReg, 0);
        Emit8(0x10);
        EmitModRmMem((int)dst, baseReg, disp);
    }

    public void VmovupsStore256(X64Reg baseReg, int disp, X64Xmm src)
    {
        EmitVex3(1, 0, true, false, (int)src, 0, (int)baseReg, 0);
        Emit8(0x11);
        EmitModRmMem((int)src, baseReg, disp);
    }

    public void Vmovaps256(X64Xmm dst, X64Xmm src)
    {
        if (dst == src) return;
        EmitVex3(1, 0, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0x28);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vbroadcastsd256RipLabel(X64Xmm dst, int labelId)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, 0, 0);
        Emit8(0x19);
        Emit8((byte)(0x05 | (((int)dst & 7) << 3)));
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void Vbroadcastss256RipLabel(X64Xmm dst, int labelId)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, 0, 0);
        Emit8(0x18);
        Emit8((byte)(0x05 | (((int)dst & 7) << 3)));
        int patchOff = _pos;
        Emit32(0);
        AddRel32Fixup(patchOff, labelId, _pos);
    }

    public void Vbroadcastsd256Xmm(X64Xmm dst, X64Xmm src)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0x19);
        EmitModRmReg((int)dst, (int)src);
    }

    public void Vbroadcastss256Xmm(X64Xmm dst, X64Xmm src)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0x18);
        EmitModRmReg((int)dst, (int)src);
    }

    private void Avx256PdOp(byte op, X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(op);
        EmitModRmReg((int)dst, (int)src2);
    }

    private void Avx256PsOp(byte op, X64Xmm dst, X64Xmm src1, X64Xmm src2)
    {
        EmitVex3(1, 0, true, false, (int)dst, 0, (int)src2, (int)src1);
        Emit8(op);
        EmitModRmReg((int)dst, (int)src2);
    }

    public void Vaddpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x58, dst, s1, s2);
    public void Vsubpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x5C, dst, s1, s2);
    public void Vmulpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x59, dst, s1, s2);
    public void Vdivpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x5E, dst, s1, s2);
    public void Vminpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x5D, dst, s1, s2);
    public void Vmaxpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x5F, dst, s1, s2);
    public void Vandpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x54, dst, s1, s2);
    public void Vandnpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x55, dst, s1, s2);
    public void Vorpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x56, dst, s1, s2);
    public void Vxorpd256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PdOp(0x57, dst, s1, s2);

    public void Vaddps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x58, dst, s1, s2);
    public void Vsubps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x5C, dst, s1, s2);
    public void Vmulps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x59, dst, s1, s2);
    public void Vdivps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x5E, dst, s1, s2);
    public void Vminps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x5D, dst, s1, s2);
    public void Vmaxps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x5F, dst, s1, s2);
    public void Vandps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x54, dst, s1, s2);
    public void Vandnps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x55, dst, s1, s2);
    public void Vorps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x56, dst, s1, s2);
    public void Vxorps256(X64Xmm dst, X64Xmm s1, X64Xmm s2) => Avx256PsOp(0x57, dst, s1, s2);

    public void Vsqrtpd256(X64Xmm dst, X64Xmm src) => Avx256PdOp(0x51, dst, X64Xmm.Xmm0, src);
    public void Vsqrtps256(X64Xmm dst, X64Xmm src) => Avx256PsOp(0x51, dst, X64Xmm.Xmm0, src);

    public void Vroundpd256(X64Xmm dst, X64Xmm src, byte mode)
    {
        EmitVex3(3, 1, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0x09);
        EmitModRmReg((int)dst, (int)src);
        Emit8(mode);
    }

    public void Vroundps256(X64Xmm dst, X64Xmm src, byte mode)
    {
        EmitVex3(3, 1, true, false, (int)dst, 0, (int)src, 0);
        Emit8(0x08);
        EmitModRmReg((int)dst, (int)src);
        Emit8(mode);
    }

    public void Vcmppd256(X64Xmm dst, X64Xmm s1, X64Xmm s2, byte imm8)
    {
        EmitVex3(1, 1, true, false, (int)dst, 0, (int)s2, (int)s1);
        Emit8(0xC2);
        EmitModRmReg((int)dst, (int)s2);
        Emit8(imm8);
    }

    public void Vcmpps256(X64Xmm dst, X64Xmm s1, X64Xmm s2, byte imm8)
    {
        EmitVex3(1, 0, true, false, (int)dst, 0, (int)s2, (int)s1);
        Emit8(0xC2);
        EmitModRmReg((int)dst, (int)s2);
        Emit8(imm8);
    }

    public void Vblendvpd256(X64Xmm dst, X64Xmm falseSrc, X64Xmm trueSrc, X64Xmm mask)
    {
        EmitVex3(3, 1, true, false, (int)dst, 0, (int)trueSrc, (int)falseSrc);
        Emit8(0x4B);
        EmitModRmReg((int)dst, (int)trueSrc);
        Emit8((byte)((int)mask << 4));
    }

    public void Vblendvps256(X64Xmm dst, X64Xmm falseSrc, X64Xmm trueSrc, X64Xmm mask)
    {
        EmitVex3(3, 1, true, false, (int)dst, 0, (int)trueSrc, (int)falseSrc);
        Emit8(0x4A);
        EmitModRmReg((int)dst, (int)trueSrc);
        Emit8((byte)((int)mask << 4));
    }

    public void Vfmadd213pd256(X64Xmm dst, X64Xmm mulSrc, X64Xmm addSrc)
    {
        EmitVex3(2, 1, true, true, (int)dst, 0, (int)addSrc, (int)mulSrc);
        Emit8(0xA8);
        EmitModRmReg((int)dst, (int)addSrc);
    }

    public void Vfmadd213ps256(X64Xmm dst, X64Xmm mulSrc, X64Xmm addSrc)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)addSrc, (int)mulSrc);
        Emit8(0xA8);
        EmitModRmReg((int)dst, (int)addSrc);
    }

    public void Vfmadd231pd256(X64Xmm dst, X64Xmm mulA, X64Xmm mulB)
    {
        EmitVex3(2, 1, true, true, (int)dst, 0, (int)mulB, (int)mulA);
        Emit8(0xB8);
        EmitModRmReg((int)dst, (int)mulB);
    }

    public void Vfmadd231ps256(X64Xmm dst, X64Xmm mulA, X64Xmm mulB)
    {
        EmitVex3(2, 1, true, false, (int)dst, 0, (int)mulB, (int)mulA);
        Emit8(0xB8);
        EmitModRmReg((int)dst, (int)mulB);
    }
}
