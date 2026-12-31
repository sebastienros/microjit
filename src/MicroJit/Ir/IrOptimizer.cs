using System.Buffers;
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
    private static readonly IrInstruction NopInstr = new() { Op = IrOp.Nop, ResultType = IrType.Void, Dest = -1 };

    public static IrModule OptimizeModule(IrModule module, OptimizationOptions options)
    {
        if (!options.HasAnyIrOptimizations || module.Functions.Length == 0)
            return module;

        int fnCount = module.Functions.Length;
        bool allowInline = !options.StrictRecursionDepth && (options.MaxInlineInstructions > 0 || options.InlineSingleCaller);
        int[]? callCounts = null;
        bool[]? nonRecursive = null;
        int[]? order = null;

        if (allowInline && fnCount > 1)
            AnalyzeCallGraph(module, out callCounts, out nonRecursive, out order);

        var working = new IrFunction[fnCount];
        for (int i = 0; i < fnCount; i++)
            working[i] = module.Functions[i];

        bool anyChanged = false;
        for (int k = 0; k < fnCount; k++)
        {
            int f = order is not null ? order[k] : k;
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
            System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(working),
            module.ConstData,
            module.ExpectedHelpers,
            module.TypeProfileSiteCount);
    }

    public static IrFunction OptimizeFunction(
        IrModule module,
        int funcIndex,
        OptimizationOptions options,
        ReadOnlySpan<TypeProfileSnapshot> typeProfiles = default,
        bool stripTypeProfiles = true,
        bool trackGuardMisses = false)
    {
        var orig = module.Functions[funcIndex];
        bool hasProfiles = !typeProfiles.IsEmpty;
        if (!options.HasAnyIrOptimizations && !hasProfiles)
            return orig;

        int fnCount = module.Functions.Length;
        bool allowInline = options.HasAnyIrOptimizations && !options.StrictRecursionDepth && (options.MaxInlineInstructions > 0 || options.InlineSingleCaller);
        int[]? callCounts = null;
        bool[]? nonRecursive = null;
        if (allowInline && fnCount > 1)
            AnalyzeCallGraph(module, out callCounts, out nonRecursive, out _);

        var funcs = new IrFunction[fnCount];
        for (int i = 0; i < fnCount; i++)
            funcs[i] = module.Functions[i];

        return OptimizeFunctionCore(
            module,
            funcs,
            orig,
            options,
            callCounts,
            nonRecursive,
            allowRpoCanonicalization: true,
            typeProfiles: typeProfiles,
            stripTypeProfiles: stripTypeProfiles,
            trackGuardMisses: trackGuardMisses);
    }

    internal static IrModule OptimizeModuleWithoutRpo(IrModule module, OptimizationOptions options)
    {
        if (!options.HasAnyIrOptimizations || module.Functions.Length == 0)
            return module;

        int fnCount = module.Functions.Length;
        var working = new IrFunction[fnCount];
        for (int i = 0; i < fnCount; i++)
            working[i] = module.Functions[i];

        bool anyChanged = false;
        for (int f = 0; f < fnCount; f++)
        {
            var orig = working[f];
            var optFn = OptimizeFunctionCore(module, working, orig, options, callCounts: null, nonRecursive: null, allowRpoCanonicalization: false);
            if (!ReferenceEquals(optFn, orig))
            {
                working[f] = optFn;
                anyChanged = true;
            }
        }

        return anyChanged
            ? new IrModule(System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(working), module.ConstData, module.ExpectedHelpers, module.TypeProfileSiteCount)
            : module;
    }

    private static IrFunction OptimizeFunctionCore(
        IrModule module,
        IrFunction[] currentFuncs,
        IrFunction fn,
        OptimizationOptions opt,
        int[]? callCounts,
        bool[]? nonRecursive,
        bool allowRpoCanonicalization = true,
        ReadOnlySpan<TypeProfileSnapshot> typeProfiles = default,
        bool stripTypeProfiles = true,
        bool trackGuardMisses = false)
    {
        int maxInsns = opt.MaxIrOptimizerInstructions;
        if (maxInsns > 0 && fn.Instructions.Length > maxInsns && typeProfiles.IsEmpty)
            return fn;

        using var state = new MutableFunction(fn);
        CfgInfo cachedCfg = default;
        bool hasCfg = false;

        try
        {
            bool changed = false;

            void EnsureCfg(bool needDominators)
            {
                if (!hasCfg || (needDominators && !cachedCfg.HasDominators))
                {
                    if (hasCfg) cachedCfg.Dispose();
                    cachedCfg = BuildCfg(state, needDominators);
                    hasCfg = true;
                }
            }

            void InvalidateCfg()
            {
                if (hasCfg)
                {
                    cachedCfg.Dispose();
                    hasCfg = false;
                }
            }

            // 0. Profile-Guided GDV & Inline Cache Specialization (or ProfileTypeToken stripping when non-tiered)
            if (module.TypeProfileSiteCount > 0)
            {
                if (RunTypeProfileSpecialization(state, typeProfiles, stripTypeProfiles, trackGuardMisses))
                {
                    changed = true;
                    InvalidateCfg();
                }
            }

            if (!opt.HasAnyIrOptimizations || (maxInsns > 0 && state.InstrCount > maxInsns))
                return changed ? Compact(state) : fn;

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
            if (state.InstrCount > postInlineLimit)
                return changed ? Compact(state) : fn;

            // 1b. Canonicalize out-of-order CFGs (where a dominating block appears linearly after a dominated block)
            // into reverse post-order so dominance implies linear order and downstream passes optimize jump-to-bottom CFGs.
            if (allowRpoCanonicalization
                && state.LabelCount > 0
                && (opt.EnableLocalForwarding || opt.EnableValueNumberingAndLoadCse || opt.EnableLoopInvariantCodeMotion || opt.MaxLoopUnrollFactor > 1)
                && HasAnyBackwardEdge(state))
            {
                EnsureCfg(needDominators: true);
                if (TryCanonicalizeOutOfOrderCfg(state, ref cachedCfg))
                {
                    changed = true;
                    InvalidateCfg();
                }
            }

            // 2. Round 1: Local forwarding -> ConstFold/Algebraic -> If-Conversion -> Local forwarding -> CFG/DCE
            if (opt.EnableLocalForwarding && RunLocalForwarding(state, ref cachedCfg, ref hasCfg))
                changed = true;

            if (opt.EnableConstantFoldingAndAlgebraic || opt.AllowFpContraction)
            {
                if (RunConstFoldAndAlgebraic(state, module, opt, out bool cfCfgChanged))
                {
                    changed = true;
                    if (cfCfgChanged) InvalidateCfg();
                }
            }

            if (opt.EnableIfConversion && RunIfConversion(state))
            {
                changed = true;
                InvalidateCfg();
                if (opt.EnableLocalForwarding)
                    RunLocalForwarding(state, ref cachedCfg, ref hasCfg);
            }

            bool dirtySinceDce = true;
            if (opt.EnableDeadCodeAndCfgCleanup)
            {
                if (RunDceAndCfgCleanup(state, ref cachedCfg, ref hasCfg))
                    changed = true;
                dirtySinceDce = false;
            }

            // 3. Global Dominator GVN + Safe Load CSE + Exact-Type Guard Elimination
            if (opt.EnableValueNumberingAndLoadCse && state.InstrCount >= 2)
            {
                EnsureCfg(needDominators: true);
                if (RunGvnAndLoadCse(state, ref cachedCfg, out bool gvnCfgChanged))
                {
                    changed = true;
                    dirtySinceDce = true;
                    if (gvnCfgChanged) InvalidateCfg();
                    if (opt.EnableConstantFoldingAndAlgebraic || opt.AllowFpContraction)
                    {
                        if (RunConstFoldAndAlgebraic(state, module, opt, out bool postGvnCfgChanged) && postGvnCfgChanged)
                            InvalidateCfg();
                    }
                }
            }

            // 4. Loop-Invariant Code Motion (LICM)
            if (opt.EnableLoopInvariantCodeMotion && state.LabelCount > 0 && state.InstrCount >= 4 && HasAnyBackwardEdge(state))
            {
                EnsureCfg(needDominators: true);
                if (RunLicm(state, ref cachedCfg))
                {
                    changed = true;
                    dirtySinceDce = true;
                    InvalidateCfg();
                }
            }

            // 5. Counted Loop Unrolling (+ sound CheckFuel coalescing at O3)
            if (opt.MaxLoopUnrollFactor > 1 && state.InstrCount <= postInlineLimit && state.LabelCount > 0 && state.LocalCount > 0 && HasAnyBackwardEdge(state))
            {
                EnsureCfg(needDominators: true);
                if (RunLoopUnrolling(state, opt, ref cachedCfg))
                {
                    changed = true;
                    dirtySinceDce = true;
                    InvalidateCfg();
                    if (opt.EnableLocalForwarding)
                        RunLocalForwarding(state, ref cachedCfg, ref hasCfg);
                    if (opt.EnableConstantFoldingAndAlgebraic || opt.AllowFpContraction)
                    {
                        if (RunConstFoldAndAlgebraic(state, module, opt, out bool postUnrollCfgChanged) && postUnrollCfgChanged)
                            InvalidateCfg();
                    }
                    if (opt.EnableValueNumberingAndLoadCse && state.InstrCount >= 2)
                    {
                        EnsureCfg(needDominators: true);
                        if (RunGvnAndLoadCse(state, ref cachedCfg, out bool postUnrollGvnCfgChanged) && postUnrollGvnCfgChanged)
                            InvalidateCfg();
                    }
                }
            }

            // 6. Final cleanup & dense compaction (skip redundant cleanup pass if nothing changed since Round 1 DCE)
            if (opt.EnableDeadCodeAndCfgCleanup && dirtySinceDce && RunDceAndCfgCleanup(state, ref cachedCfg, ref hasCfg))
                changed = true;

            return changed ? Compact(state) : fn;
        }
        finally
        {
            if (hasCfg)
                cachedCfg.Dispose();
        }
    }

    // =========================================================================
    // Mutable Working Representation (ArrayPool-backed)
    // =========================================================================

    private sealed class MutableFunction : IDisposable
    {
        public readonly int Id;
        public readonly string Name;
        public readonly IrFunctionSignature Signature;
        public readonly bool IsVoidReturn;
        public IrType[] Locals;
        public int LocalCount;
        public IrInstruction[] Instrs;
        public int InstrCount;
        public IrType[] ValueTypes;
        public int ValueCount;
        public int LabelCount;
        public List<IrSwitchTable>? SwitchTables;
        public List<IrCallArgs>? CallArgs;
        private bool _disposed;

        public MutableFunction(IrFunction fn)
        {
            Id = fn.Id;
            Name = fn.Name;
            Signature = fn.Signature;
            IsVoidReturn = fn.Signature.ReturnType == IrType.Void;

            LocalCount = fn.Locals.Length;
            if (LocalCount > 0)
            {
                Locals = ArrayPool<IrType>.Shared.Rent(LocalCount);
                Array.Copy(fn.Locals, Locals, LocalCount);
            }
            else
            {
                Locals = Array.Empty<IrType>();
            }

            InstrCount = fn.Instructions.Length;
            if (InstrCount > 0)
            {
                Instrs = ArrayPool<IrInstruction>.Shared.Rent(InstrCount);
                Array.Copy(fn.Instructions, Instrs, InstrCount);
            }
            else
            {
                Instrs = Array.Empty<IrInstruction>();
            }

            ValueCount = fn.ValueTypes.Length;
            if (ValueCount > 0)
            {
                ValueTypes = ArrayPool<IrType>.Shared.Rent(ValueCount);
                Array.Copy(fn.ValueTypes, ValueTypes, ValueCount);
            }
            else
            {
                ValueTypes = Array.Empty<IrType>();
            }

            LabelCount = fn.LabelCount;

            if (fn.SwitchTables.Length > 0)
            {
                SwitchTables = new List<IrSwitchTable>(fn.SwitchTables.Length);
                for (int i = 0; i < fn.SwitchTables.Length; i++)
                {
                    var st = fn.SwitchTables[i];
                    var targetsCopy = new int[st.TargetLabels.Length];
                    Array.Copy(st.TargetLabels, targetsCopy, targetsCopy.Length);
                    SwitchTables.Add(new IrSwitchTable(st.DefaultLabel, targetsCopy));
                }
            }

            if (fn.CallArgs.Length > 0)
            {
                CallArgs = new List<IrCallArgs>(fn.CallArgs.Length);
                for (int i = 0; i < fn.CallArgs.Length; i++)
                {
                    var ca = fn.CallArgs[i];
                    var argsCopy = new int[ca.ArgValueIds.Length];
                    Array.Copy(ca.ArgValueIds, argsCopy, argsCopy.Length);
                    CallArgs.Add(new IrCallArgs(argsCopy));
                }
            }
        }

        public List<IrSwitchTable> EnsureSwitchTables() => SwitchTables ??= new List<IrSwitchTable>(4);
        public List<IrCallArgs> EnsureCallArgs() => CallArgs ??= new List<IrCallArgs>(4);

        public int AllocValue(IrType type)
        {
            if (ValueCount == ValueTypes.Length)
            {
                var next = ArrayPool<IrType>.Shared.Rent(Math.Max(ValueTypes.Length * 2, 32));
                if (ValueCount > 0) Array.Copy(ValueTypes, next, ValueCount);
                if (ValueTypes.Length > 0) ArrayPool<IrType>.Shared.Return(ValueTypes, clearArray: false);
                ValueTypes = next;
            }
            int id = ValueCount++;
            ValueTypes[id] = type;
            return id;
        }

        public int AllocLocal(IrType type)
        {
            if (LocalCount == Locals.Length)
            {
                var next = ArrayPool<IrType>.Shared.Rent(Math.Max(Locals.Length * 2, 16));
                if (LocalCount > 0) Array.Copy(Locals, next, LocalCount);
                if (Locals.Length > 0) ArrayPool<IrType>.Shared.Return(Locals, clearArray: false);
                Locals = next;
            }
            int id = LocalCount++;
            Locals[id] = type;
            return id;
        }

        public int AllocLabel() => LabelCount++;

        public void ReplaceInstrs(IrInstruction[] newBuf, int newCount)
        {
            if (Instrs.Length > 0 && !ReferenceEquals(Instrs, newBuf))
                ArrayPool<IrInstruction>.Shared.Return(Instrs, clearArray: false);
            Instrs = newBuf;
            InstrCount = newCount;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Instrs.Length > 0) { ArrayPool<IrInstruction>.Shared.Return(Instrs, clearArray: false); Instrs = Array.Empty<IrInstruction>(); }
            if (ValueTypes.Length > 0) { ArrayPool<IrType>.Shared.Return(ValueTypes, clearArray: false); ValueTypes = Array.Empty<IrType>(); }
            if (Locals.Length > 0) { ArrayPool<IrType>.Shared.Return(Locals, clearArray: false); Locals = Array.Empty<IrType>(); }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendInstr(ref IrInstruction[] buf, ref int count, in IrInstruction ins)
    {
        if (count == buf.Length)
            GrowInstrBuf(ref buf, count);
        buf[count++] = ins;
    }

    private static void GrowInstrBuf(ref IrInstruction[] buf, int count)
    {
        var next = ArrayPool<IrInstruction>.Shared.Rent(Math.Max(buf.Length * 2, 32));
        if (count > 0)
            Array.Copy(buf, next, count);
        if (buf.Length > 0)
            ArrayPool<IrInstruction>.Shared.Return(buf, clearArray: false);
        buf = next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextPowerOfTwo(int v)
    {
        uint u = (uint)(v - 1);
        u |= u >> 1;
        u |= u >> 2;
        u |= u >> 4;
        u |= u >> 8;
        u |= u >> 16;
        return (int)(u + 1);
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
            IrOp.Nop or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj
                or IrOp.Arg or IrOp.LoadLocal or IrOp.BufLen or IrOp.DataLen
                or IrOp.Label or IrOp.Jump or IrOp.CheckFuel or IrOp.Trap
                or IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper => 0,

            // Only Src1 is SSA (Src0 is local index)
            IrOp.StoreLocal => 0b010,

            // Only Src0 is SSA (Src1 is label ID, writable flag, or unused)
            IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken or IrOp.Switch
                or IrOp.CheckBufWindow
                or IrOp.CheckNotNull or IrOp.ObjLoadTypeToken or IrOp.CheckExactType or IrOp.ProfileTypeToken
                or IrOp.ObjLoadU8 or IrOp.ObjLoadU16 or IrOp.ObjLoadI32
                or IrOp.ObjLoadI64 or IrOp.ObjLoadF32 or IrOp.ObjLoadF64 or IrOp.ObjLoadObj
                or IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.WindowLoadI32
                or IrOp.WindowLoadI64 or IrOp.WindowLoadF32 or IrOp.WindowLoadF64 or IrOp.WindowLoadObj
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
            IrOp.SelectI32 or IrOp.SelectI64 or IrOp.SelectF32 or IrOp.SelectF64 or IrOp.SelectObj
                or IrOp.WindowStoreObj
                or IrOp.FmaF32 or IrOp.FmaF64
                or IrOp.MatchBytes or IrOp.CopyDataToBuf
                or IrOp.FindCharRangeU16 or IrOp.SkipCharRangeU16 => 0b111,

            // All remaining ops are binary (Src0, Src1 are SSA; note ObjSliceWindow packs metadata in Src2):
            // ALU, Div/Rem, Bitwise, Shifts, Min/Max/Pow/Atan2, Comparisons (incl. EqObj/NeObj),
            // BufStore*, WindowStore*, ObjStore*, ObjSliceWindow, FindCharU16, FindByteU8
            _ => 0b011,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTerminator(IrOp op)
        => op is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal;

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
    /// (and immutable function arguments / constant data length / immutable object MethodTable* headers). Safe for DCE, GVN, and speculative hoisting.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPureTrapFree(IrOp op)
    {
        return op switch
        {
            IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj or IrOp.Arg or IrOp.DataLen
                or IrOp.ObjLoadTypeToken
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
                or IrOp.EqObj or IrOp.NeObj
                or IrOp.SelectI32 or IrOp.SelectI64 or IrOp.SelectF32 or IrOp.SelectF64 or IrOp.SelectObj => true,
            _ => false,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWindowLoad(IrOp op)
        => op is IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.WindowLoadI32
            or IrOp.WindowLoadI64 or IrOp.WindowLoadF32 or IrOp.WindowLoadF64 or IrOp.WindowLoadObj;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsObjLoad(IrOp op)
        => op is IrOp.ObjLoadU8 or IrOp.ObjLoadU16 or IrOp.ObjLoadI32
            or IrOp.ObjLoadI64 or IrOp.ObjLoadF32 or IrOp.ObjLoadF64 or IrOp.ObjLoadObj;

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
            or IrOp.WindowStoreU8 or IrOp.WindowStoreU16 or IrOp.WindowStoreI32 or IrOp.WindowStoreI64 or IrOp.WindowStoreF32 or IrOp.WindowStoreF64 or IrOp.WindowStoreObj
            or IrOp.ObjStoreU8 or IrOp.ObjStoreU16 or IrOp.ObjStoreI32 or IrOp.ObjStoreI64 or IrOp.ObjStoreF32 or IrOp.ObjStoreF64 or IrOp.ObjStoreObj
            or IrOp.CopyDataToBuf or IrOp.CallLocal or IrOp.CallHelper or IrOp.TailCallLocal;

    /// <summary>
    /// Returns true if the instruction is dead-code-eliminable when its destination SSA value has zero uses.
    /// Includes all pure trap-free ops plus <see cref="IrOp.LoadLocal"/>, <c>WindowLoad*</c>, and <c>ObjLoad*</c>
    /// (which are statically proved never to trap and have no side effects).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanDeleteIfUnused(IrOp op)
        => IsPureTrapFree(op) || op == IrOp.LoadLocal || IsWindowLoad(op) || IsObjLoad(op);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanTrapOrHaveSideEffect(IrOp op)
        => !CanDeleteIfUnused(op) && op != IrOp.Nop && op != IrOp.Label;

    private static IrInstruction RewriteOperands(in IrInstruction ins, int[] alias, int aliasLen, bool isVoidReturn, List<IrCallArgs>? callArgs)
    {
        int mask = GetSsaOperandMask(ins.Op, isVoidReturn);
        int s0 = ins.Src0;
        int s1 = ins.Src1;
        int s2 = ins.Src2;
        bool changed = false;

        if ((mask & 1) != 0 && (uint)s0 < (uint)aliasLen)
        {
            int r = ResolveAlias(alias, aliasLen, s0);
            if (r != s0) { s0 = r; changed = true; }
        }
        if ((mask & 2) != 0 && (uint)s1 < (uint)aliasLen)
        {
            int r = ResolveAlias(alias, aliasLen, s1);
            if (r != s1) { s1 = r; changed = true; }
        }
        if ((mask & 4) != 0 && (uint)s2 < (uint)aliasLen)
        {
            int r = ResolveAlias(alias, aliasLen, s2);
            if (r != s2) { s2 = r; changed = true; }
        }

        if (callArgs is not null && ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
        {
            var args = callArgs[ins.Src0].ArgValueIds;
            for (int a = 0; a < args.Length; a++)
            {
                int orig = args[a];
                if ((uint)orig < (uint)aliasLen)
                {
                    int r = ResolveAlias(alias, aliasLen, orig);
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
    private static int ResolveAlias(int[] alias, int aliasLen, int v)
    {
        int cur = v;
        while ((uint)cur < (uint)aliasLen && alias[cur] != cur)
            cur = alias[cur];
        // Path compression
        int p = v;
        while ((uint)p < (uint)aliasLen && alias[p] != cur)
        {
            int next = alias[p];
            alias[p] = cur;
            p = next;
        }
        return cur;
    }

    private static void ApplyAliases(MutableFunction fn, int[] alias, int aliasLen)
    {
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        var callArgs = fn.CallArgs;
        bool isVoid = fn.IsVoidReturn;
        for (int i = 0; i < n; i++)
        {
            ref var ins = ref instrs[i];
            if (ins.Op == IrOp.Nop) continue;
            ins = RewriteOperands(in ins, alias, aliasLen, isVoid, callArgs);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillIdentityAlias(int[] arr, int count)
    {
        for (int i = 0; i < count; i++)
            arr[i] = i;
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
        int origCount = caller.InstrCount;
        var origInstrs = caller.Instrs;
        for (int i = 0; i < origCount; i++)
        {
            ref readonly var ins = ref origInstrs[i];
            if (ins.Op == IrOp.CallLocal && IsCalleeInlineable(caller.Id, funcs[ins.Aux], maxInline, opt.InlineSingleCaller, singleCallerCap, callCounts, nonRecursive))
            {
                anyCandidate = true;
                break;
            }
        }

        if (!anyCandidate)
            return false;

        var newInstrs = ArrayPool<IrInstruction>.Shared.Rent(origCount + 64);
        int newCount = 0;
        var alias = new Dictionary<int, int>();
        int inlinedCount = 0;

        try
        {
            for (int i = 0; i < origCount; i++)
            {
                var ins = origInstrs[i];
                if (alias.Count > 0)
                    ins = RewriteWithMap(in ins, alias, caller.IsVoidReturn, caller.CallArgs);

                if (ins.Op == IrOp.CallLocal
                    && inlinedCount < MaxInlineExpansionSites
                    && newCount + funcs[ins.Aux].Instructions.Length <= callerBudget
                    && IsCalleeInlineable(caller.Id, funcs[ins.Aux], maxInline, opt.InlineSingleCaller, singleCallerCap, callCounts, nonRecursive))
                {
                    var callee = funcs[ins.Aux];
                    var argIds = caller.CallArgs![ins.Src0].ArgValueIds;
                    InlineCallee(caller, callee, argIds, ins.Dest, ref newInstrs, ref newCount, alias);
                    inlinedCount++;
                    continue;
                }

                AppendInstr(ref newInstrs, ref newCount, in ins);
            }

            if (inlinedCount == 0)
            {
                ArrayPool<IrInstruction>.Shared.Return(newInstrs, clearArray: false);
                return false;
            }

            caller.ReplaceInstrs(newInstrs, newCount);
            return true;
        }
        catch
        {
            ArrayPool<IrInstruction>.Shared.Return(newInstrs, clearArray: false);
            throw;
        }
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
        ref IrInstruction[] output,
        ref int outCount,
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
        int localBase = caller.LocalCount;
        for (int l = 0; l < callee.Locals.Length; l++)
        {
            var lt = callee.Locals[l];
            int mappedLoc = caller.AllocLocal(lt);
            int zeroVal = caller.AllocValue(lt);
            AppendInstr(ref output, ref outCount, new IrInstruction
            {
                Op = ZeroConstOpFor(lt),
                ResultType = lt,
                Dest = zeroVal,
                Imm = 0,
            });
            AppendInstr(ref output, ref outCount, new IrInstruction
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
        int switchBase = caller.SwitchTables?.Count ?? 0;
        if (callee.SwitchTables.Length > 0)
        {
            var callerSwitches = caller.EnsureSwitchTables();
            for (int s = 0; s < callee.SwitchTables.Length; s++)
            {
                var st = callee.SwitchTables[s];
                var remappedTargets = new int[st.TargetLabels.Length];
                for (int t = 0; t < remappedTargets.Length; t++)
                    remappedTargets[t] = st.TargetLabels[t] + labelBase;
                callerSwitches.Add(new IrSwitchTable(st.DefaultLabel + labelBase, remappedTargets));
            }
        }

        // Map callee SSA value IDs -> caller SSA value IDs
        int calleeValCount = callee.ValueTypes.Length;
        var valMap = calleeValCount > 0 ? ArrayPool<int>.Shared.Rent(calleeValCount) : Array.Empty<int>();
        if (calleeValCount > 0) valMap.AsSpan(0, calleeValCount).Fill(-1);

        try
        {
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
                            AppendInstr(ref output, ref outCount, new IrInstruction
                            {
                                Op = IrOp.StoreLocal,
                                ResultType = IrType.Void,
                                Dest = -1,
                                Src0 = retLocal,
                                Src1 = mappedRetVal,
                            });
                        }
                        AppendInstr(ref output, ref outCount, new IrInstruction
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
                    case IrOp.GuardTypeToken:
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
                        var callerCallArgs = caller.EnsureCallArgs();
                        s0 = callerCallArgs.Count;
                        callerCallArgs.Add(new IrCallArgs(mappedArgs));
                        break;
                    }
                }

                AppendInstr(ref output, ref outCount, new IrInstruction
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
                AppendInstr(ref output, ref outCount, new IrInstruction
                {
                    Op = IrOp.Label,
                    ResultType = IrType.Void,
                    Dest = -1,
                    Src0 = exitLabel,
                });

                if (retLocal >= 0 && callDestValId >= 0)
                {
                    AppendInstr(ref output, ref outCount, new IrInstruction
                    {
                        Op = IrOp.LoadLocal,
                        ResultType = callee.Signature.ReturnType,
                        Dest = callDestValId,
                        Src0 = retLocal,
                    });
                }
            }
        }
        finally
        {
            if (valMap.Length > 0)
                ArrayPool<int>.Shared.Return(valMap, clearArray: false);
        }
    }

    private static IrInstruction RewriteWithMap(in IrInstruction ins, Dictionary<int, int> map, bool isVoidReturn, List<IrCallArgs>? callArgs)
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

        if (callArgs is not null && ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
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

    private static bool RunLocalForwarding(MutableFunction fn, ref CfgInfo cachedCfg, ref bool hasCfg)
    {
        int localCount = fn.LocalCount;
        if (localCount == 0)
            return false;

        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        int valCount = fn.ValueCount;
        bool changed = false;

        int[]? rentedInts = localCount > 64 ? ArrayPool<int>.Shared.Rent(localCount * 5) : null;
        Span<int> storeCount = rentedInts is not null ? rentedInts.AsSpan(0, localCount) : stackalloc int[localCount];
        Span<int> loadCount = rentedInts is not null ? rentedInts.AsSpan(localCount, localCount) : stackalloc int[localCount];
        Span<int> singleStoreIdx = rentedInts is not null ? rentedInts.AsSpan(localCount * 2, localCount) : stackalloc int[localCount];
        Span<int> knownVal = rentedInts is not null ? rentedInts.AsSpan(localCount * 3, localCount) : stackalloc int[localCount];
        Span<int> pendingStore = rentedInts is not null ? rentedInts.AsSpan(localCount * 4, localCount) : stackalloc int[localCount];

        int[]? alias = null;
        bool[]? rentedCanPromote = null;
        int[]? rentedPromotedVal = null;

        try
        {
            storeCount.Clear();
            loadCount.Clear();
            singleStoreIdx.Fill(-1);

            for (int i = 0; i < n; i++)
            {
                ref readonly var ins = ref instrs[i];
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
            bool hasZeroStoreWithLoads = false;
            for (int loc = 0; loc < localCount; loc++)
            {
                if (loadCount[loc] > 0)
                {
                    if (storeCount[loc] == 1) hasSingleStoreWithLoads = true;
                    else if (storeCount[loc] == 0) hasZeroStoreWithLoads = true;
                }
            }

            bool anyAlias = false;

            if (hasSingleStoreWithLoads)
            {
                if (!hasCfg || !cachedCfg.HasDominators)
                {
                    if (hasCfg) cachedCfg.Dispose();
                    cachedCfg = BuildCfg(fn, needDominators: true);
                    hasCfg = true;
                }

                rentedCanPromote = localCount > 64 ? ArrayPool<bool>.Shared.Rent(localCount) : null;
                Span<bool> canPromote = rentedCanPromote is not null ? rentedCanPromote.AsSpan(0, localCount) : stackalloc bool[localCount];
                canPromote.Clear();

                rentedPromotedVal = localCount > 64 ? ArrayPool<int>.Shared.Rent(localCount) : null;
                Span<int> promotedVal = rentedPromotedVal is not null ? rentedPromotedVal.AsSpan(0, localCount) : stackalloc int[localCount];
                promotedVal.Fill(-1);

                for (int loc = 0; loc < localCount; loc++)
                {
                    if (storeCount[loc] == 1 && loadCount[loc] > 0)
                    {
                        int sBlock = cachedCfg.InstrToBlock[singleStoreIdx[loc]];
                        if (cachedCfg.Reachable[sBlock])
                            canPromote[loc] = true;
                    }
                }

                for (int i = 0; i < n; i++)
                {
                    ref readonly var ins = ref instrs[i];
                    if (ins.Op == IrOp.LoadLocal)
                    {
                        int loc = ins.Src0;
                        if (canPromote[loc])
                        {
                            int sIdx = singleStoreIdx[loc];
                            // Require linear def-before-use for all loads (including unreachable ones when DCE is disabled)
                            if (sIdx >= i)
                            {
                                canPromote[loc] = false;
                            }
                            else
                            {
                                int sBlock = cachedCfg.InstrToBlock[sIdx];
                                int lBlock = cachedCfg.InstrToBlock[i];
                                if (sBlock != lBlock && cachedCfg.Reachable[lBlock] && !cachedCfg.Dominates(sBlock, lBlock))
                                    canPromote[loc] = false;
                            }
                        }
                    }
                }

                bool anyPromoted = false;
                for (int loc = 0; loc < localCount; loc++)
                {
                    if (canPromote[loc])
                    {
                        int sIdx = singleStoreIdx[loc];
                        promotedVal[loc] = instrs[sIdx].Src1;
                        instrs[sIdx] = NopInstr;
                        anyPromoted = true;
                        changed = true;
                    }
                }

                if (anyPromoted || hasZeroStoreWithLoads)
                {
                    for (int i = 0; i < n; i++)
                    {
                        ref var ins = ref instrs[i];
                        if (ins.Op == IrOp.LoadLocal)
                        {
                            int loc = ins.Src0;
                            if (storeCount[loc] == 0)
                            {
                                var lt = fn.Locals[loc];
                                ins = new IrInstruction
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
                                if (alias is null)
                                {
                                    alias = ArrayPool<int>.Shared.Rent(valCount);
                                    FillIdentityAlias(alias, valCount);
                                }
                                alias[ins.Dest] = ResolveAlias(alias, valCount, promotedVal[loc]);
                                ins = NopInstr;
                                anyAlias = true;
                                changed = true;
                            }
                        }
                    }
                }
            }
            else if (hasZeroStoreWithLoads)
            {
                for (int i = 0; i < n; i++)
                {
                    ref var ins = ref instrs[i];
                    if (ins.Op == IrOp.LoadLocal && storeCount[ins.Src0] == 0)
                    {
                        var lt = fn.Locals[ins.Src0];
                        ins = new IrInstruction
                        {
                            Op = ZeroConstOpFor(lt),
                            ResultType = lt,
                            Dest = ins.Dest,
                            Imm = 0,
                        };
                        changed = true;
                    }
                }
            }

            if (anyAlias)
            {
                ApplyAliases(fn, alias!, valCount);
                anyAlias = false;
                FillIdentityAlias(alias!, valCount);
            }

            // Pass 2b: Intra-block store-to-load forwarding & dead overwritten store elimination
            knownVal.Fill(-1);
            pendingStore.Fill(-1);

            for (int i = 0; i < n; i++)
            {
                ref var ins = ref instrs[i];
                if (ins.Op == IrOp.Nop)
                    continue;

                if (ins.Op == IrOp.Label)
                {
                    knownVal.Fill(-1);
                    pendingStore.Fill(-1);
                    continue;
                }

                if (ins.Op == IrOp.StoreLocal)
                {
                    int loc = ins.Src0;
                    int val = anyAlias ? ResolveAlias(alias!, valCount, ins.Src1) : ins.Src1;
                    if (knownVal[loc] == val)
                    {
                        ins = NopInstr; // Redundant store of exact same value
                        changed = true;
                        continue;
                    }
                    if (pendingStore[loc] >= 0)
                    {
                        instrs[pendingStore[loc]] = NopInstr; // Previous unread store in same block overwritten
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
                        if (alias is null)
                        {
                            alias = ArrayPool<int>.Shared.Rent(valCount);
                            FillIdentityAlias(alias, valCount);
                        }
                        alias[ins.Dest] = ResolveAlias(alias, valCount, knownVal[loc]);
                        ins = NopInstr;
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
                    knownVal.Fill(-1);
                    pendingStore.Fill(-1);
                }
            }

            if (anyAlias)
                ApplyAliases(fn, alias!, valCount);

            // Pass 2c: Kill stores to locals that now have zero remaining loads
            loadCount.Clear();
            for (int i = 0; i < n; i++)
            {
                if (instrs[i].Op == IrOp.LoadLocal)
                    loadCount[instrs[i].Src0]++;
            }

            for (int i = 0; i < n; i++)
            {
                if (instrs[i].Op == IrOp.StoreLocal && loadCount[instrs[i].Src0] == 0)
                {
                    instrs[i] = NopInstr;
                    changed = true;
                }
            }

            return changed;
        }
        finally
        {
            if (rentedInts is not null) ArrayPool<int>.Shared.Return(rentedInts, clearArray: false);
            if (rentedCanPromote is not null) ArrayPool<bool>.Shared.Return(rentedCanPromote, clearArray: false);
            if (rentedPromotedVal is not null) ArrayPool<int>.Shared.Return(rentedPromotedVal, clearArray: false);
            if (alias is not null) ArrayPool<int>.Shared.Return(alias, clearArray: false);
        }
    }

    // =========================================================================
    // Pass 3: Constant Folding, Algebraic Simplification & Constant Branch Folding
    // =========================================================================

    private static bool RunConstFoldAndAlgebraic(MutableFunction fn, IrModule module, OptimizationOptions opt, out bool cfgChanged)
    {
        bool enableAlg = opt.EnableConstantFoldingAndAlgebraic;
        bool allowFma = opt.AllowFpContraction;
        cfgChanged = false;

        int initialValCount = fn.ValueCount;
        int n = fn.InstrCount;
        if (n == 0)
            return false;

        int[]? alias = null;
        bool hasAlias = false;
        var isConst = initialValCount > 0 ? ArrayPool<bool>.Shared.Rent(initialValCount) : Array.Empty<bool>();
        var constVal = initialValCount > 0 ? ArrayPool<long>.Shared.Rent(initialValCount) : Array.Empty<long>();
        var defInstrIdx = initialValCount > 0 ? ArrayPool<int>.Shared.Rent(initialValCount) : Array.Empty<int>();
        if (initialValCount > 0)
        {
            isConst.AsSpan(0, initialValCount).Clear();
            defInstrIdx.AsSpan(0, initialValCount).Fill(-1);
        }

        IrInstruction[] instrs = fn.Instrs;
        IrInstruction[]? outBuf = null;
        int outCount = 0;
        bool changed = false;
        var callArgs = fn.CallArgs;
        bool isVoid = fn.IsVoidReturn;

        try
        {
            for (int i = 0; i < n; i++)
            {
                var ins = instrs[i];
                if (ins.Op == IrOp.Nop)
                {
                    changed = true;
                    if (outBuf is not null)
                        continue;
                    continue;
                }

                if (hasAlias)
                    ins = RewriteOperands(in ins, alias!, initialValCount, isVoid, callArgs);

                // Track constants
                if (ins.Op is IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)
                {
                    int pos = outBuf is not null ? outCount : i;
                    if ((uint)ins.Dest < (uint)initialValCount)
                    {
                        isConst[ins.Dest] = true;
                        constVal[ins.Dest] = ins.Imm;
                        defInstrIdx[ins.Dest] = pos;
                    }
                    if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in ins);
                    else instrs[i] = ins;
                    continue;
                }

                // Constant branch / switch folding
                if (enableAlg)
                {
                    if (ins.Op == IrOp.BranchIfTrue && (uint)ins.Src0 < (uint)initialValCount && isConst[ins.Src0])
                    {
                        changed = true;
                        cfgChanged = true;
                        if ((int)constVal[ins.Src0] != 0)
                        {
                            var jmp = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src1 };
                            if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in jmp);
                            else instrs[i] = jmp;
                        }
                        else if (outBuf is null)
                        {
                            instrs[i] = NopInstr;
                        }
                        continue;
                    }
                    if (ins.Op == IrOp.BranchIfFalse && (uint)ins.Src0 < (uint)initialValCount && isConst[ins.Src0])
                    {
                        changed = true;
                        cfgChanged = true;
                        if ((int)constVal[ins.Src0] == 0)
                        {
                            var jmp = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src1 };
                            if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in jmp);
                            else instrs[i] = jmp;
                        }
                        else if (outBuf is null)
                        {
                            instrs[i] = NopInstr;
                        }
                        continue;
                    }
                    if (ins.Op == IrOp.Switch && (uint)ins.Src0 < (uint)initialValCount && isConst[ins.Src0])
                    {
                        changed = true;
                        cfgChanged = true;
                        int key = (int)constVal[ins.Src0];
                        var tbl = fn.SwitchTables![ins.Aux];
                        int target = (uint)key < (uint)tbl.TargetLabels.Length ? tbl.TargetLabels[key] : tbl.DefaultLabel;
                        var jmp = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = target };
                        if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in jmp);
                        else instrs[i] = jmp;
                        continue;
                    }

                    // Fuse `EqI64(ObjLoadTypeToken(nn), ConstI64(tok)) + BranchIfFalse(eq, lbl)`
                    // (and `NeI64(ObjLoadTypeToken(nn), ConstI64(tok)) + BranchIfTrue(ne, lbl)`)
                    // directly into `GuardTypeToken(nn, tok, lbl)` for single-instruction x64/ARM64 GDV and dominator-tree exact-type propagation!
                    if (ins.Op is IrOp.BranchIfFalse or IrOp.BranchIfTrue
                        && (uint)ins.Src0 < (uint)initialValCount)
                    {
                        int cmpDefIdx = defInstrIdx[ins.Src0];
                        int curLimit = outBuf is not null ? outCount : i;
                        if ((uint)cmpDefIdx < (uint)curLimit)
                        {
                            ref readonly var cmpIns = ref (outBuf is not null ? ref outBuf[cmpDefIdx] : ref instrs[cmpDefIdx]);
                            if (cmpIns.Dest == ins.Src0
                                && ((ins.Op == IrOp.BranchIfFalse && cmpIns.Op == IrOp.EqI64)
                                    || (ins.Op == IrOp.BranchIfTrue && cmpIns.Op == IrOp.NeI64)))
                            {
                                int tokenValId = -1;
                                long expectedTok = 0;
                                if ((uint)cmpIns.Src1 < (uint)initialValCount && isConst[cmpIns.Src1])
                                {
                                    tokenValId = cmpIns.Src0;
                                    expectedTok = constVal[cmpIns.Src1];
                                }
                                else if ((uint)cmpIns.Src0 < (uint)initialValCount && isConst[cmpIns.Src0])
                                {
                                    tokenValId = cmpIns.Src1;
                                    expectedTok = constVal[cmpIns.Src0];
                                }

                                if (expectedTok != 0
                                    && expectedTok != NativeTypeProfileSlot.MegamorphicSentinel
                                    && (uint)tokenValId < (uint)initialValCount)
                                {
                                    int loadDefIdx = defInstrIdx[tokenValId];
                                    if ((uint)loadDefIdx < (uint)cmpDefIdx)
                                    {
                                        ref readonly var loadIns = ref (outBuf is not null ? ref outBuf[loadDefIdx] : ref instrs[loadDefIdx]);
                                        if (loadIns.Op == IrOp.ObjLoadTypeToken && loadIns.Dest == tokenValId)
                                        {
                                            var guard = new IrInstruction
                                            {
                                                Op = IrOp.GuardTypeToken,
                                                ResultType = IrType.Void,
                                                Dest = -1,
                                                Src0 = loadIns.Src0,
                                                Src1 = ins.Src1,
                                                Imm = expectedTok,
                                            };
                                            if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in guard);
                                            else instrs[i] = guard;
                                            changed = true;
                                            continue;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Constant folding of DataLen and constant-offset in-bounds DataLoad*
                if (enableAlg && ins.Op == IrOp.DataLen)
                {
                    int len = module.ConstData[ins.Aux].Length;
                    var folded = new IrInstruction { Op = IrOp.ConstI32, ResultType = IrType.I32, Dest = ins.Dest, Imm = len };
                    int pos = outBuf is not null ? outCount : i;
                    if ((uint)ins.Dest < (uint)initialValCount)
                    {
                        isConst[ins.Dest] = true;
                        constVal[ins.Dest] = len;
                        defInstrIdx[ins.Dest] = pos;
                    }
                    if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in folded);
                    else instrs[i] = folded;
                    changed = true;
                    continue;
                }

                if (enableAlg && IsDataLoad(ins.Op) && (uint)ins.Src0 < (uint)initialValCount && isConst[ins.Src0])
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
                        int pos = outBuf is not null ? outCount : i;
                        if ((uint)ins.Dest < (uint)initialValCount)
                        {
                            isConst[ins.Dest] = true;
                            constVal[ins.Dest] = val;
                            defInstrIdx[ins.Dest] = pos;
                        }
                        if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in folded);
                        else instrs[i] = folded;
                        changed = true;
                        continue;
                    }
                }

                // Full constant folding for unary/binary/ternary value-producing ops
                if (enableAlg && ins.Dest >= 0 && TryFoldConstants(in ins, isConst, constVal, initialValCount, out long foldedImm))
                {
                    var folded = new IrInstruction
                    {
                        Op = ConstOpFor(ins.ResultType),
                        ResultType = ins.ResultType,
                        Dest = ins.Dest,
                        Imm = foldedImm,
                    };
                    int pos = outBuf is not null ? outCount : i;
                    if ((uint)ins.Dest < (uint)initialValCount)
                    {
                        isConst[ins.Dest] = true;
                        constVal[ins.Dest] = foldedImm;
                        defInstrIdx[ins.Dest] = pos;
                    }
                    if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in folded);
                    else instrs[i] = folded;
                    changed = true;
                    continue;
                }

                // Algebraic simplifications & strength reduction
                var defSource = outBuf ?? instrs;
                if (enableAlg && ins.Dest >= 0)
                {
                    if (TrySimplifyAlgebraic(
                        in ins,
                        isConst,
                        constVal,
                        defInstrIdx,
                        defSource,
                        initialValCount,
                        out int aliasTarget,
                        out IrInstruction replacement,
                        out bool hasReplacement,
                        out bool needsExtraConst,
                        out IrType extraConstType,
                        out long extraConstImm))
                    {
                        changed = true;
                        if (aliasTarget >= 0)
                        {
                            if (!hasAlias)
                            {
                                alias = ArrayPool<int>.Shared.Rent(initialValCount);
                                FillIdentityAlias(alias, initialValCount);
                                hasAlias = true;
                            }
                            alias![ins.Dest] = ResolveAlias(alias, initialValCount, aliasTarget);
                            if (outBuf is null)
                                instrs[i] = NopInstr;
                            continue;
                        }
                        if (hasReplacement)
                        {
                            if (needsExtraConst)
                            {
                                if (outBuf is null)
                                {
                                    outBuf = ArrayPool<IrInstruction>.Shared.Rent(n + 16);
                                    if (i > 0) Array.Copy(instrs, outBuf, i);
                                    outCount = i;
                                    cfgChanged = true;
                                }
                                int cId = fn.AllocValue(extraConstType);
                                AppendInstr(ref outBuf, ref outCount, new IrInstruction
                                {
                                    Op = ConstOpFor(extraConstType),
                                    ResultType = extraConstType,
                                    Dest = cId,
                                    Imm = extraConstImm,
                                });
                                replacement = new IrInstruction
                                {
                                    Op = replacement.Op,
                                    ResultType = replacement.ResultType,
                                    Dest = replacement.Dest,
                                    Src0 = replacement.Src0,
                                    Src1 = cId,
                                    Src2 = replacement.Src2,
                                    Aux = replacement.Aux,
                                    Imm = replacement.Imm,
                                };
                            }

                            int pos = outBuf is not null ? outCount : i;
                            if ((uint)replacement.Dest < (uint)initialValCount)
                            {
                                defInstrIdx[replacement.Dest] = pos;
                                if (replacement.Op is IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)
                                {
                                    isConst[replacement.Dest] = true;
                                    constVal[replacement.Dest] = replacement.Imm;
                                }
                            }
                            if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in replacement);
                            else instrs[i] = replacement;
                            continue;
                        }
                    }
                }

                // Opt-in FP contraction: (a * b) + c or c + (a * b) -> Fma(a, b, c)
                if (allowFma && ins.Dest >= 0 && ins.Op is IrOp.AddF64 or IrOp.AddF32)
                {
                    var mulOp = ins.Op == IrOp.AddF64 ? IrOp.MulF64 : IrOp.MulF32;
                    var fmaOp = ins.Op == IrOp.AddF64 ? IrOp.FmaF64 : IrOp.FmaF32;
                    int d0 = (uint)ins.Src0 < (uint)initialValCount ? defInstrIdx[ins.Src0] : -1;
                    int d1 = (uint)ins.Src1 < (uint)initialValCount ? defInstrIdx[ins.Src1] : -1;
                    if (d0 >= 0 && defSource[d0].Op == mulOp)
                    {
                        ref readonly var m = ref defSource[d0];
                        ins = new IrInstruction { Op = fmaOp, ResultType = ins.ResultType, Dest = ins.Dest, Src0 = m.Src0, Src1 = m.Src1, Src2 = ins.Src1 };
                        changed = true;
                    }
                    else if (d1 >= 0 && defSource[d1].Op == mulOp)
                    {
                        ref readonly var m = ref defSource[d1];
                        ins = new IrInstruction { Op = fmaOp, ResultType = ins.ResultType, Dest = ins.Dest, Src0 = m.Src0, Src1 = m.Src1, Src2 = ins.Src0 };
                        changed = true;
                    }
                }

                int curPos = outBuf is not null ? outCount : i;
                if (ins.Dest >= 0 && (uint)ins.Dest < (uint)initialValCount)
                    defInstrIdx[ins.Dest] = curPos;

                if (outBuf is not null) AppendInstr(ref outBuf, ref outCount, in ins);
                else if (hasAlias || changed) instrs[i] = ins;
            }

            if (outBuf is not null)
            {
                fn.ReplaceInstrs(outBuf, outCount);
                outBuf = null;
            }

            return changed;
        }
        finally
        {
            if (outBuf is not null) ArrayPool<IrInstruction>.Shared.Return(outBuf, clearArray: false);
            if (alias is not null) ArrayPool<int>.Shared.Return(alias, clearArray: false);
            if (isConst.Length > 0) ArrayPool<bool>.Shared.Return(isConst, clearArray: false);
            if (constVal.Length > 0) ArrayPool<long>.Shared.Return(constVal, clearArray: false);
            if (defInstrIdx.Length > 0) ArrayPool<int>.Shared.Return(defInstrIdx, clearArray: false);
        }
    }

    private static bool TryFoldConstants(in IrInstruction ins, bool[] isConst, long[] constVal, int valLimit, out long result)
    {
        result = 0;
        int mask = GetSsaOperandMask(ins.Op, isVoidReturn: false);
        if (mask == 0)
            return false;

        if ((mask & 1) != 0 && ((uint)ins.Src0 >= (uint)valLimit || !isConst[ins.Src0])) return false;
        if ((mask & 2) != 0 && ((uint)ins.Src1 >= (uint)valLimit || !isConst[ins.Src1])) return false;
        if ((mask & 4) != 0 && ((uint)ins.Src2 >= (uint)valLimit || !isConst[ins.Src2])) return false;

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

            case IrOp.EqObj: result = a == b ? 1 : 0; return true;
            case IrOp.NeObj: result = a != b ? 1 : 0; return true;

            // Select
            case IrOp.SelectI32:
            case IrOp.SelectI64:
            case IrOp.SelectF32:
            case IrOp.SelectF64:
            case IrOp.SelectObj:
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
        int[] defInstrIdx,
        IrInstruction[] defSource,
        int valLimit,
        out int aliasTarget,
        out IrInstruction replacement,
        out bool hasReplacement,
        out bool needsExtraConst,
        out IrType extraConstType,
        out long extraConstImm)
    {
        aliasTarget = -1;
        replacement = default;
        hasReplacement = false;
        needsExtraConst = false;
        extraConstType = IrType.Void;
        extraConstImm = 0;

        bool c0 = (uint)ins.Src0 < (uint)valLimit && isConst[ins.Src0];
        bool c1 = (uint)ins.Src1 < (uint)valLimit && isConst[ins.Src1];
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
            case IrOp.SelectObj:
                if (c0) { aliasTarget = (int)v0 != 0 ? ins.Src1 : ins.Src2; return true; }
                if (ins.Src1 == ins.Src2) { aliasTarget = ins.Src1; return true; }
                return false;

            // --- Managed Object Reference Comparisons ---
            case IrOp.EqObj:
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I32, 1, out replacement); return true; }
                if ((c1 && v1 == 0 && (uint)ins.Src0 < (uint)valLimit && defInstrIdx[ins.Src0] >= 0 && defSource[defInstrIdx[ins.Src0]].Op == IrOp.CheckNotNull)
                    || (c0 && v0 == 0 && (uint)ins.Src1 < (uint)valLimit && defInstrIdx[ins.Src1] >= 0 && defSource[defInstrIdx[ins.Src1]].Op == IrOp.CheckNotNull))
                {
                    hasReplacement = MakeConst(IrType.I32, 0, out replacement);
                    return true;
                }
                return false;

            case IrOp.NeObj:
                if (ins.Src0 == ins.Src1) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                if ((c1 && v1 == 0 && (uint)ins.Src0 < (uint)valLimit && defInstrIdx[ins.Src0] >= 0 && defSource[defInstrIdx[ins.Src0]].Op == IrOp.CheckNotNull)
                    || (c0 && v0 == 0 && (uint)ins.Src1 < (uint)valLimit && defInstrIdx[ins.Src1] >= 0 && defSource[defInstrIdx[ins.Src1]].Op == IrOp.CheckNotNull))
                {
                    hasReplacement = MakeConst(IrType.I32, 1, out replacement);
                    return true;
                }
                return false;

            // --- I32 Arithmetic ---
            case IrOp.AddI32:
                if (c1 && (int)v1 == 0) { aliasTarget = ins.Src0; return true; }
                if (c0 && (int)v0 == 0) { aliasTarget = ins.Src1; return true; }
                // Reassociate (x + k1) + k2 -> x + (k1 + k2)
                if (c1 && (uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0)
                    {
                        ref readonly var d = ref defSource[di];
                        if (d.Op == IrOp.AddI32 && (uint)d.Src1 < (uint)valLimit && isConst[d.Src1])
                        {
                            int sum = unchecked((int)constVal[d.Src1] + (int)v1);
                            if (sum == 0) { aliasTarget = d.Src0; return true; }
                            needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = sum;
                            replacement = new IrInstruction { Op = IrOp.AddI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
                        if (d.Op == IrOp.SubI32 && (uint)d.Src1 < (uint)valLimit && isConst[d.Src1])
                        {
                            int sum = unchecked((int)v1 - (int)constVal[d.Src1]);
                            if (sum == 0) { aliasTarget = d.Src0; return true; }
                            needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = sum;
                            replacement = new IrInstruction { Op = IrOp.AddI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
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
                if (c1 && (uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0)
                    {
                        ref readonly var d = ref defSource[di];
                        if (d.Op == IrOp.AddI32 && (uint)d.Src1 < (uint)valLimit && isConst[d.Src1])
                        {
                            int diff = unchecked((int)constVal[d.Src1] - (int)v1);
                            if (diff == 0) { aliasTarget = d.Src0; return true; }
                            needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = diff;
                            replacement = new IrInstruction { Op = IrOp.AddI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
                        if (d.Op == IrOp.SubI32 && (uint)d.Src1 < (uint)valLimit && isConst[d.Src1])
                        {
                            int sum = unchecked((int)constVal[d.Src1] + (int)v1);
                            if (sum == 0) { aliasTarget = d.Src0; return true; }
                            needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = sum;
                            replacement = new IrInstruction { Op = IrOp.SubI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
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
                    needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = sh1;
                    replacement = new IrInstruction { Op = IrOp.ShlI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                if (c0 && IsPow2U32((uint)(int)v0, out int sh0))
                {
                    needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = sh0;
                    replacement = new IrInstruction { Op = IrOp.ShlI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src1 };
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
                    needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = dsh32;
                    replacement = new IrInstruction { Op = IrOp.ShrUI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                return false;
            case IrOp.RemUI32:
                if (c1 && (uint)(int)v1 == 1u) { hasReplacement = MakeConst(IrType.I32, 0, out replacement); return true; }
                if (c1 && IsPow2U32((uint)(int)v1, out _))
                {
                    needsExtraConst = true; extraConstType = IrType.I32; extraConstImm = (int)((uint)(int)v1 - 1u);
                    replacement = new IrInstruction { Op = IrOp.AndI32, ResultType = IrType.I32, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegI32:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.NegI32)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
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
                if (c1 && (uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0)
                    {
                        ref readonly var d = ref defSource[di];
                        if (d.Op == IrOp.AddI64 && (uint)d.Src1 < (uint)valLimit && isConst[d.Src1])
                        {
                            long sum = unchecked(constVal[d.Src1] + v1);
                            if (sum == 0) { aliasTarget = d.Src0; return true; }
                            needsExtraConst = true; extraConstType = IrType.I64; extraConstImm = sum;
                            replacement = new IrInstruction { Op = IrOp.AddI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
                        if (d.Op == IrOp.SubI64 && (uint)d.Src1 < (uint)valLimit && isConst[d.Src1])
                        {
                            long sum = unchecked(v1 - constVal[d.Src1]);
                            if (sum == 0) { aliasTarget = d.Src0; return true; }
                            needsExtraConst = true; extraConstType = IrType.I64; extraConstImm = sum;
                            replacement = new IrInstruction { Op = IrOp.AddI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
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
                    needsExtraConst = true; extraConstType = IrType.I64; extraConstImm = sh64_1;
                    replacement = new IrInstruction { Op = IrOp.ShlI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                if (c0 && IsPow2U64((ulong)v0, out int sh64_0))
                {
                    needsExtraConst = true; extraConstType = IrType.I64; extraConstImm = sh64_0;
                    replacement = new IrInstruction { Op = IrOp.ShlI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src1 };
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
                    needsExtraConst = true; extraConstType = IrType.I64; extraConstImm = dsh64;
                    replacement = new IrInstruction { Op = IrOp.ShrUI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                return false;
            case IrOp.RemUI64:
                if (c1 && (ulong)v1 == 1UL) { hasReplacement = MakeConst(IrType.I64, 0, out replacement); return true; }
                if (c1 && IsPow2U64((ulong)v1, out _))
                {
                    needsExtraConst = true; extraConstType = IrType.I64; extraConstImm = (long)((ulong)v1 - 1UL);
                    replacement = new IrInstruction { Op = IrOp.AndI64, ResultType = IrType.I64, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegI64:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.NegI64)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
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
                    needsExtraConst = true; extraConstType = IrType.F64; extraConstImm = recipBits64;
                    replacement = new IrInstruction { Op = IrOp.MulF64, ResultType = IrType.F64, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegF64:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.NegF64)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
                }
                return false;

            case IrOp.AbsF64:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0)
                    {
                        ref readonly var d = ref defSource[di];
                        if (d.Op == IrOp.AbsF64) { aliasTarget = ins.Src0; return true; }
                        if (d.Op == IrOp.NegF64)
                        {
                            replacement = new IrInstruction { Op = IrOp.AbsF64, ResultType = IrType.F64, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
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
                    needsExtraConst = true; extraConstType = IrType.F32; extraConstImm = (uint)recipBits32;
                    replacement = new IrInstruction { Op = IrOp.MulF32, ResultType = IrType.F32, Dest = ins.Dest, Src0 = ins.Src0 };
                    hasReplacement = true;
                    return true;
                }
                return false;

            case IrOp.NegF32:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.NegF32)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
                }
                return false;

            case IrOp.AbsF32:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0)
                    {
                        ref readonly var d = ref defSource[di];
                        if (d.Op == IrOp.AbsF32) { aliasTarget = ins.Src0; return true; }
                        if (d.Op == IrOp.NegF32)
                        {
                            replacement = new IrInstruction { Op = IrOp.AbsF32, ResultType = IrType.F32, Dest = ins.Dest, Src0 = d.Src0 };
                            hasReplacement = true;
                            return true;
                        }
                    }
                }
                return false;

            // --- Round-trip conversions & bitcasts ---
            case IrOp.I64ToI32:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op is IrOp.I32ToI64 or IrOp.I32ToI64U)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
                }
                return false;

            case IrOp.BitCastI64ToF64:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.BitCastF64ToI64)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
                }
                return false;
            case IrOp.BitCastF64ToI64:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.BitCastI64ToF64)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
                }
                return false;
            case IrOp.BitCastI32ToF32:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.BitCastF32ToI32)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
                }
                return false;
            case IrOp.BitCastF32ToI32:
                if ((uint)ins.Src0 < (uint)valLimit)
                {
                    int di = defInstrIdx[ins.Src0];
                    if (di >= 0 && defSource[di].Op == IrOp.BitCastI32ToF32)
                    {
                        aliasTarget = defSource[di].Src0;
                        return true;
                    }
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
        int labelCount = fn.LabelCount;
        if (labelCount == 0)
            return false;

        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        int[]? rentedRefs = labelCount > 128 ? ArrayPool<int>.Shared.Rent(labelCount) : null;
        Span<int> labelRefs = rentedRefs is not null ? rentedRefs.AsSpan(0, labelCount) : stackalloc int[labelCount];
        IrInstruction[]? output = null;
        int outCount = 0;

        try
        {
            CountLabelReferences(fn, labelRefs);
            bool changed = false;

            int i = 0;
            while (i < n)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op is IrOp.BranchIfFalse or IrOp.BranchIfTrue)
                {
                    bool brIfTrue = ins.Op == IrOp.BranchIfTrue;
                    int condVal = ins.Src0;
                    int targetLbl = ins.Src1;

                    // Try Pattern A (2-arm StoreLocal diamond) & Pattern B (2-arm Return diamond)
                    if (labelRefs[targetLbl] == 1 && TryMatchTwoArmDiamond(
                        instrs, n, i, targetLbl, fn.IsVoidReturn,
                        out int thenStart, out int thenEnd,
                        out int elseStart, out int elseEnd,
                        out int endIdx,
                        out bool isReturnDiamond,
                        out int targetLocal,
                        out int thenVal,
                        out int elseVal))
                    {
                        if (output is null)
                        {
                            output = ArrayPool<IrInstruction>.Shared.Rent(n + 16);
                            if (i > 0) Array.Copy(instrs, output, i);
                            outCount = i;
                        }

                        // Emit both trap-free arms unconditionally, then Select!
                        for (int k = thenStart; k < thenEnd; k++)
                            AppendInstr(ref output, ref outCount, in instrs[k]);
                        for (int k = elseStart; k < elseEnd; k++)
                            AppendInstr(ref output, ref outCount, in instrs[k]);

                        IrType selType = isReturnDiamond ? fn.Signature.ReturnType : fn.Locals[targetLocal];
                        int selDest = fn.AllocValue(selType);
                        int trueVal = brIfTrue ? elseVal : thenVal;
                        int falseVal = brIfTrue ? thenVal : elseVal;
                        AppendInstr(ref output, ref outCount, new IrInstruction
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
                            AppendInstr(ref output, ref outCount, new IrInstruction { Op = IrOp.Return, ResultType = IrType.Void, Dest = -1, Src0 = selDest });
                        }
                        else
                        {
                            AppendInstr(ref output, ref outCount, new IrInstruction { Op = IrOp.StoreLocal, ResultType = IrType.Void, Dest = -1, Src0 = targetLocal, Src1 = selDest });
                        }

                        i = endIdx;
                        changed = true;
                        continue;
                    }

                    // Try Pattern C (1-arm conditional StoreLocal overwrite):
                    //   BranchIfFalse/True cond, L_end; <pure <=3 ops>; StoreLocal loc, v_then; Label L_end
                    if (TryMatchOneArmStore(instrs, n, i, targetLbl, out int bodyStart, out int bodyEnd, out int storeLocal, out int storeVal, out int labelIdx))
                    {
                        if (output is null)
                        {
                            output = ArrayPool<IrInstruction>.Shared.Rent(n + 16);
                            if (i > 0) Array.Copy(instrs, output, i);
                            outCount = i;
                        }

                        var lt = fn.Locals[storeLocal];
                        int oldVal = fn.AllocValue(lt);
                        AppendInstr(ref output, ref outCount, new IrInstruction { Op = IrOp.LoadLocal, ResultType = lt, Dest = oldVal, Src0 = storeLocal });
                        for (int k = bodyStart; k < bodyEnd; k++)
                            AppendInstr(ref output, ref outCount, in instrs[k]);

                        int selDest = fn.AllocValue(lt);
                        int trueVal = brIfTrue ? oldVal : storeVal;
                        int falseVal = brIfTrue ? storeVal : oldVal;
                        AppendInstr(ref output, ref outCount, new IrInstruction
                        {
                            Op = SelectOpFor(lt),
                            ResultType = lt,
                            Dest = selDest,
                            Src0 = condVal,
                            Src1 = trueVal,
                            Src2 = falseVal,
                        });
                        AppendInstr(ref output, ref outCount, new IrInstruction { Op = IrOp.StoreLocal, ResultType = IrType.Void, Dest = -1, Src0 = storeLocal, Src1 = selDest });

                        // Keep Label L_end (DCE/CFG cleanup will delete it if unreferenced)
                        i = labelIdx;
                        changed = true;
                        continue;
                    }
                }

                if (output is not null)
                    AppendInstr(ref output, ref outCount, in ins);
                i++;
            }

            if (changed && output is not null)
            {
                fn.ReplaceInstrs(output, outCount);
                output = null;
            }

            return changed;
        }
        finally
        {
            if (rentedRefs is not null) ArrayPool<int>.Shared.Return(rentedRefs, clearArray: false);
            if (output is not null) ArrayPool<IrInstruction>.Shared.Return(output, clearArray: false);
        }
    }

    private static bool IsSafeSpeculativeArmOp(IrOp op)
        => (IsPureTrapFree(op) && !IsExpensiveLibm(op)) || op == IrOp.LoadLocal || op == IrOp.Nop;

    private static bool TryMatchTwoArmDiamond(
        IrInstruction[] instrs,
        int n,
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
        IrInstruction[] instrs,
        int n,
        int brIdx,
        int endLbl,
        out int bodyStart,
        out int bodyEnd,
        out int storeLocal,
        out int storeVal,
        out int labelIdx)
    {
        bodyStart = bodyEnd = storeLocal = storeVal = labelIdx = -1;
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
    // Flat CSR CFG & Cooper-Harvey-Kennedy Dominator Tree (ArrayPool-backed)
    // =========================================================================

    private struct CfgInfo : IDisposable
    {
        public int BlockCount;
        public int RpoCount;
        public bool HasDominators;
        public int[] BlockStart;
        public int[] BlockEnd;
        public int[] InstrToBlock;
        public int[] LabelToBlock;
        public int[] SuccOffsets;
        public int[] SuccEdges;
        public int[] PredOffsets;
        public int[] PredEdges;
        public bool[] Reachable;
        public int[] Rpo;
        public int[] RpoIndex;
        public int[] Idom;
        public int[] DomChildHead;
        public int[] DomChildNext;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool Dominates(int a, int b)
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

        public void Dispose()
        {
            ReturnInt(ref BlockStart);
            ReturnInt(ref BlockEnd);
            ReturnInt(ref InstrToBlock);
            ReturnInt(ref LabelToBlock);
            ReturnInt(ref SuccOffsets);
            ReturnInt(ref SuccEdges);
            ReturnInt(ref PredOffsets);
            ReturnInt(ref PredEdges);
            ReturnBool(ref Reachable);
            ReturnInt(ref Rpo);
            ReturnInt(ref RpoIndex);
            ReturnInt(ref Idom);
            ReturnInt(ref DomChildHead);
            ReturnInt(ref DomChildNext);
            BlockCount = 0;
            RpoCount = 0;
            HasDominators = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReturnInt(ref int[] arr)
        {
            if (arr is not null && arr.Length > 0)
                ArrayPool<int>.Shared.Return(arr, clearArray: false);
            arr = Array.Empty<int>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReturnBool(ref bool[] arr)
        {
            if (arr is not null && arr.Length > 0)
                ArrayPool<bool>.Shared.Return(arr, clearArray: false);
            arr = Array.Empty<bool>();
        }
    }

    private static CfgInfo BuildCfg(MutableFunction fn, bool needDominators)
    {
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        int labelCount = fn.LabelCount;

        if (n == 0)
        {
            return new CfgInfo
            {
                BlockCount = 0,
                RpoCount = 0,
                HasDominators = needDominators,
                BlockStart = Array.Empty<int>(),
                BlockEnd = Array.Empty<int>(),
                InstrToBlock = Array.Empty<int>(),
                LabelToBlock = Array.Empty<int>(),
                SuccOffsets = Array.Empty<int>(),
                SuccEdges = Array.Empty<int>(),
                PredOffsets = Array.Empty<int>(),
                PredEdges = Array.Empty<int>(),
                Reachable = Array.Empty<bool>(),
                Rpo = Array.Empty<int>(),
                RpoIndex = Array.Empty<int>(),
                Idom = Array.Empty<int>(),
                DomChildHead = Array.Empty<int>(),
                DomChildNext = Array.Empty<int>(),
            };
        }

        // Count basic blocks in a fast scan so all per-block arrays are rented at exact bCount size.
        int bCount = 1;
        for (int i = 1; i < n; i++)
        {
            if (instrs[i].Op == IrOp.Label || IsTerminator(instrs[i - 1].Op))
                bCount++;
        }

        var blockStart = ArrayPool<int>.Shared.Rent(bCount);
        var blockEnd = ArrayPool<int>.Shared.Rent(bCount);
        var instrToBlock = ArrayPool<int>.Shared.Rent(n);
        var labelToBlock = labelCount > 0 ? ArrayPool<int>.Shared.Rent(labelCount) : Array.Empty<int>();
        if (labelCount > 0) labelToBlock.AsSpan(0, labelCount).Fill(-1);

        int curBlock = 0;
        blockStart[0] = 0;
        instrToBlock[0] = 0;
        if (instrs[0].Op == IrOp.Label)
            labelToBlock[instrs[0].Src0] = 0;

        for (int i = 1; i < n; i++)
        {
            var prevOp = instrs[i - 1].Op;
            var op = instrs[i].Op;
            if (op == IrOp.Label || IsTerminator(prevOp))
            {
                blockEnd[curBlock] = i - 1;
                curBlock++;
                blockStart[curBlock] = i;
            }
            instrToBlock[i] = curBlock;
            if (op == IrOp.Label)
                labelToBlock[instrs[i].Src0] = curBlock;
        }
        blockEnd[curBlock] = n - 1;

        var succOffsets = ArrayPool<int>.Shared.Rent(bCount + 1);
        var predOffsets = needDominators ? ArrayPool<int>.Shared.Rent(bCount + 1) : Array.Empty<int>();
        var inDeg = needDominators ? ArrayPool<int>.Shared.Rent(bCount) : Array.Empty<int>();
        if (needDominators) inDeg.AsSpan(0, bCount).Clear();

        int[]? switchSeen = null;
        int totalEdges = 0;
        var switchTables = fn.SwitchTables;

        // Pass 1: count deduplicated out-degrees (and in-degrees if needDominators).
        succOffsets[0] = 0;
        for (int b = 0; b < bCount; b++)
        {
            ref readonly var term = ref instrs[blockEnd[b]];
            int deg = 0;
            switch (term.Op)
            {
                case IrOp.Return:
                case IrOp.Trap:
                case IrOp.TailCallLocal:
                    break;
                case IrOp.Jump:
                {
                    int to = (uint)term.Src0 < (uint)labelCount ? labelToBlock[term.Src0] : -1;
                    if ((uint)to < (uint)bCount)
                    {
                        deg = 1;
                        if (needDominators) inDeg[to]++;
                    }
                    break;
                }
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                case IrOp.GuardTypeToken:
                {
                    int fall = b + 1 < bCount ? b + 1 : -1;
                    int to = (uint)term.Src1 < (uint)labelCount ? labelToBlock[term.Src1] : -1;
                    if (fall >= 0)
                    {
                        deg++;
                        if (needDominators) inDeg[fall]++;
                    }
                    if ((uint)to < (uint)bCount && to != fall)
                    {
                        deg++;
                        if (needDominators) inDeg[to]++;
                    }
                    break;
                }
                case IrOp.Switch:
                {
                    if (switchSeen is null)
                    {
                        switchSeen = ArrayPool<int>.Shared.Rent(bCount);
                        switchSeen.AsSpan(0, bCount).Clear();
                    }
                    int stamp = b + 1;
                    var tbl = switchTables![term.Aux];
                    int defTo = (uint)tbl.DefaultLabel < (uint)labelCount ? labelToBlock[tbl.DefaultLabel] : -1;
                    if ((uint)defTo < (uint)bCount && switchSeen[defTo] != stamp)
                    {
                        switchSeen[defTo] = stamp;
                        deg++;
                        if (needDominators) inDeg[defTo]++;
                    }
                    var targets = tbl.TargetLabels;
                    for (int t = 0; t < targets.Length; t++)
                    {
                        int tl = targets[t];
                        int to = (uint)tl < (uint)labelCount ? labelToBlock[tl] : -1;
                        if ((uint)to < (uint)bCount && switchSeen[to] != stamp)
                        {
                            switchSeen[to] = stamp;
                            deg++;
                            if (needDominators) inDeg[to]++;
                        }
                    }
                    break;
                }
                default:
                    if (b + 1 < bCount)
                    {
                        deg = 1;
                        if (needDominators) inDeg[b + 1]++;
                    }
                    break;
            }
            totalEdges += deg;
            succOffsets[b + 1] = totalEdges;
        }

        var succEdges = totalEdges > 0 ? ArrayPool<int>.Shared.Rent(totalEdges) : Array.Empty<int>();
        var predEdges = (needDominators && totalEdges > 0) ? ArrayPool<int>.Shared.Rent(totalEdges) : Array.Empty<int>();

        if (needDominators)
        {
            int pAcc = 0;
            predOffsets[0] = 0;
            for (int b = 0; b < bCount; b++)
            {
                int d = inDeg[b];
                inDeg[b] = pAcc; // reuse inDeg as pred write cursor!
                pAcc += d;
                predOffsets[b + 1] = pAcc;
            }
        }

        // Pass 2: populate CSR SuccEdges (and PredEdges if needDominators).
        for (int b = 0; b < bCount; b++)
        {
            ref readonly var term = ref instrs[blockEnd[b]];
            int sPos = succOffsets[b];
            switch (term.Op)
            {
                case IrOp.Return:
                case IrOp.Trap:
                case IrOp.TailCallLocal:
                    break;
                case IrOp.Jump:
                {
                    int to = (uint)term.Src0 < (uint)labelCount ? labelToBlock[term.Src0] : -1;
                    if ((uint)to < (uint)bCount)
                    {
                        succEdges[sPos++] = to;
                        if (needDominators) predEdges[inDeg[to]++] = b;
                    }
                    break;
                }
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                case IrOp.GuardTypeToken:
                {
                    int fall = b + 1 < bCount ? b + 1 : -1;
                    int to = (uint)term.Src1 < (uint)labelCount ? labelToBlock[term.Src1] : -1;
                    if (fall >= 0)
                    {
                        succEdges[sPos++] = fall;
                        if (needDominators) predEdges[inDeg[fall]++] = b;
                    }
                    if ((uint)to < (uint)bCount && to != fall)
                    {
                        succEdges[sPos++] = to;
                        if (needDominators) predEdges[inDeg[to]++] = b;
                    }
                    break;
                }
                case IrOp.Switch:
                {
                    int stamp = -(b + 1); // disjoint from Pass 1 positive stamps
                    var tbl = switchTables![term.Aux];
                    int defTo = (uint)tbl.DefaultLabel < (uint)labelCount ? labelToBlock[tbl.DefaultLabel] : -1;
                    if ((uint)defTo < (uint)bCount && switchSeen![defTo] != stamp)
                    {
                        switchSeen[defTo] = stamp;
                        succEdges[sPos++] = defTo;
                        if (needDominators) predEdges[inDeg[defTo]++] = b;
                    }
                    var targets = tbl.TargetLabels;
                    for (int t = 0; t < targets.Length; t++)
                    {
                        int tl = targets[t];
                        int to = (uint)tl < (uint)labelCount ? labelToBlock[tl] : -1;
                        if ((uint)to < (uint)bCount && switchSeen![to] != stamp)
                        {
                            switchSeen[to] = stamp;
                            succEdges[sPos++] = to;
                            if (needDominators) predEdges[inDeg[to]++] = b;
                        }
                    }
                    break;
                }
                default:
                    if (b + 1 < bCount)
                    {
                        int to = b + 1;
                        succEdges[sPos++] = to;
                        if (needDominators) predEdges[inDeg[to]++] = b;
                    }
                    break;
            }
        }

        if (switchSeen is not null) ArrayPool<int>.Shared.Return(switchSeen, clearArray: false);
        if (inDeg.Length > 0) ArrayPool<int>.Shared.Return(inDeg, clearArray: false);

        // Iterative DFS for Reverse Post-Order & reachability from block 0
        var reachable = ArrayPool<bool>.Shared.Rent(bCount);
        reachable.AsSpan(0, bCount).Clear();
        var rpo = needDominators ? ArrayPool<int>.Shared.Rent(bCount) : Array.Empty<int>();
        int rpoCount = 0;

        var stackNode = ArrayPool<int>.Shared.Rent(bCount);
        var stackEdge = ArrayPool<int>.Shared.Rent(bCount);
        int sp = 0;
        reachable[0] = true;
        stackNode[sp] = 0;
        stackEdge[sp] = succOffsets[0];
        sp++;

        while (sp > 0)
        {
            int u = stackNode[sp - 1];
            int ei = stackEdge[sp - 1];
            int eEnd = succOffsets[u + 1];
            if (ei < eEnd)
            {
                stackEdge[sp - 1] = ei + 1;
                int v = succEdges[ei];
                if (!reachable[v])
                {
                    reachable[v] = true;
                    stackNode[sp] = v;
                    stackEdge[sp] = succOffsets[v];
                    sp++;
                }
            }
            else
            {
                if (needDominators) rpo[rpoCount++] = u;
                sp--;
            }
        }

        ArrayPool<int>.Shared.Return(stackNode, clearArray: false);
        ArrayPool<int>.Shared.Return(stackEdge, clearArray: false);

        if (!needDominators)
        {
            return new CfgInfo
            {
                BlockCount = bCount,
                RpoCount = 0,
                HasDominators = false,
                BlockStart = blockStart,
                BlockEnd = blockEnd,
                InstrToBlock = instrToBlock,
                LabelToBlock = labelToBlock,
                SuccOffsets = succOffsets,
                SuccEdges = succEdges,
                PredOffsets = Array.Empty<int>(),
                PredEdges = Array.Empty<int>(),
                Reachable = reachable,
                Rpo = Array.Empty<int>(),
                RpoIndex = Array.Empty<int>(),
                Idom = Array.Empty<int>(),
                DomChildHead = Array.Empty<int>(),
                DomChildNext = Array.Empty<int>(),
            };
        }

        // Reverse post-order in-place to get RPO
        rpo.AsSpan(0, rpoCount).Reverse();
        var rpoIndex = ArrayPool<int>.Shared.Rent(bCount);
        rpoIndex.AsSpan(0, bCount).Fill(-1);
        for (int i = 0; i < rpoCount; i++)
            rpoIndex[rpo[i]] = i;

        // Cooper-Harvey-Kennedy iterative dominators
        var idom = ArrayPool<int>.Shared.Rent(bCount);
        idom.AsSpan(0, bCount).Fill(-1);
        idom[0] = 0;

        bool domChanged = true;
        while (domChanged)
        {
            domChanged = false;
            for (int r = 1; r < rpoCount; r++)
            {
                int b = rpo[r];
                int newIdom = -1;
                int pStart = predOffsets[b];
                int pEnd = predOffsets[b + 1];
                for (int pi = pStart; pi < pEnd; pi++)
                {
                    int p = predEdges[pi];
                    if (idom[p] >= 0)
                    {
                        if (newIdom < 0)
                        {
                            newIdom = p;
                        }
                        else
                        {
                            int f1 = p, f2 = newIdom;
                            while (f1 != f2)
                            {
                                while (rpoIndex[f1] > rpoIndex[f2]) f1 = idom[f1];
                                while (rpoIndex[f2] > rpoIndex[f1]) f2 = idom[f2];
                            }
                            newIdom = f1;
                        }
                    }
                }
                if (newIdom >= 0 && idom[b] != newIdom)
                {
                    idom[b] = newIdom;
                    domChanged = true;
                }
            }
        }

        // Build intrusive singly-linked dominator children lists in ascending block order
        var domChildHead = ArrayPool<int>.Shared.Rent(bCount);
        var domChildNext = ArrayPool<int>.Shared.Rent(bCount);
        domChildHead.AsSpan(0, bCount).Fill(-1);
        domChildNext.AsSpan(0, bCount).Fill(-1);
        for (int b = bCount - 1; b >= 1; b--)
        {
            int p = idom[b];
            if (p >= 0)
            {
                domChildNext[b] = domChildHead[p];
                domChildHead[p] = b;
            }
        }

        return new CfgInfo
        {
            BlockCount = bCount,
            RpoCount = rpoCount,
            HasDominators = true,
            BlockStart = blockStart,
            BlockEnd = blockEnd,
            InstrToBlock = instrToBlock,
            LabelToBlock = labelToBlock,
            SuccOffsets = succOffsets,
            SuccEdges = succEdges,
            PredOffsets = predOffsets,
            PredEdges = predEdges,
            Reachable = reachable,
            Rpo = rpo,
            RpoIndex = rpoIndex,
            Idom = idom,
            DomChildHead = domChildHead,
            DomChildNext = domChildNext,
        };
    }

    private static bool HasAnyBackwardEdge(MutableFunction fn)
    {
        int labelCount = fn.LabelCount;
        if (labelCount <= 0)
            return false;
        if (labelCount > 256)
            return true;

        Span<ulong> seen = stackalloc ulong[4];
        seen.Clear();
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        var switchTables = fn.SwitchTables;
        for (int i = 0; i < n; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.Label:
                    seen[ins.Src0 >> 6] |= 1UL << (ins.Src0 & 63);
                    break;
                case IrOp.Jump:
                    if ((seen[ins.Src0 >> 6] & (1UL << (ins.Src0 & 63))) != 0)
                        return true;
                    break;
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                case IrOp.GuardTypeToken:
                    if ((seen[ins.Src1 >> 6] & (1UL << (ins.Src1 & 63))) != 0)
                        return true;
                    break;
                case IrOp.Switch:
                {
                    var tbl = switchTables![ins.Aux];
                    if ((seen[tbl.DefaultLabel >> 6] & (1UL << (tbl.DefaultLabel & 63))) != 0)
                        return true;
                    var targets = tbl.TargetLabels;
                    for (int t = 0; t < targets.Length; t++)
                    {
                        int tl = targets[t];
                        if ((seen[tl >> 6] & (1UL << (tl & 63))) != 0)
                            return true;
                    }
                    break;
                }
            }
        }
        return false;
    }

    private static bool TryCanonicalizeOutOfOrderCfg(MutableFunction fn, ref CfgInfo cfg)
    {
        int bCount = cfg.BlockCount;
        if (bCount < 2)
            return false;

        // By dominator-tree transitivity, some dominating block appears linearly after a dominated block
        // iff some reachable block b > 0 has Idom[b] > b.
        bool hasOutOfOrderDom = false;
        for (int b = 1; b < bCount; b++)
        {
            if (cfg.Reachable[b] && cfg.Idom[b] > b)
            {
                hasOutOfOrderDom = true;
                break;
            }
        }
        if (!hasOutOfOrderDom)
            return false;

        var instrs = fn.Instrs;
        var order = ArrayPool<int>.Shared.Rent(bCount);
        var blockLabel = ArrayPool<int>.Shared.Rent(bCount);
        var lastNonNopIdx = ArrayPool<int>.Shared.Rent(bCount);
        var needsInsertedLabel = ArrayPool<bool>.Shared.Rent(bCount);
        var newInstrs = ArrayPool<IrInstruction>.Shared.Rent(fn.InstrCount + 16);
        int newCount = 0;

        try
        {
            needsInsertedLabel.AsSpan(0, bCount).Clear();
            int orderLen = 0;
            for (int r = 0; r < cfg.RpoCount; r++)
                order[orderLen++] = cfg.Rpo[r];
            for (int b = 0; b < bCount; b++)
            {
                if (!cfg.Reachable[b])
                    order[orderLen++] = b;
            }

            for (int b = 0; b < bCount; b++)
            {
                int bs = cfg.BlockStart[b];
                int be = cfg.BlockEnd[b];
                blockLabel[b] = instrs[bs].Op == IrOp.Label ? instrs[bs].Src0 : -1;
                int last = -1;
                for (int k = be; k >= bs; k--)
                {
                    if (instrs[k].Op != IrOp.Nop)
                    {
                        last = k;
                        break;
                    }
                }
                lastNonNopIdx[b] = last;
            }

            // Allocate explicit labels for any fallthrough targets that are no longer adjacent after reordering
            for (int idx = 0; idx < orderLen; idx++)
            {
                int b = order[idx];
                int lastIdx = lastNonNopIdx[b];
                bool endsUncond = lastIdx >= 0 && IsUnconditionalTerminator(instrs[lastIdx].Op);
                if (!endsUncond && b + 1 < bCount)
                {
                    int nextBlock = idx + 1 < orderLen ? order[idx + 1] : -1;
                    if (nextBlock != b + 1 && blockLabel[b + 1] < 0)
                    {
                        blockLabel[b + 1] = fn.AllocLabel();
                        needsInsertedLabel[b + 1] = true;
                    }
                }
            }

            for (int idx = 0; idx < orderLen; idx++)
            {
                int b = order[idx];
                if (needsInsertedLabel[b])
                {
                    AppendInstr(ref newInstrs, ref newCount, new IrInstruction
                    {
                        Op = IrOp.Label,
                        ResultType = IrType.Void,
                        Dest = -1,
                        Src0 = blockLabel[b],
                    });
                }

                int bs = cfg.BlockStart[b];
                int be = cfg.BlockEnd[b];
                int lastIdx = lastNonNopIdx[b];
                int nextBlock = idx + 1 < orderLen ? order[idx + 1] : -1;
                bool elideTrailingJump = lastIdx >= 0
                    && instrs[lastIdx].Op == IrOp.Jump
                    && nextBlock >= 0
                    && blockLabel[nextBlock] == instrs[lastIdx].Src0;

                for (int i = bs; i <= be; i++)
                {
                    if (instrs[i].Op == IrOp.Nop)
                        continue;
                    if (elideTrailingJump && i == lastIdx)
                        continue;
                    AppendInstr(ref newInstrs, ref newCount, in instrs[i]);
                }

                bool endsUncond = lastIdx >= 0 && IsUnconditionalTerminator(instrs[lastIdx].Op);
                if (!endsUncond && b + 1 < bCount && nextBlock != b + 1)
                {
                    AppendInstr(ref newInstrs, ref newCount, new IrInstruction
                    {
                        Op = IrOp.Jump,
                        ResultType = IrType.Void,
                        Dest = -1,
                        Src0 = blockLabel[b + 1],
                    });
                }
            }

            fn.ReplaceInstrs(newInstrs, newCount);
            newInstrs = Array.Empty<IrInstruction>();
            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(order, clearArray: false);
            ArrayPool<int>.Shared.Return(blockLabel, clearArray: false);
            ArrayPool<int>.Shared.Return(lastNonNopIdx, clearArray: false);
            ArrayPool<bool>.Shared.Return(needsInsertedLabel, clearArray: false);
            if (newInstrs.Length > 0) ArrayPool<IrInstruction>.Shared.Return(newInstrs, clearArray: false);
        }
    }

    // =========================================================================
    // Pass 5: Scoped Dominator-Tree GVN & Safe Load CSE (Pooled Bucket-Chained)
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ExprKey other)
            => Op == other.Op && S0 == other.S0 && S1 == other.S1 && S2 == other.S2 && Aux == other.Aux && Imm == other.Imm;

        public override bool Equals(object? obj) => obj is ExprKey other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int FastHash()
        {
            unchecked
            {
                uint h = ((uint)Op + 1u) * 2654435761u;
                h = (h ^ (uint)S0) * 2246822519u;
                h = (h ^ (uint)S1) * 3266489917u;
                h = (h ^ (uint)S2) * 668265263u;
                h = (h ^ (uint)Aux) * 374761393u;
                h = (h ^ (uint)Imm) * 2246822519u;
                h = (h ^ (uint)((ulong)Imm >> 32)) * 3266489917u;
                h ^= h >> 16;
                return (int)h;
            }
        }

        public override int GetHashCode() => FastHash();
    }

    private struct DomNode
    {
        public ExprKey Key;
        public int ValId;
        public int DefIdx;
        public int Hash;
        public int Next;
    }

    private struct LoadNode
    {
        public ExprKey Key;
        public int ValId;
        public int Hash;
        public int Next;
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
        public readonly int DefIdx;

        public WindowEntry(int valId, int byteLen, int writable, int defIdx)
        {
            ValId = valId;
            ByteLen = byteLen;
            Writable = writable;
            DefIdx = defIdx;
        }
    }

    private readonly struct ObjSliceWindowKey : IEquatable<ObjSliceWindowKey>
    {
        public readonly int ObjVal;
        public readonly int IdxVal;
        public readonly long OffsetsImm;
        public readonly int ElemSize;

        public ObjSliceWindowKey(int objVal, int idxVal, long offsetsImm, int elemSize)
        {
            ObjVal = objVal;
            IdxVal = idxVal;
            OffsetsImm = offsetsImm;
            ElemSize = elemSize;
        }

        public bool Equals(ObjSliceWindowKey other)
            => ObjVal == other.ObjVal && IdxVal == other.IdxVal && OffsetsImm == other.OffsetsImm && ElemSize == other.ElemSize;

        public override bool Equals(object? obj) => obj is ObjSliceWindowKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(ObjVal);
            hc.Add(IdxVal);
            hc.Add(OffsetsImm);
            hc.Add(ElemSize);
            return hc.ToHashCode();
        }
    }

    private readonly struct ObjSliceWindowEntry
    {
        public readonly int ValId;
        public readonly int SliceCount;
        public readonly bool Writable;
        public readonly bool AllowObjLoad;
        public readonly int DefIdx;

        public ObjSliceWindowEntry(int valId, int sliceCount, bool writable, bool allowObjLoad, int defIdx)
        {
            ValId = valId;
            SliceCount = sliceCount;
            Writable = writable;
            AllowObjLoad = allowObjLoad;
            DefIdx = defIdx;
        }
    }

    private static bool RunGvnAndLoadCse(MutableFunction fn, ref CfgInfo cfg, out bool cfgChanged)
    {
        cfgChanged = false;
        if (fn.InstrCount < 2 || cfg.BlockCount == 0)
            return false;

        int n = fn.InstrCount;
        int valCount = fn.ValueCount;
        int bucketCap = NextPowerOfTwo(Math.Max(32, Math.Min(n * 2, 8192)));
        int bucketMask = bucketCap - 1;

        var domBuckets = ArrayPool<int>.Shared.Rent(bucketCap);
        domBuckets.AsSpan(0, bucketCap).Fill(-1);
        var domNodes = ArrayPool<DomNode>.Shared.Rent(n);
        int domNodeCount = 0;

        int[]? alias = null;
        int[]? loadBuckets = null;
        LoadNode[]? loadNodes = null;
        int loadNodeCount = 0;
        const int LoadBucketCap = 64;
        const int LoadBucketMask = LoadBucketCap - 1;

        Dictionary<WindowKey, List<WindowEntry>>? winTable = null;
        Stack<WindowKey>? winUndo = null;
        Dictionary<int, (int ValId, int DefIdx)>? nonNullTable = null;
        Stack<(int Key, (int ValId, int DefIdx) PrevVal, bool HadPrev)>? nonNullUndo = null;
        Dictionary<int, (long Token, int ObjValId, int DefIdx)>? exactTypeTable = null;
        Stack<(int Key, (long Token, int ObjValId, int DefIdx) PrevVal, bool HadPrev)>? exactTypeUndo = null;
        Dictionary<ObjSliceWindowKey, List<ObjSliceWindowEntry>>? objWinTable = null;
        Stack<ObjSliceWindowKey>? objWinUndo = null;
        bool[]? isNullConst = null;

        bool changed = false;
        bool localCfgChanged = false;
        var instrs = fn.Instrs;
        var callArgs = fn.CallArgs;
        bool isVoid = fn.IsVoidReturn;
        var blockStart = cfg.BlockStart;
        var blockEnd = cfg.BlockEnd;
        var domChildHead = cfg.DomChildHead;
        var domChildNext = cfg.DomChildNext;
        var predOffsets = cfg.PredOffsets;
        var predEdges = cfg.PredEdges;
        var labelToBlock = cfg.LabelToBlock;
        int blockCount = cfg.BlockCount;

        try
        {
            void ClearLocalLoads()
            {
                if (loadNodeCount > 0)
                {
                    for (int k = 0; k < loadNodeCount; k++)
                        loadBuckets![loadNodes![k].Hash & LoadBucketMask] = -1;
                    loadNodeCount = 0;
                }
            }

            void RecordAlias(int dest, int target)
            {
                if (alias is null)
                {
                    alias = ArrayPool<int>.Shared.Rent(valCount);
                    FillIdentityAlias(alias, valCount);
                }
                alias[dest] = target;
                changed = true;
            }

            void PushExactType(int key, long token, int objValId, int defIdx)
            {
                exactTypeTable ??= new Dictionary<int, (long Token, int ObjValId, int DefIdx)>(8);
                exactTypeUndo ??= new Stack<(int Key, (long Token, int ObjValId, int DefIdx) PrevVal, bool HadPrev)>(16);
                bool hadPrev = exactTypeTable.TryGetValue(key, out var prev);
                exactTypeUndo.Push((key, prev, hadPrev));
                exactTypeTable[key] = (token, objValId, defIdx);
            }

            void PopExactTypeTo(int mark)
            {
                if (exactTypeUndo is not null && exactTypeTable is not null)
                {
                    while (exactTypeUndo.Count > mark)
                    {
                        var entry = exactTypeUndo.Pop();
                        if (entry.HadPrev)
                            exactTypeTable[entry.Key] = entry.PrevVal;
                        else
                            exactTypeTable.Remove(entry.Key);
                    }
                }
            }

            void VisitBlock(int b)
            {
                int domMark = domNodeCount;
                int winMark = winUndo?.Count ?? 0;
                int nonNullMark = nonNullUndo?.Count ?? 0;
                int exactTypeMark = exactTypeUndo?.Count ?? 0;
                int objWinMark = objWinUndo?.Count ?? 0;
                ClearLocalLoads();

                int start = blockStart[b];
                int end = blockEnd[b];
                int fallGuardObj = -1;
                long fallGuardToken = 0;
                int fallGuardFailLabel = -1;

                for (int i = start; i <= end; i++)
                {
                    var ins = instrs[i];
                    if (ins.Op is IrOp.Nop or IrOp.Label)
                        continue;

                    if (alias is not null)
                    {
                        ins = RewriteOperands(in ins, alias, valCount, isVoid, callArgs);
                        instrs[i] = ins;
                    }

                    if (MayMutateBufferMemory(ins.Op))
                    {
                        ClearLocalLoads();
                        continue;
                    }

                    // Dominator-scoped GuardTypeToken folding (void branch instruction):
                    //   - Matching known exact type -> redundant guard eliminated to Nop!
                    //   - Conflicting known exact type -> folded to unconditional Jump(failLabel)!
                    if (ins.Op == IrOp.GuardTypeToken)
                    {
                        if (exactTypeTable is not null && exactTypeTable.TryGetValue(ins.Src0, out var knownGuard))
                        {
                            if (knownGuard.Token == ins.Imm)
                            {
                                instrs[i] = NopInstr;
                                changed = true;
                                localCfgChanged = true;
                                continue;
                            }
                            else
                            {
                                instrs[i] = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src1 };
                                changed = true;
                                localCfgChanged = true;
                                continue;
                            }
                        }

                        if (i == end)
                        {
                            fallGuardObj = ins.Src0;
                            fallGuardToken = ins.Imm;
                            fallGuardFailLabel = ins.Src1;
                        }
                        continue;
                    }

                    if (ins.Dest < 0)
                        continue;

                    if (ins.Op == IrOp.ConstNullObj)
                    {
                        isNullConst ??= new bool[valCount];
                        isNullConst[ins.Dest] = true;
                    }
                    else if (ins.Op is IrOp.EqObj or IrOp.NeObj
                        && isNullConst is not null
                        && nonNullTable is not null)
                    {
                        bool src0Null = (uint)ins.Src0 < (uint)valCount && isNullConst[ins.Src0];
                        bool src1Null = (uint)ins.Src1 < (uint)valCount && isNullConst[ins.Src1];
                        if ((src0Null && nonNullTable.ContainsKey(ins.Src1))
                            || (src1Null && nonNullTable.ContainsKey(ins.Src0)))
                        {
                            instrs[i] = new IrInstruction
                            {
                                Op = IrOp.ConstI32,
                                ResultType = IrType.I32,
                                Dest = ins.Dest,
                                Imm = ins.Op == IrOp.EqObj ? 0 : 1,
                            };
                            changed = true;
                            continue;
                        }
                    }

                    // Dominator-scoped redundant CheckNotNull elimination:
                    // Both CheckNotNull(x) dominated by CheckNotNull(x) and CheckNotNull(CheckNotNull(x))
                    // alias directly to the dominating CheckNotNull output when linearly before i (preserving IrVerifier linear dominance).
                    if (ins.Op == IrOp.CheckNotNull)
                    {
                        nonNullTable ??= new Dictionary<int, (int ValId, int DefIdx)>(16);
                        nonNullUndo ??= new Stack<(int Key, (int ValId, int DefIdx) PrevVal, bool HadPrev)>(16);

                        bool hadPrevSrc = nonNullTable.TryGetValue(ins.Src0, out var prevSrc);
                        if (hadPrevSrc && prevSrc.DefIdx < i)
                        {
                            RecordAlias(ins.Dest, prevSrc.ValId);
                            instrs[i] = NopInstr;
                            continue;
                        }

                        nonNullUndo.Push((ins.Src0, prevSrc, hadPrevSrc));
                        nonNullTable[ins.Src0] = (ins.Dest, i);
                        bool hadPrevDest = nonNullTable.TryGetValue(ins.Dest, out var prevDest);
                        nonNullUndo.Push((ins.Dest, prevDest, hadPrevDest));
                        nonNullTable[ins.Dest] = (ins.Dest, i);
                        continue;
                    }

                    // Dominator-scoped redundant CheckExactType elimination & exact-type proof propagation
                    if (ins.Op == IrOp.CheckExactType)
                    {
                        if (exactTypeTable is not null
                            && exactTypeTable.TryGetValue(ins.Src0, out var knownExact)
                            && knownExact.DefIdx < i)
                        {
                            if (knownExact.Token == ins.Imm)
                            {
                                RecordAlias(ins.Dest, knownExact.ObjValId);
                                instrs[i] = NopInstr;
                                continue;
                            }

                            // Contradictory exact-type proof (knownExact.Token != ins.Imm): guaranteed TypeMismatch trap.
                            // Alias ins.Dest -> knownExact.ObjValId so any dominated child references remain SSA-valid before DCE.
                            RecordAlias(ins.Dest, knownExact.ObjValId);
                            instrs[i] = new IrInstruction
                            {
                                Op = IrOp.Trap,
                                ResultType = IrType.Void,
                                Dest = -1,
                                Imm = (int)TrapKind.TypeMismatch,
                            };
                            for (int k = i + 1; k <= end; k++)
                                instrs[k] = NopInstr;
                            changed = true;
                            localCfgChanged = true;
                            break;
                        }

                        nonNullTable ??= new Dictionary<int, (int ValId, int DefIdx)>(16);
                        nonNullUndo ??= new Stack<(int Key, (int ValId, int DefIdx) PrevVal, bool HadPrev)>(16);
                        bool hadPrevDest = nonNullTable.TryGetValue(ins.Dest, out var prevDest);
                        nonNullUndo.Push((ins.Dest, prevDest, hadPrevDest));
                        nonNullTable[ins.Dest] = (ins.Dest, i);

                        PushExactType(ins.Src0, ins.Imm, ins.Dest, i);
                        PushExactType(ins.Dest, ins.Imm, ins.Dest, i);
                        continue;
                    }

                    // Constant-fold ObjLoadTypeToken(x) whenever x's exact runtime type is already proven by a dominating guard
                    if (ins.Op == IrOp.ObjLoadTypeToken
                        && exactTypeTable is not null
                        && exactTypeTable.TryGetValue(ins.Src0, out var knownToken))
                    {
                        instrs[i] = new IrInstruction
                        {
                            Op = IrOp.ConstI64,
                            ResultType = IrType.I64,
                            Dest = ins.Dest,
                            Imm = knownToken.Token,
                        };
                        changed = true;
                        continue;
                    }

                    // Dominating stronger CheckBufWindow CSE
                    if (ins.Op == IrOp.CheckBufWindow)
                    {
                        winTable ??= new Dictionary<WindowKey, List<WindowEntry>>(8);
                        winUndo ??= new Stack<WindowKey>(16);
                        var wk = new WindowKey(ins.Aux, ins.Src0);
                        int len = (int)ins.Imm;
                        int rw = ins.Src1;
                        if (winTable.TryGetValue(wk, out var entries))
                        {
                            for (int e = 0; e < entries.Count; e++)
                            {
                                if (entries[e].DefIdx < i && entries[e].ByteLen >= len && entries[e].Writable >= rw)
                                {
                                    RecordAlias(ins.Dest, entries[e].ValId);
                                    instrs[i] = NopInstr;
                                    goto NextInstr;
                                }
                            }
                        }
                        else
                        {
                            entries = new List<WindowEntry>(2);
                            winTable[wk] = entries;
                        }
                        entries.Add(new WindowEntry(ins.Dest, len, rw, i));
                        winUndo.Push(wk);
                        continue;
                    }

                    // Dominating stronger ObjSliceWindow CSE (array/string length & base are immutable in cooperative region)
                    if (ins.Op == IrOp.ObjSliceWindow)
                    {
                        objWinTable ??= new Dictionary<ObjSliceWindowKey, List<ObjSliceWindowEntry>>(8);
                        objWinUndo ??= new Stack<ObjSliceWindowKey>(16);

                        ClrObjectLayout.UnpackSliceMeta(ins.Src2, out int elemSize, out bool rw, out bool allowObjLoad);
                        var owk = new ObjSliceWindowKey(ins.Src0, ins.Src1, ins.Imm, elemSize);
                        int sliceCount = ins.Aux;
                        if (objWinTable.TryGetValue(owk, out var oEntries))
                        {
                            for (int e = 0; e < oEntries.Count; e++)
                            {
                                var ent = oEntries[e];
                                if (ent.DefIdx < i && ent.SliceCount >= sliceCount && (!rw || ent.Writable) && ent.AllowObjLoad == allowObjLoad)
                                {
                                    RecordAlias(ins.Dest, ent.ValId);
                                    instrs[i] = NopInstr;
                                    goto NextInstr;
                                }
                            }
                        }
                        else
                        {
                            oEntries = new List<ObjSliceWindowEntry>(2);
                            objWinTable[owk] = oEntries;
                        }
                        oEntries.Add(new ObjSliceWindowEntry(ins.Dest, sliceCount, rw, allowObjLoad, i));
                        objWinUndo.Push(owk);
                        continue;
                    }

                    // Intra-block BufLoad* / WindowLoad* / ObjLoad* CSE (cleared on any memory write or call)
                    if (IsBufLoad(ins.Op) || IsWindowLoad(ins.Op) || IsObjLoad(ins.Op))
                    {
                        if (loadBuckets is null)
                        {
                            loadBuckets = ArrayPool<int>.Shared.Rent(LoadBucketCap);
                            loadBuckets.AsSpan(0, LoadBucketCap).Fill(-1);
                            loadNodes = ArrayPool<LoadNode>.Shared.Rent(32);
                        }
                        var lk = new ExprKey(ins.Op, ins.Src0, 0, 0, ins.Aux, ins.Imm);
                        int lh = lk.FastHash();
                        int lb = lh & LoadBucketMask;
                        int existingLoad = -1;
                        var lNodes = loadNodes!;
                        for (int slot = loadBuckets[lb]; slot >= 0; slot = lNodes[slot].Next)
                        {
                            if (lNodes[slot].Hash == lh && lNodes[slot].Key.Equals(lk))
                            {
                                existingLoad = lNodes[slot].ValId;
                                break;
                            }
                        }
                        if (existingLoad >= 0)
                        {
                            RecordAlias(ins.Dest, existingLoad);
                            instrs[i] = NopInstr;
                        }
                        else
                        {
                            if (loadNodeCount == loadNodes!.Length)
                            {
                                var next = ArrayPool<LoadNode>.Shared.Rent(loadNodes.Length * 2);
                                Array.Copy(loadNodes, next, loadNodeCount);
                                ArrayPool<LoadNode>.Shared.Return(loadNodes, clearArray: false);
                                loadNodes = next;
                            }
                            int slot = loadNodeCount++;
                            loadNodes[slot] = new LoadNode { Key = lk, ValId = ins.Dest, Hash = lh, Next = loadBuckets[lb] };
                            loadBuckets[lb] = slot;
                        }
                        continue;
                    }

                    // Dominator-scoped GVN for pure ops (incl. immutable ObjLoadTypeToken), BufLen, immutable DataLoad*, and Div/Rem
                    if (IsPureTrapFree(ins.Op)
                        || ins.Op == IrOp.BufLen
                        || IsDataLoad(ins.Op)
                        || ins.Op is IrOp.DivSI32 or IrOp.RemSI32 or IrOp.DivUI32 or IrOp.RemUI32
                            or IrOp.DivSI64 or IrOp.RemSI64 or IrOp.DivUI64 or IrOp.RemUI64)
                    {
                        var ek = MakeCanonicalExprKey(in ins);
                        int hash = ek.FastHash();
                        int bIdx = hash & bucketMask;
                        int matchSlot = -1;
                        for (int slot = domBuckets[bIdx]; slot >= 0; slot = domNodes[slot].Next)
                        {
                            if (domNodes[slot].Hash == hash && domNodes[slot].Key.Equals(ek))
                            {
                                matchSlot = slot;
                                break;
                            }
                        }
                        if (matchSlot >= 0 && domNodes[matchSlot].DefIdx < i)
                        {
                            RecordAlias(ins.Dest, domNodes[matchSlot].ValId);
                            instrs[i] = NopInstr;
                        }
                        else
                        {
                            // Push at head of bucket chain (either brand-new, or shadowing an out-of-order dominating entry
                            // whose DefIdx >= i so descendants linearly after i reuse this definition; unwinding restores previous head).
                            int newSlot = domNodeCount++;
                            domNodes[newSlot] = new DomNode { Key = ek, ValId = ins.Dest, DefIdx = i, Hash = hash, Next = domBuckets[bIdx] };
                            domBuckets[bIdx] = newSlot;
                        }
                    }

                NextInstr:;
                }

                // If block `b` ends with GuardTypeToken(obj, tok, failLbl), propagate exact-type fact into its
                // sole-predecessor fall-through child block and entire dominated subtree!
                int provenFallBlock = -1;
                if (fallGuardObj >= 0 && b + 1 < blockCount)
                {
                    int fall = b + 1;
                    int failBlk = (uint)fallGuardFailLabel < (uint)labelToBlock.Length ? labelToBlock[fallGuardFailLabel] : -1;
                    if (failBlk != fall
                        && predOffsets[fall + 1] - predOffsets[fall] == 1
                        && predEdges[predOffsets[fall]] == b)
                    {
                        provenFallBlock = fall;
                    }
                }

                // Recurse into dominator children (ascending block order via intrusive list)
                for (int c = domChildHead[b]; c >= 0; c = domChildNext[c])
                {
                    if (c == provenFallBlock)
                    {
                        int fallMark = exactTypeUndo?.Count ?? 0;
                        PushExactType(fallGuardObj, fallGuardToken, fallGuardObj, end);
                        VisitBlock(c);
                        PopExactTypeTo(fallMark);
                    }
                    else
                    {
                        VisitBlock(c);
                    }
                }

                // Unwind dominator scope in strict LIFO O(entries) time
                while (domNodeCount > domMark)
                {
                    domNodeCount--;
                    int bIdx = domNodes[domNodeCount].Hash & bucketMask;
                    domBuckets[bIdx] = domNodes[domNodeCount].Next;
                }

                if (winUndo is not null)
                {
                    while (winUndo.Count > winMark)
                    {
                        var wk = winUndo.Pop();
                        var list = winTable![wk];
                        list.RemoveAt(list.Count - 1);
                        if (list.Count == 0)
                            winTable.Remove(wk);
                    }
                }

                if (nonNullUndo is not null && nonNullTable is not null)
                {
                    while (nonNullUndo.Count > nonNullMark)
                    {
                        var entry = nonNullUndo.Pop();
                        if (entry.HadPrev)
                            nonNullTable[entry.Key] = entry.PrevVal;
                        else
                            nonNullTable.Remove(entry.Key);
                    }
                }

                PopExactTypeTo(exactTypeMark);

                if (objWinUndo is not null && objWinTable is not null)
                {
                    while (objWinUndo.Count > objWinMark)
                    {
                        var owk = objWinUndo.Pop();
                        var list = objWinTable[owk];
                        list.RemoveAt(list.Count - 1);
                        if (list.Count == 0)
                            objWinTable.Remove(owk);
                    }
                }
            }

            VisitBlock(0);

            if (alias is not null)
                ApplyAliases(fn, alias, valCount);

            cfgChanged = localCfgChanged;
            return changed;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(domBuckets, clearArray: false);
            ArrayPool<DomNode>.Shared.Return(domNodes, clearArray: false);
            if (alias is not null) ArrayPool<int>.Shared.Return(alias, clearArray: false);
            if (loadBuckets is not null) ArrayPool<int>.Shared.Return(loadBuckets, clearArray: false);
            if (loadNodes is not null) ArrayPool<LoadNode>.Shared.Return(loadNodes, clearArray: false);
        }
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
            or IrOp.AddF64 or IrOp.MulF64 or IrOp.EqF64 or IrOp.NeF64
            or IrOp.EqObj or IrOp.NeObj)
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
    // Pass 6: Loop-Invariant Code Motion (LICM) (ArrayPool-backed)
    // =========================================================================

    private static bool RunLicm(MutableFunction fn, ref CfgInfo cfg)
    {
        int bCount = cfg.BlockCount;
        int n = fn.InstrCount;
        if (fn.LabelCount == 0 || n < 4 || bCount < 2)
            return false;

        var instrs = fn.Instrs;
        var succOffsets = cfg.SuccOffsets;
        var succEdges = cfg.SuccEdges;
        var predOffsets = cfg.PredOffsets;
        var predEdges = cfg.PredEdges;
        var reachable = cfg.Reachable;
        int totalEdges = succOffsets[bCount];

        // Discover natural-loop back-edges into intrusive per-header lists (zero Dictionary/HashSet allocations)
        var backEdgeHead = ArrayPool<int>.Shared.Rent(bCount);
        backEdgeHead.AsSpan(0, bCount).Fill(-1);
        int[]? backEdgeTail = null;
        int[]? backEdgeNext = null;
        int backEdgeCount = 0;
        int headerCount = 0;

        int[]? loopPool = null;
        int loopPoolCount = 0;
        int[]? loopHeader = null;
        int[]? loopStart = null;
        int[]? loopLen = null;
        int[]? inLoopStamp = null;
        int[]? workStack = null;

        bool[]? erasedInstrs = null;
        int[]? valDefIdx = null;
        bool[]? writtenLocals = null;
        bool[]? defInLoop = null;
        IrInstruction[]? hoistedPool = null;
        int[]? headerHoistStart = null;
        int[]? headerHoistLen = null;
        int[]? headerPreLabel = null;
        int[]? headerBlockToLoopIdx = null;
        int[]? labelToLoopIdx = null;
        IrInstruction[]? newInstrs = null;

        try
        {
            for (int b = 0; b < bCount; b++)
            {
                if (!reachable[b]) continue;
                int sStart = succOffsets[b];
                int sEnd = succOffsets[b + 1];
                for (int si = sStart; si < sEnd; si++)
                {
                    int h = succEdges[si];
                    if (h > 0 && cfg.Dominates(h, b))
                    {
                        if (backEdgeTail is null)
                        {
                            int cap = Math.Max(totalEdges, 8);
                            backEdgeTail = ArrayPool<int>.Shared.Rent(cap);
                            backEdgeNext = ArrayPool<int>.Shared.Rent(cap);
                        }
                        if (backEdgeHead[h] < 0) headerCount++;
                        int idx = backEdgeCount++;
                        backEdgeTail[idx] = b;
                        backEdgeNext![idx] = backEdgeHead[h];
                        backEdgeHead[h] = idx;
                    }
                }
            }

            if (headerCount == 0)
                return false;

            loopPool = ArrayPool<int>.Shared.Rent(Math.Max(bCount * 2, 16));
            loopHeader = ArrayPool<int>.Shared.Rent(headerCount);
            loopStart = ArrayPool<int>.Shared.Rent(headerCount);
            loopLen = ArrayPool<int>.Shared.Rent(headerCount);
            inLoopStamp = ArrayPool<int>.Shared.Rent(bCount);
            inLoopStamp.AsSpan(0, bCount).Clear();
            workStack = ArrayPool<int>.Shared.Rent(bCount);
            int stamp = 0;
            int loopCount = 0;

            void AppendLoopBlock(int blk)
            {
                if (loopPoolCount == loopPool.Length)
                {
                    var next = ArrayPool<int>.Shared.Rent(loopPool.Length * 2);
                    Array.Copy(loopPool, next, loopPoolCount);
                    ArrayPool<int>.Shared.Return(loopPool, clearArray: false);
                    loopPool = next;
                }
                loopPool[loopPoolCount++] = blk;
            }

            for (int h = 1; h < bCount; h++)
            {
                if (backEdgeHead[h] < 0) continue;

                stamp++;
                int startPos = loopPoolCount;
                inLoopStamp[h] = stamp;
                AppendLoopBlock(h);

                int sp = 0;
                for (int e = backEdgeHead[h]; e >= 0; e = backEdgeNext![e])
                {
                    int tail = backEdgeTail![e];
                    if (inLoopStamp[tail] != stamp)
                    {
                        inLoopStamp[tail] = stamp;
                        AppendLoopBlock(tail);
                        workStack[sp++] = tail;
                    }
                }

                while (sp > 0)
                {
                    int cur = workStack[--sp];
                    int pStart = predOffsets[cur];
                    int pEnd = predOffsets[cur + 1];
                    for (int pi = pStart; pi < pEnd; pi++)
                    {
                        int pred = predEdges[pi];
                        if (reachable[pred] && inLoopStamp[pred] != stamp)
                        {
                            inLoopStamp[pred] = stamp;
                            AppendLoopBlock(pred);
                            workStack[sp++] = pred;
                        }
                    }
                }

                int len = loopPoolCount - startPos;
                // Sort loop block indices ascending for O(1) min-block check, O(log k) membership, and linear hoist order.
                Array.Sort(loopPool, startPos, len);
                loopHeader[loopCount] = h;
                loopStart[loopCount] = startPos;
                loopLen[loopCount] = len;
                loopCount++;
            }

            // Process innermost loops first (smallest loop block count first) via insertion sort
            for (int a = 1; a < loopCount; a++)
            {
                int ch = loopHeader[a], cs = loopStart[a], cl = loopLen[a];
                int bIdx = a - 1;
                while (bIdx >= 0 && loopLen[bIdx] > cl)
                {
                    loopHeader[bIdx + 1] = loopHeader[bIdx];
                    loopStart[bIdx + 1] = loopStart[bIdx];
                    loopLen[bIdx + 1] = loopLen[bIdx];
                    bIdx--;
                }
                loopHeader[bIdx + 1] = ch;
                loopStart[bIdx + 1] = cs;
                loopLen[bIdx + 1] = cl;
            }

            int valCount = fn.ValueCount;
            int localCount = fn.LocalCount;
            erasedInstrs = ArrayPool<bool>.Shared.Rent(n);
            erasedInstrs.AsSpan(0, n).Clear();
            valDefIdx = valCount > 0 ? ArrayPool<int>.Shared.Rent(valCount) : Array.Empty<int>();
            if (valCount > 0)
            {
                valDefIdx.AsSpan(0, valCount).Fill(-1);
                for (int i = 0; i < n; i++)
                {
                    ref readonly var ins = ref instrs[i];
                    if (ins.Op != IrOp.Nop && ins.Dest >= 0)
                        valDefIdx[ins.Dest] = i;
                }
            }

            writtenLocals = localCount > 0 ? ArrayPool<bool>.Shared.Rent(localCount) : Array.Empty<bool>();
            defInLoop = valCount > 0 ? ArrayPool<bool>.Shared.Rent(valCount) : Array.Empty<bool>();
            headerHoistStart = ArrayPool<int>.Shared.Rent(bCount);
            headerHoistLen = ArrayPool<int>.Shared.Rent(bCount);
            headerPreLabel = ArrayPool<int>.Shared.Rent(bCount);
            headerHoistStart.AsSpan(0, bCount).Fill(-1);
            headerHoistLen.AsSpan(0, bCount).Clear();
            headerPreLabel.AsSpan(0, bCount).Fill(-1);
            int hoistedPoolCount = 0;
            bool anyHoisted = false;

            for (int li = 0; li < loopCount; li++)
            {
                int header = loopHeader[li];
                int lStart = loopStart[li];
                int lLen = loopLen[li];
                int headerStart = cfg.BlockStart[header];
                if (instrs[headerStart].Op != IrOp.Label)
                    continue;

                // loopPool[lStart..lStart+lLen] is sorted ascending, so loopPool[lStart] is the minimum block in the loop.
                // Preheader is inserted immediately before headerStart; skip if any loop block precedes header linearly.
                if (loopPool[lStart] < header)
                    continue;

                // Stamp current loop blocks for O(1) membership queries
                stamp++;
                for (int k = 0; k < lLen; k++)
                    inLoopStamp[loopPool[lStart + k]] = stamp;

                // Ensure block header-1 does not fall through from INSIDE the loop into header
                if (header > 0 && inLoopStamp[header - 1] == stamp && !IsUnconditionalTerminator(instrs[cfg.BlockEnd[header - 1]].Op))
                    continue;

                // Must have at least one outside predecessor
                bool hasOutsidePred = false;
                int hpStart = predOffsets[header];
                int hpEnd = predOffsets[header + 1];
                for (int pi = hpStart; pi < hpEnd; pi++)
                {
                    if (inLoopStamp[predEdges[pi]] != stamp)
                    {
                        hasOutsidePred = true;
                        break;
                    }
                }
                if (!hasOutsidePred)
                    continue;

                // Summarize loop writes & defs
                if (localCount > 0) writtenLocals.AsSpan(0, localCount).Clear();
                if (valCount > 0) defInLoop.AsSpan(0, valCount).Clear();
                bool hasBufWriteOrCall = false;

                for (int k = 0; k < lLen; k++)
                {
                    int b = loopPool[lStart + k];
                    int bs = cfg.BlockStart[b];
                    int be = cfg.BlockEnd[b];
                    for (int i = bs; i <= be; i++)
                    {
                        if (erasedInstrs[i]) continue;
                        ref readonly var ins = ref instrs[i];
                        if (ins.Op == IrOp.Nop) continue;
                        if (ins.Dest >= 0) defInLoop[ins.Dest] = true;
                        if (ins.Op == IrOp.StoreLocal) writtenLocals[ins.Src0] = true;
                        if (MayMutateBufferMemory(ins.Op)) hasBufWriteOrCall = true;
                    }

                    // Instructions previously hoisted into an inner loop's preheader still reside inside this enclosing loop.
                    if (b != header && headerHoistLen[b] > 0)
                    {
                        int ihStart = headerHoistStart[b];
                        int ihLen = headerHoistLen[b];
                        for (int h = 0; h < ihLen; h++)
                        {
                            int d = hoistedPool![ihStart + h].Dest;
                            if (d >= 0) defInLoop[d] = true;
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
                        var op = instrs[i].Op;
                        if (op is IrOp.Nop or IrOp.Label or IrOp.LoadLocal) continue;
                        if (IsPureTrapFree(op) || IsWindowLoad(op) || IsObjLoad(op)) continue;
                        headerTrapCutoff = i;
                        break;
                    }
                }

                int curHoistStart = hoistedPoolCount;
                bool progress = true;
                while (progress)
                {
                    progress = false;
                    for (int k = 0; k < lLen; k++)
                    {
                        int b = loopPool[lStart + k];
                        int bs = cfg.BlockStart[b];
                        int be = cfg.BlockEnd[b];
                        for (int i = bs; i <= be; i++)
                        {
                            if (erasedInstrs[i]) continue;
                            ref readonly var ins = ref instrs[i];
                            if (ins.Op == IrOp.Nop || ins.Dest < 0) continue;

                            bool hoistable = false;
                            if (IsPureTrapFree(ins.Op))
                            {
                                hoistable = !IsExpensiveLibm(ins.Op) || (b == header && i <= headerTrapCutoff);
                            }
                            else if (ins.Op == IrOp.LoadLocal)
                            {
                                hoistable = !writtenLocals[ins.Src0];
                            }
                            else if (IsWindowLoad(ins.Op) || IsObjLoad(ins.Op))
                            {
                                hoistable = !hasBufWriteOrCall;
                            }
                            else if ((ins.Op is IrOp.BufLen or IrOp.CheckNotNull or IrOp.CheckExactType || IsDataLoad(ins.Op)) && b == header && i <= headerTrapCutoff)
                            {
                                hoistable = true;
                            }

                            if (!hoistable) continue;

                            // Check all SSA operands are defined outside the loop (or already hoisted)
                            // AND linearly before headerStart so hoisting into the preheader preserves def-before-use.
                            int mask = GetSsaOperandMask(ins.Op, fn.IsVoidReturn);
                            if ((mask & 1) != 0 && (defInLoop[ins.Src0] || valDefIdx[ins.Src0] < 0 || valDefIdx[ins.Src0] >= headerStart)) continue;
                            if ((mask & 2) != 0 && (defInLoop[ins.Src1] || valDefIdx[ins.Src1] < 0 || valDefIdx[ins.Src1] >= headerStart)) continue;
                            if ((mask & 4) != 0 && (defInLoop[ins.Src2] || valDefIdx[ins.Src2] < 0 || valDefIdx[ins.Src2] >= headerStart)) continue;

                            // Hoist!
                            erasedInstrs[i] = true;
                            defInLoop[ins.Dest] = false;
                            valDefIdx[ins.Dest] = headerStart - 1;
                            if (hoistedPool is null)
                                hoistedPool = ArrayPool<IrInstruction>.Shared.Rent(32);
                            AppendInstr(ref hoistedPool, ref hoistedPoolCount, in ins);
                            progress = true;

                            if (b == header && i == headerTrapCutoff)
                            {
                                headerTrapCutoff = be + 1;
                                for (int m = i + 1; m <= be; m++)
                                {
                                    if (erasedInstrs[m]) continue;
                                    var kop = instrs[m].Op;
                                    if (kop is IrOp.Nop or IrOp.Label or IrOp.LoadLocal || IsPureTrapFree(kop) || IsWindowLoad(kop) || IsObjLoad(kop))
                                        continue;
                                    headerTrapCutoff = m;
                                    break;
                                }
                            }
                        }
                    }
                }

                int hoistedCount = hoistedPoolCount - curHoistStart;
                if (hoistedCount > 0)
                {
                    headerHoistStart[header] = curHoistStart;
                    headerHoistLen[header] = hoistedCount;
                    headerPreLabel[header] = fn.AllocLabel();
                    anyHoisted = true;
                }
            }

            if (!anyHoisted)
                return false;

            // Map header label -> loopIdx for O(1) outside-branch redirection (zero Dictionary allocations)
            int origLabelCount = fn.LabelCount;
            labelToLoopIdx = ArrayPool<int>.Shared.Rent(origLabelCount);
            labelToLoopIdx.AsSpan(0, origLabelCount).Fill(-1);
            headerBlockToLoopIdx = ArrayPool<int>.Shared.Rent(bCount);
            headerBlockToLoopIdx.AsSpan(0, bCount).Fill(-1);
            for (int li = 0; li < loopCount; li++)
            {
                int header = loopHeader[li];
                if (headerPreLabel[header] >= 0)
                {
                    int headerLbl = instrs[cfg.BlockStart[header]].Src0;
                    labelToLoopIdx[headerLbl] = li;
                    headerBlockToLoopIdx[header] = li;
                }
            }

            bool IsBlockInLoop(int li, int blk)
                => Array.BinarySearch(loopPool, loopStart[li], loopLen[li], blk) >= 0;

            newInstrs = ArrayPool<IrInstruction>.Shared.Rent(n + hoistedPoolCount + loopCount + 8);
            int newCount = 0;
            var instrToBlock = cfg.InstrToBlock;

            for (int i = 0; i < n; i++)
            {
                int curBlock = instrToBlock[i];
                if (i == cfg.BlockStart[curBlock] && headerBlockToLoopIdx[curBlock] >= 0)
                {
                    int preLbl = headerPreLabel[curBlock];
                    AppendInstr(ref newInstrs, ref newCount, new IrInstruction { Op = IrOp.Label, ResultType = IrType.Void, Dest = -1, Src0 = preLbl });
                    int hs = headerHoistStart[curBlock];
                    int hl = headerHoistLen[curBlock];
                    for (int h = 0; h < hl; h++)
                        AppendInstr(ref newInstrs, ref newCount, in hoistedPool![hs + h]);
                }

                if (erasedInstrs[i])
                    continue;

                var ins = instrs[i];

                // Redirect outside jumps/branches/switches from headerLbl -> preheaderLbl
                if (ins.Op == IrOp.Jump && (uint)ins.Src0 < (uint)origLabelCount)
                {
                    int li = labelToLoopIdx[ins.Src0];
                    if (li >= 0 && !IsBlockInLoop(li, curBlock))
                        ins = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = headerPreLabel[loopHeader[li]] };
                }
                else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken && (uint)ins.Src1 < (uint)origLabelCount)
                {
                    int li = labelToLoopIdx[ins.Src1];
                    if (li >= 0 && !IsBlockInLoop(li, curBlock))
                        ins = new IrInstruction { Op = ins.Op, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src0, Src1 = headerPreLabel[loopHeader[li]], Imm = ins.Imm };
                }
                else if (ins.Op == IrOp.Switch)
                {
                    var switchTables = fn.SwitchTables!;
                    var tbl = switchTables[ins.Aux];
                    bool switchRewritten = false;
                    int newDef = tbl.DefaultLabel;
                    if ((uint)newDef < (uint)origLabelCount)
                    {
                        int li = labelToLoopIdx[newDef];
                        if (li >= 0 && !IsBlockInLoop(li, curBlock))
                        {
                            newDef = headerPreLabel[loopHeader[li]];
                            switchRewritten = true;
                        }
                    }
                    int[]? newTargets = null;
                    for (int t = 0; t < tbl.TargetLabels.Length; t++)
                    {
                        int tl = tbl.TargetLabels[t];
                        if ((uint)tl < (uint)origLabelCount)
                        {
                            int li = labelToLoopIdx[tl];
                            if (li >= 0 && !IsBlockInLoop(li, curBlock))
                            {
                                if (newTargets is null)
                                {
                                    newTargets = new int[tbl.TargetLabels.Length];
                                    Array.Copy(tbl.TargetLabels, newTargets, newTargets.Length);
                                }
                                newTargets[t] = headerPreLabel[loopHeader[li]];
                                switchRewritten = true;
                            }
                        }
                    }
                    if (switchRewritten)
                    {
                        int newSwitchIdx = switchTables.Count;
                        switchTables.Add(new IrSwitchTable(newDef, newTargets ?? tbl.TargetLabels));
                        ins = new IrInstruction { Op = IrOp.Switch, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src0, Aux = newSwitchIdx };
                    }
                }

                AppendInstr(ref newInstrs, ref newCount, in ins);
            }

            fn.ReplaceInstrs(newInstrs, newCount);
            newInstrs = null;
            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(backEdgeHead, clearArray: false);
            if (backEdgeTail is not null) ArrayPool<int>.Shared.Return(backEdgeTail, clearArray: false);
            if (backEdgeNext is not null) ArrayPool<int>.Shared.Return(backEdgeNext, clearArray: false);
            if (loopPool is not null) ArrayPool<int>.Shared.Return(loopPool, clearArray: false);
            if (loopHeader is not null) ArrayPool<int>.Shared.Return(loopHeader, clearArray: false);
            if (loopStart is not null) ArrayPool<int>.Shared.Return(loopStart, clearArray: false);
            if (loopLen is not null) ArrayPool<int>.Shared.Return(loopLen, clearArray: false);
            if (inLoopStamp is not null) ArrayPool<int>.Shared.Return(inLoopStamp, clearArray: false);
            if (workStack is not null) ArrayPool<int>.Shared.Return(workStack, clearArray: false);
            if (erasedInstrs is not null) ArrayPool<bool>.Shared.Return(erasedInstrs, clearArray: false);
            if (valDefIdx is not null && valDefIdx.Length > 0) ArrayPool<int>.Shared.Return(valDefIdx, clearArray: false);
            if (writtenLocals is not null && writtenLocals.Length > 0) ArrayPool<bool>.Shared.Return(writtenLocals, clearArray: false);
            if (defInLoop is not null && defInLoop.Length > 0) ArrayPool<bool>.Shared.Return(defInLoop, clearArray: false);
            if (hoistedPool is not null) ArrayPool<IrInstruction>.Shared.Return(hoistedPool, clearArray: false);
            if (headerHoistStart is not null) ArrayPool<int>.Shared.Return(headerHoistStart, clearArray: false);
            if (headerHoistLen is not null) ArrayPool<int>.Shared.Return(headerHoistLen, clearArray: false);
            if (headerPreLabel is not null) ArrayPool<int>.Shared.Return(headerPreLabel, clearArray: false);
            if (headerBlockToLoopIdx is not null) ArrayPool<int>.Shared.Return(headerBlockToLoopIdx, clearArray: false);
            if (labelToLoopIdx is not null) ArrayPool<int>.Shared.Return(labelToLoopIdx, clearArray: false);
            if (newInstrs is not null) ArrayPool<IrInstruction>.Shared.Return(newInstrs, clearArray: false);
        }
    }

    // =========================================================================
    // Pass 7: Counted Loop Unrolling & Sound CheckFuel Coalescing (O3)
    // =========================================================================

    private static bool RunLoopUnrolling(MutableFunction fn, OptimizationOptions opt, ref CfgInfo cfg)
    {
        int factor = Math.Min(opt.MaxLoopUnrollFactor, 4);
        if (factor < 2 || fn.LabelCount == 0 || fn.LocalCount == 0 || cfg.BlockCount < 2)
            return false;

        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        var predOffsets = cfg.PredOffsets;
        var predEdges = cfg.PredEdges;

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
            int pStart = predOffsets[b];
            int pEnd = predOffsets[b + 1];
            for (int pi = pStart; pi < pEnd; pi++)
            {
                int pred = predEdges[pi];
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
                if (instrs[i].Op != IrOp.Nop && instrs[i].Dest == cmpVal) { cmpIdx = i; break; }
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
                if (instrs[i].Op != IrOp.Nop && instrs[i].Dest == limVal)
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
                if (instrs[i].Op != IrOp.Nop && instrs[i].Dest == nextVal) { addIdx = i; break; }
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
            int valCount = fn.ValueCount;
            var definedInLoop = ArrayPool<bool>.Shared.Rent(valCount);
            bool ssaEscapes = false;
            try
            {
                definedInLoop.AsSpan(0, valCount).Clear();
                for (int i = hdrStart; i <= loopEnd; i++)
                {
                    if (instrs[i].Op != IrOp.Nop && instrs[i].Dest >= 0)
                        definedInLoop[instrs[i].Dest] = true;
                }
                var callArgs = fn.CallArgs;
                for (int i = 0; i < n; i++)
                {
                    if (i >= hdrStart && i <= loopEnd) continue;
                    ref readonly var oi = ref instrs[i];
                    if (oi.Op == IrOp.Nop) continue;
                    int mask = GetSsaOperandMask(oi.Op, fn.IsVoidReturn);
                    if ((mask & 1) != 0 && definedInLoop[oi.Src0]) { ssaEscapes = true; break; }
                    if ((mask & 2) != 0 && definedInLoop[oi.Src1]) { ssaEscapes = true; break; }
                    if ((mask & 4) != 0 && definedInLoop[oi.Src2]) { ssaEscapes = true; break; }
                    if (callArgs is not null && oi.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
                    {
                        var ca = callArgs[oi.Src0].ArgValueIds;
                        for (int a = 0; a < ca.Length; a++)
                            if (definedInLoop[ca[a]]) { ssaEscapes = true; break; }
                        if (ssaEscapes) break;
                    }
                }
            }
            finally
            {
                ArrayPool<bool>.Shared.Return(definedInLoop, clearArray: false);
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

            var unrolled = ArrayPool<IrInstruction>.Shared.Rent(n + (bodyEnd - bodyStart + 1) * factor + 24);
            int unrolledCount = 0;
            try
            {
                for (int i = 0; i < hdrStart; i++)
                    AppendInstr(ref unrolled, ref unrolledCount, in instrs[i]);

                // --- Unrolled Main Loop Header (at hdrLbl) ---
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.Label, ResultType = IrType.Void, Dest = -1, Src0 = hdrLbl });

                int mainLimVal = limVal;
                if (limLoc >= 0)
                {
                    mainLimVal = fn.AllocValue(ivType);
                    AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.LoadLocal, ResultType = ivType, Dest = mainLimVal, Src0 = limLoc });
                }
                int mainIvVal = fn.AllocValue(ivType);
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.LoadLocal, ResultType = ivType, Dest = mainIvVal, Src0 = ivLoc });

                // Overflow-proof guard:
                //   1. if !(mainIvVal < mainLimVal) goto exitLbl
                //   2. diff = mainLimVal - mainIvVal
                //   3. if !( (unsigned)diff >= (unsigned)(factor * step) ) goto tailLbl
                int ltVal = fn.AllocValue(IrType.I32);
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction
                {
                    Op = isI32 ? IrOp.LtSI32 : IrOp.LtSI64,
                    ResultType = IrType.I32,
                    Dest = ltVal,
                    Src0 = mainIvVal,
                    Src1 = mainLimVal,
                });
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.BranchIfFalse, ResultType = IrType.Void, Dest = -1, Src0 = ltVal, Src1 = hasHeaderCheckFuel ? tailLbl : exitLbl });

                int diffVal = fn.AllocValue(ivType);
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction
                {
                    Op = isI32 ? IrOp.SubI32 : IrOp.SubI64,
                    ResultType = ivType,
                    Dest = diffVal,
                    Src0 = mainLimVal,
                    Src1 = mainIvVal,
                });
                int kStepConst = fn.AllocValue(ivType);
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction
                {
                    Op = isI32 ? IrOp.ConstI32 : IrOp.ConstI64,
                    ResultType = ivType,
                    Dest = kStepConst,
                    Imm = kStep,
                });
                int enoughVal = fn.AllocValue(IrType.I32);
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction
                {
                    Op = isI32 ? IrOp.GeUI32 : IrOp.GeUI64,
                    ResultType = IrType.I32,
                    Dest = enoughVal,
                    Src0 = diffVal,
                    Src1 = kStepConst,
                });
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.BranchIfFalse, ResultType = IrType.Void, Dest = -1, Src0 = enoughVal, Src1 = tailLbl });

                // Coalesced CheckFuel once at top of unrolled body
                if (coalesceFuel)
                {
                    AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction
                    {
                        Op = IrOp.CheckFuel,
                        ResultType = IrType.Void,
                        Dest = -1,
                        Imm = singleFuelCost * factor,
                    });
                }

                // Emit `factor` cloned copies of the loop body
                var cloneMap = new Dictionary<int, int>(loopLen);
                for (int copy = 0; copy < factor; copy++)
                {
                    cloneMap.Clear();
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
                        AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.LoadLocal, ResultType = ivType, Dest = reloadedIv, Src0 = ivLoc });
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
                                AppendInstr(ref unrolled, ref unrolledCount, in hi);
                            continue;
                        }
                        if (hi.Op == IrOp.Nop || hi.Dest < 0 || hi.Dest == ivLoadVal || hi.Dest == limVal)
                            continue;
                        int nd = fn.AllocValue(hi.ResultType);
                        cloneMap[hi.Dest] = nd;
                        var cloned = CloneInstr(in hi, nd, cloneMap, fn.IsVoidReturn);
                        AppendInstr(ref unrolled, ref unrolledCount, in cloned);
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
                        var cloned = CloneInstr(in bi, nd, cloneMap, fn.IsVoidReturn);
                        AppendInstr(ref unrolled, ref unrolledCount, in cloned);
                    }
                }

                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = hdrLbl });

                // --- Scalar Remainder Tail Loop (at tailLbl) ---
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.Label, ResultType = IrType.Void, Dest = -1, Src0 = tailLbl });
                for (int i = hdrStart + 1; i < loopEnd; i++)
                    AppendInstr(ref unrolled, ref unrolledCount, in instrs[i]);
                AppendInstr(ref unrolled, ref unrolledCount, new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = tailLbl });

                // Remainder of function after loopEnd
                for (int i = loopEnd + 1; i < n; i++)
                    AppendInstr(ref unrolled, ref unrolledCount, in instrs[i]);

                fn.ReplaceInstrs(unrolled, unrolledCount);
                unrolled = Array.Empty<IrInstruction>();
                return true; // Unroll outermost/first eligible hot counted loop cleanly (avoids excessive code bloat)
            }
            finally
            {
                if (unrolled.Length > 0) ArrayPool<IrInstruction>.Shared.Return(unrolled, clearArray: false);
            }
        }

        return false;
    }

    private static bool IsIvRead(int valId, int hdrIvLoadVal, int ivLoc, IrInstruction[] instrs, int bodyStart, int limitIdx)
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
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        for (int i = 0; i < n; i++)
        {
            ref readonly var ins = ref instrs[i];
            if (ins.Op != IrOp.Nop && ins.Dest == valId)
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
    // Pass 8: CFG Cleanup, Jump Threading, Unreachable Pruning & DCE (ArrayPool)
    // =========================================================================

    private static bool RunDceAndCfgCleanup(MutableFunction fn, ref CfgInfo cachedCfg, ref bool hasCfg)
    {
        bool anyChanged = false;
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        int labelCount = fn.LabelCount;

        // 8a. Jump Threading (resolve label -> Jump L2 chains, cycle-safe)
        if (labelCount > 0)
        {
            int[]? rentedLabelTarget = labelCount > 128 ? ArrayPool<int>.Shared.Rent(labelCount) : null;
            Span<int> labelTarget = rentedLabelTarget is not null ? rentedLabelTarget.AsSpan(0, labelCount) : stackalloc int[labelCount];
            bool cfgModified8a = false;

            try
            {
                labelTarget.Fill(-1);
                bool anyThreadTarget = false;

                for (int i = 0; i < n; i++)
                {
                    if (instrs[i].Op == IrOp.Label)
                    {
                        int lbl = instrs[i].Src0;
                        int next = i + 1;
                        while (next < n && instrs[next].Op == IrOp.Nop)
                            next++;
                        if (next < n && instrs[next].Op == IrOp.Jump && instrs[next].Src0 != lbl)
                        {
                            labelTarget[lbl] = instrs[next].Src0;
                            anyThreadTarget = true;
                        }
                        else if (next < n && instrs[next].Op == IrOp.Label && instrs[next].Src0 != lbl)
                        {
                            labelTarget[lbl] = instrs[next].Src0;
                            anyThreadTarget = true;
                        }
                    }
                }

                if (anyThreadTarget)
                {
                    var switchTables = fn.SwitchTables;
                    for (int i = 0; i < n; i++)
                    {
                        ref var ins = ref instrs[i];
                        if (ins.Op == IrOp.Jump)
                        {
                            int cur = ins.Src0;
                            int steps = 0;
                            while ((uint)cur < (uint)labelCount && labelTarget[cur] >= 0 && steps < labelCount)
                            {
                                cur = labelTarget[cur];
                                steps++;
                            }
                            if (cur != ins.Src0)
                            {
                                ins = new IrInstruction { Op = IrOp.Jump, ResultType = IrType.Void, Dest = -1, Src0 = cur };
                                anyChanged = true;
                                cfgModified8a = true;
                            }
                        }
                        else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken)
                        {
                            int cur = ins.Src1;
                            int steps = 0;
                            while ((uint)cur < (uint)labelCount && labelTarget[cur] >= 0 && steps < labelCount)
                            {
                                cur = labelTarget[cur];
                                steps++;
                            }
                            if (cur != ins.Src1)
                            {
                                ins = new IrInstruction { Op = ins.Op, ResultType = IrType.Void, Dest = -1, Src0 = ins.Src0, Src1 = cur, Imm = ins.Imm };
                                anyChanged = true;
                                cfgModified8a = true;
                            }
                        }
                        else if (ins.Op == IrOp.Switch)
                        {
                            var tbl = switchTables![ins.Aux];
                            int newDef = tbl.DefaultLabel;
                            int dSteps = 0;
                            while ((uint)newDef < (uint)labelCount && labelTarget[newDef] >= 0 && dSteps < labelCount)
                            {
                                newDef = labelTarget[newDef];
                                dSteps++;
                            }
                            bool swChanged = newDef != tbl.DefaultLabel;
                            var targets = tbl.TargetLabels;
                            for (int t = 0; t < targets.Length; t++)
                            {
                                int nt = targets[t];
                                int tSteps = 0;
                                while ((uint)nt < (uint)labelCount && labelTarget[nt] >= 0 && tSteps < labelCount)
                                {
                                    nt = labelTarget[nt];
                                    tSteps++;
                                }
                                if (nt != targets[t]) { targets[t] = nt; swChanged = true; }
                            }
                            if (swChanged)
                            {
                                switchTables[ins.Aux] = new IrSwitchTable(newDef, targets);
                                anyChanged = true;
                                cfgModified8a = true;
                            }
                        }
                    }
                }

                // Remove redundant Jump/Branch directly to the immediately following Label
                for (int i = 0; i < n; i++)
                {
                    ref var ins = ref instrs[i];
                    if (ins.Op is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken)
                    {
                        int target = ins.Op == IrOp.Jump ? ins.Src0 : ins.Src1;
                        int next = i + 1;
                        while (next < n && instrs[next].Op == IrOp.Nop)
                            next++;
                        if (next < n && instrs[next].Op == IrOp.Label && instrs[next].Src0 == target)
                        {
                            ins = NopInstr;
                            anyChanged = true;
                            cfgModified8a = true;
                        }
                    }
                }
            }
            finally
            {
                if (rentedLabelTarget is not null)
                    ArrayPool<int>.Shared.Return(rentedLabelTarget, clearArray: false);
            }

            if (cfgModified8a && hasCfg)
            {
                cachedCfg.Dispose();
                hasCfg = false;
            }
        }

        // 8b. Unreachable Block Pruning via CFG reachability (reuses cachedCfg or builds reachability-only CFG without dominators!)
        if (labelCount > 0)
        {
            if (!hasCfg)
            {
                cachedCfg = BuildCfg(fn, needDominators: false);
                hasCfg = true;
            }
            for (int b = 0; b < cachedCfg.BlockCount; b++)
            {
                if (cachedCfg.Reachable[b]) continue;
                int bs = cachedCfg.BlockStart[b];
                int be = cachedCfg.BlockEnd[b];
                for (int i = bs; i <= be; i++)
                {
                    if (instrs[i].Op != IrOp.Nop)
                    {
                        instrs[i] = NopInstr;
                        anyChanged = true;
                    }
                }
            }
        }

        // 8c. Worklist Dead Code Elimination (preserves all side-effecting & trapping instructions)
        int valCount = fn.ValueCount;
        if (valCount > 0)
        {
            var useCount = ArrayPool<int>.Shared.Rent(valCount);
            var defIdx = ArrayPool<int>.Shared.Rent(valCount);
            var deadWork = ArrayPool<int>.Shared.Rent(valCount);
            try
            {
                useCount.AsSpan(0, valCount).Clear();
                defIdx.AsSpan(0, valCount).Fill(-1);
                var callArgs = fn.CallArgs;
                bool isVoid = fn.IsVoidReturn;

                for (int i = 0; i < n; i++)
                {
                    ref readonly var ins = ref instrs[i];
                    if (ins.Op == IrOp.Nop) continue;
                    if (ins.Dest >= 0) defIdx[ins.Dest] = i;

                    int mask = GetSsaOperandMask(ins.Op, isVoid);
                    if ((mask & 1) != 0) useCount[ins.Src0]++;
                    if ((mask & 2) != 0) useCount[ins.Src1]++;
                    if ((mask & 4) != 0) useCount[ins.Src2]++;
                    if (callArgs is not null && ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
                    {
                        var ca = callArgs[ins.Src0].ArgValueIds;
                        for (int a = 0; a < ca.Length; a++)
                            useCount[ca[a]]++;
                    }
                }

                int deadSp = 0;
                for (int v = 0; v < valCount; v++)
                {
                    if (useCount[v] == 0 && defIdx[v] >= 0 && CanDeleteIfUnused(instrs[defIdx[v]].Op))
                        deadWork[deadSp++] = v;
                }

                while (deadSp > 0)
                {
                    int v = deadWork[--deadSp];
                    int idx = defIdx[v];
                    if (idx < 0) continue;
                    var ins = instrs[idx];
                    if (ins.Op == IrOp.Nop) continue;

                    instrs[idx] = NopInstr;
                    defIdx[v] = -1;
                    anyChanged = true;

                    int mask = GetSsaOperandMask(ins.Op, isVoid);
                    if ((mask & 1) != 0 && --useCount[ins.Src0] == 0 && defIdx[ins.Src0] >= 0 && CanDeleteIfUnused(instrs[defIdx[ins.Src0]].Op))
                        deadWork[deadSp++] = ins.Src0;
                    if ((mask & 2) != 0 && --useCount[ins.Src1] == 0 && defIdx[ins.Src1] >= 0 && CanDeleteIfUnused(instrs[defIdx[ins.Src1]].Op))
                        deadWork[deadSp++] = ins.Src1;
                    if ((mask & 4) != 0 && --useCount[ins.Src2] == 0 && defIdx[ins.Src2] >= 0 && CanDeleteIfUnused(instrs[defIdx[ins.Src2]].Op))
                        deadWork[deadSp++] = ins.Src2;
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(useCount, clearArray: false);
                ArrayPool<int>.Shared.Return(defIdx, clearArray: false);
                ArrayPool<int>.Shared.Return(deadWork, clearArray: false);
            }
        }

        // 8d. Remove unreferenced labels (which also enables merging consecutive basic blocks and unlocks BatchSimd!)
        if (labelCount > 0)
        {
            int[]? rentedRefs = labelCount > 128 ? ArrayPool<int>.Shared.Rent(labelCount) : null;
            Span<int> refs = rentedRefs is not null ? rentedRefs.AsSpan(0, labelCount) : stackalloc int[labelCount];
            bool deletedLabel = false;
            try
            {
                CountLabelReferences(fn, refs);
                for (int i = 0; i < n; i++)
                {
                    if (instrs[i].Op == IrOp.Label && refs[instrs[i].Src0] == 0)
                    {
                        instrs[i] = NopInstr;
                        anyChanged = true;
                        deletedLabel = true;
                    }
                }
            }
            finally
            {
                if (rentedRefs is not null)
                    ArrayPool<int>.Shared.Return(rentedRefs, clearArray: false);
            }

            if (deletedLabel && hasCfg)
            {
                cachedCfg.Dispose();
                hasCfg = false;
            }
        }

        return anyChanged;
    }

    private static void CountLabelReferences(MutableFunction fn, Span<int> refs)
    {
        refs.Clear();
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        var switchTables = fn.SwitchTables;
        for (int i = 0; i < n; i++)
        {
            ref readonly var ins = ref instrs[i];
            if (ins.Op == IrOp.Jump)
                refs[ins.Src0]++;
            else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken)
                refs[ins.Src1]++;
            else if (ins.Op == IrOp.Switch)
            {
                var tbl = switchTables![ins.Aux];
                refs[tbl.DefaultLabel]++;
                var targets = tbl.TargetLabels;
                for (int t = 0; t < targets.Length; t++)
                    refs[targets[t]]++;
            }
        }
    }

    // =========================================================================
    // Dense Compaction -> Immutable IrFunction (ArrayPool-backed remaps)
    // =========================================================================

    private static IrFunction Compact(MutableFunction fn)
    {
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        int valCount = fn.ValueCount;
        int localCount = fn.LocalCount;
        int labelCount = fn.LabelCount;
        int switchCount = fn.SwitchTables?.Count ?? 0;

        int[]? rentedValRemap = valCount > 0 ? ArrayPool<int>.Shared.Rent(valCount) : null;
        int[]? rentedLocalRemap = localCount > 64 ? ArrayPool<int>.Shared.Rent(localCount) : null;
        int[]? rentedLabelRemap = labelCount > 128 ? ArrayPool<int>.Shared.Rent(labelCount) : null;
        int[]? rentedSwitchRemap = switchCount > 32 ? ArrayPool<int>.Shared.Rent(switchCount) : null;

        Span<int> valRemap = rentedValRemap is not null ? rentedValRemap.AsSpan(0, valCount) : default;
        Span<int> localRemap = localCount == 0 ? default : (rentedLocalRemap is not null ? rentedLocalRemap.AsSpan(0, localCount) : stackalloc int[localCount]);
        Span<int> labelRemap = labelCount == 0 ? default : (rentedLabelRemap is not null ? rentedLabelRemap.AsSpan(0, labelCount) : stackalloc int[labelCount]);
        Span<int> switchRemap = switchCount == 0 ? default : (rentedSwitchRemap is not null ? rentedSwitchRemap.AsSpan(0, switchCount) : stackalloc int[switchCount]);

        try
        {
            valRemap.Fill(-1);
            localRemap.Fill(-1);
            labelRemap.Fill(-1);
            switchRemap.Fill(-1);

            int newLabelCount = 0;
            int newLocalCount = 0;
            int newValCount = 0;
            int newSwitchCount = 0;
            int newCallArgCount = 0;
            int liveCount = 0;

            // First pass: assign dense IDs and exact counts (no intermediate List -> ToArray copies!)
            for (int i = 0; i < n; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op == IrOp.Nop) continue;
                liveCount++;

                if (ins.Op == IrOp.Label)
                {
                    labelRemap[ins.Src0] = newLabelCount++;
                }
                else if (ins.Op is IrOp.LoadLocal or IrOp.StoreLocal)
                {
                    if (localRemap[ins.Src0] < 0)
                        localRemap[ins.Src0] = newLocalCount++;
                }
                else if (ins.Op == IrOp.Switch)
                {
                    if (switchRemap[ins.Aux] < 0)
                        switchRemap[ins.Aux] = newSwitchCount++;
                }
                else if (ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
                {
                    newCallArgCount++;
                }

                if (ins.Dest >= 0)
                    valRemap[ins.Dest] = newValCount++;
            }

            var newLocals = newLocalCount == 0 ? Array.Empty<IrType>() : new IrType[newLocalCount];
            for (int l = 0; l < localCount; l++)
            {
                int mapped = localRemap[l];
                if (mapped >= 0)
                    newLocals[mapped] = fn.Locals[l];
            }

            var newValTypes = newValCount == 0 ? Array.Empty<IrType>() : new IrType[newValCount];
            var newSwitches = newSwitchCount == 0 ? Array.Empty<IrSwitchTable>() : new IrSwitchTable[newSwitchCount];
            var newCallArgs = newCallArgCount == 0 ? Array.Empty<IrCallArgs>() : new IrCallArgs[newCallArgCount];
            var compacted = liveCount == 0 ? Array.Empty<IrInstruction>() : new IrInstruction[liveCount];

            // Second pass: emit compacted instruction array directly
            int outIdx = 0;
            int callOutIdx = 0;
            bool isVoid = fn.IsVoidReturn;
            var oldSwitches = fn.SwitchTables;
            var oldCallArgs = fn.CallArgs;

            for (int i = 0; i < n; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op == IrOp.Nop) continue;

                int dest = ins.Dest >= 0 ? valRemap[ins.Dest] : -1;
                if (dest >= 0) newValTypes[dest] = ins.ResultType;

                int mask = GetSsaOperandMask(ins.Op, isVoid);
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
                    case IrOp.GuardTypeToken:
                        s1 = labelRemap[s1];
                        break;
                    case IrOp.Switch:
                    {
                        int mappedSw = switchRemap[aux];
                        if (newSwitches[mappedSw] is null)
                        {
                            var oldTbl = oldSwitches![aux];
                            var remappedTargets = new int[oldTbl.TargetLabels.Length];
                            for (int t = 0; t < remappedTargets.Length; t++)
                                remappedTargets[t] = labelRemap[oldTbl.TargetLabels[t]];
                            newSwitches[mappedSw] = new IrSwitchTable(labelRemap[oldTbl.DefaultLabel], remappedTargets);
                        }
                        aux = mappedSw;
                        break;
                    }
                    case IrOp.CallLocal:
                    case IrOp.TailCallLocal:
                    case IrOp.CallHelper:
                    {
                        var oldArgs = oldCallArgs![s0].ArgValueIds;
                        var remappedArgs = new int[oldArgs.Length];
                        for (int a = 0; a < oldArgs.Length; a++)
                            remappedArgs[a] = valRemap[oldArgs[a]];
                        s0 = callOutIdx;
                        newCallArgs[callOutIdx++] = new IrCallArgs(remappedArgs);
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
                newLocals,
                compacted,
                newValTypes,
                newLabelCount,
                newSwitches,
                newCallArgs);
        }
        finally
        {
            if (rentedValRemap is not null) ArrayPool<int>.Shared.Return(rentedValRemap, clearArray: false);
            if (rentedLocalRemap is not null) ArrayPool<int>.Shared.Return(rentedLocalRemap, clearArray: false);
            if (rentedLabelRemap is not null) ArrayPool<int>.Shared.Return(rentedLabelRemap, clearArray: false);
            if (rentedSwitchRemap is not null) ArrayPool<int>.Shared.Return(rentedSwitchRemap, clearArray: false);
        }
    }

    // =========================================================================
    // Pass 0: Profile-Guided GDV & Monomorphic/Bimorphic Inline Cache Specialization
    // =========================================================================

    private readonly struct GuardDispatchArm
    {
        public readonly int GuardIdx;
        public readonly long Token;
        public readonly int NextLabel;
        public readonly int BodyStart;
        public readonly int BodyEnd;
        public readonly int NextLabelIdx;

        public GuardDispatchArm(int guardIdx, long token, int nextLabel, int bodyStart, int bodyEnd, int nextLabelIdx)
        {
            GuardIdx = guardIdx;
            Token = token;
            NextLabel = nextLabel;
            BodyStart = bodyStart;
            BodyEnd = bodyEnd;
            NextLabelIdx = nextLabelIdx;
        }
    }

    private static bool RunTypeProfileSpecialization(
        MutableFunction fn,
        ReadOnlySpan<TypeProfileSnapshot> typeProfiles,
        bool stripRemainingProfiles,
        bool trackGuardMisses)
    {
        bool any = false;
        for (int depth = 0; depth < 8; depth++)
        {
            if (!RunTypeProfileSpecializationPass(fn, typeProfiles, stripRemainingProfiles, trackGuardMisses))
                break;
            any = true;
            if (typeProfiles.IsEmpty)
                break;
        }
        return any;
    }

    private static bool RunTypeProfileSpecializationPass(
        MutableFunction fn,
        ReadOnlySpan<TypeProfileSnapshot> typeProfiles,
        bool stripRemainingProfiles,
        bool trackGuardMisses)
    {
        var instrs = fn.Instrs;
        int n = fn.InstrCount;
        bool hasAnyProfile = false;
        for (int i = 0; i < n; i++)
        {
            if (instrs[i].Op == IrOp.ProfileTypeToken && (typeProfiles.IsEmpty || instrs[i].Src1 == 0))
            {
                hasAnyProfile = true;
                break;
            }
        }

        if (!hasAnyProfile)
            return false;

        // Non-tiered or profile-less optimization: simply strip Tier-0 ProfileTypeToken hooks to Nop (0 bytes overhead).
        if (typeProfiles.IsEmpty)
        {
            if (!stripRemainingProfiles)
                return false;

            for (int i = 0; i < n; i++)
            {
                if (instrs[i].Op == IrOp.ProfileTypeToken)
                    instrs[i] = NopInstr;
            }
            return true;
        }

        int labelCount = fn.LabelCount;
        int[]? rentedLabelRefs = labelCount > 0 ? ArrayPool<int>.Shared.Rent(labelCount) : null;
        int[]? rentedLabelMark = labelCount > 0 ? ArrayPool<int>.Shared.Rent(labelCount) : null;
        IrInstruction[] outBuf = ArrayPool<IrInstruction>.Shared.Rent(n + 16);
        int outCount = 0;
        bool anyChanged = false;

        try
        {
            Span<int> labelRefs = labelCount > 0 ? rentedLabelRefs!.AsSpan(0, labelCount) : default;
            Span<int> labelMarks = labelCount > 0 ? rentedLabelMark!.AsSpan(0, labelCount) : default;
            if (labelCount > 0)
            {
                CountLabelReferences(fn, labelRefs);
                labelMarks.Fill(-1);
                for (int i = 0; i < n; i++)
                {
                    if (instrs[i].Op == IrOp.Label)
                        labelMarks[instrs[i].Src0] = i;
                }
            }

            bool IsArmSelfContained(int bodyStart, int bodyEnd)
            {
                // Verify arm ends with an unconditional terminator and no SSA value or label defined inside escapes.
                int lastOpIdx = bodyEnd;
                while (lastOpIdx >= bodyStart && instrs[lastOpIdx].Op == IrOp.Nop)
                    lastOpIdx--;
                if (lastOpIdx < bodyStart || !IsUnconditionalTerminator(instrs[lastOpIdx].Op))
                    return false;

                bool isVoid = fn.IsVoidReturn;
                var callArgs = fn.CallArgs;
                var switchTables = fn.SwitchTables;

                // Collect SSA values and labels defined inside [bodyStart..bodyEnd]
                HashSet<int>? innerVals = null;
                HashSet<int>? innerLabels = null;
                for (int k = bodyStart; k <= bodyEnd; k++)
                {
                    ref readonly var ci = ref instrs[k];
                    if (ci.Dest >= 0) (innerVals ??= new HashSet<int>()).Add(ci.Dest);
                    if (ci.Op == IrOp.Label) (innerLabels ??= new HashSet<int>()).Add(ci.Src0);
                }

                if (innerVals is null && innerLabels is null)
                    return true;

                // Ensure no instruction outside [bodyStart..bodyEnd] references innerVals or innerLabels
                for (int k = 0; k < n; k++)
                {
                    if (k >= bodyStart && k <= bodyEnd)
                        continue;
                    ref readonly var ext = ref instrs[k];
                    if (ext.Op == IrOp.Nop) continue;

                    if (innerVals is not null)
                    {
                        int mask = GetSsaOperandMask(ext.Op, isVoid);
                        if ((mask & 1) != 0 && innerVals.Contains(ext.Src0)) return false;
                        if ((mask & 2) != 0 && innerVals.Contains(ext.Src1)) return false;
                        if ((mask & 4) != 0 && innerVals.Contains(ext.Src2)) return false;
                        if (callArgs is not null && ext.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
                        {
                            var cargs = callArgs[ext.Src0].ArgValueIds;
                            for (int a = 0; a < cargs.Length; a++)
                                if (innerVals.Contains(cargs[a])) return false;
                        }
                    }

                    if (innerLabels is not null)
                    {
                        if (ext.Op == IrOp.Jump && innerLabels.Contains(ext.Src0)) return false;
                        if (ext.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken && innerLabels.Contains(ext.Src1)) return false;
                        if (ext.Op == IrOp.Switch && switchTables is not null)
                        {
                            var tbl = switchTables[ext.Aux];
                            if (innerLabels.Contains(tbl.DefaultLabel)) return false;
                            var targets = tbl.TargetLabels;
                            for (int t = 0; t < targets.Length; t++)
                                if (innerLabels.Contains(targets[t])) return false;
                        }
                    }
                }

                return true;
            }

            int NextNonNop(int idx)
            {
                while (idx < n && instrs[idx].Op == IrOp.Nop)
                    idx++;
                return idx;
            }

            List<GuardDispatchArm>? arms = null;
            List<int>? hotIndices = null;

            for (int i = 0; i < n; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op != IrOp.ProfileTypeToken || ins.Src1 != 0)
                {
                    AppendInstr(ref outBuf, ref outCount, in ins);
                    continue;
                }

                int objVal = ins.Src0;
                int siteId = ins.Aux;
                anyChanged = true; // At minimum, strip the Tier-0 ProfileTypeToken from the hot path!

                if ((uint)siteId >= (uint)typeProfiles.Length)
                    continue;

                var snap = typeProfiles[siteId];
                if (snap.State == TypeProfileState.Uninitialized)
                    continue;

                // Recognize consecutive GuardTypeToken(objVal, tok_k, nextLbl_k) dispatch chain immediately following ProfileTypeToken
                arms ??= new List<GuardDispatchArm>(8);
                arms.Clear();

                int scanPos = NextNonNop(i + 1);
                bool chainValid = true;
                while (scanPos < n && instrs[scanPos].Op == IrOp.GuardTypeToken && instrs[scanPos].Src0 == objVal)
                {
                    ref readonly var g = ref instrs[scanPos];
                    int nextLbl = g.Src1;
                    if ((uint)nextLbl >= (uint)labelCount)
                    {
                        chainValid = false;
                        break;
                    }
                    int nextLblIdx = labelMarks[nextLbl];
                    int bodyStart = scanPos + 1;
                    int bodyEnd = nextLblIdx - 1;
                    if (nextLblIdx <= scanPos || bodyEnd < bodyStart || !IsArmSelfContained(bodyStart, bodyEnd))
                    {
                        chainValid = false;
                        break;
                    }

                    // Ensure no duplicate tokens in the chain
                    for (int prev = 0; prev < arms.Count; prev++)
                    {
                        if (arms[prev].Token == g.Imm)
                        {
                            chainValid = false;
                            break;
                        }
                    }
                    if (!chainValid) break;

                    // All internal separator labels (arms[0..K-2].NextLabel) must have sole predecessor = preceding GuardTypeToken.
                    // Check the PREVIOUS arm's NextLabel now that we know another arm follows it!
                    if (arms.Count > 0 && labelRefs[arms[^1].NextLabel] != 1)
                    {
                        chainValid = false;
                        break;
                    }

                    arms.Add(new GuardDispatchArm(scanPos, g.Imm, nextLbl, bodyStart, bodyEnd, nextLblIdx));
                    scanPos = NextNonNop(nextLblIdx + 1);
                }

                if (!chainValid || arms.Count == 0)
                    continue;

                int armCount = arms.Count;
                hotIndices ??= new List<int>(2);
                hotIndices.Clear();

                int FindArmByToken(long tok)
                {
                    if (tok == 0 || tok == NativeTypeProfileSlot.MegamorphicSentinel)
                        return -1;
                    for (int a = 0; a < armCount; a++)
                    {
                        if (arms[a].Token == tok)
                            return a;
                    }
                    return -1;
                }

                if (snap.State == TypeProfileState.Monomorphic)
                {
                    int h0 = FindArmByToken((long)snap.PrimaryToken);
                    if (h0 >= 0) hotIndices.Add(h0);
                }
                else if (snap.State == TypeProfileState.Bimorphic)
                {
                    int h0 = FindArmByToken((long)snap.PrimaryToken);
                    int h1 = FindArmByToken((long)snap.SecondaryToken);
                    if (h0 >= 0) hotIndices.Add(h0);
                    if (h1 >= 0 && h1 != h0) hotIndices.Add(h1);
                }
                else if (snap.State == TypeProfileState.Megamorphic)
                {
                    // Dominant-class GDV heuristic (RyuJIT PGO style): hoist dominant token if >= 75% of observations
                    if (snap.PrimaryCount > 0 && snap.PrimaryCount >= 3 * Math.Max(1L, snap.SecondaryCount))
                    {
                        int h0 = FindArmByToken((long)snap.PrimaryToken);
                        if (h0 >= 0) hotIndices.Add(h0);
                    }
                }

                bool emitMissProfile = trackGuardMisses
                    && hotIndices.Count > 0
                    && snap.State is TypeProfileState.Monomorphic or TypeProfileState.Bimorphic;

                // Build permutation: hot arms first (in descending frequency order), then remaining cold arms in original order
                var perm = new int[armCount];
                int pLen = 0;
                for (int h = 0; h < hotIndices.Count; h++)
                    perm[pLen++] = hotIndices[h];
                for (int a = 0; a < armCount; a++)
                {
                    bool alreadyHot = false;
                    for (int h = 0; h < hotIndices.Count; h++)
                        if (hotIndices[h] == a) { alreadyHot = true; break; }
                    if (!alreadyHot)
                        perm[pLen++] = a;
                }

                int missOnlyLabel = (emitMissProfile && hotIndices.Count == armCount) ? fn.AllocLabel() : -1;

                // Emit reordered chain, reusing original separator labels sepLabel[0..armCount-1] cleanly
                for (int m = 0; m < armCount; m++)
                {
                    var arm = arms[perm[m]];
                    int sepLbl = arms[m].NextLabel;
                    int guardTarget = (m == armCount - 1 && missOnlyLabel >= 0) ? missOnlyLabel : sepLbl;

                    AppendInstr(ref outBuf, ref outCount, new IrInstruction
                    {
                        Op = IrOp.GuardTypeToken,
                        ResultType = IrType.Void,
                        Dest = -1,
                        Src0 = objVal,
                        Src1 = guardTarget,
                        Imm = arm.Token,
                    });

                    for (int b = arm.BodyStart; b <= arm.BodyEnd; b++)
                        AppendInstr(ref outBuf, ref outCount, in instrs[b]);

                    if (m < armCount - 1)
                    {
                        AppendInstr(ref outBuf, ref outCount, new IrInstruction
                        {
                            Op = IrOp.Label,
                            ResultType = IrType.Void,
                            Dest = -1,
                            Src0 = sepLbl,
                        });

                        if (emitMissProfile && m + 1 == hotIndices.Count)
                        {
                            AppendInstr(ref outBuf, ref outCount, new IrInstruction
                            {
                                Op = IrOp.ProfileTypeToken,
                                ResultType = IrType.Void,
                                Dest = -1,
                                Src0 = objVal,
                                Src1 = 1, // Tier-1 guard-miss tracking
                                Aux = siteId,
                            });
                        }
                    }
                    else
                    {
                        if (missOnlyLabel >= 0)
                        {
                            AppendInstr(ref outBuf, ref outCount, new IrInstruction
                            {
                                Op = IrOp.Label,
                                ResultType = IrType.Void,
                                Dest = -1,
                                Src0 = missOnlyLabel,
                            });
                            AppendInstr(ref outBuf, ref outCount, new IrInstruction
                            {
                                Op = IrOp.ProfileTypeToken,
                                ResultType = IrType.Void,
                                Dest = -1,
                                Src0 = objVal,
                                Src1 = 1, // Tier-1 guard-miss tracking
                                Aux = siteId,
                            });
                        }

                        AppendInstr(ref outBuf, ref outCount, new IrInstruction
                        {
                            Op = IrOp.Label,
                            ResultType = IrType.Void,
                            Dest = -1,
                            Src0 = sepLbl,
                        });
                    }
                }

                // Advance loop cursor to the end of the re-emitted chain (last NextLabelIdx)
                i = arms[armCount - 1].NextLabelIdx;
            }

            if (anyChanged)
            {
                fn.ReplaceInstrs(outBuf, outCount);
                outBuf = Array.Empty<IrInstruction>();
            }

            return anyChanged;
        }
        finally
        {
            if (rentedLabelRefs is not null) ArrayPool<int>.Shared.Return(rentedLabelRefs, clearArray: false);
            if (rentedLabelMark is not null) ArrayPool<int>.Shared.Return(rentedLabelMark, clearArray: false);
            if (outBuf.Length > 0) ArrayPool<IrInstruction>.Shared.Return(outBuf, clearArray: false);
        }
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
        IrType.ObjPtr => IrOp.ConstNullObj,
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
        IrType.ObjPtr => IrOp.SelectObj,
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
