using System.Runtime.InteropServices;
using MicroJit.Backends;
using MicroJit.Ir;

namespace MicroJit.Runtime;

/// <summary>
/// Delegate signature for safe managed host helpers invoked from compiled or interpreted code.
/// </summary>
/// <param name="host">The per-call <see cref="ExecutionHost"/> providing access to the <see cref="HandleTable"/>.</param>
/// <param name="args">
/// Read-only span of raw 64-bit argument representations in declaration order.
/// Convert <see cref="IrType.F64"/> values with <see cref="BitConverter.Int64BitsToDouble"/> and
/// <see cref="BitConverter.DoubleToInt64Bits"/>.
/// </param>
/// <returns>The raw 64-bit scalar return value (ignored for <see cref="IrType.Void"/> helpers).</returns>
public delegate long HostHelperDelegate(ExecutionHost host, ReadOnlySpan<long> args);

internal sealed record RegisteredHelper(
    IrFunctionSignature Signature,
    HostHelperDelegate Callback,
    nint UnmanagedPtr = 0);

/// <summary>
/// Registry of safe managed C# callbacks and direct unmanaged function pointers that compiled modules can call.
/// </summary>
/// <remarks>
/// Uses a single static <c>[UnmanagedCallersOnly]</c> trampoline for managed delegates (100% NativeAOT-compatible),
/// and emits direct native C-ABI register calls for helpers registered via <c>RegisterUnmanaged*</c>.
/// Helper registration order and signatures must match the <see cref="IrModuleBuilder.DeclareHelper"/> calls in the module;
/// <see cref="JitCompiler.Compile(IrModule, HostHelperRegistry?, CompilationOptions)"/> validates both counts and signatures before emitting machine code.
/// </remarks>
public sealed unsafe class HostHelperRegistry
{
    private readonly List<RegisteredHelper> _helpers = new();
    private volatile bool _sealed;

    /// <summary>
    /// Gets the number of helpers registered in this registry.
    /// </summary>
    public int Count => _helpers.Count;

    /// <summary>
    /// Gets a value indicating whether this registry has been sealed via <see cref="Seal"/> and is immutable.
    /// </summary>
    public bool IsSealed => _sealed;

    /// <summary>
    /// Seals this registry so no additional helpers can be registered, making it safe to share as a
    /// process-wide singleton across concurrent <see cref="JitCompiler.Compile(IrModule, HostHelperRegistry?, CompilationOptions)"/> calls.
    /// </summary>
    public void Seal() => _sealed = true;

    internal IrFunctionSignature GetSignature(int index) => _helpers[index].Signature;

    internal nint GetUnmanagedPointer(int index) => (uint)index < (uint)_helpers.Count ? _helpers[index].UnmanagedPtr : 0;

    internal bool HasAnyManagedHelpers
    {
        get
        {
            for (int i = 0; i < _helpers.Count; i++)
            {
                if (_helpers[i].UnmanagedPtr == 0)
                    return true;
            }
            return false;
        }
    }

    internal nint[]? TryGetUnmanagedPointers()
    {
        bool any = false;
        for (int i = 0; i < _helpers.Count; i++)
        {
            if (_helpers[i].UnmanagedPtr != 0)
            {
                any = true;
                break;
            }
        }
        if (!any) return null;
        var ptrs = new nint[_helpers.Count];
        for (int i = 0; i < _helpers.Count; i++)
            ptrs[i] = _helpers[i].UnmanagedPtr;
        return ptrs;
    }

    /// <summary>
    /// Registers a managed helper callback with an explicit IR signature.
    /// </summary>
    /// <param name="signature">The IR parameter and return types expected by callers.</param>
    /// <param name="callback">The managed callback invoked when compiled code calls this helper.</param>
    /// <returns>The assigned <see cref="HelperId"/> corresponding to its zero-based registration index.</returns>
    public HelperId Register(IrFunctionSignature signature, HostHelperDelegate callback)
    {
        if (_sealed)
            throw new InvalidOperationException("Cannot register helpers on a sealed HostHelperRegistry.");
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(callback);
#else
        NetStandardPolyfills.ThrowIfNull(signature, nameof(signature));
        NetStandardPolyfills.ThrowIfNull(callback, nameof(callback));
#endif
        int id = _helpers.Count;
        _helpers.Add(new RegisteredHelper(signature, callback));
        return new HelperId(id);
    }

    /// <summary>
    /// Registers a unary <see cref="float"/> helper (<c>F32 -&gt; F32</c>), handling bit conversion automatically.
    /// </summary>
    /// <param name="fn">The managed function to invoke.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterF32(Func<float, float> fn)
        => Register(new IrFunctionSignature(IrType.F32, IrType.F32),
            (_, args) => (uint)BitConverter.SingleToInt32Bits(fn(BitConverter.Int32BitsToSingle((int)args[0]))));

    /// <summary>
    /// Registers a binary <see cref="float"/> helper (<c>(F32, F32) -&gt; F32</c>), handling bit conversion automatically.
    /// </summary>
    /// <param name="fn">The managed function to invoke.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterF32(Func<float, float, float> fn)
        => Register(new IrFunctionSignature(IrType.F32, IrType.F32, IrType.F32),
            (_, args) => (uint)BitConverter.SingleToInt32Bits(fn(
                BitConverter.Int32BitsToSingle((int)args[0]),
                BitConverter.Int32BitsToSingle((int)args[1]))));

    /// <summary>
    /// Registers a unary <see cref="double"/> helper (<c>F64 -&gt; F64</c>), handling bit conversion automatically.
    /// </summary>
    /// <param name="fn">The managed function to invoke.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterF64(Func<double, double> fn)
        => Register(new IrFunctionSignature(IrType.F64, IrType.F64),
            (_, args) => BitConverter.DoubleToInt64Bits(fn(BitConverter.Int64BitsToDouble(args[0]))));

    /// <summary>
    /// Registers a binary <see cref="double"/> helper (<c>(F64, F64) -&gt; F64</c>), handling bit conversion automatically.
    /// </summary>
    /// <param name="fn">The managed function to invoke.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterF64(Func<double, double, double> fn)
        => Register(new IrFunctionSignature(IrType.F64, IrType.F64, IrType.F64),
            (_, args) => BitConverter.DoubleToInt64Bits(fn(
                BitConverter.Int64BitsToDouble(args[0]),
                BitConverter.Int64BitsToDouble(args[1]))));

    /// <summary>
    /// Registers a unary 64-bit integer helper (<c>I64 -&gt; I64</c>).
    /// </summary>
    /// <param name="fn">The managed function to invoke.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterI64(Func<long, long> fn)
        => Register(new IrFunctionSignature(IrType.I64, IrType.I64),
            (_, args) => fn(args[0]));

    /// <summary>
    /// Registers a unary 32-bit integer helper (<c>I32 -&gt; I32</c>).
    /// </summary>
    /// <param name="fn">The managed function to invoke.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterI32(Func<int, int> fn)
        => Register(new IrFunctionSignature(IrType.I32, IrType.I32),
            (_, args) => fn((int)args[0]));

    /// <summary>
    /// Registers a direct native C-ABI function pointer (such as a <c>[UnmanagedCallersOnly]</c> method or native C symbol)
    /// that native x64 and ARM64 backends call directly in hardware registers without <c>DispatchUserHelper</c> marshaling,
    /// accompanied by a fallback <see cref="HostHelperDelegate"/> for the reference interpreter and WebAssembly backends.
    /// </summary>
    /// <param name="signature">The IR parameter and return types expected by callers (up to 4 parameters for direct native C-ABI calls).</param>
    /// <param name="unmanagedFunctionPointer">Non-zero native C-ABI function pointer matching <paramref name="signature"/>.</param>
    /// <param name="fallback">Fallback delegate used when executing on <see cref="JitBackendKind.Interpreter"/> or WebAssembly.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterUnmanaged(IrFunctionSignature signature, nint unmanagedFunctionPointer, HostHelperDelegate fallback)
    {
        if (_sealed)
            throw new InvalidOperationException("Cannot register helpers on a sealed HostHelperRegistry.");
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(fallback);
#else
        NetStandardPolyfills.ThrowIfNull(signature, nameof(signature));
        NetStandardPolyfills.ThrowIfNull(fallback, nameof(fallback));
#endif
        if (unmanagedFunctionPointer == 0)
            throw new ArgumentOutOfRangeException(nameof(unmanagedFunctionPointer), "Unmanaged function pointer cannot be zero.");
        if (signature.Parameters.Length > 4)
            throw new ArgumentException("Direct unmanaged C-ABI helpers support at most 4 scalar parameters.", nameof(signature));

        int id = _helpers.Count;
        _helpers.Add(new RegisteredHelper(signature, fallback, unmanagedFunctionPointer));
        return new HelperId(id);
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Registers a direct native C-ABI function pointer (such as a <c>[UnmanagedCallersOnly]</c> method or native C symbol)
    /// with an automatically synthesized NativeAOT-safe interpreter/Wasm fallback.
    /// </summary>
    /// <param name="signature">The IR signature (at most 4 parameters).</param>
    /// <param name="unmanagedFunctionPointer">Non-zero native C-ABI function pointer matching <paramref name="signature"/>.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterUnmanaged(IrFunctionSignature signature, nint unmanagedFunctionPointer)
    {
        ArgumentNullException.ThrowIfNull(signature);
        if (unmanagedFunctionPointer == 0)
            throw new ArgumentOutOfRangeException(nameof(unmanagedFunctionPointer), "Unmanaged function pointer cannot be zero.");
        if (signature.Parameters.Length > 4)
            throw new ArgumentException("Direct unmanaged C-ABI helpers support at most 4 scalar parameters.", nameof(signature));

        return RegisterUnmanaged(signature, unmanagedFunctionPointer, BuildUnmanagedFallback(signature, unmanagedFunctionPointer));
    }

    private static HostHelperDelegate BuildUnmanagedFallback(IrFunctionSignature sig, nint ptr)
    {
        // Fast pre-specialized AOT-safe native C-ABI dispatchers for common homogeneous & mixed signatures
        return (_, args) => InvokeNativeBySignature(sig, ptr, args);
    }

    private static long InvokeNativeBySignature(IrFunctionSignature sig, nint ptr, ReadOnlySpan<long> args)
    {
        long a0 = args.Length > 0 ? args[0] : 0;
        long a1 = args.Length > 1 ? args[1] : 0;
        long a2 = args.Length > 2 ? args[2] : 0;
        long a3 = args.Length > 3 ? args[3] : 0;

        var ps = sig.Parameters;
        int k0 = ps.Length > 0 ? ClassifyAbiParam(ps[0]) : 0;
        int k1 = ps.Length > 1 ? ClassifyAbiParam(ps[1]) : 0;
        int k2 = ps.Length > 2 ? ClassifyAbiParam(ps[2]) : 0;
        int k3 = ps.Length > 3 ? ClassifyAbiParam(ps[3]) : 0;
        int code = k0 + k1 * 3 + k2 * 9 + k3 * 27;

        double d0 = BitConverter.Int64BitsToDouble(a0);
        double d1 = BitConverter.Int64BitsToDouble(a1);
        double d2 = BitConverter.Int64BitsToDouble(a2);
        double d3 = BitConverter.Int64BitsToDouble(a3);
        float f0 = BitConverter.Int32BitsToSingle((int)a0);
        float f1 = BitConverter.Int32BitsToSingle((int)a1);
        float f2 = BitConverter.Int32BitsToSingle((int)a2);
        float f3 = BitConverter.Int32BitsToSingle((int)a3);

        switch (sig.ReturnType)
        {
            case IrType.Void:
                _ = InvokeNativeRetI64(code, ptr, a0, a1, a2, a3, d0, d1, d2, d3, f0, f1, f2, f3);
                return 0;
            case IrType.I32:
                return (int)InvokeNativeRetI64(code, ptr, a0, a1, a2, a3, d0, d1, d2, d3, f0, f1, f2, f3);
            case IrType.I64:
                return InvokeNativeRetI64(code, ptr, a0, a1, a2, a3, d0, d1, d2, d3, f0, f1, f2, f3);
            case IrType.F64:
                return BitConverter.DoubleToInt64Bits(InvokeNativeRetF64(code, ptr, a0, a1, a2, a3, d0, d1, d2, d3, f0, f1, f2, f3));
            case IrType.F32:
                return (uint)BitConverter.SingleToInt32Bits(InvokeNativeRetF32(code, ptr, a0, a1, a2, a3, d0, d1, d2, d3, f0, f1, f2, f3));
            default:
                return 0;
        }
    }

    private static int ClassifyAbiParam(IrType t) => t switch
    {
        IrType.F64 => 1,
        IrType.F32 => 2,
        _ => 0,
    };

    private static long InvokeNativeRetI64(int code, nint p, long i0, long i1, long i2, long i3, double d0, double d1, double d2, double d3, float f0, float f1, float f2, float f3) => code switch
    {
        0 => ((delegate* unmanaged<long, long, long, long, long>)p)(i0, i1, i2, i3),
        1 => ((delegate* unmanaged<double, long, long, long, long>)p)(d0, i1, i2, i3),
        2 => ((delegate* unmanaged<float, long, long, long, long>)p)(f0, i1, i2, i3),
        3 => ((delegate* unmanaged<long, double, long, long, long>)p)(i0, d1, i2, i3),
        4 => ((delegate* unmanaged<double, double, long, long, long>)p)(d0, d1, i2, i3),
        5 => ((delegate* unmanaged<float, double, long, long, long>)p)(f0, d1, i2, i3),
        6 => ((delegate* unmanaged<long, float, long, long, long>)p)(i0, f1, i2, i3),
        7 => ((delegate* unmanaged<double, float, long, long, long>)p)(d0, f1, i2, i3),
        8 => ((delegate* unmanaged<float, float, long, long, long>)p)(f0, f1, i2, i3),
        9 => ((delegate* unmanaged<long, long, double, long, long>)p)(i0, i1, d2, i3),
        10 => ((delegate* unmanaged<double, long, double, long, long>)p)(d0, i1, d2, i3),
        11 => ((delegate* unmanaged<float, long, double, long, long>)p)(f0, i1, d2, i3),
        12 => ((delegate* unmanaged<long, double, double, long, long>)p)(i0, d1, d2, i3),
        13 => ((delegate* unmanaged<double, double, double, long, long>)p)(d0, d1, d2, i3),
        14 => ((delegate* unmanaged<float, double, double, long, long>)p)(f0, d1, d2, i3),
        15 => ((delegate* unmanaged<long, float, double, long, long>)p)(i0, f1, d2, i3),
        16 => ((delegate* unmanaged<double, float, double, long, long>)p)(d0, f1, d2, i3),
        17 => ((delegate* unmanaged<float, float, double, long, long>)p)(f0, f1, d2, i3),
        18 => ((delegate* unmanaged<long, long, float, long, long>)p)(i0, i1, f2, i3),
        19 => ((delegate* unmanaged<double, long, float, long, long>)p)(d0, i1, f2, i3),
        20 => ((delegate* unmanaged<float, long, float, long, long>)p)(f0, i1, f2, i3),
        21 => ((delegate* unmanaged<long, double, float, long, long>)p)(i0, d1, f2, i3),
        22 => ((delegate* unmanaged<double, double, float, long, long>)p)(d0, d1, f2, i3),
        23 => ((delegate* unmanaged<float, double, float, long, long>)p)(f0, d1, f2, i3),
        24 => ((delegate* unmanaged<long, float, float, long, long>)p)(i0, f1, f2, i3),
        25 => ((delegate* unmanaged<double, float, float, long, long>)p)(d0, f1, f2, i3),
        26 => ((delegate* unmanaged<float, float, float, long, long>)p)(f0, f1, f2, i3),
        27 => ((delegate* unmanaged<long, long, long, double, long>)p)(i0, i1, i2, d3),
        28 => ((delegate* unmanaged<double, long, long, double, long>)p)(d0, i1, i2, d3),
        29 => ((delegate* unmanaged<float, long, long, double, long>)p)(f0, i1, i2, d3),
        30 => ((delegate* unmanaged<long, double, long, double, long>)p)(i0, d1, i2, d3),
        31 => ((delegate* unmanaged<double, double, long, double, long>)p)(d0, d1, i2, d3),
        32 => ((delegate* unmanaged<float, double, long, double, long>)p)(f0, d1, i2, d3),
        33 => ((delegate* unmanaged<long, float, long, double, long>)p)(i0, f1, i2, d3),
        34 => ((delegate* unmanaged<double, float, long, double, long>)p)(d0, f1, i2, d3),
        35 => ((delegate* unmanaged<float, float, long, double, long>)p)(f0, f1, i2, d3),
        36 => ((delegate* unmanaged<long, long, double, double, long>)p)(i0, i1, d2, d3),
        37 => ((delegate* unmanaged<double, long, double, double, long>)p)(d0, i1, d2, d3),
        38 => ((delegate* unmanaged<float, long, double, double, long>)p)(f0, i1, d2, d3),
        39 => ((delegate* unmanaged<long, double, double, double, long>)p)(i0, d1, d2, d3),
        40 => ((delegate* unmanaged<double, double, double, double, long>)p)(d0, d1, d2, d3),
        41 => ((delegate* unmanaged<float, double, double, double, long>)p)(f0, d1, d2, d3),
        42 => ((delegate* unmanaged<long, float, double, double, long>)p)(i0, f1, d2, d3),
        43 => ((delegate* unmanaged<double, float, double, double, long>)p)(d0, f1, d2, d3),
        44 => ((delegate* unmanaged<float, float, double, double, long>)p)(f0, f1, d2, d3),
        45 => ((delegate* unmanaged<long, long, float, double, long>)p)(i0, i1, f2, d3),
        46 => ((delegate* unmanaged<double, long, float, double, long>)p)(d0, i1, f2, d3),
        47 => ((delegate* unmanaged<float, long, float, double, long>)p)(f0, i1, f2, d3),
        48 => ((delegate* unmanaged<long, double, float, double, long>)p)(i0, d1, f2, d3),
        49 => ((delegate* unmanaged<double, double, float, double, long>)p)(d0, d1, f2, d3),
        50 => ((delegate* unmanaged<float, double, float, double, long>)p)(f0, d1, f2, d3),
        51 => ((delegate* unmanaged<long, float, float, double, long>)p)(i0, f1, f2, d3),
        52 => ((delegate* unmanaged<double, float, float, double, long>)p)(d0, f1, f2, d3),
        53 => ((delegate* unmanaged<float, float, float, double, long>)p)(f0, f1, f2, d3),
        54 => ((delegate* unmanaged<long, long, long, float, long>)p)(i0, i1, i2, f3),
        55 => ((delegate* unmanaged<double, long, long, float, long>)p)(d0, i1, i2, f3),
        56 => ((delegate* unmanaged<float, long, long, float, long>)p)(f0, i1, i2, f3),
        57 => ((delegate* unmanaged<long, double, long, float, long>)p)(i0, d1, i2, f3),
        58 => ((delegate* unmanaged<double, double, long, float, long>)p)(d0, d1, i2, f3),
        59 => ((delegate* unmanaged<float, double, long, float, long>)p)(f0, d1, i2, f3),
        60 => ((delegate* unmanaged<long, float, long, float, long>)p)(i0, f1, i2, f3),
        61 => ((delegate* unmanaged<double, float, long, float, long>)p)(d0, f1, i2, f3),
        62 => ((delegate* unmanaged<float, float, long, float, long>)p)(f0, f1, i2, f3),
        63 => ((delegate* unmanaged<long, long, double, float, long>)p)(i0, i1, d2, f3),
        64 => ((delegate* unmanaged<double, long, double, float, long>)p)(d0, i1, d2, f3),
        65 => ((delegate* unmanaged<float, long, double, float, long>)p)(f0, i1, d2, f3),
        66 => ((delegate* unmanaged<long, double, double, float, long>)p)(i0, d1, d2, f3),
        67 => ((delegate* unmanaged<double, double, double, float, long>)p)(d0, d1, d2, f3),
        68 => ((delegate* unmanaged<float, double, double, float, long>)p)(f0, d1, d2, f3),
        69 => ((delegate* unmanaged<long, float, double, float, long>)p)(i0, f1, d2, f3),
        70 => ((delegate* unmanaged<double, float, double, float, long>)p)(d0, f1, d2, f3),
        71 => ((delegate* unmanaged<float, float, double, float, long>)p)(f0, f1, d2, f3),
        72 => ((delegate* unmanaged<long, long, float, float, long>)p)(i0, i1, f2, f3),
        73 => ((delegate* unmanaged<double, long, float, float, long>)p)(d0, i1, f2, f3),
        74 => ((delegate* unmanaged<float, long, float, float, long>)p)(f0, i1, f2, f3),
        75 => ((delegate* unmanaged<long, double, float, float, long>)p)(i0, d1, f2, f3),
        76 => ((delegate* unmanaged<double, double, float, float, long>)p)(d0, d1, f2, f3),
        77 => ((delegate* unmanaged<float, double, float, float, long>)p)(f0, d1, f2, f3),
        78 => ((delegate* unmanaged<long, float, float, float, long>)p)(i0, f1, f2, f3),
        79 => ((delegate* unmanaged<double, float, float, float, long>)p)(d0, f1, f2, f3),
        _ => ((delegate* unmanaged<float, float, float, float, long>)p)(f0, f1, f2, f3),
    };

    private static double InvokeNativeRetF64(int code, nint p, long i0, long i1, long i2, long i3, double d0, double d1, double d2, double d3, float f0, float f1, float f2, float f3) => code switch
    {
        0 => ((delegate* unmanaged<long, long, long, long, double>)p)(i0, i1, i2, i3),
        1 => ((delegate* unmanaged<double, long, long, long, double>)p)(d0, i1, i2, i3),
        2 => ((delegate* unmanaged<float, long, long, long, double>)p)(f0, i1, i2, i3),
        3 => ((delegate* unmanaged<long, double, long, long, double>)p)(i0, d1, i2, i3),
        4 => ((delegate* unmanaged<double, double, long, long, double>)p)(d0, d1, i2, i3),
        5 => ((delegate* unmanaged<float, double, long, long, double>)p)(f0, d1, i2, i3),
        6 => ((delegate* unmanaged<long, float, long, long, double>)p)(i0, f1, i2, i3),
        7 => ((delegate* unmanaged<double, float, long, long, double>)p)(d0, f1, i2, i3),
        8 => ((delegate* unmanaged<float, float, long, long, double>)p)(f0, f1, i2, i3),
        9 => ((delegate* unmanaged<long, long, double, long, double>)p)(i0, i1, d2, i3),
        10 => ((delegate* unmanaged<double, long, double, long, double>)p)(d0, i1, d2, i3),
        11 => ((delegate* unmanaged<float, long, double, long, double>)p)(f0, i1, d2, i3),
        12 => ((delegate* unmanaged<long, double, double, long, double>)p)(i0, d1, d2, i3),
        13 => ((delegate* unmanaged<double, double, double, long, double>)p)(d0, d1, d2, i3),
        14 => ((delegate* unmanaged<float, double, double, long, double>)p)(f0, d1, d2, i3),
        15 => ((delegate* unmanaged<long, float, double, long, double>)p)(i0, f1, d2, i3),
        16 => ((delegate* unmanaged<double, float, double, long, double>)p)(d0, f1, d2, i3),
        17 => ((delegate* unmanaged<float, float, double, long, double>)p)(f0, f1, d2, i3),
        18 => ((delegate* unmanaged<long, long, float, long, double>)p)(i0, i1, f2, i3),
        19 => ((delegate* unmanaged<double, long, float, long, double>)p)(d0, i1, f2, i3),
        20 => ((delegate* unmanaged<float, long, float, long, double>)p)(f0, i1, f2, i3),
        21 => ((delegate* unmanaged<long, double, float, long, double>)p)(i0, d1, f2, i3),
        22 => ((delegate* unmanaged<double, double, float, long, double>)p)(d0, d1, f2, i3),
        23 => ((delegate* unmanaged<float, double, float, long, double>)p)(f0, d1, f2, i3),
        24 => ((delegate* unmanaged<long, float, float, long, double>)p)(i0, f1, f2, i3),
        25 => ((delegate* unmanaged<double, float, float, long, double>)p)(d0, f1, f2, i3),
        26 => ((delegate* unmanaged<float, float, float, long, double>)p)(f0, f1, f2, i3),
        27 => ((delegate* unmanaged<long, long, long, double, double>)p)(i0, i1, i2, d3),
        28 => ((delegate* unmanaged<double, long, long, double, double>)p)(d0, i1, i2, d3),
        29 => ((delegate* unmanaged<float, long, long, double, double>)p)(f0, i1, i2, d3),
        30 => ((delegate* unmanaged<long, double, long, double, double>)p)(i0, d1, i2, d3),
        31 => ((delegate* unmanaged<double, double, long, double, double>)p)(d0, d1, i2, d3),
        32 => ((delegate* unmanaged<float, double, long, double, double>)p)(f0, d1, i2, d3),
        33 => ((delegate* unmanaged<long, float, long, double, double>)p)(i0, f1, i2, d3),
        34 => ((delegate* unmanaged<double, float, long, double, double>)p)(d0, f1, i2, d3),
        35 => ((delegate* unmanaged<float, float, long, double, double>)p)(f0, f1, i2, d3),
        36 => ((delegate* unmanaged<long, long, double, double, double>)p)(i0, i1, d2, d3),
        37 => ((delegate* unmanaged<double, long, double, double, double>)p)(d0, i1, d2, d3),
        38 => ((delegate* unmanaged<float, long, double, double, double>)p)(f0, i1, d2, d3),
        39 => ((delegate* unmanaged<long, double, double, double, double>)p)(i0, d1, d2, d3),
        40 => ((delegate* unmanaged<double, double, double, double, double>)p)(d0, d1, d2, d3),
        41 => ((delegate* unmanaged<float, double, double, double, double>)p)(f0, d1, d2, d3),
        42 => ((delegate* unmanaged<long, float, double, double, double>)p)(i0, f1, d2, d3),
        43 => ((delegate* unmanaged<double, float, double, double, double>)p)(d0, f1, d2, d3),
        44 => ((delegate* unmanaged<float, float, double, double, double>)p)(f0, f1, d2, d3),
        45 => ((delegate* unmanaged<long, long, float, double, double>)p)(i0, i1, f2, d3),
        46 => ((delegate* unmanaged<double, long, float, double, double>)p)(d0, i1, f2, d3),
        47 => ((delegate* unmanaged<float, long, float, double, double>)p)(f0, i1, f2, d3),
        48 => ((delegate* unmanaged<long, double, float, double, double>)p)(i0, d1, f2, d3),
        49 => ((delegate* unmanaged<double, double, float, double, double>)p)(d0, d1, f2, d3),
        50 => ((delegate* unmanaged<float, double, float, double, double>)p)(f0, d1, f2, d3),
        51 => ((delegate* unmanaged<long, float, float, double, double>)p)(i0, f1, f2, d3),
        52 => ((delegate* unmanaged<double, float, float, double, double>)p)(d0, f1, f2, d3),
        53 => ((delegate* unmanaged<float, float, float, double, double>)p)(f0, f1, f2, d3),
        54 => ((delegate* unmanaged<long, long, long, float, double>)p)(i0, i1, i2, f3),
        55 => ((delegate* unmanaged<double, long, long, float, double>)p)(d0, i1, i2, f3),
        56 => ((delegate* unmanaged<float, long, long, float, double>)p)(f0, i1, i2, f3),
        57 => ((delegate* unmanaged<long, double, long, float, double>)p)(i0, d1, i2, f3),
        58 => ((delegate* unmanaged<double, double, long, float, double>)p)(d0, d1, i2, f3),
        59 => ((delegate* unmanaged<float, double, long, float, double>)p)(f0, d1, i2, f3),
        60 => ((delegate* unmanaged<long, float, long, float, double>)p)(i0, f1, i2, f3),
        61 => ((delegate* unmanaged<double, float, long, float, double>)p)(d0, f1, i2, f3),
        62 => ((delegate* unmanaged<float, float, long, float, double>)p)(f0, f1, i2, f3),
        63 => ((delegate* unmanaged<long, long, double, float, double>)p)(i0, i1, d2, f3),
        64 => ((delegate* unmanaged<double, long, double, float, double>)p)(d0, i1, d2, f3),
        65 => ((delegate* unmanaged<float, long, double, float, double>)p)(f0, i1, d2, f3),
        66 => ((delegate* unmanaged<long, double, double, float, double>)p)(i0, d1, d2, f3),
        67 => ((delegate* unmanaged<double, double, double, float, double>)p)(d0, d1, d2, f3),
        68 => ((delegate* unmanaged<float, double, double, float, double>)p)(f0, d1, d2, f3),
        69 => ((delegate* unmanaged<long, float, double, float, double>)p)(i0, f1, d2, f3),
        70 => ((delegate* unmanaged<double, float, double, float, double>)p)(d0, f1, d2, f3),
        71 => ((delegate* unmanaged<float, float, double, float, double>)p)(f0, f1, d2, f3),
        72 => ((delegate* unmanaged<long, long, float, float, double>)p)(i0, i1, f2, f3),
        73 => ((delegate* unmanaged<double, long, float, float, double>)p)(d0, i1, f2, f3),
        74 => ((delegate* unmanaged<float, long, float, float, double>)p)(f0, i1, f2, f3),
        75 => ((delegate* unmanaged<long, double, float, float, double>)p)(i0, d1, f2, f3),
        76 => ((delegate* unmanaged<double, double, float, float, double>)p)(d0, d1, f2, f3),
        77 => ((delegate* unmanaged<float, double, float, float, double>)p)(f0, d1, f2, f3),
        78 => ((delegate* unmanaged<long, float, float, float, double>)p)(i0, f1, f2, f3),
        79 => ((delegate* unmanaged<double, float, float, float, double>)p)(d0, f1, f2, f3),
        _ => ((delegate* unmanaged<float, float, float, float, double>)p)(f0, f1, f2, f3),
    };

    private static float InvokeNativeRetF32(int code, nint p, long i0, long i1, long i2, long i3, double d0, double d1, double d2, double d3, float f0, float f1, float f2, float f3) => code switch
    {
        0 => ((delegate* unmanaged<long, long, long, long, float>)p)(i0, i1, i2, i3),
        1 => ((delegate* unmanaged<double, long, long, long, float>)p)(d0, i1, i2, i3),
        2 => ((delegate* unmanaged<float, long, long, long, float>)p)(f0, i1, i2, i3),
        3 => ((delegate* unmanaged<long, double, long, long, float>)p)(i0, d1, i2, i3),
        4 => ((delegate* unmanaged<double, double, long, long, float>)p)(d0, d1, i2, i3),
        5 => ((delegate* unmanaged<float, double, long, long, float>)p)(f0, d1, i2, i3),
        6 => ((delegate* unmanaged<long, float, long, long, float>)p)(i0, f1, i2, i3),
        7 => ((delegate* unmanaged<double, float, long, long, float>)p)(d0, f1, i2, i3),
        8 => ((delegate* unmanaged<float, float, long, long, float>)p)(f0, f1, i2, i3),
        9 => ((delegate* unmanaged<long, long, double, long, float>)p)(i0, i1, d2, i3),
        10 => ((delegate* unmanaged<double, long, double, long, float>)p)(d0, i1, d2, i3),
        11 => ((delegate* unmanaged<float, long, double, long, float>)p)(f0, i1, d2, i3),
        12 => ((delegate* unmanaged<long, double, double, long, float>)p)(i0, d1, d2, i3),
        13 => ((delegate* unmanaged<double, double, double, long, float>)p)(d0, d1, d2, i3),
        14 => ((delegate* unmanaged<float, double, double, long, float>)p)(f0, d1, d2, i3),
        15 => ((delegate* unmanaged<long, float, double, long, float>)p)(i0, f1, d2, i3),
        16 => ((delegate* unmanaged<double, float, double, long, float>)p)(d0, f1, d2, i3),
        17 => ((delegate* unmanaged<float, float, double, long, float>)p)(f0, f1, d2, i3),
        18 => ((delegate* unmanaged<long, long, float, long, float>)p)(i0, i1, f2, i3),
        19 => ((delegate* unmanaged<double, long, float, long, float>)p)(d0, i1, f2, i3),
        20 => ((delegate* unmanaged<float, long, float, long, float>)p)(f0, i1, f2, i3),
        21 => ((delegate* unmanaged<long, double, float, long, float>)p)(i0, d1, f2, i3),
        22 => ((delegate* unmanaged<double, double, float, long, float>)p)(d0, d1, f2, i3),
        23 => ((delegate* unmanaged<float, double, float, long, float>)p)(f0, d1, f2, i3),
        24 => ((delegate* unmanaged<long, float, float, long, float>)p)(i0, f1, f2, i3),
        25 => ((delegate* unmanaged<double, float, float, long, float>)p)(d0, f1, f2, i3),
        26 => ((delegate* unmanaged<float, float, float, long, float>)p)(f0, f1, f2, i3),
        27 => ((delegate* unmanaged<long, long, long, double, float>)p)(i0, i1, i2, d3),
        28 => ((delegate* unmanaged<double, long, long, double, float>)p)(d0, i1, i2, d3),
        29 => ((delegate* unmanaged<float, long, long, double, float>)p)(f0, i1, i2, d3),
        30 => ((delegate* unmanaged<long, double, long, double, float>)p)(i0, d1, i2, d3),
        31 => ((delegate* unmanaged<double, double, long, double, float>)p)(d0, d1, i2, d3),
        32 => ((delegate* unmanaged<float, double, long, double, float>)p)(f0, d1, i2, d3),
        33 => ((delegate* unmanaged<long, float, long, double, float>)p)(i0, f1, i2, d3),
        34 => ((delegate* unmanaged<double, float, long, double, float>)p)(d0, f1, i2, d3),
        35 => ((delegate* unmanaged<float, float, long, double, float>)p)(f0, f1, i2, d3),
        36 => ((delegate* unmanaged<long, long, double, double, float>)p)(i0, i1, d2, d3),
        37 => ((delegate* unmanaged<double, long, double, double, float>)p)(d0, i1, d2, d3),
        38 => ((delegate* unmanaged<float, long, double, double, float>)p)(f0, i1, d2, d3),
        39 => ((delegate* unmanaged<long, double, double, double, float>)p)(i0, d1, d2, d3),
        40 => ((delegate* unmanaged<double, double, double, double, float>)p)(d0, d1, d2, d3),
        41 => ((delegate* unmanaged<float, double, double, double, float>)p)(f0, d1, d2, d3),
        42 => ((delegate* unmanaged<long, float, double, double, float>)p)(i0, f1, d2, d3),
        43 => ((delegate* unmanaged<double, float, double, double, float>)p)(d0, f1, d2, d3),
        44 => ((delegate* unmanaged<float, float, double, double, float>)p)(f0, f1, d2, d3),
        45 => ((delegate* unmanaged<long, long, float, double, float>)p)(i0, i1, f2, d3),
        46 => ((delegate* unmanaged<double, long, float, double, float>)p)(d0, i1, f2, d3),
        47 => ((delegate* unmanaged<float, long, float, double, float>)p)(f0, i1, f2, d3),
        48 => ((delegate* unmanaged<long, double, float, double, float>)p)(i0, d1, f2, d3),
        49 => ((delegate* unmanaged<double, double, float, double, float>)p)(d0, d1, f2, d3),
        50 => ((delegate* unmanaged<float, double, float, double, float>)p)(f0, d1, f2, d3),
        51 => ((delegate* unmanaged<long, float, float, double, float>)p)(i0, f1, f2, d3),
        52 => ((delegate* unmanaged<double, float, float, double, float>)p)(d0, f1, f2, d3),
        53 => ((delegate* unmanaged<float, float, float, double, float>)p)(f0, f1, f2, d3),
        54 => ((delegate* unmanaged<long, long, long, float, float>)p)(i0, i1, i2, f3),
        55 => ((delegate* unmanaged<double, long, long, float, float>)p)(d0, i1, i2, f3),
        56 => ((delegate* unmanaged<float, long, long, float, float>)p)(f0, i1, i2, f3),
        57 => ((delegate* unmanaged<long, double, long, float, float>)p)(i0, d1, i2, f3),
        58 => ((delegate* unmanaged<double, double, long, float, float>)p)(d0, d1, i2, f3),
        59 => ((delegate* unmanaged<float, double, long, float, float>)p)(f0, d1, i2, f3),
        60 => ((delegate* unmanaged<long, float, long, float, float>)p)(i0, f1, i2, f3),
        61 => ((delegate* unmanaged<double, float, long, float, float>)p)(d0, f1, i2, f3),
        62 => ((delegate* unmanaged<float, float, long, float, float>)p)(f0, f1, i2, f3),
        63 => ((delegate* unmanaged<long, long, double, float, float>)p)(i0, i1, d2, f3),
        64 => ((delegate* unmanaged<double, long, double, float, float>)p)(d0, i1, d2, f3),
        65 => ((delegate* unmanaged<float, long, double, float, float>)p)(f0, i1, d2, f3),
        66 => ((delegate* unmanaged<long, double, double, float, float>)p)(i0, d1, d2, f3),
        67 => ((delegate* unmanaged<double, double, double, float, float>)p)(d0, d1, d2, f3),
        68 => ((delegate* unmanaged<float, double, double, float, float>)p)(f0, d1, d2, f3),
        69 => ((delegate* unmanaged<long, float, double, float, float>)p)(i0, f1, d2, f3),
        70 => ((delegate* unmanaged<double, float, double, float, float>)p)(d0, f1, d2, f3),
        71 => ((delegate* unmanaged<float, float, double, float, float>)p)(f0, f1, d2, f3),
        72 => ((delegate* unmanaged<long, long, float, float, float>)p)(i0, i1, f2, f3),
        73 => ((delegate* unmanaged<double, long, float, float, float>)p)(d0, i1, f2, f3),
        74 => ((delegate* unmanaged<float, long, float, float, float>)p)(f0, i1, f2, f3),
        75 => ((delegate* unmanaged<long, double, float, float, float>)p)(i0, d1, f2, f3),
        76 => ((delegate* unmanaged<double, double, float, float, float>)p)(d0, d1, f2, f3),
        77 => ((delegate* unmanaged<float, double, float, float, float>)p)(f0, d1, f2, f3),
        78 => ((delegate* unmanaged<long, float, float, float, float>)p)(i0, f1, f2, f3),
        79 => ((delegate* unmanaged<double, float, float, float, float>)p)(d0, f1, f2, f3),
        _ => ((delegate* unmanaged<float, float, float, float, float>)p)(f0, f1, f2, f3),
    };
#endif

    /// <summary>
    /// Registers a managed helper callback that receives the active <see cref="ExecutionHost"/>.
    /// </summary>
    /// <param name="signature">The IR parameter and return types expected by callers.</param>
    /// <param name="callback">The managed callback invoked when compiled code calls this helper.</param>
    /// <returns>The assigned <see cref="HelperId"/>.</returns>
    public HelperId RegisterWithHost(IrFunctionSignature signature, HostHelperDelegate callback)
        => Register(signature, callback);

    internal void ValidateAgainst(IrModule module)
    {
        if (_helpers.Count < module.ExpectedHelpers.Length)
            throw new InvalidOperationException(
                $"Module expects {module.ExpectedHelpers.Length} helpers, but HostHelperRegistry only has {_helpers.Count}.");

        for (int i = 0; i < module.ExpectedHelpers.Length; i++)
        {
            var expected = module.ExpectedHelpers[i];
            var actual = _helpers[i].Signature;
            if (expected.ReturnType != actual.ReturnType || !ParametersEqual(expected.Parameters, actual.Parameters))
            {
                throw new InvalidOperationException(
                    $"Helper {i} signature mismatch: module expects {expected}, registry provides {actual}.");
            }
        }
    }

    private static bool ParametersEqual(System.Collections.Immutable.ImmutableArray<IrType> a, System.Collections.Immutable.ImmutableArray<IrType> b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    internal long InvokeManaged(int helperId, ExecutionHost host, ReadOnlySpan<long> args)
    {
        return _helpers[helperId].Callback(host, args);
    }

    internal HostHelperRegistry Clone()
    {
        var copy = new HostHelperRegistry();
        copy._helpers.AddRange(_helpers);
        return copy;
    }
}

/// <summary>
/// Static [UnmanagedCallersOnly] trampolines + SIMD-accelerated scan intrinsics shared by x64, ARM64, and Interpreter.
/// Every helper takes &lt;= 4 integer/pointer args so all args pass in registers across Win64, SysV, and ARM64.
/// </summary>
internal static unsafe class BuiltInRuntimeHelpers
{
#if NET8_0_OR_GREATER
    private static readonly nint[] s_managedTable = BuildManagedTable();
    private static readonly GCHandle s_managedTableHandle = GCHandle.Alloc(s_managedTable, GCHandleType.Pinned);
    private static readonly nint s_managedTablePtr = s_managedTableHandle.AddrOfPinnedObject();

    private static readonly Backends.X64.X64ScanStubs.StubTable? s_x64Stubs = TryBuildX64Stubs();
    private static readonly Backends.Arm64.Arm64ScanStubs.StubTable? s_arm64Stubs = TryBuildArm64Stubs();
    private static readonly nint[] s_nativeTable = BuildNativeTable();
    private static readonly GCHandle s_nativeTableHandle = GCHandle.Alloc(s_nativeTable, GCHandleType.Pinned);
    private static readonly nint s_nativeTablePtr = s_nativeTableHandle.AddrOfPinnedObject();

    public static nint* ManagedTablePtr => (nint*)s_managedTablePtr;
    public static nint* NativeTablePtr => (nint*)s_nativeTablePtr;
    public static nint* TablePtr => NativeTablePtr;
    public static bool UsingNativeScanStubs => s_x64Stubs is not null || s_arm64Stubs is not null;
    public static bool UsingNativeArrayWriteBarrierStub
        => (s_x64Stubs is not null && s_x64Stubs.WriteBarrierArrayElem != 0)
        || (s_arm64Stubs is not null && s_arm64Stubs.WriteBarrierArrayElem != 0);

    private static Backends.X64.X64ScanStubs.StubTable? TryBuildX64Stubs()
    {
        if (System.Runtime.Intrinsics.X86.X86Base.X64.IsSupported && JitCompiler.IsNativeJitSupported)
        {
            try { return Backends.X64.X64ScanStubs.Build(); }
            catch { return null; }
        }
        return null;
    }

    private static Backends.Arm64.Arm64ScanStubs.StubTable? TryBuildArm64Stubs()
    {
        if (System.Runtime.Intrinsics.Arm.ArmBase.Arm64.IsSupported && JitCompiler.IsNativeJitSupported)
        {
            try { return Backends.Arm64.Arm64ScanStubs.Build(); }
            catch { return null; }
        }
        return null;
    }

    private static nint[] BuildManagedTable()
    {
        var tbl = new nint[BuiltInHelperIndex.Count];
        tbl[BuiltInHelperIndex.DispatchUserHelper] = (nint)(delegate* unmanaged<NativeExecContext*, int, long*, int, long>)&DispatchUserHelper;
        tbl[BuiltInHelperIndex.MatchBytes] = (nint)(delegate* unmanaged<NativeExecContext*, long, long, int, long>)&MatchBytes;
        tbl[BuiltInHelperIndex.FindCharU16] = (nint)(delegate* unmanaged<NativeExecContext*, int, int, int, long>)&FindCharU16;
        tbl[BuiltInHelperIndex.FindCharRangeU16] = (nint)(delegate* unmanaged<NativeExecContext*, int, int, long, long>)&FindCharRangeU16;
        tbl[BuiltInHelperIndex.FindCharBitmapU16] = (nint)(delegate* unmanaged<NativeExecContext*, int, int, int, long>)&FindCharBitmapU16;
        tbl[BuiltInHelperIndex.SkipCharRangeU16] = (nint)(delegate* unmanaged<NativeExecContext*, int, int, long, long>)&SkipCharRangeU16;
        tbl[BuiltInHelperIndex.SkipCharBitmapU16] = (nint)(delegate* unmanaged<NativeExecContext*, int, int, int, long>)&SkipCharBitmapU16;
        tbl[BuiltInHelperIndex.FindByteU8] = (nint)(delegate* unmanaged<NativeExecContext*, int, int, int, long>)&FindByteU8;
        tbl[BuiltInHelperIndex.FloorF64] = (nint)(delegate* unmanaged<NativeExecContext*, long, long, long, long>)&FloorF64;
        tbl[BuiltInHelperIndex.CeilF64] = (nint)(delegate* unmanaged<NativeExecContext*, long, long, long, long>)&CeilF64;
        tbl[BuiltInHelperIndex.CopyDataToBuf] = (nint)(delegate* unmanaged<NativeExecContext*, long, long, int, long>)&CopyDataToBuf;
        tbl[BuiltInHelperIndex.FloorF32] = (nint)(delegate* unmanaged<NativeExecContext*, long, long, long, long>)&FloorF32;
        tbl[BuiltInHelperIndex.CeilF32] = (nint)(delegate* unmanaged<NativeExecContext*, long, long, long, long>)&CeilF32;
        tbl[BuiltInHelperIndex.WriteBarrierObj] = ClrObjectLayout.WriteBarrierFunctionPointer;
        tbl[BuiltInHelperIndex.WriteBarrierArrayElem] = 0;
        return tbl;
    }

    private static nint[] BuildNativeTable()
    {
        var tbl = (nint[])s_managedTable.Clone();
        if (s_x64Stubs is not null)
        {
            tbl[BuiltInHelperIndex.MatchBytes] = s_x64Stubs.MatchBytes;
            tbl[BuiltInHelperIndex.FindCharU16] = s_x64Stubs.FindCharU16;
            tbl[BuiltInHelperIndex.FindCharRangeU16] = s_x64Stubs.FindCharRangeU16;
            tbl[BuiltInHelperIndex.FindCharBitmapU16] = s_x64Stubs.FindCharBitmapU16;
            tbl[BuiltInHelperIndex.SkipCharRangeU16] = s_x64Stubs.SkipCharRangeU16;
            tbl[BuiltInHelperIndex.SkipCharBitmapU16] = s_x64Stubs.SkipCharBitmapU16;
            tbl[BuiltInHelperIndex.FindByteU8] = s_x64Stubs.FindByteU8;
            tbl[BuiltInHelperIndex.CopyDataToBuf] = s_x64Stubs.CopyDataToBuf;
            tbl[BuiltInHelperIndex.WriteBarrierArrayElem] = s_x64Stubs.WriteBarrierArrayElem;
        }
        else if (s_arm64Stubs is not null)
        {
            tbl[BuiltInHelperIndex.MatchBytes] = s_arm64Stubs.MatchBytes;
            tbl[BuiltInHelperIndex.FindCharU16] = s_arm64Stubs.FindCharU16;
            tbl[BuiltInHelperIndex.FindCharRangeU16] = s_arm64Stubs.FindCharRangeU16;
            tbl[BuiltInHelperIndex.FindCharBitmapU16] = s_arm64Stubs.FindCharBitmapU16;
            tbl[BuiltInHelperIndex.SkipCharRangeU16] = s_arm64Stubs.SkipCharRangeU16;
            tbl[BuiltInHelperIndex.SkipCharBitmapU16] = s_arm64Stubs.SkipCharBitmapU16;
            tbl[BuiltInHelperIndex.FindByteU8] = s_arm64Stubs.FindByteU8;
            tbl[BuiltInHelperIndex.CopyDataToBuf] = s_arm64Stubs.CopyDataToBuf;
            tbl[BuiltInHelperIndex.WriteBarrierArrayElem] = s_arm64Stubs.WriteBarrierArrayElem;
        }
        return tbl;
    }

    public static nint DispatchUserHelperWasmPtr =>
        (nint)(delegate* unmanaged<NativeExecContext*, int, int, long, long, long, long, long>)&DispatchUserHelperWasm;

    [UnmanagedCallersOnly]
    private static long DispatchUserHelperWasm(
        NativeExecContext* ctx,
        int helperId,
        int argCount,
        long a0,
        long a1,
        long a2,
        long a3)
    {
        long* args = stackalloc long[IrFunctionSignature.MaxParameters];
        args[0] = a0;
        args[1] = a1;
        args[2] = a2;
        args[3] = a3;
        if (argCount > 4)
        {
            args[4] = ctx->ExtraArg4;
            args[5] = ctx->ExtraArg5;
            args[6] = ctx->ExtraArg6;
            args[7] = ctx->ExtraArg7;
        }
        return DispatchUserHelperCore(ctx, helperId, args, argCount);
    }

    [UnmanagedCallersOnly]
    private static long DispatchUserHelper(NativeExecContext* ctx, int helperId, long* argsPtr, int argCount)
        => DispatchUserHelperCore(ctx, helperId, argsPtr, argCount);

    private static long DispatchUserHelperCore(NativeExecContext* ctx, int helperId, long* argsPtr, int argCount)
    {
        var host = ExecutionHost.Current;
        if (host is null || !host.IsInUse || host.Registry is null || (uint)helperId >= (uint)host.Registry.Count)
        {
            ctx->TrapCode = (int)TrapKind.InvalidHelperId;
            return 0;
        }

        try
        {
            var args = new ReadOnlySpan<long>(argsPtr, argCount);
            return host.Registry.InvokeManaged(helperId, host, args);
        }
        catch (Exception ex)
        {
            host.CapturedException = ex;
            ctx->TrapCode = (int)TrapKind.HostException;
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static long FloorF64(NativeExecContext* ctx, long doubleBits, long unused1, long unused2)
        => BitConverter.DoubleToInt64Bits(Math.Floor(BitConverter.Int64BitsToDouble(doubleBits)));

    [UnmanagedCallersOnly]
    private static long CeilF64(NativeExecContext* ctx, long doubleBits, long unused1, long unused2)
        => BitConverter.DoubleToInt64Bits(Math.Ceiling(BitConverter.Int64BitsToDouble(doubleBits)));

    [UnmanagedCallersOnly]
    private static long FloorF32(NativeExecContext* ctx, long floatBits, long unused1, long unused2)
        => (uint)BitConverter.SingleToInt32Bits(MathF.Floor(BitConverter.Int32BitsToSingle((int)floatBits)));

    [UnmanagedCallersOnly]
    private static long CeilF32(NativeExecContext* ctx, long floatBits, long unused1, long unused2)
        => (uint)BitConverter.SingleToInt32Bits(MathF.Ceiling(BitConverter.Int32BitsToSingle((int)floatBits)));
#else
    public static bool UsingNativeScanStubs => false;
    public static bool UsingNativeArrayWriteBarrierStub => false;
#endif

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long MatchBytes(NativeExecContext* ctx, long packedBufDataIds, long packedOffsets, int byteLen)
    {
        int bufId = (int)(packedBufDataIds & 0xFFFFFFFF);
        int dataId = (int)((ulong)packedBufDataIds >> 32);
        int bufOff = (int)(packedOffsets & 0xFFFFFFFF);
        int dataOff = (int)((ulong)packedOffsets >> 32);

        if ((uint)bufId >= (uint)ctx->BufferCount)
        {
            ctx->TrapCode = (int)TrapKind.InvalidBufferId;
            return 0;
        }
        if ((uint)dataId >= (uint)ctx->DataCount)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            return 0;
        }

        ref readonly var buf = ref ctx->Buffers[bufId];
        ref readonly var data = ref ctx->Data[dataId];

        if (byteLen < 0 || bufOff < 0 || dataOff < 0)
            return 0;
        if ((long)bufOff + byteLen > buf.ByteLength)
            return 0;
        if ((long)dataOff + byteLen > data.ByteLength)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            return 0;
        }

        var spanA = new ReadOnlySpan<byte>(buf.Ptr + bufOff, byteLen);
        var spanB = new ReadOnlySpan<byte>(data.Ptr + dataOff, byteLen);
        return spanA.SequenceEqual(spanB) ? 1 : 0;
    }

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long CopyDataToBuf(NativeExecContext* ctx, long packedBufDataIds, long packedOffsets, int byteLen)
    {
        int bufId = (int)(packedBufDataIds & 0xFFFFFFFF);
        int dataId = (int)((ulong)packedBufDataIds >> 32);
        int dstOff = (int)(packedOffsets & 0xFFFFFFFF);
        int srcOff = (int)((ulong)packedOffsets >> 32);

        if ((uint)bufId >= (uint)ctx->BufferCount)
        {
            ctx->TrapCode = (int)TrapKind.InvalidBufferId;
            return 0;
        }
        if ((uint)dataId >= (uint)ctx->DataCount)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            return 0;
        }

        ref readonly var buf = ref ctx->Buffers[bufId];
        ref readonly var data = ref ctx->Data[dataId];

        if ((buf.Flags & (uint)BufferFlags.Writable) == 0)
        {
            ctx->TrapCode = (int)TrapKind.ReadOnlyBuffer;
            return 0;
        }
        if (byteLen < 0 || dstOff < 0 || (long)dstOff + byteLen > buf.ByteLength)
        {
            ctx->TrapCode = (int)TrapKind.BufferOutOfBounds;
            return 0;
        }
        if (srcOff < 0 || (long)srcOff + byteLen > data.ByteLength)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            return 0;
        }

        if (byteLen == 0)
            return 0;

        new ReadOnlySpan<byte>(data.Ptr + srcOff, byteLen).CopyTo(new Span<byte>(buf.Ptr + dstOff, byteLen));
        return 0;
    }

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long FindCharU16(NativeExecContext* ctx, int bufId, int startCharIdx, int targetChar)
    {
        if (!TryGetCharSpan(ctx, bufId, startCharIdx, out var slice))
            return -1;

        int found = slice.IndexOf((char)targetChar);
        return found < 0 ? -1 : startCharIdx + found;
    }

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long FindCharRangeU16(NativeExecContext* ctx, int bufId, int startCharIdx, long packedLoHi)
    {
        if (!TryGetCharSpan(ctx, bufId, startCharIdx, out var slice))
            return -1;

        char lo = (char)(packedLoHi & 0xFFFF);
        char hi = (char)((packedLoHi >> 16) & 0xFFFF);
        if (lo > hi) return -1;
#if NET8_0_OR_GREATER
        int found = slice.IndexOfAnyInRange(lo, hi);
#else
        int found = -1;
        for (int i = 0; i < slice.Length; i++)
        {
            char c = slice[i];
            if (c >= lo && c <= hi) { found = i; break; }
        }
#endif
        return found < 0 ? -1 : startCharIdx + found;
    }

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long FindCharBitmapU16(NativeExecContext* ctx, int bufId, int startCharIdx, int dataId)
    {
        if (!TryGetCharSpan(ctx, bufId, startCharIdx, out var slice))
            return -1;
        if ((uint)dataId >= (uint)ctx->DataCount || ctx->Data[dataId].ByteLength < 16)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            return -1;
        }

        byte* bmp = ctx->Data[dataId].Ptr;
        for (int i = 0; i < slice.Length; i++)
        {
            uint c = slice[i];
            if (c < 128 && (bmp[c >> 3] & (1 << (int)(c & 7))) != 0)
                return startCharIdx + i;
        }
        return -1;
    }

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long SkipCharRangeU16(NativeExecContext* ctx, int bufId, int startCharIdx, long packedLoHi)
    {
        if (!TryGetCharSpan(ctx, bufId, startCharIdx, out var slice))
            return startCharIdx < 0 ? 0 : startCharIdx;

        char lo = (char)(packedLoHi & 0xFFFF);
        char hi = (char)((packedLoHi >> 16) & 0xFFFF);
        if (lo > hi) return startCharIdx;
#if NET8_0_OR_GREATER
        int found = slice.IndexOfAnyExceptInRange(lo, hi);
#else
        int found = -1;
        for (int i = 0; i < slice.Length; i++)
        {
            char c = slice[i];
            if (c < lo || c > hi) { found = i; break; }
        }
#endif
        return found < 0 ? startCharIdx + slice.Length : startCharIdx + found;
    }

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long SkipCharBitmapU16(NativeExecContext* ctx, int bufId, int startCharIdx, int dataId)
    {
        if (!TryGetCharSpan(ctx, bufId, startCharIdx, out var slice))
            return startCharIdx < 0 ? 0 : startCharIdx;
        if ((uint)dataId >= (uint)ctx->DataCount || ctx->Data[dataId].ByteLength < 16)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            return startCharIdx;
        }

        byte* bmp = ctx->Data[dataId].Ptr;
        for (int i = 0; i < slice.Length; i++)
        {
            uint c = slice[i];
            if (c >= 128 || (bmp[c >> 3] & (1 << (int)(c & 7))) == 0)
                return startCharIdx + i;
        }
        return startCharIdx + slice.Length;
    }

#if NET8_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    internal static long FindByteU8(NativeExecContext* ctx, int bufId, int startByteIdx, int targetByte)
    {
        if ((uint)bufId >= (uint)ctx->BufferCount)
        {
            ctx->TrapCode = (int)TrapKind.InvalidBufferId;
            return -1;
        }

        ref readonly var buf = ref ctx->Buffers[bufId];
        if (startByteIdx < 0 || startByteIdx >= buf.ByteLength)
            return -1;

        var slice = new ReadOnlySpan<byte>(buf.Ptr + startByteIdx, buf.ByteLength - startByteIdx);
        int found = slice.IndexOf((byte)targetByte);
        return found < 0 ? -1 : startByteIdx + found;
    }

    private static bool TryGetCharSpan(NativeExecContext* ctx, int bufId, int startCharIdx, out ReadOnlySpan<char> slice)
    {
        if ((uint)bufId >= (uint)ctx->BufferCount)
        {
            ctx->TrapCode = (int)TrapKind.InvalidBufferId;
            slice = default;
            return false;
        }

        ref readonly var buf = ref ctx->Buffers[bufId];
        int charLen = buf.ByteLength >> 1;
        if (startCharIdx < 0 || startCharIdx >= charLen)
        {
            slice = default;
            return false;
        }

        slice = new ReadOnlySpan<char>((char*)buf.Ptr + startCharIdx, charLen - startCharIdx);
        return true;
    }
}
