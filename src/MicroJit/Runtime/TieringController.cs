#if NET8_0_OR_GREATER
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using MicroJit.Backends;
using MicroJit.Backends.Arm64;
using MicroJit.Backends.X64;
using MicroJit.Ir;

namespace MicroJit.Runtime;

/// <summary>
/// Immutable per-function execution snapshot swapped atomically via <see cref="Volatile.Write{T}(ref T, T)"/>
/// whenever a function promotes to a higher optimization tier.
/// </summary>
internal sealed class FunctionDispatchSlot
{
    public readonly int Version;
    public readonly nint StdPtr;
    public readonly nint DirectPtr;
    public readonly DirectAbiKind DirectKind;
    public readonly FunctionCallFlags CallFlags;
    public readonly OptimizationLevel Level;
    public readonly bool IsInterpreted;
    public readonly bool NeedsTierPoll;
    public readonly bool IsFinalized;
    public readonly int[]? ReachableCallees;
    public readonly IrModule? InterpretedIr;

    public FunctionDispatchSlot(
        int version,
        nint stdPtr,
        nint directPtr,
        DirectAbiKind directKind,
        FunctionCallFlags callFlags,
        OptimizationLevel level,
        bool isInterpreted,
        bool needsTierPoll,
        bool isFinalized,
        int[]? reachableCallees,
        IrModule? interpretedIr = null)
    {
        Version = version;
        StdPtr = stdPtr;
        DirectPtr = directPtr;
        DirectKind = directKind;
        CallFlags = callFlags;
        Level = level;
        IsInterpreted = isInterpreted;
        NeedsTierPoll = needsTierPoll;
        IsFinalized = isFinalized;
        ReachableCallees = reachableCallees;
        InterpretedIr = isInterpreted ? interpretedIr : null;
    }

    public FunctionDispatchSlot WithFinalized() => new(
        Version + 1,
        StdPtr,
        DirectPtr,
        DirectKind,
        CallFlags,
        Level,
        IsInterpreted,
        needsTierPoll: false,
        isFinalized: true,
        reachableCallees: null,
        interpretedIr: IsInterpreted ? InterpretedIr : null);
}

internal readonly struct TierStep
{
    public readonly bool IsInterpreted;
    public readonly OptimizationOptions Options;
    public readonly OptimizationLevel ReportedLevel;
    public readonly string MetricTag;
    public readonly int ThresholdToNext;

    private TierStep(
        bool isInterpreted,
        OptimizationOptions options,
        OptimizationLevel reportedLevel,
        string metricTag,
        int thresholdToNext)
    {
        IsInterpreted = isInterpreted;
        Options = options;
        ReportedLevel = reportedLevel;
        MetricTag = metricTag;
        ThresholdToNext = thresholdToNext;
    }

    public static TierStep Interpreter(int thresholdToNext)
        => new(true, OptimizationOptions.O0, OptimizationLevel.O0, "interpreter", thresholdToNext);

    public static TierStep Native(OptimizationOptions options, int thresholdToNext)
        => new(false, options, options.Level, options.MetricTagName, thresholdToNext);
}

/// <summary>
/// Manages per-function adaptive tiered compilation, unmanaged invocation countdown counters,
/// atomic dispatch slot publication, bounded background compilation, and automatic IR reclamation.
/// </summary>
internal sealed unsafe class TieringController
{
    private const int MaxDeoptsPerFunction = 2;

    private readonly CompiledModule _module;
    private readonly TieringOptions _options;
    private readonly TierStep[][] _plans;
    private readonly bool[] _isCallLocalTarget;
    private readonly int[]?[] _reachableCallees;
    private readonly int[]?[] _funcProfileSites;
    private readonly nint[]? _unmanagedHelpers;
    private readonly bool _retainIr;
    private readonly bool _useBackground;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly object _interpreterClosureLock = new();
    private readonly object _waitLock = new();

    private readonly FunctionDispatchSlot[] _slots;
    private readonly int[] _currentStep;
    private readonly int[] _inFlight;
    private readonly int[] _deoptCount;
    private readonly bool[] _trackingDeopt;
    private readonly IrFunction?[]? _latestCompiledIr;
    private readonly long* _tierCounters;
    private readonly NativeTypeProfileSlot* _typeProfiles;
    private readonly int _typeProfileCount;
    private readonly long* _deoptCounters;

    private IrModule? _sourceIr;
    private int _functionsBelowMaxTier;
    private int _functionsTrackingDeopt;
    private int _pendingCount;
    private TaskCompletionSource? _idleTcs;

    public TieringController(
        CompiledModule module,
        IrModule sourceIr,
        TieringOptions options,
        TierStep[][] plans,
        long* tierCounters,
        NativeTypeProfileSlot* typeProfiles,
        int typeProfileCount,
        long* deoptCounters,
        nint[]? unmanagedHelpers,
        bool retainIr,
        nint* nativeFuncPointers,
        nint[] directPointers,
        DirectAbiKind[] directAbiKinds,
        FunctionCallFlags[] callFlags)
    {
        _module = module;
        _sourceIr = sourceIr;
        _options = options;
        _plans = plans;
        _tierCounters = tierCounters;
        _typeProfiles = typeProfiles;
        _typeProfileCount = typeProfileCount;
        _deoptCounters = deoptCounters;
        _unmanagedHelpers = unmanagedHelpers;
        _retainIr = retainIr;
        _useBackground = options.BackgroundCompilation && !OperatingSystem.IsBrowser();
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentCompilations));

        int fnCount = plans.Length;
        _isCallLocalTarget = fnCount > 1 ? DirectF64AbiAnalyzer.FindCallLocalTargets(sourceIr) : new bool[fnCount];
        _reachableCallees = ComputeReachableCallees(sourceIr);
        _funcProfileSites = ComputeFunctionProfileSites(sourceIr, _reachableCallees);
        _slots = new FunctionDispatchSlot[fnCount];
        _currentStep = new int[fnCount];
        _inFlight = new int[fnCount];
        _deoptCount = new int[fnCount];
        _trackingDeopt = new bool[fnCount];
        _latestCompiledIr = retainIr ? new IrFunction?[fnCount] : null;

        int belowMax = 0;
        for (int i = 0; i < fnCount; i++)
        {
            if (plans[i].Length > 1)
                belowMax++;
        }
        _functionsBelowMaxTier = belowMax;

        for (int i = 0; i < fnCount; i++)
        {
            var step0 = plans[i][0];
            bool isBelowMax = plans[i].Length > 1;
            var callees = _reachableCallees[i];
            bool needsPoll = isBelowMax || (callees is not null && belowMax > 0);
            nint stdPtr = nativeFuncPointers is not null ? nativeFuncPointers[i] : 0;
            nint directPtr = directPointers[i];
            DirectAbiKind directKind = directPtr != 0 ? directAbiKinds[i] : DirectAbiKind.None;

            _slots[i] = new FunctionDispatchSlot(
                version: 1,
                stdPtr: stdPtr,
                directPtr: directPtr,
                directKind: directKind,
                callFlags: callFlags[i],
                level: step0.ReportedLevel,
                isInterpreted: step0.IsInterpreted,
                needsTierPoll: needsPoll,
                isFinalized: !needsPoll,
                reachableCallees: needsPoll ? callees : null,
                interpretedIr: step0.IsInterpreted ? sourceIr : null);
        }
    }

    public IrModule? SourceIr => Volatile.Read(ref _sourceIr);

    public bool HasSourceIr => Volatile.Read(ref _sourceIr) is not null;

    public int GetDeoptCount(int funcIndex) => Volatile.Read(ref _deoptCount[funcIndex]);

    public IrFunction? GetLatestCompiledIr(int funcIndex)
        => _latestCompiledIr is not null ? Volatile.Read(ref _latestCompiledIr[funcIndex]) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FunctionDispatchSlot GetSlot(int funcIndex) => Volatile.Read(ref _slots[funcIndex]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long* GetCounterPointer(int funcIndex) => _tierCounters + funcIndex;

    public static TierStep[][] BuildPlans(
        IrModule module,
        TieringOptions options,
        out bool anyCanPromote,
        out bool anyStartsNative,
        out bool anyStartsInterpreted)
    {
        int fnCount = module.Functions.Length;
        var hasLoop = new bool[fnCount];
        var startTiers = new ExecutionTier[fnCount];

        bool sawNative = false;
        bool sawInterp = false;
        for (int i = 0; i < fnCount; i++)
        {
            bool loop = DirectF64AbiAnalyzer.HasBackwardLoopOrSelfTailCall(module.Functions[i]);
            hasLoop[i] = loop;
            var tier = loop ? options.LoopInitialTier : options.InitialTier;
            startTiers[i] = tier;
            if (tier == ExecutionTier.Interpreter) sawInterp = true;
            else sawNative = true;
        }

        // Enforce native-reachability closure: any function reachable via CallLocal/TailCallLocal from a function
        // starting native must also emit native code at startup so ctx.LocalFunctions[callee] is never null.
        if (sawNative && sawInterp && fnCount > 1)
        {
            var queue = new Queue<int>();
            for (int i = 0; i < fnCount; i++)
            {
                if (startTiers[i] != ExecutionTier.Interpreter)
                    queue.Enqueue(i);
            }

            while (queue.Count > 0)
            {
                int u = queue.Dequeue();
                var instrs = module.Functions[u].Instructions;
                for (int k = 0; k < instrs.Length; k++)
                {
                    if (instrs[k].Op is IrOp.CallLocal or IrOp.TailCallLocal)
                    {
                        int v = instrs[k].Aux;
                        if ((uint)v < (uint)fnCount && startTiers[v] == ExecutionTier.Interpreter)
                        {
                            startTiers[v] = hasLoop[v] ? ExecutionTier.O1 : ExecutionTier.O0;
                            queue.Enqueue(v);
                        }
                    }
                }
            }
        }

        var plans = new TierStep[fnCount][];
        anyCanPromote = false;
        anyStartsNative = false;
        anyStartsInterpreted = false;

        var target = options.TargetOptimization;
        for (int i = 0; i < fnCount; i++)
        {
            plans[i] = BuildFunctionPlan(startTiers[i], options, target);
            if (plans[i].Length > 1) anyCanPromote = true;
            if (plans[i][0].IsInterpreted) anyStartsInterpreted = true;
            else anyStartsNative = true;
        }

        return plans;
    }

    private static TierStep[] BuildFunctionPlan(ExecutionTier startTier, TieringOptions options, OptimizationOptions target)
    {
        var steps = new List<TierStep>(4);

        if (startTier == ExecutionTier.Interpreter)
        {
            if (target.Level is OptimizationLevel.O0 or OptimizationLevel.O1)
            {
                int thresh = options.WarmThreshold > 0 ? options.WarmThreshold : options.HotThreshold;
                steps.Add(TierStep.Interpreter(thresh));
                steps.Add(TierStep.Native(target, 0));
            }
            else
            {
                int spent;
                if (options.WarmThreshold > 0)
                {
                    steps.Add(TierStep.Interpreter(options.WarmThreshold));
                    spent = options.WarmThreshold;
                    int toHot = Math.Max(1, options.HotThreshold - spent);
                    steps.Add(TierStep.Native(OptimizationOptions.O1, toHot));
                    spent += toHot;
                }
                else
                {
                    steps.Add(TierStep.Interpreter(options.HotThreshold));
                    spent = options.HotThreshold;
                }

                if (target.Level == OptimizationLevel.O3)
                {
                    int toScorch = Math.Max(1, options.ScorchingThreshold - spent);
                    steps.Add(TierStep.Native(MakeIntermediateO2(target), toScorch));
                    steps.Add(TierStep.Native(target, 0));
                }
                else
                {
                    steps.Add(TierStep.Native(target, 0));
                }
            }
        }
        else if (startTier == ExecutionTier.O0)
        {
            if (target.Level == OptimizationLevel.O0)
            {
                steps.Add(TierStep.Native(target, 0));
            }
            else if (target.Level == OptimizationLevel.O1)
            {
                int thresh = options.WarmThreshold > 0 ? options.WarmThreshold : options.HotThreshold;
                steps.Add(TierStep.Native(OptimizationOptions.O0, thresh));
                steps.Add(TierStep.Native(target, 0));
            }
            else
            {
                int spent;
                if (options.WarmThreshold > 0)
                {
                    steps.Add(TierStep.Native(OptimizationOptions.O0, options.WarmThreshold));
                    spent = options.WarmThreshold;
                    int toHot = Math.Max(1, options.HotThreshold - spent);
                    steps.Add(TierStep.Native(OptimizationOptions.O1, toHot));
                    spent += toHot;
                }
                else
                {
                    steps.Add(TierStep.Native(OptimizationOptions.O0, options.HotThreshold));
                    spent = options.HotThreshold;
                }

                if (target.Level == OptimizationLevel.O3)
                {
                    int toScorch = Math.Max(1, options.ScorchingThreshold - spent);
                    steps.Add(TierStep.Native(MakeIntermediateO2(target), toScorch));
                    steps.Add(TierStep.Native(target, 0));
                }
                else
                {
                    steps.Add(TierStep.Native(target, 0));
                }
            }
        }
        else // ExecutionTier.O1
        {
            if (target.Level is OptimizationLevel.O0 or OptimizationLevel.O1)
            {
                steps.Add(TierStep.Native(target, 0));
            }
            else if (target.Level == OptimizationLevel.O3)
            {
                steps.Add(TierStep.Native(OptimizationOptions.O1, options.HotThreshold));
                int toScorch = Math.Max(1, options.ScorchingThreshold - options.HotThreshold);
                steps.Add(TierStep.Native(MakeIntermediateO2(target), toScorch));
                steps.Add(TierStep.Native(target, 0));
            }
            else
            {
                steps.Add(TierStep.Native(OptimizationOptions.O1, options.HotThreshold));
                steps.Add(TierStep.Native(target, 0));
            }
        }

        return steps.ToArray();
    }

    private static OptimizationOptions MakeIntermediateO2(OptimizationOptions target)
        => (target.StrictRecursionDepth || target.AllowFpContraction)
            ? OptimizationOptions.O2 with
            {
                StrictRecursionDepth = target.StrictRecursionDepth,
                AllowFpContraction = target.AllowFpContraction,
            }
            : OptimizationOptions.O2;

    private static int[]?[] ComputeReachableCallees(IrModule module)
    {
        int fnCount = module.Functions.Length;
        var result = new int[]?[fnCount];
        if (fnCount <= 1)
            return result;

        var directEdges = new List<int>?[fnCount];
        for (int f = 0; f < fnCount; f++)
        {
            var instrs = module.Functions[f].Instructions;
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op is IrOp.CallLocal or IrOp.TailCallLocal)
                {
                    int target = instrs[i].Aux;
                    if (target != f && (uint)target < (uint)fnCount)
                    {
                        var list = directEdges[f] ??= new List<int>(2);
                        if (!list.Contains(target))
                            list.Add(target);
                    }
                }
            }
        }

        var visited = new bool[fnCount];
        var found = new List<int>(4);
        var stack = new Stack<int>(4);

        for (int f = 0; f < fnCount; f++)
        {
            if (directEdges[f] is null)
                continue;

            Array.Clear(visited);
            found.Clear();
            visited[f] = true;
            stack.Push(f);

            while (stack.Count > 0)
            {
                int u = stack.Pop();
                var edges = directEdges[u];
                if (edges is null) continue;
                for (int i = 0; i < edges.Count; i++)
                {
                    int v = edges[i];
                    if (!visited[v])
                    {
                        visited[v] = true;
                        found.Add(v);
                        stack.Push(v);
                    }
                }
            }

            if (found.Count > 0)
                result[f] = found.ToArray();
        }

        return result;
    }

    private static int[]?[] ComputeFunctionProfileSites(IrModule module, int[]?[] reachableCallees)
    {
        int fnCount = module.Functions.Length;
        var result = new int[]?[fnCount];
        if (module.TypeProfileSiteCount <= 0)
            return result;

        var directSites = new List<int>?[fnCount];
        for (int f = 0; f < fnCount; f++)
        {
            var instrs = module.Functions[f].Instructions;
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op == IrOp.ProfileTypeToken)
                {
                    int site = instrs[i].Aux;
                    var list = directSites[f] ??= new List<int>(2);
                    if (!list.Contains(site))
                        list.Add(site);
                }
            }
        }

        for (int f = 0; f < fnCount; f++)
        {
            List<int>? merged = null;
            if (directSites[f] is { } own)
                merged = new List<int>(own);

            var callees = reachableCallees[f];
            if (callees is not null)
            {
                for (int c = 0; c < callees.Length; c++)
                {
                    if (directSites[callees[c]] is { } cSites)
                    {
                        merged ??= new List<int>(cSites.Count);
                        for (int k = 0; k < cSites.Count; k++)
                        {
                            if (!merged.Contains(cSites[k]))
                                merged.Add(cSites[k]);
                        }
                    }
                }
            }

            if (merged is not null && merged.Count > 0)
                result[f] = merged.ToArray();
        }

        return result;
    }

    private TypeProfileSnapshot[]? SnapshotTypeProfiles()
    {
        if (_typeProfiles == null || _typeProfileCount <= 0)
            return null;

        var snapshots = new TypeProfileSnapshot[_typeProfileCount];
        for (int s = 0; s < _typeProfileCount; s++)
            snapshots[s] = _typeProfiles[s].ToSnapshot(s);
        return snapshots;
    }

    private static bool HasNonMegamorphicSite(int[] sites, TypeProfileSnapshot[] snapshots)
    {
        for (int i = 0; i < sites.Length; i++)
        {
            int s = sites[i];
            if ((uint)s < (uint)snapshots.Length && snapshots[s].State != TypeProfileState.Megamorphic)
                return true;
        }
        return false;
    }

    private static bool FunctionHasMissProfiler(IrFunction fn)
    {
        var instrs = fn.Instructions;
        for (int i = 0; i < instrs.Length; i++)
        {
            if (instrs[i].Op == IrOp.ProfileTypeToken && instrs[i].Src1 != 0)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PollAfterNativeCall(int funcIndex, FunctionDispatchSlot slot)
    {
        if (_tierCounters[funcIndex] <= 0)
            OnCounterExpired(funcIndex);
        else if (_deoptCounters is not null && _deoptCounters[funcIndex] <= 0)
            OnDeoptExpired(funcIndex);

        var callees = slot.ReachableCallees;
        if (callees is not null)
            PollCalleesSlow(callees);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PollCalleesSlow(int[] callees)
    {
        for (int i = 0; i < callees.Length; i++)
        {
            int c = callees[i];
            if (_tierCounters[c] <= 0)
                OnCounterExpired(c);
            else if (_deoptCounters is not null && _deoptCounters[c] <= 0)
                OnDeoptExpired(c);
        }
    }

    public void OnInterpretedCallCompleted(int funcIndex)
    {
        long remaining = Interlocked.Decrement(ref _tierCounters[funcIndex]);
        if (remaining <= 0)
            OnCounterExpired(funcIndex);
    }

    public void RecordBatchWork(int funcIndex, int count)
    {
        if (count < 16)
            return;
        if (Volatile.Read(ref _currentStep[funcIndex]) >= _plans[funcIndex].Length - 1)
            return;

        long remaining = Interlocked.Add(ref _tierCounters[funcIndex], -count);
        if (remaining <= 0)
            OnCounterExpired(funcIndex);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void OnCounterExpired(int funcIndex)
    {
        if (_module.IsDisposed)
            return;

        int curStep = Volatile.Read(ref _currentStep[funcIndex]);
        if (curStep >= _plans[funcIndex].Length - 1)
        {
            _tierCounters[funcIndex] = long.MaxValue;
            return;
        }

        if (Interlocked.CompareExchange(ref _inFlight[funcIndex], 1, 0) != 0)
            return;

        // Re-check after winning the in-flight lock.
        if (_module.IsDisposed || Volatile.Read(ref _currentStep[funcIndex]) >= _plans[funcIndex].Length - 1)
        {
            _tierCounters[funcIndex] = long.MaxValue;
            Volatile.Write(ref _inFlight[funcIndex], 0);
            return;
        }

        // Prevent repeated re-triggering from concurrent callers while promotion compiles.
        _tierCounters[funcIndex] = long.MaxValue;

        if (!_module.TryEnterExecution())
        {
            Volatile.Write(ref _inFlight[funcIndex], 0);
            return;
        }

        if (_useBackground)
        {
            lock (_waitLock)
            {
                _pendingCount++;
            }

            ThreadPool.UnsafeQueueUserWorkItem(
                static state => state.Controller.RunBackgroundPromotion(state.FuncIndex),
                (Controller: this, FuncIndex: funcIndex),
                preferLocal: false);
        }
        else
        {
            try
            {
                if (!_module.IsDisposed)
                    PromoteFunctionCore(funcIndex);
            }
            catch (ObjectDisposedException)
            {
                // Module or scoped CodeArena was disposed; keep existing tier safely.
            }
            finally
            {
                Volatile.Write(ref _inFlight[funcIndex], 0);
                _module.ReleaseExecution();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnDeoptExpired(int funcIndex)
    {
        if (_module.IsDisposed || _deoptCounters is null)
            return;

        if (Volatile.Read(ref _deoptCount[funcIndex]) >= MaxDeoptsPerFunction)
        {
            _deoptCounters[funcIndex] = long.MaxValue;
            return;
        }

        if (Interlocked.CompareExchange(ref _inFlight[funcIndex], 1, 0) != 0)
            return;

        if (_module.IsDisposed || Volatile.Read(ref _deoptCount[funcIndex]) >= MaxDeoptsPerFunction)
        {
            _deoptCounters[funcIndex] = long.MaxValue;
            Volatile.Write(ref _inFlight[funcIndex], 0);
            return;
        }

        // Prevent repeated re-triggering from concurrent callers while deopt re-specialization compiles.
        _deoptCounters[funcIndex] = long.MaxValue;

        if (!_module.TryEnterExecution())
        {
            Volatile.Write(ref _inFlight[funcIndex], 0);
            return;
        }

        if (_useBackground)
        {
            lock (_waitLock)
            {
                _pendingCount++;
            }

            ThreadPool.UnsafeQueueUserWorkItem(
                static state => state.Controller.RunBackgroundDeopt(state.FuncIndex),
                (Controller: this, FuncIndex: funcIndex),
                preferLocal: false);
        }
        else
        {
            try
            {
                if (!_module.IsDisposed)
                    DeoptRecompileCore(funcIndex);
            }
            catch (ObjectDisposedException)
            {
                // Module or scoped CodeArena was disposed; keep existing tier safely.
            }
            finally
            {
                Volatile.Write(ref _inFlight[funcIndex], 0);
                _module.ReleaseExecution();
            }
        }
    }

    private void RunBackgroundPromotion(int funcIndex)
    {
        try
        {
            _concurrencyGate.Wait();
            try
            {
                if (!_module.IsDisposed)
                    PromoteFunctionCore(funcIndex);
            }
            finally
            {
                _concurrencyGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Module or scoped CodeArena was disposed mid-flight; ignore cleanly.
        }
        catch
        {
            // Never crash a ThreadPool worker; leave function operating on its current working tier.
        }
        finally
        {
            Volatile.Write(ref _inFlight[funcIndex], 0);
            _module.ReleaseExecution();
            SignalPendingTaskComplete();
        }
    }

    private void RunBackgroundDeopt(int funcIndex)
    {
        try
        {
            _concurrencyGate.Wait();
            try
            {
                if (!_module.IsDisposed)
                    DeoptRecompileCore(funcIndex);
            }
            finally
            {
                _concurrencyGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Module or scoped CodeArena was disposed mid-flight; ignore cleanly.
        }
        catch
        {
            // Never crash a ThreadPool worker; leave function operating on its current working tier.
        }
        finally
        {
            Volatile.Write(ref _inFlight[funcIndex], 0);
            _module.ReleaseExecution();
            SignalPendingTaskComplete();
        }
    }

    private void SignalPendingTaskComplete()
    {
        TaskCompletionSource? toComplete = null;
        lock (_waitLock)
        {
            _pendingCount--;
            if (_pendingCount == 0 && _idleTcs is not null)
            {
                toComplete = _idleTcs;
                _idleTcs = null;
            }
        }
        toComplete?.TrySetResult();
    }

    public Task WaitForPendingAsync(CancellationToken cancellationToken)
    {
        Task waitTask;
        lock (_waitLock)
        {
            if (_pendingCount == 0)
                return Task.CompletedTask;
            _idleTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _idleTcs.Task;
        }
        return cancellationToken.CanBeCanceled ? waitTask.WaitAsync(cancellationToken) : waitTask;
    }

    private readonly struct CompiledPromotionArtifact
    {
        public readonly int FuncIndex;
        public readonly int TargetStepIndex;
        public readonly TierStep FromStep;
        public readonly TierStep TargetStep;
        public readonly IrFunction CompiledFunction;
        public readonly CompiledSingleFunctionImage Image;
        public readonly ExecutableCodeBlock CodeBlock;
        public readonly ExecutableCodeBlock? UpgradedBatchSimdBlock;
        public readonly FunctionCallFlags CallFlags;
        public readonly bool IsFinalStep;
        public readonly bool IsDeoptRecompile;
        public readonly bool HasActiveDeoptGuard;

        public CompiledPromotionArtifact(
            int funcIndex,
            int targetStepIndex,
            TierStep fromStep,
            TierStep targetStep,
            IrFunction compiledFunction,
            CompiledSingleFunctionImage image,
            ExecutableCodeBlock codeBlock,
            ExecutableCodeBlock? upgradedBatchSimdBlock,
            FunctionCallFlags callFlags,
            bool isFinalStep,
            bool isDeoptRecompile,
            bool hasActiveDeoptGuard)
        {
            FuncIndex = funcIndex;
            TargetStepIndex = targetStepIndex;
            FromStep = fromStep;
            TargetStep = targetStep;
            CompiledFunction = compiledFunction;
            Image = image;
            CodeBlock = codeBlock;
            UpgradedBatchSimdBlock = upgradedBatchSimdBlock;
            CallFlags = callFlags;
            IsFinalStep = isFinalStep;
            IsDeoptRecompile = isDeoptRecompile;
            HasActiveDeoptGuard = hasActiveDeoptGuard;
        }
    }

    private void PromoteFunctionCore(int funcIndex)
    {
        var sourceIr = Volatile.Read(ref _sourceIr);
        if (sourceIr is null || _module.IsDisposed)
            return;

        int curStep = Volatile.Read(ref _currentStep[funcIndex]);
        var plan = _plans[funcIndex];
        if (curStep >= plan.Length - 1)
            return;

        if (plan[curStep].IsInterpreted)
        {
            PromoteInterpreterClosure(funcIndex, sourceIr);
            return;
        }

        var artifact = CompileSinglePromotion(sourceIr, funcIndex, curStep, curStep + 1, isDeoptRecompile: false, allowMoreDeopts: true);
        if (!artifact.HasValue)
            return;

        InstallPromotions(artifact.Value);
    }

    private void DeoptRecompileCore(int funcIndex)
    {
        var sourceIr = Volatile.Read(ref _sourceIr);
        if (sourceIr is null || _module.IsDisposed)
            return;

        int newDeoptCount = Interlocked.Increment(ref _deoptCount[funcIndex]);
        int finalStep = _plans[funcIndex].Length - 1;
        bool allowMoreDeopts = newDeoptCount < MaxDeoptsPerFunction;

        var artifact = CompileSinglePromotion(sourceIr, funcIndex, finalStep, finalStep, isDeoptRecompile: true, allowMoreDeopts: allowMoreDeopts);
        if (!artifact.HasValue)
            return;

        InstallPromotions(artifact.Value);
    }

    private void PromoteInterpreterClosure(int rootFuncIndex, IrModule sourceIr)
    {
        lock (_interpreterClosureLock)
        {
            if (_module.IsDisposed)
                return;

            int rootStep = Volatile.Read(ref _currentStep[rootFuncIndex]);
            if (rootStep >= _plans[rootFuncIndex].Length - 1 || !_plans[rootFuncIndex][rootStep].IsInterpreted)
                return;

            var artifacts = new List<CompiledPromotionArtifact>(2);
            var visited = new HashSet<int> { rootFuncIndex };
            var queue = new Queue<int>();
            queue.Enqueue(rootFuncIndex);

            try
            {
                while (queue.Count > 0)
                {
                    int f = queue.Dequeue();
                    int step = Volatile.Read(ref _currentStep[f]);
                    if (step >= _plans[f].Length - 1 || !_plans[f][step].IsInterpreted)
                        continue;

                    var compiled = CompileSinglePromotion(sourceIr, f, step, step + 1, isDeoptRecompile: false, allowMoreDeopts: true);
                    if (!compiled.HasValue)
                    {
                        DisposeArtifacts(artifacts);
                        return;
                    }

                    artifacts.Add(compiled.Value);

                    // Ensure every cross-function CallLocal/TailCallLocal callee remaining in the compiled IR
                    // also has native code installed before we publish any DispatchSlot in this closure.
                    var instrs = compiled.Value.CompiledFunction.Instructions;
                    for (int i = 0; i < instrs.Length; i++)
                    {
                        if (instrs[i].Op is IrOp.CallLocal or IrOp.TailCallLocal)
                        {
                            int callee = instrs[i].Aux;
                            if (callee != f
                                && (uint)callee < (uint)_plans.Length
                                && _module.GetNativeFuncPointer(callee) == 0
                                && visited.Add(callee))
                            {
                                queue.Enqueue(callee);
                            }
                        }
                    }
                }

                if (artifacts.Count > 0)
                    InstallPromotionsClosure(artifacts);
            }
            catch
            {
                DisposeArtifacts(artifacts);
                throw;
            }
        }
    }

    private static void DisposeArtifacts(List<CompiledPromotionArtifact> artifacts)
    {
        for (int i = 0; i < artifacts.Count; i++)
        {
            artifacts[i].CodeBlock.Dispose();
            artifacts[i].UpgradedBatchSimdBlock?.Dispose();
        }
    }

    private CompiledPromotionArtifact? CompileSinglePromotion(
        IrModule sourceIr,
        int funcIndex,
        int fromStepIndex,
        int targetStepIndex,
        bool isDeoptRecompile,
        bool allowMoreDeopts)
    {
        var fromStep = _plans[funcIndex][fromStepIndex];
        var targetStep = _plans[funcIndex][targetStepIndex];
        var opt = targetStep.Options;
        bool isFinal = targetStepIndex >= _plans[funcIndex].Length - 1;

        var origFn = sourceIr.Functions[funcIndex];
        var funcSites = _funcProfileSites[funcIndex];
        bool useInlineCache = _options.EnableInlineCacheSpecialization && _typeProfiles != null && funcSites is not null;

        TypeProfileSnapshot[]? snapshots = useInlineCache && opt.HasAnyIrOptimizations
            ? SnapshotTypeProfiles()
            : null;

        bool canTrackMisses = useInlineCache
            && opt.HasAnyIrOptimizations
            && allowMoreDeopts
            && _options.DeoptMissThreshold > 0
            && _deoptCounters != null
            && snapshots is not null
            && HasNonMegamorphicSite(funcSites!, snapshots);

        var optFn = opt.HasAnyIrOptimizations
            ? IrOptimizer.OptimizeFunction(
                sourceIr,
                funcIndex,
                opt,
                typeProfiles: snapshots is not null ? snapshots.AsSpan() : default,
                stripTypeProfiles: true,
                trackGuardMisses: canTrackMisses)
            : origFn;

        bool hasActiveDeoptGuard = isFinal && canTrackMisses && FunctionHasMissProfiler(optFn);
        bool keepProfilingAtThisStep = !opt.HasAnyIrOptimizations
            ? (useInlineCache && !isFinal)
            : (canTrackMisses && FunctionHasMissProfiler(optFn));

        IrModule compileModule;
        if (ReferenceEquals(optFn, origFn))
        {
            compileModule = sourceIr;
        }
        else
        {
            var funcs = new IrFunction[sourceIr.Functions.Length];
            for (int i = 0; i < funcs.Length; i++)
                funcs[i] = i == funcIndex ? optFn : sourceIr.Functions[i];
            compileModule = new IrModule(
                ImmutableCollectionsMarshal.AsImmutableArray(funcs),
                sourceIr.ConstData,
                sourceIr.ExpectedHelpers,
                sourceIr.TypeProfileSiteCount);
        }

        nint counterAddr = isFinal ? 0 : (nint)(_tierCounters + funcIndex);
        nint typeProfilesAddr = keepProfilingAtThisStep ? (nint)_typeProfiles : 0;
        nint deoptCounterAddr = hasActiveDeoptGuard ? (nint)(_deoptCounters + funcIndex) : 0;
        bool isCallLocalTarget = _isCallLocalTarget[funcIndex];

        CompiledSingleFunctionImage img;
        if (X86Base.X64.IsSupported)
        {
            img = X64BaselineCompiler.CompileSingleFunction(
                compileModule,
                funcIndex,
                opt,
                isCallLocalTarget,
                unmanagedHelpers: _unmanagedHelpers,
                indirectCrossFunctionCalls: true,
                tierCounterAddress: counterAddr,
                typeProfilesAddress: typeProfilesAddr,
                deoptCounterAddress: deoptCounterAddr);
        }
        else if (ArmBase.Arm64.IsSupported)
        {
            img = Arm64BaselineCompiler.CompileSingleFunction(
                compileModule,
                funcIndex,
                opt,
                isCallLocalTarget,
                unmanagedHelpers: _unmanagedHelpers,
                indirectCrossFunctionCalls: true,
                tierCounterAddress: counterAddr,
                typeProfilesAddress: typeProfilesAddr,
                deoptCounterAddress: deoptCounterAddr);
        }
        else
        {
            return null;
        }

        var block = _module.TryAllocateTierCodeBlock(img.Buffer.AsSpan(0, img.Length));
        if (block is null)
            return null;

        // If this function already has an active compiled BatchSimd kernel (because the caller previously used InvokeBatch),
        // and this promotion is Lazy (not Eager) with a newly optimized IR function, upgrade the BatchSimd kernel immediately
        // so HasSimdBatchKernel never regresses and batch workloads immediately benefit from IR optimizations.
        ExecutableCodeBlock? upgradedBatchBlock = null;
        if (opt.BatchSimd == BatchSimdMode.Lazy
            && img.BatchSimdOffset < 0
            && _module.HasBatchSimdFastPath(funcIndex)
            && !ReferenceEquals(optFn, origFn)
            && BatchSimdAnalyzer.CanVectorize(optFn, img.HasHardwareFloorCeil, img.HasHardwareFma, out var batchElemType))
        {
            (byte[] batchBuf, int batchLen) = X86Base.X64.IsSupported
                ? X64BaselineCompiler.CompileBatchSimdOnly(optFn, batchElemType)
                : Arm64BaselineCompiler.CompileBatchSimdOnly(optFn, batchElemType);
            upgradedBatchBlock = _module.TryAllocateTierCodeBlock(batchBuf.AsSpan(0, batchLen));
        }

        int[]? singleDirectOffsets = null;
        if (img.DirectOffset >= 0)
        {
            singleDirectOffsets = new int[compileModule.Functions.Length];
            Array.Fill(singleDirectOffsets, -1);
            singleDirectOffsets[funcIndex] = img.DirectOffset;
        }

        var callFlags = DirectF64AbiAnalyzer.AnalyzeCallFlags(
            compileModule,
            hasNativeCodeBlock: true,
            img.HasHardwareFloorCeil,
            img.HasHardwareFma,
            BuiltInRuntimeHelpers.UsingNativeScanStubs,
            singleDirectOffsets,
            wasmDirectPtrs: null)[funcIndex];

        return new CompiledPromotionArtifact(
            funcIndex,
            targetStepIndex,
            fromStep,
            targetStep,
            optFn,
            img,
            block,
            upgradedBatchBlock,
            callFlags,
            isFinal,
            isDeoptRecompile,
            hasActiveDeoptGuard);
    }

    private void InstallPromotions(in CompiledPromotionArtifact artifact)
    {
        bool allFinalized = false;
        bool installed;
        lock (_module.ExtraBlockLock)
        {
            if (_module.IsDisposed)
            {
                artifact.CodeBlock.Dispose();
                artifact.UpgradedBatchSimdBlock?.Dispose();
                return;
            }

            installed = InstallSingleArtifactLocked(in artifact, publishSlotNow: true, out allFinalized);
        }

        if (installed)
        {
            if (!artifact.IsDeoptRecompile)
                JitMetrics.RecordTierPromotion(artifact.FromStep.MetricTag, artifact.TargetStep.MetricTag);
            if (allFinalized)
                OnAllFunctionsFinalized();
        }
    }

    private void InstallPromotionsClosure(List<CompiledPromotionArtifact> artifacts)
    {
        bool allFinalized = false;
        var installedList = new List<(string FromTag, string ToTag)>(artifacts.Count);

        lock (_module.ExtraBlockLock)
        {
            if (_module.IsDisposed)
            {
                DisposeArtifacts(artifacts);
                return;
            }

            // Phase 1: Register all code blocks and populate all unmanaged _nativeFuncPointers entries first.
            for (int i = 0; i < artifacts.Count; i++)
            {
                var a = artifacts[i];
                _module.InstallTierCodeBlockAndNativePointerLocked(
                    a.FuncIndex,
                    a.CompiledFunction.Name,
                    a.TargetStep.ReportedLevel,
                    a.Image,
                    a.CodeBlock,
                    a.UpgradedBatchSimdBlock);
            }

            // Ensure every _nativeFuncPointers[x] entry is globally visible before publishing any DispatchSlot.
            Thread.MemoryBarrier();

            // Phase 2: Publish dispatch slots, call flags, optimization levels, counters, and BatchSimd metadata.
            for (int i = 0; i < artifacts.Count; i++)
            {
                var a = artifacts[i];
                if (PublishArtifactMetadataLocked(in a, out bool moduleFinalized))
                {
                    if (!a.IsDeoptRecompile)
                        installedList.Add((a.FromStep.MetricTag, a.TargetStep.MetricTag));
                    if (moduleFinalized)
                        allFinalized = true;
                }
            }
        }

        for (int i = 0; i < installedList.Count; i++)
            JitMetrics.RecordTierPromotion(installedList[i].FromTag, installedList[i].ToTag);

        if (allFinalized)
            OnAllFunctionsFinalized();
    }

    private bool InstallSingleArtifactLocked(in CompiledPromotionArtifact a, bool publishSlotNow, out bool moduleFinalized)
    {
        _module.InstallTierCodeBlockAndNativePointerLocked(
            a.FuncIndex,
            a.CompiledFunction.Name,
            a.TargetStep.ReportedLevel,
            a.Image,
            a.CodeBlock,
            a.UpgradedBatchSimdBlock);

        if (publishSlotNow)
            return PublishArtifactMetadataLocked(in a, out moduleFinalized);

        moduleFinalized = false;
        return true;
    }

    private bool PublishArtifactMetadataLocked(in CompiledPromotionArtifact a, out bool moduleFinalized)
    {
        int f = a.FuncIndex;
        nint baseAddr = a.CodeBlock.BaseAddress;
        nint stdPtr = a.Image.StandardOffset >= 0 ? (baseAddr + a.Image.StandardOffset) : _module.GetNativeFuncPointer(f);
        nint directPtr = a.Image.DirectOffset >= 0 ? (baseAddr + a.Image.DirectOffset) : 0;
        DirectAbiKind directKind = directPtr != 0 ? a.Image.DirectKind : DirectAbiKind.None;

        _module.PublishTierMetadataLocked(
            f,
            a.CompiledFunction,
            a.TargetStep.Options,
            a.Image,
            a.CodeBlock,
            a.UpgradedBatchSimdBlock,
            directPtr,
            directKind,
            a.CallFlags);

        if (_latestCompiledIr is not null)
            Volatile.Write(ref _latestCompiledIr[f], a.CompiledFunction);

        if (a.IsFinalStep && !a.IsDeoptRecompile)
            Interlocked.Decrement(ref _functionsBelowMaxTier);

        bool wasTracking = _trackingDeopt[f];
        bool nowTracking = a.HasActiveDeoptGuard;
        if (!wasTracking && nowTracking)
        {
            _trackingDeopt[f] = true;
            Interlocked.Increment(ref _functionsTrackingDeopt);
        }
        else if (wasTracking && !nowTracking)
        {
            _trackingDeopt[f] = false;
            Interlocked.Decrement(ref _functionsTrackingDeopt);
        }

        _tierCounters[f] = a.IsFinalStep ? long.MaxValue : a.TargetStep.ThresholdToNext;
        if (_deoptCounters is not null)
            _deoptCounters[f] = nowTracking ? _options.DeoptMissThreshold : long.MaxValue;
        Volatile.Write(ref _currentStep[f], a.TargetStepIndex);

        bool moduleHasActiveWork = Volatile.Read(ref _functionsBelowMaxTier) > 0
            || Volatile.Read(ref _functionsTrackingDeopt) > 0;
        var prevSlot = Volatile.Read(ref _slots[f]);
        var callees = _reachableCallees[f];
        bool needsPoll = !a.IsFinalStep || nowTracking || (callees is not null && moduleHasActiveWork);
        var newSlot = new FunctionDispatchSlot(
            version: prevSlot.Version + 1,
            stdPtr: stdPtr,
            directPtr: directPtr,
            directKind: directKind,
            callFlags: a.CallFlags,
            level: a.TargetStep.ReportedLevel,
            isInterpreted: false,
            needsTierPoll: needsPoll,
            isFinalized: !needsPoll,
            reachableCallees: needsPoll ? callees : null);

        Volatile.Write(ref _slots[f], newSlot);
        moduleFinalized = !moduleHasActiveWork;
        return true;
    }

    private void OnAllFunctionsFinalized()
    {
        for (int f = 0; f < _slots.Length; f++)
        {
            var slot = Volatile.Read(ref _slots[f]);
            if (!slot.IsFinalized)
                Volatile.Write(ref _slots[f], slot.WithFinalized());
        }

        if (!_retainIr)
            Volatile.Write(ref _sourceIr, null);
    }
}
#endif
