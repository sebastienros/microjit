using MicroJit.Runtime;

namespace MicroJit.Backends;

/// <summary>
/// Internal per-compilation configuration passed from <see cref="CompiledModule"/> to native backends,
/// carrying optimization presets, per-function overrides, and optional tiered-compilation instrumentation.
/// </summary>
internal readonly struct NativeCodegenConfig
{
    public OptimizationOptions Optimization { get; init; }
    public OptimizationOptions[]? PerFunctionOptimization { get; init; }
    public bool IndirectCrossFunctionCalls { get; init; }
    public nint[]? PerFunctionTierCounters { get; init; }
    public nint TypeProfilesAddress { get; init; }
    public nint[]? PerFunctionDeoptCounters { get; init; }
    public bool[]? SkipFunctionEmission { get; init; }

    public OptimizationOptions GetFunctionOptimization(int funcIndex)
        => PerFunctionOptimization is not null && (uint)funcIndex < (uint)PerFunctionOptimization.Length
            ? PerFunctionOptimization[funcIndex]
            : Optimization;

    public nint GetTierCounterAddress(int funcIndex)
        => PerFunctionTierCounters is not null && (uint)funcIndex < (uint)PerFunctionTierCounters.Length
            ? PerFunctionTierCounters[funcIndex]
            : 0;

    public nint GetDeoptCounterAddress(int funcIndex)
        => PerFunctionDeoptCounters is not null && (uint)funcIndex < (uint)PerFunctionDeoptCounters.Length
            ? PerFunctionDeoptCounters[funcIndex]
            : 0;

    public bool ShouldSkipFunction(int funcIndex)
        => SkipFunctionEmission is not null && (uint)funcIndex < (uint)SkipFunctionEmission.Length
            && SkipFunctionEmission[funcIndex];
}
