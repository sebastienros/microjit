using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using MicroJit.Backends;
using MicroJit.Ir;

namespace MicroJit.Runtime;

public sealed unsafe partial class CompiledModule
{
    private static byte ComputeObjParamMask(IrFunctionSignature sig)
    {
        byte mask = 0;
        var ps = sig.Parameters;
        for (int p = 0; p < ps.Length; p++)
        {
            if (ps[p] == IrType.ObjPtr)
                mask |= (byte)(1 << p);
        }
        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte GetObjParamMask(int funcIndex) => _objParamMasks[funcIndex];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ReturnsObjPtr(int funcIndex) => _returnsObjPtr[funcIndex];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool UsesDirectObjectAbi(int funcIndex)
        => _objParamMasks[funcIndex] != 0 || _returnsObjPtr[funcIndex];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfRequiresObjectInvocation(int funcIndex)
    {
        if (_objParamMasks[funcIndex] != 0 || _returnsObjPtr[funcIndex])
            ThrowRequiresObjectInvocation();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowRequiresObjectInvocation()
        => throw new InvalidOperationException(
            "Functions with IrType.ObjPtr parameters or return type must be invoked through an object-aware Invoke*WithObject/InvokeObject overload to preserve GC safety and prevent raw pointer forgery.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ValidateObjectSignature(int funcIndex, byte providedObjMask, bool expectsObjReturn)
    {
        if (_objParamMasks[funcIndex] != providedObjMask || _returnsObjPtr[funcIndex] != expectsObjReturn)
            ThrowObjectSignatureMismatch(funcIndex, providedObjMask, expectsObjReturn);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowObjectSignatureMismatch(int funcIndex, byte providedObjMask, bool expectsObjReturn)
    {
        var sig = _functionSignatures[funcIndex];
        throw new InvalidOperationException(
            $"Object invocation signature mismatch for function '{_functionNames[funcIndex]}' ({sig}): " +
            $"function expects ObjPtr parameter mask 0x{_objParamMasks[funcIndex]:X2} (returnsObj={_returnsObjPtr[funcIndex]}), " +
            $"but caller supplied mask 0x{providedObjMask:X2} (expectsObjReturn={expectsObjReturn}).");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowInvalidObjectReturnType(object actual, Type expected)
        => throw new InvalidCastException(
            $"Compiled function returned managed object of type '{actual.GetType().Name}', expected '{expected.Name}'.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ToRawScalar<T>(T value)
    {
        if (typeof(T) == typeof(int)) return Unsafe.As<T, int>(ref value);
        if (typeof(T) == typeof(long)) return Unsafe.As<T, long>(ref value);
        if (typeof(T) == typeof(float)) { float f = Unsafe.As<T, float>(ref value); return (uint)Unsafe.As<float, int>(ref f); }
        if (typeof(T) == typeof(double)) { double d = Unsafe.As<T, double>(ref value); return Unsafe.As<double, long>(ref d); }
        if (typeof(T) == typeof(bool)) return Unsafe.As<T, bool>(ref value) ? 1L : 0L;
        throw new NotSupportedException($"CLR type '{typeof(T).Name}' is not a supported scalar type.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T FromRawScalar<T>(long raw)
    {
        if (typeof(T) == typeof(int)) { int v = (int)raw; return Unsafe.As<int, T>(ref v); }
        if (typeof(T) == typeof(long)) return Unsafe.As<long, T>(ref raw);
        if (typeof(T) == typeof(float)) { int bits = (int)raw; float v = Unsafe.As<int, float>(ref bits); return Unsafe.As<float, T>(ref v); }
        if (typeof(T) == typeof(double)) { double v = Unsafe.As<long, double>(ref raw); return Unsafe.As<double, T>(ref v); }
        if (typeof(T) == typeof(bool)) { bool v = raw != 0; return Unsafe.As<bool, T>(ref v); }
        throw new NotSupportedException($"CLR type '{typeof(T).Name}' is not a supported scalar type.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TResult UnmarshalDirectResult<TResult>(long raw, object? objRet)
    {
        if (!typeof(TResult).IsValueType)
        {
            if (objRet is null)
                return default!;
            if (objRet is TResult typed)
                return typed;
            ThrowInvalidObjectReturnType(objRet, typeof(TResult));
            return default!;
        }
        return FromRawScalar<TResult>(raw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TResult? CastObjectResult<TResult>(object? objRet)
        where TResult : class
    {
        if (objRet is null)
            return null;
        if (objRet is TResult typed)
            return typed;
        ThrowInvalidObjectReturnType(objRet, typeof(TResult));
        return null;
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetNativeObjectTarget(
        int funcIndex,
        out nint fnPtr,
        out FunctionCallFlags flags,
        out FunctionDispatchSlot? tierSlot)
    {
        if (_tiering is not null)
        {
            tierSlot = _tiering.GetSlot(funcIndex);
            if (!tierSlot.IsInterpreted && tierSlot.StdPtr != 0)
            {
                fnPtr = tierSlot.StdPtr;
                flags = tierSlot.CallFlags;
                return true;
            }
            fnPtr = 0;
            flags = tierSlot.CallFlags;
            return false;
        }

        tierSlot = null;
        if (_codeBlock is not null && _nativeFuncPointers is not null)
        {
            fnPtr = _nativeFuncPointers[funcIndex];
            if (fnPtr != 0)
            {
                flags = _funcCallFlags[funcIndex];
                return true;
            }
        }

        fnPtr = 0;
        flags = FunctionCallFlags.None;
        return false;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long ExecuteObjectNativeFast(
        int funcIndex,
        nint fnPtr,
        FunctionCallFlags flags,
        FunctionDispatchSlot? tierSlot,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        long arg4,
        long arg5,
        long arg6,
        long arg7,
        bool hasExtraArgs,
        in ExecutionOptions options,
        bool returnsObj,
        out object? objReturn)
    {
        long effectiveFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
        object? returnRoot = null;

        NativeExecContext ctx;
        ctx.Fuel = effectiveFuel;
        ctx.TrapCode = 0;
        ctx.BufferCount = bufferCount;
        ctx.Buffers = buffers;
        ctx.DataCount = _dataCount;
        ctx.Data = _nativeDataDescriptors;
        ctx.BuiltInHelpers = BuiltInRuntimeHelpers.NativeTablePtr;
        ctx.ReturnObjectSlot = returnsObj ? Unsafe.AsPointer(ref returnRoot) : null;

        if ((flags & FunctionCallFlags.NeedsRecursionGuard) != 0)
        {
            ctx.RecursionDepth = 0;
            ctx.MaxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256;
            ctx.LocalFunctions = _nativeFuncPointers;
        }

        if (hasExtraArgs || (flags & FunctionCallFlags.UsesExtraArgs) != 0)
        {
            ctx.ExtraArg4 = arg4;
            ctx.ExtraArg5 = arg5;
            ctx.ExtraArg6 = arg6;
            ctx.ExtraArg7 = arg7;
        }

        if (Volatile.Read(ref _fastGuardEnabled) == 0)
            EnableFastGuard();

        var guardSlot = FastExecutionGuard.GetOrCreateThreadSlot();
        long fastResult;
        if (guardSlot.ActiveModule is null)
        {
            Volatile.Write(ref guardSlot.ActiveModule, this);
            if (Volatile.Read(ref _state) > 0)
            {
                // Cooperative GC object execution MUST run under [SuppressGCTransition] so no GC compaction
                // can occur while pinned/derived managed object addresses live in native registers.
                fastResult = ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(
                    &ctx, arg0, arg1, arg2, arg3);
                Volatile.Write(ref guardSlot.ActiveModule, null);
                if (Volatile.Read(ref _state) < 0)
                    OnFastReaderExitedDisposed();
            }
            else
            {
                Volatile.Write(ref guardSlot.ActiveModule, null);
                OnFastReaderExitedDisposed();
                objReturn = null;
                ThrowModuleDisposed();
                return 0;
            }
        }
        else
        {
            fastResult = InvokeNativePtrReentrant(fnPtr, &ctx, arg0, arg1, arg2, arg3, suppressGc: true);
        }

        objReturn = returnsObj ? Volatile.Read(ref returnRoot) : null;

        if (ctx.TrapCode != 0)
            ThrowTrapCode(ctx.TrapCode);

        if (tierSlot is not null && tierSlot.NeedsTierPoll)
            _tiering!.PollAfterNativeCall(funcIndex, tierSlot);

        return fastResult;
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal long ExecuteObjectInterpreted(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        long arg4,
        long arg5,
        long arg6,
        long arg7,
        in InterpreterObjArgs8 objArgs,
        in ExecutionOptions options,
        out object? objReturn)
    {
        if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
            throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();

        using var lease = EnterExecution();
        var host = ExecutionHost.Acquire(null, _helpers, _moduleState, callState: null, out bool wasReused);
        TrapKind trap = TrapKind.None;
        Exception? hostException = null;
        long result;

        try
        {
            long effectiveFuel = options.Fuel > 0 ? options.Fuel : 1_000_000;
            var ctx = new NativeExecContext
            {
                Fuel = effectiveFuel,
                TrapCode = 0,
                RecursionDepth = 0,
                MaxRecursionDepth = options.MaxRecursionDepth > 0 ? options.MaxRecursionDepth : 256,
                BufferCount = bufferCount,
                Buffers = buffers,
                DataCount = _dataCount,
                HelperCount = _helpers?.Count ?? 0,
                Data = _nativeDataDescriptors,
                BuiltInHelpers = null,
                LocalFunctions = null,
                ManagedStateHandle = 0,
                ExtraArg4 = arg4,
                ExtraArg5 = arg5,
                ExtraArg6 = arg6,
                ExtraArg7 = arg7,
                ReturnObjectSlot = null,
            };

#if NET8_0_OR_GREATER
            result = IrInterpreter.Execute(ExecIrModule, funcIndex, &ctx, host, arg0, arg1, arg2, arg3, in objArgs, out objReturn, _typeProfiles, _typeProfileSiteCount, _deoptCounters);
#else
            result = IrInterpreter.Execute(ExecIrModule, funcIndex, &ctx, host, arg0, arg1, arg2, arg3, in objArgs, out objReturn);
#endif

            if (ctx.TrapCode != 0)
            {
                trap = (TrapKind)ctx.TrapCode;
                if (trap == TrapKind.HostException)
                    hostException = host.CapturedException;
            }
        }
        finally
        {
            host.Release(wasReused);
        }

        if (trap != TrapKind.None)
        {
            if (hostException is not null)
                ExceptionDispatchInfo.Capture(hostException).Throw();
            throw new JitTrapException(trap);
        }

#if NET8_0_OR_GREATER
        if (_tiering is not null)
            _tiering.OnInterpretedCallCompleted(funcIndex);
#endif

        return result;
    }

    // =========================================================================
    // Internal One-Shot Object Invocation Helpers (used by CompiledFunction)
    // =========================================================================

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long ExecuteWithObjectCore(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        object? obj0,
        long arg1,
        long arg2,
        long arg3,
        in ExecutionOptions options,
        bool expectsObjReturn,
        out object? objReturn)
    {
        ValidateObjectSignature(funcIndex, providedObjMask: 0b0001, expectsObjReturn);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(funcIndex, out nint fnPtr, out var flags, out var tierSlot))
        {
            fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(obj0))
            {
                long r0 = ClrObjectLayout.PinnedDataToObjPtr(p0);
                return ExecuteObjectNativeFast(
                    funcIndex, fnPtr, flags, tierSlot,
                    buffers, bufferCount,
                    r0, arg1, arg2, arg3, 0, 0, 0, 0,
                    hasExtraArgs: false, in options, expectsObjReturn, out objReturn);
            }
        }
#endif
        var objArgs = new InterpreterObjArgs8(obj0);
        return ExecuteObjectInterpreted(funcIndex, buffers, bufferCount, 0, arg1, arg2, arg3, 0, 0, 0, 0, in objArgs, in options, out objReturn);
    }

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long ExecuteWithObjectsCore(
        int funcIndex,
        NativeBufferDescriptor* buffers,
        int bufferCount,
        object? obj0,
        object? obj1,
        long arg2,
        long arg3,
        in ExecutionOptions options,
        bool expectsObjReturn,
        out object? objReturn)
    {
        ValidateObjectSignature(funcIndex, providedObjMask: 0b0011, expectsObjReturn);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(funcIndex, out nint fnPtr, out var flags, out var tierSlot))
        {
            fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(obj0))
            fixed (byte* p1 = &ClrObjectLayout.GetPinnableDataRef(obj1))
            {
                long r0 = ClrObjectLayout.PinnedDataToObjPtr(p0);
                long r1 = ClrObjectLayout.PinnedDataToObjPtr(p1);
                return ExecuteObjectNativeFast(
                    funcIndex, fnPtr, flags, tierSlot,
                    buffers, bufferCount,
                    r0, r1, arg2, arg3, 0, 0, 0, 0,
                    hasExtraArgs: false, in options, expectsObjReturn, out objReturn);
            }
        }
#endif
        var objArgs = new InterpreterObjArgs8(obj0, obj1);
        return ExecuteObjectInterpreted(funcIndex, buffers, bufferCount, 0, 0, arg2, arg3, 0, 0, 0, 0, in objArgs, in options, out objReturn);
    }

#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal object? ExecuteObjectReturnOnlyCore(
        int funcIndex,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        in ExecutionOptions options)
    {
        ValidateObjectSignature(funcIndex, providedObjMask: 0, expectsObjReturn: true);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(funcIndex, out nint fnPtr, out var flags, out var tierSlot))
        {
            ExecuteObjectNativeFast(
                funcIndex, fnPtr, flags, tierSlot,
                null, 0,
                arg0, arg1, arg2, arg3, 0, 0, 0, 0,
                hasExtraArgs: false, in options, returnsObj: true, out object? objReturn);
            return objReturn;
        }
#endif
        var objArgs = default(InterpreterObjArgs8);
        ExecuteObjectInterpreted(funcIndex, null, 0, arg0, arg1, arg2, arg3, 0, 0, 0, 0, in objArgs, in options, out object? interpReturn);
        return interpReturn;
    }

    // =========================================================================
    // Zero-Allocation JIT-Specialized Generic Invokers for JitExpression Delegates
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? ExtractObjectArg<T>(T value)
        => !typeof(T).IsValueType ? Unsafe.As<T, object?>(ref value) : null;

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EncodeNativeArg<T>(T value, byte* pinnedDataPtr)
        => !typeof(T).IsValueType ? ClrObjectLayout.PinnedDataToObjPtr(pinnedDataPtr) : ToRawScalar(value);
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EncodeInterpreterScalarArg<T>(T value)
        => !typeof(T).IsValueType ? 0L : ToRawScalar(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TResult ExecuteDirectObject0<TResult>(ExecutionOptions options)
    {
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(0, out nint fnPtr, out var flags, out var tierSlot))
        {
            long raw = ExecuteObjectNativeFast(
                0, fnPtr, flags, tierSlot,
                null, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                hasExtraArgs: false, in options, returnsObj: !typeof(TResult).IsValueType, out object? objRet);
            return UnmarshalDirectResult<TResult>(raw, objRet);
        }
#endif
        var objArgs = default(InterpreterObjArgs8);
        long iRaw = ExecuteObjectInterpreted(0, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, in objArgs, in options, out object? iObj);
        return UnmarshalDirectResult<TResult>(iRaw, iObj);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TResult ExecuteDirectObject<T1, TResult>(T1 a0, ExecutionOptions options)
    {
        object? o0 = ExtractObjectArg(a0);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(0, out nint fnPtr, out var flags, out var tierSlot))
        {
            fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(o0))
            {
                long r0 = EncodeNativeArg(a0, p0);
                long raw = ExecuteObjectNativeFast(
                    0, fnPtr, flags, tierSlot,
                    null, 0, r0, 0, 0, 0, 0, 0, 0, 0,
                    hasExtraArgs: false, in options, returnsObj: !typeof(TResult).IsValueType, out object? objRet);
                return UnmarshalDirectResult<TResult>(raw, objRet);
            }
        }
#endif
        var objArgs = new InterpreterObjArgs8(o0);
        long iRaw = ExecuteObjectInterpreted(
            0, null, 0,
            EncodeInterpreterScalarArg(a0), 0, 0, 0, 0, 0, 0, 0,
            in objArgs, in options, out object? iObj);
        return UnmarshalDirectResult<TResult>(iRaw, iObj);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TResult ExecuteDirectObject<T1, T2, TResult>(T1 a0, T2 a1, ExecutionOptions options)
    {
        object? o0 = ExtractObjectArg(a0);
        object? o1 = ExtractObjectArg(a1);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(0, out nint fnPtr, out var flags, out var tierSlot))
        {
            fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(o0))
            fixed (byte* p1 = &ClrObjectLayout.GetPinnableDataRef(o1))
            {
                long r0 = EncodeNativeArg(a0, p0);
                long r1 = EncodeNativeArg(a1, p1);
                long raw = ExecuteObjectNativeFast(
                    0, fnPtr, flags, tierSlot,
                    null, 0, r0, r1, 0, 0, 0, 0, 0, 0,
                    hasExtraArgs: false, in options, returnsObj: !typeof(TResult).IsValueType, out object? objRet);
                return UnmarshalDirectResult<TResult>(raw, objRet);
            }
        }
#endif
        var objArgs = new InterpreterObjArgs8(o0, o1);
        long iRaw = ExecuteObjectInterpreted(
            0, null, 0,
            EncodeInterpreterScalarArg(a0),
            EncodeInterpreterScalarArg(a1),
            0, 0, 0, 0, 0, 0,
            in objArgs, in options, out object? iObj);
        return UnmarshalDirectResult<TResult>(iRaw, iObj);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TResult ExecuteDirectObject<T1, T2, T3, TResult>(T1 a0, T2 a1, T3 a2, ExecutionOptions options)
    {
        object? o0 = ExtractObjectArg(a0);
        object? o1 = ExtractObjectArg(a1);
        object? o2 = ExtractObjectArg(a2);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(0, out nint fnPtr, out var flags, out var tierSlot))
        {
            fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(o0))
            fixed (byte* p1 = &ClrObjectLayout.GetPinnableDataRef(o1))
            fixed (byte* p2 = &ClrObjectLayout.GetPinnableDataRef(o2))
            {
                long r0 = EncodeNativeArg(a0, p0);
                long r1 = EncodeNativeArg(a1, p1);
                long r2 = EncodeNativeArg(a2, p2);
                long raw = ExecuteObjectNativeFast(
                    0, fnPtr, flags, tierSlot,
                    null, 0, r0, r1, r2, 0, 0, 0, 0, 0,
                    hasExtraArgs: false, in options, returnsObj: !typeof(TResult).IsValueType, out object? objRet);
                return UnmarshalDirectResult<TResult>(raw, objRet);
            }
        }
#endif
        var objArgs = new InterpreterObjArgs8(o0, o1, o2);
        long iRaw = ExecuteObjectInterpreted(
            0, null, 0,
            EncodeInterpreterScalarArg(a0),
            EncodeInterpreterScalarArg(a1),
            EncodeInterpreterScalarArg(a2),
            0, 0, 0, 0, 0,
            in objArgs, in options, out object? iObj);
        return UnmarshalDirectResult<TResult>(iRaw, iObj);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TResult ExecuteDirectObject<T1, T2, T3, T4, TResult>(T1 a0, T2 a1, T3 a2, T4 a3, ExecutionOptions options)
    {
        object? o0 = ExtractObjectArg(a0);
        object? o1 = ExtractObjectArg(a1);
        object? o2 = ExtractObjectArg(a2);
        object? o3 = ExtractObjectArg(a3);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(0, out nint fnPtr, out var flags, out var tierSlot))
        {
            fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(o0))
            fixed (byte* p1 = &ClrObjectLayout.GetPinnableDataRef(o1))
            fixed (byte* p2 = &ClrObjectLayout.GetPinnableDataRef(o2))
            fixed (byte* p3 = &ClrObjectLayout.GetPinnableDataRef(o3))
            {
                long r0 = EncodeNativeArg(a0, p0);
                long r1 = EncodeNativeArg(a1, p1);
                long r2 = EncodeNativeArg(a2, p2);
                long r3 = EncodeNativeArg(a3, p3);
                long raw = ExecuteObjectNativeFast(
                    0, fnPtr, flags, tierSlot,
                    null, 0, r0, r1, r2, r3, 0, 0, 0, 0,
                    hasExtraArgs: false, in options, returnsObj: !typeof(TResult).IsValueType, out object? objRet);
                return UnmarshalDirectResult<TResult>(raw, objRet);
            }
        }
#endif
        var objArgs = new InterpreterObjArgs8(o0, o1, o2, o3);
        long iRaw = ExecuteObjectInterpreted(
            0, null, 0,
            EncodeInterpreterScalarArg(a0),
            EncodeInterpreterScalarArg(a1),
            EncodeInterpreterScalarArg(a2),
            EncodeInterpreterScalarArg(a3),
            0, 0, 0, 0,
            in objArgs, in options, out object? iObj);
        return UnmarshalDirectResult<TResult>(iRaw, iObj);
    }

    internal TResult ExecuteDirectObject<T1, T2, T3, T4, T5, TResult>(T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, ExecutionOptions options)
        => ExecuteDirectObject8<T1, T2, T3, T4, T5, int, int, int, TResult>(a0, a1, a2, a3, a4, 0, 0, 0, options);

    internal TResult ExecuteDirectObject<T1, T2, T3, T4, T5, T6, TResult>(T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, T6 a5, ExecutionOptions options)
        => ExecuteDirectObject8<T1, T2, T3, T4, T5, T6, int, int, TResult>(a0, a1, a2, a3, a4, a5, 0, 0, options);

    internal TResult ExecuteDirectObject<T1, T2, T3, T4, T5, T6, T7, TResult>(T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, T6 a5, T7 a6, ExecutionOptions options)
        => ExecuteDirectObject8<T1, T2, T3, T4, T5, T6, T7, int, TResult>(a0, a1, a2, a3, a4, a5, a6, 0, options);

    internal TResult ExecuteDirectObject8<T1, T2, T3, T4, T5, T6, T7, T8, TResult>(
        T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, T6 a5, T7 a6, T8 a7, ExecutionOptions options)
    {
        object? o0 = ExtractObjectArg(a0);
        object? o1 = ExtractObjectArg(a1);
        object? o2 = ExtractObjectArg(a2);
        object? o3 = ExtractObjectArg(a3);
        object? o4 = ExtractObjectArg(a4);
        object? o5 = ExtractObjectArg(a5);
        object? o6 = ExtractObjectArg(a6);
        object? o7 = ExtractObjectArg(a7);
#if NET8_0_OR_GREATER
        if (TryGetNativeObjectTarget(0, out nint fnPtr, out var flags, out var tierSlot))
        {
            fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(o0))
            fixed (byte* p1 = &ClrObjectLayout.GetPinnableDataRef(o1))
            fixed (byte* p2 = &ClrObjectLayout.GetPinnableDataRef(o2))
            fixed (byte* p3 = &ClrObjectLayout.GetPinnableDataRef(o3))
            {
                long r0 = EncodeNativeArg(a0, p0);
                long r1 = EncodeNativeArg(a1, p1);
                long r2 = EncodeNativeArg(a2, p2);
                long r3 = EncodeNativeArg(a3, p3);
                return ExecuteDirectObject8Tail<T5, T6, T7, T8, TResult>(
                    fnPtr, flags, tierSlot, r0, r1, r2, r3,
                    a4, a5, a6, a7, o4, o5, o6, o7, in options);
            }
        }
#endif
        var objArgs = new InterpreterObjArgs8(o0, o1, o2, o3, o4, o5, o6, o7);
        long iRaw = ExecuteObjectInterpreted(
            0, null, 0,
            EncodeInterpreterScalarArg(a0),
            EncodeInterpreterScalarArg(a1),
            EncodeInterpreterScalarArg(a2),
            EncodeInterpreterScalarArg(a3),
            EncodeInterpreterScalarArg(a4),
            EncodeInterpreterScalarArg(a5),
            EncodeInterpreterScalarArg(a6),
            EncodeInterpreterScalarArg(a7),
            in objArgs, in options, out object? iObj);
        return UnmarshalDirectResult<TResult>(iRaw, iObj);
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TResult ExecuteDirectObject8Tail<T5, T6, T7, T8, TResult>(
        nint fnPtr,
        FunctionCallFlags flags,
        FunctionDispatchSlot? tierSlot,
        long r0, long r1, long r2, long r3,
        T5 a4, T6 a5, T7 a6, T8 a7,
        object? o4, object? o5, object? o6, object? o7,
        in ExecutionOptions options)
    {
        fixed (byte* p4 = &ClrObjectLayout.GetPinnableDataRef(o4))
        fixed (byte* p5 = &ClrObjectLayout.GetPinnableDataRef(o5))
        fixed (byte* p6 = &ClrObjectLayout.GetPinnableDataRef(o6))
        fixed (byte* p7 = &ClrObjectLayout.GetPinnableDataRef(o7))
        {
            long r4 = EncodeNativeArg(a4, p4);
            long r5 = EncodeNativeArg(a5, p5);
            long r6 = EncodeNativeArg(a6, p6);
            long r7 = EncodeNativeArg(a7, p7);
            long raw = ExecuteObjectNativeFast(
                0, fnPtr, flags, tierSlot,
                null, 0, r0, r1, r2, r3, r4, r5, r6, r7,
                hasExtraArgs: true, in options, returnsObj: !typeof(TResult).IsValueType, out object? objRet);
            return UnmarshalDirectResult<TResult>(raw, objRet);
        }
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExecuteDirectObjectAction<T1>(T1 a0, ExecutionOptions options)
        => _ = ExecuteDirectObject<T1, int>(a0, options);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExecuteDirectObjectAction<T1, T2>(T1 a0, T2 a1, ExecutionOptions options)
        => _ = ExecuteDirectObject<T1, T2, int>(a0, a1, options);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExecuteDirectObjectAction<T1, T2, T3>(T1 a0, T2 a1, T3 a2, ExecutionOptions options)
        => _ = ExecuteDirectObject<T1, T2, T3, int>(a0, a1, a2, options);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExecuteDirectObjectAction<T1, T2, T3, T4>(T1 a0, T2 a1, T3 a2, T4 a3, ExecutionOptions options)
        => _ = ExecuteDirectObject<T1, T2, T3, T4, int>(a0, a1, a2, a3, options);

    internal void ExecuteDirectObjectAction<T1, T2, T3, T4, T5>(T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, ExecutionOptions options)
        => _ = ExecuteDirectObject8<T1, T2, T3, T4, T5, int, int, int, int>(a0, a1, a2, a3, a4, 0, 0, 0, options);

    internal void ExecuteDirectObjectAction<T1, T2, T3, T4, T5, T6>(T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, T6 a5, ExecutionOptions options)
        => _ = ExecuteDirectObject8<T1, T2, T3, T4, T5, T6, int, int, int>(a0, a1, a2, a3, a4, a5, 0, 0, options);

    internal void ExecuteDirectObjectAction<T1, T2, T3, T4, T5, T6, T7>(T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, T6 a5, T7 a6, ExecutionOptions options)
        => _ = ExecuteDirectObject8<T1, T2, T3, T4, T5, T6, T7, int, int>(a0, a1, a2, a3, a4, a5, a6, 0, options);

    internal void ExecuteDirectObjectAction<T1, T2, T3, T4, T5, T6, T7, T8>(T1 a0, T2 a1, T3 a2, T4 a3, T5 a4, T6 a5, T7 a6, T8 a7, ExecutionOptions options)
        => _ = ExecuteDirectObject8<T1, T2, T3, T4, T5, T6, T7, T8, int>(a0, a1, a2, a3, a4, a5, a6, a7, options);
}

public unsafe ref partial struct ExecutionSession
{
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long InvokeObjectCore(
        NativeBufferDescriptor* buffers,
        int bufferCount,
        object? obj0,
        object? obj1,
        byte providedObjMask,
        long arg1Or0,
        long arg2,
        long arg3,
        bool expectsObjReturn,
        out object? objReturn)
    {
        if (_disposed) ThrowDisposed();
        _module.ValidateObjectSignature(_funcIndex, providedObjMask, expectsObjReturn);

#if NET8_0_OR_GREATER
        if (_tiering is not null)
            RefreshTierSlotIfNeeded();
#endif

        _ctx.Fuel = _defaultFuel;
        _ctx.TrapCode = 0;
        if ((_callFlags & FunctionCallFlags.NeedsRecursionGuard) != 0)
            _ctx.RecursionDepth = 0;
        _ctx.BufferCount = bufferCount;
        _ctx.Buffers = buffers;

        var pCtx = (NativeExecContext*)Unsafe.AsPointer(ref _ctx);
#if NET8_0_OR_GREATER
        if (!_needsHost && _fnPtr != 0)
        {
            object? returnRoot = null;
            _ctx.ReturnObjectSlot = expectsObjReturn ? Unsafe.AsPointer(ref returnRoot) : null;

            long fastResult;
            if (providedObjMask == 0b0001)
            {
                fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(obj0))
                {
                    long r0 = ClrObjectLayout.PinnedDataToObjPtr(p0);
                    fastResult = ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(
                        pCtx, r0, arg1Or0, arg2, arg3);
                }
            }
            else if (providedObjMask == 0b0011)
            {
                fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(obj0))
                fixed (byte* p1 = &ClrObjectLayout.GetPinnableDataRef(obj1))
                {
                    long r0 = ClrObjectLayout.PinnedDataToObjPtr(p0);
                    long r1 = ClrObjectLayout.PinnedDataToObjPtr(p1);
                    fastResult = ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(
                        pCtx, r0, r1, arg2, arg3);
                }
            }
            else
            {
                fastResult = ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)_fnPtr)(
                    pCtx, arg1Or0, arg2, arg3, 0);
            }

            objReturn = expectsObjReturn ? Volatile.Read(ref returnRoot) : null;
            if (_ctx.TrapCode != 0)
                ThrowTrap(hostException: null);
            if (_tiering is not null)
                PollTierAfterNativeCall();
            return fastResult;
        }
#endif

        return InvokeObjectInterpreted(pCtx, obj0, obj1, providedObjMask, arg1Or0, arg2, arg3, out objReturn);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeObjectInterpreted(
        NativeExecContext* pCtx,
        object? obj0,
        object? obj1,
        byte providedObjMask,
        long arg1Or0,
        long arg2,
        long arg3,
        out object? objReturn)
    {
        if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
            throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();

        var host = ExecutionHost.Acquire(_handles, _helpers, _moduleState, _callState, out bool wasReused);
        Exception? hostException = null;
        long result;

        try
        {
            var objArgs = providedObjMask switch
            {
                0b0001 => new InterpreterObjArgs8(obj0),
                0b0011 => new InterpreterObjArgs8(obj0, obj1),
                _ => default,
            };
            long a0 = providedObjMask == 0 ? arg1Or0 : 0;
            long a1 = providedObjMask == 0b0001 ? arg1Or0 : (providedObjMask == 0 ? arg2 : 0);
            long a2 = providedObjMask == 0 ? arg3 : arg2;
            long a3 = providedObjMask == 0 ? 0 : arg3;

#if NET8_0_OR_GREATER
            result = IrInterpreter.Execute(_module.ExecIrModule, _funcIndex, pCtx, host, a0, a1, a2, a3, in objArgs, out objReturn, _module.TypeProfiles, _module.TypeProfileSiteCount, _module.DeoptCounters);
#else
            result = IrInterpreter.Execute(_module.ExecIrModule, _funcIndex, pCtx, host, a0, a1, a2, a3, in objArgs, out objReturn);
#endif

            if (_ctx.TrapCode != 0 && (TrapKind)_ctx.TrapCode == TrapKind.HostException)
                hostException = host.CapturedException;
        }
        finally
        {
            if (_handles is null)
                _handles = host.RawHandles;
            host.Release(wasReused);
        }

        if (_ctx.TrapCode != 0)
            ThrowTrap(hostException);

#if NET8_0_OR_GREATER
        if (_tiering is not null)
            _tiering.OnInterpretedCallCompleted(_funcIndex);
#endif

        return result;
    }

    /// <summary>
    /// Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> (<see cref="IrType.ObjPtr"/>)
    /// and up to three scalar arguments, returning the raw 64-bit result.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning <see cref="int"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => (int)InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning <see cref="long"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeI64WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => BitConverter.Int64BitsToDouble(InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _));

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning a managed object reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult? InvokeObjectWithObject<TResult>(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where TResult : class
    {
        InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: true, out object? objRet);
        return CompiledModule.CastObjectResult<TResult>(objRet);
    }

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c>, returning the raw 64-bit result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        => InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c> and returning <see cref="int"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32WithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        => (int)InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c> and returning <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        => BitConverter.Int64BitsToDouble(InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: false, out _));

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c> and returning a managed object reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult? InvokeObjectWithObjects<TResult>(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        where TResult : class
    {
        InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: true, out object? objRet);
        return CompiledModule.CastObjectResult<TResult>(objRet);
    }

    /// <summary>
    /// Invokes a cooperative-GC function with a writable UTF-16 character buffer bound to <c>BufferId(0)</c>
    /// and a managed object passed in parameter <c>0</c>.
    /// </summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithCharsAndObject(scoped Span<char> writeBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (char* p0 = writeBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = writeBuf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }

    /// <summary>
    /// Invokes a cooperative-GC function with a read-only UTF-16 character buffer bound to <c>BufferId(0)</c>
    /// and a managed object passed in parameter <c>0</c>.
    /// </summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlyCharsAndObject(scoped ReadOnlySpan<char> readBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (char* p0 = readBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = readBuf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }

    /// <summary>
    /// Invokes a cooperative-GC function with a writable byte buffer bound to <c>BufferId(0)</c>
    /// and a managed object passed in parameter <c>0</c>.
    /// </summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithBytesAndObject(scoped Span<byte> writeBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (byte* p0 = writeBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = writeBuf0.Length;
            desc.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }

    /// <summary>
    /// Invokes a cooperative-GC function with a read-only byte buffer bound to <c>BufferId(0)</c>
    /// and a managed object passed in parameter <c>0</c>.
    /// </summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlyBytesAndObject(scoped ReadOnlySpan<byte> readBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (byte* p0 = readBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = readBuf0.Length;
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }
}

public sealed unsafe partial class ExecutionHandle
{
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long InvokeObjectCore(
        NativeBufferDescriptor* buffers,
        int bufferCount,
        object? obj0,
        object? obj1,
        byte providedObjMask,
        long arg1,
        long arg2,
        long arg3,
        bool expectsObjReturn,
        out object? objReturn)
    {
        if (_disposed != 0) ThrowDisposed();
        _module.ValidateObjectSignature(_funcIndex, providedObjMask, expectsObjReturn);

#if NET8_0_OR_GREATER
        nint fnPtr = _fnPtr;
        FunctionCallFlags flags = _callFlags;
        FunctionDispatchSlot? tierSlot = null;
        bool isNative;
        if (_tiering is not null)
        {
            tierSlot = _tiering.GetSlot(_funcIndex);
            isNative = !tierSlot.IsInterpreted && tierSlot.StdPtr != 0;
            fnPtr = tierSlot.StdPtr;
            flags = tierSlot.CallFlags;
        }
        else
        {
            isNative = !_needsHost && fnPtr != 0;
        }

        if (isNative)
        {
            object? returnRoot = null;
            NativeExecContext ctx;
            ctx.Fuel = _defaultFuel;
            ctx.TrapCode = 0;
            ctx.BufferCount = bufferCount;
            ctx.Buffers = buffers;
            ctx.DataCount = _dataCount;
            ctx.Data = _nativeDataDescriptors;
            ctx.BuiltInHelpers = _builtInHelpers;
            ctx.ReturnObjectSlot = expectsObjReturn ? Unsafe.AsPointer(ref returnRoot) : null;

            if ((flags & FunctionCallFlags.NeedsRecursionGuard) != 0)
            {
                ctx.RecursionDepth = 0;
                ctx.MaxRecursionDepth = _maxRecursionDepth;
                ctx.LocalFunctions = _localFunctions;
            }

            if ((flags & FunctionCallFlags.UsesExtraArgs) != 0)
            {
                ctx.ExtraArg4 = 0;
                ctx.ExtraArg5 = 0;
                ctx.ExtraArg6 = 0;
                ctx.ExtraArg7 = 0;
            }

            long fastResult;
            if (providedObjMask == 0b0001)
            {
                fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(obj0))
                {
                    long r0 = ClrObjectLayout.PinnedDataToObjPtr(p0);
                    fastResult = ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(
                        &ctx, r0, arg1, arg2, arg3);
                }
            }
            else
            {
                fixed (byte* p0 = &ClrObjectLayout.GetPinnableDataRef(obj0))
                fixed (byte* p1 = &ClrObjectLayout.GetPinnableDataRef(obj1))
                {
                    long r0 = ClrObjectLayout.PinnedDataToObjPtr(p0);
                    long r1 = ClrObjectLayout.PinnedDataToObjPtr(p1);
                    fastResult = ((delegate* unmanaged[SuppressGCTransition]<NativeExecContext*, long, long, long, long, long>)fnPtr)(
                        &ctx, r0, r1, arg2, arg3);
                }
            }

            objReturn = expectsObjReturn ? Volatile.Read(ref returnRoot) : null;
            if (ctx.TrapCode != 0)
                ThrowTrap(ctx.TrapCode, hostException: null);
            if (tierSlot is not null && tierSlot.NeedsTierPoll)
                _tiering!.PollAfterNativeCall(_funcIndex, tierSlot);
            return fastResult;
        }
#endif

        return InvokeObjectInterpreted(buffers, bufferCount, obj0, obj1, providedObjMask, arg1, arg2, arg3, out objReturn);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private long InvokeObjectInterpreted(
        NativeBufferDescriptor* buffers,
        int bufferCount,
        object? obj0,
        object? obj1,
        byte providedObjMask,
        long arg1,
        long arg2,
        long arg3,
        out object? objReturn)
    {
        if (!MicroJitFeatureSwitches.IsInterpreterEnabled)
            throw MicroJitFeatureSwitches.CreateInterpreterDisabledException();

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
            ReturnObjectSlot = null,
        };

        try
        {
            var objArgs = providedObjMask == 0b0011
                ? new InterpreterObjArgs8(obj0, obj1)
                : new InterpreterObjArgs8(obj0);
            result = IrInterpreter.Execute(
                _module.ExecIrModule,
                _funcIndex,
                &ctx,
                host,
                0,
                providedObjMask == 0b0001 ? arg1 : 0,
                arg2,
                arg3,
                in objArgs,
                out objReturn
#if NET8_0_OR_GREATER
                , _module.TypeProfiles,
                _module.TypeProfileSiteCount,
                _module.DeoptCounters
#endif
                );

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

#if NET8_0_OR_GREATER
        if (_tiering is not null)
            _tiering.OnInterpretedCallCompleted(_funcIndex);
#endif

        return result;
    }

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c>, returning the raw 64-bit result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning <see cref="int"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => (int)InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning <see cref="long"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeI64WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        => BitConverter.Int64BitsToDouble(InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _));

    /// <summary>Invokes a cooperative-GC function taking a managed object in parameter <c>0</c> and returning a managed object reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult? InvokeObjectWithObject<TResult>(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
        where TResult : class
    {
        InvokeObjectCore(null, 0, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: true, out object? objRet);
        return CompiledModule.CastObjectResult<TResult>(objRet);
    }

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c>, returning the raw 64-bit result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        => InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c> and returning <see cref="int"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32WithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        => (int)InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: false, out _);

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c> and returning <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        => BitConverter.Int64BitsToDouble(InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: false, out _));

    /// <summary>Invokes a cooperative-GC function taking two managed objects in parameters <c>0</c> and <c>1</c> and returning a managed object reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult? InvokeObjectWithObjects<TResult>(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0)
        where TResult : class
    {
        InvokeObjectCore(null, 0, obj0, obj1, 0b0011, 0, arg2, arg3, expectsObjReturn: true, out object? objRet);
        return CompiledModule.CastObjectResult<TResult>(objRet);
    }

    /// <summary>Invokes a cooperative-GC function with a writable UTF-16 char buffer (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithCharsAndObject(Span<char> writeBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (char* p0 = writeBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = writeBuf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }

    /// <summary>Invokes a cooperative-GC function with a read-only UTF-16 char buffer (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlyCharsAndObject(ReadOnlySpan<char> readBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (char* p0 = readBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = readBuf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }

    /// <summary>Invokes a cooperative-GC function with a writable byte buffer (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithBytesAndObject(Span<byte> writeBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (byte* p0 = writeBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = writeBuf0.Length;
            desc.Flags = (uint)BufferFlags.ReadWrite;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }

    /// <summary>Invokes a cooperative-GC function with a read-only byte buffer (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeWithReadOnlyBytesAndObject(ReadOnlySpan<byte> readBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0)
    {
        fixed (byte* p0 = readBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = readBuf0.Length;
            desc.Flags = (uint)BufferFlags.Readable;
            return InvokeObjectCore(&desc, 1, obj0, null, 0b0001, arg1, arg2, arg3, expectsObjReturn: false, out _);
        }
    }
}

public readonly partial struct CompiledFunction
{
    /// <summary>Invokes this cooperative-GC function with a managed object in parameter <c>0</c>, returning the raw 64-bit result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
    {
        var opt = options ?? ExecutionOptions.Default;
        return _module.ExecuteWithObjectCore(
            _funcIndex, null, 0, obj0, arg1, arg2, arg3,
            in opt,
            expectsObjReturn: false, out _);
    }

    /// <summary>Invokes this cooperative-GC function with a managed object in parameter <c>0</c>, returning <see cref="int"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        => (int)InvokeWithObject(obj0, arg1, arg2, arg3, options);

    /// <summary>Invokes this cooperative-GC function with a managed object in parameter <c>0</c>, returning <see cref="long"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long InvokeI64WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        => InvokeWithObject(obj0, arg1, arg2, arg3, options);

    /// <summary>Invokes this cooperative-GC function with a managed object in parameter <c>0</c>, returning <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithObject(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        => BitConverter.Int64BitsToDouble(InvokeWithObject(obj0, arg1, arg2, arg3, options));

    /// <summary>Invokes this cooperative-GC function with a managed object in parameter <c>0</c>, returning a managed object reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe TResult? InvokeObjectWithObject<TResult>(object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        where TResult : class
    {
        var opt = options ?? ExecutionOptions.Default;
        _module.ExecuteWithObjectCore(
            _funcIndex, null, 0, obj0, arg1, arg2, arg3,
            in opt,
            expectsObjReturn: true, out object? objRet);
        return CompiledModule.CastObjectResult<TResult>(objRet);
    }

    /// <summary>Invokes this cooperative-GC function with two managed objects in parameters <c>0</c> and <c>1</c>, returning the raw 64-bit result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
    {
        var opt = options ?? ExecutionOptions.Default;
        return _module.ExecuteWithObjectsCore(
            _funcIndex, null, 0, obj0, obj1, arg2, arg3,
            in opt,
            expectsObjReturn: false, out _);
    }

    /// <summary>Invokes this cooperative-GC function with two managed objects in parameters <c>0</c> and <c>1</c>, returning <see cref="int"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int InvokeI32WithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        => (int)InvokeWithObjects(obj0, obj1, arg2, arg3, options);

    /// <summary>Invokes this cooperative-GC function with two managed objects in parameters <c>0</c> and <c>1</c>, returning <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double InvokeF64WithObjects(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        => BitConverter.Int64BitsToDouble(InvokeWithObjects(obj0, obj1, arg2, arg3, options));

    /// <summary>Invokes this cooperative-GC function with two managed objects in parameters <c>0</c> and <c>1</c>, returning a managed object reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe TResult? InvokeObjectWithObjects<TResult>(object? obj0, object? obj1, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        where TResult : class
    {
        var opt = options ?? ExecutionOptions.Default;
        _module.ExecuteWithObjectsCore(
            _funcIndex, null, 0, obj0, obj1, arg2, arg3,
            in opt,
            expectsObjReturn: true, out object? objRet);
        return CompiledModule.CastObjectResult<TResult>(objRet);
    }

    /// <summary>Invokes a cooperative-GC function taking scalar arguments and returning a managed object reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult? InvokeObject<TResult>(long arg0 = 0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
        where TResult : class
    {
        var opt = options ?? ExecutionOptions.Default;
        object? objRet = _module.ExecuteObjectReturnOnlyCore(
            _funcIndex, arg0, arg1, arg2, arg3,
            in opt);
        return CompiledModule.CastObjectResult<TResult>(objRet);
    }

    /// <summary>Invokes this cooperative-GC function with a writable UTF-16 char span (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithCharsAndObject(Span<char> writeBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
    {
        fixed (char* p0 = writeBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = writeBuf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.ReadWrite;
            var opt = options ?? ExecutionOptions.Default;
            return _module.ExecuteWithObjectCore(
                _funcIndex, &desc, 1, obj0, arg1, arg2, arg3,
                in opt,
                expectsObjReturn: false, out _);
        }
    }

    /// <summary>Invokes this cooperative-GC function with a read-only UTF-16 char span (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithReadOnlyCharsAndObject(ReadOnlySpan<char> readBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
    {
        fixed (char* p0 = readBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = (byte*)p0;
            desc.ByteLength = readBuf0.Length * sizeof(char);
            desc.Flags = (uint)BufferFlags.Readable;
            var opt = options ?? ExecutionOptions.Default;
            return _module.ExecuteWithObjectCore(
                _funcIndex, &desc, 1, obj0, arg1, arg2, arg3,
                in opt,
                expectsObjReturn: false, out _);
        }
    }

    /// <summary>Invokes this cooperative-GC function with a writable byte span (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithBytesAndObject(Span<byte> writeBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
    {
        fixed (byte* p0 = writeBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = writeBuf0.Length;
            desc.Flags = (uint)BufferFlags.ReadWrite;
            var opt = options ?? ExecutionOptions.Default;
            return _module.ExecuteWithObjectCore(
                _funcIndex, &desc, 1, obj0, arg1, arg2, arg3,
                in opt,
                expectsObjReturn: false, out _);
        }
    }

    /// <summary>Invokes this cooperative-GC function with a read-only byte span (<c>BufferId(0)</c>) and a managed object in parameter <c>0</c>.</summary>
#if NET8_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe long InvokeWithReadOnlyBytesAndObject(ReadOnlySpan<byte> readBuf0, object? obj0, long arg1 = 0, long arg2 = 0, long arg3 = 0, ExecutionOptions? options = null)
    {
        fixed (byte* p0 = readBuf0)
        {
            NativeBufferDescriptor desc;
            desc.Ptr = p0;
            desc.ByteLength = readBuf0.Length;
            desc.Flags = (uint)BufferFlags.Readable;
            var opt = options ?? ExecutionOptions.Default;
            return _module.ExecuteWithObjectCore(
                _funcIndex, &desc, 1, obj0, arg1, arg2, arg3,
                in opt,
                expectsObjReturn: false, out _);
        }
    }
}
