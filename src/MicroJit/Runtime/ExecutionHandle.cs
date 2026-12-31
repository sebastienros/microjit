using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using MicroJit.Backends;
using MicroJit.Ir;

namespace MicroJit.Runtime;

#if NET8_0_OR_GREATER
/// <summary>
/// Asymmetric reader-writer execution guard for one-shot <see cref="CompiledModule"/> invocations.
/// </summary>
/// <remarks>
/// Readers publish their active <see cref="CompiledModule"/> reference into a per-thread slot using plain
/// <see cref="Volatile.Write{T}(ref T, T)"/> with zero atomic instructions. When a module is disposed and its
/// explicit ref-count reaches zero, reclamation executes a single <see cref="Interlocked.MemoryBarrierProcessWide"/>
/// and scans the slot array before unmapping executable memory.
/// </remarks>
internal static class FastExecutionGuard
{
    internal sealed class Slot
    {
        public CompiledModule? ActiveModule;
        public readonly int Index;

        public Slot(int index) => Index = index;
    }

    private sealed class ThreadRegistration
    {
        private readonly Slot _slot;

        public ThreadRegistration(Slot slot) => _slot = slot;

        ~ThreadRegistration()
        {
            Volatile.Write(ref _slot.ActiveModule, null);
            ReleaseSlot(_slot);
        }
    }

    private static readonly object s_lock = new();
    private static Slot?[] s_slots = new Slot?[64];
    private static int s_highWater;
    private static readonly Stack<Slot> s_freeSlots = new();

    // Isolated TLS holder without a static constructor so RyuJIT can access t_slot without cctor checks.
    private static class Tls
    {
        [ThreadStatic]
        public static Slot? Current;

        // Keeps the registration object rooted in TLS for the lifetime of the thread;
        // when the thread exits, GC runs its finalizer and recycles the slot.
        [ThreadStatic]
        public static ThreadRegistration? Registration;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Slot GetOrCreateThreadSlot()
        => Tls.Current ?? AllocateThreadSlot();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Slot AllocateThreadSlot()
    {
        Slot slot;
        lock (s_lock)
        {
            if (s_freeSlots.Count > 0)
            {
                slot = s_freeSlots.Pop();
            }
            else
            {
                int idx = s_highWater;
                var arr = s_slots;
                if (idx >= arr.Length)
                {
                    var grown = new Slot?[arr.Length * 2];
                    Array.Copy(arr, grown, arr.Length);
                    Volatile.Write(ref s_slots, grown);
                    arr = grown;
                }

                slot = new Slot(idx);
                Volatile.Write(ref arr[idx], slot);
                Volatile.Write(ref s_highWater, idx + 1);
            }
        }

        Tls.Current = slot;
        Tls.Registration = new ThreadRegistration(slot);
        return slot;
    }

    private static void ReleaseSlot(Slot slot)
    {
        lock (s_lock)
        {
            s_freeSlots.Push(slot);
        }
    }

    public static bool IsModuleActiveOnAnyThread(CompiledModule module)
    {
        int count = Volatile.Read(ref s_highWater);
        var arr = Volatile.Read(ref s_slots);
        int limit = Math.Min(count, arr.Length);
        for (int i = 0; i < limit; i++)
        {
            var slot = Volatile.Read(ref arr[i]);
            if (slot is not null && ReferenceEquals(Volatile.Read(ref slot.ActiveModule), module))
                return true;
        }

        return false;
    }

    public static int CountActiveThreads(CompiledModule module)
    {
        int count = Volatile.Read(ref s_highWater);
        var arr = Volatile.Read(ref s_slots);
        int limit = Math.Min(count, arr.Length);
        int active = 0;
        for (int i = 0; i < limit; i++)
        {
            var slot = Volatile.Read(ref arr[i]);
            if (slot is not null && ReferenceEquals(Volatile.Read(ref slot.ActiveModule), module))
                active++;
        }

        return active;
    }
}
#endif

/// <summary>
/// Heap-storable, disposable execution handle holding a single <see cref="CompiledModule"/> ref-count lease across
/// repeated invocations for stateful <see cref="IDisposable"/> callers that cannot store a <c>ref struct</c>
/// <see cref="ExecutionSession"/>.
/// </summary>
/// <remarks>
/// <para>
/// Like <see cref="ExecutionSession"/>, an <see cref="ExecutionHandle"/> amortizes ref-count lease acquisition and
/// pre-resolves native function pointers, call flags, and execution options for zero-atomic per-call dispatch.
/// Unlike <see cref="ExecutionSession"/>, it can be stored as a field on reusable stateful workspaces, scanners, or
/// engine instances.
/// </para>
/// <para>
/// Each invocation constructs its <see cref="NativeExecContext"/> on the calling thread's stack, making concurrent
/// invocations on an open handle safe as long as <see cref="Dispose"/>, <see cref="SetOptions"/>, and
/// <see cref="SetCallState"/> are not called concurrently with active invocations. Always call <see cref="Dispose"/>
/// when done so the underlying <see cref="CompiledModule"/> can reclaim its executable memory promptly.
/// </para>
/// </remarks>
/// <example>
/// <code language="csharp">
/// using var module = JitCompiler.Compile(irModule);
/// using var handle = module.CreateHandle("match_at", new ExecutionOptions { SuppressGcTransition = true });
/// int result = (int)handle.InvokeWithReadOnlyChars("hello world", 0);
/// </code>
/// </example>
public sealed unsafe partial class ExecutionHandle : IDisposable
{
    private readonly CompiledModule _module;
    private readonly int _funcIndex;
    private readonly bool _requiresObjectInvocation;
    private readonly int _dataCount;
    private readonly NativeDataDescriptor* _nativeDataDescriptors;
    private readonly nint* _builtInHelpers;
    private readonly nint* _localFunctions;
    private readonly FunctionCallFlags _callFlags;
    private readonly bool _needsHost;
    private readonly HostHelperRegistry? _helpers;
    private readonly object? _moduleState;

    private nint _fnPtr;
    private nint _directPtr;
    private DirectAbiKind _directKind;
    private nint _batchSimdPtr;
    private long _defaultFuel;
    private int _maxRecursionDepth;
    private bool _explicitSuppressGc;
    private bool _alwaysSuppressGc;
    private bool _autoSuppressSmallBuffer;
    private HandleTable? _handles;
    private object? _callState;
#if NET8_0_OR_GREATER
    private TieringController? _tiering;
#endif
    private int _disposed;

    internal ExecutionHandle(
        CompiledModule module,
        int funcIndex,
        nint fnPtr,
        nint directPtr,
        DirectAbiKind directKind,
        nint batchSimdPtr,
        FunctionCallFlags callFlags,
        bool needsHost,
        ExecutionOptions options,
        int dataCount,
        NativeDataDescriptor* nativeDataDescriptors,
        nint* builtInHelpers,
        nint* localFunctions,
        HostHelperRegistry? helpers,
        HandleTable? handles,
        object? moduleState,
        object? callState
#if NET8_0_OR_GREATER
        , TieringController? tiering = null
#endif
        )
    {
        _module = module;
        _funcIndex = funcIndex;
        _requiresObjectInvocation = module.UsesDirectObjectAbi(funcIndex);
        _fnPtr = fnPtr;
        _directPtr = directPtr;
        _directKind = directKind;
        _batchSimdPtr = batchSimdPtr;
        _callFlags = callFlags;
        _needsHost = needsHost;
        _dataCount = dataCount;
        _nativeDataDescriptors = nativeDataDescriptors;
        _builtInHelpers = builtInHelpers;
        _localFunctions = localFunctions;
        _helpers = helpers;
        _handles = handles;
        _moduleState = moduleState;
        _callState = callState;
#if NET8_0_OR_GREATER
        _tiering = tiering;
#endif
        ApplyOptions(options);
    }

    /// <summary>
    /// Gets a value indicating whether this handle's function currently has a compiled native SIMD vectorized batch kernel
    /// used by <c>InvokeBatch</c>. When <see cref="OptimizationOptions.BatchSimd"/> is <see cref="BatchSimdMode.Lazy"/>,
    /// this becomes <see langword="true"/> on the first <c>InvokeBatch</c> call.
    /// </summary>
    public bool HasSimdBatchKernel => Volatile.Read(ref _batchSimdPtr) != IntPtr.Zero || _module.HasBatchSimdFastPath(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether this handle's function has a compiled native SIMD batch kernel or is eligible
    /// to lazily compile one on the first <c>InvokeBatch</c> call.
    /// </summary>
    public bool CanCompileSimdBatchKernel => _module.CanCompileBatchSimd(_funcIndex);

    /// <summary>
    /// Gets the current <see cref="OptimizationLevel"/> of this handle's function.
    /// </summary>
    public OptimizationLevel CurrentOptimizationLevel => _module.GetCurrentOptimizationLevel(_funcIndex);

    /// <summary>
    /// Gets a value indicating whether <see cref="Dispose"/> has been called on this handle.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Updates the execution options (fuel budget, recursion depth, and GC transition suppression policy)
    /// used for subsequent invocations on this handle.
    /// </summary>
    /// <param name="options">The new <see cref="ExecutionOptions"/>.</param>
    public void SetOptions(ExecutionOptions options)
    {
        if (_disposed != 0) ThrowDisposed();
        ApplyOptions(options);
    }

    /// <summary>
    /// Updates the per-call state exposed to host helpers via <see cref="ExecutionHost.CallState"/> for subsequent invocations
    /// on this handle.
    /// </summary>
    /// <param name="callState">The new per-call state object, or <see langword="null"/> to clear it.</param>
    public void SetCallState(object? callState) => _callState = callState;

    private void ApplyOptions(ExecutionOptions options)
    {
        _defaultFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
        _maxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256;
        _explicitSuppressGc = options.SuppressGcTransition;
        CompiledModule.ComputeSuppressFlags(
            _callFlags,
            _explicitSuppressGc,
            _defaultFuel,
            out _alwaysSuppressGc,
            out _autoSuppressSmallBuffer);
    }

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long InvokeCore(NativeBufferDescriptor* buffers, int bufferCount, long arg0, long arg1, long arg2, long arg3)
    {
        if (_disposed != 0) ThrowDisposed();
        if (_requiresObjectInvocation) CompiledModule.ThrowRequiresObjectInvocation();

#if NET8_0_OR_GREATER
        if (_tiering is not null)
            return InvokeCoreTiered(buffers, bufferCount, arg0, arg1, arg2, arg3, 0, 0, 0, 0);

        if (_directPtr != 0)
            return CompiledModule.InvokeDirectAsRaw(_directKind, _directPtr, arg0, arg1, arg2, arg3);

        if (!_needsHost)
        {
            NativeExecContext ctx;
            ctx.Fuel = _defaultFuel;
            ctx.TrapCode = 0;
            ctx.BufferCount = bufferCount;
            ctx.Buffers = buffers;
            ctx.DataCount = _dataCount;
            ctx.Data = _nativeDataDescriptors;
            ctx.BuiltInHelpers = _builtInHelpers;

            if ((_callFlags & FunctionCallFlags.NeedsRecursionGuard) != 0)
            {
                ctx.RecursionDepth = 0;
                ctx.MaxRecursionDepth = _maxRecursionDepth;
                ctx.LocalFunctions = _localFunctions;
            }

            if ((_callFlags & FunctionCallFlags.UsesExtraArgs) != 0)
            {
                ctx.ExtraArg4 = 0;
                ctx.ExtraArg5 = 0;
                ctx.ExtraArg6 = 0;
                ctx.ExtraArg7 = 0;
            }

            bool suppressGc = _alwaysSuppressGc
                || (_autoSuppressSmallBuffer && CompiledModule.ShouldSuppressSmallBufferScan(_callFlags, _defaultFuel, buffers, bufferCount));

            long fastResult = suppressGc
                ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(&ctx, arg0, arg1, arg2, arg3)
                : CompiledModule.InvokeStandardWithGcTransition(_fnPtr, &ctx, arg0, arg1, arg2, arg3);

            if (ctx.TrapCode != 0)
                ThrowTrap(ctx.TrapCode, hostException: null);

            return fastResult;
        }
#endif

        return InvokeWithHost(buffers, bufferCount, arg0, arg1, arg2, arg3, 0, 0, 0, 0);
    }

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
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
        if (_disposed != 0) ThrowDisposed();
        if (_requiresObjectInvocation) CompiledModule.ThrowRequiresObjectInvocation();

#if NET8_0_OR_GREATER
        if (_tiering is not null)
            return InvokeCoreTiered(buffers, bufferCount, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7);

        if (_directPtr != 0)
            return CompiledModule.InvokeDirectAsRaw(_directKind, _directPtr, arg0, arg1, arg2, arg3);

        if (!_needsHost)
        {
            NativeExecContext ctx;
            ctx.Fuel = _defaultFuel;
            ctx.TrapCode = 0;
            ctx.BufferCount = bufferCount;
            ctx.Buffers = buffers;
            ctx.DataCount = _dataCount;
            ctx.Data = _nativeDataDescriptors;
            ctx.BuiltInHelpers = _builtInHelpers;
            ctx.ExtraArg4 = arg4;
            ctx.ExtraArg5 = arg5;
            ctx.ExtraArg6 = arg6;
            ctx.ExtraArg7 = arg7;

            if ((_callFlags & FunctionCallFlags.NeedsRecursionGuard) != 0)
            {
                ctx.RecursionDepth = 0;
                ctx.MaxRecursionDepth = _maxRecursionDepth;
                ctx.LocalFunctions = _localFunctions;
            }

            bool suppressGc = _alwaysSuppressGc
                || (_autoSuppressSmallBuffer && CompiledModule.ShouldSuppressSmallBufferScan(_callFlags, _defaultFuel, buffers, bufferCount));

            long fastResult = suppressGc
                ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(&ctx, arg0, arg1, arg2, arg3)
                : CompiledModule.InvokeStandardWithGcTransition(_fnPtr, &ctx, arg0, arg1, arg2, arg3);

            if (ctx.TrapCode != 0)
                ThrowTrap(ctx.TrapCode, hostException: null);

            return fastResult;
        }
#endif

        return InvokeWithHost(buffers, bufferCount, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeCoreTiered(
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
        var tiering = _tiering!;
        var slot = tiering.GetSlot(_funcIndex);
        if (slot.DirectPtr != 0)
        {
            long directResult = CompiledModule.InvokeDirectAsRaw(slot.DirectKind, slot.DirectPtr, arg0, arg1, arg2, arg3);
            if (slot.NeedsTierPoll)
                tiering.PollAfterNativeCall(_funcIndex, slot);
            return directResult;
        }

        bool needsHost = (_module.HasManagedHelpers && (slot.CallFlags & FunctionCallFlags.NoManagedCallbacks) == 0)
            || slot.IsInterpreted
            || slot.StdPtr == 0;

        if (!needsHost)
        {
            NativeExecContext ctx;
            ctx.Fuel = _defaultFuel;
            ctx.TrapCode = 0;
            ctx.BufferCount = bufferCount;
            ctx.Buffers = buffers;
            ctx.DataCount = _dataCount;
            ctx.Data = _nativeDataDescriptors;
            ctx.BuiltInHelpers = _builtInHelpers;
            ctx.LocalFunctions = _localFunctions;
            ctx.ExtraArg4 = arg4;
            ctx.ExtraArg5 = arg5;
            ctx.ExtraArg6 = arg6;
            ctx.ExtraArg7 = arg7;

            if ((slot.CallFlags & FunctionCallFlags.NeedsRecursionGuard) != 0)
            {
                ctx.RecursionDepth = 0;
                ctx.MaxRecursionDepth = _maxRecursionDepth;
            }

            bool suppressGc = CompiledModule.ShouldSuppressGcTransition(
                slot.CallFlags, _explicitSuppressGc, _defaultFuel, buffers, bufferCount);

            long fastResult = suppressGc
                ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)slot.StdPtr)(&ctx, arg0, arg1, arg2, arg3)
                : CompiledModule.InvokeStandardWithGcTransition(slot.StdPtr, &ctx, arg0, arg1, arg2, arg3);

            if (ctx.TrapCode != 0)
                ThrowTrap(ctx.TrapCode, hostException: null);

            if (slot.NeedsTierPoll)
                tiering.PollAfterNativeCall(_funcIndex, slot);

            return fastResult;
        }

        return InvokeWithHostTiered(tiering, slot, buffers, bufferCount, arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeWithHostTiered(
        TieringController tiering,
        FunctionDispatchSlot slot,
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
        var host = ExecutionHost.Acquire(_handles, _helpers, _moduleState, _callState, out bool wasReused);
        Exception? hostException = null;
        long result;
        int trapCode;
        bool ranInterpreted = false;

        var ctx = new NativeExecContext
        {
            Fuel = _defaultFuel,
            TrapCode = 0,
            RecursionDepth = 0,
            MaxRecursionDepth = _maxRecursionDepth,
            BufferCount = bufferCount,
            Buffers = buffers,
            DataCount = _dataCount,
            HelperCount = _helpers?.Count ?? 0,
            Data = _nativeDataDescriptors,
            BuiltInHelpers = _builtInHelpers,
            LocalFunctions = _localFunctions,
            ManagedStateHandle = 0,
            ExtraArg4 = arg4,
            ExtraArg5 = arg5,
            ExtraArg6 = arg6,
            ExtraArg7 = arg7,
        };

        try
        {
            if (!slot.IsInterpreted && slot.StdPtr != 0)
            {
                bool suppressGc = CompiledModule.ShouldSuppressGcTransition(
                    slot.CallFlags, _explicitSuppressGc, _defaultFuel, buffers, bufferCount);
                result = suppressGc
                    ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)slot.StdPtr)(&ctx, arg0, arg1, arg2, arg3)
                    : CompiledModule.InvokeStandardWithGcTransition(slot.StdPtr, &ctx, arg0, arg1, arg2, arg3);
            }
            else if (MicroJitFeatureSwitches.IsInterpreterEnabled)
            {
                ranInterpreted = true;
                result = IrInterpreter.Execute(slot.InterpretedIr ?? _module.ExecIrModule, _funcIndex, &ctx, host, arg0, arg1, arg2, arg3);
            }
            else
            {
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            }

            trapCode = ctx.TrapCode;
            if (trapCode != 0 && (TrapKind)trapCode == TrapKind.HostException)
                hostException = host.CapturedException;
        }
        finally
        {
            if (_handles is null)
                _handles = host.RawHandles;
            host.Release(wasReused);
        }

        if (trapCode != 0)
            ThrowTrap(trapCode, hostException);

        if (ranInterpreted)
            tiering.OnInterpretedCallCompleted(_funcIndex);
        else if (slot.NeedsTierPoll)
            tiering.PollAfterNativeCall(_funcIndex, slot);

        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeScalar64Tiered(long arg0, long arg1, long arg2, long arg3)
    {
        if (_disposed != 0) ThrowDisposed();
        var tiering = _tiering!;
        var slot = tiering.GetSlot(_funcIndex);
        if (slot.DirectKind == DirectAbiKind.Scalar64 && slot.DirectPtr != 0)
        {
            long res = ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)slot.DirectPtr)(arg0, arg1, arg2, arg3);
            if (slot.NeedsTierPoll)
                tiering.PollAfterNativeCall(_funcIndex, slot);
            return res;
        }
        return InvokeCoreTiered(null, 0, arg0, arg1, arg2, arg3, 0, 0, 0, 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeF64Tiered(double arg0, double arg1, double arg2, double arg3)
    {
        if (_disposed != 0) ThrowDisposed();
        var tiering = _tiering!;
        var slot = tiering.GetSlot(_funcIndex);
        if (slot.DirectKind == DirectAbiKind.F64 && slot.DirectPtr != 0)
        {
            double res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)slot.DirectPtr)(arg0, arg1, arg2, arg3);
            if (slot.NeedsTierPoll)
                tiering.PollAfterNativeCall(_funcIndex, slot);
            return res;
        }
        long bits = InvokeCoreTiered(
            null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3),
            0, 0, 0, 0);
        return BitConverter.Int64BitsToDouble(bits);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int InvokeF64PredicateTiered(double arg0, double arg1, double arg2, double arg3)
    {
        if (_disposed != 0) ThrowDisposed();
        var tiering = _tiering!;
        var slot = tiering.GetSlot(_funcIndex);
        if (slot.DirectKind == DirectAbiKind.F64Predicate && slot.DirectPtr != 0)
        {
            int res = ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)slot.DirectPtr)(arg0, arg1, arg2, arg3);
            if (slot.NeedsTierPoll)
                tiering.PollAfterNativeCall(_funcIndex, slot);
            return res;
        }
        return (int)InvokeCoreTiered(
            null, 0,
            BitConverter.DoubleToInt64Bits(arg0),
            BitConverter.DoubleToInt64Bits(arg1),
            BitConverter.DoubleToInt64Bits(arg2),
            BitConverter.DoubleToInt64Bits(arg3),
            0, 0, 0, 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float InvokeF32Tiered(float arg0, float arg1, float arg2, float arg3)
    {
        if (_disposed != 0) ThrowDisposed();
        var tiering = _tiering!;
        var slot = tiering.GetSlot(_funcIndex);
        if (slot.DirectKind == DirectAbiKind.F32 && slot.DirectPtr != 0)
        {
            float res = ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)slot.DirectPtr)(arg0, arg1, arg2, arg3);
            if (slot.NeedsTierPoll)
                tiering.PollAfterNativeCall(_funcIndex, slot);
            return res;
        }
        long bits = InvokeCoreTiered(
            null, 0,
            (uint)BitConverter.SingleToInt32Bits(arg0),
            (uint)BitConverter.SingleToInt32Bits(arg1),
            (uint)BitConverter.SingleToInt32Bits(arg2),
            (uint)BitConverter.SingleToInt32Bits(arg3),
            0, 0, 0, 0);
        return BitConverter.Int32BitsToSingle((int)bits);
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeWithHost(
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
        var host = ExecutionHost.Acquire(_handles, _helpers, _moduleState, _callState, out bool wasReused);
        Exception? hostException = null;
        long result;
        int trapCode;

        var ctx = new NativeExecContext
        {
            Fuel = _defaultFuel,
            TrapCode = 0,
            RecursionDepth = 0,
            MaxRecursionDepth = _maxRecursionDepth,
            BufferCount = bufferCount,
            Buffers = buffers,
            DataCount = _dataCount,
            HelperCount = _helpers?.Count ?? 0,
            Data = _nativeDataDescriptors,
            BuiltInHelpers = _builtInHelpers,
            LocalFunctions = _localFunctions,
            ManagedStateHandle = 0,
            ExtraArg4 = arg4,
            ExtraArg5 = arg5,
            ExtraArg6 = arg6,
            ExtraArg7 = arg7,
        };

        try
        {
#if NET8_0_OR_GREATER
            if (_fnPtr != 0)
            {
                bool suppressGc = _alwaysSuppressGc
                    || (_autoSuppressSmallBuffer && CompiledModule.ShouldSuppressSmallBufferScan(_callFlags, _defaultFuel, buffers, bufferCount));
                result = suppressGc
                    ? ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(&ctx, arg0, arg1, arg2, arg3)
                    : CompiledModule.InvokeStandardWithGcTransition(_fnPtr, &ctx, arg0, arg1, arg2, arg3);
            }
            else if (MicroJitFeatureSwitches.IsInterpreterEnabled)
            {
                result = IrInterpreter.Execute(_module.ExecIrModule, _funcIndex, &ctx, host, arg0, arg1, arg2, arg3);
            }
            else
            {
                throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();
            }
#else
            result = IrInterpreter.Execute(_module.ExecIrModule, _funcIndex, &ctx, host, arg0, arg1, arg2, arg3);
#endif

            trapCode = ctx.TrapCode;
            if (trapCode != 0 && (TrapKind)trapCode == TrapKind.HostException)
                hostException = host.CapturedException;
        }
        finally
        {
            if (_handles is null)
                _handles = host.RawHandles;
            host.Release(wasReused);
        }

        if (trapCode != 0)
            ThrowTrap(trapCode, hostException);

        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(ExecutionHandle));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTrap(int trapCode, Exception? hostException)
    {
        var trap = (TrapKind)trapCode;
        if (trap == TrapKind.HostException && hostException is not null)
            ExceptionDispatchInfo.Capture(hostException).Throw();
        throw new JitTrapException(trap);
    }

    /// <summary>
    /// Invokes the bound function with up to four integer arguments and returns its <see cref="int"/> (<see cref="IrType.I32"/>) result.
    /// </summary>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The 32-bit signed integer returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_tiering is not null)
            return (int)InvokeScalar64Tiered(arg0, arg1, arg2, arg3);
        if (_directKind == DirectAbiKind.Scalar64)
            return (int)((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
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
        if (_tiering is not null)
            return InvokeScalar64Tiered(arg0, arg1, arg2, arg3);
        if (_directKind == DirectAbiKind.Scalar64)
            return ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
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
        if (_tiering is not null)
            return InvokeF32Tiered(arg0, arg1, arg2, arg3);
        if (_directKind == DirectAbiKind.F32)
            return ((delegate* unmanaged[SuppressGCTransition]<float, float, float, float, float>)_directPtr)(arg0, arg1, arg2, arg3);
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
        if (_tiering is not null)
            return InvokeF64Tiered(arg0, arg1, arg2, arg3);
        if (_directKind == DirectAbiKind.F64)
            return ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, double>)_directPtr)(arg0, arg1, arg2, arg3);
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
        if (_tiering is not null)
            return InvokeF64PredicateTiered(arg0, arg1, arg2, arg3);
        if (_directKind == DirectAbiKind.F64Predicate)
            return ((delegate* unmanaged[SuppressGCTransition]<double, double, double, double, int>)_directPtr)(arg0, arg1, arg2, arg3);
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
    /// <param name="arg0">First raw 64-bit argument.</param>
    /// <param name="arg1">Second raw 64-bit argument.</param>
    /// <param name="arg2">Third raw 64-bit argument.</param>
    /// <param name="arg3">Fourth raw 64-bit argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeRaw(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
#if NET8_0_OR_GREATER
        if (_tiering is not null)
            return InvokeScalar64Tiered(arg0, arg1, arg2, arg3);
        if (_directKind == DirectAbiKind.Scalar64)
            return ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, long>)_directPtr)(arg0, arg1, arg2, arg3);
#endif
        return InvokeCore(null, 0, arg0, arg1, arg2, arg3);
    }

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
    public long InvokeRaw(ReadOnlySpan<long> args)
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
    public long InvokeWithReadOnlyChars(ReadOnlySpan<char> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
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
    public long InvokeWithReadOnlyBytes(ReadOnlySpan<byte> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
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
    public long InvokeWithBytes(Span<byte> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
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
    /// Invokes the bound function with a read-only <see cref="double"/> buffer bound to <c>BufferId(0)</c> and returns the raw 64-bit result.
    /// </summary>
    /// <param name="buf0">Read-only double span exposed as <c>BufferId(0)</c>.</param>
    /// <param name="arg0">First scalar argument.</param>
    /// <param name="arg1">Second scalar argument.</param>
    /// <param name="arg2">Third scalar argument.</param>
    /// <param name="arg3">Fourth scalar argument.</param>
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithDoubles(ReadOnlySpan<double> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (double* p0 = buf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = buf0.Length * sizeof(double);
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeCore(&desc, 1, arg0, arg1, arg2, arg3);
        }
    }

    /// <summary>
    /// Invokes a function returning <see cref="IrType.F64"/> with a read-only <see cref="double"/> buffer bound to <c>BufferId(0)</c>.
    /// </summary>
    /// <param name="buf0">Read-only double span exposed as <c>BufferId(0)</c>.</param>
    /// <returns>The IEEE-754 double-precision result returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithDoubles(ReadOnlySpan<double> buf0)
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
    /// <returns>The raw 64-bit value returned by the function.</returns>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithCharsReadAndWrite(ReadOnlySpan<char> readBuf0, Span<char> writeBuf1, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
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
    public long InvokeWithReadOnlySpan<T>(ReadOnlySpan<T> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(buf0);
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
    public long InvokeWithSpan<T>(Span<T> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(buf0);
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
    public long InvokeWithReadOnlyStruct<T>(in T value, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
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
    public long InvokeWithStruct<T>(ref T value, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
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
    public double InvokeF64WithReadOnlySpan<T>(ReadOnlySpan<T> buf0, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where T : unmanaged
        => BitConverter.Int64BitsToDouble(InvokeWithReadOnlySpan(buf0, arg0, arg1, arg2, arg3));

    /// <summary>
    /// Invokes a function returning <see cref="IrType.F64"/> with a single read-only unmanaged struct pinned to <c>BufferId(0)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithReadOnlyStruct<T>(in T value, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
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
    public long InvokeWithReadAndWriteSpans<TRead, TWrite>(ReadOnlySpan<TRead> readBuf0, Span<TWrite> writeBuf1, long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where TRead : unmanaged
        where TWrite : unmanaged
    {
        var readBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(readBuf0);
        var writeBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(writeBuf1);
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

    private void ValidateBatchSignature(IrType elementType, int columnCount)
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
            nint latest = _module.GetBatchSimdPointer(_funcIndex);
            if (latest != 0)
            {
                Volatile.Write(ref _batchSimdPtr, latest);
                return latest;
            }
        }
        nint ptr = Volatile.Read(ref _batchSimdPtr);
        if (ptr != 0)
            return ptr;
        if (_module.TryEnsureLazyBatchSimd(_funcIndex, out ptr))
            Volatile.Write(ref _batchSimdPtr, ptr);
        return ptr;
    }
#endif

    /// <summary>
    /// Evaluates a unary <see cref="IrType.F64"/> function across <paramref name="destination"/> elements of <paramref name="col0"/>,
    /// using the auto-vectorized AVX2/SSE2/NEON batch kernel when available or lazily compiled.
    /// </summary>
    /// <param name="col0">First input column span (length must be at least <c>destination.Length</c>).</param>
    /// <param name="destination">Output span receiving the evaluated results.</param>
    public void InvokeBatch(ReadOnlySpan<double> col0, Span<double> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, Span<double> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, ReadOnlySpan<double> col2, Span<double> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    public void InvokeBatch(ReadOnlySpan<double> col0, ReadOnlySpan<double> col1, ReadOnlySpan<double> col2, ReadOnlySpan<double> col3, Span<double> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    public void InvokeBatch(ReadOnlySpan<float> col0, Span<float> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, Span<float> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, ReadOnlySpan<float> col2, Span<float> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    public void InvokeBatch(ReadOnlySpan<float> col0, ReadOnlySpan<float> col1, ReadOnlySpan<float> col2, ReadOnlySpan<float> col3, Span<float> destination)
    {
        if (_disposed != 0) ThrowDisposed();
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
    /// Releases the <see cref="CompiledModule"/> ref-count lease held by this handle.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _directKind = DirectAbiKind.None;
        _directPtr = 0;
        _fnPtr = 0;
        _batchSimdPtr = 0;
#if NET8_0_OR_GREATER
        _tiering = null;
#endif
        _module.ReleaseExecution();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Safety net releasing the underlying <see cref="CompiledModule"/> ref-count lease if <see cref="Dispose"/> was not called.
    /// </summary>
    ~ExecutionHandle()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _directKind = DirectAbiKind.None;
            _directPtr = 0;
            _fnPtr = 0;
            _batchSimdPtr = 0;
#if NET8_0_OR_GREATER
            _tiering = null;
#endif
            _module.ReleaseExecution();
        }
    }
}
