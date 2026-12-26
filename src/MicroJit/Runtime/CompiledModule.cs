using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif
using MicroJit.Backends;
using MicroJit.Backends.Arm64;
using MicroJit.Backends.Wasm;
using MicroJit.Backends.X64;
using MicroJit.Ir;

namespace MicroJit.Runtime;

/// <summary>
/// Safe execution runtime, JIT compiler entry points, ref-counted compiled modules,
/// stack-scoped execution sessions, host helper registries, and generational object handle tables.
/// </summary>
internal static class NamespaceDoc { }

/// <summary>
/// Selects which execution backend <see cref="JitCompiler.Compile(IrModule, HostHelperRegistry?, JitBackendKind)"/> targets.
/// </summary>
public enum JitBackendKind
{
    /// <summary>
    /// Uses native x86-64, ARM64, or browser-wasm code generation when supported and ready on the current host,
    /// otherwise falls back transparently to <see cref="Interpreter"/>.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Requires native x86-64, ARM64, or browser-wasm code generation, throwing <see cref="PlatformNotSupportedException"/>
    /// if the current host cannot execute dynamically generated code or is on an unsupported architecture.
    /// </summary>
    NativeJit = 1,

    /// <summary>
    /// Executes the verified IR through the bit-identical managed reference interpreter without emitting native code.
    /// </summary>
    Interpreter = 2,
}

/// <summary>
/// Entry point for verifying and compiling <see cref="IrModule"/> instances into executable <see cref="CompiledModule"/>s.
/// </summary>
/// <example>
/// <code language="csharp">
/// var mb = new IrModuleBuilder();
/// var fn = mb.DefineFunction("add", IrType.I32, IrType.I32, IrType.I32);
/// fn.Return(fn.Add(fn.ArgI32(0), fn.ArgI32(1)));
///
/// using var module = JitCompiler.Compile(mb.Build());
/// using var session = module.CreateSession("add");
/// int sum = session.InvokeI32(19, 23); // 42
/// </code>
/// </example>
public static class JitCompiler
{
    /// <summary>
    /// Gets a value indicating whether native code generation (x86-64, ARM64, or initialized browser WebAssembly)
    /// is currently ready on this host. Always <see langword="false"/> on <c>netstandard2.0</c>, where
    /// <see cref="JitBackendKind.Auto"/> executes via the bit-identical <see cref="JitBackendKind.Interpreter"/>.
    /// </summary>
    public static bool IsNativeJitSupported =>
#if NET8_0_OR_GREATER
        ((X86Base.X64.IsSupported || ArmBase.Arm64.IsSupported) &&
         (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())) ||
        (OperatingSystem.IsBrowser() && WasmBrowserRuntime.IsReady);
#else
        false;
#endif

    /// <summary>
    /// Gets a value indicating whether the browser WebAssembly JIT runtime bridge has been initialized via
    /// <see cref="InitializeBrowserWasmAsync"/> and is ready for synchronous and asynchronous Wasm compilation.
    /// Always <see langword="false"/> on non-browser platforms.
    /// </summary>
    public static bool IsBrowserWasmJitReady =>
#if NET8_0_OR_GREATER
        OperatingSystem.IsBrowser() && WasmBrowserRuntime.IsReady;
#else
        false;
#endif

    /// <summary>
    /// Initializes MicroJit's embedded JavaScript WebAssembly bridge when running on <c>browser-wasm</c>
    /// (such as Blazor WebAssembly). Call once at application startup to enable synchronous
    /// <see cref="Compile(IrModule, HostHelperRegistry?, JitBackendKind)"/> to emit and instantiate live
    /// WebAssembly modules instead of falling back to <see cref="JitBackendKind.Interpreter"/>.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if running in a browser WebAssembly host that exposes shared linear memory
    /// and the indirect function table; otherwise <see langword="false"/>.
    /// </returns>
    public static Task<bool> InitializeBrowserWasmAsync()
    {
#if NET8_0_OR_GREATER
        if (OperatingSystem.IsBrowser())
            return WasmBrowserRuntime.InitializeAsync();
#endif
        return Task.FromResult(false);
    }

    /// <summary>
    /// Returns a point-in-time snapshot of MicroJit's process-wide executable memory, unmanaged data,
    /// and compiled module counters.
    /// </summary>
    /// <returns>A <see cref="JitMemoryStats"/> snapshot.</returns>
    public static JitMemoryStats GetMemoryStats() => JitMetrics.GetMemoryStats();

    /// <summary>
    /// Verifies <paramref name="module"/>, validates any registered <paramref name="helpers"/>, and compiles it
    /// into a memory-safe, ref-counted <see cref="CompiledModule"/>.
    /// </summary>
    /// <param name="module">The immutable IR module produced by <see cref="IrModuleBuilder.Build"/>.</param>
    /// <param name="helpers">
    /// Optional <see cref="HostHelperRegistry"/> supplying managed callbacks for helpers declared via
    /// <see cref="IrModuleBuilder.DeclareHelper"/>.
    /// </param>
    /// <param name="backend">The target execution backend (<see cref="JitBackendKind.Auto"/> by default).</param>
    /// <returns>A disposable <see cref="CompiledModule"/> owning the generated machine code and constant data.</returns>
    /// <exception cref="IrVerificationException">Thrown if <paramref name="module"/> fails static IR verification.</exception>
    /// <exception cref="PlatformNotSupportedException">
    /// Thrown when <paramref name="backend"/> is <see cref="JitBackendKind.NativeJit"/> on an unsupported host.
    /// </exception>
    public static CompiledModule Compile(
        IrModule module,
        HostHelperRegistry? helpers = null,
        JitBackendKind backend = JitBackendKind.Auto)
        => Compile(module, helpers, new CompilationOptions { Backend = backend });

    /// <summary>
    /// Verifies <paramref name="module"/> and compiles it with the given <paramref name="options"/>.
    /// </summary>
    /// <param name="module">The immutable IR module produced by <see cref="IrModuleBuilder.Build"/>.</param>
    /// <param name="options">Compilation options controlling backend selection, IR retention, module state, and code arena.</param>
    /// <returns>A disposable <see cref="CompiledModule"/> owning the generated machine code and constant data.</returns>
    /// <exception cref="IrVerificationException">Thrown if <paramref name="module"/> fails static IR verification.</exception>
    /// <exception cref="PlatformNotSupportedException">
    /// Thrown when <see cref="CompilationOptions.Backend"/> is <see cref="JitBackendKind.NativeJit"/> on an unsupported host.
    /// </exception>
    /// <exception cref="ObjectDisposedException">Thrown if <see cref="CompilationOptions.CodeArena"/> has already been disposed.</exception>
    public static CompiledModule Compile(IrModule module, CompilationOptions options)
        => Compile(module, helpers: null, options);

    /// <summary>
    /// Verifies <paramref name="module"/>, validates any registered <paramref name="helpers"/>, and compiles it
    /// into a memory-safe, ref-counted <see cref="CompiledModule"/> with the given <paramref name="options"/>.
    /// </summary>
    /// <param name="module">The immutable IR module produced by <see cref="IrModuleBuilder.Build"/>.</param>
    /// <param name="helpers">
    /// Optional (and safely shareable) <see cref="HostHelperRegistry"/> supplying managed callbacks for helpers
    /// declared via <see cref="IrModuleBuilder.DeclareHelper"/>.
    /// </param>
    /// <param name="options">Compilation options controlling backend selection, IR retention, module state, and code arena.</param>
    /// <returns>A disposable <see cref="CompiledModule"/> owning the generated machine code and constant data.</returns>
    /// <exception cref="IrVerificationException">Thrown if <paramref name="module"/> fails static IR verification.</exception>
    /// <exception cref="PlatformNotSupportedException">
    /// Thrown when <see cref="CompilationOptions.Backend"/> is <see cref="JitBackendKind.NativeJit"/> on an unsupported host.
    /// </exception>
    /// <exception cref="ObjectDisposedException">Thrown if <see cref="CompilationOptions.CodeArena"/> has already been disposed.</exception>
    public static CompiledModule Compile(
        IrModule module,
        HostHelperRegistry? helpers,
        CompilationOptions options)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        JitMetrics.Initialize();
#if NET8_0_OR_GREATER
        long startTimestamp = JitMetrics.IsCompileDurationEnabled ? Stopwatch.GetTimestamp() : 0;
#endif

        IrVerifier.Verify(module);

        if (module.ExpectedHelpers.Length > 0)
        {
            if (helpers is null)
                throw new InvalidOperationException($"Module expects {module.ExpectedHelpers.Length} host helpers, but no HostHelperRegistry was provided.");
            helpers.ValidateAgainst(module);
        }

        bool useNative = options.Backend switch
        {
            JitBackendKind.Interpreter => false,
            JitBackendKind.NativeJit => IsNativeJitSupported
                ? true
                : throw new PlatformNotSupportedException($"Native JIT is not supported on {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})."),
            JitBackendKind.Auto => IsNativeJitSupported,
            _ => throw new ArgumentOutOfRangeException(nameof(options), $"Unknown backend: {options.Backend}"),
        };

        if (!useNative)
        {
            if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            var interpreted = CompiledModule.CreateInterpreted(module, helpers, options.ModuleState);
#if NET8_0_OR_GREATER
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: false);
#endif
            return interpreted;
        }

#if NET8_0_OR_GREATER
        if (OperatingSystem.IsBrowser())
        {
            var wasmImage = WasmBaselineCompiler.CompileModule(module);
            var instantiated = WasmBrowserRuntime.InstantiateSync(wasmImage);
            var wasmCompiled = CompiledModule.CreateWasm(
                module,
                helpers,
                instantiated,
                retainIr: options.RetainIr,
                moduleState: options.ModuleState);
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: true);
            return wasmCompiled;
        }

        if (options.CodeArena?.IsDisposed == true)
            throw new ObjectDisposedException(nameof(CodeArena));

        nint[]? unmanagedHelpers = helpers?.TryGetUnmanagedPointers();
        CompiledNativeImage image;
        if (X86Base.X64.IsSupported)
            image = X64BaselineCompiler.CompileModule(module, unmanagedHelpers: unmanagedHelpers);
        else if (ArmBase.Arm64.IsSupported)
            image = Arm64BaselineCompiler.CompileModule(module, unmanagedHelpers: unmanagedHelpers);
        else
            throw new PlatformNotSupportedException($"Unsupported architecture {RuntimeInformation.ProcessArchitecture}.");

        var compiled = CompiledModule.CreateNative(
            module,
            helpers,
            image,
            retainIr: options.RetainIr,
            moduleState: options.ModuleState,
            arena: options.CodeArena?.Inner,
            emitPerfMap: options.EmitPerfMap);
        if (startTimestamp != 0)
            JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: true);
        return compiled;
#else
        throw new PlatformNotSupportedException("Native JIT is not supported on netstandard2.0.");
#endif
    }

    /// <summary>
    /// Asynchronously verifies and compiles <paramref name="module"/> into a <see cref="CompiledModule"/>.
    /// On <c>browser-wasm</c>, automatically initializes the Wasm bridge if needed and uses asynchronous
    /// <c>WebAssembly.instantiate</c> to bypass browser main-thread synchronous module size limits (such as Chrome's 4 KB cap).
    /// On desktop and server platforms (x64/ARM64/Interpreter), completes synchronously without allocating a <see cref="Task"/>.
    /// </summary>
    /// <param name="module">The immutable IR module produced by <see cref="IrModuleBuilder.Build"/>.</param>
    /// <param name="helpers">Optional <see cref="HostHelperRegistry"/> supplying managed callbacks.</param>
    /// <param name="backend">The target execution backend (<see cref="JitBackendKind.Auto"/> by default).</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> yielding the compiled <see cref="CompiledModule"/>.</returns>
    public static ValueTask<CompiledModule> CompileAsync(
        IrModule module,
        HostHelperRegistry? helpers = null,
        JitBackendKind backend = JitBackendKind.Auto)
        => CompileAsync(module, helpers, new CompilationOptions { Backend = backend });

    /// <summary>
    /// Asynchronously verifies and compiles <paramref name="module"/> with the given <paramref name="options"/>.
    /// </summary>
    /// <param name="module">The immutable IR module produced by <see cref="IrModuleBuilder.Build"/>.</param>
    /// <param name="options">Compilation options controlling backend selection, IR retention, module state, and code arena.</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> yielding the compiled <see cref="CompiledModule"/>.</returns>
    public static ValueTask<CompiledModule> CompileAsync(IrModule module, CompilationOptions options)
        => CompileAsync(module, helpers: null, options);

    /// <summary>
    /// Asynchronously verifies and compiles <paramref name="module"/> with the given <paramref name="helpers"/> and <paramref name="options"/>.
    /// On <c>browser-wasm</c>, uses asynchronous <c>WebAssembly.instantiate</c> with no module size cap;
    /// on all other platforms, delegates synchronously to <see cref="Compile(IrModule, HostHelperRegistry?, CompilationOptions)"/>.
    /// </summary>
    /// <param name="module">The immutable IR module produced by <see cref="IrModuleBuilder.Build"/>.</param>
    /// <param name="helpers">Optional <see cref="HostHelperRegistry"/> supplying managed callbacks.</param>
    /// <param name="options">Compilation options controlling backend selection, IR retention, module state, and code arena.</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> yielding the compiled <see cref="CompiledModule"/>.</returns>
    public static ValueTask<CompiledModule> CompileAsync(
        IrModule module,
        HostHelperRegistry? helpers,
        CompilationOptions options)
    {
#if NET8_0_OR_GREATER
        if (!OperatingSystem.IsBrowser() || options.Backend == JitBackendKind.Interpreter)
            return new ValueTask<CompiledModule>(Compile(module, helpers, options));

        return CompileBrowserWasmAsync(module, helpers, options);
#else
        return new ValueTask<CompiledModule>(Compile(module, helpers, options));
#endif
    }

#if NET8_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("browser")]
    private static async ValueTask<CompiledModule> CompileBrowserWasmAsync(
        IrModule module,
        HostHelperRegistry? helpers,
        CompilationOptions options)
    {
        ArgumentNullException.ThrowIfNull(module);
        JitMetrics.Initialize();
        long startTimestamp = JitMetrics.IsCompileDurationEnabled ? Stopwatch.GetTimestamp() : 0;

        IrVerifier.Verify(module);

        if (module.ExpectedHelpers.Length > 0)
        {
            if (helpers is null)
                throw new InvalidOperationException($"Module expects {module.ExpectedHelpers.Length} host helpers, but no HostHelperRegistry was provided.");
            helpers.ValidateAgainst(module);
        }

        if (options.Backend is not (JitBackendKind.Auto or JitBackendKind.NativeJit))
            throw new ArgumentOutOfRangeException(nameof(options), $"Unknown backend: {options.Backend}");

        bool ready = WasmBrowserRuntime.IsReady || await WasmBrowserRuntime.InitializeAsync().ConfigureAwait(false);
        if (!ready)
        {
            if (options.Backend == JitBackendKind.NativeJit)
                throw new PlatformNotSupportedException($"Native WebAssembly JIT is not supported in this browser runtime ({RuntimeInformation.OSDescription}).");

            if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            var interpreted = CompiledModule.CreateInterpreted(module, helpers, options.ModuleState);
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: false);
            return interpreted;
        }

        var wasmImage = WasmBaselineCompiler.CompileModule(module);
        var instantiated = await WasmBrowserRuntime.InstantiateAsync(wasmImage).ConfigureAwait(false);
        var compiled = CompiledModule.CreateWasm(
            module,
            helpers,
            instantiated,
            retainIr: options.RetainIr,
            moduleState: options.ModuleState);
        if (startTimestamp != 0)
            JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: true);
        return compiled;
    }
#endif

    /// <summary>
    /// Verifies and compiles <paramref name="module"/> to raw x86-64 machine code bytes without mapping executable memory.
    /// </summary>
    /// <param name="module">The IR module to compile.</param>
    /// <param name="windowsAbi">
    /// Optional ABI override (<see langword="true"/> for Windows x64, <see langword="false"/> for System V AMD64,
    /// or <see langword="null"/> to match the current OS).
    /// </param>
    /// <returns>The emitted x86-64 machine code bytes for inspection, disassembly, or cross-platform testing.</returns>
    public static byte[] EmitX64MachineCode(IrModule module, bool? windowsAbi = null)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        IrVerifier.Verify(module);
        return X64BaselineCompiler.CompileModule(module, forceWindowsAbi: windowsAbi).MachineCode;
    }

    /// <summary>
    /// Verifies and compiles <paramref name="module"/> to raw ARM64 (AArch64) machine code bytes without mapping executable memory.
    /// </summary>
    /// <param name="module">The IR module to compile.</param>
    /// <returns>The emitted AArch64 machine code bytes for inspection, disassembly, or cross-platform testing.</returns>
    public static byte[] EmitArm64MachineCode(IrModule module)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        IrVerifier.Verify(module);
        return Arm64BaselineCompiler.CompileModule(module).MachineCode;
    }

    /// <summary>
    /// Verifies and compiles <paramref name="module"/> to a spec-compliant WebAssembly 2.0 binary module (<c>.wasm</c>)
    /// without instantiating it. Usable on any platform for inspection, ahead-of-time serialization, or execution
    /// in any WebAssembly host (browsers, Node.js, Wasmtime).
    /// </summary>
    /// <param name="module">The IR module to compile.</param>
    /// <returns>The emitted WebAssembly 2.0 binary module bytes starting with <c>\0asm\x01\0\0\0</c>.</returns>
    public static byte[] EmitWasmModule(IrModule module)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        IrVerifier.Verify(module);
        return WasmBaselineCompiler.CompileModule(module).WasmBytes;
    }
}

/// <summary>
/// Thread-safe, atomically ref-counted compiled module owning executable native memory and constant data.
/// </summary>
/// <remarks>
/// <see cref="Dispose"/> marks the module as disposed for new calls but defers unmapping executable memory until all
/// in-flight invocations and active <see cref="ExecutionSession"/> leases complete, preventing use-after-free crashes
/// under concurrent execution.
/// </remarks>
/// <example>
/// <code language="csharp">
/// using var module = JitCompiler.Compile(irModule);
/// using var session = module.CreateSession("evaluate");
/// double value = session.InvokeF64(3.0, 4.0);
/// </code>
/// </example>
public sealed unsafe class CompiledModule : IDisposable
{
    private const int DisposedFlag = unchecked((int)0x8000_0000);
    private const int RefCountMask = 0x7FFF_FFFF;

    private readonly IrModule? _irModule;
    private readonly string[] _functionNames;
    private readonly IrFunctionSignature[] _functionSignatures;
    private readonly int _dataCount;
    private readonly HostHelperRegistry? _helpers;
    private readonly bool _hasManagedHelpers;
    private readonly object? _moduleState;
#if NET8_0_OR_GREATER
    private readonly ExecutableCodeBlock? _codeBlock;
    private readonly WasmModuleHandle? _wasmHandle;
    private readonly int[]? _funcOffsets;
    private readonly nint[]? _directPointers;
    private readonly DirectAbiKind[]? _directAbiKinds;
    private readonly nint[]? _batchSimdPointers;
    private readonly FunctionCallFlags[] _funcCallFlags;
#endif

    // Unmanaged pinned storage for constant data & function pointer table (freed ONLY when refcount hits 0!)
    private void* _unmanagedAllocation;
    private NativeDataDescriptor* _nativeDataDescriptors;
    private byte* _nativeDataArena;
#if NET8_0_OR_GREATER
    private nint* _nativeFuncPointers;
#endif
    private long _unmanagedBytesAllocated;

    private int _state = 1; // Bit 31 = disposed, Bits 0..30 = ref count (1 for module owner)
    private int _statsTracked;
#if NET8_0_OR_GREATER
    private int _fastGuardEnabled; // 0 until first FastExecutionGuard one-shot call on this module
#endif
    private int _reclaimState; // 0 = idle, 1 = draining fast readers, 2 = native resources freed

#if NET8_0_OR_GREATER
    private bool IsNativeBacked => _codeBlock is not null || _wasmHandle is not null;
#else
    private bool IsNativeBacked => false;
#endif

    /// <summary>
    /// Gets the backend actually executing functions in this module (<see cref="JitBackendKind.NativeJit"/> or <see cref="JitBackendKind.Interpreter"/>).
    /// </summary>
    public JitBackendKind ActiveBackend => IsNativeBacked ? JitBackendKind.NativeJit : JitBackendKind.Interpreter;

    /// <summary>
    /// Gets the total size of the emitted native machine code (or WebAssembly module) in bytes, or <c>0</c> when running in interpreter mode.
    /// </summary>
    public int MachineCodeBytes =>
#if NET8_0_OR_GREATER
        _codeBlock?.CodeLength ?? _wasmHandle?.WasmByteLength ?? 0;
#else
        0;
#endif

    /// <summary>
    /// Gets a value indicating whether <see cref="Dispose"/> has been called on this module.
    /// </summary>
    public bool IsDisposed => (Volatile.Read(ref _state) & DisposedFlag) != 0;

    /// <summary>
    /// Gets the number of currently active execution leases (in-flight calls, open <see cref="ExecutionSession"/>
    /// instances, and open <see cref="ExecutionHandle"/> instances).
    /// </summary>
    public int ActiveExecutionCount
    {
        get
        {
            int state = Volatile.Read(ref _state);
            int leased = Math.Max(0, (state & RefCountMask) - ((state & DisposedFlag) != 0 ? 0 : 1));
#if NET8_0_OR_GREATER
            if (Volatile.Read(ref _fastGuardEnabled) != 0)
                leased += FastExecutionGuard.CountActiveThreads(this);
#endif
            return leased;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the verified <see cref="Ir.IrModule"/> was retained on this module.
    /// Always <see langword="true"/> when <see cref="ActiveBackend"/> is <see cref="JitBackendKind.Interpreter"/>,
    /// and <see langword="false"/> when compiled natively with <see cref="CompilationOptions.RetainIr"/> set to <see langword="false"/>.
    /// </summary>
    public bool HasRetainedIr => _irModule is not null;

    /// <summary>
    /// Gets the verified <see cref="Ir.IrModule"/> from which this compiled module was produced.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown if this module was compiled natively with <see cref="CompilationOptions.RetainIr"/> set to <see langword="false"/>.
    /// Use <see cref="HasRetainedIr"/> or <see cref="TryGetIrModule"/> to check safely.
    /// </exception>
    public IrModule IrModule => _irModule ?? throw new InvalidOperationException(
        "The IR module was released after native compilation because CompilationOptions.RetainIr was set to false.");

    /// <summary>
    /// Attempts to retrieve the verified <see cref="Ir.IrModule"/> if it was retained after compilation.
    /// </summary>
    /// <param name="module">When this method returns <see langword="true"/>, contains the retained <see cref="Ir.IrModule"/>.</param>
    /// <returns><see langword="true"/> if the IR was retained; otherwise <see langword="false"/>.</returns>
    public bool TryGetIrModule([NotNullWhen(true)] out IrModule? module)
    {
        module = _irModule;
        return module is not null;
    }

    /// <summary>
    /// Gets the optional immutable per-module state supplied via <see cref="CompilationOptions.ModuleState"/>.
    /// </summary>
    public object? ModuleState => _moduleState;

    internal IrFunctionSignature GetFunctionSignature(int funcIndex) => _functionSignatures[funcIndex];

    internal const long AutoSuppressMaxFuel = 4_096;
    internal const int AutoSuppressMaxAcyclicScanBytes = 131_072;
    internal const ulong AutoSuppressMaxCyclicScanWork = 1_048_576UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ComputeSuppressFlags(
        FunctionCallFlags flags,
        bool explicitSuppress,
        long effectiveFuel,
        out bool alwaysSuppressGc,
        out bool autoSuppressSmallBuffer)
    {
        if ((flags & FunctionCallFlags.PureAcyclicLeaf) != 0)
        {
            alwaysSuppressGc = true;
            autoSuppressSmallBuffer = false;
            return;
        }

        if ((flags & FunctionCallFlags.NoManagedCallbacks) == 0)
        {
            alwaysSuppressGc = false;
            autoSuppressSmallBuffer = false;
            return;
        }

        if (explicitSuppress)
        {
            alwaysSuppressGc = true;
            autoSuppressSmallBuffer = false;
            return;
        }

        bool usesScan = (flags & FunctionCallFlags.UsesScanIntrinsics) != 0;
        if ((flags & FunctionCallFlags.HasCycles) == 0)
        {
            alwaysSuppressGc = !usesScan;
            autoSuppressSmallBuffer = usesScan;
            return;
        }

        if ((flags & FunctionCallFlags.FuelBounded) != 0 && (ulong)effectiveFuel <= (ulong)AutoSuppressMaxFuel)
        {
            alwaysSuppressGc = !usesScan;
            autoSuppressSmallBuffer = usesScan;
            return;
        }

        alwaysSuppressGc = false;
        autoSuppressSmallBuffer = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSuppressGcTransition(
        FunctionCallFlags flags,
        bool explicitSuppress,
        long effectiveFuel,
        NativeBufferDescriptor* buffers,
        int bufferCount)
    {
        if ((flags & FunctionCallFlags.PureAcyclicLeaf) != 0)
            return true;

        if ((flags & FunctionCallFlags.NoManagedCallbacks) == 0)
            return false;

        if (explicitSuppress)
            return true;

        if ((flags & FunctionCallFlags.HasCycles) == 0)
        {
            if ((flags & FunctionCallFlags.UsesScanIntrinsics) == 0)
                return true;

            return ComputeTotalBufferBytes(buffers, bufferCount) <= (ulong)AutoSuppressMaxAcyclicScanBytes;
        }

        if ((flags & FunctionCallFlags.FuelBounded) != 0 && (ulong)effectiveFuel <= (ulong)AutoSuppressMaxFuel)
        {
            if ((flags & FunctionCallFlags.UsesScanIntrinsics) == 0)
                return true;

            return (ulong)effectiveFuel * ComputeTotalBufferBytes(buffers, bufferCount) <= AutoSuppressMaxCyclicScanWork;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSuppressSmallBufferScan(
        FunctionCallFlags flags,
        long effectiveFuel,
        NativeBufferDescriptor* buffers,
        int bufferCount)
    {
        ulong totalBytes = ComputeTotalBufferBytes(buffers, bufferCount);
        if ((flags & FunctionCallFlags.HasCycles) == 0)
            return totalBytes <= (ulong)AutoSuppressMaxAcyclicScanBytes;

        return (ulong)effectiveFuel * totalBytes <= AutoSuppressMaxCyclicScanWork;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeTotalBufferBytes(NativeBufferDescriptor* buffers, int bufferCount)
    {
        if (bufferCount <= 0 || buffers is null)
            return 0;
        if (bufferCount == 1)
            return (uint)buffers[0].ByteLength;
        ulong total = 0;
        for (int i = 0; i < bufferCount; i++)
            total += (uint)buffers[i].ByteLength;
        return total;
    }

#if NET8_0_OR_GREATER
    private CompiledModule(
        IrModule irModule,
        HostHelperRegistry? helpers,
        ExecutableCodeBlock? codeBlock,
        WasmModuleHandle? wasmHandle,
        int[]? funcOffsets,
        int[]? directOffsets,
        DirectAbiKind[]? directAbiKinds,
        int[]? batchSimdOffsets,
        nint[]? wasmStandardPtrs,
        nint[]? wasmDirectPtrs,
        bool retainIr,
        object? moduleState,
        bool? imageHardwareFloorCeil = null,
        bool? imageHardwareFma = null)
    {
        int fnCount = irModule.Functions.Length;
        _functionNames = new string[fnCount];
        _functionSignatures = new IrFunctionSignature[fnCount];
        for (int i = 0; i < fnCount; i++)
        {
            _functionNames[i] = irModule.Functions[i].Name;
            _functionSignatures[i] = irModule.Functions[i].Signature;
        }
        _dataCount = irModule.ConstData.Length;

        _helpers = helpers;
        _hasManagedHelpers = helpers is not null && (codeBlock is not null ? helpers.HasAnyManagedHelpers : helpers.Count > 0);
        _moduleState = moduleState;
        _codeBlock = codeBlock;
        _wasmHandle = wasmHandle;
        _funcOffsets = funcOffsets;
        _funcCallFlags = ComputeFunctionCallFlags(irModule, codeBlock is not null, directOffsets, wasmDirectPtrs, imageHardwareFloorCeil, imageHardwareFma);

        if (codeBlock is not null && directOffsets is not null)
        {
            nint baseAddr = codeBlock.BaseAddress;
            _directPointers = new nint[directOffsets.Length];
            _directAbiKinds = directAbiKinds;
            for (int i = 0; i < directOffsets.Length; i++)
            {
                if (directOffsets[i] >= 0)
                    _directPointers[i] = baseAddr + directOffsets[i];
            }
        }
        else if (wasmDirectPtrs is not null)
        {
            _directPointers = wasmDirectPtrs;
            _directAbiKinds = directAbiKinds;
        }

        if (codeBlock is not null && batchSimdOffsets is not null)
        {
            nint baseAddr = codeBlock.BaseAddress;
            _batchSimdPointers = new nint[batchSimdOffsets.Length];
            for (int i = 0; i < batchSimdOffsets.Length; i++)
            {
                if (batchSimdOffsets[i] >= 0)
                    _batchSimdPointers[i] = baseAddr + batchSimdOffsets[i];
            }
        }

        AllocateUnmanagedTables(irModule, wasmStandardPtrs);

        // Interpreter always needs the IR at runtime; native/Wasm modules can drop the IR graph to save GC heap.
        _irModule = (!IsNativeBacked || retainIr) ? irModule : null;

        JitMemoryTracker.OnModuleCreated(MachineCodeBytes, _unmanagedBytesAllocated);
        _statsTracked = 1;
    }

    internal FunctionCallFlags GetCallFlags(int funcIndex) => _funcCallFlags[funcIndex];

    internal DirectAbiKind GetDirectAbiKind(int funcIndex)
        => _directPointers is not null && _directPointers[funcIndex] != 0
            ? (_directAbiKinds is not null ? _directAbiKinds[funcIndex] : DirectAbiKind.F64)
            : DirectAbiKind.None;

    internal bool HasDirectF64FastPath(int funcIndex)
        => GetDirectAbiKind(funcIndex) == DirectAbiKind.F64;

    internal bool HasDirectAbiFastPath(int funcIndex)
        => GetDirectAbiKind(funcIndex) != DirectAbiKind.None;

    internal bool HasBatchSimdFastPath(int funcIndex)
        => _batchSimdPointers is not null && _batchSimdPointers[funcIndex] != 0;

    internal nint GetBatchSimdPointer(int funcIndex)
        => _batchSimdPointers is not null ? _batchSimdPointers[funcIndex] : 0;

    private static FunctionCallFlags[] ComputeFunctionCallFlags(
        IrModule module,
        bool hasNativeCodeBlock,
        int[]? directOffsets,
        nint[]? wasmDirectPtrs,
        bool? imageHardwareFloorCeil,
        bool? imageHardwareFma)
    {
        bool hasHardwareFloorCeil = imageHardwareFloorCeil ?? (!X86Base.X64.IsSupported || X64CpuFeatures.HasSse41);
        bool hasHardwareFma = imageHardwareFma ?? (!X86Base.X64.IsSupported || X64CpuFeatures.HasFma);
        return DirectF64AbiAnalyzer.AnalyzeCallFlags(
            module,
            hasNativeCodeBlock,
            hasHardwareFloorCeil,
            hasHardwareFma,
            BuiltInRuntimeHelpers.UsingNativeScanStubs,
            directOffsets,
            wasmDirectPtrs);
    }

    internal static CompiledModule CreateInterpreted(IrModule module, HostHelperRegistry? helpers, object? moduleState = null)
        => new(module, helpers, null, null, null, null, null, null, null, null, retainIr: true, moduleState);

    internal static CompiledModule CreateNative(
        IrModule module,
        HostHelperRegistry? helpers,
        CompiledNativeImage image,
        bool retainIr = true,
        object? moduleState = null,
        ExecutableCodeArena? arena = null,
        bool emitPerfMap = false)
    {
        var block = ExecutableCodeBlock.AllocateAndSeal(image.CodeSpan, arena);
        try
        {
            var compiled = new CompiledModule(
                module,
                helpers,
                block,
                null,
                image.FunctionOffsets,
                image.DirectF64Offsets,
                image.DirectAbiKinds,
                image.BatchSimdOffsets,
                null,
                null,
                retainIr,
                moduleState,
                image.HasHardwareFloorCeil,
                image.HasHardwareFma);

            if (PerfMapWriter.IsEnabled(emitPerfMap))
                PerfMapWriter.TryEmitModule(block.BaseAddress, module, image);

            return compiled;
        }
        catch
        {
            block.Dispose();
            throw;
        }
    }

    internal static CompiledModule CreateWasm(
        IrModule module,
        HostHelperRegistry? helpers,
        WasmInstantiatedModule instantiated,
        bool retainIr = true,
        object? moduleState = null)
    {
        try
        {
            return new CompiledModule(
                module,
                helpers,
                codeBlock: null,
                wasmHandle: instantiated.Handle,
                funcOffsets: null,
                directOffsets: null,
                directAbiKinds: instantiated.DirectAbiKinds,
                batchSimdOffsets: null,
                wasmStandardPtrs: instantiated.StandardPointers,
                wasmDirectPtrs: instantiated.DirectF64Pointers,
                retainIr: retainIr,
                moduleState: moduleState);
        }
        catch
        {
            instantiated.Handle.Dispose();
            throw;
        }
    }

    private void AllocateUnmanagedTables(IrModule irModule, nint[]? wasmStandardPtrs)
    {
        nuint arenaBytes = 0;
        nuint descBytes = 0;
        int dataCount = irModule.ConstData.Length;
        if (dataCount > 0)
        {
            for (int i = 0; i < dataCount; i++)
                arenaBytes += (nuint)((irModule.ConstData[i].Length + 15) & ~15);
            if (arenaBytes == 0) arenaBytes = 16;
            descBytes = (nuint)(((dataCount * sizeof(NativeDataDescriptor)) + 15) & ~15);
        }

        int funcPtrCount = 0;
        if (_codeBlock is not null && _funcOffsets is not null && _funcOffsets.Length > 0)
        {
            for (int i = 0; i < _funcOffsets.Length; i++)
            {
                if (_funcOffsets[i] >= 0)
                {
                    funcPtrCount = _funcOffsets.Length;
                    break;
                }
            }
        }
        else if (_wasmHandle is not null && wasmStandardPtrs is not null && wasmStandardPtrs.Length > 0)
        {
            for (int i = 0; i < wasmStandardPtrs.Length; i++)
            {
                if (wasmStandardPtrs[i] != 0)
                {
                    funcPtrCount = wasmStandardPtrs.Length;
                    break;
                }
            }
        }

        nuint funcPtrBytes = (nuint)(funcPtrCount * sizeof(nint));
        nuint logicalBytes = arenaBytes + descBytes + funcPtrBytes;
        if (logicalBytes == 0)
        {
            _unmanagedBytesAllocated = 0;
            return;
        }

        nuint alignPad = arenaBytes > 0 ? (nuint)15 : 0;
        void* raw = NativeMemory.Alloc(logicalBytes + alignPad);
        _unmanagedAllocation = raw;
        _unmanagedBytesAllocated = (long)logicalBytes;

        byte* ptr = arenaBytes > 0
            ? (byte*)(((nuint)raw + 15) & ~(nuint)15)
            : (byte*)raw;

        if (dataCount > 0)
        {
            _nativeDataArena = ptr;
            _nativeDataDescriptors = (NativeDataDescriptor*)(ptr + arenaBytes);

            nuint cursor = 0;
            for (int i = 0; i < dataCount; i++)
            {
                var blob = irModule.ConstData[i];
                byte* dst = _nativeDataArena + cursor;
                int alignedLen = (blob.Length + 15) & ~15;
                if (blob.Length > 0)
                    blob.AsSpan().CopyTo(new Span<byte>(dst, blob.Length));
                if (alignedLen > blob.Length)
                    new Span<byte>(dst + blob.Length, alignedLen - blob.Length).Clear();
                _nativeDataDescriptors[i] = new NativeDataDescriptor { Ptr = dst, ByteLength = blob.Length };
                cursor += (nuint)alignedLen;
            }
            if (cursor == 0)
                new Span<byte>(_nativeDataArena, 16).Clear();

            ptr += arenaBytes + descBytes;
        }

        if (funcPtrCount > 0)
        {
            _nativeFuncPointers = (nint*)ptr;
            if (_codeBlock is not null && _funcOffsets is not null)
            {
                nint baseAddr = _codeBlock.BaseAddress;
                for (int i = 0; i < funcPtrCount; i++)
                    _nativeFuncPointers[i] = _funcOffsets[i] >= 0 ? (baseAddr + _funcOffsets[i]) : 0;
            }
            else if (wasmStandardPtrs is not null)
            {
                for (int i = 0; i < funcPtrCount; i++)
                    _nativeFuncPointers[i] = wasmStandardPtrs[i];
            }
        }
    }
#else
    private CompiledModule(IrModule irModule, HostHelperRegistry? helpers, object? moduleState)
    {
        int fnCount = irModule.Functions.Length;
        _functionNames = new string[fnCount];
        _functionSignatures = new IrFunctionSignature[fnCount];
        for (int i = 0; i < fnCount; i++)
        {
            _functionNames[i] = irModule.Functions[i].Name;
            _functionSignatures[i] = irModule.Functions[i].Signature;
        }
        _dataCount = irModule.ConstData.Length;
        _helpers = helpers;
        _hasManagedHelpers = helpers is not null && helpers.Count > 0;
        _moduleState = moduleState;
        _irModule = irModule;

        AllocateUnmanagedDataNetStandard(irModule);

        JitMemoryTracker.OnModuleCreated(0, _unmanagedBytesAllocated);
        _statsTracked = 1;
    }

    internal FunctionCallFlags GetCallFlags(int funcIndex) => FunctionCallFlags.None;
    internal DirectAbiKind GetDirectAbiKind(int funcIndex) => DirectAbiKind.None;
    internal bool HasDirectF64FastPath(int funcIndex) => false;
    internal bool HasDirectAbiFastPath(int funcIndex) => false;
    internal bool HasBatchSimdFastPath(int funcIndex) => false;
    internal nint GetBatchSimdPointer(int funcIndex) => 0;

    internal static CompiledModule CreateInterpreted(IrModule module, HostHelperRegistry? helpers, object? moduleState = null)
        => new(module, helpers, moduleState);

    private void AllocateUnmanagedDataNetStandard(IrModule irModule)
    {
        int dataCount = irModule.ConstData.Length;
        if (dataCount == 0)
        {
            _unmanagedBytesAllocated = 0;
            return;
        }

        nuint arenaBytes = 0;
        for (int i = 0; i < dataCount; i++)
            arenaBytes += (nuint)((irModule.ConstData[i].Length + 15) & ~15);
        if (arenaBytes == 0) arenaBytes = 16;

        nuint descBytes = (nuint)(((dataCount * sizeof(NativeDataDescriptor)) + 15) & ~15);
        nuint logicalBytes = arenaBytes + descBytes;

        void* raw = NetStandardPolyfills.Alloc(logicalBytes + 15);
        _unmanagedAllocation = raw;
        _unmanagedBytesAllocated = (long)logicalBytes;

        byte* ptr = (byte*)(((nuint)raw + 15) & ~(nuint)15);
        _nativeDataArena = ptr;
        _nativeDataDescriptors = (NativeDataDescriptor*)(ptr + arenaBytes);

        nuint cursor = 0;
        for (int i = 0; i < dataCount; i++)
        {
            var blob = irModule.ConstData[i];
            byte* dst = _nativeDataArena + cursor;
            int alignedLen = (blob.Length + 15) & ~15;
            if (blob.Length > 0)
                blob.AsSpan().CopyTo(new Span<byte>(dst, blob.Length));
            if (alignedLen > blob.Length)
                new Span<byte>(dst + blob.Length, alignedLen - blob.Length).Clear();
            _nativeDataDescriptors[i] = new NativeDataDescriptor { Ptr = dst, ByteLength = blob.Length };
            cursor += (nuint)alignedLen;
        }
        if (cursor == 0)
            new Span<byte>(_nativeDataArena, 16).Clear();
    }
#endif

    /// <summary>
    /// Gets a lightweight <see cref="CompiledFunction"/> handle for the function identified by <paramref name="funcId"/>.
    /// </summary>
    /// <param name="funcId">The function identifier returned by <see cref="IrModuleBuilder.DefineFunction"/>.</param>
    /// <returns>A <see cref="CompiledFunction"/> handle bound to this module.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this module has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="funcId"/> is out of range.</exception>
    public CompiledFunction GetFunction(FuncId funcId)
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(CompiledModule));
        if ((uint)funcId.Index >= (uint)_functionSignatures.Length)
            throw new ArgumentOutOfRangeException(nameof(funcId));
        return new CompiledFunction(this, funcId.Index, _functionSignatures[funcId.Index]);
    }

    /// <summary>
    /// Gets a lightweight <see cref="CompiledFunction"/> handle for the function named <paramref name="name"/>.
    /// </summary>
    /// <param name="name">The function name passed to <see cref="IrModuleBuilder.DefineFunction"/>.</param>
    /// <returns>A <see cref="CompiledFunction"/> handle bound to this module.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this module has been disposed.</exception>
    /// <exception cref="KeyNotFoundException">Thrown if no function with the specified name exists in this module.</exception>
    public CompiledFunction GetFunction(string name)
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(CompiledModule));
        for (int i = 0; i < _functionNames.Length; i++)
        {
            if (_functionNames[i] == name)
                return new CompiledFunction(this, i, _functionSignatures[i]);
        }
        throw new KeyNotFoundException($"Function '{name}' not found in compiled module.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ModuleExecutionLease EnterExecution()
    {
        EnterExecutionCore();
        return new ModuleExecutionLease(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnterExecutionCore()
    {
        int cur = Volatile.Read(ref _state);
        if (cur > 0 && Interlocked.CompareExchange(ref _state, cur + 1, cur) == cur)
            return;
        EnterExecutionSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnterExecutionSlow()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _state);
            if ((cur & DisposedFlag) != 0 || (cur & RefCountMask) == 0)
                ThrowModuleDisposed();
            if (Interlocked.CompareExchange(ref _state, cur + 1, cur) == cur)
                return;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowModuleDisposed()
        => throw new ObjectDisposedException(nameof(CompiledModule), "Cannot invoke a function on a disposed CompiledModule.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ReleaseExecution()
    {
        int cur = Volatile.Read(ref _state);
        if (cur > 1 && Interlocked.CompareExchange(ref _state, cur - 1, cur) == cur)
            return;
        ReleaseExecutionSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseExecutionSlow()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _state);
            int refs = cur & RefCountMask;
            if (refs <= 0) return;
            int next = (cur & DisposedFlag) | (refs - 1);
            if (Interlocked.CompareExchange(ref _state, next, cur) == cur)
            {
                if (refs - 1 == 0)
                    TryReclaimNativeResources();
                return;
            }
        }
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnableFastGuard()
    {
        // Full fence ensures either Dispose() observes _fastGuardEnabled == 1 and runs MemoryBarrierProcessWide(),
        // or this reader's subsequent Volatile.Read(ref _state) observes DisposedFlag and aborts before entering native code.
        Interlocked.Exchange(ref _fastGuardEnabled, 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnFastReaderExitedDisposed()
    {
        TryReclaimNativeResources();
    }
#endif

    private void TryReclaimNativeResources()
    {
#if NET8_0_OR_GREATER
        var spinner = new SpinWait();
        while (true)
        {
            int reclaim = Volatile.Read(ref _reclaimState);
            if (reclaim == 2)
                return;

            int curState = Volatile.Read(ref _state);
            if ((curState & DisposedFlag) == 0 || (curState & RefCountMask) != 0)
                return;

            if (Interlocked.CompareExchange(ref _reclaimState, 1, 0) == 0)
            {
                curState = Volatile.Read(ref _state);
                if ((curState & DisposedFlag) == 0 || (curState & RefCountMask) != 0)
                {
                    Volatile.Write(ref _reclaimState, 0);
                    return;
                }

                bool canFree;
                if (Volatile.Read(ref _fastGuardEnabled) == 0)
                {
                    canFree = true;
                }
                else
                {
                    Interlocked.MemoryBarrierProcessWide();
                    canFree = !FastExecutionGuard.IsModuleActiveOnAnyThread(this);
                }

                if (canFree)
                {
                    Volatile.Write(ref _reclaimState, 2);
                    FreeAllNativeResources();
                    return;
                }

                // At least one fast-path reader is still active; release claim so the last exiting reader reclaims.
                Volatile.Write(ref _reclaimState, 0);
                return;
            }

            spinner.SpinOnce();
        }
#else
        if (Interlocked.Exchange(ref _reclaimState, 2) != 2)
            FreeAllNativeResources();
#endif
    }

    /// <summary>
    /// Marks this module as disposed and releases executable memory once all active execution leases finish.
    /// </summary>
    public void Dispose()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _state);
            if ((cur & DisposedFlag) != 0) return;
            int nextRefs = (cur & RefCountMask) - 1;
            int next = DisposedFlag | nextRefs;
            if (Interlocked.CompareExchange(ref _state, next, cur) == cur)
            {
                if (nextRefs == 0)
                    TryReclaimNativeResources();
                GC.SuppressFinalize(this);
                return;
            }
        }
    }

    private void FreeAllNativeResources()
    {
#if NET8_0_OR_GREATER
        _codeBlock?.Dispose();
        _wasmHandle?.Dispose();

        if (_unmanagedAllocation is not null)
        {
            _nativeDataDescriptors = null;
            _nativeDataArena = null;
            _nativeFuncPointers = null;
            NativeMemory.Free(_unmanagedAllocation);
            _unmanagedAllocation = null;
        }
#else
        if (_unmanagedAllocation is not null)
        {
            _nativeDataDescriptors = null;
            _nativeDataArena = null;
            NetStandardPolyfills.Free(_unmanagedAllocation);
            _unmanagedAllocation = null;
        }
#endif

        if (Interlocked.Exchange(ref _statsTracked, 0) == 1)
            JitMemoryTracker.OnModuleFreed(MachineCodeBytes, _unmanagedBytesAllocated);
    }

    /// <summary>
    /// Releases unmanaged executable code and constant data resources if <see cref="Dispose"/> was not called.
    /// </summary>
    ~CompiledModule()
    {
        if (Interlocked.Exchange(ref _reclaimState, 2) != 2)
            FreeAllNativeResources();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long ExecuteScalar(long arg0, long arg1, long arg2, long arg3, ExecutionOptions options, object? callState = null)
        => ExecuteRaw4(0, null, 0, arg0, arg1, arg2, arg3, in options, null, callState);

    internal long ExecuteScalar8(
        long arg0, long arg1, long arg2, long arg3,
        long arg4, long arg5, long arg6, long arg7,
        ExecutionOptions options, object? callState = null)
        => ExecuteRaw(0, null, 0, arg0, arg1, arg2, arg3, options, null, callState, arg4, arg5, arg6, arg7);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double ExecuteF64(
        int funcIndex,
        double arg0,
        double arg1,
        double arg2,
        double arg3,
        ExecutionOptions? options,
        HandleTable? handleTable = null,
        object? callState = null)
    {
#if NET8_0_OR_GREATER
        if (_directPointers is not null)
        {
            nint directPtr = _directPointers[funcIndex];
            if (directPtr != 0)
            {
                var kind = _directAbiKinds is not null ? _directAbiKinds[funcIndex] : DirectAbiKind.F64;
                if (kind == DirectAbiKind.F64)
                {
                    if (Volatile.Read(ref _fastGuardEnabled) == 0)
                        EnableFastGuard();
                    var slot = FastExecutionGuard.GetOrCreateThreadSlot();
                    if (slot.ActiveModule is null)
                    {
                        Volatile.Write(ref slot.ActiveModule, this);
                        if (Volatile.Read(ref _state) > 0)
                        {
                            double res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)directPtr)(arg0, arg1, arg2, arg3);
                            Volatile.Write(ref slot.ActiveModule, null);
                            if (Volatile.Read(ref _state) < 0)
                                OnFastReaderExitedDisposed();
                            return res;
                        }
                        Volatile.Write(ref slot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                    }

                    return InvokeDirectF64Reentrant(directPtr, arg0, arg1, arg2, arg3);
                }
                if (kind == DirectAbiKind.Scalar64)
                {
                    long raw = InvokeDirectRawGuarded(
                        DirectAbiKind.Scalar64,
                        directPtr,
                        BitConverter.DoubleToInt64Bits(arg0),
                        BitConverter.DoubleToInt64Bits(arg1),
                        BitConverter.DoubleToInt64Bits(arg2),
                        BitConverter.DoubleToInt64Bits(arg3));
                    return BitConverter.Int64BitsToDouble(raw);
                }
            }
        }
#endif

        return ExecuteF64Fallback(funcIndex, arg0, arg1, arg2, arg3, options, handleTable, callState);
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeDirectF64Reentrant(nint directPtr, double arg0, double arg1, double arg2, double arg3)
    {
        EnterExecutionCore();
        double res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)directPtr)(arg0, arg1, arg2, arg3);
        ReleaseExecution();
        return res;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int InvokeDirectF64PredicateReentrant(nint directPtr, double arg0, double arg1, double arg2, double arg3)
    {
        EnterExecutionCore();
        int res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)directPtr)(arg0, arg1, arg2, arg3);
        ReleaseExecution();
        return res;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float InvokeDirectF32Reentrant(nint directPtr, float arg0, float arg1, float arg2, float arg3)
    {
        EnterExecutionCore();
        float res = ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)directPtr)(arg0, arg1, arg2, arg3);
        ReleaseExecution();
        return res;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long InvokeDirectRawGuarded(DirectAbiKind kind, nint directPtr, long arg0, long arg1, long arg2, long arg3)
    {
        if (Volatile.Read(ref _fastGuardEnabled) == 0)
            EnableFastGuard();
        var slot = FastExecutionGuard.GetOrCreateThreadSlot();
        if (slot.ActiveModule is null)
        {
            Volatile.Write(ref slot.ActiveModule, this);
            if (Volatile.Read(ref _state) > 0)
            {
                long res = InvokeDirectAsRaw(kind, directPtr, arg0, arg1, arg2, arg3);
                Volatile.Write(ref slot.ActiveModule, null);
                if (Volatile.Read(ref _state) < 0)
                    OnFastReaderExitedDisposed();
                return res;
            }
            Volatile.Write(ref slot.ActiveModule, null);
            OnFastReaderExitedDisposed();
            ThrowModuleDisposed();
        }

        return InvokeDirectRawReentrant(kind, directPtr, arg0, arg1, arg2, arg3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeDirectRawReentrant(DirectAbiKind kind, nint directPtr, long arg0, long arg1, long arg2, long arg3)
    {
        EnterExecutionCore();
        long res = InvokeDirectAsRaw(kind, directPtr, arg0, arg1, arg2, arg3);
        ReleaseExecution();
        return res;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeNativeReentrant(int funcIndex, NativeExecContext* ctx, long arg0, long arg1, long arg2, long arg3, bool suppressGc)
    {
        EnterExecutionCore();
        nint fnPtr = _nativeFuncPointers![funcIndex];
        long res = suppressGc
            ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(ctx, arg0, arg1, arg2, arg3)
            : InvokeStandardWithGcTransition(fnPtr, ctx, arg0, arg1, arg2, arg3);
        ReleaseExecution();
        return res;
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double ExecuteF64Fallback(
        int funcIndex,
        double arg0,
        double arg1,
        double arg2,
        double arg3,
        ExecutionOptions? options,
        HandleTable? handleTable,
        object? callState)
    {
        long bits;
        if (options.HasValue)
        {
            var opt = options.GetValueOrDefault();
            bits = ExecuteRaw4(
                funcIndex, null, 0,
                BitConverter.DoubleToInt64Bits(arg0),
                BitConverter.DoubleToInt64Bits(arg1),
                BitConverter.DoubleToInt64Bits(arg2),
                BitConverter.DoubleToInt64Bits(arg3),
                in opt, handleTable, callState);
        }
        else
        {
            bits = ExecuteRaw4(
                funcIndex, null, 0,
                BitConverter.DoubleToInt64Bits(arg0),
                BitConverter.DoubleToInt64Bits(arg1),
                BitConverter.DoubleToInt64Bits(arg2),
                BitConverter.DoubleToInt64Bits(arg3),
                in ExecutionOptions.Default, handleTable, callState);
        }
        return BitConverter.Int64BitsToDouble(bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ExecuteF64Predicate(
        int funcIndex,
        double arg0,
        double arg1,
        double arg2,
        double arg3,
        ExecutionOptions? options,
        HandleTable? handleTable = null,
        object? callState = null)
    {
#if NET8_0_OR_GREATER
        if (_directPointers is not null)
        {
            nint directPtr = _directPointers[funcIndex];
            if (directPtr != 0 && _directAbiKinds is not null && _directAbiKinds[funcIndex] == DirectAbiKind.F64Predicate)
            {
                if (Volatile.Read(ref _fastGuardEnabled) == 0)
                    EnableFastGuard();
                var slot = FastExecutionGuard.GetOrCreateThreadSlot();
                if (slot.ActiveModule is null)
                {
                    Volatile.Write(ref slot.ActiveModule, this);
                    if (Volatile.Read(ref _state) > 0)
                    {
                        int res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)directPtr)(arg0, arg1, arg2, arg3);
                        Volatile.Write(ref slot.ActiveModule, null);
                        if (Volatile.Read(ref _state) < 0)
                            OnFastReaderExitedDisposed();
                        return res;
                    }
                    Volatile.Write(ref slot.ActiveModule, null);
                    OnFastReaderExitedDisposed();
                    ThrowModuleDisposed();
                }

                return InvokeDirectF64PredicateReentrant(directPtr, arg0, arg1, arg2, arg3);
            }
        }
#endif
        var opt = options ?? ExecutionOptions.Default;
        return (int)ExecuteRaw4(
            funcIndex, null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3),
            in opt, handleTable, callState);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float ExecuteF32(
        int funcIndex,
        float arg0,
        float arg1,
        float arg2,
        float arg3,
        ExecutionOptions? options,
        HandleTable? handleTable = null,
        object? callState = null)
    {
#if NET8_0_OR_GREATER
        if (_directPointers is not null)
        {
            nint directPtr = _directPointers[funcIndex];
            if (directPtr != 0)
            {
                var kind = _directAbiKinds is not null ? _directAbiKinds[funcIndex] : DirectAbiKind.F64;
                if (kind == DirectAbiKind.F32)
                {
                    if (Volatile.Read(ref _fastGuardEnabled) == 0)
                        EnableFastGuard();
                    var slot = FastExecutionGuard.GetOrCreateThreadSlot();
                    if (slot.ActiveModule is null)
                    {
                        Volatile.Write(ref slot.ActiveModule, this);
                        if (Volatile.Read(ref _state) > 0)
                        {
                            float res = ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)directPtr)(arg0, arg1, arg2, arg3);
                            Volatile.Write(ref slot.ActiveModule, null);
                            if (Volatile.Read(ref _state) < 0)
                                OnFastReaderExitedDisposed();
                            return res;
                        }
                        Volatile.Write(ref slot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                    }

                    return InvokeDirectF32Reentrant(directPtr, arg0, arg1, arg2, arg3);
                }
                if (kind == DirectAbiKind.Scalar64)
                {
                    long raw = InvokeDirectRawGuarded(
                        DirectAbiKind.Scalar64,
                        directPtr,
                        (uint)BitConverter.SingleToInt32Bits(arg0),
                        (uint)BitConverter.SingleToInt32Bits(arg1),
                        (uint)BitConverter.SingleToInt32Bits(arg2),
                        (uint)BitConverter.SingleToInt32Bits(arg3));
                    return BitConverter.Int32BitsToSingle((int)raw);
                }
            }
        }
#endif
        return ExecuteF32Fallback(funcIndex, arg0, arg1, arg2, arg3, options, handleTable, callState);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float ExecuteF32Fallback(
        int funcIndex,
        float arg0,
        float arg1,
        float arg2,
        float arg3,
        ExecutionOptions? options,
        HandleTable? handleTable,
        object? callState)
    {
        var opt = options ?? ExecutionOptions.Default;
        long bits = ExecuteRaw4(
            funcIndex, null, 0,
            (uint)BitConverter.SingleToInt32Bits(arg0),
            (uint)BitConverter.SingleToInt32Bits(arg1),
            (uint)BitConverter.SingleToInt32Bits(arg2),
            (uint)BitConverter.SingleToInt32Bits(arg3),
            in opt, handleTable, callState);
        return BitConverter.Int32BitsToSingle((int)bits);
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long InvokeDirectAsRaw(DirectAbiKind kind, nint directPtr, long arg0, long arg1, long arg2, long arg3)
    {
        return kind switch
        {
            DirectAbiKind.Scalar64 => ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)directPtr)(arg0, arg1, arg2, arg3),
            DirectAbiKind.F64 => BitConverter.DoubleToInt64Bits(
                ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)directPtr)(
                    BitConverter.Int64BitsToDouble(arg0),
                    BitConverter.Int64BitsToDouble(arg1),
                    BitConverter.Int64BitsToDouble(arg2),
                    BitConverter.Int64BitsToDouble(arg3))),
            DirectAbiKind.F64Predicate => ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)directPtr)(
                BitConverter.Int64BitsToDouble(arg0),
                BitConverter.Int64BitsToDouble(arg1),
                BitConverter.Int64BitsToDouble(arg2),
                BitConverter.Int64BitsToDouble(arg3)),
            DirectAbiKind.F32 => (uint)BitConverter.SingleToInt32Bits(
                ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)directPtr)(
                    BitConverter.Int32BitsToSingle((int)arg0),
                    BitConverter.Int32BitsToSingle((int)arg1),
                    BitConverter.Int32BitsToSingle((int)arg2),
                    BitConverter.Int32BitsToSingle((int)arg3))),
            _ => 0,
        };
    }
#endif

    internal long ExecuteWithHandles(HandleTable handles, long arg0, long arg1, long arg2, long arg3, ExecutionOptions options, object? callState = null)
        => ExecuteRaw4(0, null, 0, arg0, arg1, arg2, arg3, in options, handles, callState);

    internal long ExecuteWithHandles8(
        HandleTable handles,
        long arg0, long arg1, long arg2, long arg3,
        long arg4, long arg5, long arg6, long arg7,
        ExecutionOptions options, object? callState = null)
        => ExecuteRaw(0, null, 0, arg0, arg1, arg2, arg3, options, handles, callState, arg4, arg5, arg6, arg7);

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long ExecuteRaw4(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        in ExecutionOptions options,
        HandleTable? handleTable,
        object? callState = null)
    {
#if NET8_0_OR_GREATER
        if (_directPointers is not null)
        {
            nint directPtr = _directPointers[funcIndex];
            if (directPtr != 0)
            {
                var kind = _directAbiKinds is not null ? _directAbiKinds[funcIndex] : DirectAbiKind.F64;
                return InvokeDirectRawGuarded(kind, directPtr, arg0, arg1, arg2, arg3);
            }
        }

        if (_codeBlock is not null && _nativeFuncPointers is not null)
        {
            FunctionCallFlags flags = _funcCallFlags[funcIndex];
            if (!_hasManagedHelpers || (flags & FunctionCallFlags.NoManagedCallbacks) != 0)
            {
                long effectiveFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
                NativeExecContext ctx;
                ctx.Fuel = effectiveFuel;
                ctx.TrapCode = 0;
                ctx.BufferCount = bufferCount;
                ctx.Buffers = buffers;
                ctx.DataCount = _dataCount;
                ctx.Data = _nativeDataDescriptors;
                ctx.BuiltInHelpers = BuiltInRuntimeHelpers.NativeTablePtr;

                if ((flags & FunctionCallFlags.NeedsRecursionGuard) != 0)
                {
                    ctx.RecursionDepth = 0;
                    ctx.MaxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256;
                }

                if ((flags & FunctionCallFlags.UsesExtraArgs) != 0)
                {
                    ctx.ExtraArg4 = 0;
                    ctx.ExtraArg5 = 0;
                    ctx.ExtraArg6 = 0;
                    ctx.ExtraArg7 = 0;
                }

                bool suppressGc = ShouldSuppressGcTransition(flags, options.SuppressGcTransition, effectiveFuel, buffers, bufferCount);

                if (Volatile.Read(ref _fastGuardEnabled) == 0)
                    EnableFastGuard();
                var slot = FastExecutionGuard.GetOrCreateThreadSlot();
                long fastResult;
                if (slot.ActiveModule is null)
                {
                    Volatile.Write(ref slot.ActiveModule, this);
                    if (Volatile.Read(ref _state) > 0)
                    {
                        nint fnPtr = _nativeFuncPointers[funcIndex];
                        fastResult = suppressGc
                            ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(&ctx, arg0, arg1, arg2, arg3)
                            : InvokeStandardWithGcTransition(fnPtr, &ctx, arg0, arg1, arg2, arg3);
                        Volatile.Write(ref slot.ActiveModule, null);
                        if (Volatile.Read(ref _state) < 0)
                            OnFastReaderExitedDisposed();
                    }
                    else
                    {
                        Volatile.Write(ref slot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                        return 0;
                    }
                }
                else
                {
                    fastResult = InvokeNativeReentrant(funcIndex, &ctx, arg0, arg1, arg2, arg3, suppressGc);
                }

                if (ctx.TrapCode != 0)
                    ThrowTrapCode(ctx.TrapCode);

                return fastResult;
            }
        }
#endif

        return ExecuteRawSlow(funcIndex, buffers, bufferCount, arg0, arg1, arg2, arg3, 0, 0, 0, 0, options, handleTable, callState);
    }

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal long ExecuteRaw(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        ExecutionOptions options,
        HandleTable? handleTable,
        object? callState = null,
        long arg4 = 0,
        long arg5 = 0,
        long arg6 = 0,
        long arg7 = 0)
    {
#if NET8_0_OR_GREATER
        if (_directPointers is not null)
        {
            nint directPtr = _directPointers[funcIndex];
            if (directPtr != 0)
            {
                var kind = _directAbiKinds is not null ? _directAbiKinds[funcIndex] : DirectAbiKind.F64;
                return InvokeDirectRawGuarded(kind, directPtr, arg0, arg1, arg2, arg3);
            }
        }

        if (_codeBlock is not null && _nativeFuncPointers is not null)
        {
            FunctionCallFlags flags = _funcCallFlags[funcIndex];
            if (!_hasManagedHelpers || (flags & FunctionCallFlags.NoManagedCallbacks) != 0)
            {
                long effectiveFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
                NativeExecContext ctx;
                ctx.Fuel = effectiveFuel;
                ctx.TrapCode = 0;
                ctx.BufferCount = bufferCount;
                ctx.Buffers = buffers;
                ctx.DataCount = _dataCount;
                ctx.Data = _nativeDataDescriptors;
                ctx.BuiltInHelpers = BuiltInRuntimeHelpers.NativeTablePtr;
                ctx.ExtraArg4 = arg4;
                ctx.ExtraArg5 = arg5;
                ctx.ExtraArg6 = arg6;
                ctx.ExtraArg7 = arg7;

                if ((flags & FunctionCallFlags.NeedsRecursionGuard) != 0)
                {
                    ctx.RecursionDepth = 0;
                    ctx.MaxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256;
                }

                bool suppressGc = ShouldSuppressGcTransition(flags, options.SuppressGcTransition, effectiveFuel, buffers, bufferCount);

                if (Volatile.Read(ref _fastGuardEnabled) == 0)
                    EnableFastGuard();
                var slot = FastExecutionGuard.GetOrCreateThreadSlot();
                long fastResult;
                if (slot.ActiveModule is null)
                {
                    Volatile.Write(ref slot.ActiveModule, this);
                    if (Volatile.Read(ref _state) > 0)
                    {
                        nint fnPtr = _nativeFuncPointers[funcIndex];
                        fastResult = suppressGc
                            ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(&ctx, arg0, arg1, arg2, arg3)
                            : InvokeStandardWithGcTransition(fnPtr, &ctx, arg0, arg1, arg2, arg3);
                        Volatile.Write(ref slot.ActiveModule, null);
                        if (Volatile.Read(ref _state) < 0)
                            OnFastReaderExitedDisposed();
                    }
                    else
                    {
                        Volatile.Write(ref slot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                        return 0;
                    }
                }
                else
                {
                    fastResult = InvokeNativeReentrant(funcIndex, &ctx, arg0, arg1, arg2, arg3, suppressGc);
                }

                if (ctx.TrapCode != 0)
                    ThrowTrapCode(ctx.TrapCode);

                return fastResult;
            }
        }
#endif

        return ExecuteRawSlow(funcIndex, buffers, bufferCount, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7, options, handleTable, callState);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTrapCode(int trapCode) => throw new JitTrapException((TrapKind)trapCode);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long ExecuteRawSlow(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        long arg4,
        long arg5,
        long arg6,
        long arg7,
        ExecutionOptions options,
        HandleTable? handleTable,
        object? callState)
    {
#if NET8_0_OR_GREATER
        if (_directPointers is not null)
        {
            nint directPtr = _directPointers[funcIndex];
            if (directPtr != 0)
            {
                var kind = _directAbiKinds is not null ? _directAbiKinds[funcIndex] : DirectAbiKind.F64;
                using var directLease = EnterExecution();
                return InvokeDirectAsRaw(kind, directPtr, arg0, arg1, arg2, arg3);
            }
        }
#endif

        using var lease = EnterExecution();

        bool needsHost = _hasManagedHelpers || !IsNativeBacked;
        ExecutionHost? host = null;
        bool wasReused = false;
        if (needsHost)
            host = ExecutionHost.Acquire(handleTable, _helpers, _moduleState, callState, out wasReused);

        TrapKind trap = TrapKind.None;
        Exception? hostException = null;
        long result;

        try
        {
            long effectiveFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
            var ctx = new NativeExecContext
            {
                Fuel = effectiveFuel,
                TrapCode = 0,
                RecursionDepth = 0,
                MaxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256,
                BufferCount = bufferCount,
                Buffers = buffers,
                DataCount = _dataCount,
                HelperCount = _helpers?.Count ?? 0,
                Data = _nativeDataDescriptors,
#if NET8_0_OR_GREATER
                BuiltInHelpers = _codeBlock is not null
                    ? BuiltInRuntimeHelpers.NativeTablePtr
                    : (_wasmHandle is not null ? null : BuiltInRuntimeHelpers.ManagedTablePtr),
                LocalFunctions = _nativeFuncPointers,
#else
                BuiltInHelpers = null,
                LocalFunctions = null,
#endif
                ManagedStateHandle = 0,
                ExtraArg4 = arg4,
                ExtraArg5 = arg5,
                ExtraArg6 = arg6,
                ExtraArg7 = arg7,
            };

#if NET8_0_OR_GREATER
            if (IsNativeBacked && _nativeFuncPointers is not null)
            {
                nint fnPtr = _nativeFuncPointers[funcIndex];
                bool suppressGc = ShouldSuppressGcTransition(_funcCallFlags[funcIndex], options.SuppressGcTransition, effectiveFuel, buffers, bufferCount);
                result = suppressGc
                    ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(&ctx, arg0, arg1, arg2, arg3)
                    : InvokeStandardWithGcTransition(fnPtr, &ctx, arg0, arg1, arg2, arg3);
            }
            else if (MicroJitFeatureSwitches.IsInterpreterEnabled)
            {
                result = IrInterpreter.Execute(_irModule!, funcIndex, &ctx, host!, arg0, arg1, arg2, arg3);
            }
            else
            {
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            }
#else
            result = IrInterpreter.Execute(_irModule!, funcIndex, &ctx, host!, arg0, arg1, arg2, arg3);
#endif

            if (ctx.TrapCode != 0)
            {
                trap = (TrapKind)ctx.TrapCode;
                if (trap == TrapKind.HostException)
                    hostException = host?.CapturedException;
            }
        }
        finally
        {
            host?.Release(wasReused);
        }

        if (trap != TrapKind.None)
        {
            if (hostException is not null)
                ExceptionDispatchInfo.Capture(hostException).Throw();
            throw new JitTrapException(trap);
        }

        return result;
    }

    /// <summary>
    /// Creates a stack-scoped <see cref="ExecutionSession"/> holding a single ref-count lease for repeated
    /// low-overhead invocations of <paramref name="funcId"/>.
    /// </summary>
    /// <param name="funcId">The function identifier to bind.</param>
    /// <param name="options">Optional fuel and recursion limits; defaults to <see cref="ExecutionOptions.Default"/>.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> exposed to registered host helpers.</param>
    /// <param name="callState">Optional per-session state exposed to host helpers via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>A disposable <see cref="ExecutionSession"/> bound to the target function.</returns>
    public ExecutionSession CreateSession(FuncId funcId, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        if ((uint)funcId.Index >= (uint)_functionSignatures.Length)
            throw new ArgumentOutOfRangeException(nameof(funcId));
        return CreateSessionCore(funcId.Index, options ?? ExecutionOptions.Default, handles, callState);
    }

    /// <summary>
    /// Creates a stack-scoped <see cref="ExecutionSession"/> holding a single ref-count lease for repeated
    /// low-overhead invocations of the function named <paramref name="functionName"/>.
    /// </summary>
    /// <param name="functionName">The function name to bind.</param>
    /// <param name="options">Optional fuel and recursion limits; defaults to <see cref="ExecutionOptions.Default"/>.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> exposed to registered host helpers.</param>
    /// <param name="callState">Optional per-session state exposed to host helpers via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>A disposable <see cref="ExecutionSession"/> bound to the target function.</returns>
    public ExecutionSession CreateSession(string functionName, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        for (int i = 0; i < _functionNames.Length; i++)
        {
            if (_functionNames[i] == functionName)
                return CreateSessionCore(i, options ?? ExecutionOptions.Default, handles, callState);
        }
        throw new KeyNotFoundException($"Function '{functionName}' not found in compiled module.");
    }

    /// <summary>
    /// Creates a heap-storable, disposable <see cref="ExecutionHandle"/> holding a single ref-count lease for repeated
    /// low-overhead invocations of <paramref name="funcId"/> from non-<c>ref struct</c> stateful callers.
    /// </summary>
    /// <param name="funcId">The function identifier to bind.</param>
    /// <param name="options">Optional fuel, recursion, and GC-transition limits; defaults to <see cref="ExecutionOptions.Default"/>.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> exposed to registered host helpers.</param>
    /// <param name="callState">Optional per-handle state exposed to host helpers via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>A disposable <see cref="ExecutionHandle"/> bound to the target function.</returns>
    public ExecutionHandle CreateHandle(FuncId funcId, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        if ((uint)funcId.Index >= (uint)_functionSignatures.Length)
            throw new ArgumentOutOfRangeException(nameof(funcId));
        return CreateHandleCore(funcId.Index, options ?? ExecutionOptions.Default, handles, callState);
    }

    /// <summary>
    /// Creates a heap-storable, disposable <see cref="ExecutionHandle"/> holding a single ref-count lease for repeated
    /// low-overhead invocations of the function named <paramref name="functionName"/> from non-<c>ref struct</c> stateful callers.
    /// </summary>
    /// <param name="functionName">The function name to bind.</param>
    /// <param name="options">Optional fuel, recursion, and GC-transition limits; defaults to <see cref="ExecutionOptions.Default"/>.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> exposed to registered host helpers.</param>
    /// <param name="callState">Optional per-handle state exposed to host helpers via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>A disposable <see cref="ExecutionHandle"/> bound to the target function.</returns>
    public ExecutionHandle CreateHandle(string functionName, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        for (int i = 0; i < _functionNames.Length; i++)
        {
            if (_functionNames[i] == functionName)
                return CreateHandleCore(i, options ?? ExecutionOptions.Default, handles, callState);
        }
        throw new KeyNotFoundException($"Function '{functionName}' not found in compiled module.");
    }

    internal ExecutionSession CreateSessionCore(int funcIndex, ExecutionOptions options, HandleTable? handles, object? callState = null)
    {
        var lease = EnterExecution();
        try
        {
#if NET8_0_OR_GREATER
            nint fnPtr = (IsNativeBacked && _nativeFuncPointers is not null) ? _nativeFuncPointers[funcIndex] : 0;
            nint directPtr = _directPointers is not null ? _directPointers[funcIndex] : 0;
            DirectAbiKind directKind = GetDirectAbiKind(funcIndex);
            nint batchSimdPtr = GetBatchSimdPointer(funcIndex);
            FunctionCallFlags callFlags = _funcCallFlags[funcIndex];
            nint* builtInHelpers = _codeBlock is not null
                ? BuiltInRuntimeHelpers.NativeTablePtr
                : (_wasmHandle is not null ? null : BuiltInRuntimeHelpers.ManagedTablePtr);
            nint* localFunctions = _nativeFuncPointers;
#else
            nint fnPtr = 0;
            nint directPtr = 0;
            DirectAbiKind directKind = DirectAbiKind.None;
            nint batchSimdPtr = 0;
            FunctionCallFlags callFlags = FunctionCallFlags.None;
            nint* builtInHelpers = null;
            nint* localFunctions = null;
#endif
            long defaultFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
            int maxDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256;

            var ctx = new NativeExecContext
            {
                Fuel = defaultFuel,
                TrapCode = 0,
                RecursionDepth = 0,
                MaxRecursionDepth = maxDepth,
                BufferCount = 0,
                Buffers = null,
                DataCount = _dataCount,
                HelperCount = _helpers?.Count ?? 0,
                Data = _nativeDataDescriptors,
                BuiltInHelpers = builtInHelpers,
                LocalFunctions = localFunctions,
                ManagedStateHandle = 0,
            };

            bool needsHost = (_hasManagedHelpers && (callFlags & FunctionCallFlags.NoManagedCallbacks) == 0)
                || (fnPtr == 0 && directPtr == 0);

            return new ExecutionSession(
                this,
                lease,
                funcIndex,
                fnPtr,
                directPtr,
                directKind,
                batchSimdPtr,
                callFlags,
                needsHost,
                options,
                ctx,
                _helpers,
                handles,
                _moduleState,
                callState);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal ExecutionHandle CreateHandleCore(int funcIndex, ExecutionOptions options, HandleTable? handles, object? callState = null)
    {
        EnterExecutionCore();
        try
        {
#if NET8_0_OR_GREATER
            nint fnPtr = (IsNativeBacked && _nativeFuncPointers is not null) ? _nativeFuncPointers[funcIndex] : 0;
            nint directPtr = _directPointers is not null ? _directPointers[funcIndex] : 0;
            DirectAbiKind directKind = GetDirectAbiKind(funcIndex);
            nint batchSimdPtr = GetBatchSimdPointer(funcIndex);
            FunctionCallFlags callFlags = _funcCallFlags[funcIndex];
            nint* builtInHelpers = _codeBlock is not null
                ? BuiltInRuntimeHelpers.NativeTablePtr
                : (_wasmHandle is not null ? null : BuiltInRuntimeHelpers.ManagedTablePtr);
            nint* localFunctions = _nativeFuncPointers;
#else
            nint fnPtr = 0;
            nint directPtr = 0;
            DirectAbiKind directKind = DirectAbiKind.None;
            nint batchSimdPtr = 0;
            FunctionCallFlags callFlags = FunctionCallFlags.None;
            nint* builtInHelpers = null;
            nint* localFunctions = null;
#endif
            bool needsHost = (_hasManagedHelpers && (callFlags & FunctionCallFlags.NoManagedCallbacks) == 0)
                || (fnPtr == 0 && directPtr == 0);

            return new ExecutionHandle(
                this,
                funcIndex,
                fnPtr,
                directPtr,
                directKind,
                batchSimdPtr,
                callFlags,
                needsHost,
                options,
                _dataCount,
                _nativeDataDescriptors,
                builtInHelpers,
                localFunctions,
                _helpers,
                handles,
                _moduleState,
                callState);
        }
        catch
        {
            ReleaseExecution();
            throw;
        }
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static long InvokeStandardWithGcTransition(nint fnPtr, NativeExecContext* ctx, long arg0, long arg1, long arg2, long arg3)
        => ((delegate* unmanaged<NativeExecContext*, long, long, long, long, long>)fnPtr)(ctx, arg0, arg1, arg2, arg3);
#endif

    internal readonly ref struct ModuleExecutionLease
    {
        private readonly CompiledModule _owner;
        internal ModuleExecutionLease(CompiledModule owner) => _owner = owner;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => _owner?.ReleaseExecution();
    }
}

/// <summary>
/// Stack-only (<c>ref struct</c>) execution session holding a single <see cref="CompiledModule"/> ref-count lease across many invocations.
/// </summary>
/// <remarks>
/// Reusing an <see cref="ExecutionSession"/> inside a hot loop eliminates per-call atomic ref-count operations and
/// context initialization while guaranteeing via C# <c>ref struct</c> and <c>scoped</c> span rules that passed buffers
/// cannot outlive a single invocation.
/// </remarks>
/// <example>
/// <code language="csharp">
/// using var session = module.CreateSession("eval");
/// for (int i = 0; i &lt; 100; i++)
/// {
///     double y = session.InvokeF64(i, 2.5);
/// }
/// </code>
/// </example>
public unsafe ref struct ExecutionSession
{
    private readonly CompiledModule _module;
    private readonly CompiledModule.ModuleExecutionLease _lease;
    private readonly int _funcIndex;
    private readonly nint _fnPtr;
    private nint _directPtr;
    private DirectAbiKind _directKind;
    private nint _batchSimdPtr;
    private readonly FunctionCallFlags _callFlags;
    private readonly bool _needsHost;
    private long _defaultFuel;
    private bool _alwaysSuppressGc;
    private bool _autoSuppressSmallBuffer;
    private NativeExecContext _ctx;
    private readonly HostHelperRegistry? _helpers;
    private HandleTable? _handles;
    private readonly object? _moduleState;
    private object? _callState;
    private bool _disposed;

    internal ExecutionSession(
        CompiledModule module,
        CompiledModule.ModuleExecutionLease lease,
        int funcIndex,
        nint fnPtr,
        nint directPtr,
        DirectAbiKind directKind,
        nint batchSimdPtr,
        FunctionCallFlags callFlags,
        bool needsHost,
        ExecutionOptions options,
        NativeExecContext ctx,
        HostHelperRegistry? helpers,
        HandleTable? handles,
        object? moduleState,
        object? callState)
    {
        _module = module;
        _lease = lease;
        _funcIndex = funcIndex;
        _fnPtr = fnPtr;
        _directPtr = directPtr;
        _directKind = directKind;
        _batchSimdPtr = batchSimdPtr;
        _callFlags = callFlags;
        _needsHost = needsHost;
        _defaultFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
        CompiledModule.ComputeSuppressFlags(
            callFlags,
            options.SuppressGcTransition,
            _defaultFuel,
            out _alwaysSuppressGc,
            out _autoSuppressSmallBuffer);
        _ctx = ctx;
        _helpers = helpers;
        _handles = handles;
        _moduleState = moduleState;
        _callState = callState;
        _disposed = false;
    }

    /// <summary>
    /// Gets a value indicating whether this session's function has a dedicated native SIMD vectorized batch kernel
    /// used by <c>InvokeBatch</c>.
    /// </summary>
    public readonly bool HasSimdBatchKernel => _batchSimdPtr != 0;

    /// <summary>
    /// Updates the execution options (fuel budget, recursion depth, and GC transition suppression policy)
    /// used for subsequent invocations on this session.
    /// </summary>
    /// <param name="options">The new <see cref="ExecutionOptions"/>.</param>
    public void SetOptions(ExecutionOptions options)
    {
        if (_disposed) ThrowDisposed();
        _defaultFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
        _ctx.MaxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256;
        CompiledModule.ComputeSuppressFlags(
            _callFlags,
            options.SuppressGcTransition,
            _defaultFuel,
            out _alwaysSuppressGc,
            out _autoSuppressSmallBuffer);
    }

    /// <summary>
    /// Updates the per-call state exposed to host helpers via <see cref="ExecutionHost.CallState"/> for subsequent invocations
    /// on this session.
    /// </summary>
    /// <param name="callState">The new per-call state object, or <see langword="null"/> to clear it.</param>
    public void SetCallState(object? callState) => _callState = callState;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long InvokeCore(NativeBufferDescriptor* buffers, int bufferCount, long arg0, long arg1, long arg2, long arg3)
    {
        if (_disposed) ThrowDisposed();

#if NET8_0_OR_GREATER
        if (_directPtr != 0)
            return CompiledModule.InvokeDirectAsRaw(_directKind, _directPtr, arg0, arg1, arg2, arg3);
#endif

        _ctx.Fuel = _defaultFuel;
        _ctx.TrapCode = 0;
        if ((_callFlags & FunctionCallFlags.NeedsRecursionGuard) != 0)
            _ctx.RecursionDepth = 0;
        _ctx.BufferCount = bufferCount;
        _ctx.Buffers = buffers;

        var pCtx = (NativeExecContext*)Unsafe.AsPointer(ref _ctx);
#if NET8_0_OR_GREATER
        if (!_needsHost)
        {
            bool suppressGc = _alwaysSuppressGc
                || (_autoSuppressSmallBuffer && CompiledModule.ShouldSuppressSmallBufferScan(_callFlags, _defaultFuel, buffers, bufferCount));

            long fastResult = suppressGc
                ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(pCtx, arg0, arg1, arg2, arg3)
                : CompiledModule.InvokeStandardWithGcTransition(_fnPtr, pCtx, arg0, arg1, arg2, arg3);

            if (_ctx.TrapCode != 0)
                ThrowTrap(hostException: null);

            return fastResult;
        }
#endif

        return InvokeWithHost(pCtx, buffers, bufferCount, arg0, arg1, arg2, arg3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long InvokeCore8(
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        long arg4,
        long arg5,
        long arg6,
        long arg7)
    {
        _ctx.ExtraArg4 = arg4;
        _ctx.ExtraArg5 = arg5;
        _ctx.ExtraArg6 = arg6;
        _ctx.ExtraArg7 = arg7;
        return InvokeCore(buffers, bufferCount, arg0, arg1, arg2, arg3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeWithHost(NativeExecContext* pCtx, NativeBufferDescriptor* buffers, int bufferCount, long arg0, long arg1, long arg2, long arg3)
    {
        var host = ExecutionHost.Acquire(_handles, _helpers, _moduleState, _callState, out bool wasReused);
        Exception? hostException = null;
        long result;

        try
        {
#if NET8_0_OR_GREATER
            if (_fnPtr != 0)
            {
                bool suppressGc = _alwaysSuppressGc
                    || (_autoSuppressSmallBuffer && CompiledModule.ShouldSuppressSmallBufferScan(_callFlags, _defaultFuel, buffers, bufferCount));
                result = suppressGc
                    ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(pCtx, arg0, arg1, arg2, arg3)
                    : CompiledModule.InvokeStandardWithGcTransition(_fnPtr, pCtx, arg0, arg1, arg2, arg3);
            }
            else if (MicroJitFeatureSwitches.IsInterpreterEnabled)
            {
                result = IrInterpreter.Execute(_module.IrModule, _funcIndex, pCtx, host, arg0, arg1, arg2, arg3);
            }
            else
            {
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            }
#else
            result = IrInterpreter.Execute(_module.IrModule, _funcIndex, pCtx, host, arg0, arg1, arg2, arg3);
#endif

            if (_ctx.TrapCode != 0 && (TrapKind)_ctx.TrapCode == TrapKind.HostException)
                hostException = host.CapturedException;
        }
        finally
        {
            if (_handles is null)
                _handles = host.RawHandles;
            host.Release(wasReused);
        }

        if (_ctx.TrapCode != 0)
            ThrowTrap(hostException);

        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(ExecutionSession));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowTrap(Exception? hostException)
    {
        var trap = (TrapKind)_ctx.TrapCode;
        if (trap == TrapKind.HostException && hostException is not null)
            ExceptionDispatchInfo.Capture(hostException).Throw();
        throw new JitTrapException(trap);
    }

    /// <summary>
    /// Invokes the bound function with up to four integer arguments and returns its <see cref="int"/> (<see cref="IrType.I32"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument (raw 64-bit register value).</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The 32-bit signed integer returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_directKind == DirectAbiKind.Scalar64)
            return (int)((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
#endif
        return (int)InvokeCore(null, 0, arg0, arg1, arg2, arg3);
    }

    /// <summary>
    /// Invokes the bound function with five to eight integer arguments and returns its <see cref="int"/> (<see cref="IrType.I32"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="arg4">Fifth scalar argument.</param>
    /// <param name="arg5">Sixth scalar argument.</param>
    /// <param name="arg6">Seventh scalar argument.</param>
    /// <param name="arg7">Eighth scalar argument.</param>
    /// <returns>The 32-bit signed integer returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32(long arg0, long arg1, long arg2, long arg3, long arg4, long arg5 = 0, long arg6 = 0, long arg7 = 0)
        => (int)InvokeCore8(null, 0, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7);

    /// <summary>
    /// Invokes the bound function with up to four integer arguments and returns its <see cref="long"/> (<see cref="IrType.I64"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The 64-bit signed integer returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeI64(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_directKind == DirectAbiKind.Scalar64)
            return ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
#endif
        return InvokeCore(null, 0, arg0, arg1, arg2, arg3);
    }

    /// <summary>
    /// Invokes the bound function with five to eight integer arguments and returns its <see cref="long"/> (<see cref="IrType.I64"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="arg4">Fifth scalar argument.</param>
    /// <param name="arg5">Sixth scalar argument.</param>
    /// <param name="arg6">Seventh scalar argument.</param>
    /// <param name="arg7">Eighth scalar argument.</param>
    /// <returns>The 64-bit signed integer returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeI64(long arg0, long arg1, long arg2, long arg3, long arg4, long arg5 = 0, long arg6 = 0, long arg7 = 0)
        => InvokeCore8(null, 0, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7);

    /// <summary>
    /// Invokes the bound function with up to four <see cref="float"/> (<see cref="IrType.F32"/>) arguments and returns its <see cref="float"/> result.
    /// </summary>
    /// <param name="arg0">First single-precision floating-point argument.</param>
    /// <param name="arg1">Second single-precision floating-point argument.</param>
    /// <param name="arg2">Third single-precision floating-point argument.</param>
    /// <param name="arg3">Fourth single-precision floating-point argument.</param>
    /// <returns>The IEEE-754 single-precision value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float InvokeF32(float arg0 = 0, float arg1 = 0, float arg2 = 0, float arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_directKind == DirectAbiKind.F32)
            return ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)_directPtr)(arg0, arg1, arg2, arg3);
#endif
        return InvokeF32Fallback(arg0, arg1, arg2, arg3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float InvokeF32Fallback(float arg0, float arg1, float arg2, float arg3)
    {
        long bits = InvokeCore(
            null, 0,
            (uint)BitConverter.SingleToInt32Bits(arg0),
            (uint)BitConverter.SingleToInt32Bits(arg1),
            (uint)BitConverter.SingleToInt32Bits(arg2),
            (uint)BitConverter.SingleToInt32Bits(arg3));
        return BitConverter.Int32BitsToSingle((int)bits);
    }

    /// <summary>
    /// Invokes the bound function with five to eight <see cref="float"/> (<see cref="IrType.F32"/>) arguments and returns its <see cref="float"/> result.
    /// </summary>
    /// <param name="arg0">First single-precision floating-point argument.</param>
    /// <param name="arg1">Second single-precision floating-point argument.</param>
    /// <param name="arg2">Third single-precision floating-point argument.</param>
    /// <param name="arg3">Fourth single-precision floating-point argument.</param>
    /// <param name="arg4">Fifth single-precision floating-point argument.</param>
    /// <param name="arg5">Sixth single-precision floating-point argument.</param>
    /// <param name="arg6">Seventh single-precision floating-point argument.</param>
    /// <param name="arg7">Eighth single-precision floating-point argument.</param>
    /// <returns>The IEEE-754 single-precision value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float InvokeF32(float arg0, float arg1, float arg2, float arg3, float arg4, float arg5 = 0, float arg6 = 0, float arg7 = 0)
    {
        long bits = InvokeCore8(
            null, 0,
            (uint)BitConverter.SingleToInt32Bits(arg0),
            (uint)BitConverter.SingleToInt32Bits(arg1),
            (uint)BitConverter.SingleToInt32Bits(arg2),
            (uint)BitConverter.SingleToInt32Bits(arg3),
            (uint)BitConverter.SingleToInt32Bits(arg4),
            (uint)BitConverter.SingleToInt32Bits(arg5),
            (uint)BitConverter.SingleToInt32Bits(arg6),
            (uint)BitConverter.SingleToInt32Bits(arg7));
        return BitConverter.Int32BitsToSingle((int)bits);
    }

    /// <summary>
    /// Invokes the bound function with up to four <see cref="double"/> (<see cref="IrType.F64"/>) arguments and returns its <see cref="double"/> result.
    /// </summary>
    /// <param name="arg0">First floating-point argument.</param>
    /// <param name="arg1">Second floating-point argument.</param>
    /// <param name="arg2">Third floating-point argument.</param>
    /// <param name="arg3">Fourth floating-point argument.</param>
    /// <returns>The IEEE-754 double-precision value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64(double arg0 = 0, double arg1 = 0, double arg2 = 0, double arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_directKind == DirectAbiKind.F64)
            return ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)_directPtr)(arg0, arg1, arg2, arg3);
#endif

        return InvokeF64Fallback(arg0, arg1, arg2, arg3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeF64Fallback(double arg0, double arg1, double arg2, double arg3)
    {
        long bits = InvokeCore(
            null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3));
        return BitConverter.Int64BitsToDouble(bits);
    }

    /// <summary>
    /// Invokes the bound function with five to eight <see cref="double"/> (<see cref="IrType.F64"/>) arguments and returns its <see cref="double"/> result.
    /// </summary>
    /// <param name="arg0">First floating-point argument.</param>
    /// <param name="arg1">Second floating-point argument.</param>
    /// <param name="arg2">Third floating-point argument.</param>
    /// <param name="arg3">Fourth floating-point argument.</param>
    /// <param name="arg4">Fifth floating-point argument.</param>
    /// <param name="arg5">Sixth floating-point argument.</param>
    /// <param name="arg6">Seventh floating-point argument.</param>
    /// <param name="arg7">Eighth floating-point argument.</param>
    /// <returns>The IEEE-754 double-precision value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64(double arg0, double arg1, double arg2, double arg3, double arg4, double arg5 = 0, double arg6 = 0, double arg7 = 0)
    {
        long bits = InvokeCore8(
            null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3),
            BitConverter.DoubleToInt64Bits(arg4),
            BitConverter.DoubleToInt64Bits(arg5),
            BitConverter.DoubleToInt64Bits(arg6),
            BitConverter.DoubleToInt64Bits(arg7));
        return BitConverter.Int64BitsToDouble(bits);
    }

    /// <summary>
    /// Invokes a <c>(double...) -&gt; int</c> predicate function directly in hardware floating-point registers when eligible.
    /// </summary>
    /// <param name="arg0">First floating-point argument.</param>
    /// <param name="arg1">Second floating-point argument.</param>
    /// <param name="arg2">Third floating-point argument.</param>
    /// <param name="arg3">Fourth floating-point argument.</param>
    /// <returns>The 32-bit integer / boolean predicate result.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeF64Predicate(double arg0 = 0, double arg1 = 0, double arg2 = 0, double arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_directKind == DirectAbiKind.F64Predicate)
            return ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)_directPtr)(arg0, arg1, arg2, arg3);
#endif
        return (int)InvokeCore(
            null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3));
    }

    /// <summary>
    /// Invokes the bound function with up to four raw 64-bit register values and returns the raw 64-bit return register value.
    /// </summary>
    /// <param name="arg0">First raw 64-bit argument (use <see cref="BitConverter.DoubleToInt64Bits"/> for <see cref="IrType.F64"/> parameters).</param>
    /// <param name="arg1">Second raw 64-bit argument.</param>
    /// <param name="arg2">Third raw 64-bit argument.</param>
    /// <param name="arg3">Fourth raw 64-bit argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeRaw(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_directKind == DirectAbiKind.Scalar64)
            return ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
#endif
        return InvokeCore(null, 0, arg0, arg1, arg2, arg3);
    }

    /// <summary>
    /// Invokes the bound function with five to eight raw 64-bit register values and returns the raw 64-bit return register value.
    /// </summary>
    /// <param name="arg0">First raw 64-bit argument.</param>
    /// <param name="arg1">Second raw 64-bit argument.</param>
    /// <param name="arg2">Third raw 64-bit argument.</param>
    /// <param name="arg3">Fourth raw 64-bit argument.</param>
    /// <param name="arg4">Fifth raw 64-bit argument.</param>
    /// <param name="arg5">Sixth raw 64-bit argument.</param>
    /// <param name="arg6">Seventh raw 64-bit argument.</param>
    /// <param name="arg7">Eighth raw 64-bit argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeRaw(long arg0, long arg1, long arg2, long arg3, long arg4, long arg5 = 0, long arg6 = 0, long arg7 = 0)
        => InvokeCore8(null, 0, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7);

    /// <summary>
    /// Invokes the bound function with zero to eight raw 64-bit arguments passed as a span.
    /// </summary>
    /// <param name="args">Up to <see cref="IrFunctionSignature.MaxParameters"/> raw 64-bit arguments.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
    public long InvokeRaw(scoped ReadOnlySpan<long> args)
    {
        if (args.Length > IrFunctionSignature.MaxParameters)
            throw new ArgumentOutOfRangeException(nameof(args), $"At most {IrFunctionSignature.MaxParameters} arguments are supported.");

        long a0 = args.Length > 0 ? args[0] : 0;
        long a1 = args.Length > 1 ? args[1] : 0;
        long a2 = args.Length > 2 ? args[2] : 0;
        long a3 = args.Length > 3 ? args[3] : 0;
        if (args.Length <= 4)
            return InvokeRaw(a0, a1, a2, a3);

        long a4 = args[4];
        long a5 = args.Length > 5 ? args[5] : 0;
        long a6 = args.Length > 6 ? args[6] : 0;
        long a7 = args.Length > 7 ? args[7] : 0;
        return InvokeCore8(null, 0, a0, a1, a2, a3, a4, a5, a6, a7);
    }

    /// <summary>
    /// Invokes the bound function with a read-only UTF-16 character buffer bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <param name="buf0">Read-only character span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlyChars(scoped ReadOnlySpan<char> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (char* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = buf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes the bound function with a read-only byte buffer bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <param name="buf0">Read-only byte span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlyBytes(scoped ReadOnlySpan<byte> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (byte* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = buf0.Length;
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes the bound function with a readable and writable byte buffer bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <param name="buf0">Readable/writable byte span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithBytes(scoped Span<byte> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (byte* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = buf0.Length;
            desc.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes a function returning <see cref="IrType.F64"/> with a read-only <see cref="double"/> buffer bound to <c>BufferId(0)</c>.
    /// </summary>
    /// <param name="buf0">Read-only double span exposed as <c>BufferId(0)</c> (e.g., expression parameter vector).</param>
    /// <returns>The IEEE-754 double-precision result returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithDoubles(scoped ReadOnlySpan<double> buf0)
    {
        fixed (double* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = buf0.Length * sizeof(double);
            desc.Flags = (uint)BufferFlags.Readable;
            return BitConverter.Int64BitsToDouble(InvokeCore(&desc, 1, 0, 0, 0, 0));
        }
    }

    /// <summary>
    /// Invokes the bound function with a read-only character input buffer (<c>BufferId(0)</c>) and a writable character output buffer (<c>BufferId(1)</c>).
    /// </summary>
    /// <param name="readBuf0">Read-only character span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="writeBuf1">Readable/writable character span exposed as <c>BufferId(1)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function (commonly the number of characters written).</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithCharsReadAndWrite(scoped ReadOnlySpan<char> readBuf0, scoped Span<char> writeBuf1, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (char* p0 = readBuf0)
        fixed (char* p1 = writeBuf1)
        {
            NativeBufferDescriptorPair descs;
            descs.First.Ptr = (byte*)p0;
            descs.First.ByteLength = readBuf0.Length * sizeof(char);
            descs.First.Flags = (uint)BufferFlags.Readable;
            descs.Second.Ptr = (byte*)p1;
            descs.Second.ByteLength = writeBuf1.Length * sizeof(char);
            descs.Second.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeCore(&descs.First, 2, arg0, arg1, arg2, arg3);
        }
    }

    private readonly void ValidateBatchSignature(IrType elementType, int columnCount)
    {
        var sig = _module.GetFunctionSignature(_funcIndex);
        if (sig.ReturnType != elementType || sig.Parameters.Length != columnCount)
            throw new InvalidOperationException($"InvokeBatch requires function signature ({elementType} x {columnCount}) -> {elementType}, but function has {sig}.");
        for (int i = 0; i < columnCount; i++)
        {
            if (sig.Parameters[i] != elementType)
                throw new InvalidOperationException($"InvokeBatch requires parameter {i} to be {elementType}, but function has {sig.Parameters[i]}.");
        }
    }

    private static void ValidateColumnLength(int colLen, int destLen, string paramName)
    {
        if (colLen < destLen)
            throw new ArgumentException($"Input column length ({colLen}) must be at least destination length ({destLen}).", paramName);
    }

    /// <summary>
    /// Evaluates a unary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span (length must be at least <c>destination.Length</c>).</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<double> col0, scoped Span<double> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F64, 1);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, null, null, null, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF64(col0[i]);
    }

    /// <summary>
    /// Evaluates a binary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/> and <paramref name="col1"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<double> col0, scoped ReadOnlySpan<double> col1, scoped Span<double> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F64, 2);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        ValidateColumnLength(col1.Length, count, nameof(col1));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* p1 = col1)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, (byte*)p1, null, null, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF64(col0[i], col1[i]);
    }

    /// <summary>
    /// Evaluates a ternary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col2"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<double> col0, scoped ReadOnlySpan<double> col1, scoped ReadOnlySpan<double> col2, scoped Span<double> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F64, 3);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        ValidateColumnLength(col1.Length, count, nameof(col1));
        ValidateColumnLength(col2.Length, count, nameof(col2));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* p1 = col1)
            fixed (double* p2 = col2)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, (byte*)p1, (byte*)p2, null, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF64(col0[i], col1[i], col2[i]);
    }

    /// <summary>
    /// Evaluates a four-parameter <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col3"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="col3">Fourth input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<double> col0, scoped ReadOnlySpan<double> col1, scoped ReadOnlySpan<double> col2, scoped ReadOnlySpan<double> col3, scoped Span<double> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F64, 4);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        ValidateColumnLength(col1.Length, count, nameof(col1));
        ValidateColumnLength(col2.Length, count, nameof(col2));
        ValidateColumnLength(col3.Length, count, nameof(col3));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* p1 = col1)
            fixed (double* p2 = col2)
            fixed (double* p3 = col3)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, (byte*)p1, (byte*)p2, (byte*)p3, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF64(col0[i], col1[i], col2[i], col3[i]);
    }

    /// <summary>
    /// Evaluates a unary <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<float> col0, scoped Span<float> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F32, 1);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, null, null, null, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF32(col0[i]);
    }

    /// <summary>
    /// Evaluates a binary <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/> and <paramref name="col1"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<float> col0, scoped ReadOnlySpan<float> col1, scoped Span<float> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F32, 2);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        ValidateColumnLength(col1.Length, count, nameof(col1));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* p1 = col1)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, (byte*)p1, null, null, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF32(col0[i], col1[i]);
    }

    /// <summary>
    /// Evaluates a ternary <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col2"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<float> col0, scoped ReadOnlySpan<float> col1, scoped ReadOnlySpan<float> col2, scoped Span<float> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F32, 3);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        ValidateColumnLength(col1.Length, count, nameof(col1));
        ValidateColumnLength(col2.Length, count, nameof(col2));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* p1 = col1)
            fixed (float* p2 = col2)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, (byte*)p1, (byte*)p2, null, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF32(col0[i], col1[i], col2[i]);
    }

    /// <summary>
    /// Evaluates a four-parameter <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col3"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="col3">Fourth input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(scoped ReadOnlySpan<float> col0, scoped ReadOnlySpan<float> col1, scoped ReadOnlySpan<float> col2, scoped ReadOnlySpan<float> col3, scoped Span<float> destination)
    {
        if (_disposed) ThrowDisposed();
        ValidateBatchSignature(IrType.F32, 4);
        int count = destination.Length;
        ValidateColumnLength(col0.Length, count, nameof(col0));
        ValidateColumnLength(col1.Length, count, nameof(col1));
        ValidateColumnLength(col2.Length, count, nameof(col2));
        ValidateColumnLength(col3.Length, count, nameof(col3));
        if (count == 0) return;

#if NET8_0_OR_GREATER
        if (_batchSimdPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* p1 = col1)
            fixed (float* p2 = col2)
            fixed (float* p3 = col3)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)_batchSimdPtr)(
                    (byte*)p0, (byte*)p1, (byte*)p2, (byte*)p3, (byte*)pDst, count);
            }
            return;
        }
#endif
        for (int i = 0; i < count; i++)
            destination[i] = InvokeF32(col0[i], col1[i], col2[i], col3[i]);
    }

    /// <summary>
    /// Releases the module ref-count lease held by this session.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _directPtr = 0;
        _directKind = DirectAbiKind.None;
        _batchSimdPtr = 0;
        _lease.Dispose();
    }
}

/// <summary>
/// Memory-safe handle to a single compiled function inside a <see cref="CompiledModule"/>.
/// </summary>
/// <remarks>
/// Every invocation acquires a ref-count lease on the owning <see cref="CompiledModule"/> and pins passed
/// spans strictly for the duration of the call. For tight loops calling the same function repeatedly,
/// prefer <see cref="CreateSession"/> to amortize lease acquisition.
/// </remarks>
/// <example>
/// <code language="csharp">
/// var fn = module.GetFunction("hypot_floor");
/// double oneOff = fn.InvokeF64(3.0, 4.0);
///
/// using var session = fn.CreateSession();
/// double fast = session.InvokeF64(5.0, 12.0);
/// </code>
/// </example>
public readonly struct CompiledFunction
{
    private readonly CompiledModule _module;
    private readonly int _funcIndex;

    /// <summary>
    /// Gets the IR parameter and return type signature of this function.
    /// </summary>
    public IrFunctionSignature Signature { get; }

    /// <summary>
    /// Gets a value indicating whether this function was compiled with a trap-free, zero-context direct
    /// floating-point register ABI (<c>double(double, double, double, double)</c>) for <see cref="InvokeF64(double, double, double, double, ExecutionOptions?, HandleTable?, object?)"/>
    /// and <see cref="ExecutionSession.InvokeF64(double, double, double, double)"/>.
    /// </summary>
    public bool UsesDirectF64Abi => _module.HasDirectF64FastPath(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether this function was compiled with any of MicroJit's trap-free, zero-context
    /// direct register ABIs (<c>F64</c>, <c>F64Predicate</c>, <c>F32</c>, or <c>Scalar64</c>).
    /// </summary>
    public bool UsesDirectAbi => _module.HasDirectAbiFastPath(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether this function has a dedicated native SIMD vectorized batch kernel
    /// used by <c>InvokeBatch</c>.
    /// </summary>
    public bool HasSimdBatchKernel => _module.HasBatchSimdFastPath(_funcIndex);

    internal CompiledFunction(CompiledModule module, int funcIndex, IrFunctionSignature signature)
    {
        _module = module;
        _funcIndex = funcIndex;
        Signature = signature;
    }

    /// <summary>
    /// Creates a stack-scoped <see cref="ExecutionSession"/> for zero-CAS repeated invocations of this function.
    /// </summary>
    /// <param name="options">Optional fuel and recursion limits; defaults to <see cref="ExecutionOptions.Default"/>.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> exposed to registered host helpers.</param>
    /// <param name="callState">Optional per-session state exposed to host helpers via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>A disposable <see cref="ExecutionSession"/> bound to this function.</returns>
    public ExecutionSession CreateSession(ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.CreateSessionCore(_funcIndex, options ?? ExecutionOptions.Default, handles, callState);

    /// <summary>
    /// Creates a heap-storable, disposable <see cref="ExecutionHandle"/> holding a single ref-count lease for
    /// repeated invocations of this function from non-<c>ref struct</c> stateful callers.
    /// </summary>
    /// <param name="options">Optional fuel, recursion, and GC-transition limits; defaults to <see cref="ExecutionOptions.Default"/>.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> exposed to registered host helpers.</param>
    /// <param name="callState">Optional per-handle state exposed to host helpers via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>A disposable <see cref="ExecutionHandle"/> bound to this function.</returns>
    public ExecutionHandle CreateHandle(ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.CreateHandleCore(_funcIndex, options ?? ExecutionOptions.Default, handles, callState);

    /// <summary>
    /// Invokes this function with up to four integer arguments and returns its <see cref="int"/> (<see cref="IrType.I32"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The 32-bit signed integer returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe int InvokeI32(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        if (options.HasValue)
        {
            var opt = options.GetValueOrDefault();
            return (int)_module.ExecuteRaw4(_funcIndex, null, 0, arg0, arg1, arg2, arg3, in opt, handles, callState);
        }
        return (int)_module.ExecuteRaw4(_funcIndex, null, 0, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
    }

    /// <summary>
    /// Invokes this function with five to eight integer arguments and returns its <see cref="int"/> (<see cref="IrType.I32"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="arg4">Fifth scalar argument.</param>
    /// <param name="arg5">Sixth scalar argument.</param>
    /// <param name="arg6">Seventh scalar argument.</param>
    /// <param name="arg7">Eighth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The 32-bit signed integer returned by the function.</returns>
    public unsafe int InvokeI32(long arg0, long arg1, long arg2, long arg3, long arg4, long arg5 = 0, long arg6 = 0, long arg7 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => (int)_module.ExecuteRaw(_funcIndex, null, 0, arg0, arg1, arg2, arg3, options ?? ExecutionOptions.Default, handles, callState, arg4, arg5, arg6, arg7);

    /// <summary>
    /// Invokes this function with up to four integer arguments and returns its <see cref="long"/> (<see cref="IrType.I64"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The 64-bit signed integer returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeI64(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        if (options.HasValue)
        {
            var opt = options.GetValueOrDefault();
            return _module.ExecuteRaw4(_funcIndex, null, 0, arg0, arg1, arg2, arg3, in opt, handles, callState);
        }
        return _module.ExecuteRaw4(_funcIndex, null, 0, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
    }

    /// <summary>
    /// Invokes this function with five to eight integer arguments and returns its <see cref="long"/> (<see cref="IrType.I64"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="arg4">Fifth scalar argument.</param>
    /// <param name="arg5">Sixth scalar argument.</param>
    /// <param name="arg6">Seventh scalar argument.</param>
    /// <param name="arg7">Eighth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The 64-bit signed integer returned by the function.</returns>
    public unsafe long InvokeI64(long arg0, long arg1, long arg2, long arg3, long arg4, long arg5 = 0, long arg6 = 0, long arg7 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.ExecuteRaw(_funcIndex, null, 0, arg0, arg1, arg2, arg3, options ?? ExecutionOptions.Default, handles, callState, arg4, arg5, arg6, arg7);

    /// <summary>
    /// Invokes this function with up to four <see cref="float"/> (<see cref="IrType.F32"/>) arguments and returns its <see cref="float"/> result.
    /// </summary>
    /// <param name="arg0">First single-precision floating-point argument.</param>
    /// <param name="arg1">Second single-precision floating-point argument.</param>
    /// <param name="arg2">Third single-precision floating-point argument.</param>
    /// <param name="arg3">Fourth single-precision floating-point argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The IEEE-754 single-precision result returned by the function.</returns>
    public unsafe float InvokeF32(float arg0 = 0, float arg1 = 0, float arg2 = 0, float arg3 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.ExecuteF32(_funcIndex, arg0, arg1, arg2, arg3, options, handles, callState);

    /// <summary>
    /// Invokes this function with five to eight <see cref="float"/> (<see cref="IrType.F32"/>) arguments and returns its <see cref="float"/> result.
    /// </summary>
    /// <param name="arg0">First single-precision floating-point argument.</param>
    /// <param name="arg1">Second single-precision floating-point argument.</param>
    /// <param name="arg2">Third single-precision floating-point argument.</param>
    /// <param name="arg3">Fourth single-precision floating-point argument.</param>
    /// <param name="arg4">Fifth single-precision floating-point argument.</param>
    /// <param name="arg5">Sixth single-precision floating-point argument.</param>
    /// <param name="arg6">Seventh single-precision floating-point argument.</param>
    /// <param name="arg7">Eighth single-precision floating-point argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The IEEE-754 single-precision result returned by the function.</returns>
    public unsafe float InvokeF32(float arg0, float arg1, float arg2, float arg3, float arg4, float arg5 = 0, float arg6 = 0, float arg7 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        long bits = _module.ExecuteRaw(
            _funcIndex, null, 0,
            (uint)BitConverter.SingleToInt32Bits(arg0),
            (uint)BitConverter.SingleToInt32Bits(arg1),
            (uint)BitConverter.SingleToInt32Bits(arg2),
            (uint)BitConverter.SingleToInt32Bits(arg3),
            options ?? ExecutionOptions.Default, handles, callState,
            (uint)BitConverter.SingleToInt32Bits(arg4),
            (uint)BitConverter.SingleToInt32Bits(arg5),
            (uint)BitConverter.SingleToInt32Bits(arg6),
            (uint)BitConverter.SingleToInt32Bits(arg7));
        return BitConverter.Int32BitsToSingle((int)bits);
    }

    /// <summary>
    /// Invokes this function with up to four <see cref="double"/> (<see cref="IrType.F64"/>) arguments and returns its <see cref="double"/> result.
    /// </summary>
    /// <param name="arg0">First floating-point argument.</param>
    /// <param name="arg1">Second floating-point argument.</param>
    /// <param name="arg2">Third floating-point argument.</param>
    /// <param name="arg3">Fourth floating-point argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The IEEE-754 double-precision result returned by the function.</returns>
    public unsafe double InvokeF64(double arg0 = 0, double arg1 = 0, double arg2 = 0, double arg3 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.ExecuteF64(_funcIndex, arg0, arg1, arg2, arg3, options, handles, callState);

    /// <summary>
    /// Invokes this function with five to eight <see cref="double"/> (<see cref="IrType.F64"/>) arguments and returns its <see cref="double"/> result.
    /// </summary>
    /// <param name="arg0">First floating-point argument.</param>
    /// <param name="arg1">Second floating-point argument.</param>
    /// <param name="arg2">Third floating-point argument.</param>
    /// <param name="arg3">Fourth floating-point argument.</param>
    /// <param name="arg4">Fifth floating-point argument.</param>
    /// <param name="arg5">Sixth floating-point argument.</param>
    /// <param name="arg6">Seventh floating-point argument.</param>
    /// <param name="arg7">Eighth floating-point argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The IEEE-754 double-precision result returned by the function.</returns>
    public unsafe double InvokeF64(double arg0, double arg1, double arg2, double arg3, double arg4, double arg5 = 0, double arg6 = 0, double arg7 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        long bits = _module.ExecuteRaw(
            _funcIndex, null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3),
            options ?? ExecutionOptions.Default, handles, callState,
            BitConverter.DoubleToInt64Bits(arg4),
            BitConverter.DoubleToInt64Bits(arg5),
            BitConverter.DoubleToInt64Bits(arg6),
            BitConverter.DoubleToInt64Bits(arg7));
        return BitConverter.Int64BitsToDouble(bits);
    }

    /// <summary>
    /// Invokes a <c>(double...) -&gt; int</c> predicate function directly in hardware floating-point registers when eligible.
    /// </summary>
    /// <param name="arg0">First floating-point argument.</param>
    /// <param name="arg1">Second floating-point argument.</param>
    /// <param name="arg2">Third floating-point argument.</param>
    /// <param name="arg3">Fourth floating-point argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The 32-bit integer / boolean predicate result.</returns>
    public unsafe int InvokeF64Predicate(double arg0 = 0, double arg1 = 0, double arg2 = 0, double arg3 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.ExecuteF64Predicate(_funcIndex, arg0, arg1, arg2, arg3, options, handles, callState);

    /// <summary>
    /// Invokes this function with up to four raw 64-bit register arguments and returns the raw 64-bit return register value.
    /// </summary>
    /// <param name="arg0">First raw 64-bit argument.</param>
    /// <param name="arg1">Second raw 64-bit argument.</param>
    /// <param name="arg2">Third raw 64-bit argument.</param>
    /// <param name="arg3">Fourth raw 64-bit argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeRaw(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        if (options.HasValue)
        {
            var opt = options.GetValueOrDefault();
            return _module.ExecuteRaw4(_funcIndex, null, 0, arg0, arg1, arg2, arg3, in opt, handles, callState);
        }
        return _module.ExecuteRaw4(_funcIndex, null, 0, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
    }

    /// <summary>
    /// Invokes this function with five to eight raw 64-bit register arguments and returns the raw 64-bit return register value.
    /// </summary>
    /// <param name="arg0">First raw 64-bit argument.</param>
    /// <param name="arg1">Second raw 64-bit argument.</param>
    /// <param name="arg2">Third raw 64-bit argument.</param>
    /// <param name="arg3">Fourth raw 64-bit argument.</param>
    /// <param name="arg4">Fifth raw 64-bit argument.</param>
    /// <param name="arg5">Sixth raw 64-bit argument.</param>
    /// <param name="arg6">Seventh raw 64-bit argument.</param>
    /// <param name="arg7">Eighth raw 64-bit argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
    public unsafe long InvokeRaw(long arg0, long arg1, long arg2, long arg3, long arg4, long arg5 = 0, long arg6 = 0, long arg7 = 0, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        => _module.ExecuteRaw(_funcIndex, null, 0, arg0, arg1, arg2, arg3, options ?? ExecutionOptions.Default, handles, callState, arg4, arg5, arg6, arg7);

    /// <summary>
    /// Invokes this function with zero to eight raw 64-bit arguments passed as a span.
    /// </summary>
    /// <param name="args">Up to <see cref="IrFunctionSignature.MaxParameters"/> raw 64-bit arguments.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
    public unsafe long InvokeRaw(ReadOnlySpan<long> args, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        if (args.Length > IrFunctionSignature.MaxParameters)
            throw new ArgumentOutOfRangeException(nameof(args), $"At most {IrFunctionSignature.MaxParameters} arguments are supported.");

        long a0 = args.Length > 0 ? args[0] : 0;
        long a1 = args.Length > 1 ? args[1] : 0;
        long a2 = args.Length > 2 ? args[2] : 0;
        long a3 = args.Length > 3 ? args[3] : 0;
        if (args.Length <= 4)
            return InvokeRaw(a0, a1, a2, a3, options, handles, callState);

        long a4 = args[4];
        long a5 = args.Length > 5 ? args[5] : 0;
        long a6 = args.Length > 6 ? args[6] : 0;
        long a7 = args.Length > 7 ? args[7] : 0;
        return _module.ExecuteRaw(_funcIndex, null, 0, a0, a1, a2, a3, options ?? ExecutionOptions.Default, handles, callState, a4, a5, a6, a7);
    }

    // --- Scoped, Memory-Safe Buffer Invocation Overloads (zero unsafe in caller!) ---

    /// <summary>
    /// Invokes this function with a read-only UTF-16 character span bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <param name="buf0">Read-only character span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithReadOnlyChars(
        ReadOnlySpan<char> buf0,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        fixed (char* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = buf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.Readable;
            if (options.HasValue)
            {
                var opt = options.GetValueOrDefault();
                return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in opt, handles, callState);
            }
            return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
        }
    }

    /// <summary>
    /// Invokes this function with a read-only byte span bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <param name="buf0">Read-only byte span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithReadOnlyBytes(
        ReadOnlySpan<byte> buf0,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        fixed (byte* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = buf0.Length;
            desc.Flags = (uint)BufferFlags.Readable;
            if (options.HasValue)
            {
                var opt = options.GetValueOrDefault();
                return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in opt, handles, callState);
            }
            return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
        }
    }

    /// <summary>
    /// Invokes this function with a readable and writable byte span bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <param name="buf0">Readable/writable byte span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithBytes(
        Span<byte> buf0,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        fixed (byte* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = buf0.Length;
            desc.Flags = (uint)BufferFlags.ReadWrite;
            if (options.HasValue)
            {
                var opt = options.GetValueOrDefault();
                return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in opt, handles, callState);
            }
            return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
        }
    }

    /// <summary>
    /// Invokes this function with a read-only <see cref="double"/> span bound to <c>BufferId(0)</c> and returns the raw 64-bit result.
    /// </summary>
    /// <param name="buf0">Read-only double span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithDoubles(
        ReadOnlySpan<double> buf0,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        fixed (double* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = buf0.Length * sizeof(double);
            desc.Flags = (uint)BufferFlags.Readable;
            if (options.HasValue)
            {
                var opt = options.GetValueOrDefault();
                return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in opt, handles, callState);
            }
            return _module.ExecuteRaw4(_funcIndex, &desc, 1, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
        }
    }

    /// <summary>
    /// Invokes a function returning <see cref="IrType.F64"/> with a read-only <see cref="double"/> span bound to <c>BufferId(0)</c>.
    /// </summary>
    /// <param name="buf0">Read-only double span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The IEEE-754 double-precision result returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe double InvokeF64WithDoubles(
        ReadOnlySpan<double> buf0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        long bits = InvokeWithDoubles(buf0, options: options, handles: handles, callState: callState);
        return BitConverter.Int64BitsToDouble(bits);
    }

    /// <summary>
    /// Invokes this function with a read-only character input buffer (<c>BufferId(0)</c>) and a writable character output buffer (<c>BufferId(1)</c>).
    /// </summary>
    /// <param name="readBuf0">Read-only character span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="writeBuf1">Readable/writable character span exposed as <c>BufferId(1)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <param name="options">Optional fuel and recursion limits.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for host helpers.</param>
    /// <param name="callState">Optional per-invocation state exposed via <see cref="ExecutionHost.CallState"/>.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithCharsReadAndWrite(
        ReadOnlySpan<char> readBuf0,
        Span<char> writeBuf1,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        fixed (char* p0 = readBuf0)
        fixed (char* p1 = writeBuf1)
        {
            NativeBufferDescriptorPair descs;
            descs.First.Ptr = (byte*)p0;
            descs.First.ByteLength = readBuf0.Length * sizeof(char);
            descs.First.Flags = (uint)BufferFlags.Readable;
            descs.Second.Ptr = (byte*)p1;
            descs.Second.ByteLength = writeBuf1.Length * sizeof(char);
            descs.Second.Flags = (uint)BufferFlags.ReadWrite;
            if (options.HasValue)
            {
                var opt = options.GetValueOrDefault();
                return _module.ExecuteRaw4(_funcIndex, &descs.First, 2, arg0, arg1, arg2, arg3, in opt, handles, callState);
            }
            return _module.ExecuteRaw4(_funcIndex, &descs.First, 2, arg0, arg1, arg2, arg3, in ExecutionOptions.Default, handles, callState);
        }
    }

    // --- Auto-Vectorized Columnar / Batch Execution Overloads ---

    /// <summary>
    /// Evaluates a unary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<double> col0, Span<double> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, destination);
    }

    /// <summary>
    /// Evaluates a binary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/> and <paramref name="col1"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, Span<double> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, col1, destination);
    }

    /// <summary>
    /// Evaluates a ternary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col2"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, ReadOnlySpan<double> col2, Span<double> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, col1, col2, destination);
    }

    /// <summary>
    /// Evaluates a four-parameter <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col3"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="col3">Fourth input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, ReadOnlySpan<double> col2, ReadOnlySpan<double> col3, Span<double> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, col1, col2, col3, destination);
    }

    /// <summary>
    /// Evaluates a unary <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<float> col0, Span<float> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, destination);
    }

    /// <summary>
    /// Evaluates a binary <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/> and <paramref name="col1"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, Span<float> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, col1, destination);
    }

    /// <summary>
    /// Evaluates a ternary <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col2"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, ReadOnlySpan<float> col2, Span<float> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, col1, col2, destination);
    }

    /// <summary>
    /// Evaluates a four-parameter <see cref="IrType.F32"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>..<paramref name="col3"/>,
    /// dispatching to the native AVX2/SSE2/NEON SIMD kernel when <see cref="HasSimdBatchKernel"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="col0">First input column span.</param>
    /// <param name="col1">Second input column span.</param>
    /// <param name="col2">Third input column span.</param>
    /// <param name="col3">Fourth input column span.</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    /// <param name="options">Optional fuel and recursion limits for fallback execution.</param>
    /// <param name="handles">Optional <see cref="HandleTable"/> for fallback execution.</param>
    /// <param name="callState">Optional per-batch state for fallback execution.</param>
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, ReadOnlySpan<float> col2, ReadOnlySpan<float> col3, Span<float> destination, ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
    {
        using var session = CreateSession(options, handles, callState);
        session.InvokeBatch(col0, col1, col2, col3, destination);
    }
}
