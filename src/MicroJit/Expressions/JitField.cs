using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using MicroJit.Runtime;

namespace MicroJit.Expressions;

/// <summary>
/// Describes the in-memory storage representation of a .NET field accessed by MicroJit compiled code.
/// </summary>
public enum JitFieldStorageKind : byte
{
    /// <summary>1-byte boolean (<see cref="bool"/>); normalized to <c>0</c>/<c>1</c> (<see cref="JitType.Bool"/>).</summary>
    Bool = 0,

    /// <summary>1-byte unsigned integer (<see cref="byte"/>); zero-extended to <see cref="JitType.Int32"/>.</summary>
    UInt8 = 1,

    /// <summary>1-byte signed integer (<see cref="sbyte"/>); sign-extended to <see cref="JitType.Int32"/>.</summary>
    Int8 = 2,

    /// <summary>2-byte unsigned integer or UTF-16 code unit (<see cref="ushort"/> or <see cref="char"/>); zero-extended to <see cref="JitType.Int32"/>.</summary>
    UInt16 = 3,

    /// <summary>2-byte signed integer (<see cref="short"/>); sign-extended to <see cref="JitType.Int32"/>.</summary>
    Int16 = 4,

    /// <summary>4-byte integer (<see cref="int"/> or <see cref="uint"/>); maps to <see cref="JitType.Int32"/>.</summary>
    Int32 = 5,

    /// <summary>8-byte integer (<see cref="long"/> or <see cref="ulong"/>); maps to <see cref="JitType.Int64"/>.</summary>
    Int64 = 6,

    /// <summary>4-byte IEEE-754 single-precision floating-point value (<see cref="float"/>); maps to <see cref="JitType.Single"/>.</summary>
    Single = 7,

    /// <summary>8-byte IEEE-754 double-precision floating-point value (<see cref="double"/>); maps to <see cref="JitType.Double"/>.</summary>
    Double = 8,

    /// <summary>Pointer-sized managed object reference (<c>class</c>, <see cref="string"/>, <c>T[]</c>, or <c>interface</c>); maps to <see cref="JitType.Object"/>.</summary>
    ObjectRef = 9,

    /// <summary>
    /// Embedded unmanaged value type (<c>struct</c>) stored inline inside a managed class or outer unmanaged struct;
    /// maps to <see cref="JitType.Struct"/>. Sub-fields are accessed directly at <c>outerOffset + innerOffset</c>
    /// with zero copying via <see cref="JitField{TOwner, TField}.SubField{TSubField}"/> or chained
    /// <see cref="JitExpression.Field(JitExpression, JitField)"/> expressions.
    /// </summary>
    Struct = 10,
}

/// <summary>
/// Ref-returning delegate selecting a mutable field of an unmanaged value type <typeparamref name="TStruct"/>
/// so MicroJit can compute its exact runtime byte offset with zero reflection (100% NativeAOT-compatible).
/// </summary>
/// <typeparam name="TStruct">The unmanaged owning struct type.</typeparam>
/// <typeparam name="TField">The scalar field type.</typeparam>
/// <param name="instance">Reference to a sample <typeparamref name="TStruct"/> instance.</param>
/// <returns>A managed reference to the target field inside <paramref name="instance"/>.</returns>
public delegate ref TField StructFieldRef<TStruct, TField>(ref TStruct instance)
    where TStruct : unmanaged
    where TField : unmanaged;

/// <summary>
/// Read-only ref-returning delegate selecting a <c>readonly</c> field (or a field on a <c>readonly struct</c>)
/// of an unmanaged value type <typeparamref name="TStruct"/> with zero reflection (100% NativeAOT-compatible).
/// </summary>
/// <typeparam name="TStruct">The unmanaged owning struct type.</typeparam>
/// <typeparam name="TField">The scalar field type.</typeparam>
/// <param name="instance">Read-only reference to a sample <typeparamref name="TStruct"/> instance.</param>
/// <returns>A read-only managed reference to the target field inside <paramref name="instance"/>.</returns>
public delegate ref readonly TField ReadOnlyStructFieldRef<TStruct, TField>(in TStruct instance)
    where TStruct : unmanaged
    where TField : unmanaged;

/// <summary>
/// Ref-returning delegate selecting a mutable instance field (scalar, enum, or nested object reference) of a
/// managed reference type <typeparamref name="TClass"/> with zero reflection (100% NativeAOT-compatible).
/// </summary>
/// <typeparam name="TClass">The owning reference type (<c>class</c>).</typeparam>
/// <typeparam name="TField">The field type (primitive scalar, enum, or reference type).</typeparam>
/// <param name="instance">A sample <typeparamref name="TClass"/> instance.</param>
/// <returns>A managed reference to the target field inside <paramref name="instance"/>.</returns>
public delegate ref TField ClassFieldRef<TClass, TField>(TClass instance)
    where TClass : class;

/// <summary>
/// Read-only ref-returning delegate selecting a <c>readonly</c> instance field (scalar, enum, or nested object reference)
/// of a managed reference type <typeparamref name="TClass"/> with zero reflection (100% NativeAOT-compatible).
/// </summary>
/// <typeparam name="TClass">The owning reference type (<c>class</c>).</typeparam>
/// <typeparam name="TField">The field type (primitive scalar, enum, or reference type).</typeparam>
/// <param name="instance">A sample <typeparamref name="TClass"/> instance.</param>
/// <returns>A read-only managed reference to the target field inside <paramref name="instance"/>.</returns>
public delegate ref readonly TField ReadOnlyClassFieldRef<TClass, TField>(TClass instance)
    where TClass : class;

/// <summary>
/// Zero-reflection, NativeAOT-safe descriptor capturing the exact runtime memory offset and storage
/// representation of a .NET struct or class field for direct native lowering in <see cref="JitExpression"/> trees.
/// </summary>
/// <remarks>
/// <para>
/// Field offsets are probed once via <c>Unsafe.ByteOffset</c> against
/// sample instances, accurately honoring <c>LayoutKind.Auto</c>, <c>LayoutKind.Sequential</c>,
/// <c>LayoutKind.Explicit</c>, inheritance, nested structs, and alignment padding on both CoreCLR and NativeAOT.
/// For class fields, <see cref="ByteOffset"/> is measured from the managed object reference address
/// (<c>MethodTable*</c> / <c>EEType*</c> at offset <c>0</c>).
/// </para>
/// <para>
/// Cache <see cref="JitField"/> instances in <c>static readonly</c> fields and reuse them across compilations.
/// For C# auto-properties on classes, .NET 8+ callers can pair <c>[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "&lt;Prop&gt;k__BackingField")]</c>
/// with <see cref="Class{TClass, TField}(ClassFieldRef{TClass, TField}, string?)"/> with zero reflection.
/// </para>
/// </remarks>
/// <example>
/// <code language="csharp">
/// struct OrderLine { public int Quantity; public double UnitPrice; public bool IsTaxable; }
///
/// static readonly JitField&lt;OrderLine, int&gt; QtyField = JitField.Struct((ref OrderLine x) =&gt; ref x.Quantity, "Quantity");
/// static readonly JitField&lt;OrderLine, double&gt; PriceField = JitField.Struct((ref OrderLine x) =&gt; ref x.UnitPrice, "UnitPrice");
/// static readonly JitField&lt;OrderLine, bool&gt; TaxableField = JitField.Struct((ref OrderLine x) =&gt; ref x.IsTaxable, "IsTaxable");
/// </code>
/// </example>
public abstract class JitField
{
    /// <summary>Gets the CLR <see cref="Type"/> that owns this field.</summary>
    public Type OwnerType { get; }

    /// <summary>Gets the CLR <see cref="Type"/> of this field.</summary>
    public Type FieldType { get; }

    /// <summary>Gets the high-level <see cref="Expressions.JitType"/> produced when reading this field.</summary>
    public JitType JitType { get; }

    /// <summary>Gets the underlying in-memory storage representation of this field.</summary>
    public JitFieldStorageKind StorageKind { get; }

    /// <summary>Gets the verified byte offset of this field within an instance of <see cref="OwnerType"/>.</summary>
    public int ByteOffset { get; }

    /// <summary>Gets the storage width of this field in bytes (<c>1</c>, <c>2</c>, <c>4</c>, or <c>8</c> for scalars/references, or <c>Unsafe.SizeOf&lt;TStruct&gt;()</c> for <see cref="JitFieldStorageKind.Struct"/>).</summary>
    public int ByteSize { get; }

    /// <summary>Gets the total size in bytes of <see cref="OwnerType"/> when <see cref="IsValueTypeOwner"/> is <see langword="true"/>.</summary>
    public int OwnerByteSize { get; }

    /// <summary>Gets a value indicating whether writes to this field are disallowed.</summary>
    public bool IsReadOnly { get; }

    /// <summary>Gets a value indicating whether <see cref="OwnerType"/> is a value type (<c>struct</c>).</summary>
    public bool IsValueTypeOwner { get; }

    /// <summary>Gets the optional human-readable field name for diagnostics.</summary>
    public string? Name { get; }

    internal JitField(
        Type ownerType,
        Type fieldType,
        JitType jitType,
        JitFieldStorageKind storageKind,
        int byteOffset,
        int byteSize,
        int ownerByteSize,
        bool isReadOnly,
        bool isValueTypeOwner,
        string? name)
    {
        OwnerType = ownerType;
        FieldType = fieldType;
        JitType = jitType;
        StorageKind = storageKind;
        ByteOffset = byteOffset;
        ByteSize = byteSize;
        OwnerByteSize = ownerByteSize;
        IsReadOnly = isReadOnly;
        IsValueTypeOwner = isValueTypeOwner;
        Name = name;
    }

    /// <summary>
    /// Creates a readable and writable <see cref="JitField{TOwner, TField}"/> descriptor for a scalar field
    /// (including nested struct fields and primitive-backed enums) of an unmanaged struct <typeparamref name="TStruct"/>.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged owning struct type.</typeparam>
    /// <typeparam name="TField">
    /// The scalar field type (<see cref="bool"/>, <see cref="byte"/>, <see cref="sbyte"/>, <see cref="ushort"/>,
    /// <see cref="short"/>, <see cref="char"/>, <see cref="int"/>, <see cref="uint"/>, <see cref="long"/>,
    /// <see cref="ulong"/>, <see cref="float"/>, <see cref="double"/>, or an <see cref="Enum"/> backed by one of those integer types).
    /// </typeparam>
    /// <param name="accessor">A <c>ref</c>-returning delegate selecting the field on a sample instance (for example, <c>(ref Point p) =&gt; ref p.X</c>).</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified <see cref="JitField{TOwner, TField}"/> descriptor.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="accessor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="accessor"/> does not point inside the sample struct instance.</exception>
    /// <exception cref="NotSupportedException">Thrown when <typeparamref name="TField"/> is not a supported scalar field type.</exception>
    public static JitField<TStruct, TField> Struct<TStruct, TField>(
        StructFieldRef<TStruct, TField> accessor,
        string? name = null)
        where TStruct : unmanaged
        where TField : unmanaged
    {
        ArgumentNullException.ThrowIfNull(accessor);
        var (storageKind, jitType, fieldSize) = ClassifyFieldType<TField>();

        TStruct sample = default;
        ref byte baseRef = ref Unsafe.As<TStruct, byte>(ref sample);
        ref TField fieldRef = ref accessor(ref sample);
        nint offset = Unsafe.ByteOffset(ref baseRef, ref Unsafe.As<TField, byte>(ref fieldRef));

        int structSize = Unsafe.SizeOf<TStruct>();
        if (offset < 0 || offset + fieldSize > structSize)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TStruct).Name}' returned a reference outside the struct instance (offset {offset}, field size {fieldSize}, struct size {structSize}).",
                nameof(accessor));

        return new JitField<TStruct, TField>(
            jitType,
            storageKind,
            checked((int)offset),
            fieldSize,
            structSize,
            isReadOnly: false,
            isValueTypeOwner: true,
            name);
    }

    /// <summary>
    /// Creates a read-only <see cref="JitField{TOwner, TField}"/> descriptor for a <c>readonly</c> field
    /// (or a field of a <c>readonly struct</c>) on an unmanaged struct <typeparamref name="TStruct"/>.
    /// </summary>
    /// <typeparam name="TStruct">The unmanaged owning struct type.</typeparam>
    /// <typeparam name="TField">The scalar field type.</typeparam>
    /// <param name="accessor">A <c>ref readonly</c>-returning delegate selecting the field on a sample instance (for example, <c>(in Point p) =&gt; ref p.X</c>).</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified read-only <see cref="JitField{TOwner, TField}"/> descriptor.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="accessor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="accessor"/> does not point inside the sample struct instance.</exception>
    /// <exception cref="NotSupportedException">Thrown when <typeparamref name="TField"/> is not a supported scalar field type.</exception>
    public static JitField<TStruct, TField> ReadOnlyStruct<TStruct, TField>(
        ReadOnlyStructFieldRef<TStruct, TField> accessor,
        string? name = null)
        where TStruct : unmanaged
        where TField : unmanaged
    {
        ArgumentNullException.ThrowIfNull(accessor);
        var (storageKind, jitType, fieldSize) = ClassifyFieldType<TField>();

        TStruct sample = default;
        ref byte baseRef = ref Unsafe.As<TStruct, byte>(ref sample);
        ref TField fieldRef = ref Unsafe.AsRef(in accessor(in sample));
        nint offset = Unsafe.ByteOffset(ref baseRef, ref Unsafe.As<TField, byte>(ref fieldRef));

        int structSize = Unsafe.SizeOf<TStruct>();
        if (offset < 0 || offset + fieldSize > structSize)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TStruct).Name}' returned a reference outside the struct instance (offset {offset}, field size {fieldSize}, struct size {structSize}).",
                nameof(accessor));

        return new JitField<TStruct, TField>(
            jitType,
            storageKind,
            checked((int)offset),
            fieldSize,
            structSize,
            isReadOnly: true,
            isValueTypeOwner: true,
            name);
    }

    /// <summary>
    /// Creates a readable and writable <see cref="JitField{TOwner, TField}"/> descriptor for an embedded unmanaged struct
    /// field <typeparamref name="TInner"/> stored inline inside an outer unmanaged struct <typeparamref name="TOuter"/>,
    /// enabling zero-copy chained <see cref="JitExpression.Field(JitExpression, JitField)"/> access and
    /// <see cref="JitField{TOwner, TField}.SubField{TSubField}"/> offset composition.
    /// </summary>
    /// <typeparam name="TOuter">The outer unmanaged struct type.</typeparam>
    /// <typeparam name="TInner">The embedded unmanaged struct field type.</typeparam>
    /// <param name="accessor">A <c>ref</c>-returning delegate selecting the embedded struct field (for example, <c>(ref Rect r) =&gt; ref r.Origin</c>).</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified <see cref="JitField{TOwner, TField}"/> descriptor with <see cref="JitFieldStorageKind.Struct"/>.</returns>
    public static JitField<TOuter, TInner> NestedStruct<TOuter, TInner>(
        StructFieldRef<TOuter, TInner> accessor,
        string? name = null)
        where TOuter : unmanaged
        where TInner : unmanaged
    {
        ArgumentNullException.ThrowIfNull(accessor);
        int fieldSize = Unsafe.SizeOf<TInner>();

        TOuter sample = default;
        ref byte baseRef = ref Unsafe.As<TOuter, byte>(ref sample);
        ref TInner fieldRef = ref accessor(ref sample);
        nint offset = Unsafe.ByteOffset(ref baseRef, ref Unsafe.As<TInner, byte>(ref fieldRef));

        int structSize = Unsafe.SizeOf<TOuter>();
        if (offset < 0 || offset + fieldSize > structSize)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TOuter).Name}' returned a reference outside the struct instance (offset {offset}, field size {fieldSize}, struct size {structSize}).",
                nameof(accessor));

        return new JitField<TOuter, TInner>(
            JitType.Struct,
            JitFieldStorageKind.Struct,
            checked((int)offset),
            fieldSize,
            structSize,
            isReadOnly: false,
            isValueTypeOwner: true,
            name);
    }

    /// <summary>
    /// Creates a read-only <see cref="JitField{TOwner, TField}"/> descriptor for a <c>readonly</c> embedded unmanaged struct
    /// field <typeparamref name="TInner"/> inside an outer unmanaged struct <typeparamref name="TOuter"/>.
    /// </summary>
    /// <typeparam name="TOuter">The outer unmanaged struct type.</typeparam>
    /// <typeparam name="TInner">The embedded unmanaged struct field type.</typeparam>
    /// <param name="accessor">A <c>ref readonly</c>-returning delegate selecting the embedded struct field.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified read-only <see cref="JitField{TOwner, TField}"/> descriptor with <see cref="JitFieldStorageKind.Struct"/>.</returns>
    public static JitField<TOuter, TInner> ReadOnlyNestedStruct<TOuter, TInner>(
        ReadOnlyStructFieldRef<TOuter, TInner> accessor,
        string? name = null)
        where TOuter : unmanaged
        where TInner : unmanaged
    {
        ArgumentNullException.ThrowIfNull(accessor);
        int fieldSize = Unsafe.SizeOf<TInner>();

        TOuter sample = default;
        ref byte baseRef = ref Unsafe.As<TOuter, byte>(ref sample);
        ref TInner fieldRef = ref Unsafe.AsRef(in accessor(in sample));
        nint offset = Unsafe.ByteOffset(ref baseRef, ref Unsafe.As<TInner, byte>(ref fieldRef));

        int structSize = Unsafe.SizeOf<TOuter>();
        if (offset < 0 || offset + fieldSize > structSize)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TOuter).Name}' returned a reference outside the struct instance (offset {offset}, field size {fieldSize}, struct size {structSize}).",
                nameof(accessor));

        return new JitField<TOuter, TInner>(
            JitType.Struct,
            JitFieldStorageKind.Struct,
            checked((int)offset),
            fieldSize,
            structSize,
            isReadOnly: true,
            isValueTypeOwner: true,
            name);
    }

    /// <summary>
    /// Creates a <see cref="JitField{TOwner, TField}"/> descriptor for an instance field (primitive, <see cref="bool"/>,
    /// <see cref="Enum"/>, embedded unmanaged struct on .NET 8+, or managed reference type) of a managed class
    /// <typeparamref name="TClass"/> with a public parameterless constructor, using zero reflection.
    /// </summary>
    /// <typeparam name="TClass">The owning managed reference type (<c>class</c> with a parameterless constructor).</typeparam>
    /// <typeparam name="TField">
    /// The field type (<see cref="bool"/>, <see cref="byte"/>, <see cref="sbyte"/>, <see cref="short"/>, <see cref="ushort"/>,
    /// <see cref="char"/>, <see cref="int"/>, <see cref="uint"/>, <see cref="long"/>, <see cref="ulong"/>, <see cref="float"/>,
    /// <see cref="double"/>, a primitive-backed <see cref="Enum"/>, an embedded unmanaged <c>struct</c> on .NET 8+,
    /// or any managed reference type such as a <c>class</c>, <see cref="string"/>, or <c>T[]</c>).
    /// </typeparam>
    /// <param name="accessor">A <c>ref</c>-returning delegate selecting the instance field (for example, <c>(Order o) =&gt; ref o.UnitPrice</c>).</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified <see cref="JitField{TOwner, TField}"/> descriptor with its runtime byte offset from the object reference address.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="accessor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="accessor"/> does not point to an instance field of <typeparamref name="TClass"/> (for example, a <c>static</c> field).</exception>
    /// <exception cref="NotSupportedException">Thrown when <typeparamref name="TField"/> is not a supported primitive, enum, embedded unmanaged struct, or reference field type.</exception>
    public static JitField<TClass, TField> Class<TClass, TField>(
        ClassFieldRef<TClass, TField> accessor,
        string? name = null)
        where TClass : class, new()
    {
        ArgumentNullException.ThrowIfNull(accessor);
        var (storageKind, jitType, fieldSize) = ClassifyClassFieldType<TField>();

        var sample1 = new TClass();
        var sample2 = new TClass();
        nint offset1 = ClrObjectLayout.MeasureInstanceFieldOffset(sample1, ref accessor(sample1));
        nint offset2 = ClrObjectLayout.MeasureInstanceFieldOffset(sample2, ref accessor(sample2));

        if (offset1 != offset2)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TClass).Name}' produced inconsistent offsets across two instances ({offset1} vs {offset2}); " +
                "ensure it returns a ref to an instance field of the supplied parameter rather than a static or external field.",
                nameof(accessor));

        return CreateValidatedClassField<TClass, TField>(storageKind, jitType, fieldSize, offset1, isReadOnly: false, name, nameof(accessor));
    }

    /// <summary>
    /// Creates a <see cref="JitField{TOwner, TField}"/> descriptor for an instance field of a managed class
    /// <typeparamref name="TClass"/> that does not expose a parameterless constructor, using the caller-supplied
    /// <paramref name="sample"/> instance (zero reflection, 100% NativeAOT-compatible).
    /// </summary>
    /// <typeparam name="TClass">The owning managed reference type (<c>class</c>).</typeparam>
    /// <typeparam name="TField">The field type (primitive scalar, enum, embedded unmanaged struct on .NET 8+, or managed reference type).</typeparam>
    /// <param name="sample">A non-null sample instance of <typeparamref name="TClass"/>.</param>
    /// <param name="accessor">A <c>ref</c>-returning delegate selecting the instance field on <paramref name="sample"/>.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified <see cref="JitField{TOwner, TField}"/> descriptor.</returns>
    public static JitField<TClass, TField> Class<TClass, TField>(
        TClass sample,
        ClassFieldRef<TClass, TField> accessor,
        string? name = null)
        where TClass : class
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(accessor);
        ValidateClassOwnerType(typeof(TClass), nameof(sample));
        var (storageKind, jitType, fieldSize) = ClassifyClassFieldType<TField>();

        nint offset = ClrObjectLayout.MeasureInstanceFieldOffset(sample, ref accessor(sample));
        return CreateValidatedClassField<TClass, TField>(storageKind, jitType, fieldSize, offset, isReadOnly: false, name, nameof(accessor));
    }

    /// <summary>
    /// Creates a read-only <see cref="JitField{TOwner, TField}"/> descriptor for a <c>readonly</c> instance field
    /// of a managed class <typeparamref name="TClass"/> with a public parameterless constructor (zero reflection).
    /// </summary>
    /// <typeparam name="TClass">The owning managed reference type (<c>class</c> with a parameterless constructor).</typeparam>
    /// <typeparam name="TField">The field type (primitive scalar, enum, embedded unmanaged struct on .NET 8+, or managed reference type).</typeparam>
    /// <param name="accessor">A <c>ref readonly</c>-returning delegate selecting the instance field.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified read-only <see cref="JitField{TOwner, TField}"/> descriptor.</returns>
    public static JitField<TClass, TField> ReadOnlyClass<TClass, TField>(
        ReadOnlyClassFieldRef<TClass, TField> accessor,
        string? name = null)
        where TClass : class, new()
    {
        ArgumentNullException.ThrowIfNull(accessor);
        var (storageKind, jitType, fieldSize) = ClassifyClassFieldType<TField>();

        var sample1 = new TClass();
        var sample2 = new TClass();
        nint offset1 = ClrObjectLayout.MeasureInstanceFieldOffset(sample1, ref Unsafe.AsRef(in accessor(sample1)));
        nint offset2 = ClrObjectLayout.MeasureInstanceFieldOffset(sample2, ref Unsafe.AsRef(in accessor(sample2)));

        if (offset1 != offset2)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TClass).Name}' produced inconsistent offsets across two instances ({offset1} vs {offset2}); " +
                "ensure it returns a ref to an instance field of the supplied parameter rather than a static or external field.",
                nameof(accessor));

        return CreateValidatedClassField<TClass, TField>(storageKind, jitType, fieldSize, offset1, isReadOnly: true, name, nameof(accessor));
    }

    /// <summary>
    /// Creates a read-only <see cref="JitField{TOwner, TField}"/> descriptor for a <c>readonly</c> instance field
    /// of a managed class <typeparamref name="TClass"/> using the caller-supplied <paramref name="sample"/> instance
    /// (zero reflection, 100% NativeAOT-compatible).
    /// </summary>
    /// <typeparam name="TClass">The owning managed reference type (<c>class</c>).</typeparam>
    /// <typeparam name="TField">The field type (primitive scalar, enum, embedded unmanaged struct on .NET 8+, or managed reference type).</typeparam>
    /// <param name="sample">A non-null sample instance of <typeparamref name="TClass"/>.</param>
    /// <param name="accessor">A <c>ref readonly</c>-returning delegate selecting the instance field on <paramref name="sample"/>.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified read-only <see cref="JitField{TOwner, TField}"/> descriptor.</returns>
    public static JitField<TClass, TField> ReadOnlyClass<TClass, TField>(
        TClass sample,
        ReadOnlyClassFieldRef<TClass, TField> accessor,
        string? name = null)
        where TClass : class
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(accessor);
        ValidateClassOwnerType(typeof(TClass), nameof(sample));
        var (storageKind, jitType, fieldSize) = ClassifyClassFieldType<TField>();

        nint offset = ClrObjectLayout.MeasureInstanceFieldOffset(sample, ref Unsafe.AsRef(in accessor(sample)));
        return CreateValidatedClassField<TClass, TField>(storageKind, jitType, fieldSize, offset, isReadOnly: true, name, nameof(accessor));
    }

    /// <summary>
    /// Creates a mutable <see cref="JitField{TOwner, TField}"/> descriptor for an embedded unmanaged struct field
    /// <typeparamref name="TStruct"/> stored inline inside a managed class <typeparamref name="TClass"/>
    /// (zero reflection, works across all target frameworks including <c>netstandard2.0</c> and NativeAOT).
    /// </summary>
    /// <remarks>
    /// Sub-fields can be read and mutated directly at <c>classFieldOffset + structSubfieldOffset</c> with zero copying
    /// via <see cref="JitField{TOwner, TField}.SubField{TSubField}"/> or chained
    /// <see cref="JitExpression.Field(JitExpression, JitField)"/> expressions, or copied to/from a physically-promoted
    /// <see cref="JitExpression.StructVariable{TStruct}(string?)"/>.
    /// </remarks>
    /// <typeparam name="TClass">The owning managed class type (with a parameterless constructor).</typeparam>
    /// <typeparam name="TStruct">The embedded unmanaged struct field type.</typeparam>
    /// <param name="accessor">A <c>ref</c>-returning delegate selecting the embedded struct field on a sample instance.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified <see cref="JitField{TOwner, TField}"/> descriptor with <see cref="JitFieldStorageKind.Struct"/>.</returns>
    public static JitField<TClass, TStruct> ClassStruct<TClass, TStruct>(
        ClassFieldRef<TClass, TStruct> accessor,
        string? name = null)
        where TClass : class, new()
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(accessor);
        int fieldSize = Unsafe.SizeOf<TStruct>();

        var sample1 = new TClass();
        var sample2 = new TClass();
        nint offset1 = ClrObjectLayout.MeasureInstanceFieldOffset(sample1, ref accessor(sample1));
        nint offset2 = ClrObjectLayout.MeasureInstanceFieldOffset(sample2, ref accessor(sample2));

        if (offset1 != offset2)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TClass).Name}' produced inconsistent offsets across two instances ({offset1} vs {offset2}); " +
                "ensure it returns a ref to an instance field of the supplied parameter rather than a static or external field.",
                nameof(accessor));

        return CreateValidatedClassField<TClass, TStruct>(JitFieldStorageKind.Struct, JitType.Struct, fieldSize, offset1, isReadOnly: false, name, nameof(accessor));
    }

    /// <summary>
    /// Creates a mutable <see cref="JitField{TOwner, TField}"/> descriptor for an embedded unmanaged struct field
    /// <typeparamref name="TStruct"/> inside a managed class <typeparamref name="TClass"/> using the caller-supplied
    /// <paramref name="sample"/> instance (zero reflection, 100% NativeAOT-compatible).
    /// </summary>
    /// <typeparam name="TClass">The owning managed class type.</typeparam>
    /// <typeparam name="TStruct">The embedded unmanaged struct field type.</typeparam>
    /// <param name="sample">A non-null sample instance of <typeparamref name="TClass"/>.</param>
    /// <param name="accessor">A <c>ref</c>-returning delegate selecting the embedded struct field on <paramref name="sample"/>.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified <see cref="JitField{TOwner, TField}"/> descriptor with <see cref="JitFieldStorageKind.Struct"/>.</returns>
    public static JitField<TClass, TStruct> ClassStruct<TClass, TStruct>(
        TClass sample,
        ClassFieldRef<TClass, TStruct> accessor,
        string? name = null)
        where TClass : class
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(accessor);
        ValidateClassOwnerType(typeof(TClass), nameof(sample));
        int fieldSize = Unsafe.SizeOf<TStruct>();

        nint offset = ClrObjectLayout.MeasureInstanceFieldOffset(sample, ref accessor(sample));
        return CreateValidatedClassField<TClass, TStruct>(JitFieldStorageKind.Struct, JitType.Struct, fieldSize, offset, isReadOnly: false, name, nameof(accessor));
    }

    /// <summary>
    /// Creates a read-only <see cref="JitField{TOwner, TField}"/> descriptor for a <c>readonly</c> embedded unmanaged struct
    /// field <typeparamref name="TStruct"/> inside a managed class <typeparamref name="TClass"/> (zero reflection).
    /// </summary>
    /// <typeparam name="TClass">The owning managed class type (with a parameterless constructor).</typeparam>
    /// <typeparam name="TStruct">The embedded unmanaged struct field type.</typeparam>
    /// <param name="accessor">A <c>ref readonly</c>-returning delegate selecting the embedded struct field.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified read-only <see cref="JitField{TOwner, TField}"/> descriptor with <see cref="JitFieldStorageKind.Struct"/>.</returns>
    public static JitField<TClass, TStruct> ReadOnlyClassStruct<TClass, TStruct>(
        ReadOnlyClassFieldRef<TClass, TStruct> accessor,
        string? name = null)
        where TClass : class, new()
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(accessor);
        int fieldSize = Unsafe.SizeOf<TStruct>();

        var sample1 = new TClass();
        var sample2 = new TClass();
        nint offset1 = ClrObjectLayout.MeasureInstanceFieldOffset(sample1, ref Unsafe.AsRef(in accessor(sample1)));
        nint offset2 = ClrObjectLayout.MeasureInstanceFieldOffset(sample2, ref Unsafe.AsRef(in accessor(sample2)));

        if (offset1 != offset2)
            throw new ArgumentException(
                $"Field accessor for '{typeof(TClass).Name}' produced inconsistent offsets across two instances ({offset1} vs {offset2}); " +
                "ensure it returns a ref to an instance field of the supplied parameter rather than a static or external field.",
                nameof(accessor));

        return CreateValidatedClassField<TClass, TStruct>(JitFieldStorageKind.Struct, JitType.Struct, fieldSize, offset1, isReadOnly: true, name, nameof(accessor));
    }

    /// <summary>
    /// Creates a read-only <see cref="JitField{TOwner, TField}"/> descriptor for a <c>readonly</c> embedded unmanaged struct
    /// field <typeparamref name="TStruct"/> inside a managed class <typeparamref name="TClass"/> using the caller-supplied
    /// <paramref name="sample"/> instance (zero reflection, 100% NativeAOT-compatible).
    /// </summary>
    /// <typeparam name="TClass">The owning managed class type.</typeparam>
    /// <typeparam name="TStruct">The embedded unmanaged struct field type.</typeparam>
    /// <param name="sample">A non-null sample instance of <typeparamref name="TClass"/>.</param>
    /// <param name="accessor">A <c>ref readonly</c>-returning delegate selecting the embedded struct field on <paramref name="sample"/>.</param>
    /// <param name="name">Optional human-readable field name for diagnostics.</param>
    /// <returns>A verified read-only <see cref="JitField{TOwner, TField}"/> descriptor with <see cref="JitFieldStorageKind.Struct"/>.</returns>
    public static JitField<TClass, TStruct> ReadOnlyClassStruct<TClass, TStruct>(
        TClass sample,
        ReadOnlyClassFieldRef<TClass, TStruct> accessor,
        string? name = null)
        where TClass : class
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(accessor);
        ValidateClassOwnerType(typeof(TClass), nameof(sample));
        int fieldSize = Unsafe.SizeOf<TStruct>();

        nint offset = ClrObjectLayout.MeasureInstanceFieldOffset(sample, ref Unsafe.AsRef(in accessor(sample)));
        return CreateValidatedClassField<TClass, TStruct>(JitFieldStorageKind.Struct, JitType.Struct, fieldSize, offset, isReadOnly: true, name, nameof(accessor));
    }

    private static void ValidateClassOwnerType(Type ownerType, string paramName)
    {
        if (ownerType.IsInterface || ownerType.IsArray || ownerType == typeof(string))
            throw new ArgumentException(
                $"JitField.Class requires a concrete class owner type (got '{ownerType.Name}'). For strings and arrays, use StringLength/StringChar/UsingStringSlice or ArrayLength/ArrayGet/ForEachArray.",
                paramName);
    }

    private static JitField<TClass, TField> CreateValidatedClassField<TClass, TField>(
        JitFieldStorageKind storageKind,
        JitType jitType,
        int fieldSize,
        nint offset,
        bool isReadOnly,
        string? name,
        string accessorParamName)
        where TClass : class
    {
        if (offset < ClrObjectLayout.ObjectDataOffset || offset > ClrObjectLayout.MaxObjectFieldOffset
            || (long)offset + fieldSize > ClrObjectLayout.MaxObjectFieldOffset)
        {
            throw new ArgumentException(
                $"Field accessor for '{typeof(TClass).Name}' returned an invalid object field offset ({offset}, size {fieldSize}; expected within [{ClrObjectLayout.ObjectDataOffset}..{ClrObjectLayout.MaxObjectFieldOffset}]).",
                accessorParamName);
        }

        if (storageKind == JitFieldStorageKind.ObjectRef && (offset % ClrObjectLayout.ReferenceSize) != 0)
            throw new ArgumentException(
                $"Object reference field offset {offset} on '{typeof(TClass).Name}' is not pointer-aligned ({ClrObjectLayout.ReferenceSize} bytes).",
                accessorParamName);

        return new JitField<TClass, TField>(
            jitType,
            storageKind,
            checked((int)offset),
            fieldSize,
            ownerByteSize: 0,
            isReadOnly: isReadOnly,
            isValueTypeOwner: false,
            name);
    }

    internal static (JitFieldStorageKind StorageKind, JitType JitType, int ByteSize) ClassifyFieldType<TField>()
        where TField : unmanaged
        => ClassifyScalarFieldType(typeof(TField));

    internal static (JitFieldStorageKind StorageKind, JitType JitType, int ByteSize) ClassifyClassFieldType<TField>()
    {
        if (!typeof(TField).IsValueType)
            return (JitFieldStorageKind.ObjectRef, JitType.Object, ClrObjectLayout.ReferenceSize);

        if (TryClassifyScalarFieldType(typeof(TField), out var storageKind, out var jitType, out int byteSize))
            return (storageKind, jitType, byteSize);

#if NET8_0_OR_GREATER
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<TField>())
            return (JitFieldStorageKind.Struct, JitType.Struct, Unsafe.SizeOf<TField>());

        throw new NotSupportedException(
            $"Embedded struct field type '{typeof(TField).Name}' contains managed references and is not supported as an unmanaged struct field. " +
            "Probe individual scalar or ObjectRef sub-fields directly with JitField.Class (for example, c => ref c.StructField.RefMember).");
#else
        return ClassifyScalarFieldType(typeof(TField));
#endif
    }

    internal static bool TryClassifyScalarFieldType(
        Type fieldType,
        out JitFieldStorageKind storageKind,
        out JitType jitType,
        out int byteSize)
    {
        if (fieldType == typeof(bool)) { storageKind = JitFieldStorageKind.Bool; jitType = JitType.Bool; byteSize = 1; return true; }
        if (fieldType == typeof(byte)) { storageKind = JitFieldStorageKind.UInt8; jitType = JitType.Int32; byteSize = 1; return true; }
        if (fieldType == typeof(sbyte)) { storageKind = JitFieldStorageKind.Int8; jitType = JitType.Int32; byteSize = 1; return true; }
        if (fieldType == typeof(ushort)) { storageKind = JitFieldStorageKind.UInt16; jitType = JitType.Int32; byteSize = 2; return true; }
        if (fieldType == typeof(char)) { storageKind = JitFieldStorageKind.UInt16; jitType = JitType.Int32; byteSize = 2; return true; }
        if (fieldType == typeof(short)) { storageKind = JitFieldStorageKind.Int16; jitType = JitType.Int32; byteSize = 2; return true; }
        if (fieldType == typeof(int) || fieldType == typeof(uint)) { storageKind = JitFieldStorageKind.Int32; jitType = JitType.Int32; byteSize = 4; return true; }
        if (fieldType == typeof(long) || fieldType == typeof(ulong)) { storageKind = JitFieldStorageKind.Int64; jitType = JitType.Int64; byteSize = 8; return true; }
        if (fieldType == typeof(float)) { storageKind = JitFieldStorageKind.Single; jitType = JitType.Single; byteSize = 4; return true; }
        if (fieldType == typeof(double)) { storageKind = JitFieldStorageKind.Double; jitType = JitType.Double; byteSize = 8; return true; }

        if (fieldType.IsEnum)
        {
            switch (Type.GetTypeCode(fieldType))
            {
                case TypeCode.Byte: storageKind = JitFieldStorageKind.UInt8; jitType = JitType.Int32; byteSize = 1; return true;
                case TypeCode.SByte: storageKind = JitFieldStorageKind.Int8; jitType = JitType.Int32; byteSize = 1; return true;
                case TypeCode.UInt16: storageKind = JitFieldStorageKind.UInt16; jitType = JitType.Int32; byteSize = 2; return true;
                case TypeCode.Int16: storageKind = JitFieldStorageKind.Int16; jitType = JitType.Int32; byteSize = 2; return true;
                case TypeCode.Int32:
                case TypeCode.UInt32: storageKind = JitFieldStorageKind.Int32; jitType = JitType.Int32; byteSize = 4; return true;
                case TypeCode.Int64:
                case TypeCode.UInt64: storageKind = JitFieldStorageKind.Int64; jitType = JitType.Int64; byteSize = 8; return true;
            }
        }

        storageKind = default;
        jitType = default;
        byteSize = 0;
        return false;
    }

    internal static (JitFieldStorageKind StorageKind, JitType JitType, int ByteSize) ClassifyScalarFieldType(Type fieldType)
    {
        if (TryClassifyScalarFieldType(fieldType, out var storageKind, out var jitType, out int byteSize))
            return (storageKind, jitType, byteSize);

        if (fieldType.IsEnum)
            throw new NotSupportedException($"Enum field type '{fieldType.Name}' has unsupported underlying type.");

        throw new NotSupportedException(
            $"Field type '{fieldType.Name}' is not a supported MicroJit scalar field type " +
            "(supported: bool, byte, sbyte, short, ushort, char, int, uint, long, ulong, float, double, primitive-backed enums, and reference types on classes; " +
            "for embedded unmanaged struct fields, use JitField.ClassStruct / JitField.NestedStruct and SubField or chained JitExpression.Field).");
    }

    /// <inheritdoc />
    public override string ToString()
        => $"{OwnerType.Name}.{(Name is { Length: > 0 } ? Name : $"+{ByteOffset}")}:{StorageKind}";
}

/// <summary>
/// Strongly-typed <see cref="JitField"/> descriptor identifying a field of type <typeparamref name="TField"/>
/// belonging to <typeparamref name="TOwner"/>.
/// </summary>
/// <typeparam name="TOwner">The CLR type that owns this field.</typeparam>
/// <typeparam name="TField">The CLR type of the field.</typeparam>
public sealed class JitField<TOwner, TField> : JitField
{
    internal JitField(
        JitType jitType,
        JitFieldStorageKind storageKind,
        int byteOffset,
        int byteSize,
        int ownerByteSize,
        bool isReadOnly,
        bool isValueTypeOwner,
        string? name)
        : base(typeof(TOwner), typeof(TField), jitType, storageKind, byteOffset, byteSize, ownerByteSize, isReadOnly, isValueTypeOwner, name)
    {
    }

    /// <summary>
    /// Composes this embedded unmanaged struct field (<see cref="JitFieldStorageKind.Struct"/>) with a sub-field
    /// descriptor <paramref name="subField"/> belonging to <typeparamref name="TField"/>, producing a direct zero-copy
    /// field descriptor on <typeparamref name="TOwner"/> at <c>this.ByteOffset + subField.ByteOffset</c>.
    /// </summary>
    /// <remarks>
    /// Read-only status is conservatively preserved: if either this field or <paramref name="subField"/> is read-only,
    /// the composed descriptor is read-only. Supports arbitrary nesting depth (for example,
    /// <c>FWidgetBounds.SubField(FBoundsOrigin).SubField(FPointX)</c>).
    /// </remarks>
    /// <typeparam name="TSubField">The CLR type of the sub-field.</typeparam>
    /// <param name="subField">A verified field descriptor whose owner is <typeparamref name="TField"/>.</param>
    /// <returns>A verified direct <see cref="JitField{TOwner, TField}"/> targeting the sub-field inside <typeparamref name="TOwner"/>.</returns>
    public JitField<TOwner, TSubField> SubField<TSubField>(JitField<TField, TSubField> subField)
    {
        ArgumentNullException.ThrowIfNull(subField);
        if (StorageKind != JitFieldStorageKind.Struct)
            throw new ArgumentException(
                $"SubField composition requires a parent embedded struct field (StorageKind.Struct), but '{this}' has StorageKind.{StorageKind}.",
                nameof(subField));
        if (!subField.IsValueTypeOwner || subField.OwnerType != typeof(TField))
            throw new ArgumentException(
                $"Sub-field '{subField}' must belong to unmanaged struct '{typeof(TField).Name}'.",
                nameof(subField));
        if (subField.ByteOffset < 0 || subField.ByteOffset + subField.ByteSize > ByteSize)
            throw new ArgumentException(
                $"Sub-field '{subField}' (offset {subField.ByteOffset}, size {subField.ByteSize}) exceeds parent struct '{typeof(TField).Name}' size ({ByteSize}).",
                nameof(subField));

        int combinedOffset = checked(ByteOffset + subField.ByteOffset);
        if (!IsValueTypeOwner && (long)combinedOffset + subField.ByteSize > ClrObjectLayout.MaxObjectFieldOffset)
            throw new ArgumentException(
                $"Composed field offset {combinedOffset} exceeds maximum class field offset ({ClrObjectLayout.MaxObjectFieldOffset}).",
                nameof(subField));

        string? combinedName = (Name, subField.Name) switch
        {
            ({ Length: > 0 } a, { Length: > 0 } b) => $"{a}.{b}",
            ({ Length: > 0 } a, _) => $"{a}.+{subField.ByteOffset}",
            (_, { Length: > 0 } b) => $"+{ByteOffset}.{b}",
            _ => null,
        };

        return new JitField<TOwner, TSubField>(
            subField.JitType,
            subField.StorageKind,
            combinedOffset,
            subField.ByteSize,
            OwnerByteSize,
            isReadOnly: IsReadOnly || subField.IsReadOnly,
            isValueTypeOwner: IsValueTypeOwner,
            combinedName);
    }
}

/// <summary>
/// Immutable schema grouping a set of non-overlapping <see cref="JitField"/> descriptors for an unmanaged struct
/// <typeparamref name="TStruct"/>, enabling whole-struct stores to writable struct windows without reflection.
/// </summary>
/// <typeparam name="TStruct">The unmanaged struct type described by this layout.</typeparam>
public sealed class JitStructLayout<TStruct>
    where TStruct : unmanaged
{
    /// <summary>Gets the ordered fields included in this struct layout.</summary>
    public ImmutableArray<JitField> Fields { get; }

    /// <summary>Gets the total size of <typeparamref name="TStruct"/> in bytes.</summary>
    public int ByteSize => Unsafe.SizeOf<TStruct>();

    /// <summary>
    /// Initializes a new <see cref="JitStructLayout{TStruct}"/> from the specified <paramref name="fields"/>.
    /// </summary>
    /// <param name="fields">Non-empty, non-overlapping field descriptors belonging to <typeparamref name="TStruct"/>.</param>
    public JitStructLayout(params JitField[] fields)
        : this((IEnumerable<JitField>)fields)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="JitStructLayout{TStruct}"/> from the specified <paramref name="fields"/>.
    /// </summary>
    /// <param name="fields">Non-empty, non-overlapping field descriptors belonging to <typeparamref name="TStruct"/>.</param>
    public JitStructLayout(IEnumerable<JitField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var arr = fields.ToImmutableArray();
        if (arr.Length == 0)
            throw new ArgumentException("Struct layout must contain at least one field.", nameof(fields));

        for (int i = 0; i < arr.Length; i++)
        {
            var f = arr[i];
            ArgumentNullException.ThrowIfNull(f, nameof(fields));
            if (f.OwnerType != typeof(TStruct) || !f.IsValueTypeOwner)
                throw new ArgumentException($"Field '{f}' does not belong to struct '{typeof(TStruct).Name}'.", nameof(fields));
            if (f.StorageKind == JitFieldStorageKind.Struct)
                throw new ArgumentException(
                    $"Field '{f}' is an embedded struct; JitStructLayout requires scalar leaf fields (compose nested struct sub-fields via SubField).",
                    nameof(fields));

            for (int j = 0; j < i; j++)
            {
                var prev = arr[j];
                if (f.ByteOffset < prev.ByteOffset + prev.ByteSize && prev.ByteOffset < f.ByteOffset + f.ByteSize)
                    throw new ArgumentException($"Fields '{prev}' and '{f}' overlap in struct '{typeof(TStruct).Name}'.", nameof(fields));
            }
        }

        Fields = arr;
    }
}
