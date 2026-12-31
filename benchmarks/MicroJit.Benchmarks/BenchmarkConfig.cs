using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using MicroJit.Ir;
using MicroJit.Runtime;
using Perfolizer.Horology;

namespace MicroJit.Benchmarks;

internal static class BenchmarkPresets
{
    public const string ModeEnvVar = "MICROJIT_BENCH_MODE";

    public static bool IsPrMode =>
        string.Equals(Environment.GetEnvironmentVariable(ModeEnvVar), "pr", StringComparison.OrdinalIgnoreCase);

    public static bool IsSmokeMode =>
        string.Equals(Environment.GetEnvironmentVariable(ModeEnvVar), "smoke", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Drives RyuJIT tiered compilation / Dynamic PGO past Tier-0 before BenchmarkDotNet's Pilot stage
    /// so compile-latency benchmarks select a consistent InvokeCount and measure converged Tier-1 throughput
    /// rather than ramping down mid-measurement. Skipped in smoke mode to keep dry runs fast.
    /// </summary>
    public static void WarmupTier1(Action action, int callsPerWave = 40, int waves = 3)
    {
        if (IsSmokeMode || string.Equals(Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"), "0", StringComparison.Ordinal))
            return;

        // CoreCLR Dynamic PGO promotes in ~100ms call-counting waves (threshold = 30 calls):
        //   Initial calls -> Tier-0 -> (+100ms, 30+ calls) -> Tier-0-Instrumented -> (+100ms, 30+ calls) -> Tier-1-PGO.
        // Spaced bursts let the background JIT thread finish all promotion waves before BDN's Pilot stage.
        for (int i = 0; i < 4; i++)
            action();

        for (int w = 0; w < waves; w++)
        {
            Thread.Sleep(120);
            for (int i = 0; i < callsPerWave; i++)
                action();
        }
        Thread.Sleep(80);
    }

#if MICROJIT_LEGACY_BASE
    public static IEnumerable<OptimizationLevel> AllLevels => [OptimizationLevel.O1];
    public static IEnumerable<OptimizationLevel> SpeedLevels => [OptimizationLevel.O1];
    public static IEnumerable<OptimizationLevel> Arm64CodegenLevels => [OptimizationLevel.O1];
    public static IEnumerable<OptimizationLevel> IrOptLevels => [OptimizationLevel.O1];
    public static IEnumerable<OptimizationLevel> WasmLevels => [OptimizationLevel.O1];
    public static IEnumerable<OptimizationLevel> InterpLevels => [OptimizationLevel.O1];
#else
    public static IEnumerable<OptimizationLevel> AllLevels =>
        IsSmokeMode
            ? [OptimizationLevel.O1, OptimizationLevel.O2]
            : IsPrMode
                ? [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Oz]
                : [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Os, OptimizationLevel.Oz];

    public static IEnumerable<OptimizationLevel> SpeedLevels =>
        IsSmokeMode
            ? [OptimizationLevel.O1, OptimizationLevel.O2]
            : IsPrMode
                ? [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3]
                : [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Os, OptimizationLevel.Oz];

    public static IEnumerable<OptimizationLevel> Arm64CodegenLevels =>
        IsSmokeMode
            ? [OptimizationLevel.O1, OptimizationLevel.O2]
            : IsPrMode
                ? [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2]
                : [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Os, OptimizationLevel.Oz];

    public static IEnumerable<OptimizationLevel> IrOptLevels =>
        IsSmokeMode
            ? [OptimizationLevel.O2]
            : IsPrMode
                ? [OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Oz]
                : [OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Os, OptimizationLevel.Oz];

    public static IEnumerable<OptimizationLevel> WasmLevels =>
        IsSmokeMode
            ? [OptimizationLevel.O1, OptimizationLevel.Oz]
            : IsPrMode
                ? [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.Oz]
                : [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Os, OptimizationLevel.Oz];

    public static IEnumerable<OptimizationLevel> InterpLevels =>
        IsSmokeMode
            ? [OptimizationLevel.O1, OptimizationLevel.O2]
            : IsPrMode
                ? [OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3]
                : [OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Os, OptimizationLevel.Oz];
#endif
}

internal static class MicroJitBenchmarkConfig
{
    public static IConfig Create(string mode, string? artifactsPath)
    {
        var config = ManualConfig.Create(DefaultConfig.Instance)
            .AddDiagnoser(MemoryDiagnoser.Default)
            .AddExporter(JsonExporter.FullCompressed)
            .AddColumn(StatisticColumn.Median)
            .AddColumn(CodeBytesColumn.Instance)
            .WithOptions(ConfigOptions.DisableOptimizationsValidator);

        if (!string.IsNullOrWhiteSpace(artifactsPath))
            config = config.WithArtifactsPath(artifactsPath);

        Argument[] buildArgs =
        [
            new MsBuildArgument("/p:RunAnalyzers=false"),
            new MsBuildArgument("/p:GenerateDocumentationFile=false"),
        ];

        if (string.Equals(mode, "pr", StringComparison.OrdinalIgnoreCase))
        {
            // Tuned out-of-process job for PR regression checks:
            // 2 independent process launches × 4 measured iterations = 8 samples (~100ms each) for Mann-Whitney U
            // power while preventing single-launch ASLR/BTB alignment flukes from producing false p=0.0009 alarms.
            // Disable RyuJIT TieredCompilation/Dynamic PGO in PR mode so large compiler methods (X64BaselineCompiler,
            // IrOptimizer, Arm64BaselineCompiler) compile deterministically at Tier-1 during WorkloadJitting instead
            // of racing background Tier-0->Tier-1 recompilation or PGO bimodality across warmup/actual iterations.
            var prJob = Job.Default
                .WithId("PR")
                .WithLaunchCount(2)
                .WithWarmupCount(2)
                .WithIterationCount(4)
                .WithMinIterationTime(TimeInterval.FromMilliseconds(100))
                .WithArguments(buildArgs)
                .WithEnvironmentVariable(BenchmarkPresets.ModeEnvVar, "pr")
                .WithEnvironmentVariable("DOTNET_TieredCompilation", "0");
            config = config.AddJob(prJob);
        }
        else if (string.Equals(mode, "smoke", StringComparison.OrdinalIgnoreCase))
        {
            var smokeJob = Job.Dry
                .WithId("Smoke")
                .WithArguments(buildArgs)
                .WithEnvironmentVariable(BenchmarkPresets.ModeEnvVar, "smoke");
            config = config.AddJob(smokeJob);
        }
        else
        {
            // Authoritative local/nightly default job (standard BDN auto-pilot precision).
            var fullJob = Job.Default
                .WithId("Full")
                .WithArguments(buildArgs)
                .WithEnvironmentVariable(BenchmarkPresets.ModeEnvVar, "full");
            config = config.AddJob(fullJob);
        }

        return config;
    }
}

/// <summary>
/// Custom BenchmarkDotNet column reporting exact emitted machine code or WebAssembly size in bytes
/// for benchmarks that map cleanly to a canonical MicroJit workload and <see cref="OptimizationLevel"/>.
/// </summary>
internal sealed class CodeBytesColumn : IColumn
{
    public static CodeBytesColumn Instance { get; } = new();

    public string Id => nameof(CodeBytesColumn);
    public string ColumnName => "Code Size";
    public bool AlwaysShow => true;
    public ColumnCategory Category => ColumnCategory.Custom;
    public int PriorityInCategory => 0;
    public bool IsNumeric => true;
    public UnitType UnitType => UnitType.Size;
    public string Legend => "Emitted native machine code or WebAssembly binary size in bytes (deterministic).";

    public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;
    public bool IsAvailable(Summary summary) => true;

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase)
        => GetValue(summary, benchmarkCase, SummaryStyle.Default);

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
    {
        if (!TryComputeBytes(benchmarkCase, out int bytes))
            return "-";
        return string.Create(CultureInfo.InvariantCulture, $"{bytes:N0} B");
    }

    private static bool TryComputeBytes(BenchmarkCase benchmarkCase, out int bytes)
    {
        bytes = 0;
        string method = benchmarkCase.Descriptor.WorkloadMethod.Name;

        if (method.Contains("OptimizeIr", StringComparison.OrdinalIgnoreCase)
            || method.Contains("LowerExpr", StringComparison.OrdinalIgnoreCase)
            || method.Contains("Interpreter_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        IrModule? ir = ResolveWorkload(method);
        if (ir is null)
            return false;

        if (method.Contains("TieredInterpreter", StringComparison.OrdinalIgnoreCase))
        {
            bytes = 0;
            return true;
        }

#if !MICROJIT_LEGACY_BASE
        if (method.Contains("TieredDefault", StringComparison.OrdinalIgnoreCase))
        {
            if (!JitCompiler.IsNativeJitSupported) return false;
            using var tmod = JitCompiler.Compile(ir, new CompilationOptions
            {
                Backend = JitBackendKind.NativeJit,
                Tiering = TieringOptions.Default with { BackgroundCompilation = false },
            });
            bytes = tmod.MachineCodeBytes;
            return true;
        }
#endif

        OptimizationLevel level = OptimizationLevel.O1;
        bool hasParamLevel = false;
        foreach (var p in benchmarkCase.Parameters.Items)
        {
            if (p.Value is OptimizationLevel lvl)
            {
                level = lvl;
                hasParamLevel = true;
                break;
            }
        }

        if (!hasParamLevel)
        {
            if (method.Contains("_O0", StringComparison.Ordinal)) level = OptimizationLevel.O0;
            else if (method.Contains("_O1", StringComparison.Ordinal)) level = OptimizationLevel.O1;
            else if (method.Contains("_O2", StringComparison.Ordinal)) level = OptimizationLevel.O2;
            else if (method.Contains("_O3", StringComparison.Ordinal)) level = OptimizationLevel.O3;
            else if (method.Contains("_Os", StringComparison.Ordinal)) level = OptimizationLevel.Os;
            else if (method.Contains("_Oz", StringComparison.Ordinal)) level = OptimizationLevel.Oz;
            else if (method.Contains("UsingStruct", StringComparison.OrdinalIgnoreCase)
                || method.Contains("ForEachStruct", StringComparison.OrdinalIgnoreCase)
                || method.Contains("ForEachArray", StringComparison.OrdinalIgnoreCase)
                || method.Contains("StoreStruct", StringComparison.OrdinalIgnoreCase)
                || method.Contains("StructVariable", StringComparison.OrdinalIgnoreCase)
                || method.Contains("PromotedVec2", StringComparison.OrdinalIgnoreCase)
                || method.Contains("StructOrderScan", StringComparison.OrdinalIgnoreCase)
                || method.Contains("PolymorphicScan", StringComparison.OrdinalIgnoreCase)
                || method.Contains("PolymorphicOrderScan", StringComparison.OrdinalIgnoreCase)
                || method.Contains("RefFieldMutate", StringComparison.OrdinalIgnoreCase)
                || method.Contains("RefFieldClearNull", StringComparison.OrdinalIgnoreCase)
                || method.Contains("RefArraySwap", StringComparison.OrdinalIgnoreCase)
                || method.Contains("CovariantInterfaceArraySwap", StringComparison.OrdinalIgnoreCase)
                || method.Contains("CovariantObjectArrayStore", StringComparison.OrdinalIgnoreCase)
                || method.Contains("EmbeddedStructInClass", StringComparison.OrdinalIgnoreCase)
                || method.Contains("EmbeddedStructTransform", StringComparison.OrdinalIgnoreCase))
            {
                level = OptimizationLevel.O2;
            }
        }

        if (method.Contains("Wasm", StringComparison.OrdinalIgnoreCase))
        {
            bytes = BenchmarkCompat.EmitWasm(ir, level).Length;
            return true;
        }

        if (method.Contains("EmitX64", StringComparison.OrdinalIgnoreCase))
        {
            bytes = BenchmarkCompat.EmitX64(ir, level).Length;
            return true;
        }

        if (method.Contains("EmitArm64", StringComparison.OrdinalIgnoreCase))
        {
            bytes = BenchmarkCompat.EmitArm64(ir, level).Length;
            return true;
        }

        if (!JitCompiler.IsNativeJitSupported)
            return false;

        using var mod = JitCompiler.Compile(ir, BenchmarkCompat.CreateOptions(JitBackendKind.NativeJit, level));
        bytes = mod.MachineCodeBytes;
        return true;
    }

    private static IrModule? ResolveWorkload(string method)
    {
        if (method.Contains("PromotedVec2", StringComparison.OrdinalIgnoreCase) && method.Contains("MicroJit", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.PromotedVec2;
        if (method.Contains("SingleStruct", StringComparison.OrdinalIgnoreCase) && method.Contains("UsingStruct", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.SingleStructPrice;
        if (method.Contains("IndexedStruct", StringComparison.OrdinalIgnoreCase) && method.Contains("UsingStructElement", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.IndexedStructLookup;
        if (method.Contains("StructOrderScan", StringComparison.OrdinalIgnoreCase)
            || (method.Contains("ForEachStruct", StringComparison.OrdinalIgnoreCase) && method.Contains("SpanScan", StringComparison.OrdinalIgnoreCase)))
            return BenchmarkWorkloads.StructOrderScan;
        if (method.Contains("ForEachStruct", StringComparison.OrdinalIgnoreCase) && method.Contains("SpanMutate", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.StructOrderMutate;
        if (method.Contains("StoreStruct", StringComparison.OrdinalIgnoreCase) && method.Contains("SpanTransform", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.StructOrderTransform;
        if (method.Contains("PricingExpr", StringComparison.OrdinalIgnoreCase) || method.Contains("InvokeBatch", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.PricingExpr;
        if (method.Contains("Transcendental", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.TranscendentalExpr;
        if (method.Contains("CountedLoop", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.CountedLoop;
        if (method.Contains("CallGraph", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.CallGraph;
        if (method.Contains("Mandelbrot", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.Mandelbrot;
        if (method.Contains("TailRecursion", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.TailRecursion;
        if (method.Contains("BufferChecksum", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.BufferChecksum;
        if (method.Contains("RegexIsoDate", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.RegexIsoDate;
        if (method.Contains("WordCountBitmap", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.WordCountBitmap;
        if (method.Contains("TemplateRender", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.TemplateRender;
        if (method.Contains("TwentyFunc", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.TwentyFunctions;
        if (method.Contains("LargeCfg", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.LargeCfg;
        if (method.Contains("ForEachArray", StringComparison.OrdinalIgnoreCase) && method.Contains("ArrayScan", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.ClassOrderScan;
        if (method.Contains("PolymorphicOrderScan", StringComparison.OrdinalIgnoreCase)
            || (method.Contains("PolymorphicScan", StringComparison.OrdinalIgnoreCase) && (method.Contains("Gdv", StringComparison.OrdinalIgnoreCase) || method.Contains("MonoIc", StringComparison.OrdinalIgnoreCase))))
            return BenchmarkWorkloads.PolymorphicOrderScan;
        if (method.Contains("RefFieldMutate", StringComparison.OrdinalIgnoreCase)
            && (method.Contains("ObjStoreObj", StringComparison.OrdinalIgnoreCase) || method.Contains("Compile_", StringComparison.OrdinalIgnoreCase)))
            return BenchmarkWorkloads.RefFieldMutate;
        if (method.Contains("RefFieldClearNull", StringComparison.OrdinalIgnoreCase) && method.Contains("ObjStoreNull", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.RefFieldClearNull;
        if (method.Contains("RefArraySwap", StringComparison.OrdinalIgnoreCase)
            && (method.Contains("WindowStoreObj", StringComparison.OrdinalIgnoreCase) || method.Contains("Compile_", StringComparison.OrdinalIgnoreCase)))
            return BenchmarkWorkloads.RefArraySwap;
        if (method.Contains("CovariantInterfaceArraySwap", StringComparison.OrdinalIgnoreCase) && method.Contains("WindowStoreObj", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.CovariantInterfaceArraySwap;
        if (method.Contains("CovariantObjectArrayStore", StringComparison.OrdinalIgnoreCase) && method.Contains("WindowStoreObj", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.CovariantObjectArrayStore;
        if (method.Contains("EmbeddedStructInClass", StringComparison.OrdinalIgnoreCase)
            && (method.Contains("ClassStruct", StringComparison.OrdinalIgnoreCase) || method.Contains("Compile_", StringComparison.OrdinalIgnoreCase)))
            return BenchmarkWorkloads.EmbeddedStructInClass;
        if (method.Contains("EmbeddedStructTransform", StringComparison.OrdinalIgnoreCase) && method.Contains("StoreStruct", StringComparison.OrdinalIgnoreCase))
            return BenchmarkWorkloads.EmbeddedStructTransform;
        return null;
    }
}

/// <summary>
/// Exports 100% deterministic emitted code-size metrics (x64, ARM64, WebAssembly, and post-optimization IR ops)
/// across all canonical workloads and optimization presets so PR checks catch code bloat with zero noise.
/// </summary>
internal static class CodeSizeExporter
{
    public sealed record CodeSizeEntry(
        string Workload,
        string Level,
        int X64Bytes,
        int Arm64Bytes,
        int WasmBytes,
        int NativeHostBytes,
        int OptimizedIrInstructions);

    public sealed record CodeSizeReport(
        string HostArchitecture,
        string RuntimeVersion,
        DateTimeOffset GeneratedUtc,
        List<CodeSizeEntry> Entries);

    public static void WriteReport(string outputPath)
    {
        var entries = new List<CodeSizeEntry>();
#if MICROJIT_LEGACY_BASE
        OptimizationLevel[] allLevels = [OptimizationLevel.O1];
#else
        OptimizationLevel[] allLevels =
        [
            OptimizationLevel.O0,
            OptimizationLevel.O1,
            OptimizationLevel.O2,
            OptimizationLevel.O3,
            OptimizationLevel.Os,
            OptimizationLevel.Oz,
        ];
#endif

        foreach (var (name, ir) in BenchmarkWorkloads.CodeSizeCorpus)
        {
            foreach (var level in allLevels)
            {
                int x64Bytes = BenchmarkCompat.EmitX64(ir, level).Length;
                int arm64Bytes = BenchmarkCompat.EmitArm64(ir, level).Length;
                int wasmBytes = BenchmarkCompat.EmitWasm(ir, level).Length;

                int hostBytes = 0;
                if (JitCompiler.IsNativeJitSupported)
                {
                    using var mod = JitCompiler.Compile(ir, BenchmarkCompat.CreateOptions(JitBackendKind.NativeJit, level));
                    hostBytes = mod.MachineCodeBytes;
                }

                int irOps = BenchmarkCompat.CountOptimizedIrInstructions(ir, level);
                entries.Add(new CodeSizeEntry(name, level.ToString(), x64Bytes, arm64Bytes, wasmBytes, hostBytes, irOps));
            }
        }

        var report = new CodeSizeReport(
            RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.Version.ToString(),
            DateTimeOffset.UtcNow,
            entries);

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(outputPath, json);
    }
}
