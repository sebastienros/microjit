using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using MicroJit.Runtime;

namespace MicroJit.Ir;

/// <summary>
/// Target-independent IR optimization pipeline powering <see cref="OptimizationLevel.O2"/>,
/// <see cref="OptimizationLevel.O3"/>, <see cref="OptimizationLevel.Os"/>, <see cref="OptimizationLevel.Oz"/>,
/// and the optimizing <see cref="JitBackendKind.Interpreter"/> path.
/// </summary>
/// <remarks>
/// All passes preserve exact trap ordering, integer wraparound, and IEEE-754 semantics
/// (unless <see cref="OptimizationOptions.AllowFpContraction"/> or non-strict recursion depth inlining is enabled)
/// and produce verified-valid SSA/CFG IR accepted by <see cref="IrVerifier.Verify"/>.
/// </remarks>
internal static class IrOptimizer
{
    private const int MaxInlineExpansionSites = 64;

    public static IrModule OptimizeModule(IrModule module, OptimizationOptions options)
    {
        if (!options.HasAnyIrOptimizations || module.Functions.Length == 0)
            return module;

        int fnCount = module.Functions.Length;
        bool allowInline = !options.StrictRecursionDepth && (options.MaxInlineInstructions > 0 || options.InlineSingleCaller);
        int[]? callCounts = null;
        bool[]? nonRecursive = null;
        int[] order;

        if (allowInline && fnCount > 1)
        {
            AnalyzeCallGraph(module, out callCounts, out nonRecursive, out order);
        }
        else
        {
            order = new int[fnCount];
            for (int i = 0; i < fnCount; i++)
                order[i] = i;
        }

        var working = new IrFunction[fnCount];
        for (int i = 0; i < fnCount; i++)
            working[i] = module.Functions[i];

        bool anyChanged = false;
        for (int k = 0; k < fnCount; k++)
        {
            int f = order[k];
            var orig = working[f];
            var optFn = OptimizeFunctionCore(module, working, orig, options, callCounts, nonRecursive);
            if (!ReferenceEquals(optFn, orig))
            {
                working[f] = optFn;
                anyChanged = true;
            }
        }

        if (!anyChanged)
            return module;

        return new IrModule(
            ImmutableArray.Create(working),
            module.ConstData,
            module.ExpectedHelpers);
    }

    public static IrFunction OptimizeFunction(IrModule module, int funcIndex, OptimizationOptions options)
    {
        var orig = module.Functions[funcIndex];
        if (!options.HasAnyIrOptimizations)
            return orig;

        int fnCount = module.Functions.Length;
        bool allowInline = !options.StrictRecursionDepth && (options.MaxInlineInstructions > 0 || options.InlineSingleCaller);
        int[]? callCounts = null;
        bool[]? nonRecursive = null;
        if (allowInline && fnCount > 1)
            AnalyzeCallGraph(module, out callCounts, out nonRecursive, out _);

        var funcs = new IrFunction[fnCount];
        for (int i = 0; i < fnCount; i++)
            funcs[i] = module.Functions[i];

        return OptimizeFunctionCore(module, funcs, orig, options, callCounts, nonRecursive);
    }

    private static IrFunction OptimizeFunctionCore(
        IrModule module,
        IrFunction[] currentFuncs,
        IrFunction fn,
        OptimizationOptions opt,
        int[]? callCounts,
        bool[]? nonRecursive)
    {
        int maxInsns = opt.MaxIrOptimizerInstructions;
        if (maxInsns > 0 && fn.Instructions.Length > maxInsns)
            return fn;

        var state = new MutableFunction(fn);
        bool changed = false;

        // 1. Non-recursive CallLocal inlining
        if (!opt.StrictRecursionDepth
            && currentFuncs.Length > 1
            && (opt.MaxInlineInstructions > 0 || opt.InlineSingleCaller)
            && nonRecursive is not null
            && callCounts is not null)
        {
            if (TryInlineCallLocals(state, currentFuncs, opt, callCounts, nonRecursive))
                changed = true;
        }

        // Respect anti-DoS ceiling after inlining before heavy passes
        int postInlineLimit = maxInsns > 0 ? Math.Max(maxInsns, 4096) : int.MaxValue;
        if (state.Instrs.Count > postInlineLimit)
            return changed ? Compact(state) : fn;

        // 2. Round 1: Local forwarding -> ConstFold/Algebraic -> If-Conversion -> Local forwarding -> CFG/DCE
        if (opt.EnableLocalForwarding && RunLocalForwarding(state))
            changed = true;

        if ((opt.EnableConstantFoldingAndAlgebraic || opt.AllowFpContraction)
            && RunConstFoldAndAlgebraic(state, module, opt))
            changed = true;

        if (opt.EnableIfConversion && RunIfConversion(state))
        {
            changed = true;
            if (opt.EnableLocalForwarding)
                RunLocalForwarding(state);
        }

        if (opt.EnableDeadCodeAndCfgCleanup && RunDceAndCfgCleanup(state))
            changed = true;

        // 3. Global Dominator GVN + Safe Load CSE
        if (opt.EnableValueNumberingAndLoadCse && RunGvnAndLoadCse(state))
        {
            changed = true;
            if (opt.EnableConstantFoldingAndAlgebraic || opt.AllowFpContraction)
                RunConstFoldAndAlgebraic(state, module, opt);
        }

        // 4. Loop-Invariant Code Motion (LICM)
        if (opt.EnableLoopInvariantCodeMotion && RunLicm(state))
            changed = true;

        // 5. Counted Loop Unrolling (+ sound CheckFuel coalescing at O3)
        if (opt.MaxLoopUnrollFactor > 1 && state.Instrs.Count <= postInlineLimit)
        {
            if (RunLoopUnrolling(state, opt))
            {
                changed = true;
                if (opt.EnableLocalForwarding)
                    RunLocalForwarding(state);
                if (opt.EnableConstantFoldingAndAlgebraic || opt.AllowFpContraction)
                    RunConstFoldAndAlgebraic(state, module, opt);
                if (opt.EnableValueNumberingAndLoadCse)
                    RunGvnAndLoadCse(state);
            }
        }

        // 6. Final cleanup & dense compaction
        if (opt.EnableDeadCodeAndCfgCleanup && RunDceAndCfgCleanup(state))
            changed = true;

        return changed ? Compact(state) : fn;
    }

    // =========================================================================
    // Mutable Working Representation
    // =========================================================================

    private sealed class MutableFunction
    {
        public readonly int Id;
        public readonly string Name;
        public readonly IrFunctionSignature Signature;
        public readonly bool IsVoidReturn;
        public List<IrType> Locals;
        public List<IrInstruction> Instrs;
        public List<IrType> ValueTypes;
        public int LabelCount;
        public List<IrSwitchTable> SwitchTables;
        public List<IrCallArgs> CallArgs;

        public MutableFunction(IrFunction fn)
        {
            Id = fn.Id;
            Name = fn.Name;
            Signature = fn.Signature;
            IsVoidReturn = fn.Signature.ReturnType == IrType.Void;
            Locals = new List<IrType>(fn.Locals);
            Instrs = new List<IrInstruction>(fn.Instructions);
            ValueTypes = new List<IrType>(fn.ValueTypes);
            LabelCount = fn.LabelCount;
            SwitchTables = new List<IrSwitchTable>(fn.SwitchTables.Length);
            for (int i = 0; i < fn.SwitchTables.Length; i++)
            {
                var st = fn.SwitchTables[i];
                var targetsCopy = new int[st.TargetLabels.Length];
                Array.Copy(st.TargetLabels, targetsCopy, targetsCopy.Length);
                SwitchTables.Add(new IrSwitchTable(st.DefaultLabel, targetsCopy));
            }
            CallArgs = new List<IrCallArgs>(fn.CallArgs.Length);
            for (int i = 0; i < fn.CallArgs.Length; i++)
            {
                var ca = fn.CallArgs[i];
                var argsCopy = new int[ca.ArgValueIds.Length];
                Array.Copy(ca.ArgValueIds, argsCopy, argsCopy.Length);
                CallArgs.Add(new IrCallArgs(argsCopy));
            }
        }

        public int AllocValue(IrType type)
        {
            int id = ValueTypes.Count;
            ValueTypes.Add(type);
            return id;
        }

        public int AllocLocal(IrType type)
        {
            int id = Locals.Count;
            Locals.Add(type);
            return id;
        }

        public int AllocLabel() => LabelCount++;
    }

    // =========================================================================
    // Opcode Property Classification (Single Source of Truth)
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetSsaOperandMask(IrOp op, bool isVoidReturn)
    {
        return op switch
        {
            // No SSA operands
            IrOp.Nop or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64
                or IrOp.Arg or IrOp.LoadLocal or IrOp.BufLen or IrOp.DataLen
                or IrOp.Label or IrOp.Jump or IrOp.CheckFuel or IrOp.Trap
                or IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper => 0,

            // Only Src1 is SSA (Src0 is local index)
            IrOp.StoreLocal => 0b010,

            // Only Src0 is SSA (Src1 is label ID, writable flag, or unused)
            IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.Switch
                or IrOp.CheckBufWindow
                or IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.WindowLoadI32
                or IrOp.WindowLoadI64 or IrOp.WindowLoadF32 or IrOp.WindowLoadF64
                or IrOp.BufLoadU8 or IrOp.BufLoadU16 or IrOp.BufLoadI32
                or IrOp.BufLoadI64 or IrOp.BufLoadF32 or IrOp.BufLoadF64
                or IrOp.DataLoadU8 or IrOp.DataLoadU16 or IrOp.DataLoadF32 or IrOp.DataLoadI64
                or IrOp.FindCharBitmapU16 or IrOp.SkipCharBitmapU16
                or IrOp.NegI32 or IrOp.NegI64 or IrOp.ClzI32 or IrOp.CtzI32 or IrOp.PopcntI32
                or IrOp.ClzI64 or IrOp.CtzI64 or IrOp.PopcntI64
                or IrOp.NegF32 or IrOp.SqrtF32 or IrOp.AbsF32 or IrOp.FloorF32 or IrOp.CeilF32
                or IrOp.NegF64 or IrOp.SqrtF64 or IrOp.AbsF64 or IrOp.FloorF64 or IrOp.CeilF64
                or IrOp.SinF64 or IrOp.CosF64 or IrOp.TanF64 or IrOp.AsinF64 or IrOp.AcosF64
                or IrOp.AtanF64 or IrOp.SinhF64 or IrOp.CoshF64 or IrOp.TanhF64
                or IrOp.ExpF64 or IrOp.LogF64 or IrOp.Log10F64 or IrOp.Log2F64
                or IrOp.I32ToI64 or IrOp.I32ToI64U or IrOp.I64ToI32
                or IrOp.I32ToF32 or IrOp.I64ToF32 or IrOp.F32ToI32 or IrOp.F32ToI64
                or IrOp.F32ToF64 or IrOp.F64ToF32
                or IrOp.I32ToF64 or IrOp.I64ToF64 or IrOp.F64ToI32 or IrOp.F64ToI64
                or IrOp.BitCastI32ToF32 or IrOp.BitCastF32ToI32
                or IrOp.BitCastI64ToF64 or IrOp.BitCastF64ToI64 => 0b001,

            IrOp.Return => isVoidReturn ? 0 : 0b001,

            // Src0, Src1, Src2 are SSA
            IrOp.SelectI32 or IrOp.SelectI64 or IrOp.SelectF32 or IrOp.SelectF64
                or IrOp.FmaF32 or IrOp.FmaF64
                or IrOp.MatchBytes or IrOp.CopyDataToBuf
                or IrOp.FindCharRangeU16 or IrOp.SkipCharRangeU16 => 0b111,

            // All remaining ops are binary (Src0, Src1 are SSA):
            // ALU, Div/Rem, Bitwise, Shifts, Min/Max/Pow/Atan2, Comparisons, BufStore*, WindowStore*, FindCharU16, FindByteU8
            _ => 0b011,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTerminator(IrOp op)
        => op is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUnconditionalTerminator(IrOp op)
        => op is IrOp.Jump or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsExpensiveLibm(IrOp op)
        => op is IrOp.SinF64 or IrOp.CosF64 or IrOp.TanF64 or IrOp.AsinF64 or IrOp.AcosF64 or IrOp.AtanF64
            or IrOp.SinhF64 or IrOp.CoshF64 or IrOp.TanhF64 or IrOp.ExpF64 or IrOp.LogF64 or IrOp.Log10F64
            or IrOp.Log2F64 or IrOp.PowF64 or IrOp.Atan2F64;

    /// <summary>
    /// Returns true iff the instruction has NO side effects, CANNOT trap, and depends ONLY on its SSA operands
    /// (and immutable function arguments / constant data length). Safe for DCE, GVN, and speculative hoisting.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPureTrapFree(IrOp op)
    {
        return op switch
        {
            IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.Arg or IrOp.DataLen
                or IrOp.AddI32 or IrOp.SubI32 or IrOp.MulI32 or IrOp.NegI32
                or IrOp.AndI32 or IrOp.OrI32 or IrOp.XorI32 or IrOp.ShlI32 or IrOp.ShrSI32 or IrOp.ShrUI32
                or IrOp.ClzI32 or IrOp.CtzI32 or IrOp.PopcntI32
                or IrOp.AddI64 or IrOp.SubI64 or IrOp.MulI64 or IrOp.NegI64
                or IrOp.AndI64 or IrOp.OrI64 or IrOp.XorI64 or IrOp.ShlI64 or IrOp.ShrSI64 or IrOp.ShrUI64
                or IrOp.ClzI64 or IrOp.CtzI64 or IrOp.PopcntI64
                or IrOp.AddF32 or IrOp.SubF32 or IrOp.MulF32 or IrOp.DivF32
                or IrOp.NegF32 or IrOp.SqrtF32 or IrOp.AbsF32 or IrOp.FloorF32 or IrOp.CeilF32
                or IrOp.MinF32 or IrOp.MaxF32 or IrOp.FmaF32
                or IrOp.AddF64 or IrOp.SubF64 or IrOp.MulF64 or IrOp.DivF64
                or IrOp.NegF64 or IrOp.SqrtF64 or IrOp.AbsF64 or IrOp.FloorF64 or IrOp.CeilF64
                or IrOp.MinF64 or IrOp.MaxF64 or IrOp.FmaF64
                or IrOp.SinF64 or IrOp.CosF64 or IrOp.TanF64 or IrOp.AsinF64 or IrOp.AcosF64 or IrOp.AtanF64
                or IrOp.SinhF64 or IrOp.CoshF64 or IrOp.TanhF64 or IrOp.ExpF64 or IrOp.LogF64 or IrOp.Log10F64
                or IrOp.Log2F64 or IrOp.PowF64 or IrOp.Atan2F64
                or IrOp.I32ToI64 or IrOp.I32ToI64U or IrOp.I64ToI32
                or IrOp.I32ToF32 or IrOp.I64ToF32 or IrOp.F32ToI32 or IrOp.F32ToI64
                or IrOp.F32ToF64 or IrOp.F64ToF32
                or IrOp.I32ToF64 or IrOp.I64ToF64 or IrOp.F64ToI32 or IrOp.F64ToI64
                or IrOp.BitCastI32ToF32 or IrOp.BitCastF32ToI32
                or IrOp.BitCastI64ToF64 or IrOp.BitCastF64ToI64
                or IrOp.EqI32 or IrOp.NeI32 or IrOp.LtSI32 or IrOp.LeSI32 or IrOp.GtSI32 or IrOp.GeSI32
                or IrOp.LtUI32 or IrOp.LeUI32 or IrOp.GtUI32 or IrOp.GeUI32
                or IrOp.EqI64 or IrOp.NeI64 or IrOp.LtSI64 or IrOp.LeSI64 or IrOp.GtSI64 or IrOp.GeSI64
                or IrOp.LtUI64 or IrOp.LeUI64 or IrOp.GtUI64 or IrOp.GeUI64
                or IrOp.EqF32 or IrOp.NeF32 or IrOp.LtF32 or IrOp.LeF32 or IrOp.GtF32 or IrOp.GeF32
                or IrOp.EqF64 or IrOp.NeF64 or IrOp.LtF64 or IrOp.LeF64 or IrOp.GtF64 or IrOp.GeF64
                or IrOp.SelectI32 or IrOp.SelectI64 or IrOp.SelectF32 or IrOp.SelectF64 => true,
            _ => false,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWindowLoad(IrOp op)
        => op is IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.WindowLoadI32
            or IrOp.WindowLoadI64 or IrOp.WindowLoadF32 or IrOp.WindowLoadF64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBufLoad(IrOp op)
        => op is IrOp.BufLoadU8 or IrOp.BufLoadU16 or IrOp.BufLoadI32
            or IrOp.BufLoadI64 or IrOp.BufLoadF32 or IrOp.BufLoadF64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDataLoad(IrOp op)
        => op is IrOp.DataLoadU8 or IrOp.DataLoadU16 or IrOp.DataLoadF32 or IrOp.DataLoadI64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MayMutateBufferMemory(IrOp op)
        => op is IrOp.BufStoreU8 or IrOp.BufStoreU16 or IrOp.BufStoreI32 or IrOp.BufStoreI64 or IrOp.BufStoreF32 or IrOp.BufStoreF64
            or IrOp.WindowStoreU8 or IrOp.WindowStoreU16 or IrOp.WindowStoreI32 or IrOp.WindowStoreI64 or IrOp.WindowStoreF32 or IrOp.WindowStoreF64
            or IrOp.CopyDataToBuf or IrOp.CallLocal or IrOp.CallHelper or IrOp.TailCallLocal;

    /// <summary>
    /// Returns true if the instruction is dead-code-eliminable when its destination SSA value has zero uses.
    /// Includes all pure trap-free ops plus <see cref="IrOp.LoadLocal"/> and <see cref="IrOp.WindowLoadU8"/>..F64
    /// (which are statically proved never to trap and have no side effects).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanDeleteIfUnused(IrOp op)
        => IsPureTrapFree(op) || op == IrOp.LoadLocal || IsWindowLoad(op);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanTrapOrHaveSideEffect(IrOp op)
        => !CanDeleteIfUnused(op) && op != IrOp.Nop && op != IrOp.Label;

    private static IrInstruction RewriteOperands(in IrInstruction ins, int[] alias, bool isVoidReturn, List<IrCallArgs> callArgs)
    {
        int mask = GetSsaOperandMask(ins.Op, isVoidReturn);
        int s0 = ins.Src0;
        int s1 = ins.Src1;
        int s2 = ins.Src2;
        bool changed = false;

        if ((mask & 1) != 0 && (uint)s0 < (uint)alias.Length)
        {
            int r = ResolveAlias(alias, s0);
            if (r != s0) { s0 = r; changed = true; }
        }
        if ((mask & 2) != 0 && (uint)s1 < (uint)alias.Length)
        {
            int r = ResolveAlias(alias, s1);
            if (r != s1) { s1 = r; changed = true; }
        }
        if ((mask & 4) != 0 && (uint)s2 < (uint)alias.Length)
        {
            int r = ResolveAlias(alias, s2);
            if (r != s2) { s2 = r; changed = true; }
        }

        if (ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
        {
            var args = callArgs[ins.Src0].ArgValueIds;
            for (int a = 0; a < args.Length; a++)
            {
                int orig = args[a];
                if ((uint)orig < (uint)alias.Length)
                {
                    int r = ResolveAlias(alias, orig);
                    if (r != orig) args[a] = r;
                }
            }
        }

        if (!changed)
            return ins;

        return new IrInstruction
        {
            Op = ins.Op,
            ResultType = ins.ResultType,
            Dest = ins.Dest,
            Src0 = s0,
            Src1 = s1,
            Src2 = s2,
            Aux = ins.Aux,
            Imm = ins.Imm,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ResolveAlias(int[] alias, int v)
    {
        int cur = v;
        while ((uint)cur < (uint)alias.Length && alias[cur] != cur)
            cur = alias[cur];
        // Path compression
        int p = v;
        while ((uint)p < (uint)alias.Length && alias[p] != cur)
        {
            int next = alias[p];
            alias[p] = cur;
            p = next;
        }
        return cur;
    }

    private static void ApplyAliases(MutableFunction fn, int[] alias)
    {
        var instrs = fn.Instrs;
        for (int i = 0; i < instrs.Count; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.Nop) continue;
            instrs[i] = RewriteOperands(in ins, alias, fn.IsVoidReturn, fn.CallArgs);
        }
    }

    private static int[] CreateIdentityAlias(int count)
    {
        var arr = new int[count];
        for (int i = 0; i < count; i++)
            arr[i] = i;
        return arr;
    }

    // =========================================================================
    // Call Graph Analysis (Non-Recursive Eligibility & Bottom-Up Post-Order)
    // =========================================================================

    private static void AnalyzeCallGraph(
        IrModule module,
        out int[] callCounts,
        out bool[] nonRecursive,
        out int[] postOrder)
    {
        int n = module.Functions.Length;
        callCounts = new int[n];
        nonRecursive = new bool[n];
        var adj = new List<int>[n];
        for (int i = 0; i < n; i++)
            adj[i] = new List<int>();

        for (int f = 0; f < n; f++)
        {
            var instrs = module.Functions[f].Instructions;
            for (int i = 0; i < instrs.Length; i++)
            {
                var op = instrs[i].Op;
                if (op is IrOp.CallLocal or IrOp.TailCallLocal)
                {
                    int target = instrs[i].Aux;
                    callCounts[target]++;
                    if (!adj[f].Contains(target))
                        adj[f].Add(target);
                }
            }
        }

        // Compute post-order (callees before callers) and exact reachability-cycle check
        // state: 0 = unvisited, 1 = on stack, 2 = done
        var visitState = new byte[n];
        var hasCycleReachable = new bool[n];
        var orderList = new List<int>(n);

        void Dfs(int u)
        {
            visitState[u] = 1;
            var edges = adj[u];
            for (int i = 0; i < edges.Count; i++)
            {
                int v = edges[i];
                if (visitState[v] == 1)
                {
                    hasCycleReachable[u] = true;
                }
                else
                {
                    if (visitState[v] == 0)
                        Dfs(v);
                    if (hasCycleReachable[v])
                        hasCycleReachable[u] = true;
                }
            }
            visitState[u] = 2;
            orderList.Add(u);
        }

        for (int i = 0; i < n; i++)
        {
            if (visitState[i] == 0)
                Dfs(i);
        }

        // Second pass for mutual recursion where a node finished before a cycle-propagating sibling
        bool prop = true;
        while (prop)
        {
            prop = false;
            for (int u = 0; u < n; u++)
            {
                if (hasCycleReachable[u]) continue;
                var edges = adj[u];
                for (int i = 0; i < edges.Count; i++)
                {
                    if (hasCycleReachable[edges[i]])
                    {
                        hasCycleReachable[u] = true;
                        prop = true;
                        break;
                    }
                }
            }
        }

        for (int i = 0; i < n; i++)
            nonRecursive[i] = !hasCycleReachable[i];

        postOrder = orderList.ToArray();
    }

    // =========================================================================
    // Pass 1: Non-Recursive CallLocal Inlining
    // =========================================================================

    private static bool TryInlineCallLocals(
        MutableFunction caller,
        IrFunction[] funcs,
        OptimizationOptions opt,
        int[] callCounts,
        bool[] nonRecursive)
    {
        int maxInline = opt.MaxInlineInstructions;
        int singleCallerCap = Math.Max(maxInline * 4, 160);
        int callerBudget = opt.MaxIrOptimizerInstructions > 0
            ? Math.Max(opt.MaxIrOptimizerInstructions, 4096)
            : 8192;

        // Quick scan to see if any eligible CallLocal exists
        bool anyCandidate = false;
        for (int i = 0; i < caller.Instrs.Count; i++)
        {
            var ins = caller.Instrs[i];
            if (ins.Op == IrOp.CallLocal && IsCalleeInlineable(caller.Id, funcs[ins.Aux], maxInline, opt.InlineSingleCaller, singleCallerCap, callCounts, nonRecursive))
            {
                anyCandidate = true;
                break;
            }
        }

        if (!anyCandidate)
            return false;

        var newInstrs = new List<IrInstruction>(caller.Instrs.Count + 64);
        var alias = new Dictionary<int, int>();
        int inlinedCount = 0;

        for (int i = 0; i < caller.Instrs.Count; i++)
        {
            var ins = caller.Instrs[i];
            if (alias.Count > 0)
                ins = RewriteWithMap(in ins, alias, caller.IsVoidReturn, caller.CallArgs);

            if (ins.Op == IrOp.CallLocal
                && inlinedCount < MaxInlineExpansionSites
                && newInstrs.Count + funcs[ins.Aux].Instructions.Length <= callerBudget
                && IsCalleeInlineable(caller.Id, funcs[ins.Aux], maxInline, opt.InlineSingleCaller, singleCallerCap, callCounts, nonRecursive))
            {
                var callee = funcs[ins.Aux];
                var argIds = caller.CallArgs[ins.Src0].ArgValueIds;
                InlineCallee(caller, callee, argIds, ins.Dest, newInstrs, alias);
                inlinedCount++;
                continue;
            }

            newInstrs.Add(ins);
        }

        if (inlinedCount == 0)
            return false;

        caller.Instrs = newInstrs;
        return true;
    }

    private static bool IsCalleeInlineable(
        int callerId,
        IrFunction callee,
        int maxInline,
        bool inlineSingleCaller,
        int singleCallerCap,
        int[] callCounts,
        bool[] nonRecursive)
    {
        if (callee.Id == callerId || !nonRecursive[callee.Id])
            return false;

        int len = callee.Instructions.Length;
        bool withinBudget = len <= maxInline || (inlineSingleCaller && callCounts[callee.Id] == 1 && len <= singleCallerCap);
        if (!withinBudget)
            return false;

        // Skip callees with TailCallLocal so tail-call stack depth semantics stay exact
        for (int i = 0; i < len; i++)
        {
            if (callee.Instructions[i].Op == IrOp.TailCallLocal)
                return false;
        }

        return true;
    }

    private static void InlineCallee(
        MutableFunction caller,
        IrFunction callee,
        int[] callerArgIds,
        int callDestValId,
        List<IrInstruction> output,
        Dictionary<int, int> callerAlias)
    {
        var cInstrs = callee.Instructions;
        int returnCount = 0;
        for (int i = 0; i < cInstrs.Length; i++)
        {
            if (cInstrs[i].Op == IrOp.Return)
                returnCount++;
        }

        bool singleEndReturn = returnCount == 1 && cInstrs[cInstrs.Length - 1].Op == IrOp.Return;

        // Allocate remapped locals & zero-initialize them so loop-inlined callees always see fresh 0-initialized locals!
        int localBase = caller.Locals.Count;
        for (int l = 0; l < callee.Locals.Length; l++)
        {
            var lt = callee.Locals[l];
            int mappedLoc = caller.AllocLocal(lt);
            int zeroVal = caller.AllocValue(lt);
            output.Add(new IrInstruction
            {
                Op = ZeroConstOpFor(lt),
                ResultType = lt,
                Dest = zeroVal,
                Imm = 0,
            });
            output.Add(new IrInstruction
            {
                Op = IrOp.StoreLocal,
                ResultType = IrType.Void,
                Dest = -1,
                Src0 = mappedLoc,
                Src1 = zeroVal,
            });
        }

        // Allocate remapped labels
        int labelBase = caller.LabelCount;
        caller.LabelCount += callee.LabelCount;

        int exitLabel = -1;
        int retLocal = -1;
        bool calleeHasReturnVal = callee.Signature.ReturnType != IrType.Void;
        if (!singleEndReturn)
        {
            exitLabel = caller.AllocLabel();
            if (calleeHasReturnVal && callDestValId >= 0)
                retLocal = caller.AllocLocal(callee.Signature.ReturnType);
        }

        // Remap callee SwitchTables
        int switchBase = caller.SwitchTables.Count;
        for (int s = 0; s < callee.SwitchTables.Length; s++)
        {
            var st = callee.SwitchTables[s];
            var remappedTargets = new int[st.TargetLabels.Length];
            for (int t = 0; t < remappedTargets.Length; t++)
                remappedTargets[t] = st.TargetLabels[t] + labelBase;
            caller.SwitchTables.Add(new IrSwitchTable(st.DefaultLabel + labelBase, remappedTargets));
        }

        // Map callee SSA value IDs -> caller SSA value IDs
        var valMap = new int[callee.ValueTypes.Length];
        Array.Fill(valMap, -1);

        bool calleeIsVoid = !calleeHasReturnVal;

        for (int i = 0; i < cInstrs.Length; i++)
        {
            ref readonly var ci = ref cInstrs[i];

            if (ci.Op == IrOp.Arg)
            {
                // Bind callee Arg directly to the caller's argument SSA value!
                valMap[ci.Dest] = callerArgIds[ci.Src0];
                continue;
            }

            if (ci.Op == IrOp.Return)
            {
                int mappedRetVal = calleeHasReturnVal ? valMap[ci.Src0] : -1;
                if (singleEndReturn)
                {
                    if (calleeHasReturnVal && callDestValId >= 0)
                        callerAlias[callDestValId] = mappedRetVal;
                }
                else
                {
                    if (retLocal >= 0)
                    {
                        output.Add(new IrInstruction
                        {
                            Op = IrOp.StoreLocal,
                            ResultType = IrType.Void,
                            Dest = -1,
                            Src0 = retLocal,
                            Src1 = mappedRetVal,
                        });
                    }
                    output.Add(new IrInstruction
                    {
                        Op = IrOp.Jump,
                        ResultType = IrType.Void,
                        Dest = -1,
                        Src0 = exitLabel,
                    });
                }
                continue;
            }

            int newDest = -1;
            if (ci.Dest >= 0)
            {
                newDest = caller.AllocValue(ci.ResultType);
                valMap[ci.Dest] = newDest;
            }

            int mask = GetSsaOperandMask(ci.Op, calleeIsVoid);
            int s0 = (mask & 1) != 0 ? valMap[ci.Src0] : ci.Src0;
            int s1 = (mask & 2) != 0 ? valMap[ci.Src1] : ci.Src1;
            int s2 = (mask & 4) != 0 ? valMap[ci.Src2] : ci.Src2;
            int aux = ci.Aux;

            switch (ci.Op)
            {
                case IrOp.LoadLocal:
                case IrOp.StoreLocal:
                    s0 += localBase;
                    break;
                case IrOp.Label:
                case IrOp.Jump:
                    s0 += labelBase;
                    break;
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                    s1 += labelBase;
                    break;
                case IrOp.Switch:
                    aux += switchBase;
                    break;
                case IrOp.CallLocal:
                case IrOp.CallHelper:
                {
                    var cArgs = callee.CallArgs[ci.Src0].ArgValueIds;
                    var mappedArgs = new int[cArgs.Length];
                    for (int a = 0; a < cArgs.Length; a++)
                        mappedArgs[a] = valMap[cArgs[a]];
                    s0 = caller.CallArgs.Count;
                    caller.CallArgs.Add(new IrCallArgs(mappedArgs));
                    break;
                }
            }

            output.Add(new IrInstruction
            {
                Op = ci.Op,
                ResultType = ci.ResultType,
                Dest = newDest,
                Src0 = s0,
                Src1 = s1,
                Src2 = s2,
                Aux = aux,
                Imm = ci.Imm,
            });
        }

        if (!singleEndReturn)
        {
            output.Add(new IrInstruction
            {
                Op = IrOp.Label,
                ResultType = IrType.Void,
                Dest = -1,
                Src0 = exitLabel,
            });

            if (retLocal >= 0 && callDestValId >= 0)
            {
                output.Add(new IrInstruction
                {
                    Op = IrOp.LoadLocal,
                    ResultType = callee.Signature.ReturnType,
                    Dest = callDestValId,
                    Src0 = retLocal,
                });
            }
        }
    }

    private static IrInstruction RewriteWithMap(in IrInstruction ins, Dictionary<int, int> map, bool isVoidReturn, List<IrCallArgs> callArgs)
    {
        int Resolve(int v)
        {
            while (map.TryGetValue(v, out int next) && next != v)
                v = next;
            return v;
        }

        int mask = GetSsaOperandMask(ins.Op, isVoidReturn);
        int s0 = (mask & 1) != 0 ? Resolve(ins.Src0) : ins.Src0;
        int s1 = (mask & 2) != 0 ? Resolve(ins.Src1) : ins.Src1;
        int s2 = (mask & 4) != 0 ? Resolve(ins.Src2) : ins.Src2;

        if (ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
        {
            var args = callArgs[ins.Src0].ArgValueIds;
            for (int a = 0; a < args.Length; a++)
                args[a] = Resolve(args[a]);
        }

        if (s0 == ins.Src0 && s1 == ins.Src1 && s2 == ins.Src2)
            return ins;

        return new IrInstruction
        {
            Op = ins.Op,
            ResultType = ins.ResultType,
            Dest = ins.Dest,
            Src0 = s0,
            Src1 = s1,
            Src2 = s2,
            Aux = ins.Aux,
            Imm = ins.Imm,
        };
    }

    // =========================================================================
    // Pass 2: Local-to-SSA Promotion & Intra-Block Store-to-Load Forwarding
    // =========================================================================

    private static bool RunLocalForwarding(MutableFunction fn)
    {
        int localCount = fn.Locals.Count;
        if (localCount == 0)
            return false;

        var instrs = fn.Instrs;
        int n = instrs.Count;
        bool changed = false;

        // Pass 2a: Count stores & loads per local
        var storeCount = new int[localCount];
        var loadCount = new int[localCount];
        var singleStoreIdx = new int[localCount];
        Array.Fill(singleStoreIdx, -1);

        for (int i = 0; i < n; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.StoreLocal)
            {
                int loc = ins.Src0;
                storeCount[loc]++;
                singleStoreIdx[loc] = i;
            }
            else if (ins.Op == IrOp.LoadLocal)
            {
                loadCount[ins.Src0]++;
            }
        }

        // Check if any single-store local needs dominance analysis
        bool hasSingleStoreWithLoads = false;
        for (int loc = 0; loc < localCount; loc++)
        {
            if (storeCount[loc] == 1 && loadCount[loc] > 0)
            {
                hasSingleStoreWithLoads = true;
                break;
            }
        }

        CfgInfo? cfg = hasSingleStoreWithLoads ? BuildCfg(fn) : null;
        var alias = CreateIdentityAlias(fn.ValueTypes.Count);
        bool anyAlias = false;

        // Determine which single-store locals dominate all their loads
        var promotedVal = new int[localCount];
        Array.Fill(promotedVal, -1);
        for (int loc = 0; loc < localCount; loc++)
        {
            if (storeCount[loc] == 1 && loadCount[loc] > 0)
            {
                int sIdx = singleStoreIdx[loc];
                int sBlock = cfg!.InstrToBlock[sIdx];
                if (!cfg.Reachable[sBlock])
                    continue;

                bool dominatesAll = true;
                for (int i = 0; i < n; i++)
                {
                    if (instrs[i].Op == IrOp.LoadLocal && instrs[i].Src0 == loc)
                    {
                        int lBlock = cfg.InstrToBlock[i];
                        if (!cfg.Reachable[lBlock])
                            continue;
                        if (sBlock == lBlock)
                        {
                            if (sIdx >= i) { dominatesAll = false; break; }
                        }
                        else if (!cfg.Dominates(sBlock, lBlock))
                        {
                            dominatesAll = false;
                            break;
                        }
                    }
                }

                if (dominatesAll)
                {
                    promotedVal[loc] = instrs[sIdx].Src1;
                    instrs[sIdx] = default; // Nop
                    changed = true;
                }
            }
        }

        // Replace 0-store loads with Const(0) and promoted single-store loads with their SSA value
        for (int i = 0; i < n; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.LoadLocal)
            {
                int loc = ins.Src0;
                if (storeCount[loc] == 0)
                {
                    var lt = fn.Locals[loc];
                    instrs[i] = new IrInstruction
                    {
                        Op = ZeroConstOpFor(lt),
                        ResultType = lt,
                        Dest = ins.Dest,
                        Imm = 0,
                    };
                    changed = true;
                }
                else if (promotedVal[loc] >= 0)
                {
                    alias[ins.Dest] = ResolveAlias(alias, promotedVal[loc]);
                    instrs[i] = default; // Nop
                    anyAlias = true;
                    changed = true;
                }
            }
        }

        if (anyAlias)
        {
            ApplyAliases(fn, alias);
            anyAlias = false;
            alias = CreateIdentityAlias(fn.ValueTypes.Count);
        }

        // Pass 2b: Intra-block store-to-load forwarding & dead overwritten store elimination
        var knownVal = new int[localCount];
        var pendingStore = new int[localCount];
        Array.Fill(knownVal, -1);
        Array.Fill(pendingStore, -1);

        for (int i = 0; i < n; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.Nop)
                continue;

            if (ins.Op == IrOp.Label)
            {
                Array.Fill(knownVal, -1);
                Array.Fill(pendingStore, -1);
                continue;
            }

            if (ins.Op == IrOp.StoreLocal)
            {
                int loc = ins.Src0;
                int val = ResolveAlias(alias, ins.Src1);
                if (knownVal[loc] == val)
                {
                    instrs[i] = default; // Redundant store of exact same value
                    changed = true;
                    continue;
                }
                if (pendingStore[loc] >= 0)
                {
                    instrs[pendingStore[loc]] = default; // Previous unread store in same block overwritten
                    changed = true;
                }
                knownVal[loc] = val;
                pendingStore[loc] = i;
            }
            else if (ins.Op == IrOp.LoadLocal)
            {
                int loc = ins.Src0;
                if (knownVal[loc] >= 0)
                {
                    alias[ins.Dest] = ResolveAlias(alias, knownVal[loc]);
                    instrs[i] = default;
                    anyAlias = true;
                    changed = true;
                }
                else
                {
                    knownVal[loc] = ins.Dest;
                    pendingStore[loc] = -1;
                }
            }

            if (IsTerminator(ins.Op))
            {
                Array.Fill(knownVal, -1);
                Array.Fill(pendingStore, -1);
            }
        }

        if (anyAlias)
            ApplyAliases(fn, alias);

        // Pass 2c: Kill stores to locals that now have zero remaining loads
        Array.Fill(loadCount, 0);
        for (int i = 0; i < n; i++)
        {
            if (instrs[i].Op == IrOp.LoadLocal)
                loadCount[instrs[i].Src0]++;
        }

        for (int i = 0; i < n; i++)
        {
            if (instrs[i].Op == IrOp.StoreLocal && loadCount[instrs[i].Src0] == 0)
            {
                instrs[i] = default;
                changed = true;
            }
        }

        return changed;
    }

    // =========================================================================
    // Pass 3: Constant Folding, Algebraic Simplification & Constant Branch Folding
    // =========================================================================

    private static bool RunConstFoldAndAlgebraic(MutableFunction fn, IrModule module, OptimizationOptions opt)
    {
        bool enableAlg = opt.EnableConstantFoldingAndAlgebraic;
        bool allowFma = opt.AllowFpContraction;

        int initialValCount = fn.ValueTypes.Count;
        var alias = CreateIdentityAlias(initialValCount);
        var isConst = new bool[initialValCount];
        var constVal = new long[initialValCount];
        var defInstr = new IrInstruction[initialValCount];

        var oldInstrs = fn.Instrs;
        var newInstrs = new List<IrInstruction>(oldInstrs.Count);
        bool changed = false;

        int EmitConst(IrType type, long imm)
        {
            int id = fn.AllocValue(type);
            newInstrs.Add(new IrInstruction
            {
                Op = ConstOpFor(type),
                ResultType = type,
                Dest = id,
                Imm = imm,
            });
            return id;
        }

        for (int i = 0; i < oldInstrs.Count; i++)
        {
            var ins = oldInstrs[i];
            if (ins.Op == IrOp.Nop)
            {
                changed = true;
                continue;
            }

            ins = RewriteOperands(in ins, alias, fn.IsVoidReturn, fn.CallArgs);

            // Track constants
            if (ins.Op is IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64)
            {
                if ((uint)ins.Dest < (uint)isConst.Length)
                {
                    isConst[ins.Dest] = true;
                    constVal[ins.Dest] = ins.Imm;
                    defInstr[ins.Dest] = ins;
                }
                newInstrs.Add(ins);
                continue;
            }

            // Constant branch / switch folding
            if (enableAlg)
            {
                if (ins.Op == IrOp.BranchIfTrue && (uint)ins.Src0 < (uint)isConst.Length && isConst[ins.Src0])
                {
                    changed = true;
                    if ((int)constVal[ins.Src0] != 0)
                        newInstrs.Add(new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src1 });
                    continue;
                }
                if (ins.Op == IrOp.BranchIfFalse && (uint)ins.Src0 < (uint)isConst.Length && isConst[ins.Src0])
                {
                    changed = true;
                    if ((int)constVal[ins.Src0] == 0)
                        newInstrs.Add(new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src1 });
                    continue;
                }
                if (ins.Op == IrOp.Switch && (uint)ins.Src0 < (uint)isConst.Length && isConst[ins.Src0])
                {
                    changed = true;
                    int key = (int)constVal[ins.Src0];
                    var tbl = fn.SwitchTables[ins.Aux];
                    int target = (uint)key < (uint)tbl.TargetLabels.Length ? tbl.TargetLabels[key] : tbl.DefaultLabel;
                    newInstrs.Add(new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = target });
                    continue;
                }
            }

            // Constant folding of DataLen and constant-offset in-bounds DataLoad*
            if (enableAlg && ins.Op == IrOp.DataLen)
            {
                int len = module.ConstData[ins.Aux].Length;
                var folded = new IrInstruction { Op = IrOp.ConstI32, ResultType = IrType.I32, Dest = ins.Dest, Imm = len };
                if ((uint)ins.Dest < (uint)isConst.Length)
                {
                    isConst[ins.Dest] = true;
                    constVal[ins.Dest] = len;
                    defInstr[ins.Dest] = folded;
                }
                newInstrs.Add(folded);
                changed = true;
                continue;
            }

            if (enableAlg && IsDataLoad(ins.Op) && (uint)ins.Src0 < (uint)isConst.Length && isConst[ins.Src0])
            {
                int off = (int)constVal[ins.Src0];
                var blob = module.ConstData[ins.Aux];
                int width = ins.Op switch
                {
                    IrOp.DataLoadU8 => 1,
                    IrOp.DataLoadU16 => 2,
                    IrOp.DataLoadF32 => 4,
                    _ => 8,
                };
                if (off >= 0 && (long)off + width <= blob.Length)
                {
                    long val = ins.Op switch
                    {
                        IrOp.DataLoadU8 => blob[off],
                        IrOp.DataLoadU16 => BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(off, 2)),
                        IrOp.DataLoadF32 => BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off, 4)),
                        _ => BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(off, 8)),
                    };
                    var folded = new IrInstruction { Op = ConstOpFor(ins.ResultType), ResultType = ins.ResultType, Dest = ins.Dest, Imm = val };
                    if ((uint)ins.Dest < (uint)isConst.Length)
                    {
                        isConst[ins.Dest] = true;
                        constVal[ins.Dest] = val;
                        defInstr[ins.Dest] = folded;
                    }
                    newInstrs.Add(folded);
                    changed = true;
                    continue;
                }
            }

            // Full constant folding for unary/binary/ternary value-producing ops
            if (enableAlg && ins.Dest >= 0 && TryFoldConstants(in ins, isConst, constVal, out long foldedImm))
            {
                var folded = new IrInstruction
                {
                    Op = ConstOpFor(ins.ResultType),
                    ResultType = ins.ResultType,
                    Dest = ins.Dest,
                    Imm = foldedImm,
                };
                if ((uint)ins.Dest < (uint)isConst.Length)
                {
                    isConst[ins.Dest] = true;
                    constVal[ins.Dest] = foldedImm;
                    defInstr[ins.Dest] = folded;
                }
                newInstrs.Add(folded);
                changed = true;
                continue;
            }

            // Algebraic simplifications & strength reduction
            if (enableAlg && ins.Dest >= 0)
            {
                if (TrySimplifyAlgebraic(
                    in ins,
                    isConst,
                    constVal,
                    defInstr,
                    EmitConst,
                    out int aliasTarget,
                    out IrInstruction replacement,
                    out bool hasReplacement))
                {
                    changed = true;
                    if (aliasTarget >= 0)
                    {
                        alias[ins.Dest] = ResolveAlias(alias, aliasTarget);
                        continue;
                    }
                    if (hasReplacement)
                    {
                        if ((uint)replacement.Dest < (uint)isConst.Length)
                        {
                            defInstr[replacement.Dest] = replacement;
                            if (replacement.Op is IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64)
                            {
                                isConst[replacement.Dest] = true;
                                constVal[replacement.Dest] = replacement.Imm;
                            }
                        }
                        newInstrs.Add(replacement);
                        continue;
                    }
                }
            }

            // Opt-in FP contraction: (a * b) + c or c + (a * b) -> Fma(a, b, c)
            if (allowFma && ins.Dest >= 0 && ins.Op is IrOp.AddF64 or IrOp.AddF32)
            {
                var mulOp = ins.Op == IrOp.AddF64 ? IrOp.MulF64 : IrOp.MulF32;
                var fmaOp = ins.Op == IrOp.AddF64 ? IrOp.FmaF64 : IrOp.FmaF32;
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == mulOp)
                {
                    var m = defInstr[ins.Src0];
                    ins = new IrInstruction { Op = fmaOp, ResultType = ins.ResultType, Dest = ins.Dest, Src0 = m.Src0, Src1 = m.Src1, Src2 = ins.Src1 };
                    changed = true;
                }
                else if ((uint)ins.Src1 < (uint)defInstr.Length && defInstr[ins.Src1].Op == mulOp)
                {
                    var m = defInstr[ins.Src1];
                    ins = new IrInstruction { Op = fmaOp, ResultType = ins.ResultType, Dest = ins.Dest, Src0 = m.Src0, Src1 = m.Src1, Src2 = ins.Src0 };
                    changed = true;
                }
            }

            if (ins.Dest >= 0 && (uint)ins.Dest < (uint)defInstr.Length)
                defInstr[ins.Dest] = ins;

            newInstrs.Add(ins);
        }

        if (changed)
            fn.Instrs = newInstrs;

        return changed;
    }

    private static bool TryFoldConstants(in IrInstruction ins, bool[] isConst, long[] constVal, out long result)
    {
        result = 0;
        int mask = GetSsaOperandMask(ins.Op, isVoidReturn: false);
        if (mask == 0)
            return false;

        if ((mask & 1) != 0 && ((uint)ins.Src0 >= (uint)isConst.Length || !isConst[ins.Src0])) return false;
        if ((mask & 2) != 0 && ((uint)ins.Src1 >= (uint)isConst.Length || !isConst[ins.Src1])) return false;
        if ((mask & 4) != 0 && ((uint)ins.Src2 >= (uint)isConst.Length || !isConst[ins.Src2])) return false;

        long a = (mask & 1) != 0 ? constVal[ins.Src0] : 0;
        long b = (mask & 2) != 0 ? constVal[ins.Src1] : 0;
        long c = (mask & 4) != 0 ? constVal[ins.Src2] : 0;

        switch (ins.Op)
        {
            // I32
            case IrOp.AddI32: result = unchecked((int)a + (int)b); return true;
            case IrOp.SubI32: result = unchecked((int)a - (int)b); return true;
            case IrOp.MulI32: result = unchecked((int)a * (int)b); return true;
            case IrOp.NegI32: result = unchecked(-(int)a); return true;
            case IrOp.AndI32: result = (int)a & (int)b; return true;
            case IrOp.OrI32: result = (int)a | (int)b; return true;
            case IrOp.XorI32: result = (int)a ^ (int)b; return true;
            case IrOp.ShlI32: result = (int)a << ((int)b & 31); return true;
            case IrOp.ShrSI32: result = (int)a >> ((int)b & 31); return true;
            case IrOp.ShrUI32: result = (int)((uint)(int)a >> ((int)b & 31)); return true;
            case IrOp.ClzI32: result = BitOperations.LeadingZeroCount((uint)(int)a); return true;
            case IrOp.CtzI32: result = BitOperations.TrailingZeroCount((uint)(int)a); return true;
            case IrOp.PopcntI32: result = BitOperations.PopCount((uint)(int)a); return true;
            case IrOp.DivSI32:
            {
                int ia = (int)a, ib = (int)b;
                if (ib == 0 || (ia == int.MinValue && ib == -1)) return false;
                result = ia / ib;
                return true;
            }
            case IrOp.RemSI32:
            {
                int ia = (int)a, ib = (int)b;
                if (ib == 0 || (ia == int.MinValue && ib == -1)) return false;
                result = ia % ib;
                return true;
            }
            case IrOp.DivUI32:
            {
                uint ub = (uint)(int)b;
                if (ub == 0) return false;
                result = (int)((uint)(int)a / ub);
                return true;
            }
            case IrOp.RemUI32:
            {
                uint ub = (uint)(int)b;
                if (ub == 0) return false;
                result = (int)((uint)(int)a % ub);
                return true;
            }

            // I64
            case IrOp.AddI64: result = unchecked(a + b); return true;
            case IrOp.SubI64: result = unchecked(a - b); return true;
            case IrOp.MulI64: result = unchecked(a * b); return true;
            case IrOp.NegI64: result = unchecked(-a); return true;
            case IrOp.AndI64: result = a & b; return true;
            case IrOp.OrI64: result = a | b; return true;
            case IrOp.XorI64: result = a ^ b; return true;
            case IrOp.ShlI64: result = a << ((int)b & 63); return true;
            case IrOp.ShrSI64: result = a >> ((int)b & 63); return true;
            case IrOp.ShrUI64: result = (long)((ulong)a >> ((int)b & 63)); return true;
            case IrOp.ClzI64: result = BitOperations.LeadingZeroCount((ulong)a); return true;
            case IrOp.CtzI64: result = BitOperations.TrailingZeroCount((ulong)a); return true;
            case IrOp.PopcntI64: result = BitOperations.PopCount((ulong)a); return true;
            case IrOp.DivSI64:
                if (b == 0 || (a == long.MinValue && b == -1)) return false;
                result = a / b;
                return true;
            case IrOp.RemSI64:
                if (b == 0 || (a == long.MinValue && b == -1)) return false;
                result = a % b;
                return true;
            case IrOp.DivUI64:
                if ((ulong)b == 0) return false;
                result = (long)((ulong)a / (ulong)b);
                return true;
            case IrOp.RemUI64:
                if ((ulong)b == 0) return false;
                result = (long)((ulong)a % (ulong)b);
                return true;

            // F32
            case IrOp.AddF32: result = FromF32(AsF32(a) + AsF32(b)); return true;
            case IrOp.SubF32: result = FromF32(AsF32(a) - AsF32(b)); return true;
            case IrOp.MulF32: result = FromF32(AsF32(a) * AsF32(b)); return true;
            case IrOp.DivF32: result = FromF32(AsF32(a) / AsF32(b)); return true;
            case IrOp.NegF32: result = (uint)((int)a ^ unchecked((int)0x8000_0000)); return true;
            case IrOp.AbsF32: result = (uint)((int)a & 0x7FFF_FFFF); return true;
            case IrOp.SqrtF32: result = FromF32(MathF.Sqrt(AsF32(a))); return true;
            case IrOp.FloorF32: result = FromF32(MathF.Floor(AsF32(a))); return true;
            case IrOp.CeilF32: result = FromF32(MathF.Ceiling(AsF32(a))); return true;
            case IrOp.MinF32: { float fa = AsF32(a), fb = AsF32(b); result = FromF32(fa < fb ? fa : fb); return true; }
            case IrOp.MaxF32: { float fa = AsF32(a), fb = AsF32(b); result = FromF32(fa > fb ? fa : fb); return true; }
            case IrOp.FmaF32: result = FromF32(MathF.FusedMultiplyAdd(AsF32(a), AsF32(b), AsF32(c))); return true;

            // F64
            case IrOp.AddF64: result = FromF64(AsF64(a) + AsF64(b)); return true;
            case IrOp.SubF64: result = FromF64(AsF64(a) - AsF64(b)); return true;
            case IrOp.MulF64: result = FromF64(AsF64(a) * AsF64(b)); return true;
            case IrOp.DivF64: result = FromF64(AsF64(a) / AsF64(b)); return true;
            case IrOp.NegF64: result = a ^ unchecked((long)0x8000_0000_0000_0000UL); return true;
            case IrOp.AbsF64: result = a & 0x7FFF_FFFF_FFFF_FFFFL; return true;
            case IrOp.SqrtF64: result = FromF64(Math.Sqrt(AsF64(a))); return true;
            case IrOp.FloorF64: result = FromF64(Math.Floor(AsF64(a))); return true;
            case IrOp.CeilF64: result = FromF64(Math.Ceiling(AsF64(a))); return true;
            case IrOp.MinF64: { double da = AsF64(a), db = AsF64(b); result = FromF64(da < db ? da : db); return true; }
            case IrOp.MaxF64: { double da = AsF64(a), db = AsF64(b); result = FromF64(da > db ? da : db); return true; }
            case IrOp.FmaF64: result = FromF64(Math.FusedMultiplyAdd(AsF64(a), AsF64(b), AsF64(c))); return true;
            case IrOp.SinF64: result = FromF64(Math.Sin(AsF64(a))); return true;
            case IrOp.CosF64: result = FromF64(Math.Cos(AsF64(a))); return true;
            case IrOp.TanF64: result = FromF64(Math.Tan(AsF64(a))); return true;
            case IrOp.AsinF64: result = FromF64(Math.Asin(AsF64(a))); return true;
            case IrOp.AcosF64: result = FromF64(Math.Acos(AsF64(a))); return true;
            case IrOp.AtanF64: result = FromF64(Math.Atan(AsF64(a))); return true;
            case IrOp.SinhF64: result = FromF64(Math.Sinh(AsF64(a))); return true;
            case IrOp.CoshF64: result = FromF64(Math.Cosh(AsF64(a))); return true;
            case IrOp.TanhF64: result = FromF64(Math.Tanh(AsF64(a))); return true;
            case IrOp.ExpF64: result = FromF64(Math.Exp(AsF64(a))); return true;
            case IrOp.LogF64: result = FromF64(Math.Log(AsF64(a))); return true;
            case IrOp.Log10F64: result = FromF64(Math.Log10(AsF64(a))); return true;
            case IrOp.Log2F64: result = FromF64(Math.Log2(AsF64(a))); return true;
            case IrOp.PowF64: result = FromF64(Math.Pow(AsF64(a), AsF64(b))); return true;
            case IrOp.Atan2F64: result = FromF64(Math.Atan2(AsF64(a), AsF64(b))); return true;

            // Conversions & Bitcasts
            case IrOp.I32ToI64: result = (long)(int)a; return true;
            case IrOp.I32ToI64U: result = (long)(uint)(int)a; return true;
            case IrOp.I64ToI32: result = (int)a; return true;
            case IrOp.I32ToF32: result = FromF32((float)(int)a); return true;
            case IrOp.I64ToF32: result = FromF32((float)a); return true;
            case IrOp.F32ToI32: result = SaturateF32ToI32(AsF32(a)); return true;
            case IrOp.F32ToI64: result = SaturateF32ToI64(AsF32(a)); return true;
            case IrOp.F32ToF64: result = FromF64((double)AsF32(a)); return true;
            case IrOp.F64ToF32: result = FromF32((float)AsF64(a)); return true;
            case IrOp.I32ToF64: result = FromF64((double)(int)a); return true;
            case IrOp.I64ToF64: result = FromF64((double)a); return true;
            case IrOp.F64ToI32: result = SaturateF64ToI32(AsF64(a)); return true;
            case IrOp.F64ToI64: result = SaturateF64ToI64(AsF64(a)); return true;
            case IrOp.BitCastI32ToF32: result = (uint)(int)a; return true;
            case IrOp.BitCastF32ToI32: result = (int)a; return true;
            case IrOp.BitCastI64ToF64:
            case IrOp.BitCastF64ToI64: result = a; return true;

            // Comparisons
            case IrOp.EqI32: result = (int)a == (int)b ? 1 : 0; return true;
            case IrOp.NeI32: result = (int)a != (int)b ? 1 : 0; return true;
            case IrOp.LtSI32: result = (int)a < (int)b ? 1 : 0; return true;
            case IrOp.LeSI32: result = (int)a <= (int)b ? 1 : 0; return true;
            case IrOp.GtSI32: result = (int)a > (int)b ? 1 : 0; return true;
            case IrOp.GeSI32: result = (int)a >= (int)b ? 1 : 0; return true;
            case IrOp.LtUI32: result = (uint)(int)a < (uint)(int)b ? 1 : 0; return true;
            case IrOp.LeUI32: result = (uint)(int)a <= (uint)(int)b ? 1 : 0; return true;
            case IrOp.GtUI32: result = (uint)(int)a > (uint)(int)b ? 1 : 0; return true;
            case IrOp.GeUI32: result = (uint)(int)a >= (uint)(int)b ? 1 : 0; return true;

            case IrOp.EqI64: result = a == b ? 1 : 0; return true;
            case IrOp.NeI64: result = a != b ? 1 : 0; return true;
            case IrOp.LtSI64: result = a < b ? 1 : 0; return true;
            case IrOp.LeSI64: result = a <= b ? 1 : 0; return true;
            case IrOp.GtSI64: result = a > b ? 1 : 0; return true;
            case IrOp.GeSI64: result = a >= b ? 1 : 0; return true;
            case IrOp.LtUI64: result = (ulong)a < (ulong)b ? 1 : 0; return true;
            case IrOp.LeUI64: result = (ulong)a <= (ulong)b ? 1 : 0; return true;
            case IrOp.GtUI64: result = (ulong)a > (ulong)b ? 1 : 0; return true;
            case IrOp.GeUI64: result = (ulong)a >= (ulong)b ? 1 : 0; return true;

            case IrOp.EqF32: result = AsF32(a) == AsF32(b) ? 1 : 0; return true;
            case IrOp.NeF32: result = AsF32(a) != AsF32(b) ? 1 : 0; return true;
            case IrOp.LtF32: result = AsF32(a) < AsF32(b) ? 1 : 0; return true;
            case IrOp.LeF32: result = AsF32(a) <= AsF32(b) ? 1 : 0; return true;
            case IrOp.GtF32: result = AsF32(a) > AsF32(b) ? 1 : 0; return true;
            case IrOp.GeF32: result = AsF32(a) >= AsF32(b) ? 1 : 0; return true;

            case IrOp.EqF64: result = AsF64(a) == AsF64(b) ? 1 : 0; return true;
            case IrOp.NeF64: result = AsF64(a) != AsF64(b) ? 1 : 0; return true;
            case IrOp.LtF64: result = AsF64(a) < AsF64(b) ? 1 : 0; return true;
            case IrOp.LeF64: result = AsF64(a) <= AsF64(b) ? 1 : 0; return true;
            case IrOp.GtF64: result = AsF64(a) > AsF64(b) ? 1 : 0; return true;
            case IrOp.GeF64: result = AsF64(a) >= AsF64(b) ? 1 : 0; return true;

            // Select
            case IrOp.SelectI32:
            case IrOp.SelectI64:
            case IrOp.SelectF32:
            case IrOp.SelectF64:
                result = (int)a != 0 ? b : c;
                return true;

            default:
                return false;
        }
    }

    private static bool TrySimplifyAlgebraic(
        in IrInstruction ins,
        bool[] isConst,
        long[] constVal,
        IrInstruction[] defInstr,
        Func<IrType, long, int> emitConst,
        out int aliasTarget,
        out IrInstruction replacement,
        out bool hasReplacement)
    {
        aliasTarget = -1;
        replacement = default;
        hasReplacement = false;

        bool c0 = (uint)ins.Src0 < (uint)isConst.Length && isConst[ins.Src0];
        bool c1 = (uint)ins.Src1 < (uint)isConst.Length && isConst[ins.Src1];
        long v0 = c0 ? constVal[ins.Src0] : 0;
        long v1 = c1 ? constVal[ins.Src1] : 0;

        int insDest = ins.Dest;
        bool MakeConst(IrType t, long imm, out IrInstruction r)
        {
            r = new IrInstruction { Op = ConstOpFor(t), ResultType = t, Dest = insDest, Imm = imm };
            return true;
        }

        switch (ins.Op)
        {
            // --- Select ---
            case IrOp.SelectI32:
            case IrOp.SelectI64:
            case IrOp.SelectF32:
            case IrOp.SelectF64:
                if (c0) { aliasTarget = (int)v0 != 0 ? ins.Src1 : ins.Src2; return true; }
                if (ins.Src1 == ins.Src2) { aliasTarget = ins.Src1; return true; }
                return false;

            // --- I32 Arithmetic ---
            case IrOp.AddI32:
                if (c1 && (int)v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == 0) { aliasTarget = ins.Src1; return true; }
                // Reassociate (x + k1) + k2 -> x + (k1 + k2)
                if (c1 && (uint)ins.Src0 < (uint)defInstr.Length)
                {
                    var d = defInstr[ins.Src0];
                    if (d.Op == IrOp.AddI32 && (uint)d.Src1 < (uint)isConst.Length && isConst[d.Src1])
                    {
                        int sum = unchecked((int)constVal[d.Src1] + (int)v1);
                        if (sum == 0) { aliasTarget = d.Src0; return true; }
                        int cId = emitConst(IrType.I32, sum);
                        replacement = new IrInstruction { Op = IrOp.AddI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0, Src1 = cId };
                        hasReplacement = true;
                        return true;
                    }
                    if (d.Op == IrOp.SubI32 && (uint)d.Src1 < (uint)isConst.Length && isConst[d.Src1])
                    {
                        int sum = unchecked((int)v1 - (int)constVal[d.Src1]);
                        if (sum == 0) { aliasTarget = d.Src0; return true; }
                        int cId = emitConst(IrType.I32, sum);
                        replacement = new IrInstruction { Op = IrOp.AddI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0, Src1 = cId };
                        hasReplacement = true;
                        return true;
                    }
                }
                return false;

            case IrOp.SubI32:
                if (c1 && (int)v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                if (c0 && (int)v0 == 0)
                {
                    replacement = new IrInstruction { Op = IrOp.NegI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src1 };
                    hasReplacement = true;
                    return true;
                }
                if (c1 && (uint)ins.Src0 < (uint)defInstr.Length)
                {
                    var d = defInstr[ins.Src0];
                    if (d.Op == IrOp.AddI32 && (uint)d.Src1 < (uint)isConst.Length && isConst[d.Src1])
                    {
                        int diff = unchecked((int)constVal[d.Src1] - (int)v1);
                        if (diff == 0) { aliasTarget = d.Src0; return true; }
                        int cId = emitConst(IrType.I32, diff);
                        replacement = new IrInstruction { Op = IrOp.AddI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0, Src1 = cId };
                        hasReplacement = true;
                        return true;
                    }
                    if (d.Op == IrOp.SubI32 && (uint)d.Src1 < (uint)isConst.Length && isConst[d.Src1])
                    {
                        int sum = unchecked((int)constVal[d.Src1] + (int)v1);
                        if (sum == 0) { aliasTarget = d.Src0; return true; }
                        int cId = emitConst(IrType.I32, sum);
                        replacement = new IrInstruction { Op = IrOp.SubI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0, Src1 = cId };
                        hasReplacement = true;
                        return true;
                    }
                }
                return false;

            case IrOp.MulI32:
                if ((c1 && (int)v1 == 0) || (c0 && (int)v0 == 0)) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                if (c1 && (int)v1 == 1) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == 1) { aliasTarget = ins.Src1; return true; }
                if (c1 && (int)v1 == -1) { replacement = new IrInstruction { Op = IrOp.NegI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src0 }; hasReplacement = true; return true; }
                if (c0 && (int)v0 == -1) { replacement = new IrInstruction { Op = IrOp.NegI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src1 }; hasReplacement = true; return true; }
                if (c1 && IsPow2U32((uint)(int)v1, out int sh1))
                {
                    int cId = emitConst(IrType.I32, sh1);
                    replacement = new IrInstruction { Op = IrOp.ShlI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src0, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                if (c0 && IsPow2U32((uint)(int)v0, out int sh0))
                {
                    int cId = emitConst(IrType.I32, sh0);
                    replacement = new IrInstruction { Op = IrOp.ShlI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src1, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.DivSI32:
                if (c1 && (int)v1 == 1) { aliasTarget = ins.Src0; return true; }
                return false;
            case IrOp.RemSI32:
                if (c1 && (int)v1 == 1) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                return false;
            case IrOp.DivUI32:
                if (c1 && (uint)(int)v1 == 1u) { aliasTarget = ins.Src0; return true; }
                if (c1 && IsPow2U32((uint)(int)v1, out int dsh32))
                {
                    int cId = emitConst(IrType.I32, dsh32);
                    replacement = new IrInstruction { Op = IrOp.ShrUI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src0, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                return false;
            case IrOp.RemUI32:
                if (c1 && (uint)(int)v1 == 1u) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                if (c1 && IsPow2U32((uint)(int)v1, out _))
                {
                    int maskId = emitConst(IrType.I32, (int)((uint)(int)v1 - 1u));
                    replacement = new IrInstruction { Op = IrOp.AndI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src0, Src1 = maskId };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegI32:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.NegI32)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;

            case IrOp.AndI32:
                if ((c1 && (int)v1 == 0) || (c0 && (int)v0 == 0)) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                if (c1 && (int)v1 == -1) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == -1) { aliasTarget = ins.Src1; return true; }
                if (ins.Src0 == ins.Src1) { aliasTarget = ins.Src0; return true; }
                return false;

            case IrOp.OrI32:
                if ((c1 && (int)v1 == -1) || (c0 && (int)v0 == -1)) { hasReplacement = MakeConst(IrType.I32, -1, out replacement); return true; }
                if (c1 && (int)v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == 0) { aliasTarget = ins.Src1; return true; }
                if (ins.Src0 == ins.Src1) { aliasTarget = ins.Src0; return true; }
                return false;

            case IrOp.XorI32:
                if (c1 && (int)v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == 0) { aliasTarget = ins.Src1; return true; }
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                return false;

            case IrOp.ShlI32:
            case IrOp.ShrSI32:
            case IrOp.ShrUI32:
                if (c1 && ((int)v1 & 31) == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == 0) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                return false;

            // --- I64 Arithmetic ---
            case IrOp.AddI64:
                if (c1 && v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && v0 == 0) { aliasTarget = ins.Src1; return true; }
                if (c1 && (uint)ins.Src0 < (uint)defInstr.Length)
                {
                    var d = defInstr[ins.Src0];
                    if (d.Op == IrOp.AddI64 && (uint)d.Src1 < (uint)isConst.Length && isConst[d.Src1])
                    {
                        long sum = unchecked(constVal[d.Src1] + v1);
                        if (sum == 0) { aliasTarget = d.Src0; return true; }
                        int cId = emitConst(IrType.I64, sum);
                        replacement = new IrInstruction { Op = IrOp.AddI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = d.Src0, Src1 = cId };
                        hasReplacement = true;
                        return true;
                    }
                    if (d.Op == IrOp.SubI64 && (uint)d.Src1 < (uint)isConst.Length && isConst[d.Src1])
                    {
                        long sum = unchecked(v1 - constVal[d.Src1]);
                        if (sum == 0) { aliasTarget = d.Src0; return true; }
                        int cId = emitConst(IrType.I64, sum);
                        replacement = new IrInstruction { Op = IrOp.AddI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = d.Src0, Src1 = cId };
                        hasReplacement = true;
                        return true;
                    }
                }
                return false;

            case IrOp.SubI64:
                if (c1 && v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                if (c0 && v0 == 0) { replacement = new IrInstruction { Op = IrOp.NegI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src1 }; hasReplacement = true; return true; }
                return false;

            case IrOp.MulI64:
                if ((c1 && v1 == 0) || (c0 && v0 == 0)) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                if (c1 && v1 == 1) { aliasTarget = ins.Src0; return true; }
                if (c0 && v0 == 1) { aliasTarget = ins.Src1; return true; }
                if (c1 && v1 == -1) { replacement = new IrInstruction { Op = IrOp.NegI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src0 }; hasReplacement = true; return true; }
                if (c0 && v0 == -1) { replacement = new IrInstruction { Op = IrOp.NegI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src1 }; hasReplacement = true; return true; }
                if (c1 && IsPow2U64((ulong)v1, out int sh64_1))
                {
                    int cId = emitConst(IrType.I64, sh64_1);
                    replacement = new IrInstruction { Op = IrOp.ShlI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src0, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                if (c0 && IsPow2U64((ulong)v0, out int sh64_0))
                {
                    int cId = emitConst(IrType.I64, sh64_0);
                    replacement = new IrInstruction { Op = IrOp.ShlI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src1, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.DivSI64:
                if (c1 && v1 == 1) { aliasTarget = ins.Src0; return true; }
                return false;
            case IrOp.RemSI64:
                if (c1 && v1 == 1) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                return false;
            case IrOp.DivUI64:
                if (c1 && (ulong)v1 == 1UL) { aliasTarget = ins.Src0; return true; }
                if (c1 && IsPow2U64((ulong)v1, out int dsh64))
                {
                    int cId = emitConst(IrType.I64, dsh64);
                    replacement = new IrInstruction { Op = IrOp.ShrUI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src0, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                return false;
            case IrOp.RemUI64:
                if (c1 && (ulong)v1 == 1UL) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                if (c1 && IsPow2U64((ulong)v1, out _))
                {
                    int maskId = emitConst(IrType.I64, (long)((ulong)v1 - 1UL));
                    replacement = new IrInstruction { Op = IrOp.AndI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src0, Src1 = maskId };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegI64:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.NegI64)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;

            case IrOp.AndI64:
                if ((c1 && v1 == 0) || (c0 && v0 == 0)) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                if (c1 && v1 == -1) { aliasTarget = ins.Src0; return true; }
                if (c0 && v0 == -1) { aliasTarget = ins.Src1; return true; }
                if (ins.Src0 == ins.Src1) { aliasTarget = ins.Src0; return true; }
                return false;

            case IrOp.OrI64:
                if ((c1 && v1 == -1) || (c0 && v0 == -1)) { hasReplacement = MakeConst(IrType.I64, -1, out replacement); return true; }
                if (c1 && v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && v0 == 0) { aliasTarget = ins.Src1; return true; }
                if (ins.Src0 == ins.Src1) { aliasTarget = ins.Src0; return true; }
                return false;

            case IrOp.XorI64:
                if (c1 && v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && v0 == 0) { aliasTarget = ins.Src1; return true; }
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                return false;

            case IrOp.ShlI64:
            case IrOp.ShrSI64:
            case IrOp.ShrUI64:
                if (c1 && ((int)v1 & 63) == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && v0 == 0) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                return false;

            // --- Integer self-comparisons ---
            case IrOp.EqI32:
            case IrOp.LeSI32:
            case IrOp.GeSI32:
            case IrOp.LeUI32:
            case IrOp.GeUI32:
            case IrOp.EqI64:
            case IrOp.LeSI64:
            case IrOp.GeSI64:
            case IrOp.LeUI64:
            case IrOp.GeUI64:
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I32, 1, out replacement); return true; }
                return false;

            case IrOp.NeI32:
            case IrOp.LtSI32:
            case IrOp.GtSI32:
            case IrOp.LtUI32:
            case IrOp.GtUI32:
            case IrOp.NeI64:
            case IrOp.LtSI64:
            case IrOp.GtSI64:
            case IrOp.LtUI64:
            case IrOp.GtUI64:
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                return false;

            // --- Strict IEEE-754 Exact FP Identities ---
            case IrOp.MulF64:
                if (c1 && v1 == BitConverter.DoubleToInt64Bits(1.0)) { aliasTarget = ins.Src0; return true; }
                if (c0 && v0 == BitConverter.DoubleToInt64Bits(1.0)) { aliasTarget = ins.Src1; return true; }
                if (c1 && v1 == BitConverter.DoubleToInt64Bits(2.0))
                {
                    replacement = new IrInstruction { Op = IrOp.AddF64, ResultType = IrType.F64, Dest = ins.Dest, Src0 = ins.Src0, Src1 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                if (c0 && v0 == BitConverter.DoubleToInt64Bits(2.0))
                {
                    replacement = new IrInstruction { Op = IrOp.AddF64, ResultType = IrType.F64, Dest = ins.Dest, Src0 = ins.Src1, Src1 = ins.Src1 };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.DivF64:
                if (c1 && v1 == BitConverter.DoubleToInt64Bits(1.0)) { aliasTarget = ins.Src0; return true; }
                if (c1 && TryGetExactF64Pow2Reciprocal(v1, out long recipBits64))
                {
                    int cId = emitConst(IrType.F64, recipBits64);
                    replacement = new IrInstruction { Op = IrOp.MulF64, ResultType = IrType.F64, Dest = ins.Dest, Src0 = ins.Src0, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegF64:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.NegF64)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;

            case IrOp.AbsF64:
                if ((uint)ins.Src0 < (uint)defInstr.Length)
                {
                    var d = defInstr[ins.Src0];
                    if (d.Op == IrOp.AbsF64) { aliasTarget = ins.Src0; return true; }
                    if (d.Op == IrOp.NegF64)
                    {
                        replacement = new IrInstruction { Op = IrOp.AbsF64, ResultType = IrType.F64, Dest = ins.Dest, Src0 = d.Src0 };
                        hasReplacement = true;
                        return true;
                    }
                }
                return false;

            case IrOp.MulF32:
                if (c1 && (int)v1 == BitConverter.SingleToInt32Bits(1.0f)) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == BitConverter.SingleToInt32Bits(1.0f)) { aliasTarget = ins.Src1; return true; }
                if (c1 && (int)v1 == BitConverter.SingleToInt32Bits(2.0f))
                {
                    replacement = new IrInstruction { Op = IrOp.AddF32, ResultType = IrType.F32, Dest = ins.Dest, Src0 = ins.Src0, Src1 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                if (c0 && (int)v0 == BitConverter.SingleToInt32Bits(2.0f))
                {
                    replacement = new IrInstruction { Op = IrOp.AddF32, ResultType = IrType.F32, Dest = ins.Dest, Src0 = ins.Src1, Src1 = ins.Src1 };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.DivF32:
                if (c1 && (int)v1 == BitConverter.SingleToInt32Bits(1.0f)) { aliasTarget = ins.Src0; return true; }
                if (c1 && TryGetExactF32Pow2Reciprocal((int)v1, out int recipBits32))
                {
                    int cId = emitConst(IrType.F32, (uint)recipBits32);
                    replacement = new IrInstruction { Op = IrOp.MulF32, ResultType = IrType.F32, Dest = ins.Dest, Src0 = ins.Src0, Src1 = cId };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegF32:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.NegF32)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;

            case IrOp.AbsF32:
                if ((uint)ins.Src0 < (uint)defInstr.Length)
                {
                    var d = defInstr[ins.Src0];
                    if (d.Op == IrOp.AbsF32) { aliasTarget = ins.Src0; return true; }
                    if (d.Op == IrOp.NegF32)
                    {
                        replacement = new IrInstruction { Op = IrOp.AbsF32, ResultType = IrType.F32, Dest = ins.Dest, Src0 = d.Src0 };
                        hasReplacement = true;
                        return true;
                    }
                }
                return false;

            // --- Round-trip conversions & bitcasts ---
            case IrOp.I64ToI32:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op is IrOp.I32ToI64 or IrOp.I32ToI64U)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;

            case IrOp.BitCastI64ToF64:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.BitCastF64ToI64)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;
            case IrOp.BitCastF64ToI64:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.BitCastI64ToF64)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;
            case IrOp.BitCastI32ToF32:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.BitCastF32ToI32)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;
            case IrOp.BitCastF32ToI32:
                if ((uint)ins.Src0 < (uint)defInstr.Length && defInstr[ins.Src0].Op == IrOp.BitCastI32ToF32)
                {
                    aliasTarget = defInstr[ins.Src0].Src0;
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    // =========================================================================
    // Pass 4: Diamond Branch -> Select If-Conversion
    // =========================================================================

    private static bool RunIfConversion(MutableFunction fn)
    {
        if (fn.LabelCount == 0)
            return false;

        var instrs = fn.Instrs;
        int n = instrs.Count;
        var labelRefs = CountLabelReferences(fn);
        var output = new List<IrInstruction>(n);
        bool changed = false;

        int i = 0;
        while (i < n)
        {
            var ins = instrs[i];
            if (ins.Op is IrOp.BranchIfFalse or IrOp.BranchIfTrue)
            {
                bool brIfTrue = ins.Op == IrOp.BranchIfTrue;
                int condVal = ins.Src0;
                int targetLbl = ins.Src1;

                // Try Pattern A (2-arm StoreLocal diamond) & Pattern B (2-arm Return diamond)
                if (labelRefs[targetLbl] == 1 && TryMatchTwoArmDiamond(
                    instrs, i, targetLbl, fn.IsVoidReturn,
                    out int thenStart, out int thenEnd,
                    out int elseStart, out int elseEnd,
                    out int endIdx,
                    out bool isReturnDiamond,
                    out int targetLocal,
                    out int thenVal,
                    out int elseVal))
                {
                    // Emit both trap-free arms unconditionally, then Select!
                    for (int k = thenStart; k < thenEnd; k++)
                        output.Add(instrs[k]);
                    for (int k = elseStart; k < elseEnd; k++)
                        output.Add(instrs[k]);

                    IrType selType = isReturnDiamond ? fn.Signature.ReturnType : fn.Locals[targetLocal];
                    int selDest = fn.AllocValue(selType);
                    int trueVal = brIfTrue ? elseVal : thenVal;
                    int falseVal = brIfTrue ? thenVal : elseVal;
                    output.Add(new IrInstruction
                    {
                        Op = SelectOpFor(selType),
                        ResultType = selType,
                        Dest = selDest,
                        Src0 = condVal,
                        Src1 = trueVal,
                        Src2 = falseVal,
                    });

                    if (isReturnDiamond)
                    {
                        output.Add(new IrInstruction { Op = IrOp.Return, ResultType = IrType.Void, Dest = -1, Src0 = selDest });
                    }
                    else
                    {
                        output.Add(new IrInstruction { Op = IrOp.StoreLocal, ResultType = IrType.Void, Dest = -1, Src0 = targetLocal, Src1 = selDest });
                    }

                    i = endIdx;
                    changed = true;
                    continue;
                }

                // Try Pattern C (1-arm conditional StoreLocal overwrite):
                //   BranchIfFalse/True cond, L_end; <pure <=3 ops>; StoreLocal loc, v_then; Label L_end
                if (TryMatchOneArmStore(instrs, i, targetLbl, out int bodyStart, out int bodyEnd, out int storeLocal, out int storeVal, out int labelIdx))
                {
                    var lt = fn.Locals[storeLocal];
                    int oldVal = fn.AllocValue(lt);
                    output.Add(new IrInstruction { Op = IrOp.LoadLocal, ResultType = lt, Dest = oldVal, Src0 = storeLocal });
                    for (int k = bodyStart; k < bodyEnd; k++)
                        output.Add(instrs[k]);

                    int selDest = fn.AllocValue(lt);
                    int trueVal = brIfTrue ? oldVal : storeVal;
                    int falseVal = brIfTrue ? storeVal : oldVal;
                    output.Add(new IrInstruction
                    {
                        Op = SelectOpFor(lt),
                        ResultType = lt,
                        Dest = selDest,
                        Src0 = condVal,
                        Src1 = trueVal,
                        Src2 = falseVal,
                    });
                    output.Add(new IrInstruction { Op = IrOp.StoreLocal, ResultType = IrType.Void, Dest = -1, Src0 = storeLocal, Src1 = selDest });

                    // Keep Label L_end (DCE/CFG cleanup will delete it if unreferenced)
                    i = labelIdx;
                    changed = true;
                    continue;
                }
            }

            output.Add(ins);
            i++;
        }

        if (changed)
            fn.Instrs = output;

        return changed;
    }

    private static bool IsSafeSpeculativeArmOp(IrOp op)
        => (IsPureTrapFree(op) && !IsExpensiveLibm(op)) || op == IrOp.LoadLocal || op == IrOp.Nop;

    private static bool TryMatchTwoArmDiamond(
        List<IrInstruction> instrs,
        int brIdx,
        int elseLbl,
        bool isVoidReturn,
        out int thenStart,
        out int thenEnd,
        out int elseStart,
        out int elseEnd,
        out int endIdx,
        out bool isReturnDiamond,
        out int targetLocal,
        out int thenVal,
        out int elseVal)
    {
        thenStart = thenEnd = elseStart = elseEnd = endIdx = targetLocal = thenVal = elseVal = -1;
        isReturnDiamond = false;

        int n = instrs.Count;
        int cur = brIdx + 1;
        thenStart = cur;
        int pureCount = 0;

        while (cur < n && IsSafeSpeculativeArmOp(instrs[cur].Op))
        {
            if (instrs[cur].Op != IrOp.Nop && ++pureCount > 4)
                return false;
            cur++;
        }

        if (cur >= n) return false;

        if (!isVoidReturn && instrs[cur].Op == IrOp.Return)
        {
            // Pattern B: Return diamond
            thenEnd = cur;
            thenVal = instrs[cur].Src0;
            cur++;
            while (cur < n && instrs[cur].Op == IrOp.Nop) cur++;
            if (cur >= n || instrs[cur].Op != IrOp.Label || instrs[cur].Src0 != elseLbl)
                return false;

            cur++;
            elseStart = cur;
            int elsePure = 0;
            while (cur < n && IsSafeSpeculativeArmOp(instrs[cur].Op))
            {
                if (instrs[cur].Op != IrOp.Nop && ++elsePure > 4)
                    return false;
                cur++;
            }

            if (cur >= n || instrs[cur].Op != IrOp.Return)
                return false;

            elseEnd = cur;
            elseVal = instrs[cur].Src0;
            endIdx = cur + 1;
            isReturnDiamond = true;
            return true;
        }

        if (instrs[cur].Op == IrOp.StoreLocal)
        {
            // Pattern A: StoreLocal + Jump L_end / Label L_else / StoreLocal / Label L_end
            thenEnd = cur;
            targetLocal = instrs[cur].Src0;
            thenVal = instrs[cur].Src1;
            cur++;
            while (cur < n && instrs[cur].Op == IrOp.Nop) cur++;
            if (cur >= n || instrs[cur].Op != IrOp.Jump)
                return false;
            int endLbl = instrs[cur].Src0;
            if (endLbl == elseLbl)
                return false;

            cur++;
            while (cur < n && instrs[cur].Op == IrOp.Nop) cur++;
            if (cur >= n || instrs[cur].Op != IrOp.Label || instrs[cur].Src0 != elseLbl)
                return false;

            cur++;
            elseStart = cur;
            int elsePure = 0;
            while (cur < n && IsSafeSpeculativeArmOp(instrs[cur].Op))
            {
                if (instrs[cur].Op != IrOp.Nop && ++elsePure > 4)
                    return false;
                cur++;
            }

            if (cur >= n || instrs[cur].Op != IrOp.StoreLocal || instrs[cur].Src0 != targetLocal)
                return false;

            elseEnd = cur;
            elseVal = instrs[cur].Src1;
            cur++;
            while (cur < n && instrs[cur].Op == IrOp.Nop) cur++;
            if (cur >= n || instrs[cur].Op != IrOp.Label || instrs[cur].Src0 != endLbl)
                return false;

            // Keep Label L_end at cur so any other jumps to L_end stay valid
            endIdx = cur;
            isReturnDiamond = false;
            return true;
        }

        return false;
    }

    private static bool TryMatchOneArmStore(
        List<IrInstruction> instrs,
        int brIdx,
        int endLbl,
        out int bodyStart,
        out int bodyEnd,
        out int storeLocal,
        out int storeVal,
        out int labelIdx)
    {
        bodyStart = bodyEnd = storeLocal = storeVal = labelIdx = -1;
        int n = instrs.Count;
        int cur = brIdx + 1;
        bodyStart = cur;
        int pureCount = 0;

        while (cur < n && IsSafeSpeculativeArmOp(instrs[cur].Op))
        {
            if (instrs[cur].Op != IrOp.Nop && ++pureCount > 3)
                return false;
            cur++;
        }

        if (cur >= n || instrs[cur].Op != IrOp.StoreLocal)
            return false;

        bodyEnd = cur;
        storeLocal = instrs[cur].Src0;
        storeVal = instrs[cur].Src1;
        cur++;
        while (cur < n && instrs[cur].Op == IrOp.Nop) cur++;
        if (cur >= n || instrs[cur].Op != IrOp.Label || instrs[cur].Src0 != endLbl)
            return false;

        labelIdx = cur;
        return true;
    }

    // =========================================================================
    // CFG & Cooper-Harvey-Kennedy Dominator Tree
    // =========================================================================

    private sealed class CfgInfo
    {
        public int BlockCount;
        public int[] BlockStart = null!;
        public int[] BlockEnd = null!;
        public int[] InstrToBlock = null!;
        public int[] LabelToBlock = null!;
        public List<int>[] Succs = null!;
        public List<int>[] Preds = null!;
        public bool[] Reachable = null!;
        public int[] Rpo = null!;
        public int[] RpoIndex = null!;
        public int[] Idom = null!;
        public List<int>[] DomChildren = null!;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Dominates(int a, int b)
        {
            if (a == b) return true;
            if (!Reachable[a] || !Reachable[b]) return false;
            int cur = b;
            while (cur != a && cur != 0 && cur >= 0)
            {
                int next = Idom[cur];
                if (next == cur) break;
                cur = next;
            }
            return cur == a;
        }
    }

    private static CfgInfo BuildCfg(MutableFunction fn)
    {
        var instrs = fn.Instrs;
        int n = instrs.Count;
        var labelToInstr = new int[fn.LabelCount];
        Array.Fill(labelToInstr, -1);

        var blockStartList = new List<int>(16);
        var blockEndList = new List<int>(16);
        var instrToBlock = new int[n];

        if (n > 0)
        {
            int curBlock = 0;
            blockStartList.Add(0);
            instrToBlock[0] = 0;
            if (instrs[0].Op == IrOp.Label)
                labelToInstr[instrs[0].Src0] = 0;

            for (int i = 1; i < n; i++)
            {
                var prevOp = instrs[i - 1].Op;
                var op = instrs[i].Op;
                if (op == IrOp.Label || IsTerminator(prevOp))
                {
                    blockEndList.Add(i - 1);
                    curBlock++;
                    blockStartList.Add(i);
                }
                instrToBlock[i] = curBlock;
                if (op == IrOp.Label)
                    labelToInstr[instrs[i].Src0] = i;
            }
            blockEndList.Add(n - 1);
        }

        int bCount = blockStartList.Count;
        var labelToBlock = new int[fn.LabelCount];
        for (int l = 0; l < fn.LabelCount; l++)
            labelToBlock[l] = labelToInstr[l] >= 0 ? instrToBlock[labelToInstr[l]] : -1;

        var succs = new List<int>[bCount];
        var preds = new List<int>[bCount];
        for (int b = 0; b < bCount; b++)
        {
            succs[b] = new List<int>(2);
            preds[b] = new List<int>(2);
        }

        void AddEdge(int from, int to)
        {
            if (to < 0 || to >= bCount) return;
            if (!succs[from].Contains(to))
            {
                succs[from].Add(to);
                preds[to].Add(from);
            }
        }

        for (int b = 0; b < bCount; b++)
        {
            var term = instrs[blockEndList[b]];
            switch (term.Op)
            {
                case IrOp.Return:
                case IrOp.Trap:
                case IrOp.TailCallLocal:
                    break;
                case IrOp.Jump:
                    AddEdge(b, labelToBlock[term.Src0]);
                    break;
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                    if (b + 1 < bCount) AddEdge(b, b + 1);
                    AddEdge(b, labelToBlock[term.Src1]);
                    break;
                case IrOp.Switch:
                {
                    var tbl = fn.SwitchTables[term.Aux];
                    AddEdge(b, labelToBlock[tbl.DefaultLabel]);
                    for (int t = 0; t < tbl.TargetLabels.Length; t++)
                        AddEdge(b, labelToBlock[tbl.TargetLabels[t]]);
                    break;
                }
                default:
                    if (b + 1 < bCount) AddEdge(b, b + 1);
                    break;
            }
        }

        // Iterative DFS for Reverse Post-Order & reachability from block 0
        var reachable = new bool[bCount];
        var post = new List<int>(bCount);
        if (bCount > 0)
        {
            var stackNode = new int[bCount];
            var stackEdge = new int[bCount];
            int sp = 0;
            reachable[0] = true;
            stackNode[sp] = 0;
            stackEdge[sp] = 0;
            sp++;

            while (sp > 0)
            {
                int u = stackNode[sp - 1];
                int ei = stackEdge[sp - 1];
                var sList = succs[u];
                if (ei < sList.Count)
                {
                    stackEdge[sp - 1] = ei + 1;
                    int v = sList[ei];
                    if (!reachable[v])
                    {
                        reachable[v] = true;
                        stackNode[sp] = v;
                        stackEdge[sp] = 0;
                        sp++;
                    }
                }
                else
                {
                    post.Add(u);
                    sp--;
                }
            }
        }

        int rpoCount = post.Count;
        var rpo = new int[rpoCount];
        var rpoIndex = new int[bCount];
        Array.Fill(rpoIndex, -1);
        for (int i = 0; i < rpoCount; i++)
        {
            int b = post[rpoCount - 1 - i];
            rpo[i] = b;
            rpoIndex[b] = i;
        }

        // Cooper-Harvey-Kennedy iterative dominators
        var idom = new int[bCount];
        Array.Fill(idom, -1);
        if (bCount > 0)
            idom[0] = 0;

        int Intersect(int b1, int b2)
        {
            int f1 = b1, f2 = b2;
            while (f1 != f2)
            {
                while (rpoIndex[f1] > rpoIndex[f2])
                    f1 = idom[f1];
                while (rpoIndex[f2] > rpoIndex[f1])
                    f2 = idom[f2];
            }
            return f1;
        }

        bool domChanged = true;
        while (domChanged)
        {
            domChanged = false;
            for (int r = 1; r < rpoCount; r++)
            {
                int b = rpo[r];
                int newIdom = -1;
                var pList = preds[b];
                for (int i = 0; i < pList.Count; i++)
                {
                    int p = pList[i];
                    if (idom[p] >= 0)
                    {
                        newIdom = newIdom < 0 ? p : Intersect(p, newIdom);
                    }
                }
                if (newIdom >= 0 && idom[b] != newIdom)
                {
                    idom[b] = newIdom;
                    domChanged = true;
                }
            }
        }

        var domChildren = new List<int>[bCount];
        for (int b = 0; b < bCount; b++)
            domChildren[b] = new List<int>(2);
        for (int b = 1; b < bCount; b++)
        {
            if (idom[b] >= 0)
                domChildren[idom[b]].Add(b);
        }

        return new CfgInfo
        {
            BlockCount = bCount,
            BlockStart = blockStartList.ToArray(),
            BlockEnd = blockEndList.ToArray(),
            InstrToBlock = instrToBlock,
            LabelToBlock = labelToBlock,
            Succs = succs,
            Preds = preds,
            Reachable = reachable,
            Rpo = rpo,
            RpoIndex = rpoIndex,
            Idom = idom,
            DomChildren = domChildren,
        };
    }

    // =========================================================================
    // Pass 5: Scoped Dominator-Tree GVN & Safe Load CSE
    // =========================================================================

    private readonly struct ExprKey : IEquatable<ExprKey>
    {
        public readonly IrOp Op;
        public readonly int S0;
        public readonly int S1;
        public readonly int S2;
        public readonly int Aux;
        public readonly long Imm;

        public ExprKey(IrOp op, int s0, int s1, int s2, int aux, long imm)
        {
            Op = op;
            S0 = s0;
            S1 = s1;
            S2 = s2;
            Aux = aux;
            Imm = imm;
        }

        public bool Equals(ExprKey other)
            => Op == other.Op && S0 == other.S0 && S1 == other.S1 && S2 == other.S2 && Aux == other.Aux && Imm == other.Imm;

        public override bool Equals(object? obj) => obj is ExprKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add((byte)Op);
            hc.Add(S0);
            hc.Add(S1);
            hc.Add(S2);
            hc.Add(Aux);
            hc.Add(Imm);
            return hc.ToHashCode();
        }
    }

    private readonly struct WindowKey : IEquatable<WindowKey>
    {
        public readonly int BufId;
        public readonly int OffsetVal;

        public WindowKey(int bufId, int offsetVal)
        {
            BufId = bufId;
            OffsetVal = offsetVal;
        }

        public bool Equals(WindowKey other) => BufId == other.BufId && OffsetVal == other.OffsetVal;
        public override bool Equals(object? obj) => obj is WindowKey other && Equals(other);
        public override int GetHashCode() => (BufId * 397) ^ OffsetVal;
    }

    private readonly struct WindowEntry
    {
        public readonly int ValId;
        public readonly int ByteLen;
        public readonly int Writable;

        public WindowEntry(int valId, int byteLen, int writable)
        {
            ValId = valId;
            ByteLen = byteLen;
            Writable = writable;
        }
    }

    private static bool RunGvnAndLoadCse(MutableFunction fn)
    {
        if (fn.Instrs.Count < 2)
            return false;

        var cfg = BuildCfg(fn);
        if (cfg.BlockCount == 0)
            return false;

        var alias = CreateIdentityAlias(fn.ValueTypes.Count);
        var domTable = new Dictionary<ExprKey, int>(64);
        var domUndo = new Stack<(ExprKey Key, int PrevVal, bool HadPrev)>(64);
        var winTable = new Dictionary<WindowKey, List<WindowEntry>>(8);
        var winUndo = new Stack<WindowKey>(16);
        var localLoadTable = new Dictionary<ExprKey, int>(16);
        bool changed = false;

        void VisitBlock(int b)
        {
            int domMark = domUndo.Count;
            int winMark = winUndo.Count;
            localLoadTable.Clear();

            int start = cfg.BlockStart[b];
            int end = cfg.BlockEnd[b];
            for (int i = start; i <= end; i++)
            {
                var ins = fn.Instrs[i];
                if (ins.Op is IrOp.Nop or IrOp.Label)
                    continue;

                ins = RewriteOperands(in ins, alias, fn.IsVoidReturn, fn.CallArgs);
                fn.Instrs[i] = ins;

                if (MayMutateBufferMemory(ins.Op))
                {
                    localLoadTable.Clear();
                    continue;
                }

                if (ins.Dest < 0)
                    continue;

                // Dominating stronger CheckBufWindow CSE
                if (ins.Op == IrOp.CheckBufWindow)
                {
                    var wk = new WindowKey(ins.Aux, ins.Src0);
                    int len = (int)ins.Imm;
                    int rw = ins.Src1;
                    if (winTable.TryGetValue(wk, out var entries))
                    {
                        for (int e = 0; e < entries.Count; e++)
                        {
                            if (entries[e].ByteLen >= len && entries[e].Writable >= rw)
                            {
                                alias[ins.Dest] = entries[e].ValId;
                                fn.Instrs[i] = default;
                                changed = true;
                                goto NextInstr;
                            }
                        }
                    }
                    else
                    {
                        entries = new List<WindowEntry>(2);
                        winTable[wk] = entries;
                    }
                    entries.Add(new WindowEntry(ins.Dest, len, rw));
                    winUndo.Push(wk);
                    continue;
                }

                // Intra-block BufLoad* / WindowLoad* CSE (cleared on any buffer write or call)
                if (IsBufLoad(ins.Op) || IsWindowLoad(ins.Op))
                {
                    var lk = new ExprKey(ins.Op, ins.Src0, 0, 0, ins.Aux, ins.Imm);
                    if (localLoadTable.TryGetValue(lk, out int existingLoad))
                    {
                        alias[ins.Dest] = existingLoad;
                        fn.Instrs[i] = default;
                        changed = true;
                    }
                    else
                    {
                        localLoadTable[lk] = ins.Dest;
                    }
                    continue;
                }

                // Dominator-scoped GVN for pure ops, BufLen, immutable DataLoad*, and Div/Rem (dominated identical div cannot trap!)
                if (IsPureTrapFree(ins.Op)
                    || ins.Op == IrOp.BufLen
                    || IsDataLoad(ins.Op)
                    || ins.Op is IrOp.DivSI32 or IrOp.RemSI32 or IrOp.DivUI32 or IrOp.RemUI32
                        or IrOp.DivSI64 or IrOp.RemSI64 or IrOp.DivUI64 or IrOp.RemUI64)
                {
                    var ek = MakeCanonicalExprKey(in ins);
                    if (domTable.TryGetValue(ek, out int existing))
                    {
                        alias[ins.Dest] = existing;
                        fn.Instrs[i] = default;
                        changed = true;
                    }
                    else
                    {
                        domUndo.Push((ek, 0, false));
                        domTable[ek] = ins.Dest;
                    }
                }

            NextInstr:;
            }

            // Recurse into dominator children
            var children = cfg.DomChildren[b];
            for (int c = 0; c < children.Count; c++)
                VisitBlock(children[c]);

            // Unwind dominator scope
            while (domUndo.Count > domMark)
            {
                var entry = domUndo.Pop();
                if (entry.HadPrev)
                    domTable[entry.Key] = entry.PrevVal;
                else
                    domTable.Remove(entry.Key);
            }

            while (winUndo.Count > winMark)
            {
                var wk = winUndo.Pop();
                var list = winTable[wk];
                list.RemoveAt(list.Count - 1);
                if (list.Count == 0)
                    winTable.Remove(wk);
            }
        }

        VisitBlock(0);

        if (changed)
            ApplyAliases(fn, alias);

        return changed;
    }

    private static ExprKey MakeCanonicalExprKey(in IrInstruction ins)
    {
        var op = ins.Op;
        int s0 = ins.Src0;
        int s1 = ins.Src1;
        int s2 = ins.Src2;

        // Normalize commutative ops
        if (op is IrOp.AddI32 or IrOp.MulI32 or IrOp.AndI32 or IrOp.OrI32 or IrOp.XorI32 or IrOp.EqI32 or IrOp.NeI32
            or IrOp.AddI64 or IrOp.MulI64 or IrOp.AndI64 or IrOp.OrI64 or IrOp.XorI64 or IrOp.EqI64 or IrOp.NeI64
            or IrOp.AddF32 or IrOp.MulF32 or IrOp.EqF32 or IrOp.NeF32
            or IrOp.AddF64 or IrOp.MulF64 or IrOp.EqF64 or IrOp.NeF64)
        {
            if (s0 > s1) (s0, s1) = (s1, s0);
        }
        // Normalize Fma(a, b, c) == Fma(b, a, c)
        else if (op is IrOp.FmaF32 or IrOp.FmaF64)
        {
            if (s0 > s1) (s0, s1) = (s1, s0);
        }
        // Normalize flipped comparisons: Gt(a,b) -> Lt(b,a), Ge(a,b) -> Le(b,a)
        else
        {
            switch (op)
            {
                case IrOp.GtSI32: op = IrOp.LtSI32; (s0, s1) = (s1, s0); break;
                case IrOp.GeSI32: op = IrOp.LeSI32; (s0, s1) = (s1, s0); break;
                case IrOp.GtUI32: op = IrOp.LtUI32; (s0, s1) = (s1, s0); break;
                case IrOp.GeUI32: op = IrOp.LeUI32; (s0, s1) = (s1, s0); break;
                case IrOp.GtSI64: op = IrOp.LtSI64; (s0, s1) = (s1, s0); break;
                case IrOp.GeSI64: op = IrOp.LeSI64; (s0, s1) = (s1, s0); break;
                case IrOp.GtUI64: op = IrOp.LtUI64; (s0, s1) = (s1, s0); break;
                case IrOp.GeUI64: op = IrOp.LeUI64; (s0, s1) = (s1, s0); break;
                case IrOp.GtF32: op = IrOp.LtF32; (s0, s1) = (s1, s0); break;
                case IrOp.GeF32: op = IrOp.LeF32; (s0, s1) = (s1, s0); break;
                case IrOp.GtF64: op = IrOp.LtF64; (s0, s1) = (s1, s0); break;
                case IrOp.GeF64: op = IrOp.LeF64; (s0, s1) = (s1, s0); break;
            }
        }

        return new ExprKey(op, s0, s1, s2, ins.Aux, ins.Imm);
    }

    // =========================================================================
    // Pass 6: Loop-Invariant Code Motion (LICM)
    // =========================================================================

    private static bool RunLicm(MutableFunction fn)
    {
        if (fn.LabelCount == 0 || fn.Instrs.Count < 4)
            return false;

        var cfg = BuildCfg(fn);
        if (cfg.BlockCount < 2)
            return false;

        // Discover natural loops keyed by header block
        var loopsByHeader = new Dictionary<int, HashSet<int>>();
        for (int b = 0; b < cfg.BlockCount; b++)
        {
            if (!cfg.Reachable[b]) continue;
            var succs = cfg.Succs[b];
            for (int s = 0; s < succs.Count; s++)
            {
                int h = succs[s];
                if (h > 0 && cfg.Dominates(h, b))
                {
                    if (!loopsByHeader.TryGetValue(h, out var loopBlocks))
                    {
                        loopBlocks = new HashSet<int> { h };
                        loopsByHeader[h] = loopBlocks;
                    }
                    // Reverse DFS from back-edge tail b to header h
                    if (loopBlocks.Add(b))
                    {
                        var work = new Stack<int>();
                        work.Push(b);
                        while (work.Count > 0)
                        {
                            int cur = work.Pop();
                            var pList = cfg.Preds[cur];
                            for (int p = 0; p < pList.Count; p++)
                            {
                                int pred = pList[p];
                                if (cfg.Reachable[pred] && loopBlocks.Add(pred))
                                    work.Push(pred);
                            }
                        }
                    }
                }
            }
        }

        if (loopsByHeader.Count == 0)
            return false;

        // Process innermost loops first (smallest loop block count first)
        var sortedLoops = new List<(int Header, HashSet<int> Blocks)>(loopsByHeader.Count);
        foreach (var kv in loopsByHeader)
            sortedLoops.Add((kv.Key, kv.Value));
        sortedLoops.Sort((a, b) => a.Blocks.Count.CompareTo(b.Blocks.Count));

        // Track preheader insertions keyed by header block index
        var hoistedByHeader = new Dictionary<int, List<IrInstruction>>();
        var preheaderLabelByHeader = new Dictionary<int, int>();
        var erasedInstrs = new bool[fn.Instrs.Count];
        bool anyHoisted = false;

        foreach (var (header, loopBlocks) in sortedLoops)
        {
            int headerStart = cfg.BlockStart[header];
            if (fn.Instrs[headerStart].Op != IrOp.Label)
                continue;

            // Ensure block header-1 does not fall through from INSIDE the loop into header
            if (header > 0 && loopBlocks.Contains(header - 1) && !IsUnconditionalTerminator(fn.Instrs[cfg.BlockEnd[header - 1]].Op))
                continue;

            // Must have at least one outside predecessor
            bool hasOutsidePred = false;
            for (int p = 0; p < cfg.Preds[header].Count; p++)
            {
                if (!loopBlocks.Contains(cfg.Preds[header][p]))
                {
                    hasOutsidePred = true;
                    break;
                }
            }
            if (!hasOutsidePred)
                continue;

            // Summarize loop writes & defs
            var writtenLocals = new bool[fn.Locals.Count];
            bool hasBufWriteOrCall = false;
            var defInLoop = new bool[fn.ValueTypes.Count];

            foreach (int b in loopBlocks)
            {
                int bs = cfg.BlockStart[b];
                int be = cfg.BlockEnd[b];
                for (int i = bs; i <= be; i++)
                {
                    if (erasedInstrs[i]) continue;
                    var ins = fn.Instrs[i];
                    if (ins.Dest >= 0) defInLoop[ins.Dest] = true;
                    if (ins.Op == IrOp.StoreLocal) writtenLocals[ins.Src0] = true;
                    if (MayMutateBufferMemory(ins.Op)) hasBufWriteOrCall = true;
                }

                // Instructions previously hoisted into an inner loop's preheader still reside inside this enclosing loop.
                if (b != header && hoistedByHeader.TryGetValue(b, out var innerHoisted))
                {
                    for (int h = 0; h < innerHoisted.Count; h++)
                    {
                        if (innerHoisted[h].Dest >= 0)
                            defInLoop[innerHoisted[h].Dest] = true;
                    }
                }
            }

            // Compute header prefix before first trapping/side-effecting instruction
            int headerTrapCutoff = cfg.BlockEnd[header] + 1;
            {
                int hs = cfg.BlockStart[header];
                int he = cfg.BlockEnd[header];
                for (int i = hs; i <= he; i++)
                {
                    if (erasedInstrs[i]) continue;
                    var op = fn.Instrs[i].Op;
                    if (op is IrOp.Nop or IrOp.Label or IrOp.LoadLocal) continue;
                    if (IsPureTrapFree(op) || IsWindowLoad(op)) continue;
                    // BufLen and DataLoad can be hoisted ONLY if they are the very first potentially-trapping op
                    // (once we encounter any trap/side-effect that isn't hoisted, stop).
                    headerTrapCutoff = i;
                    break;
                }
            }

            var hoisted = new List<IrInstruction>();
            bool progress = true;
            while (progress)
            {
                progress = false;
                foreach (int b in loopBlocks)
                {
                    int bs = cfg.BlockStart[b];
                    int be = cfg.BlockEnd[b];
                    for (int i = bs; i <= be; i++)
                    {
                        if (erasedInstrs[i]) continue;
                        var ins = fn.Instrs[i];
                        if (ins.Dest < 0) continue;

                        bool hoistable = false;
                        if (IsPureTrapFree(ins.Op))
                        {
                            // Do not hoist trivial constants only to bloat live ranges? Wait: hoisting ConstF64/ConstI64/ALU
                            // helps interpreter & backends; hoisting ConstI32/ConstF64 out of loops saves re-materialization!
                            // Only hoist expensive libm if guaranteed to execute in header before any trap/branch.
                            hoistable = !IsExpensiveLibm(ins.Op) || (b == header && i <= headerTrapCutoff);
                        }
                        else if (ins.Op == IrOp.LoadLocal)
                        {
                            hoistable = !writtenLocals[ins.Src0];
                        }
                        else if (IsWindowLoad(ins.Op))
                        {
                            hoistable = !hasBufWriteOrCall;
                        }
                        else if ((ins.Op == IrOp.BufLen || IsDataLoad(ins.Op)) && b == header && i <= headerTrapCutoff)
                        {
                            hoistable = true;
                        }

                        if (!hoistable) continue;

                        // Check all SSA operands are defined outside the loop (or already hoisted)
                        int mask = GetSsaOperandMask(ins.Op, fn.IsVoidReturn);
                        if ((mask & 1) != 0 && defInLoop[ins.Src0]) continue;
                        if ((mask & 2) != 0 && defInLoop[ins.Src1]) continue;
                        if ((mask & 4) != 0 && defInLoop[ins.Src2]) continue;

                        // Hoist!
                        erasedInstrs[i] = true;
                        defInLoop[ins.Dest] = false;
                        hoisted.Add(ins);
                        progress = true;

                        // If we just hoisted the op at headerTrapCutoff, advance cutoff past any remaining pure ops
                        if (b == header && i == headerTrapCutoff)
                        {
                            headerTrapCutoff = be + 1;
                            for (int k = i + 1; k <= be; k++)
                            {
                                if (erasedInstrs[k]) continue;
                                var kop = fn.Instrs[k].Op;
                                if (kop is IrOp.Nop or IrOp.Label or IrOp.LoadLocal || IsPureTrapFree(kop) || IsWindowLoad(kop))
                                    continue;
                                headerTrapCutoff = k;
                                break;
                            }
                        }
                    }
                }
            }

            if (hoisted.Count > 0)
            {
                hoistedByHeader[header] = hoisted;
                preheaderLabelByHeader[header] = fn.AllocLabel();
                anyHoisted = true;
            }
        }

        if (!anyHoisted)
            return false;

        // Build headerLabel -> (preheaderLabel, loopBlocks) map for redirecting OUTSIDE branches
        var headerLabelInfo = new Dictionary<int, (int PreLabel, HashSet<int> LoopBlocks)>();
        foreach (var (header, loopBlocks) in sortedLoops)
        {
            if (preheaderLabelByHeader.TryGetValue(header, out int preLbl))
            {
                int headerLbl = fn.Instrs[cfg.BlockStart[header]].Src0;
                headerLabelInfo[headerLbl] = (preLbl, loopBlocks);
            }
        }

        // Rebuild instruction stream inserting preheaders immediately before their headers and redirecting outside edges
        var newInstrs = new List<IrInstruction>(fn.Instrs.Count + 32);
        var blockToHeaderPre = new Dictionary<int, int>();
        foreach (var kv in preheaderLabelByHeader)
            blockToHeaderPre[cfg.BlockStart[kv.Key]] = kv.Key;

        for (int i = 0; i < fn.Instrs.Count; i++)
        {
            if (blockToHeaderPre.TryGetValue(i, out int headerBlock))
            {
                int preLbl = preheaderLabelByHeader[headerBlock];
                newInstrs.Add(new IrInstruction { Op = IrOp.Label, ResultType = IrType.Void, Dest = -1, Src0 = preLbl });
                var hoisted = hoistedByHeader[headerBlock];
                for (int h = 0; h < hoisted.Count; h++)
                    newInstrs.Add(hoisted[h]);
            }

            if (erasedInstrs[i])
                continue;

            var ins = fn.Instrs[i];
            int curBlock = cfg.InstrToBlock[i];

            // Redirect outside jumps/branches/switches from headerLbl -> preheaderLbl
            if (ins.Op == IrOp.Jump && headerLabelInfo.TryGetValue(ins.Src0, out var jInfo) && !jInfo.LoopBlocks.Contains(curBlock))
            {
                ins = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = jInfo.PreLabel };
            }
            else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse && headerLabelInfo.TryGetValue(ins.Src1, out var bInfo) && !bInfo.LoopBlocks.Contains(curBlock))
            {
                ins = new IrInstruction { Op = ins.Op, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src0, Src1 = bInfo.PreLabel };
            }
            else if (ins.Op == IrOp.Switch)
            {
                var tbl = fn.SwitchTables[ins.Aux];
                bool switchRewritten = false;
                int newDef = tbl.DefaultLabel;
                if (headerLabelInfo.TryGetValue(newDef, out var sdInfo) && !sdInfo.LoopBlocks.Contains(curBlock))
                {
                    newDef = sdInfo.PreLabel;
                    switchRewritten = true;
                }
                int[]? newTargets = null;
                for (int t = 0; t < tbl.TargetLabels.Length; t++)
                {
                    int tl = tbl.TargetLabels[t];
                    if (headerLabelInfo.TryGetValue(tl, out var stInfo) && !stInfo.LoopBlocks.Contains(curBlock))
                    {
                        if (newTargets is null)
                        {
                            newTargets = new int[tbl.TargetLabels.Length];
                            Array.Copy(tbl.TargetLabels, newTargets, newTargets.Length);
                        }
                        newTargets[t] = stInfo.PreLabel;
                        switchRewritten = true;
                    }
                }
                if (switchRewritten)
                {
                    int newSwitchIdx = fn.SwitchTables.Count;
                    fn.SwitchTables.Add(new IrSwitchTable(newDef, newTargets ?? tbl.TargetLabels));
                    ins = new IrInstruction { Op = IrOp.Switch, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src0, Aux = newSwitchIdx };
                }
            }

            newInstrs.Add(ins);
        }

        fn.Instrs = newInstrs;
        return true;
    }

    // =========================================================================
    // Pass 7: Counted Loop Unrolling & Sound CheckFuel Coalescing (O3)
    // =========================================================================

    private static bool RunLoopUnrolling(MutableFunction fn, OptimizationOptions opt)
    {
        int factor = Math.Min(opt.MaxLoopUnrollFactor, 4);
        if (factor < 2 || fn.LabelCount == 0 || fn.Locals.Count == 0)
            return false;

        var cfg = BuildCfg(fn);
        if (cfg.BlockCount < 2)
            return false;

        var instrs = fn.Instrs;
        var labelRefs = CountLabelReferences(fn);

        // Match simple single-back-edge counted loops:
        //   Label L_hdr:
        //     [optional loop-invariant LoadLocal(limLoc)]
        //     v_i = LoadLocal(ivLoc)
        //     v_cmp = LtSI32(v_i, v_lim) / LtSI64(v_i, v_lim)  [or GeSI32/64 with BranchIfTrue]
        //     BranchIfFalse(v_cmp, L_exit)                      [or BranchIfTrue(..., L_exit)]
        //     <straight-line body <= 24 ops, no inner labels/branches/calls, updates ivLoc = v_i + Const(step>0)>
        //     Jump L_hdr
        for (int b = 0; b < cfg.BlockCount; b++)
        {
            if (!cfg.Reachable[b]) continue;
            int hdrStart = cfg.BlockStart[b];
            if (instrs[hdrStart].Op != IrOp.Label) continue;
            int hdrLbl = instrs[hdrStart].Src0;

            // Find the single back-edge to hdrLbl
            int backBlock = -1;
            int backEdgeCount = 0;
            for (int p = 0; p < cfg.Preds[b].Count; p++)
            {
                int pred = cfg.Preds[b][p];
                if (cfg.Dominates(b, pred))
                {
                    backBlock = pred;
                    backEdgeCount++;
                }
            }
            if (backEdgeCount != 1 || backBlock < b) continue;

            // Support either single-block loop (b == backBlock) or classic 2-block loop (b, b+1 == backBlock)
            if (backBlock != b && backBlock != b + 1) continue;

            int loopEnd = cfg.BlockEnd[backBlock];
            if (instrs[loopEnd].Op != IrOp.Jump || instrs[loopEnd].Src0 != hdrLbl) continue;

            int loopLen = loopEnd - hdrStart + 1;
            if (loopLen > 18) continue;

            // Header must end in a conditional exit branch to exitLbl (outside [b..backBlock])
            int hdrEnd = cfg.BlockEnd[b];
            var hdrTerm = instrs[hdrEnd];
            if (hdrTerm.Op is not (IrOp.BranchIfFalse or IrOp.BranchIfTrue)) continue;
            int exitLbl = hdrTerm.Src1;
            int exitBlock = cfg.LabelToBlock[exitLbl];
            if (exitBlock == b || exitBlock == backBlock) continue;

            // No labels or branches inside the body (except header label at hdrStart and back-edge jump at loopEnd)
            bool cleanBody = true;
            bool hasTrapOrSideEffect = false;
            int fuelCheckCount = 0;
            long singleFuelCost = 0;
            int ivStoreCount = 0;
            int ivStoreIdx = -1;

            // Analyze header comparison
            int cmpVal = hdrTerm.Src0;
            int cmpIdx = -1;
            for (int i = hdrStart + 1; i < hdrEnd; i++)
            {
                if (instrs[i].Dest == cmpVal) { cmpIdx = i; break; }
            }
            if (cmpIdx < 0) continue;

            var cmpIns = instrs[cmpIdx];
            bool exitWhenFalse = hdrTerm.Op == IrOp.BranchIfFalse;
            bool isI32;
            int ivLoadVal;
            int limVal;

            // Recognize `i < lim` (continue when true)
            if (exitWhenFalse && cmpIns.Op is IrOp.LtSI32 or IrOp.LtSI64)
            {
                isI32 = cmpIns.Op == IrOp.LtSI32;
                ivLoadVal = cmpIns.Src0;
                limVal = cmpIns.Src1;
            }
            else if (!exitWhenFalse && cmpIns.Op is IrOp.GeSI32 or IrOp.GeSI64)
            {
                isI32 = cmpIns.Op == IrOp.GeSI32;
                ivLoadVal = cmpIns.Src0;
                limVal = cmpIns.Src1;
            }
            else
            {
                continue;
            }

            // ivLoadVal must be LoadLocal(ivLoc) inside header
            int ivLoc = -1;
            for (int i = hdrStart + 1; i < cmpIdx; i++)
            {
                if (instrs[i].Dest == ivLoadVal && instrs[i].Op == IrOp.LoadLocal)
                {
                    ivLoc = instrs[i].Src0;
                    break;
                }
            }
            if (ivLoc < 0) continue;

            // Verify limVal is loop-invariant (defined outside [hdrStart..loopEnd], OR LoadLocal of an unwritten local)
            int limLoc = -1;
            bool limDefinedInLoop = false;
            for (int i = hdrStart + 1; i < loopEnd; i++)
            {
                if (instrs[i].Dest == limVal)
                {
                    limDefinedInLoop = true;
                    if (instrs[i].Op == IrOp.LoadLocal)
                        limLoc = instrs[i].Src0;
                    break;
                }
            }
            if (limDefinedInLoop && limLoc < 0) continue;

            // Scan body [hdrEnd + 1 .. loopEnd - 1]
            int bodyStart = hdrEnd + 1;
            int bodyEnd = loopEnd - 1;
            if (bodyStart > bodyEnd) continue;

            // Ensure header has no side effects or traps (other than CheckFuel) between hdrStart+1 and hdrEnd-1
            bool hasHeaderCheckFuel = false;
            for (int i = hdrStart + 1; i < hdrEnd; i++)
            {
                var hi = instrs[i];
                var op = hi.Op;
                if (op == IrOp.CheckFuel)
                {
                    hasHeaderCheckFuel = true;
                    fuelCheckCount++;
                    singleFuelCost += hi.Imm;
                    continue;
                }
                if (op is IrOp.Nop or IrOp.LoadLocal || IsPureTrapFree(op))
                    continue;
                cleanBody = false;
                break;
            }
            if (!cleanBody) continue;

            for (int i = bodyStart; i <= bodyEnd; i++)
            {
                var bi = instrs[i];
                if (bi.Op == IrOp.Label || IsTerminator(bi.Op)
                    || bi.Op is IrOp.CallLocal or IrOp.CallHelper or IrOp.TailCallLocal)
                {
                    cleanBody = false;
                    break;
                }

                if (bi.Op == IrOp.CheckFuel)
                {
                    fuelCheckCount++;
                    singleFuelCost += bi.Imm;
                }
                else if (CanTrapOrHaveSideEffect(bi.Op) && bi.Op != IrOp.StoreLocal)
                {
                    hasTrapOrSideEffect = true;
                }

                if (bi.Op == IrOp.StoreLocal)
                {
                    if (bi.Src0 == limLoc) { cleanBody = false; break; }
                    if (bi.Src0 == ivLoc)
                    {
                        ivStoreCount++;
                        ivStoreIdx = i;
                    }
                }
            }

            if (!cleanBody || ivStoreCount != 1) continue;

            // Verify ivStore stores Add(ivLoadVal_or_sameLocLoad, Const(step > 0))
            int nextVal = instrs[ivStoreIdx].Src1;
            int addIdx = -1;
            for (int i = bodyStart; i < ivStoreIdx; i++)
            {
                if (instrs[i].Dest == nextVal) { addIdx = i; break; }
            }
            if (addIdx < 0) continue;

            var addIns = instrs[addIdx];
            var expectedAdd = isI32 ? IrOp.AddI32 : IrOp.AddI64;
            if (addIns.Op != expectedAdd) continue;

            // Check one operand is ivLoadVal (or a LoadLocal(ivLoc) in body before ivStoreIdx) and the other is positive constant
            int stepSrc = -1;
            if (IsIvRead(addIns.Src0, ivLoadVal, ivLoc, instrs, bodyStart, addIdx))
                stepSrc = addIns.Src1;
            else if (IsIvRead(addIns.Src1, ivLoadVal, ivLoc, instrs, bodyStart, addIdx))
                stepSrc = addIns.Src0;
            else
                continue;

            if (!TryFindConstValue(fn, stepSrc, out long stepVal))
                continue;

            if (stepVal <= 0 || stepVal > 1024)
                continue;

            long kStep = stepVal * factor;
            if (isI32 && kStep > int.MaxValue / 2)
                continue;

            // Check whether ANY SSA value defined inside [hdrStart..loopEnd] escapes after the loop!
            // (If an SSA value defined inside the loop is used outside, we can't duplicate it cleanly.)
            var definedInLoop = new HashSet<int>();
            for (int i = hdrStart; i <= loopEnd; i++)
            {
                if (instrs[i].Dest >= 0)
                    definedInLoop.Add(instrs[i].Dest);
            }
            bool ssaEscapes = false;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (i >= hdrStart && i <= loopEnd) continue;
                var oi = instrs[i];
                int mask = GetSsaOperandMask(oi.Op, fn.IsVoidReturn);
                if ((mask & 1) != 0 && definedInLoop.Contains(oi.Src0)) { ssaEscapes = true; break; }
                if ((mask & 2) != 0 && definedInLoop.Contains(oi.Src1)) { ssaEscapes = true; break; }
                if ((mask & 4) != 0 && definedInLoop.Contains(oi.Src2)) { ssaEscapes = true; break; }
                if (oi.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
                {
                    var ca = fn.CallArgs[oi.Src0].ArgValueIds;
                    for (int a = 0; a < ca.Length; a++)
                        if (definedInLoop.Contains(ca[a])) { ssaEscapes = true; break; }
                    if (ssaEscapes) break;
                }
            }
            if (ssaEscapes) continue;

            // Can we coalesce CheckFuel across the k unrolled copies?
            // Sound ONLY when body has NO other traps and NO observable side effects (only locals + pure ALU + CheckFuel)
            // and k * singleFuelCost fits in Int32!
            bool coalesceFuel = opt.EnableFuelCheckCoalescing
                && !hasTrapOrSideEffect
                && fuelCheckCount > 0
                && singleFuelCost > 0
                && singleFuelCost * factor <= int.MaxValue;

            // Emit unrolled main loop + scalar remainder tail!
            // Main loop header reuses hdrLbl so all incoming outside jumps enter the fast unrolled loop directly!
            int tailLbl = fn.AllocLabel();
            var ivType = isI32 ? IrType.I32 : IrType.I64;

            var unrolled = new List<IrInstruction>(instrs.Count + (bodyEnd - bodyStart + 1) * factor + 24);
            for (int i = 0; i < hdrStart; i++)
                unrolled.Add(instrs[i]);

            // --- Unrolled Main Loop Header (at hdrLbl) ---
            unrolled.Add(new IrInstruction { Op = IrOp.Label, ResultType = IrType.Void, Dest = -1, Src0 = hdrLbl });

            int mainLimVal = limVal;
            if (limLoc >= 0)
            {
                mainLimVal = fn.AllocValue(ivType);
                unrolled.Add(new IrInstruction { Op = IrOp.LoadLocal, ResultType = ivType, Dest = mainLimVal, Src0 = limLoc });
            }
            int mainIvVal = fn.AllocValue(ivType);
            unrolled.Add(new IrInstruction { Op = IrOp.LoadLocal, ResultType = ivType, Dest = mainIvVal, Src0 = ivLoc });

            // Overflow-proof guard:
            //   1. if !(mainIvVal < mainLimVal) goto exitLbl
            //   2. diff = mainLimVal - mainIvVal
            //   3. if !( (unsigned)diff >= (unsigned)(factor * step) ) goto tailLbl
            int ltVal = fn.AllocValue(IrType.I32);
            unrolled.Add(new IrInstruction
            {
                Op = isI32 ? IrOp.LtSI32 : IrOp.LtSI64,
                ResultType = IrType.I32,
                Dest = ltVal,
                Src0 = mainIvVal,
                Src1 = mainLimVal,
            });
            unrolled.Add(new IrInstruction { Op = IrOp.BranchIfFalse, ResultType = IrType.Void, Dest = -1, Src0 = ltVal, Src1 = hasHeaderCheckFuel ? tailLbl : exitLbl });

            int diffVal = fn.AllocValue(ivType);
            unrolled.Add(new IrInstruction
            {
                Op = isI32 ? IrOp.SubI32 : IrOp.SubI64,
                ResultType = ivType,
                Dest = diffVal,
                Src0 = mainLimVal,
                Src1 = mainIvVal,
            });
            int kStepConst = fn.AllocValue(ivType);
            unrolled.Add(new IrInstruction
            {
                Op = isI32 ? IrOp.ConstI32 : IrOp.ConstI64,
                ResultType = ivType,
                Dest = kStepConst,
                Imm = kStep,
            });
            int enoughVal = fn.AllocValue(IrType.I32);
            unrolled.Add(new IrInstruction
            {
                Op = isI32 ? IrOp.GeUI32 : IrOp.GeUI64,
                ResultType = IrType.I32,
                Dest = enoughVal,
                Src0 = diffVal,
                Src1 = kStepConst,
            });
            unrolled.Add(new IrInstruction { Op = IrOp.BranchIfFalse, ResultType = IrType.Void, Dest = -1, Src0 = enoughVal, Src1 = tailLbl });

            // Coalesced CheckFuel once at top of unrolled body
            if (coalesceFuel)
            {
                unrolled.Add(new IrInstruction
                {
                    Op = IrOp.CheckFuel,
                    ResultType = IrType.Void,
                    Dest = -1,
                    Imm = singleFuelCost * factor,
                });
            }

            // Emit `factor` cloned copies of the loop body
            for (int copy = 0; copy < factor; copy++)
            {
                var cloneMap = new Dictionary<int, int>(loopLen);
                // Re-bind header SSA values used inside body:
                // Copy 0 can reuse mainIvVal/mainLimVal; copies 1..k-1 reload ivLoc (forwarded by subsequent LocalForwarding!)
                if (copy == 0)
                {
                    cloneMap[ivLoadVal] = mainIvVal;
                    if (limLoc >= 0) cloneMap[limVal] = mainLimVal;
                }
                else
                {
                    int reloadedIv = fn.AllocValue(ivType);
                    unrolled.Add(new IrInstruction { Op = IrOp.LoadLocal, ResultType = ivType, Dest = reloadedIv, Src0 = ivLoc });
                    cloneMap[ivLoadVal] = reloadedIv;
                    if (limLoc >= 0) cloneMap[limVal] = mainLimVal;
                }

                // Clone any other instructions from header (between hdrStart+1 and hdrEnd-1) if needed
                for (int i = hdrStart + 1; i < hdrEnd; i++)
                {
                    var hi = instrs[i];
                    if (hi.Op == IrOp.CheckFuel)
                    {
                        if (!coalesceFuel)
                            unrolled.Add(hi);
                        continue;
                    }
                    if (hi.Dest < 0 || hi.Dest == ivLoadVal || hi.Dest == limVal)
                        continue;
                    int nd = fn.AllocValue(hi.ResultType);
                    cloneMap[hi.Dest] = nd;
                    unrolled.Add(CloneInstr(in hi, nd, cloneMap, fn.IsVoidReturn));
                }

                // Clone body instructions
                for (int i = bodyStart; i <= bodyEnd; i++)
                {
                    var bi = instrs[i];
                    if (bi.Op == IrOp.Nop) continue;
                    if (coalesceFuel && bi.Op == IrOp.CheckFuel) continue;

                    int nd = -1;
                    if (bi.Dest >= 0)
                    {
                        nd = fn.AllocValue(bi.ResultType);
                        cloneMap[bi.Dest] = nd;
                    }
                    unrolled.Add(CloneInstr(in bi, nd, cloneMap, fn.IsVoidReturn));
                }
            }

            unrolled.Add(new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = hdrLbl });

            // --- Scalar Remainder Tail Loop (at tailLbl) ---
            unrolled.Add(new IrInstruction { Op = IrOp.Label, ResultType = IrType.Void, Dest = -1, Src0 = tailLbl });
            for (int i = hdrStart + 1; i < loopEnd; i++)
                unrolled.Add(instrs[i]);
            unrolled.Add(new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = tailLbl });

            // Remainder of function after loopEnd
            for (int i = loopEnd + 1; i < instrs.Count; i++)
                unrolled.Add(instrs[i]);

            fn.Instrs = unrolled;
            return true; // Unroll outermost/first eligible hot counted loop cleanly (avoids excessive code bloat)
        }

        return false;
    }

    private static bool IsIvRead(int valId, int hdrIvLoadVal, int ivLoc, List<IrInstruction> instrs, int bodyStart, int limitIdx)
    {
        if (valId == hdrIvLoadVal) return true;
        for (int i = bodyStart; i < limitIdx; i++)
        {
            if (instrs[i].Dest == valId && instrs[i].Op == IrOp.LoadLocal && instrs[i].Src0 == ivLoc)
                return true;
        }
        return false;
    }

    private static bool TryFindConstValue(MutableFunction fn, int valId, out long value)
    {
        for (int i = 0; i < fn.Instrs.Count; i++)
        {
            var ins = fn.Instrs[i];
            if (ins.Dest == valId)
            {
                if (ins.Op is IrOp.ConstI32 or IrOp.ConstI64)
                {
                    value = ins.Op == IrOp.ConstI32 ? (int)ins.Imm : ins.Imm;
                    return true;
                }
                value = 0;
                return false;
            }
        }
        value = 0;
        return false;
    }

    private static IrInstruction CloneInstr(in IrInstruction ins, int newDest, Dictionary<int, int> map, bool isVoidReturn)
    {
        int Map(int v) => map.TryGetValue(v, out int r) ? r : v;
        int mask = GetSsaOperandMask(ins.Op, isVoidReturn);
        return new IrInstruction
        {
            Op = ins.Op,
            ResultType = ins.ResultType,
            Dest = newDest,
            Src0 = (mask & 1) != 0 ? Map(ins.Src0) : ins.Src0,
            Src1 = (mask & 2) != 0 ? Map(ins.Src1) : ins.Src1,
            Src2 = (mask & 4) != 0 ? Map(ins.Src2) : ins.Src2,
            Aux = ins.Aux,
            Imm = ins.Imm,
        };
    }

    // =========================================================================
    // Pass 8: CFG Cleanup, Jump Threading, Unreachable Pruning & DCE
    // =========================================================================

    private static bool RunDceAndCfgCleanup(MutableFunction fn)
    {
        bool anyChanged = false;
        var instrs = fn.Instrs;

        // 8a. Jump Threading (resolve label -> Jump L2 chains, cycle-safe)
        if (fn.LabelCount > 0)
        {
            var labelTarget = new int[fn.LabelCount];
            Array.Fill(labelTarget, -1);

            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].Op == IrOp.Label)
                {
                    int lbl = instrs[i].Src0;
                    int next = i + 1;
                    while (next < instrs.Count && instrs[next].Op == IrOp.Nop)
                        next++;
                    if (next < instrs.Count && instrs[next].Op == IrOp.Jump && instrs[next].Src0 != lbl)
                        labelTarget[lbl] = instrs[next].Src0;
                    else if (next < instrs.Count && instrs[next].Op == IrOp.Label && instrs[next].Src0 != lbl)
                        labelTarget[lbl] = instrs[next].Src0;
                }
            }

            int ResolveLabel(int lbl)
            {
                int cur = lbl;
                int steps = 0;
                while ((uint)cur < (uint)labelTarget.Length && labelTarget[cur] >= 0 && steps < fn.LabelCount)
                {
                    cur = labelTarget[cur];
                    steps++;
                }
                return cur;
            }

            for (int i = 0; i < instrs.Count; i++)
            {
                var ins = instrs[i];
                if (ins.Op == IrOp.Jump)
                {
                    int t = ResolveLabel(ins.Src0);
                    if (t != ins.Src0)
                    {
                        instrs[i] = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = t };
                        anyChanged = true;
                    }
                }
                else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse)
                {
                    int t = ResolveLabel(ins.Src1);
                    if (t != ins.Src1)
                    {
                        instrs[i] = new IrInstruction { Op = ins.Op, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src0, Src1 = t };
                        anyChanged = true;
                    }
                }
                else if (ins.Op == IrOp.Switch)
                {
                    var tbl = fn.SwitchTables[ins.Aux];
                    int newDef = ResolveLabel(tbl.DefaultLabel);
                    bool swChanged = newDef != tbl.DefaultLabel;
                    var targets = tbl.TargetLabels;
                    for (int t = 0; t < targets.Length; t++)
                    {
                        int nt = ResolveLabel(targets[t]);
                        if (nt != targets[t]) { targets[t] = nt; swChanged = true; }
                    }
                    if (swChanged)
                    {
                        fn.SwitchTables[ins.Aux] = new IrSwitchTable(newDef, targets);
                        anyChanged = true;
                    }
                }
            }

            // Remove redundant Jump/Branch directly to the immediately following Label
            for (int i = 0; i < instrs.Count; i++)
            {
                var ins = instrs[i];
                if (ins.Op is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse)
                {
                    int target = ins.Op == IrOp.Jump ? ins.Src0 : ins.Src1;
                    int next = i + 1;
                    while (next < instrs.Count && instrs[next].Op == IrOp.Nop)
                        next++;
                    if (next < instrs.Count && instrs[next].Op == IrOp.Label && instrs[next].Src0 == target)
                    {
                        instrs[i] = default; // Nop
                        anyChanged = true;
                    }
                }
            }
        }

        // 8b. Unreachable Block Pruning via CFG reachability
        if (fn.LabelCount > 0)
        {
            var cfg = BuildCfg(fn);
            for (int b = 0; b < cfg.BlockCount; b++)
            {
                if (cfg.Reachable[b]) continue;
                for (int i = cfg.BlockStart[b]; i <= cfg.BlockEnd[b]; i++)
                {
                    if (instrs[i].Op != IrOp.Nop)
                    {
                        instrs[i] = default;
                        anyChanged = true;
                    }
                }
            }
        }

        // 8c. Worklist Dead Code Elimination (preserves all side-effecting & trapping instructions)
        int valCount = fn.ValueTypes.Count;
        var useCount = new int[valCount];
        var defIdx = new int[valCount];
        Array.Fill(defIdx, -1);

        for (int i = 0; i < instrs.Count; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.Nop) continue;
            if (ins.Dest >= 0) defIdx[ins.Dest] = i;

            int mask = GetSsaOperandMask(ins.Op, fn.IsVoidReturn);
            if ((mask & 1) != 0) useCount[ins.Src0]++;
            if ((mask & 2) != 0) useCount[ins.Src1]++;
            if ((mask & 4) != 0) useCount[ins.Src2]++;
            if (ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
            {
                var ca = fn.CallArgs[ins.Src0].ArgValueIds;
                for (int a = 0; a < ca.Length; a++)
                    useCount[ca[a]]++;
            }
        }

        var deadWork = new Stack<int>();
        for (int v = 0; v < valCount; v++)
        {
            if (useCount[v] == 0 && defIdx[v] >= 0 && CanDeleteIfUnused(instrs[defIdx[v]].Op))
                deadWork.Push(v);
        }

        while (deadWork.Count > 0)
        {
            int v = deadWork.Pop();
            int idx = defIdx[v];
            if (idx < 0) continue;
            var ins = instrs[idx];
            if (ins.Op == IrOp.Nop) continue;

            instrs[idx] = default;
            defIdx[v] = -1;
            anyChanged = true;

            int mask = GetSsaOperandMask(ins.Op, fn.IsVoidReturn);
            if ((mask & 1) != 0 && --useCount[ins.Src0] == 0 && defIdx[ins.Src0] >= 0 && CanDeleteIfUnused(instrs[defIdx[ins.Src0]].Op))
                deadWork.Push(ins.Src0);
            if ((mask & 2) != 0 && --useCount[ins.Src1] == 0 && defIdx[ins.Src1] >= 0 && CanDeleteIfUnused(instrs[defIdx[ins.Src1]].Op))
                deadWork.Push(ins.Src1);
            if ((mask & 4) != 0 && --useCount[ins.Src2] == 0 && defIdx[ins.Src2] >= 0 && CanDeleteIfUnused(instrs[defIdx[ins.Src2]].Op))
                deadWork.Push(ins.Src2);
        }

        // 8d. Remove unreferenced labels (which also enables merging consecutive basic blocks and unlocks BatchSimd!)
        if (fn.LabelCount > 0)
        {
            var refs = CountLabelReferences(fn);
            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].Op == IrOp.Label && refs[instrs[i].Src0] == 0)
                {
                    instrs[i] = default;
                    anyChanged = true;
                }
            }
        }

        return anyChanged;
    }

    private static int[] CountLabelReferences(MutableFunction fn)
    {
        var refs = new int[fn.LabelCount];
        var instrs = fn.Instrs;
        for (int i = 0; i < instrs.Count; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.Jump)
                refs[ins.Src0]++;
            else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse)
                refs[ins.Src1]++;
            else if (ins.Op == IrOp.Switch)
            {
                var tbl = fn.SwitchTables[ins.Aux];
                refs[tbl.DefaultLabel]++;
                for (int t = 0; t < tbl.TargetLabels.Length; t++)
                    refs[tbl.TargetLabels[t]]++;
            }
        }
        return refs;
    }

    // =========================================================================
    // Dense Compaction -> Immutable IrFunction
    // =========================================================================

    private static IrFunction Compact(MutableFunction fn)
    {
        var instrs = fn.Instrs;
        var valRemap = new int[fn.ValueTypes.Count];
        Array.Fill(valRemap, -1);
        var newValTypes = new List<IrType>(fn.ValueTypes.Count);

        var localRemap = new int[fn.Locals.Count];
        Array.Fill(localRemap, -1);
        var newLocals = new List<IrType>(fn.Locals.Count);

        var labelRemap = new int[fn.LabelCount];
        Array.Fill(labelRemap, -1);
        int newLabelCount = 0;

        var switchRemap = new int[fn.SwitchTables.Count];
        Array.Fill(switchRemap, -1);
        var newSwitches = new List<IrSwitchTable>();

        var newCallArgs = new List<IrCallArgs>();

        // First pass: assign dense IDs to live labels, locals, and SSA values
        int liveCount = 0;
        for (int i = 0; i < instrs.Count; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.Nop) continue;
            liveCount++;

            if (ins.Op == IrOp.Label)
            {
                labelRemap[ins.Src0] = newLabelCount++;
            }
            else if (ins.Op is IrOp.LoadLocal or IrOp.StoreLocal)
            {
                if (localRemap[ins.Src0] < 0)
                {
                    localRemap[ins.Src0] = newLocals.Count;
                    newLocals.Add(fn.Locals[ins.Src0]);
                }
            }

            if (ins.Dest >= 0)
            {
                valRemap[ins.Dest] = newValTypes.Count;
                newValTypes.Add(ins.ResultType);
            }
        }

        // Second pass: emit compacted instruction array
        var compacted = new IrInstruction[liveCount];
        int outIdx = 0;
        for (int i = 0; i < instrs.Count; i++)
        {
            var ins = instrs[i];
            if (ins.Op == IrOp.Nop) continue;

            int dest = ins.Dest >= 0 ? valRemap[ins.Dest] : -1;
            int mask = GetSsaOperandMask(ins.Op, fn.IsVoidReturn);
            int s0 = (mask & 1) != 0 ? valRemap[ins.Src0] : ins.Src0;
            int s1 = (mask & 2) != 0 ? valRemap[ins.Src1] : ins.Src1;
            int s2 = (mask & 4) != 0 ? valRemap[ins.Src2] : ins.Src2;
            int aux = ins.Aux;

            switch (ins.Op)
            {
                case IrOp.LoadLocal:
                case IrOp.StoreLocal:
                    s0 = localRemap[s0];
                    break;
                case IrOp.Label:
                case IrOp.Jump:
                    s0 = labelRemap[s0];
                    break;
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                    s1 = labelRemap[s1];
                    break;
                case IrOp.Switch:
                {
                    int mappedSw = switchRemap[aux];
                    if (mappedSw < 0)
                    {
                        var oldTbl = fn.SwitchTables[aux];
                        var remappedTargets = new int[oldTbl.TargetLabels.Length];
                        for (int t = 0; t < remappedTargets.Length; t++)
                            remappedTargets[t] = labelRemap[oldTbl.TargetLabels[t]];
                        mappedSw = newSwitches.Count;
                        newSwitches.Add(new IrSwitchTable(labelRemap[oldTbl.DefaultLabel], remappedTargets));
                        switchRemap[aux] = mappedSw;
                    }
                    aux = mappedSw;
                    break;
                }
                case IrOp.CallLocal:
                case IrOp.TailCallLocal:
                case IrOp.CallHelper:
                {
                    var oldArgs = fn.CallArgs[s0].ArgValueIds;
                    var remappedArgs = new int[oldArgs.Length];
                    for (int a = 0; a < oldArgs.Length; a++)
                        remappedArgs[a] = valRemap[oldArgs[a]];
                    s0 = newCallArgs.Count;
                    newCallArgs.Add(new IrCallArgs(remappedArgs));
                    break;
                }
            }

            compacted[outIdx++] = new IrInstruction
            {
                Op = ins.Op,
                ResultType = ins.ResultType,
                Dest = dest,
                Src0 = s0,
                Src1 = s1,
                Src2 = s2,
                Aux = aux,
                Imm = ins.Imm,
            };
        }

        return new IrFunction(
            fn.Id,
            fn.Name,
            fn.Signature,
            newLocals.Count == 0 ? Array.Empty<IrType>() : newLocals.ToArray(),
            compacted,
            newValTypes.Count == 0 ? Array.Empty<IrType>() : newValTypes.ToArray(),
            newLabelCount,
            newSwitches.Count == 0 ? Array.Empty<IrSwitchTable>() : newSwitches.ToArray(),
            newCallArgs.Count == 0 ? Array.Empty<IrCallArgs>() : newCallArgs.ToArray());
    }

    // =========================================================================
    // Low-Level Numeric Helpers (Bit-Exact with IrInterpreter)
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IrOp ConstOpFor(IrType type) => type switch
    {
        IrType.I32 => IrOp.ConstI32,
        IrType.I64 => IrOp.ConstI64,
        IrType.F32 => IrOp.ConstF32,
        IrType.F64 => IrOp.ConstF64,
        _ => throw new InvalidOperationException($"Unsupported constant type {type}."),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IrOp ZeroConstOpFor(IrType type) => ConstOpFor(type);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IrOp SelectOpFor(IrType type) => type switch
    {
        IrType.I32 => IrOp.SelectI32,
        IrType.I64 => IrOp.SelectI64,
        IrType.F32 => IrOp.SelectF32,
        IrType.F64 => IrOp.SelectF64,
        _ => throw new InvalidOperationException($"Unsupported select type {type}."),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPow2U32(uint v, out int shift)
    {
        if (v >= 2u && (v & (v - 1u)) == 0)
        {
            shift = BitOperations.TrailingZeroCount(v);
            return true;
        }
        shift = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPow2U64(ulong v, out int shift)
    {
        if (v >= 2UL && (v & (v - 1UL)) == 0)
        {
            shift = BitOperations.TrailingZeroCount(v);
            return true;
        }
        shift = 0;
        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="bits"/> is an exact normal power of two <c>±2^k</c> whose reciprocal <c>±2^-k</c>
    /// is also a normal IEEE-754 double (<c>k in [-1022..1022]</c>). Dividing by such a constant is bit-exact identical to multiplying by its reciprocal.
    /// </summary>
    private static bool TryGetExactF64Pow2Reciprocal(long bits, out long recipBits)
    {
        ulong u = (ulong)bits;
        ulong mantissa = u & 0x000F_FFFF_FFFF_FFFFUL;
        int biasedExp = (int)((u >> 52) & 0x7FFUL);
        // Normal range: biasedExp in [1..2046], reciprocal biasedExp = 2046 - biasedExp must also be in [1..2046] => biasedExp in [1..2045]
        if (mantissa == 0 && biasedExp >= 1 && biasedExp <= 2045 && biasedExp != 1023)
        {
            int recipExp = 2046 - biasedExp;
            ulong sign = u & 0x8000_0000_0000_0000UL;
            recipBits = (long)(sign | ((ulong)recipExp << 52));
            return true;
        }
        recipBits = 0;
        return false;
    }

    private static bool TryGetExactF32Pow2Reciprocal(int bits, out int recipBits)
    {
        uint u = (uint)bits;
        uint mantissa = u & 0x007F_FFFFu;
        int biasedExp = (int)((u >> 23) & 0xFFu);
        // Normal range: biasedExp in [1..253] so reciprocal 254 - biasedExp is in [1..253]
        if (mantissa == 0 && biasedExp >= 1 && biasedExp <= 253 && biasedExp != 127)
        {
            int recipExp = 254 - biasedExp;
            uint sign = u & 0x8000_0000u;
            recipBits = (int)(sign | ((uint)recipExp << 23));
            return true;
        }
        recipBits = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AsF32(long raw) => BitConverter.Int32BitsToSingle((int)raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long FromF32(float v) => (uint)BitConverter.SingleToInt32Bits(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double AsF64(long raw) => BitConverter.Int64BitsToDouble(raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long FromF64(double v) => BitConverter.DoubleToInt64Bits(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SaturateF32ToI32(float v)
    {
        if (float.IsNaN(v)) return 0;
        if (v >= 2147483648.0f) return int.MaxValue;
        if (v <= -2147483648.0f) return int.MinValue;
        return (int)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SaturateF32ToI64(float v)
    {
        if (float.IsNaN(v)) return 0L;
        if (v >= 9223372036854775808.0f) return long.MaxValue;
        if (v <= -9223372036854775808.0f) return long.MinValue;
        return (long)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SaturateF64ToI32(double v)
    {
        if (double.IsNaN(v)) return 0;
        if (v >= 2147483648.0) return int.MaxValue;
        if (v <= -2147483648.0) return int.MinValue;
        return (int)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SaturateF64ToI64(double v)
    {
        if (double.IsNaN(v)) return 0L;
        if (v >= 9223372036854775808.0) return long.MaxValue;
        if (v <= -9223372036854775808.0) return long.MinValue;
        return (long)v;
    }
}
