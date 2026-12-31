using System.Runtime.CompilerServices;
using MicroJit.Runtime;

namespace MicroJit.Expressions;

public abstract partial class JitExpression
{
    // =========================================================================
    // .NET Reference-Type (Class, String & Array) Zero-Reflection Accessors
    // =========================================================================

    /// <summary>
    /// Explicitly null-checks <paramref name="target"/>, trapping with <see cref="Ir.TrapKind.NullReference"/>
    /// if it evaluates to <see langword="null"/>, and yields the verified non-null object reference.
    /// </summary>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <returns>A <see cref="JitCheckNotNullExpression"/> preserving the target's CLR type metadata.</returns>
    public static JitCheckNotNullExpression CheckNotNull(JitExpression target)
    {
        RequireType(target, JitType.Object, nameof(target));
        return new JitCheckNotNullExpression(target);
    }

    /// <summary>
    /// Reads the UTF-16 character length (<see cref="string.Length"/>) directly from a managed <see cref="string"/>
    /// in cooperative no-GC native code using <see cref="ClrObjectLayout.StringLengthOffset"/>.
    /// </summary>
    /// <param name="str">A <see cref="JitType.Object"/> expression referring to a managed <see cref="string"/>.</param>
    /// <returns>A <see cref="JitStringLengthExpression"/> of type <see cref="JitType.Int32"/>.</returns>
    public static JitStringLengthExpression StringLength(JitExpression str)
    {
        RequireObjectClrType(str, typeof(string), nameof(str));
        return new JitStringLengthExpression(str);
    }

    /// <summary>
    /// Reads the UTF-16 code unit at zero-based index <paramref name="charIndex"/> from a managed <see cref="string"/>
    /// with null and bounds checking, returning a zero-extended <see cref="JitType.Int32"/> (<c>0..65535</c>).
    /// </summary>
    /// <param name="str">A <see cref="JitType.Object"/> expression referring to a managed <see cref="string"/>.</param>
    /// <param name="charIndex">The <see cref="JitType.Int32"/> zero-based character index expression.</param>
    /// <returns>A <see cref="JitStringCharExpression"/> of type <see cref="JitType.Int32"/>.</returns>
    public static JitStringCharExpression StringChar(JitExpression str, JitExpression charIndex)
    {
        RequireObjectClrType(str, typeof(string), nameof(str));
        RequireType(charIndex, JitType.Int32, nameof(charIndex));
        return new JitStringCharExpression(str, charIndex);
    }

    /// <summary>
    /// Validates a contiguous slice of <paramref name="charCount"/> UTF-16 characters starting at <paramref name="startCharIndex"/>
    /// in <paramref name="str"/> once and binds a lexically scoped read-only <see cref="JitType.BufferWindow"/> handle
    /// (<c>charCount * 2</c> bytes) for zero-bounds-check <see cref="WindowLoadUInt16"/> / <see cref="WindowLoadInt64"/> reads.
    /// </summary>
    /// <param name="str">A <see cref="JitType.Object"/> expression referring to a managed <see cref="string"/>.</param>
    /// <param name="startCharIndex">The <see cref="JitType.Int32"/> zero-based starting character index expression.</param>
    /// <param name="charCount">Compile-time positive number of UTF-16 characters to validate.</param>
    /// <param name="bodyFactory">Callback receiving the scoped read-only window variable and returning the body expression.</param>
    /// <returns>A <see cref="JitStringSliceScopeExpression"/> whose type matches the body's type.</returns>
    public static JitStringSliceScopeExpression UsingStringSlice(
        JitExpression str,
        JitExpression startCharIndex,
        int charCount,
        Func<JitParameterExpression, JitExpression> bodyFactory)
    {
        RequireObjectClrType(str, typeof(string), nameof(str));
        RequireType(startCharIndex, JitType.Int32, nameof(startCharIndex));
        if (charCount <= 0 || (long)charCount * sizeof(char) > ClrObjectLayout.MaxObjectFieldOffset)
            throw new ArgumentOutOfRangeException(nameof(charCount), $"charCount must be between 1 and {ClrObjectLayout.MaxObjectFieldOffset / sizeof(char)}.");
        ArgumentNullException.ThrowIfNull(bodyFactory);

        var winVar = new JitParameterExpression(JitType.BufferWindow, "str_slice");
        var body = bodyFactory(winVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"UsingStringSlice body cannot return a {body.Type} value.");

        return new JitStringSliceScopeExpression(str, startCharIndex, charCount, winVar, body);
    }

    /// <summary>
    /// Reads the 32-bit element length (<c>array.Length</c>) directly from a managed single-dimensional array
    /// <typeparamref name="T"/>[] using its runtime-measured <see cref="ClrObjectLayout.GetArrayLayout{T}"/>.
    /// </summary>
    /// <typeparam name="T">The array element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="T"/>[].</param>
    /// <returns>A <see cref="JitArrayLengthExpression"/> of type <see cref="JitType.Int32"/>.</returns>
    public static JitArrayLengthExpression ArrayLength<T>(JitExpression array)
    {
        RequireObjectClrType(array, typeof(T[]), nameof(array));
        return new JitArrayLengthExpression(array, typeof(T), ClrObjectLayout.GetArrayLayout<T>());
    }

    /// <summary>
    /// Performs a null- and bounds-checked element load from a managed single-dimensional array <typeparamref name="T"/>[]
    /// at <paramref name="index"/>, supporting primitives, <see cref="bool"/>, <see cref="char"/>, primitive-backed
    /// <see cref="Enum"/>s, and managed reference types (<c>class</c>, <see cref="string"/>, nested arrays).
    /// </summary>
    /// <typeparam name="T">The array element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="T"/>[].</param>
    /// <param name="index">The <see cref="JitType.Int32"/> zero-based element index expression.</param>
    /// <returns>A <see cref="JitArrayGetExpression"/> yielding the loaded scalar or <see cref="JitType.Object"/> element.</returns>
    public static JitArrayGetExpression ArrayGet<T>(JitExpression array, JitExpression index)
    {
        RequireObjectClrType(array, typeof(T[]), nameof(array));
        RequireType(index, JitType.Int32, nameof(index));
        var (storageKind, jitType, _) = ClassifyArrayElementType<T>();
        var layout = ClrObjectLayout.GetArrayLayout<T>();
        return new JitArrayGetExpression(array, index, typeof(T), jitType, storageKind, layout);
    }

    /// <summary>
    /// Performs a null- and bounds-checked element store into a managed single-dimensional array
    /// <typeparamref name="T"/>[] at <paramref name="index"/>, supporting primitives, <see cref="bool"/>,
    /// <see cref="char"/>, primitive-backed <see cref="Enum"/>s, and managed reference types (<c>class</c>,
    /// <see cref="string"/>, <c>interface</c>, and nested reference arrays).
    /// </summary>
    /// <remarks>
    /// For reference-type arrays, stores execute through a GC-sound card-table write barrier with full runtime
    /// CLR array covariance checking, trapping cleanly with <see cref="Ir.TrapKind.TypeMismatch"/> when writing an
    /// incompatible object into a covariant array (for example, storing a <c>Cat</c> into an <c>Animal[]</c> backed
    /// by <c>new Dog[n]</c>). Storing <see cref="Null"/> uses a fast-path zero store without invoking the write barrier.
    /// </remarks>
    /// <typeparam name="T">The scalar, enum, or managed reference array element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="T"/>[].</param>
    /// <param name="index">The <see cref="JitType.Int32"/> zero-based element index expression.</param>
    /// <param name="value">The value expression matching the element's <see cref="JitType"/>.</param>
    /// <returns>A <see cref="JitArraySetExpression"/> of type <see cref="JitType.Void"/>.</returns>
    public static JitArraySetExpression ArraySet<T>(JitExpression array, JitExpression index, JitExpression value)
    {
        RequireObjectClrType(array, typeof(T[]), nameof(array));
        RequireType(index, JitType.Int32, nameof(index));
        var (storageKind, jitType, _) = ClassifyArrayElementType<T>();
        if (storageKind == JitFieldStorageKind.ObjectRef)
            ValidateArrayElementAssignability(value, typeof(T), nameof(value));
        else
            RequireType(value, jitType, nameof(value));
        var layout = ClrObjectLayout.GetArrayLayout<T>();
        return new JitArraySetExpression(array, index, value, typeof(T), storageKind, layout);
    }

    /// <summary>
    /// Validates a contiguous slice of <paramref name="elementCount"/> unmanaged <typeparamref name="T"/> elements
    /// starting at <paramref name="startIndex"/> in <paramref name="array"/> once and binds a lexically scoped
    /// <see cref="JitType.BufferWindow"/> handle for zero-bounds-check reads and writes inside <paramref name="bodyFactory"/>.
    /// </summary>
    /// <typeparam name="T">The unmanaged array element type (primitive, enum, or unmanaged struct).</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="T"/>[].</param>
    /// <param name="startIndex">The <see cref="JitType.Int32"/> zero-based starting element index expression.</param>
    /// <param name="elementCount">Compile-time positive number of elements to validate.</param>
    /// <param name="writable"><see langword="true"/> to permit writes through the scoped window.</param>
    /// <param name="bodyFactory">Callback receiving the scoped window variable and returning the body expression.</param>
    /// <returns>A <see cref="JitArraySliceScopeExpression"/> whose type matches the body's type.</returns>
    public static JitArraySliceScopeExpression UsingArraySlice<T>(
        JitExpression array,
        JitExpression startIndex,
        int elementCount,
        bool writable,
        Func<JitParameterExpression, JitExpression> bodyFactory)
        where T : unmanaged
    {
        RequireObjectClrType(array, typeof(T[]), nameof(array));
        RequireType(startIndex, JitType.Int32, nameof(startIndex));
        var layout = ClrObjectLayout.GetArrayLayout<T>();
        if (elementCount <= 0 || (long)elementCount * layout.ElementSize > ClrObjectLayout.MaxObjectFieldOffset)
            throw new ArgumentOutOfRangeException(
                nameof(elementCount),
                $"elementCount must be positive and total slice byte size must not exceed {ClrObjectLayout.MaxObjectFieldOffset} bytes.");
        ArgumentNullException.ThrowIfNull(bodyFactory);

        Type? windowClrType = elementCount == 1 ? typeof(T) : null;
        var winVar = new JitParameterExpression(JitType.BufferWindow, $"arr_{typeof(T).Name}", windowClrType);
        var body = bodyFactory(winVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"UsingArraySlice body cannot return a {body.Type} value.");

        return new JitArraySliceScopeExpression(array, startIndex, elementCount, typeof(T), writable, layout, winVar, body);
    }

    /// <summary>
    /// Validates a single unmanaged struct element at <paramref name="index"/> in <paramref name="array"/> once and
    /// binds a typed <see cref="JitType.BufferWindow"/> handle for zero-bounds-check <see cref="Field(JitExpression, JitField)"/>
    /// reads and writes.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="TStruct"/>[].</param>
    /// <param name="index">The <see cref="JitType.Int32"/> zero-based element index expression.</param>
    /// <param name="writable"><see langword="true"/> to permit field mutations on the element.</param>
    /// <param name="bodyFactory">Callback receiving the typed element window variable and returning the body expression.</param>
    /// <returns>A <see cref="JitArraySliceScopeExpression"/> whose type matches the body's type.</returns>
    public static JitArraySliceScopeExpression UsingArrayElement<TStruct>(
        JitExpression array,
        JitExpression index,
        bool writable,
        Func<JitParameterExpression, JitExpression> bodyFactory)
        where TStruct : unmanaged
        => UsingArraySlice<TStruct>(array, index, elementCount: 1, writable, bodyFactory);

    /// <summary>
    /// Iterates over every element of a managed single-dimensional array <typeparamref name="T"/>[] (reference types,
    /// primitive scalars, enums, or read-only unmanaged structs on .NET 8+) with a hoisted null check and length load.
    /// </summary>
    /// <typeparam name="T">The array element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="T"/>[].</param>
    /// <param name="bodyFactory">Callback receiving the scoped current-element variable and returning the loop body expression.</param>
    /// <param name="breakLabel">Optional break label target exiting the loop early (may carry a return value).</param>
    /// <param name="continueLabel">Optional void continue label target advancing to the next element.</param>
    /// <param name="fuelPerIteration">Fuel units deducted per iteration (<c>1</c> by default; <c>0</c> disables automatic fuel checks).</param>
    /// <returns>A <see cref="JitForEachArrayExpression"/>.</returns>
    public static JitForEachArrayExpression ForEachArray<T>(
        JitExpression array,
        Func<JitParameterExpression, JitExpression> bodyFactory,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 1)
    {
        ArgumentNullException.ThrowIfNull(bodyFactory);
        return CreateForEachArray<T>(
            array,
            writable: false,
            withIndex: false,
            elemOnlyFactory: bodyFactory,
            indexAndElemFactory: null,
            breakLabel,
            continueLabel,
            fuelPerIteration);
    }

    /// <summary>
    /// Iterates over every element of a managed single-dimensional array <typeparamref name="T"/>[], supplying both
    /// the zero-based <see cref="JitType.Int32"/> index and the current element variable to <paramref name="bodyFactory"/>.
    /// </summary>
    /// <typeparam name="T">The array element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="T"/>[].</param>
    /// <param name="bodyFactory">Callback receiving <c>(index, element)</c> and returning the loop body expression.</param>
    /// <param name="breakLabel">Optional break label target exiting the loop early (may carry a return value).</param>
    /// <param name="continueLabel">Optional void continue label target advancing to the next element.</param>
    /// <param name="fuelPerIteration">Fuel units deducted per iteration (<c>1</c> by default; <c>0</c> disables automatic fuel checks).</param>
    /// <returns>A <see cref="JitForEachArrayExpression"/>.</returns>
    public static JitForEachArrayExpression ForEachArray<T>(
        JitExpression array,
        Func<JitParameterExpression, JitParameterExpression, JitExpression> bodyFactory,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 1)
    {
        ArgumentNullException.ThrowIfNull(bodyFactory);
        return CreateForEachArray<T>(
            array,
            writable: false,
            withIndex: true,
            elemOnlyFactory: null,
            indexAndElemFactory: bodyFactory,
            breakLabel,
            continueLabel,
            fuelPerIteration);
    }

    /// <summary>
    /// Iterates over every unmanaged struct element in a managed <typeparamref name="TStruct"/>[] array, binding a
    /// scoped <see cref="JitType.BufferWindow"/> variable for zero-bounds-check <see cref="Field(JitExpression, JitField)"/>
    /// reads and optional in-place mutations.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="TStruct"/>[].</param>
    /// <param name="writable"><see langword="true"/> to permit field mutations on each struct element.</param>
    /// <param name="bodyFactory">Callback receiving the scoped element window variable and returning the loop body expression.</param>
    /// <param name="breakLabel">Optional break label target exiting the loop early (may carry a return value).</param>
    /// <param name="continueLabel">Optional void continue label target advancing to the next element.</param>
    /// <param name="fuelPerIteration">Fuel units deducted per iteration (<c>1</c> by default; <c>0</c> disables automatic fuel checks).</param>
    /// <returns>A <see cref="JitForEachArrayExpression"/>.</returns>
    public static JitForEachArrayExpression ForEachArray<TStruct>(
        JitExpression array,
        bool writable,
        Func<JitParameterExpression, JitExpression> bodyFactory,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 1)
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(bodyFactory);
        return CreateForEachStructArray<TStruct>(
            array,
            writable,
            withIndex: false,
            elemOnlyFactory: bodyFactory,
            indexAndElemFactory: null,
            breakLabel,
            continueLabel,
            fuelPerIteration);
    }

    /// <summary>
    /// Iterates over every unmanaged struct element in a managed <typeparamref name="TStruct"/>[] array, supplying both
    /// the zero-based <see cref="JitType.Int32"/> index and the scoped <see cref="JitType.BufferWindow"/> element variable.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged struct element type.</typeparam>
    /// <param name="array">A <see cref="JitType.Object"/> expression referring to a <typeparamref name="TStruct"/>[].</param>
    /// <param name="writable"><see langword="true"/> to permit field mutations on each struct element.</param>
    /// <param name="bodyFactory">Callback receiving <c>(index, element)</c> and returning the loop body expression.</param>
    /// <param name="breakLabel">Optional break label target exiting the loop early (may carry a return value).</param>
    /// <param name="continueLabel">Optional void continue label target advancing to the next element.</param>
    /// <param name="fuelPerIteration">Fuel units deducted per iteration (<c>1</c> by default; <c>0</c> disables automatic fuel checks).</param>
    /// <returns>A <see cref="JitForEachArrayExpression"/>.</returns>
    public static JitForEachArrayExpression ForEachArray<TStruct>(
        JitExpression array,
        bool writable,
        Func<JitParameterExpression, JitParameterExpression, JitExpression> bodyFactory,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 1)
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(bodyFactory);
        return CreateForEachStructArray<TStruct>(
            array,
            writable,
            withIndex: true,
            elemOnlyFactory: null,
            indexAndElemFactory: bodyFactory,
            breakLabel,
            continueLabel,
            fuelPerIteration);
    }

    private static JitForEachArrayExpression CreateForEachArray<T>(
        JitExpression array,
        bool writable,
        bool withIndex,
        Func<JitParameterExpression, JitExpression>? elemOnlyFactory,
        Func<JitParameterExpression, JitParameterExpression, JitExpression>? indexAndElemFactory,
        JitLabelTarget? breakLabel,
        JitLabelTarget? continueLabel,
        int fuelPerIteration)
    {
        RequireObjectClrType(array, typeof(T[]), nameof(array));
        if (continueLabel is not null && continueLabel.Type != JitType.Void)
            throw new ArgumentException("Continue label must have Void type.", nameof(continueLabel));
        if (fuelPerIteration < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelPerIteration), "Fuel per iteration cannot be negative.");

        JitFieldStorageKind? storageKind;
        JitParameterExpression elemVar;
        if (!typeof(T).IsValueType)
        {
            storageKind = JitFieldStorageKind.ObjectRef;
            elemVar = new JitParameterExpression(JitType.Object, $"elem_{typeof(T).Name}", typeof(T));
        }
        else if (JitField.TryClassifyScalarFieldType(typeof(T), out var scalarKind, out var jitType, out _))
        {
            storageKind = scalarKind;
            elemVar = new JitParameterExpression(jitType, $"elem_{typeof(T).Name}", typeof(T));
        }
        else
        {
#if NET8_0_OR_GREATER
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                throw new NotSupportedException(
                    $"Array element value type '{typeof(T).Name}' contains managed references and is not supported by ForEachArray.");
            storageKind = null;
            elemVar = new JitParameterExpression(JitType.BufferWindow, $"elem_{typeof(T).Name}", typeof(T));
#else
            throw new NotSupportedException(
                $"Struct array element type '{typeof(T).Name}' requires the ForEachArray<TStruct>(array, writable, ...) overload on netstandard2.0.");
#endif
        }

        var layout = ClrObjectLayout.GetArrayLayout<T>();
        var idxVar = withIndex ? new JitParameterExpression(JitType.Int32, "index", typeof(int)) : null;
        var body = withIndex ? indexAndElemFactory!(idxVar!, elemVar) : elemOnlyFactory!(elemVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"ForEachArray body cannot return a {body.Type} value.");

        return new JitForEachArrayExpression(
            array, typeof(T), storageKind, writable, layout, elemVar, idxVar,
            body, breakLabel, continueLabel, fuelPerIteration);
    }

    private static JitForEachArrayExpression CreateForEachStructArray<TStruct>(
        JitExpression array,
        bool writable,
        bool withIndex,
        Func<JitParameterExpression, JitExpression>? elemOnlyFactory,
        Func<JitParameterExpression, JitParameterExpression, JitExpression>? indexAndElemFactory,
        JitLabelTarget? breakLabel,
        JitLabelTarget? continueLabel,
        int fuelPerIteration)
        where TStruct : unmanaged
    {
        RequireObjectClrType(array, typeof(TStruct[]), nameof(array));
        if (continueLabel is not null && continueLabel.Type != JitType.Void)
            throw new ArgumentException("Continue label must have Void type.", nameof(continueLabel));
        if (fuelPerIteration < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelPerIteration), "Fuel per iteration cannot be negative.");

        var layout = ClrObjectLayout.GetArrayLayout<TStruct>();
        var elemVar = new JitParameterExpression(JitType.BufferWindow, $"elem_{typeof(TStruct).Name}", typeof(TStruct));
        var idxVar = withIndex ? new JitParameterExpression(JitType.Int32, "index", typeof(int)) : null;
        var body = withIndex ? indexAndElemFactory!(idxVar!, elemVar) : elemOnlyFactory!(elemVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"ForEachArray body cannot return a {body.Type} value.");

        return new JitForEachArrayExpression(
            array, typeof(TStruct), elementStorageKind: null, writable, layout, elemVar, idxVar,
            body, breakLabel, continueLabel, fuelPerIteration);
    }

    private static void RequireObjectClrType(JitExpression expr, Type expectedClrType, string paramName)
    {
        RequireType(expr, JitType.Object, paramName);
        Type? actual = GetExpressionClrType(expr);
        if (actual is not null && !expectedClrType.IsAssignableFrom(actual) && actual != typeof(object))
            throw new ArgumentException(
                $"Expected an object expression compatible with '{expectedClrType.Name}', but got CLR type '{actual.Name}'.",
                paramName);
    }

    private static (JitFieldStorageKind StorageKind, JitType JitType, int ByteSize) ClassifyArrayElementType<T>()
    {
        if (!typeof(T).IsValueType)
            return (JitFieldStorageKind.ObjectRef, JitType.Object, ClrObjectLayout.ReferenceSize);

        if (JitField.TryClassifyScalarFieldType(typeof(T), out var storageKind, out var jitType, out int byteSize))
            return (storageKind, jitType, byteSize);

        throw new NotSupportedException(
            $"Array element type '{typeof(T).Name}' is not a scalar or reference type; " +
            "for unmanaged struct arrays, use UsingArrayElement<TStruct> or ForEachArray<TStruct>(array, writable, ...).");
    }

    // =========================================================================
    // Phase 3: Guarded Devirtualization (GDV) & Inline-Cached Type Dispatch
    // =========================================================================

    /// <summary>
    /// Tests whether <paramref name="target"/> is non-null and has the exact runtime concrete type <typeparamref name="T"/>
    /// (<c>obj != null &amp;&amp; obj.GetType() == typeof(T)</c>), returning <see cref="JitType.Bool"/>.
    /// </summary>
    /// <typeparam name="T">The exact reference type to match (must have a parameterless constructor or use the <see cref="JitTypeToken{T}"/> overload).</typeparam>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <returns>A <see cref="JitIsExactTypeExpression"/> of type <see cref="JitType.Bool"/>.</returns>
    public static JitIsExactTypeExpression IsExactType<T>(JitExpression target)
        where T : class, new()
        => IsExactType(target, (JitTypeToken)ClrObjectLayout.GetExactTypeToken<T>());

    /// <summary>
    /// Tests whether <paramref name="target"/> is non-null and matches the exact runtime concrete type <paramref name="token"/>,
    /// returning <see cref="JitType.Bool"/>.
    /// </summary>
    /// <typeparam name="T">The exact reference type represented by <paramref name="token"/>.</typeparam>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="token">A verified <see cref="JitTypeToken{T}"/> obtained via <see cref="ClrObjectLayout.GetExactTypeToken{T}(T)"/>.</param>
    /// <returns>A <see cref="JitIsExactTypeExpression"/> of type <see cref="JitType.Bool"/>.</returns>
    public static JitIsExactTypeExpression IsExactType<T>(JitExpression target, JitTypeToken<T> token)
        where T : class
        => IsExactType(target, (JitTypeToken)token);

    /// <summary>
    /// Tests whether <paramref name="target"/> is non-null and matches the exact runtime concrete type <paramref name="token"/>,
    /// returning <see cref="JitType.Bool"/>.
    /// </summary>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="token">A verified <see cref="JitTypeToken"/>.</param>
    /// <returns>A <see cref="JitIsExactTypeExpression"/> of type <see cref="JitType.Bool"/>.</returns>
    public static JitIsExactTypeExpression IsExactType(JitExpression target, JitTypeToken token)
    {
        RequireType(target, JitType.Object, nameof(target));
        RequireValidTypeToken(token, nameof(token));
        return new JitIsExactTypeExpression(target, token);
    }

    /// <summary>
    /// Asserts that <paramref name="target"/> is non-null and has the exact runtime concrete type <typeparamref name="T"/>,
    /// trapping with <see cref="Ir.TrapKind.NullReference"/> if <see langword="null"/> or
    /// <see cref="Ir.TrapKind.TypeMismatch"/> on mismatch, and returns the concrete-typed object expression.
    /// </summary>
    /// <typeparam name="T">The exact reference type to assert.</typeparam>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <returns>A <see cref="JitCheckExactTypeExpression"/> carrying CLR type metadata for <typeparamref name="T"/>.</returns>
    public static JitCheckExactTypeExpression CheckExactType<T>(JitExpression target)
        where T : class, new()
        => CheckExactType(target, (JitTypeToken)ClrObjectLayout.GetExactTypeToken<T>());

    /// <summary>
    /// Asserts that <paramref name="target"/> is non-null and matches the exact runtime concrete type <paramref name="token"/>,
    /// trapping with <see cref="Ir.TrapKind.TypeMismatch"/> on mismatch.
    /// </summary>
    /// <typeparam name="T">The exact reference type represented by <paramref name="token"/>.</typeparam>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="token">A verified <see cref="JitTypeToken{T}"/>.</param>
    /// <returns>A <see cref="JitCheckExactTypeExpression"/> carrying CLR type metadata for <typeparamref name="T"/>.</returns>
    public static JitCheckExactTypeExpression CheckExactType<T>(JitExpression target, JitTypeToken<T> token)
        where T : class
        => CheckExactType(target, (JitTypeToken)token);

    /// <summary>
    /// Asserts that <paramref name="target"/> is non-null and matches the exact runtime concrete type <paramref name="token"/>,
    /// trapping with <see cref="Ir.TrapKind.TypeMismatch"/> on mismatch.
    /// </summary>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="token">A verified <see cref="JitTypeToken"/>.</param>
    /// <returns>A <see cref="JitCheckExactTypeExpression"/> carrying CLR type metadata for <see cref="JitTypeToken.ClrType"/>.</returns>
    public static JitCheckExactTypeExpression CheckExactType(JitExpression target, JitTypeToken token)
    {
        RequireType(target, JitType.Object, nameof(target));
        RequireValidTypeToken(token, nameof(token));
        return new JitCheckExactTypeExpression(target, token);
    }

    /// <summary>
    /// Emits a single guarded-devirtualization fast path for concrete type <typeparamref name="T"/>: evaluates
    /// <paramref name="target"/> once, executes <paramref name="fastPathFactory"/> with a scoped <typeparamref name="T"/>-typed
    /// variable when <paramref name="target"/> is non-null and has exact type <typeparamref name="T"/>, or evaluates
    /// <paramref name="fallback"/> on null or type mismatch.
    /// </summary>
    /// <typeparam name="T">The exact concrete reference type expected on the fast path.</typeparam>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="fastPathFactory">Callback receiving the guarded concrete-typed variable and returning the fast-path expression.</param>
    /// <param name="fallback">Fallback expression evaluated when <paramref name="target"/> is <see langword="null"/> or has a different runtime type.</param>
    /// <returns>A <see cref="JitGuardTypeExpression"/> whose type matches both branches.</returns>
    public static JitGuardTypeExpression GuardType<T>(
        JitExpression target,
        Func<JitParameterExpression, JitExpression> fastPathFactory,
        JitExpression fallback)
        where T : class, new()
        => GuardType(target, (JitTypeToken)ClrObjectLayout.GetExactTypeToken<T>(), fastPathFactory, fallback);

    /// <summary>
    /// Emits a single guarded-devirtualization fast path using a pre-verified <see cref="JitTypeToken{T}"/>.
    /// </summary>
    /// <typeparam name="T">The exact concrete reference type represented by <paramref name="token"/>.</typeparam>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="token">A verified <see cref="JitTypeToken{T}"/> obtained via <see cref="ClrObjectLayout.GetExactTypeToken{T}(T)"/>.</param>
    /// <param name="fastPathFactory">Callback receiving the guarded concrete-typed variable and returning the fast-path expression.</param>
    /// <param name="fallback">Fallback expression evaluated on null or type mismatch.</param>
    /// <returns>A <see cref="JitGuardTypeExpression"/> whose type matches both branches.</returns>
    public static JitGuardTypeExpression GuardType<T>(
        JitExpression target,
        JitTypeToken<T> token,
        Func<JitParameterExpression, JitExpression> fastPathFactory,
        JitExpression fallback)
        where T : class
        => GuardType(target, (JitTypeToken)token, fastPathFactory, fallback);

    /// <summary>
    /// Emits a single guarded-devirtualization fast path using a verified <see cref="JitTypeToken"/>.
    /// </summary>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="token">A verified <see cref="JitTypeToken"/>.</param>
    /// <param name="fastPathFactory">Callback receiving the guarded concrete-typed variable and returning the fast-path expression.</param>
    /// <param name="fallback">Fallback expression evaluated on null or type mismatch.</param>
    /// <returns>A <see cref="JitGuardTypeExpression"/> whose type matches both branches.</returns>
    public static JitGuardTypeExpression GuardType(
        JitExpression target,
        JitTypeToken token,
        Func<JitParameterExpression, JitExpression> fastPathFactory,
        JitExpression fallback)
    {
        RequireType(target, JitType.Object, nameof(target));
        RequireValidTypeToken(token, nameof(token));
        ArgumentNullException.ThrowIfNull(fastPathFactory);
        ArgumentNullException.ThrowIfNull(fallback);
        if (fallback.Type.IsNonEscapingType())
            throw new ArgumentException($"GuardType fallback cannot return a {fallback.Type} value.", nameof(fallback));

        var typedVar = new JitParameterExpression(JitType.Object, $"typed_{token.ClrType.Name}", token.ClrType);
        var fastPath = fastPathFactory(typedVar);
        ArgumentNullException.ThrowIfNull(fastPath);
        if (fastPath.Type != fallback.Type)
            throw new ArgumentException(
                $"GuardType fast path ({fastPath.Type}) and fallback ({fallback.Type}) must have matching types.");

        return new JitGuardTypeExpression(target, token, typedVar, fastPath, fallback);
    }

    /// <summary>
    /// Creates a concrete-type case arm for <see cref="TypeDispatch(JitExpression, JitExpression, JitTypeCase[])"/>
    /// matching exact runtime type <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The exact concrete reference type matched by this case.</typeparam>
    /// <param name="bodyFactory">Callback receiving the guarded <typeparamref name="T"/>-typed variable and returning the case body.</param>
    /// <returns>A <see cref="JitTypeCase"/>.</returns>
    public static JitTypeCase TypeCase<T>(Func<JitParameterExpression, JitExpression> bodyFactory)
        where T : class, new()
        => TypeCase((JitTypeToken)ClrObjectLayout.GetExactTypeToken<T>(), bodyFactory);

    /// <summary>
    /// Creates a concrete-type case arm for <see cref="TypeDispatch(JitExpression, JitExpression, JitTypeCase[])"/>
    /// using a pre-verified <see cref="JitTypeToken{T}"/>.
    /// </summary>
    /// <typeparam name="T">The exact concrete reference type represented by <paramref name="token"/>.</typeparam>
    /// <param name="token">A verified <see cref="JitTypeToken{T}"/>.</param>
    /// <param name="bodyFactory">Callback receiving the guarded <typeparamref name="T"/>-typed variable and returning the case body.</param>
    /// <returns>A <see cref="JitTypeCase"/>.</returns>
    public static JitTypeCase TypeCase<T>(JitTypeToken<T> token, Func<JitParameterExpression, JitExpression> bodyFactory)
        where T : class
        => TypeCase((JitTypeToken)token, bodyFactory);

    /// <summary>
    /// Creates a concrete-type case arm for <see cref="TypeDispatch(JitExpression, JitExpression, JitTypeCase[])"/>
    /// using a verified <see cref="JitTypeToken"/>.
    /// </summary>
    /// <param name="token">A verified <see cref="JitTypeToken"/>.</param>
    /// <param name="bodyFactory">Callback receiving the guarded concrete-typed variable and returning the case body.</param>
    /// <returns>A <see cref="JitTypeCase"/>.</returns>
    public static JitTypeCase TypeCase(JitTypeToken token, Func<JitParameterExpression, JitExpression> bodyFactory)
    {
        RequireValidTypeToken(token, nameof(token));
        ArgumentNullException.ThrowIfNull(bodyFactory);

        var typedVar = new JitParameterExpression(JitType.Object, $"case_{token.ClrType.Name}", token.ClrType);
        var body = bodyFactory(typedVar);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"TypeCase body cannot return a {body.Type} value.");

        return new JitTypeCase(token, typedVar, body);
    }

    /// <summary>
    /// Emits a multi-way exact-type guarded devirtualization dispatch with Tier-0/Tier-1 inline-cache profiling enabled
    /// by default. Under <see cref="TieringOptions"/>, Tier-0 observes runtime types and Tier-1 hoists the hottest
    /// monomorphic or bimorphic concrete case(s) to the front of the native <c>cmp [obj], MethodTable*; jne</c> chain.
    /// </summary>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="fallback">Fallback expression evaluated when <paramref name="target"/> is <see langword="null"/> or matches no case.</param>
    /// <param name="cases">One or more distinct concrete-type cases created via <see cref="TypeCase{T}(Func{JitParameterExpression, JitExpression})"/>.</param>
    /// <returns>A <see cref="JitTypeDispatchExpression"/>.</returns>
    public static JitTypeDispatchExpression TypeDispatch(
        JitExpression target,
        JitExpression fallback,
        params JitTypeCase[] cases)
        => TypeDispatch(target, fallback, (IEnumerable<JitTypeCase>)cases, enableInlineCache: true);

    /// <summary>
    /// Emits a multi-way exact-type guarded devirtualization dispatch with explicit control over inline-cache profiling.
    /// </summary>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="fallback">Fallback expression evaluated when <paramref name="target"/> is <see langword="null"/> or matches no case.</param>
    /// <param name="enableInlineCache"><see langword="true"/> to emit a Tier-0 type-profiling site for Tier-1 inline-cache specialization.</param>
    /// <param name="cases">One or more distinct concrete-type cases.</param>
    /// <returns>A <see cref="JitTypeDispatchExpression"/>.</returns>
    public static JitTypeDispatchExpression TypeDispatch(
        JitExpression target,
        JitExpression fallback,
        bool enableInlineCache,
        params JitTypeCase[] cases)
        => TypeDispatch(target, fallback, (IEnumerable<JitTypeCase>)cases, enableInlineCache);

    /// <summary>
    /// Emits a multi-way exact-type guarded devirtualization dispatch from a sequence of <see cref="JitTypeCase"/> arms.
    /// </summary>
    /// <param name="target">A <see cref="JitType.Object"/> expression.</param>
    /// <param name="fallback">Fallback expression evaluated when <paramref name="target"/> is <see langword="null"/> or matches no case.</param>
    /// <param name="cases">One or more distinct concrete-type cases.</param>
    /// <param name="enableInlineCache"><see langword="true"/> to emit a Tier-0 type-profiling site for Tier-1 inline-cache specialization.</param>
    /// <returns>A <see cref="JitTypeDispatchExpression"/>.</returns>
    public static JitTypeDispatchExpression TypeDispatch(
        JitExpression target,
        JitExpression fallback,
        IEnumerable<JitTypeCase> cases,
        bool enableInlineCache = true)
    {
        RequireType(target, JitType.Object, nameof(target));
        ArgumentNullException.ThrowIfNull(fallback);
        ArgumentNullException.ThrowIfNull(cases);
        if (fallback.Type.IsNonEscapingType())
            throw new ArgumentException($"TypeDispatch fallback cannot return a {fallback.Type} value.", nameof(fallback));

        var builder = System.Collections.Immutable.ImmutableArray.CreateBuilder<JitTypeCase>();
        var seenTokens = new HashSet<long>();
        foreach (var c in cases)
        {
            if (c is null)
                throw new ArgumentException("TypeDispatch cases cannot contain null entries.", nameof(cases));
            if (!c.TypeToken.IsValid)
                throw new ArgumentException("TypeDispatch case contains an invalid JitTypeToken.", nameof(cases));
            if (!seenTokens.Add(c.TypeToken.TokenValue))
                throw new ArgumentException(
                    $"Duplicate concrete type '{c.TypeToken.ClrType.Name}' in TypeDispatch cases.",
                    nameof(cases));
            if (c.Body.Type != fallback.Type)
                throw new ArgumentException(
                    $"TypeCase<{c.TypeToken.ClrType.Name}> body type ({c.Body.Type}) must match fallback type ({fallback.Type}).",
                    nameof(cases));
            builder.Add(c);
        }

        if (builder.Count == 0)
            throw new ArgumentException("TypeDispatch requires at least one JitTypeCase.", nameof(cases));

        return new JitTypeDispatchExpression(target, builder.ToImmutable(), fallback, enableInlineCache);
    }

    private static void RequireValidTypeToken(JitTypeToken token, string paramName)
    {
        if (!token.IsValid)
            throw new ArgumentException("Type token is uninitialized or invalid.", paramName);
    }
}
