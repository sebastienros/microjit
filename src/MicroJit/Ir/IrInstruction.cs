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

    /// <summary>Calls a managed host helper registered in <see cref="Runtime.HostHelperRegistry"/> (<see cref="IrInstruction.Aux"/> = helper index).</summary>
    CallHelper,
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

    /// <summary>Gets a 64-bit immediate payload (integer constant, IEEE-754 double bits, byte offset, or auxiliary index).</summary>
    public long Imm { get; init; }
}

/// <summary>
/// Parameter and return type signature for a compiled <see cref="IrFunction"/> or registered host helper.
/// </summary>
public sealed class IrFunctionSignature
{
    /// <summary>
    /// Maximum number of scalar parameters supported per function or helper (<c>4</c>) so arguments pass in registers across all ABIs.
    /// </summary>
    public const int MaxParameters = 4;

    /// <summary>Gets the function's return type (<see cref="IrType.Void"/>, <see cref="IrType.I32"/>, <see cref="IrType.I64"/>, or <see cref="IrType.F64"/>).</summary>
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
        IrCallArgs[] callArgs,
        IrSourceMark[]? sourceMarks = null,
        IrSourceLocation[]? labelLocations = null)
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
        SourceMarks = sourceMarks ?? [];
        LabelLocations = labelLocations ?? [];
    }

    /// <summary>Sparse, index-ordered source positions of the statement-level instructions.</summary>
    internal IrSourceMark[] SourceMarks { get; }

    /// <summary>Source position of each <see cref="IrFunctionBuilder.DefineLabel"/> call, indexed by label id.</summary>
    internal IrSourceLocation[] LabelLocations { get; }

    /// <summary>
    /// Finds the C# source position closest to the instruction at <paramref name="instructionIndex"/>.
    /// </summary>
    /// <param name="instructionIndex">Zero-based index into <see cref="Instructions"/>.</param>
    /// <param name="location">The position of the nearest statement-level builder call, when one was captured.</param>
    /// <returns><see langword="true"/> if a position is known; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// Only statement-level builder calls (stores, branches, returns, structured control flow, buffer windows) capture
    /// their caller. An expression instruction such as an addition reports the statement that consumes it, which is the
    /// first captured position at or after it; when there is none, the last one before it.
    /// </remarks>
    public bool TryGetSourceLocation(int instructionIndex, out IrSourceLocation location)
    {
        var marks = SourceMarks;
        if (marks.Length == 0 || instructionIndex < 0)
        {
            location = default;
            return false;
        }

        // Binary search for the first mark at or after the instruction.
        int lo = 0, hi = marks.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (marks[mid].InstructionIndex < instructionIndex) lo = mid + 1;
            else hi = mid;
        }

        location = marks[lo < marks.Length ? lo : marks.Length - 1].Location;
        return true;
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

    internal IrModule(
        ImmutableArray<IrFunction> functions,
        ImmutableArray<byte[]> constData,
        ImmutableArray<IrFunctionSignature> expectedHelpers)
    {
        Functions = functions;
        ConstData = constData;
        ExpectedHelpers = expectedHelpers;
    }

    /// <summary>
    /// Gets the <see cref="IrFunction"/> identified by <paramref name="id"/>.
    /// </summary>
    /// <param name="id">The function identifier within this module.</param>
    /// <returns>The corresponding <see cref="IrFunction"/>.</returns>
    public IrFunction GetFunction(FuncId id) => Functions[id.Index];
}
