using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MicroJit.Runtime;

/// <summary>
/// Zero-reflection, NativeAOT-safe exact runtime type identity token wrapping a runtime-verified
/// CLR <c>MethodTable*</c> / <c>EEType*</c> pointer (or a safe synthetic fallback token on non-native runtimes).
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="Type.IsAssignableFrom(Type?)"/> or C# <c>is</c>, a <see cref="JitTypeToken"/> matches the
/// <em>exact</em> concrete runtime type of a heap object (<c>obj.GetType() == ClrType</c>). Comparing an object's
/// header word at offset <c>0</c> against <see cref="RawToken"/> compiles to a single native comparison instruction
/// with zero reflection, zero virtual dispatch, and zero allocations.
/// </para>
/// <para>
/// Obtain tokens via <see cref="For{T}()"/>, <see cref="For{T}(T)"/>, <see cref="ForArray{T}"/>, <see cref="String"/>,
/// <see cref="FromInstance(object)"/>, or <see cref="ClrObjectLayout.GetExactTypeToken{T}()"/>.
/// </para>
/// </remarks>
public readonly struct JitTypeToken : IEquatable<JitTypeToken>
{
    /// <summary>Gets the exact concrete CLR <see cref="Type"/> represented by this token.</summary>
    public Type ClrType { get; }

    /// <summary>
    /// Gets the verified runtime type-identity token (<c>MethodTable*</c> / <c>EEType*</c> pointer on CoreCLR and NativeAOT,
    /// or a process-unique synthetic token when direct header probing is unavailable).
    /// </summary>
    public nint RawToken { get; }

    /// <summary>Gets <see cref="RawToken"/> widened to a 64-bit integer for IR immediate payloads.</summary>
    public long TokenValue => (long)RawToken;

    /// <summary>Gets a value indicating whether this token holds a valid non-zero type identity.</summary>
    public bool IsValid => ClrType is not null && RawToken != 0 && (long)RawToken != NativeTypeProfileSlot.MegamorphicSentinel;

    internal JitTypeToken(Type clrType, nint rawToken)
    {
        ClrType = clrType;
        RawToken = rawToken;
    }

    /// <summary>Gets the cached exact runtime type token for <see cref="string"/>.</summary>
    public static JitTypeToken<string> String => ClrObjectLayout.StringTypeToken;

    /// <summary>
    /// Gets the cached exact runtime type token for concrete reference type <typeparamref name="T"/>
    /// (zero reflection, zero allocation after first call).
    /// </summary>
    /// <typeparam name="T">A concrete class with a public parameterless constructor.</typeparam>
    /// <returns>The verified <see cref="JitTypeToken{T}"/> for exact instances of <typeparamref name="T"/>.</returns>
    public static JitTypeToken<T> For<T>() where T : class, new()
        => ClrObjectLayout.GetExactTypeToken<T>();

    /// <summary>
    /// Gets the verified exact runtime type token for concrete reference type <typeparamref name="T"/>
    /// using the caller-supplied <paramref name="sample"/> instance (for classes without a parameterless constructor).
    /// </summary>
    /// <typeparam name="T">A concrete reference type matching <paramref name="sample"/>'s exact runtime type.</typeparam>
    /// <param name="sample">A non-null instance whose exact runtime type is <typeparamref name="T"/>.</param>
    /// <returns>The verified <see cref="JitTypeToken{T}"/>.</returns>
    public static JitTypeToken<T> For<T>(T sample) where T : class
        => ClrObjectLayout.GetExactTypeToken(sample);

    /// <summary>
    /// Gets the cached exact runtime type token for single-dimensional array type <typeparamref name="T"/>[]
    /// (zero allocation, using <see cref="Array.Empty{T}"/>).
    /// </summary>
    /// <typeparam name="T">The array element type.</typeparam>
    /// <returns>The verified <see cref="JitTypeToken{T}"/> for <typeparamref name="T"/>[].</returns>
    public static JitTypeToken<T[]> ForArray<T>()
        => ClrObjectLayout.GetArrayTypeToken<T>();

    /// <summary>
    /// Captures the exact runtime type token of an arbitrary non-null heap object instance.
    /// </summary>
    /// <param name="sample">A non-null managed object instance.</param>
    /// <returns>An untyped <see cref="JitTypeToken"/> matching <paramref name="sample"/>'s exact runtime type.</returns>
    public static JitTypeToken FromInstance(object sample)
        => ClrObjectLayout.GetExactTypeTokenFromInstance(sample);

    /// <inheritdoc />
    public bool Equals(JitTypeToken other) => RawToken == other.RawToken && ClrType == other.ClrType;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is JitTypeToken other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => RawToken.GetHashCode();

    /// <summary>Compares two <see cref="JitTypeToken"/> values for equality.</summary>
    public static bool operator ==(JitTypeToken left, JitTypeToken right) => left.Equals(right);

    /// <summary>Compares two <see cref="JitTypeToken"/> values for inequality.</summary>
    public static bool operator !=(JitTypeToken left, JitTypeToken right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString()
        => IsValid ? $"TypeToken({ClrType.Name}=0x{(ulong)(long)RawToken:X})" : "TypeToken(Invalid)";
}

/// <summary>
/// Strongly-typed exact runtime type identity token for concrete reference type <typeparamref name="T"/>.
/// Implicitly converts to <see cref="JitTypeToken"/>.
/// </summary>
/// <typeparam name="T">The exact concrete CLR reference type represented by this token.</typeparam>
public readonly struct JitTypeToken<T> : IEquatable<JitTypeToken<T>>
    where T : class
{
    /// <summary>Gets the exact CLR <see cref="Type"/> (<c>typeof(T)</c>).</summary>
    public Type ClrType => typeof(T);

    /// <summary>Gets the verified runtime type-identity token (<c>MethodTable*</c> / <c>EEType*</c> pointer).</summary>
    public nint RawToken { get; }

    /// <summary>Gets <see cref="RawToken"/> widened to a 64-bit integer for IR immediate payloads.</summary>
    public long TokenValue => (long)RawToken;

    /// <summary>Gets a value indicating whether this token holds a valid non-zero type identity.</summary>
    public bool IsValid => RawToken != 0 && (long)RawToken != NativeTypeProfileSlot.MegamorphicSentinel;

    internal JitTypeToken(nint rawToken)
    {
        RawToken = rawToken;
    }

    /// <summary>
    /// Creates a verified <see cref="JitTypeToken{T}"/> from a non-null <paramref name="sample"/> whose exact runtime
    /// type is <typeparamref name="T"/>.
    /// </summary>
    public static JitTypeToken<T> FromSample(T sample) => ClrObjectLayout.GetExactTypeToken(sample);

    /// <summary>Converts this strongly-typed token to an untyped <see cref="JitTypeToken"/>.</summary>
    public JitTypeToken AsUntyped() => new(typeof(T), RawToken);

    /// <summary>Implicitly converts a <see cref="JitTypeToken{T}"/> to an untyped <see cref="JitTypeToken"/>.</summary>
    public static implicit operator JitTypeToken(JitTypeToken<T> token) => new(typeof(T), token.RawToken);

    /// <inheritdoc />
    public bool Equals(JitTypeToken<T> other) => RawToken == other.RawToken;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is JitTypeToken<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => RawToken.GetHashCode();

    /// <summary>Compares two <see cref="JitTypeToken{T}"/> values for equality.</summary>
    public static bool operator ==(JitTypeToken<T> left, JitTypeToken<T> right) => left.Equals(right);

    /// <summary>Compares two <see cref="JitTypeToken{T}"/> values for inequality.</summary>
    public static bool operator !=(JitTypeToken<T> left, JitTypeToken<T> right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString()
        => IsValid ? $"TypeToken<{typeof(T).Name}>(0x{(ulong)(long)RawToken:X})" : $"TypeToken<{typeof(T).Name}>(Invalid)";
}

/// <summary>
/// Observed polymorphism degree of a profiled type-dispatch / inline-cache site (<see cref="Ir.IrOp.ProfileTypeToken"/>).
/// </summary>
public enum TypeProfileState : byte
{
    /// <summary>No runtime object has been observed at this site yet.</summary>
    Uninitialized = 0,

    /// <summary>Exactly one concrete runtime type has been observed (monomorphic inline cache).</summary>
    Monomorphic = 1,

    /// <summary>Exactly two distinct concrete runtime types have been observed (bimorphic inline cache).</summary>
    Bimorphic = 2,

    /// <summary>Three or more distinct concrete runtime types have been observed (megamorphic site).</summary>
    Megamorphic = 3,
}

/// <summary>
/// Point-in-time diagnostic snapshot of a polymorphic inline-cache profiling site inside a <see cref="CompiledModule"/>.
/// </summary>
/// <param name="SiteId">Zero-based type-profile site identifier within the module.</param>
/// <param name="State">Observed polymorphism state (<see cref="TypeProfileState"/>).</param>
/// <param name="PrimaryToken">Most frequently observed concrete type token, or <c>0</c> if uninitialized.</param>
/// <param name="PrimaryCount">Observed sample count for <paramref name="PrimaryToken"/>.</param>
/// <param name="SecondaryToken">Second observed concrete type token when <see cref="TypeProfileState.Bimorphic"/>, or <c>0</c>.</param>
/// <param name="SecondaryCount">Observed sample count for <paramref name="SecondaryToken"/> (or non-primary samples when megamorphic).</param>
/// <param name="MissCount">Number of Tier-1 guarded fast-path misses recorded on the cold fallback path.</param>
public readonly record struct TypeProfileSnapshot(
    int SiteId,
    TypeProfileState State,
    nint PrimaryToken,
    long PrimaryCount,
    nint SecondaryToken,
    long SecondaryCount,
    long MissCount)
{
    /// <summary>
    /// Attempts to resolve <see cref="PrimaryToken"/> back to its CLR <see cref="Type"/> if it was registered via
    /// <see cref="JitTypeToken"/> or <see cref="ClrObjectLayout"/>.
    /// </summary>
    public bool TryGetPrimaryClrType([NotNullWhen(true)] out Type? clrType)
        => ClrObjectLayout.TryGetClrType(PrimaryToken, out clrType);

    /// <summary>
    /// Attempts to resolve <see cref="SecondaryToken"/> back to its CLR <see cref="Type"/> if it was registered via
    /// <see cref="JitTypeToken"/> or <see cref="ClrObjectLayout"/>.
    /// </summary>
    public bool TryGetSecondaryClrType([NotNullWhen(true)] out Type? clrType)
        => ClrObjectLayout.TryGetClrType(SecondaryToken, out clrType);
}

/// <summary>
/// Fixed-layout unmanaged per-site inline-cache profiling slot (48 bytes, 8-byte aligned) accessed directly
/// from cooperative-GC native code (x64, ARM64) and <see cref="Backends.IrInterpreter"/> with zero allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeTypeProfileSlot
{
    public const long MegamorphicSentinel = -1L;

    public const int OffsetToken0 = 0;
    public const int OffsetCount0 = 8;
    public const int OffsetToken1 = 16;
    public const int OffsetCount1 = 24;
    public const int OffsetMissCount = 32;
    public const int OffsetReserved = 40;
    public const int StructSize = 48;

    public long Token0;
    public long Count0;
    public long Token1;
    public long Count1;
    public long MissCount;
    public long Reserved;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void RecordSample(NativeTypeProfileSlot* slot, long token, bool isMiss)
    {
        if (isMiss)
            slot->MissCount++;

        long t0 = slot->Token0;
        if (t0 == token)
        {
            slot->Count0++;
            return;
        }
        if (t0 == 0)
        {
            slot->Token0 = token;
            slot->Count0++;
            return;
        }

        long t1 = slot->Token1;
        if (t1 == token)
        {
            slot->Count1++;
            return;
        }
        if (t1 == 0)
        {
            slot->Token1 = token;
            slot->Count1++;
            return;
        }

        slot->Token1 = MegamorphicSentinel;
        slot->Count1++;
    }

    public readonly TypeProfileSnapshot ToSnapshot(int siteId)
    {
        long t0 = Volatile.Read(ref Unsafe.AsRef(in Token0));
        long c0 = Volatile.Read(ref Unsafe.AsRef(in Count0));
        long t1 = Volatile.Read(ref Unsafe.AsRef(in Token1));
        long c1 = Volatile.Read(ref Unsafe.AsRef(in Count1));
        long misses = Volatile.Read(ref Unsafe.AsRef(in MissCount));

        if (t0 == 0)
            return new TypeProfileSnapshot(siteId, TypeProfileState.Uninitialized, 0, 0, 0, 0, misses);

        if (t1 == 0)
            return new TypeProfileSnapshot(siteId, TypeProfileState.Monomorphic, (nint)t0, c0, 0, 0, misses);

        if (t1 == MegamorphicSentinel)
            return new TypeProfileSnapshot(siteId, TypeProfileState.Megamorphic, (nint)t0, c0, 0, c1, misses);

        // Bimorphic: order Primary >= Secondary by observed hit count
        if (c1 > c0)
            return new TypeProfileSnapshot(siteId, TypeProfileState.Bimorphic, (nint)t1, c1, (nint)t0, c0, misses);

        return new TypeProfileSnapshot(siteId, TypeProfileState.Bimorphic, (nint)t0, c0, (nint)t1, c1, misses);
    }
}
