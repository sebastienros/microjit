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
#if NET8_0_OR_GREATER
    private enum TypeProbeEnum : byte { Zero = 0, One = 1 }
    private interface ITypeProbe1 { }
    private interface ITypeProbe2 : ITypeProbe1 { }
    private interface ITypeProbe3 { }
    private sealed class TypeProbeImpl1 : ITypeProbe1 { }
    private sealed class TypeProbeImpl2 : ITypeProbe2 { }
    private class TypeProbeVirtBase
    {
        public virtual int V1() => 1;
        public virtual int V2() => 2;
        public virtual int V3() => 3;
    }
    private sealed class TypeProbeImpl2Virt : TypeProbeVirtBase, ITypeProbe2
    {
        public override int V1() => 10;
        public override int V2() => 20;
        public override int V3() => 30;
    }
    private sealed class WriteBarrierProbeBox { public object? Slot; }
#endif

    internal enum InterfaceMapLayoutMode : byte
    {
        None = 0,
        IndirectPointer = 1,
        InlineAfterVtable = 2,
    }

    internal readonly struct ArrayCovarianceProbeResult
    {
        public readonly bool IsSupported;
        public readonly int ArrayElementTypeOffset;
        public readonly int ParentTypeOffset;
        public readonly int ArrayFlagsOffset;
        public readonly uint ArrayFlagsMask;
        public readonly nint ObjectToken;
        public readonly nint ArrayBaseToken;
        public readonly nint ValueTypeToken;
        public readonly nint EnumToken;
        public readonly nint ObjectArrayToken;
        public readonly InterfaceMapLayoutMode InterfaceMode;
        public readonly int NumInterfacesOffset;
        public readonly int InterfaceMapPtrOffset;
        public readonly int NumVtableSlotsOffset;
        public readonly int InterfaceMapHeaderBase;

        public ArrayCovarianceProbeResult(
            bool isSupported,
            int arrayElementTypeOffset,
            int parentTypeOffset,
            int arrayFlagsOffset,
            uint arrayFlagsMask,
            nint objectToken,
            nint arrayBaseToken,
            nint valueTypeToken,
            nint enumToken,
            nint objectArrayToken,
            InterfaceMapLayoutMode interfaceMode,
            int numInterfacesOffset,
            int interfaceMapPtrOffset,
            int numVtableSlotsOffset,
            int interfaceMapHeaderBase)
        {
            IsSupported = isSupported;
            ArrayElementTypeOffset = arrayElementTypeOffset;
            ParentTypeOffset = parentTypeOffset;
            ArrayFlagsOffset = arrayFlagsOffset;
            ArrayFlagsMask = arrayFlagsMask;
            ObjectToken = objectToken;
            ArrayBaseToken = arrayBaseToken;
            ValueTypeToken = valueTypeToken;
            EnumToken = enumToken;
            ObjectArrayToken = objectArrayToken;
            InterfaceMode = interfaceMode;
            NumInterfacesOffset = numInterfacesOffset;
            InterfaceMapPtrOffset = interfaceMapPtrOffset;
            NumVtableSlotsOffset = numVtableSlotsOffset;
            InterfaceMapHeaderBase = interfaceMapHeaderBase;
        }
    }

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
    private static readonly nint s_writeBarrierPtr = ProbeWriteBarrierPointer(s_objectDataOffset);
    private static readonly ArrayCovarianceProbeResult s_arrayCovarianceProbe = ProbeArrayCovarianceLayout(s_objectDataOffset, s_typeTokenProbe);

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
    /// Gets a value indicating whether the cooperative-GC native write-barrier bridge
    /// (<c>JIT_CheckedWriteBarrier</c> / <c>RhpCheckedAssignRef</c>) was verified at startup for
    /// native <see cref="Ir.IrOp.ObjStoreObj"/> and <see cref="Ir.IrOp.WindowStoreObj"/> execution.
    /// </summary>
    public static bool IsWriteBarrierSupported => s_writeBarrierPtr != 0;

    /// <summary>
    /// Gets a value indicating whether zero-GC native array-covariance verification
    /// (<c>MethodTable*</c> element type, superclass chain, and interface map probing) was verified at startup.
    /// </summary>
    public static bool IsArrayCovarianceSupported => s_arrayCovarianceProbe.IsSupported;

    internal static nint WriteBarrierFunctionPointer => s_writeBarrierPtr;

    internal static ArrayCovarianceProbeResult ArrayCovarianceLayout => s_arrayCovarianceProbe;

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

    /// <summary>
    /// Managed reference-array element assignability check used by <see cref="Backends.IrInterpreter"/>
    /// (zero-throw equivalent of CLR <c>stelem.ref</c> covariance validation).
    /// </summary>
    internal static bool IsArrayElementAssignableManaged(object arrayObj, object? value)
    {
        if (arrayObj is not Array)
            return false;
        Type? elemType = arrayObj.GetType().GetElementType();
        if (elemType is null || elemType.IsValueType)
            return false;
        if (value is null)
            return true;
        return elemType.IsAssignableFrom(value.GetType());
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Minimal Tier-1 cooperative-GC write-barrier leaf (<c>ldarg.0; ldarg.1; stind.ref; ret</c>).
    /// Compiles directly to a single call/tail-jump to CoreCLR <c>JIT_CheckedWriteBarrier</c> or
    /// NativeAOT <c>RhpCheckedAssignRef</c> with zero loops, zero GC polls, zero allocations, and zero GC transitions.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void AssignObjRefCore(ref object? slot, object? value)
    {
        slot = value;
    }

    private static nint ProbeWriteBarrierPointer(int objectDataOffset)
    {
        if (IntPtr.Size != 8 || OperatingSystem.IsBrowser())
            return 0;

        try
        {
            // Force eager Tier-1 compilation / precode resolution before taking the function pointer
            var probeBox = new WriteBarrierProbeBox();
            var sentinel1 = new TypeProbeSealedA();
            var sentinel2 = new TypeProbeDerived();
            AssignObjRefCore(ref probeBox.Slot, sentinel1);
            if (!ReferenceEquals(probeBox.Slot, sentinel1))
                return 0;
            AssignObjRefCore(ref probeBox.Slot, null);
            if (probeBox.Slot is not null)
                return 0;

            nint wbPtr = (nint)(delegate*<ref object?, object?, void>)&AssignObjRefCore;
            if (wbPtr == 0)
                return 0;

            // Self-verify cooperative [SuppressGCTransition] invocation matching native x64/ARM64 ABI
            nint fieldOffset = MeasureInstanceFieldOffset(probeBox, ref probeBox.Slot);
            fixed (byte* pBox = &Unsafe.As<RawObjectData>(probeBox).Data)
            fixed (byte* pVal = &Unsafe.As<RawObjectData>(sentinel2).Data)
            {
                nint slotAddr = (nint)(pBox - objectDataOffset) + fieldOffset;
                nint valAddr = (nint)(pVal - objectDataOffset);
                ((delegate* unmanaged[SuppressGCTransition]<nint, nint, void>)wbPtr)(slotAddr, valAddr);
            }
            if (!ReferenceEquals(probeBox.Slot, sentinel2))
                return 0;

            fixed (byte* pBox = &Unsafe.As<RawObjectData>(probeBox).Data)
            {
                nint slotAddr = (nint)(pBox - objectDataOffset) + fieldOffset;
                ((delegate* unmanaged[SuppressGCTransition]<nint, nint, void>)wbPtr)(slotAddr, 0);
            }
            if (probeBox.Slot is not null)
                return 0;

            return wbPtr;
        }
        catch
        {
            return 0;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int KeepProbeVirtualsAndInterfacesAlive(TypeProbeVirtBase virtProbe, object impl1, object impl2, object impl2Virt)
    {
        int sum = virtProbe.V1() + virtProbe.V2() + virtProbe.V3();
        if (impl1 is ITypeProbe1) sum += 1;
        if (impl2 is ITypeProbe1 && impl2 is ITypeProbe2) sum += 2;
        if (impl2Virt is ITypeProbe1 && impl2Virt is ITypeProbe2 && impl2Virt is not ITypeProbe3) sum += 4;
        return sum;
    }

    private static ArrayCovarianceProbeResult ProbeArrayCovarianceLayout(int objectDataOffset, TypeTokenProbeResult typeProbe)
    {
        if (!typeProbe.IsSupported || IntPtr.Size != 8 || OperatingSystem.IsBrowser())
            return default;

        try
        {
            int hdrOff = typeProbe.Offset;

            // Keep probe virtual slots and interface dispatch entries alive against NativeAOT trimming
            var impl1 = new TypeProbeImpl1();
            var impl2 = new TypeProbeImpl2();
            var impl2Virt = new TypeProbeImpl2Virt();
            TypeProbeVirtBase virtBase = new();
            if (KeepProbeVirtualsAndInterfacesAlive(virtBase, impl1, impl2, impl2Virt) == int.MinValue
                || KeepProbeVirtualsAndInterfacesAlive(impl2Virt, impl1, impl2, impl2Virt) == int.MinValue)
            {
                return default;
            }

            var t = CaptureCovarianceProbeTokens(objectDataOffset, hdrOff, impl1, impl2, impl2Virt);

            int elemOff = ProbeUniqueArrayElementOffset(t);
            if (elemOff < 0)
                return default;

            int parentOff = ProbeUniqueParentTypeOffset(t);
            if (parentOff < 0)
                return default;

            if (!TryDeriveCoreTypeTokens(
                t, elemOff, parentOff,
                out nint mtArrayBase,
                out nint mtValueType,
                out nint mtEnum,
                out int arrayFlagsOff,
                out uint arrayFlagsMask))
            {
                return default;
            }

            if (!TryProbeInterfaceMapLayout(
                t, elemOff,
                out InterfaceMapLayoutMode ifaceMode,
                out int numIfacesOff,
                out int ifaceMapPtrOff,
                out int numVtableOff,
                out int ifaceHeaderBase))
            {
                return default;
            }

            var candidate = new ArrayCovarianceProbeResult(
                isSupported: true,
                arrayElementTypeOffset: elemOff,
                parentTypeOffset: parentOff,
                arrayFlagsOffset: arrayFlagsOff,
                arrayFlagsMask: arrayFlagsMask,
                objectToken: t.Obj,
                arrayBaseToken: mtArrayBase,
                valueTypeToken: mtValueType,
                enumToken: mtEnum,
                objectArrayToken: t.ObjArr,
                interfaceMode: ifaceMode,
                numInterfacesOffset: numIfacesOff,
                interfaceMapPtrOffset: ifaceMapPtrOff,
                numVtableSlotsOffset: numVtableOff,
                interfaceMapHeaderBase: ifaceHeaderBase);

            return VerifyAllCovarianceProbeCases(candidate, t) ? candidate : default;
        }
        catch
        {
            return default;
        }
    }

    private readonly struct CovarianceProbeTokens
    {
        public readonly nint Obj, Str, Base, Derived, Sealed, Impl1, Impl2, Impl2Virt, BoxedInt, BoxedLong, BoxedEnum;
        public readonly nint StrArr, BaseArr, DerivedArr, ObjArr, IntArr, EnumArr, I1Arr, I2Arr, I3Arr, ObjArrArr, BaseArrArr, DerivedArrArr;
        public readonly nint ArrayArr, ValueTypeArr, EnumTypeArr;

        public CovarianceProbeTokens(int objectDataOffset, int hdrOff, TypeProbeImpl1 impl1, TypeProbeImpl2 impl2, TypeProbeImpl2Virt impl2Virt)
        {
            Obj = ReadRawHeaderWord(new object(), objectDataOffset, hdrOff);
            Str = ReadRawHeaderWord("probe", objectDataOffset, hdrOff);
            Base = ReadRawHeaderWord(new TypeProbeBase(), objectDataOffset, hdrOff);
            Derived = ReadRawHeaderWord(new TypeProbeDerived(), objectDataOffset, hdrOff);
            Sealed = ReadRawHeaderWord(new TypeProbeSealedA(), objectDataOffset, hdrOff);
            Impl1 = ReadRawHeaderWord(impl1, objectDataOffset, hdrOff);
            Impl2 = ReadRawHeaderWord(impl2, objectDataOffset, hdrOff);
            Impl2Virt = ReadRawHeaderWord(impl2Virt, objectDataOffset, hdrOff);
            BoxedInt = ReadRawHeaderWord((object)123, objectDataOffset, hdrOff);
            BoxedLong = ReadRawHeaderWord((object)456L, objectDataOffset, hdrOff);
            BoxedEnum = ReadRawHeaderWord((object)TypeProbeEnum.One, objectDataOffset, hdrOff);

            StrArr = ReadRawHeaderWord(new string[1], objectDataOffset, hdrOff);
            BaseArr = ReadRawHeaderWord(new TypeProbeBase[1], objectDataOffset, hdrOff);
            DerivedArr = ReadRawHeaderWord(new TypeProbeDerived[1], objectDataOffset, hdrOff);
            ObjArr = ReadRawHeaderWord(new object[1], objectDataOffset, hdrOff);
            IntArr = ReadRawHeaderWord(new int[1], objectDataOffset, hdrOff);
            EnumArr = ReadRawHeaderWord(new TypeProbeEnum[1], objectDataOffset, hdrOff);
            I1Arr = ReadRawHeaderWord(new ITypeProbe1[1], objectDataOffset, hdrOff);
            I2Arr = ReadRawHeaderWord(new ITypeProbe2[1], objectDataOffset, hdrOff);
            I3Arr = ReadRawHeaderWord(new ITypeProbe3[1], objectDataOffset, hdrOff);
            ObjArrArr = ReadRawHeaderWord(new object[1][], objectDataOffset, hdrOff);
            BaseArrArr = ReadRawHeaderWord(new TypeProbeBase[1][], objectDataOffset, hdrOff);
            DerivedArrArr = ReadRawHeaderWord(new TypeProbeDerived[1][], objectDataOffset, hdrOff);
            ArrayArr = ReadRawHeaderWord(new Array[1], objectDataOffset, hdrOff);
            ValueTypeArr = ReadRawHeaderWord(new ValueType[1], objectDataOffset, hdrOff);
            EnumTypeArr = ReadRawHeaderWord(new Enum[1], objectDataOffset, hdrOff);
        }
    }

    private static CovarianceProbeTokens CaptureCovarianceProbeTokens(
        int objectDataOffset,
        int hdrOff,
        TypeProbeImpl1 impl1,
        TypeProbeImpl2 impl2,
        TypeProbeImpl2Virt impl2Virt)
        => new(objectDataOffset, hdrOff, impl1, impl2, impl2Virt);

    private static int ProbeUniqueArrayElementOffset(in CovarianceProbeTokens t)
    {
        int elemOff = -1;
        for (int off = 0; off <= 128; off += IntPtr.Size)
        {
            if (*(nint*)(t.StrArr + off) == t.Str
                && *(nint*)(t.BaseArr + off) == t.Base
                && *(nint*)(t.DerivedArr + off) == t.Derived
                && *(nint*)(t.ObjArr + off) == t.Obj
                && *(nint*)(t.IntArr + off) == t.BoxedInt
                && *(nint*)(t.ObjArrArr + off) == t.ObjArr)
            {
                if (elemOff >= 0)
                    return -1;
                elemOff = off;
            }
        }
        return elemOff;
    }

    private static int ProbeUniqueParentTypeOffset(in CovarianceProbeTokens t)
    {
        int parentOff = -1;
        for (int off = 0; off <= 128; off += IntPtr.Size)
        {
            if (*(nint*)(t.Derived + off) == t.Base
                && *(nint*)(t.Base + off) == t.Obj
                && *(nint*)(t.Sealed + off) == t.Obj
                && *(nint*)(t.Str + off) == t.Obj
                && *(nint*)(t.Obj + off) == 0)
            {
                if (parentOff >= 0)
                    return -1;
                parentOff = off;
            }
        }
        return parentOff;
    }

    private static bool TryDeriveCoreTypeTokens(
        in CovarianceProbeTokens t,
        int elemOff,
        int parentOff,
        out nint mtArrayBase,
        out nint mtValueType,
        out nint mtEnum,
        out int arrayFlagsOff,
        out uint arrayFlagsMask)
    {
        arrayFlagsOff = 0;
        arrayFlagsMask = 0;

        mtArrayBase = *(nint*)(t.ArrayArr + elemOff);
        mtValueType = *(nint*)(t.ValueTypeArr + elemOff);
        mtEnum = *(nint*)(t.EnumTypeArr + elemOff);

        if (mtArrayBase == 0 || *(nint*)(mtArrayBase + parentOff) != t.Obj)
            return false;

        if (mtValueType == 0
            || *(nint*)(t.BoxedInt + parentOff) != mtValueType
            || *(nint*)(t.BoxedLong + parentOff) != mtValueType
            || *(nint*)(mtValueType + parentOff) != t.Obj)
        {
            return false;
        }

        if (mtEnum == 0
            || *(nint*)(t.BoxedEnum + parentOff) != mtEnum
            || *(nint*)(mtEnum + parentOff) != mtValueType)
        {
            return false;
        }

        // CoreCLR: distinct ParentTypeOffset and ArrayElementTypeOffset; all arrays have Parent == System.Array
        if (elemOff != parentOff)
        {
            return *(nint*)(t.StrArr + parentOff) == mtArrayBase
                && *(nint*)(t.BaseArr + parentOff) == mtArrayBase
                && *(nint*)(t.IntArr + parentOff) == mtArrayBase
                && *(nint*)(t.ObjArr + parentOff) == mtArrayBase
                && *(nint*)(t.ObjArrArr + parentOff) == mtArrayBase;
        }

        // NativeAOT: ParentTypeOffset == ArrayElementTypeOffset (union field); dynamically probe unique array flag bit
        nint mtI1 = *(nint*)(t.I1Arr + elemOff);
        nint mtI2 = *(nint*)(t.I2Arr + elemOff);
        if (mtI1 == 0 || mtI2 == 0)
            return false;

        int foundOff = -1;
        uint foundMask = 0;
        for (int off = 0; off <= 12; off += 4)
        {
            if (off == elemOff || off == elemOff + 4)
                continue;

            uint allArrays = *(uint*)(t.StrArr + off)
                & *(uint*)(t.BaseArr + off)
                & *(uint*)(t.DerivedArr + off)
                & *(uint*)(t.ObjArr + off)
                & *(uint*)(t.IntArr + off)
                & *(uint*)(t.EnumArr + off)
                & *(uint*)(t.I1Arr + off)
                & *(uint*)(t.ObjArrArr + off)
                & *(uint*)(t.ArrayArr + off)
                & *(uint*)(t.ValueTypeArr + off)
                & *(uint*)(t.EnumTypeArr + off);

            uint anyNonArray = *(uint*)(t.Obj + off)
                | *(uint*)(t.Str + off)
                | *(uint*)(t.Base + off)
                | *(uint*)(t.Derived + off)
                | *(uint*)(t.Sealed + off)
                | *(uint*)(t.Impl1 + off)
                | *(uint*)(t.Impl2 + off)
                | *(uint*)(t.Impl2Virt + off)
                | *(uint*)(t.BoxedInt + off)
                | *(uint*)(t.BoxedLong + off)
                | *(uint*)(t.BoxedEnum + off)
                | *(uint*)(mtArrayBase + off)
                | *(uint*)(mtValueType + off)
                | *(uint*)(mtEnum + off)
                | *(uint*)(mtI1 + off)
                | *(uint*)(mtI2 + off);

            uint exclusive = allArrays & ~anyNonArray;
            if (exclusive != 0 && (exclusive & (exclusive - 1)) == 0)
            {
                if (foundOff >= 0)
                    return false;
                foundOff = off;
                foundMask = exclusive;
            }
        }

        if (foundOff < 0)
            return false;

        arrayFlagsOff = foundOff;
        arrayFlagsMask = foundMask;
        return true;
    }

    private static bool TryProbeInterfaceMapLayout(
        in CovarianceProbeTokens t,
        int elemOff,
        out InterfaceMapLayoutMode ifaceMode,
        out int numIfacesOff,
        out int ifaceMapPtrOff,
        out int numVtableOff,
        out int ifaceHeaderBase)
    {
        ifaceMode = InterfaceMapLayoutMode.None;
        numIfacesOff = -1;
        ifaceMapPtrOff = 0;
        numVtableOff = 0;
        ifaceHeaderBase = 0;

        nint mtI1 = *(nint*)(t.I1Arr + elemOff);
        nint mtI2 = *(nint*)(t.I2Arr + elemOff);
        nint mtI3 = *(nint*)(t.I3Arr + elemOff);
        if (mtI1 == 0 || mtI2 == 0 || mtI3 == 0 || mtI1 == mtI2 || mtI1 == mtI3 || mtI2 == mtI3)
            return false;

        for (int off = 0; off <= 64; off += 2)
        {
            if (*(ushort*)(t.Base + off) == 0
                && *(ushort*)(t.Impl1 + off) == 1
                && *(ushort*)(t.Impl2 + off) == 2
                && *(ushort*)(t.Impl2Virt + off) == 2)
            {
                if (numIfacesOff >= 0)
                    return false;
                numIfacesOff = off;
            }
        }
        if (numIfacesOff < 0)
            return false;

        // Mode A: CoreCLR indirect pointer *(nint*)(mt + mapPtrOff) -> InterfaceInfo[count]
        int foundIndirect = -1;
        for (int mapOff = 0; mapOff <= 128; mapOff += IntPtr.Size)
        {
            nint p1 = *(nint*)(t.Impl1 + mapOff);
            nint p2 = *(nint*)(t.Impl2 + mapOff);
            nint p2v = *(nint*)(t.Impl2Virt + mapOff);
            if (IsPlausibleAdjacentPtr(p1, t.Impl1)
                && IsPlausibleAdjacentPtr(p2, t.Impl2)
                && IsPlausibleAdjacentPtr(p2v, t.Impl2Virt)
                && MatchesInterfaceList((nint*)p1, 1, mtI1, 0)
                && MatchesInterfaceList((nint*)p2, 2, mtI1, mtI2)
                && MatchesInterfaceList((nint*)p2v, 2, mtI1, mtI2))
            {
                if (foundIndirect >= 0)
                {
                    foundIndirect = -1;
                    break;
                }
                foundIndirect = mapOff;
            }
        }

        if (foundIndirect >= 0)
        {
            ifaceMode = InterfaceMapLayoutMode.IndirectPointer;
            ifaceMapPtrOff = foundIndirect;
            return true;
        }

        // Mode B: NativeAOT inline interface map at mt + headerBase + *(ushort*)(mt + vtblOff) * IntPtr.Size
        return TryProbeInlineInterfaceMap(t, mtI1, mtI2, out ifaceMode, out numVtableOff, out ifaceHeaderBase);
    }

    private static bool TryProbeInlineInterfaceMap(
        in CovarianceProbeTokens t,
        nint mtI1,
        nint mtI2,
        out InterfaceMapLayoutMode ifaceMode,
        out int numVtableOff,
        out int ifaceHeaderBase)
    {
        ifaceMode = InterfaceMapLayoutMode.None;
        numVtableOff = 0;
        ifaceHeaderBase = 0;

        int foundVtbl = -1;
        int foundBase = -1;
        for (int vOff = 0; vOff <= 64; vOff += 2)
        {
            ushort v1 = *(ushort*)(t.Impl1 + vOff);
            ushort v2 = *(ushort*)(t.Impl2 + vOff);
            ushort v2v = *(ushort*)(t.Impl2Virt + vOff);
            if (v2v != v2 + 3 || v2 < 1 || v2 > 64 || v1 < 1 || v1 > 64)
                continue;

            for (int hBase = 16; hBase <= 64; hBase += IntPtr.Size)
            {
                nint* m1 = (nint*)(t.Impl1 + hBase + v1 * IntPtr.Size);
                nint* m2 = (nint*)(t.Impl2 + hBase + v2 * IntPtr.Size);
                nint* m2v = (nint*)(t.Impl2Virt + hBase + v2v * IntPtr.Size);
                if (MatchesInterfaceList(m1, 1, mtI1, 0)
                    && MatchesInterfaceList(m2, 2, mtI1, mtI2)
                    && MatchesInterfaceList(m2v, 2, mtI1, mtI2))
                {
                    if (foundVtbl >= 0)
                        return false;
                    foundVtbl = vOff;
                    foundBase = hBase;
                }
            }
        }

        if (foundVtbl < 0)
            return false;

        ifaceMode = InterfaceMapLayoutMode.InlineAfterVtable;
        numVtableOff = foundVtbl;
        ifaceHeaderBase = foundBase;
        return true;
    }

    private static bool VerifyAllCovarianceProbeCases(in ArrayCovarianceProbeResult c, in CovarianceProbeTokens t)
    {
        bool ok = VerifyArrayCovarianceProbe(c, t.StrArr, t.Str)
            && !VerifyArrayCovarianceProbe(c, t.StrArr, t.Base)
            && VerifyArrayCovarianceProbe(c, t.BaseArr, t.Derived)
            && !VerifyArrayCovarianceProbe(c, t.DerivedArr, t.Base)
            && !VerifyArrayCovarianceProbe(c, t.DerivedArr, t.Sealed)
            && VerifyArrayCovarianceProbe(c, t.ObjArr, t.Str)
            && VerifyArrayCovarianceProbe(c, t.ObjArr, t.Derived)
            && VerifyArrayCovarianceProbe(c, t.I1Arr, t.Impl1)
            && VerifyArrayCovarianceProbe(c, t.I1Arr, t.Impl2)
            && VerifyArrayCovarianceProbe(c, t.I1Arr, t.Impl2Virt)
            && !VerifyArrayCovarianceProbe(c, t.I1Arr, t.Base);
        if (!ok)
            return false;

        return VerifyArrayCovarianceProbe(c, t.I2Arr, t.Impl2)
            && VerifyArrayCovarianceProbe(c, t.I2Arr, t.Impl2Virt)
            && !VerifyArrayCovarianceProbe(c, t.I2Arr, t.Impl1)
            && !VerifyArrayCovarianceProbe(c, t.I3Arr, t.Impl2)
            && !VerifyArrayCovarianceProbe(c, t.IntArr, t.BoxedInt)
            && !VerifyArrayCovarianceProbe(c, t.EnumArr, t.BoxedEnum)
            && !VerifyArrayCovarianceProbe(c, t.Base, t.Base)
            && VerifyArrayCovarianceProbe(c, t.ObjArrArr, t.StrArr)
            && !VerifyArrayCovarianceProbe(c, t.ObjArrArr, t.IntArr)
            && VerifyArrayCovarianceProbe(c, t.BaseArrArr, t.DerivedArr)
            && !VerifyArrayCovarianceProbe(c, t.DerivedArrArr, t.BaseArr)
            && VerifyArrayCovarianceProbe(c, t.ArrayArr, t.StrArr)
            && !VerifyArrayCovarianceProbe(c, t.ArrayArr, t.Base)
            && VerifyArrayCovarianceProbe(c, t.ValueTypeArr, t.BoxedInt)
            && !VerifyArrayCovarianceProbe(c, t.ValueTypeArr, t.Str)
            && VerifyArrayCovarianceProbe(c, t.EnumTypeArr, t.BoxedEnum)
            && !VerifyArrayCovarianceProbe(c, t.EnumTypeArr, t.BoxedInt);
    }

    private static bool IsPlausibleAdjacentPtr(nint ptr, nint mt)
    {
        if (ptr == 0 || ((nuint)ptr & ((nuint)IntPtr.Size - 1)) != 0)
            return false;
        nuint a = (nuint)ptr;
        nuint b = (nuint)mt;
        nuint diff = a >= b ? a - b : b - a;
        return diff < (64u * 1024u * 1024u);
    }

    private static bool MatchesInterfaceList(nint* list, int count, nint a, nint b)
        => count == 1
            ? list[0] == a
            : count == 2 && ((list[0] == a && list[1] == b) || (list[0] == b && list[1] == a));

    private static bool IsArrayMethodTable(in ArrayCovarianceProbeResult p, nint mt)
        => p.ArrayFlagsMask != 0
            ? (*(uint*)(mt + p.ArrayFlagsOffset) & p.ArrayFlagsMask) != 0
            : *(nint*)(mt + p.ParentTypeOffset) == p.ArrayBaseToken;

    private static bool VerifyArrayCovarianceProbe(in ArrayCovarianceProbeResult p, nint arrMt, nint valMt)
    {
        if (arrMt == p.ObjectArrayToken)
            return true;
        if (!IsArrayMethodTable(p, arrMt))
            return false;

        nint elemMt = *(nint*)(arrMt + p.ArrayElementTypeOffset);
        if (elemMt == 0)
            return false;
        if (elemMt == p.ObjectToken)
            return true;

        if (!(p.ArrayFlagsMask != 0 && IsArrayMethodTable(p, elemMt)))
        {
            nint elemParent = *(nint*)(elemMt + p.ParentTypeOffset);
            if (elemParent == p.EnumToken || (elemParent == p.ValueTypeToken && elemMt != p.EnumToken))
                return false;
        }

        nint curValMt = valMt;
        nint curElemMt = elemMt;
        for (int depth = 0; depth < 8; depth++)
        {
            if (curValMt == curElemMt)
                return true;

            // Walk superclass chain (on NativeAOT, array MTs share +ParentTypeOffset with ElementType; their superclass is System.Array)
            if (p.ArrayFlagsMask != 0 && IsArrayMethodTable(p, curValMt))
            {
                if (curElemMt == p.ArrayBaseToken)
                    return true;
            }
            else
            {
                nint walk = *(nint*)(curValMt + p.ParentTypeOffset);
                while (walk != 0)
                {
                    if (walk == curElemMt)
                        return true;
                    walk = *(nint*)(walk + p.ParentTypeOffset);
                }
            }

            // Scan interface map
            ushort numIfaces = *(ushort*)(curValMt + p.NumInterfacesOffset);
            if (numIfaces > 0)
            {
                nint* map = p.InterfaceMode == InterfaceMapLayoutMode.IndirectPointer
                    ? *(nint**)(curValMt + p.InterfaceMapPtrOffset)
                    : (nint*)(curValMt + p.InterfaceMapHeaderBase + *(ushort*)(curValMt + p.NumVtableSlotsOffset) * IntPtr.Size);
                if (map is not null)
                {
                    for (int i = 0; i < numIfaces; i++)
                    {
                        if (map[i] == curElemMt)
                            return true;
                    }
                }
            }

            // Recursive single-dim reference-array covariance (e.g. Dog[] -> Animal[], string[] -> object[])
            if (!IsArrayMethodTable(p, curElemMt) || !IsArrayMethodTable(p, curValMt))
                return false;

            curElemMt = *(nint*)(curElemMt + p.ArrayElementTypeOffset);
            curValMt = *(nint*)(curValMt + p.ArrayElementTypeOffset);
            if (curElemMt == 0 || curValMt == 0)
                return false;

            if (!(p.ArrayFlagsMask != 0 && IsArrayMethodTable(p, curValMt)))
            {
                nint vp = *(nint*)(curValMt + p.ParentTypeOffset);
                if (vp == p.EnumToken || (vp == p.ValueTypeToken && curValMt != p.EnumToken))
                    return false;
            }

            if (curElemMt == p.ObjectToken)
                return true;
        }
        return false;
    }
#else
    private static nint ProbeWriteBarrierPointer(int objectDataOffset) => 0;

    private static ArrayCovarianceProbeResult ProbeArrayCovarianceLayout(int objectDataOffset, TypeTokenProbeResult typeProbe) => default;
#endif
}
