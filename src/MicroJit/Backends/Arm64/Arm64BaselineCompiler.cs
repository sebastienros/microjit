using System.Numerics;
using System.Runtime.InteropServices;
using MicroJit.Backends.X64;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Backends.Arm64;

/// <summary>
/// Single-pass Winch-style ARM64 (AArch64) baseline JIT compiler targeting AAPCS64 (Linux, macOS, Windows ARM64).
/// - Pins loop-depth-weighted hot integer and F32/F64 locals in callee-saved (X22..X25, D8..D15) and leaf (D16..D23) registers.
/// - Performs constant folding, Lemire/Granlund 64-bit reciprocal-multiply division strength reduction, and fused compare-and-branch.
/// - Hoists dominating buffer existence and writability checks while preserving exact trap ordering.
/// - Supports up to 8 parameters, zero-stack-growth TailCallLocal, F32, Select, FMA, bit-ops, and direct unmanaged C-ABI helpers.
/// </summary>
internal static class Arm64BaselineCompiler
{
    // Pinned callee-saved runtime register (X20/X21 freed for hot0 cached buffer length/base pointer)
    private const Arm64Reg RegCtx = Arm64Reg.X19;
    private const int MaxCachedBuffers = 4;

    // Dedicated ALU scratch registers (caller-saved)
    private const Arm64Reg Tmp0 = Arm64Reg.X9;
    private const Arm64Reg Tmp1 = Arm64Reg.X10;
    private const Arm64Reg Tmp2 = Arm64Reg.X11;
    private const Arm64Reg Tmp3 = Arm64Reg.X12;
    private const Arm64Reg Tmp4 = Arm64Reg.X13;
    private const Arm64Reg TmpAddr = Arm64Reg.X14;

    // Dedicated FP scratch registers (caller-saved, disjoint from D2..D7 cache and D8..D23 pinned locals)
    private const Arm64FpReg FpTmp0 = Arm64FpReg.D0;
    private const Arm64FpReg FpTmp1 = Arm64FpReg.D1;
    private const Arm64FpReg FpTmp2 = Arm64FpReg.D31;

    // Value cache registers (subset not claimed by pinned locals or hot1 cached buffer)
    private static readonly Arm64Reg[] AllAllocatableGprs = [Arm64Reg.X22, Arm64Reg.X23, Arm64Reg.X24, Arm64Reg.X25, Arm64Reg.X26, Arm64Reg.X27, Arm64Reg.X28];
    private static readonly Arm64FpReg[] AllAllocatableFps = [Arm64FpReg.D2, Arm64FpReg.D3, Arm64FpReg.D4, Arm64FpReg.D5, Arm64FpReg.D6, Arm64FpReg.D7];

    private enum ValKind : byte { None, ConstI32, ConstI64, ConstF32, ConstF64, Gpr, FixedGpr, Fp, FixedFp, Stack }
    private enum LocalHomeKind : byte { Stack, PinnedGpr, PinnedFp }

    private struct LocalHome
    {
        public LocalHomeKind Kind;
        public byte Reg;
        public int SpOffset;
    }

    private struct ValState
    {
        public ValKind Kind;
        public byte Reg;
        public sbyte Slot;
        public byte GlobalRegPlusOne; // 0 = none, otherwise global LSRA physical reg + 1
        public bool MustHome;
        public int SpOffset; // Positive offset from SP (since SP is fixed throughout function body)
        public int RemainingUses;
        public long ConstVal;
    }

    private struct LiveInterval
    {
        public int ValId;
        public int Start;
        public int End;
        public long Weight;
        public bool CrossesCall;
        public sbyte AssignedReg;
    }

    private struct BufLenInfo
    {
        public int BufIdPlusOne; // 0 = none, otherwise bufId + 1
        public byte Shift;       // 0..3: represents (ByteLength >>> Shift) - SubConst
        public int SubConst;     // 0..0x3FFF_FFFF
    }

    private struct ShlConstInfo
    {
        public int IdxVal;
        public byte Shift;       // 0 = none, otherwise 1..3
    }

    private struct BoundedValEntry
    {
        public int ValId;
        public int BufId;
        public byte Shift;
        public int MaxValidBytes;
        public bool NeedsNonNegCheck;
    }

    private struct CheckedDynEntry
    {
        public int BufId;
        public int OffsetValId;
        public int Width;
    }

    private static bool TryDecodeBufBound(
        IrOp cmpOp,
        int src0,
        int src1,
        bool branchIfTrue,
        ReadOnlySpan<BufLenInfo> bufLenInfo,
        out int valId,
        out int bufId,
        out byte shift,
        out int subConst,
        out bool isStrictLt,
        out bool isUnsigned)
    {
        valId = -1;
        bufId = -1;
        shift = 0;
        subConst = 0;
        isStrictLt = false;
        isUnsigned = false;

        IrOp fallOp = branchIfTrue
            ? cmpOp switch
            {
                IrOp.GeUI32 => IrOp.LtUI32,
                IrOp.LeUI32 => IrOp.GtUI32,
                IrOp.GeSI32 => IrOp.LtSI32,
                IrOp.LeSI32 => IrOp.GtSI32,
                IrOp.GtSI32 => IrOp.LeSI32,
                IrOp.LtSI32 => IrOp.GeSI32,
                _ => IrOp.Nop,
            }
            : cmpOp;

        int x, lim;
        switch (fallOp)
        {
            case IrOp.LtUI32: x = src0; lim = src1; isStrictLt = true; isUnsigned = true; break;
            case IrOp.GtUI32: x = src1; lim = src0; isStrictLt = true; isUnsigned = true; break;
            case IrOp.LtSI32: x = src0; lim = src1; isStrictLt = true; isUnsigned = false; break;
            case IrOp.GtSI32: x = src1; lim = src0; isStrictLt = true; isUnsigned = false; break;
            case IrOp.LeSI32: x = src0; lim = src1; isStrictLt = false; isUnsigned = false; break;
            case IrOp.GeSI32: x = src1; lim = src0; isStrictLt = false; isUnsigned = false; break;
            default: return false;
        }

        if ((uint)lim >= (uint)bufLenInfo.Length)
            return false;

        ref readonly var info = ref bufLenInfo[lim];
        if (info.BufIdPlusOne == 0)
            return false;
        if (isUnsigned && info.SubConst != 0)
            return false;
        if (!isStrictLt && info.SubConst == 0)
            return false;

        valId = x;
        bufId = info.BufIdPlusOne - 1;
        shift = info.Shift;
        subConst = info.SubConst;
        return true;
    }

    private static void MarkUse(int v, int instrIdx, ValState[] vals, int[] lastUseIndex, Span<long> valWeights, long weight)
    {
        if (v < 0) return;
        vals[v].RemainingUses++;
        lastUseIndex[v] = instrIdx;
        if (!valWeights.IsEmpty) valWeights[v] += weight;
    }

    private static void ReleaseGprTracking(
        int v,
        int idx,
        int valCount,
        Span<bool> isTrackedLive,
        int[] lastUseIndex,
        ref int curLiveGprs)
    {
        if ((uint)v < (uint)valCount && isTrackedLive[v] && lastUseIndex[v] == idx)
        {
            isTrackedLive[v] = false;
            curLiveGprs--;
        }
    }

    private static bool ResolveIsWindows(bool? forceWindowsAbi)
    {
#if NET8_0_OR_GREATER
        return forceWindowsAbi ?? OperatingSystem.IsWindows();
#else
        return forceWindowsAbi ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
#endif
    }

    public static CompiledNativeImage CompileModule(
        IrModule module,
        nint[]? unmanagedHelpers = null,
        NativeCodegenConfig config = default,
        bool? forceWindowsAbi = null)
    {
        bool isWindows = ResolveIsWindows(forceWindowsAbi);
        int fnCount = module.Functions.Length;
        int totalInstrs = 0;
        for (int i = 0; i < fnCount; i++)
            totalInstrs += module.Functions[i].Instructions.Length;

        var asm = new Arm64Assembler(Math.Max(256, totalInstrs * 8));
        var funcOffsets = new int[fnCount];
        Array.Fill(funcOffsets, -1);
        int[]? directF64Offsets = null;
        DirectAbiKind[]? directAbiKinds = null;
        int[]? batchSimdOffsets = null;
        bool[]? callLocalTargets = fnCount > 1 ? DirectF64AbiAnalyzer.FindCallLocalTargets(module) : null;

        var funcEntryLabels = new int[fnCount];
        for (int i = 0; i < fnCount; i++)
            funcEntryLabels[i] = asm.CreateLabel();

        for (int i = 0; i < fnCount; i++)
        {
            if (config.ShouldSkipFunction(i))
                continue;

            var fn = module.Functions[i];
            var fnOpt = config.GetFunctionOptimization(i);
            nint tierCounter = config.GetTierCounterAddress(i);
            bool isCallLocalTarget = callLocalTargets is not null && callLocalTargets[i];
            int fnAlign = fnOpt.AlignFunctions ? 16 : 4;

            bool allowDirect = fnOpt.EnableDirectAbi && !(fnOpt.ShareTrapStubs && isCallLocalTarget);
            bool hasLibmCalls = false;
            var directKind = allowDirect
                ? DirectF64AbiAnalyzer.Analyze(fn, hasHardwareFloorCeil: true, out hasLibmCalls, hasHardwareFma: true)
                : DirectAbiKind.None;

            if (directKind != DirectAbiKind.None)
            {
                if (directF64Offsets is null)
                {
                    directF64Offsets = new int[fnCount];
                    Array.Fill(directF64Offsets, -1);
                    directAbiKinds = new DirectAbiKind[fnCount];
                }

                // Only emit a standard (NativeExecContext*, long...) body if another function in the module calls/tail-calls it.
                if (isCallLocalTarget)
                {
                    asm.Align(fnAlign);
                    funcOffsets[i] = asm.Position;
                    asm.BindLabel(funcEntryLabels[i]);
                    CompileFunction(
                        asm, module, fn, funcEntryLabels, unmanagedHelpers, isCallLocalTarget: true,
                        fnOpt, config.IndirectCrossFunctionCalls, tierCounter, isWindows,
                        config.TypeProfilesAddress, config.GetDeoptCounterAddress(i));
                }

                asm.Align(fnAlign);
                directF64Offsets[i] = asm.Position;
                directAbiKinds![i] = directKind;
                Arm64DirectF64Compiler.CompileFunction(asm, fn, directKind, hasLibmCalls, fnOpt, tierCounter, isWindows);
            }
            else
            {
                asm.Align(fnAlign);
                funcOffsets[i] = asm.Position;
                asm.BindLabel(funcEntryLabels[i]);
                CompileFunction(
                    asm, module, fn, funcEntryLabels, unmanagedHelpers, isCallLocalTarget,
                    fnOpt, config.IndirectCrossFunctionCalls, tierCounter, isWindows,
                    config.TypeProfilesAddress, config.GetDeoptCounterAddress(i));
            }

            if (fnOpt.BatchSimd == BatchSimdMode.Eager
                && BatchSimdAnalyzer.CanVectorize(fn, hasHardwareFloorCeil: true, hasHardwareFma: true, out var batchElemType))
            {
                if (batchSimdOffsets is null)
                {
                    batchSimdOffsets = new int[fnCount];
                    Array.Fill(batchSimdOffsets, -1);
                }
                asm.Align(fnAlign);
                batchSimdOffsets[i] = asm.Position;
                Arm64BatchSimdCompiler.CompileFunction(asm, fn, batchElemType, isWindows);
            }
        }

        asm.PatchAllLabels();
        return new CompiledNativeImage(asm.Buffer, asm.Position, funcOffsets, directF64Offsets, directAbiKinds, batchSimdOffsets);
    }

    public static CompiledSingleFunctionImage CompileSingleFunction(
        IrModule module,
        int funcIndex,
        OptimizationOptions opt,
        bool isCallLocalTarget,
        nint[]? unmanagedHelpers = null,
        bool indirectCrossFunctionCalls = true,
        nint tierCounterAddress = 0,
        nint typeProfilesAddress = 0,
        nint deoptCounterAddress = 0,
        bool? forceWindowsAbi = null)
    {
        bool isWindows = ResolveIsWindows(forceWindowsAbi);
        var fn = module.Functions[funcIndex];
        var asm = new Arm64Assembler(Math.Max(256, fn.Instructions.Length * 8));

        var funcEntryLabels = new int[module.Functions.Length];
        Array.Fill(funcEntryLabels, -1);
        funcEntryLabels[funcIndex] = asm.CreateLabel();

        int fnAlign = opt.AlignFunctions ? 16 : 4;
        int stdOffset = -1;
        int directOffset = -1;
        int batchSimdOffset = -1;

        bool allowDirect = opt.EnableDirectAbi && !(opt.ShareTrapStubs && isCallLocalTarget);
        bool hasLibmCalls = false;
        var directKind = allowDirect
            ? DirectF64AbiAnalyzer.Analyze(fn, hasHardwareFloorCeil: true, out hasLibmCalls, hasHardwareFma: true)
            : DirectAbiKind.None;

        if (directKind != DirectAbiKind.None)
        {
            if (isCallLocalTarget)
            {
                stdOffset = asm.Position;
                asm.BindLabel(funcEntryLabels[funcIndex]);
                CompileFunction(
                    asm, module, fn, funcEntryLabels, unmanagedHelpers, isCallLocalTarget: true,
                    opt, indirectCrossFunctionCalls, tierCounterAddress, isWindows,
                    typeProfilesAddress, deoptCounterAddress);
            }

            if (asm.Position > 0) asm.Align(fnAlign);
            directOffset = asm.Position;
            Arm64DirectF64Compiler.CompileFunction(asm, fn, directKind, hasLibmCalls, opt, tierCounterAddress, isWindows);
        }
        else
        {
            stdOffset = asm.Position;
            asm.BindLabel(funcEntryLabels[funcIndex]);
            CompileFunction(
                asm, module, fn, funcEntryLabels, unmanagedHelpers, isCallLocalTarget,
                opt, indirectCrossFunctionCalls, tierCounterAddress, isWindows,
                typeProfilesAddress, deoptCounterAddress);
        }

        if (opt.BatchSimd == BatchSimdMode.Eager
            && BatchSimdAnalyzer.CanVectorize(fn, hasHardwareFloorCeil: true, hasHardwareFma: true, out var batchElemType))
        {
            if (asm.Position > 0) asm.Align(fnAlign);
            batchSimdOffset = asm.Position;
            Arm64BatchSimdCompiler.CompileFunction(asm, fn, batchElemType, isWindows);
        }

        asm.PatchAllLabels();
        return new CompiledSingleFunctionImage(asm.Buffer, asm.Position, stdOffset, directOffset, directKind, batchSimdOffset, true, true);
    }

    public static (byte[] Buffer, int Length) CompileBatchSimdOnly(IrFunction fn, IrType elemType, bool? forceWindowsAbi = null)
    {
        bool isWindows = ResolveIsWindows(forceWindowsAbi);
        var asm = new Arm64Assembler(Math.Max(256, fn.Instructions.Length * 12));
        Arm64BatchSimdCompiler.CompileFunction(asm, fn, elemType, isWindows);
        asm.PatchAllLabels();
        return (asm.Buffer, asm.Position);
    }

    private static void RunLinearScan(
        Span<LiveInterval> intervals,
        ReadOnlySpan<byte> volatilePool,
        ReadOnlySpan<byte> calleeSavedPool,
        long minCalleeSaveWeight,
        ValState[] vals,
        ref uint claimedMask)
    {
        if (intervals.Length == 0 || (volatilePool.Length == 0 && calleeSavedPool.Length == 0))
            return;

        for (int a = 1; a < intervals.Length; a++)
        {
            var cur = intervals[a];
            int b = a - 1;
            while (b >= 0 && (intervals[b].Start > cur.Start || (intervals[b].Start == cur.Start && intervals[b].Weight < cur.Weight)))
            {
                intervals[b + 1] = intervals[b];
                b--;
            }
            intervals[b + 1] = cur;
        }

        uint volatileMask = 0;
        for (int i = 0; i < volatilePool.Length; i++) volatileMask |= 1u << volatilePool[i];
        uint calleeMask = 0;
        for (int i = 0; i < calleeSavedPool.Length; i++) calleeMask |= 1u << calleeSavedPool[i];
        uint freeMask = volatileMask | calleeMask;

        Span<int> active = stackalloc int[32];
        int activeCount = 0;

        for (int idx = 0; idx < intervals.Length; idx++)
        {
            ref var cur = ref intervals[idx];
            cur.AssignedReg = -1;

            int write = 0;
            for (int a = 0; a < activeCount; a++)
            {
                int actIdx = active[a];
                if (intervals[actIdx].End < cur.Start)
                    freeMask |= 1u << intervals[actIdx].AssignedReg;
                else
                    active[write++] = actIdx;
            }
            activeCount = write;

            int chosenReg = -1;
            if (!cur.CrossesCall && (freeMask & volatileMask) != 0)
            {
                for (int r = 0; r < volatilePool.Length; r++)
                {
                    byte reg = volatilePool[r];
                    if ((freeMask & (1u << reg)) != 0) { chosenReg = reg; break; }
                }
            }
            if (chosenReg < 0 && cur.Weight >= minCalleeSaveWeight && (freeMask & calleeMask) != 0)
            {
                for (int r = 0; r < calleeSavedPool.Length; r++)
                {
                    byte reg = calleeSavedPool[r];
                    if ((freeMask & (1u << reg)) != 0) { chosenReg = reg; break; }
                }
            }

            if (chosenReg >= 0)
            {
                cur.AssignedReg = (sbyte)chosenReg;
                freeMask &= ~(1u << chosenReg);
                active[activeCount++] = idx;
                continue;
            }

            int bestPos = -1;
            long bestWeight = long.MaxValue;
            int bestEnd = -1;
            for (int a = 0; a < activeCount; a++)
            {
                ref readonly var act = ref intervals[active[a]];
                uint bit = 1u << act.AssignedReg;
                if (cur.CrossesCall && (calleeMask & bit) == 0) continue;
                if (cur.Weight < minCalleeSaveWeight && (calleeMask & bit) != 0) continue;
                if (act.Weight < bestWeight || (act.Weight == bestWeight && act.End > bestEnd))
                {
                    bestWeight = act.Weight;
                    bestEnd = act.End;
                    bestPos = a;
                }
            }

            if (bestPos >= 0 && (bestWeight < cur.Weight || (bestWeight == cur.Weight && bestEnd > cur.End)))
            {
                sbyte stolenReg = intervals[active[bestPos]].AssignedReg;
                intervals[active[bestPos]].AssignedReg = -1;
                cur.AssignedReg = stolenReg;
                active[bestPos] = idx;
            }
        }

        for (int k = 0; k < intervals.Length; k++)
        {
            sbyte reg = intervals[k].AssignedReg;
            if (reg >= 0)
            {
                int v = intervals[k].ValId;
                vals[v].GlobalRegPlusOne = (byte)(reg + 1);
                vals[v].MustHome = false;
                claimedMask |= 1u << reg;
            }
        }
    }

    private static void CompileFunction(
        Arm64Assembler asm,
        IrModule module,
        IrFunction fn,
        int[] funcEntryLabels,
        nint[]? unmanagedHelpers,
        bool isCallLocalTarget,
        OptimizationOptions opt,
        bool indirectCrossFunctionCalls,
        nint tierCounterAddress,
        bool isWindows,
        nint typeProfilesAddress = 0,
        nint deoptCounterAddress = 0)
    {
        bool isO0 = opt.RegisterAllocation == RegisterAllocationMode.None;
        bool isLinearScan = opt.RegisterAllocation == RegisterAllocationMode.LinearScan;
        bool enablePeepholes = opt.Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz;
        bool alignHotLoops = opt.AlignHotLoops;
        bool enableMagicDiv = opt.EnableMagicConstantDivision;
        BoundsCheckMode bceMode = opt.BoundsCheckElimination;

        var instrs = fn.Instructions;
        int valCount = fn.ValueTypes.Length;
        var vals = valCount == 0 ? Array.Empty<ValState>() : new ValState[valCount];
        var lastUseIndex = valCount == 0 ? Array.Empty<int>() : new int[valCount];
        if (valCount > 0) Array.Fill(lastUseIndex, -1);

        int localCount = fn.Locals.Length;
        Span<int> labelPos = ((!isO0 || alignHotLoops) && fn.LabelCount > 0)
            ? (fn.LabelCount <= 128 ? stackalloc int[fn.LabelCount] : new int[fn.LabelCount])
            : default;
        if (!labelPos.IsEmpty)
        {
            labelPos.Fill(-1);
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op == IrOp.Label && (uint)instrs[i].Src0 < (uint)fn.LabelCount)
                    labelPos[instrs[i].Src0] = i;
            }
        }

        Span<bool> isLoopHeader = (alignHotLoops && fn.LabelCount > 0)
            ? (fn.LabelCount <= 128 ? stackalloc bool[fn.LabelCount] : new bool[fn.LabelCount])
            : default;
        if (!isLoopHeader.IsEmpty) isLoopHeader.Clear();

        List<(int HeaderPos, int BackEdgePos)>? backEdges = null;
        Span<int> loopDelta = (!isO0 && fn.LabelCount > 0)
            ? (instrs.Length < 256 ? stackalloc int[instrs.Length + 1] : new int[instrs.Length + 1])
            : default;
        if (!loopDelta.IsEmpty || !isLoopHeader.IsEmpty)
        {
            if (!loopDelta.IsEmpty) loopDelta.Clear();
            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op == IrOp.Jump)
                {
                    int lp = labelPos[ins.Src0];
                    if (lp >= 0 && lp <= i)
                    {
                        if (!loopDelta.IsEmpty) { loopDelta[lp]++; loopDelta[i + 1]--; }
                        if (!isLoopHeader.IsEmpty) isLoopHeader[ins.Src0] = true;
                        if (isLinearScan) (backEdges ??= new List<(int, int)>(4)).Add((lp, i));
                    }
                }
                else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken)
                {
                    int lp = labelPos[ins.Src1];
                    if (lp >= 0 && lp <= i)
                    {
                        if (!loopDelta.IsEmpty) { loopDelta[lp]++; loopDelta[i + 1]--; }
                        if (!isLoopHeader.IsEmpty) isLoopHeader[ins.Src1] = true;
                        if (isLinearScan) (backEdges ??= new List<(int, int)>(4)).Add((lp, i));
                    }
                }
                else if (ins.Op == IrOp.Switch)
                {
                    var tbl = fn.SwitchTables[ins.Aux];
                    int dlp = labelPos[tbl.DefaultLabel];
                    if (dlp >= 0 && dlp <= i)
                    {
                        if (!loopDelta.IsEmpty) { loopDelta[dlp]++; loopDelta[i + 1]--; }
                        if (!isLoopHeader.IsEmpty) isLoopHeader[tbl.DefaultLabel] = true;
                        if (isLinearScan) (backEdges ??= new List<(int, int)>(4)).Add((dlp, i));
                    }
                    for (int t = 0; t < tbl.TargetLabels.Length; t++)
                    {
                        int tlp = labelPos[tbl.TargetLabels[t]];
                        if (tlp >= 0 && tlp <= i)
                        {
                            if (!loopDelta.IsEmpty) { loopDelta[tlp]++; loopDelta[i + 1]--; }
                            if (!isLoopHeader.IsEmpty) isLoopHeader[tbl.TargetLabels[t]] = true;
                            if (isLinearScan) (backEdges ??= new List<(int, int)>(4)).Add((tlp, i));
                        }
                    }
                }
            }
        }

        Span<long> localWeights = localCount <= 64 ? stackalloc long[localCount] : new long[localCount];
        localWeights.Clear();
        Span<long> valWeights = (isLinearScan && valCount > 0)
            ? (valCount <= 256 ? stackalloc long[valCount] : new long[valCount])
            : default;
        if (!valWeights.IsEmpty) valWeights.Clear();
        Span<long> bufWeights = stackalloc long[MaxCachedBuffers];
        Span<bool> bufNeedsPtr = stackalloc bool[MaxCachedBuffers];
        Span<bool> bufNeedsLen = stackalloc bool[MaxCachedBuffers];

        // --- Pass 0: Linear liveness / use-count / leaf & resource detection ---
        Span<int> defIndex = valCount <= 256 ? stackalloc int[valCount] : new int[valCount];
        defIndex.Fill(-1);

        bool isLeafFn = true;
        bool hasCallLocal = false;
        bool hasSelfTailCall = false;
        bool hasCrossTailCall = false;
        int maxCallArgs = 0;
        bool usesBuffers = false;
        uint argUsedMask = 0;
        ulong localReadBeforeWrite = 0;
        ulong localInitBeforeRead = 0;
        bool inEntryBlock = true;
        int curLoopDepth = 0;

        Span<int> barrierPrefix = !isO0
            ? (instrs.Length < 256 ? stackalloc int[instrs.Length + 1] : new int[instrs.Length + 1])
            : default;
        if (!barrierPrefix.IsEmpty) barrierPrefix[0] = 0;

        Span<int> callPrefix = isLinearScan
            ? (instrs.Length < 256 ? stackalloc int[instrs.Length + 1] : new int[instrs.Length + 1])
            : default;
        if (!callPrefix.IsEmpty) callPrefix[0] = 0;

        for (int i = 0; i < instrs.Length; i++)
        {
            if (!loopDelta.IsEmpty)
                curLoopDepth += loopDelta[i];
            long curWeight = !isO0 ? (1L << (Math.Min(Math.Max(curLoopDepth, 0), 7) * 3)) : 1L;

            ref readonly var ins = ref instrs[i];
            if (ins.Op == IrOp.CallLocal) hasCallLocal = true;
            else if (ins.Op == IrOp.TailCallLocal)
            {
                if (ins.Aux == fn.Id) hasSelfTailCall = true;
                else hasCrossTailCall = true;
            }

            if (localCount > 0 && ins.Op is IrOp.LoadLocal or IrOp.StoreLocal)
            {
                if (isO0)
                    localWeights[ins.Src0] = 1;
                else
                    localWeights[ins.Src0] += curWeight;
            }

            bool isUnmanagedHelperCall = ins.Op == IrOp.CallHelper
                && unmanagedHelpers is not null
                && (uint)ins.Aux < (uint)unmanagedHelpers.Length
                && unmanagedHelpers[ins.Aux] != 0;

            bool isNullRefStore = ins.Op is IrOp.ObjStoreObj or IrOp.WindowStoreObj
                && (uint)ins.Src1 < (uint)valCount
                && defIndex[ins.Src1] >= 0
                && instrs[defIndex[ins.Src1]].Op == IrOp.ConstNullObj;

            bool isBuiltInHelperCall = (ins.Op == IrOp.CallHelper && !isUnmanagedHelperCall)
                || ins.Op is IrOp.MatchBytes or IrOp.CopyDataToBuf or IrOp.FindCharU16 or IrOp.FindCharRangeU16 or IrOp.FindCharBitmapU16
                    or IrOp.SkipCharRangeU16 or IrOp.SkipCharBitmapU16 or IrOp.FindByteU8
                || (!isNullRefStore && ins.Op is IrOp.ObjStoreObj or IrOp.WindowStoreObj);

            if (ins.Op is IrOp.BufLen or IrOp.BufLoadU8 or IrOp.BufLoadU16 or IrOp.BufLoadI32 or IrOp.BufLoadI64 or IrOp.BufLoadF32 or IrOp.BufLoadF64
                or IrOp.BufStoreU8 or IrOp.BufStoreU16 or IrOp.BufStoreI32 or IrOp.BufStoreI64 or IrOp.BufStoreF32 or IrOp.BufStoreF64
                or IrOp.CheckBufWindow)
            {
                usesBuffers = true;
                if (!isO0 && (uint)ins.Aux < MaxCachedBuffers)
                {
                    bufWeights[ins.Aux] += curWeight;
                    bufNeedsLen[ins.Aux] = true;
                    if (ins.Op != IrOp.BufLen)
                        bufNeedsPtr[ins.Aux] = true;
                }
            }

            bool isCall = ins.Op == IrOp.CallLocal || isUnmanagedHelperCall || isBuiltInHelperCall || NativeMathTable.IsTranscendental(ins.Op);
            if (isCall) isLeafFn = false;

            if (!barrierPrefix.IsEmpty)
            {
                // Conditional branches (BranchIfTrue/BranchIfFalse/GuardTypeToken) are NOT barriers: any value used at or after a branch
                // target Label crosses that Label (which IS a barrier) and is still homed, while fallthrough-only values
                // (such as ValWindow across chained char checks) stay in registers without spilling.
                bool isBarrier = isCall || ins.Op is IrOp.Label or IrOp.Jump or IrOp.Switch or IrOp.TailCallLocal or IrOp.Return or IrOp.Trap;
                barrierPrefix[i + 1] = barrierPrefix[i] + (isBarrier ? 1 : 0);
            }
            if (!callPrefix.IsEmpty)
            {
                bool clobbersVolatiles = isCall || ins.Op == IrOp.TailCallLocal;
                callPrefix[i + 1] = callPrefix[i] + (clobbersVolatiles ? 1 : 0);
            }

            if (inEntryBlock)
            {
                if (ins.Op is IrOp.Label or IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal)
                {
                    inEntryBlock = false;
                }
                else if (ins.Op == IrOp.LoadLocal && (uint)ins.Src0 < 64)
                {
                    localReadBeforeWrite |= 1UL << ins.Src0;
                }
                else if (ins.Op == IrOp.StoreLocal && (uint)ins.Src0 < 64 && (localReadBeforeWrite & (1UL << ins.Src0)) == 0)
                {
                    localInitBeforeRead |= 1UL << ins.Src0;
                }
            }

            if (ins.Op == IrOp.Arg && (uint)ins.Src0 < IrFunctionSignature.MaxParameters)
                argUsedMask |= 1u << ins.Src0;

            if (ins.Dest >= 0) defIndex[ins.Dest] = i;

            switch (ins.Op)
            {
                case IrOp.StoreLocal:
                    MarkUse(ins.Src1, i, vals, lastUseIndex, valWeights, curWeight);
                    break;
                case IrOp.CallLocal:
                case IrOp.TailCallLocal:
                case IrOp.CallHelper:
                {
                    var callArgIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    if (callArgIds.Length > maxCallArgs) maxCallArgs = callArgIds.Length;
                    for (int a = 0; a < callArgIds.Length; a++)
                        MarkUse(callArgIds[a], i, vals, lastUseIndex, valWeights, curWeight);
                    break;
                }
                case IrOp.Arg: case IrOp.LoadLocal: case IrOp.Label: case IrOp.Jump:
                case IrOp.ConstI32: case IrOp.ConstI64: case IrOp.ConstF32: case IrOp.ConstF64: case IrOp.ConstNullObj:
                case IrOp.BufLen: case IrOp.DataLen: case IrOp.CheckFuel: case IrOp.Trap: case IrOp.Nop:
                    break;
                case IrOp.BranchIfTrue: case IrOp.BranchIfFalse: case IrOp.GuardTypeToken: case IrOp.Switch: case IrOp.Return:
                case IrOp.CheckBufWindow:
                case IrOp.WindowLoadU8: case IrOp.WindowLoadU16: case IrOp.WindowLoadI32: case IrOp.WindowLoadI64:
                case IrOp.WindowLoadF32: case IrOp.WindowLoadF64: case IrOp.WindowLoadObj:
                case IrOp.CheckNotNull:
                case IrOp.ObjLoadTypeToken: case IrOp.CheckExactType: case IrOp.ProfileTypeToken:
                case IrOp.ObjLoadU8: case IrOp.ObjLoadU16: case IrOp.ObjLoadI32: case IrOp.ObjLoadI64:
                case IrOp.ObjLoadF32: case IrOp.ObjLoadF64: case IrOp.ObjLoadObj:
                    MarkUse(ins.Src0, i, vals, lastUseIndex, valWeights, curWeight);
                    break;
                case IrOp.WindowStoreU8: case IrOp.WindowStoreU16: case IrOp.WindowStoreI32: case IrOp.WindowStoreI64:
                case IrOp.WindowStoreF32: case IrOp.WindowStoreF64:
                case IrOp.ObjStoreU8: case IrOp.ObjStoreU16: case IrOp.ObjStoreI32: case IrOp.ObjStoreI64:
                case IrOp.ObjStoreF32: case IrOp.ObjStoreF64: case IrOp.ObjStoreObj:
                case IrOp.ObjSliceWindow:
                    MarkUse(ins.Src0, i, vals, lastUseIndex, valWeights, curWeight);
                    MarkUse(ins.Src1, i, vals, lastUseIndex, valWeights, curWeight);
                    break;
                default: // includes ternary WindowStoreObj (Src0=win, Src1=val, Src2=arrayObj)
                    MarkUse(ins.Src0, i, vals, lastUseIndex, valWeights, curWeight);
                    MarkUse(ins.Src1, i, vals, lastUseIndex, valWeights, curWeight);
                    MarkUse(ins.Src2, i, vals, lastUseIndex, valWeights, curWeight);
                    break;
            }
        }

        bool localBce = usesBuffers && bceMode != BoundsCheckMode.None;
        bool fullBce = usesBuffers && bceMode == BoundsCheckMode.Full;

        // --- Pass 0b: BufLen derivation tracking & non-negative I32 local induction proof ---
        var bufLenInfo = fullBce && valCount > 0 ? new BufLenInfo[valCount] : Array.Empty<BufLenInfo>();
        var shlConstInfo = fullBce && valCount > 0 ? new ShlConstInfo[valCount] : Array.Empty<ShlConstInfo>();
        ulong nonNegLocalsMask = 0;
        if (fullBce)
        {
            int trackedLocals = Math.Min(localCount, 64);
            for (int l = 0; l < trackedLocals; l++)
            {
                if (fn.Locals[l] == IrType.I32 && localWeights[l] > 0)
                    nonNegLocalsMask |= 1UL << l;
            }

            Span<int> lastStoreIdx = trackedLocals > 0 ? stackalloc int[trackedLocals] : default;
            lastStoreIdx.Fill(-1);
            Span<int> activeBoundVal = stackalloc int[4];
            Span<long> activeBoundMax = stackalloc long[4];
            int activeBoundCount = 0;
            int lastBarrierIdx = -1;

            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op is IrOp.Label or IrOp.Jump or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal)
                {
                    lastBarrierIdx = i;
                    activeBoundCount = 0;
                    continue;
                }

                if (ins.Dest >= 0)
                {
                    if (ins.Op == IrOp.BufLen)
                    {
                        bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = ins.Aux + 1, Shift = 0, SubConst = 0 };
                    }
                    else if (ins.Op == IrOp.ShrUI32 && (uint)ins.Src0 < (uint)valCount && (uint)ins.Src1 < (uint)valCount)
                    {
                        ref readonly var srcInfo = ref bufLenInfo[ins.Src0];
                        int cDef = defIndex[ins.Src1];
                        if (srcInfo.BufIdPlusOne != 0 && srcInfo.SubConst == 0 && cDef >= 0 && instrs[cDef].Op == IrOp.ConstI32)
                        {
                            int totalShift = srcInfo.Shift + ((int)instrs[cDef].Imm & 31);
                            if (totalShift <= 3)
                                bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = srcInfo.BufIdPlusOne, Shift = (byte)totalShift, SubConst = 0 };
                        }
                    }
                    else if (ins.Op is IrOp.DivUI32 or IrOp.DivSI32 && (uint)ins.Src0 < (uint)valCount && (uint)ins.Src1 < (uint)valCount)
                    {
                        ref readonly var srcInfo = ref bufLenInfo[ins.Src0];
                        int cDef = defIndex[ins.Src1];
                        if (srcInfo.BufIdPlusOne != 0 && srcInfo.SubConst == 0 && cDef >= 0 && instrs[cDef].Op == IrOp.ConstI32)
                        {
                            int divImm = (int)instrs[cDef].Imm;
                            if (divImm is 2 or 4 or 8)
                            {
                                int totalShift = srcInfo.Shift + BitOperations.TrailingZeroCount((uint)divImm);
                                if (totalShift <= 3)
                                    bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = srcInfo.BufIdPlusOne, Shift = (byte)totalShift, SubConst = 0 };
                            }
                        }
                    }
                    else if (ins.Op == IrOp.SubI32 && (uint)ins.Src0 < (uint)valCount && (uint)ins.Src1 < (uint)valCount)
                    {
                        ref readonly var srcInfo = ref bufLenInfo[ins.Src0];
                        int cDef = defIndex[ins.Src1];
                        if (srcInfo.BufIdPlusOne != 0 && cDef >= 0 && instrs[cDef].Op == IrOp.ConstI32)
                        {
                            int subK = (int)instrs[cDef].Imm;
                            if (subK >= 0)
                            {
                                long newSub = (long)srcInfo.SubConst + subK;
                                if (newSub <= 0x3FFF_FFFF)
                                    bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = srcInfo.BufIdPlusOne, Shift = srcInfo.Shift, SubConst = (int)newSub };
                            }
                        }
                    }
                }

                if (nonNegLocalsMask == 0)
                    continue;

                if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse && (uint)ins.Src0 < (uint)valCount)
                {
                    int cDef = defIndex[ins.Src0];
                    if (cDef >= 0)
                    {
                        ref readonly var ci = ref instrs[cDef];
                        if (TryDecodeBufBound(ci.Op, ci.Src0, ci.Src1, ins.Op == IrOp.BranchIfTrue, bufLenInfo,
                            out int bVal, out _, out byte bShift, out int bSub, out bool bStrictLt, out _))
                        {
                            long margin = (long)bSub + (bStrictLt ? 1 : 0);
                            long maxVal = (0x7FFF_FFFFL >> bShift) - margin;
                            int existing = -1;
                            for (int e = 0; e < activeBoundCount; e++)
                            {
                                if (activeBoundVal[e] == bVal) { existing = e; break; }
                            }
                            if (existing >= 0)
                            {
                                if (maxVal < activeBoundMax[existing])
                                    activeBoundMax[existing] = maxVal;
                            }
                            else
                            {
                                int slot = activeBoundCount < 4 ? activeBoundCount++ : 3;
                                activeBoundVal[slot] = bVal;
                                activeBoundMax[slot] = maxVal;
                            }
                        }
                    }
                }
                else if (ins.Op == IrOp.StoreLocal && (uint)ins.Src0 < (uint)trackedLocals)
                {
                    int loc = ins.Src0;
                    if ((nonNegLocalsMask & (1UL << loc)) != 0)
                    {
                        bool preservesNonNeg = false;
                        int sDef = (uint)ins.Src1 < (uint)valCount ? defIndex[ins.Src1] : -1;
                        if (sDef >= 0)
                        {
                            ref readonly var si = ref instrs[sDef];
                            if ((si.Op == IrOp.ConstI32 && (int)si.Imm >= 0)
                                || si.Op is IrOp.BufLen or IrOp.DataLen or IrOp.BufLoadU8 or IrOp.BufLoadU16
                                    or IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.DataLoadU8 or IrOp.DataLoadU16
                                    or IrOp.ClzI32 or IrOp.CtzI32 or IrOp.PopcntI32)
                            {
                                preservesNonNeg = true;
                            }
                            else if (si.Op == IrOp.AddI32)
                            {
                                int loadVal = -1;
                                int inc = -1;
                                int d0 = (uint)si.Src0 < (uint)valCount ? defIndex[si.Src0] : -1;
                                int d1 = (uint)si.Src1 < (uint)valCount ? defIndex[si.Src1] : -1;
                                if (d0 >= 0 && d1 >= 0)
                                {
                                    if (instrs[d0].Op == IrOp.LoadLocal && instrs[d0].Src0 == loc && instrs[d1].Op == IrOp.ConstI32)
                                    { loadVal = si.Src0; inc = (int)instrs[d1].Imm; }
                                    else if (instrs[d1].Op == IrOp.LoadLocal && instrs[d1].Src0 == loc && instrs[d0].Op == IrOp.ConstI32)
                                    { loadVal = si.Src1; inc = (int)instrs[d0].Imm; }
                                }
                                if (loadVal >= 0 && inc is >= 1 and <= 1024)
                                {
                                    int lDef = defIndex[loadVal];
                                    if (lDef > lastBarrierIdx && lDef > lastStoreIdx[loc])
                                    {
                                        for (int e = 0; e < activeBoundCount; e++)
                                        {
                                            if (activeBoundVal[e] == loadVal && activeBoundMax[e] + inc <= int.MaxValue)
                                            {
                                                preservesNonNeg = true;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        if (!preservesNonNeg)
                            nonNegLocalsMask &= ~(1UL << loc);
                    }
                    lastStoreIdx[loc] = i;
                }
            }
        }

        bool needsRecursionGuard = hasCallLocal || hasCrossTailCall || isCallLocalTarget;

        // --- Hot0 Buffer Cache (X20/X21), Local Pinning (reclaiming unused X20/X21), Global LSRA, & Register Cache ---
        var localHomes = localCount == 0 ? Array.Empty<LocalHome>() : new LocalHome[localCount];
        var bufPtrReg = (!isO0 && usesBuffers) ? new sbyte[MaxCachedBuffers] : Array.Empty<sbyte>();
        var bufLenReg = (!isO0 && usesBuffers) ? new sbyte[MaxCachedBuffers] : Array.Empty<sbyte>();
        bool anyCachedBuf = false;
        uint claimedGprMask = 0;
        uint claimedFpMask = 0;

        const int helperArgsOff = 0;
        bool needsScratchArgs = !isLeafFn || hasSelfTailCall;
        int scratchArgSlots = needsScratchArgs ? Math.Max(4, maxCallArgs) : 0;
        int argsBaseOff = scratchArgSlots * 8;
        int paramCount = fn.Signature.Parameters.Length;
        int paramSlots = argUsedMask == 0 ? 0 : paramCount;
        int nextSpOff = argsBaseOff + paramSlots * 8;

        Arm64Reg[] cacheGprs;
        Arm64FpReg[] cacheFps;

        if (isO0)
        {
            for (int loc = 0; loc < localCount; loc++)
            {
                if (localWeights[loc] > 0)
                {
                    localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack, SpOffset = nextSpOff };
                    nextSpOff += 8;
                }
            }
            for (int v = 0; v < valCount; v++)
            {
                int defIdx = defIndex[v];
                if (defIdx >= 0 && vals[v].RemainingUses > 0
                    && instrs[defIdx].Op is not (IrOp.Arg or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj))
                {
                    vals[v].MustHome = true;
                    vals[v].SpOffset = nextSpOff;
                    nextSpOff += 8;
                }
            }
            cacheGprs = Array.Empty<Arm64Reg>();
            cacheFps = Array.Empty<Arm64FpReg>();
        }
        else
        {
            int hot0 = -1, hot1 = -1;
            if (usesBuffers)
            {
                Array.Fill(bufPtrReg, (sbyte)-1);
                Array.Fill(bufLenReg, (sbyte)-1);

                long w0 = 1, w1 = 1; // require weight >= 2 (multi-access or loop) to justify prologue cache setup
                for (int b = 0; b < MaxCachedBuffers; b++)
                {
                    long wb = bufWeights[b];
                    if (wb > w0) { hot1 = hot0; w1 = w0; hot0 = b; w0 = wb; }
                    else if (wb > w1) { hot1 = b; w1 = wb; }
                }

                if (hot0 >= 0)
                {
                    if (bufNeedsPtr[hot0])
                    {
                        bufPtrReg[hot0] = (sbyte)Arm64Reg.X21;
                        claimedGprMask |= 1u << (int)Arm64Reg.X21;
                        anyCachedBuf = true;
                    }
                    if (bufNeedsLen[hot0])
                    {
                        // X20 is already saved alongside X19 (RegCtx) for free!
                        bufLenReg[hot0] = (sbyte)Arm64Reg.X20;
                        claimedGprMask |= 1u << (int)Arm64Reg.X20;
                        anyCachedBuf = true;
                    }
                }
            }

            // Reclaim X20 (already saved for free alongside X19!) and unclaimed X21 into pinGprPool!
            Span<Arm64Reg> pinGprPoolBuf = stackalloc Arm64Reg[6];
            int pinGprCount = 0;
            if ((claimedGprMask & (1u << (int)Arm64Reg.X20)) == 0) pinGprPoolBuf[pinGprCount++] = Arm64Reg.X20;
            if ((claimedGprMask & (1u << (int)Arm64Reg.X21)) == 0) pinGprPoolBuf[pinGprCount++] = Arm64Reg.X21;
            pinGprPoolBuf[pinGprCount++] = Arm64Reg.X22;
            pinGprPoolBuf[pinGprCount++] = Arm64Reg.X23;
            pinGprPoolBuf[pinGprCount++] = Arm64Reg.X24;
            pinGprPoolBuf[pinGprCount++] = Arm64Reg.X25;
            ReadOnlySpan<Arm64Reg> pinGprPool = pinGprPoolBuf.Slice(0, pinGprCount);

            ReadOnlySpan<Arm64FpReg> pinFpPool = isLeafFn
                ? [Arm64FpReg.D16, Arm64FpReg.D17, Arm64FpReg.D18, Arm64FpReg.D19, Arm64FpReg.D20, Arm64FpReg.D21, Arm64FpReg.D22, Arm64FpReg.D23,
                   Arm64FpReg.D8, Arm64FpReg.D9, Arm64FpReg.D10, Arm64FpReg.D11, Arm64FpReg.D12, Arm64FpReg.D13, Arm64FpReg.D14, Arm64FpReg.D15]
                : [Arm64FpReg.D8, Arm64FpReg.D9, Arm64FpReg.D10, Arm64FpReg.D11, Arm64FpReg.D12, Arm64FpReg.D13, Arm64FpReg.D14, Arm64FpReg.D15];

            int pinGprIdx = 0, pinFpIdx = 0;

            if (localCount > 0)
            {
                Span<int> locOrder = localCount <= 64 ? stackalloc int[localCount] : new int[localCount];
                for (int l = 0; l < localCount; l++) locOrder[l] = l;
                for (int a = 1; a < localCount; a++)
                {
                    int cur = locOrder[a];
                    long w = localWeights[cur];
                    int b = a - 1;
                    while (b >= 0 && localWeights[locOrder[b]] < w)
                    {
                        locOrder[b + 1] = locOrder[b];
                        b--;
                    }
                    locOrder[b + 1] = cur;
                }

                for (int idx = 0; idx < localCount; idx++)
                {
                    int loc = locOrder[idx];
                    long weight = localWeights[loc];
                    if (weight == 0)
                    {
                        localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack, SpOffset = nextSpOff };
                        nextSpOff += 8;
                        continue;
                    }

                    var lt = fn.Locals[loc];
                    if (lt is IrType.I32 or IrType.I64 or IrType.ObjPtr && pinGprIdx < pinGprPool.Length)
                    {
                        var r = pinGprPool[pinGprIdx++];
                        localHomes[loc] = new LocalHome { Kind = LocalHomeKind.PinnedGpr, Reg = (byte)r };
                        claimedGprMask |= 1u << (int)r;
                    }
                    else if (lt is IrType.F64 or IrType.F32 && pinFpIdx < pinFpPool.Length)
                    {
                        var r = pinFpPool[pinFpIdx];
                        // D8..D15 require callee-saved STP/LDP, so only claim them for hot locals (weight >= 4).
                        if ((int)r is >= 8 and <= 15 && weight < 4)
                        {
                            localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack, SpOffset = nextSpOff };
                            nextSpOff += 8;
                        }
                        else
                        {
                            pinFpIdx++;
                            localHomes[loc] = new LocalHome { Kind = LocalHomeKind.PinnedFp, Reg = (byte)r };
                            claimedFpMask |= 1u << (int)r;
                        }
                    }
                    else
                    {
                        localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack, SpOffset = nextSpOff };
                        nextSpOff += 8;
                    }
                }
            }

            for (int v = 0; v < valCount; v++)
            {
                int defIdx = defIndex[v];
                if (defIdx >= 0 && lastUseIndex[v] > defIdx)
                {
                    var defOp = instrs[defIdx].Op;
                    if (defOp is IrOp.Arg or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)
                        continue;

                    if (barrierPrefix[lastUseIndex[v]] != barrierPrefix[defIdx + 1])
                        vals[v].MustHome = true;
                }
            }

            int maxLiveGprs = 0;
            int curLiveGprs = 0;
            Span<bool> isTrackedLive = valCount <= 256 ? stackalloc bool[valCount] : new bool[valCount];
            isTrackedLive.Clear();

            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0 && !vals[ins.Dest].MustHome)
                {
                    bool needsGprSlot = ins.ResultType is not (IrType.F64 or IrType.F32)
                        && ins.Op is not (IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj or IrOp.Arg);
                    if (needsGprSlot)
                    {
                        isTrackedLive[ins.Dest] = true;
                        curLiveGprs++;
                        if (curLiveGprs > maxLiveGprs) maxLiveGprs = curLiveGprs;
                    }
                }

                switch (ins.Op)
                {
                    case IrOp.StoreLocal:
                        ReleaseGprTracking(ins.Src1, i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        break;
                    case IrOp.CallLocal:
                    case IrOp.TailCallLocal:
                    case IrOp.CallHelper:
                    {
                        var callArgIds = fn.CallArgs[ins.Src0].ArgValueIds;
                        for (int a = 0; a < callArgIds.Length; a++)
                            ReleaseGprTracking(callArgIds[a], i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        break;
                    }
                    case IrOp.Arg: case IrOp.LoadLocal: case IrOp.Label: case IrOp.Jump:
                    case IrOp.ConstI32: case IrOp.ConstI64: case IrOp.ConstF32: case IrOp.ConstF64: case IrOp.ConstNullObj:
                    case IrOp.BufLen: case IrOp.DataLen: case IrOp.CheckFuel: case IrOp.Trap: case IrOp.Nop:
                        break;
                    case IrOp.BranchIfTrue: case IrOp.BranchIfFalse: case IrOp.GuardTypeToken: case IrOp.Switch: case IrOp.Return:
                    case IrOp.CheckBufWindow:
                    case IrOp.WindowLoadU8: case IrOp.WindowLoadU16: case IrOp.WindowLoadI32: case IrOp.WindowLoadI64:
                    case IrOp.WindowLoadF32: case IrOp.WindowLoadF64: case IrOp.WindowLoadObj:
                    case IrOp.CheckNotNull:
                    case IrOp.ObjLoadTypeToken: case IrOp.CheckExactType: case IrOp.ProfileTypeToken:
                    case IrOp.ObjLoadU8: case IrOp.ObjLoadU16: case IrOp.ObjLoadI32: case IrOp.ObjLoadI64:
                    case IrOp.ObjLoadF32: case IrOp.ObjLoadF64: case IrOp.ObjLoadObj:
                        ReleaseGprTracking(ins.Src0, i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        break;
                    case IrOp.WindowStoreU8: case IrOp.WindowStoreU16: case IrOp.WindowStoreI32: case IrOp.WindowStoreI64:
                    case IrOp.WindowStoreF32: case IrOp.WindowStoreF64:
                    case IrOp.ObjStoreU8: case IrOp.ObjStoreU16: case IrOp.ObjStoreI32: case IrOp.ObjStoreI64:
                    case IrOp.ObjStoreF32: case IrOp.ObjStoreF64: case IrOp.ObjStoreObj:
                    case IrOp.ObjSliceWindow:
                        ReleaseGprTracking(ins.Src0, i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        ReleaseGprTracking(ins.Src1, i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        break;
                    default: // includes ternary WindowStoreObj (Src0=win, Src1=val, Src2=arrayObj)
                        ReleaseGprTracking(ins.Src0, i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        ReleaseGprTracking(ins.Src1, i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        ReleaseGprTracking(ins.Src2, i, valCount, isTrackedLive, lastUseIndex, ref curLiveGprs);
                        break;
                }
            }

            if (usesBuffers && hot1 >= 0)
            {
                int unclaimedForHot1 = 0;
                for (int r = 0; r < AllAllocatableGprs.Length; r++)
                {
                    if ((claimedGprMask & (1u << (int)AllAllocatableGprs[r])) == 0)
                        unclaimedForHot1++;
                }

                int minCacheGprs = Math.Min(maxLiveGprs, 3);
                if (bufNeedsPtr[hot1] && unclaimedForHot1 - 1 >= minCacheGprs)
                {
                    for (int r = 0; r < AllAllocatableGprs.Length; r++)
                    {
                        var reg = AllAllocatableGprs[r];
                        if ((claimedGprMask & (1u << (int)reg)) == 0)
                        {
                            bufPtrReg[hot1] = (sbyte)reg;
                            claimedGprMask |= 1u << (int)reg;
                            unclaimedForHot1--;
                            anyCachedBuf = true;
                            break;
                        }
                    }
                }
                if (bufNeedsLen[hot1] && unclaimedForHot1 - 1 >= minCacheGprs)
                {
                    for (int r = 0; r < AllAllocatableGprs.Length; r++)
                    {
                        var reg = AllAllocatableGprs[r];
                        if ((claimedGprMask & (1u << (int)reg)) == 0)
                        {
                            bufLenReg[hot1] = (sbyte)reg;
                            claimedGprMask |= 1u << (int)reg;
                            unclaimedForHot1--;
                            anyCachedBuf = true;
                            break;
                        }
                    }
                }
            }

            // --- Hybrid Global Linear-Scan Register Allocator (O2/O3/Os/Oz) ---
            if (isLinearScan && valCount > 0)
            {
                int gprCandCount = 0;
                int fpCandCount = 0;
                for (int v = 0; v < valCount; v++)
                {
                    int defIdx = defIndex[v];
                    if (defIdx < 0 || lastUseIndex[v] <= defIdx) continue;
                    bool isHotArg = instrs[defIdx].Op == IrOp.Arg && valWeights[v] >= 8;
                    if (!vals[v].MustHome && !isHotArg) continue;
                    if (fn.ValueTypes[v] is IrType.F64 or IrType.F32) fpCandCount++;
                    else gprCandCount++;
                }

                if (gprCandCount > 0 || fpCandCount > 0)
                {
                    uint reservedCacheGprMask = 0;
                    int reserveTarget = Math.Min(maxLiveGprs, 3);
                    int reservedCount = 0;
                    for (int r = AllAllocatableGprs.Length - 1; r >= 0 && reservedCount < reserveTarget; r--)
                    {
                        uint bit = 1u << (int)AllAllocatableGprs[r];
                        if ((claimedGprMask & bit) == 0)
                        {
                            reservedCacheGprMask |= bit;
                            reservedCount++;
                        }
                    }
                    uint blockedGprMask = claimedGprMask | reservedCacheGprMask;

                    int ExtendEndForLoops(int start, int end)
                    {
                        if (backEdges is null) return end;
                        bool changed = true;
                        while (changed)
                        {
                            changed = false;
                            for (int e = 0; e < backEdges.Count; e++)
                            {
                                var (lp, be) = backEdges[e];
                                if (start <= be && end >= lp && be > end)
                                {
                                    end = be;
                                    changed = true;
                                }
                            }
                        }
                        return end;
                    }

                    if (gprCandCount > 0)
                    {
                        Span<byte> csGpr = stackalloc byte[9];
                        int csGprCount = 0;
                        // X20 is saved for free alongside X19 (RegCtx), followed by callee-saved X21..X28.
                        for (int r = (int)Arm64Reg.X20; r <= (int)Arm64Reg.X28; r++)
                        {
                            if ((blockedGprMask & (1u << r)) == 0) csGpr[csGprCount++] = (byte)r;
                        }

                        if (csGprCount > 0)
                        {
                            Span<LiveInterval> gprIntervals = gprCandCount <= 64 ? stackalloc LiveInterval[gprCandCount] : new LiveInterval[gprCandCount];
                            int gi = 0;
                            for (int v = 0; v < valCount; v++)
                            {
                                int defIdx = defIndex[v];
                                if (defIdx < 0 || lastUseIndex[v] <= defIdx) continue;
                                bool isHotArg = instrs[defIdx].Op == IrOp.Arg && valWeights[v] >= 8;
                                if (!vals[v].MustHome && !isHotArg) continue;
                                if (fn.ValueTypes[v] is IrType.F64 or IrType.F32) continue;

                                int extEnd = ExtendEndForLoops(defIdx, lastUseIndex[v]);
                                bool crossesCall = callPrefix[extEnd] != callPrefix[defIdx + 1];
                                gprIntervals[gi++] = new LiveInterval
                                {
                                    ValId = v,
                                    Start = defIdx,
                                    End = extEnd,
                                    Weight = valWeights[v],
                                    CrossesCall = crossesCall,
                                    AssignedReg = -1,
                                };
                            }
                            RunLinearScan(gprIntervals.Slice(0, gi), ReadOnlySpan<byte>.Empty, csGpr.Slice(0, csGprCount), minCalleeSaveWeight: 2, vals, ref claimedGprMask);
                        }
                    }

                    if (fpCandCount > 0)
                    {
                        Span<byte> volFp = stackalloc byte[8];
                        int volFpCount = 0;
                        for (int r = (int)Arm64FpReg.D16; r <= (int)Arm64FpReg.D23; r++)
                        {
                            if ((claimedFpMask & (1u << r)) == 0) volFp[volFpCount++] = (byte)r;
                        }

                        Span<byte> csFp = stackalloc byte[8];
                        int csFpCount = 0;
                        for (int r = (int)Arm64FpReg.D8; r <= (int)Arm64FpReg.D15; r++)
                        {
                            if ((claimedFpMask & (1u << r)) == 0) csFp[csFpCount++] = (byte)r;
                        }

                        if (volFpCount > 0 || csFpCount > 0)
                        {
                            Span<LiveInterval> fpIntervals = fpCandCount <= 64 ? stackalloc LiveInterval[fpCandCount] : new LiveInterval[fpCandCount];
                            int fi = 0;
                            for (int v = 0; v < valCount; v++)
                            {
                                int defIdx = defIndex[v];
                                if (defIdx < 0 || lastUseIndex[v] <= defIdx) continue;
                                bool isHotArg = instrs[defIdx].Op == IrOp.Arg && valWeights[v] >= 8;
                                if (!vals[v].MustHome && !isHotArg) continue;
                                if (fn.ValueTypes[v] is not (IrType.F64 or IrType.F32)) continue;

                                int extEnd = ExtendEndForLoops(defIdx, lastUseIndex[v]);
                                bool crossesCall = callPrefix[extEnd] != callPrefix[defIdx + 1];
                                fpIntervals[fi++] = new LiveInterval
                                {
                                    ValId = v,
                                    Start = defIdx,
                                    End = extEnd,
                                    Weight = valWeights[v],
                                    CrossesCall = crossesCall,
                                    AssignedReg = -1,
                                };
                            }
                            RunLinearScan(fpIntervals.Slice(0, fi), volFp.Slice(0, volFpCount), csFp.Slice(0, csFpCount), minCalleeSaveWeight: 4, vals, ref claimedFpMask);
                        }
                    }
                }
            }

            // Allocate stack slots AFTER LSRA so globally-allocated values consume zero frame space.
            for (int v = 0; v < valCount; v++)
            {
                if (vals[v].MustHome)
                {
                    vals[v].SpOffset = nextSpOff;
                    nextSpOff += 8;
                }
            }
            for (int v = 0; v < valCount; v++)
            {
                int defIdx = defIndex[v];
                if (!vals[v].MustHome && vals[v].GlobalRegPlusOne == 0 && vals[v].RemainingUses > 0
                    && (defIdx < 0 || instrs[defIdx].Op is not (IrOp.Arg or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)))
                {
                    vals[v].SpOffset = nextSpOff;
                    nextSpOff += 8;
                }
            }

            int unclaimedAllocGprs = 0;
            for (int r = 0; r < AllAllocatableGprs.Length; r++)
            {
                if ((claimedGprMask & (1u << (int)AllAllocatableGprs[r])) == 0)
                    unclaimedAllocGprs++;
            }

            int availGprCount = Math.Min(unclaimedAllocGprs, maxLiveGprs);
            if (availGprCount == 0)
            {
                cacheGprs = Array.Empty<Arm64Reg>();
            }
            else if (unclaimedAllocGprs == AllAllocatableGprs.Length && availGprCount == AllAllocatableGprs.Length)
            {
                cacheGprs = AllAllocatableGprs;
            }
            else
            {
                cacheGprs = new Arm64Reg[availGprCount];
                int cgIdx = 0;
                for (int r = 0; r < AllAllocatableGprs.Length && cgIdx < availGprCount; r++)
                {
                    if ((claimedGprMask & (1u << (int)AllAllocatableGprs[r])) == 0)
                        cacheGprs[cgIdx++] = AllAllocatableGprs[r];
                }
            }

            cacheFps = AllAllocatableFps;
        }

        uint usedGprMask = claimedGprMask;
        for (int r = 0; r < cacheGprs.Length; r++)
            usedGprMask |= 1u << (int)cacheGprs[r];

        bool savePair21_22 = (usedGprMask & ((1u << (int)Arm64Reg.X21) | (1u << (int)Arm64Reg.X22))) != 0;
        bool savePair23_24 = (usedGprMask & ((1u << (int)Arm64Reg.X23) | (1u << (int)Arm64Reg.X24))) != 0;
        bool savePair25_26 = (usedGprMask & ((1u << (int)Arm64Reg.X25) | (1u << (int)Arm64Reg.X26))) != 0;
        bool savePair27_28 = (usedGprMask & ((1u << (int)Arm64Reg.X27) | (1u << (int)Arm64Reg.X28))) != 0;

        bool saveFp8_9   = (claimedFpMask & ((1u << (int)Arm64FpReg.D8)  | (1u << (int)Arm64FpReg.D9))) != 0;
        bool saveFp10_11 = (claimedFpMask & ((1u << (int)Arm64FpReg.D10) | (1u << (int)Arm64FpReg.D11))) != 0;
        bool saveFp12_13 = (claimedFpMask & ((1u << (int)Arm64FpReg.D12) | (1u << (int)Arm64FpReg.D13))) != 0;
        bool saveFp14_15 = (claimedFpMask & ((1u << (int)Arm64FpReg.D14) | (1u << (int)Arm64FpReg.D15))) != 0;

        int savedPairs = 2 // FP/LR + X19/X20
            + (savePair21_22 ? 1 : 0)
            + (savePair23_24 ? 1 : 0)
            + (savePair25_26 ? 1 : 0)
            + (savePair27_28 ? 1 : 0)
            + (saveFp8_9 ? 1 : 0)
            + (saveFp10_11 ? 1 : 0)
            + (saveFp12_13 ? 1 : 0)
            + (saveFp14_15 ? 1 : 0);
        int savedRegsSize = savedPairs * 16;

        int localAreaSize = (nextSpOff + 15) & ~15;

        // Labels
        var irLabels = fn.LabelCount == 0 ? Array.Empty<int>() : new int[fn.LabelCount];
        for (int l = 0; l < fn.LabelCount; l++) irLabels[l] = asm.CreateLabel();
        int lblSelfTailEntry = hasSelfTailCall ? asm.CreateLabel() : -1;
        int lblEpilogueDec = asm.CreateLabel();
        int lblEpilogueNoDec = asm.CreateLabel();
        int lblTrapStackOverflow = asm.CreateLabel();
        int lblTrapDivZero = asm.CreateLabel();
        int lblTrapIntOverflow = asm.CreateLabel();
        int lblTrapInvalidBuf = asm.CreateLabel();
        int lblTrapReadOnlyBuf = asm.CreateLabel();
        int lblTrapBufOob = asm.CreateLabel();
        int lblTrapDataOob = asm.CreateLabel();
        int lblTrapFuel = asm.CreateLabel();
        int lblTrapNullRef = asm.CreateLabel();
        int lblTrapTypeMismatch = asm.CreateLabel();

        var gprOwner = cacheGprs.Length == 0 ? Array.Empty<int>() : new int[cacheGprs.Length];
        var fpOwner = cacheFps.Length == 0 ? Array.Empty<int>() : new int[cacheFps.Length];
        if (gprOwner.Length > 0) Array.Fill(gprOwner, -1);
        if (fpOwner.Length > 0) Array.Fill(fpOwner, -1);

        List<(int TableLabel, int[] TargetIrLabels)>? pendingSwitchTables = null;

        // --- Prologue ---
        asm.StpPre(Arm64Reg.Fp, Arm64Reg.Lr, Arm64Reg.Sp, -savedRegsSize);
        asm.Mov64(Arm64Reg.Fp, Arm64Reg.Sp);
        asm.Stp(Arm64Reg.X19, Arm64Reg.X20, Arm64Reg.Sp, 16);
        int pairDisp = 32;
        int off21_22 = 0, off23_24 = 0, off25_26 = 0, off27_28 = 0;
        int offFp8_9 = 0, offFp10_11 = 0, offFp12_13 = 0, offFp14_15 = 0;
        if (savePair21_22) { off21_22 = pairDisp; asm.Stp(Arm64Reg.X21, Arm64Reg.X22, Arm64Reg.Sp, pairDisp); pairDisp += 16; }
        if (savePair23_24) { off23_24 = pairDisp; asm.Stp(Arm64Reg.X23, Arm64Reg.X24, Arm64Reg.Sp, pairDisp); pairDisp += 16; }
        if (savePair25_26) { off25_26 = pairDisp; asm.Stp(Arm64Reg.X25, Arm64Reg.X26, Arm64Reg.Sp, pairDisp); pairDisp += 16; }
        if (savePair27_28) { off27_28 = pairDisp; asm.Stp(Arm64Reg.X27, Arm64Reg.X28, Arm64Reg.Sp, pairDisp); pairDisp += 16; }
        if (saveFp8_9)     { offFp8_9 = pairDisp; asm.StpFp(Arm64FpReg.D8, Arm64FpReg.D9, Arm64Reg.Sp, pairDisp); pairDisp += 16; }
        if (saveFp10_11)   { offFp10_11 = pairDisp; asm.StpFp(Arm64FpReg.D10, Arm64FpReg.D11, Arm64Reg.Sp, pairDisp); pairDisp += 16; }
        if (saveFp12_13)   { offFp12_13 = pairDisp; asm.StpFp(Arm64FpReg.D12, Arm64FpReg.D13, Arm64Reg.Sp, pairDisp); pairDisp += 16; }
        if (saveFp14_15)   { offFp14_15 = pairDisp; asm.StpFp(Arm64FpReg.D14, Arm64FpReg.D15, Arm64Reg.Sp, pairDisp); }

        if (localAreaSize > 0)
            asm.SubSp(localAreaSize, isWindows, Tmp0);

        // Save ctx & used incoming args X1..X4 + ExtraArgs[4..7]
        asm.Mov64(RegCtx, Arm64Reg.X0);
        if ((argUsedMask & 1u) != 0) asm.Str64(Arm64Reg.X1, Arm64Reg.Sp, argsBaseOff);
        if ((argUsedMask & 2u) != 0) asm.Str64(Arm64Reg.X2, Arm64Reg.Sp, argsBaseOff + 8);
        if ((argUsedMask & 4u) != 0) asm.Str64(Arm64Reg.X3, Arm64Reg.Sp, argsBaseOff + 16);
        if ((argUsedMask & 8u) != 0) asm.Str64(Arm64Reg.X4, Arm64Reg.Sp, argsBaseOff + 24);

        if (tierCounterAddress != 0)
        {
            asm.MovImm64(TmpAddr, tierCounterAddress);
            asm.Ldr64(Tmp0, TmpAddr, 0);
            asm.SubImm64(Tmp0, Tmp0, 1);
            asm.Str64(Tmp0, TmpAddr, 0);
        }

        if ((argUsedMask & 0xF0u) != 0)
        {
            for (int a = 4; a < paramCount && a < 8; a++)
            {
                if ((argUsedMask & (1u << a)) != 0)
                {
                    asm.Ldr64(Tmp0, RegCtx, NativeExecContext.OffsetExtraArgs + (a - 4) * 8);
                    asm.Str64(Tmp0, Arm64Reg.Sp, argsBaseOff + a * 8);
                }
            }
        }

        // Guarded non-trapping prologue loads for cached buffer pointers & byte lengths
        if (anyCachedBuf)
        {
            int lblBufCacheDone = asm.CreateLabel();
            asm.Ldr64(Tmp4, RegCtx, NativeExecContext.OffsetBuffers);
            asm.Ldr32(Tmp0, RegCtx, NativeExecContext.OffsetBufferCount);
            for (int b = 0; b < MaxCachedBuffers; b++)
            {
                if (bufPtrReg[b] < 0 && bufLenReg[b] < 0)
                    continue;
                asm.CmpImm(false, Tmp0, b);
                asm.BCond(Arm64Cond.Ls, lblBufCacheDone);
                int descOff = b * NativeBufferDescriptor.StructSize;
                if (bufPtrReg[b] >= 0)
                    asm.Ldr64((Arm64Reg)bufPtrReg[b], Tmp4, descOff + NativeBufferDescriptor.OffsetPtr);
                if (bufLenReg[b] >= 0)
                    asm.Ldr32((Arm64Reg)bufLenReg[b], Tmp4, descOff + NativeBufferDescriptor.OffsetByteLength);
            }
            asm.BindLabel(lblBufCacheDone);
        }

        // Recursion depth guard (only needed if this function calls or can be called via CallLocal/TailCallLocal)
        if (needsRecursionGuard)
        {
            asm.Ldr32(Tmp0, RegCtx, NativeExecContext.OffsetRecursionDepth);
            asm.Ldr32(Tmp1, RegCtx, NativeExecContext.OffsetMaxRecursionDepth);
            asm.Cmp(false, Tmp0, Tmp1);
            asm.BCond(Arm64Cond.Ge, lblTrapStackOverflow);
            asm.AddImm32(Tmp0, Tmp0, 1);
            asm.Str32(Tmp0, RegCtx, NativeExecContext.OffsetRecursionDepth);
        }

        if (hasSelfTailCall)
        {
            if (alignHotLoops) asm.Align(16);
            asm.BindLabel(lblSelfTailEntry);
        }

        // Zero-initialize locals that are used and not unconditionally overwritten in the entry block before any read
        for (int loc = 0; loc < localHomes.Length; loc++)
        {
            if (localWeights[loc] == 0)
                continue;
            if ((uint)loc < 64 && (localInitBeforeRead & (1UL << loc)) != 0)
                continue;

            ref readonly var lh = ref localHomes[loc];
            if (lh.Kind == LocalHomeKind.PinnedGpr)
                asm.MovImm64((Arm64Reg)lh.Reg, 0);
            else if (lh.Kind == LocalHomeKind.PinnedFp)
                asm.FmovFromGpr((Arm64FpReg)lh.Reg, Arm64Reg.Xzr);
            else
                StoreStack64(Arm64Reg.Xzr, lh.SpOffset);
        }

        // --- Helpers for stack slots (handles >32KB offsets cleanly too) ---

        void LoadStack64(Arm64Reg dst, int spOff)
        {
            if (spOff <= 32760) asm.Ldr64(dst, Arm64Reg.Sp, spOff);
            else { asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.Ldr64(dst, TmpAddr, 0); }
        }

        void LoadStack32(Arm64Reg dst, int spOff)
        {
            if (spOff <= 16380) asm.Ldr32(dst, Arm64Reg.Sp, spOff);
            else { asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.Ldr32(dst, TmpAddr, 0); }
        }

        void StoreStack64(Arm64Reg src, int spOff)
        {
            if (spOff <= 32760) asm.Str64(src, Arm64Reg.Sp, spOff);
            else
            {
                if (src == TmpAddr) throw new InvalidOperationException("ARM64 StoreStack64 source register cannot alias TmpAddr.");
                asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.Str64(src, TmpAddr, 0);
            }
        }

        void StoreStack32(Arm64Reg src, int spOff)
        {
            if (spOff <= 16380) asm.Str32(src, Arm64Reg.Sp, spOff);
            else
            {
                if (src == TmpAddr) throw new InvalidOperationException("ARM64 StoreStack32 source register cannot alias TmpAddr.");
                asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.Str32(src, TmpAddr, 0);
            }
        }

        void LoadStackF32(Arm64FpReg dst, int spOff)
        {
            if (spOff <= 16380) asm.LdrF32(dst, Arm64Reg.Sp, spOff);
            else { asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.LdrF32(dst, TmpAddr, 0); }
        }

        void StoreStackF32(Arm64FpReg src, int spOff)
        {
            if (spOff <= 16380) asm.StrF32(src, Arm64Reg.Sp, spOff);
            else { asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.StrF32(src, TmpAddr, 0); }
        }

        void LoadStackF64(Arm64FpReg dst, int spOff)
        {
            if (spOff <= 32760) asm.LdrF64(dst, Arm64Reg.Sp, spOff);
            else { asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.LdrF64(dst, TmpAddr, 0); }
        }

        void StoreStackF64(Arm64FpReg src, int spOff)
        {
            if (spOff <= 32760) asm.StrF64(src, Arm64Reg.Sp, spOff);
            else { asm.MovImm64(TmpAddr, spOff); asm.AddSp(TmpAddr, Arm64Reg.Sp, TmpAddr); asm.StrF64(src, TmpAddr, 0); }
        }

        void EmitRestoreFrameAndPop()
        {
            if (localAreaSize > 0)
                asm.Mov64(Arm64Reg.Sp, Arm64Reg.Fp);
            if (saveFp14_15)   asm.LdpFp(Arm64FpReg.D14, Arm64FpReg.D15, Arm64Reg.Sp, offFp14_15);
            if (saveFp12_13)   asm.LdpFp(Arm64FpReg.D12, Arm64FpReg.D13, Arm64Reg.Sp, offFp12_13);
            if (saveFp10_11)   asm.LdpFp(Arm64FpReg.D10, Arm64FpReg.D11, Arm64Reg.Sp, offFp10_11);
            if (saveFp8_9)     asm.LdpFp(Arm64FpReg.D8, Arm64FpReg.D9, Arm64Reg.Sp, offFp8_9);
            if (savePair27_28) asm.Ldp(Arm64Reg.X27, Arm64Reg.X28, Arm64Reg.Sp, off27_28);
            if (savePair25_26) asm.Ldp(Arm64Reg.X25, Arm64Reg.X26, Arm64Reg.Sp, off25_26);
            if (savePair23_24) asm.Ldp(Arm64Reg.X23, Arm64Reg.X24, Arm64Reg.Sp, off23_24);
            if (savePair21_22) asm.Ldp(Arm64Reg.X21, Arm64Reg.X22, Arm64Reg.Sp, off21_22);
            asm.Ldp(Arm64Reg.X19, Arm64Reg.X20, Arm64Reg.Sp, 16);
            asm.LdpPost(Arm64Reg.Fp, Arm64Reg.Lr, Arm64Reg.Sp, savedRegsSize);
        }

        void FreeValueIfDead(int v)
        {
            if (v < 0) return;
            vals[v].RemainingUses--;
            if (vals[v].RemainingUses <= 0)
            {
                if (vals[v].Kind == ValKind.Gpr)
                {
                    int slot = vals[v].Slot;
                    if (slot >= 0 && gprOwner[slot] == v) gprOwner[slot] = -1;
                }
                else if (vals[v].Kind == ValKind.Fp)
                {
                    int slot = vals[v].Slot;
                    if (slot >= 0 && fpOwner[slot] == v) fpOwner[slot] = -1;
                }
            }
        }

        void SpillAllLiveRegs()
        {
            for (int s = 0; s < gprOwner.Length; s++)
            {
                int v = gprOwner[s];
                if (v >= 0)
                {
                    if (vals[v].RemainingUses > 0 && vals[v].Kind == ValKind.Gpr)
                    {
                        StoreStack64(cacheGprs[s], vals[v].SpOffset);
                        vals[v].Kind = ValKind.Stack;
                    }
                    gprOwner[s] = -1;
                }
            }
            for (int s = 0; s < fpOwner.Length; s++)
            {
                int v = fpOwner[s];
                if (v >= 0)
                {
                    if (vals[v].RemainingUses > 0 && vals[v].Kind == ValKind.Fp)
                    {
                        if (fn.ValueTypes[v] == IrType.F32)
                            StoreStackF32(cacheFps[s], vals[v].SpOffset);
                        else
                            StoreStackF64(cacheFps[s], vals[v].SpOffset);
                        vals[v].Kind = ValKind.Stack;
                    }
                    fpOwner[s] = -1;
                }
            }
        }

        bool IsConstI32(int v, out int imm)
        {
            if (vals[v].Kind == ValKind.ConstI32) { imm = (int)vals[v].ConstVal; return true; }
            imm = 0; return false;
        }

        bool IsConstI64(int v, out long imm)
        {
            if (vals[v].Kind == ValKind.ConstI64) { imm = vals[v].ConstVal; return true; }
            imm = 0; return false;
        }

        bool IsConstF32(int v, out float imm)
        {
            if (vals[v].Kind == ValKind.ConstF32) { imm = BitConverter.Int32BitsToSingle((int)vals[v].ConstVal); return true; }
            imm = 0; return false;
        }

        bool IsConstF64(int v, out double imm)
        {
            if (vals[v].Kind == ValKind.ConstF64) { imm = BitConverter.Int64BitsToDouble(vals[v].ConstVal); return true; }
            imm = 0; return false;
        }

        void DefineConstI32(int dest, int imm)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            if (vals[dest].MustHome || vals[dest].GlobalRegPlusOne != 0) { asm.MovImm32(Tmp0, imm); DefineGprResult(dest, Tmp0, false); }
            else { vals[dest].Kind = ValKind.ConstI32; vals[dest].ConstVal = imm; }
        }

        void DefineConstI64(int dest, long imm)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            if (vals[dest].MustHome || vals[dest].GlobalRegPlusOne != 0) { asm.MovImm64(Tmp0, imm); DefineGprResult(dest, Tmp0, true); }
            else { vals[dest].Kind = ValKind.ConstI64; vals[dest].ConstVal = imm; }
        }

        void DefineConstF32(int dest, float imm)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            int bits = BitConverter.SingleToInt32Bits(imm);
            if (vals[dest].MustHome || vals[dest].GlobalRegPlusOne != 0)
            {
                if (bits == 0) asm.FmovF32FromGpr32(FpTmp0, Arm64Reg.Xzr);
                else { asm.MovImm32(Tmp0, bits); asm.FmovF32FromGpr32(FpTmp0, Tmp0); }
                DefineFpResult(dest, FpTmp0);
            }
            else
            {
                vals[dest].Kind = ValKind.ConstF32;
                vals[dest].ConstVal = (uint)bits;
            }
        }

        void DefineConstF64(int dest, double imm)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            long bits = BitConverter.DoubleToInt64Bits(imm);
            if (vals[dest].MustHome || vals[dest].GlobalRegPlusOne != 0)
            {
                if (bits == 0) asm.FmovFromGpr(FpTmp0, Arm64Reg.Xzr);
                else { asm.MovImm64(Tmp0, bits); asm.FmovFromGpr(FpTmp0, Tmp0); }
                DefineFpResult(dest, FpTmp0);
            }
            else
            {
                vals[dest].Kind = ValKind.ConstF64;
                vals[dest].ConstVal = bits;
            }
        }

        void LoadGprInto(int v, Arm64Reg target, bool is64)
        {
            ref var st = ref vals[v];
            switch (st.Kind)
            {
                case ValKind.ConstI32: asm.MovImm32(target, (int)st.ConstVal); break;
                case ValKind.ConstI64: asm.MovImm64(target, st.ConstVal); break;
                case ValKind.Gpr:
                case ValKind.FixedGpr:
                    if (is64) asm.Mov64(target, (Arm64Reg)st.Reg);
                    else if ((Arm64Reg)st.Reg != target) asm.Mov32(target, (Arm64Reg)st.Reg);
                    break;
                case ValKind.Stack:
                    if (is64) LoadStack64(target, st.SpOffset);
                    else LoadStack32(target, st.SpOffset);
                    break;
                default:
                    throw new InvalidOperationException($"ARM64 value v{v} invalid kind {st.Kind}.");
            }
            FreeValueIfDead(v);
        }

        Arm64Reg GetGprOrLoad(int v, Arm64Reg fallback, bool is64)
        {
            ref var st = ref vals[v];
            if (st.Kind is ValKind.Gpr or ValKind.FixedGpr)
            {
                var reg = (Arm64Reg)st.Reg;
                FreeValueIfDead(v);
                return reg;
            }
            LoadGprInto(v, fallback, is64);
            return fallback;
        }

        void LoadFp32Into(int v, Arm64FpReg target)
        {
            ref var st = ref vals[v];
            switch (st.Kind)
            {
                case ValKind.ConstF32:
                    if ((int)st.ConstVal == 0)
                        asm.FmovF32FromGpr32(target, Arm64Reg.Xzr);
                    else
                    {
                        asm.MovImm32(Tmp0, (int)st.ConstVal);
                        asm.FmovF32FromGpr32(target, Tmp0);
                    }
                    break;
                case ValKind.Fp:
                case ValKind.FixedFp:
                    asm.FmovF32(target, (Arm64FpReg)st.Reg);
                    break;
                case ValKind.Stack:
                    LoadStackF32(target, st.SpOffset);
                    break;
                default:
                    throw new InvalidOperationException($"ARM64 F32 value v{v} invalid kind {st.Kind}.");
            }
            FreeValueIfDead(v);
        }

        void LoadFpInto(int v, Arm64FpReg target)
        {
            ref var st = ref vals[v];
            switch (st.Kind)
            {
                case ValKind.ConstF64:
                    if (st.ConstVal == 0)
                        asm.FmovFromGpr(target, Arm64Reg.Xzr);
                    else
                    {
                        asm.MovImm64(Tmp0, st.ConstVal);
                        asm.FmovFromGpr(target, Tmp0);
                    }
                    break;
                case ValKind.Fp:
                case ValKind.FixedFp:
                    asm.Fmov(target, (Arm64FpReg)st.Reg);
                    break;
                case ValKind.Stack:
                    LoadStackF64(target, st.SpOffset);
                    break;
                default:
                    throw new InvalidOperationException($"ARM64 F64 value v{v} invalid kind {st.Kind}.");
            }
            FreeValueIfDead(v);
        }

        bool CanAliasPinnedLocal(int defIdx, int localIdx, int lastUse)
        {
            if (lastUse <= defIdx || lastUse - defIdx > 32) return false;
            for (int k = defIdx + 1; k <= lastUse; k++)
            {
                var op = instrs[k].Op;
                if (op is IrOp.Label or IrOp.Jump or IrOp.Switch or IrOp.Return or IrOp.Trap
                    or IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper
                    or IrOp.MatchBytes or IrOp.CopyDataToBuf or IrOp.FindCharU16 or IrOp.FindCharRangeU16 or IrOp.FindCharBitmapU16
                    or IrOp.SkipCharRangeU16 or IrOp.SkipCharBitmapU16 or IrOp.FindByteU8
                    || NativeMathTable.IsTranscendental(op))
                    return false;
                if (k < lastUse && op == IrOp.StoreLocal && instrs[k].Src0 == localIdx)
                    return false;
            }
            return true;
        }

        void DefineGprResult(int dest, Arm64Reg src, bool is64)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;

            if (vals[dest].GlobalRegPlusOne != 0)
            {
                var gReg = (Arm64Reg)(vals[dest].GlobalRegPlusOne - 1);
                if (is64) asm.Mov64(gReg, src);
                else if (gReg != src) asm.Mov32(gReg, src);
                vals[dest].Kind = ValKind.FixedGpr;
                vals[dest].Reg = (byte)gReg;
                return;
            }

            if (vals[dest].MustHome)
            {
                if (is64) StoreStack64(src, vals[dest].SpOffset);
                else { asm.Sxtw(Tmp4, src); StoreStack64(Tmp4, vals[dest].SpOffset); }
                vals[dest].Kind = ValKind.Stack;
                return;
            }

            for (int s = 0; s < cacheGprs.Length; s++)
            {
                if (gprOwner[s] == -1)
                {
                    gprOwner[s] = dest;
                    if (is64) asm.Mov64(cacheGprs[s], src);
                    else if (cacheGprs[s] != src) asm.Mov32(cacheGprs[s], src);
                    vals[dest].Kind = ValKind.Gpr;
                    vals[dest].Reg = (byte)cacheGprs[s];
                    vals[dest].Slot = (sbyte)s;
                    return;
                }
            }

            StoreStack64(src, vals[dest].SpOffset);
            vals[dest].Kind = ValKind.Stack;
        }

        void DefineFpResult(int dest, Arm64FpReg src)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            bool isF32 = fn.ValueTypes[dest] == IrType.F32;

            if (vals[dest].GlobalRegPlusOne != 0)
            {
                var gFp = (Arm64FpReg)(vals[dest].GlobalRegPlusOne - 1);
                if (isF32) asm.FmovF32(gFp, src);
                else asm.Fmov(gFp, src);
                vals[dest].Kind = ValKind.FixedFp;
                vals[dest].Reg = (byte)gFp;
                return;
            }

            if (vals[dest].MustHome)
            {
                if (isF32) StoreStackF32(src, vals[dest].SpOffset);
                else StoreStackF64(src, vals[dest].SpOffset);
                vals[dest].Kind = ValKind.Stack;
                return;
            }

            for (int s = 0; s < cacheFps.Length; s++)
            {
                if (fpOwner[s] == -1)
                {
                    fpOwner[s] = dest;
                    if (isF32) asm.FmovF32(cacheFps[s], src);
                    else asm.Fmov(cacheFps[s], src);
                    vals[dest].Kind = ValKind.Fp;
                    vals[dest].Reg = (byte)cacheFps[s];
                    vals[dest].Slot = (sbyte)s;
                    return;
                }
            }

            if (isF32) StoreStackF32(src, vals[dest].SpOffset);
            else StoreStackF64(src, vals[dest].SpOffset);
            vals[dest].Kind = ValKind.Stack;
        }

        bool TryFuseShiftedAlu(int curIdx, int shiftDest, int srcVal, bool is64, int shiftType, int shift)
        {
            if (!enablePeepholes || shift == 0 || shiftDest < 0
                || vals[shiftDest].RemainingUses != 1 || vals[shiftDest].MustHome || vals[shiftDest].GlobalRegPlusOne != 0
                || curIdx + 1 >= instrs.Length)
                return false;

            ref readonly var next = ref instrs[curIdx + 1];
            bool isCommutative = is64
                ? next.Op is IrOp.AddI64 or IrOp.AndI64 or IrOp.OrI64 or IrOp.XorI64
                : next.Op is IrOp.AddI32 or IrOp.AndI32 or IrOp.OrI32 or IrOp.XorI32;
            bool isSub = next.Op == (is64 ? IrOp.SubI64 : IrOp.SubI32);
            if (!isCommutative && !isSub)
                return false;

            int otherVal;
            if (isSub)
            {
                if (next.Src1 != shiftDest || next.Src0 == shiftDest) return false;
                otherVal = next.Src0;
            }
            else
            {
                if (next.Src0 == next.Src1) return false;
                if (next.Src0 == shiftDest) otherVal = next.Src1;
                else if (next.Src1 == shiftDest) otherVal = next.Src0;
                else return false;
            }

            var shiftedReg = GetGprOrLoad(srcVal, Tmp1, is64);
            var otherReg = GetGprOrLoad(otherVal, Tmp0, is64);
            switch (next.Op)
            {
                case IrOp.AddI32: case IrOp.AddI64: asm.AddShifted(is64, Tmp0, otherReg, shiftedReg, shiftType, shift); break;
                case IrOp.SubI32: case IrOp.SubI64: asm.SubShifted(is64, Tmp0, otherReg, shiftedReg, shiftType, shift); break;
                case IrOp.AndI32: case IrOp.AndI64: asm.AndShifted(is64, Tmp0, otherReg, shiftedReg, shiftType, shift); break;
                case IrOp.OrI32:  case IrOp.OrI64:  asm.OrrShifted(is64, Tmp0, otherReg, shiftedReg, shiftType, shift); break;
                case IrOp.XorI32: case IrOp.XorI64: asm.EorShifted(is64, Tmp0, otherReg, shiftedReg, shiftType, shift); break;
            }
            vals[shiftDest].RemainingUses = 0;
            DefineGprResult(next.Dest, Tmp0, is64);
            return true;
        }

        // Dominating-entry & intra-block immutable buffer metadata check hoisting (100% trap-order preserving).
        ulong entryValidBufMask = 0;
        ulong entryWritableBufMask = 0;
        ulong curValidBufMask = 0;
        ulong curWritableBufMask = 0;
        bool stillInDominatingEntry = true;

        var entryMinByteLen = localBce ? new int[MaxCachedBuffers] : Array.Empty<int>();
        var curMinByteLen = localBce ? new int[MaxCachedBuffers] : Array.Empty<int>();
        var curCheckedDyn = localBce ? new CheckedDynEntry[4] : Array.Empty<CheckedDynEntry>();
        int curCheckedDynCount = 0;
        var curBoundedVals = fullBce ? new BoundedValEntry[8] : Array.Empty<BoundedValEntry>();
        int curBoundedCount = 0;
        int fusedShlDest = -1;
        int fusedShlIdxVal = -1;
        int fusedShlShift = 0;

        void ResetBlockBufferState(bool restoreEntryMetadata)
        {
            if (restoreEntryMetadata)
            {
                curValidBufMask = entryValidBufMask;
                curWritableBufMask = entryWritableBufMask;
                for (int b = 0; b < curMinByteLen.Length; b++)
                    curMinByteLen[b] = entryMinByteLen[b];
            }
            curCheckedDynCount = 0;
            curBoundedCount = 0;
            fusedShlDest = -1;
        }

        bool IsProvenNonNegVal(int v, ReadOnlySpan<int> defIdxSpan)
        {
            if ((uint)v >= (uint)valCount) return false;
            if (IsConstI32(v, out int cImm)) return cImm >= 0;
            int d = defIdxSpan[v];
            if (d < 0) return false;
            ref readonly var di = ref instrs[d];
            if (di.Op == IrOp.LoadLocal)
                return (uint)di.Src0 < 64 && (nonNegLocalsMask & (1UL << di.Src0)) != 0;
            if (di.Op is IrOp.BufLen or IrOp.DataLen or IrOp.BufLoadU8 or IrOp.BufLoadU16
                or IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.DataLoadU8 or IrOp.DataLoadU16
                or IrOp.ClzI32 or IrOp.CtzI32 or IrOp.PopcntI32)
                return true;
            if (di.Op == IrOp.AndI32)
                return (IsConstI32(di.Src0, out int a0) && a0 >= 0) || (IsConstI32(di.Src1, out int a1) && a1 >= 0);
            if (di.Op == IrOp.ShrUI32)
                return IsConstI32(di.Src1, out int sh) && (sh & 31) >= 1;
            return false;
        }

        void RecordBoundsFromBranchFallthrough(IrOp cmpOp, int src0, int src1, bool branchIfTrue, ReadOnlySpan<int> defIdxSpan)
        {
            if (!fullBce) return;
            if (!TryDecodeBufBound(cmpOp, src0, src1, branchIfTrue, bufLenInfo,
                out int bVal, out int bBuf, out byte bShift, out int bSub, out bool bStrictLt, out bool bUnsigned))
                return;

            long margin = (long)bSub + (bStrictLt ? 1 : 0);
            long maxBytes = margin << bShift;
            int maxValidBytes = maxBytes > int.MaxValue ? int.MaxValue : (int)maxBytes;
            bool needsNonNeg = !bUnsigned && !IsProvenNonNegVal(bVal, defIdxSpan);

            for (int k = 0; k < curBoundedCount; k++)
            {
                if (curBoundedVals[k].ValId == bVal && curBoundedVals[k].BufId == bBuf && curBoundedVals[k].Shift == bShift)
                {
                    if (maxValidBytes > curBoundedVals[k].MaxValidBytes)
                        curBoundedVals[k].MaxValidBytes = maxValidBytes;
                    if (!needsNonNeg)
                        curBoundedVals[k].NeedsNonNegCheck = false;
                    return;
                }
            }

            int slot = curBoundedCount < curBoundedVals.Length ? curBoundedCount++ : curBoundedVals.Length - 1;
            curBoundedVals[slot] = new BoundedValEntry
            {
                ValId = bVal,
                BufId = bBuf,
                Shift = bShift,
                MaxValidBytes = maxValidBytes,
                NeedsNonNegCheck = needsNonNeg,
            };
        }

        void EmitCheckedBufferExistence(int bufId)
        {
            ulong bit = localBce && (uint)bufId < 64 ? (1UL << bufId) : 0UL;
            if (bit == 0 || (curValidBufMask & bit) == 0)
            {
                asm.Ldr32(Tmp0, RegCtx, NativeExecContext.OffsetBufferCount);
                if (bufId <= 4095)
                {
                    asm.CmpImm(false, Tmp0, bufId);
                }
                else
                {
                    asm.MovImm32(Tmp2, bufId);
                    asm.Cmp(false, Tmp0, Tmp2);
                }
                asm.BCond(Arm64Cond.Ls, lblTrapInvalidBuf); // BufferCount <= bufId
                if (bit != 0)
                {
                    curValidBufMask |= bit;
                    if (stillInDominatingEntry) entryValidBufMask |= bit;
                }
            }
        }

        // Prepares ARM64 addressing for a bounds-checked buffer load/store/window with exact trap ordering:
        // InvalidBufferId -> ReadOnlyBuffer -> BufferOutOfBounds.
        // Returns false if a constant offset is statically proven out-of-bounds (B(lblTrapBufOob) already emitted).
        bool TryPrepareBufferAccess(
            int bufId,
            int offsetValId,
            int width,
            int align,
            bool isWrite,
            bool isWindow,
            out Arm64Reg baseReg,
            out Arm64Reg idxReg,
            out int scaleShift,
            out int immOff,
            out bool useRegOffset)
        {
            bool descLoaded = false;
            int descOff = 0;

            void EnsureDescLoaded()
            {
                if (descLoaded) return;
                descLoaded = true;
                asm.Ldr64(Tmp4, RegCtx, NativeExecContext.OffsetBuffers);
                long descOff64 = (long)bufId * NativeBufferDescriptor.StructSize;
                if (descOff64 + NativeBufferDescriptor.StructSize <= 16380)
                {
                    descOff = (int)descOff64;
                }
                else
                {
                    asm.MovImm64(Tmp3, descOff64);
                    asm.Add(true, Tmp4, Tmp4, Tmp3);
                    descOff = 0;
                }
            }

            void EmitWritabilityCheckIfNeeded()
            {
                if (!isWrite) return;
                ulong bit = localBce && (uint)bufId < 64 ? (1UL << bufId) : 0UL;
                if (bit == 0 || (curWritableBufMask & bit) == 0)
                {
                    EnsureDescLoaded();
                    asm.Ldr32(Tmp0, Tmp4, descOff + NativeBufferDescriptor.OffsetFlags);
                    asm.MovImm32(Tmp2, (int)BufferFlags.Writable);
                    asm.Tst(false, Tmp0, Tmp2);
                    asm.BCond(Arm64Cond.Eq, lblTrapReadOnlyBuf);
                    if (bit != 0)
                    {
                        curWritableBufMask |= bit;
                        if (stillInDominatingEntry) entryWritableBufMask |= bit;
                    }
                }
            }

            bool isFusedShl = fusedShlDest >= 0 && offsetValId == fusedShlDest;

            // Fast path A: compile-time constant byte offset -> scaled immediate [base, #imm] + hoisted min-length check!
            if (!isFusedShl && IsConstI32(offsetValId, out int constOff))
            {
                FreeValueIfDead(offsetValId);
                EmitCheckedBufferExistence(bufId);
                EmitWritabilityCheckIfNeeded();

                ulong endOff = (ulong)(uint)constOff + (ulong)(uint)width;
                if (constOff < 0 || endOff > int.MaxValue)
                {
                    asm.B(lblTrapBufOob);
                    baseReg = TmpAddr;
                    idxReg = Tmp1;
                    scaleShift = 0;
                    immOff = 0;
                    useRegOffset = false;
                    return false;
                }

                int reqLen = (int)endOff;
                bool checkElided = (uint)bufId < (uint)curMinByteLen.Length && curMinByteLen[bufId] >= reqLen;
                if (!checkElided)
                {
                    Arm64Reg lenReg;
                    if ((uint)bufId < (uint)bufLenReg.Length && bufLenReg[bufId] >= 0)
                    {
                        lenReg = (Arm64Reg)bufLenReg[bufId];
                    }
                    else
                    {
                        EnsureDescLoaded();
                        asm.Ldr32(Tmp3, Tmp4, descOff + NativeBufferDescriptor.OffsetByteLength);
                        lenReg = Tmp3;
                    }

                    if (reqLen <= 4095)
                    {
                        asm.CmpImm(false, lenReg, reqLen);
                    }
                    else
                    {
                        asm.MovImm32(Tmp2, reqLen);
                        asm.Cmp(false, lenReg, Tmp2);
                    }
                    asm.BCond(Arm64Cond.Cc, lblTrapBufOob);

                    if ((uint)bufId < (uint)curMinByteLen.Length)
                    {
                        if (reqLen > curMinByteLen[bufId]) curMinByteLen[bufId] = reqLen;
                        if (stillInDominatingEntry && reqLen > entryMinByteLen[bufId]) entryMinByteLen[bufId] = reqLen;
                    }
                }

                if ((uint)bufId < (uint)bufPtrReg.Length && bufPtrReg[bufId] >= 0)
                {
                    baseReg = (Arm64Reg)bufPtrReg[bufId];
                }
                else
                {
                    EnsureDescLoaded();
                    asm.Ldr64(TmpAddr, Tmp4, descOff + NativeBufferDescriptor.OffsetPtr);
                    baseReg = TmpAddr;
                }

                idxReg = Tmp1;
                scaleShift = 0;
                useRegOffset = false;

                if (constOff == 0 || ((constOff % align) == 0 && (constOff / align) <= 4095))
                {
                    immOff = constOff;
                }
                else
                {
                    if (constOff <= 4095)
                    {
                        asm.AddImm64(TmpAddr, baseReg, constOff);
                    }
                    else
                    {
                        asm.MovImm64(Tmp4, constOff);
                        asm.Add(true, TmpAddr, baseReg, Tmp4);
                    }
                    baseReg = TmpAddr;
                    immOff = 0;
                }
                return true;
            }

            // Fast path B: dynamic offset (optional fused ShlI32 scale 1..3 + range/same-block elision + UXTW reg-offset)
            int idxValId = isFusedShl ? fusedShlIdxVal : offsetValId;
            scaleShift = isFusedShl ? fusedShlShift : 0;
            if (isFusedShl)
            {
                fusedShlDest = -1;
                vals[offsetValId].RemainingUses = 0;
            }

            EmitCheckedBufferExistence(bufId);
            EmitWritabilityCheckIfNeeded();

            // Every I32 value in ValKind.Gpr / FixedGpr / Ldr32 is zero-extended to (ulong)(uint)val on AArch64.
            idxReg = GetGprOrLoad(idxValId, Tmp1, is64: false);

            bool boundsElided = false;
            for (int k = 0; k < curBoundedCount; k++)
            {
                ref var entry = ref curBoundedVals[k];
                if (entry.ValId == idxValId && entry.BufId == bufId && entry.Shift == scaleShift && width <= entry.MaxValidBytes)
                {
                    if (entry.NeedsNonNegCheck)
                    {
                        asm.CmpImm(false, idxReg, 0);
                        asm.BCond(Arm64Cond.Lt, lblTrapBufOob);
                        entry.NeedsNonNegCheck = false;
                    }
                    boundsElided = true;
                    break;
                }
            }

            if (!boundsElided && !isFusedShl && (uint)idxValId < (uint)shlConstInfo.Length && shlConstInfo[idxValId].Shift > 0)
            {
                ref readonly var sInfo = ref shlConstInfo[idxValId];
                for (int k = 0; k < curBoundedCount; k++)
                {
                    ref readonly var entry = ref curBoundedVals[k];
                    if (entry.ValId == sInfo.IdxVal && entry.BufId == bufId && entry.Shift == sInfo.Shift
                        && width <= entry.MaxValidBytes && !entry.NeedsNonNegCheck)
                    {
                        boundsElided = true;
                        break;
                    }
                }
            }

            if (!boundsElided && !isFusedShl)
            {
                for (int k = 0; k < curCheckedDynCount; k++)
                {
                    if (curCheckedDyn[k].BufId == bufId && curCheckedDyn[k].OffsetValId == idxValId && curCheckedDyn[k].Width >= width)
                    {
                        boundsElided = true;
                        break;
                    }
                }
            }

            if (!boundsElided)
            {
                // Single-branch 64-bit unsigned check: (ulong)(uint)offset32 + (ulong)width > (ulong)ByteLength
                if (width <= 4095)
                {
                    asm.AddImm64(Tmp0, idxReg, width);
                }
                else
                {
                    asm.MovImm64(Tmp0, width);
                    asm.Add(true, Tmp0, idxReg, Tmp0);
                }

                if ((uint)bufId < (uint)bufLenReg.Length && bufLenReg[bufId] >= 0)
                {
                    asm.Cmp(true, Tmp0, (Arm64Reg)bufLenReg[bufId]);
                }
                else
                {
                    EnsureDescLoaded();
                    asm.Ldr32(Tmp3, Tmp4, descOff + NativeBufferDescriptor.OffsetByteLength);
                    asm.Cmp(true, Tmp0, Tmp3);
                }
                asm.BCond(Arm64Cond.Hi, lblTrapBufOob);

                if (curCheckedDyn.Length > 0)
                {
                    bool updatedDyn = false;
                    for (int k = 0; k < curCheckedDynCount; k++)
                    {
                        if (curCheckedDyn[k].BufId == bufId && curCheckedDyn[k].OffsetValId == idxValId)
                        {
                            if (width > curCheckedDyn[k].Width) curCheckedDyn[k].Width = width;
                            updatedDyn = true;
                            break;
                        }
                    }
                    if (!updatedDyn)
                    {
                        int slot = curCheckedDynCount < curCheckedDyn.Length ? curCheckedDynCount++ : curCheckedDyn.Length - 1;
                        curCheckedDyn[slot] = new CheckedDynEntry { BufId = bufId, OffsetValId = idxValId, Width = width };
                    }
                }
            }

            if ((uint)bufId < (uint)bufPtrReg.Length && bufPtrReg[bufId] >= 0)
            {
                baseReg = (Arm64Reg)bufPtrReg[bufId];
            }
            else
            {
                EnsureDescLoaded();
                asm.Ldr64(TmpAddr, Tmp4, descOff + NativeBufferDescriptor.OffsetPtr);
                baseReg = TmpAddr;
            }

            immOff = 0;
            if (!isWindow && scaleShift > 0 && align != (1 << scaleShift))
            {
                // ARM64 Ldr*Reg/Str*Reg only supports shift == 0 or shift == log2(elemWidth); fold arbitrary shift via ADD UXTW.
                asm.Add64Uxtw(TmpAddr, baseReg, idxReg, scaleShift);
                baseReg = TmpAddr;
                scaleShift = 0;
                useRegOffset = false;
            }
            else
            {
                useRegOffset = true;
            }
            return true;
        }

        (Arm64Reg Base, int ScaledOff) PrepareWindowAddr(int winValId, int constOff, int align)
        {
            Arm64Reg baseReg;
            if (vals[winValId].Kind is ValKind.Gpr or ValKind.FixedGpr)
            {
                baseReg = (Arm64Reg)vals[winValId].Reg;
                FreeValueIfDead(winValId);
            }
            else
            {
                LoadGprInto(winValId, TmpAddr, true);
                baseReg = TmpAddr;
            }

            if (constOff == 0 || ((constOff % align) == 0 && (constOff / align) <= 4095))
                return (baseReg, constOff);

            if (constOff <= 4095)
            {
                asm.AddImm64(TmpAddr, baseReg, constOff);
            }
            else
            {
                asm.MovImm64(Tmp4, constOff);
                asm.Add(true, TmpAddr, baseReg, Tmp4);
            }
            return (TmpAddr, 0);
        }

        bool EmitCheckedDataAddress(int dataId, int offsetValId, int width)
        {
            int dataLen = module.ConstData[dataId].Length;
            long descOff64 = (long)dataId * NativeDataDescriptor.StructSize;

            void LoadDataPtr()
            {
                asm.Ldr64(Tmp4, RegCtx, NativeExecContext.OffsetData);
                if (descOff64 + NativeDataDescriptor.StructSize <= 16380)
                {
                    asm.Ldr64(TmpAddr, Tmp4, (int)descOff64 + NativeDataDescriptor.OffsetPtr);
                }
                else
                {
                    asm.MovImm64(Tmp3, descOff64);
                    asm.Add(true, Tmp4, Tmp4, Tmp3);
                    asm.Ldr64(TmpAddr, Tmp4, NativeDataDescriptor.OffsetPtr);
                }
            }

            if (IsConstI32(offsetValId, out int constOff))
            {
                FreeValueIfDead(offsetValId);
                if (dataLen < width || (uint)constOff > (uint)(dataLen - width))
                {
                    asm.B(lblTrapDataOob);
                    return false;
                }
                LoadDataPtr();
                if (constOff > 0)
                {
                    if (constOff <= 4095)
                        asm.AddImm64(TmpAddr, TmpAddr, constOff);
                    else
                    {
                        asm.MovImm32(Tmp1, constOff);
                        asm.Add(true, TmpAddr, TmpAddr, Tmp1);
                    }
                }
                return true;
            }

            LoadGprInto(offsetValId, Tmp1, false);
            if (dataLen < width)
            {
                asm.B(lblTrapDataOob);
                return false;
            }

            int maxOff = dataLen - width;
            if (maxOff <= 4095)
            {
                asm.CmpImm(false, Tmp1, maxOff);
            }
            else
            {
                asm.MovImm32(Tmp2, maxOff);
                asm.Cmp(false, Tmp1, Tmp2);
            }
            asm.BCond(Arm64Cond.Hi, lblTrapDataOob);

            LoadDataPtr();
            asm.Add(true, TmpAddr, TmpAddr, Tmp1);
            return true;
        }

        // Calls BuiltInHelpers[idx](ctx, X1=Tmp0, X2=Tmp1, X3=Tmp2) -> result in X0
        void EmitCallBuiltInHelper(int helperIdx)
        {
            asm.Mov64(Arm64Reg.X0, RegCtx);
            asm.Mov64(Arm64Reg.X1, Tmp0);
            asm.Mov64(Arm64Reg.X2, Tmp1);
            asm.Mov64(Arm64Reg.X3, Tmp2);
            asm.Ldr64(Tmp4, RegCtx, NativeExecContext.OffsetBuiltInHelpers);
            asm.Ldr64(Tmp4, Tmp4, helperIdx * 8);
            asm.Blr(Tmp4);
            asm.Ldr32(Tmp4, RegCtx, NativeExecContext.OffsetTrapCode);
            asm.Cbnz(false, Tmp4, lblEpilogueDec);
        }

        void EmitLoadRawArgIntoReg(int v, Arm64Reg targetReg)
        {
            var vt = fn.ValueTypes[v];
            if (vt == IrType.F64) { LoadFpInto(v, FpTmp0); asm.FmovToGpr(targetReg, FpTmp0); }
            else if (vt == IrType.F32) { LoadFp32Into(v, FpTmp0); asm.FmovGpr32FromF32(targetReg, FpTmp0); }
            else if (vt is IrType.I64 or IrType.ObjPtr) { LoadGprInto(v, targetReg, true); }
            else if (IsConstI32(v, out int cArg)) { FreeValueIfDead(v); asm.MovImm64(targetReg, cArg); }
            else { LoadGprInto(v, targetReg, false); asm.Sxtw(targetReg, targetReg); }
        }

        void EmitStoreRawArgToSp(int v, int spOff)
        {
            var vt = fn.ValueTypes[v];
            if (vt == IrType.F64) { LoadFpInto(v, FpTmp0); asm.StrF64(FpTmp0, Arm64Reg.Sp, spOff); }
            else if (vt == IrType.F32) { LoadFp32Into(v, FpTmp0); asm.FmovGpr32FromF32(Tmp0, FpTmp0); asm.Str64(Tmp0, Arm64Reg.Sp, spOff); }
            else if (vt is IrType.I64 or IrType.ObjPtr) { var src = GetGprOrLoad(v, Tmp0, true); asm.Str64(src, Arm64Reg.Sp, spOff); }
            else { LoadGprInto(v, Tmp0, false); asm.Sxtw(Tmp0, Tmp0); asm.Str64(Tmp0, Arm64Reg.Sp, spOff); }
        }

        // --- Pass 1: Emit instructions ---
        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.Nop: break;

                case IrOp.ConstI32: DefineConstI32(ins.Dest, (int)ins.Imm); break;
                case IrOp.ConstI64: DefineConstI64(ins.Dest, ins.Imm); break;
                case IrOp.ConstF32: DefineConstF32(ins.Dest, BitConverter.Int32BitsToSingle((int)ins.Imm)); break;
                case IrOp.ConstF64: DefineConstF64(ins.Dest, BitConverter.Int64BitsToDouble(ins.Imm)); break;
                case IrOp.ConstNullObj: DefineConstI64(ins.Dest, 0); break;

                case IrOp.Arg:
                {
                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        int argOff = argsBaseOff + ins.Src0 * 8;
                        if (vals[ins.Dest].GlobalRegPlusOne != 0)
                        {
                            byte gReg = (byte)(vals[ins.Dest].GlobalRegPlusOne - 1);
                            if (ins.ResultType == IrType.F64)
                            {
                                LoadStackF64((Arm64FpReg)gReg, argOff);
                                vals[ins.Dest].Kind = ValKind.FixedFp;
                            }
                            else if (ins.ResultType == IrType.F32)
                            {
                                LoadStackF32((Arm64FpReg)gReg, argOff);
                                vals[ins.Dest].Kind = ValKind.FixedFp;
                            }
                            else if (ins.ResultType is IrType.I64 or IrType.ObjPtr)
                            {
                                LoadStack64((Arm64Reg)gReg, argOff);
                                vals[ins.Dest].Kind = ValKind.FixedGpr;
                            }
                            else
                            {
                                LoadStack32((Arm64Reg)gReg, argOff);
                                vals[ins.Dest].Kind = ValKind.FixedGpr;
                            }
                            vals[ins.Dest].Reg = gReg;
                        }
                        else
                        {
                            vals[ins.Dest].Kind = ValKind.Stack;
                            vals[ins.Dest].SpOffset = argOff;
                        }
                    }
                    break;
                }

                case IrOp.LoadLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedGpr)
                    {
                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0 && vals[ins.Dest].GlobalRegPlusOne == 0 && CanAliasPinnedLocal(i, ins.Src0, lastUseIndex[ins.Dest]))
                        {
                            vals[ins.Dest].Kind = ValKind.FixedGpr;
                            vals[ins.Dest].Reg = lh.Reg;
                        }
                        else
                        {
                            DefineGprResult(ins.Dest, (Arm64Reg)lh.Reg, ins.ResultType is IrType.I64 or IrType.ObjPtr);
                        }
                    }
                    else if (lh.Kind == LocalHomeKind.PinnedFp)
                    {
                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0 && vals[ins.Dest].GlobalRegPlusOne == 0 && CanAliasPinnedLocal(i, ins.Src0, lastUseIndex[ins.Dest]))
                        {
                            vals[ins.Dest].Kind = ValKind.FixedFp;
                            vals[ins.Dest].Reg = lh.Reg;
                        }
                        else
                        {
                            DefineFpResult(ins.Dest, (Arm64FpReg)lh.Reg);
                        }
                    }
                    else if (ins.ResultType == IrType.F64) { LoadStackF64(FpTmp0, lh.SpOffset); DefineFpResult(ins.Dest, FpTmp0); }
                    else if (ins.ResultType == IrType.F32) { LoadStackF32(FpTmp0, lh.SpOffset); DefineFpResult(ins.Dest, FpTmp0); }
                    else if (ins.ResultType is IrType.I64 or IrType.ObjPtr) { LoadStack64(Tmp0, lh.SpOffset); DefineGprResult(ins.Dest, Tmp0, true); }
                    else { LoadStack32(Tmp0, lh.SpOffset); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                }

                case IrOp.StoreLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    var t = fn.Locals[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedGpr) LoadGprInto(ins.Src1, (Arm64Reg)lh.Reg, t is IrType.I64 or IrType.ObjPtr);
                    else if (lh.Kind == LocalHomeKind.PinnedFp)
                    {
                        if (t == IrType.F32) LoadFp32Into(ins.Src1, (Arm64FpReg)lh.Reg);
                        else LoadFpInto(ins.Src1, (Arm64FpReg)lh.Reg);
                    }
                    else if (t == IrType.F64) { LoadFpInto(ins.Src1, FpTmp0); StoreStackF64(FpTmp0, lh.SpOffset); }
                    else if (t == IrType.F32) { LoadFp32Into(ins.Src1, FpTmp0); StoreStackF32(FpTmp0, lh.SpOffset); }
                    else if (t is IrType.I64 or IrType.ObjPtr) { var src = GetGprOrLoad(ins.Src1, Tmp0, true); StoreStack64(src, lh.SpOffset); }
                    else { var src = GetGprOrLoad(ins.Src1, Tmp0, false); StoreStack32(src, lh.SpOffset); }
                    break;
                }

                // --- I32 ALU (constant folding + imm12 + constant-divisor strength reduction + O2/O3 MADD/MSUB/shifted-ALU) ---
                case IrOp.AddI32:
                    if (IsConstI32(ins.Src0, out int ca32) && IsConstI32(ins.Src1, out int cb32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, unchecked(ca32 + cb32)); }
                    else if (IsConstI32(ins.Src1, out int a32R) && (uint)a32R <= 4095u) { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); FreeValueIfDead(ins.Src1); asm.AddImm32(Tmp0, lhs, a32R); DefineGprResult(ins.Dest, Tmp0, false); }
                    else if (IsConstI32(ins.Src0, out int a32L) && (uint)a32L <= 4095u) { FreeValueIfDead(ins.Src0); var rhs = GetGprOrLoad(ins.Src1, Tmp0, false); asm.AddImm32(Tmp0, rhs, a32L); DefineGprResult(ins.Dest, Tmp0, false); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Add(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.SubI32:
                    if (IsConstI32(ins.Src0, out int sa32) && IsConstI32(ins.Src1, out int sb32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, unchecked(sa32 - sb32)); }
                    else if (IsConstI32(ins.Src1, out int s32R))
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                        if ((uint)s32R <= 4095u)
                        {
                            FreeValueIfDead(ins.Src1);
                            asm.SubImm32(Tmp0, lhs, s32R);
                        }
                        else
                        {
                            var rhs = GetGprOrLoad(ins.Src1, Tmp1, false);
                            asm.Sub(false, Tmp0, lhs, rhs);
                        }
                        DefineGprResult(ins.Dest, Tmp0, false);
                        if (fullBce && s32R >= 0 && ins.Dest >= 0 && bufLenInfo[ins.Dest].BufIdPlusOne == 0 && bufLenInfo[ins.Src0].BufIdPlusOne != 0)
                        {
                            long newSub = (long)bufLenInfo[ins.Src0].SubConst + s32R;
                            if (newSub <= 0x3FFF_FFFF)
                                bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = bufLenInfo[ins.Src0].BufIdPlusOne, Shift = bufLenInfo[ins.Src0].Shift, SubConst = (int)newSub };
                        }
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Sub(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.MulI32:
                    if (IsConstI32(ins.Src0, out int ma32) && IsConstI32(ins.Src1, out int mb32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, unchecked(ma32 * mb32)); }
                    else if (enablePeepholes && ins.Dest >= 0 && vals[ins.Dest].RemainingUses == 1 && !vals[ins.Dest].MustHome && vals[ins.Dest].GlobalRegPlusOne == 0
                        && i + 1 < instrs.Length
                        && ((instrs[i + 1].Op == IrOp.AddI32 && (instrs[i + 1].Src0 == ins.Dest || instrs[i + 1].Src1 == ins.Dest) && instrs[i + 1].Src0 != instrs[i + 1].Src1)
                            || (instrs[i + 1].Op == IrOp.SubI32 && instrs[i + 1].Src1 == ins.Dest && instrs[i + 1].Src0 != ins.Dest)))
                    {
                        ref readonly var next = ref instrs[++i];
                        int accVal = next.Op == IrOp.SubI32 ? next.Src0 : (next.Src0 == ins.Dest ? next.Src1 : next.Src0);
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                        var rhs = GetGprOrLoad(ins.Src1, Tmp1, false);
                        var acc = GetGprOrLoad(accVal, Tmp2, false);
                        if (next.Op == IrOp.AddI32) asm.Madd(false, Tmp0, lhs, rhs, acc);
                        else asm.Msub(false, Tmp0, lhs, rhs, acc);
                        vals[ins.Dest].RemainingUses = 0;
                        DefineGprResult(next.Dest, Tmp0, false);
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Mul(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.DivSI32:
                case IrOp.RemSI32:
                {
                    if (IsConstI32(ins.Src0, out int cNumS32) && IsConstI32(ins.Src1, out int cDenS32))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cDenS32 == 0) { asm.B(lblTrapDivZero); DefineConstI32(ins.Dest, 0); }
                        else if (cNumS32 == int.MinValue && cDenS32 == -1) { asm.B(lblTrapIntOverflow); DefineConstI32(ins.Dest, 0); }
                        else DefineConstI32(ins.Dest, ins.Op == IrOp.DivSI32 ? cNumS32 / cDenS32 : cNumS32 % cDenS32);
                        break;
                    }
                    if (IsConstI32(ins.Src1, out int dS32))
                    {
                        if (dS32 == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            FreeValueIfDead(ins.Src1);
                            asm.B(lblTrapDivZero);
                            DefineConstI32(ins.Dest, 0);
                            break;
                        }
                        if (dS32 == 1)
                        {
                            var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                            FreeValueIfDead(ins.Src1);
                            if (ins.Op == IrOp.DivSI32) DefineGprResult(ins.Dest, lhs, false);
                            else DefineConstI32(ins.Dest, 0);
                            break;
                        }
                        if (dS32 == -1)
                        {
                            LoadGprInto(ins.Src0, Tmp0, false);
                            FreeValueIfDead(ins.Src1);
                            asm.MovImm32(Tmp2, int.MinValue);
                            asm.Cmp(false, Tmp0, Tmp2);
                            asm.BCond(Arm64Cond.Eq, lblTrapIntOverflow);
                            if (ins.Op == IrOp.DivSI32) { asm.Sub(false, Tmp0, Arm64Reg.Xzr, Tmp0); DefineGprResult(ins.Dest, Tmp0, false); }
                            else DefineConstI32(ins.Dest, 0);
                            break;
                        }
                        if (dS32 == int.MinValue)
                        {
                            // Unreachable trap elision (d != 0 && d != -1)
                            LoadGprInto(ins.Src0, Tmp0, false);
                            FreeValueIfDead(ins.Src1);
                            asm.MovImm32(Tmp1, int.MinValue);
                            asm.Sdiv(false, Tmp2, Tmp0, Tmp1);
                            if (ins.Op == IrOp.DivSI32) DefineGprResult(ins.Dest, Tmp2, false);
                            else { asm.Msub(false, Tmp3, Tmp2, Tmp1, Tmp0); DefineGprResult(ins.Dest, Tmp3, false); }
                            break;
                        }

                        uint ad = (uint)(dS32 < 0 ? -dS32 : dS32);
                        LoadGprInto(ins.Src0, Tmp0, false);
                        FreeValueIfDead(ins.Src1);
                        if ((ad & (ad - 1)) == 0)
                        {
                            int k = BitOperations.TrailingZeroCount(ad);
                            asm.AsrImm(false, Tmp1, Tmp0, 31);
                            asm.LsrImm(false, Tmp1, Tmp1, 32 - k);
                            asm.Add(false, Tmp2, Tmp0, Tmp1);
                            asm.AsrImm(false, Tmp2, Tmp2, k);
                            if (ins.Op == IrOp.DivSI32)
                            {
                                if (dS32 < 0) asm.Sub(false, Tmp2, Arm64Reg.Xzr, Tmp2);
                                DefineGprResult(ins.Dest, Tmp2, false);
                            }
                            else
                            {
                                asm.LslImm(false, Tmp2, Tmp2, k);
                                asm.Sub(false, Tmp0, Tmp0, Tmp2);
                                DefineGprResult(ins.Dest, Tmp0, false);
                            }
                        }
                        else if (enableMagicDiv)
                        {
                            // Exact 64-bit Lemire reciprocal multiply via SMULH (zero branches, zero SDIV latency!)
                            long m = (long)(ulong.MaxValue / ad + 1);
                            asm.Sxtw(Tmp1, Tmp0);
                            asm.MovImm64(Tmp2, m);
                            asm.Smulh(Tmp2, Tmp1, Tmp2);
                            asm.LsrImm(false, Tmp3, Tmp0, 31);
                            asm.Add(false, Tmp2, Tmp2, Tmp3);
                            if (dS32 < 0) asm.Sub(false, Tmp2, Arm64Reg.Xzr, Tmp2);
                            if (ins.Op == IrOp.DivSI32)
                            {
                                DefineGprResult(ins.Dest, Tmp2, false);
                            }
                            else
                            {
                                asm.MovImm32(Tmp1, dS32);
                                asm.Msub(false, Tmp0, Tmp2, Tmp1, Tmp0);
                                DefineGprResult(ins.Dest, Tmp0, false);
                            }
                        }
                        else
                        {
                            asm.MovImm32(Tmp1, dS32);
                            asm.Sdiv(false, Tmp2, Tmp0, Tmp1);
                            if (ins.Op == IrOp.DivSI32) DefineGprResult(ins.Dest, Tmp2, false);
                            else { asm.Msub(false, Tmp0, Tmp2, Tmp1, Tmp0); DefineGprResult(ins.Dest, Tmp0, false); }
                        }
                        break;
                    }

                    LoadGprInto(ins.Src0, Tmp0, false);
                    LoadGprInto(ins.Src1, Tmp1, false);
                    asm.Cbz(false, Tmp1, lblTrapDivZero);
                    int lblOk = asm.CreateLabel();
                    asm.MovImm32(Tmp2, -1);
                    asm.Cmp(false, Tmp1, Tmp2);
                    asm.BCond(Arm64Cond.Ne, lblOk);
                    asm.MovImm32(Tmp2, int.MinValue);
                    asm.Cmp(false, Tmp0, Tmp2);
                    asm.BCond(Arm64Cond.Eq, lblTrapIntOverflow);
                    asm.BindLabel(lblOk);
                    asm.Sdiv(false, Tmp2, Tmp0, Tmp1);
                    if (ins.Op == IrOp.DivSI32)
                        DefineGprResult(ins.Dest, Tmp2, false);
                    else
                    {
                        asm.Msub(false, Tmp3, Tmp2, Tmp1, Tmp0);
                        DefineGprResult(ins.Dest, Tmp3, false);
                    }
                    break;
                }
                case IrOp.DivUI32:
                case IrOp.RemUI32:
                {
                    if (IsConstI32(ins.Src0, out int cNumU32) && IsConstI32(ins.Src1, out int cDenU32))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cDenU32 == 0) { asm.B(lblTrapDivZero); DefineConstI32(ins.Dest, 0); }
                        else DefineConstI32(ins.Dest, ins.Op == IrOp.DivUI32 ? (int)((uint)cNumU32 / (uint)cDenU32) : (int)((uint)cNumU32 % (uint)cDenU32));
                        break;
                    }
                    if (IsConstI32(ins.Src1, out int dU32))
                    {
                        uint ud = (uint)dU32;
                        if (ud == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            FreeValueIfDead(ins.Src1);
                            asm.B(lblTrapDivZero);
                            DefineConstI32(ins.Dest, 0);
                            break;
                        }
                        if (ud == 1)
                        {
                            var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                            FreeValueIfDead(ins.Src1);
                            if (ins.Op == IrOp.DivUI32) DefineGprResult(ins.Dest, lhs, false);
                            else DefineConstI32(ins.Dest, 0);
                            break;
                        }
                        LoadGprInto(ins.Src0, Tmp0, false); // Zero-extends W_Tmp0 -> X_Tmp0
                        FreeValueIfDead(ins.Src1);
                        if ((ud & (ud - 1)) == 0)
                        {
                            int k = BitOperations.TrailingZeroCount(ud);
                            if (ins.Op == IrOp.DivUI32)
                            {
                                asm.LsrImm(false, Tmp0, Tmp0, k);
                                DefineGprResult(ins.Dest, Tmp0, false);
                            }
                            else
                            {
                                asm.MovImm32(Tmp1, (int)(ud - 1));
                                asm.And(false, Tmp0, Tmp0, Tmp1);
                                DefineGprResult(ins.Dest, Tmp0, false);
                            }
                        }
                        else if (enableMagicDiv)
                        {
                            // Exact 64-bit Lemire reciprocal multiply via UMULH
                            ulong m = ulong.MaxValue / ud + 1;
                            asm.MovImm64(Tmp2, (long)m);
                            asm.Umulh(Tmp2, Tmp0, Tmp2);
                            if (ins.Op == IrOp.DivUI32)
                            {
                                DefineGprResult(ins.Dest, Tmp2, false);
                            }
                            else
                            {
                                asm.MovImm32(Tmp1, (int)ud);
                                asm.Msub(false, Tmp0, Tmp2, Tmp1, Tmp0);
                                DefineGprResult(ins.Dest, Tmp0, false);
                            }
                        }
                        else
                        {
                            asm.MovImm32(Tmp1, (int)ud);
                            asm.Udiv(false, Tmp2, Tmp0, Tmp1);
                            if (ins.Op == IrOp.DivUI32) DefineGprResult(ins.Dest, Tmp2, false);
                            else { asm.Msub(false, Tmp0, Tmp2, Tmp1, Tmp0); DefineGprResult(ins.Dest, Tmp0, false); }
                        }
                        break;
                    }

                    LoadGprInto(ins.Src0, Tmp0, false);
                    LoadGprInto(ins.Src1, Tmp1, false);
                    asm.Cbz(false, Tmp1, lblTrapDivZero);
                    asm.Udiv(false, Tmp2, Tmp0, Tmp1);
                    if (ins.Op == IrOp.DivUI32)
                        DefineGprResult(ins.Dest, Tmp2, false);
                    else
                    {
                        asm.Msub(false, Tmp3, Tmp2, Tmp1, Tmp0);
                        DefineGprResult(ins.Dest, Tmp3, false);
                    }
                    break;
                }
                case IrOp.NegI32:
                    if (IsConstI32(ins.Src0, out int na32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, unchecked(-na32)); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.Sub(false, Tmp0, Arm64Reg.Xzr, s); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.AndI32:
                    if (IsConstI32(ins.Src0, out int aa32) && IsConstI32(ins.Src1, out int ab32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, aa32 & ab32); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.And(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.OrI32:
                    if (IsConstI32(ins.Src0, out int oa32) && IsConstI32(ins.Src1, out int ob32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, oa32 | ob32); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Orr(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.XorI32:
                    if (IsConstI32(ins.Src0, out int xa32) && IsConstI32(ins.Src1, out int xb32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, xa32 ^ xb32); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Eor(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.ShlI32:
                    if (IsConstI32(ins.Src0, out int la32) && IsConstI32(ins.Src1, out int lb32))
                    {
                        FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, la32 << (lb32 & 31));
                    }
                    else if (IsConstI32(ins.Src1, out int shlImm32))
                    {
                        int sh = shlImm32 & 31;
                        bool canFuse = false;
                        if (fullBce && sh is >= 1 and <= 3 && ins.Dest >= 0
                            && vals[ins.Dest].RemainingUses == 1 && !vals[ins.Dest].MustHome
                            && i + 1 < instrs.Length)
                        {
                            ref readonly var next = ref instrs[i + 1];
                            int nextWidth = next.Op switch
                            {
                                IrOp.BufLoadU8 or IrOp.BufStoreU8 => 1,
                                IrOp.BufLoadU16 or IrOp.BufStoreU16 => 2,
                                IrOp.BufLoadI32 or IrOp.BufLoadF32 or IrOp.BufStoreI32 or IrOp.BufStoreF32 => 4,
                                IrOp.BufLoadI64 or IrOp.BufLoadF64 or IrOp.BufStoreI64 or IrOp.BufStoreF64 => 8,
                                IrOp.CheckBufWindow => (int)next.Imm,
                                _ => 0,
                            };
                            bool isStore = next.Op is IrOp.BufStoreU8 or IrOp.BufStoreU16 or IrOp.BufStoreI32
                                or IrOp.BufStoreI64 or IrOp.BufStoreF32 or IrOp.BufStoreF64;
                            if (nextWidth > 0 && next.Src0 == ins.Dest && (!isStore || next.Src1 != ins.Dest))
                            {
                                for (int k = 0; k < curBoundedCount; k++)
                                {
                                    ref readonly var entry = ref curBoundedVals[k];
                                    if (entry.ValId == ins.Src0 && entry.BufId == next.Aux && entry.Shift == sh && nextWidth <= entry.MaxValidBytes)
                                    {
                                        canFuse = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (canFuse)
                        {
                            FreeValueIfDead(ins.Src1);
                            fusedShlDest = ins.Dest;
                            fusedShlIdxVal = ins.Src0;
                            fusedShlShift = sh;
                        }
                        else if (TryFuseShiftedAlu(i, ins.Dest, ins.Src0, is64: false, shiftType: 0, sh))
                        {
                            FreeValueIfDead(ins.Src1);
                            i++;
                        }
                        else
                        {
                            var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                            FreeValueIfDead(ins.Src1);
                            asm.LslImm(false, Tmp0, lhs, sh);
                            DefineGprResult(ins.Dest, Tmp0, false);
                            if (fullBce && sh is >= 1 and <= 3 && ins.Dest >= 0)
                                shlConstInfo[ins.Dest] = new ShlConstInfo { IdxVal = ins.Src0, Shift = (byte)sh };
                        }
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Lslv(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.ShrSI32:
                    if (IsConstI32(ins.Src0, out int ra32) && IsConstI32(ins.Src1, out int rb32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, ra32 >> (rb32 & 31)); }
                    else if (IsConstI32(ins.Src1, out int asrImm32))
                    {
                        int sh = asrImm32 & 31;
                        if (TryFuseShiftedAlu(i, ins.Dest, ins.Src0, is64: false, shiftType: 2, sh))
                        {
                            FreeValueIfDead(ins.Src1);
                            i++;
                        }
                        else
                        {
                            var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                            FreeValueIfDead(ins.Src1);
                            asm.AsrImm(false, Tmp0, lhs, sh);
                            DefineGprResult(ins.Dest, Tmp0, false);
                        }
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Asrv(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.ShrUI32:
                    if (IsConstI32(ins.Src0, out int ua32) && IsConstI32(ins.Src1, out int ub32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, (int)((uint)ua32 >> (ub32 & 31))); }
                    else if (IsConstI32(ins.Src1, out int lsrImm32))
                    {
                        int sh = lsrImm32 & 31;
                        if (TryFuseShiftedAlu(i, ins.Dest, ins.Src0, is64: false, shiftType: 1, sh))
                        {
                            FreeValueIfDead(ins.Src1);
                            i++;
                        }
                        else
                        {
                            var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                            FreeValueIfDead(ins.Src1);
                            asm.LsrImm(false, Tmp0, lhs, sh);
                            DefineGprResult(ins.Dest, Tmp0, false);
                            if (fullBce && ins.Dest >= 0 && bufLenInfo[ins.Dest].BufIdPlusOne == 0
                                && bufLenInfo[ins.Src0].BufIdPlusOne != 0 && bufLenInfo[ins.Src0].SubConst == 0)
                            {
                                int totalShift = bufLenInfo[ins.Src0].Shift + sh;
                                if (totalShift <= 3)
                                    bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = bufLenInfo[ins.Src0].BufIdPlusOne, Shift = (byte)totalShift, SubConst = 0 };
                            }
                        }
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Lsrv(false, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.ClzI32:
                    if (IsConstI32(ins.Src0, out int clz32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, BitOperations.LeadingZeroCount((uint)clz32)); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.Clz(false, Tmp0, s); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.CtzI32:
                    if (IsConstI32(ins.Src0, out int ctz32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, BitOperations.TrailingZeroCount((uint)ctz32)); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.Rbit(false, Tmp0, s); asm.Clz(false, Tmp0, Tmp0); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.PopcntI32:
                    if (IsConstI32(ins.Src0, out int pop32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, BitOperations.PopCount((uint)pop32)); }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, false); // Zero-extends W9 -> X9 so upper 32 bits are 0
                        asm.FmovFromGpr(FpTmp0, Tmp0);
                        asm.NeonCnt8B(FpTmp0, FpTmp0);
                        asm.NeonAddv8B(FpTmp0, FpTmp0);
                        asm.FmovToGpr(Tmp0, FpTmp0);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;

                // --- I64 ALU (constant folding + imm12 + constant-divisor strength reduction + O2/O3 MADD/MSUB/shifted-ALU) ---
                case IrOp.AddI64:
                    if (IsConstI64(ins.Src0, out long ca64) && IsConstI64(ins.Src1, out long cb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, unchecked(ca64 + cb64)); }
                    else if (IsConstI64(ins.Src1, out long a64R) && (ulong)a64R <= 4095UL) { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); FreeValueIfDead(ins.Src1); asm.AddImm64(Tmp0, lhs, (int)a64R); DefineGprResult(ins.Dest, Tmp0, true); }
                    else if (IsConstI64(ins.Src0, out long a64L) && (ulong)a64L <= 4095UL) { FreeValueIfDead(ins.Src0); var rhs = GetGprOrLoad(ins.Src1, Tmp0, true); asm.AddImm64(Tmp0, rhs, (int)a64L); DefineGprResult(ins.Dest, Tmp0, true); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Add(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.SubI64:
                    if (IsConstI64(ins.Src0, out long sa64) && IsConstI64(ins.Src1, out long sb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, unchecked(sa64 - sb64)); }
                    else if (IsConstI64(ins.Src1, out long s64R) && (ulong)s64R <= 4095UL) { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); FreeValueIfDead(ins.Src1); asm.SubImm64(Tmp0, lhs, (int)s64R); DefineGprResult(ins.Dest, Tmp0, true); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Sub(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.MulI64:
                    if (IsConstI64(ins.Src0, out long ma64) && IsConstI64(ins.Src1, out long mb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, unchecked(ma64 * mb64)); }
                    else if (enablePeepholes && ins.Dest >= 0 && vals[ins.Dest].RemainingUses == 1 && !vals[ins.Dest].MustHome && vals[ins.Dest].GlobalRegPlusOne == 0
                        && i + 1 < instrs.Length
                        && ((instrs[i + 1].Op == IrOp.AddI64 && (instrs[i + 1].Src0 == ins.Dest || instrs[i + 1].Src1 == ins.Dest) && instrs[i + 1].Src0 != instrs[i + 1].Src1)
                            || (instrs[i + 1].Op == IrOp.SubI64 && instrs[i + 1].Src1 == ins.Dest && instrs[i + 1].Src0 != ins.Dest)))
                    {
                        ref readonly var next = ref instrs[++i];
                        int accVal = next.Op == IrOp.SubI64 ? next.Src0 : (next.Src0 == ins.Dest ? next.Src1 : next.Src0);
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, true);
                        var rhs = GetGprOrLoad(ins.Src1, Tmp1, true);
                        var acc = GetGprOrLoad(accVal, Tmp2, true);
                        if (next.Op == IrOp.AddI64) asm.Madd(true, Tmp0, lhs, rhs, acc);
                        else asm.Msub(true, Tmp0, lhs, rhs, acc);
                        vals[ins.Dest].RemainingUses = 0;
                        DefineGprResult(next.Dest, Tmp0, true);
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Mul(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.DivSI64:
                case IrOp.RemSI64:
                {
                    if (IsConstI64(ins.Src0, out long cNumS64) && IsConstI64(ins.Src1, out long cDenS64))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cDenS64 == 0) { asm.B(lblTrapDivZero); DefineConstI64(ins.Dest, 0); }
                        else if (cNumS64 == long.MinValue && cDenS64 == -1) { asm.B(lblTrapIntOverflow); DefineConstI64(ins.Dest, 0); }
                        else DefineConstI64(ins.Dest, ins.Op == IrOp.DivSI64 ? cNumS64 / cDenS64 : cNumS64 % cDenS64);
                        break;
                    }
                    if (IsConstI64(ins.Src1, out long dS64))
                    {
                        if (dS64 == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            FreeValueIfDead(ins.Src1);
                            asm.B(lblTrapDivZero);
                            DefineConstI64(ins.Dest, 0);
                            break;
                        }
                        if (dS64 == 1)
                        {
                            var lhs = GetGprOrLoad(ins.Src0, Tmp0, true);
                            FreeValueIfDead(ins.Src1);
                            if (ins.Op == IrOp.DivSI64) DefineGprResult(ins.Dest, lhs, true);
                            else DefineConstI64(ins.Dest, 0);
                            break;
                        }
                        if (dS64 == -1)
                        {
                            LoadGprInto(ins.Src0, Tmp0, true);
                            FreeValueIfDead(ins.Src1);
                            asm.MovImm64(Tmp2, long.MinValue);
                            asm.Cmp(true, Tmp0, Tmp2);
                            asm.BCond(Arm64Cond.Eq, lblTrapIntOverflow);
                            if (ins.Op == IrOp.DivSI64) { asm.Sub(true, Tmp0, Arm64Reg.Xzr, Tmp0); DefineGprResult(ins.Dest, Tmp0, true); }
                            else DefineConstI64(ins.Dest, 0);
                            break;
                        }

                        LoadGprInto(ins.Src0, Tmp0, true);
                        FreeValueIfDead(ins.Src1);
                        if (dS64 != long.MinValue)
                        {
                            ulong ad64 = (ulong)(dS64 < 0 ? -dS64 : dS64);
                            if ((ad64 & (ad64 - 1)) == 0)
                            {
                                int k = BitOperations.TrailingZeroCount(ad64);
                                asm.AsrImm(true, Tmp1, Tmp0, 63);
                                asm.LsrImm(true, Tmp1, Tmp1, 64 - k);
                                asm.Add(true, Tmp2, Tmp0, Tmp1);
                                asm.AsrImm(true, Tmp2, Tmp2, k);
                                if (ins.Op == IrOp.DivSI64)
                                {
                                    if (dS64 < 0) asm.Sub(true, Tmp2, Arm64Reg.Xzr, Tmp2);
                                    DefineGprResult(ins.Dest, Tmp2, true);
                                }
                                else
                                {
                                    asm.LslImm(true, Tmp2, Tmp2, k);
                                    asm.Sub(true, Tmp0, Tmp0, Tmp2);
                                    DefineGprResult(ins.Dest, Tmp0, true);
                                }
                                break;
                            }
                        }

                        // Non-zero constant != -1: elide both / 0 and MinValue / -1 trap checks!
                        asm.MovImm64(Tmp1, dS64);
                        asm.Sdiv(true, Tmp2, Tmp0, Tmp1);
                        if (ins.Op == IrOp.DivSI64)
                            DefineGprResult(ins.Dest, Tmp2, true);
                        else
                        {
                            asm.Msub(true, Tmp3, Tmp2, Tmp1, Tmp0);
                            DefineGprResult(ins.Dest, Tmp3, true);
                        }
                        break;
                    }

                    LoadGprInto(ins.Src0, Tmp0, true);
                    LoadGprInto(ins.Src1, Tmp1, true);
                    asm.Cbz(true, Tmp1, lblTrapDivZero);
                    int lblOk64 = asm.CreateLabel();
                    asm.MovImm64(Tmp2, -1);
                    asm.Cmp(true, Tmp1, Tmp2);
                    asm.BCond(Arm64Cond.Ne, lblOk64);
                    asm.MovImm64(Tmp2, long.MinValue);
                    asm.Cmp(true, Tmp0, Tmp2);
                    asm.BCond(Arm64Cond.Eq, lblTrapIntOverflow);
                    asm.BindLabel(lblOk64);
                    asm.Sdiv(true, Tmp2, Tmp0, Tmp1);
                    if (ins.Op == IrOp.DivSI64)
                        DefineGprResult(ins.Dest, Tmp2, true);
                    else
                    {
                        asm.Msub(true, Tmp3, Tmp2, Tmp1, Tmp0);
                        DefineGprResult(ins.Dest, Tmp3, true);
                    }
                    break;
                }
                case IrOp.DivUI64:
                case IrOp.RemUI64:
                {
                    if (IsConstI64(ins.Src0, out long cNumU64) && IsConstI64(ins.Src1, out long cDenU64))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cDenU64 == 0) { asm.B(lblTrapDivZero); DefineConstI64(ins.Dest, 0); }
                        else DefineConstI64(ins.Dest, ins.Op == IrOp.DivUI64 ? (long)((ulong)cNumU64 / (ulong)cDenU64) : (long)((ulong)cNumU64 % (ulong)cDenU64));
                        break;
                    }
                    if (IsConstI64(ins.Src1, out long dU64))
                    {
                        ulong ud64 = (ulong)dU64;
                        if (ud64 == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            FreeValueIfDead(ins.Src1);
                            asm.B(lblTrapDivZero);
                            DefineConstI64(ins.Dest, 0);
                            break;
                        }
                        if (ud64 == 1)
                        {
                            var lhs = GetGprOrLoad(ins.Src0, Tmp0, true);
                            FreeValueIfDead(ins.Src1);
                            if (ins.Op == IrOp.DivUI64) DefineGprResult(ins.Dest, lhs, true);
                            else DefineConstI64(ins.Dest, 0);
                            break;
                        }
                        LoadGprInto(ins.Src0, Tmp0, true);
                        FreeValueIfDead(ins.Src1);
                        if ((ud64 & (ud64 - 1)) == 0)
                        {
                            int k = BitOperations.TrailingZeroCount(ud64);
                            if (ins.Op == IrOp.DivUI64)
                            {
                                asm.LsrImm(true, Tmp0, Tmp0, k);
                                DefineGprResult(ins.Dest, Tmp0, true);
                            }
                            else
                            {
                                asm.MovImm64(Tmp1, (long)(ud64 - 1));
                                asm.And(true, Tmp0, Tmp0, Tmp1);
                                DefineGprResult(ins.Dest, Tmp0, true);
                            }
                            break;
                        }

                        asm.MovImm64(Tmp1, dU64);
                        asm.Udiv(true, Tmp2, Tmp0, Tmp1);
                        if (ins.Op == IrOp.DivUI64)
                            DefineGprResult(ins.Dest, Tmp2, true);
                        else
                        {
                            asm.Msub(true, Tmp3, Tmp2, Tmp1, Tmp0);
                            DefineGprResult(ins.Dest, Tmp3, true);
                        }
                        break;
                    }

                    LoadGprInto(ins.Src0, Tmp0, true);
                    LoadGprInto(ins.Src1, Tmp1, true);
                    asm.Cbz(true, Tmp1, lblTrapDivZero);
                    asm.Udiv(true, Tmp2, Tmp0, Tmp1);
                    if (ins.Op == IrOp.DivUI64)
                        DefineGprResult(ins.Dest, Tmp2, true);
                    else
                    {
                        asm.Msub(true, Tmp3, Tmp2, Tmp1, Tmp0);
                        DefineGprResult(ins.Dest, Tmp3, true);
                    }
                    break;
                }
                case IrOp.NegI64:
                    if (IsConstI64(ins.Src0, out long na64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, unchecked(-na64)); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, true); asm.Sub(true, Tmp0, Arm64Reg.Xzr, s); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.AndI64:
                    if (IsConstI64(ins.Src0, out long aa64) && IsConstI64(ins.Src1, out long ab64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, aa64 & ab64); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.And(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.OrI64:
                    if (IsConstI64(ins.Src0, out long oa64) && IsConstI64(ins.Src1, out long ob64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, oa64 | ob64); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Orr(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.XorI64:
                    if (IsConstI64(ins.Src0, out long xa64) && IsConstI64(ins.Src1, out long xb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, xa64 ^ xb64); }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Eor(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.ShlI64:
                    if (IsConstI64(ins.Src0, out long la64) && IsConstI64(ins.Src1, out long lb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, la64 << ((int)lb64 & 63)); }
                    else if (IsConstI64(ins.Src1, out long shlImm64))
                    {
                        int sh = (int)shlImm64 & 63;
                        if (TryFuseShiftedAlu(i, ins.Dest, ins.Src0, is64: true, shiftType: 0, sh)) { FreeValueIfDead(ins.Src1); i++; }
                        else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); FreeValueIfDead(ins.Src1); asm.LslImm(true, Tmp0, lhs, sh); DefineGprResult(ins.Dest, Tmp0, true); }
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Lslv(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.ShrSI64:
                    if (IsConstI64(ins.Src0, out long ra64) && IsConstI64(ins.Src1, out long rb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, ra64 >> ((int)rb64 & 63)); }
                    else if (IsConstI64(ins.Src1, out long asrImm64))
                    {
                        int sh = (int)asrImm64 & 63;
                        if (TryFuseShiftedAlu(i, ins.Dest, ins.Src0, is64: true, shiftType: 2, sh)) { FreeValueIfDead(ins.Src1); i++; }
                        else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); FreeValueIfDead(ins.Src1); asm.AsrImm(true, Tmp0, lhs, sh); DefineGprResult(ins.Dest, Tmp0, true); }
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Asrv(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.ShrUI64:
                    if (IsConstI64(ins.Src0, out long ua64) && IsConstI64(ins.Src1, out long ub64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, (long)((ulong)ua64 >> ((int)ub64 & 63))); }
                    else if (IsConstI64(ins.Src1, out long lsrImm64))
                    {
                        int sh = (int)lsrImm64 & 63;
                        if (TryFuseShiftedAlu(i, ins.Dest, ins.Src0, is64: true, shiftType: 1, sh)) { FreeValueIfDead(ins.Src1); i++; }
                        else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); FreeValueIfDead(ins.Src1); asm.LsrImm(true, Tmp0, lhs, sh); DefineGprResult(ins.Dest, Tmp0, true); }
                    }
                    else { var lhs = GetGprOrLoad(ins.Src0, Tmp0, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Lsrv(true, Tmp0, lhs, rhs); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.ClzI64:
                    if (IsConstI64(ins.Src0, out long clz64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, BitOperations.LeadingZeroCount((ulong)clz64)); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, true); asm.Clz(true, Tmp0, s); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.CtzI64:
                    if (IsConstI64(ins.Src0, out long ctz64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, BitOperations.TrailingZeroCount((ulong)ctz64)); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, true); asm.Rbit(true, Tmp0, s); asm.Clz(true, Tmp0, Tmp0); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.PopcntI64:
                    if (IsConstI64(ins.Src0, out long pop64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, BitOperations.PopCount((ulong)pop64)); }
                    else
                    {
                        var s = GetGprOrLoad(ins.Src0, Tmp0, true);
                        asm.FmovFromGpr(FpTmp0, s);
                        asm.NeonCnt8B(FpTmp0, FpTmp0);
                        asm.NeonAddv8B(FpTmp0, FpTmp0);
                        asm.FmovToGpr(Tmp0, FpTmp0);
                        DefineGprResult(ins.Dest, Tmp0, true);
                    }
                    break;

                // --- F32 ALU (baseline ARMv8.0 hardware single-precision instructions) ---
                case IrOp.AddF32:
                    if (IsConstF32(ins.Src0, out float fa32_0) && IsConstF32(ins.Src1, out float fb32_0)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, fa32_0 + fb32_0); }
                    else { LoadFp32Into(ins.Src0, FpTmp0); LoadFp32Into(ins.Src1, FpTmp1); asm.FaddF32(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.SubF32:
                    if (IsConstF32(ins.Src0, out float fa32_1) && IsConstF32(ins.Src1, out float fb32_1)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, fa32_1 - fb32_1); }
                    else { LoadFp32Into(ins.Src0, FpTmp0); LoadFp32Into(ins.Src1, FpTmp1); asm.FsubF32(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.MulF32:
                    if (IsConstF32(ins.Src0, out float fa32_2) && IsConstF32(ins.Src1, out float fb32_2)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, fa32_2 * fb32_2); }
                    else { LoadFp32Into(ins.Src0, FpTmp0); LoadFp32Into(ins.Src1, FpTmp1); asm.FmulF32(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.DivF32:
                    if (IsConstF32(ins.Src0, out float fa32_3) && IsConstF32(ins.Src1, out float fb32_3)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, fa32_3 / fb32_3); }
                    else { LoadFp32Into(ins.Src0, FpTmp0); LoadFp32Into(ins.Src1, FpTmp1); asm.FdivF32(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.NegF32:
                    if (IsConstF32(ins.Src0, out float fn32_0)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, -fn32_0); }
                    else { LoadFp32Into(ins.Src0, FpTmp0); asm.FnegF32(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.AbsF32:
                    if (IsConstF32(ins.Src0, out float fabs32_0)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, Math.Abs(fabs32_0)); }
                    else { LoadFp32Into(ins.Src0, FpTmp0); asm.FabsF32(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.SqrtF32:  LoadFp32Into(ins.Src0, FpTmp0); asm.FsqrtF32(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.FloorF32: LoadFp32Into(ins.Src0, FpTmp0); asm.FrintmF32(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.CeilF32:  LoadFp32Into(ins.Src0, FpTmp0); asm.FrintpF32(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.MinF32:
                    LoadFp32Into(ins.Src0, FpTmp0); LoadFp32Into(ins.Src1, FpTmp1);
                    asm.FcmpF32(FpTmp0, FpTmp1);
                    asm.FcselF32(FpTmp0, FpTmp0, FpTmp1, Arm64Cond.Mi);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                case IrOp.MaxF32:
                    LoadFp32Into(ins.Src0, FpTmp0); LoadFp32Into(ins.Src1, FpTmp1);
                    asm.FcmpF32(FpTmp0, FpTmp1);
                    asm.FcselF32(FpTmp0, FpTmp0, FpTmp1, Arm64Cond.Gt);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                case IrOp.FmaF32:
                    LoadFp32Into(ins.Src0, FpTmp0);
                    LoadFp32Into(ins.Src1, FpTmp1);
                    LoadFp32Into(ins.Src2, FpTmp2);
                    asm.FmaddF32(FpTmp0, FpTmp0, FpTmp1, FpTmp2);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;

                // --- F64 ALU (baseline ARMv8.0 hardware instructions) ---
                case IrOp.AddF64:
                    if (IsConstF64(ins.Src0, out double fa0) && IsConstF64(ins.Src1, out double fb0)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa0 + fb0); }
                    else { LoadFpInto(ins.Src0, FpTmp0); LoadFpInto(ins.Src1, FpTmp1); asm.Fadd(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.SubF64:
                    if (IsConstF64(ins.Src0, out double fa1) && IsConstF64(ins.Src1, out double fb1)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa1 - fb1); }
                    else { LoadFpInto(ins.Src0, FpTmp0); LoadFpInto(ins.Src1, FpTmp1); asm.Fsub(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.MulF64:
                    if (IsConstF64(ins.Src0, out double fa2) && IsConstF64(ins.Src1, out double fb2)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa2 * fb2); }
                    else { LoadFpInto(ins.Src0, FpTmp0); LoadFpInto(ins.Src1, FpTmp1); asm.Fmul(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.DivF64:
                    if (IsConstF64(ins.Src0, out double fa3) && IsConstF64(ins.Src1, out double fb3)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa3 / fb3); }
                    else { LoadFpInto(ins.Src0, FpTmp0); LoadFpInto(ins.Src1, FpTmp1); asm.Fdiv(FpTmp0, FpTmp0, FpTmp1); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.NegF64:
                    if (IsConstF64(ins.Src0, out double fn0)) { FreeValueIfDead(ins.Src0); DefineConstF64(ins.Dest, -fn0); }
                    else { LoadFpInto(ins.Src0, FpTmp0); asm.Fneg(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.AbsF64:
                    if (IsConstF64(ins.Src0, out double fabs0)) { FreeValueIfDead(ins.Src0); DefineConstF64(ins.Dest, Math.Abs(fabs0)); }
                    else { LoadFpInto(ins.Src0, FpTmp0); asm.Fabs(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); }
                    break;
                case IrOp.SqrtF64:  LoadFpInto(ins.Src0, FpTmp0); asm.Fsqrt(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.FloorF64: LoadFpInto(ins.Src0, FpTmp0); asm.Frintm(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.CeilF64:  LoadFpInto(ins.Src0, FpTmp0); asm.Frintp(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.MinF64:
                    LoadFpInto(ins.Src0, FpTmp0); LoadFpInto(ins.Src1, FpTmp1);
                    asm.Fcmp(FpTmp0, FpTmp1);
                    asm.Fcsel(FpTmp0, FpTmp0, FpTmp1, Arm64Cond.Mi);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                case IrOp.MaxF64:
                    LoadFpInto(ins.Src0, FpTmp0); LoadFpInto(ins.Src1, FpTmp1);
                    asm.Fcmp(FpTmp0, FpTmp1);
                    asm.Fcsel(FpTmp0, FpTmp0, FpTmp1, Arm64Cond.Gt);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                case IrOp.FmaF64:
                    LoadFpInto(ins.Src0, FpTmp0);
                    LoadFpInto(ins.Src1, FpTmp1);
                    LoadFpInto(ins.Src2, FpTmp2);
                    asm.Fmadd(FpTmp0, FpTmp0, FpTmp1, FpTmp2);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                case IrOp.SinF64: case IrOp.CosF64: case IrOp.TanF64:
                case IrOp.AsinF64: case IrOp.AcosF64: case IrOp.AtanF64:
                case IrOp.SinhF64: case IrOp.CoshF64: case IrOp.TanhF64:
                case IrOp.ExpF64: case IrOp.LogF64: case IrOp.Log10F64: case IrOp.Log2F64:
                    LoadFpInto(ins.Src0, Arm64FpReg.D0);
                    SpillAllLiveRegs();
                    asm.MovImm64(Arm64Reg.X16, NativeMathTable.GetFunctionPointer(ins.Op));
                    asm.Blr(Arm64Reg.X16);
                    DefineFpResult(ins.Dest, Arm64FpReg.D0);
                    break;
                case IrOp.PowF64:
                case IrOp.Atan2F64:
                    LoadFpInto(ins.Src0, Arm64FpReg.D0);
                    LoadFpInto(ins.Src1, Arm64FpReg.D1);
                    SpillAllLiveRegs();
                    asm.MovImm64(Arm64Reg.X16, NativeMathTable.GetFunctionPointer(ins.Op));
                    asm.Blr(Arm64Reg.X16);
                    DefineFpResult(ins.Dest, Arm64FpReg.D0);
                    break;

                // --- Branchless Select ---
                case IrOp.SelectI32:
                case IrOp.SelectI64:
                case IrOp.SelectObj:
                {
                    bool is64 = ins.Op is IrOp.SelectI64 or IrOp.SelectObj;
                    if (IsConstI32(ins.Src0, out int selCond))
                    {
                        FreeValueIfDead(ins.Src0);
                        if (selCond != 0)
                        {
                            var chosen = GetGprOrLoad(ins.Src1, Tmp0, is64);
                            FreeValueIfDead(ins.Src2);
                            DefineGprResult(ins.Dest, chosen, is64);
                        }
                        else
                        {
                            FreeValueIfDead(ins.Src1);
                            var chosen = GetGprOrLoad(ins.Src2, Tmp0, is64);
                            DefineGprResult(ins.Dest, chosen, is64);
                        }
                        break;
                    }
                    var cReg = GetGprOrLoad(ins.Src0, Tmp0, false);
                    var tReg = GetGprOrLoad(ins.Src1, Tmp1, is64);
                    var fReg = GetGprOrLoad(ins.Src2, Tmp2, is64);
                    asm.CmpImm(false, cReg, 0);
                    asm.Csel(is64, Tmp0, tReg, fReg, Arm64Cond.Ne);
                    DefineGprResult(ins.Dest, Tmp0, is64);
                    break;
                }
                case IrOp.SelectF32:
                {
                    if (IsConstI32(ins.Src0, out int selCondF32))
                    {
                        FreeValueIfDead(ins.Src0);
                        if (selCondF32 != 0) { LoadFp32Into(ins.Src1, FpTmp0); FreeValueIfDead(ins.Src2); }
                        else { FreeValueIfDead(ins.Src1); LoadFp32Into(ins.Src2, FpTmp0); }
                        DefineFpResult(ins.Dest, FpTmp0);
                        break;
                    }
                    LoadFp32Into(ins.Src1, FpTmp0);
                    LoadFp32Into(ins.Src2, FpTmp1);
                    var cReg = GetGprOrLoad(ins.Src0, Tmp0, false);
                    asm.CmpImm(false, cReg, 0);
                    asm.FcselF32(FpTmp0, FpTmp0, FpTmp1, Arm64Cond.Ne);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                }
                case IrOp.SelectF64:
                {
                    if (IsConstI32(ins.Src0, out int selCondF64))
                    {
                        FreeValueIfDead(ins.Src0);
                        if (selCondF64 != 0) { LoadFpInto(ins.Src1, FpTmp0); FreeValueIfDead(ins.Src2); }
                        else { FreeValueIfDead(ins.Src1); LoadFpInto(ins.Src2, FpTmp0); }
                        DefineFpResult(ins.Dest, FpTmp0);
                        break;
                    }
                    LoadFpInto(ins.Src1, FpTmp0);
                    LoadFpInto(ins.Src2, FpTmp1);
                    var cReg = GetGprOrLoad(ins.Src0, Tmp0, false);
                    asm.CmpImm(false, cReg, 0);
                    asm.Fcsel(FpTmp0, FpTmp0, FpTmp1, Arm64Cond.Ne);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                }

                // --- Conversions & Bitcasts ---
                case IrOp.I32ToI64:
                    if (IsConstI32(ins.Src0, out int c32to64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, c32to64); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.Sxtw(Tmp0, s); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.I32ToI64U:
                    if (IsConstI32(ins.Src0, out int c32to64u)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, (uint)c32to64u); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.Mov32(Tmp0, s); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.I64ToI32:
                    if (IsConstI64(ins.Src0, out long c64to32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, (int)c64to32); }
                    else { var s = GetGprOrLoad(ins.Src0, Tmp0, true); asm.Mov32(Tmp0, s); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.I32ToF32:        { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.ScvtfF32(false, FpTmp0, s); DefineFpResult(ins.Dest, FpTmp0); break; }
                case IrOp.I64ToF32:        { var s = GetGprOrLoad(ins.Src0, Tmp0, true); asm.ScvtfF32(true, FpTmp0, s); DefineFpResult(ins.Dest, FpTmp0); break; }
                case IrOp.F32ToI32:        LoadFp32Into(ins.Src0, FpTmp0); asm.FcvtzsF32(false, Tmp0, FpTmp0); DefineGprResult(ins.Dest, Tmp0, false); break;
                case IrOp.F32ToI64:        LoadFp32Into(ins.Src0, FpTmp0); asm.FcvtzsF32(true, Tmp0, FpTmp0); DefineGprResult(ins.Dest, Tmp0, true); break;
                case IrOp.F32ToF64:        LoadFp32Into(ins.Src0, FpTmp0); asm.FcvtF32ToF64(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.F64ToF32:        LoadFpInto(ins.Src0, FpTmp0); asm.FcvtF64ToF32(FpTmp0, FpTmp0); DefineFpResult(ins.Dest, FpTmp0); break;
                case IrOp.BitCastI32ToF32: { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.FmovF32FromGpr32(FpTmp0, s); DefineFpResult(ins.Dest, FpTmp0); break; }
                case IrOp.BitCastF32ToI32: LoadFp32Into(ins.Src0, FpTmp0); asm.FmovGpr32FromF32(Tmp0, FpTmp0); DefineGprResult(ins.Dest, Tmp0, false); break;
                case IrOp.I32ToF64:        { var s = GetGprOrLoad(ins.Src0, Tmp0, false); asm.Scvtf(false, FpTmp0, s); DefineFpResult(ins.Dest, FpTmp0); break; }
                case IrOp.I64ToF64:        { var s = GetGprOrLoad(ins.Src0, Tmp0, true); asm.Scvtf(true, FpTmp0, s); DefineFpResult(ins.Dest, FpTmp0); break; }
                case IrOp.F64ToI32:        LoadFpInto(ins.Src0, FpTmp0); asm.Fcvtzs(false, Tmp0, FpTmp0); DefineGprResult(ins.Dest, Tmp0, false); break;
                case IrOp.F64ToI64:        LoadFpInto(ins.Src0, FpTmp0); asm.Fcvtzs(true, Tmp0, FpTmp0); DefineGprResult(ins.Dest, Tmp0, true); break;
                case IrOp.BitCastI64ToF64: { var s = GetGprOrLoad(ins.Src0, Tmp0, true); asm.FmovFromGpr(FpTmp0, s); DefineFpResult(ins.Dest, FpTmp0); break; }
                case IrOp.BitCastF64ToI64: LoadFpInto(ins.Src0, FpTmp0); asm.FmovToGpr(Tmp0, FpTmp0); DefineGprResult(ins.Dest, Tmp0, true); break;

                // --- Comparisons (with fused compare-and-branch + imm12) ---
                case IrOp.EqI32: case IrOp.NeI32: case IrOp.LtSI32: case IrOp.LeSI32:
                case IrOp.GtSI32: case IrOp.GeSI32:
                case IrOp.LtUI32: case IrOp.LeUI32: case IrOp.GtUI32: case IrOp.GeUI32:
                {
                    var cond = ins.Op switch
                    {
                        IrOp.EqI32 => Arm64Cond.Eq, IrOp.NeI32 => Arm64Cond.Ne,
                        IrOp.LtSI32 => Arm64Cond.Lt, IrOp.LeSI32 => Arm64Cond.Le,
                        IrOp.GtSI32 => Arm64Cond.Gt, IrOp.GeSI32 => Arm64Cond.Ge,
                        IrOp.LtUI32 => Arm64Cond.Cc, IrOp.LeUI32 => Arm64Cond.Ls,
                        IrOp.GtUI32 => Arm64Cond.Hi, _ => Arm64Cond.Cs,
                    };
                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (fused && enablePeepholes && ins.Op is IrOp.EqI32 or IrOp.NeI32)
                    {
                        bool src1Zero = IsConstI32(ins.Src1, out int z1) && z1 == 0;
                        bool src0Zero = !src1Zero && IsConstI32(ins.Src0, out int z0) && z0 == 0;
                        if (src1Zero || src0Zero)
                        {
                            int valId = src1Zero ? ins.Src0 : ins.Src1;
                            int zeroId = src1Zero ? ins.Src1 : ins.Src0;
                            var reg = GetGprOrLoad(valId, Tmp0, false);
                            FreeValueIfDead(zeroId);
                            stillInDominatingEntry = false;
                            ref readonly var br = ref instrs[++i];
                            vals[ins.Dest].RemainingUses = 0;
                            bool branchOnZero = (ins.Op == IrOp.EqI32) == (br.Op == IrOp.BranchIfTrue);
                            if (branchOnZero) asm.Cbz(false, reg, irLabels[br.Src1]);
                            else asm.Cbnz(false, reg, irLabels[br.Src1]);
                            break;
                        }
                    }

                    if (IsConstI32(ins.Src1, out int cmpImm) && (uint)cmpImm <= 4095u)
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                        FreeValueIfDead(ins.Src1);
                        asm.CmpImm(false, lhs, cmpImm);
                    }
                    else
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                        var rhs = GetGprOrLoad(ins.Src1, Tmp1, false);
                        asm.Cmp(false, lhs, rhs);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.BCond(br.Op == IrOp.BranchIfTrue ? cond : (Arm64Cond)((byte)cond ^ 1), irLabels[br.Src1]);
                        RecordBoundsFromBranchFallthrough(ins.Op, ins.Src0, ins.Src1, br.Op == IrOp.BranchIfTrue, defIndex);
                    }
                    else
                    {
                        asm.Cset(Tmp0, cond);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }
                case IrOp.EqI64: case IrOp.NeI64: case IrOp.EqObj: case IrOp.NeObj:
                case IrOp.LtSI64: case IrOp.LeSI64:
                case IrOp.GtSI64: case IrOp.GeSI64:
                case IrOp.LtUI64: case IrOp.LeUI64: case IrOp.GtUI64: case IrOp.GeUI64:
                {
                    var cond = ins.Op switch
                    {
                        IrOp.EqI64 or IrOp.EqObj => Arm64Cond.Eq,
                        IrOp.NeI64 or IrOp.NeObj => Arm64Cond.Ne,
                        IrOp.LtSI64 => Arm64Cond.Lt, IrOp.LeSI64 => Arm64Cond.Le,
                        IrOp.GtSI64 => Arm64Cond.Gt, IrOp.GeSI64 => Arm64Cond.Ge,
                        IrOp.LtUI64 => Arm64Cond.Cc, IrOp.LeUI64 => Arm64Cond.Ls,
                        IrOp.GtUI64 => Arm64Cond.Hi, _ => Arm64Cond.Cs,
                    };
                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (fused && enablePeepholes && ins.Op is IrOp.EqI64 or IrOp.NeI64 or IrOp.EqObj or IrOp.NeObj)
                    {
                        bool src1Zero = IsConstI64(ins.Src1, out long z1) && z1 == 0;
                        bool src0Zero = !src1Zero && IsConstI64(ins.Src0, out long z0) && z0 == 0;
                        if (src1Zero || src0Zero)
                        {
                            int valId = src1Zero ? ins.Src0 : ins.Src1;
                            int zeroId = src1Zero ? ins.Src1 : ins.Src0;
                            var reg = GetGprOrLoad(valId, Tmp0, true);
                            FreeValueIfDead(zeroId);
                            stillInDominatingEntry = false;
                            ref readonly var br = ref instrs[++i];
                            vals[ins.Dest].RemainingUses = 0;
                            bool branchOnZero = (ins.Op is IrOp.EqI64 or IrOp.EqObj) == (br.Op == IrOp.BranchIfTrue);
                            if (branchOnZero) asm.Cbz(true, reg, irLabels[br.Src1]);
                            else asm.Cbnz(true, reg, irLabels[br.Src1]);
                            break;
                        }
                    }

                    if (IsConstI64(ins.Src1, out long cmpImm64) && (ulong)cmpImm64 <= 4095UL)
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, true);
                        FreeValueIfDead(ins.Src1);
                        asm.CmpImm(true, lhs, (int)cmpImm64);
                    }
                    else
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, true);
                        var rhs = GetGprOrLoad(ins.Src1, Tmp1, true);
                        asm.Cmp(true, lhs, rhs);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.BCond(br.Op == IrOp.BranchIfTrue ? cond : (Arm64Cond)((byte)cond ^ 1), irLabels[br.Src1]);
                    }
                    else
                    {
                        asm.Cset(Tmp0, cond);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }
                case IrOp.EqF32: case IrOp.NeF32: case IrOp.LtF32: case IrOp.LeF32: case IrOp.GtF32: case IrOp.GeF32:
                {
                    LoadFp32Into(ins.Src0, FpTmp0);
                    LoadFp32Into(ins.Src1, FpTmp1);
                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    Arm64Cond cond;
                    if (ins.Op == IrOp.LeF32)
                    {
                        asm.FcmpF32(FpTmp1, FpTmp0);
                        cond = Arm64Cond.Ge;
                    }
                    else
                    {
                        asm.FcmpF32(FpTmp0, FpTmp1);
                        cond = ins.Op switch
                        {
                            IrOp.EqF32 => Arm64Cond.Eq,
                            IrOp.NeF32 => Arm64Cond.Ne,
                            IrOp.LtF32 => Arm64Cond.Mi,
                            IrOp.GtF32 => Arm64Cond.Gt,
                            _ => Arm64Cond.Ge,
                        };
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.BCond(br.Op == IrOp.BranchIfTrue ? cond : (Arm64Cond)((byte)cond ^ 1), irLabels[br.Src1]);
                    }
                    else
                    {
                        asm.Cset(Tmp0, cond);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }
                case IrOp.EqF64: case IrOp.NeF64: case IrOp.LtF64: case IrOp.LeF64: case IrOp.GtF64: case IrOp.GeF64:
                {
                    LoadFpInto(ins.Src0, FpTmp0);
                    LoadFpInto(ins.Src1, FpTmp1);
                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    Arm64Cond cond;
                    if (ins.Op == IrOp.LeF64)
                    {
                        // FCMP b, a -> GE (ordered b >= a; NaN sets C=1,Z=0,N=0,V=1 so GE is false!)
                        asm.Fcmp(FpTmp1, FpTmp0);
                        cond = Arm64Cond.Ge;
                    }
                    else
                    {
                        asm.Fcmp(FpTmp0, FpTmp1);
                        cond = ins.Op switch
                        {
                            IrOp.EqF64 => Arm64Cond.Eq, // Z=1 (NaN -> Z=0)
                            IrOp.NeF64 => Arm64Cond.Ne, // Z=0 (NaN -> Z=0 -> true!)
                            IrOp.LtF64 => Arm64Cond.Mi, // N=1 (NaN -> N=0)
                            IrOp.GtF64 => Arm64Cond.Gt, // Z=0 && N==V (NaN -> V=1, N=0 -> false)
                            _ => Arm64Cond.Ge,          // N==V (NaN -> false)
                        };
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.BCond(br.Op == IrOp.BranchIfTrue ? cond : (Arm64Cond)((byte)cond ^ 1), irLabels[br.Src1]);
                    }
                    else
                    {
                        asm.Cset(Tmp0, cond);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }

                // --- Bounds-Checked Buffers ---
                case IrOp.BufLen:
                {
                    EmitCheckedBufferExistence(ins.Aux);
                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        if ((uint)ins.Aux < (uint)bufLenReg.Length && bufLenReg[ins.Aux] >= 0)
                        {
                            DefineGprResult(ins.Dest, (Arm64Reg)bufLenReg[ins.Aux], false);
                        }
                        else
                        {
                            asm.Ldr64(Tmp4, RegCtx, NativeExecContext.OffsetBuffers);
                            long descOff64 = (long)ins.Aux * NativeBufferDescriptor.StructSize;
                            if (descOff64 + NativeBufferDescriptor.OffsetByteLength <= 16380)
                            {
                                asm.Ldr32(Tmp0, Tmp4, (int)descOff64 + NativeBufferDescriptor.OffsetByteLength);
                            }
                            else
                            {
                                asm.MovImm64(Tmp3, descOff64);
                                asm.Add(true, Tmp4, Tmp4, Tmp3);
                                asm.Ldr32(Tmp0, Tmp4, NativeBufferDescriptor.OffsetByteLength);
                            }
                            DefineGprResult(ins.Dest, Tmp0, false);
                        }
                    }
                    break;
                }
                case IrOp.BufLoadU8:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 1, 1, false, false, out var bReg, out var iReg, out _, out int immOff, out bool useReg))
                    {
                        if (useReg) asm.LdrU8Reg(Tmp0, bReg, iReg);
                        else asm.LdrU8(Tmp0, bReg, immOff);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadU16:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 2, 2, false, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    {
                        if (useReg) asm.LdrU16Reg(Tmp0, bReg, iReg, scaled: sh == 1);
                        else asm.LdrU16(Tmp0, bReg, immOff);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadI32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, 4, false, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    {
                        if (useReg) asm.Ldr32Reg(Tmp0, bReg, iReg, scaled: sh == 2);
                        else asm.Ldr32(Tmp0, bReg, immOff);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadI64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, 8, false, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    {
                        if (useReg) asm.Ldr64Reg(Tmp0, bReg, iReg, scaled: sh == 3);
                        else asm.Ldr64(Tmp0, bReg, immOff);
                        DefineGprResult(ins.Dest, Tmp0, true);
                    }
                    else DefineConstI64(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadF32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, 4, false, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    {
                        if (useReg) asm.LdrF32Reg(FpTmp0, bReg, iReg, scaled: sh == 2);
                        else asm.LdrF32(FpTmp0, bReg, immOff);
                        DefineFpResult(ins.Dest, FpTmp0);
                    }
                    else DefineConstF32(ins.Dest, 0f);
                    break;
                }
                case IrOp.BufLoadF64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, 8, false, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    {
                        if (useReg) asm.LdrF64Reg(FpTmp0, bReg, iReg, scaled: sh == 3);
                        else asm.LdrF64(FpTmp0, bReg, immOff);
                        DefineFpResult(ins.Dest, FpTmp0);
                    }
                    else DefineConstF64(ins.Dest, 0.0);
                    break;
                }

                case IrOp.BufStoreU8:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 1, 1, true, false, out var bReg, out var iReg, out _, out int immOff, out bool useReg))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, false); if (useReg) asm.Str8Reg(src, bReg, iReg); else asm.Str8(src, bReg, immOff); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreU16:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 2, 2, true, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, false); if (useReg) asm.Str16Reg(src, bReg, iReg, scaled: sh == 1); else asm.Str16(src, bReg, immOff); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreI32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, 4, true, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, false); if (useReg) asm.Str32Reg(src, bReg, iReg, scaled: sh == 2); else asm.Str32(src, bReg, immOff); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreI64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, 8, true, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, true); if (useReg) asm.Str64Reg(src, bReg, iReg, scaled: sh == 3); else asm.Str64(src, bReg, immOff); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreF32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, 4, true, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    { LoadFp32Into(ins.Src1, FpTmp0); if (useReg) asm.StrF32Reg(FpTmp0, bReg, iReg, scaled: sh == 2); else asm.StrF32(FpTmp0, bReg, immOff); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreF64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, 8, true, false, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    { LoadFpInto(ins.Src1, FpTmp0); if (useReg) asm.StrF64Reg(FpTmp0, bReg, iReg, scaled: sh == 3); else asm.StrF64(FpTmp0, bReg, immOff); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }

                // --- Hoisted Bounds-Checked Buffer Windows ---
                case IrOp.CheckBufWindow:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, (int)ins.Imm, 1, ins.Src1 != 0, isWindow: true, out var bReg, out var iReg, out int sh, out int immOff, out bool useReg))
                    {
                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                        {
                            Arm64Reg resReg;
                            if (useReg)
                            {
                                asm.Add64Uxtw(Tmp0, bReg, iReg, sh);
                                resReg = Tmp0;
                            }
                            else if (immOff > 0)
                            {
                                asm.AddImm64(Tmp0, bReg, immOff);
                                resReg = Tmp0;
                            }
                            else if (bReg == TmpAddr && vals[ins.Dest].SpOffset > 32760)
                            {
                                asm.Mov64(Tmp0, TmpAddr);
                                resReg = Tmp0;
                            }
                            else
                            {
                                resReg = bReg;
                            }
                            DefineGprResult(ins.Dest, resReg, true);
                        }
                    }
                    else DefineConstI64(ins.Dest, 0);
                    break;
                }
                case IrOp.WindowLoadU8:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 1);
                    asm.LdrU8(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.WindowLoadU16:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 2);
                    asm.LdrU16(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.WindowLoadI32:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.Ldr32(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.WindowLoadI64:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.Ldr64(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, true);
                    break;
                }
                case IrOp.WindowLoadF32:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.LdrF32(FpTmp0, b, off);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                }
                case IrOp.WindowLoadF64:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.LdrF64(FpTmp0, b, off);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                }
                case IrOp.WindowLoadObj:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.Ldr64(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, true);
                    break;
                }
                case IrOp.WindowStoreU8:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 1);
                    asm.Str8(src, b, off);
                    break;
                }
                case IrOp.WindowStoreU16:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 2);
                    asm.Str16(src, b, off);
                    break;
                }
                case IrOp.WindowStoreI32:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.Str32(src, b, off);
                    break;
                }
                case IrOp.WindowStoreI64:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, true);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.Str64(src, b, off);
                    break;
                }
                case IrOp.WindowStoreF32:
                {
                    LoadFp32Into(ins.Src1, FpTmp0);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.StrF32(FpTmp0, b, off);
                    break;
                }
                case IrOp.WindowStoreF64:
                {
                    LoadFpInto(ins.Src1, FpTmp0);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.StrF64(FpTmp0, b, off);
                    break;
                }
                case IrOp.WindowStoreObj:
                {
                    bool isConstNull = ((uint)ins.Src1 < (uint)valCount && defIndex[ins.Src1] >= 0 && instrs[defIndex[ins.Src1]].Op == IrOp.ConstNullObj)
                        || (IsConstI64(ins.Src1, out long cVal) && cVal == 0);
                    if (isConstNull)
                    {
                        FreeValueIfDead(ins.Src1);
                        FreeValueIfDead(ins.Src2);
                        var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                        asm.Str64(Arm64Reg.Xzr, b, off);
                        break;
                    }
                    LoadGprInto(ins.Src2, Tmp0, true); // arrayObj
                    LoadGprInto(ins.Src0, Tmp1, true); // window base
                    int immOff = (int)ins.Imm;
                    if (immOff != 0)
                    {
                        if (immOff > 0 && immOff <= 4095)
                            asm.AddImm64(Tmp1, Tmp1, immOff);
                        else
                        {
                            asm.MovImm64(Tmp4, immOff);
                            asm.Add(true, Tmp1, Tmp1, Tmp4);
                        }
                    }
                    LoadGprInto(ins.Src1, Tmp2, true); // valueObj
                    SpillAllLiveRegs();
                    int lblNull = asm.CreateLabel();
                    int lblDone = asm.CreateLabel();
                    asm.Cbz(true, Tmp2, lblNull);
                    EmitCallBuiltInHelper(BuiltInHelperIndex.WriteBarrierArrayElem);
                    asm.B(lblDone);
                    asm.BindLabel(lblNull);
                    asm.Str64(Arm64Reg.Xzr, Tmp1, 0);
                    asm.BindLabel(lblDone);
                    break;
                }

                // --- Managed Object Access (Phase 2) ---
                case IrOp.CheckNotNull:
                {
                    if (IsConstI64(ins.Src0, out long nullCheckConst))
                    {
                        FreeValueIfDead(ins.Src0);
                        if (nullCheckConst == 0)
                            asm.B(lblTrapNullRef);
                        DefineConstI64(ins.Dest, nullCheckConst);
                        break;
                    }
                    var objReg = GetGprOrLoad(ins.Src0, Tmp0, true);
                    asm.Cbz(true, objReg, lblTrapNullRef);
                    DefineGprResult(ins.Dest, objReg, true);
                    break;
                }
                case IrOp.ObjLoadTypeToken:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, ClrObjectLayout.TypeTokenOffset, 8);
                    asm.Ldr64(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, true);
                    break;
                }
                case IrOp.CheckExactType:
                {
                    var objReg = GetGprOrLoad(ins.Src0, Tmp3, true);
                    int off = ClrObjectLayout.TypeTokenOffset;
                    if (off >= 0 && (off & 7) == 0 && (off >> 3) <= 4095)
                    {
                        asm.Ldr64(Tmp0, objReg, off);
                    }
                    else
                    {
                        asm.MovImm64(TmpAddr, off);
                        asm.Add(true, TmpAddr, objReg, TmpAddr);
                        asm.Ldr64(Tmp0, TmpAddr, 0);
                    }
                    asm.MovImm64(Tmp1, ins.Imm);
                    asm.Cmp(true, Tmp0, Tmp1);
                    asm.BCond(Arm64Cond.Ne, lblTrapTypeMismatch);
                    DefineGprResult(ins.Dest, objReg, true);
                    break;
                }
                case IrOp.GuardTypeToken:
                {
                    stillInDominatingEntry = false;
                    var objReg = GetGprOrLoad(ins.Src0, Tmp3, true);
                    int off = ClrObjectLayout.TypeTokenOffset;
                    if (off >= 0 && (off & 7) == 0 && (off >> 3) <= 4095)
                    {
                        asm.Ldr64(Tmp0, objReg, off);
                    }
                    else
                    {
                        asm.MovImm64(TmpAddr, off);
                        asm.Add(true, TmpAddr, objReg, TmpAddr);
                        asm.Ldr64(Tmp0, TmpAddr, 0);
                    }
                    asm.MovImm64(Tmp1, ins.Imm);
                    asm.Cmp(true, Tmp0, Tmp1);
                    asm.BCond(Arm64Cond.Ne, irLabels[ins.Src1]);
                    break;
                }
                case IrOp.ProfileTypeToken:
                {
                    if (typeProfilesAddress != 0)
                    {
                        var objReg = GetGprOrLoad(ins.Src0, Tmp3, true);
                        int off = ClrObjectLayout.TypeTokenOffset;
                        if (off >= 0 && (off & 7) == 0 && (off >> 3) <= 4095)
                        {
                            asm.Ldr64(Tmp0, objReg, off);
                        }
                        else
                        {
                            asm.MovImm64(TmpAddr, off);
                            asm.Add(true, TmpAddr, objReg, TmpAddr);
                            asm.Ldr64(Tmp0, TmpAddr, 0);
                        }
                        nint slotAddr = typeProfilesAddress + (nint)ins.Aux * NativeTypeProfileSlot.StructSize;
                        asm.MovImm64(Tmp1, slotAddr);

                        if (ins.Src1 != 0)
                        {
                            asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetMissCount);
                            asm.AddImm64(Tmp2, Tmp2, 1);
                            asm.Str64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetMissCount);
                            if (deoptCounterAddress != 0)
                            {
                                asm.MovImm64(Tmp3, deoptCounterAddress);
                                asm.Ldr64(Tmp2, Tmp3, 0);
                                asm.SubImm64(Tmp2, Tmp2, 1);
                                asm.Str64(Tmp2, Tmp3, 0);
                            }
                        }

                        int lblCheckT0Zero = asm.CreateLabel();
                        int lblCheckT1 = asm.CreateLabel();
                        int lblCheckT1Zero = asm.CreateLabel();
                        int lblMarkMega = asm.CreateLabel();
                        int lblDone = asm.CreateLabel();

                        asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetToken0);
                        asm.Cmp(true, Tmp2, Tmp0);
                        asm.BCond(Arm64Cond.Ne, lblCheckT0Zero);
                        asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount0);
                        asm.AddImm64(Tmp2, Tmp2, 1);
                        asm.Str64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount0);
                        asm.B(lblDone);

                        asm.BindLabel(lblCheckT0Zero);
                        asm.Cbnz(true, Tmp2, lblCheckT1);
                        asm.Str64(Tmp0, Tmp1, NativeTypeProfileSlot.OffsetToken0);
                        asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount0);
                        asm.AddImm64(Tmp2, Tmp2, 1);
                        asm.Str64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount0);
                        asm.B(lblDone);

                        asm.BindLabel(lblCheckT1);
                        asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetToken1);
                        asm.Cmp(true, Tmp2, Tmp0);
                        asm.BCond(Arm64Cond.Ne, lblCheckT1Zero);
                        asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount1);
                        asm.AddImm64(Tmp2, Tmp2, 1);
                        asm.Str64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount1);
                        asm.B(lblDone);

                        asm.BindLabel(lblCheckT1Zero);
                        asm.Cbnz(true, Tmp2, lblMarkMega);
                        asm.Str64(Tmp0, Tmp1, NativeTypeProfileSlot.OffsetToken1);
                        asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount1);
                        asm.AddImm64(Tmp2, Tmp2, 1);
                        asm.Str64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount1);
                        asm.B(lblDone);

                        asm.BindLabel(lblMarkMega);
                        asm.MovImm64(Tmp2, NativeTypeProfileSlot.MegamorphicSentinel);
                        asm.Str64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetToken1);
                        asm.Ldr64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount1);
                        asm.AddImm64(Tmp2, Tmp2, 1);
                        asm.Str64(Tmp2, Tmp1, NativeTypeProfileSlot.OffsetCount1);

                        asm.BindLabel(lblDone);
                    }
                    else
                    {
                        FreeValueIfDead(ins.Src0);
                    }
                    break;
                }
                case IrOp.ObjLoadU8:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 1);
                    asm.LdrU8(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.ObjLoadU16:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 2);
                    asm.LdrU16(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.ObjLoadI32:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.Ldr32(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.ObjLoadI64:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.Ldr64(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, true);
                    break;
                }
                case IrOp.ObjLoadF32:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.LdrF32(FpTmp0, b, off);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                }
                case IrOp.ObjLoadF64:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.LdrF64(FpTmp0, b, off);
                    DefineFpResult(ins.Dest, FpTmp0);
                    break;
                }
                case IrOp.ObjLoadObj:
                {
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.Ldr64(Tmp0, b, off);
                    DefineGprResult(ins.Dest, Tmp0, true);
                    break;
                }
                case IrOp.ObjStoreU8:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 1);
                    asm.Str8(src, b, off);
                    break;
                }
                case IrOp.ObjStoreU16:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 2);
                    asm.Str16(src, b, off);
                    break;
                }
                case IrOp.ObjStoreI32:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.Str32(src, b, off);
                    break;
                }
                case IrOp.ObjStoreI64:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, true);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.Str64(src, b, off);
                    break;
                }
                case IrOp.ObjStoreF32:
                {
                    LoadFp32Into(ins.Src1, FpTmp0);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 4);
                    asm.StrF32(FpTmp0, b, off);
                    break;
                }
                case IrOp.ObjStoreF64:
                {
                    LoadFpInto(ins.Src1, FpTmp0);
                    var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                    asm.StrF64(FpTmp0, b, off);
                    break;
                }
                case IrOp.ObjStoreObj:
                {
                    bool isConstNull = ((uint)ins.Src1 < (uint)valCount && defIndex[ins.Src1] >= 0 && instrs[defIndex[ins.Src1]].Op == IrOp.ConstNullObj)
                        || (IsConstI64(ins.Src1, out long cVal) && cVal == 0);
                    if (isConstNull)
                    {
                        FreeValueIfDead(ins.Src1);
                        var (b, off) = PrepareWindowAddr(ins.Src0, (int)ins.Imm, 8);
                        asm.Str64(Arm64Reg.Xzr, b, off);
                        break;
                    }
                    LoadGprInto(ins.Src0, Tmp0, true); // objBase
                    LoadGprInto(ins.Src1, Tmp1, true); // valueObj
                    int immOff = (int)ins.Imm;
                    if (immOff != 0)
                    {
                        if (immOff > 0 && immOff <= 4095)
                            asm.AddImm64(Tmp0, Tmp0, immOff);
                        else
                        {
                            asm.MovImm64(Tmp4, immOff);
                            asm.Add(true, Tmp0, Tmp0, Tmp4);
                        }
                    }
                    SpillAllLiveRegs();
                    int lblNull = asm.CreateLabel();
                    int lblDone = asm.CreateLabel();
                    asm.Cbz(true, Tmp1, lblNull);
                    asm.Mov64(Arm64Reg.X0, Tmp0);
                    asm.Mov64(Arm64Reg.X1, Tmp1);
                    asm.Ldr64(Tmp4, RegCtx, NativeExecContext.OffsetBuiltInHelpers);
                    asm.Ldr64(Tmp4, Tmp4, BuiltInHelperIndex.WriteBarrierObj * 8);
                    asm.Blr(Tmp4);
                    asm.B(lblDone);
                    asm.BindLabel(lblNull);
                    asm.Str64(Arm64Reg.Xzr, Tmp0, 0);
                    asm.BindLabel(lblDone);
                    break;
                }
                case IrOp.ObjSliceWindow:
                {
                    ClrObjectLayout.UnpackSliceOffsets(ins.Imm, out int lenOff, out int dataOff);
                    ClrObjectLayout.UnpackSliceMeta(ins.Src2, out int elemSize, out _, out _);
                    int sliceCount = ins.Aux;

                    var objReg = GetGprOrLoad(ins.Src0, Tmp3, true);
                    if ((lenOff & 3) == 0 && (lenOff >> 2) <= 4095)
                    {
                        asm.Ldr32(Tmp0, objReg, lenOff);
                    }
                    else
                    {
                        if (lenOff <= 4095)
                            asm.AddImm64(Tmp4, objReg, lenOff);
                        else
                        {
                            asm.MovImm64(Tmp4, lenOff);
                            asm.Add(true, Tmp4, objReg, Tmp4);
                        }
                        asm.Ldr32(Tmp0, Tmp4, 0);
                    }

                    if (IsConstI32(ins.Src1, out int constIdx))
                    {
                        FreeValueIfDead(ins.Src1);
                        if (constIdx < 0)
                        {
                            asm.B(lblTrapBufOob);
                            DefineConstI64(ins.Dest, 0);
                            break;
                        }
                        long reqLen = (long)constIdx + sliceCount;
                        if (reqLen > int.MaxValue)
                        {
                            asm.B(lblTrapBufOob);
                            DefineConstI64(ins.Dest, 0);
                            break;
                        }
                        int reqLen32 = (int)reqLen;
                        if (reqLen32 <= 4095)
                            asm.CmpImm(false, Tmp0, reqLen32);
                        else
                        {
                            asm.MovImm32(Tmp1, reqLen32);
                            asm.Cmp(false, Tmp0, Tmp1);
                        }
                        asm.BCond(Arm64Cond.Cc, lblTrapBufOob);

                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                        {
                            long byteOff = (long)dataOff + (long)constIdx * elemSize;
                            if (byteOff == 0)
                                asm.Mov64(Tmp0, objReg);
                            else if ((ulong)byteOff <= 4095UL)
                                asm.AddImm64(Tmp0, objReg, (int)byteOff);
                            else
                            {
                                asm.MovImm64(Tmp1, byteOff);
                                asm.Add(true, Tmp0, objReg, Tmp1);
                            }
                            DefineGprResult(ins.Dest, Tmp0, true);
                        }
                        break;
                    }

                    LoadGprInto(ins.Src1, Tmp1, false);
                    if (sliceCount == 1)
                    {
                        asm.Cmp(false, Tmp1, Tmp0);
                        asm.BCond(Arm64Cond.Cs, lblTrapBufOob);
                    }
                    else
                    {
                        asm.Mov32(Tmp1, Tmp1);
                        if (sliceCount <= 4095)
                            asm.AddImm64(Tmp2, Tmp1, sliceCount);
                        else
                        {
                            asm.MovImm64(Tmp2, sliceCount);
                            asm.Add(true, Tmp2, Tmp1, Tmp2);
                        }
                        asm.Cmp(true, Tmp2, Tmp0);
                        asm.BCond(Arm64Cond.Hi, lblTrapBufOob);
                    }

                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        if (dataOff == 0)
                            asm.Mov64(Tmp0, objReg);
                        else if (dataOff <= 4095)
                            asm.AddImm64(Tmp0, objReg, dataOff);
                        else
                        {
                            asm.MovImm64(Tmp2, dataOff);
                            asm.Add(true, Tmp0, objReg, Tmp2);
                        }

                        if (elemSize == 1)
                            asm.Add64Uxtw(Tmp0, Tmp0, Tmp1, 0);
                        else if (elemSize == 2)
                            asm.Add64Uxtw(Tmp0, Tmp0, Tmp1, 1);
                        else if (elemSize == 4)
                            asm.Add64Uxtw(Tmp0, Tmp0, Tmp1, 2);
                        else if (elemSize == 8)
                            asm.Add64Uxtw(Tmp0, Tmp0, Tmp1, 3);
                        else if ((elemSize & (elemSize - 1)) == 0)
                        {
                            int shift = BitOperations.TrailingZeroCount((uint)elemSize);
                            asm.Mov32(Tmp1, Tmp1);
                            asm.LslImm(true, Tmp1, Tmp1, shift);
                            asm.Add(true, Tmp0, Tmp0, Tmp1);
                        }
                        else
                        {
                            asm.Mov32(Tmp1, Tmp1);
                            asm.MovImm64(Tmp2, elemSize);
                            asm.Mul(true, Tmp1, Tmp1, Tmp2);
                            asm.Add(true, Tmp0, Tmp0, Tmp1);
                        }
                        DefineGprResult(ins.Dest, Tmp0, true);
                    }
                    break;
                }

                // --- Constant Data ---
                case IrOp.DataLen:
                    DefineConstI32(ins.Dest, module.ConstData[ins.Aux].Length);
                    break;
                case IrOp.DataLoadU8:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 1)) { asm.LdrU8(Tmp0, TmpAddr, 0); DefineGprResult(ins.Dest, Tmp0, false); }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                case IrOp.DataLoadU16:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 2)) { asm.LdrU16(Tmp0, TmpAddr, 0); DefineGprResult(ins.Dest, Tmp0, false); }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                case IrOp.DataLoadI64:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 8)) { asm.Ldr64(Tmp0, TmpAddr, 0); DefineGprResult(ins.Dest, Tmp0, true); }
                    else DefineConstI64(ins.Dest, 0);
                    break;
                case IrOp.DataLoadF32:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 4)) { asm.LdrF32(FpTmp0, TmpAddr, 0); DefineFpResult(ins.Dest, FpTmp0); }
                    else DefineConstF32(ins.Dest, 0f);
                    break;

                // --- Scan Intrinsics ---
                case IrOp.MatchBytes:
                {
                    LoadGprInto(ins.Src0, Tmp3, false);
                    LoadGprInto(ins.Src1, Tmp1, false);
                    LoadGprInto(ins.Src2, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.Mov32(Tmp3, Tmp3);
                    asm.LslImm(true, Tmp1, Tmp1, 32);
                    asm.Orr(true, Tmp1, Tmp1, Tmp3);
                    asm.MovImm64(Tmp0, ins.Imm);
                    EmitCallBuiltInHelper(BuiltInHelperIndex.MatchBytes);
                    DefineGprResult(ins.Dest, Arm64Reg.X0, false);
                    break;
                }
                case IrOp.CopyDataToBuf:
                {
                    LoadGprInto(ins.Src0, Tmp3, false);
                    LoadGprInto(ins.Src1, Tmp1, false);
                    LoadGprInto(ins.Src2, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.Mov32(Tmp3, Tmp3);
                    asm.LslImm(true, Tmp1, Tmp1, 32);
                    asm.Orr(true, Tmp1, Tmp1, Tmp3);
                    asm.MovImm64(Tmp0, ins.Imm);
                    EmitCallBuiltInHelper(BuiltInHelperIndex.CopyDataToBuf);
                    break;
                }
                case IrOp.FindCharU16:
                case IrOp.FindByteU8:
                    LoadGprInto(ins.Src0, Tmp1, false);
                    LoadGprInto(ins.Src1, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.MovImm32(Tmp0, ins.Aux);
                    EmitCallBuiltInHelper(ins.Op == IrOp.FindCharU16 ? BuiltInHelperIndex.FindCharU16 : BuiltInHelperIndex.FindByteU8);
                    DefineGprResult(ins.Dest, Arm64Reg.X0, false);
                    break;
                case IrOp.FindCharRangeU16:
                case IrOp.SkipCharRangeU16:
                    LoadGprInto(ins.Src0, Tmp1, false);
                    LoadGprInto(ins.Src1, Tmp3, false);
                    LoadGprInto(ins.Src2, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.MovImm32(Tmp0, 0xFFFF);
                    asm.And(false, Tmp3, Tmp3, Tmp0);
                    asm.And(false, Tmp2, Tmp2, Tmp0);
                    asm.LslImm(true, Tmp2, Tmp2, 16);
                    asm.Orr(true, Tmp2, Tmp2, Tmp3);
                    asm.MovImm32(Tmp0, ins.Aux);
                    EmitCallBuiltInHelper(ins.Op == IrOp.FindCharRangeU16 ? BuiltInHelperIndex.FindCharRangeU16 : BuiltInHelperIndex.SkipCharRangeU16);
                    DefineGprResult(ins.Dest, Arm64Reg.X0, false);
                    break;
                case IrOp.FindCharBitmapU16:
                case IrOp.SkipCharBitmapU16:
                    LoadGprInto(ins.Src0, Tmp1, false);
                    SpillAllLiveRegs();
                    asm.MovImm32(Tmp0, ins.Aux);
                    asm.MovImm32(Tmp2, (int)ins.Imm);
                    EmitCallBuiltInHelper(ins.Op == IrOp.FindCharBitmapU16 ? BuiltInHelperIndex.FindCharBitmapU16 : BuiltInHelperIndex.SkipCharBitmapU16);
                    DefineGprResult(ins.Dest, Arm64Reg.X0, false);
                    break;

                // --- Control Flow ---
                case IrOp.Label:
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: true);
                    SpillAllLiveRegs();
                    if (alignHotLoops && !isLoopHeader.IsEmpty && isLoopHeader[ins.Src0])
                        asm.Align(16);
                    asm.BindLabel(irLabels[ins.Src0]);
                    break;
                case IrOp.Jump:
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: false);
                    SpillAllLiveRegs();
                    if (!(i + 1 < instrs.Length && instrs[i + 1].Op == IrOp.Label && instrs[i + 1].Src0 == ins.Src0))
                        asm.B(irLabels[ins.Src0]);
                    break;
                case IrOp.BranchIfTrue:
                {
                    stillInDominatingEntry = false;
                    var condReg = GetGprOrLoad(ins.Src0, Tmp0, false);
                    asm.Cbnz(false, condReg, irLabels[ins.Src1]);
                    int cDef = (uint)ins.Src0 < (uint)valCount ? defIndex[ins.Src0] : -1;
                    if (cDef >= 0)
                    {
                        ref readonly var ci = ref instrs[cDef];
                        RecordBoundsFromBranchFallthrough(ci.Op, ci.Src0, ci.Src1, branchIfTrue: true, defIndex);
                    }
                    break;
                }
                case IrOp.BranchIfFalse:
                {
                    stillInDominatingEntry = false;
                    var condReg = GetGprOrLoad(ins.Src0, Tmp0, false);
                    asm.Cbz(false, condReg, irLabels[ins.Src1]);
                    int cDef = (uint)ins.Src0 < (uint)valCount ? defIndex[ins.Src0] : -1;
                    if (cDef >= 0)
                    {
                        ref readonly var ci = ref instrs[cDef];
                        RecordBoundsFromBranchFallthrough(ci.Op, ci.Src0, ci.Src1, branchIfTrue: false, defIndex);
                    }
                    break;
                }
                case IrOp.Switch:
                {
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: false);
                    var tbl = fn.SwitchTables[ins.Aux];
                    LoadGprInto(ins.Src0, Tmp0, false);
                    SpillAllLiveRegs();
                    if (tbl.TargetLabels.Length <= 4095)
                        asm.CmpImm(false, Tmp0, tbl.TargetLabels.Length);
                    else
                    {
                        asm.MovImm32(Tmp1, tbl.TargetLabels.Length);
                        asm.Cmp(false, Tmp0, Tmp1);
                    }
                    asm.BCond(Arm64Cond.Cs, irLabels[tbl.DefaultLabel]);
                    int tableLabel = asm.CreateLabel();
                    pendingSwitchTables ??= new List<(int, int[])>(2);
                    pendingSwitchTables.Add((tableLabel, tbl.TargetLabels));
                    asm.Mov32(Tmp0, Tmp0);
                    asm.Adr(Tmp2, tableLabel);
                    asm.LdrSwRegLsl2(Tmp3, Tmp2, Tmp0);
                    asm.Add(true, Tmp2, Tmp2, Tmp3);
                    asm.Br(Tmp2);
                    break;
                }
                case IrOp.CheckFuel:
                    asm.Ldr64(Tmp0, RegCtx, NativeExecContext.OffsetFuel);
                    if (ins.Imm >= 0 && ins.Imm <= 4095)
                        asm.SubImm64(Tmp0, Tmp0, (int)ins.Imm);
                    else
                    {
                        asm.MovImm64(Tmp1, ins.Imm);
                        asm.Sub(true, Tmp0, Tmp0, Tmp1);
                    }
                    asm.Str64(Tmp0, RegCtx, NativeExecContext.OffsetFuel);
                    asm.CmpImm(true, Tmp0, 0);
                    asm.BCond(Arm64Cond.Le, lblTrapFuel);
                    break;
                case IrOp.Trap:
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: false);
                    asm.MovImm32(Tmp0, (int)ins.Imm);
                    asm.Str32(Tmp0, RegCtx, NativeExecContext.OffsetTrapCode);
                    asm.MovImm64(Arm64Reg.X0, 0);
                    if (i != instrs.Length - 1)
                        asm.B(lblEpilogueDec);
                    break;
                case IrOp.Return:
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: false);
                    if (ins.Src0 >= 0)
                    {
                        if (fn.Signature.ReturnType == IrType.F64) { LoadFpInto(ins.Src0, FpTmp0); asm.FmovToGpr(Arm64Reg.X0, FpTmp0); }
                        else if (fn.Signature.ReturnType == IrType.F32) { LoadFp32Into(ins.Src0, FpTmp0); asm.FmovGpr32FromF32(Arm64Reg.X0, FpTmp0); }
                        else if (fn.Signature.ReturnType is IrType.I64 or IrType.ObjPtr)
                        {
                            LoadGprInto(ins.Src0, Arm64Reg.X0, true);
                            if (fn.Signature.ReturnType == IrType.ObjPtr)
                            {
                                int lblNoObjSlot = asm.CreateLabel();
                                asm.Ldr64(Tmp4, RegCtx, NativeExecContext.OffsetReturnObjectSlot);
                                asm.Cbz(true, Tmp4, lblNoObjSlot);
                                asm.Str64(Arm64Reg.X0, Tmp4, 0);
                                asm.BindLabel(lblNoObjSlot);
                            }
                        }
                        else { LoadGprInto(ins.Src0, Arm64Reg.X0, false); asm.Sxtw(Arm64Reg.X0, Arm64Reg.X0); }
                    }
                    else
                    {
                        asm.MovImm64(Arm64Reg.X0, 0);
                    }
                    if (i != instrs.Length - 1)
                        asm.B(lblEpilogueDec);
                    break;

                // --- Calls & Zero-Stack-Growth Tail Calls ---
                case IrOp.CallLocal:
                {
                    // CacheGprs (X22..X28) and pinGprPool (X22..X25) are disjoint from X0..X4, so args 0..3 load straight into X1..X4!
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    int regLimit = Math.Min(4, argIds.Length);
                    for (int a = 0; a < regLimit; a++)
                        EmitLoadRawArgIntoReg(argIds[a], (Arm64Reg)(1 + a));
                    for (int a = 4; a < argIds.Length; a++)
                    {
                        EmitLoadRawArgIntoReg(argIds[a], Tmp0);
                        asm.Str64(Tmp0, RegCtx, NativeExecContext.OffsetExtraArgs + (a - 4) * 8);
                    }
                    SpillAllLiveRegs();
                    asm.Mov64(Arm64Reg.X0, RegCtx);
                    if (indirectCrossFunctionCalls && ins.Aux != fn.Id)
                    {
                        asm.Ldr64(Arm64Reg.X16, RegCtx, NativeExecContext.OffsetLocalFunctions);
                        int fnOff = ins.Aux * 8;
                        if (fnOff <= 32760)
                            asm.Ldr64(Arm64Reg.X16, Arm64Reg.X16, fnOff);
                        else
                        {
                            asm.MovImm64(Arm64Reg.X17, fnOff);
                            asm.Add(true, Arm64Reg.X16, Arm64Reg.X16, Arm64Reg.X17);
                            asm.Ldr64(Arm64Reg.X16, Arm64Reg.X16, 0);
                        }
                        asm.Blr(Arm64Reg.X16);
                    }
                    else
                    {
                        asm.Bl(funcEntryLabels[ins.Aux]);
                    }
                    asm.Ldr32(Tmp4, RegCtx, NativeExecContext.OffsetTrapCode);
                    asm.Cbnz(false, Tmp4, lblEpilogueDec);
                    if (ins.Dest >= 0)
                    {
                        if (ins.ResultType == IrType.F64) { asm.FmovFromGpr(FpTmp0, Arm64Reg.X0); DefineFpResult(ins.Dest, FpTmp0); }
                        else if (ins.ResultType == IrType.F32) { asm.FmovF32FromGpr32(FpTmp0, Arm64Reg.X0); DefineFpResult(ins.Dest, FpTmp0); }
                        else DefineGprResult(ins.Dest, Arm64Reg.X0, ins.ResultType is IrType.I64 or IrType.ObjPtr);
                    }
                    break;
                }
                case IrOp.TailCallLocal:
                {
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: false);
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    if (ins.Imm > 0)
                    {
                        asm.Ldr64(Tmp0, RegCtx, NativeExecContext.OffsetFuel);
                        if (ins.Imm <= 4095)
                            asm.SubImm64(Tmp0, Tmp0, (int)ins.Imm);
                        else
                        {
                            asm.MovImm64(Tmp1, ins.Imm);
                            asm.Sub(true, Tmp0, Tmp0, Tmp1);
                        }
                        asm.Str64(Tmp0, RegCtx, NativeExecContext.OffsetFuel);
                        asm.CmpImm(true, Tmp0, 0);
                        asm.BCond(Arm64Cond.Le, lblTrapFuel);
                    }

                    if (ins.Aux == fn.Id)
                    {
                        // Self-tail-call: stage new arguments in scratch area, update own frame slots, and branch to lblSelfTailEntry!
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            if ((argUsedMask & (1u << a)) != 0)
                                EmitStoreRawArgToSp(argIds[a], helperArgsOff + a * 8);
                            else
                                FreeValueIfDead(argIds[a]);
                        }
                        SpillAllLiveRegs();
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            if ((argUsedMask & (1u << a)) != 0)
                            {
                                asm.Ldr64(Tmp0, Arm64Reg.Sp, helperArgsOff + a * 8);
                                asm.Str64(Tmp0, Arm64Reg.Sp, argsBaseOff + a * 8);
                            }
                        }
                        asm.B(lblSelfTailEntry);
                    }
                    else
                    {
                        // Cross-function tail-call: load args into X1..X4 + ExtraArgs, decrement RecursionDepth, restore frame, and jump!
                        int regLimit = Math.Min(4, argIds.Length);
                        for (int a = 0; a < regLimit; a++)
                            EmitLoadRawArgIntoReg(argIds[a], (Arm64Reg)(1 + a));
                        for (int a = 4; a < argIds.Length; a++)
                        {
                            EmitLoadRawArgIntoReg(argIds[a], Tmp0);
                            asm.Str64(Tmp0, RegCtx, NativeExecContext.OffsetExtraArgs + (a - 4) * 8);
                        }
                        SpillAllLiveRegs();
                        asm.Mov64(Arm64Reg.X0, RegCtx);
                        if (needsRecursionGuard)
                        {
                            asm.Ldr32(Tmp0, RegCtx, NativeExecContext.OffsetRecursionDepth);
                            asm.SubImm32(Tmp0, Tmp0, 1);
                            asm.Str32(Tmp0, RegCtx, NativeExecContext.OffsetRecursionDepth);
                        }
                        if (indirectCrossFunctionCalls)
                        {
                            asm.Ldr64(Arm64Reg.X16, RegCtx, NativeExecContext.OffsetLocalFunctions);
                            int fnOff = ins.Aux * 8;
                            if (fnOff <= 32760)
                                asm.Ldr64(Arm64Reg.X16, Arm64Reg.X16, fnOff);
                            else
                            {
                                asm.MovImm64(Arm64Reg.X17, fnOff);
                                asm.Add(true, Arm64Reg.X16, Arm64Reg.X16, Arm64Reg.X17);
                                asm.Ldr64(Arm64Reg.X16, Arm64Reg.X16, 0);
                            }
                        }
                        EmitRestoreFrameAndPop();
                        if (indirectCrossFunctionCalls)
                            asm.Br(Arm64Reg.X16);
                        else
                            asm.B(funcEntryLabels[ins.Aux]);
                    }
                    break;
                }
                case IrOp.CallHelper:
                {
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    nint unmanagedPtr = unmanagedHelpers is not null && (uint)ins.Aux < (uint)unmanagedHelpers.Length
                        ? unmanagedHelpers[ins.Aux]
                        : 0;

                    if (unmanagedPtr != 0)
                    {
                        // Direct AAPCS64 C-ABI call: stage first so loading D2/D3 cannot clobber live cacheFps[0..1] before SpillAllLiveRegs!
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            int v = argIds[a];
                            var vt = fn.ValueTypes[v];
                            if (vt == IrType.F64) { LoadFpInto(v, FpTmp0); asm.StrF64(FpTmp0, Arm64Reg.Sp, helperArgsOff + a * 8); }
                            else if (vt == IrType.F32) { LoadFp32Into(v, FpTmp0); asm.StrF32(FpTmp0, Arm64Reg.Sp, helperArgsOff + a * 8); }
                            else if (vt == IrType.I64) { var src = GetGprOrLoad(v, Tmp0, true); asm.Str64(src, Arm64Reg.Sp, helperArgsOff + a * 8); }
                            else { LoadGprInto(v, Tmp0, false); asm.Sxtw(Tmp0, Tmp0); asm.Str64(Tmp0, Arm64Reg.Sp, helperArgsOff + a * 8); }
                        }
                        SpillAllLiveRegs();

                        int intIdx = 0;
                        int fpIdx = 0;
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            var vt = fn.ValueTypes[argIds[a]];
                            if (vt == IrType.F64) asm.LdrF64((Arm64FpReg)(fpIdx++), Arm64Reg.Sp, helperArgsOff + a * 8);
                            else if (vt == IrType.F32) asm.LdrF32((Arm64FpReg)(fpIdx++), Arm64Reg.Sp, helperArgsOff + a * 8);
                            else if (vt == IrType.I64) asm.Ldr64((Arm64Reg)(intIdx++), Arm64Reg.Sp, helperArgsOff + a * 8);
                            else asm.Ldr32((Arm64Reg)(intIdx++), Arm64Reg.Sp, helperArgsOff + a * 8);
                        }

                        asm.MovImm64(Arm64Reg.X16, unmanagedPtr);
                        asm.Blr(Arm64Reg.X16);

                        if (ins.Dest >= 0)
                        {
                            if (ins.ResultType is IrType.F64 or IrType.F32)
                                DefineFpResult(ins.Dest, Arm64FpReg.D0);
                            else
                                DefineGprResult(ins.Dest, Arm64Reg.X0, ins.ResultType == IrType.I64);
                        }
                    }
                    else
                    {
                        for (int a = 0; a < argIds.Length; a++)
                            EmitStoreRawArgToSp(argIds[a], helperArgsOff + a * 8);
                        SpillAllLiveRegs();
                        asm.MovImm32(Tmp0, ins.Aux);
                        asm.Mov64(Tmp1, Arm64Reg.Sp); // &helperArgs[0]
                        asm.MovImm32(Tmp2, argIds.Length);
                        EmitCallBuiltInHelper(BuiltInHelperIndex.DispatchUserHelper);
                        if (ins.Dest >= 0)
                        {
                            if (ins.ResultType == IrType.F64) { asm.FmovFromGpr(FpTmp0, Arm64Reg.X0); DefineFpResult(ins.Dest, FpTmp0); }
                            else if (ins.ResultType == IrType.F32) { asm.FmovF32FromGpr32(FpTmp0, Arm64Reg.X0); DefineFpResult(ins.Dest, FpTmp0); }
                            else DefineGprResult(ins.Dest, Arm64Reg.X0, ins.ResultType == IrType.I64);
                        }
                    }
                    break;
                }

                default:
                    throw new NotSupportedException($"Opcode {ins.Op} not supported in Arm64BaselineCompiler.");
            }
        }

        // --- Epilogue ---
        asm.BindLabel(lblEpilogueDec);
        if (needsRecursionGuard)
        {
            asm.Ldr32(Tmp0, RegCtx, NativeExecContext.OffsetRecursionDepth);
            asm.SubImm32(Tmp0, Tmp0, 1);
            asm.Str32(Tmp0, RegCtx, NativeExecContext.OffsetRecursionDepth);
        }

        asm.BindLabel(lblEpilogueNoDec);
        EmitRestoreFrameAndPop();
        asm.Ret();

        // --- Trap Stubs (emit only stubs actually referenced by this function) ---
        void EmitTrapStub(int lbl, TrapKind kind, bool decDepth)
        {
            if (!asm.IsLabelReferenced(lbl)) return;
            asm.BindLabel(lbl);
            asm.MovImm32(Tmp0, (int)kind);
            asm.Str32(Tmp0, RegCtx, NativeExecContext.OffsetTrapCode);
            asm.MovImm64(Arm64Reg.X0, 0);
            asm.B(decDepth ? lblEpilogueDec : lblEpilogueNoDec);
        }

        EmitTrapStub(lblTrapStackOverflow, TrapKind.StackOverflow, false);

        int referencedDecTraps =
            (asm.IsLabelReferenced(lblTrapDivZero) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapIntOverflow) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapInvalidBuf) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapReadOnlyBuf) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapBufOob) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapDataOob) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapFuel) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapNullRef) ? 1 : 0)
            + (asm.IsLabelReferenced(lblTrapTypeMismatch) ? 1 : 0);

        if (opt.ShareTrapStubs && referencedDecTraps >= 2)
        {
            int lblTrapShared = asm.CreateLabel();
            asm.BindLabel(lblTrapShared);
            asm.Str32(Tmp0, RegCtx, NativeExecContext.OffsetTrapCode);
            asm.MovImm64(Arm64Reg.X0, 0);
            asm.B(lblEpilogueDec);

            void EmitCompactTrapStub(int lbl, TrapKind kind)
            {
                if (!asm.IsLabelReferenced(lbl)) return;
                asm.BindLabel(lbl);
                asm.MovImm32(Tmp0, (int)kind);
                asm.B(lblTrapShared);
            }

            EmitCompactTrapStub(lblTrapDivZero, TrapKind.DivideByZero);
            EmitCompactTrapStub(lblTrapIntOverflow, TrapKind.IntegerOverflow);
            EmitCompactTrapStub(lblTrapInvalidBuf, TrapKind.InvalidBufferId);
            EmitCompactTrapStub(lblTrapReadOnlyBuf, TrapKind.ReadOnlyBuffer);
            EmitCompactTrapStub(lblTrapBufOob, TrapKind.BufferOutOfBounds);
            EmitCompactTrapStub(lblTrapDataOob, TrapKind.DataOutOfBounds);
            EmitCompactTrapStub(lblTrapFuel, TrapKind.FuelExhausted);
            EmitCompactTrapStub(lblTrapNullRef, TrapKind.NullReference);
            EmitCompactTrapStub(lblTrapTypeMismatch, TrapKind.TypeMismatch);
        }
        else
        {
            EmitTrapStub(lblTrapDivZero, TrapKind.DivideByZero, true);
            EmitTrapStub(lblTrapIntOverflow, TrapKind.IntegerOverflow, true);
            EmitTrapStub(lblTrapInvalidBuf, TrapKind.InvalidBufferId, true);
            EmitTrapStub(lblTrapReadOnlyBuf, TrapKind.ReadOnlyBuffer, true);
            EmitTrapStub(lblTrapBufOob, TrapKind.BufferOutOfBounds, true);
            EmitTrapStub(lblTrapDataOob, TrapKind.DataOutOfBounds, true);
            EmitTrapStub(lblTrapFuel, TrapKind.FuelExhausted, true);
            EmitTrapStub(lblTrapNullRef, TrapKind.NullReference, true);
            EmitTrapStub(lblTrapTypeMismatch, TrapKind.TypeMismatch, true);
        }

        // --- Switch Jump Tables ---
        if (pendingSwitchTables is not null)
        {
            for (int k = 0; k < pendingSwitchTables.Count; k++)
            {
                var (tableLabel, targets) = pendingSwitchTables[k];
                asm.Align(4);
                asm.BindLabel(tableLabel);
                int tableBase = asm.Position;
                for (int t = 0; t < targets.Length; t++)
                    asm.EmitI32(asm.GetLabelOffset(irLabels[targets[t]]) - tableBase);
            }
        }
    }
}
