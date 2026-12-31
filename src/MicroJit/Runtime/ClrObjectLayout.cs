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
/// and <c>T[]</c>). All offsets are dynamically measured and cross-verified against live instances once at startup
/// with zero hardcoded CLR internal constants.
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

    private static readonly int s_objectDataOffset = MeasureObjectDataOffset();
    private static readonly (int LengthOffset, int FirstCharOffset) s_stringLayout = MeasureStringLayout(s_objectDataOffset);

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
    /// Gets the cached, runtime-verified layout of a single-dimensional <typeparamref name="T"/> array (<c>T[]</c>)
    /// with zero reflection and zero hardcoded CLR constants.
    /// </summary>
    /// <typeparam name="T">The array element type (primitive, enum, struct, class, string, or interface).</typeparam>
    /// <returns>The verified <see cref="ClrArrayLayout"/> for <typeparamref name="T"/> arrays.</returns>
    public static ClrArrayLayout GetArrayLayout<T>() => ArrayLayoutCache<T>.Layout;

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
}
