using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Expressions;

/// <summary>
/// High-level, NativeAOT-safe expression tree API inspired by <c>System.Linq.Expressions</c> that lowers
/// cleanly to verified <see cref="MicroJit.Ir"/> and compiles to native x64/ARM64 machine code or the IR interpreter.
/// </summary>
internal static class NamespaceDoc { }

/// <summary>
/// Value types supported by the <see cref="JitExpression"/> AST.
/// </summary>
public enum JitType : byte
{
    /// <summary>Absence of a value (statements, void blocks, and <c>Action</c> lambdas).</summary>
    Void = 0,

    /// <summary>Boolean value (<see langword="true"/> or <see langword="false"/>); lowers to <see cref="IrType.I32"/> (<c>1</c>/<c>0</c>).</summary>
    Bool = 1,

    /// <summary>32-bit signed two's-complement integer; lowers to <see cref="IrType.I32"/>.</summary>
    Int32 = 2,

    /// <summary>64-bit signed two's-complement integer; lowers to <see cref="IrType.I64"/>.</summary>
    Int64 = 3,

    /// <summary>64-bit IEEE-754 double-precision floating-point number; lowers to <see cref="IrType.F64"/>.</summary>
    Double = 4,

    /// <summary>
    /// Scoped, statically bounds-checked buffer slice handle created by <see cref="JitExpression.UsingWindow"/>.
    /// Cannot be stored in mutable variables, passed as a function parameter, or returned from a lambda.
    /// </summary>
    BufferWindow = 5,

    /// <summary>
    /// Opaque, GC-safe generational handle referencing a managed .NET object or delegate (backed by a per-call <see cref="HandleTable"/>;
    /// lowers to <see cref="IrType.I64"/> with <c>0L</c> representing <see langword="null"/>).
    /// </summary>
    Object = 6,

    /// <summary>32-bit IEEE-754 single-precision floating-point number; lowers to <see cref="IrType.F32"/>.</summary>
    Single = 7,

    /// <summary>
    /// Scoped, physically-promoted unmanaged .NET value type (<c>struct</c>) created via
    /// <see cref="JitExpression.StructVariable{TStruct}(string?)"/> or <see cref="JitExpression.NewStruct{TStruct}(ValueTuple{JitField, JitExpression}[])"/>.
    /// Lowered into independent scalar IR locals during compilation; cannot appear in function signatures or escape to IR.
    /// </summary>
    Struct = 8,
}

/// <summary>
/// Describes the node kind of a <see cref="JitExpression"/>.
/// </summary>
public enum JitExpressionType
{
    // --- Leaves ---

    /// <summary>A compile-time scalar constant (<see cref="JitConstantExpression"/>).</summary>
    Constant,

    /// <summary>The default value of a <see cref="JitType"/> (<see cref="JitDefaultExpression"/>).</summary>
    Default,

    /// <summary>A parameter, block-scoped local variable, or scoped window handle (<see cref="JitParameterExpression"/>).</summary>
    Parameter,

    // --- Arithmetic ---

    /// <summary>Addition (<c>a + b</c>).</summary>
    Add,

    /// <summary>Subtraction (<c>a - b</c>).</summary>
    Subtract,

    /// <summary>Multiplication (<c>a * b</c>).</summary>
    Multiply,

    /// <summary>Signed integer or floating-point division (<c>a / b</c>).</summary>
    Divide,

    /// <summary>Signed integer remainder (<c>a % b</c>).</summary>
    Modulo,

    /// <summary>Unsigned integer division (<c>(uint)a / (uint)b</c> or <c>(ulong)a / (ulong)b</c>).</summary>
    DivideUnsigned,

    /// <summary>Unsigned integer remainder (<c>(uint)a % (uint)b</c> or <c>(ulong)a % (ulong)b</c>).</summary>
    ModuloUnsigned,

    /// <summary>Arithmetic negation (<c>-a</c>).</summary>
    Negate,

    /// <summary>Unary plus identity (<c>+a</c>).</summary>
    UnaryPlus,

    // --- Bitwise, Bit Manipulation & Shifts ---

    /// <summary>Bitwise or non-short-circuiting boolean AND (<c>a &amp; b</c>).</summary>
    And,

    /// <summary>Bitwise or non-short-circuiting boolean OR (<c>a | b</c>).</summary>
    Or,

    /// <summary>Bitwise or boolean XOR (<c>a ^ b</c>).</summary>
    ExclusiveOr,

    /// <summary>Bitwise ones' complement (<c>~a</c>).</summary>
    OnesComplement,

    /// <summary>Left shift (<c>a &lt;&lt; b</c>).</summary>
    LeftShift,

    /// <summary>Arithmetic (signed) right shift (<c>a &gt;&gt; b</c>).</summary>
    RightShift,

    /// <summary>Logical (unsigned) right shift (<c>a &gt;&gt;&gt; b</c>).</summary>
    UnsignedRightShift,

    /// <summary>Count leading zero bits (<c>BitOperations.LeadingZeroCount</c>).</summary>
    LeadingZeroCount,

    /// <summary>Count trailing zero bits (<c>BitOperations.TrailingZeroCount</c>).</summary>
    TrailingZeroCount,

    /// <summary>Population count of set 1-bits (<c>BitOperations.PopCount</c>).</summary>
    PopCount,

    // --- Logical ---

    /// <summary>Short-circuiting boolean AND (<c>a &amp;&amp; b</c>).</summary>
    AndAlso,

    /// <summary>Short-circuiting boolean OR (<c>a || b</c>).</summary>
    OrElse,

    /// <summary>Logical boolean negation (<c>!a</c>).</summary>
    Not,

    // --- Comparisons ---

    /// <summary>Equality comparison (<c>a == b</c>).</summary>
    Equal,

    /// <summary>Inequality comparison (<c>a != b</c>).</summary>
    NotEqual,

    /// <summary>Signed or floating-point less-than comparison (<c>a &lt; b</c>).</summary>
    LessThan,

    /// <summary>Signed or floating-point less-than-or-equal comparison (<c>a &lt;= b</c>).</summary>
    LessThanOrEqual,

    /// <summary>Signed or floating-point greater-than comparison (<c>a &gt; b</c>).</summary>
    GreaterThan,

    /// <summary>Signed or floating-point greater-than-or-equal comparison (<c>a &gt;= b</c>).</summary>
    GreaterThanOrEqual,

    /// <summary>Unsigned 32-bit or 64-bit less-than comparison (<c>(uint)a &lt; (uint)b</c> or <c>(ulong)a &lt; (ulong)b</c>).</summary>
    LessThanUnsigned,

    /// <summary>Unsigned 32-bit or 64-bit less-than-or-equal comparison (<c>(uint)a &lt;= (uint)b</c> or <c>(ulong)a &lt;= (ulong)b</c>).</summary>
    LessThanOrEqualUnsigned,

    /// <summary>Unsigned 32-bit or 64-bit greater-than comparison (<c>(uint)a &gt; (uint)b</c> or <c>(ulong)a &gt; (ulong)b</c>).</summary>
    GreaterThanUnsigned,

    /// <summary>Unsigned 32-bit or 64-bit greater-than-or-equal comparison (<c>(uint)a &gt;= (uint)b</c> or <c>(ulong)a &gt;= (ulong)b</c>).</summary>
    GreaterThanOrEqualUnsigned,

    // --- Conversions & Math ---

    /// <summary>Scalar type conversion (sign-extending for integers, truncating/saturating for float-to-int).</summary>
    Convert,

    /// <summary>Zero-extending unsigned 32-bit to 64-bit integer conversion.</summary>
    ConvertUnsigned,

    /// <summary>Bit-preserving reinterpretation between <see cref="JitType.Int64"/>/<see cref="JitType.Double"/> or <see cref="JitType.Int32"/>/<see cref="JitType.Single"/>.</summary>
    BitCast,

    /// <summary>IEEE-754 single- or double-precision square root.</summary>
    Sqrt,

    /// <summary>Single- or double-precision absolute value.</summary>
    Abs,

    /// <summary>Single- or double-precision floor (round toward negative infinity).</summary>
    Floor,

    /// <summary>Single- or double-precision ceiling (round toward positive infinity).</summary>
    Ceiling,

    /// <summary>Single- or double-precision minimum of two values.</summary>
    Min,

    /// <summary>Single- or double-precision maximum of two values.</summary>
    Max,

    /// <summary>IEEE-754 single- or double-precision fused multiply-add (<c>a * b + c</c>; <see cref="JitFmaExpression"/>).</summary>
    FusedMultiplyAdd,

    /// <summary>Double-precision sine (<c>Math.Sin</c>; lowers to direct native <c>libm</c>).</summary>
    Sin,

    /// <summary>Double-precision cosine (<c>Math.Cos</c>; lowers to direct native <c>libm</c>).</summary>
    Cos,

    /// <summary>Double-precision tangent (<c>Math.Tan</c>; lowers to direct native <c>libm</c>).</summary>
    Tan,

    /// <summary>Double-precision arcsine (<c>Math.Asin</c>; lowers to direct native <c>libm</c>).</summary>
    Asin,

    /// <summary>Double-precision arccosine (<c>Math.Acos</c>; lowers to direct native <c>libm</c>).</summary>
    Acos,

    /// <summary>Double-precision arctangent (<c>Math.Atan</c>; lowers to direct native <c>libm</c>).</summary>
    Atan,

    /// <summary>Double-precision hyperbolic sine (<c>Math.Sinh</c>; lowers to direct native <c>libm</c>).</summary>
    Sinh,

    /// <summary>Double-precision hyperbolic cosine (<c>Math.Cosh</c>; lowers to direct native <c>libm</c>).</summary>
    Cosh,

    /// <summary>Double-precision hyperbolic tangent (<c>Math.Tanh</c>; lowers to direct native <c>libm</c>).</summary>
    Tanh,

    /// <summary>Double-precision exponential (<c>Math.Exp</c>; lowers to direct native <c>libm</c>).</summary>
    Exp,

    /// <summary>Double-precision natural logarithm (<c>Math.Log</c>; lowers to direct native <c>libm</c>).</summary>
    Log,

    /// <summary>Double-precision base-10 logarithm (<c>Math.Log10</c>; lowers to direct native <c>libm</c>).</summary>
    Log10,

    /// <summary>Double-precision base-2 logarithm (<c>Math.Log2</c>; lowers to direct native <c>libm</c>).</summary>
    Log2,

    /// <summary>Double-precision power (<c>Math.Pow</c>; lowers to direct native <c>libm</c>).</summary>
    Pow,

    /// <summary>Double-precision two-argument arctangent (<c>Math.Atan2</c>; lowers to direct native <c>libm</c>).</summary>
    Atan2,

    // --- Assignments ---

    /// <summary>Variable or parameter assignment (<c>x = value</c>).</summary>
    Assign,

    /// <summary>Compound addition assignment (<c>x += value</c>).</summary>
    AddAssign,

    /// <summary>Compound subtraction assignment (<c>x -= value</c>).</summary>
    SubtractAssign,

    /// <summary>Compound multiplication assignment (<c>x *= value</c>).</summary>
    MultiplyAssign,

    /// <summary>Compound division assignment (<c>x /= value</c>).</summary>
    DivideAssign,

    /// <summary>Compound remainder assignment (<c>x %= value</c>).</summary>
    ModuloAssign,

    /// <summary>Compound bitwise/boolean AND assignment (<c>x &amp;= value</c>).</summary>
    AndAssign,

    /// <summary>Compound bitwise/boolean OR assignment (<c>x |= value</c>).</summary>
    OrAssign,

    /// <summary>Compound bitwise/boolean XOR assignment (<c>x ^= value</c>).</summary>
    ExclusiveOrAssign,

    /// <summary>Compound left-shift assignment (<c>x &lt;&lt;= value</c>).</summary>
    LeftShiftAssign,

    /// <summary>Compound arithmetic right-shift assignment (<c>x &gt;&gt;= value</c>).</summary>
    RightShiftAssign,

    /// <summary>Prefix increment (<c>++x</c>).</summary>
    PreIncrementAssign,

    /// <summary>Prefix decrement (<c>--x</c>).</summary>
    PreDecrementAssign,

    /// <summary>Postfix increment (<c>x++</c>).</summary>
    PostIncrementAssign,

    /// <summary>Postfix decrement (<c>x--</c>).</summary>
    PostDecrementAssign,

    // --- Control Flow ---

    /// <summary>Lexically scoped sequence of expressions with optional local variables (<see cref="JitBlockExpression"/>).</summary>
    Block,

    /// <summary>Conditional branch or ternary expression (<see cref="JitConditionalExpression"/>).</summary>
    Conditional,

    /// <summary>Branchless eager ternary conditional selection (<c>test ? ifTrue : ifFalse</c>; <see cref="JitConditionalExpression"/> with <see cref="JitConditionalExpression.IsBranchless"/>).</summary>
    Select,

    /// <summary>Unconditional loop with optional break/continue labels and fuel guard (<see cref="JitLoopExpression"/>).</summary>
    Loop,

    /// <summary>Condition-tested while loop (<see cref="JitWhileExpression"/>).</summary>
    While,

    /// <summary>Structured C#-style for loop (<see cref="JitForExpression"/>).</summary>
    For,

    /// <summary>Multi-way integer switch statement or expression (<see cref="JitSwitchExpression"/>).</summary>
    Switch,

    /// <summary>Unconditional jump, break, continue, or return (<see cref="JitGotoExpression"/>).</summary>
    Goto,

    /// <summary>Label target placement with optional default value (<see cref="JitLabelExpression"/>).</summary>
    Label,

    /// <summary>Raises a sandboxed runtime <see cref="TrapKind"/> (<see cref="JitTrapExpression"/>).</summary>
    Trap,

    /// <summary>Explicitly deducts execution fuel (<see cref="JitCheckFuelExpression"/>).</summary>
    CheckFuel,

    // --- Functions & Calls ---

    /// <summary>A parameterized function definition (<see cref="JitLambdaExpression"/>).</summary>
    Lambda,

    /// <summary>A call to a module function or registered host helper (<see cref="JitCallExpression"/>).</summary>
    Call,

    /// <summary>A zero-stack-growth guaranteed tail call to a module function (<see cref="JitCallExpression"/> with <see cref="JitCallExpression.IsTailCall"/>).</summary>
    TailCall,

    /// <summary>An invocation of a .NET delegate passed as an argument or bound at compile time (<see cref="JitInvokeExpression"/>).</summary>
    Invoke,

    // --- Memory-Safe Buffers, Windows, Constant Data & SIMD Scans ---

    /// <summary>Queries the byte length of a bound buffer (<see cref="JitBufferLengthExpression"/>).</summary>
    BufferLength,

    /// <summary>Bounds-checked load from a bound buffer (<see cref="JitBufferLoadExpression"/>).</summary>
    BufferLoad,

    /// <summary>Bounds-checked store into a writable bound buffer (<see cref="JitBufferStoreExpression"/>).</summary>
    BufferStore,

    /// <summary>Lexically scoped hoisted bounds-checked buffer window (<see cref="JitWindowScopeExpression"/>).</summary>
    WindowScope,

    /// <summary>Statically verified zero-overhead load from a scoped buffer window (<see cref="JitWindowLoadExpression"/>).</summary>
    WindowLoad,

    /// <summary>Statically verified zero-overhead store into a writable scoped buffer window (<see cref="JitWindowStoreExpression"/>).</summary>
    WindowStore,

    /// <summary>Queries the byte length of an embedded constant data blob (<see cref="JitDataLengthExpression"/>).</summary>
    DataLength,

    /// <summary>Bounds-checked load from an embedded constant data blob (<see cref="JitDataLoadExpression"/>).</summary>
    DataLoad,

    /// <summary>Compares a buffer slice against a constant data blob slice (<see cref="JitScanExpression"/>).</summary>
    MatchBytes,

    /// <summary>SIMD-accelerated bulk copy of bytes from a constant data blob into a writable buffer (<see cref="JitScanExpression"/>).</summary>
    CopyDataToBuf,

    /// <summary>SIMD-accelerated search for a UTF-16 code unit in a buffer (<see cref="JitScanExpression"/>).</summary>
    FindChar,

    /// <summary>SIMD-accelerated search for a UTF-16 code unit in an inclusive range (<see cref="JitScanExpression"/>).</summary>
    FindCharRange,

    /// <summary>SIMD-accelerated search for a UTF-16 code unit matching a 128-bit ASCII bitmap (<see cref="JitScanExpression"/>).</summary>
    FindCharBitmap,

    /// <summary>SIMD-accelerated skip past UTF-16 code units in an inclusive range (<see cref="JitScanExpression"/>).</summary>
    SkipCharRange,

    /// <summary>SIMD-accelerated skip past UTF-16 code units matching a 128-bit ASCII bitmap (<see cref="JitScanExpression"/>).</summary>
    SkipCharBitmap,

    /// <summary>SIMD-accelerated search for a byte in a buffer (<see cref="JitScanExpression"/>).</summary>
    FindByte,

    // --- .NET Struct Field Accessors & Physical Promotion ---

    /// <summary>Reads or targets a scalar field on a struct window, local struct variable, or inline struct constructor (<see cref="JitFieldAccessExpression"/>).</summary>
    FieldAccess,

    /// <summary>Lexically scoped hoisted bounds-checked unmanaged struct element window (<see cref="JitStructScopeExpression"/>).</summary>
    StructScope,

    /// <summary>Byte-offset stepped loop over every unmanaged struct element in a buffer (<see cref="JitForEachStructExpression"/>).</summary>
    ForEachStruct,

    /// <summary>Physically-promoted inline unmanaged struct value constructor (<see cref="JitNewStructExpression"/>).</summary>
    NewStruct,

    /// <summary>Writes scalar fields of a struct value into a writable scoped struct window (<see cref="JitStoreStructExpression"/>).</summary>
    StoreStruct,

    // --- .NET Reference-Type (Class, String & Array) Accessors ---

    /// <summary>Explicitly null-checks a managed object reference, trapping with <see cref="TrapKind.NullReference"/> when <see langword="null"/> (<see cref="JitCheckNotNullExpression"/>).</summary>
    CheckNotNull,

    /// <summary>Reads the UTF-16 character length of a managed <see cref="string"/> (<see cref="JitStringLengthExpression"/>).</summary>
    StringLength,

    /// <summary>Bounds-checked UTF-16 code unit load from a managed <see cref="string"/> (<see cref="JitStringCharExpression"/>).</summary>
    StringChar,

    /// <summary>Lexically scoped hoisted bounds-checked read-only UTF-16 slice window over a managed <see cref="string"/> (<see cref="JitStringSliceScopeExpression"/>).</summary>
    StringSliceScope,

    /// <summary>Reads the 32-bit element length of a managed single-dimensional array <c>T[]</c> (<see cref="JitArrayLengthExpression"/>).</summary>
    ArrayLength,

    /// <summary>Bounds-checked element load from a managed single-dimensional array <c>T[]</c> (<see cref="JitArrayGetExpression"/>).</summary>
    ArrayGet,

    /// <summary>Bounds-checked scalar element store into a managed single-dimensional array <c>T[]</c> (<see cref="JitArraySetExpression"/>).</summary>
    ArraySet,

    /// <summary>Lexically scoped hoisted bounds-checked element slice window over a managed single-dimensional unmanaged array <c>T[]</c> (<see cref="JitArraySliceScopeExpression"/>).</summary>
    ArraySliceScope,

    /// <summary>Bounds-checked loop over every element of a managed single-dimensional array <c>T[]</c> (<see cref="JitForEachArrayExpression"/>).</summary>
    ForEachArray,

    // --- Guarded Devirtualization & Inline-Cached Type Dispatch ---

    /// <summary>Exact runtime type identity test returning <see cref="JitType.Bool"/> (<c>obj != null &amp;&amp; obj.GetType() == typeof(T)</c>; <see cref="JitIsExactTypeExpression"/>).</summary>
    IsExactType,

    /// <summary>Asserts an exact runtime concrete type, trapping with <see cref="TrapKind.TypeMismatch"/> on mismatch (<see cref="JitCheckExactTypeExpression"/>).</summary>
    CheckExactType,

    /// <summary>Single-type guarded fast path with fallback branch (<see cref="JitGuardTypeExpression"/>).</summary>
    GuardType,

    /// <summary>Multi-type guarded dispatch with optional Tier-0/Tier-1 monomorphic/bimorphic inline cache (<see cref="JitTypeDispatchExpression"/>).</summary>
    TypeDispatch,
}

/// <summary>
/// Element width and representation for buffer, window, and constant-data memory accesses.
/// </summary>
public enum JitMemoryElementKind : byte
{
    /// <summary>Unsigned 8-bit byte (zero-extended to <see cref="JitType.Int32"/>).</summary>
    UInt8 = 0,

    /// <summary>Unsigned 16-bit little-endian integer / UTF-16 code unit (zero-extended to <see cref="JitType.Int32"/>).</summary>
    UInt16 = 1,

    /// <summary>32-bit little-endian signed integer (<see cref="JitType.Int32"/>).</summary>
    Int32 = 2,

    /// <summary>64-bit little-endian signed integer (<see cref="JitType.Int64"/>).</summary>
    Int64 = 3,

    /// <summary>64-bit little-endian IEEE-754 double (<see cref="JitType.Double"/>).</summary>
    Double = 4,

    /// <summary>32-bit little-endian IEEE-754 single (<see cref="JitType.Single"/>).</summary>
    Single = 5,
}

/// <summary>
/// Specifies the control-flow intent of a <see cref="JitGotoExpression"/>.
/// </summary>
public enum JitGotoKind : byte
{
    /// <summary>Unconditional jump to a <see cref="JitLabelTarget"/>.</summary>
    Goto = 0,

    /// <summary>Exits an enclosing loop or block via its break <see cref="JitLabelTarget"/>.</summary>
    Break = 1,

    /// <summary>Jumps to the next iteration of an enclosing loop via its continue <see cref="JitLabelTarget"/>.</summary>
    Continue = 2,

    /// <summary>Returns immediately from the enclosing lambda (or jumps to a return <see cref="JitLabelTarget"/>).</summary>
    Return = 3,
}

/// <summary>
/// Represents the target of a <see cref="JitGotoExpression"/> and the marker of a <see cref="JitLabelExpression"/>.
/// Identity is based on object reference, matching <c>System.Linq.Expressions.LabelTarget</c>.
/// </summary>
public sealed class JitLabelTarget
{
    /// <summary>Gets the optional human-readable label name for debugging.</summary>
    public string? Name { get; }

    /// <summary>Gets the <see cref="JitType"/> of value carried when jumping to this label, or <see cref="JitType.Void"/>.</summary>
    public JitType Type { get; }

    internal JitLabelTarget(JitType type, string? name)
    {
        if (type is JitType.BufferWindow or JitType.Struct)
            throw new ArgumentException($"A label target cannot carry a {type} value.", nameof(type));
        Type = type;
        Name = name;
    }

    /// <inheritdoc />
    public override string ToString() => Name is { Length: > 0 } ? Name : $"Label({Type})";
}

/// <summary>
/// Represents a single case branch of a <see cref="JitSwitchExpression"/>, matching one or more 32-bit integer values.
/// </summary>
public sealed class JitSwitchCase
{
    /// <summary>Gets the distinct 32-bit integer values that select this case.</summary>
    public ImmutableArray<int> TestValues { get; }

    /// <summary>Gets the expression executed when the switch value matches any element of <see cref="TestValues"/>.</summary>
    public JitExpression Body { get; }

    internal JitSwitchCase(ImmutableArray<int> testValues, JitExpression body)
    {
        TestValues = testValues;
        Body = body;
    }

    /// <summary>
    /// Creates a new <see cref="JitSwitchCase"/> if <paramref name="body"/> differs from <see cref="Body"/>; otherwise returns this instance.
    /// </summary>
    /// <param name="body">The updated case body expression.</param>
    /// <returns>This instance if unchanged, or a new <see cref="JitSwitchCase"/> with the updated body.</returns>
    public JitSwitchCase Update(JitExpression body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return ReferenceEquals(body, Body) ? this : new JitSwitchCase(TestValues, body);
    }
}

/// <summary>
/// Strongly-typed symbol referencing a function declared in a <see cref="JitProgramBuilder"/> for local or recursive <see cref="JitExpression.Call(JitFunctionSymbol, JitExpression[])"/> calls.
/// </summary>
public sealed class JitFunctionSymbol
{
    /// <summary>Gets the underlying IR <see cref="FuncId"/> assigned to this function.</summary>
    public FuncId Id { get; }

    /// <summary>Gets the function's name.</summary>
    public string Name { get; }

    /// <summary>Gets the function's high-level return type.</summary>
    public JitType ReturnType { get; }

    /// <summary>Gets the ordered high-level parameter types of this function.</summary>
    public ImmutableArray<JitType> ParameterTypes { get; }

    internal JitFunctionSymbol(FuncId id, string name, JitType returnType, ImmutableArray<JitType> parameterTypes)
    {
        Id = id;
        Name = name;
        ReturnType = returnType;
        ParameterTypes = parameterTypes;
    }

    /// <inheritdoc />
    public override string ToString() => $"{Name}({string.Join(", ", ParameterTypes)}) -> {ReturnType}";
}

/// <summary>
/// Strongly-typed symbol referencing a managed host helper registered in a <see cref="JitProgramBuilder"/> or <see cref="JitCompileOptions"/>.
/// </summary>
public sealed class JitHelperSymbol
{
    /// <summary>Gets the underlying IR <see cref="HelperId"/> assigned to this helper.</summary>
    public HelperId Id { get; }

    /// <summary>Gets the optional helper name for diagnostics.</summary>
    public string? Name { get; }

    /// <summary>Gets the helper's high-level return type.</summary>
    public JitType ReturnType { get; }

    /// <summary>Gets the ordered high-level parameter types of this helper.</summary>
    public ImmutableArray<JitType> ParameterTypes { get; }

    internal JitHelperSymbol(HelperId id, string? name, JitType returnType, ImmutableArray<JitType> parameterTypes)
    {
        Id = id;
        Name = name;
        ReturnType = returnType;
        ParameterTypes = parameterTypes;
    }

    /// <inheritdoc />
    public override string ToString() => $"{Name ?? Id.ToString()}({string.Join(", ", ParameterTypes)}) -> {ReturnType}";
}

/// <summary>
/// Configuration options for compiling a standalone <see cref="JitLambdaExpression"/> via <see cref="JitLambdaExpression.Compile"/>.
/// </summary>
public sealed class JitCompileOptions
{
    /// <summary>
    /// Gets or sets the target execution backend (<see cref="JitBackendKind.Auto"/> by default).
    /// </summary>
    public JitBackendKind Backend { get; set; } = JitBackendKind.Auto;

    /// <summary>
    /// Gets or sets the default <see cref="Runtime.ExecutionOptions"/> (fuel and recursion limits) used by compiled delegates and invocations.
    /// </summary>
    public ExecutionOptions ExecutionOptions { get; set; } = ExecutionOptions.Default;

    /// <summary>
    /// Gets or sets an optional <see cref="HostHelperRegistry"/> supplying managed callbacks referenced by <see cref="JitHelperSymbol"/> calls.
    /// </summary>
    public HostHelperRegistry? Helpers { get; set; }

    /// <summary>
    /// Gets or sets optional read-only constant data blobs referenced by <see cref="DataId"/> indices inside the expression.
    /// </summary>
    public IReadOnlyList<byte[]>? ConstData { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the lowered <see cref="IrModule"/> is retained after native code generation
    /// (<see langword="true"/> by default). Setting this to <see langword="false"/> reduces steady-state GC heap usage.
    /// </summary>
    public bool RetainIr { get; set; } = true;

    /// <summary>
    /// Gets or sets optional immutable per-module state exposed to host helpers via <see cref="ExecutionHost.ModuleState"/>.
    /// </summary>
    public object? ModuleState { get; set; }

    /// <summary>
    /// Gets or sets an optional scoped <see cref="Runtime.CodeArena"/> for allocating this expression's executable machine code.
    /// When <see langword="null"/>, <see cref="Runtime.CodeArena.Shared"/> is used.
    /// </summary>
    public CodeArena? CodeArena { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether native code compilation should append function symbol entries to
    /// <c>/tmp/perf-&lt;pid&gt;.map</c> on Linux/Unix for <c>perf</c> profiling (<see langword="false"/> by default).
    /// </summary>
    public bool EmitPerfMap { get; set; }

    /// <summary>
    /// Gets or sets the optimization preset or custom <see cref="OptimizationOptions"/> controlling compile-time,
    /// runtime-speed, and code-size trade-offs (<see cref="OptimizationLevel.O1"/> by default).
    /// </summary>
    public OptimizationOptions Optimization { get; set; } = OptimizationOptions.O1;

    /// <summary>
    /// Gets or sets optional per-function adaptive tiered compilation settings (<see cref="TieringOptions.Disabled"/> by default).
    /// </summary>
    public TieringOptions Tiering { get; set; }

    internal CompilationOptions ToCompilationOptions() => new()
    {
        Backend = Backend,
        RetainIr = RetainIr,
        ModuleState = ModuleState,
        CodeArena = CodeArena,
        EmitPerfMap = EmitPerfMap,
        Optimization = Optimization,
        Tiering = Tiering,
    };
}

internal static class JitTypeHelpers
{
    [ThreadStatic]
    private static HandleTable? t_cachedHandleTable;

    public static HandleTable RentHandleTable()
    {
        var table = t_cachedHandleTable;
        if (table is not null)
        {
            t_cachedHandleTable = null;
            return table;
        }
        return new HandleTable(16);
    }

    public static void ReturnHandleTable(HandleTable table)
    {
        table.Clear();
        t_cachedHandleTable ??= table;
    }

    public static IrType ToIrType(this JitType type) => type switch
    {
        JitType.Void => IrType.Void,
        JitType.Bool => IrType.I32,
        JitType.Int32 => IrType.I32,
        JitType.Int64 => IrType.I64,
        JitType.Single => IrType.F32,
        JitType.Double => IrType.F64,
        JitType.BufferWindow => IrType.Ptr,
        JitType.Object => IrType.I64,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown JitType."),
    };

    public static IrType ToIrType(this JitType type, bool useDirectObjectPtr)
        => type == JitType.Object && useDirectObjectPtr ? IrType.ObjPtr : type.ToIrType();

    public static bool IsScalarValue(this JitType type) =>
        type is JitType.Bool or JitType.Int32 or JitType.Int64 or JitType.Single or JitType.Double;

    public static bool IsStorableValue(this JitType type) =>
        type is JitType.Bool or JitType.Int32 or JitType.Int64 or JitType.Single or JitType.Double or JitType.Object;

    public static bool IsBlockVariableType(this JitType type) =>
        type.IsStorableValue() || type == JitType.Struct;

    public static bool IsNonEscapingType(this JitType type) =>
        type is JitType.BufferWindow or JitType.Struct;

    public static bool IsInteger(this JitType type) =>
        type is JitType.Int32 or JitType.Int64;

    public static bool IsFloatingPoint(this JitType type) =>
        type is JitType.Single or JitType.Double;

    public static bool IsNumeric(this JitType type) =>
        type is JitType.Int32 or JitType.Int64 or JitType.Single or JitType.Double;

    public static bool IsObjectType<T>() => !typeof(T).IsValueType;

    public static JitType GetResultType(this JitMemoryElementKind kind) => kind switch
    {
        JitMemoryElementKind.UInt8 => JitType.Int32,
        JitMemoryElementKind.UInt16 => JitType.Int32,
        JitMemoryElementKind.Int32 => JitType.Int32,
        JitMemoryElementKind.Int64 => JitType.Int64,
        JitMemoryElementKind.Single => JitType.Single,
        JitMemoryElementKind.Double => JitType.Double,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static int GetByteWidth(this JitMemoryElementKind kind) => kind switch
    {
        JitMemoryElementKind.UInt8 => 1,
        JitMemoryElementKind.UInt16 => 2,
        JitMemoryElementKind.Int32 => 4,
        JitMemoryElementKind.Int64 => 8,
        JitMemoryElementKind.Single => 4,
        JitMemoryElementKind.Double => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static JitType FromClrType<T>()
    {
        if (typeof(T) == typeof(bool)) return JitType.Bool;
        if (typeof(T) == typeof(int)) return JitType.Int32;
        if (typeof(T) == typeof(long)) return JitType.Int64;
        if (typeof(T) == typeof(float)) return JitType.Single;
        if (typeof(T) == typeof(double)) return JitType.Double;
        if (!typeof(T).IsValueType) return JitType.Object;
        throw new NotSupportedException(
            $"CLR value type '{typeof(T).Name}' is not a supported MicroJit expression type " +
            "(supported value types: bool, int, long, float, double; any reference type or delegate is supported as JitType.Object).");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long ToRaw<T>(T value)
    {
        if (typeof(T) == typeof(int)) return Unsafe.As<T, int>(ref value);
        if (typeof(T) == typeof(long)) return Unsafe.As<T, long>(ref value);
        if (typeof(T) == typeof(float)) return (uint)BitConverter.SingleToInt32Bits(Unsafe.As<T, float>(ref value));
        if (typeof(T) == typeof(double)) return BitConverter.DoubleToInt64Bits(Unsafe.As<T, double>(ref value));
        if (typeof(T) == typeof(bool)) return Unsafe.As<T, bool>(ref value) ? 1L : 0L;
        throw new NotSupportedException($"CLR type '{typeof(T).Name}' is not a supported scalar type.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T FromRaw<T>(long raw)
    {
        if (typeof(T) == typeof(int)) { int v = (int)raw; return Unsafe.As<int, T>(ref v); }
        if (typeof(T) == typeof(long)) { return Unsafe.As<long, T>(ref raw); }
        if (typeof(T) == typeof(float)) { float v = BitConverter.Int32BitsToSingle((int)raw); return Unsafe.As<float, T>(ref v); }
        if (typeof(T) == typeof(double)) { double v = BitConverter.Int64BitsToDouble(raw); return Unsafe.As<double, T>(ref v); }
        if (typeof(T) == typeof(bool)) { bool v = raw != 0; return Unsafe.As<bool, T>(ref v); }
        throw new NotSupportedException($"CLR type '{typeof(T).Name}' is not a supported scalar type.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long MarshalOut<T>(HandleTable handles, T value)
    {
        if (typeof(T) == typeof(int)) return Unsafe.As<T, int>(ref value);
        if (typeof(T) == typeof(long)) return Unsafe.As<T, long>(ref value);
        if (typeof(T) == typeof(float)) return (uint)BitConverter.SingleToInt32Bits(Unsafe.As<T, float>(ref value));
        if (typeof(T) == typeof(double)) return BitConverter.DoubleToInt64Bits(Unsafe.As<T, double>(ref value));
        if (typeof(T) == typeof(bool)) return Unsafe.As<T, bool>(ref value) ? 1L : 0L;
        if (!typeof(T).IsValueType)
            return value is null ? 0L : handles.Alloc(value).Raw;
        throw new NotSupportedException($"CLR type '{typeof(T).Name}' is not supported.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T MarshalIn<T>(HandleTable handles, long raw)
    {
        if (typeof(T) == typeof(int)) { int v = (int)raw; return Unsafe.As<int, T>(ref v); }
        if (typeof(T) == typeof(long)) { return Unsafe.As<long, T>(ref raw); }
        if (typeof(T) == typeof(float)) { float v = BitConverter.Int32BitsToSingle((int)raw); return Unsafe.As<float, T>(ref v); }
        if (typeof(T) == typeof(double)) { double v = BitConverter.Int64BitsToDouble(raw); return Unsafe.As<double, T>(ref v); }
        if (typeof(T) == typeof(bool)) { bool v = raw != 0; return Unsafe.As<bool, T>(ref v); }
        if (!typeof(T).IsValueType)
        {
            if (raw == 0)
                return default!;
            if ((ulong)raw > uint.MaxValue)
                throw new InvalidOperationException($"Invalid ObjectHandle value: 0x{raw:X}.");
            var handle = new ObjectHandle((uint)raw);
            if (!handles.TryGet(handle, out var obj) || obj is null)
                throw new InvalidOperationException($"Invalid or stale ObjectHandle: {handle}.");
            if (obj is not T typed)
                throw new InvalidCastException($"ObjectHandle {handle} holds {obj.GetType().Name}, not {typeof(T).Name}.");
            return typed;
        }
        throw new NotSupportedException($"CLR type '{typeof(T).Name}' is not supported.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TDelegate ResolveDelegate<TDelegate>(HandleTable handles, long raw)
        where TDelegate : Delegate
    {
        if (raw == 0)
            throw new NullReferenceException("Attempted to invoke a null delegate from MicroJit compiled code.");
        if ((ulong)raw > uint.MaxValue)
            throw new InvalidOperationException($"Invalid ObjectHandle value for delegate: 0x{raw:X}.");
        return handles.Get<TDelegate>(new ObjectHandle((uint)raw));
    }
}
