using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Expressions;

/// <summary>
/// Disposable handle owning the compiled native code (or IR interpreter state) for a compiled <see cref="JitLambdaExpression"/>.
/// </summary>
/// <remarks>
/// Dispose this instance when the compiled expression is no longer needed to promptly reclaim executable memory slabs.
/// For tight hot loops, call <see cref="CreateSession"/> to amortize ref-count lease acquisition across calls.
/// </remarks>
public class CompiledExpression : IDisposable
{
    private readonly CompiledModule _module;
    private readonly CompiledFunction _function;
    private readonly ExecutionOptions _defaultOptions;

    /// <summary>Gets the underlying <see cref="CompiledModule"/> owning executable code and constant data.</summary>
    public CompiledModule Module => _module;

    /// <summary>Gets the underlying <see cref="CompiledFunction"/> handle for buffer-bound invocations.</summary>
    public CompiledFunction Function => _function;

    /// <summary>Gets the active execution backend (<see cref="JitBackendKind.NativeJit"/> or <see cref="JitBackendKind.Interpreter"/>).</summary>
    public JitBackendKind ActiveBackend => _module.ActiveBackend;

    /// <summary>Gets the emitted native machine code size in bytes, or <c>0</c> in interpreter mode.</summary>
    public int MachineCodeBytes => _module.MachineCodeBytes;

    /// <summary>Gets a value indicating whether the lowered <see cref="Ir.IrModule"/> was retained after compilation.</summary>
    public bool HasRetainedIr => _module.HasRetainedIr;

    /// <summary>Gets the verified <see cref="Ir.IrModule"/> lowered from the expression tree.</summary>
    /// <exception cref="InvalidOperationException">Thrown if compiled natively with <see cref="JitCompileOptions.RetainIr"/> set to <see langword="false"/>.</exception>
    public IrModule IrModule => _module.IrModule;

    /// <summary>Attempts to retrieve the verified <see cref="Ir.IrModule"/> if it was retained after compilation.</summary>
    public bool TryGetIrModule([NotNullWhen(true)] out IrModule? module) => _module.TryGetIrModule(out module);

    /// <summary>Gets the high-level return type of the compiled expression.</summary>
    public JitType ReturnType { get; }

    /// <summary>Gets the ordered high-level parameter types of the compiled expression.</summary>
    public ImmutableArray<JitType> ParameterTypes { get; }

    /// <summary>Gets a value indicating whether this compiled expression has been disposed.</summary>
    public bool IsDisposed => _module.IsDisposed;

    /// <summary>
    /// Gets a value indicating whether this expression compiled to a zero-context direct C-ABI native entry point
    /// (<c>F64</c>, <c>F64Predicate</c>, <c>F32</c>, or <c>Scalar64</c>).
    /// </summary>
    public bool UsesDirectAbi => _function.UsesDirectAbi;

    /// <summary>
    /// Gets a value indicating whether this expression compiled to the direct <c>(double, double, double, double) -&gt; double</c> native entry point.
    /// </summary>
    public bool UsesDirectF64Abi => _function.UsesDirectF64Abi;

    /// <summary>
    /// Gets a value indicating whether this expression uses direct cooperative-GC managed object access
    /// (<see cref="IrType.ObjPtr"/>) instead of per-call <see cref="HandleTable"/> marshalling.
    /// </summary>
    public bool UsesDirectObjectAbi => _function.UsesDirectObjectAbi;

    /// <summary>
    /// Gets a value indicating whether this expression currently has a compiled native SIMD batch kernel
    /// (AVX2/SSE2 on x64, NEON on ARM64) accelerating <c>InvokeBatch</c> calls.
    /// When <see cref="OptimizationOptions.BatchSimd"/> is <see cref="BatchSimdMode.Lazy"/>, this becomes
    /// <see langword="true"/> on the first <c>InvokeBatch</c> invocation.
    /// </summary>
    public bool HasSimdBatchKernel => _function.HasSimdBatchKernel;

    /// <summary>
    /// Gets a value indicating whether this expression has a compiled native SIMD batch kernel or is eligible
    /// to lazily compile one on the first <c>InvokeBatch</c> invocation.
    /// </summary>
    public bool CanCompileSimdBatchKernel => _function.CanCompileSimdBatchKernel;

    /// <summary>
    /// Gets the current <see cref="OptimizationLevel"/> of the compiled expression.
    /// </summary>
    public OptimizationLevel CurrentOptimizationLevel => _function.CurrentOptimizationLevel;

    /// <summary>
    /// Gets the number of inline-cache miss-triggered deoptimization re-specializations performed on this expression.
    /// </summary>
    public int DeoptCount => _function.DeoptCount;

    /// <summary>
    /// Gets the number of polymorphic type-profiling / inline-cache sites registered in this expression's module.
    /// </summary>
    public int TypeProfileSiteCount => _module.TypeProfileSiteCount;

    /// <summary>
    /// Returns a point-in-time diagnostic snapshot of the polymorphic type-profiling site at <paramref name="siteId"/>.
    /// </summary>
    public TypeProfileSnapshot GetTypeProfile(int siteId) => _module.GetTypeProfile(siteId);

    /// <summary>
    /// Returns point-in-time diagnostic snapshots for all polymorphic type-profiling sites in this expression's module.
    /// </summary>
    public TypeProfileSnapshot[] GetTypeProfiles() => _module.GetTypeProfiles();

    /// <summary>
    /// Asynchronously waits for all currently queued or in-progress background tiered-compilation promotions
    /// on the underlying module to complete.
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token aborting the wait.</param>
    /// <returns>A task that completes when all pending background tier-ups have finished.</returns>
    public Task WaitForPendingTierUpsAsync(CancellationToken cancellationToken = default)
        => _module.WaitForPendingTierUpsAsync(cancellationToken);

    internal CompiledExpression(
        CompiledModule module,
        ExecutionOptions defaultOptions,
        JitType returnType,
        ImmutableArray<JitParameterExpression> parameters)
    {
        _module = module;
        _function = module.GetFunction(new FuncId(0));
        _defaultOptions = defaultOptions;
        ReturnType = returnType;
        if (parameters.IsEmpty)
        {
            ParameterTypes = ImmutableArray<JitType>.Empty;
        }
        else
        {
            var paramTypes = new JitType[parameters.Length];
            for (int i = 0; i < paramTypes.Length; i++)
                paramTypes[i] = parameters[i].Type;
#if NET8_0_OR_GREATER
            ParameterTypes = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(paramTypes);
#else
            ParameterTypes = [.. paramTypes];
#endif
        }
    }

    /// <summary>
    /// Creates a stack-scoped <see cref="ExecutionSession"/> holding a single ref-count lease for repeated low-overhead invocations.
    /// </summary>
    /// <param name="options">Optional per-session fuel and recursion limits; defaults to the compile-time <see cref="JitCompileOptions.ExecutionOptions"/>.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> exposed to host helpers.</param>
    /// <param name="callState">Optional per-session state exposed to host helpers via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>A disposable <see cref="ExecutionSession"/>.</returns>
    public ExecutionSession CreateSession(ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.CreateSession(new FuncId(0), options ?? _defaultOptions, handles, callState);

    /// <summary>Invokes a <see cref="JitType.Void"/> expression with up to 4 raw 64-bit scalar arguments.</summary>
    public void InvokeVoid(long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _module.ExecuteScalar(a0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a <see cref="JitType.Void"/> expression with 5 to 8 raw 64-bit scalar arguments.</summary>
    public void InvokeVoid(long a0, long a1, long a2, long a3, long a4, long a5 = 0, long a6 = 0, long a7 = 0, ExecutionOptions? options = null)
        => _module.ExecuteScalar8(a0, a1, a2, a3, a4, a5, a6, a7, options ?? _defaultOptions);

    /// <summary>Invokes a <see cref="JitType.Bool"/> expression with up to 4 raw 64-bit scalar arguments.</summary>
    public bool InvokeBool(long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _module.ExecuteScalar(a0, a1, a2, a3, options ?? _defaultOptions) != 0;

    /// <summary>Invokes a <see cref="JitType.Bool"/> expression with 5 to 8 raw 64-bit scalar arguments.</summary>
    public bool InvokeBool(long a0, long a1, long a2, long a3, long a4, long a5 = 0, long a6 = 0, long a7 = 0, ExecutionOptions? options = null)
        => _module.ExecuteScalar8(a0, a1, a2, a3, a4, a5, a6, a7, options ?? _defaultOptions) != 0;

    /// <summary>Invokes an <see cref="JitType.Int32"/> expression with up to 4 integer arguments.</summary>
    public int InvokeInt32(int a0 = 0, int a1 = 0, int a2 = 0, int a3 = 0, ExecutionOptions? options = null)
        => (int)_module.ExecuteScalar(a0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes an <see cref="JitType.Int32"/> expression with 5 to 8 integer arguments.</summary>
    public int InvokeInt32(int a0, int a1, int a2, int a3, int a4, int a5 = 0, int a6 = 0, int a7 = 0, ExecutionOptions? options = null)
        => (int)_module.ExecuteScalar8(a0, a1, a2, a3, a4, a5, a6, a7, options ?? _defaultOptions);

    /// <summary>Invokes an <see cref="JitType.Int64"/> expression with up to 4 64-bit integer arguments.</summary>
    public long InvokeInt64(long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _module.ExecuteScalar(a0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes an <see cref="JitType.Int64"/> expression with 5 to 8 64-bit integer arguments.</summary>
    public long InvokeInt64(long a0, long a1, long a2, long a3, long a4, long a5 = 0, long a6 = 0, long a7 = 0, ExecutionOptions? options = null)
        => _module.ExecuteScalar8(a0, a1, a2, a3, a4, a5, a6, a7, options ?? _defaultOptions);

    /// <summary>Invokes a <see cref="JitType.Single"/> expression with up to 4 single-precision arguments.</summary>
    public float InvokeSingle(float a0 = 0, float a1 = 0, float a2 = 0, float a3 = 0, ExecutionOptions? options = null)
        => _module.ExecuteF32(0, a0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a <see cref="JitType.Single"/> expression with 5 to 8 single-precision arguments.</summary>
    public float InvokeSingle(float a0, float a1, float a2, float a3, float a4, float a5 = 0, float a6 = 0, float a7 = 0, ExecutionOptions? options = null)
        => BitConverter.Int32BitsToSingle((int)_module.ExecuteScalar8(
            (uint)BitConverter.SingleToInt32Bits(a0),
            (uint)BitConverter.SingleToInt32Bits(a1),
            (uint)BitConverter.SingleToInt32Bits(a2),
            (uint)BitConverter.SingleToInt32Bits(a3),
            (uint)BitConverter.SingleToInt32Bits(a4),
            (uint)BitConverter.SingleToInt32Bits(a5),
            (uint)BitConverter.SingleToInt32Bits(a6),
            (uint)BitConverter.SingleToInt32Bits(a7),
            options ?? _defaultOptions));

    /// <summary>Invokes a <see cref="JitType.Double"/> expression with up to 4 double-precision arguments.</summary>
    public double InvokeDouble(double a0 = 0, double a1 = 0, double a2 = 0, double a3 = 0, ExecutionOptions? options = null)
        => _module.ExecuteF64(0, a0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a <see cref="JitType.Double"/> expression with 5 to 8 double-precision arguments.</summary>
    public double InvokeDouble(double a0, double a1, double a2, double a3, double a4, double a5 = 0, double a6 = 0, double a7 = 0, ExecutionOptions? options = null)
        => BitConverter.Int64BitsToDouble(_module.ExecuteScalar8(
            BitConverter.DoubleToInt64Bits(a0),
            BitConverter.DoubleToInt64Bits(a1),
            BitConverter.DoubleToInt64Bits(a2),
            BitConverter.DoubleToInt64Bits(a3),
            BitConverter.DoubleToInt64Bits(a4),
            BitConverter.DoubleToInt64Bits(a5),
            BitConverter.DoubleToInt64Bits(a6),
            BitConverter.DoubleToInt64Bits(a7),
            options ?? _defaultOptions));

    /// <summary>Evaluates a unary <see cref="JitType.Double"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<double> col0, Span<double> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, destination, options ?? _defaultOptions);

    /// <summary>Evaluates a binary <see cref="JitType.Double"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/> and <paramref name="col1"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, Span<double> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, col1, destination, options ?? _defaultOptions);

    /// <summary>Evaluates a ternary <see cref="JitType.Double"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col2"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, ReadOnlySpan<double> col2, Span<double> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, col1, col2, destination, options ?? _defaultOptions);

    /// <summary>Evaluates a 4-parameter <see cref="JitType.Double"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col3"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, ReadOnlySpan<double> col2, ReadOnlySpan<double> col3, Span<double> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, col1, col2, col3, destination, options ?? _defaultOptions);

    /// <summary>Evaluates a unary <see cref="JitType.Single"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<float> col0, Span<float> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, destination, options ?? _defaultOptions);

    /// <summary>Evaluates a binary <see cref="JitType.Single"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/> and <paramref name="col1"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, Span<float> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, col1, destination, options ?? _defaultOptions);

    /// <summary>Evaluates a ternary <see cref="JitType.Single"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col2"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, ReadOnlySpan<float> col2, Span<float> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, col1, col2, destination, options ?? _defaultOptions);

    /// <summary>Evaluates a 4-parameter <see cref="JitType.Single"/> expression across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col3"/> (using native AVX2/SSE2/NEON SIMD when eligible).</summary>
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, ReadOnlySpan<float> col2, ReadOnlySpan<float> col3, Span<float> destination, ExecutionOptions? options = null)
        => _function.InvokeBatch(col0, col1, col2, col3, destination, options ?? _defaultOptions);

    /// <summary>Invokes an expression bound to a read-only byte buffer (<see cref="BufferId"/> <c>0</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32(ReadOnlySpan<byte> buffer0, int a0 = 0, int a1 = 0, int a2 = 0, int a3 = 0, ExecutionOptions? options = null)
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithReadOnlyBytes(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a writable byte buffer (<see cref="BufferId"/> <c>0</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32(Span<byte> buffer0, int a0 = 0, int a1 = 0, int a2 = 0, int a3 = 0, ExecutionOptions? options = null)
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithBytes(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a read-only UTF-16 char buffer (<see cref="BufferId"/> <c>0</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32(ReadOnlySpan<char> buffer0, int a0 = 0, int a1 = 0, int a2 = 0, int a3 = 0, ExecutionOptions? options = null)
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithReadOnlyChars(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a read-only UTF-16 char buffer (<see cref="BufferId"/> <c>0</c>), returning <see cref="bool"/>.</summary>
    public bool InvokeBool(ReadOnlySpan<char> buffer0, int a0 = 0, int a1 = 0, int a2 = 0, int a3 = 0, ExecutionOptions? options = null)
    {
        using var session = CreateSession(options);
        return session.InvokeWithReadOnlyChars(buffer0, a0, a1, a2, a3) != 0;
    }

    /// <summary>
    /// Creates a heap-storable, disposable <see cref="ExecutionHandle"/> holding a single ref-count lease across repeated invocations.
    /// </summary>
    public ExecutionHandle CreateHandle(ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.CreateHandle(new FuncId(0), options ?? _defaultOptions, handles, callState);

    /// <summary>Invokes an expression bound to a read-only unmanaged struct span (<see cref="BufferId"/> <c>0</c>), returning <see cref="double"/>.</summary>
    public double InvokeDouble<T>(ReadOnlySpan<T> buffer0, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return session.InvokeF64WithReadOnlySpan(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a writable unmanaged struct span (<see cref="BufferId"/> <c>0</c>), returning <see cref="double"/>.</summary>
    public double InvokeDouble<T>(Span<T> buffer0, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return BitConverter.Int64BitsToDouble(session.InvokeWithSpan(buffer0, a0, a1, a2, a3));
    }

    /// <summary>Invokes an expression bound to a single read-only unmanaged struct (<see cref="BufferId"/> <c>0</c>), returning <see cref="double"/>.</summary>
    public double InvokeDoubleWithReadOnlyStruct<T>(in T value, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return session.InvokeF64WithReadOnlyStruct(in value, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a single writable unmanaged struct (<see cref="BufferId"/> <c>0</c>), returning <see cref="double"/>.</summary>
    public double InvokeDoubleWithStruct<T>(ref T value, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return BitConverter.Int64BitsToDouble(session.InvokeWithStruct(ref value, a0, a1, a2, a3));
    }

    /// <summary>Invokes an expression bound to a read-only unmanaged struct span (<see cref="BufferId"/> <c>0</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32<T>(ReadOnlySpan<T> buffer0, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithReadOnlySpan(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a writable unmanaged struct span (<see cref="BufferId"/> <c>0</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32<T>(Span<T> buffer0, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithSpan(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a single read-only unmanaged struct (<see cref="BufferId"/> <c>0</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32WithReadOnlyStruct<T>(in T value, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithReadOnlyStruct(in value, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a single writable unmanaged struct (<see cref="BufferId"/> <c>0</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32WithStruct<T>(ref T value, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithStruct(ref value, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a read-only unmanaged struct span (<see cref="BufferId"/> <c>0</c>), returning <see cref="long"/>.</summary>
    public long InvokeInt64<T>(ReadOnlySpan<T> buffer0, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return session.InvokeWithReadOnlySpan(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a single read-only unmanaged struct (<see cref="BufferId"/> <c>0</c>), returning <see cref="long"/>.</summary>
    public long InvokeInt64WithReadOnlyStruct<T>(in T value, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return session.InvokeWithReadOnlyStruct(in value, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression bound to a read-only unmanaged struct span (<see cref="BufferId"/> <c>0</c>), returning <see cref="bool"/>.</summary>
    public bool InvokeBool<T>(ReadOnlySpan<T> buffer0, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return session.InvokeWithReadOnlySpan(buffer0, a0, a1, a2, a3) != 0;
    }

    /// <summary>Invokes an expression bound to a single read-only unmanaged struct (<see cref="BufferId"/> <c>0</c>), returning <see cref="bool"/>.</summary>
    public bool InvokeBoolWithReadOnlyStruct<T>(in T value, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        return session.InvokeWithReadOnlyStruct(in value, a0, a1, a2, a3) != 0;
    }

    /// <summary>Invokes a void expression bound to a writable unmanaged struct span (<see cref="BufferId"/> <c>0</c>).</summary>
    public void InvokeVoid<T>(Span<T> buffer0, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        _ = session.InvokeWithSpan(buffer0, a0, a1, a2, a3);
    }

    /// <summary>Invokes a void expression bound to a single writable unmanaged struct (<see cref="BufferId"/> <c>0</c>).</summary>
    public void InvokeVoidWithStruct<T>(ref T value, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where T : unmanaged
    {
        using var session = CreateSession(options);
        _ = session.InvokeWithStruct(ref value, a0, a1, a2, a3);
    }

    /// <summary>Invokes an expression transforming a read-only unmanaged input span (<see cref="BufferId"/> <c>0</c>) into a writable unmanaged output span (<see cref="BufferId"/> <c>1</c>), returning <see cref="int"/>.</summary>
    public int InvokeInt32<TRead, TWrite>(ReadOnlySpan<TRead> readBuf0, Span<TWrite> writeBuf1, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where TRead : unmanaged
        where TWrite : unmanaged
    {
        using var session = CreateSession(options);
        return (int)session.InvokeWithReadAndWriteSpans(readBuf0, writeBuf1, a0, a1, a2, a3);
    }

    /// <summary>Invokes a void expression transforming a read-only unmanaged input span (<see cref="BufferId"/> <c>0</c>) into a writable unmanaged output span (<see cref="BufferId"/> <c>1</c>).</summary>
    public void InvokeVoid<TRead, TWrite>(ReadOnlySpan<TRead> readBuf0, Span<TWrite> writeBuf1, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where TRead : unmanaged
        where TWrite : unmanaged
    {
        using var session = CreateSession(options);
        _ = session.InvokeWithReadAndWriteSpans(readBuf0, writeBuf1, a0, a1, a2, a3);
    }

    /// <summary>Invokes a cooperative-GC expression taking a managed object in parameter <c>0</c>, returning <see cref="int"/>.</summary>
    public int InvokeInt32WithObject(object? obj0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _function.InvokeI32WithObject(obj0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a cooperative-GC expression taking a managed object in parameter <c>0</c>, returning <see cref="long"/>.</summary>
    public long InvokeInt64WithObject(object? obj0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _function.InvokeI64WithObject(obj0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a cooperative-GC expression taking a managed object in parameter <c>0</c>, returning <see cref="double"/>.</summary>
    public double InvokeDoubleWithObject(object? obj0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _function.InvokeF64WithObject(obj0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a cooperative-GC expression taking a managed object in parameter <c>0</c>, returning <see cref="bool"/>.</summary>
    public bool InvokeBoolWithObject(object? obj0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _function.InvokeWithObject(obj0, a1, a2, a3, options ?? _defaultOptions) != 0;

    /// <summary>Invokes a cooperative-GC void expression taking a managed object in parameter <c>0</c>.</summary>
    public void InvokeVoidWithObject(object? obj0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => _ = _function.InvokeWithObject(obj0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a cooperative-GC expression taking a managed object in parameter <c>0</c> and returning a managed object reference.</summary>
    public TResult? InvokeObjectWithObject<TResult>(object? obj0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        where TResult : class
        => _function.InvokeObjectWithObject<TResult>(obj0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Invokes a cooperative-GC expression bound to a writable UTF-16 character buffer (<see cref="BufferId"/> <c>0</c>) and a managed object in parameter <c>0</c>, returning <see cref="int"/>.</summary>
    public int InvokeInt32WithCharsAndObject(Span<char> writeBuf0, object? obj0, long a1 = 0, long a2 = 0, long a3 = 0, ExecutionOptions? options = null)
        => (int)_function.InvokeWithCharsAndObject(writeBuf0, obj0, a1, a2, a3, options ?? _defaultOptions);

    /// <summary>Marks the underlying <see cref="CompiledModule"/> as disposed and frees native memory once in-flight calls complete.</summary>
    public void Dispose()
    {
        _module.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Strongly-typed disposable handle owning compiled native code for a <see cref="JitLambdaExpression{TDelegate}"/>
/// and exposing a cached, zero-reflection <typeparamref name="TDelegate"/> via <see cref="Delegate"/>.
/// </summary>
/// <typeparam name="TDelegate">The compiled CLR delegate type (<c>Action</c> or <c>Func</c>).</typeparam>
public sealed class CompiledExpression<TDelegate> : CompiledExpression
    where TDelegate : Delegate
{
    /// <summary>
    /// Gets the strongly-typed compiled .NET delegate invoking this expression's native machine code (or IR interpreter).
    /// </summary>
    public TDelegate Delegate { get; }

    internal CompiledExpression(
        CompiledModule module,
        ExecutionOptions defaultOptions,
        JitType returnType,
        ImmutableArray<JitParameterExpression> parameters,
        TDelegate compiledDelegate)
        : base(module, defaultOptions, returnType, parameters)
    {
        Delegate = compiledDelegate;
    }
}
