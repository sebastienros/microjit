namespace MicroJit.Ir;

/// <summary>
/// Strongly-typed Intermediate Representation (IR), builder APIs, hoisted buffer window handles,
/// and static SSA/type/dominance verification for MicroJit modules.
/// </summary>
internal static class NamespaceDoc { }

/// <summary>
/// Scalar value types supported by the MicroJit IR.
/// </summary>
public enum IrType : byte
{
    /// <summary>Represents the absence of a value (valid only as a function or helper return type).</summary>
    Void = 0,

    /// <summary>32-bit two's-complement integer.</summary>
    I32 = 1,

    /// <summary>64-bit two's-complement integer.</summary>
    I64 = 2,

    /// <summary>64-bit IEEE-754 double-precision floating-point number.</summary>
    F64 = 3,

    /// <summary>
    /// Internal opaque handle for a statically verified bounds-checked buffer slice (<see cref="ValWindow"/>).
    /// Cannot appear in function signatures, locals, or arithmetic instructions.
    /// </summary>
    Ptr = 4,

    /// <summary>32-bit IEEE-754 single-precision floating-point number.</summary>
    F32 = 5,

    /// <summary>
    /// Unforgeable reference to a managed .NET heap object (<c>class</c>, <see cref="string"/>, or <c>T[]</c>)
    /// accessed within a cooperative no-GC execution region (or GC-tracked reference in the IR interpreter).
    /// Cannot be forged from integers or used in arithmetic; must pass <see cref="IrOp.CheckNotNull"/> before dereferencing.
    /// </summary>
    ObjPtr = 6,
}

/// <summary>
/// Runtime trap codes raised cleanly by compiled or interpreted code without crashing the host process.
/// </summary>
public enum TrapKind : int
{
    /// <summary>No trap occurred.</summary>
    None = 0,

    /// <summary>Explicit trap raised by <see cref="IrFunctionBuilder.Trap"/>.</summary>
    ExplicitTrap = 1,

    /// <summary>Signed or unsigned integer division or remainder by zero.</summary>
    DivideByZero = 2,

    /// <summary>Signed integer division overflow (<c>int.MinValue / -1</c> or <c>long.MinValue / -1</c>).</summary>
    IntegerOverflow = 3,

    /// <summary>Buffer load, store, or <see cref="IrFunctionBuilder.CheckBufWindow"/> slice exceeded buffer bounds.</summary>
    BufferOutOfBounds = 4,

    /// <summary>Buffer access referenced a <see cref="BufferId"/> outside the buffers supplied for the call.</summary>
    InvalidBufferId = 5,

    /// <summary>Attempted to write to, or open a writable window on, a read-only buffer.</summary>
    ReadOnlyBuffer = 6,

    /// <summary>Constant data access referenced an invalid <see cref="DataId"/> or offset past the blob length.</summary>
    DataOutOfBounds = 7,

    /// <summary>Execution exhausted the <see cref="Runtime.ExecutionOptions.Fuel"/> budget.</summary>
    FuelExhausted = 8,

    /// <summary>Local call nesting exceeded <see cref="Runtime.ExecutionOptions.MaxRecursionDepth"/>.</summary>
    StackOverflow = 9,

    /// <summary>A managed callback registered in <see cref="Runtime.HostHelperRegistry"/> threw an exception (re-thrown to caller).</summary>
    HostException = 10,

    /// <summary>Helper call referenced an unregistered <see cref="HelperId"/>.</summary>
    InvalidHelperId = 11,

    /// <summary>Control flow reached an unreachable point.</summary>
    Unreachable = 12,

    /// <summary>Attempted to dereference a <see langword="null"/> managed object reference (<see cref="IrOp.CheckNotNull"/>).</summary>
    NullReference = 13,

    /// <summary>Exact runtime type check (<see cref="IrOp.CheckExactType"/>) failed because the object's concrete type token did not match the expected type.</summary>
    TypeMismatch = 14,
}

/// <summary>
/// Flags describing buffer permissions inside an execution context.
/// </summary>
[Flags]
public enum BufferFlags : uint
{
    /// <summary>No access permissions.</summary>
    None = 0,

    /// <summary>Buffer allows read operations.</summary>
    Readable = 1,

    /// <summary>Buffer allows write operations.</summary>
    Writable = 2,

    /// <summary>Buffer allows both read and write operations.</summary>
    ReadWrite = Readable | Writable,
}

/// <summary>
/// Strongly-typed handle to an <see cref="IrType.I32"/> SSA-like IR value within a function.
/// </summary>
/// <param name="Id">Zero-based value identifier within the owning function.</param>
/// <param name="FunctionId">Identifier of the <see cref="IrFunction"/> that defines this value.</param>
public readonly record struct ValI32(int Id, int FunctionId)
{
    /// <summary>Converts this typed handle into a tagged <see cref="IrValue"/> for generic call APIs.</summary>
    public IrValue AsValue() => new(Id, FunctionId, IrType.I32);

    /// <inheritdoc />
    public override string ToString() => $"v{Id}:i32";
}

/// <summary>
/// Strongly-typed handle to an <see cref="IrType.I64"/> SSA-like IR value within a function.
/// </summary>
/// <param name="Id">Zero-based value identifier within the owning function.</param>
/// <param name="FunctionId">Identifier of the <see cref="IrFunction"/> that defines this value.</param>
public readonly record struct ValI64(int Id, int FunctionId)
{
    /// <summary>Converts this typed handle into a tagged <see cref="IrValue"/> for generic call APIs.</summary>
    public IrValue AsValue() => new(Id, FunctionId, IrType.I64);

    /// <inheritdoc />
    public override string ToString() => $"v{Id}:i64";
}

/// <summary>
/// Strongly-typed handle to an <see cref="IrType.F32"/> SSA-like IR value within a function.
/// </summary>
/// <param name="Id">Zero-based value identifier within the owning function.</param>
/// <param name="FunctionId">Identifier of the <see cref="IrFunction"/> that defines this value.</param>
public readonly record struct ValF32(int Id, int FunctionId)
{
    /// <summary>Converts this typed handle into a tagged <see cref="IrValue"/> for generic call APIs.</summary>
    public IrValue AsValue() => new(Id, FunctionId, IrType.F32);

    /// <inheritdoc />
    public override string ToString() => $"v{Id}:f32";
}

/// <summary>
/// Strongly-typed handle to an <see cref="IrType.F64"/> SSA-like IR value within a function.
/// </summary>
/// <param name="Id">Zero-based value identifier within the owning function.</param>
/// <param name="FunctionId">Identifier of the <see cref="IrFunction"/> that defines this value.</param>
public readonly record struct ValF64(int Id, int FunctionId)
{
    /// <summary>Converts this typed handle into a tagged <see cref="IrValue"/> for generic call APIs.</summary>
    public IrValue AsValue() => new(Id, FunctionId, IrType.F64);

    /// <inheritdoc />
    public override string ToString() => $"v{Id}:f64";
}

/// <summary>
/// Strongly-typed handle to an <see cref="IrType.ObjPtr"/> SSA-like IR value within a function.
/// </summary>
/// <param name="Id">Zero-based value identifier within the owning function.</param>
/// <param name="FunctionId">Identifier of the <see cref="IrFunction"/> that defines this value.</param>
public readonly record struct ValObj(int Id, int FunctionId)
{
    /// <summary>Converts this typed handle into a tagged <see cref="IrValue"/> for generic call APIs.</summary>
    public IrValue AsValue() => new(Id, FunctionId, IrType.ObjPtr);

    /// <inheritdoc />
    public override string ToString() => $"v{Id}:obj";
}

/// <summary>
/// Strongly-typed handle to a bounds-checked buffer or managed object slice whose base address and byte length
/// were verified once by <see cref="IrFunctionBuilder.CheckBufWindow"/> or <see cref="IrFunctionBuilder.ObjSliceWindow"/>.
/// </summary>
/// <param name="Id">Zero-based value identifier within the owning function.</param>
/// <param name="FunctionId">Identifier of the <see cref="IrFunction"/> that defines this window.</param>
/// <param name="ByteLength">Verified contiguous byte length accessible from this window.</param>
/// <param name="IsWritable"><see langword="true"/> if the window was validated for writes as well as reads.</param>
/// <remarks>
/// Cannot be forged from integers, stored in locals, or returned from a function.
/// <see cref="IrVerifier"/> statically proves every <c>WindowLoad*</c> and <c>WindowStore*</c> offset lies within
/// <c>[0, ByteLength - accessSize]</c> and is dominated by the window definition.
/// </remarks>
public readonly record struct ValWindow(int Id, int FunctionId, int ByteLength, bool IsWritable)
{
    /// <inheritdoc />
    public override string ToString() => $"w{Id}:win[{(IsWritable ? "rw" : "r")},{ByteLength}]";
}

/// <summary>
/// Tagged union handle for generic IR APIs such as <see cref="IrFunctionBuilder.CallLocal"/> and <see cref="IrFunctionBuilder.CallHelper"/>.
/// </summary>
/// <param name="Id">Zero-based value identifier within the owning function, or <c>-1</c> for <see cref="None"/>.</param>
/// <param name="FunctionId">Identifier of the owning <see cref="IrFunction"/>, or <c>-1</c> for <see cref="None"/>.</param>
/// <param name="Type">The scalar <see cref="IrType"/> of the value.</param>
public readonly record struct IrValue(int Id, int FunctionId, IrType Type)
{
    /// <summary>Sentinel value representing a <see cref="IrType.Void"/> result.</summary>
    public static readonly IrValue None = new(-1, -1, IrType.Void);

    /// <summary>Gets a value indicating whether this handle refers to a non-void SSA value.</summary>
    public bool IsValid => Id >= 0 && Type != IrType.Void;

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"v{Id}:{Type.ToString().ToLowerInvariant()}" : "void";
}

/// <summary>
/// Strongly-typed handle to a mutable <see cref="IrType.I32"/> local variable declared via <see cref="IrFunctionBuilder.DeclareLocalI32"/>.
/// </summary>
/// <param name="Index">Zero-based local slot index within the owning function.</param>
/// <param name="FunctionId">Identifier of the owning <see cref="IrFunction"/>.</param>
public readonly record struct LocalI32(int Index, int FunctionId)
{
    /// <inheritdoc />
    public override string ToString() => $"loc{Index}:i32";
}

/// <summary>
/// Strongly-typed handle to a mutable <see cref="IrType.I64"/> local variable declared via <see cref="IrFunctionBuilder.DeclareLocalI64"/>.
/// </summary>
/// <param name="Index">Zero-based local slot index within the owning function.</param>
/// <param name="FunctionId">Identifier of the owning <see cref="IrFunction"/>.</param>
public readonly record struct LocalI64(int Index, int FunctionId)
{
    /// <inheritdoc />
    public override string ToString() => $"loc{Index}:i64";
}

/// <summary>
/// Strongly-typed handle to a mutable <see cref="IrType.F32"/> local variable declared via <see cref="IrFunctionBuilder.DeclareLocalF32"/>.
/// </summary>
/// <param name="Index">Zero-based local slot index within the owning function.</param>
/// <param name="FunctionId">Identifier of the owning <see cref="IrFunction"/>.</param>
public readonly record struct LocalF32(int Index, int FunctionId)
{
    /// <inheritdoc />
    public override string ToString() => $"loc{Index}:f32";
}

/// <summary>
/// Strongly-typed handle to a mutable <see cref="IrType.F64"/> local variable declared via <see cref="IrFunctionBuilder.DeclareLocalF64"/>.
/// </summary>
/// <param name="Index">Zero-based local slot index within the owning function.</param>
/// <param name="FunctionId">Identifier of the owning <see cref="IrFunction"/>.</param>
public readonly record struct LocalF64(int Index, int FunctionId)
{
    /// <inheritdoc />
    public override string ToString() => $"loc{Index}:f64";
}

/// <summary>
/// Strongly-typed handle to a mutable <see cref="IrType.ObjPtr"/> local variable declared via <see cref="IrFunctionBuilder.DeclareLocalObj"/>.
/// </summary>
/// <param name="Index">Zero-based local slot index within the owning function.</param>
/// <param name="FunctionId">Identifier of the owning <see cref="IrFunction"/>.</param>
public readonly record struct LocalObj(int Index, int FunctionId)
{
    /// <inheritdoc />
    public override string ToString() => $"loc{Index}:obj";
}

/// <summary>
/// Strongly-typed branch target label declared via <see cref="IrFunctionBuilder.DefineLabel"/> and placed with <see cref="IrFunctionBuilder.MarkLabel"/>.
/// </summary>
/// <param name="Id">Zero-based label identifier within the owning function.</param>
/// <param name="FunctionId">Identifier of the owning <see cref="IrFunction"/>.</param>
public readonly record struct IrLabel(int Id, int FunctionId)
{
    /// <inheritdoc />
    public override string ToString() => $"L{Id}";
}

/// <summary>
/// Identifies a bounds-checked memory buffer slot supplied at invocation time (for example <c>new BufferId(0)</c>).
/// </summary>
/// <param name="Index">Zero-based buffer slot index bound by the invocation overload.</param>
public readonly record struct BufferId(int Index)
{
    /// <inheritdoc />
    public override string ToString() => $"buf{Index}";
}

/// <summary>
/// Identifies an immutable read-only byte blob embedded in a module's constant data section via <see cref="IrModuleBuilder.AddConstData(ReadOnlySpan{byte})"/>.
/// </summary>
/// <param name="Index">Zero-based constant data blob index within the module.</param>
public readonly record struct DataId(int Index)
{
    /// <inheritdoc />
    public override string ToString() => $"data{Index}";
}

/// <summary>
/// Identifies a managed host helper declared via <see cref="IrModuleBuilder.DeclareHelper"/> and registered in <see cref="Runtime.HostHelperRegistry"/>.
/// </summary>
/// <param name="Index">Zero-based helper slot index within the module and registry.</param>
public readonly record struct HelperId(int Index)
{
    /// <inheritdoc />
    public override string ToString() => $"helper{Index}";
}

/// <summary>
/// Identifies a function compiled within the same <see cref="IrModule"/>.
/// </summary>
/// <param name="Index">Zero-based function index within <see cref="IrModule.Functions"/>.</param>
public readonly record struct FuncId(int Index)
{
    /// <inheritdoc />
    public override string ToString() => $"fn{Index}";
}
