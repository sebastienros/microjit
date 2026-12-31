using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using MicroJit.Ir;

namespace MicroJit.Expressions;

public abstract partial class JitExpression
{
    // =========================================================================
    // .NET Unmanaged Struct Field Accessors, Span Loops & Physical Promotion
    // =========================================================================

    /// <summary>
    /// Creates a block-scoped, physically-promoted local variable representing an unmanaged .NET value type
    /// <typeparamref name="TStruct"/>.
    /// </summary>
    /// <remarks>
    /// During lowering in <see cref="JitExpressionCompiler"/>, touched fields of a <c>StructVariable</c> are
    /// promoted into independent scalar IR locals (RyuJIT-style physical promotion / scalar replacement), enabling
    /// full register allocation, <c>DirectAbiKind</c> eligibility, and zero heap or stack-frame struct copies.
    /// </remarks>
    /// <typeparam name="TStruct">The unmanaged struct type of the local variable.</typeparam>
    /// <param name="name">Optional variable name for diagnostics.</param>
    /// <returns>A <see cref="JitParameterExpression"/> with <see cref="JitType.Struct"/>.</returns>
    public static JitParameterExpression StructVariable<TStruct>(string? name = null)
        where TStruct : unmanaged
        => new(JitType.Struct, name, typeof(TStruct));

    /// <summary>
    /// Returns an <see cref="JitType.Int32"/> expression computing the number of complete <typeparamref name="TStruct"/>
    /// elements available in <paramref name="buffer"/> (<c>BufferLength(buffer) / sizeof(TStruct)</c>).
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct element type.</typeparam>
    /// <param name="buffer">The bound <see cref="BufferId"/>.</param>
    /// <returns>An <see cref="JitType.Int32"/> expression yielding the element count.</returns>
    public static JitExpression StructCount<TStruct>(BufferId buffer)
        where TStruct : unmanaged
    {
        int size = Unsafe.SizeOf<TStruct>();
        var byteLen = BufferLength(buffer);
        if (size == 1)
            return byteLen;
        if ((size & (size - 1)) == 0)
            return UnsignedRightShift(byteLen, Constant(BitOperations.TrailingZeroCount((uint)size)));
        return DivideUnsigned(byteLen, Constant(size));
    }

    /// <summary>
    /// Validates a single <typeparamref name="TStruct"/> instance at byte offset <c>0</c> in <paramref name="buffer"/>
    /// once and passes a lexically scoped <see cref="JitType.BufferWindow"/> handle to <paramref name="bodyFactory"/>
    /// for zero-bounds-check <see cref="Field(JitExpression, JitField)"/> reads and writes.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct type stored at the beginning of <paramref name="buffer"/>.</typeparam>
    /// <param name="buffer">The target <see cref="BufferId"/> (for example, bound via <c>InvokeWithReadOnlyStruct</c> or <c>InvokeWithStruct</c>).</param>
    /// <param name="writable"><see langword="true"/> to also verify that <paramref name="buffer"/> is writable.</param>
    /// <param name="bodyFactory">Callback receiving the typed struct window variable and returning the body expression.</param>
    /// <returns>A <see cref="JitStructScopeExpression"/> whose type matches the body's type.</returns>
    public static JitStructScopeExpression UsingStruct<TStruct>(
        BufferId buffer,
        bool writable,
        Func<JitParameterExpression, JitExpression> bodyFactory)
        where TStruct : unmanaged
        => UsingStructElement<TStruct>(buffer, Constant(0), writable, bodyFactory);

    /// <summary>
    /// Validates a single <typeparamref name="TStruct"/> element at zero-based index <paramref name="elementIndex"/>
    /// in <paramref name="buffer"/> (with overflow-safe stride multiplication) once and passes a lexically scoped
    /// <see cref="JitType.BufferWindow"/> handle to <paramref name="bodyFactory"/> for zero-bounds-check field accesses.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct element type stored contiguously in <paramref name="buffer"/>.</typeparam>
    /// <param name="buffer">The target <see cref="BufferId"/>.</param>
    /// <param name="elementIndex">The <see cref="JitType.Int32"/> zero-based element index expression.</param>
    /// <param name="writable"><see langword="true"/> to also verify that <paramref name="buffer"/> is writable.</param>
    /// <param name="bodyFactory">Callback receiving the typed struct window variable and returning the body expression.</param>
    /// <returns>A <see cref="JitStructScopeExpression"/> whose type matches the body's type.</returns>
    public static JitStructScopeExpression UsingStructElement<TStruct>(
        BufferId buffer,
        JitExpression elementIndex,
        bool writable,
        Func<JitParameterExpression, JitExpression> bodyFactory)
        where TStruct : unmanaged
    {
        if (buffer.Index < 0)
            throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        RequireType(elementIndex, JitType.Int32, nameof(elementIndex));
        ArgumentNullException.ThrowIfNull(bodyFactory);

        int structSize = Unsafe.SizeOf<TStruct>();
        var structVar = new JitParameterExpression(JitType.BufferWindow, $"struct_{typeof(TStruct).Name}", typeof(TStruct));
        var body = bodyFactory(structVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"UsingStructElement body cannot return a {body.Type} value.");

        return new JitStructScopeExpression(buffer, elementIndex, typeof(TStruct), structSize, writable, structVar, body);
    }

    /// <summary>
    /// Iterates over every complete <typeparamref name="TStruct"/> element in <paramref name="buffer"/> using a
    /// byte-offset stepped loop (zero multiplication per element) with one hoisted window check per element.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct element type.</typeparam>
    /// <param name="buffer">The target <see cref="BufferId"/>.</param>
    /// <param name="writable"><see langword="true"/> to validate each element window for writes as well as reads.</param>
    /// <param name="bodyFactory">Callback receiving the current element's scoped struct window variable.</param>
    /// <param name="breakLabel">Optional break label target exiting the loop early (may carry a return value).</param>
    /// <param name="continueLabel">Optional void continue label target advancing to the next element.</param>
    /// <param name="fuelPerIteration">Fuel units deducted per iteration (<c>1</c> by default; <c>0</c> disables automatic fuel checks).</param>
    /// <returns>A <see cref="JitForEachStructExpression"/>.</returns>
    public static JitForEachStructExpression ForEachStruct<TStruct>(
        BufferId buffer,
        bool writable,
        Func<JitParameterExpression, JitExpression> bodyFactory,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 1)
        where TStruct : unmanaged
    {
        if (buffer.Index < 0)
            throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        ArgumentNullException.ThrowIfNull(bodyFactory);
        if (continueLabel is not null && continueLabel.Type != JitType.Void)
            throw new ArgumentException("Continue label must have Void type.", nameof(continueLabel));
        if (fuelPerIteration < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelPerIteration), "Fuel per iteration cannot be negative.");

        int structSize = Unsafe.SizeOf<TStruct>();
        var elemVar = new JitParameterExpression(JitType.BufferWindow, $"elem_{typeof(TStruct).Name}", typeof(TStruct));
        var body = bodyFactory(elemVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"ForEachStruct body cannot return a {body.Type} value.");

        return new JitForEachStructExpression(
            buffer, typeof(TStruct), structSize, writable, elemVar, indexVariable: null,
            body, breakLabel, continueLabel, fuelPerIteration);
    }

    /// <summary>
    /// Iterates over every complete <typeparamref name="TStruct"/> element in <paramref name="buffer"/>, supplying both
    /// the zero-based <see cref="JitType.Int32"/> element index and the scoped element window variable to <paramref name="bodyFactory"/>.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct element type.</typeparam>
    /// <param name="buffer">The target <see cref="BufferId"/>.</param>
    /// <param name="writable"><see langword="true"/> to validate each element window for writes as well as reads.</param>
    /// <param name="bodyFactory">Callback receiving <c>(index, element)</c> and returning the loop body expression.</param>
    /// <param name="breakLabel">Optional break label target exiting the loop early (may carry a return value).</param>
    /// <param name="continueLabel">Optional void continue label target advancing to the next element.</param>
    /// <param name="fuelPerIteration">Fuel units deducted per iteration (<c>1</c> by default; <c>0</c> disables automatic fuel checks).</param>
    /// <returns>A <see cref="JitForEachStructExpression"/>.</returns>
    public static JitForEachStructExpression ForEachStruct<TStruct>(
        BufferId buffer,
        bool writable,
        Func<JitParameterExpression, JitParameterExpression, JitExpression> bodyFactory,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 1)
        where TStruct : unmanaged
    {
        if (buffer.Index < 0)
            throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        ArgumentNullException.ThrowIfNull(bodyFactory);
        if (continueLabel is not null && continueLabel.Type != JitType.Void)
            throw new ArgumentException("Continue label must have Void type.", nameof(continueLabel));
        if (fuelPerIteration < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelPerIteration), "Fuel per iteration cannot be negative.");

        int structSize = Unsafe.SizeOf<TStruct>();
        var idxVar = new JitParameterExpression(JitType.Int32, "index", typeof(int));
        var elemVar = new JitParameterExpression(JitType.BufferWindow, $"elem_{typeof(TStruct).Name}", typeof(TStruct));
        var body = bodyFactory(idxVar, elemVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"ForEachStruct body cannot return a {body.Type} value.");

        return new JitForEachStructExpression(
            buffer, typeof(TStruct), structSize, writable, elemVar, idxVar,
            body, breakLabel, continueLabel, fuelPerIteration);
    }

    /// <summary>
    /// Creates a <see cref="JitFieldAccessExpression"/> reading (or targeting for assignment) <paramref name="field"/>
    /// on <paramref name="target"/> (a managed class instance for <see cref="JitField.Class{TClass, TField}(ClassFieldRef{TClass, TField}, string?)"/>
    /// or <see cref="JitField.ClassStruct{TClass, TStruct}(ClassFieldRef{TClass, TStruct}, string?)"/>,
    /// an embedded struct field access for chained zero-copy sub-field access, or a scoped struct window,
    /// physically-promoted <see cref="StructVariable{TStruct}"/>, or inline
    /// <see cref="NewStruct{TStruct}(ValueTuple{JitField, JitExpression}[])"/> for <see cref="JitField.Struct{TStruct, TField}"/>).
    /// </summary>
    /// <param name="target">The managed class expression, embedded struct field expression, struct window, local struct variable, or struct constructor expression.</param>
    /// <param name="field">The verified field descriptor.</param>
    /// <returns>A <see cref="JitFieldAccessExpression"/> of type <see cref="JitField.JitType"/>.</returns>
    public static JitFieldAccessExpression Field(JitExpression target, JitField field)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(field);
        if (!field.IsValueTypeOwner)
        {
            RequireType(target, JitType.Object, nameof(target));
            Type? objClrType = GetExpressionClrType(target);
            if (objClrType is not null && !field.OwnerType.IsAssignableFrom(objClrType))
                throw new ArgumentException(
                    $"Field '{field}' belongs to '{field.OwnerType.Name}', but target has CLR type '{objClrType.Name}'.",
                    nameof(field));
            return new JitFieldAccessExpression(target, field);
        }

        Type? targetClrType = target switch
        {
            JitParameterExpression { Type: JitType.BufferWindow or JitType.Struct } p => p.ClrType,
            JitNewStructExpression ns => ns.StructType,
            JitFieldAccessExpression { Field.StorageKind: JitFieldStorageKind.Struct } parentFa => parentFa.Field.FieldType,
            _ => throw new ArgumentException(
                $"Struct field access target must be a scoped struct window, a StructVariable<T>, a NewStruct<T>, or an embedded struct field access (got {target.NodeType} of type {target.Type}).",
                nameof(target)),
        };

        if (targetClrType != field.OwnerType)
            throw new ArgumentException(
                $"Field '{field}' belongs to '{field.OwnerType.Name}', but target has type '{targetClrType?.Name ?? target.Type.ToString()}'.",
                nameof(field));

        return new JitFieldAccessExpression(target, field);
    }

    /// <summary>
    /// Performs a single bounds- and overflow-checked load of <paramref name="field"/> from element
    /// <paramref name="elementIndex"/> of <paramref name="buffer"/>.
    /// </summary>
    /// <remarks>
    /// When reading multiple fields from the same element, prefer <see cref="UsingStructElement{TStruct}"/>
    /// or <see cref="ForEachStruct{TStruct}(BufferId, bool, Func{JitParameterExpression, JitExpression}, JitLabelTarget?, JitLabelTarget?, int)"/>
    /// so all fields share a single hoisted bounds check.
    /// </remarks>
    public static JitStructScopeExpression StructLoad(BufferId buffer, JitExpression elementIndex, JitField field)
    {
        if (buffer.Index < 0)
            throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        RequireType(elementIndex, JitType.Int32, nameof(elementIndex));
        ArgumentNullException.ThrowIfNull(field);
        if (!field.IsValueTypeOwner)
            throw new NotSupportedException($"Field '{field}' must belong to an unmanaged struct.");
        if (field.StorageKind == JitFieldStorageKind.Struct)
            throw new ArgumentException($"Field '{field}' is an embedded struct; StructLoad requires a scalar leaf field (compose via SubField).", nameof(field));

        var structVar = new JitParameterExpression(JitType.BufferWindow, $"struct_{field.OwnerType.Name}", field.OwnerType);
        return new JitStructScopeExpression(
            buffer, elementIndex, field.OwnerType, field.OwnerByteSize, writable: false,
            structVar, new JitFieldAccessExpression(structVar, field));
    }

    /// <summary>
    /// Performs a single bounds-, overflow-, and writability-checked store of <paramref name="value"/> into
    /// <paramref name="field"/> of element <paramref name="elementIndex"/> in <paramref name="buffer"/>.
    /// </summary>
    public static JitStructScopeExpression StructStore(BufferId buffer, JitExpression elementIndex, JitField field, JitExpression value)
    {
        if (buffer.Index < 0)
            throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        RequireType(elementIndex, JitType.Int32, nameof(elementIndex));
        ArgumentNullException.ThrowIfNull(field);
        if (!field.IsValueTypeOwner)
            throw new NotSupportedException($"Field '{field}' must belong to an unmanaged struct.");
        if (field.StorageKind == JitFieldStorageKind.Struct)
            throw new ArgumentException($"Field '{field}' is an embedded struct; StructStore requires a scalar leaf field (compose via SubField).", nameof(field));
        if (field.IsReadOnly)
            throw new ArgumentException($"Field '{field}' is read-only and cannot be assigned.", nameof(field));
        RequireType(value, field.JitType, nameof(value));

        var structVar = new JitParameterExpression(JitType.BufferWindow, $"struct_{field.OwnerType.Name}", field.OwnerType);
        var assign = new JitBinaryExpression(JitExpressionType.Assign, new JitFieldAccessExpression(structVar, field), value, field.JitType);
        var voidBody = new JitBlockExpression(ImmutableArray<JitParameterExpression>.Empty, [assign], JitType.Void);
        return new JitStructScopeExpression(
            buffer, elementIndex, field.OwnerType, field.OwnerByteSize, writable: true,
            structVar, voidBody);
    }

    /// <summary>
    /// Constructs a physically-promoted <typeparamref name="TStruct"/> value initialized with the given
    /// <paramref name="initializers"/> (any omitted fields are zero-initialized).
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct type to construct.</typeparam>
    /// <param name="initializers">Ordered field/value initializer pairs evaluated left-to-right.</param>
    /// <returns>A <see cref="JitNewStructExpression"/> with <see cref="JitType.Struct"/>.</returns>
    public static JitNewStructExpression NewStruct<TStruct>(params (JitField Field, JitExpression Value)[] initializers)
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(initializers);
        var builder = ImmutableArray.CreateBuilder<JitFieldInit>(initializers.Length);
        for (int i = 0; i < initializers.Length; i++)
            builder.Add(new JitFieldInit(initializers[i].Field, initializers[i].Value));
        return NewStruct<TStruct>(builder.MoveToImmutable());
    }

    /// <summary>
    /// Constructs a physically-promoted <typeparamref name="TStruct"/> value initialized with the given
    /// <paramref name="initializers"/> (any omitted fields are zero-initialized).
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct type to construct.</typeparam>
    /// <param name="initializers">Ordered <see cref="JitFieldInit"/> bindings evaluated left-to-right.</param>
    /// <returns>A <see cref="JitNewStructExpression"/> with <see cref="JitType.Struct"/>.</returns>
    public static JitNewStructExpression NewStruct<TStruct>(IEnumerable<JitFieldInit> initializers)
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(initializers);
        var arr = initializers.ToImmutableArray();
        for (int i = 0; i < arr.Length; i++)
        {
            var init = arr[i];
            ArgumentNullException.ThrowIfNull(init.Field, nameof(initializers));
            ArgumentNullException.ThrowIfNull(init.Value, nameof(initializers));
            if (!init.Field.IsValueTypeOwner || init.Field.OwnerType != typeof(TStruct))
                throw new ArgumentException($"Field '{init.Field}' does not belong to struct '{typeof(TStruct).Name}'.", nameof(initializers));
            if (init.Field.StorageKind == JitFieldStorageKind.Struct)
                throw new ArgumentException($"Initializer field '{init.Field}' is an embedded struct; NewStruct requires scalar leaf fields (compose via SubField).", nameof(initializers));
            if (init.Value.Type != init.Field.JitType)
                throw new ArgumentException($"Initializer for field '{init.Field}' has type {init.Value.Type}, expected {init.Field.JitType}.", nameof(initializers));

            for (int j = 0; j < i; j++)
            {
                var prev = arr[j].Field;
                if (init.Field.ByteOffset < prev.ByteOffset + prev.ByteSize && prev.ByteOffset < init.Field.ByteOffset + init.Field.ByteSize)
                    throw new ArgumentException($"Duplicate or overlapping initializer for fields '{prev}' and '{init.Field}' in '{typeof(TStruct).Name}'.", nameof(initializers));
            }
        }

        return new JitNewStructExpression(typeof(TStruct), Unsafe.SizeOf<TStruct>(), arr);
    }

    /// <summary>
    /// Writes every initialized field of <paramref name="value"/> directly into writable struct window <paramref name="window"/>.
    /// </summary>
    public static JitStoreStructExpression StoreStruct(JitParameterExpression window, JitNewStructExpression value)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(value);
        if (window.Type != JitType.BufferWindow || window.ClrType != value.StructType)
            throw new ArgumentException($"Target window '{window}' must be a scoped struct window of type '{value.StructType.Name}'.", nameof(window));
        foreach (var init in value.Initializers)
        {
            if (init.Field.IsReadOnly)
                throw new ArgumentException($"Field '{init.Field}' is read-only and cannot be written to a struct window.", nameof(value));
        }
        return new JitStoreStructExpression(window, value, ImmutableArray<JitField>.Empty);
    }

    /// <summary>
    /// Writes all fields described by <paramref name="layout"/> from <paramref name="value"/> (a physically-promoted
    /// <see cref="StructVariable{TStruct}"/>, a <see cref="NewStruct{TStruct}(ValueTuple{JitField, JitExpression}[])"/>,
    /// an embedded struct field, or another struct window of <typeparamref name="TStruct"/>) into writable struct window
    /// <paramref name="window"/>.
    /// </summary>
    public static JitStoreStructExpression StoreStruct<TStruct>(
        JitParameterExpression window,
        JitExpression value,
        JitStructLayout<TStruct> layout)
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(layout);

        if (window.Type != JitType.BufferWindow || window.ClrType != typeof(TStruct))
            throw new ArgumentException($"Target window '{window}' must be a scoped struct window of type '{typeof(TStruct).Name}'.", nameof(window));

        Type? srcType = GetExpressionClrType(value);
        if ((value.Type is not (JitType.Struct or JitType.BufferWindow)) || srcType != typeof(TStruct))
            throw new ArgumentException($"Source value must be a struct variable, NewStruct, embedded struct field, or struct window of type '{typeof(TStruct).Name}'.", nameof(value));

        foreach (var f in layout.Fields)
        {
            if (f.IsReadOnly)
                throw new ArgumentException($"Layout field '{f}' is read-only and cannot be written to a struct window.", nameof(layout));
        }

        return new JitStoreStructExpression(window, value, layout.Fields);
    }

    /// <summary>
    /// Writes every initialized field of <paramref name="value"/> directly into a mutable embedded unmanaged struct field
    /// <paramref name="target"/> (inside a managed class or outer struct) with zero intermediate copies.
    /// </summary>
    public static JitBinaryExpression StoreStruct(JitFieldAccessExpression target, JitNewStructExpression value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(value);
        if (target.Field.StorageKind != JitFieldStorageKind.Struct)
            throw new ArgumentException($"Target field '{target.Field}' is not an embedded struct field (StorageKind.Struct).", nameof(target));
        return Assign(target, value);
    }

    /// <summary>
    /// Writes all fields described by <paramref name="layout"/> from <paramref name="value"/> (a physically-promoted
    /// <see cref="StructVariable{TStruct}"/>, a <see cref="NewStruct{TStruct}(ValueTuple{JitField, JitExpression}[])"/>,
    /// a scoped struct window, or another embedded struct field of <typeparamref name="TStruct"/>) directly into a
    /// mutable embedded unmanaged struct field <paramref name="target"/> with zero intermediate heap allocations.
    /// </summary>
    public static JitBlockExpression StoreStruct<TStruct>(
        JitFieldAccessExpression target,
        JitExpression value,
        JitStructLayout<TStruct> layout)
        where TStruct : unmanaged
    {
        RequireAssignableField(target, nameof(target));
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(layout);

        if (target.Field.StorageKind != JitFieldStorageKind.Struct || target.Field.FieldType != typeof(TStruct))
            throw new ArgumentException(
                $"Target field '{target.Field}' must be an embedded struct field of type '{typeof(TStruct).Name}'.",
                nameof(target));

        Type? srcType = GetExpressionClrType(value);
        if ((value.Type is not (JitType.Struct or JitType.BufferWindow)) || srcType != typeof(TStruct))
            throw new ArgumentException(
                $"Source value must be a struct variable, NewStruct, embedded struct field, or struct window of type '{typeof(TStruct).Name}'.",
                nameof(value));

        foreach (var f in layout.Fields)
        {
            if (f.IsReadOnly)
                throw new ArgumentException($"Layout field '{f}' is read-only and cannot be written.", nameof(layout));
        }

        var vars = ImmutableArray.CreateBuilder<JitParameterExpression>();
        var stmts = ImmutableArray.CreateBuilder<JitExpression>();

        // Evaluate target object root at most once if it is an arbitrary non-parameter expression
        var effectiveTarget = BindFieldChainRootIfNeeded(target, vars, stmts, "dst_owner");

        JitExpression effectiveSource = value;
        if (value is JitNewStructExpression ns)
        {
            var tmpStruct = StructVariable<TStruct>("tmp_struct");
            vars.Add(tmpStruct);
            stmts.Add(Assign(tmpStruct, ns));
            effectiveSource = tmpStruct;
        }
        else if (value is JitFieldAccessExpression srcFa)
        {
            effectiveSource = BindFieldChainRootIfNeeded(srcFa, vars, stmts, "src_owner");
        }

        // Snapshot source fields into scalar locals if source may alias destination (window/embedded field)
        if (effectiveSource is JitFieldAccessExpression || (effectiveSource is JitParameterExpression ep && ep.Type == JitType.BufferWindow))
        {
            var temps = new JitParameterExpression[layout.Fields.Length];
            for (int i = 0; i < layout.Fields.Length; i++)
            {
                var f = layout.Fields[i];
                var tv = new JitParameterExpression(f.JitType, $"tmp_{i}", f.FieldType);
                vars.Add(tv);
                temps[i] = tv;
                stmts.Add(Assign(tv, Field(effectiveSource, f)));
            }
            for (int i = 0; i < layout.Fields.Length; i++)
                stmts.Add(Assign(Field(effectiveTarget, layout.Fields[i]), temps[i]));
        }
        else
        {
            for (int i = 0; i < layout.Fields.Length; i++)
            {
                var f = layout.Fields[i];
                stmts.Add(Assign(Field(effectiveTarget, f), Field(effectiveSource, f)));
            }
        }

        return new JitBlockExpression(vars.ToImmutable(), stmts.ToImmutable(), JitType.Void);
    }

    private static JitFieldAccessExpression BindFieldChainRootIfNeeded(
        JitFieldAccessExpression chain,
        ImmutableArray<JitParameterExpression>.Builder vars,
        ImmutableArray<JitExpression>.Builder stmts,
        string tempName)
    {
        var links = new List<JitField>(4);
        JitFieldAccessExpression cur = chain;
        while (cur.Field.IsValueTypeOwner && cur.Target is JitFieldAccessExpression parent)
        {
            links.Add(cur.Field);
            cur = parent;
        }

        if (cur.Field.IsValueTypeOwner || cur.Target is JitParameterExpression)
            return chain;

        var tmpObj = new JitParameterExpression(JitType.Object, tempName, GetExpressionClrType(cur.Target));
        vars.Add(tmpObj);
        stmts.Add(Assign(tmpObj, cur.Target));

        var rebuilt = new JitFieldAccessExpression(tmpObj, cur.Field);
        for (int i = links.Count - 1; i >= 0; i--)
            rebuilt = new JitFieldAccessExpression(rebuilt, links[i]);
        return rebuilt;
    }

    // =========================================================================
    // Assignments & Compound Assignments Targeting JitFieldAccessExpression
    // =========================================================================

    /// <summary>
    /// Creates an assignment expression (<c>left = right</c>) writing <paramref name="right"/> into a mutable
    /// scalar, managed object-reference (GC write-barrier safe), or embedded unmanaged struct field.
    /// </summary>
    public static JitBinaryExpression Assign(JitFieldAccessExpression left, JitExpression right)
    {
        RequireAssignableField(left, nameof(left));
        ArgumentNullException.ThrowIfNull(right);

        if (left.Field.StorageKind == JitFieldStorageKind.ObjectRef)
        {
            ValidateObjectFieldAssignability(right, left.Field.FieldType, $"field '{left.Field}'", nameof(right));
            return new JitBinaryExpression(JitExpressionType.Assign, left, right, left.Type);
        }

        if (left.Field.StorageKind == JitFieldStorageKind.Struct)
        {
            if (right is not JitNewStructExpression ns || ns.StructType != left.Field.FieldType)
                throw new ArgumentException(
                    $"Assigning directly to embedded struct field '{left.Field}' requires a NewStruct<{left.Field.FieldType.Name}> initializer " +
                    $"(or use StoreStruct with a JitStructLayout<{left.Field.FieldType.Name}> to copy from a StructVariable or window).",
                    nameof(right));

            foreach (var init in ns.Initializers)
            {
                if (init.Field.IsReadOnly)
                    throw new ArgumentException($"Field '{init.Field}' is read-only and cannot be written.", nameof(right));
            }

            return new JitBinaryExpression(JitExpressionType.Assign, left, right, JitType.Void);
        }

        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(JitExpressionType.Assign, left, right, left.Type);
    }

    /// <summary>Creates a compound addition assignment (<c>left += right</c>) on a mutable numeric field.</summary>
    public static JitBinaryExpression AddAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeNumericFieldCompoundAssign(JitExpressionType.AddAssign, left, right);

    /// <summary>Creates a compound subtraction assignment (<c>left -= right</c>) on a mutable numeric field.</summary>
    public static JitBinaryExpression SubtractAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeNumericFieldCompoundAssign(JitExpressionType.SubtractAssign, left, right);

    /// <summary>Creates a compound multiplication assignment (<c>left *= right</c>) on a mutable numeric field.</summary>
    public static JitBinaryExpression MultiplyAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeNumericFieldCompoundAssign(JitExpressionType.MultiplyAssign, left, right);

    /// <summary>Creates a compound division assignment (<c>left /= right</c>) on a mutable numeric field.</summary>
    public static JitBinaryExpression DivideAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeNumericFieldCompoundAssign(JitExpressionType.DivideAssign, left, right);

    /// <summary>Creates a compound remainder assignment (<c>left %= right</c>) on a mutable integer field.</summary>
    public static JitBinaryExpression ModuloAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeIntegerFieldCompoundAssign(JitExpressionType.ModuloAssign, left, right);

    /// <summary>Creates a compound bitwise/boolean AND assignment (<c>left &amp;= right</c>) on a mutable field.</summary>
    public static JitBinaryExpression AndAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeIntOrBoolFieldCompoundAssign(JitExpressionType.AndAssign, left, right);

    /// <summary>Creates a compound bitwise/boolean OR assignment (<c>left |= right</c>) on a mutable field.</summary>
    public static JitBinaryExpression OrAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeIntOrBoolFieldCompoundAssign(JitExpressionType.OrAssign, left, right);

    /// <summary>Creates a compound bitwise/boolean XOR assignment (<c>left ^= right</c>) on a mutable field.</summary>
    public static JitBinaryExpression ExclusiveOrAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeIntOrBoolFieldCompoundAssign(JitExpressionType.ExclusiveOrAssign, left, right);

    /// <summary>Creates a compound left-shift assignment (<c>left &lt;&lt;= right</c>) on a mutable integer field.</summary>
    public static JitBinaryExpression LeftShiftAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeIntegerFieldCompoundAssign(JitExpressionType.LeftShiftAssign, left, right);

    /// <summary>Creates a compound right-shift assignment (<c>left &gt;&gt;= right</c>) on a mutable integer field.</summary>
    public static JitBinaryExpression RightShiftAssign(JitFieldAccessExpression left, JitExpression right)
        => MakeIntegerFieldCompoundAssign(JitExpressionType.RightShiftAssign, left, right);

    /// <summary>Creates a prefix increment expression (<c>++field</c>) on a mutable numeric field.</summary>
    public static JitUnaryExpression PreIncrementAssign(JitFieldAccessExpression field)
        => MakeFieldIncDec(JitExpressionType.PreIncrementAssign, field);

    /// <summary>Creates a prefix decrement expression (<c>--field</c>) on a mutable numeric field.</summary>
    public static JitUnaryExpression PreDecrementAssign(JitFieldAccessExpression field)
        => MakeFieldIncDec(JitExpressionType.PreDecrementAssign, field);

    /// <summary>Creates a postfix increment expression (<c>field++</c>) on a mutable numeric field.</summary>
    public static JitUnaryExpression PostIncrementAssign(JitFieldAccessExpression field)
        => MakeFieldIncDec(JitExpressionType.PostIncrementAssign, field);

    /// <summary>Creates a postfix decrement expression (<c>field--</c>) on a mutable numeric field.</summary>
    public static JitUnaryExpression PostDecrementAssign(JitFieldAccessExpression field)
        => MakeFieldIncDec(JitExpressionType.PostDecrementAssign, field);

    private static void RequireAssignableField(JitFieldAccessExpression fieldExpr, string paramName)
    {
        ArgumentNullException.ThrowIfNull(fieldExpr, paramName);
        JitFieldAccessExpression cur = fieldExpr;
        while (true)
        {
            if (cur.Field.IsReadOnly)
                throw new ArgumentException($"Field '{cur.Field}' is read-only and cannot be assigned.", paramName);

            if (!cur.Field.IsValueTypeOwner)
                return;

            if (cur.Target is JitFieldAccessExpression parent)
            {
                cur = parent;
                continue;
            }

            if (cur.Target is not JitParameterExpression)
                throw new ArgumentException($"Cannot assign to field '{fieldExpr.Field}' on a temporary r-value '{cur.Target.NodeType}'.", paramName);

            return;
        }
    }

    private static JitBinaryExpression MakeNumericFieldCompoundAssign(JitExpressionType op, JitFieldAccessExpression left, JitExpression right)
    {
        RequireAssignableField(left, nameof(left));
        if (!left.Type.IsNumeric())
            throw new ArgumentException($"{op} requires a numeric target field (got {left.Type}).", nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeIntegerFieldCompoundAssign(JitExpressionType op, JitFieldAccessExpression left, JitExpression right)
    {
        RequireAssignableField(left, nameof(left));
        if (!left.Type.IsInteger())
            throw new ArgumentException($"{op} requires an integer target field (got {left.Type}).", nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeIntOrBoolFieldCompoundAssign(JitExpressionType op, JitFieldAccessExpression left, JitExpression right)
    {
        RequireAssignableField(left, nameof(left));
        if (left.Type != JitType.Bool && !left.Type.IsInteger())
            throw new ArgumentException($"{op} requires a Bool, Int32, or Int64 target field (got {left.Type}).", nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitUnaryExpression MakeFieldIncDec(JitExpressionType op, JitFieldAccessExpression field)
    {
        RequireAssignableField(field, nameof(field));
        if (!field.Type.IsNumeric())
            throw new ArgumentException($"{op} requires a numeric field (got {field.Type}).", nameof(field));
        return new JitUnaryExpression(op, field, field.Type);
    }
}
