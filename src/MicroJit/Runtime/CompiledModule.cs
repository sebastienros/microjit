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
         (OperatingSystem.IsWindows() ||
          OperatingSystem.IsLinux() ||
          OperatingSystem.IsFreeBSD() ||
          (OperatingSystem.IsMacOS() && MacExecutableMemoryCapabilities.IsSupported))) ||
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

        var opt = options.Optimization;
        bool hasObjPtr = ModuleUsesObjPtr(module);

#if NET8_0_OR_GREATER
        if (useNative && hasObjPtr && OperatingSystem.IsBrowser())
        {
            if (options.Backend == JitBackendKind.NativeJit)
                throw new PlatformNotSupportedException("Direct CLR managed object access (IrType.ObjPtr) is not supported in browser-wasm native execution; use JitBackendKind.Auto or JitBackendKind.Interpreter.");
            useNative = false;
        }
#endif

        if (!useNative)
        {
            if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            var interpExecModule = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
            var interpreted = CompiledModule.CreateInterpreted(module, helpers, options.ModuleState, opt, interpExecModule);
#if NET8_0_OR_GREATER
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: false, opt.MetricTagName);
#endif
            return interpreted;
        }

#if NET8_0_OR_GREATER
        if (OperatingSystem.IsBrowser())
        {
            var browserExecModule = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
            var wasmImage = WasmBaselineCompiler.CompileModule(browserExecModule, opt);
            var instantiated = WasmBrowserRuntime.InstantiateSync(wasmImage);
            var wasmCompiled = CompiledModule.CreateWasm(
                module,
                helpers,
                instantiated,
                retainIr: options.RetainIr,
                moduleState: options.ModuleState,
                optimization: opt,
                optimizedModule: browserExecModule);
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: true, opt.MetricTagName);
            return wasmCompiled;
        }

        if (hasObjPtr && !CanExecuteCooperativeGcNatively(module))
        {
            if (options.Backend == JitBackendKind.NativeJit)
                throw new PlatformNotSupportedException("Cooperative GC managed object access cannot run on native JIT when managed math or scan fallback callbacks are required on this CPU/platform.");
            if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            var fallbackExec = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
            var interpreted = CompiledModule.CreateInterpreted(module, helpers, options.ModuleState, opt, fallbackExec);
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: false, opt.MetricTagName);
            return interpreted;
        }

        if (options.CodeArena?.IsDisposed == true)
            throw new ObjectDisposedException(nameof(CodeArena));

        nint[]? unmanagedHelpers = helpers?.TryGetUnmanagedPointers();

        if (options.Tiering.Enabled && module.Functions.Length > 0)
        {
            var tieredCompiled = CompileNativeTiered(module, helpers, unmanagedHelpers, options);
            if (startTimestamp != 0)
            {
                string initialTag = tieredCompiled.GetInitialMetricTag();
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: true, initialTag);
            }
            return tieredCompiled;
        }

        var execModule = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
        var codegenConfig = new NativeCodegenConfig { Optimization = opt };
        CompiledNativeImage image;
        if (X86Base.X64.IsSupported)
            image = X64BaselineCompiler.CompileModule(execModule, unmanagedHelpers: unmanagedHelpers, config: codegenConfig);
        else if (ArmBase.Arm64.IsSupported)
            image = Arm64BaselineCompiler.CompileModule(execModule, unmanagedHelpers: unmanagedHelpers, config: codegenConfig);
        else
            throw new PlatformNotSupportedException($"Unsupported architecture {RuntimeInformation.ProcessArchitecture}.");

        var compiled = CompiledModule.CreateNative(
            module,
            helpers,
            image,
            retainIr: options.RetainIr,
            moduleState: options.ModuleState,
            arena: options.CodeArena?.Inner,
            emitPerfMap: options.EmitPerfMap,
            optimization: opt,
            optimizedModule: execModule);
        if (startTimestamp != 0)
            JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: true, opt.MetricTagName);
        return compiled;
#else
        throw new PlatformNotSupportedException("Native JIT is not supported on netstandard2.0.");
#endif
    }

#if NET8_0_OR_GREATER
    private static unsafe CompiledModule CompileNativeTiered(
        IrModule module,
        HostHelperRegistry? helpers,
        nint[]? unmanagedHelpers,
        CompilationOptions options)
    {
        var tiering = options.Tiering;
        var plans = TieringController.BuildPlans(
            module,
            tiering,
            out bool anyCanPromote,
            out bool anyStartsNative,
            out bool anyStartsInterpreted);

        if (anyStartsInterpreted && !MicroJitFeatureSwitches.IsInterpreterEnabled)
            throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();

        int fnCount = module.Functions.Length;
        var perFuncOpt = new OptimizationOptions[fnCount];
        bool[]? skipEmission = anyStartsInterpreted ? new bool[fnCount] : null;

        IrFunction[]? initialOptFuncs = null;
        for (int i = 0; i < fnCount; i++)
        {
            var step0 = plans[i][0];
            perFuncOpt[i] = step0.Options;
            if (skipEmission is not null)
                skipEmission[i] = step0.IsInterpreted;

            if (!step0.IsInterpreted && step0.Options.HasAnyIrOptimizations)
            {
                var optFn = IrOptimizer.OptimizeFunction(module, i, step0.Options);
                if (!ReferenceEquals(optFn, module.Functions[i]))
                {
                    if (initialOptFuncs is null)
                    {
                        initialOptFuncs = new IrFunction[fnCount];
                        for (int k = 0; k < fnCount; k++)
                            initialOptFuncs[k] = module.Functions[k];
                    }
                    initialOptFuncs[i] = optFn;
                }
            }
        }

        IrModule initialExecModule = initialOptFuncs is not null
            ? new IrModule(
                ImmutableCollectionsMarshal.AsImmutableArray(initialOptFuncs),
                module.ConstData,
                module.ExpectedHelpers,
                module.TypeProfileSiteCount)
            : module;

        if (!anyCanPromote && !anyStartsInterpreted)
        {
            // Every function is already at its final native target tier; compile statically without tiering overhead.
            var staticConfig = new NativeCodegenConfig
            {
                Optimization = tiering.TargetOptimization,
                PerFunctionOptimization = perFuncOpt,
            };
            CompiledNativeImage staticImage;
            if (X86Base.X64.IsSupported)
                staticImage = X64BaselineCompiler.CompileModule(initialExecModule, unmanagedHelpers: unmanagedHelpers, config: staticConfig);
            else if (ArmBase.Arm64.IsSupported)
                staticImage = Arm64BaselineCompiler.CompileModule(initialExecModule, unmanagedHelpers: unmanagedHelpers, config: staticConfig);
            else
                throw new PlatformNotSupportedException($"Unsupported architecture {RuntimeInformation.ProcessArchitecture}.");

            return CompiledModule.CreateNative(
                module,
                helpers,
                staticImage,
                retainIr: options.RetainIr,
                moduleState: options.ModuleState,
                arena: options.CodeArena?.Inner,
                emitPerfMap: options.EmitPerfMap,
                optimization: tiering.TargetOptimization,
                optimizedModule: initialExecModule);
        }

        long* tierCounters = (long*)NativeMemory.Alloc((nuint)(fnCount * sizeof(long)));
        NativeTypeProfileSlot* typeProfiles = null;
        long* deoptCounters = null;
        try
        {
            int profileSites = tiering.EnableInlineCacheSpecialization ? module.TypeProfileSiteCount : 0;
            if (profileSites > 0)
            {
                typeProfiles = (NativeTypeProfileSlot*)NativeMemory.AllocZeroed((nuint)profileSites, (nuint)sizeof(NativeTypeProfileSlot));
                if (tiering.DeoptMissThreshold > 0)
                {
                    deoptCounters = (long*)NativeMemory.Alloc((nuint)(fnCount * sizeof(long)));
                    for (int i = 0; i < fnCount; i++)
                        deoptCounters[i] = long.MaxValue;
                }
            }

            var perFuncCounters = new nint[fnCount];
            for (int i = 0; i < fnCount; i++)
            {
                bool canPromote = plans[i].Length > 1;
                tierCounters[i] = canPromote ? plans[i][0].ThresholdToNext : long.MaxValue;
                perFuncCounters[i] = (!plans[i][0].IsInterpreted && canPromote)
                    ? (nint)(tierCounters + i)
                    : 0;
            }

            CompiledNativeImage? initialImage = null;
            if (anyStartsNative)
            {
                var config = new NativeCodegenConfig
                {
                    Optimization = tiering.TargetOptimization,
                    PerFunctionOptimization = perFuncOpt,
                    IndirectCrossFunctionCalls = true,
                    PerFunctionTierCounters = perFuncCounters,
                    SkipFunctionEmission = skipEmission,
                    TypeProfilesAddress = (nint)typeProfiles,
                };

                if (X86Base.X64.IsSupported)
                    initialImage = X64BaselineCompiler.CompileModule(initialExecModule, unmanagedHelpers: unmanagedHelpers, config: config);
                else if (ArmBase.Arm64.IsSupported)
                    initialImage = Arm64BaselineCompiler.CompileModule(initialExecModule, unmanagedHelpers: unmanagedHelpers, config: config);
                else
                    throw new PlatformNotSupportedException($"Unsupported architecture {RuntimeInformation.ProcessArchitecture}.");
            }

            return CompiledModule.CreateNativeTiered(
                module,
                initialExecModule,
                helpers,
                unmanagedHelpers,
                initialImage,
                plans,
                tierCounters,
                typeProfiles,
                profileSites,
                deoptCounters,
                tiering,
                retainIr: options.RetainIr,
                moduleState: options.ModuleState,
                arena: options.CodeArena?.Inner,
                emitPerfMap: options.EmitPerfMap);
        }
        catch
        {
            NativeMemory.Free(tierCounters);
            if (typeProfiles is not null) NativeMemory.Free(typeProfiles);
            if (deoptCounters is not null) NativeMemory.Free(deoptCounters);
            throw;
        }
    }
#endif

    /// <summary>
    /// Verifies <paramref name="module"/> and applies MicroJit's target-independent IR optimization pipeline
    /// according to <paramref name="options"/>, returning the optimized <see cref="IrModule"/> for inspection,
    /// caching, or ahead-of-time analysis.
    /// </summary>
    /// <param name="module">The immutable IR module produced by <see cref="IrModuleBuilder.Build"/>.</param>
    /// <param name="options">Optimization settings controlling which IR passes run (e.g. <see cref="OptimizationOptions.O2"/>, <see cref="OptimizationOptions.O3"/>, <see cref="OptimizationOptions.Os"/>, or <see cref="OptimizationOptions.Oz"/>).</param>
    /// <returns>
    /// The optimized <see cref="IrModule"/>, or <paramref name="module"/> unchanged if no IR optimization passes
    /// are enabled or no transformations applied.
    /// </returns>
    /// <exception cref="IrVerificationException">Thrown if <paramref name="module"/> fails static IR verification.</exception>
    public static IrModule OptimizeIr(IrModule module, OptimizationOptions options)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        IrVerifier.Verify(module);
        return options.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, options) : module;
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

        var opt = options.Optimization;
        var execModule = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
        bool hasObjPtr = ModuleUsesObjPtr(module);
        if (hasObjPtr)
        {
            if (options.Backend == JitBackendKind.NativeJit)
                throw new PlatformNotSupportedException("Direct CLR managed object access (IrType.ObjPtr) is not supported in browser-wasm native execution; use JitBackendKind.Auto or JitBackendKind.Interpreter.");
            if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            var interpreted = CompiledModule.CreateInterpreted(module, helpers, options.ModuleState, opt, execModule);
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: false, opt.MetricTagName);
            return interpreted;
        }

        bool ready = WasmBrowserRuntime.IsReady || await WasmBrowserRuntime.InitializeAsync().ConfigureAwait(false);
        if (!ready)
        {
            if (options.Backend == JitBackendKind.NativeJit)
                throw new PlatformNotSupportedException($"Native WebAssembly JIT is not supported in this browser runtime ({RuntimeInformation.OSDescription}).");

            if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            var interpreted = CompiledModule.CreateInterpreted(module, helpers, options.ModuleState, opt, execModule);
            if (startTimestamp != 0)
                JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: false, opt.MetricTagName);
            return interpreted;
        }

        var wasmImage = WasmBaselineCompiler.CompileModule(execModule, opt);
        var instantiated = await WasmBrowserRuntime.InstantiateAsync(wasmImage).ConfigureAwait(false);
        var compiled = CompiledModule.CreateWasm(
            module,
            helpers,
            instantiated,
            retainIr: options.RetainIr,
            moduleState: options.ModuleState,
            optimization: opt,
            optimizedModule: execModule);
        if (startTimestamp != 0)
            JitMetrics.RecordCompileDuration(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, isNative: true, opt.MetricTagName);
        return compiled;
    }

    private static bool CanExecuteCooperativeGcNatively(IrModule module)
    {
        if (!ClrObjectLayout.IsTypeTokenSupported && ModuleUsesTypeTokens(module))
            return false;

        ModuleUsesRefStores(module, out bool usesObjStoreObj, out bool usesWindowStoreObj);
        if ((usesObjStoreObj || usesWindowStoreObj) && !ClrObjectLayout.IsWriteBarrierSupported)
            return false;
        if (usesWindowStoreObj && (!ClrObjectLayout.IsArrayCovarianceSupported || !BuiltInRuntimeHelpers.UsingNativeArrayWriteBarrierStub))
            return false;

        bool hasHardwareFloorCeil = !X86Base.X64.IsSupported || X64CpuFeatures.HasSse41;
        bool hasHardwareFma = !X86Base.X64.IsSupported || X64CpuFeatures.HasFma;
        var flags = DirectF64AbiAnalyzer.AnalyzeCallFlagsFast(
            module,
            hasNativeCodeBlock: true,
            hasHardwareFloorCeil,
            hasHardwareFma,
            BuiltInRuntimeHelpers.UsingNativeScanStubs);
        for (int i = 0; i < flags.Length; i++)
        {
            if ((flags[i] & FunctionCallFlags.RequiresCooperativeGc) != 0
                && (flags[i] & FunctionCallFlags.NoManagedCallbacks) == 0)
            {
                return false;
            }
        }
        return true;
    }

    private static bool ModuleUsesTypeTokens(IrModule module)
    {
        for (int f = 0; f < module.Functions.Length; f++)
        {
            var instrs = module.Functions[f].Instructions;
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op is IrOp.ObjLoadTypeToken or IrOp.CheckExactType or IrOp.GuardTypeToken or IrOp.ProfileTypeToken)
                    return true;
            }
        }
        return false;
    }

    private static void ModuleUsesRefStores(IrModule module, out bool usesObjStoreObj, out bool usesWindowStoreObj)
    {
        usesObjStoreObj = false;
        usesWindowStoreObj = false;
        for (int f = 0; f < module.Functions.Length; f++)
        {
            var instrs = module.Functions[f].Instructions;
            for (int i = 0; i < instrs.Length; i++)
            {
                var op = instrs[i].Op;
                if (op == IrOp.ObjStoreObj) usesObjStoreObj = true;
                else if (op == IrOp.WindowStoreObj) usesWindowStoreObj = true;
                if (usesObjStoreObj && usesWindowStoreObj)
                    return;
            }
        }
    }
#endif

    private static bool ModuleUsesObjPtr(IrModule module)
    {
        for (int f = 0; f < module.Functions.Length; f++)
        {
            var fn = module.Functions[f];
            if (fn.Signature.ReturnType == IrType.ObjPtr)
                return true;
            var ps = fn.Signature.Parameters;
            for (int p = 0; p < ps.Length; p++)
            {
                if (ps[p] == IrType.ObjPtr)
                    return true;
            }
            var instrs = fn.Instructions;
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op is IrOp.ConstNullObj or IrOp.EqObj or IrOp.NeObj or IrOp.SelectObj
                    or IrOp.CheckNotNull or IrOp.ObjLoadTypeToken or IrOp.CheckExactType or IrOp.GuardTypeToken or IrOp.ProfileTypeToken
                    or IrOp.ObjLoadU8 or IrOp.ObjLoadU16 or IrOp.ObjLoadI32
                    or IrOp.ObjLoadI64 or IrOp.ObjLoadF32 or IrOp.ObjLoadF64 or IrOp.ObjLoadObj
                    or IrOp.ObjStoreU8 or IrOp.ObjStoreU16 or IrOp.ObjStoreI32 or IrOp.ObjStoreI64
                    or IrOp.ObjStoreF32 or IrOp.ObjStoreF64 or IrOp.ObjStoreObj
                    or IrOp.ObjSliceWindow or IrOp.WindowLoadObj or IrOp.WindowStoreObj)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Verifies and compiles <paramref name="module"/> to raw x86-64 machine code bytes without mapping executable memory.
    /// </summary>
    /// <param name="module">The IR module to compile.</param>
    /// <param name="windowsAbi">
    /// Optional ABI override (<see langword="true"/> for Windows x64, <see langword="false"/> for System V AMD64,
    /// or <see langword="null"/> to match the current OS).
    /// </param>
    /// <param name="optimization">Optional optimization settings; defaults to <see cref="OptimizationOptions.O1"/>.</param>
    /// <returns>The emitted x86-64 machine code bytes for inspection, disassembly, or cross-platform testing.</returns>
    public static byte[] EmitX64MachineCode(IrModule module, bool? windowsAbi = null, OptimizationOptions? optimization = null)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        IrVerifier.Verify(module);
        var opt = optimization ?? OptimizationOptions.O1;
        var execModule = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
        return X64BaselineCompiler.CompileModule(execModule, forceWindowsAbi: windowsAbi, config: new NativeCodegenConfig { Optimization = opt }).MachineCode;
    }

    /// <summary>
    /// Verifies and compiles <paramref name="module"/> to raw ARM64 (AArch64) machine code bytes without mapping executable memory.
    /// </summary>
    /// <param name="module">The IR module to compile.</param>
    /// <param name="optimization">Optional optimization settings; defaults to <see cref="OptimizationOptions.O1"/>.</param>
    /// <returns>The emitted AArch64 machine code bytes for inspection, disassembly, or cross-platform testing.</returns>
    public static byte[] EmitArm64MachineCode(IrModule module, OptimizationOptions? optimization = null)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        IrVerifier.Verify(module);
        var opt = optimization ?? OptimizationOptions.O1;
        var execModule = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
        return Arm64BaselineCompiler.CompileModule(execModule, config: new NativeCodegenConfig { Optimization = opt }).MachineCode;
    }

    /// <summary>
    /// Verifies and compiles <paramref name="module"/> to a spec-compliant WebAssembly 2.0 binary module (<c>.wasm</c>)
    /// without instantiating it. Usable on any platform for inspection, ahead-of-time serialization, or execution
    /// in any WebAssembly host (browsers, Node.js, Wasmtime).
    /// </summary>
    /// <param name="module">The IR module to compile.</param>
    /// <param name="optimization">Optional optimization settings; defaults to <see cref="OptimizationOptions.O1"/>.</param>
    /// <returns>The emitted WebAssembly 2.0 binary module bytes starting with <c>\0asm\x01\0\0\0</c>.</returns>
    public static byte[] EmitWasmModule(IrModule module, OptimizationOptions? optimization = null)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(module);
#else
        NetStandardPolyfills.ThrowIfNull(module, nameof(module));
#endif
        IrVerifier.Verify(module);
        var opt = optimization ?? OptimizationOptions.O1;
        var execModule = opt.HasAnyIrOptimizations ? IrOptimizer.OptimizeModule(module, opt) : module;
        return WasmBaselineCompiler.CompileModule(execModule, opt).WasmBytes;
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
public sealed unsafe partial class CompiledModule : IDisposable
{
    private const int DisposedFlag = unchecked((int)0x8000_0000);
    private const int RefCountMask = 0x7FFF_FFFF;

    private readonly IrModule? _irModule;
    private readonly IrModule? _execIrModule;
    private readonly string[] _functionNames;
    private readonly IrFunctionSignature[] _functionSignatures;
    private readonly byte[] _objParamMasks;
    private readonly bool[] _returnsObjPtr;
    private readonly int _dataCount;
    private readonly HostHelperRegistry? _helpers;
    private readonly bool _hasManagedHelpers;
    private readonly object? _moduleState;
    private readonly OptimizationOptions _optimization;
    private readonly OptimizationLevel[] _funcOptLevels;
#if NET8_0_OR_GREATER
    private readonly ExecutableCodeBlock? _codeBlock;
    private readonly ExecutableCodeArena? _codeArena;
    private readonly bool _emitPerfMap;
    private readonly object _extraBlockLock = new();
    private List<ExecutableCodeBlock>? _extraCodeBlocks;
    private int _liveCodeBytes;
    private readonly WasmModuleHandle? _wasmHandle;
    private readonly int[]? _funcOffsets;
    private readonly nint[]? _directPointers;
    private readonly DirectAbiKind[]? _directAbiKinds;
    private readonly nint[]? _batchSimdPointers;
    private readonly IrType[]? _batchSimdEligible;
    private readonly IrFunction?[]? _lazyBatchSimdFunctions;
    private readonly FunctionCallFlags[] _funcCallFlags;
    private readonly TieringController? _tiering;
    private readonly bool _isNativeTiered;
    private readonly string _initialMetricTag;
    private long* _tierCounters;
    private NativeTypeProfileSlot* _typeProfiles;
    private long* _deoptCounters;
#endif
    private readonly int _typeProfileSiteCount;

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
    private bool IsNativeBacked => _codeBlock is not null || _wasmHandle is not null || _isNativeTiered;
    internal string GetInitialMetricTag() => _initialMetricTag;
    internal bool HasTierSourceIr => _tiering?.HasSourceIr == true;
    internal object ExtraBlockLock => _extraBlockLock;
    internal NativeTypeProfileSlot* TypeProfiles => _typeProfiles;
    internal long* DeoptCounters => _deoptCounters;
    internal int GetDeoptCount(int funcIndex) => _tiering?.GetDeoptCount(funcIndex) ?? 0;
    internal IrFunction? GetLatestTieredIr(int funcIndex) => _tiering?.GetLatestCompiledIr(funcIndex);
#else
    private bool IsNativeBacked => false;
    internal bool HasTierSourceIr => false;
    internal int GetDeoptCount(int funcIndex) => 0;
    internal IrFunction? GetLatestTieredIr(int funcIndex) => null;
#endif

    /// <summary>
    /// Gets the backend actually executing functions in this module (<see cref="JitBackendKind.NativeJit"/> or <see cref="JitBackendKind.Interpreter"/>).
    /// </summary>
    public JitBackendKind ActiveBackend => IsNativeBacked ? JitBackendKind.NativeJit : JitBackendKind.Interpreter;

    /// <summary>
    /// Gets the <see cref="OptimizationOptions"/> configured when compiling this module.
    /// </summary>
    public OptimizationOptions Optimization => _optimization;

    /// <summary>
    /// Gets the total size of the emitted native machine code (or WebAssembly module) in bytes, or <c>0</c> when running in interpreter mode.
    /// Includes any lazily compiled SIMD batch kernels and dynamically tiered function bodies.
    /// </summary>
    public int MachineCodeBytes =>
#if NET8_0_OR_GREATER
        Volatile.Read(ref _liveCodeBytes);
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

    internal IrModule ExecIrModule =>
#if NET8_0_OR_GREATER
        _execIrModule ?? _irModule ?? _tiering?.SourceIr!;
#else
        _execIrModule ?? _irModule!;
#endif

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

    /// <summary>
    /// Gets the number of polymorphic type-profiling / inline-cache sites registered in this module.
    /// </summary>
    public int TypeProfileSiteCount => _typeProfileSiteCount;

    /// <summary>
    /// Returns a point-in-time diagnostic snapshot of the polymorphic inline-cache site at <paramref name="siteId"/>.
    /// </summary>
    /// <param name="siteId">Zero-based type-profiling site index (<c>0 &lt;= siteId &lt; TypeProfileSiteCount</c>).</param>
    /// <returns>A <see cref="TypeProfileSnapshot"/> describing the observed concrete types and hit/miss counts.</returns>
    public TypeProfileSnapshot GetTypeProfile(int siteId)
    {
        if ((uint)siteId >= (uint)_typeProfileSiteCount)
            throw new ArgumentOutOfRangeException(nameof(siteId), $"Type profile site index {siteId} is out of range [0..{_typeProfileSiteCount}).");

#if NET8_0_OR_GREATER
        using var lease = EnterExecution();
        if (_typeProfiles is not null)
            return _typeProfiles[siteId].ToSnapshot(siteId);
#endif
        return new TypeProfileSnapshot(siteId, TypeProfileState.Uninitialized, 0, 0, 0, 0, 0);
    }

    /// <summary>
    /// Returns point-in-time diagnostic snapshots for all polymorphic inline-cache sites registered in this module.
    /// </summary>
    public TypeProfileSnapshot[] GetTypeProfiles()
    {
        if (_typeProfileSiteCount == 0)
            return [];

        var result = new TypeProfileSnapshot[_typeProfileSiteCount];
#if NET8_0_OR_GREATER
        using var lease = EnterExecution();
        if (_typeProfiles is not null)
        {
            for (int i = 0; i < _typeProfileSiteCount; i++)
                result[i] = _typeProfiles[i].ToSnapshot(i);
            return result;
        }
#endif
        for (int i = 0; i < _typeProfileSiteCount; i++)
            result[i] = new TypeProfileSnapshot(i, TypeProfileState.Uninitialized, 0, 0, 0, 0, 0);
        return result;
    }

    /// <summary>
    /// Asynchronously waits for all currently queued or in-progress background tiered-compilation promotions
    /// on this module to complete. Returns <see cref="Task.CompletedTask"/> immediately when tiering is disabled
    /// or no promotions are pending.
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token aborting the wait (does not cancel in-flight compilation).</param>
    /// <returns>A task that completes when all pending background tier-ups have finished.</returns>
    public Task WaitForPendingTierUpsAsync(CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        if (_tiering is not null)
            return _tiering.WaitForPendingAsync(cancellationToken);
#endif
        return Task.CompletedTask;
    }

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
        if ((flags & FunctionCallFlags.RequiresCooperativeGc) != 0)
        {
            alwaysSuppressGc = true;
            autoSuppressSmallBuffer = false;
            return;
        }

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
        if ((flags & FunctionCallFlags.RequiresCooperativeGc) != 0)
            return true;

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
        OptimizationOptions optimization,
        ExecutableCodeArena? codeArena = null,
        bool emitPerfMap = false,
        bool? imageHardwareFloorCeil = null,
        bool? imageHardwareFma = null,
        IrModule? optimizedModule = null,
        TierStep[][]? tierPlans = null,
        long* tierCounters = null,
        NativeTypeProfileSlot* typeProfiles = null,
        int typeProfileCount = 0,
        long* deoptCounters = null,
        TieringOptions tieringOptions = default,
        nint[]? unmanagedHelpers = null)
    {
        var execIr = optimizedModule ?? irModule;
        int fnCount = irModule.Functions.Length;
        _isNativeTiered = tierPlans is not null;
        _tierCounters = tierCounters;
        _typeProfiles = typeProfiles;
        _deoptCounters = deoptCounters;
        _typeProfileSiteCount = irModule.TypeProfileSiteCount;
        _functionNames = new string[fnCount];
        _functionSignatures = new IrFunctionSignature[fnCount];
        _objParamMasks = new byte[fnCount];
        _returnsObjPtr = new bool[fnCount];
        _funcOptLevels = new OptimizationLevel[fnCount];
        for (int i = 0; i < fnCount; i++)
        {
            var sig = irModule.Functions[i].Signature;
            _functionNames[i] = irModule.Functions[i].Name;
            _functionSignatures[i] = sig;
            _objParamMasks[i] = ComputeObjParamMask(sig);
            _returnsObjPtr[i] = sig.ReturnType == IrType.ObjPtr;
            _funcOptLevels[i] = tierPlans is not null ? tierPlans[i][0].ReportedLevel : optimization.Level;
        }
        _dataCount = irModule.ConstData.Length;

        _helpers = helpers;
        bool hasNativeCodeCapable = codeBlock is not null || _isNativeTiered;
        _hasManagedHelpers = helpers is not null && (hasNativeCodeCapable ? helpers.HasAnyManagedHelpers : helpers.Count > 0);
        _moduleState = moduleState;
        _optimization = optimization;
        _initialMetricTag = tierPlans is not null && fnCount > 0 ? tierPlans[0][0].MetricTag : optimization.MetricTagName;
        _codeBlock = codeBlock;
        _codeArena = codeArena;
        _emitPerfMap = emitPerfMap;
        _wasmHandle = wasmHandle;
        _funcOffsets = funcOffsets;
        _liveCodeBytes = codeBlock?.CodeLength ?? wasmHandle?.WasmByteLength ?? 0;

        bool hasHardwareFloorCeil = imageHardwareFloorCeil ?? (!X86Base.X64.IsSupported || X64CpuFeatures.HasSse41);
        bool hasHardwareFma = imageHardwareFma ?? (!X86Base.X64.IsSupported || X64CpuFeatures.HasFma);

        _funcCallFlags = ComputeFunctionCallFlags(
            execIr,
            hasNativeCodeCapable,
            directOffsets,
            wasmDirectPtrs,
            hasHardwareFloorCeil,
            hasHardwareFma,
            optimization);

        if (_isNativeTiered)
        {
            _directPointers = new nint[fnCount];
            _directAbiKinds = new DirectAbiKind[fnCount];
            if (codeBlock is not null && directOffsets is not null && directAbiKinds is not null)
            {
                nint baseAddr = codeBlock.BaseAddress;
                for (int i = 0; i < directOffsets.Length; i++)
                {
                    if (directOffsets[i] >= 0)
                    {
                        _directAbiKinds[i] = directAbiKinds[i];
                        _directPointers[i] = baseAddr + directOffsets[i];
                    }
                }
            }

            _batchSimdPointers = new nint[fnCount];
            _batchSimdEligible = new IrType[fnCount];
            _lazyBatchSimdFunctions = new IrFunction?[fnCount];
            if (codeBlock is not null && batchSimdOffsets is not null)
            {
                nint baseAddr = codeBlock.BaseAddress;
                for (int i = 0; i < batchSimdOffsets.Length; i++)
                {
                    if (batchSimdOffsets[i] >= 0)
                        _batchSimdPointers[i] = baseAddr + batchSimdOffsets[i];
                }
            }

            for (int i = 0; i < fnCount; i++)
            {
                var step0 = tierPlans![i][0];
                if (!step0.IsInterpreted
                    && _batchSimdPointers[i] == 0
                    && step0.Options.BatchSimd == BatchSimdMode.Lazy
                    && BatchSimdAnalyzer.CanVectorize(execIr.Functions[i], hasHardwareFloorCeil, hasHardwareFma, out var elemType))
                {
                    _batchSimdEligible[i] = elemType;
                    _lazyBatchSimdFunctions[i] = execIr.Functions[i];
                }
            }
        }
        else
        {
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
            else if (codeBlock is not null && optimization.BatchSimd == BatchSimdMode.Lazy && fnCount > 0)
            {
                IrType[]? eligible = null;
                IrFunction?[]? lazyFns = null;
                for (int i = 0; i < fnCount; i++)
                {
                    var fn = execIr.Functions[i];
                    if (BatchSimdAnalyzer.CanVectorize(fn, hasHardwareFloorCeil, hasHardwareFma, out var elemType))
                    {
                        eligible ??= new IrType[fnCount];
                        lazyFns ??= new IrFunction?[fnCount];
                        eligible[i] = elemType;
                        lazyFns[i] = fn;
                    }
                }
                if (eligible is not null)
                {
                    _batchSimdPointers = new nint[fnCount];
                    _batchSimdEligible = eligible;
                    _lazyBatchSimdFunctions = lazyFns;
                }
            }
        }

        AllocateUnmanagedTables(irModule, wasmStandardPtrs);

        if (_isNativeTiered)
        {
            _tiering = new TieringController(
                this,
                irModule,
                tieringOptions,
                tierPlans!,
                tierCounters,
                typeProfiles,
                typeProfileCount,
                deoptCounters,
                unmanagedHelpers,
                retainIr,
                _nativeFuncPointers,
                _directPointers!,
                _directAbiKinds!,
                _funcCallFlags);
        }

        // Interpreter always needs the IR at runtime; native/Wasm modules can drop the IR graph to save GC heap.
        _irModule = (!IsNativeBacked || retainIr) ? irModule : null;
        _execIrModule = !IsNativeBacked ? execIr : null;

        JitMemoryTracker.OnModuleCreated(_liveCodeBytes, _unmanagedBytesAllocated);
        _statsTracked = 1;
    }

    internal FunctionCallFlags GetCallFlags(int funcIndex)
        => (FunctionCallFlags)Volatile.Read(ref Unsafe.As<FunctionCallFlags, byte>(ref _funcCallFlags[funcIndex]));

    internal OptimizationLevel GetCurrentOptimizationLevel(int funcIndex)
        => (OptimizationLevel)Volatile.Read(ref Unsafe.As<OptimizationLevel, byte>(ref _funcOptLevels[funcIndex]));

    internal DirectAbiKind GetDirectAbiKind(int funcIndex)
    {
        if (_tiering is not null)
            return _tiering.GetSlot(funcIndex).DirectKind;
        return _directPointers is not null && Volatile.Read(ref _directPointers[funcIndex]) != 0
            ? (_directAbiKinds is not null ? _directAbiKinds[funcIndex] : DirectAbiKind.F64)
            : DirectAbiKind.None;
    }

    internal bool HasDirectF64FastPath(int funcIndex)
        => GetDirectAbiKind(funcIndex) == DirectAbiKind.F64;

    internal bool HasDirectAbiFastPath(int funcIndex)
        => GetDirectAbiKind(funcIndex) != DirectAbiKind.None;

    internal bool HasBatchSimdFastPath(int funcIndex)
        => _batchSimdPointers is not null && Volatile.Read(ref _batchSimdPointers[funcIndex]) != 0;

    internal bool CanCompileBatchSimd(int funcIndex)
        => HasBatchSimdFastPath(funcIndex)
            || (_lazyBatchSimdFunctions is not null && Volatile.Read(ref _lazyBatchSimdFunctions[funcIndex]) is not null);

    internal nint GetBatchSimdPointer(int funcIndex)
        => _batchSimdPointers is not null ? Volatile.Read(ref _batchSimdPointers[funcIndex]) : 0;

    internal nint GetNativeFuncPointer(int funcIndex)
        => _nativeFuncPointers is not null ? Volatile.Read(ref _nativeFuncPointers[funcIndex]) : 0;

    internal ExecutableCodeBlock? TryAllocateTierCodeBlock(ReadOnlySpan<byte> codeSpan)
    {
        try
        {
            return ExecutableCodeBlock.AllocateAndSeal(codeSpan, _codeArena);
        }
        catch (ObjectDisposedException)
        {
            // Scoped CodeArena was disposed; leave function running at its existing tier.
            return null;
        }
    }

    internal void InstallTierCodeBlockAndNativePointerLocked(
        int funcIndex,
        string functionName,
        OptimizationLevel level,
        CompiledSingleFunctionImage image,
        ExecutableCodeBlock block,
        ExecutableCodeBlock? upgradedBatchBlock)
    {
        _extraCodeBlocks ??= new List<ExecutableCodeBlock>();
        _extraCodeBlocks.Add(block);
        Interlocked.Add(ref _liveCodeBytes, block.CodeLength);
        JitMemoryTracker.OnCodeBlockAdded(block.CodeLength);

        if (upgradedBatchBlock is not null)
        {
            _extraCodeBlocks.Add(upgradedBatchBlock);
            Interlocked.Add(ref _liveCodeBytes, upgradedBatchBlock.CodeLength);
            JitMemoryTracker.OnCodeBlockAdded(upgradedBatchBlock.CodeLength);
        }

        if (PerfMapWriter.IsEnabled(_emitPerfMap))
        {
            PerfMapWriter.TryEmitSymbol(block.BaseAddress, block.CodeLength, $"{functionName}$tier_{level}");
            if (upgradedBatchBlock is not null)
                PerfMapWriter.TryEmitSymbol(upgradedBatchBlock.BaseAddress, upgradedBatchBlock.CodeLength, $"{functionName}$batch_simd_{level}");
        }

        if (image.StandardOffset >= 0 && _nativeFuncPointers is not null)
            Volatile.Write(ref _nativeFuncPointers[funcIndex], block.BaseAddress + image.StandardOffset);
    }

    internal void PublishTierMetadataLocked(
        int funcIndex,
        IrFunction compiledFn,
        OptimizationOptions opt,
        CompiledSingleFunctionImage image,
        ExecutableCodeBlock block,
        ExecutableCodeBlock? upgradedBatchBlock,
        nint directPtr,
        DirectAbiKind directKind,
        FunctionCallFlags callFlags)
    {
        if (_directAbiKinds is not null && _directPointers is not null)
        {
            _directAbiKinds[funcIndex] = directKind;
            Volatile.Write(ref _directPointers[funcIndex], directPtr);
        }

        Volatile.Write(ref Unsafe.As<FunctionCallFlags, byte>(ref _funcCallFlags[funcIndex]), (byte)callFlags);
        Volatile.Write(ref Unsafe.As<OptimizationLevel, byte>(ref _funcOptLevels[funcIndex]), (byte)opt.Level);

        if (_batchSimdPointers is not null)
        {
            if (image.BatchSimdOffset >= 0)
            {
                Volatile.Write(ref _batchSimdPointers[funcIndex], block.BaseAddress + image.BatchSimdOffset);
                if (_lazyBatchSimdFunctions is not null)
                    Volatile.Write(ref _lazyBatchSimdFunctions[funcIndex], null);
            }
            else if (upgradedBatchBlock is not null)
            {
                Volatile.Write(ref _batchSimdPointers[funcIndex], upgradedBatchBlock.BaseAddress);
                if (_lazyBatchSimdFunctions is not null)
                    Volatile.Write(ref _lazyBatchSimdFunctions[funcIndex], null);
            }
            else if (opt.BatchSimd == BatchSimdMode.Lazy
                && Volatile.Read(ref _batchSimdPointers[funcIndex]) == 0
                && _batchSimdEligible is not null
                && _lazyBatchSimdFunctions is not null
                && BatchSimdAnalyzer.CanVectorize(compiledFn, image.HasHardwareFloorCeil, image.HasHardwareFma, out var elemType))
            {
                _batchSimdEligible[funcIndex] = elemType;
                Volatile.Write(ref _lazyBatchSimdFunctions[funcIndex], compiledFn);
            }
        }
    }

    internal bool TryEnsureLazyBatchSimd(int funcIndex, out nint ptr)
    {
        if (_batchSimdPointers is null)
        {
            ptr = 0;
            return false;
        }

        ptr = Volatile.Read(ref _batchSimdPointers[funcIndex]);
        if (ptr != 0)
            return true;

        if (_lazyBatchSimdFunctions is null || Volatile.Read(ref _lazyBatchSimdFunctions[funcIndex]) is null)
            return false;

        return TryCompileLazyBatchSimdSlow(funcIndex, out ptr);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryCompileLazyBatchSimdSlow(int funcIndex, out nint ptr)
    {
        lock (_extraBlockLock)
        {
            ptr = Volatile.Read(ref _batchSimdPointers![funcIndex]);
            if (ptr != 0)
                return true;

            var fn = _lazyBatchSimdFunctions![funcIndex];
            if (fn is null || IsDisposed || (_codeBlock is null && !_isNativeTiered))
            {
                ptr = 0;
                return false;
            }

            IrType elemType = _batchSimdEligible![funcIndex];
            if (elemType is not (IrType.F64 or IrType.F32))
            {
                Volatile.Write(ref _lazyBatchSimdFunctions[funcIndex], null);
                ptr = 0;
                return false;
            }

            byte[] codeBuf;
            int codeLen;
            if (X86Base.X64.IsSupported)
            {
                (codeBuf, codeLen) = X64BaselineCompiler.CompileBatchSimdOnly(fn, elemType);
            }
            else if (ArmBase.Arm64.IsSupported)
            {
                (codeBuf, codeLen) = Arm64BaselineCompiler.CompileBatchSimdOnly(fn, elemType);
            }
            else
            {
                Volatile.Write(ref _lazyBatchSimdFunctions[funcIndex], null);
                ptr = 0;
                return false;
            }

            ExecutableCodeBlock block;
            try
            {
                block = ExecutableCodeBlock.AllocateAndSeal(codeBuf.AsSpan(0, codeLen), _codeArena);
            }
            catch (ObjectDisposedException)
            {
                // Scoped CodeArena was disposed before first InvokeBatch; gracefully fall back to scalar execution.
                Volatile.Write(ref _lazyBatchSimdFunctions[funcIndex], null);
                ptr = 0;
                return false;
            }

            _extraCodeBlocks ??= new List<ExecutableCodeBlock>();
            _extraCodeBlocks.Add(block);
            Interlocked.Add(ref _liveCodeBytes, block.CodeLength);
            JitMemoryTracker.OnCodeBlockAdded(block.CodeLength);

            if (PerfMapWriter.IsEnabled(_emitPerfMap))
                PerfMapWriter.TryEmitSymbol(block.BaseAddress, block.CodeLength, $"{fn.Name}$batch_simd");

            ptr = block.BaseAddress;
            Volatile.Write(ref _batchSimdPointers[funcIndex], ptr);
            Volatile.Write(ref _lazyBatchSimdFunctions[funcIndex], null);
            return true;
        }
    }

    private static FunctionCallFlags[] ComputeFunctionCallFlags(
        IrModule module,
        bool hasNativeCodeBlock,
        int[]? directOffsets,
        nint[]? wasmDirectPtrs,
        bool hasHardwareFloorCeil,
        bool hasHardwareFma,
        OptimizationOptions optimization)
    {
        if (optimization.RegisterAllocation == RegisterAllocationMode.None && !optimization.EnableDirectAbi)
        {
            return DirectF64AbiAnalyzer.AnalyzeCallFlagsFast(
                module,
                hasNativeCodeBlock,
                hasHardwareFloorCeil,
                hasHardwareFma,
                BuiltInRuntimeHelpers.UsingNativeScanStubs);
        }

        return DirectF64AbiAnalyzer.AnalyzeCallFlags(
            module,
            hasNativeCodeBlock,
            hasHardwareFloorCeil,
            hasHardwareFma,
            BuiltInRuntimeHelpers.UsingNativeScanStubs,
            directOffsets,
            wasmDirectPtrs);
    }

    internal static CompiledModule CreateInterpreted(
        IrModule module,
        HostHelperRegistry? helpers,
        object? moduleState = null,
        OptimizationOptions optimization = default,
        IrModule? optimizedModule = null)
        => new(module, helpers, null, null, null, null, null, null, null, null, retainIr: true, moduleState, optimization, optimizedModule: optimizedModule);

    internal static CompiledModule CreateNative(
        IrModule module,
        HostHelperRegistry? helpers,
        CompiledNativeImage image,
        bool retainIr = true,
        object? moduleState = null,
        ExecutableCodeArena? arena = null,
        bool emitPerfMap = false,
        OptimizationOptions optimization = default,
        IrModule? optimizedModule = null)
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
                optimization,
                arena,
                emitPerfMap,
                image.HasHardwareFloorCeil,
                image.HasHardwareFma,
                optimizedModule);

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

    internal static CompiledModule CreateNativeTiered(
        IrModule module,
        IrModule initialExecModule,
        HostHelperRegistry? helpers,
        nint[]? unmanagedHelpers,
        CompiledNativeImage? initialImage,
        TierStep[][] plans,
        long* tierCounters,
        NativeTypeProfileSlot* typeProfiles,
        int typeProfileCount,
        long* deoptCounters,
        TieringOptions tieringOptions,
        bool retainIr = true,
        object? moduleState = null,
        ExecutableCodeArena? arena = null,
        bool emitPerfMap = false)
    {
        ExecutableCodeBlock? block = initialImage is not null && initialImage.CodeSpan.Length > 0
            ? ExecutableCodeBlock.AllocateAndSeal(initialImage.CodeSpan, arena)
            : null;
        try
        {
            var compiled = new CompiledModule(
                module,
                helpers,
                block,
                wasmHandle: null,
                funcOffsets: initialImage?.FunctionOffsets,
                directOffsets: initialImage?.DirectF64Offsets,
                directAbiKinds: initialImage?.DirectAbiKinds,
                batchSimdOffsets: initialImage?.BatchSimdOffsets,
                wasmStandardPtrs: null,
                wasmDirectPtrs: null,
                retainIr: retainIr,
                moduleState: moduleState,
                optimization: tieringOptions.TargetOptimization,
                codeArena: arena,
                emitPerfMap: emitPerfMap,
                imageHardwareFloorCeil: initialImage?.HasHardwareFloorCeil,
                imageHardwareFma: initialImage?.HasHardwareFma,
                optimizedModule: initialExecModule,
                tierPlans: plans,
                tierCounters: tierCounters,
                typeProfiles: typeProfiles,
                typeProfileCount: typeProfileCount,
                deoptCounters: deoptCounters,
                tieringOptions: tieringOptions,
                unmanagedHelpers: unmanagedHelpers);

            if (block is not null && initialImage is not null && PerfMapWriter.IsEnabled(emitPerfMap))
                PerfMapWriter.TryEmitModule(block.BaseAddress, module, initialImage);

            return compiled;
        }
        catch
        {
            block?.Dispose();
            throw;
        }
    }

    internal static CompiledModule CreateWasm(
        IrModule module,
        HostHelperRegistry? helpers,
        WasmInstantiatedModule instantiated,
        bool retainIr = true,
        object? moduleState = null,
        OptimizationOptions optimization = default,
        IrModule? optimizedModule = null)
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
                moduleState: moduleState,
                optimization: optimization,
                optimizedModule: optimizedModule);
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
        if (_isNativeTiered)
        {
            funcPtrCount = irModule.Functions.Length;
        }
        else if (_codeBlock is not null && _funcOffsets is not null && _funcOffsets.Length > 0)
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

        long tierCounterBytes = _tierCounters is not null ? (long)irModule.Functions.Length * sizeof(long) : 0;
        long typeProfileBytes = _typeProfiles is not null ? (long)_typeProfileSiteCount * sizeof(NativeTypeProfileSlot) : 0;
        long deoptCounterBytes = _deoptCounters is not null ? (long)irModule.Functions.Length * sizeof(long) : 0;
        long extraTierBytes = tierCounterBytes + typeProfileBytes + deoptCounterBytes;
        nuint funcPtrBytes = (nuint)(funcPtrCount * sizeof(nint));
        nuint logicalBytes = arenaBytes + descBytes + funcPtrBytes;
        if (logicalBytes == 0)
        {
            _unmanagedBytesAllocated = extraTierBytes;
            return;
        }

        nuint alignPad = arenaBytes > 0 ? (nuint)15 : 0;
        void* raw = NativeMemory.Alloc(logicalBytes + alignPad);
        _unmanagedAllocation = raw;
        _unmanagedBytesAllocated = (long)logicalBytes + extraTierBytes;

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
            else
            {
                new Span<nint>(_nativeFuncPointers, funcPtrCount).Clear();
            }
        }
    }
#else
    private CompiledModule(
        IrModule irModule,
        HostHelperRegistry? helpers,
        object? moduleState,
        OptimizationOptions optimization,
        IrModule? optimizedModule = null)
    {
        int fnCount = irModule.Functions.Length;
        _typeProfileSiteCount = irModule.TypeProfileSiteCount;
        _functionNames = new string[fnCount];
        _functionSignatures = new IrFunctionSignature[fnCount];
        _objParamMasks = new byte[fnCount];
        _returnsObjPtr = new bool[fnCount];
        _funcOptLevels = new OptimizationLevel[fnCount];
        for (int i = 0; i < fnCount; i++)
        {
            var sig = irModule.Functions[i].Signature;
            _functionNames[i] = irModule.Functions[i].Name;
            _functionSignatures[i] = sig;
            _objParamMasks[i] = ComputeObjParamMask(sig);
            _returnsObjPtr[i] = sig.ReturnType == IrType.ObjPtr;
            _funcOptLevels[i] = optimization.Level;
        }
        _dataCount = irModule.ConstData.Length;
        _helpers = helpers;
        _hasManagedHelpers = helpers is not null && helpers.Count > 0;
        _moduleState = moduleState;
        _optimization = optimization;
        _irModule = irModule;
        _execIrModule = optimizedModule ?? irModule;

        AllocateUnmanagedDataNetStandard(irModule);

        JitMemoryTracker.OnModuleCreated(0, _unmanagedBytesAllocated);
        _statsTracked = 1;
    }

    internal FunctionCallFlags GetCallFlags(int funcIndex) => FunctionCallFlags.None;
    internal OptimizationLevel GetCurrentOptimizationLevel(int funcIndex) => _funcOptLevels[funcIndex];
    internal DirectAbiKind GetDirectAbiKind(int funcIndex) => DirectAbiKind.None;
    internal bool HasDirectF64FastPath(int funcIndex) => false;
    internal bool HasDirectAbiFastPath(int funcIndex) => false;
    internal bool HasBatchSimdFastPath(int funcIndex) => false;
    internal bool CanCompileBatchSimd(int funcIndex) => false;
    internal nint GetBatchSimdPointer(int funcIndex) => 0;

    internal static CompiledModule CreateInterpreted(
        IrModule module,
        HostHelperRegistry? helpers,
        object? moduleState = null,
        OptimizationOptions optimization = default,
        IrModule? optimizedModule = null)
        => new(module, helpers, moduleState, optimization, optimizedModule);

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

    internal bool TryEnterExecution()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _state);
            if ((cur & DisposedFlag) != 0 || (cur & RefCountMask) == 0)
                return false;
            if (Interlocked.CompareExchange(ref _state, cur + 1, cur) == cur)
                return true;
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
        lock (_extraBlockLock)
        {
            if (_extraCodeBlocks is not null)
            {
                for (int i = 0; i < _extraCodeBlocks.Count; i++)
                    _extraCodeBlocks[i].Dispose();
                _extraCodeBlocks.Clear();
            }
        }

        if (_unmanagedAllocation is not null)
        {
            _nativeDataDescriptors = null;
            _nativeDataArena = null;
            _nativeFuncPointers = null;
            NativeMemory.Free(_unmanagedAllocation);
            _unmanagedAllocation = null;
        }

        if (_tierCounters is not null)
        {
            NativeMemory.Free(_tierCounters);
            _tierCounters = null;
        }

        if (_typeProfiles is not null)
        {
            NativeMemory.Free(_typeProfiles);
            _typeProfiles = null;
        }

        if (_deoptCounters is not null)
        {
            NativeMemory.Free(_deoptCounters);
            _deoptCounters = null;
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
        if (_tiering is not null)
            return ExecuteF64Tiered(funcIndex, arg0, arg1, arg2, arg3, options, handleTable, callState);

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
    private double ExecuteF64Tiered(
        int funcIndex,
        double arg0,
        double arg1,
        double arg2,
        double arg3,
        ExecutionOptions? options,
        HandleTable? handleTable,
        object? callState)
    {
        var tierSlot = _tiering!.GetSlot(funcIndex);
        if (tierSlot.DirectPtr != 0)
        {
            double res;
            if (tierSlot.DirectKind == DirectAbiKind.F64)
            {
                if (Volatile.Read(ref _fastGuardEnabled) == 0)
                    EnableFastGuard();
                var guardSlot = FastExecutionGuard.GetOrCreateThreadSlot();
                if (guardSlot.ActiveModule is null)
                {
                    Volatile.Write(ref guardSlot.ActiveModule, this);
                    if (Volatile.Read(ref _state) > 0)
                    {
                        res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)tierSlot.DirectPtr)(arg0, arg1, arg2, arg3);
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        if (Volatile.Read(ref _state) < 0)
                            OnFastReaderExitedDisposed();
                    }
                    else
                    {
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                        return 0;
                    }
                }
                else
                {
                    res = InvokeDirectF64Reentrant(tierSlot.DirectPtr, arg0, arg1, arg2, arg3);
                }

                if (tierSlot.NeedsTierPoll)
                    _tiering.PollAfterNativeCall(funcIndex, tierSlot);
                return res;
            }

            if (tierSlot.DirectKind == DirectAbiKind.Scalar64)
            {
                long raw = InvokeDirectRawGuarded(
                    DirectAbiKind.Scalar64,
                    tierSlot.DirectPtr,
                    BitConverter.DoubleToInt64Bits(arg0),
                    BitConverter.DoubleToInt64Bits(arg1),
                    BitConverter.DoubleToInt64Bits(arg2),
                    BitConverter.DoubleToInt64Bits(arg3));
                if (tierSlot.NeedsTierPoll)
                    _tiering.PollAfterNativeCall(funcIndex, tierSlot);
                return BitConverter.Int64BitsToDouble(raw);
            }
        }

        return ExecuteF64Fallback(funcIndex, arg0, arg1, arg2, arg3, options, handleTable, callState);
    }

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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeNativePtrReentrant(nint fnPtr, NativeExecContext* ctx, long arg0, long arg1, long arg2, long arg3, bool suppressGc)
    {
        EnterExecutionCore();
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
        if (_tiering is not null)
            return ExecuteF64PredicateTiered(funcIndex, arg0, arg1, arg2, arg3, options, handleTable, callState);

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

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ExecuteF64PredicateTiered(
        int funcIndex,
        double arg0,
        double arg1,
        double arg2,
        double arg3,
        ExecutionOptions? options,
        HandleTable? handleTable,
        object? callState)
    {
        var tierSlot = _tiering!.GetSlot(funcIndex);
        if (tierSlot.DirectPtr != 0 && tierSlot.DirectKind == DirectAbiKind.F64Predicate)
        {
            int res;
            if (Volatile.Read(ref _fastGuardEnabled) == 0)
                EnableFastGuard();
            var guardSlot = FastExecutionGuard.GetOrCreateThreadSlot();
            if (guardSlot.ActiveModule is null)
            {
                Volatile.Write(ref guardSlot.ActiveModule, this);
                if (Volatile.Read(ref _state) > 0)
                {
                    res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)tierSlot.DirectPtr)(arg0, arg1, arg2, arg3);
                    Volatile.Write(ref guardSlot.ActiveModule, null);
                    if (Volatile.Read(ref _state) < 0)
                        OnFastReaderExitedDisposed();
                }
                else
                {
                    Volatile.Write(ref guardSlot.ActiveModule, null);
                    OnFastReaderExitedDisposed();
                    ThrowModuleDisposed();
                    return 0;
                }
            }
            else
            {
                res = InvokeDirectF64PredicateReentrant(tierSlot.DirectPtr, arg0, arg1, arg2, arg3);
            }

            if (tierSlot.NeedsTierPoll)
                _tiering.PollAfterNativeCall(funcIndex, tierSlot);
            return res;
        }

        var opt = options ?? ExecutionOptions.Default;
        return (int)ExecuteRaw4Tiered(
            funcIndex, null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3),
            in opt, handleTable, callState);
    }
#endif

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
        if (_tiering is not null)
            return ExecuteF32Tiered(funcIndex, arg0, arg1, arg2, arg3, options, handleTable, callState);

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

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private float ExecuteF32Tiered(
        int funcIndex,
        float arg0,
        float arg1,
        float arg2,
        float arg3,
        ExecutionOptions? options,
        HandleTable? handleTable,
        object? callState)
    {
        var tierSlot = _tiering!.GetSlot(funcIndex);
        if (tierSlot.DirectPtr != 0)
        {
            if (tierSlot.DirectKind == DirectAbiKind.F32)
            {
                float res;
                if (Volatile.Read(ref _fastGuardEnabled) == 0)
                    EnableFastGuard();
                var guardSlot = FastExecutionGuard.GetOrCreateThreadSlot();
                if (guardSlot.ActiveModule is null)
                {
                    Volatile.Write(ref guardSlot.ActiveModule, this);
                    if (Volatile.Read(ref _state) > 0)
                    {
                        res = ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)tierSlot.DirectPtr)(arg0, arg1, arg2, arg3);
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        if (Volatile.Read(ref _state) < 0)
                            OnFastReaderExitedDisposed();
                    }
                    else
                    {
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                        return 0;
                    }
                }
                else
                {
                    res = InvokeDirectF32Reentrant(tierSlot.DirectPtr, arg0, arg1, arg2, arg3);
                }

                if (tierSlot.NeedsTierPoll)
                    _tiering.PollAfterNativeCall(funcIndex, tierSlot);
                return res;
            }

            if (tierSlot.DirectKind == DirectAbiKind.Scalar64)
            {
                long raw = InvokeDirectRawGuarded(
                    DirectAbiKind.Scalar64,
                    tierSlot.DirectPtr,
                    (uint)BitConverter.SingleToInt32Bits(arg0),
                    (uint)BitConverter.SingleToInt32Bits(arg1),
                    (uint)BitConverter.SingleToInt32Bits(arg2),
                    (uint)BitConverter.SingleToInt32Bits(arg3));
                if (tierSlot.NeedsTierPoll)
                    _tiering.PollAfterNativeCall(funcIndex, tierSlot);
                return BitConverter.Int32BitsToSingle((int)raw);
            }
        }

        return ExecuteF32Fallback(funcIndex, arg0, arg1, arg2, arg3, options, handleTable, callState);
    }
#endif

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
        ThrowIfRequiresObjectInvocation(funcIndex);
#if NET8_0_OR_GREATER
        if (_tiering is not null)
            return ExecuteRaw4Tiered(funcIndex, buffers, bufferCount, arg0, arg1, arg2, arg3, in options, handleTable, callState);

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
                    ctx.LocalFunctions = _nativeFuncPointers;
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
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long ExecuteRaw4Tiered(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        in ExecutionOptions options,
        HandleTable? handleTable,
        object? callState)
    {
        var tierSlot = _tiering!.GetSlot(funcIndex);
        if (tierSlot.DirectPtr != 0)
        {
            long res = InvokeDirectRawGuarded(tierSlot.DirectKind, tierSlot.DirectPtr, arg0, arg1, arg2, arg3);
            if (tierSlot.NeedsTierPoll)
                _tiering.PollAfterNativeCall(funcIndex, tierSlot);
            return res;
        }

        if (!tierSlot.IsInterpreted && tierSlot.StdPtr != 0)
        {
            FunctionCallFlags flags = tierSlot.CallFlags;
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
                ctx.LocalFunctions = _nativeFuncPointers;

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
                var guardSlot = FastExecutionGuard.GetOrCreateThreadSlot();
                long fastResult;
                if (guardSlot.ActiveModule is null)
                {
                    Volatile.Write(ref guardSlot.ActiveModule, this);
                    if (Volatile.Read(ref _state) > 0)
                    {
                        fastResult = suppressGc
                            ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)tierSlot.StdPtr)(&ctx, arg0, arg1, arg2, arg3)
                            : InvokeStandardWithGcTransition(tierSlot.StdPtr, &ctx, arg0, arg1, arg2, arg3);
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        if (Volatile.Read(ref _state) < 0)
                            OnFastReaderExitedDisposed();
                    }
                    else
                    {
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                        return 0;
                    }
                }
                else
                {
                    fastResult = InvokeNativePtrReentrant(tierSlot.StdPtr, &ctx, arg0, arg1, arg2, arg3, suppressGc);
                }

                if (ctx.TrapCode != 0)
                    ThrowTrapCode(ctx.TrapCode);

                if (tierSlot.NeedsTierPoll)
                    _tiering.PollAfterNativeCall(funcIndex, tierSlot);

                return fastResult;
            }
        }

        return ExecuteRawSlowTiered(tierSlot, funcIndex, buffers, bufferCount, arg0, arg1, arg2, arg3, 0, 0, 0, 0, options, handleTable, callState);
    }
#endif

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
        ThrowIfRequiresObjectInvocation(funcIndex);
#if NET8_0_OR_GREATER
        if (_tiering is not null)
            return ExecuteRawTiered(funcIndex, buffers, bufferCount, arg0, arg1, arg2, arg3, options, handleTable, callState, arg4, arg5, arg6, arg7);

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
                    ctx.LocalFunctions = _nativeFuncPointers;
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

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long ExecuteRawTiered(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        ExecutionOptions options,
        HandleTable? handleTable,
        object? callState,
        long arg4,
        long arg5,
        long arg6,
        long arg7)
    {
        var tierSlot = _tiering!.GetSlot(funcIndex);
        if (tierSlot.DirectPtr != 0)
        {
            long res = InvokeDirectRawGuarded(tierSlot.DirectKind, tierSlot.DirectPtr, arg0, arg1, arg2, arg3);
            if (tierSlot.NeedsTierPoll)
                _tiering.PollAfterNativeCall(funcIndex, tierSlot);
            return res;
        }

        if (!tierSlot.IsInterpreted && tierSlot.StdPtr != 0)
        {
            FunctionCallFlags flags = tierSlot.CallFlags;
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
                ctx.LocalFunctions = _nativeFuncPointers;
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
                var guardSlot = FastExecutionGuard.GetOrCreateThreadSlot();
                long fastResult;
                if (guardSlot.ActiveModule is null)
                {
                    Volatile.Write(ref guardSlot.ActiveModule, this);
                    if (Volatile.Read(ref _state) > 0)
                    {
                        fastResult = suppressGc
                            ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)tierSlot.StdPtr)(&ctx, arg0, arg1, arg2, arg3)
                            : InvokeStandardWithGcTransition(tierSlot.StdPtr, &ctx, arg0, arg1, arg2, arg3);
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        if (Volatile.Read(ref _state) < 0)
                            OnFastReaderExitedDisposed();
                    }
                    else
                    {
                        Volatile.Write(ref guardSlot.ActiveModule, null);
                        OnFastReaderExitedDisposed();
                        ThrowModuleDisposed();
                        return 0;
                    }
                }
                else
                {
                    fastResult = InvokeNativePtrReentrant(tierSlot.StdPtr, &ctx, arg0, arg1, arg2, arg3, suppressGc);
                }

                if (ctx.TrapCode != 0)
                    ThrowTrapCode(ctx.TrapCode);

                if (tierSlot.NeedsTierPoll)
                    _tiering.PollAfterNativeCall(funcIndex, tierSlot);

                return fastResult;
            }
        }

        return ExecuteRawSlowTiered(tierSlot, funcIndex, buffers, bufferCount, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7, options, handleTable, callState);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long ExecuteRawSlowTiered(
        FunctionDispatchSlot tierSlot,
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
        long result;
        TrapKind trap = TrapKind.None;
        Exception? hostException = null;

        using (var lease = EnterExecution())
        {
            bool needsHost = _hasManagedHelpers || tierSlot.IsInterpreted || tierSlot.StdPtr == 0;
            ExecutionHost? host = null;
            bool wasReused = false;
            if (needsHost)
                host = ExecutionHost.Acquire(handleTable, _helpers, _moduleState, callState, out wasReused);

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
                    BuiltInHelpers = BuiltInRuntimeHelpers.NativeTablePtr,
                    LocalFunctions = _nativeFuncPointers,
                    ManagedStateHandle = 0,
                    ExtraArg4 = arg4,
                    ExtraArg5 = arg5,
                    ExtraArg6 = arg6,
                    ExtraArg7 = arg7,
                };

                if (!tierSlot.IsInterpreted && tierSlot.StdPtr != 0)
                {
                    bool suppressGc = ShouldSuppressGcTransition(tierSlot.CallFlags, options.SuppressGcTransition, effectiveFuel, buffers, bufferCount);
                    result = suppressGc
                        ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)tierSlot.StdPtr)(&ctx, arg0, arg1, arg2, arg3)
                        : InvokeStandardWithGcTransition(tierSlot.StdPtr, &ctx, arg0, arg1, arg2, arg3);
                }
                else if (MicroJitFeatureSwitches.IsInterpreterEnabled)
                {
                    result = IrInterpreter.Execute(tierSlot.InterpretedIr ?? ExecIrModule, funcIndex, &ctx, host!, arg0, arg1, arg2, arg3);
                }
                else
                {
                    throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
                }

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
        }

        if (trap != TrapKind.None)
        {
            if (hostException is not null)
                ExceptionDispatchInfo.Capture(hostException).Throw();
            throw new JitTrapException(trap);
        }

        if (tierSlot.IsInterpreted)
            _tiering!.OnInterpretedCallCompleted(funcIndex);
        else if (tierSlot.NeedsTierPoll)
            _tiering!.PollAfterNativeCall(funcIndex, tierSlot);

        return result;
    }
#endif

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
                BuiltInHelpers = (_codeBlock is not null || _isNativeTiered)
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
            if (IsNativeBacked && _nativeFuncPointers is not null && _nativeFuncPointers[funcIndex] != 0)
            {
                nint fnPtr = _nativeFuncPointers[funcIndex];
                bool suppressGc = ShouldSuppressGcTransition(_funcCallFlags[funcIndex], options.SuppressGcTransition, effectiveFuel, buffers, bufferCount);
                result = suppressGc
                    ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(&ctx, arg0, arg1, arg2, arg3)
                    : InvokeStandardWithGcTransition(fnPtr, &ctx, arg0, arg1, arg2, arg3);
            }
            else if (MicroJitFeatureSwitches.IsInterpreterEnabled)
            {
                result = IrInterpreter.Execute(ExecIrModule, funcIndex, &ctx, host!, arg0, arg1, arg2, arg3);
            }
            else
            {
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            }
#else
            result = IrInterpreter.Execute(ExecIrModule, funcIndex, &ctx, host!, arg0, arg1, arg2, arg3);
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

    internal bool HasManagedHelpers => _hasManagedHelpers;

    internal ExecutionSession CreateSessionCore(int funcIndex, ExecutionOptions options, HandleTable? handles, object? callState = null)
    {
        var lease = EnterExecution();
        try
        {
#if NET8_0_OR_GREATER
            TieringController? activeTiering = null;
            FunctionDispatchSlot? initialTierSlot = null;
            nint fnPtr;
            nint directPtr;
            DirectAbiKind directKind;
            FunctionCallFlags callFlags;
            bool isInterpreted = false;

            if (_tiering is not null)
            {
                var slot = _tiering.GetSlot(funcIndex);
                fnPtr = slot.StdPtr;
                directPtr = slot.DirectPtr;
                directKind = slot.DirectKind;
                callFlags = slot.CallFlags;
                isInterpreted = slot.IsInterpreted;
                if (!slot.IsFinalized)
                {
                    activeTiering = _tiering;
                    initialTierSlot = slot;
                }
            }
            else
            {
                fnPtr = (IsNativeBacked && _nativeFuncPointers is not null) ? _nativeFuncPointers[funcIndex] : 0;
                directPtr = _directPointers is not null ? _directPointers[funcIndex] : 0;
                directKind = GetDirectAbiKind(funcIndex);
                callFlags = _funcCallFlags[funcIndex];
            }

            nint batchSimdPtr = GetBatchSimdPointer(funcIndex);
            nint* builtInHelpers = (_codeBlock is not null || _isNativeTiered)
                ? BuiltInRuntimeHelpers.NativeTablePtr
                : (_wasmHandle is not null ? null : BuiltInRuntimeHelpers.ManagedTablePtr);
            nint* localFunctions = _nativeFuncPointers;
#else
            nint fnPtr = 0;
            nint directPtr = 0;
            DirectAbiKind directKind = DirectAbiKind.None;
            nint batchSimdPtr = 0;
            FunctionCallFlags callFlags = FunctionCallFlags.None;
            bool isInterpreted = true;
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
                || isInterpreted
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
                callState
#if NET8_0_OR_GREATER
                , activeTiering,
                initialTierSlot
#endif
                );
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
            TieringController? activeTiering = null;
            nint fnPtr;
            nint directPtr;
            DirectAbiKind directKind;
            FunctionCallFlags callFlags;
            bool isInterpreted = false;

            if (_tiering is not null)
            {
                var slot = _tiering.GetSlot(funcIndex);
                fnPtr = slot.StdPtr;
                directPtr = slot.DirectPtr;
                directKind = slot.DirectKind;
                callFlags = slot.CallFlags;
                isInterpreted = slot.IsInterpreted;
                if (!slot.IsFinalized)
                    activeTiering = _tiering;
            }
            else
            {
                fnPtr = (IsNativeBacked && _nativeFuncPointers is not null) ? _nativeFuncPointers[funcIndex] : 0;
                directPtr = _directPointers is not null ? _directPointers[funcIndex] : 0;
                directKind = GetDirectAbiKind(funcIndex);
                callFlags = _funcCallFlags[funcIndex];
            }

            nint batchSimdPtr = GetBatchSimdPointer(funcIndex);
            nint* builtInHelpers = (_codeBlock is not null || _isNativeTiered)
                ? BuiltInRuntimeHelpers.NativeTablePtr
                : (_wasmHandle is not null ? null : BuiltInRuntimeHelpers.ManagedTablePtr);
            nint* localFunctions = _nativeFuncPointers;
#else
            nint fnPtr = 0;
            nint directPtr = 0;
            DirectAbiKind directKind = DirectAbiKind.None;
            nint batchSimdPtr = 0;
            FunctionCallFlags callFlags = FunctionCallFlags.None;
            bool isInterpreted = true;
            nint* builtInHelpers = null;
            nint* localFunctions = null;
#endif
            bool needsHost = (_hasManagedHelpers && (callFlags & FunctionCallFlags.NoManagedCallbacks) == 0)
                || isInterpreted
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
                callState
#if NET8_0_OR_GREATER
                , activeTiering
#endif
                );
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
public unsafe ref partial struct ExecutionSession
{
    private readonly CompiledModule _module;
    private readonly CompiledModule.ModuleExecutionLease _lease;
    private readonly int _funcIndex;
    private readonly bool _requiresObjectInvocation;
    private nint _fnPtr;
    private nint _directPtr;
    private DirectAbiKind _directKind;
    private nint _batchSimdPtr;
    private FunctionCallFlags _callFlags;
    private bool _needsHost;
    private long _defaultFuel;
    private bool _explicitSuppressGc;
    private bool _alwaysSuppressGc;
    private bool _autoSuppressSmallBuffer;
    private NativeExecContext _ctx;
    private readonly HostHelperRegistry? _helpers;
    private HandleTable? _handles;
    private readonly object? _moduleState;
    private object? _callState;
#if NET8_0_OR_GREATER
    private TieringController? _tiering;
    private FunctionDispatchSlot? _tierSlot;
#endif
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
        object? callState
#if NET8_0_OR_GREATER
        , TieringController? tiering = null,
        FunctionDispatchSlot? tierSlot = null
#endif
        )
    {
        _module = module;
        _lease = lease;
        _funcIndex = funcIndex;
        _requiresObjectInvocation = module.UsesDirectObjectAbi(funcIndex);
        _fnPtr = fnPtr;
        _directPtr = directPtr;
        _directKind = directKind;
        _batchSimdPtr = batchSimdPtr;
        _callFlags = callFlags;
        _needsHost = needsHost;
        _defaultFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
        _explicitSuppressGc = options.SuppressGcTransition;
        CompiledModule.ComputeSuppressFlags(
            callFlags,
            _explicitSuppressGc,
            _defaultFuel,
            out _alwaysSuppressGc,
            out _autoSuppressSmallBuffer);
        _ctx = ctx;
        _helpers = helpers;
        _handles = handles;
        _moduleState = moduleState;
        _callState = callState;
#if NET8_0_OR_GREATER
        _tiering = tiering;
        _tierSlot = tierSlot;
#endif
        _disposed = false;
    }

    /// <summary>
    /// Gets a value indicating whether this session's function currently has a compiled native SIMD vectorized batch kernel
    /// used by <c>InvokeBatch</c>. When <see cref="OptimizationOptions.BatchSimd"/> is <see cref="BatchSimdMode.Lazy"/>,
    /// this becomes <see langword="true"/> on the first <c>InvokeBatch</c> call.
    /// </summary>
    public readonly bool HasSimdBatchKernel => _batchSimdPtr != 0 || _module.HasBatchSimdFastPath(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether this session's function has a compiled native SIMD batch kernel or is eligible
    /// to lazily compile one on the first <c>InvokeBatch</c> call.
    /// </summary>
    public readonly bool CanCompileSimdBatchKernel => _module.CanCompileBatchSimd(_funcIndex);

    /// <summary>
    /// Gets the current <see cref="OptimizationLevel"/> of this session's function.
    /// </summary>
    public readonly OptimizationLevel CurrentOptimizationLevel => _module.GetCurrentOptimizationLevel(_funcIndex);

    /// <summary>
    /// Updates the execution options (fuel budget, recursion depth, and GC transition suppression policy)
    /// used for subsequent invocations on this session.
    /// </summary>
    /// <param name="options">The new <see cref="ExecutionOptions"/>.</param>
    public void SetOptions(ExecutionOptions options)
    {
        if (_disposed) ThrowDisposed();
        _defaultFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
        _explicitSuppressGc = options.SuppressGcTransition;
        _ctx.MaxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256;
        CompiledModule.ComputeSuppressFlags(
            _callFlags,
            _explicitSuppressGc,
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

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RefreshTierSlotIfNeeded()
    {
        var tiering = _tiering;
        if (tiering is null)
            return;
        var latest = tiering.GetSlot(_funcIndex);
        if (!ReferenceEquals(latest, _tierSlot))
            ApplyTierSlot(latest);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ApplyTierSlot(FunctionDispatchSlot slot)
    {
        _tierSlot = slot;
        _fnPtr = slot.StdPtr;
        _directPtr = slot.DirectPtr;
        _directKind = slot.DirectKind;
        _callFlags = slot.CallFlags;
        _batchSimdPtr = _module.GetBatchSimdPointer(_funcIndex);
        _needsHost = (_module.HasManagedHelpers && (_callFlags & FunctionCallFlags.NoManagedCallbacks) == 0)
            || slot.IsInterpreted
            || (_fnPtr == 0 && _directPtr == 0);
        CompiledModule.ComputeSuppressFlags(
            _callFlags,
            _explicitSuppressGc,
            _defaultFuel,
            out _alwaysSuppressGc,
            out _autoSuppressSmallBuffer);

        if (slot.IsFinalized)
        {
            _tiering = null;
            _tierSlot = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PollTierAfterNativeCall()
    {
        var tiering = _tiering;
        var slot = _tierSlot;
        if (tiering is not null && slot is not null && slot.NeedsTierPoll)
            tiering.PollAfterNativeCall(_funcIndex, slot);
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long InvokeCore(NativeBufferDescriptor* buffers, int bufferCount, long arg0, long arg1, long arg2, long arg3)
    {
        if (_disposed) ThrowDisposed();
        if (_requiresObjectInvocation) CompiledModule.ThrowRequiresObjectInvocation();

#if NET8_0_OR_GREATER
        if (_tiering is not null)
            RefreshTierSlotIfNeeded();

        if (_directPtr != 0)
        {
            long directResult = CompiledModule.InvokeDirectAsRaw(_directKind, _directPtr, arg0, arg1, arg2, arg3);
            if (_tiering is not null)
                PollTierAfterNativeCall();
            return directResult;
        }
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

            if (_tiering is not null)
                PollTierAfterNativeCall();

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
#if NET8_0_OR_GREATER
        bool ranInterpreted = false;
#endif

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
                ranInterpreted = true;
                result = IrInterpreter.Execute(_tierSlot?.InterpretedIr ?? _module.ExecIrModule, _funcIndex, pCtx, host, arg0, arg1, arg2, arg3);
            }
            else
            {
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            }
#else
            result = IrInterpreter.Execute(_module.ExecIrModule, _funcIndex, pCtx, host, arg0, arg1, arg2, arg3);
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

#if NET8_0_OR_GREATER
        if (_tiering is not null)
        {
            if (ranInterpreted)
                _tiering.OnInterpretedCallCompleted(_funcIndex);
            else
                PollTierAfterNativeCall();
        }
#endif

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
        {
            if (_tiering is null)
                return (int)((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
            return (int)InvokeDirectScalar64Tiered(arg0, arg1, arg2, arg3);
        }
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
        {
            if (_tiering is null)
                return ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
            return InvokeDirectScalar64Tiered(arg0, arg1, arg2, arg3);
        }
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
        {
            if (_tiering is null)
                return ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)_directPtr)(arg0, arg1, arg2, arg3);
            return InvokeDirectF32Tiered(arg0, arg1, arg2, arg3);
        }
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
        {
            if (_tiering is null)
                return ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)_directPtr)(arg0, arg1, arg2, arg3);
            return InvokeDirectF64Tiered(arg0, arg1, arg2, arg3);
        }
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
        {
            if (_tiering is null)
                return ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)_directPtr)(arg0, arg1, arg2, arg3);
            return InvokeDirectF64PredicateTiered(arg0, arg1, arg2, arg3);
        }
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
        {
            if (_tiering is null)
                return ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
            return InvokeDirectScalar64Tiered(arg0, arg1, arg2, arg3);
        }
#endif
        return InvokeCore(null, 0, arg0, arg1, arg2, arg3);
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeDirectScalar64Tiered(long arg0, long arg1, long arg2, long arg3)
    {
        if (_disposed) ThrowDisposed();
        RefreshTierSlotIfNeeded();
        if (_directKind != DirectAbiKind.Scalar64)
            return InvokeCore(null, 0, arg0, arg1, arg2, arg3);
        long res = ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
        PollTierAfterNativeCall();
        return res;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeDirectF64Tiered(double arg0, double arg1, double arg2, double arg3)
    {
        if (_disposed) ThrowDisposed();
        RefreshTierSlotIfNeeded();
        if (_directKind != DirectAbiKind.F64)
            return InvokeF64Fallback(arg0, arg1, arg2, arg3);
        double res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)_directPtr)(arg0, arg1, arg2, arg3);
        PollTierAfterNativeCall();
        return res;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int InvokeDirectF64PredicateTiered(double arg0, double arg1, double arg2, double arg3)
    {
        if (_disposed) ThrowDisposed();
        RefreshTierSlotIfNeeded();
        if (_directKind != DirectAbiKind.F64Predicate)
        {
            return (int)InvokeCore(
                null, 0,
                BitConverter.DoubleToInt64Bits(arg0),
                BitConverter.DoubleToInt64Bits(arg1),
                BitConverter.DoubleToInt64Bits(arg2),
                BitConverter.DoubleToInt64Bits(arg3));
        }
        int res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)_directPtr)(arg0, arg1, arg2, arg3);
        PollTierAfterNativeCall();
        return res;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float InvokeDirectF32Tiered(float arg0, float arg1, float arg2, float arg3)
    {
        if (_disposed) ThrowDisposed();
        RefreshTierSlotIfNeeded();
        if (_directKind != DirectAbiKind.F32)
            return InvokeF32Fallback(arg0, arg1, arg2, arg3);
        float res = ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)_directPtr)(arg0, arg1, arg2, arg3);
        PollTierAfterNativeCall();
        return res;
    }
#endif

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

    /// <summary>
    /// Invokes the bound function with a read-only unmanaged struct span bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged element type.</typeparam>
    /// <param name="buf0">Read-only element span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlySpan<T>(scoped ReadOnlySpan<T> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(buf0);
        fixed (byte* p0 = bytes)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = bytes.Length;
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes the bound function with a readable and writable unmanaged struct span bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged element type.</typeparam>
    /// <param name="buf0">Readable/writable element span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithSpan<T>(scoped Span<T> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(buf0);
        fixed (byte* p0 = bytes)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = bytes.Length;
            desc.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes the bound function with a single read-only unmanaged struct pinned to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged struct type.</typeparam>
    /// <param name="value">Read-only struct reference exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlyStruct<T>(scoped in T value, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
    {
        fixed (T* p0 = &value)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = sizeof(T);
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes the bound function with a single readable and writable unmanaged struct pinned to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged struct type.</typeparam>
    /// <param name="value">Mutable struct reference exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithStruct<T>(scoped ref T value, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
    {
        fixed (T* p0 = &value)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = sizeof(T);
            desc.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes a function returning <see cref="IrType.F64"/> with a read-only unmanaged struct span bound to <c>BufferId(0)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithReadOnlySpan<T>(scoped ReadOnlySpan<T> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
        => BitConverter.Int64BitsToDouble(InvokeWithReadOnlySpan(buf0, arg0, arg1, arg2, arg3));

    /// <summary>
    /// Invokes a function returning <see cref="IrType.F64"/> with a single read-only unmanaged struct pinned to <c>BufferId(0)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithReadOnlyStruct<T>(scoped in T value, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
        => BitConverter.Int64BitsToDouble(InvokeWithReadOnlyStruct(in value, arg0, arg1, arg2, arg3));

    /// <summary>
    /// Invokes the bound function with a read-only unmanaged input span (<c>BufferId(0)</c>) and a writable unmanaged output span (<c>BufferId(1)</c>).
    /// </summary>
    /// <typeparam name="TRead">The unmanaged input element type.</typeparam>
    /// <typeparam name="TWrite">The unmanaged output element type.</typeparam>
    /// <param name="readBuf0">Read-only input span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="writeBuf1">Readable/writable output span exposed as <c>BufferId(1)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadAndWriteSpans<TRead, TWrite>(scoped ReadOnlySpan<TRead> readBuf0, scoped Span<TWrite> writeBuf1, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where TRead : unmanaged
        where TWrite : unmanaged
    {
        var readBytes = MemoryMarshal.AsBytes(readBuf0);
        var writeBytes = MemoryMarshal.AsBytes(writeBuf1);
        fixed (byte* p0 = readBytes)
        fixed (byte* p1 = writeBytes)
        {
            NativeBufferDescriptorPair descs;
            descs.First.Ptr = p0;
            descs.First.ByteLength = readBytes.Length;
            descs.First.Flags = (uint)BufferFlags.Readable;
            descs.Second.Ptr = p1;
            descs.Second.ByteLength = writeBytes.Length;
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

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private nint ResolveBatchSimdPointer(int count)
    {
        if (_tiering is not null)
        {
            _tiering.RecordBatchWork(_funcIndex, count);
            RefreshTierSlotIfNeeded();
        }
        nint ptr = _batchSimdPtr;
        if (ptr != 0)
            return ptr;
        if (_module.TryEnsureLazyBatchSimd(_funcIndex, out ptr))
            _batchSimdPtr = ptr;
        return ptr;
    }
#endif

    /// <summary>
    /// Evaluates a unary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* p1 = col1)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* p1 = col1)
            fixed (double* p2 = col2)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (double* p0 = col0)
            fixed (double* p1 = col1)
            fixed (double* p2 = col2)
            fixed (double* p3 = col3)
            fixed (double* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* p1 = col1)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* p1 = col1)
            fixed (float* p2 = col2)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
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
        nint batchPtr = ResolveBatchSimdPointer(count);
        if (batchPtr != 0)
        {
            fixed (float* p0 = col0)
            fixed (float* p1 = col1)
            fixed (float* p2 = col2)
            fixed (float* p3 = col3)
            fixed (float* pDst = destination)
            {
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, byte*, byte*, int, void>)batchPtr)(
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
#if NET8_0_OR_GREATER
        _tiering = null;
        _tierSlot = null;
#endif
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
public readonly partial struct CompiledFunction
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
    /// Gets a value indicating whether this function accepts or returns direct cooperative-GC managed object pointers
    /// (<see cref="IrType.ObjPtr"/>) and must be invoked through an object-aware <c>Invoke*WithObject</c> overload.
    /// </summary>
    public bool UsesDirectObjectAbi => _module.UsesDirectObjectAbi(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether this function was compiled with any of MicroJit's trap-free, zero-context
    /// direct register ABIs (<c>F64</c>, <c>F64Predicate</c>, <c>F32</c>, or <c>Scalar64</c>).
    /// </summary>
    public bool UsesDirectAbi => _module.HasDirectAbiFastPath(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether this function currently has a compiled native SIMD vectorized batch kernel
    /// used by <c>InvokeBatch</c>. When <see cref="OptimizationOptions.BatchSimd"/> is <see cref="BatchSimdMode.Lazy"/>,
    /// this becomes <see langword="true"/> on the first <c>InvokeBatch</c> call.
    /// </summary>
    public bool HasSimdBatchKernel => _module.HasBatchSimdFastPath(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether this function has a compiled native SIMD batch kernel or is eligible
    /// to lazily compile one on the first <c>InvokeBatch</c> call.
    /// </summary>
    public bool CanCompileSimdBatchKernel => _module.CanCompileBatchSimd(_funcIndex);

    /// <summary>
    /// Gets the current <see cref="OptimizationLevel"/> of this function.
    /// </summary>
    public OptimizationLevel CurrentOptimizationLevel => _module.GetCurrentOptimizationLevel(_funcIndex);

    /// <summary>
    /// Gets the number of inline-cache miss-triggered deoptimization re-specializations performed on this function.
    /// </summary>
    public int DeoptCount => _module.GetDeoptCount(_funcIndex);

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

    /// <summary>
    /// Invokes this function with a read-only unmanaged struct span bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged element type.</typeparam>
    /// <param name="buf0">Read-only element span exposed as <c>BufferId(0)</c>.</param>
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
    public unsafe long InvokeWithReadOnlySpan<T>(
        ReadOnlySpan<T> buf0,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(buf0);
        fixed (byte* p0 = bytes)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = bytes.Length;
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
    /// Invokes this function with a readable and writable unmanaged struct span bound to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged element type.</typeparam>
    /// <param name="buf0">Readable/writable element span exposed as <c>BufferId(0)</c>.</param>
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
    public unsafe long InvokeWithSpan<T>(
        Span<T> buf0,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(buf0);
        fixed (byte* p0 = bytes)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = bytes.Length;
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
    /// Invokes this function with a single read-only unmanaged struct pinned to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged struct type.</typeparam>
    /// <param name="value">Read-only struct reference exposed as <c>BufferId(0)</c>.</param>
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
    public unsafe long InvokeWithReadOnlyStruct<T>(
        in T value,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        where T : unmanaged
    {
        fixed (T* p0 = &value)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = sizeof(T);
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
    /// Invokes this function with a single readable and writable unmanaged struct pinned to <c>BufferId(0)</c> for the duration of the call.
    /// </summary>
    /// <typeparam name="T">The unmanaged struct type.</typeparam>
    /// <param name="value">Mutable struct reference exposed as <c>BufferId(0)</c>.</param>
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
    public unsafe long InvokeWithStruct<T>(
        ref T value,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        where T : unmanaged
    {
        fixed (T* p0 = &value)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = sizeof(T);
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
    /// Invokes a function returning <see cref="IrType.F64"/> with a read-only unmanaged struct span bound to <c>BufferId(0)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithReadOnlySpan<T>(
        ReadOnlySpan<T> buf0,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        where T : unmanaged
        => BitConverter.Int64BitsToDouble(InvokeWithReadOnlySpan(buf0, arg0, arg1, arg2, arg3, options, handles, callState));

    /// <summary>
    /// Invokes a function returning <see cref="IrType.F64"/> with a single read-only unmanaged struct pinned to <c>BufferId(0)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithReadOnlyStruct<T>(
        in T value,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        where T : unmanaged
        => BitConverter.Int64BitsToDouble(InvokeWithReadOnlyStruct(in value, arg0, arg1, arg2, arg3, options, handles, callState));

    /// <summary>
    /// Invokes this function with a read-only unmanaged input span (<c>BufferId(0)</c>) and a writable unmanaged output span (<c>BufferId(1)</c>).
    /// </summary>
    /// <typeparam name="TRead">The unmanaged input element type.</typeparam>
    /// <typeparam name="TWrite">The unmanaged output element type.</typeparam>
    /// <param name="readBuf0">Read-only input span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="writeBuf1">Readable/writable output span exposed as <c>BufferId(1)</c>.</param>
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
    public unsafe long InvokeWithReadAndWriteSpans<TRead, TWrite>(
        ReadOnlySpan<TRead> readBuf0,
        Span<TWrite> writeBuf1,
        long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0,
        ExecutionOptions? options = null, HandleTable? handles = null, object? callState = null)
        where TRead : unmanaged
        where TWrite : unmanaged
    {
        var readBytes = MemoryMarshal.AsBytes(readBuf0);
        var writeBytes = MemoryMarshal.AsBytes(writeBuf1);
        fixed (byte* p0 = readBytes)
        fixed (byte* p1 = writeBytes)
        {
            NativeBufferDescriptorPair descs;
            descs.First.Ptr = p0;
            descs.First.ByteLength = readBytes.Length;
            descs.First.Flags = (uint)BufferFlags.Readable;
            descs.Second.Ptr = p1;
            descs.Second.ByteLength = writeBytes.Length;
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
