using System.Collections.Immutable;
using System.Runtime.CompilerServices;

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
/// Zero-reflection, NativeAOT-safe descriptor capturing the exact runtime memory offset and scalar storage
/// representation of a .NET field for direct native lowering in <see cref="JitExpression"/> trees.
/// </summary>
/// <remarks>
/// <para>
/// Field offsets are probed once via <c>Unsafe.ByteOffset</c> against
/// a sample instance, accurately honoring <c>LayoutKind.Auto</c>, <c>LayoutKind.Sequential</c>,
/// <c>LayoutKind.Explicit</c>, nested structs, and alignment padding on both CoreCLR and NativeAOT.
/// </para>
/// <para>
/// Cache <see cref="JitField"/> instances in <c>static readonly</c> fields and reuse them across compilations.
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

    /// <summary>Gets the storage width of this field in bytes (<c>1</c>, <c>2</c>, <c>4</c>, or <c>8</c>).</summary>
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

    internal static (JitFieldStorageKind StorageKind, JitType JitType, int ByteSize) ClassifyFieldType<TField>()
        where TField : unmanaged
    {
        if (typeof(TField) == typeof(bool)) return (JitFieldStorageKind.Bool, JitType.Bool, 1);
        if (typeof(TField) == typeof(byte)) return (JitFieldStorageKind.UInt8, JitType.Int32, 1);
        if (typeof(TField) == typeof(sbyte)) return (JitFieldStorageKind.Int8, JitType.Int32, 1);
        if (typeof(TField) == typeof(ushort)) return (JitFieldStorageKind.UInt16, JitType.Int32, 2);
        if (typeof(TField) == typeof(char)) return (JitFieldStorageKind.UInt16, JitType.Int32, 2);
        if (typeof(TField) == typeof(short)) return (JitFieldStorageKind.Int16, JitType.Int32, 2);
        if (typeof(TField) == typeof(int) || typeof(TField) == typeof(uint)) return (JitFieldStorageKind.Int32, JitType.Int32, 4);
        if (typeof(TField) == typeof(long) || typeof(TField) == typeof(ulong)) return (JitFieldStorageKind.Int64, JitType.Int64, 8);
        if (typeof(TField) == typeof(float)) return (JitFieldStorageKind.Single, JitType.Single, 4);
        if (typeof(TField) == typeof(double)) return (JitFieldStorageKind.Double, JitType.Double, 8);

        if (typeof(TField).IsEnum)
        {
            return Type.GetTypeCode(typeof(TField)) switch
            {
                TypeCode.Byte => (JitFieldStorageKind.UInt8, JitType.Int32, 1),
                TypeCode.SByte => (JitFieldStorageKind.Int8, JitType.Int32, 1),
                TypeCode.UInt16 => (JitFieldStorageKind.UInt16, JitType.Int32, 2),
                TypeCode.Int16 => (JitFieldStorageKind.Int16, JitType.Int32, 2),
                TypeCode.Int32 or TypeCode.UInt32 => (JitFieldStorageKind.Int32, JitType.Int32, 4),
                TypeCode.Int64 or TypeCode.UInt64 => (JitFieldStorageKind.Int64, JitType.Int64, 8),
                _ => throw new NotSupportedException($"Enum field type '{typeof(TField).Name}' has unsupported underlying type."),
            };
        }

        throw new NotSupportedException(
            $"Field type '{typeof(TField).Name}' is not a supported MicroJit scalar field type " +
            "(supported: bool, byte, sbyte, short, ushort, char, int, uint, long, ulong, float, double, and primitive-backed enums).");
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
