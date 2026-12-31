using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MicroJit.Runtime;

/// <summary>
/// Runtime-measured, zero-reflection memory layout metadata for a single-dimensional .NET array <c>T[]</c>,
/// expressed as byte offsets from the managed object reference address (<c>MethodTable*</c> / <c>EEType*</c>).
/// </summary>
/// <param name="LengthOffset">Verified byte offset of the 32-bit element length field from the array object reference address.</param>
/// <param name="DataOffset">Verified byte offset of element <c>0</c> from the array object reference address.</param>
/// <param name="ElementSize">Size of a single <c>T</c> element in bytes (<c>Unsafe.SizeOf&lt;T&gt;()</c>).</param>
/// <param name="IsReferenceElement"><see langword="true"/> when <c>T</c> is a reference type (elements are managed object references).</param>
public readonly record struct ClrArrayLayout(
    int LengthOffset,
    int DataOffset,
    int ElementSize,
    bool IsReferenceElement);

/// <summary>
/// Zero-reflection, NativeAOT-safe runtime layout prober for CLR managed heap objects (<c>class</c>, <see cref="string"/>,
/// and <c>T[]</c>). All offsets and exact type-identity headers (<c>MethodTable*</c> / <c>EEType*</c>) are dynamically
/// measured and cross-verified against live instances once at startup with zero hardcoded CLR internal constants.
/// </summary>
/// <remarks>
/// Offsets are measured relative to the managed object reference address (where the runtime's <c>MethodTable*</c> /
/// <c>EEType*</c> pointer resides at offset <c>0</c>), matching the exact address stored inside reference fields and
/// reference-type array elements across CoreCLR, Mono, and NativeAOT.
/// </remarks>
public static unsafe class ClrObjectLayout
{
    /// <summary>Maximum allowed managed field or slice offset accepted by <see cref="Ir.IrVerifier"/> (16 MiB).</summary>
    internal const int MaxObjectFieldOffset = 1 << 24;

    /// <summary>
    /// Internal sentinel object whose single <see cref="Data"/> byte sits at the exact start of instance payload
    /// immediately following the runtime object header (<c>MethodTable*</c> / <c>EEType*</c>).
    /// </summary>
    internal sealed class RawObjectData
    {
        public byte Data;
    }

    private sealed class TypeProbeSealedA { public int A = 1; }
    private class TypeProbeBase { public int B = 2; }
    private sealed class TypeProbeDerived : TypeProbeBase { public int D = 3; }

    private readonly struct TypeTokenProbeResult
    {
        public readonly bool IsSupported;
        public readonly int Offset;
        public readonly nint StringToken;

        public TypeTokenProbeResult(bool isSupported, int offset, nint stringToken)
        {
            IsSupported = isSupported;
            Offset = offset;
            StringToken = stringToken;
        }
    }

    private static readonly ConcurrentDictionary<nint, WeakReference<Type>> s_tokenToType = new();
    private static readonly ConcurrentDictionary<Type, nint> s_fallbackTypeTokens = new();
    private static long s_nextFallbackToken = 0x4000_0000L;

    private static readonly int s_objectDataOffset = MeasureObjectDataOffset();
    private static readonly (int LengthOffset, int FirstCharOffset) s_stringLayout = MeasureStringLayout(s_objectDataOffset);
    private static readonly TypeTokenProbeResult s_typeTokenProbe = ProbeTypeTokenLayout(s_objectDataOffset);
    private static readonly JitTypeToken<string> s_stringTypeToken = InitializeStringTypeToken();

    /// <summary>
    /// Gets the runtime-verified byte offset from a managed object reference address to its first instance data byte
    /// (typically <c>8</c> on 64-bit runtimes and <c>4</c> on 32-bit / WebAssembly runtimes).
    /// </summary>
    public static int ObjectDataOffset => s_objectDataOffset;

    /// <summary>
    /// Gets the runtime-verified byte offset of <see cref="string.Length"/> (<see cref="int"/>) from a <see cref="string"/> object reference address.
    /// </summary>
    public static int StringLengthOffset => s_stringLayout.LengthOffset;

    /// <summary>
    /// Gets the runtime-verified byte offset of the first UTF-16 <see cref="char"/> from a <see cref="string"/> object reference address.
    /// </summary>
    public static int StringFirstCharOffset => s_stringLayout.FirstCharOffset;

    /// <summary>
    /// Gets the size in bytes of a managed object reference on the current process architecture (<see cref="IntPtr.Size"/>).
    /// </summary>
    public static int ReferenceSize => IntPtr.Size;

    /// <summary>
    /// Gets a value indicating whether direct native reading of the managed object header type-identity pointer
    /// (<c>*(nint*)(objPtr + TypeTokenOffset)</c>) was verified against distinct sealed, derived, string, and array probes at startup.
    /// </summary>
    public static bool IsTypeTokenSupported => s_typeTokenProbe.IsSupported;

    /// <summary>
    /// Gets the runtime-verified byte offset of the <c>MethodTable*</c> / <c>EEType*</c> pointer from a managed object
    /// reference address (<c>0</c> on CoreCLR, NativeAOT, and Mono).
    /// </summary>
    public static int TypeTokenOffset => s_typeTokenProbe.Offset;

    /// <summary>
    /// Gets the cached, runtime-verified exact type token for <see cref="string"/>.
    /// </summary>
    public static JitTypeToken<string> StringTypeToken => s_stringTypeToken;

    /// <summary>
    /// Gets the cached, runtime-verified layout of a single-dimensional <typeparamref name="T"/> array (<c>T[]</c>)
    /// with zero reflection and zero hardcoded CLR constants.
    /// </summary>
    /// <typeparam name="T">The array element type (primitive, enum, struct, class, string, or interface).</typeparam>
    /// <returns>The verified <see cref="ClrArrayLayout"/> for <typeparamref name="T"/> arrays.</returns>
    public static ClrArrayLayout GetArrayLayout<T>() => ArrayLayoutCache<T>.Layout;

    /// <summary>
    /// Gets the cached, zero-reflection exact runtime type token (<c>MethodTable*</c> / <c>EEType*</c>) for concrete
    /// reference type <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">A concrete class with a public parameterless constructor.</typeparam>
    /// <returns>The verified <see cref="JitTypeToken{T}"/> matching exact instances of <typeparamref name="T"/>.</returns>
    public static JitTypeToken<T> GetExactTypeToken<T>() where T : class, new()
        => ExactTypeTokenCache<T>.Token;

    /// <summary>
    /// Obtains the verified exact runtime type token (<c>MethodTable*</c> / <c>EEType*</c>) for concrete reference type
    /// <typeparamref name="T"/> using the caller-supplied <paramref name="sample"/> instance (for classes without a
    /// parameterless constructor, <see cref="string"/>, or custom reference types).
    /// </summary>
    /// <typeparam name="T">The exact concrete reference type expected for <paramref name="sample"/>.</typeparam>
    /// <param name="sample">A non-null instance whose exact runtime type is <typeparamref name="T"/>.</param>
    /// <returns>The verified <see cref="JitTypeToken{T}"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="sample"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="sample"/>'s runtime type is a subclass rather than exact <typeparamref name="T"/>.
    /// </exception>
    public static JitTypeToken<T> GetExactTypeToken<T>(T sample) where T : class
    {
        ArgumentNullException.ThrowIfNull(sample);
        Type actualType = sample.GetType();
        if (actualType != typeof(T))
            throw new ArgumentException(
                $"Sample instance has runtime type '{actualType.Name}', which does not exactly match '{typeof(T).Name}'. " +
                "Provide an instance whose exact runtime type is typeof(T) or call JitTypeToken.FromInstance(sample).",
                nameof(sample));

        nint token = GetRuntimeTypeToken(sample);
        RegisterTypeToken(token, typeof(T));
        return new JitTypeToken<T>(token);
    }

    /// <summary>
    /// Gets the cached, zero-allocation exact runtime type token for single-dimensional array type <typeparamref name="T"/>[].
    /// </summary>
    /// <typeparam name="T">The array element type.</typeparam>
    /// <returns>The verified <see cref="JitTypeToken{T}"/> for <typeparamref name="T"/>[].</returns>
    public static JitTypeToken<T[]> GetArrayTypeToken<T>()
        => ArrayTypeTokenCache<T>.Token;

    /// <summary>
    /// Captures the exact runtime type token of an arbitrary non-null managed object instance.
    /// </summary>
    /// <param name="sample">A non-null managed heap object.</param>
    /// <returns>An untyped <see cref="JitTypeToken"/> for <paramref name="sample"/>'s exact runtime type.</returns>
    public static JitTypeToken GetExactTypeTokenFromInstance(object sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        Type actualType = sample.GetType();
        nint token = GetRuntimeTypeToken(sample);
        RegisterTypeToken(token, actualType);
        return new JitTypeToken(actualType, token);
    }

    /// <summary>
    /// Reads the exact runtime type token (<c>MethodTable*</c> / <c>EEType*</c>, or synthetic fallback token if direct
    /// header probing is unavailable) for any non-null managed object instance.
    /// </summary>
    /// <param name="instance">A non-null managed heap object.</param>
    /// <returns>The non-zero exact runtime type token.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nint GetRuntimeTypeToken(object instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (s_typeTokenProbe.IsSupported)
            return ReadRawHeaderWord(instance, s_objectDataOffset, s_typeTokenProbe.Offset);
        return GetFallbackTypeToken(instance.GetType());
    }

    /// <summary>
    /// Attempts to resolve a raw type token previously registered via <see cref="GetExactTypeToken{T}()"/>,
    /// <see cref="GetExactTypeToken{T}(T)"/>, <see cref="GetArrayTypeToken{T}"/>, or <see cref="JitTypeToken"/>
    /// back to its CLR <see cref="Type"/>.
    /// </summary>
    public static bool TryGetClrType(nint rawToken, [NotNullWhen(true)] out Type? clrType)
    {
        if (rawToken != 0 && s_tokenToType.TryGetValue(rawToken, out var weak) && weak.TryGetTarget(out clrType))
            return true;
        clrType = null;
        return false;
    }

    /// <summary>
    /// Returns a managed interior reference suitable for C# <c>fixed (byte* p = &amp;...)</c> pinning of any managed object
    /// (including <see langword="null"/>, which yields a null reference that pins safely as a no-op).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref byte GetPinnableDataRef(object? obj)
    {
        if (obj is null)
            return ref Unsafe.AsRef<byte>(null);
        return ref Unsafe.As<RawObjectData>(obj).Data;
    }

    /// <summary>
    /// Converts a pinned <see cref="RawObjectData.Data"/> pointer obtained via <see cref="GetPinnableDataRef"/> into
    /// the raw managed object reference address (<c>0</c> if <paramref name="pinnedDataPtr"/> is <see langword="null"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long PinnedDataToObjPtr(byte* pinnedDataPtr)
        => pinnedDataPtr is null ? 0L : (long)(nuint)(pinnedDataPtr - s_objectDataOffset);

    /// <summary>
    /// Computes the verified byte offset of an instance field from the managed object reference address
    /// using GC-safe <see cref="Unsafe.ByteOffset{T}"/> against <paramref name="sample"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static nint MeasureInstanceFieldOffset<TClass, TField>(TClass sample, ref TField fieldRef)
        where TClass : class
    {
        ref byte dataRef = ref Unsafe.As<RawObjectData>(sample).Data;
        nint deltaFromData = Unsafe.ByteOffset(ref dataRef, ref Unsafe.As<TField, byte>(ref fieldRef));
        return s_objectDataOffset + deltaFromData;
    }

    /// <summary>Packs <c>lengthOffset</c> (low 32 bits) and <c>dataOffset</c> (high 32 bits) for <see cref="Ir.IrOp.ObjSliceWindow"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long PackSliceOffsets(int lengthOffset, int dataOffset)
        => ((long)(uint)dataOffset << 32) | (uint)lengthOffset;

    /// <summary>Unpacks <c>lengthOffset</c> and <c>dataOffset</c> from an <see cref="Ir.IrOp.ObjSliceWindow"/> immediate payload.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UnpackSliceOffsets(long imm, out int lengthOffset, out int dataOffset)
    {
        lengthOffset = (int)(imm & 0xFFFFFFFFL);
        dataOffset = (int)((ulong)imm >> 32);
    }

    /// <summary>Packs <c>elementSize</c>, <c>writable</c>, and <c>allowObjLoad</c> into <see cref="Ir.IrInstruction.Src2"/> for <see cref="Ir.IrOp.ObjSliceWindow"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int PackSliceMeta(int elementSize, bool writable, bool allowObjLoad)
        => (elementSize << 2) | (writable ? 1 : 0) | (allowObjLoad ? 2 : 0);

    /// <summary>Unpacks <c>elementSize</c>, <c>writable</c>, and <c>allowObjLoad</c> from <see cref="Ir.IrInstruction.Src2"/> of <see cref="Ir.IrOp.ObjSliceWindow"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UnpackSliceMeta(int packed, out int elementSize, out bool writable, out bool allowObjLoad)
    {
        writable = (packed & 1) != 0;
        allowObjLoad = (packed & 2) != 0;
        elementSize = (int)((uint)packed >> 2);
    }

    private static int MeasureObjectDataOffset()
    {
        var probe = new RawObjectData();
        fixed (byte* pData = &probe.Data)
        {
            nint rawObj = Volatile.Read(ref Unsafe.As<RawObjectData, nint>(ref probe));
            nint delta = (nint)pData - rawObj;
            if (delta <= 0 || delta > 64)
                throw new PlatformNotSupportedException($"Unsupported CLR object header size: {delta} bytes.");
            return checked((int)delta);
        }
    }

    private static (int LengthOffset, int FirstCharOffset) MeasureStringLayout(int objectDataOffset)
    {
        const int Len1 = 0x1357;
        const int Len2 = 0x2468;
        const int Len3 = 1;

        string s1 = new string('A', Len1);
        string s2 = new string('B', Len2);
        string s3 = new string('C', Len3);

        int firstCharOffset;
        fixed (char* pChars = s1)
        {
            nint raw1 = Volatile.Read(ref Unsafe.As<string, nint>(ref s1));
            nint delta = (nint)pChars - raw1;
            if (delta < objectDataOffset || delta > 64)
                throw new PlatformNotSupportedException($"Unsupported CLR string first-char offset: {delta}.");
            firstCharOffset = checked((int)delta);
        }

        // Cross-check using Unsafe.ByteOffset from RawObjectData.Data to string.GetPinnableReference / fixed char
#if NET8_0_OR_GREATER
        ref byte strDataRef = ref Unsafe.As<RawObjectData>(s1).Data;
        ref byte strCharRef = ref Unsafe.As<char, byte>(ref Unsafe.AsRef(in s1.GetPinnableReference()));
        nint verifiedFirstChar = objectDataOffset + Unsafe.ByteOffset(ref strDataRef, ref strCharRef);
        if (verifiedFirstChar != firstCharOffset)
            throw new PlatformNotSupportedException($"Inconsistent CLR string first-char offset: {verifiedFirstChar} vs {firstCharOffset}.");
#endif

        int lengthOffset = -1;
        for (int off = objectDataOffset; off <= firstCharOffset - sizeof(int); off += sizeof(int))
        {
            nint rel = off - objectDataOffset;
            int v1 = Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(s1).Data, rel));
            int v2 = Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(s2).Data, rel));
            int v3 = Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(s3).Data, rel));
            if (v1 == Len1 && v2 == Len2 && v3 == Len3)
            {
                if (lengthOffset >= 0)
                    throw new PlatformNotSupportedException("Ambiguous CLR string length field offset.");
                lengthOffset = off;
            }
        }

        if (lengthOffset < 0)
            throw new PlatformNotSupportedException("Could not determine CLR string length field offset at runtime.");

        // Sanity-verify char reads at both ends of s1
        char first = Unsafe.ReadUnaligned<char>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(s1).Data, (nint)(firstCharOffset - objectDataOffset)));
        char last = Unsafe.ReadUnaligned<char>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(s1).Data, (nint)(firstCharOffset - objectDataOffset + (Len1 - 1) * sizeof(char))));
        if (first != 'A' || last != 'A')
            throw new PlatformNotSupportedException("CLR string character layout probe verification failed.");

        return (lengthOffset, firstCharOffset);
    }

    private static class ArrayLayoutCache<T>
    {
        public static readonly ClrArrayLayout Layout = MeasureArrayLayout();

        private static ClrArrayLayout MeasureArrayLayout()
        {
            const int Len1 = 137;
            const int Len2 = 293;
            const int Len3 = 2;

            int objectDataOffset = s_objectDataOffset;
            int elemSize = Unsafe.SizeOf<T>();
            bool isRef = !typeof(T).IsValueType;

            var a1 = new T[Len1];
            var a2 = new T[Len2];
            var a3 = new T[Len3];

#if NET8_0_OR_GREATER
            ref T elem0Ref = ref MemoryMarshal.GetArrayDataReference(a1);
            ref T elem1Ref = ref Unsafe.Add(ref elem0Ref, 1);
#else
            ref T elem0Ref = ref a1[0];
            ref T elem1Ref = ref a1[1];
#endif
            ref byte baseDataRef = ref Unsafe.As<RawObjectData>(a1).Data;
            nint dataFromRaw = Unsafe.ByteOffset(ref baseDataRef, ref Unsafe.As<T, byte>(ref elem0Ref));
            nint stride = Unsafe.ByteOffset(ref Unsafe.As<T, byte>(ref elem0Ref), ref Unsafe.As<T, byte>(ref elem1Ref));
            if (stride != elemSize)
                throw new PlatformNotSupportedException($"Unexpected array element stride for '{typeof(T).Name}': {stride} vs {elemSize}.");

            int dataOffset = checked(objectDataOffset + (int)dataFromRaw);
            if (dataOffset < objectDataOffset + sizeof(int) || dataOffset > 64)
                throw new PlatformNotSupportedException($"Unsupported CLR array data offset for '{typeof(T).Name}': {dataOffset}.");

            int lengthOffset = -1;
            for (int off = objectDataOffset; off <= dataOffset - sizeof(int); off += sizeof(int))
            {
                nint rel = off - objectDataOffset;
                int v1 = Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(a1).Data, rel));
                int v2 = Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(a2).Data, rel));
                int v3 = Unsafe.ReadUnaligned<int>(ref Unsafe.AddByteOffset(ref Unsafe.As<RawObjectData>(a3).Data, rel));
                if (v1 == Len1 && v2 == Len2 && v3 == Len3)
                {
                    if (lengthOffset >= 0)
                        throw new PlatformNotSupportedException($"Ambiguous CLR array length field offset for '{typeof(T).Name}'.");
                    lengthOffset = off;
                }
            }

            if (lengthOffset < 0)
                throw new PlatformNotSupportedException($"Could not determine CLR array length field offset for '{typeof(T).Name}'.");

            return new ClrArrayLayout(lengthOffset, dataOffset, elemSize, isRef);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint ReadRawHeaderWord(object obj, int objectDataOffset, int headerOffset)
    {
        fixed (byte* pData = &Unsafe.As<RawObjectData>(obj).Data)
        {
            return *(nint*)(pData - objectDataOffset + headerOffset);
        }
    }

    private static TypeTokenProbeResult ProbeTypeTokenLayout(int objectDataOffset)
    {
        if (objectDataOffset < IntPtr.Size)
            return new TypeTokenProbeResult(false, 0, 0);

        var sA1 = new TypeProbeSealedA();
        var sA2 = new TypeProbeSealedA();
        var b1 = new TypeProbeBase();
        var d1 = new TypeProbeDerived();
        var d2 = new TypeProbeDerived();
        string str1 = new string('X', 3);
        string str2 = new string('Y', 5);
        string strEmpty = string.Empty;
        int[] intArr1 = new int[2];
        int[] intArr2 = new int[5];
        int[] intArrEmpty = Array.Empty<int>();
        string[] strArr = new string[1];
        TypeProbeBase[] baseArr = new TypeProbeBase[1];
        TypeProbeDerived[] derivedArr = new TypeProbeDerived[1];

        int verifiedOffset = -1;
        nint verifiedStringToken = 0;

        for (int off = 0; off <= objectDataOffset - IntPtr.Size; off += IntPtr.Size)
        {
            nint tA1 = ReadRawHeaderWord(sA1, objectDataOffset, off);
            nint tA2 = ReadRawHeaderWord(sA2, objectDataOffset, off);
            nint tB1 = ReadRawHeaderWord(b1, objectDataOffset, off);
            nint tD1 = ReadRawHeaderWord(d1, objectDataOffset, off);
            nint tD2 = ReadRawHeaderWord(d2, objectDataOffset, off);
            nint tStr1 = ReadRawHeaderWord(str1, objectDataOffset, off);
            nint tStr2 = ReadRawHeaderWord(str2, objectDataOffset, off);
            nint tStrEmpty = ReadRawHeaderWord(strEmpty, objectDataOffset, off);
            nint tIntArr1 = ReadRawHeaderWord(intArr1, objectDataOffset, off);
            nint tIntArr2 = ReadRawHeaderWord(intArr2, objectDataOffset, off);
            nint tIntArrEmpty = ReadRawHeaderWord(intArrEmpty, objectDataOffset, off);
            nint tStrArr = ReadRawHeaderWord(strArr, objectDataOffset, off);
            nint tBaseArr = ReadRawHeaderWord(baseArr, objectDataOffset, off);
            nint tDerivedArr = ReadRawHeaderWord(derivedArr, objectDataOffset, off);

            static bool IsValidRaw(nint tok) => tok != 0 && (long)tok != NativeTypeProfileSlot.MegamorphicSentinel;

            if (!IsValidRaw(tA1) || !IsValidRaw(tB1) || !IsValidRaw(tD1) || !IsValidRaw(tStr1)
                || !IsValidRaw(tIntArr1) || !IsValidRaw(tStrArr) || !IsValidRaw(tBaseArr) || !IsValidRaw(tDerivedArr))
                continue;

            // Exact same runtime type must yield identical token across distinct instances & lengths
            if (tA1 != tA2 || tD1 != tD2 || tStr1 != tStr2 || tStr1 != tStrEmpty
                || tIntArr1 != tIntArr2 || tIntArr1 != tIntArrEmpty)
                continue;

            // Distinct concrete types (including base vs derived and covariant array types) must yield pairwise distinct tokens
            if (tA1 == tB1 || tA1 == tD1 || tB1 == tD1
                || tA1 == tStr1 || tB1 == tStr1 || tD1 == tStr1
                || tStr1 == tIntArr1 || tIntArr1 == tStrArr || tStrArr == tBaseArr || tBaseArr == tDerivedArr
                || tIntArr1 == tBaseArr || tIntArr1 == tDerivedArr || tStrArr == tDerivedArr
                || tA1 == tIntArr1 || tA1 == tStrArr || tA1 == tBaseArr || tA1 == tDerivedArr)
                continue;

            if (verifiedOffset >= 0)
                return new TypeTokenProbeResult(false, 0, 0); // ambiguous header layout -> safe fallback

            verifiedOffset = off;
            verifiedStringToken = tStr1;
        }

        if (verifiedOffset < 0)
            return new TypeTokenProbeResult(false, 0, 0);

        return new TypeTokenProbeResult(true, verifiedOffset, verifiedStringToken);
    }

    private static JitTypeToken<string> InitializeStringTypeToken()
    {
        nint token = s_typeTokenProbe.IsSupported
            ? s_typeTokenProbe.StringToken
            : GetFallbackTypeToken(typeof(string));
        RegisterTypeToken(token, typeof(string));
        return new JitTypeToken<string>(token);
    }

    private static void RegisterTypeToken(nint token, Type clrType)
    {
        if (token != 0)
            s_tokenToType[token] = new WeakReference<Type>(clrType);
    }

    private static nint GetFallbackTypeToken(Type clrType)
    {
        return s_fallbackTypeTokens.GetOrAdd(clrType, static t =>
        {
            long next = Interlocked.Increment(ref s_nextFallbackToken);
            nint tok = (nint)next;
            RegisterTypeToken(tok, t);
            return tok;
        });
    }

    private static class ExactTypeTokenCache<T> where T : class, new()
    {
        public static readonly JitTypeToken<T> Token = Measure();

        private static JitTypeToken<T> Measure()
        {
            var sample1 = new T();
            var sample2 = new T();
            nint t1 = GetRuntimeTypeToken(sample1);
            nint t2 = GetRuntimeTypeToken(sample2);
            if (t1 == 0 || (long)t1 == NativeTypeProfileSlot.MegamorphicSentinel || t1 != t2)
                throw new PlatformNotSupportedException($"Could not determine stable exact runtime type token for '{typeof(T).Name}'.");
            RegisterTypeToken(t1, typeof(T));
            return new JitTypeToken<T>(t1);
        }
    }

    private static class ArrayTypeTokenCache<T>
    {
        public static readonly JitTypeToken<T[]> Token = Measure();

        private static JitTypeToken<T[]> Measure()
        {
            var empty = Array.Empty<T>();
            nint token = GetRuntimeTypeToken(empty);
            if (token == 0 || (long)token == NativeTypeProfileSlot.MegamorphicSentinel)
                throw new PlatformNotSupportedException($"Could not determine exact runtime type token for '{typeof(T).Name}[]'.");
            RegisterTypeToken(token, typeof(T[]));
            return new JitTypeToken<T[]>(token);
        }
    }
}
