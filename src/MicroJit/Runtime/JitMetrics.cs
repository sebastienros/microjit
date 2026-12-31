#if NET8_0_OR_GREATER
using System.Diagnostics.Metrics;
#endif
using System.Runtime.CompilerServices;

namespace MicroJit.Runtime;

/// <summary>
/// Process-wide snapshot of MicroJit's native executable memory, unmanaged constant-data allocations,
/// and compiled module lifecycle counters.
/// </summary>
/// <remarks>
/// Obtain a snapshot at any time via <see cref="JitCompiler.GetMemoryStats"/> or <see cref="JitMetrics.GetMemoryStats"/>.
/// On .NET 10+, the same counters are also published automatically through MicroJit's default <c>System.Diagnostics.Metrics.Meter</c>
/// (<see cref="JitMetrics.MeterName"/> = <c>"MicroJit"</c>) for OpenTelemetry, <c>dotnet-counters</c>, and <c>MeterListener</c>.
/// </remarks>
public readonly record struct JitMemoryStats
{
    /// <summary>Gets the number of currently live (undisposed or still-executing) <see cref="CompiledModule"/> instances.</summary>
    public int LiveModules { get; init; }

    /// <summary>Gets the total emitted native machine code bytes across currently live native modules.</summary>
    public long LiveMachineCodeBytes { get; init; }

    /// <summary>
    /// Gets the total OS-mapped executable virtual memory bytes currently retained across active shared slabs
    /// and standalone executable blocks.
    /// </summary>
    public long MappedExecutableBytes { get; init; }

    /// <summary>Gets the number of currently mapped shared executable arena slabs.</summary>
    public int ActiveSlabs { get; init; }

    /// <summary>Gets the number of currently mapped standalone executable code blocks.</summary>
    public int ActiveStandaloneBlocks { get; init; }

    /// <summary>
    /// Gets the total off-heap unmanaged bytes currently allocated for embedded constant data arenas,
    /// descriptors, and function pointer tables.
    /// </summary>
    public long UnmanagedDataBytes { get; init; }

    /// <summary>Gets the cumulative count of modules compiled since process start (both native and interpreted).</summary>
    public long TotalModulesCompiled { get; init; }

    /// <summary>Gets the cumulative count of compiled modules whose native resources have been released.</summary>
    public long TotalModulesFreed { get; init; }

    /// <summary>Gets the cumulative native machine code bytes emitted since process start.</summary>
    public long TotalMachineCodeBytesEmitted { get; init; }

    /// <summary>Gets the cumulative OS executable virtual memory bytes mapped since process start.</summary>
    public long TotalExecutableBytesMapped { get; init; }

    /// <summary>Gets the cumulative OS executable virtual memory bytes unmapped since process start.</summary>
    public long TotalExecutableBytesUnmapped { get; init; }
}

/// <summary>
/// Built-in <c>System.Diagnostics.Metrics</c> telemetry and memory diagnostics for MicroJit.
/// </summary>
/// <remarks>
/// <para>
/// On .NET 10+, MicroJit publishes live memory gauges, cumulative allocation counters, and compilation duration histograms
/// on a default <c>Meter</c> named <see cref="MeterName"/> (<c>"MicroJit"</c>). Subscribe using
/// OpenTelemetry (<c>.AddMeter(JitMetrics.MeterName)</c>), <c>dotnet-counters monitor --counters MicroJit</c>,
/// or <c>MeterListener</c>.
/// </para>
/// <para>
/// When no metrics listener is attached, all observable instruments have zero per-call overhead and
/// compilation duration recording is skipped with a single boolean check.
/// </para>
/// </remarks>
/// <example>
/// <code language="csharp">
/// // OpenTelemetry / .NET Aspire registration:
/// // builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter(JitMetrics.MeterName));
///
/// // Or inspect a point-in-time snapshot directly:
/// JitMemoryStats stats = JitMetrics.GetMemoryStats();
/// Console.WriteLine($"Live modules: {stats.LiveModules}, Mapped exec: {stats.MappedExecutableBytes} B");
/// </code>
/// </example>
public static class JitMetrics
{
    /// <summary>
    /// The name of MicroJit's default <c>Meter</c> (<c>"MicroJit"</c>).
    /// Pass this value to OpenTelemetry <c>AddMeter</c>, <c>dotnet-counters</c>, or <c>MeterListener</c>.
    /// </summary>
    public const string MeterName = "MicroJit";

    /// <summary>Instrument name for the live compiled module count (<c>ObservableUpDownCounter&lt;int&gt;</c>).</summary>
    public const string ModulesLiveInstrument = "microjit.modules.live";

    /// <summary>Instrument name for live emitted native machine code bytes (<c>ObservableUpDownCounter&lt;long&gt;</c>).</summary>
    public const string CodeLiveBytesInstrument = "microjit.code.live_bytes";

    /// <summary>Instrument name for currently OS-mapped executable bytes (<c>ObservableUpDownCounter&lt;long&gt;</c>).</summary>
    public const string ExecutableMappedBytesInstrument = "microjit.memory.executable.mapped_bytes";

    /// <summary>Instrument name for currently active shared executable slabs (<c>ObservableUpDownCounter&lt;int&gt;</c>).</summary>
    public const string ExecutableSlabsInstrument = "microjit.memory.executable.slabs";

    /// <summary>Instrument name for currently active standalone executable blocks (<c>ObservableUpDownCounter&lt;int&gt;</c>).</summary>
    public const string ExecutableStandaloneBlocksInstrument = "microjit.memory.executable.standalone_blocks";

    /// <summary>Instrument name for currently allocated off-heap constant data and descriptor bytes (<c>ObservableUpDownCounter&lt;long&gt;</c>).</summary>
    public const string UnmanagedDataBytesInstrument = "microjit.memory.unmanaged_data.bytes";

    /// <summary>Instrument name for cumulative compiled modules (<c>ObservableCounter&lt;long&gt;</c>).</summary>
    public const string ModulesCompiledInstrument = "microjit.modules.compiled";

    /// <summary>Instrument name for cumulative freed modules (<c>ObservableCounter&lt;long&gt;</c>).</summary>
    public const string ModulesFreedInstrument = "microjit.modules.freed";

    /// <summary>Instrument name for cumulative native machine code bytes emitted (<c>ObservableCounter&lt;long&gt;</c>).</summary>
    public const string CodeEmittedBytesInstrument = "microjit.code.emitted_bytes";

    /// <summary>Instrument name for cumulative OS executable bytes mapped (<c>ObservableCounter&lt;long&gt;</c>).</summary>
    public const string ExecutableTotalMappedBytesInstrument = "microjit.memory.executable.total_mapped_bytes";

    /// <summary>Instrument name for cumulative OS executable bytes unmapped (<c>ObservableCounter&lt;long&gt;</c>).</summary>
    public const string ExecutableTotalUnmappedBytesInstrument = "microjit.memory.executable.total_unmapped_bytes";

    /// <summary>Instrument name for module compilation latency in milliseconds (<c>Histogram&lt;double&gt;</c>, tagged with <c>microjit.backend</c> and <c>microjit.opt_level</c>).</summary>
    public const string CompileDurationInstrument = "microjit.compile.duration";

    /// <summary>Instrument name for cumulative tiered compilation function promotions (<c>Counter&lt;long&gt;</c>, tagged with <c>microjit.from_level</c> and <c>microjit.to_level</c>).</summary>
    public const string TierPromotionsInstrument = "microjit.tiering.promotions";

#if NET8_0_OR_GREATER
    private static readonly Meter s_meter = CreateMeter();

    private static readonly ObservableUpDownCounter<int> s_liveModules = s_meter.CreateObservableUpDownCounter(
        ModulesLiveInstrument,
        static () => JitMemoryTracker.LiveModules,
        unit: "{module}",
        description: "Number of currently live MicroJit compiled modules.");

    private static readonly ObservableUpDownCounter<long> s_liveCodeBytes = s_meter.CreateObservableUpDownCounter(
        CodeLiveBytesInstrument,
        static () => JitMemoryTracker.LiveMachineCodeBytes,
        unit: "By",
        description: "Total emitted native machine code bytes across currently live modules.");

    private static readonly ObservableUpDownCounter<long> s_mappedExecBytes = s_meter.CreateObservableUpDownCounter(
        ExecutableMappedBytesInstrument,
        static () => JitMemoryTracker.MappedExecutableBytes,
        unit: "By",
        description: "Currently OS-mapped executable virtual memory bytes across active slabs and standalone blocks.");

    private static readonly ObservableUpDownCounter<int> s_activeSlabs = s_meter.CreateObservableUpDownCounter(
        ExecutableSlabsInstrument,
        static () => JitMemoryTracker.ActiveSlabs,
        unit: "{slab}",
        description: "Number of currently mapped shared executable arena slabs.");

    private static readonly ObservableUpDownCounter<int> s_activeStandaloneBlocks = s_meter.CreateObservableUpDownCounter(
        ExecutableStandaloneBlocksInstrument,
        static () => JitMemoryTracker.ActiveStandaloneBlocks,
        unit: "{block}",
        description: "Number of currently mapped standalone executable code blocks.");

    private static readonly ObservableUpDownCounter<long> s_unmanagedDataBytes = s_meter.CreateObservableUpDownCounter(
        UnmanagedDataBytesInstrument,
        static () => JitMemoryTracker.UnmanagedDataBytes,
        unit: "By",
        description: "Currently allocated off-heap unmanaged bytes for constant data arenas, descriptors, and function tables.");

    private static readonly ObservableCounter<long> s_totalModulesCompiled = s_meter.CreateObservableCounter(
        ModulesCompiledInstrument,
        static () => JitMemoryTracker.TotalModulesCompiled,
        unit: "{module}",
        description: "Cumulative count of MicroJit modules compiled since process start.");

    private static readonly ObservableCounter<long> s_totalModulesFreed = s_meter.CreateObservableCounter(
        ModulesFreedInstrument,
        static () => JitMemoryTracker.TotalModulesFreed,
        unit: "{module}",
        description: "Cumulative count of MicroJit modules freed since process start.");

    private static readonly ObservableCounter<long> s_totalCodeBytesEmitted = s_meter.CreateObservableCounter(
        CodeEmittedBytesInstrument,
        static () => JitMemoryTracker.TotalMachineCodeBytesEmitted,
        unit: "By",
        description: "Cumulative native machine code bytes emitted since process start.");

    private static readonly ObservableCounter<long> s_totalExecBytesMapped = s_meter.CreateObservableCounter(
        ExecutableTotalMappedBytesInstrument,
        static () => JitMemoryTracker.TotalExecutableBytesMapped,
        unit: "By",
        description: "Cumulative OS executable virtual memory bytes mapped since process start.");

    private static readonly ObservableCounter<long> s_totalExecBytesUnmapped = s_meter.CreateObservableCounter(
        ExecutableTotalUnmappedBytesInstrument,
        static () => JitMemoryTracker.TotalExecutableBytesUnmapped,
        unit: "By",
        description: "Cumulative OS executable virtual memory bytes unmapped since process start.");

    private static readonly Histogram<double> s_compileDuration = s_meter.CreateHistogram<double>(
        CompileDurationInstrument,
        unit: "ms",
        description: "Duration of MicroJit module verification and compilation in milliseconds.");

    private static readonly Counter<long> s_tierPromotions = s_meter.CreateCounter<long>(
        TierPromotionsInstrument,
        unit: "{promotion}",
        description: "Cumulative count of tiered compilation function promotions.");

    private static Meter CreateMeter()
    {
        var version = typeof(JitMetrics).Assembly.GetName().Version?.ToString(3);
        return new Meter(MeterName, version);
    }

    private static volatile bool s_initialized;

    /// <summary>
    /// Ensures MicroJit's default <c>Meter</c> and all built-in instruments are initialized and published
    /// to active listeners (automatically called on first compilation or stats query).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Initialize()
    {
        if (!s_initialized)
            InitializeCore();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitializeCore()
    {
        // Touching the static fields ensures the Meter and all instruments are registered.
        _ = s_liveModules;
        _ = s_liveCodeBytes;
        _ = s_mappedExecBytes;
        _ = s_activeSlabs;
        _ = s_activeStandaloneBlocks;
        _ = s_unmanagedDataBytes;
        _ = s_totalModulesCompiled;
        _ = s_totalModulesFreed;
        _ = s_totalCodeBytesEmitted;
        _ = s_totalExecBytesMapped;
        _ = s_totalExecBytesUnmapped;
        _ = s_compileDuration;
        _ = s_tierPromotions;
        s_initialized = true;
    }

    internal static bool IsCompileDurationEnabled => s_compileDuration.Enabled;

    internal static void RecordCompileDuration(double elapsedMilliseconds, bool isNative, string optLevelTag = "o1")
    {
        s_compileDuration.Record(
            elapsedMilliseconds,
            new KeyValuePair<string, object?>("microjit.backend", isNative ? "native" : "interpreter"),
            new KeyValuePair<string, object?>("microjit.opt_level", optLevelTag));
    }

    internal static void RecordTierPromotion(string fromLevelTag, string toLevelTag)
    {
        if (s_tierPromotions.Enabled)
        {
            s_tierPromotions.Add(
                1,
                new KeyValuePair<string, object?>("microjit.from_level", fromLevelTag),
                new KeyValuePair<string, object?>("microjit.to_level", toLevelTag));
        }
    }
#else
    /// <summary>
    /// Ensures MicroJit's metrics subsystem is initialized (no-op on <c>netstandard2.0</c>, where
    /// <c>System.Diagnostics.Metrics.Meter</c> is not available).
    /// </summary>
    public static void Initialize() { }

    internal static bool IsCompileDurationEnabled => false;

    internal static void RecordCompileDuration(double elapsedMilliseconds, bool isNative, string optLevelTag = "o1") { }

    internal static void RecordTierPromotion(string fromLevelTag, string toLevelTag) { }
#endif

    /// <summary>
    /// Returns a point-in-time snapshot of MicroJit's process-wide executable memory and module counters.
    /// </summary>
    /// <returns>A <see cref="JitMemoryStats"/> snapshot.</returns>
    public static JitMemoryStats GetMemoryStats()
    {
        Initialize();
        return JitMemoryTracker.Snapshot();
    }
}

/// <summary>
/// Lock-free atomic process-wide counters backing <see cref="JitMemoryStats"/> and <see cref="JitMetrics"/>.
/// </summary>
internal static class JitMemoryTracker
{
    private static int s_liveModules;
    private static long s_liveMachineCodeBytes;
    private static long s_mappedExecutableBytes;
    private static int s_activeSlabs;
    private static int s_activeStandaloneBlocks;
    private static long s_unmanagedDataBytes;
    private static long s_totalModulesCompiled;
    private static long s_totalModulesFreed;
    private static long s_totalMachineCodeBytesEmitted;
    private static long s_totalExecutableBytesMapped;
    private static long s_totalExecutableBytesUnmapped;

    public static int LiveModules => Volatile.Read(ref s_liveModules);
    public static long LiveMachineCodeBytes => Volatile.Read(ref s_liveMachineCodeBytes);
    public static long MappedExecutableBytes => Volatile.Read(ref s_mappedExecutableBytes);
    public static int ActiveSlabs => Volatile.Read(ref s_activeSlabs);
    public static int ActiveStandaloneBlocks => Volatile.Read(ref s_activeStandaloneBlocks);
    public static long UnmanagedDataBytes => Volatile.Read(ref s_unmanagedDataBytes);
    public static long TotalModulesCompiled => Volatile.Read(ref s_totalModulesCompiled);
    public static long TotalModulesFreed => Volatile.Read(ref s_totalModulesFreed);
    public static long TotalMachineCodeBytesEmitted => Volatile.Read(ref s_totalMachineCodeBytesEmitted);
    public static long TotalExecutableBytesMapped => Volatile.Read(ref s_totalExecutableBytesMapped);
    public static long TotalExecutableBytesUnmapped => Volatile.Read(ref s_totalExecutableBytesUnmapped);

    public static void OnSlabAllocated(long mappedBytes)
    {
        Interlocked.Increment(ref s_activeSlabs);
        Interlocked.Add(ref s_mappedExecutableBytes, mappedBytes);
        Interlocked.Add(ref s_totalExecutableBytesMapped, mappedBytes);
    }

    public static void OnSlabFreed(long mappedBytes)
    {
        Interlocked.Decrement(ref s_activeSlabs);
        Interlocked.Add(ref s_mappedExecutableBytes, -mappedBytes);
        Interlocked.Add(ref s_totalExecutableBytesUnmapped, mappedBytes);
    }

    public static void OnStandaloneBlockAllocated(long mappedBytes)
    {
        Interlocked.Increment(ref s_activeStandaloneBlocks);
        Interlocked.Add(ref s_mappedExecutableBytes, mappedBytes);
        Interlocked.Add(ref s_totalExecutableBytesMapped, mappedBytes);
    }

    public static void OnStandaloneBlockFreed(long mappedBytes)
    {
        Interlocked.Decrement(ref s_activeStandaloneBlocks);
        Interlocked.Add(ref s_mappedExecutableBytes, -mappedBytes);
        Interlocked.Add(ref s_totalExecutableBytesUnmapped, mappedBytes);
    }

    public static void OnCodeBlockAdded(int machineCodeBytes)
    {
        if (machineCodeBytes > 0)
        {
            Interlocked.Add(ref s_liveMachineCodeBytes, machineCodeBytes);
            Interlocked.Add(ref s_totalMachineCodeBytesEmitted, machineCodeBytes);
        }
    }

    public static void OnCodeBlockFreed(int machineCodeBytes)
    {
        if (machineCodeBytes > 0)
        {
            Interlocked.Add(ref s_liveMachineCodeBytes, -machineCodeBytes);
        }
    }

    public static void OnModuleCreated(int machineCodeBytes, long unmanagedDataBytes)
    {
        Interlocked.Increment(ref s_liveModules);
        Interlocked.Increment(ref s_totalModulesCompiled);
        if (machineCodeBytes > 0)
        {
            Interlocked.Add(ref s_liveMachineCodeBytes, machineCodeBytes);
            Interlocked.Add(ref s_totalMachineCodeBytesEmitted, machineCodeBytes);
        }
        if (unmanagedDataBytes > 0)
        {
            Interlocked.Add(ref s_unmanagedDataBytes, unmanagedDataBytes);
        }
    }

    public static void OnModuleFreed(int machineCodeBytes, long unmanagedDataBytes)
    {
        Interlocked.Decrement(ref s_liveModules);
        Interlocked.Increment(ref s_totalModulesFreed);
        if (machineCodeBytes > 0)
        {
            Interlocked.Add(ref s_liveMachineCodeBytes, -machineCodeBytes);
        }
        if (unmanagedDataBytes > 0)
        {
            Interlocked.Add(ref s_unmanagedDataBytes, -unmanagedDataBytes);
        }
    }

    public static JitMemoryStats Snapshot() => new()
    {
        LiveModules = Volatile.Read(ref s_liveModules),
        LiveMachineCodeBytes = Volatile.Read(ref s_liveMachineCodeBytes),
        MappedExecutableBytes = Volatile.Read(ref s_mappedExecutableBytes),
        ActiveSlabs = Volatile.Read(ref s_activeSlabs),
        ActiveStandaloneBlocks = Volatile.Read(ref s_activeStandaloneBlocks),
        UnmanagedDataBytes = Volatile.Read(ref s_unmanagedDataBytes),
        TotalModulesCompiled = Volatile.Read(ref s_totalModulesCompiled),
        TotalModulesFreed = Volatile.Read(ref s_totalModulesFreed),
        TotalMachineCodeBytesEmitted = Volatile.Read(ref s_totalMachineCodeBytesEmitted),
        TotalExecutableBytesMapped = Volatile.Read(ref s_totalExecutableBytesMapped),
        TotalExecutableBytesUnmapped = Volatile.Read(ref s_totalExecutableBytesUnmapped),
    };
}
