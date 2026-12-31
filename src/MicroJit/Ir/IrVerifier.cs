using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using MicroJit.Runtime;

namespace MicroJit.Ir;

/// <summary>
/// Exception thrown by <see cref="IrVerifier.Verify"/> when an <see cref="IrModule"/> violates static IR invariants
/// (such as type mismatches, undefined SSA values, duplicate or missing labels, out-of-bounds window offsets, or non-dominating window uses).
/// </summary>
public sealed class IrVerificationException : Exception
{
    /// <summary>
    /// Gets the name of the <see cref="IrFunction"/> where verification failed.
    /// </summary>
    public string FunctionName { get; }

    /// <summary>
    /// Gets the zero-based index of the offending instruction, or <c>-1</c> for function-level errors.
    /// </summary>
    public int InstructionIndex { get; }

    /// <summary>
    /// Initializes a new <see cref="IrVerificationException"/>.
    /// </summary>
    /// <param name="functionName">The name of the function that failed verification.</param>
    /// <param name="instructionIndex">The offending instruction index, or <c>-1</c> for function-level errors.</param>
    /// <param name="message">Description of the violated invariant.</param>
    public IrVerificationException(string functionName, int instructionIndex, string message)
        : base($"IR verification failed in '{functionName}' at instruction #{instructionIndex}: {message}")
    {
        FunctionName = functionName;
        InstructionIndex = instructionIndex;
    }
}

/// <summary>
/// Statically verifies every function in an <see cref="IrModule"/> before interpretation or machine-code emission.
/// </summary>
/// <remarks>
/// Guarantees SSA value defined-before-use, operand type safety, valid label and switch targets,
/// static <see cref="ValWindow"/> bounds and writability, exact CFG dominance of window definitions,
/// non-null verification for cooperative managed object accesses, and proper block termination on every control-flow path.
/// </remarks>
/// <example>
/// <code language="csharp">
/// var module = mb.Build();
/// IrVerifier.Verify(module); // Called automatically by JitCompiler.Compile
/// </code>
/// </example>
public static class IrVerifier
{
    /// <summary>
    /// Verifies all functions in <paramref name="module"/>, throwing <see cref="IrVerificationException"/> on the first violation.
    /// </summary>
    /// <param name="module">The IR module to validate.</param>
    /// <exception cref="IrVerificationException">Thrown when any static safety or type invariant is violated.</exception>
    public static void Verify(IrModule module)
    {
        ArgumentNullException.ThrowIfNull(module);

        for (int h = 0; h < module.ExpectedHelpers.Length; h++)
        {
            var sig = module.ExpectedHelpers[h];
            if (sig.ReturnType == IrType.ObjPtr)
                throw new IrVerificationException("<module>", -1, $"Helper #{h} cannot return IrType.ObjPtr.");
            for (int p = 0; p < sig.Parameters.Length; p++)
            {
                if (sig.Parameters[p] == IrType.ObjPtr)
                    throw new IrVerificationException("<module>", -1, $"Helper #{h} parameter {p} cannot be IrType.ObjPtr.");
            }
        }

        int fnCount = module.Functions.Length;
        bool[]? usesObjPtr = null;
        bool[]? callsHelper = null;
        bool anyObjPtr = false;
        bool anyHelperCall = false;

        for (int f = 0; f < fnCount; f++)
        {
            VerifyFunction(module, module.Functions[f], out bool fnUsesObj, out bool fnCallsHelper);
            if (fnUsesObj)
            {
                usesObjPtr ??= new bool[fnCount];
                usesObjPtr[f] = true;
                anyObjPtr = true;
            }
            if (fnCallsHelper)
            {
                callsHelper ??= new bool[fnCount];
                callsHelper[f] = true;
                anyHelperCall = true;
            }
        }

        // Cooperative GC soundness: no function may transitively combine managed object pointers (ObjPtr)
        // with managed host helper callbacks (CallHelper), which could trigger a moving GC while raw
        // object pointers are live in native registers or stack slots.
        if (anyObjPtr && anyHelperCall)
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int f = 0; f < fnCount; f++)
                {
                    var instrs = module.Functions[f].Instructions;
                    for (int i = 0; i < instrs.Length; i++)
                    {
                        var op = instrs[i].Op;
                        if (op is IrOp.CallLocal or IrOp.TailCallLocal)
                        {
                            int callee = instrs[i].Aux;
                            if (usesObjPtr![callee] && !usesObjPtr[f])
                            {
                                usesObjPtr[f] = true;
                                changed = true;
                            }
                            if (callsHelper![callee] && !callsHelper[f])
                            {
                                callsHelper[f] = true;
                                changed = true;
                            }
                        }
                    }
                }
            }

            for (int f = 0; f < fnCount; f++)
            {
                if (usesObjPtr![f] && callsHelper![f])
                {
                    throw new IrVerificationException(
                        module.Functions[f].Name,
                        -1,
                        "Function transitively combines cooperative managed object operations (ObjPtr) with managed host helper callbacks (CallHelper), which is unsafe under moving GC.");
                }
            }
        }
    }

    private struct DominanceState
    {
        public int FirstBranchIdx;
        public int BlockCount;
        public int[]? RentedDomInts;
        public ulong[]? RentedBypass64;
        public ulong ComputedMask64;
        public int[]? RentedLargeDom;

        public void Dispose()
        {
            if (RentedDomInts is not null)
            {
                ArrayPool<int>.Shared.Return(RentedDomInts);
                RentedDomInts = null;
            }
            if (RentedBypass64 is not null)
            {
                ArrayPool<ulong>.Shared.Return(RentedBypass64);
                RentedBypass64 = null;
            }
            if (RentedLargeDom is not null)
            {
                ArrayPool<int>.Shared.Return(RentedLargeDom);
                RentedLargeDom = null;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBranchOrTerminator(IrOp op)
        => op is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpectLabel(IrFunction fn, int lbl, int idx)
    {
        if ((uint)lbl >= (uint)fn.LabelCount)
            throw new IrVerificationException(fn.Name, idx, $"Invalid branch target label L{lbl}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpectData(IrModule module, IrFunction fn, int dataId, int idx, int minLen = 0)
    {
        if ((uint)dataId >= (uint)module.ConstData.Length)
            throw new IrVerificationException(fn.Name, idx, $"Invalid DataId {dataId}.");
        if (module.ConstData[dataId].Length < minLen)
            throw new IrVerificationException(fn.Name, idx, $"DataId {dataId} length {module.ConstData[dataId].Length} is smaller than required {minLen} bytes.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpectVal(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ReadOnlySpan<int> valDefIdx,
        ReadOnlySpan<int> labelPrefix,
        ref DominanceState dom,
        int valId,
        IrType expected,
        int idx)
    {
        if ((uint)valId >= (uint)fn.ValueTypes.Length || valDefIdx[valId] < 0)
            throw new IrVerificationException(fn.Name, idx, $"Value v{valId} used before definition or out of range.");
        if (fn.ValueTypes[valId] != expected)
            throw new IrVerificationException(fn.Name, idx, $"Value v{valId} has type {fn.ValueTypes[valId]}, expected {expected}.");
        if (!DoesDefDominate(fn, instrs, labelMarks, labelPrefix, ref dom, valDefIdx[valId], idx))
            throw new IrVerificationException(fn.Name, idx, $"Value v{valId} defined at #{valDefIdx[valId]} does not dominate its use at #{idx}.");
    }

    private static void ExpectWindow(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ReadOnlySpan<int> valDefIdx,
        ReadOnlySpan<int> labelPrefix,
        ref DominanceState dom,
        int[]? windowByteLen,
        bool[]? windowWritable,
        int winId,
        long constOffset,
        int width,
        bool requireWritable,
        int idx)
    {
        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, winId, IrType.Ptr, idx);
        if (windowByteLen == null || windowWritable == null || windowByteLen[winId] <= 0)
            throw new IrVerificationException(fn.Name, idx, $"Value v{winId} is not a verified buffer window.");
        if (requireWritable && !windowWritable[winId])
            throw new IrVerificationException(fn.Name, idx, $"Window v{winId} is read-only and cannot be written to.");
        if (constOffset < 0 || width > windowByteLen[winId] || constOffset > windowByteLen[winId] - width)
            throw new IrVerificationException(fn.Name, idx, $"Window v{winId} access [{constOffset}..{constOffset} + {width}) exceeds verified window length {windowByteLen[winId]}.");
    }

    private static void ExpectNonNullObj(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ReadOnlySpan<int> valDefIdx,
        ReadOnlySpan<int> labelPrefix,
        ref DominanceState dom,
        bool[]? objNonNull,
        int objId,
        int idx)
    {
        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objId, IrType.ObjPtr, idx);
        if (objNonNull == null || !objNonNull[objId])
            throw new IrVerificationException(fn.Name, idx, $"Object reference v{objId} must be checked by a dominating CheckNotNull before dereferencing.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpectObjOffset(IrFunction fn, long offset, bool requireRefAligned, int idx)
    {
        if (offset < ClrObjectLayout.ObjectDataOffset || offset > ClrObjectLayout.MaxObjectFieldOffset)
            throw new IrVerificationException(fn.Name, idx, $"Object field offset {offset} must be in [{ClrObjectLayout.ObjectDataOffset}..{ClrObjectLayout.MaxObjectFieldOffset}].");
        if (requireRefAligned && (offset % ClrObjectLayout.ReferenceSize) != 0)
            throw new IrVerificationException(fn.Name, idx, $"Object reference field offset {offset} must be aligned to {ClrObjectLayout.ReferenceSize} bytes.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool DoesDefDominate(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ReadOnlySpan<int> labelPrefix,
        ref DominanceState dom,
        int defIdx,
        int useIdx)
    {
        if (defIdx < 0 || defIdx >= useIdx)
            return false;
        // Fast path 1: defined in the entry block before any branch/terminator -> dominates everything after it.
        if (defIdx < dom.FirstBranchIdx)
            return true;
        // Fast path 2: no Label between defIdx and useIdx -> only reachable by falling through from defIdx.
        if (labelPrefix[useIdx + 1] == labelPrefix[defIdx + 1])
            return true;

        return DoesDefDominateSlow(fn, instrs, labelMarks, ref dom, defIdx, useIdx);
    }

    private static bool DoesDefDominateSlow(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ref DominanceState dom,
        int defIdx,
        int useIdx)
    {
        int n = instrs.Length;
        if (dom.RentedDomInts is null)
        {
            int[] buf = ArrayPool<int>.Shared.Rent(n * 3);
            dom.RentedDomInts = buf;
            int curBlock = 0;
            buf[0] = 0;
            for (int i = 1; i < n; i++)
            {
                if (instrs[i].Op == IrOp.Label || IsBranchOrTerminator(instrs[i - 1].Op))
                {
                    buf[n + curBlock] = i - 1;
                    curBlock++;
                }
                buf[i] = curBlock;
            }
            buf[n + curBlock] = n - 1;
            dom.BlockCount = curBlock + 1;
        }

        int blockCount = dom.BlockCount;
        ReadOnlySpan<int> instrToBlock = dom.RentedDomInts.AsSpan(0, n);
        ReadOnlySpan<int> blockEnd = dom.RentedDomInts.AsSpan(n, blockCount);
        Span<int> worklist = dom.RentedDomInts.AsSpan(n * 2, blockCount);

        int defBlock = instrToBlock[defIdx];
        int useBlock = instrToBlock[useIdx];

        if (blockCount <= 64)
        {
            dom.RentedBypass64 ??= ArrayPool<ulong>.Shared.Rent(64);
            ulong defBit = 1UL << defBlock;
            ulong reachableMask;
            if ((dom.ComputedMask64 & defBit) == 0)
            {
                reachableMask = ComputeBypassMask64(fn, instrs, labelMarks, instrToBlock, blockEnd, blockCount, worklist, defBlock);
                dom.RentedBypass64[defBlock] = reachableMask;
                dom.ComputedMask64 |= defBit;
            }
            else
            {
                reachableMask = dom.RentedBypass64[defBlock];
            }
            return (reachableMask & (1UL << useBlock)) == 0;
        }

        var domTimes = dom.RentedLargeDom;
        if (domTimes is null)
        {
            domTimes = ComputeLargeDomTimestamps(fn, instrs, labelMarks, instrToBlock, blockEnd, blockCount);
            dom.RentedLargeDom = domTimes;
        }
        int useTin = domTimes[useBlock];
        if (useTin == 0)
            return true; // unreachable useBlock is vacuously dominated
        int defTin = domTimes[defBlock];
        return defTin != 0 && defTin <= useTin && domTimes[blockCount + useBlock] <= domTimes[blockCount + defBlock];
    }

    private static ulong ComputeBypassMask64(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ReadOnlySpan<int> instrToBlock,
        ReadOnlySpan<int> blockEnd,
        int blockCount,
        Span<int> worklist,
        int defBlock)
    {
        ulong reachable = 0;
        int sp = 0;
        if (defBlock != 0)
        {
            reachable = 1UL;
            worklist[sp++] = 0;
        }

        while (sp > 0)
        {
            int b = worklist[--sp];
            ref readonly var term = ref instrs[blockEnd[b]];
            switch (term.Op)
            {
                case IrOp.Return:
                case IrOp.Trap:
                case IrOp.TailCallLocal:
                    break;
                case IrOp.Jump:
                {
                    int target = instrToBlock[labelMarks[term.Src0]];
                    ulong bit = 1UL << target;
                    if (target != defBlock && (reachable & bit) == 0)
                    {
                        reachable |= bit;
                        worklist[sp++] = target;
                    }
                    break;
                }
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                case IrOp.GuardTypeToken:
                {
                    int next = b + 1;
                    if (next < blockCount)
                    {
                        ulong nextBit = 1UL << next;
                        if (next != defBlock && (reachable & nextBit) == 0)
                        {
                            reachable |= nextBit;
                            worklist[sp++] = next;
                        }
                    }
                    int target = instrToBlock[labelMarks[term.Src1]];
                    ulong bit = 1UL << target;
                    if (target != defBlock && (reachable & bit) == 0)
                    {
                        reachable |= bit;
                        worklist[sp++] = target;
                    }
                    break;
                }
                case IrOp.Switch:
                {
                    var tbl = fn.SwitchTables[term.Aux];
                    int defTarget = instrToBlock[labelMarks[tbl.DefaultLabel]];
                    ulong defBit = 1UL << defTarget;
                    if (defTarget != defBlock && (reachable & defBit) == 0)
                    {
                        reachable |= defBit;
                        worklist[sp++] = defTarget;
                    }
                    var targets = tbl.TargetLabels;
                    for (int t = 0; t < targets.Length; t++)
                    {
                        int target = instrToBlock[labelMarks[targets[t]]];
                        ulong bit = 1UL << target;
                        if (target != defBlock && (reachable & bit) == 0)
                        {
                            reachable |= bit;
                            worklist[sp++] = target;
                        }
                    }
                    break;
                }
                default:
                {
                    int next = b + 1;
                    if (next < blockCount)
                    {
                        ulong nextBit = 1UL << next;
                        if (next != defBlock && (reachable & nextBit) == 0)
                        {
                            reachable |= nextBit;
                            worklist[sp++] = next;
                        }
                    }
                    break;
                }
            }
        }

        return reachable;
    }

    private static int[] ComputeLargeDomTimestamps(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ReadOnlySpan<int> instrToBlock,
        ReadOnlySpan<int> blockEnd,
        int blockCount)
    {
        var domTimes = ArrayPool<int>.Shared.Rent(blockCount * 2);
        var succOffsets = ArrayPool<int>.Shared.Rent(blockCount + 1);
        var predOffsets = ArrayPool<int>.Shared.Rent(blockCount + 1);
        var inDeg = ArrayPool<int>.Shared.Rent(blockCount);
        int[]? switchSeen = null;
        int[]? succEdges = null;
        int[]? predEdges = null;
        var rpo = ArrayPool<int>.Shared.Rent(blockCount);
        var rpoIndex = ArrayPool<int>.Shared.Rent(blockCount);
        var idom = ArrayPool<int>.Shared.Rent(blockCount);
        var stackNode = ArrayPool<int>.Shared.Rent(blockCount);
        var stackEdge = ArrayPool<int>.Shared.Rent(blockCount);
        var domChildHead = ArrayPool<int>.Shared.Rent(blockCount);
        var domChildNext = ArrayPool<int>.Shared.Rent(blockCount);

        try
        {
            inDeg.AsSpan(0, blockCount).Clear();
            int totalEdges = 0;
            succOffsets[0] = 0;

            for (int b = 0; b < blockCount; b++)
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
                        int to = instrToBlock[labelMarks[term.Src0]];
                        deg = 1;
                        inDeg[to]++;
                        break;
                    }
                    case IrOp.BranchIfTrue:
                    case IrOp.BranchIfFalse:
                    case IrOp.GuardTypeToken:
                    {
                        int fall = b + 1 < blockCount ? b + 1 : -1;
                        int to = instrToBlock[labelMarks[term.Src1]];
                        if (fall >= 0)
                        {
                            deg++;
                            inDeg[fall]++;
                        }
                        if (to != fall)
                        {
                            deg++;
                            inDeg[to]++;
                        }
                        break;
                    }
                    case IrOp.Switch:
                    {
                        if (switchSeen is null)
                        {
                            switchSeen = ArrayPool<int>.Shared.Rent(blockCount);
                            switchSeen.AsSpan(0, blockCount).Clear();
                        }
                        int stamp = b + 1;
                        var tbl = fn.SwitchTables[term.Aux];
                        int defTo = instrToBlock[labelMarks[tbl.DefaultLabel]];
                        if (switchSeen[defTo] != stamp)
                        {
                            switchSeen[defTo] = stamp;
                            deg++;
                            inDeg[defTo]++;
                        }
                        var targets = tbl.TargetLabels;
                        for (int t = 0; t < targets.Length; t++)
                        {
                            int to = instrToBlock[labelMarks[targets[t]]];
                            if (switchSeen[to] != stamp)
                            {
                                switchSeen[to] = stamp;
                                deg++;
                                inDeg[to]++;
                            }
                        }
                        break;
                    }
                    default:
                        if (b + 1 < blockCount)
                        {
                            deg = 1;
                            inDeg[b + 1]++;
                        }
                        break;
                }
                totalEdges += deg;
                succOffsets[b + 1] = totalEdges;
            }

            succEdges = totalEdges > 0 ? ArrayPool<int>.Shared.Rent(totalEdges) : Array.Empty<int>();
            predEdges = totalEdges > 0 ? ArrayPool<int>.Shared.Rent(totalEdges) : Array.Empty<int>();

            int pAcc = 0;
            predOffsets[0] = 0;
            for (int b = 0; b < blockCount; b++)
            {
                int d = inDeg[b];
                inDeg[b] = pAcc;
                pAcc += d;
                predOffsets[b + 1] = pAcc;
            }

            for (int b = 0; b < blockCount; b++)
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
                        int to = instrToBlock[labelMarks[term.Src0]];
                        succEdges[sPos++] = to;
                        predEdges[inDeg[to]++] = b;
                        break;
                    }
                    case IrOp.BranchIfTrue:
                    case IrOp.BranchIfFalse:
                    case IrOp.GuardTypeToken:
                    {
                        int fall = b + 1 < blockCount ? b + 1 : -1;
                        int to = instrToBlock[labelMarks[term.Src1]];
                        if (fall >= 0)
                        {
                            succEdges[sPos++] = fall;
                            predEdges[inDeg[fall]++] = b;
                        }
                        if (to != fall)
                        {
                            succEdges[sPos++] = to;
                            predEdges[inDeg[to]++] = b;
                        }
                        break;
                    }
                    case IrOp.Switch:
                    {
                        int stamp = -(b + 1);
                        var tbl = fn.SwitchTables[term.Aux];
                        int defTo = instrToBlock[labelMarks[tbl.DefaultLabel]];
                        if (switchSeen![defTo] != stamp)
                        {
                            switchSeen[defTo] = stamp;
                            succEdges[sPos++] = defTo;
                            predEdges[inDeg[defTo]++] = b;
                        }
                        var targets = tbl.TargetLabels;
                        for (int t = 0; t < targets.Length; t++)
                        {
                            int to = instrToBlock[labelMarks[targets[t]]];
                            if (switchSeen[to] != stamp)
                            {
                                switchSeen[to] = stamp;
                                succEdges[sPos++] = to;
                                predEdges[inDeg[to]++] = b;
                            }
                        }
                        break;
                    }
                    default:
                        if (b + 1 < blockCount)
                        {
                            int to = b + 1;
                            succEdges[sPos++] = to;
                            predEdges[inDeg[to]++] = b;
                        }
                        break;
                }
            }

            // Iterative DFS for RPO & reachability (rpoIndex[b] == -1: unvisited, -2: visited, >=0: RPO index)
            rpoIndex.AsSpan(0, blockCount).Fill(-1);
            int rpoCount = 0;
            int sp = 0;
            rpoIndex[0] = -2;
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
                    if (rpoIndex[v] == -1)
                    {
                        rpoIndex[v] = -2;
                        stackNode[sp] = v;
                        stackEdge[sp] = succOffsets[v];
                        sp++;
                    }
                }
                else
                {
                    rpo[rpoCount++] = u;
                    sp--;
                }
            }

            rpo.AsSpan(0, rpoCount).Reverse();
            for (int i = 0; i < rpoCount; i++)
                rpoIndex[rpo[i]] = i;

            // Cooper-Harvey-Kennedy iterative dominators
            idom.AsSpan(0, blockCount).Fill(-1);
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

            // Build intrusive dominator tree children lists
            domChildHead.AsSpan(0, blockCount).Fill(-1);
            domChildNext.AsSpan(0, blockCount).Fill(-1);
            for (int b = blockCount - 1; b >= 1; b--)
            {
                int p = idom[b];
                if (p >= 0)
                {
                    domChildNext[b] = domChildHead[p];
                    domChildHead[p] = b;
                }
            }

            // Iterative DFS on dominator tree for O(1) tin/tout ancestor queries (tin == 0 => unreachable)
            domTimes.AsSpan(0, blockCount * 2).Clear();
            int timer = 0;
            sp = 0;
            domTimes[0] = ++timer;
            stackNode[sp] = 0;
            stackEdge[sp] = domChildHead[0];
            sp++;

            while (sp > 0)
            {
                int u = stackNode[sp - 1];
                int c = stackEdge[sp - 1];
                if (c >= 0)
                {
                    stackEdge[sp - 1] = domChildNext[c];
                    domTimes[c] = ++timer;
                    stackNode[sp] = c;
                    stackEdge[sp] = domChildHead[c];
                    sp++;
                }
                else
                {
                    domTimes[blockCount + u] = timer;
                    sp--;
                }
            }

            return domTimes;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(succOffsets, clearArray: false);
            ArrayPool<int>.Shared.Return(predOffsets, clearArray: false);
            ArrayPool<int>.Shared.Return(inDeg, clearArray: false);
            if (switchSeen is not null) ArrayPool<int>.Shared.Return(switchSeen, clearArray: false);
            if (succEdges is not null && succEdges.Length > 0) ArrayPool<int>.Shared.Return(succEdges, clearArray: false);
            if (predEdges is not null && predEdges.Length > 0) ArrayPool<int>.Shared.Return(predEdges, clearArray: false);
            ArrayPool<int>.Shared.Return(rpo, clearArray: false);
            ArrayPool<int>.Shared.Return(rpoIndex, clearArray: false);
            ArrayPool<int>.Shared.Return(idom, clearArray: false);
            ArrayPool<int>.Shared.Return(stackNode, clearArray: false);
            ArrayPool<int>.Shared.Return(stackEdge, clearArray: false);
            ArrayPool<int>.Shared.Return(domChildHead, clearArray: false);
            ArrayPool<int>.Shared.Return(domChildNext, clearArray: false);
        }
    }

    private static void VerifyFunction(IrModule module, IrFunction fn, out bool usesObjPtr, out bool callsHelper)
    {
        usesObjPtr = fn.Signature.ReturnType == IrType.ObjPtr;
        callsHelper = false;

        if (fn.Signature.ReturnType == IrType.Ptr)
            throw new IrVerificationException(fn.Name, -1, "Function return type cannot be Ptr.");
        for (int p = 0; p < fn.Signature.Parameters.Length; p++)
        {
            var pt = fn.Signature.Parameters[p];
            if (pt is IrType.Void or IrType.Ptr)
                throw new IrVerificationException(fn.Name, -1, $"Parameter {p} cannot be {pt}.");
            if (pt == IrType.ObjPtr)
                usesObjPtr = true;
        }
        for (int loc = 0; loc < fn.Locals.Length; loc++)
        {
            var lt = fn.Locals[loc];
            if (lt is IrType.Void or IrType.Ptr)
                throw new IrVerificationException(fn.Name, -1, $"Local {loc} cannot be {lt}.");
            if (lt == IrType.ObjPtr)
                usesObjPtr = true;
        }

        var instrs = fn.Instructions;
        int labelCount = fn.LabelCount;
        int valCount = fn.ValueTypes.Length;
        int prefixLen = instrs.Length + 1;
        int totalScratch = labelCount + valCount + prefixLen;

        int[]? rentedScratch = totalScratch > 1024 ? ArrayPool<int>.Shared.Rent(totalScratch) : null;
        Span<int> scratch = rentedScratch is not null
            ? rentedScratch.AsSpan(0, totalScratch)
            : stackalloc int[totalScratch];

        DominanceState dom = default;
        try
        {
            Span<int> labelMarks = scratch.Slice(0, labelCount);
            Span<int> valDefIdx = scratch.Slice(labelCount, valCount);
            Span<int> labelPrefix = scratch.Slice(labelCount + valCount, prefixLen);

            labelMarks.Fill(-1);
            valDefIdx.Fill(-1);
            labelPrefix[0] = 0;

            // Pass 1a: label definitions must occur exactly once; prefix count of labels & first branch for O(1) dominance fast-paths
            int firstBranchIdx = instrs.Length;
            int prefixAcc = 0;
            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op == IrOp.Label)
                {
                    prefixAcc++;
                    if ((uint)ins.Src0 >= (uint)labelCount)
                        throw new IrVerificationException(fn.Name, i, $"Invalid label ID {ins.Src0}.");
                    if (labelMarks[ins.Src0] != -1)
                        throw new IrVerificationException(fn.Name, i, $"Label L{ins.Src0} is marked more than once.");
                    labelMarks[ins.Src0] = i;
                }
                else if (firstBranchIdx == instrs.Length && IsBranchOrTerminator(ins.Op))
                {
                    firstBranchIdx = i;
                }
                labelPrefix[i + 1] = prefixAcc;
            }
            dom.FirstBranchIdx = firstBranchIdx;

            for (int l = 0; l < labelMarks.Length; l++)
            {
                if (labelMarks[l] == -1)
                    throw new IrVerificationException(fn.Name, -1, $"Label L{l} was defined but never marked.");
            }

            // Pass 1b: validate all control-flow label & switch-table targets upfront so CFG dominance traversal is always safe
            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                switch (ins.Op)
                {
                    case IrOp.Jump:
                        ExpectLabel(fn, ins.Src0, i);
                        break;
                    case IrOp.BranchIfTrue:
                    case IrOp.BranchIfFalse:
                    case IrOp.GuardTypeToken:
                        ExpectLabel(fn, ins.Src1, i);
                        break;
                    case IrOp.Switch:
                        if ((uint)ins.Aux >= (uint)fn.SwitchTables.Length)
                            throw new IrVerificationException(fn.Name, i, "Invalid switch table index.");
                        var tbl = fn.SwitchTables[ins.Aux];
                        ExpectLabel(fn, tbl.DefaultLabel, i);
                        var targets = tbl.TargetLabels;
                        for (int t = 0; t < targets.Length; t++)
                            ExpectLabel(fn, targets[t], i);
                        break;
                }
            }

            // Window & non-null object metadata for statically verified hoisted slices and field accesses
            int[]? windowByteLen = null;
            bool[]? windowWritable = null;
            bool[]? windowAllowsObjLoad = null;
            int[]? windowOwnerObj = null;
            bool[]? objNonNull = null;

            // Pass 2: validate operands, types, data/helper/func IDs
            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];

                switch (ins.Op)
                {
                    case IrOp.Nop:
                    case IrOp.Label:
                    case IrOp.Trap:
                    case IrOp.Jump:
                        break;

                    case IrOp.CheckFuel:
                        if (ins.Imm <= 0 || ins.Imm > int.MaxValue)
                            throw new IrVerificationException(fn.Name, i, $"CheckFuel cost {ins.Imm} must be in [1..Int32.MaxValue].");
                        break;

                    case IrOp.ConstI32:
                    case IrOp.ConstI64:
                    case IrOp.ConstF32:
                    case IrOp.ConstF64:
                        break;

                    case IrOp.ConstNullObj:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.ObjPtr)
                            throw new IrVerificationException(fn.Name, i, "ConstNullObj must define an ObjPtr value.");
                        if (ins.Imm != 0)
                            throw new IrVerificationException(fn.Name, i, "ConstNullObj immediate must be 0.");
                        break;

                    case IrOp.Arg:
                        if ((uint)ins.Src0 >= (uint)fn.Signature.Parameters.Length)
                            throw new IrVerificationException(fn.Name, i, $"Arg index {ins.Src0} out of range.");
                        if (fn.Signature.Parameters[ins.Src0] != ins.ResultType)
                            throw new IrVerificationException(fn.Name, i, $"Arg {ins.Src0} type mismatch.");
                        break;

                    case IrOp.LoadLocal:
                        if ((uint)ins.Src0 >= (uint)fn.Locals.Length)
                            throw new IrVerificationException(fn.Name, i, $"Local index {ins.Src0} out of range.");
                        if (fn.Locals[ins.Src0] != ins.ResultType)
                            throw new IrVerificationException(fn.Name, i, $"Local {ins.Src0} type mismatch.");
                        break;

                    case IrOp.StoreLocal:
                        if ((uint)ins.Src0 >= (uint)fn.Locals.Length)
                            throw new IrVerificationException(fn.Name, i, $"Local index {ins.Src0} out of range.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, fn.Locals[ins.Src0], i);
                        break;

                    case IrOp.AddI32: case IrOp.SubI32: case IrOp.MulI32:
                    case IrOp.DivSI32: case IrOp.RemSI32: case IrOp.DivUI32: case IrOp.RemUI32:
                    case IrOp.AndI32: case IrOp.OrI32: case IrOp.XorI32: case IrOp.ShlI32: case IrOp.ShrSI32: case IrOp.ShrUI32:
                    case IrOp.EqI32: case IrOp.NeI32: case IrOp.LtSI32: case IrOp.LeSI32: case IrOp.GtSI32: case IrOp.GeSI32:
                    case IrOp.LtUI32: case IrOp.LeUI32: case IrOp.GtUI32: case IrOp.GeUI32:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        break;

                    case IrOp.NegI32:
                    case IrOp.ClzI32:
                    case IrOp.CtzI32:
                    case IrOp.PopcntI32:
                    case IrOp.I32ToI64:
                    case IrOp.I32ToI64U:
                    case IrOp.I32ToF32:
                    case IrOp.I32ToF64:
                    case IrOp.BitCastI32ToF32:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        break;

                    case IrOp.AddI64: case IrOp.SubI64: case IrOp.MulI64:
                    case IrOp.DivSI64: case IrOp.RemSI64: case IrOp.DivUI64: case IrOp.RemUI64:
                    case IrOp.AndI64: case IrOp.OrI64: case IrOp.XorI64: case IrOp.ShlI64: case IrOp.ShrSI64: case IrOp.ShrUI64:
                    case IrOp.EqI64: case IrOp.NeI64: case IrOp.LtSI64: case IrOp.LeSI64: case IrOp.GtSI64: case IrOp.GeSI64:
                    case IrOp.LtUI64: case IrOp.LeUI64: case IrOp.GtUI64: case IrOp.GeUI64:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I64, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I64, i);
                        break;

                    case IrOp.NegI64:
                    case IrOp.ClzI64:
                    case IrOp.CtzI64:
                    case IrOp.PopcntI64:
                    case IrOp.I64ToI32:
                    case IrOp.I64ToF32:
                    case IrOp.I64ToF64:
                    case IrOp.BitCastI64ToF64:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I64, i);
                        break;

                    case IrOp.AddF32: case IrOp.SubF32: case IrOp.MulF32: case IrOp.DivF32:
                    case IrOp.MinF32: case IrOp.MaxF32:
                    case IrOp.EqF32: case IrOp.NeF32: case IrOp.LtF32: case IrOp.LeF32: case IrOp.GtF32: case IrOp.GeF32:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.F32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F32, i);
                        break;

                    case IrOp.FmaF32:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.F32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.F32, i);
                        break;

                    case IrOp.NegF32: case IrOp.SqrtF32: case IrOp.AbsF32: case IrOp.FloorF32: case IrOp.CeilF32:
                    case IrOp.F32ToF64: case IrOp.F32ToI32: case IrOp.F32ToI64: case IrOp.BitCastF32ToI32:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.F32, i);
                        break;

                    case IrOp.AddF64: case IrOp.SubF64: case IrOp.MulF64: case IrOp.DivF64:
                    case IrOp.MinF64: case IrOp.MaxF64: case IrOp.PowF64: case IrOp.Atan2F64:
                    case IrOp.EqF64: case IrOp.NeF64: case IrOp.LtF64: case IrOp.LeF64: case IrOp.GtF64: case IrOp.GeF64:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.F64, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F64, i);
                        break;

                    case IrOp.FmaF64:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.F64, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F64, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.F64, i);
                        break;

                    case IrOp.NegF64: case IrOp.SqrtF64: case IrOp.AbsF64: case IrOp.FloorF64: case IrOp.CeilF64:
                    case IrOp.SinF64: case IrOp.CosF64: case IrOp.TanF64:
                    case IrOp.AsinF64: case IrOp.AcosF64: case IrOp.AtanF64:
                    case IrOp.SinhF64: case IrOp.CoshF64: case IrOp.TanhF64:
                    case IrOp.ExpF64: case IrOp.LogF64: case IrOp.Log10F64: case IrOp.Log2F64:
                    case IrOp.F64ToF32: case IrOp.F64ToI32: case IrOp.F64ToI64: case IrOp.BitCastF64ToI64:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.F64, i);
                        break;

                    case IrOp.EqObj:
                    case IrOp.NeObj:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.I32)
                            throw new IrVerificationException(fn.Name, i, $"{ins.Op} must define an I32 value.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.ObjPtr, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.ObjPtr, i);
                        break;

                    case IrOp.SelectI32:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.I32, i);
                        break;
                    case IrOp.SelectI64:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I64, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.I64, i);
                        break;
                    case IrOp.SelectF32:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.F32, i);
                        break;
                    case IrOp.SelectF64:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F64, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.F64, i);
                        break;
                    case IrOp.SelectObj:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.ObjPtr)
                            throw new IrVerificationException(fn.Name, i, "SelectObj must define an ObjPtr value.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.ObjPtr, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.ObjPtr, i);
                        break;

                    case IrOp.CheckNotNull:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.ObjPtr)
                            throw new IrVerificationException(fn.Name, i, "CheckNotNull must define an ObjPtr value.");
                        if ((uint)ins.Dest >= (uint)valCount)
                            throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} out of range.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.ObjPtr, i);
                        objNonNull ??= new bool[valCount];
                        objNonNull[ins.Dest] = true;
                        break;

                    case IrOp.ObjLoadTypeToken:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.I64)
                            throw new IrVerificationException(fn.Name, i, "ObjLoadTypeToken must define an I64 value.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        break;

                    case IrOp.CheckExactType:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.ObjPtr)
                            throw new IrVerificationException(fn.Name, i, "CheckExactType must define an ObjPtr value.");
                        if ((uint)ins.Dest >= (uint)valCount)
                            throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} out of range.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        if (ins.Imm == 0 || ins.Imm == NativeTypeProfileSlot.MegamorphicSentinel)
                            throw new IrVerificationException(fn.Name, i, $"CheckExactType requires a valid non-zero type token (got 0x{(ulong)ins.Imm:X}).");
                        objNonNull ??= new bool[valCount];
                        objNonNull[ins.Dest] = true;
                        break;

                    case IrOp.GuardTypeToken:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "GuardTypeToken must have Void result type and Dest = -1.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        if (ins.Imm == 0 || ins.Imm == NativeTypeProfileSlot.MegamorphicSentinel)
                            throw new IrVerificationException(fn.Name, i, $"GuardTypeToken requires a valid non-zero type token (got 0x{(ulong)ins.Imm:X}).");
                        break;

                    case IrOp.ProfileTypeToken:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "ProfileTypeToken must have Void result type and Dest = -1.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        if (ins.Src1 is not (0 or 1))
                            throw new IrVerificationException(fn.Name, i, $"ProfileTypeToken flags Src1 must be 0 or 1 (got {ins.Src1}).");
                        if (module.TypeProfileSiteCount < 0 || (uint)ins.Aux >= (uint)module.TypeProfileSiteCount)
                            throw new IrVerificationException(fn.Name, i, $"ProfileTypeToken site ID {ins.Aux} is outside module TypeProfileSiteCount ({module.TypeProfileSiteCount}).");
                        break;

                    case IrOp.ObjLoadU8:
                    case IrOp.ObjLoadU16:
                    case IrOp.ObjLoadI32:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.I32)
                            throw new IrVerificationException(fn.Name, i, $"{ins.Op} must define an I32 value.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjLoadI64:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.I64)
                            throw new IrVerificationException(fn.Name, i, "ObjLoadI64 must define an I64 value.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjLoadF32:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.F32)
                            throw new IrVerificationException(fn.Name, i, "ObjLoadF32 must define an F32 value.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjLoadF64:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.F64)
                            throw new IrVerificationException(fn.Name, i, "ObjLoadF64 must define an F64 value.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjLoadObj:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.ObjPtr)
                            throw new IrVerificationException(fn.Name, i, "ObjLoadObj must define an ObjPtr value.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: true, i);
                        break;

                    case IrOp.ObjStoreU8:
                    case IrOp.ObjStoreU16:
                    case IrOp.ObjStoreI32:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, $"{ins.Op} must have Void result type and Dest = -1.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjStoreI64:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "ObjStoreI64 must have Void result type and Dest = -1.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I64, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjStoreF32:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "ObjStoreF32 must have Void result type and Dest = -1.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F32, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjStoreF64:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "ObjStoreF64 must have Void result type and Dest = -1.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F64, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: false, i);
                        break;

                    case IrOp.ObjStoreObj:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "ObjStoreObj must have Void result type and Dest = -1.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.ObjPtr, i);
                        ExpectObjOffset(fn, ins.Imm, requireRefAligned: true, i);
                        break;

                    case IrOp.ObjSliceWindow:
                    {
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.Ptr)
                            throw new IrVerificationException(fn.Name, i, "ObjSliceWindow must define a Ptr value.");
                        if ((uint)ins.Dest >= (uint)valCount)
                            throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} out of range.");
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src0, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);

                        int sliceCount = ins.Aux;
                        if (sliceCount <= 0)
                            throw new IrVerificationException(fn.Name, i, $"ObjSliceWindow slice count {sliceCount} must be > 0.");

                        ClrObjectLayout.UnpackSliceMeta(ins.Src2, out int elemSize, out bool writable, out bool allowObjLoad);
                        if (elemSize <= 0 || elemSize > ClrObjectLayout.MaxObjectFieldOffset)
                            throw new IrVerificationException(fn.Name, i, $"ObjSliceWindow element size {elemSize} is out of range.");
                        if (allowObjLoad && elemSize != ClrObjectLayout.ReferenceSize)
                            throw new IrVerificationException(fn.Name, i, $"ObjSliceWindow with allowObjLoad requires element size {ClrObjectLayout.ReferenceSize}, got {elemSize}.");

                        ClrObjectLayout.UnpackSliceOffsets(ins.Imm, out int lengthOffset, out int dataOffset);
                        ExpectObjOffset(fn, lengthOffset, requireRefAligned: false, i);
                        ExpectObjOffset(fn, dataOffset, requireRefAligned: allowObjLoad, i);
                        if (dataOffset < lengthOffset + sizeof(int))
                            throw new IrVerificationException(fn.Name, i, $"ObjSliceWindow dataOffset {dataOffset} must be >= lengthOffset + 4 ({lengthOffset + 4}).");

                        long byteLen64 = (long)sliceCount * elemSize;
                        if (byteLen64 <= 0 || byteLen64 > int.MaxValue)
                            throw new IrVerificationException(fn.Name, i, $"ObjSliceWindow byte length {byteLen64} must be in [1..Int32.MaxValue].");

                        windowByteLen ??= new int[valCount];
                        windowWritable ??= new bool[valCount];
                        windowByteLen[ins.Dest] = (int)byteLen64;
                        windowWritable[ins.Dest] = writable;
                        if (allowObjLoad)
                        {
                            windowAllowsObjLoad ??= new bool[valCount];
                            windowAllowsObjLoad[ins.Dest] = true;
                        }
                        if (windowOwnerObj is null)
                        {
                            windowOwnerObj = new int[valCount];
                            windowOwnerObj.AsSpan().Fill(-1);
                        }
                        windowOwnerObj[ins.Dest] = ins.Src0;
                        break;
                    }

                    case IrOp.BufLen:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        break;

                    case IrOp.BufLoadU8: case IrOp.BufLoadU16: case IrOp.BufLoadI32: case IrOp.BufLoadI64:
                    case IrOp.BufLoadF32: case IrOp.BufLoadF64:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        break;

                    case IrOp.BufStoreU8: case IrOp.BufStoreU16: case IrOp.BufStoreI32:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        break;

                    case IrOp.BufStoreI64:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I64, i);
                        break;

                    case IrOp.BufStoreF32:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F32, i);
                        break;

                    case IrOp.BufStoreF64:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F64, i);
                        break;

                    case IrOp.CheckBufWindow:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        if (ins.Dest < 0 || ins.ResultType != IrType.Ptr)
                            throw new IrVerificationException(fn.Name, i, "CheckBufWindow must define a Ptr value.");
                        if ((uint)ins.Dest >= (uint)valCount)
                            throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} out of range.");
                        if (ins.Imm <= 0 || ins.Imm > int.MaxValue)
                            throw new IrVerificationException(fn.Name, i, $"CheckBufWindow length {ins.Imm} must be in [1..Int32.MaxValue].");
                        if (ins.Src1 is not (0 or 1))
                            throw new IrVerificationException(fn.Name, i, "CheckBufWindow writable flag must be 0 or 1.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        windowByteLen ??= new int[valCount];
                        windowWritable ??= new bool[valCount];
                        windowByteLen[ins.Dest] = (int)ins.Imm;
                        windowWritable[ins.Dest] = ins.Src1 != 0;
                        break;

                    case IrOp.WindowLoadU8:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 1, requireWritable: false, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowLoadObj.");
                        break;
                    case IrOp.WindowLoadU16:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 2, requireWritable: false, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowLoadObj.");
                        break;
                    case IrOp.WindowLoadI32:
                    case IrOp.WindowLoadF32:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 4, requireWritable: false, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowLoadObj.");
                        break;
                    case IrOp.WindowLoadI64:
                    case IrOp.WindowLoadF64:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 8, requireWritable: false, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowLoadObj.");
                        break;
                    case IrOp.WindowLoadObj:
                        usesObjPtr = true;
                        if (ins.Dest < 0 || ins.ResultType != IrType.ObjPtr)
                            throw new IrVerificationException(fn.Name, i, "WindowLoadObj must define an ObjPtr value.");
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, ClrObjectLayout.ReferenceSize, requireWritable: false, i);
                        if (windowAllowsObjLoad == null || !windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Window v{ins.Src0} does not permit WindowLoadObj (requires a reference-array ObjSliceWindow).");
                        if ((ins.Imm % ClrObjectLayout.ReferenceSize) != 0)
                            throw new IrVerificationException(fn.Name, i, $"WindowLoadObj offset {ins.Imm} must be aligned to {ClrObjectLayout.ReferenceSize} bytes.");
                        break;

                    case IrOp.WindowStoreU8:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 1, requireWritable: true, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowStoreObj.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        break;
                    case IrOp.WindowStoreU16:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 2, requireWritable: true, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowStoreObj.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        break;
                    case IrOp.WindowStoreI32:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 4, requireWritable: true, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowStoreObj.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        break;
                    case IrOp.WindowStoreF32:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 4, requireWritable: true, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowStoreObj.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F32, i);
                        break;
                    case IrOp.WindowStoreI64:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 8, requireWritable: true, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowStoreObj.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I64, i);
                        break;
                    case IrOp.WindowStoreF64:
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, 8, requireWritable: true, i);
                        if (windowAllowsObjLoad != null && windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Primitive {ins.Op} is forbidden on reference-array window v{ins.Src0}; use WindowStoreObj.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.F64, i);
                        break;
                    case IrOp.WindowStoreObj:
                        usesObjPtr = true;
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "WindowStoreObj must have Void result type and Dest = -1.");
                        ExpectWindow(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, windowByteLen, windowWritable, ins.Src0, ins.Imm, ClrObjectLayout.ReferenceSize, requireWritable: true, i);
                        if (windowAllowsObjLoad == null || !windowAllowsObjLoad[ins.Src0])
                            throw new IrVerificationException(fn.Name, i, $"Window v{ins.Src0} does not permit WindowStoreObj (requires a writable reference-array ObjSliceWindow).");
                        if ((ins.Imm % ClrObjectLayout.ReferenceSize) != 0)
                            throw new IrVerificationException(fn.Name, i, $"WindowStoreObj offset {ins.Imm} must be aligned to {ClrObjectLayout.ReferenceSize} bytes.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.ObjPtr, i);
                        ExpectNonNullObj(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, objNonNull, ins.Src2, i);
                        if (windowOwnerObj == null || windowOwnerObj[ins.Src0] != ins.Src2)
                            throw new IrVerificationException(fn.Name, i, $"WindowStoreObj owning array v{ins.Src2} does not match the non-null array defining window v{ins.Src0}.");
                        break;

                    case IrOp.DataLen:
                        ExpectData(module, fn, ins.Aux, i);
                        break;

                    case IrOp.DataLoadU8: case IrOp.DataLoadU16: case IrOp.DataLoadF32: case IrOp.DataLoadI64:
                        ExpectData(module, fn, ins.Aux, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        break;

                    case IrOp.MatchBytes:
                    {
                        int bufId = (int)(ins.Imm & 0xFFFFFFFF);
                        int dataId = (int)((ulong)ins.Imm >> 32);
                        if (bufId < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectData(module, fn, dataId, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.I32, i);
                        break;
                    }

                    case IrOp.CopyDataToBuf:
                    {
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "CopyDataToBuf must have Void result type and no destination value.");
                        int bufId = (int)(ins.Imm & 0xFFFFFFFF);
                        int dataId = (int)((ulong)ins.Imm >> 32);
                        if (bufId < 0 || bufId != ins.Aux)
                            throw new IrVerificationException(fn.Name, i, "Invalid or mismatched BufferId in CopyDataToBuf.");
                        ExpectData(module, fn, dataId, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.I32, i);
                        break;
                    }

                    case IrOp.FindCharU16:
                    case IrOp.FindByteU8:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        break;

                    case IrOp.FindCharRangeU16:
                    case IrOp.SkipCharRangeU16:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src1, IrType.I32, i);
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src2, IrType.I32, i);
                        break;

                    case IrOp.FindCharBitmapU16:
                    case IrOp.SkipCharBitmapU16:
                        if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        ExpectData(module, fn, (int)ins.Imm, i, minLen: 16);
                        break;

                    case IrOp.BranchIfTrue:
                    case IrOp.BranchIfFalse:
                    case IrOp.Switch:
                        ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, IrType.I32, i);
                        break;

                    case IrOp.Return:
                        if (fn.Signature.ReturnType != IrType.Void)
                            ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, ins.Src0, fn.Signature.ReturnType, i);
                        break;

                    case IrOp.CallLocal:
                    {
                        if ((uint)ins.Aux >= (uint)module.Functions.Length)
                            throw new IrVerificationException(fn.Name, i, $"Invalid FuncId {ins.Aux}.");
                        var sig = module.Functions[ins.Aux].Signature;
                        VerifyCall(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, sig, ins, i);
                        break;
                    }

                    case IrOp.TailCallLocal:
                    {
                        if (ins.Dest != -1 || ins.ResultType != IrType.Void)
                            throw new IrVerificationException(fn.Name, i, "TailCallLocal must have Void instruction ResultType and Dest = -1.");
                        if (ins.Imm < 0 || ins.Imm > int.MaxValue)
                            throw new IrVerificationException(fn.Name, i, $"TailCallLocal fuel cost {ins.Imm} must be in [0..Int32.MaxValue].");
                        if ((uint)ins.Aux >= (uint)module.Functions.Length)
                            throw new IrVerificationException(fn.Name, i, $"Invalid FuncId {ins.Aux}.");
                        var sig = module.Functions[ins.Aux].Signature;
                        if (sig.ReturnType != fn.Signature.ReturnType)
                            throw new IrVerificationException(fn.Name, i, $"TailCallLocal target returns {sig.ReturnType}, expected {fn.Signature.ReturnType}.");
                        if ((uint)ins.Src0 >= (uint)fn.CallArgs.Length)
                            throw new IrVerificationException(fn.Name, i, "Invalid call args index.");
                        var args = fn.CallArgs[ins.Src0].ArgValueIds;
                        if (args.Length != sig.Parameters.Length)
                            throw new IrVerificationException(fn.Name, i, $"TailCallLocal arg count mismatch: expected {sig.Parameters.Length}, got {args.Length}.");
                        for (int a = 0; a < args.Length; a++)
                            ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, args[a], sig.Parameters[a], i);
                        break;
                    }

                    case IrOp.CallHelper:
                    {
                        callsHelper = true;
                        if ((uint)ins.Aux >= (uint)module.ExpectedHelpers.Length)
                            throw new IrVerificationException(fn.Name, i, $"Invalid HelperId {ins.Aux}.");
                        var sig = module.ExpectedHelpers[ins.Aux];
                        VerifyCall(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, sig, ins, i);
                        break;
                    }

                    default:
                        throw new IrVerificationException(fn.Name, i, $"Unknown opcode {ins.Op}.");
                }

                if (ins.Dest >= 0)
                {
                    if ((uint)ins.Dest >= (uint)valDefIdx.Length)
                        throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} out of range.");
                    if (fn.ValueTypes[ins.Dest] != ins.ResultType)
                        throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} type {fn.ValueTypes[ins.Dest]} does not match instruction ResultType {ins.ResultType}.");
                    if (valDefIdx[ins.Dest] >= 0)
                        throw new IrVerificationException(fn.Name, i, $"Value v{ins.Dest} defined more than once (violates SSA).");
                    valDefIdx[ins.Dest] = i;
                }
            }

            // Pass 3: ensure function cannot fall off the end without Return/Trap/Jump/Switch/TailCallLocal
            if (instrs.Length == 0)
                throw new IrVerificationException(fn.Name, 0, "Function has no instructions.");

            var lastOp = instrs[^1].Op;
            if (lastOp is not (IrOp.Return or IrOp.Trap or IrOp.Jump or IrOp.Switch or IrOp.TailCallLocal))
                throw new IrVerificationException(fn.Name, instrs.Length - 1, $"Function must end with Return, Trap, Jump, Switch, or TailCallLocal (ended with {lastOp}).");
        }
        finally
        {
            dom.Dispose();
            if (rentedScratch is not null)
                ArrayPool<int>.Shared.Return(rentedScratch);
        }
    }

    private static void VerifyCall(
        IrFunction fn,
        IrInstruction[] instrs,
        ReadOnlySpan<int> labelMarks,
        ReadOnlySpan<int> valDefIdx,
        ReadOnlySpan<int> labelPrefix,
        ref DominanceState dom,
        IrFunctionSignature sig,
        in IrInstruction ins,
        int idx)
    {
        if ((uint)ins.Src0 >= (uint)fn.CallArgs.Length)
            throw new IrVerificationException(fn.Name, idx, "Invalid call args index.");
        var args = fn.CallArgs[ins.Src0].ArgValueIds;
        if (args.Length != sig.Parameters.Length)
            throw new IrVerificationException(fn.Name, idx, $"Call arg count mismatch: expected {sig.Parameters.Length}, got {args.Length}.");
        for (int a = 0; a < args.Length; a++)
            ExpectVal(fn, instrs, labelMarks, valDefIdx, labelPrefix, ref dom, args[a], sig.Parameters[a], idx);
        if (ins.ResultType != sig.ReturnType)
            throw new IrVerificationException(fn.Name, idx, $"Call return type mismatch: expected {sig.ReturnType}, got {ins.ResultType}.");
    }

    /// <summary>
    /// Formats an IrModule as readable textual IR for debugging and snapshot testing.
    /// </summary>
    public static string Dump(IrModule module)
    {
        var sb = new StringBuilder();
        for (int d = 0; d < module.ConstData.Length; d++)
            sb.AppendLine($"data{d}: [{module.ConstData[d].Length} bytes]");

        foreach (var fn in module.Functions)
        {
            sb.AppendLine($"fn {fn.Name}{fn.Signature} // locals={fn.Locals.Length}, values={fn.ValueTypes.Length}");
            for (int i = 0; i < fn.Instructions.Length; i++)
            {
                ref readonly var ins = ref fn.Instructions[i];
                if (ins.Op == IrOp.Label)
                {
                    sb.AppendLine($"  L{ins.Src0}:");
                    continue;
                }

                sb.Append("    ");
                if (ins.Dest >= 0)
                    sb.Append($"v{ins.Dest}:{ins.ResultType.ToString().ToLowerInvariant()} = ");

                sb.Append(ins.Op);
                if (ins.Op == IrOp.ConstF64)
                    sb.Append($" {BitConverter.Int64BitsToDouble(ins.Imm):G17}");
                else if (ins.Op == IrOp.ConstF32)
                    sb.Append($" {BitConverter.Int32BitsToSingle((int)ins.Imm):G9}");
                else if (ins.Op is IrOp.ConstI32 or IrOp.ConstI64 or IrOp.CheckFuel)
                    sb.Append($" {ins.Imm}");
                else if (ins.Op == IrOp.ConstNullObj)
                    sb.Append(" null");
                else if (ins.Op == IrOp.Trap)
                    sb.Append($" {(TrapKind)ins.Imm}");
                else if (ins.Op == IrOp.Jump)
                    sb.Append($" L{ins.Src0}");
                else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse)
                    sb.Append($" v{ins.Src0}, L{ins.Src1}");
                else if (ins.Op == IrOp.GuardTypeToken)
                    sb.Append($" v{ins.Src0}, 0x{(ulong)ins.Imm:X}, else L{ins.Src1}");
                else if (ins.Op == IrOp.CheckExactType)
                    sb.Append($" v{ins.Src0}, 0x{(ulong)ins.Imm:X}");
                else if (ins.Op == IrOp.ObjLoadTypeToken)
                    sb.Append($" v{ins.Src0}");
                else if (ins.Op == IrOp.ProfileTypeToken)
                    sb.Append($" v{ins.Src0}, site={ins.Aux}{(ins.Src1 != 0 ? " (miss)" : "")}");
                else if (ins.Op == IrOp.LoadLocal)
                    sb.Append($" loc{ins.Src0}");
                else if (ins.Op == IrOp.StoreLocal)
                    sb.Append($" loc{ins.Src0}, v{ins.Src1}");
                else if (ins.Op == IrOp.Arg)
                    sb.Append($" #{ins.Src0}");
                else if (ins.Op == IrOp.CheckBufWindow)
                    sb.Append($" buf{ins.Aux}, v{ins.Src0}, len={ins.Imm}{(ins.Src1 != 0 ? ", rw" : "")}");
                else if (ins.Op == IrOp.ObjSliceWindow)
                {
                    ClrObjectLayout.UnpackSliceOffsets(ins.Imm, out int lenOff, out int dataOff);
                    ClrObjectLayout.UnpackSliceMeta(ins.Src2, out int elemSize, out bool rw, out bool objLoad);
                    sb.Append($" v{ins.Src0}[v{ins.Src1}..+{ins.Aux}], lenOff={lenOff}, dataOff={dataOff}, elemSize={elemSize}{(rw ? ", rw" : "")}{(objLoad ? ", obj" : "")}");
                }
                else if (ins.Op is IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.WindowLoadI32 or IrOp.WindowLoadI64 or IrOp.WindowLoadF32 or IrOp.WindowLoadF64 or IrOp.WindowLoadObj
                    or IrOp.ObjLoadU8 or IrOp.ObjLoadU16 or IrOp.ObjLoadI32 or IrOp.ObjLoadI64 or IrOp.ObjLoadF32 or IrOp.ObjLoadF64 or IrOp.ObjLoadObj)
                    sb.Append($" v{ins.Src0} + {ins.Imm}");
                else if (ins.Op is IrOp.WindowStoreU8 or IrOp.WindowStoreU16 or IrOp.WindowStoreI32 or IrOp.WindowStoreI64 or IrOp.WindowStoreF32 or IrOp.WindowStoreF64
                    or IrOp.ObjStoreU8 or IrOp.ObjStoreU16 or IrOp.ObjStoreI32 or IrOp.ObjStoreI64 or IrOp.ObjStoreF32 or IrOp.ObjStoreF64 or IrOp.ObjStoreObj)
                    sb.Append($" v{ins.Src0} + {ins.Imm}, v{ins.Src1}");
                else if (ins.Op == IrOp.WindowStoreObj)
                    sb.Append($" v{ins.Src0} + {ins.Imm}, v{ins.Src1} (arr=v{ins.Src2})");
                else if (ins.Op is IrOp.CallLocal or IrOp.TailCallLocal or IrOp.CallHelper)
                {
                    var callArgs = fn.CallArgs[ins.Src0].ArgValueIds;
                    sb.Append($" #{ins.Aux}(");
                    for (int a = 0; a < callArgs.Length; a++)
                    {
                        if (a > 0) sb.Append(", ");
                        sb.Append($"v{callArgs[a]}");
                    }
                    sb.Append(')');
                }
                else
                {
                    if (ins.Src0 >= 0) sb.Append($" v{ins.Src0}");
                    if (ins.Src1 >= 0) sb.Append($", v{ins.Src1}");
                    if (ins.Src2 >= 0) sb.Append($", v{ins.Src2}");
                    if (ins.Aux != 0) sb.Append($" [aux={ins.Aux}]");
                }
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }
}
