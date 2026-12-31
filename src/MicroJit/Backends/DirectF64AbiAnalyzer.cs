using System.Runtime.CompilerServices;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Backends;

/// <summary>
/// Identifies the specialized context-free, trap-free native/Wasm calling convention emitted for an <see cref="IrFunction"/>.
/// </summary>
internal enum DirectAbiKind : byte
{
    /// <summary>Requires the standard <c>(NativeExecContext*, long, long, long, long) -&gt; long</c> calling convention.</summary>
    None = 0,

    /// <summary><c>double (double a0, double a1, double a2, double a3)</c> — zero bit-cast, zero context.</summary>
    F64 = 1,

    /// <summary><c>int (double a0, double a1, double a2, double a3)</c> — direct FP-to-bool/int predicate ABI.</summary>
    F64Predicate = 2,

    /// <summary><c>float (float a0, float a1, float a2, float a3)</c> — direct single-precision FP ABI.</summary>
    F32 = 3,

    /// <summary><c>long (long a0, long a1, long a2, long a3)</c> — direct 64-bit register ABI for arbitrary &lt;=4-arg trap-free scalar functions.</summary>
    Scalar64 = 4,
}

/// <summary>
/// Analyzes verified <see cref="IrFunction"/> instances for strictly-forward (acyclic), trap-free execution
/// properties used to enable <c>[SuppressGCTransition]</c> and the direct trap-free scalar ABIs.
/// </summary>
internal static class DirectF64AbiAnalyzer
{
    /// <summary>
    /// Classifies whether <paramref name="fn"/> can be compiled with one of the trap-free, context-free <see cref="DirectAbiKind"/>
    /// calling conventions with <c>[SuppressGCTransition]</c>.
    /// </summary>
    public static DirectAbiKind Analyze(
        IrFunction fn,
        bool hasHardwareFloorCeil,
        out bool hasLibmCalls,
        bool allowAllTranscendentals = false,
        bool hasHardwareFma = true)
    {
        hasLibmCalls = false;

        var parms = fn.Signature.Parameters;
        if (parms.Length > 4 || fn.Signature.ReturnType == IrType.ObjPtr)
            return DirectAbiKind.None;
        for (int p = 0; p < parms.Length; p++)
        {
            if (parms[p] == IrType.ObjPtr)
                return DirectAbiKind.None;
        }

        var instrs = fn.Instructions;
        int labelCount = fn.LabelCount;
        Span<ulong> seen = labelCount > 0 && labelCount <= 256 ? stackalloc ulong[4] : default;

        // Track constant definitions so constant-divisor integer divisions (d != 0 and d != -1) are recognized as provably trap-free.
        int valCount = fn.ValueTypes.Length;
        Span<int> constDefIdx = valCount <= 256 ? stackalloc int[valCount] : new int[valCount];
        constDefIdx.Fill(-1);

        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            if (ins.Dest >= 0 && ins.Op is IrOp.ConstI32 or IrOp.ConstI64)
                constDefIdx[ins.Dest] = i;

            switch (ins.Op)
            {
                case IrOp.DivSI32:
                case IrOp.RemSI32:
                {
                    int cIdx = ins.Src1 >= 0 ? constDefIdx[ins.Src1] : -1;
                    if (cIdx < 0) return DirectAbiKind.None;
                    int d = (int)instrs[cIdx].Imm;
                    if (d == 0 || d == -1) return DirectAbiKind.None;
                    break;
                }
                case IrOp.DivUI32:
                case IrOp.RemUI32:
                {
                    int cIdx = ins.Src1 >= 0 ? constDefIdx[ins.Src1] : -1;
                    if (cIdx < 0 || (uint)(int)instrs[cIdx].Imm == 0u) return DirectAbiKind.None;
                    break;
                }
                case IrOp.DivSI64:
                case IrOp.RemSI64:
                {
                    int cIdx = ins.Src1 >= 0 ? constDefIdx[ins.Src1] : -1;
                    if (cIdx < 0) return DirectAbiKind.None;
                    long d = instrs[cIdx].Imm;
                    if (d == 0L || d == -1L) return DirectAbiKind.None;
                    break;
                }
                case IrOp.DivUI64:
                case IrOp.RemUI64:
                {
                    int cIdx = ins.Src1 >= 0 ? constDefIdx[ins.Src1] : -1;
                    if (cIdx < 0 || (ulong)instrs[cIdx].Imm == 0UL) return DirectAbiKind.None;
                    break;
                }

                // Disallowed: any instruction that can trap, access buffers/data/managed objects, call helpers/locals, or check fuel
                case IrOp.BufLen:
                case IrOp.BufLoadU8:
                case IrOp.BufLoadU16:
                case IrOp.BufLoadI32:
                case IrOp.BufLoadI64:
                case IrOp.BufLoadF32:
                case IrOp.BufLoadF64:
                case IrOp.BufStoreU8:
                case IrOp.BufStoreU16:
                case IrOp.BufStoreI32:
                case IrOp.BufStoreI64:
                case IrOp.BufStoreF32:
                case IrOp.BufStoreF64:
                case IrOp.CheckBufWindow:
                case IrOp.WindowLoadU8:
                case IrOp.WindowLoadU16:
                case IrOp.WindowLoadI32:
                case IrOp.WindowLoadI64:
                case IrOp.WindowLoadF32:
                case IrOp.WindowLoadF64:
                case IrOp.WindowLoadObj:
                case IrOp.WindowStoreU8:
                case IrOp.WindowStoreU16:
                case IrOp.WindowStoreI32:
                case IrOp.WindowStoreI64:
                case IrOp.WindowStoreF32:
                case IrOp.WindowStoreF64:
                case IrOp.WindowStoreObj:
                case IrOp.ConstNullObj:
                case IrOp.EqObj:
                case IrOp.NeObj:
                case IrOp.SelectObj:
                case IrOp.CheckNotNull:
                case IrOp.ObjLoadU8:
                case IrOp.ObjLoadU16:
                case IrOp.ObjLoadI32:
                case IrOp.ObjLoadI64:
                case IrOp.ObjLoadF32:
                case IrOp.ObjLoadF64:
                case IrOp.ObjLoadObj:
                case IrOp.ObjStoreU8:
                case IrOp.ObjStoreU16:
                case IrOp.ObjStoreI32:
                case IrOp.ObjStoreI64:
                case IrOp.ObjStoreF32:
                case IrOp.ObjStoreF64:
                case IrOp.ObjStoreObj:
                case IrOp.ObjSliceWindow:
                case IrOp.ObjLoadTypeToken:
                case IrOp.CheckExactType:
                case IrOp.GuardTypeToken:
                case IrOp.ProfileTypeToken:
                case IrOp.DataLen:
                case IrOp.DataLoadU8:
                case IrOp.DataLoadU16:
                case IrOp.DataLoadF32:
                case IrOp.DataLoadI64:
                case IrOp.MatchBytes:
                case IrOp.CopyDataToBuf:
                case IrOp.FindCharU16:
                case IrOp.FindCharRangeU16:
                case IrOp.FindCharBitmapU16:
                case IrOp.SkipCharRangeU16:
                case IrOp.SkipCharBitmapU16:
                case IrOp.FindByteU8:
                case IrOp.CheckFuel:
                case IrOp.Trap:
                case IrOp.CallLocal:
                case IrOp.TailCallLocal:
                case IrOp.CallHelper:
                    return DirectAbiKind.None;

                case IrOp.Label:
                    MarkLabelSeen(ref seen, ins.Src0, labelCount);
                    break;

                // Control flow: only strictly-forward DAG edges allowed (provably finite execution!)
                case IrOp.Jump:
                    if (IsBackwardOrInvalid(seen, ins.Src0, labelCount))
                        return DirectAbiKind.None;
                    break;

                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                    if (IsBackwardOrInvalid(seen, ins.Src1, labelCount))
                        return DirectAbiKind.None;
                    break;

                case IrOp.Switch:
                {
                    var tbl = fn.SwitchTables[ins.Aux];
                    if (IsBackwardOrInvalid(seen, tbl.DefaultLabel, labelCount))
                        return DirectAbiKind.None;
                    foreach (int target in tbl.TargetLabels)
                    {
                        if (IsBackwardOrInvalid(seen, target, labelCount))
                            return DirectAbiKind.None;
                    }
                    break;
                }

                case IrOp.FloorF64:
                case IrOp.CeilF64:
                case IrOp.FloorF32:
                case IrOp.CeilF32:
                    if (!hasHardwareFloorCeil)
                    {
                        var checkOp = ins.Op is IrOp.FloorF32 ? IrOp.FloorF64 : (ins.Op is IrOp.CeilF32 ? IrOp.CeilF64 : ins.Op);
                        if (!allowAllTranscendentals && !NativeMathTable.IsNativeLibm(checkOp))
                            return DirectAbiKind.None;
                        hasLibmCalls = true;
                    }
                    break;

                case IrOp.FmaF64:
                case IrOp.FmaF32:
                    if (!hasHardwareFma)
                    {
                        if (!allowAllTranscendentals)
                            return DirectAbiKind.None;
                        hasLibmCalls = true;
                    }
                    break;

                case IrOp.SinF64:
                case IrOp.CosF64:
                case IrOp.TanF64:
                case IrOp.AsinF64:
                case IrOp.AcosF64:
                case IrOp.AtanF64:
                case IrOp.SinhF64:
                case IrOp.CoshF64:
                case IrOp.TanhF64:
                case IrOp.ExpF64:
                case IrOp.LogF64:
                case IrOp.Log10F64:
                case IrOp.Log2F64:
                case IrOp.PowF64:
                case IrOp.Atan2F64:
                    if (!allowAllTranscendentals && !NativeMathTable.IsNativeLibm(ins.Op))
                        return DirectAbiKind.None;
                    hasLibmCalls = true;
                    break;
            }
        }

        bool allF64 = true;
        bool allF32 = true;
        for (int i = 0; i < parms.Length; i++)
        {
            if (parms[i] != IrType.F64) allF64 = false;
            if (parms[i] != IrType.F32) allF32 = false;
        }

        var ret = fn.Signature.ReturnType;
        if (ret == IrType.F64 && allF64)
            return DirectAbiKind.F64;
        if (ret == IrType.I32 && parms.Length > 0 && allF64)
            return DirectAbiKind.F64Predicate;
        if (ret == IrType.F32 && allF32)
            return DirectAbiKind.F32;

        return DirectAbiKind.Scalar64;
    }

    /// <summary>
    /// Determines whether <paramref name="fn"/> specifically uses <see cref="DirectAbiKind.F64"/>.
    /// </summary>
    public static bool CanUseDirectF64Abi(
        IrFunction fn,
        bool hasHardwareFloorCeil,
        out bool hasLibmCalls,
        bool allowAllTranscendentals = false,
        bool hasHardwareFma = true)
        => Analyze(fn, hasHardwareFloorCeil, out hasLibmCalls, allowAllTranscendentals, hasHardwareFma) == DirectAbiKind.F64;

    /// <summary>
    /// Determines whether <paramref name="fn"/> is a short, provably-acyclic leaf suitable for
    /// <c>[SuppressGCTransition]</c> on the standard <c>(NativeExecContext*, long, long, long, long) -&gt; long</c> ABI.
    /// </summary>
    public static bool IsPureAcyclicLeaf(IrFunction fn, bool hasHardwareFloorCeil, bool hasHardwareFma = true)
    {
        var instrs = fn.Instructions;
        int labelCount = fn.LabelCount;
        Span<ulong> seen = labelCount > 0 && labelCount <= 256 ? stackalloc ulong[4] : default;

        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.CallHelper:
                case IrOp.CallLocal:
                case IrOp.TailCallLocal:
                case IrOp.MatchBytes:
                case IrOp.CopyDataToBuf:
                case IrOp.FindCharU16:
                case IrOp.FindCharRangeU16:
                case IrOp.FindCharBitmapU16:
                case IrOp.SkipCharRangeU16:
                case IrOp.SkipCharBitmapU16:
                case IrOp.FindByteU8:
                case IrOp.ObjStoreObj:
                case IrOp.WindowStoreObj:
                    return false;

                case IrOp.Label:
                    MarkLabelSeen(ref seen, ins.Src0, labelCount);
                    break;

                case IrOp.Jump:
                    if (IsBackwardOrInvalid(seen, ins.Src0, labelCount))
                        return false;
                    break;

                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                case IrOp.GuardTypeToken:
                    if (IsBackwardOrInvalid(seen, ins.Src1, labelCount))
                        return false;
                    break;

                case IrOp.Switch:
                {
                    var tbl = fn.SwitchTables[ins.Aux];
                    if (IsBackwardOrInvalid(seen, tbl.DefaultLabel, labelCount))
                        return false;
                    foreach (int target in tbl.TargetLabels)
                    {
                        if (IsBackwardOrInvalid(seen, target, labelCount))
                            return false;
                    }
                    break;
                }

                case IrOp.FloorF64:
                case IrOp.CeilF64:
                case IrOp.FloorF32:
                case IrOp.CeilF32:
                    if (!hasHardwareFloorCeil)
                        return false;
                    break;

                case IrOp.FmaF64:
                case IrOp.FmaF32:
                    if (!hasHardwareFma)
                        return false;
                    break;

                case IrOp.SinF64:
                case IrOp.CosF64:
                case IrOp.TanF64:
                case IrOp.AsinF64:
                case IrOp.AcosF64:
                case IrOp.AtanF64:
                case IrOp.SinhF64:
                case IrOp.CoshF64:
                case IrOp.TanhF64:
                case IrOp.ExpF64:
                case IrOp.LogF64:
                case IrOp.Log10F64:
                case IrOp.Log2F64:
                case IrOp.PowF64:
                case IrOp.Atan2F64:
                    if (!NativeMathTable.IsNativeLibm(ins.Op))
                        return false;
                    break;
            }
        }

        return true;
    }

    /// <summary>
    /// Computes which functions in <paramref name="module"/> are targeted by at least one
    /// <see cref="IrOp.CallLocal"/> or <see cref="IrOp.TailCallLocal"/> instruction across the module.
    /// </summary>
    public static bool[] FindCallLocalTargets(IrModule module)
    {
        var targets = new bool[module.Functions.Length];
        for (int f = 0; f < module.Functions.Length; f++)
        {
            var instrs = module.Functions[f].Instructions;
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op is IrOp.CallLocal or IrOp.TailCallLocal)
                    targets[instrs[i].Aux] = true;
            }
        }
        return targets;
    }

    /// <summary>
    /// Fast single-pass check determining whether <paramref name="fn"/> contains at least one backward-edge loop
    /// or self-recursive call (used by tiered compilation to select <see cref="TieringOptions.LoopInitialTier"/>).
    /// </summary>
    public static bool HasBackwardLoopOrSelfTailCall(IrFunction fn)
    {
        var instrs = fn.Instructions;
        int labelCount = fn.LabelCount;
        Span<ulong> seen = labelCount > 0 && labelCount <= 256 ? stackalloc ulong[4] : default;
        if (!seen.IsEmpty) seen.Clear();

        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.Label:
                    if (labelCount > 256)
                        return true; // conservative for very large CFGs
                    MarkLabelSeen(ref seen, ins.Src0, labelCount);
                    break;
                case IrOp.Jump:
                    if (IsBackwardOrInvalid(seen, ins.Src0, labelCount))
                        return true;
                    break;
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                case IrOp.GuardTypeToken:
                    if (IsBackwardOrInvalid(seen, ins.Src1, labelCount))
                        return true;
                    break;
                case IrOp.Switch:
                {
                    var tbl = fn.SwitchTables[ins.Aux];
                    if (IsBackwardOrInvalid(seen, tbl.DefaultLabel, labelCount))
                        return true;
                    for (int t = 0; t < tbl.TargetLabels.Length; t++)
                    {
                        if (IsBackwardOrInvalid(seen, tbl.TargetLabels[t], labelCount))
                            return true;
                    }
                    break;
                }
                case IrOp.CallLocal:
                case IrOp.TailCallLocal:
                    if (ins.Aux == fn.Id)
                        return true;
                    break;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsObjPtrOp(IrOp op)
        => op is IrOp.ConstNullObj or IrOp.EqObj or IrOp.NeObj or IrOp.SelectObj
            or IrOp.CheckNotNull
            or IrOp.ObjLoadTypeToken or IrOp.CheckExactType or IrOp.GuardTypeToken or IrOp.ProfileTypeToken
            or IrOp.ObjLoadU8 or IrOp.ObjLoadU16 or IrOp.ObjLoadI32 or IrOp.ObjLoadI64
            or IrOp.ObjLoadF32 or IrOp.ObjLoadF64 or IrOp.ObjLoadObj
            or IrOp.ObjStoreU8 or IrOp.ObjStoreU16 or IrOp.ObjStoreI32 or IrOp.ObjStoreI64
            or IrOp.ObjStoreF32 or IrOp.ObjStoreF64 or IrOp.ObjStoreObj
            or IrOp.ObjSliceWindow or IrOp.WindowLoadObj or IrOp.WindowStoreObj;

    private static bool HasObjPtrSignatureOrLocals(IrFunction fn)
    {
        if (fn.Signature.ReturnType == IrType.ObjPtr) return true;
        var parms = fn.Signature.Parameters;
        for (int i = 0; i < parms.Length; i++)
            if (parms[i] == IrType.ObjPtr) return true;
        var locs = fn.Locals;
        for (int i = 0; i < locs.Length; i++)
            if (locs[i] == IrType.ObjPtr) return true;
        return false;
    }

    /// <summary>
    /// Ultra-fast single-pass conservative variant of <see cref="AnalyzeCallFlags"/> for <see cref="OptimizationLevel.O0"/>:
    /// skips basic-block partitioning and 3-color fuel-cycle DFS while preserving all safety invariants.
    /// </summary>
    public static FunctionCallFlags[] AnalyzeCallFlagsFast(
        IrModule module,
        bool hasNativeCodeBlock,
        bool hasHardwareFloorCeil,
        bool hasHardwareFma,
        bool usingNativeScanStubs)
    {
        int fnCount = module.Functions.Length;
        var result = new FunctionCallFlags[fnCount];
        if (fnCount == 0)
            return result;

        Span<bool> isCallLocalTarget = fnCount <= 64 ? stackalloc bool[fnCount] : new bool[fnCount];
        Span<bool> hasCrossCall = fnCount <= 64 ? stackalloc bool[fnCount] : new bool[fnCount];
        isCallLocalTarget.Clear();
        hasCrossCall.Clear();

        bool moduleAnyManaged = !hasNativeCodeBlock;
        bool moduleAnyScan = false;
        bool moduleAnyObj = false;

        for (int f = 0; f < fnCount; f++)
        {
            var fn = module.Functions[f];
            var instrs = fn.Instructions;
            bool noManaged = hasNativeCodeBlock;
            bool usesScan = false;
            bool usesObj = HasObjPtrSignatureOrLocals(fn);
            bool extraArgs = false;
            bool needsRec = false;
            bool hasControlFlowOrCall = fn.LabelCount > 0;

            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (IsObjPtrOp(ins.Op))
                    usesObj = true;

                switch (ins.Op)
                {
                    case IrOp.Arg:
                        if (ins.Src0 >= 4) extraArgs = true;
                        break;
                    case IrOp.CallHelper:
                        noManaged = false;
                        break;
                    case IrOp.CallLocal:
                        needsRec = true;
                        hasControlFlowOrCall = true;
                        hasCrossCall[f] = true;
                        isCallLocalTarget[ins.Aux] = true;
                        break;
                    case IrOp.TailCallLocal:
                        hasControlFlowOrCall = true;
                        isCallLocalTarget[ins.Aux] = true;
                        if (ins.Aux != f)
                        {
                            needsRec = true;
                            hasCrossCall[f] = true;
                        }
                        break;
                    case IrOp.MatchBytes:
                    case IrOp.CopyDataToBuf:
                    case IrOp.FindCharU16:
                    case IrOp.FindCharRangeU16:
                    case IrOp.FindCharBitmapU16:
                    case IrOp.SkipCharRangeU16:
                    case IrOp.SkipCharBitmapU16:
                    case IrOp.FindByteU8:
                        usesScan = true;
                        if (!usingNativeScanStubs) noManaged = false;
                        break;
                    case IrOp.FloorF64:
                    case IrOp.CeilF64:
                    case IrOp.FloorF32:
                    case IrOp.CeilF32:
                        if (!hasHardwareFloorCeil) noManaged = false;
                        break;
                    case IrOp.FmaF64:
                    case IrOp.FmaF32:
                        if (!hasHardwareFma && !NativeMathTable.IsNativeLibm(ins.Op))
                            noManaged = false;
                        break;
                    case IrOp.SinF64:
                    case IrOp.CosF64:
                    case IrOp.TanF64:
                    case IrOp.AsinF64:
                    case IrOp.AcosF64:
                    case IrOp.AtanF64:
                    case IrOp.SinhF64:
                    case IrOp.CoshF64:
                    case IrOp.TanhF64:
                    case IrOp.ExpF64:
                    case IrOp.LogF64:
                    case IrOp.Log10F64:
                    case IrOp.Log2F64:
                    case IrOp.PowF64:
                    case IrOp.Atan2F64:
                        if (!NativeMathTable.IsNativeLibm(ins.Op))
                            noManaged = false;
                        break;
                }
            }

            if (!noManaged) moduleAnyManaged = true;
            if (usesScan) moduleAnyScan = true;
            if (usesObj) moduleAnyObj = true;

            FunctionCallFlags flags = FunctionCallFlags.None;
            if (!hasControlFlowOrCall && noManaged && !usesScan)
                flags |= FunctionCallFlags.PureAcyclicLeaf;
            if (noManaged)
                flags |= FunctionCallFlags.NoManagedCallbacks;
            if (!hasControlFlowOrCall)
                flags |= FunctionCallFlags.FuelBounded;
            else
                flags |= FunctionCallFlags.HasCycles;
            if (usesScan)
                flags |= FunctionCallFlags.UsesScanIntrinsics;
            if (extraArgs)
                flags |= FunctionCallFlags.UsesExtraArgs;
            if (needsRec)
                flags |= FunctionCallFlags.NeedsRecursionGuard;
            if (usesObj)
                flags |= FunctionCallFlags.RequiresCooperativeGc;
            result[f] = flags;
        }

        // Apply cross-function conservative flags in one O(fnCount) pass
        for (int f = 0; f < fnCount; f++)
        {
            if (isCallLocalTarget[f])
                result[f] |= FunctionCallFlags.NeedsRecursionGuard;
            if (hasCrossCall[f])
            {
                if (moduleAnyManaged) result[f] &= ~FunctionCallFlags.NoManagedCallbacks;
                if (moduleAnyScan) result[f] |= FunctionCallFlags.UsesScanIntrinsics;
                if (moduleAnyObj) result[f] |= FunctionCallFlags.RequiresCooperativeGc;
            }
        }

        return result;
    }

    /// <summary>
    /// Computes per-function <see cref="FunctionCallFlags"/> used by <see cref="CompiledModule"/> for safe
    /// <c>[SuppressGCTransition]</c> dispatch, bounded-fuel auto-suppression, and lean <see cref="NativeExecContext"/> setup.
    /// </summary>
    public static FunctionCallFlags[] AnalyzeCallFlags(
        IrModule module,
        bool hasNativeCodeBlock,
        bool hasHardwareFloorCeil,
        bool hasHardwareFma,
        bool usingNativeScanStubs,
        int[]? directOffsets,
        nint[]? wasmDirectPtrs)
    {
        int fnCount = module.Functions.Length;
        var result = new FunctionCallFlags[fnCount];
        if (fnCount == 0)
            return result;

        var localNoManaged = new bool[fnCount];
        var localUsesScan = new bool[fnCount];
        var localUsesObj = new bool[fnCount];
        var localIntraCycles = new bool[fnCount];
        var localIntraFuelBounded = new bool[fnCount];
        var entryChecksFuel = new bool[fnCount];
        var usesExtraArgs = new bool[fnCount];
        var hasCallLocal = new bool[fnCount];
        var hasCrossTailCall = new bool[fnCount];
        var isCallLocalTarget = new bool[fnCount];
        var hasSelfCall = new bool[fnCount];
        List<(int Target, bool ConsumesFuel)>[]? callEdges = null;

        Span<int> labelPosStack = stackalloc int[128];

        for (int f = 0; f < fnCount; f++)
        {
            var fn = module.Functions[f];
            var instrs = fn.Instructions;
            bool noManaged = hasNativeCodeBlock;
            bool usesScan = false;
            bool usesObj = HasObjPtrSignatureOrLocals(fn);
            bool extraArgs = false;
            bool selfTailZeroFuel = false;
            bool selfTailAny = false;
            bool hasBackwardBranch = false;

            int labelCount = fn.LabelCount;
            Span<int> labelPos = labelCount <= labelPosStack.Length ? labelPosStack.Slice(0, labelCount) : new int[labelCount];
            labelPos.Fill(-1);
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op == IrOp.Label && (uint)instrs[i].Src0 < (uint)labelCount)
                    labelPos[instrs[i].Src0] = i;
            }

            bool inEntryBlock = true;
            bool entryFuel = false;

            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (IsObjPtrOp(ins.Op))
                    usesObj = true;

                switch (ins.Op)
                {
                    case IrOp.Arg:
                        if (ins.Src0 >= 4) extraArgs = true;
                        break;

                    case IrOp.CheckFuel:
                        if (inEntryBlock) entryFuel = true;
                        break;

                    case IrOp.CallHelper:
                        // Conservative: even unmanaged helpers may point to [UnmanagedCallersOnly] managed callbacks.
                        noManaged = false;
                        break;

                    case IrOp.CallLocal:
                        hasCallLocal[f] = true;
                        isCallLocalTarget[ins.Aux] = true;
                        if (ins.Aux == f) hasSelfCall[f] = true;
                        callEdges ??= new List<(int, bool)>[fnCount];
                        (callEdges[f] ??= new List<(int, bool)>(2)).Add((ins.Aux, false));
                        break;

                    case IrOp.TailCallLocal:
                        isCallLocalTarget[ins.Aux] = true;
                        if (ins.Aux == f)
                        {
                            selfTailAny = true;
                            if (ins.Imm <= 0) selfTailZeroFuel = true;
                        }
                        else
                        {
                            hasCrossTailCall[f] = true;
                            callEdges ??= new List<(int, bool)>[fnCount];
                            (callEdges[f] ??= new List<(int, bool)>(2)).Add((ins.Aux, ins.Imm > 0));
                        }
                        break;

                    case IrOp.MatchBytes:
                    case IrOp.CopyDataToBuf:
                    case IrOp.FindCharU16:
                    case IrOp.FindCharRangeU16:
                    case IrOp.FindCharBitmapU16:
                    case IrOp.SkipCharRangeU16:
                    case IrOp.SkipCharBitmapU16:
                    case IrOp.FindByteU8:
                        usesScan = true;
                        if (!usingNativeScanStubs) noManaged = false;
                        break;

                    case IrOp.FloorF64:
                    case IrOp.CeilF64:
                    case IrOp.FloorF32:
                    case IrOp.CeilF32:
                        if (!hasHardwareFloorCeil) noManaged = false;
                        break;

                    case IrOp.FmaF64:
                    case IrOp.FmaF32:
                        if (!hasHardwareFma && !NativeMathTable.IsNativeLibm(ins.Op))
                            noManaged = false;
                        break;

                    case IrOp.SinF64:
                    case IrOp.CosF64:
                    case IrOp.TanF64:
                    case IrOp.AsinF64:
                    case IrOp.AcosF64:
                    case IrOp.AtanF64:
                    case IrOp.SinhF64:
                    case IrOp.CoshF64:
                    case IrOp.TanhF64:
                    case IrOp.ExpF64:
                    case IrOp.LogF64:
                    case IrOp.Log10F64:
                    case IrOp.Log2F64:
                    case IrOp.PowF64:
                    case IrOp.Atan2F64:
                        if (!NativeMathTable.IsNativeLibm(ins.Op))
                            noManaged = false;
                        break;

                    case IrOp.Jump:
                        if ((uint)ins.Src0 >= (uint)labelCount || labelPos[ins.Src0] <= i)
                            hasBackwardBranch = true;
                        break;

                    case IrOp.BranchIfTrue:
                    case IrOp.BranchIfFalse:
                    case IrOp.GuardTypeToken:
                        if ((uint)ins.Src1 >= (uint)labelCount || labelPos[ins.Src1] <= i)
                            hasBackwardBranch = true;
                        break;

                    case IrOp.Switch:
                    {
                        var tbl = fn.SwitchTables[ins.Aux];
                        if ((uint)tbl.DefaultLabel >= (uint)labelCount || labelPos[tbl.DefaultLabel] <= i)
                            hasBackwardBranch = true;
                        for (int t = 0; t < tbl.TargetLabels.Length; t++)
                        {
                            int tl = tbl.TargetLabels[t];
                            if ((uint)tl >= (uint)labelCount || labelPos[tl] <= i)
                                hasBackwardBranch = true;
                        }
                        break;
                    }
                }

                if (inEntryBlock && ins.Op is IrOp.Label or IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse
                    or IrOp.GuardTypeToken or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal)
                {
                    inEntryBlock = false;
                }
            }

            localNoManaged[f] = noManaged;
            localUsesScan[f] = usesScan;
            localUsesObj[f] = usesObj;
            usesExtraArgs[f] = extraArgs;
            entryChecksFuel[f] = entryFuel;

            bool intraCycles = hasBackwardBranch || selfTailAny;
            localIntraCycles[f] = intraCycles;
            if (!hasBackwardBranch && !selfTailZeroFuel)
            {
                localIntraFuelBounded[f] = true;
            }
            else
            {
                localIntraFuelBounded[f] = AreIntraCyclesFuelBounded(fn, labelPos);
            }
        }

        // Propagate transitively across inter-function call edges
        Span<byte> reachable = fnCount <= 64 ? stackalloc byte[fnCount] : new byte[fnCount];
        Span<byte> visit = fnCount <= 64 ? stackalloc byte[fnCount] : new byte[fnCount];
        Span<int> stack = fnCount <= 64 ? stackalloc int[fnCount] : new int[fnCount];

        for (int f = 0; f < fnCount; f++)
        {
            bool pureLeaf = (directOffsets is not null && directOffsets[f] >= 0)
                || (wasmDirectPtrs is not null && wasmDirectPtrs[f] != 0)
                || IsPureAcyclicLeaf(module.Functions[f], hasHardwareFloorCeil, hasHardwareFma);

            bool noManaged = localNoManaged[f];
            bool usesScan = localUsesScan[f];
            bool usesObj = localUsesObj[f];
            bool hasCycles = localIntraCycles[f] || hasSelfCall[f];
            bool fuelBounded = localIntraFuelBounded[f] && (!hasSelfCall[f] || entryChecksFuel[f]);

            if (callEdges is not null && callEdges[f] is not null)
            {
                // Reachability check for noManaged / usesScan / usesObj / intraCycles
                reachable.Clear();
                int sp = 0;
                reachable[f] = 1;
                stack[sp++] = f;
                while (sp > 0)
                {
                    int u = stack[--sp];
                    var edges = callEdges[u];
                    if (edges is null) continue;
                    for (int e = 0; e < edges.Count; e++)
                    {
                        int v = edges[e].Target;
                        if (reachable[v] == 0)
                        {
                            reachable[v] = 1;
                            stack[sp++] = v;
                            if (!localNoManaged[v]) noManaged = false;
                            if (localUsesScan[v]) usesScan = true;
                            if (localUsesObj[v]) usesObj = true;
                            if (localIntraCycles[v]) hasCycles = true;
                            if (!localIntraFuelBounded[v]) fuelBounded = false;
                        }
                    }
                }

                // Detect any inter-function call cycle among all reachable functions (with and without fuel cuts)
                if (!hasCycles)
                {
                    visit.Clear();
                    for (int r = 0; r < fnCount && !hasCycles; r++)
                    {
                        if (reachable[r] != 0 && visit[r] == 0 && HasCallGraphCycle(r, callEdges, entryChecksFuel, cutFuel: false, visit))
                            hasCycles = true;
                    }
                }
                if (fuelBounded)
                {
                    visit.Clear();
                    for (int r = 0; r < fnCount && fuelBounded; r++)
                    {
                        if (reachable[r] != 0 && visit[r] == 0 && HasCallGraphCycle(r, callEdges, entryChecksFuel, cutFuel: true, visit))
                            fuelBounded = false;
                    }
                }
            }

            FunctionCallFlags flags = FunctionCallFlags.None;
            if (pureLeaf) flags |= FunctionCallFlags.PureAcyclicLeaf;
            if (noManaged) flags |= FunctionCallFlags.NoManagedCallbacks;
            if (fuelBounded) flags |= FunctionCallFlags.FuelBounded;
            if (hasCycles) flags |= FunctionCallFlags.HasCycles;
            if (usesScan) flags |= FunctionCallFlags.UsesScanIntrinsics;
            if (usesExtraArgs[f]) flags |= FunctionCallFlags.UsesExtraArgs;
            if (hasCallLocal[f] || hasCrossTailCall[f] || isCallLocalTarget[f]) flags |= FunctionCallFlags.NeedsRecursionGuard;
            if (usesObj) flags |= FunctionCallFlags.RequiresCooperativeGc;
            result[f] = flags;
        }

        return result;
    }

    private static bool HasCallGraphCycle(
        int u,
        List<(int Target, bool ConsumesFuel)>[] callEdges,
        bool[] entryChecksFuel,
        bool cutFuel,
        Span<byte> color)
    {
        if (cutFuel && entryChecksFuel[u])
            return false;
        color[u] = 1; // visiting
        var edges = callEdges[u];
        if (edges is not null)
        {
            for (int i = 0; i < edges.Count; i++)
            {
                if (cutFuel && edges[i].ConsumesFuel)
                    continue;
                int v = edges[i].Target;
                if (color[v] == 1)
                    return true;
                if (color[v] == 0 && HasCallGraphCycle(v, callEdges, entryChecksFuel, cutFuel, color))
                    return true;
            }
        }
        color[u] = 2; // done
        return false;
    }

    /// <summary>
    /// Proves that every intra-function cycle (including zero-fuel self-tail-calls) passes through at least one
    /// <see cref="IrOp.CheckFuel"/> instruction by checking that cutting all fuel-checking basic blocks leaves a DAG.
    /// </summary>
    private static bool AreIntraCyclesFuelBounded(IrFunction fn, ReadOnlySpan<int> labelPos)
    {
        var instrs = fn.Instructions;
        int n = instrs.Length;
        if (n == 0) return true;

        // Partition into basic blocks
        Span<int> instrToBlock = n <= 256 ? stackalloc int[n] : new int[n];
        int blockCount = 1;
        instrToBlock[0] = 0;
        for (int i = 1; i < n; i++)
        {
            var prevOp = instrs[i - 1].Op;
            bool prevTerm = prevOp is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken
                or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal;
            if (instrs[i].Op == IrOp.Label || prevTerm)
                blockCount++;
            instrToBlock[i] = blockCount - 1;
        }

        Span<int> blockEnd = blockCount <= 128 ? stackalloc int[blockCount] : new int[blockCount];
        Span<bool> blockHasFuel = blockCount <= 128 ? stackalloc bool[blockCount] : new bool[blockCount];
        blockHasFuel.Clear();
        for (int i = 0; i < n; i++)
        {
            int b = instrToBlock[i];
            blockEnd[b] = i;
            if (instrs[i].Op == IrOp.CheckFuel)
                blockHasFuel[b] = true;
        }

        // Iterative 3-color DFS on the fuel-cut CFG (0 = unvisited, 1 = visiting, 2 = done)
        Span<byte> color = blockCount <= 128 ? stackalloc byte[blockCount] : new byte[blockCount];
        color.Clear();
        Span<int> nodeStack = blockCount <= 128 ? stackalloc int[blockCount] : new int[blockCount];
        Span<int> edgeIdxStack = blockCount <= 128 ? stackalloc int[blockCount] : new int[blockCount];

        for (int start = 0; start < blockCount; start++)
        {
            if (color[start] != 0 || blockHasFuel[start])
                continue;

            int sp = 0;
            color[start] = 1;
            nodeStack[sp] = start;
            edgeIdxStack[sp] = 0;
            sp++;

            while (sp > 0)
            {
                int b = nodeStack[sp - 1];
                int edgeIdx = edgeIdxStack[sp - 1];
                ref readonly var term = ref instrs[blockEnd[b]];

                int nextTarget = -1;
                switch (term.Op)
                {
                    case IrOp.Return:
                    case IrOp.Trap:
                        break;
                    case IrOp.TailCallLocal:
                        if (edgeIdx == 0 && term.Aux == fn.Id && term.Imm <= 0)
                            nextTarget = 0;
                        break;
                    case IrOp.Jump:
                        if (edgeIdx == 0 && (uint)term.Src0 < (uint)labelPos.Length && labelPos[term.Src0] >= 0)
                            nextTarget = instrToBlock[labelPos[term.Src0]];
                        break;
                    case IrOp.BranchIfTrue:
                    case IrOp.BranchIfFalse:
                    case IrOp.GuardTypeToken:
                        if (edgeIdx == 0)
                        {
                            if (b + 1 < blockCount) nextTarget = b + 1;
                            else if ((uint)term.Src1 < (uint)labelPos.Length && labelPos[term.Src1] >= 0)
                            {
                                edgeIdxStack[sp - 1] = 1;
                                nextTarget = instrToBlock[labelPos[term.Src1]];
                            }
                        }
                        else if (edgeIdx == 1 && (uint)term.Src1 < (uint)labelPos.Length && labelPos[term.Src1] >= 0)
                        {
                            nextTarget = instrToBlock[labelPos[term.Src1]];
                        }
                        break;
                    case IrOp.Switch:
                    {
                        var tbl = fn.SwitchTables[term.Aux];
                        if (edgeIdx == 0)
                        {
                            if ((uint)tbl.DefaultLabel < (uint)labelPos.Length && labelPos[tbl.DefaultLabel] >= 0)
                                nextTarget = instrToBlock[labelPos[tbl.DefaultLabel]];
                        }
                        else if (edgeIdx - 1 < tbl.TargetLabels.Length)
                        {
                            int tl = tbl.TargetLabels[edgeIdx - 1];
                            if ((uint)tl < (uint)labelPos.Length && labelPos[tl] >= 0)
                                nextTarget = instrToBlock[labelPos[tl]];
                        }
                        break;
                    }
                    default:
                        if (edgeIdx == 0 && b + 1 < blockCount)
                            nextTarget = b + 1;
                        break;
                }

                if (nextTarget < 0)
                {
                    color[b] = 2;
                    sp--;
                    continue;
                }

                edgeIdxStack[sp - 1]++;
                if (blockHasFuel[nextTarget])
                    continue;
                if (color[nextTarget] == 1)
                    return false; // Found a fuel-free cycle!
                if (color[nextTarget] == 0)
                {
                    color[nextTarget] = 1;
                    nodeStack[sp] = nextTarget;
                    edgeIdxStack[sp] = 0;
                    sp++;
                }
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkLabelSeen(ref Span<ulong> seen, int labelId, int labelCount)
    {
        if (!seen.IsEmpty && (uint)labelId < (uint)labelCount)
            seen[labelId >> 6] |= 1UL << (labelId & 63);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBackwardOrInvalid(ReadOnlySpan<ulong> seen, int labelId, int labelCount)
    {
        if ((uint)labelId >= (uint)labelCount)
            return true;
        if (seen.IsEmpty)
            return true; // >256 labels fallback: conservatively disallow
        return (seen[labelId >> 6] & (1UL << (labelId & 63))) != 0;
    }
}

/// <summary>
/// Per-function static execution properties computed once at <see cref="CompiledModule"/> construction time.
/// </summary>
[Flags]
internal enum FunctionCallFlags : byte
{
    None = 0,
    /// <summary>Strictly-forward acyclic leaf with no scan intrinsics or managed callbacks.</summary>
    PureAcyclicLeaf = 1 << 0,
    /// <summary>Transitively guaranteed never to invoke any managed host helper or managed runtime fallback on native JIT.</summary>
    NoManagedCallbacks = 1 << 1,
    /// <summary>Every intra-function and inter-function cycle consumes at least one unit of fuel.</summary>
    FuelBounded = 1 << 2,
    /// <summary>Contains at least one backward branch or call cycle.</summary>
    HasCycles = 1 << 3,
    /// <summary>Transitively invokes at least one native SIMD scan/copy intrinsic.</summary>
    UsesScanIntrinsics = 1 << 4,
    /// <summary>Reads at least one parameter at index &gt;= 4 from <c>NativeExecContext.ExtraArg4..7</c>.</summary>
    UsesExtraArgs = 1 << 5,
    /// <summary>Reads/writes <c>NativeExecContext.RecursionDepth</c> and <c>MaxRecursionDepth</c>.</summary>
    NeedsRecursionGuard = 1 << 6,
    /// <summary>Transitively accesses managed object pointers (<see cref="IrType.ObjPtr"/>) and must execute in cooperative no-GC mode on native JIT.</summary>
    RequiresCooperativeGc = 1 << 7,
}
