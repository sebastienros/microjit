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
        _options = new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Optimization = OptimizationOptions.FromLevel(Level),
        };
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
/// standalone target-independent IR optimization (<see cref="JitCompiler.OptimizeIr"/>).
/// </summary>
[BenchmarkCategory("compile", "wasm", "ir")]
public class CompileWasmAndIrBenchmarks
{
    private OptimizationOptions _opt;

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.WasmLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _opt = OptimizationOptions.FromLevel(Level);
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public int EmitWasm_CallGraph()
    {
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CallGraph, _opt);
        return wasm.Length;
    }

    [Benchmark]
    public int EmitWasm_CountedLoop()
    {
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.CountedLoop, _opt);
        return wasm.Length;
    }

    [Benchmark]
    public int EmitWasm_RegexIsoDate()
    {
        byte[] wasm = JitCompiler.EmitWasmModule(BenchmarkWorkloads.RegexIsoDate, _opt);
        return wasm.Length;
    }

    [Benchmark]
    public int OptimizeIr_CallGraph()
    {
        var optIr = JitCompiler.OptimizeIr(BenchmarkWorkloads.CallGraph, _opt);
        return optIr.Functions[^1].Instructions.Length;
    }
}
