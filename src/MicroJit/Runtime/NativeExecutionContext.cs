using System.Runtime.InteropServices;
using MicroJit.Ir;

namespace MicroJit.Runtime;

/// <summary>
/// Exception thrown when compiled or interpreted code hits a runtime safety trap
/// (such as buffer out-of-bounds, divide-by-zero, fuel exhaustion, recursion overflow, or a write to a read-only buffer).
/// </summary>
/// <example>
/// <code language="csharp">
/// try
/// {
///     session.InvokeI32(options: new ExecutionOptions { Fuel = 1_000 });
/// }
/// catch (JitTrapException ex) when (ex.Trap == TrapKind.FuelExhausted)
/// {
///     Console.WriteLine("Execution exceeded its fuel budget.");
/// }
/// </code>
/// </example>
public sealed class JitTrapException : Exception
{
    /// <summary>
    /// Gets the specific runtime trap kind that halted execution.
    /// </summary>
    public TrapKind Trap { get; }

    /// <summary>
    /// Initializes a new <see cref="JitTrapException"/> for the given <paramref name="trap"/>.
    /// </summary>
    /// <param name="trap">The runtime safety trap code raised by compiled or interpreted code.</param>
    /// <param name="message">An optional custom diagnostic message.</param>
    public JitTrapException(TrapKind trap, string? message = null)
        : base(message ?? $"MicroJit runtime trap: {trap}")
    {
        Trap = trap;
    }
}

/// <summary>
/// Per-invocation sandboxing limits controlling execution fuel and call recursion depth.
/// </summary>
/// <remarks>
/// Non-positive values fall back to the defaults (<c>Fuel = 1_000_000</c>, <c>MaxRecursionDepth = 256</c>).
/// </remarks>
/// <example>
/// <code language="csharp">
/// var sandbox = new ExecutionOptions
/// {
///     Fuel = 50_000,
///     MaxRecursionDepth = 64,
/// };
/// using var session = module.CreateSession("run_script", options: sandbox);
/// </code>
/// </example>
public readonly struct ExecutionOptions
{
    /// <summary>
    /// Default execution limits (<c>Fuel = 1_000_000</c>, <c>MaxRecursionDepth = 256</c>).
    /// </summary>
    public static readonly ExecutionOptions Default = new()
    {
        Fuel = 1_000_000,
        MaxRecursionDepth = 256,
    };

    /// <summary>
    /// Gets or sets the maximum number of fuel units that may be consumed by <see cref="IrFunctionBuilder.CheckFuel"/>
    /// and <see cref="IrFunctionBuilder.While"/> iterations before trapping with <see cref="TrapKind.FuelExhausted"/>.
    /// </summary>
    public long Fuel { get; init; }

    /// <summary>
    /// Gets or sets the maximum nested <see cref="IrFunctionBuilder.CallLocal"/> recursion depth
    /// before trapping with <see cref="TrapKind.StackOverflow"/>.
    /// </summary>
    public int MaxRecursionDepth { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether native invocations may suppress the .NET P/Invoke GC transition
    /// (<c>[SuppressGCTransition]</c>) for functions containing loops or native SIMD scan intrinsics that perform
    /// no managed host callbacks.
    /// </summary>
    /// <remarks>
    /// Eliminates ~20–30 ns of managed-to-native transition overhead on short, bounded calls (such as short-string
    /// regex matching or single-position <c>MatchAt</c> probes). Only enable when execution duration is guaranteed
    /// to remain brief so concurrent GC cycles are not delayed. Ignored automatically if the target function can
    /// invoke any managed host helper or managed runtime fallback.
    /// </remarks>
    public bool SuppressGcTransition { get; init; }
}

/// <summary>
/// Configuration options for <see cref="JitCompiler.Compile(IrModule, HostHelperRegistry?, CompilationOptions)"/>.
/// </summary>
/// <remarks>
/// Designed for high-density embedded frontends caching hundreds or thousands of compiled modules.
/// Setting <see cref="RetainIr"/> to <see langword="false"/> releases the managed <see cref="IrModule"/> graph
/// immediately after native machine code and constant data are emitted.
/// </remarks>
/// <example>
/// <code language="csharp">
/// using var arena = new CodeArena(slabSizeBytes: 32 * 1024);
/// using var module = JitCompiler.Compile(irModule, sharedHelpers, new CompilationOptions
/// {
///     RetainIr = false,
///     ModuleState = templateTables,
///     CodeArena = arena,
/// });
/// </code>
/// </example>
public readonly struct CompilationOptions
{
    private readonly bool _discardIr;

    /// <summary>
    /// Default compilation options (<see cref="JitBackendKind.Auto"/>, <see cref="RetainIr"/> = <see langword="true"/>,
    /// <see cref="CodeArena.Shared"/>).
    /// </summary>
    public static readonly CompilationOptions Default = new();

    /// <summary>
    /// Gets or sets the target execution backend (<see cref="JitBackendKind.Auto"/> by default).
    /// </summary>
    public JitBackendKind Backend { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether the managed <see cref="IrModule"/> is retained on the resulting
    /// <see cref="CompiledModule"/> after native machine code and constant data are emitted (<see langword="true"/> by default).
    /// </summary>
    /// <remarks>
    /// Setting this to <see langword="false"/> significantly reduces steady-state managed GC heap usage when caching
    /// many native modules. Ignored when running on <see cref="JitBackendKind.Interpreter"/>, which requires the IR at runtime.
    /// </remarks>
    public bool RetainIr
    {
        get => !_discardIr;
        init => _discardIr = !value;
    }

    /// <summary>
    /// Gets or sets optional immutable per-module state exposed to host helpers via <see cref="ExecutionHost.ModuleState"/>,
    /// allowing a single shared <see cref="HostHelperRegistry"/> to serve many compiled modules without per-module closures.
    /// </summary>
    public object? ModuleState { get; init; }

    /// <summary>
    /// Gets or sets an optional scoped <see cref="Runtime.CodeArena"/> from which executable memory for this module is allocated.
    /// When <see langword="null"/>, <see cref="Runtime.CodeArena.Shared"/> is used.
    /// </summary>
    public CodeArena? CodeArena { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether native code generation appends symbol entries to <c>/tmp/perf-&lt;pid&gt;.map</c>
    /// on Unix hosts so <c>perf</c> and <c>dotnet-trace</c> resolve JIT-compiled MicroJit functions.
    /// Also enabled automatically when <c>MICROJIT_PERF_MAP=1</c> or <c>PERF_BUILDID_DIR</c> is set in the environment.
    /// </summary>
    public bool EmitPerfMap { get; init; }

    /// <summary>
    /// Gets or sets the optimization preset or custom <see cref="OptimizationOptions"/> controlling compile-time,
    /// runtime-speed, and code-size trade-offs (<see cref="OptimizationLevel.O1"/> by default).
    /// </summary>
    public OptimizationOptions Optimization { get; init; }

    /// <summary>
    /// Gets or sets optional per-function adaptive tiered compilation settings (<see cref="TieringOptions.Disabled"/> by default).
    /// When enabled, functions begin at <see cref="TieringOptions.InitialTier"/> (or <see cref="TieringOptions.LoopInitialTier"/>
    /// for functions containing loops) and automatically recompile at higher optimization levels as they become hot.
    /// </summary>
    public TieringOptions Tiering { get; init; }
}

/// <summary>
/// Fixed-layout unmanaged buffer descriptor shared identically by x64, ARM64, and Interpreter.
/// Size = 16 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeBufferDescriptor
{
    public const int OffsetPtr = 0;
    public const int OffsetByteLength = 8;
    public const int OffsetFlags = 12;
    public const int StructSize = 16;

    public byte* Ptr;        // +0  (8 bytes)
    public int ByteLength;   // +8  (4 bytes)
    public uint Flags;       // +12 (4 bytes)
}

/// <summary>
/// Fixed-size pair of <see cref="NativeBufferDescriptor"/> values laid out contiguously on the stack
/// to avoid dynamic <c>stackalloc</c> (<c>localloc</c>) frame overhead on two-buffer invocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeBufferDescriptorPair
{
    public NativeBufferDescriptor First;
    public NativeBufferDescriptor Second;
}

/// <summary>
/// Fixed-layout unmanaged read-only constant data descriptor.
/// Size = 16 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeDataDescriptor
{
    public const int OffsetPtr = 0;
    public const int OffsetByteLength = 8;
    public const int StructSize = 16;

    public byte* Ptr;        // +0  (8 bytes)
    public int ByteLength;   // +8  (4 bytes)
    public int Reserved;     // +12 (4 bytes)
}

/// <summary>
/// Fixed-layout unmanaged execution context passed as Arg0 (and pinned in CTX register) to every JIT'd function.
/// All field offsets are identical on Windows/Linux/macOS x64 and ARM64 (and 8-byte aligned on both 64-bit and wasm32).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeExecContext
{
    public const int OffsetFuel = 0;
    public const int OffsetTrapCode = 8;
    public const int OffsetRecursionDepth = 12;
    public const int OffsetMaxRecursionDepth = 16;
    public const int OffsetBufferCount = 20;
    public const int OffsetBuffers = 24;
    public const int OffsetDataCount = 32;
    public const int OffsetHelperCount = 36;
    public const int OffsetData = 40;
    public const int OffsetBuiltInHelpers = 48;
    public const int OffsetLocalFunctions = 56;
    public const int OffsetManagedStateHandle = 64;
    public const int OffsetUserHelpers = 72;
    public const int OffsetExtraArgs = 80;
    public const int OffsetReturnObjectSlot = 112;

    public long Fuel;                         // +0  (8 bytes)
    public int TrapCode;                      // +8  (4 bytes)
    public int RecursionDepth;                // +12 (4 bytes)
    public int MaxRecursionDepth;             // +16 (4 bytes)
    public int BufferCount;                   // +20 (4 bytes)
    public NativeBufferDescriptor* Buffers;   // +24 (8 bytes on 64-bit, 4 on wasm32)
    public int DataCount;                     // +32 (4 bytes)
    public int HelperCount;                   // +36 (4 bytes)
    public NativeDataDescriptor* Data;        // +40 (8 bytes on 64-bit, 4 on wasm32)
    public nint* BuiltInHelpers;              // +48 (8 bytes on 64-bit, 4 on wasm32)
    public nint* LocalFunctions;              // +56 (8 bytes on 64-bit, 4 on wasm32)
    public nint ManagedStateHandle;           // +64 (8 bytes on 64-bit, 4 on wasm32)
    public nint* UserHelpers;                 // +72 (8 bytes on 64-bit, +52 / 4 bytes on wasm32)
    public long ExtraArg4;                    // +80 (8 bytes on 64-bit, +56 on wasm32)
    public long ExtraArg5;                    // +88
    public long ExtraArg6;                    // +96
    public long ExtraArg7;                    // +104
    public void* ReturnObjectSlot;            // +112 (8 bytes on 64-bit, +88 / 4 bytes on wasm32)
}

/// <summary>
/// Indices into NativeExecContext.BuiltInHelpers (every built-in helper takes &lt;= 4 integer/ptr args
/// so all arguments pass strictly in registers on Win64, SysV x64, and AAPCS64 ARM64).
/// </summary>
internal static class BuiltInHelperIndex
{
    public const int DispatchUserHelper = 0;  // (ctx, helperId, long* argsPtr, argCount) -> long
    public const int MatchBytes = 1;          // (ctx, packedBufDataIds, packedOffsets, byteLen) -> long (0/1)
    public const int FindCharU16 = 2;         // (ctx, bufId, startCharIdx, targetChar) -> long (idx or -1)
    public const int FindCharRangeU16 = 3;    // (ctx, bufId, startCharIdx, packedLoHi) -> long
    public const int FindCharBitmapU16 = 4;   // (ctx, bufId, startCharIdx, dataId) -> long
    public const int SkipCharRangeU16 = 5;    // (ctx, bufId, startCharIdx, packedLoHi) -> long
    public const int SkipCharBitmapU16 = 6;   // (ctx, bufId, startCharIdx, dataId) -> long
    public const int FindByteU8 = 7;          // (ctx, bufId, startByteIdx, targetByte) -> long
    public const int FloorF64 = 8;            // (ctx, doubleBits, 0, 0) -> doubleBits
    public const int CeilF64 = 9;             // (ctx, doubleBits, 0, 0) -> doubleBits
    public const int CopyDataToBuf = 10;      // (ctx, packedBufDataIds, packedOffsets, byteLen) -> 0 (traps on error)
    public const int FloorF32 = 11;           // (ctx, floatBits, 0, 0) -> floatBits
    public const int CeilF32 = 12;            // (ctx, floatBits, 0, 0) -> floatBits
    public const int WriteBarrierObj = 13;    // (ref object? slot, object? value) -> void (direct cooperative GC write barrier)
    public const int WriteBarrierArrayElem = 14; // (ctx, arrayObj, slotAddr, valueObj) -> 0 (checks array covariance + tail-jumps to WriteBarrierObj)
    public const int Count = 15;
}

/// <summary>
/// Managed host context passed to user-registered C# helper delegates.
/// Provides safe access to the <see cref="HandleTable"/>, immutable <see cref="ModuleState"/>, and per-call <see cref="CallState"/>
/// without exposing raw pointers or requiring per-call <see cref="GCHandle"/> allocations.
/// </summary>
public sealed class ExecutionHost
{
    [ThreadStatic]
    private static ExecutionHost? t_current;

    private HandleTable? _handles;
    private ExecutionHost? _previous;
    private bool _inUse;

    /// <summary>
    /// Gets the generational <see cref="HandleTable"/> associated with the active invocation,
    /// lazily creating one if none was supplied by the caller.
    /// </summary>
    public HandleTable Handles => _handles ??= new HandleTable();

    /// <summary>
    /// Gets the immutable per-module state supplied via <see cref="CompilationOptions.ModuleState"/> when the active module was compiled.
    /// </summary>
    public object? ModuleState { get; internal set; }

    /// <summary>
    /// Gets the per-invocation state supplied to <c>Invoke*</c> or <c>CreateSession</c> for the active call.
    /// </summary>
    public object? CallState { get; internal set; }

    internal Exception? CapturedException { get; set; }
    internal HostHelperRegistry? Registry { get; private set; }
    internal HandleTable? RawHandles => _handles;
    internal bool IsInUse => _inUse;

    internal static ExecutionHost? Current => t_current;

    private ExecutionHost(HandleTable? handles, HostHelperRegistry? registry, object? moduleState, object? callState)
    {
        _handles = handles;
        Registry = registry;
        ModuleState = moduleState;
        CallState = callState;
    }

    internal static ExecutionHost Acquire(
        HandleTable? handles,
        HostHelperRegistry? registry,
        object? moduleState,
        object? callState,
        out bool wasReused)
    {
        var existing = t_current;
        if (existing is not null && !existing._inUse)
        {
            existing._handles = handles;
            existing.Registry = registry;
            existing.ModuleState = moduleState;
            existing.CallState = callState;
            existing.CapturedException = null;
            existing._inUse = true;
            wasReused = true;
            return existing;
        }

        // First call on this thread, or nested/re-entrant call from inside a host helper
        var host = new ExecutionHost(handles, registry, moduleState, callState)
        {
            _inUse = true,
            _previous = existing,
        };
        t_current = host;
        wasReused = false;
        return host;
    }

    internal void Release(bool wasReused)
    {
        CapturedException = null;
        _handles = null;
        Registry = null;
        ModuleState = null;
        CallState = null;
        _inUse = false;

        if (!wasReused && _previous is not null)
        {
            t_current = _previous;
            _previous = null;
        }
    }
}
