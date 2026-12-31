using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Expressions;

/// <summary>
/// Explicitly null-checks a managed object reference expression, trapping with <see cref="TrapKind.NullReference"/>
/// when <see cref="Target"/> evaluates to <see langword="null"/>, and returns the non-null reference.
/// </summary>
public sealed class JitCheckNotNullExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.CheckNotNull;

    /// <inheritdoc />
    public override JitType Type => JitType.Object;

    /// <summary>Gets the managed object expression to null-check.</summary>
    public JitExpression Target { get; }

    internal JitCheckNotNullExpression(JitExpression target)
    {
        Target = target;
    }

    /// <summary>
    /// Creates a new <see cref="JitCheckNotNullExpression"/> if <paramref name="target"/> changed; otherwise returns this instance.
    /// </summary>
    public JitCheckNotNullExpression Update(JitExpression target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ReferenceEquals(target, Target) ? this : JitExpression.CheckNotNull(target);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitCheckNotNull(this);

    /// <inheritdoc />
    public override string ToString() => $"CheckNotNull({Target})";
}

/// <summary>
/// Reads the UTF-16 character length (<see cref="string.Length"/>) directly from a managed <see cref="string"/>
/// using the runtime-measured <see cref="ClrObjectLayout.StringLengthOffset"/>, trapping with
/// <see cref="TrapKind.NullReference"/> when <see cref="Target"/> is <see langword="null"/>.
/// </summary>
public sealed class JitStringLengthExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.StringLength;

    /// <inheritdoc />
    public override JitType Type => JitType.Int32;

    /// <summary>Gets the managed <see cref="string"/> expression.</summary>
    public JitExpression Target { get; }

    internal JitStringLengthExpression(JitExpression target)
    {
        Target = target;
    }

    /// <summary>
    /// Creates a new <see cref="JitStringLengthExpression"/> if <paramref name="target"/> changed; otherwise returns this instance.
    /// </summary>
    public JitStringLengthExpression Update(JitExpression target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ReferenceEquals(target, Target) ? this : JitExpression.StringLength(target);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitStringLength(this);

    /// <inheritdoc />
    public override string ToString() => $"StringLength({Target})";
}

/// <summary>
/// Performs a null- and bounds-checked UTF-16 code unit load from a managed <see cref="string"/> at <see cref="Index"/>,
/// returning a zero-extended <see cref="JitType.Int32"/> (<c>0..65535</c>).
/// </summary>
public sealed class JitStringCharExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.StringChar;

    /// <inheritdoc />
    public override JitType Type => JitType.Int32;

    /// <summary>Gets the managed <see cref="string"/> expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the zero-based <see cref="JitType.Int32"/> character index expression.</summary>
    public JitExpression Index { get; }

    internal JitStringCharExpression(JitExpression target, JitExpression index)
    {
        Target = target;
        Index = index;
    }

    /// <summary>
    /// Creates a new <see cref="JitStringCharExpression"/> if <paramref name="target"/> or <paramref name="index"/> changed;
    /// otherwise returns this instance.
    /// </summary>
    public JitStringCharExpression Update(JitExpression target, JitExpression index)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(index);
        return ReferenceEquals(target, Target) && ReferenceEquals(index, Index)
            ? this
            : JitExpression.StringChar(target, index);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitStringChar(this);

    /// <inheritdoc />
    public override string ToString() => $"StringChar({Target}[{Index}])";
}

/// <summary>
/// Validates a contiguous UTF-16 character slice (<see cref="CharCount"/> characters starting at <see cref="StartIndex"/>)
/// on a managed <see cref="string"/> once and binds a lexically scoped read-only <see cref="JitType.BufferWindow"/>
/// (<see cref="WindowVariable"/>) for zero-bounds-check <c>WindowLoad*</c> reads inside <see cref="Body"/>.
/// </summary>
public sealed class JitStringSliceScopeExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.StringSliceScope;

    /// <inheritdoc />
    public override JitType Type => Body.Type;

    /// <summary>Gets the managed <see cref="string"/> expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the zero-based <see cref="JitType.Int32"/> starting character index expression.</summary>
    public JitExpression StartIndex { get; }

    /// <summary>Gets the compile-time positive number of UTF-16 characters validated in this slice.</summary>
    public int CharCount { get; }

    /// <summary>Gets the scoped read-only <see cref="JitType.BufferWindow"/> variable bound across <see cref="Body"/>.</summary>
    public JitParameterExpression WindowVariable { get; }

    /// <summary>Gets the body expression evaluated with <see cref="WindowVariable"/> in scope.</summary>
    public JitExpression Body { get; }

    internal JitStringSliceScopeExpression(
        JitExpression target,
        JitExpression startIndex,
        int charCount,
        JitParameterExpression windowVariable,
        JitExpression body)
    {
        Target = target;
        StartIndex = startIndex;
        CharCount = charCount;
        WindowVariable = windowVariable;
        Body = body;
    }

    /// <summary>
    /// Creates a new <see cref="JitStringSliceScopeExpression"/> if <paramref name="target"/>, <paramref name="startIndex"/>,
    /// or <paramref name="body"/> changed; otherwise returns this instance.
    /// </summary>
    public JitStringSliceScopeExpression Update(JitExpression target, JitExpression startIndex, JitExpression body)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(startIndex);
        ArgumentNullException.ThrowIfNull(body);
        return ReferenceEquals(target, Target) && ReferenceEquals(startIndex, StartIndex) && ReferenceEquals(body, Body)
            ? this
            : new JitStringSliceScopeExpression(target, startIndex, CharCount, WindowVariable, body);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitStringSliceScope(this);

    /// <inheritdoc />
    public override string ToString() => $"UsingStringSlice({Target}[{StartIndex}..+{CharCount}])";
}

/// <summary>
/// Reads the 32-bit element length (<c>array.Length</c>) directly from a managed single-dimensional array <c>T[]</c>
/// using its runtime-measured <see cref="ClrArrayLayout"/>, trapping with <see cref="TrapKind.NullReference"/>
/// when <see cref="Target"/> is <see langword="null"/>.
/// </summary>
public sealed class JitArrayLengthExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.ArrayLength;

    /// <inheritdoc />
    public override JitType Type => JitType.Int32;

    /// <summary>Gets the managed array expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the CLR element <see cref="System.Type"/> of the array.</summary>
    public Type ElementType { get; }

    internal ClrArrayLayout Layout { get; }

    internal JitArrayLengthExpression(JitExpression target, Type elementType, ClrArrayLayout layout)
    {
        Target = target;
        ElementType = elementType;
        Layout = layout;
    }

    /// <summary>
    /// Creates a new <see cref="JitArrayLengthExpression"/> if <paramref name="target"/> changed; otherwise returns this instance.
    /// </summary>
    public JitArrayLengthExpression Update(JitExpression target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ReferenceEquals(target, Target) ? this : new JitArrayLengthExpression(target, ElementType, Layout);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitArrayLength(this);

    /// <inheritdoc />
    public override string ToString() => $"ArrayLength<{ElementType.Name}>({Target})";
}

/// <summary>
/// Performs a null- and bounds-checked element load from a managed single-dimensional array <c>T[]</c>
/// (supporting primitive scalars, <see cref="bool"/>, <see cref="char"/>, primitive-backed <see cref="Enum"/>s,
/// and managed reference types).
/// </summary>
public sealed class JitArrayGetExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.ArrayGet;

    /// <inheritdoc />
    public override JitType Type { get; }

    /// <summary>Gets the managed array expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the zero-based <see cref="JitType.Int32"/> element index expression.</summary>
    public JitExpression Index { get; }

    /// <summary>Gets the CLR element <see cref="System.Type"/> loaded from the array.</summary>
    public Type ElementType { get; }

    /// <summary>Gets the in-memory storage representation of the array element.</summary>
    public JitFieldStorageKind StorageKind { get; }

    internal ClrArrayLayout Layout { get; }

    internal JitArrayGetExpression(
        JitExpression target,
        JitExpression index,
        Type elementType,
        JitType jitType,
        JitFieldStorageKind storageKind,
        ClrArrayLayout layout)
    {
        Target = target;
        Index = index;
        ElementType = elementType;
        Type = jitType;
        StorageKind = storageKind;
        Layout = layout;
    }

    /// <summary>
    /// Creates a new <see cref="JitArrayGetExpression"/> if <paramref name="target"/> or <paramref name="index"/> changed;
    /// otherwise returns this instance.
    /// </summary>
    public JitArrayGetExpression Update(JitExpression target, JitExpression index)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(index);
        return ReferenceEquals(target, Target) && ReferenceEquals(index, Index)
            ? this
            : new JitArrayGetExpression(target, index, ElementType, Type, StorageKind, Layout);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitArrayGet(this);

    /// <inheritdoc />
    public override string ToString() => $"ArrayGet<{ElementType.Name}>({Target}[{Index}])";
}

/// <summary>
/// Performs a null- and bounds-checked scalar element store into a managed single-dimensional array <c>T[]</c>
/// (primitives, <see cref="bool"/>, <see cref="char"/>, and primitive-backed <see cref="Enum"/>s).
/// </summary>
public sealed class JitArraySetExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.ArraySet;

    /// <inheritdoc />
    public override JitType Type => JitType.Void;

    /// <summary>Gets the managed array expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the zero-based <see cref="JitType.Int32"/> element index expression.</summary>
    public JitExpression Index { get; }

    /// <summary>Gets the value expression stored into the array element.</summary>
    public JitExpression Value { get; }

    /// <summary>Gets the CLR element <see cref="System.Type"/> of the array.</summary>
    public Type ElementType { get; }

    /// <summary>Gets the in-memory storage representation of the array element.</summary>
    public JitFieldStorageKind StorageKind { get; }

    internal ClrArrayLayout Layout { get; }

    internal JitArraySetExpression(
        JitExpression target,
        JitExpression index,
        JitExpression value,
        Type elementType,
        JitFieldStorageKind storageKind,
        ClrArrayLayout layout)
    {
        Target = target;
        Index = index;
        Value = value;
        ElementType = elementType;
        StorageKind = storageKind;
        Layout = layout;
    }

    /// <summary>
    /// Creates a new <see cref="JitArraySetExpression"/> if <paramref name="target"/>, <paramref name="index"/>,
    /// or <paramref name="value"/> changed; otherwise returns this instance.
    /// </summary>
    public JitArraySetExpression Update(JitExpression target, JitExpression index, JitExpression value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(value);
        return ReferenceEquals(target, Target) && ReferenceEquals(index, Index) && ReferenceEquals(value, Value)
            ? this
            : new JitArraySetExpression(target, index, value, ElementType, StorageKind, Layout);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitArraySet(this);

    /// <inheritdoc />
    public override string ToString() => $"ArraySet<{ElementType.Name}>({Target}[{Index}] = {Value})";
}

/// <summary>
/// Validates a contiguous slice (<see cref="ElementCount"/> elements starting at <see cref="StartIndex"/>)
/// inside a managed single-dimensional unmanaged array <c>T[]</c> once and binds a lexically scoped
/// <see cref="JitType.BufferWindow"/> (<see cref="WindowVariable"/>) for zero-bounds-check reads and writes inside <see cref="Body"/>.
/// </summary>
public sealed class JitArraySliceScopeExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.ArraySliceScope;

    /// <inheritdoc />
    public override JitType Type => Body.Type;

    /// <summary>Gets the managed array expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the zero-based <see cref="JitType.Int32"/> starting element index expression.</summary>
    public JitExpression StartIndex { get; }

    /// <summary>Gets the compile-time positive number of elements validated in this slice.</summary>
    public int ElementCount { get; }

    /// <summary>Gets the CLR element <see cref="System.Type"/> of the array.</summary>
    public Type ElementType { get; }

    /// <summary>Gets a value indicating whether the slice window permits writes as well as reads.</summary>
    public bool Writable { get; }

    internal ClrArrayLayout Layout { get; }

    /// <summary>Gets the scoped <see cref="JitType.BufferWindow"/> variable bound across <see cref="Body"/>.</summary>
    public JitParameterExpression WindowVariable { get; }

    /// <summary>Gets the body expression evaluated with <see cref="WindowVariable"/> in scope.</summary>
    public JitExpression Body { get; }

    internal JitArraySliceScopeExpression(
        JitExpression target,
        JitExpression startIndex,
        int elementCount,
        Type elementType,
        bool writable,
        ClrArrayLayout layout,
        JitParameterExpression windowVariable,
        JitExpression body)
    {
        Target = target;
        StartIndex = startIndex;
        ElementCount = elementCount;
        ElementType = elementType;
        Writable = writable;
        Layout = layout;
        WindowVariable = windowVariable;
        Body = body;
    }

    /// <summary>
    /// Creates a new <see cref="JitArraySliceScopeExpression"/> if <paramref name="target"/>, <paramref name="startIndex"/>,
    /// or <paramref name="body"/> changed; otherwise returns this instance.
    /// </summary>
    public JitArraySliceScopeExpression Update(JitExpression target, JitExpression startIndex, JitExpression body)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(startIndex);
        ArgumentNullException.ThrowIfNull(body);
        return ReferenceEquals(target, Target) && ReferenceEquals(startIndex, StartIndex) && ReferenceEquals(body, Body)
            ? this
            : new JitArraySliceScopeExpression(target, startIndex, ElementCount, ElementType, Writable, Layout, WindowVariable, body);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitArraySliceScope(this);

    /// <inheritdoc />
    public override string ToString() => $"UsingArraySlice<{ElementType.Name}>({Target}[{StartIndex}..+{ElementCount}], rw={Writable})";
}

/// <summary>
/// Iterates over every element of a managed single-dimensional array <c>T[]</c> (reference types, scalars, enums,
/// or unmanaged structs) with a hoisted null check, hoisted array length load, and per-element bounds-checked access.
/// </summary>
public sealed class JitForEachArrayExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.ForEachArray;

    /// <inheritdoc />
    public override JitType Type => BreakLabel?.Type ?? JitType.Void;

    /// <summary>Gets the managed array expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the CLR element <see cref="System.Type"/> iterated by this loop.</summary>
    public Type ElementType { get; }

    /// <summary>
    /// Gets the scalar or <see cref="JitFieldStorageKind.ObjectRef"/> storage kind for value/reference elements,
    /// or <see langword="null"/> when iterating unmanaged struct elements via a scoped <see cref="JitType.BufferWindow"/>.
    /// </summary>
    public JitFieldStorageKind? ElementStorageKind { get; }

    /// <summary>Gets a value indicating whether unmanaged struct element windows permit writes as well as reads.</summary>
    public bool Writable { get; }

    internal ClrArrayLayout Layout { get; }

    /// <summary>
    /// Gets the scoped variable holding the current element (<see cref="JitType.Object"/> for reference arrays,
    /// the scalar <see cref="JitType"/> for primitive/enum arrays, or <see cref="JitType.BufferWindow"/> for unmanaged struct arrays).
    /// </summary>
    public JitParameterExpression ElementVariable { get; }

    /// <summary>Gets the optional scoped <see cref="JitType.Int32"/> variable holding the current zero-based element index.</summary>
    public JitParameterExpression? IndexVariable { get; }

    /// <summary>Gets the loop body expression evaluated for each element.</summary>
    public JitExpression Body { get; }

    /// <summary>Gets the optional break label target that terminates the loop early (and may carry a return value).</summary>
    public JitLabelTarget? BreakLabel { get; }

    /// <summary>Gets the optional continue label target that advances to the next element.</summary>
    public JitLabelTarget? ContinueLabel { get; }

    /// <summary>Gets the execution fuel deducted on each element iteration (<c>0</c> disables automatic fuel checks).</summary>
    public int FuelPerIteration { get; }

    internal JitForEachArrayExpression(
        JitExpression target,
        Type elementType,
        JitFieldStorageKind? elementStorageKind,
        bool writable,
        ClrArrayLayout layout,
        JitParameterExpression elementVariable,
        JitParameterExpression? indexVariable,
        JitExpression body,
        JitLabelTarget? breakLabel,
        JitLabelTarget? continueLabel,
        int fuelPerIteration)
    {
        Target = target;
        ElementType = elementType;
        ElementStorageKind = elementStorageKind;
        Writable = writable;
        Layout = layout;
        ElementVariable = elementVariable;
        IndexVariable = indexVariable;
        Body = body;
        BreakLabel = breakLabel;
        ContinueLabel = continueLabel;
        FuelPerIteration = fuelPerIteration;
    }

    /// <summary>
    /// Creates a new <see cref="JitForEachArrayExpression"/> if <paramref name="target"/> or <paramref name="body"/> changed;
    /// otherwise returns this instance.
    /// </summary>
    public JitForEachArrayExpression Update(JitExpression target, JitExpression body)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(body);
        return ReferenceEquals(target, Target) && ReferenceEquals(body, Body)
            ? this
            : new JitForEachArrayExpression(
                target, ElementType, ElementStorageKind, Writable, Layout,
                ElementVariable, IndexVariable, body, BreakLabel, ContinueLabel, FuelPerIteration);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitForEachArray(this);

    /// <inheritdoc />
    public override string ToString() => $"ForEachArray<{ElementType.Name}>({Target}, rw={Writable})";
}

/// <summary>
/// Tests whether a managed object reference is non-null and has the exact runtime concrete type identified by
/// <see cref="TypeToken"/> (<c>obj != null &amp;&amp; obj.GetType() == typeof(T)</c>), returning <see cref="JitType.Bool"/>.
/// </summary>
public sealed class JitIsExactTypeExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.IsExactType;

    /// <inheritdoc />
    public override JitType Type => JitType.Bool;

    /// <summary>Gets the managed object expression to test.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the verified runtime concrete type token tested against <see cref="Target"/>.</summary>
    public JitTypeToken TypeToken { get; }

    internal JitIsExactTypeExpression(JitExpression target, JitTypeToken typeToken)
    {
        Target = target;
        TypeToken = typeToken;
    }

    /// <summary>
    /// Creates a new <see cref="JitIsExactTypeExpression"/> if <paramref name="target"/> changed; otherwise returns this instance.
    /// </summary>
    public JitIsExactTypeExpression Update(JitExpression target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ReferenceEquals(target, Target) ? this : JitExpression.IsExactType(target, TypeToken);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitIsExactType(this);

    /// <inheritdoc />
    public override string ToString() => $"IsExactType<{TypeToken.ClrType.Name}>({Target})";
}

/// <summary>
/// Asserts that a managed object reference is non-null and has the exact runtime concrete type identified by
/// <see cref="TypeToken"/>, trapping with <see cref="TrapKind.NullReference"/> if <see langword="null"/> or
/// <see cref="TrapKind.TypeMismatch"/> if its runtime type differs.
/// </summary>
public sealed class JitCheckExactTypeExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.CheckExactType;

    /// <inheritdoc />
    public override JitType Type => JitType.Object;

    /// <summary>Gets the managed object expression to check.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the verified runtime concrete type token asserted on <see cref="Target"/>.</summary>
    public JitTypeToken TypeToken { get; }

    internal JitCheckExactTypeExpression(JitExpression target, JitTypeToken typeToken)
    {
        Target = target;
        TypeToken = typeToken;
    }

    /// <summary>
    /// Creates a new <see cref="JitCheckExactTypeExpression"/> if <paramref name="target"/> changed; otherwise returns this instance.
    /// </summary>
    public JitCheckExactTypeExpression Update(JitExpression target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ReferenceEquals(target, Target) ? this : JitExpression.CheckExactType(target, TypeToken);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitCheckExactType(this);

    /// <inheritdoc />
    public override string ToString() => $"CheckExactType<{TypeToken.ClrType.Name}>({Target})";
}

/// <summary>
/// Evaluates <see cref="Target"/> once, checks whether it is non-null and matches the exact runtime concrete type
/// <see cref="TypeToken"/>, and executes <see cref="FastPath"/> with a scoped, concrete-typed <see cref="TypedVariable"/>
/// on hit or <see cref="Fallback"/> on null/type mismatch.
/// </summary>
public sealed class JitGuardTypeExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.GuardType;

    /// <inheritdoc />
    public override JitType Type => FastPath.Type;

    /// <summary>Gets the managed object expression to guard.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the verified concrete runtime type token expected on the fast path.</summary>
    public JitTypeToken TypeToken { get; }

    /// <summary>Gets the read-only scoped variable bound to the guarded concrete object inside <see cref="FastPath"/>.</summary>
    public JitParameterExpression TypedVariable { get; }

    /// <summary>Gets the fast-path expression evaluated when <see cref="Target"/> matches <see cref="TypeToken"/>.</summary>
    public JitExpression FastPath { get; }

    /// <summary>Gets the fallback expression evaluated when <see cref="Target"/> is <see langword="null"/> or has a different concrete type.</summary>
    public JitExpression Fallback { get; }

    internal JitGuardTypeExpression(
        JitExpression target,
        JitTypeToken typeToken,
        JitParameterExpression typedVariable,
        JitExpression fastPath,
        JitExpression fallback)
    {
        Target = target;
        TypeToken = typeToken;
        TypedVariable = typedVariable;
        FastPath = fastPath;
        Fallback = fallback;
    }

    /// <summary>
    /// Creates a new <see cref="JitGuardTypeExpression"/> if any child expression changed; otherwise returns this instance.
    /// </summary>
    public JitGuardTypeExpression Update(JitExpression target, JitExpression fastPath, JitExpression fallback)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(fastPath);
        ArgumentNullException.ThrowIfNull(fallback);
        if (ReferenceEquals(target, Target) && ReferenceEquals(fastPath, FastPath) && ReferenceEquals(fallback, Fallback))
            return this;
        if (fastPath.Type != fallback.Type)
            throw new ArgumentException($"GuardType fast path ({fastPath.Type}) and fallback ({fallback.Type}) must have matching types.");
        return new JitGuardTypeExpression(target, TypeToken, TypedVariable, fastPath, fallback);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitGuardType(this);

    /// <inheritdoc />
    public override string ToString() => $"GuardType<{TypeToken.ClrType.Name}>({Target})";
}

/// <summary>
/// Represents a single concrete-type case arm inside a <see cref="JitTypeDispatchExpression"/>.
/// </summary>
public sealed class JitTypeCase
{
    /// <summary>Gets the verified exact concrete runtime type token matched by this arm.</summary>
    public JitTypeToken TypeToken { get; }

    /// <summary>Gets the read-only scoped variable bound to the guarded concrete object inside <see cref="Body"/>.</summary>
    public JitParameterExpression Variable { get; }

    /// <summary>Gets the body expression evaluated when the target object matches <see cref="TypeToken"/>.</summary>
    public JitExpression Body { get; }

    internal JitTypeCase(JitTypeToken typeToken, JitParameterExpression variable, JitExpression body)
    {
        TypeToken = typeToken;
        Variable = variable;
        Body = body;
    }

    /// <summary>
    /// Creates a new <see cref="JitTypeCase"/> if <paramref name="body"/> changed; otherwise returns this instance.
    /// </summary>
    public JitTypeCase Update(JitExpression body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (ReferenceEquals(body, Body))
            return this;
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"TypeCase body cannot return a {body.Type} value.");
        return new JitTypeCase(TypeToken, Variable, body);
    }

    /// <inheritdoc />
    public override string ToString() => $"case {TypeToken.ClrType.Name}: {Body}";
}

/// <summary>
/// Multi-way exact-type guarded devirtualization dispatch with optional Tier-0/Tier-1 monomorphic and bimorphic inline-cache
/// specialization. Evaluates <see cref="Target"/> once, routes <see langword="null"/> and unmatched concrete types to
/// <see cref="Fallback"/>, and binds a typed read-only variable inside each matching <see cref="JitTypeCase"/>.
/// </summary>
public sealed class JitTypeDispatchExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.TypeDispatch;

    /// <inheritdoc />
    public override JitType Type => Fallback.Type;

    /// <summary>Gets the managed object expression to dispatch on.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the ordered concrete-type cases.</summary>
    public System.Collections.Immutable.ImmutableArray<JitTypeCase> Cases { get; }

    /// <summary>Gets the fallback expression evaluated when <see cref="Target"/> is <see langword="null"/> or matches no case.</summary>
    public JitExpression Fallback { get; }

    /// <summary>
    /// Gets a value indicating whether Tier-0 type profiling (<see cref="IrOp.ProfileTypeToken"/>) is emitted so
    /// Tier-1 compilation can hoist the hottest observed concrete type(s) to the front of the guard chain.
    /// </summary>
    public bool EnableInlineCache { get; }

    internal JitTypeDispatchExpression(
        JitExpression target,
        System.Collections.Immutable.ImmutableArray<JitTypeCase> cases,
        JitExpression fallback,
        bool enableInlineCache)
    {
        Target = target;
        Cases = cases;
        Fallback = fallback;
        EnableInlineCache = enableInlineCache;
    }

    /// <summary>
    /// Creates a new <see cref="JitTypeDispatchExpression"/> if any child changed; otherwise returns this instance.
    /// </summary>
    public JitTypeDispatchExpression Update(
        JitExpression target,
        System.Collections.Immutable.ImmutableArray<JitTypeCase> cases,
        JitExpression fallback)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(fallback);
        if (ReferenceEquals(target, Target) && cases == Cases && ReferenceEquals(fallback, Fallback))
            return this;
        return JitExpression.TypeDispatch(target, fallback, cases, EnableInlineCache);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitTypeDispatch(this);

    /// <inheritdoc />
    public override string ToString() => $"TypeDispatch({Target}, {Cases.Length} cases, ic={EnableInlineCache})";
}
