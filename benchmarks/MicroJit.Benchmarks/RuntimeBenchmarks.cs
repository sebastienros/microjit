using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using MicroJit.Runtime;

namespace MicroJit.Benchmarks;

/// <summary>
/// Measures steady-state native execution performance across scalar expressions, direct libm calls,
/// counted numeric loops, multi-function call graphs, Mandelbrot escape-time loops, and tail recursion.
/// Every workload verifies exact result parity against the unoptimized IR interpreter in <see cref="Setup"/>.
/// </summary>
[BenchmarkCategory("runtime", "native")]
public class RuntimeScalarAndLoopBenchmarks
{
    private const int LeafBatchOps = 1024;
    private const int TranscendentalOps = 256;

    private CompiledModule _pricingMod = null!;
    private CompiledModule _transcendentalMod = null!;
    private CompiledModule _loopMod = null!;
    private CompiledModule _callGraphMod = null!;
    private CompiledModule _mandelbrotMod = null!;
    private CompiledModule _tailMod = null!;

    private ExecutionHandle _loopHandle = null!;
    private ExecutionHandle _callGraphHandle = null!;
    private ExecutionHandle _mandelbrotHandle = null!;
    private ExecutionHandle _tailHandle = null!;

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.SpeedLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var opts = new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Optimization = OptimizationOptions.FromLevel(Level),
        };
        var interpOpts = new CompilationOptions
        {
            Backend = JitBackendKind.Interpreter,
            Optimization = OptimizationOptions.O0,
        };

        _pricingMod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, opts);
        _transcendentalMod = JitCompiler.Compile(BenchmarkWorkloads.TranscendentalExpr, opts);
        _loopMod = JitCompiler.Compile(BenchmarkWorkloads.CountedLoop, opts);
        _callGraphMod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, opts);
        _mandelbrotMod = JitCompiler.Compile(BenchmarkWorkloads.Mandelbrot, opts);
        _tailMod = JitCompiler.Compile(BenchmarkWorkloads.TailRecursion, opts);

        _loopHandle = _loopMod.CreateHandle("loop_accum");
        _callGraphHandle = _callGraphMod.CreateHandle("pipeline");
        _mandelbrotHandle = _mandelbrotMod.CreateHandle("mandelbrot_grid");
        _tailHandle = _tailMod.CreateHandle("sum_tail");

        // Verify exact parity against unoptimized IR interpreter before timing
        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, interpOpts))
            BenchmarkWorkloads.VerifyParityF64("PricingExpr", _pricingMod.GetFunction("price").InvokeF64(42.5, 3.25, 1.5), refMod.GetFunction("price").InvokeF64(42.5, 3.25, 1.5));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.TranscendentalExpr, interpOpts))
            BenchmarkWorkloads.VerifyParityF64Close("TranscendentalExpr", _transcendentalMod.GetFunction("transcendental").InvokeF64(1.25, 0.75, -16.0), refMod.GetFunction("transcendental").InvokeF64(1.25, 0.75, -16.0));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.CountedLoop, interpOpts))
            BenchmarkWorkloads.VerifyParityI64("CountedLoop", _loopHandle.InvokeI64(2000, 17, 29), refMod.GetFunction("loop_accum").InvokeI64(2000, 17, 29));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, interpOpts))
            BenchmarkWorkloads.VerifyParityI64("CallGraph", _callGraphHandle.InvokeI64(1000, 13, 7), refMod.GetFunction("pipeline").InvokeI64(1000, 13, 7));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.Mandelbrot, interpOpts))
            BenchmarkWorkloads.VerifyParityI64("Mandelbrot", _mandelbrotHandle.InvokeI32(32, 64), refMod.GetFunction("mandelbrot_grid").InvokeI32(32, 64));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.TailRecursion, interpOpts))
            BenchmarkWorkloads.VerifyParityI64("TailRecursion", _tailHandle.InvokeI64(10_000, 0), refMod.GetFunction("sum_tail").InvokeI64(10_000, 0));
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _loopHandle.Dispose();
        _callGraphHandle.Dispose();
        _mandelbrotHandle.Dispose();
        _tailHandle.Dispose();
        _pricingMod.Dispose();
        _transcendentalMod.Dispose();
        _loopMod.Dispose();
        _callGraphMod.Dispose();
        _mandelbrotMod.Dispose();
        _tailMod.Dispose();
    }

    [Benchmark(OperationsPerInvoke = LeafBatchOps)]
    [BenchmarkCategory("pr")]
    public double Run_PricingExpr_DirectF64()
    {
        using var session = _pricingMod.CreateSession("price");
        double acc = 0.0;
        for (int i = 0; i < LeafBatchOps; i++)
            acc += session.InvokeF64(42.5 + (i & 15), 3.25, 1.5);
        return acc;
    }

    [Benchmark(OperationsPerInvoke = TranscendentalOps)]
    public double Run_Transcendental_DirectLibm()
    {
        using var session = _transcendentalMod.CreateSession("transcendental");
        double acc = 0.0;
        for (int i = 0; i < TranscendentalOps; i++)
            acc += session.InvokeF64(1.25 + (i & 7) * 0.1, 0.75, -16.0);
        return acc;
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public long Run_CountedLoop_N2000()
        => _loopHandle.InvokeI64(2000, 17, 29);

    [Benchmark]
    [BenchmarkCategory("pr")]
    public long Run_CallGraph_N1000()
        => _callGraphHandle.InvokeI64(1000, 13, 7);

    [Benchmark]
    [BenchmarkCategory("pr")]
    public int Run_Mandelbrot_Grid32()
        => _mandelbrotHandle.InvokeI32(32, 64);

    [Benchmark]
    public long Run_TailRecursion_10000()
        => _tailHandle.InvokeI64(10_000, 0);
}

/// <summary>
/// Measures buffer bounds-check elimination, hoisted <c>BufWindow</c> regex scanning,
/// AVX2 <c>VPSHUFB</c> bitmap scanning, zero-allocation template rendering into <see cref="Span{T}"/>,
/// and columnar AVX2/SSE2/NEON <c>InvokeBatch</c> throughput.
/// </summary>
[BenchmarkCategory("runtime", "simd", "buffer")]
public class RuntimeBufferAndSimdBenchmarks
{
    private CompiledModule _checksumMod = null!;
    private CompiledModule _regexMod = null!;
    private CompiledModule _wordMod = null!;
    private CompiledModule _templateMod = null!;
    private CompiledModule _batchMod = null!;

    private ExecutionHandle _checksumHandle = null!;
    private ExecutionHandle _regexHandle = null!;
    private ExecutionHandle _wordHandle = null!;
    private ExecutionHandle _templateHandle = null!;
    private ExecutionHandle _batchHandle = null!;

    private byte[] _checksumBuf = null!;
    private char[] _logCorpus = null!;
    private char[] _templateOutChars = null!;
    private double[] _batchX = null!;
    private double[] _batchY = null!;
    private double[] _batchZ = null!;
    private double[] _batchOut = null!;

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.SpeedLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var opts = new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Optimization = OptimizationOptions.FromLevel(Level),
        };
        var interpOpts = new CompilationOptions
        {
            Backend = JitBackendKind.Interpreter,
            Optimization = OptimizationOptions.O0,
        };

        _checksumBuf = BenchmarkWorkloads.ChecksumBuffer4KB;
        _logCorpus = BenchmarkWorkloads.LogCorpus50KB;
        _templateOutChars = new char[8192];
        (_batchX, _batchY, _batchZ) = BenchmarkWorkloads.BatchInputs4096;
        _batchOut = new double[_batchX.Length];

        _checksumMod = JitCompiler.Compile(BenchmarkWorkloads.BufferChecksum, opts);
        _regexMod = JitCompiler.Compile(BenchmarkWorkloads.RegexIsoDate, opts);
        _wordMod = JitCompiler.Compile(BenchmarkWorkloads.WordCountBitmap, opts);
        _templateMod = JitCompiler.Compile(BenchmarkWorkloads.TemplateRender, opts);
        _batchMod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, opts);

        _checksumHandle = _checksumMod.CreateHandle("checksum");
        _regexHandle = _regexMod.CreateHandle("count_iso_dates");
        _wordHandle = _wordMod.CreateHandle("count_words");
        _templateHandle = _templateMod.CreateHandle("render_rows");
        _batchHandle = _batchMod.CreateHandle("price");

        // Warm lazy BatchSimd kernel in Setup so steady-state batch throughput is measured cleanly
        _batchHandle.InvokeBatch(_batchX, _batchY, _batchZ, _batchOut);

        // Verify parity against unoptimized IR interpreter
        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.BufferChecksum, interpOpts))
            BenchmarkWorkloads.VerifyParityI64("BufferChecksum", _checksumHandle.InvokeWithReadOnlyBytes(_checksumBuf, 1024), refMod.GetFunction("checksum").InvokeWithReadOnlyBytes(_checksumBuf, 1024));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.RegexIsoDate, interpOpts))
            BenchmarkWorkloads.VerifyParityI64("RegexIsoDate", _regexHandle.InvokeWithReadOnlyChars(_logCorpus), refMod.GetFunction("count_iso_dates").InvokeWithReadOnlyChars(_logCorpus));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.WordCountBitmap, interpOpts))
            BenchmarkWorkloads.VerifyParityI64("WordCountBitmap", _wordHandle.InvokeWithReadOnlyChars(_logCorpus), refMod.GetFunction("count_words").InvokeWithReadOnlyChars(_logCorpus));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.TemplateRender, interpOpts))
        {
            char[] refOut = new char[8192];
            long gotChars = _templateHandle.InvokeWithBytes(MemoryMarshal.AsBytes(_templateOutChars.AsSpan()), 50, 1000);
            long expChars = refMod.GetFunction("render_rows").InvokeWithBytes(MemoryMarshal.AsBytes(refOut.AsSpan()), 50, 1000);
            BenchmarkWorkloads.VerifyParityI64("TemplateRender.Length", gotChars, expChars);
            if (!_templateOutChars.AsSpan(0, (int)gotChars).SequenceEqual(refOut.AsSpan(0, (int)expChars)))
                throw new InvalidOperationException("TemplateRender output content mismatch vs interpreter!");
        }

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.PricingExpr, interpOpts))
        {
            double exp0 = refMod.GetFunction("price").InvokeF64(_batchX[0], _batchY[0], _batchZ[0]);
            double expLast = refMod.GetFunction("price").InvokeF64(_batchX[^1], _batchY[^1], _batchZ[^1]);
            BenchmarkWorkloads.VerifyParityF64("InvokeBatch[0]", _batchOut[0], exp0);
            BenchmarkWorkloads.VerifyParityF64("InvokeBatch[^1]", _batchOut[^1], expLast);
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _checksumHandle.Dispose();
        _regexHandle.Dispose();
        _wordHandle.Dispose();
        _templateHandle.Dispose();
        _batchHandle.Dispose();
        _checksumMod.Dispose();
        _regexMod.Dispose();
        _wordMod.Dispose();
        _templateMod.Dispose();
        _batchMod.Dispose();
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public long Run_BufferChecksum_4KB()
        => _checksumHandle.InvokeWithReadOnlyBytes(_checksumBuf, 1024);

    [Benchmark]
    [BenchmarkCategory("pr")]
    public long Run_RegexIsoDate_50KB()
        => _regexHandle.InvokeWithReadOnlyChars(_logCorpus);

    [Benchmark]
    public long Run_WordCountBitmap_50KB()
        => _wordHandle.InvokeWithReadOnlyChars(_logCorpus);

    [Benchmark]
    public long Run_TemplateRender_50Rows()
        => _templateHandle.InvokeWithBytes(MemoryMarshal.AsBytes(_templateOutChars.AsSpan()), 50, 1000);

    [Benchmark]
    [BenchmarkCategory("pr")]
    public double Run_InvokeBatch_F64_4096()
    {
        _batchHandle.InvokeBatch(_batchX, _batchY, _batchZ, _batchOut);
        return _batchOut[^1];
    }
}

/// <summary>
/// Measures <see cref="JitBackendKind.Interpreter"/> execution performance across optimization levels,
/// verifying that IR optimization passes accelerate interpreted workloads cleanly.
/// </summary>
[BenchmarkCategory("runtime", "interpreter")]
public class InterpreterBenchmarks
{
    private CompiledModule _loopMod = null!;
    private CompiledModule _callGraphMod = null!;
    private ExecutionHandle _loopHandle = null!;
    private ExecutionHandle _callGraphHandle = null!;

    public static IEnumerable<OptimizationLevel> Levels => BenchmarkPresets.InterpLevels;

    [ParamsSource(nameof(Levels))]
    public OptimizationLevel Level { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var opts = new CompilationOptions
        {
            Backend = JitBackendKind.Interpreter,
            Optimization = OptimizationOptions.FromLevel(Level),
        };
        var refOpts = new CompilationOptions
        {
            Backend = JitBackendKind.Interpreter,
            Optimization = OptimizationOptions.O0,
        };

        _loopMod = JitCompiler.Compile(BenchmarkWorkloads.CountedLoop, opts);
        _callGraphMod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, opts);
        _loopHandle = _loopMod.CreateHandle("loop_accum");
        _callGraphHandle = _callGraphMod.CreateHandle("pipeline");

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.CountedLoop, refOpts))
            BenchmarkWorkloads.VerifyParityI64("Interp.CountedLoop", _loopHandle.InvokeI64(2000, 17, 29), refMod.GetFunction("loop_accum").InvokeI64(2000, 17, 29));

        using (var refMod = JitCompiler.Compile(BenchmarkWorkloads.CallGraph, refOpts))
            BenchmarkWorkloads.VerifyParityI64("Interp.CallGraph", _callGraphHandle.InvokeI64(1000, 13, 7), refMod.GetFunction("pipeline").InvokeI64(1000, 13, 7));
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _loopHandle.Dispose();
        _callGraphHandle.Dispose();
        _loopMod.Dispose();
        _callGraphMod.Dispose();
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public long Run_Interpreter_CountedLoop_N2000()
        => _loopHandle.InvokeI64(2000, 17, 29);

    [Benchmark]
    public long Run_Interpreter_CallGraph_N1000()
        => _callGraphHandle.InvokeI64(1000, 13, 7);
}
