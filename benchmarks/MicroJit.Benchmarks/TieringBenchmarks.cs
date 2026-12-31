using BenchmarkDotNet.Attributes;
using MicroJit.Runtime;

namespace MicroJit.Benchmarks;

/// <summary>
/// Measures cold startup latency of static presets vs. RyuJIT-style and interpreter-start tiered compilation,
/// lazy vs. eager first-batch SIMD latency, and end-to-end tier-up lifecycles.
/// </summary>
[BenchmarkCategory("tiering", "compile", "codegen")]
public class TieringAndStartupBenchmarks
{
    private CompilationOptions _o1Opts;
#if !MICROJIT_LEGACY_BASE
    private CompilationOptions _o0Opts;
    private CompilationOptions _o2Opts;
    private CompilationOptions _o3Opts;
    private CompilationOptions _tieredDefaultOpts;
    private CompilationOptions _tieredInterpOpts;
    private CompilationOptions _tieredSyncPromoOpts;
    private CompilationOptions _tieredPolyIcOpts;

    private double[] _batchX = null!;
    private double[] _batchY = null!;
    private double[] _batchZ = null!;
    private double[] _batchOut = null!;
    private DotNetInteropBenchmarks.IPricedLine[] _polyMonoSample = null!;
#endif

    [GlobalSetup]
    public void Setup()
    {
        _o1Opts = BenchmarkCompat.CreateOptions(JitBackendKind.NativeJit, OptimizationLevel.O1);
#if !MICROJIT_LEGACY_BASE
        _o0Opts = new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationOptions.O0 };
        _o2Opts = new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationOptions.O2 };
        _o3Opts = new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationOptions.O3 };

        _tieredDefaultOpts = new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with { HotThreshold = 64, BackgroundCompilation = false },
        };

        _tieredInterpOpts = new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.Interpreter,
                LoopInitialTier = ExecutionTier.Interpreter,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 16,
                BackgroundCompilation = false,
            },
        };

        _tieredSyncPromoOpts = new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with { HotThreshold = 16, BackgroundCompilation = false },
        };

        _tieredPolyIcOpts = new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.O0,
                LoopInitialTier = ExecutionTier.O0,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 4,
                BackgroundCompilation = false,
            },
        };

        (_batchX, _batchY, _batchZ) = BenchmarkWorkloads.BatchInputs4096;
        _batchOut = new double[_batchX.Length];
        _polyMonoSample = new DotNetInteropBenchmarks.IPricedLine[16];
        for (int i = 0; i < _polyMonoSample.Length; i++)
        {
            _polyMonoSample[i] = new DotNetInteropBenchmarks.VipLine
            {
                VipLevel = 1 + (i % 3),
                LoyaltyBonus = 2.5,
                Discount = 0.08f,
                Quantity = 1 + (i % 5),
                UnitPrice = 15.0 + i * 1.5,
            };
        }

        BenchmarkPresets.WarmupTier1(() =>
        {
            using var mod = JitCompiler.Compile(BenchmarkWorkloads.TwentyFunctions, _o2Opts);
        }, callsPerWave: 35, waves: 3);
#endif
    }

#if !MICROJIT_LEGACY_BASE
    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int Startup_TwentyFuncs_O0()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.TwentyFunctions, _o0Opts);
        return mod.MachineCodeBytes;
    }
#endif

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int Startup_TwentyFuncs_O1()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.TwentyFunctions, _o1Opts);
        return mod.MachineCodeBytes;
    }

#if !MICROJIT_LEGACY_BASE
    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int Startup_TwentyFuncs_O2()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.TwentyFunctions, _o2Opts);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int Startup_TwentyFuncs_TieredDefault()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.TwentyFunctions, _tieredDefaultOpts);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public int Startup_TwentyFuncs_TieredInterpreter()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.TwentyFunctions, _tieredInterpOpts);
        return mod.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public double FirstBatch_PricingExpr_O2_Lazy()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, _o2Opts);
        mod.GetFunction("price").InvokeBatch(_batchX, _batchY, _batchZ, _batchOut);
        return _batchOut[^1];
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public double FirstBatch_PricingExpr_O3_Eager()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, _o3Opts);
        mod.GetFunction("price").InvokeBatch(_batchX, _batchY, _batchZ, _batchOut);
        return _batchOut[^1];
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public long TierUp_CallGraph_ColdToHot_Sync()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, _tieredSyncPromoOpts);
        using var sess = mod.CreateSession("pipeline");
        long acc = 0;
        for (int i = 0; i < 64; i++)
            acc ^= sess.InvokeI64(200, 13, 7);
        return acc;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen")]
    public double TierUp_PolymorphicScan_MonoIc_Sync()
    {
        using var mod = JitCompiler.Compile(BenchmarkWorkloads.PolymorphicOrderScan, _tieredPolyIcOpts);
        using var handle = mod.GetFunction("polymorphic_order_scan").CreateHandle();
        long taxBits = BitConverter.DoubleToInt64Bits(0.0825);
        double acc = 0.0;
        for (int i = 0; i < 8; i++)
            acc += handle.InvokeF64WithObject(_polyMonoSample, taxBits);
        return acc;
    }
#endif
}
