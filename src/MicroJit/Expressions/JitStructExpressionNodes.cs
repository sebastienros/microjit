using System.Collections.Immutable;
using MicroJit.Ir;

namespace MicroJit.Expressions;

/// <summary>
/// Pairs a <see cref="JitField"/> descriptor with its initializer <see cref="JitExpression"/> inside a
/// <see cref="JitNewStructExpression"/>.
/// </summary>
/// <param name="Field">The field descriptor to initialize.</param>
/// <param name="Value">The value expression assigned to <paramref name="Field"/>.</param>
public readonly record struct JitFieldInit(JitField Field, JitExpression Value)
{
    /// <summary>
    /// Returns a new <see cref="JitFieldInit"/> if <paramref name="value"/> changed; otherwise returns this instance.
    /// </summary>
    public JitFieldInit Update(JitExpression value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ReferenceEquals(value, Value) ? this : new JitFieldInit(Field, value);
    }

    /// <inheritdoc />
    public override string ToString() => $"{Field.Name ?? $"+{Field.ByteOffset}"} = {Value}";
}

/// <summary>
/// Represents reading (or targeting for assignment) a scalar field described by <see cref="Field"/> on
/// a scoped struct window, a physically-promoted local struct variable, or an inline <see cref="JitNewStructExpression"/>.
/// </summary>
public sealed class JitFieldAccessExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.FieldAccess;

    /// <inheritdoc />
    public override JitType Type => Field.JitType;

    /// <summary>Gets the target struct window, local struct variable, or struct constructor expression.</summary>
    public JitExpression Target { get; }

    /// <summary>Gets the verified field descriptor specifying byte offset and storage representation.</summary>
    public new JitField Field { get; }

    internal JitFieldAccessExpression(JitExpression target, JitField field)
    {
        Target = target;
        Field = field;
    }

    /// <summary>
    /// Creates a new <see cref="JitFieldAccessExpression"/> if <paramref name="target"/> changed; otherwise returns this instance.
    /// </summary>
    public JitFieldAccessExpression Update(JitExpression target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ReferenceEquals(target, Target) ? this : JitExpression.Field(target, Field);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitFieldAccess(this);

    /// <inheritdoc />
    public override string ToString() => $"{Target}.{Field.Name ?? $"+{Field.ByteOffset}"}";
}

/// <summary>
/// Validates a single unmanaged struct element at <see cref="ElementIndex"/> within <see cref="Buffer"/> once on entry
/// and binds a lexically scoped <see cref="StructVariable"/> (<see cref="JitType.BufferWindow"/>) for zero-bounds-check
/// <see cref="JitFieldAccessExpression"/> loads and stores inside <see cref="Body"/>.
/// </summary>
public sealed class JitStructScopeExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.StructScope;

    /// <inheritdoc />
    public override JitType Type => Body.Type;

    /// <summary>Gets the target <see cref="BufferId"/>.</summary>
    public BufferId Buffer { get; }

    /// <summary>Gets the <see cref="JitType.Int32"/> zero-based element index expression within <see cref="Buffer"/>.</summary>
    public JitExpression ElementIndex { get; }

    /// <summary>Gets the CLR struct <see cref="System.Type"/> bound by this scope.</summary>
    public Type StructType { get; }

    /// <summary>Gets the size in bytes of a single <see cref="StructType"/> element.</summary>
    public int StructByteSize { get; }

    /// <summary>Gets a value indicating whether the struct window is validated for writes as well as reads.</summary>
    public bool Writable { get; }

    /// <summary>Gets the scoped <see cref="JitType.BufferWindow"/> variable bound across <see cref="Body"/>.</summary>
    public JitParameterExpression StructVariable { get; }

    /// <summary>Gets the body expression evaluated with <see cref="StructVariable"/> in scope.</summary>
    public JitExpression Body { get; }

    internal JitStructScopeExpression(
        BufferId buffer,
        JitExpression elementIndex,
        Type structType,
        int structByteSize,
        bool writable,
        JitParameterExpression structVariable,
        JitExpression body)
    {
        Buffer = buffer;
        ElementIndex = elementIndex;
        StructType = structType;
        StructByteSize = structByteSize;
        Writable = writable;
        StructVariable = structVariable;
        Body = body;
    }

    /// <summary>
    /// Creates a new <see cref="JitStructScopeExpression"/> if <paramref name="elementIndex"/> or <paramref name="body"/> changed;
    /// otherwise returns this instance.
    /// </summary>
    public JitStructScopeExpression Update(JitExpression elementIndex, JitExpression body)
    {
        ArgumentNullException.ThrowIfNull(elementIndex);
        ArgumentNullException.ThrowIfNull(body);
        return ReferenceEquals(elementIndex, ElementIndex) && ReferenceEquals(body, Body)
            ? this
            : new JitStructScopeExpression(Buffer, elementIndex, StructType, StructByteSize, Writable, StructVariable, body);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitStructScope(this);

    /// <inheritdoc />
    public override string ToString() => $"UsingStruct<{StructType.Name}>({Buffer}[{ElementIndex}], rw={Writable})";
}

/// <summary>
/// Iterates over every complete <see cref="StructType"/> element in <see cref="Buffer"/> using a byte-offset stepped loop
/// with a single hoisted per-element <see cref="JitType.BufferWindow"/> check (zero multiplication per element).
/// </summary>
public sealed class JitForEachStructExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.ForEachStruct;

    /// <inheritdoc />
    public override JitType Type => BreakLabel?.Type ?? JitType.Void;

    /// <summary>Gets the target <see cref="BufferId"/>.</summary>
    public BufferId Buffer { get; }

    /// <summary>Gets the CLR struct <see cref="System.Type"/> iterated by this loop.</summary>
    public Type StructType { get; }

    /// <summary>Gets the size in bytes of a single <see cref="StructType"/> element.</summary>
    public int StructByteSize { get; }

    /// <summary>Gets a value indicating whether each element window is validated for writes as well as reads.</summary>
    public bool Writable { get; }

    /// <summary>Gets the scoped <see cref="JitType.BufferWindow"/> variable representing the current struct element.</summary>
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

    internal JitForEachStructExpression(
        BufferId buffer,
        Type structType,
        int structByteSize,
        bool writable,
        JitParameterExpression elementVariable,
        JitParameterExpression? indexVariable,
        JitExpression body,
        JitLabelTarget? breakLabel,
        JitLabelTarget? continueLabel,
        int fuelPerIteration)
    {
        Buffer = buffer;
        StructType = structType;
        StructByteSize = structByteSize;
        Writable = writable;
        ElementVariable = elementVariable;
        IndexVariable = indexVariable;
        Body = body;
        BreakLabel = breakLabel;
        ContinueLabel = continueLabel;
        FuelPerIteration = fuelPerIteration;
    }

    /// <summary>
    /// Creates a new <see cref="JitForEachStructExpression"/> if <paramref name="body"/> changed; otherwise returns this instance.
    /// </summary>
    public JitForEachStructExpression Update(JitExpression body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return ReferenceEquals(body, Body)
            ? this
            : new JitForEachStructExpression(
                Buffer, StructType, StructByteSize, Writable, ElementVariable, IndexVariable,
                body, BreakLabel, ContinueLabel, FuelPerIteration);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitForEachStruct(this);

    /// <inheritdoc />
    public override string ToString() => $"ForEachStruct<{StructType.Name}>({Buffer}, rw={Writable})";
}

/// <summary>
/// Constructs a physically-promoted value of unmanaged struct type <see cref="StructType"/> by initializing
/// the specified <see cref="Initializers"/> and zero-initializing any omitted fields (matching C# <c>new T { ... }</c>).
/// </summary>
public sealed class JitNewStructExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.NewStruct;

    /// <inheritdoc />
    public override JitType Type => JitType.Struct;

    /// <summary>Gets the CLR struct <see cref="System.Type"/> constructed by this expression.</summary>
    public Type StructType { get; }

    /// <summary>Gets the size in bytes of <see cref="StructType"/>.</summary>
    public int StructByteSize { get; }

    /// <summary>Gets the ordered field initializers evaluated left-to-right.</summary>
    public ImmutableArray<JitFieldInit> Initializers { get; }

    internal JitNewStructExpression(Type structType, int structByteSize, ImmutableArray<JitFieldInit> initializers)
    {
        StructType = structType;
        StructByteSize = structByteSize;
        Initializers = initializers;
    }

    /// <summary>
    /// Creates a new <see cref="JitNewStructExpression"/> if any initializer value changed; otherwise returns this instance.
    /// </summary>
    public JitNewStructExpression Update(ImmutableArray<JitFieldInit> initializers)
    {
        if (initializers.Length == Initializers.Length)
        {
            bool same = true;
            for (int i = 0; i < initializers.Length && same; i++)
                same = ReferenceEquals(initializers[i].Field, Initializers[i].Field)
                    && ReferenceEquals(initializers[i].Value, Initializers[i].Value);
            if (same) return this;
        }
        return new JitNewStructExpression(StructType, StructByteSize, initializers);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitNewStruct(this);

    /// <inheritdoc />
    public override string ToString() => $"new {StructType.Name} {{ {string.Join(", ", Initializers)} }}";
}

/// <summary>
/// Writes a set of scalar fields from a <see cref="JitNewStructExpression"/>, a physically-promoted local struct variable,
/// or another struct window into a writable scoped struct <see cref="Window"/>.
/// </summary>
public sealed class JitStoreStructExpression : JitExpression
{
    /// <inheritdoc />
    public override JitExpressionType NodeType => JitExpressionType.StoreStruct;

    /// <inheritdoc />
    public override JitType Type => JitType.Void;

    /// <summary>Gets the writable scoped struct <see cref="JitType.BufferWindow"/> variable.</summary>
    public JitParameterExpression Window { get; }

    /// <summary>Gets the source struct expression (<see cref="JitNewStructExpression"/>, local struct variable, or struct window).</summary>
    public JitExpression Value { get; }

    /// <summary>Gets the ordered fields written into <see cref="Window"/> (empty when <see cref="Value"/> is a <see cref="JitNewStructExpression"/> whose initializers define the fields).</summary>
    public ImmutableArray<JitField> Fields { get; }

    internal JitStoreStructExpression(
        JitParameterExpression window,
        JitExpression value,
        ImmutableArray<JitField> fields)
    {
        Window = window;
        Value = value;
        Fields = fields;
    }

    /// <summary>
    /// Creates a new <see cref="JitStoreStructExpression"/> if <paramref name="window"/> or <paramref name="value"/> changed;
    /// otherwise returns this instance.
    /// </summary>
    public JitStoreStructExpression Update(JitParameterExpression window, JitExpression value)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(value);
        return ReferenceEquals(window, Window) && ReferenceEquals(value, Value)
            ? this
            : new JitStoreStructExpression(window, value, Fields);
    }

    /// <inheritdoc />
    protected internal override JitExpression Accept(JitExpressionVisitor visitor) => visitor.VisitStoreStruct(this);

    /// <inheritdoc />
    public override string ToString() => $"StoreStruct({Window}, {Value})";
}
