using BenchmarkDotNet.Attributes;
using MicroJit.Runtime;

namespace MicroJit.Benchmarks;

/// <summary>
/// Measures end-to-end native compilation latency, managed allocations, and emitted code size
/// across MicroJit optimization presets (O0..Oz).
/// </summary>
[BenchmarkCategory("compile", "native")]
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
    [BenchmarkCategory("pr")]
    public int Compile_PricingExpr()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public int Compile_CountedLoop()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.CountedLoop, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public int Compile_CallGraph()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, _options);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public int Compile_RegexIsoDate()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.RegexIsoDate, _options);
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
/// Measures WebAssembly 2.0 binary emission (<see cref="JitCompiler.EmitWasmModule"/>) and
/// standalone target-independent IR optimization.
/// </summary>
[BenchmarkCategory("compile", "wasm", "ir")]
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
    [BenchmarkCategory("pr")]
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

#if !MICROJIT_LEGACY_BASE
    [Benchmark]
    public int OptimizeIr_CallGraph()
    {
        var optIr = JitCompiler.OptimizeIr(BenchmarkWorkloads.CallGraph, _opt);
        return optIr.Functions[^1].Instructions.Length;
    }
#endif
}
