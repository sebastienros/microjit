using BenchmarkDotNet.Attributes;
using MicroJit.Expressions;
using MicroJit.Runtime;

namespace MicroJit.Benchmarks;

/// <summary>
/// Measures end-to-end native compilation latency (<see cref="JitCompiler.Compile"/> including
/// IR verification, optimization, native emission, and <see cref="CodeArena"/> mapping/disposal),
/// managed allocations, and emitted code size across MicroJit optimization presets (O0..Oz).
/// </summary>
[BenchmarkCategory("compile", "codegen", "native")]
public class CompileNativeBenchmarks
{
    private CompilationOptions _options;

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.SpeedLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _options = BenchmarkCompat.CreateOptions(JitBackendKind.NativeJit, Level);
        BenchmarkPresets.WarmupTier1(() =>
        {
            using var mod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, _options);
        });
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int Compile_PricingExpr()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    public int Compile_CountedLoop()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.CountedLoop, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int Compile_CallGraph()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    public int Compile_RegexIsoDate()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.RegexIsoDate, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    public int Compile_LargeCfg()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.LargeCfg, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    public int Compile_TwentyFunctions()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.TwentyFunctions, _options);
        return mod.MachineCodeBytes;
    }
}

/// <summary>
/// Measures pure, syscall-free x86-64 code generation (<see cref="JitCompiler.EmitX64MachineCode"/>)
/// without OS executable-memory mapping (<c>mmap</c>/<c>munmap</c>) jitter, across code archetypes
/// and optimization tiers (O0..O3 in PR mode; O0..Oz in full mode).
/// </summary>
[BenchmarkCategory("compile", "codegen", "pure-codegen", "x64")]
public class CodegenX64Benchmarks
{
#if !MICROJIT_LEGACY_BASE
    private OptimizationOptions _opt;
#endif

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.SpeedLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
#if !MICROJIT_LEGACY_BASE
        _opt = OptimizationOptions.FromLevel(Level);
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_PricingExpr()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.PricingExpr, windowsAbi: false).Length;
#else
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.PricingExpr, windowsAbi: false, _opt).Length;
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_CountedLoop()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.CountedLoop, windowsAbi: false).Length;
#else
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.CountedLoop, windowsAbi: false, _opt).Length;
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_CallGraph()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.CallGraph, windowsAbi: false).Length;
#else
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.CallGraph, windowsAbi: false, _opt).Length;
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_RegexIsoDate()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.RegexIsoDate, windowsAbi: false).Length;
#else
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.RegexIsoDate, windowsAbi: false, _opt).Length;
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_LargeCfg()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.LargeCfg, windowsAbi: false).Length;
#else
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.LargeCfg, windowsAbi: false, _opt).Length;
#endif
    }

    [Benchmark]
    public int EmitX64_TwentyFunctions()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.TwentyFunctions, windowsAbi: false).Length;
#else
        return JitCompiler.EmitX64MachineCode(BenchmarkWorkloads.TwentyFunctions, windowsAbi: false, _opt).Length;
#endif
    }
}

/// <summary>
/// Measures pure, syscall-free ARM64 code generation (<see cref="JitCompiler.EmitArm64MachineCode"/>),
/// executable cross-architecture on x64 PR runners to guard ARM64 emitter latency and scaling.
/// </summary>
[BenchmarkCategory("compile", "codegen", "pure-codegen", "arm64")]
public class CodegenArm64Benchmarks
{
#if !MICROJIT_LEGACY_BASE
    private OptimizationOptions _opt;
#endif

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.Arm64CodegenLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
#if !MICROJIT_LEGACY_BASE
        _opt = OptimizationOptions.FromLevel(Level);
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitArm64_CallGraph()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.CallGraph).Length;
#else
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.CallGraph, _opt).Length;
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitArm64_LargeCfg()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.LargeCfg).Length;
#else
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.LargeCfg, _opt).Length;
#endif
    }

    [Benchmark]
    public int EmitArm64_RegexIsoDate()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.RegexIsoDate).Length;
#else
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.RegexIsoDate, _opt).Length;
#endif
    }

    [Benchmark]
    public int EmitArm64_PricingExpr()
    {
#if MICROJIT_LEGACY_BASE
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.PricingExpr).Length;
#else
        return JitCompiler.EmitArm64MachineCode(BenchmarkWorkloads.PricingExpr, _opt).Length;
#endif
    }
}

#if !MICROJIT_LEGACY_BASE
/// <summary>
/// Measures standalone target-independent IR optimization (<see cref="JitCompiler.OptimizeIr"/>)
/// across optimizing tiers (O2, O3, Oz in PR mode; O2, O3, Os, Oz in full mode), isolating
/// IR pass latency and superlinear scaling from backend code emitters.
/// </summary>
[BenchmarkCategory("compile", "codegen", "pure-codegen", "ir")]
public class CodegenIrBenchmarks
{
    private OptimizationOptions _opt;

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.IrOptLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _opt = OptimizationOptions.FromLevel(Level);
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int OptimizeIr_CallGraph()
    {
        var optIr = JitCompiler.OptimizeIr(BenchmarkWorkloads.CallGraph, _opt);
        return optIr.Functions[^1].Instructions.Length;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int OptimizeIr_LargeCfg()
    {
        var optIr = JitCompiler.OptimizeIr(BenchmarkWorkloads.LargeCfg, _opt);
        return optIr.Functions[^1].Instructions.Length;
    }
}
#endif

/// <summary>
/// Targeted, syscall-free codegen benchmarks covering expression-tree lowering (<c>ToIrModule</c>),
/// Tier-0/Tier-1 CLR interop &amp; GDV emission, <c>-Oz</c> shared trap-stub codegen, and large-CFG Wasm emission
/// without full Cartesian parameter multiplication.
/// </summary>
[BenchmarkCategory("compile", "codegen", "pure-codegen")]
public class CodegenFrontendAndSizeBenchmarks
{
    private JitLambdaExpression _structScanLambda = null!;
    private JitLambdaExpression _polyScanLambda = null!;

    [GlobalSetup]
    public void Setup()
    {
        _structScanLambda = DotNetInteropBenchmarks.BuildStructOrderScanLambda();
        _polyScanLambda = DotNetInteropBenchmarks.BuildPolymorphicOrderScanLambda();
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int LowerExpr_StructOrderScan()
        => _structScanLambda.ToIrModule().Functions[0].Instructions.Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int LowerExpr_PolymorphicOrderScan()
        => _polyScanLambda.ToIrModule().Functions[0].Instructions.Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_StructOrderScan_O0()
        => BenchmarkCompat.EmitX64(BenchmarkWorkloads.StructOrderScan, OptimizationLevel.O0).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_StructOrderScan_O2()
        => BenchmarkCompat.EmitX64(BenchmarkWorkloads.StructOrderScan, OptimizationLevel.O2).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_PolymorphicOrderScan_O0()
        => BenchmarkCompat.EmitX64(BenchmarkWorkloads.PolymorphicOrderScan, OptimizationLevel.O0).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_PolymorphicOrderScan_O2()
        => BenchmarkCompat.EmitX64(BenchmarkWorkloads.PolymorphicOrderScan, OptimizationLevel.O2).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitX64_CallGraph_Oz()
        => BenchmarkCompat.EmitX64(BenchmarkWorkloads.CallGraph, OptimizationLevel.Oz).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitArm64_CallGraph_Oz()
        => BenchmarkCompat.EmitArm64(BenchmarkWorkloads.CallGraph, OptimizationLevel.Oz).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitArm64_RegexIsoDate_O2()
        => BenchmarkCompat.EmitArm64(BenchmarkWorkloads.RegexIsoDate, OptimizationLevel.O2).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitArm64_PolymorphicOrderScan_O2()
        => BenchmarkCompat.EmitArm64(BenchmarkWorkloads.PolymorphicOrderScan, OptimizationLevel.O2).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitWasm_LargeCfg_O2()
        => BenchmarkCompat.EmitWasm(BenchmarkWorkloads.LargeCfg, OptimizationLevel.O2).Length;

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitWasm_LargeCfg_Oz()
        => BenchmarkCompat.EmitWasm(BenchmarkWorkloads.LargeCfg, OptimizationLevel.Oz).Length;
}

/// <summary>
/// Measures WebAssembly 2.0 binary emission (<see cref="JitCompiler.EmitWasmModule"/>)
/// across optimization levels (O0, O1, O2, Oz in PR mode; O0..Oz in full mode).
/// </summary>
[BenchmarkCategory("compile", "codegen", "pure-codegen", "wasm")]
public class CompileWasmAndIrBenchmarks
{
#if !MICROJIT_LEGACY_BASE
    private OptimizationOptions _opt;
#endif

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.WasmLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
#if !MICROJIT_LEGACY_BASE
        _opt = OptimizationOptions.FromLevel(Level);
        BenchmarkPresets.WarmupTier1(() => _ = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CallGraph, _opt));
#else
        BenchmarkPresets.WarmupTier1(() => _ = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CallGraph));
#endif
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int EmitWasm_CallGraph()
    {
#if MICROJIT_LEGACY_BASE
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CallGraph);
#else
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CallGraph, _opt);
#endif
        return wasm.Length;
    }

    [Benchmark]
    public int EmitWasm_CountedLoop()
    {
#if MICROJIT_LEGACY_BASE
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CountedLoop);
#else
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CountedLoop, _opt);
#endif
        return wasm.Length;
    }

    [Benchmark]
    public int EmitWasm_RegexIsoDate()
    {
#if MICROJIT_LEGACY_BASE
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.RegexIsoDate);
#else
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.RegexIsoDate, _opt);
#endif
        return wasm.Length;
    }

    [Benchmark]
    public int EmitWasm_LargeCfg()
    {
#if MICROJIT_LEGACY_BASE
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.LargeCfg);
#else
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.LargeCfg, _opt);
#endif
        return wasm.Length;
    }
}
