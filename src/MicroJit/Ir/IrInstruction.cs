using System.Collections.Immutable;

namespace MicroJit.Ir;

/// <summary>
/// Flat IR opcodes emitted by <see cref="IrFunctionBuilder"/> and verified by <see cref="IrVerifier"/>.
/// </summary>
public enum IrOp : byte
{
    /// <summary>No-operation placeholder.</summary>
    Nop = 0,

    // Constants & Arguments

    /// <summary>Materializes a 32-bit integer constant from <see cref="IrInstruction.Imm"/>.</summary>
    ConstI32,

    /// <summary>Materializes a 64-bit integer constant from <see cref="IrInstruction.Imm"/>.</summary>
    ConstI64,

    /// <summary>Materializes an IEEE-754 double constant from raw bit pattern in <see cref="IrInstruction.Imm"/>.</summary>
    ConstF64,

    /// <summary>Loads function parameter at index <see cref="IrInstruction.Src0"/>.</summary>
    Arg,

    // Locals

    /// <summary>Loads the current value of local slot <see cref="IrInstruction.Src0"/>.</summary>
    LoadLocal,

    /// <summary>Stores value <see cref="IrInstruction.Src1"/> into local slot <see cref="IrInstruction.Src0"/>.</summary>
    StoreLocal,

    // I32 Arithmetic & Bitwise

    /// <summary>Wrapping 32-bit integer addition (<c>Src0 + Src1</c>).</summary>
    AddI32,

    /// <summary>Wrapping 32-bit integer subtraction (<c>Src0 - Src1</c>).</summary>
    SubI32,

    /// <summary>Wrapping 32-bit integer multiplication (<c>Src0 * Src1</c>).</summary>
    MulI32,

    /// <summary>Signed 32-bit integer division (<c>Src0 / Src1</c>); traps on zero or <c>int.MinValue / -1</c>.</summary>
    DivSI32,

    /// <summary>Signed 32-bit integer remainder (<c>Src0 % Src1</c>); traps on zero or <c>int.MinValue % -1</c>.</summary>
    RemSI32,

    /// <summary>Wrapping 32-bit integer negation (<c>-Src0</c>).</summary>
    NegI32,

    /// <summary>32-bit bitwise AND (<c>Src0 &amp; Src1</c>).</summary>
    AndI32,

    /// <summary>32-bit bitwise OR (<c>Src0 | Src1</c>).</summary>
    OrI32,

    /// <summary>32-bit bitwise XOR (<c>Src0 ^ Src1</c>).</summary>
    XorI32,

    /// <summary>32-bit shift left (<c>Src0 &lt;&lt; (Src1 &amp; 31)</c>).</summary>
    ShlI32,

    /// <summary>32-bit arithmetic (sign-extending) shift right (<c>Src0 &gt;&gt; (Src1 &amp; 31)</c>).</summary>
    ShrSI32,

    /// <summary>32-bit logical (zero-extending) shift right (<c>Src0 &gt;&gt;&gt; (Src1 &amp; 31)</c>).</summary>
    ShrUI32,

    // I64 Arithmetic & Bitwise

    /// <summary>Wrapping 64-bit integer addition (<c>Src0 + Src1</c>).</summary>
    AddI64,

    /// <summary>Wrapping 64-bit integer subtraction (<c>Src0 - Src1</c>).</summary>
    SubI64,

    /// <summary>Wrapping 64-bit integer multiplication (<c>Src0 * Src1</c>).</summary>
    MulI64,

    /// <summary>Signed 64-bit integer division (<c>Src0 / Src1</c>); traps on zero or <c>long.MinValue / -1</c>.</summary>
    DivSI64,

    /// <summary>Signed 64-bit integer remainder (<c>Src0 % Src1</c>); traps on zero or <c>long.MinValue % -1</c>.</summary>
    RemSI64,

    /// <summary>Wrapping 64-bit integer negation (<c>-Src0</c>).</summary>
    NegI64,

    /// <summary>64-bit bitwise AND (<c>Src0 &amp; Src1</c>).</summary>
    AndI64,

    /// <summary>64-bit bitwise OR (<c>Src0 | Src1</c>).</summary>
    OrI64,

    /// <summary>64-bit bitwise XOR (<c>Src0 ^ Src1</c>).</summary>
    XorI64,

    /// <summary>64-bit shift left (<c>Src0 &lt;&lt; (Src1 &amp; 63)</c>).</summary>
    ShlI64,

    /// <summary>64-bit arithmetic (sign-extending) shift right (<c>Src0 &gt;&gt; (Src1 &amp; 63)</c>).</summary>
    ShrSI64,

    /// <summary>64-bit logical (zero-extending) shift right (<c>Src0 &gt;&gt;&gt; (Src1 &amp; 63)</c>).</summary>
    ShrUI64,

    // F64 Arithmetic & Math

    /// <summary>IEEE-754 double addition (<c>Src0 + Src1</c>).</summary>
    AddF64,

    /// <summary>IEEE-754 double subtraction (<c>Src0 - Src1</c>).</summary>
    SubF64,

    /// <summary>IEEE-754 double multiplication (<c>Src0 * Src1</c>).</summary>
    MulF64,

    /// <summary>IEEE-754 double division (<c>Src0 / Src1</c>).</summary>
    DivF64,

    /// <summary>IEEE-754 double negation (<c>-Src0</c>).</summary>
    NegF64,

    /// <summary>IEEE-754 double square root (<c>sqrt(Src0)</c>).</summary>
    SqrtF64,

    /// <summary>IEEE-754 double absolute value (<c>|Src0|</c>).</summary>
    AbsF64,

    /// <summary>IEEE-754 double floor (largest integer less than or equal to <c>Src0</c>).</summary>
    FloorF64,

    /// <summary>IEEE-754 double ceiling (smallest integer greater than or equal to <c>Src0</c>).</summary>
    CeilF64,

    /// <summary>IEEE-754 double minimum of <c>Src0</c> and <c>Src1</c>.</summary>
    MinF64,

    /// <summary>IEEE-754 double maximum of <c>Src0</c> and <c>Src1</c>.</summary>
    MaxF64,

    // F64 Transcendental Math (Direct libm Intrinsics)

    /// <summary>IEEE-754 double sine (<c>Math.Sin(Src0)</c>); lowers to direct native <c>libm</c> <c>sin</c>.</summary>
    SinF64,

    /// <summary>IEEE-754 double cosine (<c>Math.Cos(Src0)</c>); lowers to direct native <c>libm</c> <c>cos</c>.</summary>
    CosF64,

    /// <summary>IEEE-754 double tangent (<c>Math.Tan(Src0)</c>); lowers to direct native <c>libm</c> <c>tan</c>.</summary>
    TanF64,

    /// <summary>IEEE-754 double arcsine (<c>Math.Asin(Src0)</c>); lowers to direct native <c>libm</c> <c>asin</c>.</summary>
    AsinF64,

    /// <summary>IEEE-754 double arccosine (<c>Math.Acos(Src0)</c>); lowers to direct native <c>libm</c> <c>acos</c>.</summary>
    AcosF64,

    /// <summary>IEEE-754 double arctangent (<c>Math.Atan(Src0)</c>); lowers to direct native <c>libm</c> <c>atan</c>.</summary>
    AtanF64,

    /// <summary>IEEE-754 double hyperbolic sine (<c>Math.Sinh(Src0)</c>); lowers to direct native <c>libm</c> <c>sinh</c>.</summary>
    SinhF64,

    /// <summary>IEEE-754 double hyperbolic cosine (<c>Math.Cosh(Src0)</c>); lowers to direct native <c>libm</c> <c>cosh</c>.</summary>
    CoshF64,

    /// <summary>IEEE-754 double hyperbolic tangent (<c>Math.Tanh(Src0)</c>); lowers to direct native <c>libm</c> <c>tanh</c>.</summary>
    TanhF64,

    /// <summary>IEEE-754 double exponential (<c>Math.Exp(Src0)</c>); lowers to direct native <c>libm</c> <c>exp</c>.</summary>
    ExpF64,

    /// <summary>IEEE-754 double natural logarithm (<c>Math.Log(Src0)</c>); lowers to direct native <c>libm</c> <c>log</c>.</summary>
    LogF64,

    /// <summary>IEEE-754 double base-10 logarithm (<c>Math.Log10(Src0)</c>); lowers to direct native <c>libm</c> <c>log10</c>.</summary>
    Log10F64,

    /// <summary>IEEE-754 double base-2 logarithm (<c>Math.Log2(Src0)</c>); lowers to direct native <c>libm</c> <c>log2</c>.</summary>
    Log2F64,

    /// <summary>IEEE-754 double power (<c>Math.Pow(Src0, Src1)</c>); lowers to direct native <c>libm</c> <c>pow</c>.</summary>
    PowF64,

    /// <summary>IEEE-754 double two-argument arctangent (<c>Math.Atan2(Src0, Src1)</c>); lowers to direct native <c>libm</c> <c>atan2</c>.</summary>
    Atan2F64,

    // Conversions & Bitcasts

    /// <summary>Sign-extends an <see cref="IrType.I32"/> value to <see cref="IrType.I64"/>.</summary>
    I32ToI64,

    /// <summary>Zero-extends an <see cref="IrType.I32"/> value to <see cref="IrType.I64"/>.</summary>
    I32ToI64U,

    /// <summary>Truncates an <see cref="IrType.I64"/> value to its lower 32 bits (<see cref="IrType.I32"/>).</summary>
    I64ToI32,

    /// <summary>Converts a signed <see cref="IrType.I32"/> to <see cref="IrType.F64"/>.</summary>
    I32ToF64,

    /// <summary>Converts a signed <see cref="IrType.I64"/> to <see cref="IrType.F64"/>.</summary>
    I64ToF64,

    /// <summary>Truncates an <see cref="IrType.F64"/> toward zero to <see cref="IrType.I32"/>.</summary>
    F64ToI32,

    /// <summary>Truncates an <see cref="IrType.F64"/> toward zero to <see cref="IrType.I64"/>.</summary>
    F64ToI64,

    /// <summary>Reinterprets the 64 bits of an <see cref="IrType.I64"/> as an <see cref="IrType.F64"/>.</summary>
    BitCastI64ToF64,

    /// <summary>Reinterprets the 64 bits of an <see cref="IrType.F64"/> as an <see cref="IrType.I64"/>.</summary>
    BitCastF64ToI64,

    // Comparisons (produce I32: 0 or 1)

    /// <summary>32-bit integer equality (<c>Src0 == Src1</c>), yielding <c>1</c> or <c>0</c>.</summary>
    EqI32,

    /// <summary>32-bit integer inequality (<c>Src0 != Src1</c>), yielding <c>1</c> or <c>0</c>.</summary>
    NeI32,

    /// <summary>Signed 32-bit integer less-than (<c>Src0 &lt; Src1</c>).</summary>
    LtSI32,

    /// <summary>Signed 32-bit integer less-than-or-equal (<c>Src0 &lt;= Src1</c>).</summary>
    LeSI32,

    /// <summary>Signed 32-bit integer greater-than (<c>Src0 &gt; Src1</c>).</summary>
    GtSI32,

    /// <summary>Signed 32-bit integer greater-than-or-equal (<c>Src0 &gt;= Src1</c>).</summary>
    GeSI32,

    /// <summary>Unsigned 32-bit integer less-than (<c>(uint)Src0 &lt; (uint)Src1</c>).</summary>
    LtUI32,

    /// <summary>Unsigned 32-bit integer greater-than (<c>(uint)Src0 &gt; (uint)Src1</c>).</summary>
    GtUI32,

    /// <summary>64-bit integer equality (<c>Src0 == Src1</c>).</summary>
    EqI64,

    /// <summary>64-bit integer inequality (<c>Src0 != Src1</c>).</summary>
    NeI64,

    /// <summary>Signed 64-bit integer less-than (<c>Src0 &lt; Src1</c>).</summary>
    LtSI64,

    /// <summary>Signed 64-bit integer less-than-or-equal (<c>Src0 &lt;= Src1</c>).</summary>
    LeSI64,

    /// <summary>Signed 64-bit integer greater-than (<c>Src0 &gt; Src1</c>).</summary>
    GtSI64,

    /// <summary>Signed 64-bit integer greater-than-or-equal (<c>Src0 &gt;= Src1</c>).</summary>
    GeSI64,

    /// <summary>Ordered IEEE-754 double equality (<c>Src0 == Src1</c>; false if either operand is NaN).</summary>
    EqF64,

    /// <summary>Unordered IEEE-754 double inequality (<c>Src0 != Src1</c>; true if either operand is NaN).</summary>
    NeF64,

    /// <summary>Ordered IEEE-754 double less-than (<c>Src0 &lt; Src1</c>).</summary>
    LtF64,

    /// <summary>Ordered IEEE-754 double less-than-or-equal (<c>Src0 &lt;= Src1</c>).</summary>
    LeF64,

    /// <summary>Ordered IEEE-754 double greater-than (<c>Src0 &gt; Src1</c>).</summary>
    GtF64,

    /// <summary>Ordered IEEE-754 double greater-than-or-equal (<c>Src0 &gt;= Src1</c>).</summary>
    GeF64,

    // Bounds-Checked Buffer Operations

    /// <summary>Returns the byte length of buffer <see cref="IrInstruction.Aux"/> as <see cref="IrType.I32"/>.</summary>
    BufLen,

    /// <summary>Bounds-checked load of an unsigned byte from buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufLoadU8,

    /// <summary>Bounds-checked load of an unsigned 16-bit integer (e.g. UTF-16 char) from buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufLoadU16,

    /// <summary>Bounds-checked load of a 32-bit integer from buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufLoadI32,

    /// <summary>Bounds-checked load of a 64-bit integer from buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufLoadI64,

    /// <summary>Bounds-checked load of an IEEE-754 double from buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufLoadF64,

    /// <summary>Bounds- and writability-checked store of a byte (<see cref="IrInstruction.Src1"/>) to buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufStoreU8,

    /// <summary>Bounds- and writability-checked store of a 16-bit value (<see cref="IrInstruction.Src1"/>) to buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufStoreU16,

    /// <summary>Bounds- and writability-checked store of a 32-bit integer (<see cref="IrInstruction.Src1"/>) to buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufStoreI32,

    /// <summary>Bounds- and writability-checked store of a 64-bit integer (<see cref="IrInstruction.Src1"/>) to buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufStoreI64,

    /// <summary>Bounds- and writability-checked store of a double (<see cref="IrInstruction.Src1"/>) to buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufStoreF64,

    // Hoisted Bounds-Checked Buffer Windows (verified once; constant-offset accesses verified statically)

    /// <summary>Validates a contiguous slice of <see cref="IrInstruction.Imm"/> bytes in buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/> and returns a <see cref="ValWindow"/> (<see cref="IrType.Ptr"/>).</summary>
    CheckBufWindow,

    /// <summary>Zero-bounds-check load of an unsigned byte from verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowLoadU8,

    /// <summary>Zero-bounds-check load of an unsigned 16-bit value from verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowLoadU16,

    /// <summary>Zero-bounds-check load of a 32-bit integer from verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowLoadI32,

    /// <summary>Zero-bounds-check load of a 64-bit integer from verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowLoadI64,

    /// <summary>Zero-bounds-check load of a double from verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowLoadF64,

    /// <summary>Zero-bounds-check store of a byte (<see cref="IrInstruction.Src1"/>) into writable verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowStoreU8,

    /// <summary>Zero-bounds-check store of a 16-bit value (<see cref="IrInstruction.Src1"/>) into writable verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowStoreU16,

    /// <summary>Zero-bounds-check store of a 32-bit integer (<see cref="IrInstruction.Src1"/>) into writable verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowStoreI32,

    /// <summary>Zero-bounds-check store of a 64-bit integer (<see cref="IrInstruction.Src1"/>) into writable verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowStoreI64,

    /// <summary>Zero-bounds-check store of a double (<see cref="IrInstruction.Src1"/>) into writable verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowStoreF64,

    // Read-only Constant Data Operations

    /// <summary>Returns the byte length of constant data blob <see cref="IrInstruction.Aux"/> as <see cref="IrType.I32"/>.</summary>
    DataLen,

    /// <summary>Bounds-checked load of an unsigned byte from constant data blob <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    DataLoadU8,

    /// <summary>Bounds-checked load of an unsigned 16-bit value from constant data blob <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    DataLoadU16,

    /// <summary>Bounds-checked load of a 64-bit integer from constant data blob <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    DataLoadI64,

    // High-Level Regex / String Scan Intrinsics (SIMD-accelerated)

    /// <summary>Compares a slice of buffer <see cref="IrInstruction.Aux"/> against constant data blob <see cref="IrInstruction.Imm"/>, returning <c>1</c> if equal or <c>0</c> otherwise.</summary>
    MatchBytes,

    /// <summary>
    /// Bounds- and writability-checked bulk copy of <see cref="IrInstruction.Src2"/> bytes from constant data blob
    /// <c>(int)((ulong)Imm &gt;&gt; 32)</c> at byte offset <see cref="IrInstruction.Src1"/> into writable buffer
    /// <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.
    /// </summary>
    CopyDataToBuf,

    /// <summary>SIMD-accelerated search for a UTF-16 character starting at a char index in a buffer, returning the match char index or <c>-1</c>.</summary>
    FindCharU16,

    /// <summary>SIMD-accelerated search for any UTF-16 character in an inclusive range <c>[lo, hi]</c>, returning the match char index or <c>-1</c>.</summary>
    FindCharRangeU16,

    /// <summary>SIMD-accelerated search (AVX2 <c>VPSHUFB</c> nibble-LUT / SSE2) for any ASCII UTF-16 character present in a 16-byte bitmap blob, returning the match char index or <c>-1</c>.</summary>
    FindCharBitmapU16,

    /// <summary>SIMD-accelerated advance past a contiguous run of UTF-16 characters in <c>[lo, hi]</c>, returning the first non-matching char index.</summary>
    SkipCharRangeU16,

    /// <summary>SIMD-accelerated advance (AVX2 <c>VPSHUFB</c> / SSE2) past a contiguous run of ASCII UTF-16 characters matching a 16-byte bitmap blob.</summary>
    SkipCharBitmapU16,

    /// <summary>SIMD-accelerated search for a byte starting at a byte index in a buffer, returning the match byte index or <c>-1</c>.</summary>
    FindByteU8,

    // Control Flow

    /// <summary>Marks the destination of label <see cref="IrInstruction.Src0"/>.</summary>
    Label,

    /// <summary>Unconditional branch to label <see cref="IrInstruction.Src0"/>.</summary>
    Jump,

    /// <summary>Branches to label <see cref="IrInstruction.Src1"/> if <see cref="IrInstruction.Src0"/> is non-zero.</summary>
    BranchIfTrue,

    /// <summary>Branches to label <see cref="IrInstruction.Src1"/> if <see cref="IrInstruction.Src0"/> is zero.</summary>
    BranchIfFalse,

    /// <summary>Indexed jump-table dispatch using <see cref="IrSwitchTable"/> at <see cref="IrInstruction.Aux"/> on key <see cref="IrInstruction.Src0"/>.</summary>
    Switch,

    /// <summary>Decrements remaining fuel by <see cref="IrInstruction.Imm"/> and traps with <see cref="TrapKind.FuelExhausted"/> when exhausted.</summary>
    CheckFuel,

    /// <summary>Immediately traps execution with <see cref="TrapKind"/> encoded in <see cref="IrInstruction.Imm"/>.</summary>
    Trap,

    /// <summary>Returns from the current function (optionally returning value <see cref="IrInstruction.Src0"/>).</summary>
    Return,

    // Calls

    /// <summary>Calls another function within the same <see cref="IrModule"/> (<see cref="IrInstruction.Aux"/> = target function index), checking recursion depth.</summary>
    CallLocal,

    /// <summary>Calls a managed or unmanaged host helper registered in <see cref="Runtime.HostHelperRegistry"/> (<see cref="IrInstruction.Aux"/> = helper index).</summary>
    CallHelper,

    /// <summary>Zero-stack-growth tail call to another function within the same <see cref="IrModule"/> (<see cref="IrInstruction.Aux"/> = target function index, <see cref="IrInstruction.Imm"/> = optional fuel cost).</summary>
    TailCallLocal,

    // Branchless Conditional Select

    /// <summary>Branchless 32-bit integer select (<c>Src0 != 0 ? Src1 : Src2</c>).</summary>
    SelectI32,

    /// <summary>Branchless 64-bit integer select (<c>Src0 != 0 ? Src1 : Src2</c>).</summary>
    SelectI64,

    /// <summary>Branchless single-precision float select (<c>Src0 != 0 ? Src1 : Src2</c>).</summary>
    SelectF32,

    /// <summary>Branchless double-precision float select (<c>Src0 != 0 ? Src1 : Src2</c>).</summary>
    SelectF64,

    // Unsigned Integer Division, Remainder & Comparisons

    /// <summary>Unsigned 32-bit integer division (<c>(uint)Src0 / (uint)Src1</c>); traps on zero.</summary>
    DivUI32,

    /// <summary>Unsigned 32-bit integer remainder (<c>(uint)Src0 % (uint)Src1</c>); traps on zero.</summary>
    RemUI32,

    /// <summary>Unsigned 64-bit integer division (<c>(ulong)Src0 / (ulong)Src1</c>); traps on zero.</summary>
    DivUI64,

    /// <summary>Unsigned 64-bit integer remainder (<c>(ulong)Src0 % (ulong)Src1</c>); traps on zero.</summary>
    RemUI64,

    /// <summary>Unsigned 32-bit integer less-than-or-equal (<c>(uint)Src0 &lt;= (uint)Src1</c>).</summary>
    LeUI32,

    /// <summary>Unsigned 32-bit integer greater-than-or-equal (<c>(uint)Src0 &gt;= (uint)Src1</c>).</summary>
    GeUI32,

    /// <summary>Unsigned 64-bit integer less-than (<c>(ulong)Src0 &lt; (ulong)Src1</c>).</summary>
    LtUI64,

    /// <summary>Unsigned 64-bit integer less-than-or-equal (<c>(ulong)Src0 &lt;= (ulong)Src1</c>).</summary>
    LeUI64,

    /// <summary>Unsigned 64-bit integer greater-than (<c>(ulong)Src0 &gt; (ulong)Src1</c>).</summary>
    GtUI64,

    /// <summary>Unsigned 64-bit integer greater-than-or-equal (<c>(ulong)Src0 &gt;= (ulong)Src1</c>).</summary>
    GeUI64,

    // Bit Manipulation & Fused Multiply-Add

    /// <summary>Counts leading zero bits in a 32-bit integer (<c>0..32</c>; returns <c>32</c> when input is <c>0</c>).</summary>
    ClzI32,

    /// <summary>Counts trailing zero bits in a 32-bit integer (<c>0..32</c>; returns <c>32</c> when input is <c>0</c>).</summary>
    CtzI32,

    /// <summary>Counts set 1-bits (population count) in a 32-bit integer (<c>0..32</c>).</summary>
    PopcntI32,

    /// <summary>Counts leading zero bits in a 64-bit integer (<c>0..64</c>; returns <c>64</c> when input is <c>0</c>), returning <see cref="IrType.I64"/>.</summary>
    ClzI64,

    /// <summary>Counts trailing zero bits in a 64-bit integer (<c>0..64</c>; returns <c>64</c> when input is <c>0</c>), returning <see cref="IrType.I64"/>.</summary>
    CtzI64,

    /// <summary>Counts set 1-bits (population count) in a 64-bit integer (<c>0..64</c>), returning <see cref="IrType.I64"/>.</summary>
    PopcntI64,

    /// <summary>IEEE-754 double-precision fused multiply-add (<c>Math.FusedMultiplyAdd(Src0, Src1, Src2)</c>).</summary>
    FmaF64,

    // F32 Constants, Arithmetic, Math, Conversions, Comparisons & Memory

    /// <summary>Materializes an IEEE-754 single-precision float constant from the low 32 bits of <see cref="IrInstruction.Imm"/>.</summary>
    ConstF32,

    /// <summary>IEEE-754 single addition (<c>Src0 + Src1</c>).</summary>
    AddF32,

    /// <summary>IEEE-754 single subtraction (<c>Src0 - Src1</c>).</summary>
    SubF32,

    /// <summary>IEEE-754 single multiplication (<c>Src0 * Src1</c>).</summary>
    MulF32,

    /// <summary>IEEE-754 single division (<c>Src0 / Src1</c>).</summary>
    DivF32,

    /// <summary>IEEE-754 single negation (<c>-Src0</c>).</summary>
    NegF32,

    /// <summary>IEEE-754 single square root (<c>sqrtf(Src0)</c>).</summary>
    SqrtF32,

    /// <summary>IEEE-754 single absolute value (<c>|Src0|</c>).</summary>
    AbsF32,

    /// <summary>IEEE-754 single floor.</summary>
    FloorF32,

    /// <summary>IEEE-754 single ceiling.</summary>
    CeilF32,

    /// <summary>IEEE-754 single minimum of <c>Src0</c> and <c>Src1</c>.</summary>
    MinF32,

    /// <summary>IEEE-754 single maximum of <c>Src0</c> and <c>Src1</c>.</summary>
    MaxF32,

    /// <summary>IEEE-754 single-precision fused multiply-add (<c>MathF.FusedMultiplyAdd(Src0, Src1, Src2)</c>).</summary>
    FmaF32,

    /// <summary>Widens an <see cref="IrType.F32"/> value to <see cref="IrType.F64"/>.</summary>
    F32ToF64,

    /// <summary>Narrows an <see cref="IrType.F64"/> value to <see cref="IrType.F32"/>.</summary>
    F64ToF32,

    /// <summary>Converts a signed <see cref="IrType.I32"/> to <see cref="IrType.F32"/>.</summary>
    I32ToF32,

    /// <summary>Converts a signed <see cref="IrType.I64"/> to <see cref="IrType.F32"/>.</summary>
    I64ToF32,

    /// <summary>Truncates an <see cref="IrType.F32"/> toward zero to <see cref="IrType.I32"/>.</summary>
    F32ToI32,

    /// <summary>Truncates an <see cref="IrType.F32"/> toward zero to <see cref="IrType.I64"/>.</summary>
    F32ToI64,

    /// <summary>Reinterprets the 32 bits of an <see cref="IrType.I32"/> as an <see cref="IrType.F32"/>.</summary>
    BitCastI32ToF32,

    /// <summary>Reinterprets the 32 bits of an <see cref="IrType.F32"/> as an <see cref="IrType.I32"/>.</summary>
    BitCastF32ToI32,

    /// <summary>Ordered IEEE-754 single equality (<c>Src0 == Src1</c>; false if either operand is NaN).</summary>
    EqF32,

    /// <summary>Unordered IEEE-754 single inequality (<c>Src0 != Src1</c>; true if either operand is NaN).</summary>
    NeF32,

    /// <summary>Ordered IEEE-754 single less-than (<c>Src0 &lt; Src1</c>).</summary>
    LtF32,

    /// <summary>Ordered IEEE-754 single less-than-or-equal (<c>Src0 &lt;= Src1</c>).</summary>
    LeF32,

    /// <summary>Ordered IEEE-754 single greater-than (<c>Src0 &gt; Src1</c>).</summary>
    GtF32,

    /// <summary>Ordered IEEE-754 single greater-than-or-equal (<c>Src0 &gt;= Src1</c>).</summary>
    GeF32,

    /// <summary>Bounds-checked load of an IEEE-754 single from buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufLoadF32,

    /// <summary>Bounds- and writability-checked store of an IEEE-754 single (<see cref="IrInstruction.Src1"/>) to buffer <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    BufStoreF32,

    /// <summary>Zero-bounds-check load of an IEEE-754 single from verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowLoadF32,

    /// <summary>Zero-bounds-check store of an IEEE-754 single (<see cref="IrInstruction.Src1"/>) into writable verified window <see cref="IrInstruction.Src0"/> at constant byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowStoreF32,

    /// <summary>Bounds-checked load of an IEEE-754 single from constant data blob <see cref="IrInstruction.Aux"/> at byte offset <see cref="IrInstruction.Src0"/>.</summary>
    DataLoadF32,

    // Cooperative Managed Object Access (ObjPtr, Null-Check, Direct Field Loads/Stores, String/Array Slice Windows)

    /// <summary>Materializes a <see langword="null"/> managed object reference (<see cref="IrType.ObjPtr"/>).</summary>
    ConstNullObj,

    /// <summary>Reference equality comparison (<c>Src0 == Src1</c>) on two <see cref="IrType.ObjPtr"/> values, yielding <c>1</c> or <c>0</c>.</summary>
    EqObj,

    /// <summary>Reference inequality comparison (<c>Src0 != Src1</c>) on two <see cref="IrType.ObjPtr"/> values, yielding <c>1</c> or <c>0</c>.</summary>
    NeObj,

    /// <summary>Branchless <see cref="IrType.ObjPtr"/> conditional select (<c>Src0 != 0 ? Src1 : Src2</c>).</summary>
    SelectObj,

    /// <summary>Verifies <see cref="IrInstruction.Src0"/> (<see cref="IrType.ObjPtr"/>) is non-null, trapping with <see cref="TrapKind.NullReference"/> if null, and returns the verified non-null <see cref="IrType.ObjPtr"/>.</summary>
    CheckNotNull,

    /// <summary>Loads an unsigned 8-bit byte from verified non-null object <see cref="IrInstruction.Src0"/> at runtime-probed byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjLoadU8,

    /// <summary>Loads an unsigned 16-bit value / UTF-16 code unit from verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjLoadU16,

    /// <summary>Loads a 32-bit integer from verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjLoadI32,

    /// <summary>Loads a 64-bit integer from verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjLoadI64,

    /// <summary>Loads an IEEE-754 single from verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjLoadF32,

    /// <summary>Loads an IEEE-754 double from verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjLoadF64,

    /// <summary>Loads a nested managed object reference (<see cref="IrType.ObjPtr"/>) from verified non-null object <see cref="IrInstruction.Src0"/> at pointer-aligned byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjLoadObj,

    /// <summary>Stores an 8-bit primitive byte (<see cref="IrInstruction.Src1"/>) into verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/> (no GC write barrier needed).</summary>
    ObjStoreU8,

    /// <summary>Stores a 16-bit primitive value (<see cref="IrInstruction.Src1"/>) into verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjStoreU16,

    /// <summary>Stores a 32-bit primitive integer (<see cref="IrInstruction.Src1"/>) into verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjStoreI32,

    /// <summary>Stores a 64-bit primitive integer (<see cref="IrInstruction.Src1"/>) into verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjStoreI64,

    /// <summary>Stores a 32-bit IEEE-754 single (<see cref="IrInstruction.Src1"/>) into verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjStoreF32,

    /// <summary>Stores a 64-bit IEEE-754 double (<see cref="IrInstruction.Src1"/>) into verified non-null object <see cref="IrInstruction.Src0"/> at byte offset <see cref="IrInstruction.Imm"/>.</summary>
    ObjStoreF64,

    /// <summary>Stores a managed object reference (<see cref="IrInstruction.Src1"/>) into verified non-null object <see cref="IrInstruction.Src0"/> at pointer-aligned byte offset <see cref="IrInstruction.Imm"/> through the runtime GC write barrier (with a zero-barrier fast path for <see langword="null"/>).</summary>
    ObjStoreObj,

    /// <summary>
    /// Validates a contiguous slice of <see cref="IrInstruction.Aux"/> elements starting at index <see cref="IrInstruction.Src1"/> inside
    /// a verified non-null <see cref="string"/> or <c>T[]</c> object <see cref="IrInstruction.Src0"/> (with runtime-measured
    /// <c>lengthOffset</c>/<c>dataOffset</c> packed in <see cref="IrInstruction.Imm"/> and element size/flags packed in <see cref="IrInstruction.Src2"/>),
    /// returning a statically-bounded <see cref="ValWindow"/> (<see cref="IrType.Ptr"/>).
    /// </summary>
    ObjSliceWindow,

    /// <summary>Zero-bounds-check load of a managed object reference (<see cref="IrType.ObjPtr"/>) from a reference-array <see cref="ObjSliceWindow"/> (<see cref="IrInstruction.Src0"/>) at pointer-aligned byte offset <see cref="IrInstruction.Imm"/>.</summary>
    WindowLoadObj,

    /// <summary>
    /// Zero-bounds-check, covariance-verified, GC-write-barrier-protected store of a managed object reference
    /// (<see cref="IrInstruction.Src1"/>) into a writable reference-array <see cref="ObjSliceWindow"/>
    /// (<see cref="IrInstruction.Src0"/>, owned by array <see cref="IrInstruction.Src2"/>) at pointer-aligned byte offset
    /// <see cref="IrInstruction.Imm"/>. Traps with <see cref="TrapKind.TypeMismatch"/> on array covariance mismatch.
    /// </summary>
    WindowStoreObj,

    // Guarded Devirtualization (GDV) & Inline-Cache Type Profiling (Phase 3)

    /// <summary>Loads the exact runtime type token (<c>MethodTable*</c> / <c>EEType*</c>) at header offset <c>0</c> from verified non-null object <see cref="IrInstruction.Src0"/> as <see cref="IrType.I64"/>.</summary>
    ObjLoadTypeToken,

    /// <summary>Verifies that verified non-null object <see cref="IrInstruction.Src0"/> has exact type token <see cref="IrInstruction.Imm"/>, trapping with <see cref="TrapKind.TypeMismatch"/> if not, and returns the verified <see cref="IrType.ObjPtr"/>.</summary>
    CheckExactType,

    /// <summary>Conditional type guard branching to label <see cref="IrInstruction.Src1"/> when verified non-null object <see cref="IrInstruction.Src0"/> does not match exact type token <see cref="IrInstruction.Imm"/>; falls through on match.</summary>
    GuardTypeToken,

    /// <summary>Tier-0 / cold-miss inline-cache profiler recording the runtime type token of verified non-null object <see cref="IrInstruction.Src0"/> into module profile site <see cref="IrInstruction.Aux"/> (<see cref="IrInstruction.Src1"/> = <c>0</c> for Tier-0 profiling, <c>1</c> for Tier-1 guard-miss tracking).</summary>
    ProfileTypeToken,
}

/// <summary>
/// Compact, flat representation of a single IR instruction (32 bytes, zero heap allocations per instruction).
/// </summary>
public readonly struct IrInstruction
{
    /// <summary>Gets the instruction opcode.</summary>
    public IrOp Op { get; init; }

    /// <summary>Gets the scalar type of the value produced in <see cref="Dest"/>, or <see cref="IrType.Void"/>.</summary>
    public IrType ResultType { get; init; }

    /// <summary>Gets the destination SSA value ID produced by this instruction, or <c>-1</c> for void instructions.</summary>
    public int Dest { get; init; }

    /// <summary>Gets the first operand value ID, or an instruction-specific index (argument, local, or label).</summary>
    public int Src0 { get; init; }

    /// <summary>Gets the second operand value ID, or an instruction-specific auxiliary index.</summary>
    public int Src1 { get; init; }

    /// <summary>Gets the third operand value ID, or an instruction-specific auxiliary index.</summary>
    public int Src2 { get; init; }

    /// <summary>Gets an extra slot index (<see cref="BufferId"/>, <see cref="DataId"/>, <see cref="FuncId"/>, <see cref="HelperId"/>, or <see cref="IrSwitchTable"/> index).</summary>
    public int Aux { get; init; }

    /// <summary>Gets a 64-bit immediate payload (integer constant, IEEE-754 float/double bits, byte offset, or auxiliary index).</summary>
    public long Imm { get; init; }
}

/// <summary>
/// Parameter and return type signature for a compiled <see cref="IrFunction"/> or registered host helper.
/// </summary>
public sealed class IrFunctionSignature
{
    /// <summary>
    /// Maximum number of scalar parameters supported per function or helper (<c>8</c>).
    /// The first 4 arguments pass in hardware registers across all ABIs, and arguments <c>4..7</c> pass via inline context slots.
    /// </summary>
    public const int MaxParameters = 8;

    /// <summary>Gets the function's return type (<see cref="IrType.Void"/>, <see cref="IrType.I32"/>, <see cref="IrType.I64"/>, <see cref="IrType.F32"/>, or <see cref="IrType.F64"/>).</summary>
    public IrType ReturnType { get; }

    /// <summary>Gets the ordered list of scalar parameter types.</summary>
    public ImmutableArray<IrType> Parameters { get; }

    /// <summary>
    /// Initializes a new <see cref="IrFunctionSignature"/>.
    /// </summary>
    /// <param name="returnType">The return type (cannot be <see cref="IrType.Ptr"/>).</param>
    /// <param name="parameters">Up to <see cref="MaxParameters"/> scalar parameter types (cannot be <see cref="IrType.Void"/> or <see cref="IrType.Ptr"/>).</param>
    /// <exception cref="ArgumentException">Thrown if parameter count exceeds <see cref="MaxParameters"/> or an invalid type is specified.</exception>
    public IrFunctionSignature(IrType returnType, params IrType[] parameters)
    {
        if (returnType == IrType.Ptr)
            throw new ArgumentException("Return type cannot be Ptr.", nameof(returnType));

        if (parameters.Length > MaxParameters)
            throw new ArgumentException($"Functions support at most {MaxParameters} scalar parameters.", nameof(parameters));

        for (int i = 0; i < parameters.Length; i++)
        {
            if (parameters[i] is IrType.Void or IrType.Ptr)
                throw new ArgumentException($"Parameter {i} cannot be {parameters[i]}.", nameof(parameters));
        }

        ReturnType = returnType;
        Parameters = [.. parameters];
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var args = string.Join(", ", Parameters.Select(p => p.ToString().ToLowerInvariant()));
        return $"({args}) -> {ReturnType.ToString().ToLowerInvariant()}";
    }
}

/// <summary>
/// Jump-table descriptor referenced by an <see cref="IrOp.Switch"/> instruction.
/// </summary>
public sealed class IrSwitchTable
{
    /// <summary>Gets the label ID jumped to when the switch index is negative or outside <see cref="TargetLabels"/>.</summary>
    public int DefaultLabel { get; }

    /// <summary>Gets the ordered array of label IDs indexed by <c>0 .. TargetLabels.Length - 1</c>.</summary>
    public int[] TargetLabels { get; }

    /// <summary>
    /// Initializes a new <see cref="IrSwitchTable"/>.
    /// </summary>
    /// <param name="defaultLabel">Default fallback label ID.</param>
    /// <param name="targetLabels">Array of target label IDs for dense integer cases.</param>
    public IrSwitchTable(int defaultLabel, int[] targetLabels)
    {
        DefaultLabel = defaultLabel;
        TargetLabels = targetLabels;
    }
}

/// <summary>
/// Argument value-ID list referenced by an <see cref="IrOp.CallLocal"/> or <see cref="IrOp.CallHelper"/> instruction.
/// </summary>
public sealed class IrCallArgs
{
    /// <summary>Gets the ordered array of SSA value IDs passed as arguments to the call.</summary>
    public int[] ArgValueIds { get; }

    /// <summary>
    /// Initializes a new <see cref="IrCallArgs"/>.
    /// </summary>
    /// <param name="argValueIds">Ordered SSA value IDs passed as call arguments.</param>
    public IrCallArgs(int[] argValueIds)
    {
        ArgValueIds = argValueIds;
    }
}

/// <summary>
/// Immutable, flat-stream intermediate representation of a single function within an <see cref="IrModule"/>.
/// </summary>
public sealed class IrFunction
{
    /// <summary>Gets the zero-based function index within its owning <see cref="IrModule"/>.</summary>
    public int Id { get; }

    /// <summary>Gets the function's name.</summary>
    public string Name { get; }

    /// <summary>Gets the function's parameter and return type signature.</summary>
    public IrFunctionSignature Signature { get; }

    /// <summary>Gets the scalar types of all declared mutable locals.</summary>
    public IrType[] Locals { get; }

    /// <summary>Gets the flat array of IR instructions comprising the function body.</summary>
    public IrInstruction[] Instructions { get; }

    /// <summary>Gets the scalar type of every SSA value ID defined in this function.</summary>
    public IrType[] ValueTypes { get; }

    /// <summary>Gets the total number of labels defined in this function.</summary>
    public int LabelCount { get; }

    /// <summary>Gets the jump tables referenced by <see cref="IrOp.Switch"/> instructions.</summary>
    public IrSwitchTable[] SwitchTables { get; }

    /// <summary>Gets the argument lists referenced by call instructions.</summary>
    public IrCallArgs[] CallArgs { get; }

    internal IrFunction(
        int id,
        string name,
        IrFunctionSignature signature,
        IrType[] locals,
        IrInstruction[] instructions,
        IrType[] valueTypes,
        int labelCount,
        IrSwitchTable[] switchTables,
        IrCallArgs[] callArgs)
    {
        Id = id;
        Name = name;
        Signature = signature;
        Locals = locals;
        Instructions = instructions;
        ValueTypes = valueTypes;
        LabelCount = labelCount;
        SwitchTables = switchTables;
        CallArgs = callArgs;
    }
}

/// <summary>
/// Immutable, self-contained compilation unit containing functions, read-only constant data blobs,
/// and expected host helper signatures produced by <see cref="IrModuleBuilder.Build"/>.
/// </summary>
public sealed class IrModule
{
    /// <summary>Gets all functions defined in this module.</summary>
    public ImmutableArray<IrFunction> Functions { get; }

    /// <summary>Gets all immutable constant data blobs embedded in this module.</summary>
    public ImmutableArray<byte[]> ConstData { get; }

    /// <summary>Gets the signatures of all host helpers declared via <see cref="IrModuleBuilder.DeclareHelper"/>.</summary>
    public ImmutableArray<IrFunctionSignature> ExpectedHelpers { get; }

    /// <summary>Gets the number of inline-cache type-profiling sites allocated in this module via <see cref="IrModuleBuilder.AllocateTypeProfileSite"/>.</summary>
    public int TypeProfileSiteCount { get; }

    internal IrModule(
        ImmutableArray<IrFunction> functions,
        ImmutableArray<byte[]> constData,
        ImmutableArray<IrFunctionSignature> expectedHelpers,
        int typeProfileSiteCount = 0)
    {
        Functions = functions;
        ConstData = constData;
        ExpectedHelpers = expectedHelpers;
        TypeProfileSiteCount = typeProfileSiteCount;
    }

    /// <summary>
    /// Gets the <see cref="IrFunction"/> identified by <paramref name="id"/>.
    /// </summary>
    /// <param name="id">The function identifier within this module.</param>
    /// <returns>The corresponding <see cref="IrFunction"/>.</returns>
    public IrFunction GetFunction(FuncId id) => Functions[id.Index];
}
