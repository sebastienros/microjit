using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.X86;
#endif
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Backends.X64;

internal sealed class CompiledNativeImage
{
    private readonly byte[] _buffer;
    private readonly int _length;
    private byte[]? _machineCode;

    public ReadOnlySpan<byte> CodeSpan => _buffer.AsSpan(0, _length);
    public byte[] MachineCode => _machineCode ??= (_length == _buffer.Length ? _buffer : CodeSpan.ToArray());
    public int[] FunctionOffsets { get; }
    public int[]? DirectF64Offsets { get; }
    public DirectAbiKind[]? DirectAbiKinds { get; }
    public int[]? BatchSimdOffsets { get; }
    public bool HasHardwareFloorCeil { get; }
    public bool HasHardwareFma { get; }

    public CompiledNativeImage(
        byte[] buffer,
        int length,
        int[] functionOffsets,
        int[]? directF64Offsets = null,
        DirectAbiKind[]? directAbiKinds = null,
        int[]? batchSimdOffsets = null,
        bool hasHardwareFloorCeil = true,
        bool hasHardwareFma = true)
    {
        _buffer = buffer;
        _length = length;
        FunctionOffsets = functionOffsets;
        DirectF64Offsets = directF64Offsets;
        DirectAbiKinds = directAbiKinds;
        BatchSimdOffsets = batchSimdOffsets;
        HasHardwareFloorCeil = hasHardwareFloorCeil;
        HasHardwareFma = hasHardwareFma;
    }

    public CompiledNativeImage(
        byte[] machineCode,
        int[] functionOffsets,
        int[]? directF64Offsets = null,
        DirectAbiKind[]? directAbiKinds = null,
        int[]? batchSimdOffsets = null,
        bool hasHardwareFloorCeil = true,
        bool hasHardwareFma = true)
        : this(machineCode, machineCode.Length, functionOffsets, directF64Offsets, directAbiKinds, batchSimdOffsets, hasHardwareFloorCeil, hasHardwareFma)
    {
    }
}

internal sealed class CompiledSingleFunctionImage
{
    public byte[] Buffer { get; }
    public int Length { get; }
    public int StandardOffset { get; }
    public int DirectOffset { get; }
    public DirectAbiKind DirectKind { get; }
    public int BatchSimdOffset { get; }
    public bool HasHardwareFloorCeil { get; }
    public bool HasHardwareFma { get; }

    public CompiledSingleFunctionImage(
        byte[] buffer,
        int length,
        int standardOffset,
        int directOffset,
        DirectAbiKind directKind,
        int batchSimdOffset,
        bool hasHardwareFloorCeil,
        bool hasHardwareFma)
    {
        Buffer = buffer;
        Length = length;
        StandardOffset = standardOffset;
        DirectOffset = directOffset;
        DirectKind = directKind;
        BatchSimdOffset = batchSimdOffset;
        HasHardwareFloorCeil = hasHardwareFloorCeil;
        HasHardwareFma = hasHardwareFma;
    }
}

#if NET8_0_OR_GREATER
internal static class X64CpuFeatures
{
    public static readonly bool HasSse41;
    public static readonly bool HasPopcnt;
    public static readonly bool HasLzcnt;
    public static readonly bool HasBmi1;
    public static readonly bool HasFma;
    public static readonly bool HasAvx2;

    static X64CpuFeatures()
    {
        if (!X86Base.X64.IsSupported)
            return;

        var (maxBasic, _, _, _) = X86Base.CpuId(0, 0);
        bool hasOsAvx = false;
        if (maxBasic >= 1)
        {
            var (_, _, ecx1, _) = X86Base.CpuId(1, 0);
            HasSse41 = (ecx1 & (1 << 19)) != 0;
            HasPopcnt = (ecx1 & (1 << 23)) != 0;
            hasOsAvx = (ecx1 & ((1 << 27) | (1 << 28))) == ((1 << 27) | (1 << 28));
            HasFma = hasOsAvx && (ecx1 & (1 << 12)) != 0;
        }

        if (maxBasic >= 7)
        {
            var (_, ebx7, _, _) = X86Base.CpuId(7, 0);
            HasBmi1 = (ebx7 & (1 << 3)) != 0;
            HasAvx2 = hasOsAvx && (ebx7 & (1 << 5)) != 0;
        }

        var (maxExt, _, _, _) = X86Base.CpuId(unchecked((int)0x8000_0000), 0);
        if ((uint)maxExt >= 0x8000_0001u)
        {
            var (_, _, ecxExt, _) = X86Base.CpuId(unchecked((int)0x8000_0001), 0);
            HasLzcnt = (ecxExt & (1 << 5)) != 0;
        }
    }
}
#endif

/// <summary>
/// Single-pass Winch-style x86-64 baseline JIT compiler.
/// - Pins loop-weighted hot locals directly into callee-saved (and leaf-function) hardware GPR/XMM registers across branches and loops.
/// - Performs compile-time constant folding, constant-divisor strength reduction, immediate ALU encoding, RIP-relative F32/F64 constant pooling, and fused compare-and-branch.
/// - Hoists dominating buffer existence/writability checks and enforces full memory safety.
/// - Supports up to 8 parameters, zero-stack-growth TailCallLocal, direct unmanaged C-ABI helpers, and both System V and Windows x64 ABIs.
/// </summary>
internal static class X64BaselineCompiler
{
    private const X64Reg RegCtx = X64Reg.R12;
    private const int MaxCachedBuffers = 4;

    private const X64Reg Tmp0 = X64Reg.Rax;
    private const X64Reg Tmp1 = X64Reg.Rcx;
    private const X64Reg Tmp2 = X64Reg.Rdx;
    private const X64Reg Tmp3 = X64Reg.R10;
    private const X64Reg Tmp4 = X64Reg.R11;

    private const X64Xmm FpTmp0 = X64Xmm.Xmm0;
    private const X64Xmm FpTmp1 = X64Xmm.Xmm1;

    // Order volatile GPRs first so functions with low register pressure avoid pushing/popping callee-saved GPRs.
    private static readonly X64Reg[] AllAllocatableGprs = [X64Reg.R8, X64Reg.R9, X64Reg.Rsi, X64Reg.Rdi, X64Reg.Rbx, X64Reg.R15];
    private static readonly X64Xmm[] SysVAllocatableXmms = [X64Xmm.Xmm2, X64Xmm.Xmm3, X64Xmm.Xmm4, X64Xmm.Xmm5, X64Xmm.Xmm6, X64Xmm.Xmm7];
    private static readonly X64Xmm[] WinAllocatableXmms = [X64Xmm.Xmm2, X64Xmm.Xmm3, X64Xmm.Xmm4, X64Xmm.Xmm5];

    private enum ValKind : byte { None, ConstI32, ConstI64, ConstF32, ConstF64, Gpr, FixedGpr, Xmm, FixedXmm, Stack }
    private enum LocalHomeKind : byte { Stack, PinnedGpr, PinnedXmm }

    private struct LocalHome
    {
        public LocalHomeKind Kind;
        public byte Reg;
        public int StackDisp;
    }

    private struct ValState
    {
        public ValKind Kind;
        public byte Reg;
        public sbyte Slot;
        public byte GlobalRegPlusOne; // 0 = none, otherwise global LSRA physical reg + 1
        public bool MustHome;
        public bool CanAliasPinned;
        public int StackDisp;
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

    private static bool CanAliasPinnedLocal(
        IrInstruction[] instrs,
        List<(int HeaderPos, int BackEdgePos)>? backEdges,
        ReadOnlySpan<int> labelMinPred,
        ReadOnlySpan<int> labelMaxPred,
        int defIdx,
        int localIdx,
        int lastUse)
    {
        if (lastUse <= defIdx)
            return false;

        int rangeEnd = lastUse;
        if (backEdges is not null)
        {
            bool extChanged = true;
            while (extChanged)
            {
                extChanged = false;
                for (int e = 0; e < backEdges.Count; e++)
                {
                    var (lp, be) = backEdges[e];
                    // Loops whose header lies strictly inside (defIdx..rangeEnd] can re-execute uses
                    // without re-executing defIdx; enclosing loops (lp <= defIdx) re-execute defIdx.
                    if (lp > defIdx && lp <= rangeEnd && be > rangeEnd)
                    {
                        rangeEnd = be;
                        extChanged = true;
                    }
                }
            }
        }

        if (rangeEnd - defIdx > 256)
            return false;

        bool hasInnerLoop = rangeEnd > lastUse;
        for (int k = defIdx + 1; k <= rangeEnd; k++)
        {
            ref readonly var ki = ref instrs[k];
            var op = ki.Op;
            if (op == IrOp.StoreLocal && ki.Src0 == localIdx)
            {
                if (hasInnerLoop || k < lastUse)
                    return false;
            }
            else if (op == IrOp.Label)
            {
                int lbl = ki.Src0;
                if ((uint)lbl >= (uint)labelMaxPred.Length)
                    return false;
                int maxP = labelMaxPred[lbl];
                if (maxP >= 0 && (labelMinPred[lbl] < defIdx || maxP > rangeEnd))
                    return false;
            }
        }
        return true;
    }

    private static void ResolveX64Features(
        bool? forceWindowsAbi,
        bool? forceSse41,
        bool? forceLzcnt,
        bool? forceBmi1,
        bool? forcePopcnt,
        bool? forceFma,
        bool? forceAvx2,
        out bool isWindows,
        out bool hasSse41,
        out bool hasLzcnt,
        out bool hasTzcnt,
        out bool hasPopcnt,
        out bool hasFma,
        out bool hasAvx2)
    {
#if NET8_0_OR_GREATER
        isWindows = forceWindowsAbi ?? OperatingSystem.IsWindows();
        hasSse41 = forceSse41 ?? X64CpuFeatures.HasSse41;
        hasLzcnt = forceLzcnt ?? X64CpuFeatures.HasLzcnt;
        hasTzcnt = forceBmi1 ?? X64CpuFeatures.HasBmi1;
        hasPopcnt = forcePopcnt ?? X64CpuFeatures.HasPopcnt;
        hasFma = forceFma ?? X64CpuFeatures.HasFma;
        hasAvx2 = forceAvx2 ?? X64CpuFeatures.HasAvx2;
#else
        isWindows = forceWindowsAbi ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        hasSse41 = forceSse41 ?? false;
        hasLzcnt = forceLzcnt ?? false;
        hasTzcnt = forceBmi1 ?? false;
        hasPopcnt = forcePopcnt ?? false;
        hasFma = forceFma ?? false;
        hasAvx2 = forceAvx2 ?? false;
#endif
    }

    public static CompiledNativeImage CompileModule(
        IrModule module,
        bool? forceWindowsAbi = null,
        bool? forceSse41 = null,
        nint[]? unmanagedHelpers = null,
        bool? forceLzcnt = null,
        bool? forceBmi1 = null,
        bool? forcePopcnt = null,
        bool? forceFma = null,
        bool? forceAvx2 = null,
        NativeCodegenConfig config = default)
    {
        ResolveX64Features(
            forceWindowsAbi, forceSse41, forceLzcnt, forceBmi1, forcePopcnt, forceFma, forceAvx2,
            out bool isWindows, out bool hasSse41, out bool hasLzcnt, out bool hasTzcnt,
            out bool hasPopcnt, out bool hasFma, out bool hasAvx2);

        int fnCount = module.Functions.Length;
        int totalInstrs = 0;
        for (int i = 0; i < fnCount; i++)
            totalInstrs += module.Functions[i].Instructions.Length;

        using var asm = new X64Assembler(Math.Max(256, totalInstrs * 8));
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
            int fnAlign = fnOpt.AlignFunctions ? 16 : 1;
            asm.EnableShortBranches = fnOpt.EnableShortBranches;

            // At Oz (ShareTrapStubs) suppress duplicate Standard+Direct bodies when the function is also a CallLocal target.
            bool allowDirect = fnOpt.EnableDirectAbi && !(fnOpt.ShareTrapStubs && isCallLocalTarget);
            bool hasLibmCalls = false;
            var directKind = allowDirect
                ? DirectF64AbiAnalyzer.Analyze(fn, hasHardwareFloorCeil: hasSse41, out hasLibmCalls, hasHardwareFma: hasFma)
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
                    if (fnAlign > 1) asm.Align(fnAlign);
                    funcOffsets[i] = asm.Position;
                    asm.BindLabel(funcEntryLabels[i]);
                    CompileFunction(
                        asm, module, fn, funcEntryLabels, isWindows, hasSse41, hasLzcnt, hasTzcnt, hasPopcnt, hasFma,
                        unmanagedHelpers, isCallLocalTarget: true, fnOpt, config.IndirectCrossFunctionCalls, tierCounter,
                        config.TypeProfilesAddress, config.GetDeoptCounterAddress(i));
                }

                if (fnAlign > 1) asm.Align(fnAlign);
                directF64Offsets[i] = asm.Position;
                directAbiKinds![i] = directKind;
                X64DirectF64Compiler.CompileFunction(
                    asm, fn, directKind, isWindows, hasSse41, hasLzcnt, hasTzcnt, hasPopcnt, hasFma, hasLibmCalls,
                    fnOpt, tierCounter);
            }
            else
            {
                if (fnAlign > 1) asm.Align(fnAlign);
                funcOffsets[i] = asm.Position;
                asm.BindLabel(funcEntryLabels[i]);
                CompileFunction(
                    asm, module, fn, funcEntryLabels, isWindows, hasSse41, hasLzcnt, hasTzcnt, hasPopcnt, hasFma,
                    unmanagedHelpers, isCallLocalTarget, fnOpt, config.IndirectCrossFunctionCalls, tierCounter,
                    config.TypeProfilesAddress, config.GetDeoptCounterAddress(i));
            }

            if (fnOpt.BatchSimd == BatchSimdMode.Eager
                && BatchSimdAnalyzer.CanVectorize(fn, hasHardwareFloorCeil: hasSse41, hasHardwareFma: hasFma, out var batchElemType))
            {
                if (batchSimdOffsets is null)
                {
                    batchSimdOffsets = new int[fnCount];
                    Array.Fill(batchSimdOffsets, -1);
                }
                if (fnAlign > 1) asm.Align(fnAlign);
                batchSimdOffsets[i] = asm.Position;
                X64BatchSimdCompiler.CompileFunction(asm, fn, batchElemType, isWindows, useAvx2: hasAvx2);
            }
        }

        asm.PatchAllLabels();
        return new CompiledNativeImage(asm.Buffer, asm.Position, funcOffsets, directF64Offsets, directAbiKinds, batchSimdOffsets, hasSse41, hasFma);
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
        bool? forceWindowsAbi = null,
        bool? forceSse41 = null,
        bool? forceLzcnt = null,
        bool? forceBmi1 = null,
        bool? forcePopcnt = null,
        bool? forceFma = null,
        bool? forceAvx2 = null)
    {
        ResolveX64Features(
            forceWindowsAbi, forceSse41, forceLzcnt, forceBmi1, forcePopcnt, forceFma, forceAvx2,
            out bool isWindows, out bool hasSse41, out bool hasLzcnt, out bool hasTzcnt,
            out bool hasPopcnt, out bool hasFma, out bool hasAvx2);

        var fn = module.Functions[funcIndex];
        using var asm = new X64Assembler(Math.Max(256, fn.Instructions.Length * 8));
        asm.EnableShortBranches = opt.EnableShortBranches;

        var funcEntryLabels = new int[module.Functions.Length];
        Array.Fill(funcEntryLabels, -1);
        funcEntryLabels[funcIndex] = asm.CreateLabel();

        int fnAlign = opt.AlignFunctions ? 16 : 1;
        int stdOffset = -1;
        int directOffset = -1;
        int batchSimdOffset = -1;

        bool allowDirect = opt.EnableDirectAbi && !(opt.ShareTrapStubs && isCallLocalTarget);
        bool hasLibmCalls = false;
        var directKind = allowDirect
            ? DirectF64AbiAnalyzer.Analyze(fn, hasHardwareFloorCeil: hasSse41, out hasLibmCalls, hasHardwareFma: hasFma)
            : DirectAbiKind.None;

        if (directKind != DirectAbiKind.None)
        {
            if (isCallLocalTarget)
            {
                stdOffset = asm.Position;
                asm.BindLabel(funcEntryLabels[funcIndex]);
                CompileFunction(
                    asm, module, fn, funcEntryLabels, isWindows, hasSse41, hasLzcnt, hasTzcnt, hasPopcnt, hasFma,
                    unmanagedHelpers, isCallLocalTarget: true, opt, indirectCrossFunctionCalls, tierCounterAddress,
                    typeProfilesAddress, deoptCounterAddress);
            }

            if (fnAlign > 1 && asm.Position > 0) asm.Align(fnAlign);
            directOffset = asm.Position;
            X64DirectF64Compiler.CompileFunction(
                asm, fn, directKind, isWindows, hasSse41, hasLzcnt, hasTzcnt, hasPopcnt, hasFma, hasLibmCalls,
                opt, tierCounterAddress);
        }
        else
        {
            stdOffset = asm.Position;
            asm.BindLabel(funcEntryLabels[funcIndex]);
            CompileFunction(
                asm, module, fn, funcEntryLabels, isWindows, hasSse41, hasLzcnt, hasTzcnt, hasPopcnt, hasFma,
                unmanagedHelpers, isCallLocalTarget, opt, indirectCrossFunctionCalls, tierCounterAddress,
                typeProfilesAddress, deoptCounterAddress);
        }

        if (opt.BatchSimd == BatchSimdMode.Eager
            && BatchSimdAnalyzer.CanVectorize(fn, hasHardwareFloorCeil: hasSse41, hasHardwareFma: hasFma, out var batchElemType))
        {
            if (fnAlign > 1 && asm.Position > 0) asm.Align(fnAlign);
            batchSimdOffset = asm.Position;
            X64BatchSimdCompiler.CompileFunction(asm, fn, batchElemType, isWindows, useAvx2: hasAvx2);
        }

        asm.PatchAllLabels();
        return new CompiledSingleFunctionImage(asm.Buffer, asm.Position, stdOffset, directOffset, directKind, batchSimdOffset, hasSse41, hasFma);
    }

    public static (byte[] Buffer, int Length) CompileBatchSimdOnly(
        IrFunction fn,
        IrType elemType,
        bool? forceWindowsAbi = null,
        bool? forceAvx2 = null)
    {
#if NET8_0_OR_GREATER
        bool isWindows = forceWindowsAbi ?? OperatingSystem.IsWindows();
        bool hasAvx2 = forceAvx2 ?? X64CpuFeatures.HasAvx2;
#else
        bool isWindows = forceWindowsAbi ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        bool hasAvx2 = forceAvx2 ?? false;
#endif
        using var asm = new X64Assembler(Math.Max(256, fn.Instructions.Length * 12));
        X64BatchSimdCompiler.CompileFunction(asm, fn, elemType, isWindows, useAvx2: hasAvx2);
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

        // Insertion sort by Start ascending, tie-break Weight descending (SSA def order is already nearly sorted).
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

            // Expire active intervals strictly before cur.Start to avoid any def/use interference at cur.Start.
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

            // Spill/evict the lowest-weight (tie-break furthest-ending) compatible active interval if cur is strictly hotter.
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

    private struct CompileScratch
    {
        public ValState[]? Vals;
        public int[]? LastUseIndex;
        public int[]? LabelPos;
        public int[]? LabelMinPred;
        public int[]? LabelMaxPred;
        public bool[]? IsLoopHeader;
        public int[]? LoopDepth;
        public long[]? LocalWeights;
        public long[]? ValWeights;
        public int[]? DefIndex;
        public int[]? BarrierPrefix;
        public int[]? CallPrefix;
        public BufLenInfo[]? BufLenInfo;
        public ShlConstInfo[]? ShlConstInfo;
        public LocalHome[]? LocalHomes;
        public bool[]? IsTrackedLive;
        public int[]? LocOrder;
        public LiveInterval[]? GprIntervals;
        public LiveInterval[]? XmmIntervals;
        public int[]? IrLabels;

        public static T[] Rent<T>(ref T[]? slot, int length)
        {
            var arr = ArrayPool<T>.Shared.Rent(length);
            slot = arr;
            return arr;
        }

        public void Dispose()
        {
            Return(ref Vals);
            Return(ref LastUseIndex);
            Return(ref LabelPos);
            Return(ref LabelMinPred);
            Return(ref LabelMaxPred);
            Return(ref IsLoopHeader);
            Return(ref LoopDepth);
            Return(ref LocalWeights);
            Return(ref ValWeights);
            Return(ref DefIndex);
            Return(ref BarrierPrefix);
            Return(ref CallPrefix);
            Return(ref BufLenInfo);
            Return(ref ShlConstInfo);
            Return(ref LocalHomes);
            Return(ref IsTrackedLive);
            Return(ref LocOrder);
            Return(ref GprIntervals);
            Return(ref XmmIntervals);
            Return(ref IrLabels);
        }

        private static void Return<T>(ref T[]? arr)
        {
            if (arr is not null)
            {
                ArrayPool<T>.Shared.Return(arr, clearArray: false);
                arr = null;
            }
        }
    }

    private static void CompileFunction(
        X64Assembler asm,
        IrModule module,
        IrFunction fn,
        int[] funcEntryLabels,
        bool isWindows,
        bool hasSse41,
        bool hasLzcnt,
        bool hasTzcnt,
        bool hasPopcnt,
        bool hasFma,
        nint[]? unmanagedHelpers,
        bool isCallLocalTarget,
        OptimizationOptions opt,
        bool indirectCrossFunctionCalls,
        nint tierCounterAddress,
        nint typeProfilesAddress = 0,
        nint deoptCounterAddress = 0)
    {
        CompileScratch scratch = default;
        try
        {
            CompileFunctionCore(
                asm, module, fn, funcEntryLabels, isWindows, hasSse41, hasLzcnt, hasTzcnt, hasPopcnt, hasFma,
                unmanagedHelpers, isCallLocalTarget, opt, indirectCrossFunctionCalls, tierCounterAddress,
                typeProfilesAddress, deoptCounterAddress, ref scratch);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    private static void CompileFunctionCore(
        X64Assembler asm,
        IrModule module,
        IrFunction fn,
        int[] funcEntryLabels,
        bool isWindows,
        bool hasSse41,
        bool hasLzcnt,
        bool hasTzcnt,
        bool hasPopcnt,
        bool hasFma,
        nint[]? unmanagedHelpers,
        bool isCallLocalTarget,
        OptimizationOptions opt,
        bool indirectCrossFunctionCalls,
        nint tierCounterAddress,
        nint typeProfilesAddress,
        nint deoptCounterAddress,
        ref CompileScratch scratch)
    {
        bool isO0 = opt.RegisterAllocation == RegisterAllocationMode.None;
        bool isLinearScan = opt.RegisterAllocation == RegisterAllocationMode.LinearScan;
        bool omitFp = opt.OmitFramePointer;
        bool enablePeepholes = opt.Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz;
        bool alignHotLoops = opt.AlignHotLoops;
        bool enableMagicDiv = opt.EnableMagicConstantDivision;
        BoundsCheckMode bceMode = opt.BoundsCheckElimination;

        var instrs = fn.Instructions;
        int valCount = fn.ValueTypes.Length;
        var vals = valCount == 0 ? Array.Empty<ValState>() : CompileScratch.Rent(ref scratch.Vals, valCount);
        if (valCount > 0) vals.AsSpan(0, valCount).Clear();
        var lastUseIndex = valCount == 0 ? Array.Empty<int>() : CompileScratch.Rent(ref scratch.LastUseIndex, valCount);
        if (valCount > 0) lastUseIndex.AsSpan(0, valCount).Fill(-1);

        int localCount = fn.Locals.Length;
        Span<int> labelPos = ((!isO0 || alignHotLoops) && fn.LabelCount > 0)
            ? (fn.LabelCount <= 128 ? stackalloc int[fn.LabelCount] : CompileScratch.Rent(ref scratch.LabelPos, fn.LabelCount).AsSpan(0, fn.LabelCount))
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

        Span<int> labelMinPred = (!isO0 && fn.LabelCount > 0)
            ? (fn.LabelCount <= 128 ? stackalloc int[fn.LabelCount] : CompileScratch.Rent(ref scratch.LabelMinPred, fn.LabelCount).AsSpan(0, fn.LabelCount))
            : default;
        Span<int> labelMaxPred = (!isO0 && fn.LabelCount > 0)
            ? (fn.LabelCount <= 128 ? stackalloc int[fn.LabelCount] : CompileScratch.Rent(ref scratch.LabelMaxPred, fn.LabelCount).AsSpan(0, fn.LabelCount))
            : default;
        if (!labelMinPred.IsEmpty)
        {
            labelMinPred.Fill(int.MaxValue);
            labelMaxPred.Fill(-1);
        }

        Span<bool> isLoopHeader = (alignHotLoops && fn.LabelCount > 0)
            ? (fn.LabelCount <= 128 ? stackalloc bool[fn.LabelCount] : CompileScratch.Rent(ref scratch.IsLoopHeader, fn.LabelCount).AsSpan(0, fn.LabelCount))
            : default;
        if (!isLoopHeader.IsEmpty) isLoopHeader.Clear();

        List<(int HeaderPos, int BackEdgePos)>? backEdges = null;
        Span<int> loopDepth = (!isO0 && fn.LabelCount > 0 && instrs.Length > 0)
            ? (instrs.Length < 256 ? stackalloc int[instrs.Length + 1] : CompileScratch.Rent(ref scratch.LoopDepth, instrs.Length + 1).AsSpan(0, instrs.Length + 1))
            : default;
        if (!loopDepth.IsEmpty || !isLoopHeader.IsEmpty)
        {
            if (!loopDepth.IsEmpty) loopDepth.Clear();
            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op == IrOp.Jump)
                {
                    int lbl = ins.Src0;
                    if (!labelMinPred.IsEmpty && (uint)lbl < (uint)labelMinPred.Length)
                    {
                        if (i < labelMinPred[lbl]) labelMinPred[lbl] = i;
                        if (i > labelMaxPred[lbl]) labelMaxPred[lbl] = i;
                    }
                    int lp = labelPos[lbl];
                    if (lp >= 0 && lp <= i)
                    {
                        if (!loopDepth.IsEmpty) { loopDepth[lp]++; loopDepth[i + 1]--; }
                        if (!isLoopHeader.IsEmpty) isLoopHeader[lbl] = true;
                        if (!isO0) (backEdges ??= new List<(int, int)>(4)).Add((lp, i));
                    }
                }
                else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken)
                {
                    int lbl = ins.Src1;
                    if (!labelMinPred.IsEmpty && (uint)lbl < (uint)labelMinPred.Length)
                    {
                        if (i < labelMinPred[lbl]) labelMinPred[lbl] = i;
                        if (i > labelMaxPred[lbl]) labelMaxPred[lbl] = i;
                    }
                    int lp = labelPos[lbl];
                    if (lp >= 0 && lp <= i)
                    {
                        if (!loopDepth.IsEmpty) { loopDepth[lp]++; loopDepth[i + 1]--; }
                        if (!isLoopHeader.IsEmpty) isLoopHeader[lbl] = true;
                        if (!isO0) (backEdges ??= new List<(int, int)>(4)).Add((lp, i));
                    }
                }
                else if (ins.Op == IrOp.Switch)
                {
                    var tbl = fn.SwitchTables[ins.Aux];
                    int dlbl = tbl.DefaultLabel;
                    if (!labelMinPred.IsEmpty && (uint)dlbl < (uint)labelMinPred.Length)
                    {
                        if (i < labelMinPred[dlbl]) labelMinPred[dlbl] = i;
                        if (i > labelMaxPred[dlbl]) labelMaxPred[dlbl] = i;
                    }
                    int dlp = labelPos[dlbl];
                    if (dlp >= 0 && dlp <= i)
                    {
                        if (!loopDepth.IsEmpty) { loopDepth[dlp]++; loopDepth[i + 1]--; }
                        if (!isLoopHeader.IsEmpty) isLoopHeader[dlbl] = true;
                        if (!isO0) (backEdges ??= new List<(int, int)>(4)).Add((dlp, i));
                    }
                    for (int t = 0; t < tbl.TargetLabels.Length; t++)
                    {
                        int tlbl = tbl.TargetLabels[t];
                        if (!labelMinPred.IsEmpty && (uint)tlbl < (uint)labelMinPred.Length)
                        {
                            if (i < labelMinPred[tlbl]) labelMinPred[tlbl] = i;
                            if (i > labelMaxPred[tlbl]) labelMaxPred[tlbl] = i;
                        }
                        int tlp = labelPos[tlbl];
                        if (tlp >= 0 && tlp <= i)
                        {
                            if (!loopDepth.IsEmpty) { loopDepth[tlp]++; loopDepth[i + 1]--; }
                            if (!isLoopHeader.IsEmpty) isLoopHeader[tlbl] = true;
                            if (!isO0) (backEdges ??= new List<(int, int)>(4)).Add((tlp, i));
                        }
                    }
                }
            }

            if (!loopDepth.IsEmpty)
            {
                // Prefix-sum raw loop depth per instruction
                int accDepth = 0;
                bool anyLoop = false;
                for (int i = 0; i < instrs.Length; i++)
                {
                    accDepth += loopDepth[i];
                    loopDepth[i] = accDepth;
                    if (accDepth > 0) anyLoop = true;
                }

                // Discount cold loop-exiting blocks (bailouts/early returns/exit jumps that terminate out of the loop):
                // they execute at most at their target's loop depth, not at the enclosing loop's depth.
                if (anyLoop)
                {
                    int blockEffDepth = 0;
                    bool atBlockEnd = true;
                    for (int i = instrs.Length - 1; i >= 0; i--)
                    {
                        var op = instrs[i].Op;
                        if (atBlockEnd || op is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken or IrOp.Switch or IrOp.Return or IrOp.Trap or IrOp.TailCallLocal)
                        {
                            int raw = loopDepth[i];
                            if (raw > 0)
                            {
                                if (op is IrOp.Return or IrOp.Trap || (op == IrOp.TailCallLocal && instrs[i].Aux != fn.Id))
                                {
                                    blockEffDepth = 0;
                                }
                                else if (op == IrOp.Jump)
                                {
                                    int tPos = labelPos[instrs[i].Src0];
                                    int tDepth = tPos >= 0 ? loopDepth[tPos] : 0;
                                    blockEffDepth = tDepth < raw ? tDepth : raw;
                                }
                                else
                                {
                                    blockEffDepth = raw;
                                }
                            }
                            else
                            {
                                blockEffDepth = 0;
                            }
                            atBlockEnd = false;
                        }

                        loopDepth[i] = blockEffDepth;
                        if (op == IrOp.Label)
                            atBlockEnd = true;
                    }
                }
            }
        }

        Span<long> localWeights = localCount <= 64 ? stackalloc long[localCount] : CompileScratch.Rent(ref scratch.LocalWeights, localCount).AsSpan(0, localCount);
        localWeights.Clear();
        Span<long> valWeights = (isLinearScan && valCount > 0)
            ? (valCount <= 256 ? stackalloc long[valCount] : CompileScratch.Rent(ref scratch.ValWeights, valCount).AsSpan(0, valCount))
            : default;
        if (!valWeights.IsEmpty) valWeights.Clear();
        Span<long> bufWeights = stackalloc long[MaxCachedBuffers];
        Span<bool> bufNeedsPtr = stackalloc bool[MaxCachedBuffers];
        Span<bool> bufNeedsLen = stackalloc bool[MaxCachedBuffers];

        // --- Pass 0: Linear liveness / use-count / leaf & resource detection ---
        Span<int> defIndex = valCount <= 256 ? stackalloc int[valCount] : CompileScratch.Rent(ref scratch.DefIndex, valCount).AsSpan(0, valCount);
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

        Span<int> barrierPrefix = !isO0
            ? (instrs.Length < 256 ? stackalloc int[instrs.Length + 1] : CompileScratch.Rent(ref scratch.BarrierPrefix, instrs.Length + 1).AsSpan(0, instrs.Length + 1))
            : default;
        if (!barrierPrefix.IsEmpty) barrierPrefix[0] = 0;

        Span<int> callPrefix = isLinearScan
            ? (instrs.Length < 256 ? stackalloc int[instrs.Length + 1] : CompileScratch.Rent(ref scratch.CallPrefix, instrs.Length + 1).AsSpan(0, instrs.Length + 1))
            : default;
        if (!callPrefix.IsEmpty) callPrefix[0] = 0;

        for (int i = 0; i < instrs.Length; i++)
        {
            int curLoopDepth = !loopDepth.IsEmpty ? loopDepth[i] : 0;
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
                || (!isNullRefStore && ins.Op is IrOp.ObjStoreObj or IrOp.WindowStoreObj)
                || (!hasSse41 && ins.Op is IrOp.FloorF64 or IrOp.CeilF64 or IrOp.FloorF32 or IrOp.CeilF32);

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

            bool isCall = ins.Op == IrOp.CallLocal
                || isUnmanagedHelperCall
                || isBuiltInHelperCall
                || NativeMathTable.IsTranscendental(ins.Op)
                || (!hasFma && ins.Op is IrOp.FmaF64 or IrOp.FmaF32);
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
                case IrOp.CheckNotNull:
                case IrOp.ObjLoadTypeToken: case IrOp.CheckExactType: case IrOp.ProfileTypeToken:
                case IrOp.ObjLoadU8: case IrOp.ObjLoadU16: case IrOp.ObjLoadI32: case IrOp.ObjLoadI64:
                case IrOp.ObjLoadF32: case IrOp.ObjLoadF64: case IrOp.ObjLoadObj:
                case IrOp.WindowLoadU8: case IrOp.WindowLoadU16: case IrOp.WindowLoadI32: case IrOp.WindowLoadI64:
                case IrOp.WindowLoadF32: case IrOp.WindowLoadF64: case IrOp.WindowLoadObj:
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
        var bufLenInfo = fullBce && valCount > 0 ? CompileScratch.Rent(ref scratch.BufLenInfo, valCount) : Array.Empty<BufLenInfo>();
        var shlConstInfo = fullBce && valCount > 0 ? CompileScratch.Rent(ref scratch.ShlConstInfo, valCount) : Array.Empty<ShlConstInfo>();
        if (fullBce && valCount > 0)
        {
            bufLenInfo.AsSpan(0, valCount).Clear();
            shlConstInfo.AsSpan(0, valCount).Clear();
        }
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
                        if (TryDecodeBufBound(ci.Op, ci.Src0, ci.Src1, ins.Op == IrOp.BranchIfTrue, bufLenInfo.AsSpan(0, valCount),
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

        // --- Allocate Hot0 Buffer Cache (R14/R13), Pin Locals (reclaiming unused R13/R14/Rsi/Rdi/Rbp), Global LSRA, & Register Cache ---
        var localHomes = localCount == 0 ? Array.Empty<LocalHome>() : CompileScratch.Rent(ref scratch.LocalHomes, localCount);
        if (localCount > 0) localHomes.AsSpan(0, localCount).Clear();
        var bufPtrReg = (!isO0 && usesBuffers) ? new sbyte[MaxCachedBuffers] : Array.Empty<sbyte>();
        var bufLenReg = (!isO0 && usesBuffers) ? new sbyte[MaxCachedBuffers] : Array.Empty<sbyte>();
        bool anyCachedBuf = false;
        uint claimedGprMask = 0;
        uint claimedXmmMask = 0;
        X64Reg[] cacheGprs;
        X64Xmm[] cacheXmms;

        if (isO0)
        {
            for (int v = 0; v < valCount; v++)
            {
                int defIdx = defIndex[v];
                if (defIdx >= 0 && vals[v].RemainingUses > 0
                    && instrs[defIdx].Op is not (IrOp.Arg or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj))
                {
                    vals[v].MustHome = true;
                }
            }
            cacheGprs = Array.Empty<X64Reg>();
            cacheXmms = Array.Empty<X64Xmm>();
        }
        else
        {
            // Boost localWeights for hoisted/multi-use LoadLocals that can alias their pinned register directly
            // (e.g. LICM hoisting LoadLocal(locI) from an inner loop to an outer loop drops LoadLocal's def weight,
            // even though pinning locI eliminates every inner-loop reload of the loaded value).
            if (!valWeights.IsEmpty && localCount > 0 && valCount > 0)
            {
                for (int v = 0; v < valCount; v++)
                {
                    int defIdx = defIndex[v];
                    if (defIdx < 0 || vals[v].RemainingUses == 0 || lastUseIndex[v] <= defIdx)
                        continue;
                    ref readonly var defIns = ref instrs[defIdx];
                    if (defIns.Op != IrOp.LoadLocal)
                        continue;
                    long defW = loopDepth.Length > 0 ? (1L << Math.Min(loopDepth[defIdx] * 3, 21)) : 1L;
                    if (valWeights[v] > defW * 2
                        && CanAliasPinnedLocal(instrs, backEdges, labelMinPred, labelMaxPred, defIdx, defIns.Src0, lastUseIndex[v]))
                    {
                        localWeights[defIns.Src0] += valWeights[v] - defW;
                    }
                }
            }

            // Determine MustHome values (strictly crossing an intermediate barrier between defIdx and lastUseIndex)
            // BEFORE hot0/localHomes so we can accurately size intra-block cacheGprs and reserve registers for hot LSRA values.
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

            // Bound peak live intra-block cache GPR pressure (MustHome & Arg are already excluded).
            int maxLiveGprs = 0;
            int curLiveGprs = 0;
            Span<bool> isTrackedLive = valCount <= 256 ? stackalloc bool[valCount] : CompileScratch.Rent(ref scratch.IsTrackedLive, valCount).AsSpan(0, valCount);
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
                    case IrOp.CheckNotNull:
                    case IrOp.ObjLoadTypeToken: case IrOp.CheckExactType: case IrOp.ProfileTypeToken:
                    case IrOp.ObjLoadU8: case IrOp.ObjLoadU16: case IrOp.ObjLoadI32: case IrOp.ObjLoadI64:
                    case IrOp.ObjLoadF32: case IrOp.ObjLoadF64: case IrOp.ObjLoadObj:
                    case IrOp.WindowLoadU8: case IrOp.WindowLoadU16: case IrOp.WindowLoadI32: case IrOp.WindowLoadI64:
                    case IrOp.WindowLoadF32: case IrOp.WindowLoadF64: case IrOp.WindowLoadObj:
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

            // Under LSRA, record the top two non-LoadLocal MustHome/hot-Arg GPR weights so lower-weight locals
            // and cold prologue-only buffers do not starve strictly hotter cross-block/loop-carried SSA values.
            long topLsraW0 = 0, topLsraW1 = 0;
            if (isLinearScan && valCount > 0)
            {
                for (int v = 0; v < valCount; v++)
                {
                    int defIdx = defIndex[v];
                    if (defIdx < 0 || lastUseIndex[v] <= defIdx) continue;
                    var defOp = instrs[defIdx].Op;
                    if (defOp == IrOp.LoadLocal) continue;
                    bool isHotArg = defOp == IrOp.Arg && valWeights[v] >= 8;
                    if (!vals[v].MustHome && !isHotArg) continue;
                    if (fn.ValueTypes[v] is IrType.F64 or IrType.F32) continue;

                    long w = valWeights[v];
                    if (w > topLsraW0) { topLsraW1 = topLsraW0; topLsraW0 = w; }
                    else if (w > topLsraW1) { topLsraW1 = w; }
                }
            }

            int cacheReserve = Math.Min(maxLiveGprs, 2);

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
                    // Let hot0 compete by weight against GPR locals and top LSRA values so cold prologue/epilogue-only
                    // buffers (e.g. OSR register-file loads/stores outside a hot nested loop) yield R14/R13 to loop locals.
                    int poolForHot0 = isLeafFn
                        ? ((omitFp ? 9 : 8) - cacheReserve)
                        : ((isWindows ? 6 : 4) + (omitFp ? 1 : 0));
                    int hotterCompetitors = 0;
                    for (int l = 0; l < localCount; l++)
                    {
                        if (fn.Locals[l] is IrType.I32 or IrType.I64 or IrType.ObjPtr && localWeights[l] > w0)
                            hotterCompetitors++;
                    }
                    if (isLinearScan)
                    {
                        if (topLsraW0 > w0) hotterCompetitors++;
                        if (topLsraW1 > w0) hotterCompetitors++;
                    }

                    int hot0Budget = Math.Max(0, poolForHot0 - hotterCompetitors);
                    if (bufNeedsPtr[hot0] && hot0Budget > 0)
                    {
                        bufPtrReg[hot0] = (sbyte)X64Reg.R14;
                        claimedGprMask |= 1u << (int)X64Reg.R14;
                        anyCachedBuf = true;
                        hot0Budget--;
                    }
                    if (bufNeedsLen[hot0] && hot0Budget > 0)
                    {
                        bufLenReg[hot0] = (sbyte)X64Reg.R13;
                        claimedGprMask |= 1u << (int)X64Reg.R13;
                        anyCachedBuf = true;
                        hot0Budget--;
                    }
                }
            }

            // Build unified cache-eligible GPR pool (volatiles first to avoid callee-saved pushes on low-pressure functions,
            // then callee-saved including unclaimed R13/R14 and Rbp when frame pointer is omitted).
            Span<X64Reg> cachePoolBuf = stackalloc X64Reg[9];
            int cachePoolCount = 0;
            cachePoolBuf[cachePoolCount++] = X64Reg.R8;
            cachePoolBuf[cachePoolCount++] = X64Reg.R9;
            if (!isWindows)
            {
                cachePoolBuf[cachePoolCount++] = X64Reg.Rsi;
                cachePoolBuf[cachePoolCount++] = X64Reg.Rdi;
            }
            cachePoolBuf[cachePoolCount++] = X64Reg.Rbx;
            cachePoolBuf[cachePoolCount++] = X64Reg.R15;
            if (isWindows)
            {
                cachePoolBuf[cachePoolCount++] = X64Reg.Rsi;
                cachePoolBuf[cachePoolCount++] = X64Reg.Rdi;
            }
            if ((claimedGprMask & (1u << (int)X64Reg.R13)) == 0) cachePoolBuf[cachePoolCount++] = X64Reg.R13;
            if ((claimedGprMask & (1u << (int)X64Reg.R14)) == 0) cachePoolBuf[cachePoolCount++] = X64Reg.R14;
            if (omitFp) cachePoolBuf[cachePoolCount++] = X64Reg.Rbp;
            ReadOnlySpan<X64Reg> cachePool = cachePoolBuf.Slice(0, cachePoolCount);

            // Build dynamic pinned GPR pool: volatile regs first in leaf functions, then callee-saved including unclaimed R13/R14/Rbp (and Win64 Rsi/Rdi).
            Span<X64Reg> pinGprPoolBuf = stackalloc X64Reg[9];
            int pinGprCount = 0;
            if (isLeafFn)
            {
                pinGprPoolBuf[pinGprCount++] = X64Reg.R8;
                pinGprPoolBuf[pinGprCount++] = X64Reg.R9;
                if (!isWindows)
                {
                    pinGprPoolBuf[pinGprCount++] = X64Reg.Rsi;
                    pinGprPoolBuf[pinGprCount++] = X64Reg.Rdi;
                }
            }
            pinGprPoolBuf[pinGprCount++] = X64Reg.Rbx;
            pinGprPoolBuf[pinGprCount++] = X64Reg.R15;
            if ((claimedGprMask & (1u << (int)X64Reg.R13)) == 0) pinGprPoolBuf[pinGprCount++] = X64Reg.R13;
            if ((claimedGprMask & (1u << (int)X64Reg.R14)) == 0) pinGprPoolBuf[pinGprCount++] = X64Reg.R14;
            if (omitFp) pinGprPoolBuf[pinGprCount++] = X64Reg.Rbp;
            if (isWindows)
            {
                pinGprPoolBuf[pinGprCount++] = X64Reg.Rsi;
                pinGprPoolBuf[pinGprCount++] = X64Reg.Rdi;
            }
            ReadOnlySpan<X64Reg> pinGprPool = pinGprPoolBuf.Slice(0, pinGprCount);

            ReadOnlySpan<X64Xmm> pinXmmPool = isLeafFn
                ? (isWindows
                    ? [X64Xmm.Xmm4, X64Xmm.Xmm5, X64Xmm.Xmm6, X64Xmm.Xmm7, X64Xmm.Xmm8, X64Xmm.Xmm9]
                    : [X64Xmm.Xmm8, X64Xmm.Xmm9, X64Xmm.Xmm10, X64Xmm.Xmm11, X64Xmm.Xmm12, X64Xmm.Xmm13, X64Xmm.Xmm14, X64Xmm.Xmm15])
                : (isWindows
                    ? [X64Xmm.Xmm6, X64Xmm.Xmm7, X64Xmm.Xmm8, X64Xmm.Xmm9]
                    : []);

            int pinnedGprUsed = 0;
            int pinnedXmmUsed = 0;
            int unclaimedCachePool = cachePoolCount;

            if (localCount > 0)
            {
                Span<int> locOrder = localCount <= 64 ? stackalloc int[localCount] : CompileScratch.Rent(ref scratch.LocOrder, localCount).AsSpan(0, localCount);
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
                        localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack };
                        continue;
                    }

                    var lt = fn.Locals[loc];
                    if (lt is IrType.I32 or IrType.I64 or IrType.ObjPtr && pinnedGprUsed < pinGprPool.Length)
                    {
                        int lsraReserve = isLinearScan
                            ? ((topLsraW0 > weight ? 1 : 0) + (topLsraW1 > weight ? 1 : 0))
                            : 0;
                        var reg = pinGprPool[pinnedGprUsed];
                        bool isCalleeSavedGpr = isWindows
                            ? (reg is not (X64Reg.R8 or X64Reg.R9))
                            : (reg is not (X64Reg.R8 or X64Reg.R9 or X64Reg.Rsi or X64Reg.Rdi));

                        // Reserve cacheReserve (+ hotter LSRA slots) in cachePool so local pinning never starves
                        // intra-block cacheGprs or hotter cross-block values, and avoid pushing callee-saved regs for cold locals.
                        if (unclaimedCachePool <= cacheReserve + lsraReserve || (isCalleeSavedGpr && weight < 3))
                        {
                            localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack };
                        }
                        else
                        {
                            pinnedGprUsed++;
                            localHomes[loc] = new LocalHome { Kind = LocalHomeKind.PinnedGpr, Reg = (byte)reg };
                            claimedGprMask |= 1u << (int)reg;
                            unclaimedCachePool--;
                        }
                    }
                    else if (lt is IrType.F64 or IrType.F32 && pinnedXmmUsed < pinXmmPool.Length)
                    {
                        var reg = pinXmmPool[pinnedXmmUsed];
                        // On Windows x64, Xmm6..Xmm9 require a 16-byte save/restore, so only pin hot locals (weight >= 4).
                        if (isWindows && (int)reg >= 6 && weight < 4)
                        {
                            localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack };
                        }
                        else
                        {
                            pinnedXmmUsed++;
                            localHomes[loc] = new LocalHome { Kind = LocalHomeKind.PinnedXmm, Reg = (byte)reg };
                            claimedXmmMask |= 1u << (int)reg;
                        }
                    }
                    else
                    {
                        localHomes[loc] = new LocalHome { Kind = LocalHomeKind.Stack };
                    }
                }
            }

            // Precompute pinned-local aliasing BEFORE LSRA so:
            // (1) LoadLocal of a pinned local across bailouts/read-only loops aliases its pinned register directly
            //     (clearing MustHome so it uses zero stack slots and zero extra LSRA registers), and
            // (2) Multi-use values immediately followed by StoreLocal to a pinned local can target that pinned register directly.
            if (localCount > 0 && valCount > 0)
            {
                for (int v = 0; v < valCount; v++)
                {
                    int defIdx = defIndex[v];
                    if (defIdx < 0 || vals[v].RemainingUses == 0 || lastUseIndex[v] <= defIdx)
                        continue;

                    ref readonly var defIns = ref instrs[defIdx];
                    if (defIns.Op == IrOp.LoadLocal)
                    {
                        int loc = defIns.Src0;
                        if (localHomes[loc].Kind is LocalHomeKind.PinnedGpr or LocalHomeKind.PinnedXmm
                            && CanAliasPinnedLocal(instrs, backEdges, labelMinPred, labelMaxPred, defIdx, loc, lastUseIndex[v]))
                        {
                            vals[v].CanAliasPinned = true;
                            vals[v].MustHome = false;
                        }
                    }
                    else if (vals[v].RemainingUses > 1 && !vals[v].MustHome
                        && defIdx + 1 < instrs.Length
                        && instrs[defIdx + 1].Op == IrOp.StoreLocal
                        && instrs[defIdx + 1].Src1 == v)
                    {
                        int loc = instrs[defIdx + 1].Src0;
                        if (localHomes[loc].Kind is LocalHomeKind.PinnedGpr or LocalHomeKind.PinnedXmm
                            && CanAliasPinnedLocal(instrs, backEdges, labelMinPred, labelMaxPred, defIdx + 1, loc, lastUseIndex[v]))
                        {
                            vals[v].CanAliasPinned = true;
                        }
                    }
                }
            }

            // Reserve hot1 buffer cache BEFORE LSRA so hot buffer bases/lengths stay pinned in registers.
            if (usesBuffers && hot1 >= 0)
            {
                int unclaimedForHot1 = 0;
                for (int r = 0; r < cachePool.Length; r++)
                {
                    if ((claimedGprMask & (1u << (int)cachePool[r])) == 0)
                        unclaimedForHot1++;
                }

                ReadOnlySpan<X64Reg> bufSparePool = isLeafFn
                    ? (isWindows
                        ? [X64Reg.R8, X64Reg.R9, X64Reg.Rbx, X64Reg.R15, X64Reg.Rsi, X64Reg.Rdi]
                        : [X64Reg.R8, X64Reg.R9, X64Reg.Rsi, X64Reg.Rdi, X64Reg.Rbx, X64Reg.R15])
                    : (isWindows
                        ? [X64Reg.Rbx, X64Reg.R15, X64Reg.Rsi, X64Reg.Rdi]
                        : [X64Reg.Rbx, X64Reg.R15]);

                long w1Hot = bufWeights[hot1];
                int lsraReserveForHot1 = isLinearScan
                    ? ((topLsraW0 > w1Hot ? 1 : 0) + (topLsraW1 > w1Hot ? 1 : 0))
                    : 0;
                int minCacheGprs = cacheReserve + lsraReserveForHot1;
                if (bufNeedsPtr[hot1] && unclaimedForHot1 - 1 >= minCacheGprs)
                {
                    for (int r = 0; r < bufSparePool.Length; r++)
                    {
                        var reg = bufSparePool[r];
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
                    for (int r = 0; r < bufSparePool.Length; r++)
                    {
                        var reg = bufSparePool[r];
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
                int xmmCandCount = 0;
                for (int v = 0; v < valCount; v++)
                {
                    int defIdx = defIndex[v];
                    if (defIdx < 0 || lastUseIndex[v] <= defIdx) continue;
                    bool isHotArg = instrs[defIdx].Op == IrOp.Arg && valWeights[v] >= 8;
                    if (!vals[v].MustHome && !isHotArg) continue;
                    if (fn.ValueTypes[v] is IrType.F64 or IrType.F32) xmmCandCount++;
                    else gprCandCount++;
                }

                if (gprCandCount > 0 || xmmCandCount > 0)
                {
                    // Reserve up to min(maxLiveGprs, 2) unclaimed registers from cachePool (volatiles first) for intra-block cache.
                    uint reservedCacheGprMask = 0;
                    int reserveTarget = cacheReserve;
                    int reservedCount = 0;
                    for (int r = 0; r < cachePool.Length && reservedCount < reserveTarget; r++)
                    {
                        uint bit = 1u << (int)cachePool[r];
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
                        Span<byte> volGpr = stackalloc byte[4];
                        int volGprCount = 0;
                        if ((blockedGprMask & (1u << (int)X64Reg.R8)) == 0) volGpr[volGprCount++] = (byte)X64Reg.R8;
                        if ((blockedGprMask & (1u << (int)X64Reg.R9)) == 0) volGpr[volGprCount++] = (byte)X64Reg.R9;
                        if (!isWindows)
                        {
                            if ((blockedGprMask & (1u << (int)X64Reg.Rsi)) == 0) volGpr[volGprCount++] = (byte)X64Reg.Rsi;
                            if ((blockedGprMask & (1u << (int)X64Reg.Rdi)) == 0) volGpr[volGprCount++] = (byte)X64Reg.Rdi;
                        }

                        Span<byte> csGpr = stackalloc byte[7];
                        int csGprCount = 0;
                        if ((blockedGprMask & (1u << (int)X64Reg.Rbx)) == 0) csGpr[csGprCount++] = (byte)X64Reg.Rbx;
                        if ((blockedGprMask & (1u << (int)X64Reg.R15)) == 0) csGpr[csGprCount++] = (byte)X64Reg.R15;
                        if ((blockedGprMask & (1u << (int)X64Reg.R13)) == 0) csGpr[csGprCount++] = (byte)X64Reg.R13;
                        if ((blockedGprMask & (1u << (int)X64Reg.R14)) == 0) csGpr[csGprCount++] = (byte)X64Reg.R14;
                        if (omitFp && (blockedGprMask & (1u << (int)X64Reg.Rbp)) == 0) csGpr[csGprCount++] = (byte)X64Reg.Rbp;
                        if (isWindows)
                        {
                            if ((blockedGprMask & (1u << (int)X64Reg.Rsi)) == 0) csGpr[csGprCount++] = (byte)X64Reg.Rsi;
                            if ((blockedGprMask & (1u << (int)X64Reg.Rdi)) == 0) csGpr[csGprCount++] = (byte)X64Reg.Rdi;
                        }

                        if (volGprCount > 0 || csGprCount > 0)
                        {
                            Span<LiveInterval> gprIntervals = gprCandCount <= 64 ? stackalloc LiveInterval[gprCandCount] : CompileScratch.Rent(ref scratch.GprIntervals, gprCandCount).AsSpan(0, gprCandCount);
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
                            RunLinearScan(gprIntervals.Slice(0, gi), volGpr.Slice(0, volGprCount), csGpr.Slice(0, csGprCount), minCalleeSaveWeight: 2, vals, ref claimedGprMask);
                        }
                    }

                    if (xmmCandCount > 0)
                    {
                        Span<byte> volXmm = stackalloc byte[8];
                        int volXmmCount = 0;
                        Span<byte> csXmm = stackalloc byte[4];
                        int csXmmCount = 0;

                        if (isWindows)
                        {
                            if ((claimedXmmMask & (1u << (int)X64Xmm.Xmm4)) == 0) volXmm[volXmmCount++] = (byte)X64Xmm.Xmm4;
                            if ((claimedXmmMask & (1u << (int)X64Xmm.Xmm5)) == 0) volXmm[volXmmCount++] = (byte)X64Xmm.Xmm5;
                            for (int r = 6; r <= 9; r++)
                            {
                                if ((claimedXmmMask & (1u << r)) == 0) csXmm[csXmmCount++] = (byte)r;
                            }
                        }
                        else
                        {
                            for (int r = 8; r <= 15; r++)
                            {
                                if ((claimedXmmMask & (1u << r)) == 0) volXmm[volXmmCount++] = (byte)r;
                            }
                        }

                        if (volXmmCount > 0 || csXmmCount > 0)
                        {
                            Span<LiveInterval> xmmIntervals = xmmCandCount <= 64 ? stackalloc LiveInterval[xmmCandCount] : CompileScratch.Rent(ref scratch.XmmIntervals, xmmCandCount).AsSpan(0, xmmCandCount);
                            int xi = 0;
                            for (int v = 0; v < valCount; v++)
                            {
                                int defIdx = defIndex[v];
                                if (defIdx < 0 || lastUseIndex[v] <= defIdx) continue;
                                bool isHotArg = instrs[defIdx].Op == IrOp.Arg && valWeights[v] >= 8;
                                if (!vals[v].MustHome && !isHotArg) continue;
                                if (fn.ValueTypes[v] is not (IrType.F64 or IrType.F32)) continue;

                                int extEnd = ExtendEndForLoops(defIdx, lastUseIndex[v]);
                                bool crossesCall = callPrefix[extEnd] != callPrefix[defIdx + 1];
                                xmmIntervals[xi++] = new LiveInterval
                                {
                                    ValId = v,
                                    Start = defIdx,
                                    End = extEnd,
                                    Weight = valWeights[v],
                                    CrossesCall = crossesCall,
                                    AssignedReg = -1,
                                };
                            }
                            RunLinearScan(xmmIntervals.Slice(0, xi), volXmm.Slice(0, volXmmCount), csXmm.Slice(0, csXmmCount), minCalleeSaveWeight: 4, vals, ref claimedXmmMask);
                        }
                    }
                }
            }

            int unclaimedAllocGprs = 0;
            for (int r = 0; r < cachePool.Length; r++)
            {
                if ((claimedGprMask & (1u << (int)cachePool[r])) == 0)
                    unclaimedAllocGprs++;
            }

            int availGprCount = Math.Min(unclaimedAllocGprs, maxLiveGprs);
            if (availGprCount == 0)
            {
                cacheGprs = Array.Empty<X64Reg>();
            }
            else if (!isWindows && availGprCount == AllAllocatableGprs.Length && unclaimedAllocGprs == cachePool.Length && cachePool.Length == AllAllocatableGprs.Length)
            {
                cacheGprs = AllAllocatableGprs;
            }
            else
            {
                cacheGprs = new X64Reg[availGprCount];
                int cgIdx = 0;
                for (int r = 0; r < cachePool.Length && cgIdx < availGprCount; r++)
                {
                    if ((claimedGprMask & (1u << (int)cachePool[r])) == 0)
                        cacheGprs[cgIdx++] = cachePool[r];
                }
            }

            var allXmms = isWindows ? WinAllocatableXmms : SysVAllocatableXmms;
            int claimedFromCacheXmms = 0;
            if (claimedXmmMask != 0)
            {
                for (int r = 0; r < allXmms.Length; r++)
                {
                    if ((claimedXmmMask & (1u << (int)allXmms[r])) != 0)
                        claimedFromCacheXmms++;
                }
            }

            if (claimedFromCacheXmms == 0)
            {
                cacheXmms = allXmms;
            }
            else
            {
                cacheXmms = new X64Xmm[allXmms.Length - claimedFromCacheXmms];
                int cxIdx = 0;
                for (int r = 0; r < allXmms.Length; r++)
                {
                    if ((claimedXmmMask & (1u << (int)allXmms[r])) == 0)
                        cacheXmms[cxIdx++] = allXmms[r];
                }
            }
        }

        // Determine exact callee-saved GPRs and Win64 callee-saved XMMs touched by this function
        uint usedGprMask = claimedGprMask;
        for (int r = 0; r < cacheGprs.Length; r++)
            usedGprMask |= 1u << (int)cacheGprs[r];

        bool saveRbp = omitFp && (usedGprMask & (1u << (int)X64Reg.Rbp)) != 0;
        bool saveRbx = (usedGprMask & (1u << (int)X64Reg.Rbx)) != 0;
        bool saveR13 = (usedGprMask & (1u << (int)X64Reg.R13)) != 0;
        bool saveR14 = (usedGprMask & (1u << (int)X64Reg.R14)) != 0;
        bool saveR15 = (usedGprMask & (1u << (int)X64Reg.R15)) != 0;
        bool saveRsi = isWindows && (usedGprMask & (1u << (int)X64Reg.Rsi)) != 0;
        bool saveRdi = isWindows && (usedGprMask & (1u << (int)X64Reg.Rdi)) != 0;
        uint savedWinXmmMask = isWindows ? (claimedXmmMask & 0x3C0u) : 0u; // Xmm6..Xmm9

        int savedCount = 1 // R12 (RegCtx)
            + (saveRbp ? 1 : 0)
            + (saveRbx ? 1 : 0)
            + (saveR13 ? 1 : 0)
            + (saveR14 ? 1 : 0)
            + (saveR15 ? 1 : 0)
            + (saveRsi ? 1 : 0)
            + (saveRdi ? 1 : 0);
        int savedRegsBytes = savedCount * 8;

        int paramCount = fn.Signature.Parameters.Length;
        int paramSlots = argUsedMask == 0 ? 0 : paramCount;
        bool needsCallScratch = !isLeafFn || hasSelfTailCall || hasCrossTailCall;
        int outgoingAreaBytes = !needsCallScratch ? 0 : (maxCallArgs > 4 ? 96 : 64);

        int argsBaseDisp;
        int[]? winXmmSaveDisp = null;
        int usedSlotsBytes;
        if (omitFp)
        {
            // Place hot locals, MustHome spills, and args near [rsp + outgoingAreaBytes] so the hottest slots
            // stay inside x86-64's compact disp8 range ([rsp + 0..127]) instead of disp32.
            int nextPosDisp = outgoingAreaBytes;

            for (int loc = 0; loc < localCount; loc++)
            {
                if (localHomes[loc].Kind == LocalHomeKind.Stack && localWeights[loc] > 0)
                {
                    localHomes[loc].StackDisp = nextPosDisp;
                    nextPosDisp += 8;
                }
            }

            for (int v = 0; v < valCount; v++)
            {
                if (vals[v].MustHome && vals[v].GlobalRegPlusOne == 0)
                {
                    vals[v].StackDisp = nextPosDisp;
                    nextPosDisp += 8;
                }
            }

            argsBaseDisp = paramSlots > 0 ? nextPosDisp + (paramSlots - 1) * 8 : nextPosDisp;
            nextPosDisp += paramSlots * 8;

            if (savedWinXmmMask != 0)
            {
                winXmmSaveDisp = new int[4];
                for (int r = 6; r <= 9; r++)
                {
                    if ((savedWinXmmMask & (1u << r)) != 0)
                    {
                        winXmmSaveDisp[r - 6] = nextPosDisp;
                        nextPosDisp += 16;
                    }
                }
            }

            if (!isO0)
            {
                for (int v = 0; v < valCount; v++)
                {
                    int defIdx = defIndex[v];
                    if (!vals[v].MustHome && vals[v].GlobalRegPlusOne == 0 && vals[v].RemainingUses > 0
                        && !(vals[v].CanAliasPinned && defIdx >= 0 && instrs[defIdx].Op == IrOp.LoadLocal)
                        && (defIdx < 0 || instrs[defIdx].Op is not (IrOp.Arg or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)))
                    {
                        vals[v].StackDisp = nextPosDisp;
                        nextPosDisp += 8;
                    }
                }
            }

            usedSlotsBytes = nextPosDisp - outgoingAreaBytes;
        }
        else
        {
            argsBaseDisp = -(savedRegsBytes + 8);
            int nextSlotDisp = argsBaseDisp - paramSlots * 8;

            if (savedWinXmmMask != 0)
            {
                winXmmSaveDisp = new int[4];
                for (int r = 6; r <= 9; r++)
                {
                    if ((savedWinXmmMask & (1u << r)) != 0)
                    {
                        winXmmSaveDisp[r - 6] = nextSlotDisp - 8;
                        nextSlotDisp -= 16;
                    }
                }
            }

            for (int loc = 0; loc < localCount; loc++)
            {
                if (localHomes[loc].Kind == LocalHomeKind.Stack && localWeights[loc] > 0)
                {
                    localHomes[loc].StackDisp = nextSlotDisp;
                    nextSlotDisp -= 8;
                }
            }

            for (int v = 0; v < valCount; v++)
            {
                if (vals[v].MustHome && vals[v].GlobalRegPlusOne == 0)
                {
                    vals[v].StackDisp = nextSlotDisp;
                    nextSlotDisp -= 8;
                }
            }

            if (!isO0)
            {
                for (int v = 0; v < valCount; v++)
                {
                    int defIdx = defIndex[v];
                    if (!vals[v].MustHome && vals[v].GlobalRegPlusOne == 0 && vals[v].RemainingUses > 0
                        && !(vals[v].CanAliasPinned && defIdx >= 0 && instrs[defIdx].Op == IrOp.LoadLocal)
                        && (defIdx < 0 || instrs[defIdx].Op is not (IrOp.Arg or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)))
                    {
                        vals[v].StackDisp = nextSlotDisp;
                        nextSlotDisp -= 8;
                    }
                }
            }

            usedSlotsBytes = argsBaseDisp - nextSlotDisp;
        }

        int frameAnchorBytes = omitFp ? 8 : 0; // 8-byte return address when RBP is not pushed as frame anchor
        int subRsp;
        if (!needsCallScratch && usedSlotsBytes == 0)
        {
            subRsp = 0;
        }
        else
        {
            int totalAligned = (frameAnchorBytes + savedRegsBytes + usedSlotsBytes + outgoingAreaBytes + 15) & ~15;
            subRsp = totalAligned - frameAnchorBytes - savedRegsBytes;
        }

        X64Reg frameBase = omitFp ? X64Reg.Rsp : X64Reg.Rbp;
        int winArg3Disp = omitFp ? (subRsp + savedRegsBytes + 40) : 48;

        // Labels & lazy constant/switch pools
        var irLabels = fn.LabelCount == 0 ? Array.Empty<int>() : CompileScratch.Rent(ref scratch.IrLabels, fn.LabelCount);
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

        Dictionary<long, int>? f64ConstLabels = null;
        List<(long Bits, int LabelId)>? pendingF64Consts = null;
        List<(int Bits, int LabelId)>? pendingF32Consts = null;
        int absMaskLabel = -1;
        int negMaskLabel = -1;
        int absMaskF32Label = -1;
        int negMaskF32Label = -1;

        int GetF64ConstLabel(long bits)
        {
            if (pendingF64Consts is not null)
            {
                if (f64ConstLabels is not null)
                {
                    if (f64ConstLabels.TryGetValue(bits, out int existing))
                        return existing;
                }
                else
                {
                    for (int k = 0; k < pendingF64Consts.Count; k++)
                    {
                        if (pendingF64Consts[k].Bits == bits)
                            return pendingF64Consts[k].LabelId;
                    }
                }
            }

            int lbl = asm.CreateLabel();
            pendingF64Consts ??= new List<(long, int)>(8);
            pendingF64Consts.Add((bits, lbl));
            if (f64ConstLabels is not null)
            {
                f64ConstLabels[bits] = lbl;
            }
            else if (pendingF64Consts.Count > 16)
            {
                f64ConstLabels = new Dictionary<long, int>(32);
                for (int k = 0; k < pendingF64Consts.Count; k++)
                    f64ConstLabels[pendingF64Consts[k].Bits] = pendingF64Consts[k].LabelId;
            }
            return lbl;
        }

        int GetF32ConstLabel(int bits)
        {
            if (pendingF32Consts is not null)
            {
                for (int k = 0; k < pendingF32Consts.Count; k++)
                {
                    if (pendingF32Consts[k].Bits == bits)
                        return pendingF32Consts[k].LabelId;
                }
            }

            int lbl = asm.CreateLabel();
            pendingF32Consts ??= new List<(int, int)>(8);
            pendingF32Consts.Add((bits, lbl));
            return lbl;
        }

        var gprOwner = cacheGprs.Length == 0 ? Array.Empty<int>() : new int[cacheGprs.Length];
        var xmmOwner = cacheXmms.Length == 0 ? Array.Empty<int>() : new int[cacheXmms.Length];
        if (gprOwner.Length > 0) Array.Fill(gprOwner, -1);
        if (xmmOwner.Length > 0) Array.Fill(xmmOwner, -1);

        List<(int TableLabel, int[] TargetIrLabels)>? pendingSwitchTables = null;

        // --- Prologue ---
        if (!omitFp)
        {
            asm.Push(X64Reg.Rbp);
            asm.Mov64(X64Reg.Rbp, X64Reg.Rsp);
        }
        else if (saveRbp)
        {
            asm.Push(X64Reg.Rbp);
        }
        if (saveRbx) asm.Push(X64Reg.Rbx);
        asm.Push(X64Reg.R12);
        if (saveR13) asm.Push(X64Reg.R13);
        if (saveR14) asm.Push(X64Reg.R14);
        if (saveR15) asm.Push(X64Reg.R15);
        if (saveRsi) asm.Push(X64Reg.Rsi);
        if (saveRdi) asm.Push(X64Reg.Rdi);
        if (subRsp > 0)
            asm.SubRsp(subRsp, isWindows);

        if (savedWinXmmMask != 0)
        {
            for (int r = 6; r <= 9; r++)
            {
                if ((savedWinXmmMask & (1u << r)) != 0)
                    asm.MovupsStore(frameBase, winXmmSaveDisp![r - 6], (X64Xmm)r);
            }
        }

        if (isWindows)
        {
            asm.Mov64(RegCtx, X64Reg.Rcx);
            if ((argUsedMask & 1u) != 0) asm.MovStore64(frameBase, argsBaseDisp, X64Reg.Rdx);
            if ((argUsedMask & 2u) != 0) asm.MovStore64(frameBase, argsBaseDisp - 8, X64Reg.R8);
            if ((argUsedMask & 4u) != 0) asm.MovStore64(frameBase, argsBaseDisp - 16, X64Reg.R9);
            if ((argUsedMask & 8u) != 0) { asm.MovLoad64(Tmp0, frameBase, winArg3Disp); asm.MovStore64(frameBase, argsBaseDisp - 24, Tmp0); }
        }
        else
        {
            asm.Mov64(RegCtx, X64Reg.Rdi);
            if ((argUsedMask & 1u) != 0) asm.MovStore64(frameBase, argsBaseDisp, X64Reg.Rsi);
            if ((argUsedMask & 2u) != 0) asm.MovStore64(frameBase, argsBaseDisp - 8, X64Reg.Rdx);
            if ((argUsedMask & 4u) != 0) asm.MovStore64(frameBase, argsBaseDisp - 16, X64Reg.Rcx);
            if ((argUsedMask & 8u) != 0) asm.MovStore64(frameBase, argsBaseDisp - 24, X64Reg.R8);
        }

        if (tierCounterAddress != 0)
        {
            asm.MovImm64(Tmp0, tierCounterAddress);
            asm.SubMem64Imm(Tmp0, 0, 1);
        }

        if ((argUsedMask & 0xF0u) != 0)
        {
            for (int a = 4; a < paramCount && a < 8; a++)
            {
                if ((argUsedMask & (1u << a)) != 0)
                {
                    asm.MovLoad64(Tmp0, RegCtx, NativeExecContext.OffsetExtraArgs + (a - 4) * 8);
                    asm.MovStore64(frameBase, argsBaseDisp - a * 8, Tmp0);
                }
            }
        }

        if (anyCachedBuf)
        {
            int lblBufCacheDone = asm.CreateLabel();
            asm.MovLoad64(Tmp4, RegCtx, NativeExecContext.OffsetBuffers);
            for (int b = 0; b < MaxCachedBuffers; b++)
            {
                if (bufPtrReg[b] < 0 && bufLenReg[b] < 0)
                    continue;
                asm.CmpMem32Imm(RegCtx, NativeExecContext.OffsetBufferCount, b);
                asm.Jcc(X64Cond.BE, lblBufCacheDone);
                int descOff = b * NativeBufferDescriptor.StructSize;
                if (bufPtrReg[b] >= 0)
                    asm.MovLoad64((X64Reg)bufPtrReg[b], Tmp4, descOff + NativeBufferDescriptor.OffsetPtr);
                if (bufLenReg[b] >= 0)
                    asm.MovLoad32((X64Reg)bufLenReg[b], Tmp4, descOff + NativeBufferDescriptor.OffsetByteLength);
            }
            asm.BindLabel(lblBufCacheDone);
        }

        // Recursion depth check (only needed if this function calls or can be called via CallLocal/TailCallLocal)
        if (needsRecursionGuard)
        {
            asm.MovLoad32(Tmp0, RegCtx, NativeExecContext.OffsetRecursionDepth);
            asm.MovLoad32(Tmp1, RegCtx, NativeExecContext.OffsetMaxRecursionDepth);
            asm.Cmp32(Tmp0, Tmp1);
            asm.Jcc(X64Cond.GE, lblTrapStackOverflow);
            asm.AddImm32(Tmp0, 1);
            asm.MovStore32(RegCtx, NativeExecContext.OffsetRecursionDepth, Tmp0);
        }

        if (hasSelfTailCall)
        {
            if (alignHotLoops) asm.Align(16);
            asm.BindLabel(lblSelfTailEntry);
        }

        // Zero-initialize locals that are not unconditionally overwritten in the entry block before any read
        bool zeroedTmp0 = false;
        for (int loc = 0; loc < localCount; loc++)
        {
            if (localWeights[loc] == 0)
                continue;
            if ((uint)loc < 64 && (localInitBeforeRead & (1UL << loc)) != 0)
                continue;

            ref readonly var lh = ref localHomes[loc];
            if (lh.Kind == LocalHomeKind.PinnedGpr)
                asm.Xor32((X64Reg)lh.Reg, (X64Reg)lh.Reg);
            else if (lh.Kind == LocalHomeKind.PinnedXmm)
                asm.Xorps((X64Xmm)lh.Reg, (X64Xmm)lh.Reg);
            else
            {
                if (!zeroedTmp0) { asm.Xor32(Tmp0, Tmp0); zeroedTmp0 = true; }
                asm.MovStore64(frameBase, lh.StackDisp, Tmp0);
            }
        }

        // --- Winch Register Cache Helpers ---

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
                else if (vals[v].Kind == ValKind.Xmm)
                {
                    int slot = vals[v].Slot;
                    if (slot >= 0 && xmmOwner[slot] == v) xmmOwner[slot] = -1;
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
                        asm.MovStore64(frameBase, vals[v].StackDisp, cacheGprs[s]);
                        vals[v].Kind = ValKind.Stack;
                    }
                    gprOwner[s] = -1;
                }
            }
            for (int s = 0; s < xmmOwner.Length; s++)
            {
                int v = xmmOwner[s];
                if (v >= 0)
                {
                    if (vals[v].RemainingUses > 0 && vals[v].Kind == ValKind.Xmm)
                    {
                        if (fn.ValueTypes[v] == IrType.F32)
                            asm.MovssStore(frameBase, vals[v].StackDisp, cacheXmms[s]);
                        else
                            asm.MovsdStore(frameBase, vals[v].StackDisp, cacheXmms[s]);
                        vals[v].Kind = ValKind.Stack;
                    }
                    xmmOwner[s] = -1;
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

        bool IsConstF32Bits(int v, out int bits)
        {
            if (vals[v].Kind == ValKind.ConstF32) { bits = (int)vals[v].ConstVal; return true; }
            bits = 0; return false;
        }

        bool IsConstF64(int v, out double imm)
        {
            if (vals[v].Kind == ValKind.ConstF64) { imm = BitConverter.Int64BitsToDouble(vals[v].ConstVal); return true; }
            imm = 0; return false;
        }

        bool IsConstF64Bits(int v, out long bits)
        {
            if (vals[v].Kind == ValKind.ConstF64) { bits = vals[v].ConstVal; return true; }
            bits = 0; return false;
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

        void EmitLoadF32Const(X64Xmm target, int bits)
        {
            if (bits == 0)
                asm.Xorps(target, target);
            else
                asm.MovssRipLabel(target, GetF32ConstLabel(bits));
        }

        void DefineConstF32(int dest, float imm)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            int bits = BitConverter.SingleToInt32Bits(imm);
            if (vals[dest].MustHome || vals[dest].GlobalRegPlusOne != 0) { EmitLoadF32Const(FpTmp0, bits); DefineXmmResult(dest, FpTmp0); }
            else { vals[dest].Kind = ValKind.ConstF32; vals[dest].ConstVal = (uint)bits; }
        }

        void EmitLoadF64Const(X64Xmm target, long bits)
        {
            if (bits == 0)
                asm.Xorpd(target, target);
            else
                asm.MovsdRipLabel(target, GetF64ConstLabel(bits));
        }

        void DefineConstF64(int dest, double imm)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            long bits = BitConverter.DoubleToInt64Bits(imm);
            if (vals[dest].MustHome || vals[dest].GlobalRegPlusOne != 0) { EmitLoadF64Const(FpTmp0, bits); DefineXmmResult(dest, FpTmp0); }
            else { vals[dest].Kind = ValKind.ConstF64; vals[dest].ConstVal = bits; }
        }

        X64Reg LoadGprInto(int v, X64Reg target, bool is64)
        {
            ref var st = ref vals[v];
            switch (st.Kind)
            {
                case ValKind.ConstI32: asm.MovImm32(target, (int)st.ConstVal); break;
                case ValKind.ConstI64: asm.MovImm64(target, st.ConstVal); break;
                case ValKind.Gpr:
                case ValKind.FixedGpr:
                    if ((X64Reg)st.Reg != target)
                    {
                        if (is64) asm.Mov64(target, (X64Reg)st.Reg);
                        else asm.Mov32(target, (X64Reg)st.Reg);
                    }
                    break;
                case ValKind.Stack:
                    if (is64) asm.MovLoad64(target, frameBase, st.StackDisp);
                    else asm.MovLoad32(target, frameBase, st.StackDisp);
                    break;
                default:
                    throw new InvalidOperationException($"Value v{v} invalid kind {st.Kind}.");
            }
            FreeValueIfDead(v);
            return target;
        }

        X64Reg GetGprOrLoad(int v, X64Reg fallback, bool is64)
        {
            ref var st = ref vals[v];
            if (st.Kind is ValKind.Gpr or ValKind.FixedGpr)
            {
                var reg = (X64Reg)st.Reg;
                FreeValueIfDead(v);
                return reg;
            }
            return LoadGprInto(v, fallback, is64);
        }

        X64Xmm LoadXmmInto(int v, X64Xmm target)
        {
            ref var st = ref vals[v];
            switch (st.Kind)
            {
                case ValKind.ConstF32:
                    EmitLoadF32Const(target, (int)st.ConstVal);
                    break;
                case ValKind.ConstF64:
                    EmitLoadF64Const(target, st.ConstVal);
                    break;
                case ValKind.Xmm:
                case ValKind.FixedXmm:
                    if ((X64Xmm)st.Reg != target)
                        asm.Movsd(target, (X64Xmm)st.Reg);
                    break;
                case ValKind.Stack:
                    if (fn.ValueTypes[v] == IrType.F32)
                        asm.MovssLoad(target, frameBase, st.StackDisp);
                    else
                        asm.MovsdLoad(target, frameBase, st.StackDisp);
                    break;
                default:
                    throw new InvalidOperationException($"Value v{v} invalid FP kind {st.Kind}.");
            }
            FreeValueIfDead(v);
            return target;
        }

        X64Xmm GetXmmOrLoad(int v, X64Xmm fallback)
        {
            ref var st = ref vals[v];
            if (st.Kind is ValKind.Xmm or ValKind.FixedXmm)
            {
                var reg = (X64Xmm)st.Reg;
                FreeValueIfDead(v);
                return reg;
            }
            return LoadXmmInto(v, fallback);
        }

        X64Reg PrepareGprDest(int dest, int curIdx, int lhsVal, int rhsVal, out bool isDirectFixed)
        {
            isDirectFixed = false;
            if (dest < 0 || vals[dest].RemainingUses == 0)
                return Tmp0;

            int avoidReg = -1;
            if (rhsVal >= 0 && rhsVal != lhsVal && vals[rhsVal].Kind is ValKind.Gpr or ValKind.FixedGpr)
                avoidReg = vals[rhsVal].Reg;

            // 0. Global LSRA physical register target (zero spill/reload across blocks & loops).
            if (vals[dest].GlobalRegPlusOne != 0)
            {
                int gReg = vals[dest].GlobalRegPlusOne - 1;
                if (avoidReg != gReg)
                {
                    isDirectFixed = true;
                    return (X64Reg)gReg;
                }
                return Tmp0;
            }

            if (vals[dest].MustHome)
                return Tmp0;

            // 1. Target Return (Rax) or pinned StoreLocal directly when next instruction consumes this value.
            if (curIdx + 1 < instrs.Length && (vals[dest].RemainingUses == 1 || vals[dest].CanAliasPinned))
            {
                ref readonly var next = ref instrs[curIdx + 1];
                if (vals[dest].RemainingUses == 1 && next.Op == IrOp.Return && next.Src0 == dest && avoidReg != (int)X64Reg.Rax)
                {
                    isDirectFixed = true;
                    return X64Reg.Rax;
                }
                if (next.Op == IrOp.StoreLocal && next.Src1 == dest)
                {
                    ref readonly var lh = ref localHomes[next.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedGpr && avoidReg != lh.Reg)
                    {
                        isDirectFixed = true;
                        return (X64Reg)lh.Reg;
                    }
                }
            }

            // 2. Reuse dying lhs cache GPR in place.
            if (lhsVal >= 0 && vals[lhsVal].Kind == ValKind.Gpr)
            {
                int lhsReg = vals[lhsVal].Reg;
                bool lhsDiesHere = (lhsVal != rhsVal && vals[lhsVal].RemainingUses == 1)
                    || (lhsVal == rhsVal && vals[lhsVal].RemainingUses == 2);
                if (lhsDiesHere && lhsReg != avoidReg)
                    return (X64Reg)lhsReg;
            }

            // 3. Otherwise claim the first free cache GPR that doesn't collide with rhs.
            for (int s = 0; s < cacheGprs.Length; s++)
            {
                if (gprOwner[s] == -1 && (int)cacheGprs[s] != avoidReg)
                    return cacheGprs[s];
            }

            return Tmp0;
        }

        void CommitGprDest(int dest, X64Reg dstReg, bool isDirectFixed, bool is64)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;

            if (isDirectFixed)
            {
                vals[dest].Kind = ValKind.FixedGpr;
                vals[dest].Reg = (byte)dstReg;
                return;
            }

            if (vals[dest].GlobalRegPlusOne != 0)
            {
                DefineGprResult(dest, dstReg, is64);
                return;
            }

            if (!vals[dest].MustHome)
            {
                for (int s = 0; s < cacheGprs.Length; s++)
                {
                    if (cacheGprs[s] == dstReg && gprOwner[s] == -1)
                    {
                        gprOwner[s] = dest;
                        vals[dest].Kind = ValKind.Gpr;
                        vals[dest].Reg = (byte)dstReg;
                        vals[dest].Slot = (sbyte)s;
                        return;
                    }
                }
            }

            DefineGprResult(dest, dstReg, is64);
        }

        X64Xmm PrepareXmmDest(int dest, int curIdx, int lhsVal, int rhsVal, out bool isDirectFixed)
        {
            isDirectFixed = false;
            if (dest < 0 || vals[dest].RemainingUses == 0)
                return FpTmp0;

            int avoidReg = -1;
            if (rhsVal >= 0 && rhsVal != lhsVal && vals[rhsVal].Kind is ValKind.Xmm or ValKind.FixedXmm)
                avoidReg = vals[rhsVal].Reg;

            // 0. Global LSRA physical XMM register target.
            if (vals[dest].GlobalRegPlusOne != 0)
            {
                int gReg = vals[dest].GlobalRegPlusOne - 1;
                if (avoidReg != gReg)
                {
                    isDirectFixed = true;
                    return (X64Xmm)gReg;
                }
                return FpTmp0;
            }

            if (vals[dest].MustHome)
                return FpTmp0;

            // 1. Target Return (Xmm0 -> Rax) or pinned StoreLocal directly when next instruction consumes this value.
            if (curIdx + 1 < instrs.Length && (vals[dest].RemainingUses == 1 || vals[dest].CanAliasPinned))
            {
                ref readonly var next = ref instrs[curIdx + 1];
                if (vals[dest].RemainingUses == 1 && next.Op == IrOp.Return && next.Src0 == dest && avoidReg != (int)X64Xmm.Xmm0)
                {
                    isDirectFixed = true;
                    return X64Xmm.Xmm0;
                }
                if (next.Op == IrOp.StoreLocal && next.Src1 == dest)
                {
                    ref readonly var lh = ref localHomes[next.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedXmm && avoidReg != lh.Reg)
                    {
                        isDirectFixed = true;
                        return (X64Xmm)lh.Reg;
                    }
                }
            }

            // 2. Reuse dying lhs cache XMM in place.
            if (lhsVal >= 0 && vals[lhsVal].Kind == ValKind.Xmm)
            {
                int lhsReg = vals[lhsVal].Reg;
                bool lhsDiesHere = (lhsVal != rhsVal && vals[lhsVal].RemainingUses == 1)
                    || (lhsVal == rhsVal && vals[lhsVal].RemainingUses == 2);
                if (lhsDiesHere && lhsReg != avoidReg)
                    return (X64Xmm)lhsReg;
            }

            // 3. Claim first free cache XMM that doesn't collide with rhs.
            for (int s = 0; s < cacheXmms.Length; s++)
            {
                if (xmmOwner[s] == -1 && (int)cacheXmms[s] != avoidReg)
                    return cacheXmms[s];
            }

            return FpTmp0;
        }

        void CommitXmmDest(int dest, X64Xmm dstReg, bool isDirectFixed)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;

            if (isDirectFixed)
            {
                vals[dest].Kind = ValKind.FixedXmm;
                vals[dest].Reg = (byte)dstReg;
                return;
            }

            if (vals[dest].GlobalRegPlusOne != 0)
            {
                DefineXmmResult(dest, dstReg);
                return;
            }

            if (!vals[dest].MustHome)
            {
                for (int s = 0; s < cacheXmms.Length; s++)
                {
                    if (cacheXmms[s] == dstReg && xmmOwner[s] == -1)
                    {
                        xmmOwner[s] = dest;
                        vals[dest].Kind = ValKind.Xmm;
                        vals[dest].Reg = (byte)dstReg;
                        vals[dest].Slot = (sbyte)s;
                        return;
                    }
                }
            }

            DefineXmmResult(dest, dstReg);
        }

        void DefineGprResult(int dest, X64Reg srcReg, bool is64)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;

            if (vals[dest].GlobalRegPlusOne != 0)
            {
                var gReg = (X64Reg)(vals[dest].GlobalRegPlusOne - 1);
                if (gReg != srcReg)
                {
                    if (is64) asm.Mov64(gReg, srcReg);
                    else asm.Mov32(gReg, srcReg);
                }
                vals[dest].Kind = ValKind.FixedGpr;
                vals[dest].Reg = (byte)gReg;
                return;
            }

            if (vals[dest].MustHome)
            {
                if (is64) asm.MovStore64(frameBase, vals[dest].StackDisp, srcReg);
                else { asm.Movsxd(Tmp4, srcReg); asm.MovStore64(frameBase, vals[dest].StackDisp, Tmp4); }
                vals[dest].Kind = ValKind.Stack;
                return;
            }

            for (int s = 0; s < cacheGprs.Length; s++)
            {
                if (gprOwner[s] == -1)
                {
                    gprOwner[s] = dest;
                    if (cacheGprs[s] != srcReg)
                    {
                        if (is64) asm.Mov64(cacheGprs[s], srcReg);
                        else asm.Mov32(cacheGprs[s], srcReg);
                    }
                    vals[dest].Kind = ValKind.Gpr;
                    vals[dest].Reg = (byte)cacheGprs[s];
                    vals[dest].Slot = (sbyte)s;
                    return;
                }
            }

            asm.MovStore64(frameBase, vals[dest].StackDisp, srcReg);
            vals[dest].Kind = ValKind.Stack;
        }

        void DefineXmmResult(int dest, X64Xmm srcXmm)
        {
            if (dest < 0 || vals[dest].RemainingUses == 0) return;
            bool isF32 = fn.ValueTypes[dest] == IrType.F32;

            if (vals[dest].GlobalRegPlusOne != 0)
            {
                var gXmm = (X64Xmm)(vals[dest].GlobalRegPlusOne - 1);
                if (gXmm != srcXmm)
                    asm.Movsd(gXmm, srcXmm);
                vals[dest].Kind = ValKind.FixedXmm;
                vals[dest].Reg = (byte)gXmm;
                return;
            }

            if (vals[dest].MustHome)
            {
                if (isF32) asm.MovssStore(frameBase, vals[dest].StackDisp, srcXmm);
                else asm.MovsdStore(frameBase, vals[dest].StackDisp, srcXmm);
                vals[dest].Kind = ValKind.Stack;
                return;
            }

            for (int s = 0; s < cacheXmms.Length; s++)
            {
                if (xmmOwner[s] == -1)
                {
                    xmmOwner[s] = dest;
                    if (cacheXmms[s] != srcXmm)
                        asm.Movsd(cacheXmms[s], srcXmm);
                    vals[dest].Kind = ValKind.Xmm;
                    vals[dest].Reg = (byte)cacheXmms[s];
                    vals[dest].Slot = (sbyte)s;
                    return;
                }
            }

            if (isF32) asm.MovssStore(frameBase, vals[dest].StackDisp, srcXmm);
            else asm.MovsdStore(frameBase, vals[dest].StackDisp, srcXmm);
            vals[dest].Kind = ValKind.Stack;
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
            if (!TryDecodeBufBound(cmpOp, src0, src1, branchIfTrue, bufLenInfo.AsSpan(0, valCount),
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
                asm.CmpMem32Imm(RegCtx, NativeExecContext.OffsetBufferCount, bufId);
                asm.Jcc(X64Cond.BE, lblTrapInvalidBuf);
                if (bit != 0)
                {
                    curValidBufMask |= bit;
                    if (stillInDominatingEntry) entryValidBufMask |= bit;
                }
            }
        }

        // Prepares memory addressing for a bounds-checked buffer load/store/window with exact trap ordering:
        // InvalidBufferId -> ReadOnlyBuffer -> BufferOutOfBounds.
        // Returns false if a constant offset is statically proven out-of-bounds (Jmp(lblTrapBufOob) already emitted).
        bool TryPrepareBufferAccess(
            int bufId,
            int offsetValId,
            int width,
            bool isWrite,
            out X64Reg baseReg,
            out X64Reg idxReg,
            out int scaleShift,
            out int disp,
            out bool useSib)
        {
            bool descLoaded = false;
            int descOff = 0;

            void EnsureDescLoaded()
            {
                if (descLoaded) return;
                descLoaded = true;
                asm.MovLoad64(Tmp4, RegCtx, NativeExecContext.OffsetBuffers);
                long descOff64 = (long)bufId * NativeBufferDescriptor.StructSize;
                if (descOff64 + NativeBufferDescriptor.StructSize <= int.MaxValue)
                {
                    descOff = (int)descOff64;
                }
                else
                {
                    asm.MovImm64(Tmp3, descOff64);
                    asm.Add64(Tmp4, Tmp3);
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
                    asm.TestMem8Imm(Tmp4, descOff + NativeBufferDescriptor.OffsetFlags, (byte)BufferFlags.Writable);
                    asm.Jcc(X64Cond.E, lblTrapReadOnlyBuf);
                    if (bit != 0)
                    {
                        curWritableBufMask |= bit;
                        if (stillInDominatingEntry) entryWritableBufMask |= bit;
                    }
                }
            }

            bool isFusedShl = fusedShlDest >= 0 && offsetValId == fusedShlDest;

            // Fast path A: compile-time constant byte offset -> direct [base + constOff] + hoisted min-length check!
            if (!isFusedShl && IsConstI32(offsetValId, out int constOff))
            {
                FreeValueIfDead(offsetValId);
                EmitCheckedBufferExistence(bufId);
                EmitWritabilityCheckIfNeeded();

                ulong endOff = (ulong)(uint)constOff + (ulong)(uint)width;
                if (constOff < 0 || endOff > int.MaxValue)
                {
                    asm.Jmp(lblTrapBufOob);
                    baseReg = Tmp3;
                    idxReg = Tmp1;
                    scaleShift = 0;
                    disp = 0;
                    useSib = false;
                    return false;
                }

                int reqLen = (int)endOff;
                bool checkElided = (uint)bufId < (uint)curMinByteLen.Length && curMinByteLen[bufId] >= reqLen;
                if (!checkElided)
                {
                    if ((uint)bufId < (uint)bufLenReg.Length && bufLenReg[bufId] >= 0)
                    {
                        asm.CmpImm32((X64Reg)bufLenReg[bufId], reqLen);
                        asm.Jcc(X64Cond.B, lblTrapBufOob);
                    }
                    else
                    {
                        EnsureDescLoaded();
                        asm.CmpMem32Imm(Tmp4, descOff + NativeBufferDescriptor.OffsetByteLength, reqLen);
                        asm.Jcc(X64Cond.B, lblTrapBufOob);
                    }

                    if ((uint)bufId < (uint)curMinByteLen.Length)
                    {
                        if (reqLen > curMinByteLen[bufId]) curMinByteLen[bufId] = reqLen;
                        if (stillInDominatingEntry && reqLen > entryMinByteLen[bufId]) entryMinByteLen[bufId] = reqLen;
                    }
                }

                if ((uint)bufId < (uint)bufPtrReg.Length && bufPtrReg[bufId] >= 0)
                {
                    baseReg = (X64Reg)bufPtrReg[bufId];
                }
                else
                {
                    EnsureDescLoaded();
                    asm.MovLoad64(Tmp3, Tmp4, descOff + NativeBufferDescriptor.OffsetPtr);
                    baseReg = Tmp3;
                }

                idxReg = Tmp1;
                scaleShift = 0;
                disp = constOff;
                useSib = false;
                return true;
            }

            // Fast path B: dynamic offset (optional fused ShlI32 scale 1..3 + range/same-block elision + SIB addressing)
            int idxValId = isFusedShl ? fusedShlIdxVal : offsetValId;
            scaleShift = isFusedShl ? fusedShlShift : 0;
            if (isFusedShl)
            {
                fusedShlDest = -1;
                vals[offsetValId].RemainingUses = 0;
            }

            EmitCheckedBufferExistence(bufId);
            EmitWritabilityCheckIfNeeded();

            // Every I32 value in ValKind.Gpr / FixedGpr / MovLoad32 is guaranteed zero-extended to (ulong)(uint)val.
            idxReg = GetGprOrLoad(idxValId, Tmp1, is64: false);

            bool boundsElided = false;
            for (int k = 0; k < curBoundedCount; k++)
            {
                ref var entry = ref curBoundedVals[k];
                if (entry.ValId == idxValId && entry.BufId == bufId && entry.Shift == scaleShift && width <= entry.MaxValidBytes)
                {
                    if (entry.NeedsNonNegCheck)
                    {
                        asm.Test32(idxReg, idxReg);
                        asm.Jcc(X64Cond.S, lblTrapBufOob);
                        entry.NeedsNonNegCheck = false;
                    }
                    boundsElided = true;
                    break;
                }
            }

            if (!boundsElided && !isFusedShl && fullBce && (uint)idxValId < (uint)valCount && shlConstInfo[idxValId].Shift > 0)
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
                // Catches both negative offset32 (>= 0x8000_0000) and 32-bit signed overflow without wrapping!
                asm.Lea(Tmp0, idxReg, width);
                if ((uint)bufId < (uint)bufLenReg.Length && bufLenReg[bufId] >= 0)
                {
                    asm.Cmp64(Tmp0, (X64Reg)bufLenReg[bufId]);
                }
                else
                {
                    EnsureDescLoaded();
                    asm.MovLoad32(Tmp3, Tmp4, descOff + NativeBufferDescriptor.OffsetByteLength);
                    asm.Cmp64(Tmp0, Tmp3);
                }
                asm.Jcc(X64Cond.A, lblTrapBufOob);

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
                baseReg = (X64Reg)bufPtrReg[bufId];
            }
            else
            {
                EnsureDescLoaded();
                asm.MovLoad64(Tmp3, Tmp4, descOff + NativeBufferDescriptor.OffsetPtr);
                baseReg = Tmp3;
            }

            disp = 0;
            useSib = true;
            return true;
        }

        X64Reg LoadWindowBase(int winValId)
        {
            if (vals[winValId].Kind is ValKind.Gpr or ValKind.FixedGpr)
            {
                var r = (X64Reg)vals[winValId].Reg;
                FreeValueIfDead(winValId);
                return r;
            }
            return LoadGprInto(winValId, Tmp3, true);
        }

        // Emits data pointer into Tmp3 (+ disp) using compile-time ConstData[dataId].Length!
        // Returns false if statically proven out-of-bounds (already emitted Jmp(lblTrapDataOob)).
        bool EmitCheckedDataAddress(int dataId, int offsetValId, int width, out int constDisp)
        {
            int dataLen = module.ConstData[dataId].Length;
            long descOff64 = (long)dataId * NativeDataDescriptor.StructSize;

            void LoadDataPtr()
            {
                asm.MovLoad64(Tmp4, RegCtx, NativeExecContext.OffsetData);
                if (descOff64 + NativeDataDescriptor.StructSize <= int.MaxValue)
                {
                    asm.MovLoad64(Tmp3, Tmp4, (int)descOff64 + NativeDataDescriptor.OffsetPtr);
                }
                else
                {
                    asm.MovImm64(Tmp3, descOff64);
                    asm.Add64(Tmp4, Tmp3);
                    asm.MovLoad64(Tmp3, Tmp4, NativeDataDescriptor.OffsetPtr);
                }
            }

            if (IsConstI32(offsetValId, out int constOff))
            {
                FreeValueIfDead(offsetValId);
                if (dataLen < width || (uint)constOff > (uint)(dataLen - width))
                {
                    asm.Jmp(lblTrapDataOob);
                    constDisp = 0;
                    return false;
                }
                LoadDataPtr();
                constDisp = constOff;
                return true;
            }

            LoadGprInto(offsetValId, Tmp1, is64: false);
            if (dataLen < width)
            {
                asm.Jmp(lblTrapDataOob);
                constDisp = 0;
                return false;
            }

            asm.CmpImm32(Tmp1, dataLen - width);
            asm.Jcc(X64Cond.A, lblTrapDataOob);
            LoadDataPtr();
            asm.Add64(Tmp3, Tmp1);
            constDisp = 0;
            return true;
        }

        void EmitCallBuiltInHelper(int helperIdx)
        {
            if (isWindows)
            {
                asm.Mov64(X64Reg.R9, Tmp2);
                asm.Mov64(X64Reg.R8, Tmp1);
                asm.Mov64(X64Reg.Rdx, Tmp0);
                asm.Mov64(X64Reg.Rcx, RegCtx);
            }
            else
            {
                asm.Mov64(X64Reg.Rsi, Tmp0);
                asm.Mov64(Tmp3, Tmp2);
                asm.Mov64(X64Reg.Rdx, Tmp1);
                asm.Mov64(X64Reg.Rcx, Tmp3);
                asm.Mov64(X64Reg.Rdi, RegCtx);
            }

            asm.MovLoad64(Tmp4, RegCtx, NativeExecContext.OffsetBuiltInHelpers);
            asm.CallMem(Tmp4, helperIdx * 8);
            asm.CmpMem32Imm(RegCtx, NativeExecContext.OffsetTrapCode, 0);
            asm.Jcc(X64Cond.NE, lblEpilogueDec);
        }

        void EmitStoreRawArgToStack(int argVal, X64Reg stackBase, int disp)
        {
            var vt = fn.ValueTypes[argVal];
            if (vt == IrType.F64)
            {
                var xmm = GetXmmOrLoad(argVal, FpTmp0);
                asm.MovsdStore(stackBase, disp, xmm);
            }
            else if (vt == IrType.F32)
            {
                var xmm = GetXmmOrLoad(argVal, FpTmp0);
                asm.MovdGpr32FromXmm(Tmp0, xmm);
                asm.MovStore64(stackBase, disp, Tmp0);
            }
            else if (vt is IrType.I64 or IrType.ObjPtr)
            {
                var gpr = GetGprOrLoad(argVal, Tmp0, true);
                asm.MovStore64(stackBase, disp, gpr);
            }
            else
            {
                LoadGprInto(argVal, Tmp0, false);
                asm.Movsxd(Tmp0, Tmp0);
                asm.MovStore64(stackBase, disp, Tmp0);
            }
        }

        void EmitLoadRawArgIntoReg(int argVal, X64Reg target)
        {
            var vt = fn.ValueTypes[argVal];
            if (vt == IrType.F64)
            {
                var xmm = GetXmmOrLoad(argVal, FpTmp0);
                asm.MovqGprFromXmm(target, xmm);
            }
            else if (vt == IrType.F32)
            {
                var xmm = GetXmmOrLoad(argVal, FpTmp0);
                asm.MovdGpr32FromXmm(target, xmm);
            }
            else if (vt is IrType.I64 or IrType.ObjPtr)
            {
                LoadGprInto(argVal, target, true);
            }
            else if (IsConstI32(argVal, out int cArg))
            {
                FreeValueIfDead(argVal);
                asm.MovImm64(target, cArg);
            }
            else
            {
                LoadGprInto(argVal, target, false);
                asm.Movsxd(target, target);
            }
        }

        void EmitSwarPopcnt32(X64Reg reg, X64Reg scratch)
        {
            asm.Mov32(scratch, reg);
            asm.Shr32Imm(scratch, 1);
            asm.AndImm32(scratch, 0x5555_5555);
            asm.Sub32(reg, scratch);

            asm.Mov32(scratch, reg);
            asm.Shr32Imm(scratch, 2);
            asm.AndImm32(reg, 0x3333_3333);
            asm.AndImm32(scratch, 0x3333_3333);
            asm.Add32(reg, scratch);

            asm.Mov32(scratch, reg);
            asm.Shr32Imm(scratch, 4);
            asm.Add32(reg, scratch);
            asm.AndImm32(reg, 0x0F0F_0F0F);
            asm.ImulImm32(reg, reg, 0x0101_0101);
            asm.Shr32Imm(reg, 24);
        }

        void EmitRestoreFrameAndPop()
        {
            if (savedWinXmmMask != 0)
            {
                for (int r = 6; r <= 9; r++)
                {
                    if ((savedWinXmmMask & (1u << r)) != 0)
                        asm.MovupsLoad((X64Xmm)r, frameBase, winXmmSaveDisp![r - 6]);
                }
            }
            if (subRsp > 0)
            {
                if (omitFp) asm.AddImm64(X64Reg.Rsp, subRsp);
                else asm.Lea(X64Reg.Rsp, X64Reg.Rbp, -savedRegsBytes);
            }
            if (saveRdi) asm.Pop(X64Reg.Rdi);
            if (saveRsi) asm.Pop(X64Reg.Rsi);
            if (saveR15) asm.Pop(X64Reg.R15);
            if (saveR14) asm.Pop(X64Reg.R14);
            if (saveR13) asm.Pop(X64Reg.R13);
            asm.Pop(X64Reg.R12);
            if (saveRbx) asm.Pop(X64Reg.Rbx);
            if (!omitFp || saveRbp) asm.Pop(X64Reg.Rbp);
        }

        static X64Reg GetCallArgReg(bool win, int idx) => win
            ? idx switch { 0 => X64Reg.Rdx, 1 => X64Reg.R8, 2 => X64Reg.R9, _ => Tmp0 }
            : idx switch { 0 => X64Reg.Rsi, 1 => X64Reg.Rdx, 2 => X64Reg.Rcx, _ => X64Reg.R8 };

        static X64Cond InvertCond(X64Cond c) => (X64Cond)((byte)c ^ 1);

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
                        int argDisp = argsBaseDisp - ins.Src0 * 8;
                        if (vals[ins.Dest].GlobalRegPlusOne != 0)
                        {
                            byte gReg = (byte)(vals[ins.Dest].GlobalRegPlusOne - 1);
                            if (ins.ResultType == IrType.F64)
                            {
                                asm.MovsdLoad((X64Xmm)gReg, frameBase, argDisp);
                                vals[ins.Dest].Kind = ValKind.FixedXmm;
                            }
                            else if (ins.ResultType == IrType.F32)
                            {
                                asm.MovssLoad((X64Xmm)gReg, frameBase, argDisp);
                                vals[ins.Dest].Kind = ValKind.FixedXmm;
                            }
                            else if (ins.ResultType is IrType.I64 or IrType.ObjPtr)
                            {
                                asm.MovLoad64((X64Reg)gReg, frameBase, argDisp);
                                vals[ins.Dest].Kind = ValKind.FixedGpr;
                            }
                            else
                            {
                                asm.MovLoad32((X64Reg)gReg, frameBase, argDisp);
                                vals[ins.Dest].Kind = ValKind.FixedGpr;
                            }
                            vals[ins.Dest].Reg = gReg;
                        }
                        else
                        {
                            vals[ins.Dest].Kind = ValKind.Stack;
                            vals[ins.Dest].StackDisp = argDisp;
                        }
                    }
                    break;
                }

                case IrOp.LoadLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedGpr)
                    {
                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0 && vals[ins.Dest].GlobalRegPlusOne == 0 && vals[ins.Dest].CanAliasPinned)
                        {
                            vals[ins.Dest].Kind = ValKind.FixedGpr;
                            vals[ins.Dest].Reg = lh.Reg;
                        }
                        else
                        {
                            DefineGprResult(ins.Dest, (X64Reg)lh.Reg, ins.ResultType is IrType.I64 or IrType.ObjPtr);
                        }
                    }
                    else if (lh.Kind == LocalHomeKind.PinnedXmm)
                    {
                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0 && vals[ins.Dest].GlobalRegPlusOne == 0 && vals[ins.Dest].CanAliasPinned)
                        {
                            vals[ins.Dest].Kind = ValKind.FixedXmm;
                            vals[ins.Dest].Reg = lh.Reg;
                        }
                        else
                        {
                            DefineXmmResult(ins.Dest, (X64Xmm)lh.Reg);
                        }
                    }
                    else if (ins.ResultType == IrType.F64)
                    {
                        var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovsdLoad(dst, frameBase, lh.StackDisp);
                        CommitXmmDest(ins.Dest, dst, df);
                    }
                    else if (ins.ResultType == IrType.F32)
                    {
                        var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovssLoad(dst, frameBase, lh.StackDisp);
                        CommitXmmDest(ins.Dest, dst, df);
                    }
                    else if (ins.ResultType is IrType.I64 or IrType.ObjPtr)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovLoad64(dst, frameBase, lh.StackDisp);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovLoad32(dst, frameBase, lh.StackDisp);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    break;
                }

                case IrOp.StoreLocal:
                {
                    ref readonly var lh = ref localHomes[ins.Src0];
                    var locType = fn.Locals[ins.Src0];
                    if (lh.Kind == LocalHomeKind.PinnedGpr)
                        LoadGprInto(ins.Src1, (X64Reg)lh.Reg, locType is IrType.I64 or IrType.ObjPtr);
                    else if (lh.Kind == LocalHomeKind.PinnedXmm)
                        LoadXmmInto(ins.Src1, (X64Xmm)lh.Reg);
                    else if (locType == IrType.F64) { var src = GetXmmOrLoad(ins.Src1, FpTmp0); asm.MovsdStore(frameBase, lh.StackDisp, src); }
                    else if (locType == IrType.F32) { var src = GetXmmOrLoad(ins.Src1, FpTmp0); asm.MovssStore(frameBase, lh.StackDisp, src); }
                    else if (locType is IrType.I64 or IrType.ObjPtr) { var src = GetGprOrLoad(ins.Src1, Tmp0, true); asm.MovStore64(frameBase, lh.StackDisp, src); }
                    else if (IsConstI32(ins.Src1, out int storeImm)) { FreeValueIfDead(ins.Src1); asm.MovStoreMemImm32(frameBase, lh.StackDisp, storeImm); }
                    else { var src = GetGprOrLoad(ins.Src1, Tmp0, false); asm.MovStore32(frameBase, lh.StackDisp, src); }
                    break;
                }

                // --- I32 ALU (compute-in-place dest + constant folding + immediate ops + O2/O3 LEA peepholes) ---
                case IrOp.AddI32:
                    if (IsConstI32(ins.Src0, out int ca32) && IsConstI32(ins.Src1, out int cb32))
                    { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, unchecked(ca32 + cb32)); }
                    else if (IsConstI32(ins.Src1, out int immR))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        if (enablePeepholes && vals[ins.Src0].Kind is ValKind.Gpr or ValKind.FixedGpr && (X64Reg)vals[ins.Src0].Reg != dst)
                        { var lhs = GetGprOrLoad(ins.Src0, dst, false); FreeValueIfDead(ins.Src1); asm.Lea32(dst, lhs, immR); }
                        else
                        { LoadGprInto(ins.Src0, dst, false); FreeValueIfDead(ins.Src1); asm.AddImm32(dst, immR); }
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else if (IsConstI32(ins.Src0, out int immL))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df);
                        FreeValueIfDead(ins.Src0);
                        if (enablePeepholes && vals[ins.Src1].Kind is ValKind.Gpr or ValKind.FixedGpr && (X64Reg)vals[ins.Src1].Reg != dst)
                        { var rhs = GetGprOrLoad(ins.Src1, dst, false); asm.Lea32(dst, rhs, immL); }
                        else
                        { LoadGprInto(ins.Src1, dst, false); asm.AddImm32(dst, immL); }
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df);
                        if (enablePeepholes
                            && vals[ins.Src0].Kind is ValKind.Gpr or ValKind.FixedGpr
                            && vals[ins.Src1].Kind is ValKind.Gpr or ValKind.FixedGpr
                            && (X64Reg)vals[ins.Src0].Reg != dst
                            && (X64Reg)vals[ins.Src1].Reg != dst)
                        { var lhs = GetGprOrLoad(ins.Src0, dst, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Lea32Sib(dst, lhs, rhs); }
                        else
                        { LoadGprInto(ins.Src0, dst, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Add32(dst, rhs); }
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    break;

                case IrOp.SubI32:
                    if (IsConstI32(ins.Src0, out int sa32) && IsConstI32(ins.Src1, out int sb32))
                    { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, unchecked(sa32 - sb32)); }
                    else if (IsConstI32(ins.Src1, out int subImm))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        LoadGprInto(ins.Src0, dst, false);
                        FreeValueIfDead(ins.Src1);
                        asm.SubImm32(dst, subImm);
                        CommitGprDest(ins.Dest, dst, df, false);
                        if (fullBce && subImm >= 0 && ins.Dest >= 0 && bufLenInfo[ins.Dest].BufIdPlusOne == 0 && bufLenInfo[ins.Src0].BufIdPlusOne != 0)
                        {
                            long newSub = (long)bufLenInfo[ins.Src0].SubConst + subImm;
                            if (newSub <= 0x3FFF_FFFF)
                                bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = bufLenInfo[ins.Src0].BufIdPlusOne, Shift = bufLenInfo[ins.Src0].Shift, SubConst = (int)newSub };
                        }
                    }
                    else
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Sub32(dst, rhs); CommitGprDest(ins.Dest, dst, df, false); }
                    break;

                case IrOp.MulI32:
                    if (IsConstI32(ins.Src0, out int ma32) && IsConstI32(ins.Src1, out int mb32))
                    { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, unchecked(ma32 * mb32)); }
                    else if (IsConstI32(ins.Src1, out int mulImmR))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var lhs = GetGprOrLoad(ins.Src0, dst, false);
                        FreeValueIfDead(ins.Src1);
                        if (enablePeepholes && mulImmR is 3 or 5 or 9)
                            asm.Lea32Sib(dst, lhs, lhs, mulImmR == 3 ? 1 : (mulImmR == 5 ? 2 : 3));
                        else
                            asm.ImulImm32(dst, lhs, mulImmR);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else if (IsConstI32(ins.Src0, out int mulImmL))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df);
                        FreeValueIfDead(ins.Src0);
                        var rhs = GetGprOrLoad(ins.Src1, dst, false);
                        if (enablePeepholes && mulImmL is 3 or 5 or 9)
                            asm.Lea32Sib(dst, rhs, rhs, mulImmL == 3 ? 1 : (mulImmL == 5 ? 2 : 3));
                        else
                            asm.ImulImm32(dst, rhs, mulImmL);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Imul32(dst, rhs); CommitGprDest(ins.Dest, dst, df, false); }
                    break;

                case IrOp.DivSI32:
                case IrOp.RemSI32:
                {
                    bool isRem = ins.Op == IrOp.RemSI32;
                    if (IsConstI32(ins.Src0, out int cDivL) && IsConstI32(ins.Src1, out int cDivR))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cDivR == 0) { asm.Jmp(lblTrapDivZero); DefineConstI32(ins.Dest, 0); }
                        else if (cDivL == int.MinValue && cDivR == -1) { asm.Jmp(lblTrapIntOverflow); DefineConstI32(ins.Dest, 0); }
                        else DefineConstI32(ins.Dest, isRem ? (cDivL % cDivR) : (cDivL / cDivR));
                    }
                    else if (IsConstI32(ins.Src1, out int constDiv))
                    {
                        FreeValueIfDead(ins.Src1);
                        if (constDiv == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            asm.Jmp(lblTrapDivZero);
                            DefineConstI32(ins.Dest, 0);
                        }
                        else if (constDiv == 1)
                        {
                            if (isRem) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, 0); }
                            else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, false); CommitGprDest(ins.Dest, dst, df, false); }
                        }
                        else if (constDiv == -1)
                        {
                            LoadGprInto(ins.Src0, Tmp0, false);
                            asm.CmpImm32(Tmp0, int.MinValue);
                            asm.Jcc(X64Cond.E, lblTrapIntOverflow);
                            if (isRem) DefineConstI32(ins.Dest, 0);
                            else { asm.Neg32(Tmp0); DefineGprResult(ins.Dest, Tmp0, false); }
                        }
                        else if (constDiv == int.MinValue)
                        {
                            LoadGprInto(ins.Src0, Tmp1, false);
                            if (!isRem)
                            {
                                asm.CmpImm32(Tmp1, int.MinValue);
                                asm.Setcc(X64Cond.E, Tmp0);
                                asm.Movzx8To32(Tmp0, Tmp0);
                                DefineGprResult(ins.Dest, Tmp0, false);
                            }
                            else
                            {
                                asm.Xor32(Tmp2, Tmp2);
                                asm.CmpImm32(Tmp1, int.MinValue);
                                asm.Cmovcc32(X64Cond.E, Tmp1, Tmp2);
                                DefineGprResult(ins.Dest, Tmp1, false);
                            }
                        }
                        else
                        {
                            uint ad = (uint)(constDiv < 0 ? -constDiv : constDiv);
                            if ((ad & (ad - 1)) == 0)
                            {
                                int k = BitOperations.TrailingZeroCount(ad);
                                LoadGprInto(ins.Src0, Tmp3, false);
                                asm.Mov32(Tmp0, Tmp3);
                                asm.Sar32Imm(Tmp0, 31);
                                asm.Shr32Imm(Tmp0, (byte)(32 - k));
                                asm.Add32(Tmp0, Tmp3);
                                asm.Sar32Imm(Tmp0, (byte)k);
                                if (isRem)
                                {
                                    asm.Shl32Imm(Tmp0, (byte)k);
                                    asm.Sub32(Tmp3, Tmp0);
                                    DefineGprResult(ins.Dest, Tmp3, false);
                                }
                                else
                                {
                                    if (constDiv < 0) asm.Neg32(Tmp0);
                                    DefineGprResult(ins.Dest, Tmp0, false);
                                }
                            }
                            else if (enableMagicDiv)
                            {
                                long m = (long)(ulong.MaxValue / ad + 1);
                                LoadGprInto(ins.Src0, Tmp3, false);
                                asm.Movsxd(X64Reg.Rax, Tmp3);
                                asm.MovImm64(Tmp1, m);
                                asm.ImulOne64(Tmp1);
                                asm.Mov32(Tmp0, Tmp3);
                                asm.Shr32Imm(Tmp0, 31);
                                asm.Add32(X64Reg.Rdx, Tmp0);
                                if (isRem)
                                {
                                    asm.ImulImm32(Tmp0, X64Reg.Rdx, (int)ad);
                                    asm.Sub32(Tmp3, Tmp0);
                                    DefineGprResult(ins.Dest, Tmp3, false);
                                }
                                else
                                {
                                    if (constDiv < 0) asm.Neg32(X64Reg.Rdx);
                                    DefineGprResult(ins.Dest, X64Reg.Rdx, false);
                                }
                            }
                            else
                            {
                                LoadGprInto(ins.Src0, X64Reg.Rax, false);
                                asm.Cdq();
                                asm.MovImm32(Tmp1, constDiv);
                                asm.Idiv32(Tmp1);
                                DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, false);
                            }
                        }
                    }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, false);
                        LoadGprInto(ins.Src1, Tmp1, false);
                        asm.Test32(Tmp1, Tmp1);
                        asm.Jcc(X64Cond.E, lblTrapDivZero);
                        int lblOk = asm.CreateLabel();
                        asm.CmpImm32(Tmp1, -1);
                        asm.Jcc(X64Cond.NE, lblOk);
                        asm.CmpImm32(Tmp0, int.MinValue);
                        asm.Jcc(X64Cond.E, lblTrapIntOverflow);
                        asm.BindLabel(lblOk);
                        asm.Cdq();
                        asm.Idiv32(Tmp1);
                        DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, false);
                    }
                    break;
                }

                case IrOp.DivUI32:
                case IrOp.RemUI32:
                {
                    bool isRem = ins.Op == IrOp.RemUI32;
                    if (IsConstI32(ins.Src0, out int cuDivL) && IsConstI32(ins.Src1, out int cuDivR))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cuDivR == 0) { asm.Jmp(lblTrapDivZero); DefineConstI32(ins.Dest, 0); }
                        else DefineConstI32(ins.Dest, isRem ? (int)((uint)cuDivL % (uint)cuDivR) : (int)((uint)cuDivL / (uint)cuDivR));
                    }
                    else if (IsConstI32(ins.Src1, out int constUDiv))
                    {
                        FreeValueIfDead(ins.Src1);
                        uint ud = (uint)constUDiv;
                        if (ud == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            asm.Jmp(lblTrapDivZero);
                            DefineConstI32(ins.Dest, 0);
                        }
                        else if (ud == 1)
                        {
                            if (isRem) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, 0); }
                            else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, false); CommitGprDest(ins.Dest, dst, df, false); }
                        }
                        else if ((ud & (ud - 1)) == 0)
                        {
                            int k = BitOperations.TrailingZeroCount(ud);
                            var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                            LoadGprInto(ins.Src0, dst, false);
                            if (isRem) asm.AndImm32(dst, (int)(ud - 1));
                            else asm.Shr32Imm(dst, (byte)k);
                            CommitGprDest(ins.Dest, dst, df, false);
                        }
                        else if (enableMagicDiv)
                        {
                            ulong m = ulong.MaxValue / ud + 1;
                            LoadGprInto(ins.Src0, Tmp3, false);
                            asm.Mov32(X64Reg.Rax, Tmp3);
                            asm.MovImm64(Tmp1, unchecked((long)m));
                            asm.MulOne64(Tmp1);
                            if (isRem)
                            {
                                asm.ImulImm32(Tmp0, X64Reg.Rdx, (int)ud);
                                asm.Sub32(Tmp3, Tmp0);
                                DefineGprResult(ins.Dest, Tmp3, false);
                            }
                            else
                            {
                                DefineGprResult(ins.Dest, X64Reg.Rdx, false);
                            }
                        }
                        else
                        {
                            LoadGprInto(ins.Src0, X64Reg.Rax, false);
                            asm.Xor32(X64Reg.Rdx, X64Reg.Rdx);
                            asm.MovImm32(Tmp1, (int)ud);
                            asm.Div32(Tmp1);
                            DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, false);
                        }
                    }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, false);
                        LoadGprInto(ins.Src1, Tmp1, false);
                        asm.Test32(Tmp1, Tmp1);
                        asm.Jcc(X64Cond.E, lblTrapDivZero);
                        asm.Xor32(X64Reg.Rdx, X64Reg.Rdx);
                        asm.Div32(Tmp1);
                        DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, false);
                    }
                    break;
                }

                case IrOp.NegI32:
                    if (IsConstI32(ins.Src0, out int na32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, unchecked(-na32)); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, false); asm.Neg32(dst); CommitGprDest(ins.Dest, dst, df, false); }
                    break;
                case IrOp.AndI32:
                    if (IsConstI32(ins.Src0, out int aa32) && IsConstI32(ins.Src1, out int ab32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, aa32 & ab32); }
                    else if (IsConstI32(ins.Src1, out int andImmR)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, false); FreeValueIfDead(ins.Src1); asm.AndImm32(dst, andImmR); CommitGprDest(ins.Dest, dst, df, false); }
                    else if (IsConstI32(ins.Src0, out int andImmL)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadGprInto(ins.Src1, dst, false); asm.AndImm32(dst, andImmL); CommitGprDest(ins.Dest, dst, df, false); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.And32(dst, rhs); CommitGprDest(ins.Dest, dst, df, false); }
                    break;
                case IrOp.OrI32:
                    if (IsConstI32(ins.Src0, out int oa32) && IsConstI32(ins.Src1, out int ob32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, oa32 | ob32); }
                    else if (IsConstI32(ins.Src1, out int orImmR)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, false); FreeValueIfDead(ins.Src1); asm.OrImm32(dst, orImmR); CommitGprDest(ins.Dest, dst, df, false); }
                    else if (IsConstI32(ins.Src0, out int orImmL)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadGprInto(ins.Src1, dst, false); asm.OrImm32(dst, orImmL); CommitGprDest(ins.Dest, dst, df, false); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Or32(dst, rhs); CommitGprDest(ins.Dest, dst, df, false); }
                    break;
                case IrOp.XorI32:
                    if (IsConstI32(ins.Src0, out int xa32) && IsConstI32(ins.Src1, out int xb32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, xa32 ^ xb32); }
                    else if (IsConstI32(ins.Src1, out int xorImmR)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, false); FreeValueIfDead(ins.Src1); asm.XorImm32(dst, xorImmR); CommitGprDest(ins.Dest, dst, df, false); }
                    else if (IsConstI32(ins.Src0, out int xorImmL)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadGprInto(ins.Src1, dst, false); asm.XorImm32(dst, xorImmL); CommitGprDest(ins.Dest, dst, df, false); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, false); var rhs = GetGprOrLoad(ins.Src1, Tmp1, false); asm.Xor32(dst, rhs); CommitGprDest(ins.Dest, dst, df, false); }
                    break;
                case IrOp.ShlI32:
                    if (IsConstI32(ins.Src0, out int la32) && IsConstI32(ins.Src1, out int lb32))
                    {
                        FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, la32 << (lb32 & 31));
                    }
                    else if (IsConstI32(ins.Src1, out int shlImm))
                    {
                        int sh = shlImm & 31;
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
                        else
                        {
                            var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                            LoadGprInto(ins.Src0, dst, false);
                            FreeValueIfDead(ins.Src1);
                            asm.Shl32Imm(dst, (byte)sh);
                            CommitGprDest(ins.Dest, dst, df, false);
                            if (fullBce && sh is >= 1 and <= 3 && ins.Dest >= 0)
                                shlConstInfo[ins.Dest] = new ShlConstInfo { IdxVal = ins.Src0, Shift = (byte)sh };
                        }
                    }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, false); LoadGprInto(ins.Src1, X64Reg.Rcx, false); asm.Shl32Cl(Tmp0); DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                case IrOp.ShrSI32:
                    if (IsConstI32(ins.Src0, out int ra32) && IsConstI32(ins.Src1, out int rb32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, ra32 >> (rb32 & 31)); }
                    else if (IsConstI32(ins.Src1, out int sarImm)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, false); FreeValueIfDead(ins.Src1); asm.Sar32Imm(dst, (byte)(sarImm & 31)); CommitGprDest(ins.Dest, dst, df, false); }
                    else { LoadGprInto(ins.Src0, Tmp0, false); LoadGprInto(ins.Src1, X64Reg.Rcx, false); asm.Sar32Cl(Tmp0); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.ShrUI32:
                    if (IsConstI32(ins.Src0, out int ua32) && IsConstI32(ins.Src1, out int ub32)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI32(ins.Dest, (int)((uint)ua32 >> (ub32 & 31))); }
                    else if (IsConstI32(ins.Src1, out int shrImm))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        LoadGprInto(ins.Src0, dst, false);
                        FreeValueIfDead(ins.Src1);
                        asm.Shr32Imm(dst, (byte)(shrImm & 31));
                        CommitGprDest(ins.Dest, dst, df, false);
                        if (fullBce && ins.Dest >= 0 && bufLenInfo[ins.Dest].BufIdPlusOne == 0
                            && bufLenInfo[ins.Src0].BufIdPlusOne != 0 && bufLenInfo[ins.Src0].SubConst == 0)
                        {
                            int totalShift = bufLenInfo[ins.Src0].Shift + (shrImm & 31);
                            if (totalShift <= 3)
                                bufLenInfo[ins.Dest] = new BufLenInfo { BufIdPlusOne = bufLenInfo[ins.Src0].BufIdPlusOne, Shift = (byte)totalShift, SubConst = 0 };
                        }
                    }
                    else { LoadGprInto(ins.Src0, Tmp0, false); LoadGprInto(ins.Src1, X64Reg.Rcx, false); asm.Shr32Cl(Tmp0); DefineGprResult(ins.Dest, Tmp0, false); }
                    break;
                case IrOp.ClzI32:
                    if (IsConstI32(ins.Src0, out int clz32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, BitOperations.LeadingZeroCount((uint)clz32)); }
                    else if (hasLzcnt)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var src = GetGprOrLoad(ins.Src0, dst, false);
                        if (dst != src) asm.Xor32(dst, dst);
                        asm.Lzcnt32(dst, src);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else
                    {
                        var src = GetGprOrLoad(ins.Src0, Tmp1, false);
                        asm.MovImm32(Tmp2, 63);
                        asm.Bsr32(Tmp0, src);
                        asm.Cmovcc32(X64Cond.E, Tmp0, Tmp2);
                        asm.XorImm32(Tmp0, 31);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                case IrOp.CtzI32:
                    if (IsConstI32(ins.Src0, out int ctz32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, BitOperations.TrailingZeroCount((uint)ctz32)); }
                    else if (hasTzcnt)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var src = GetGprOrLoad(ins.Src0, dst, false);
                        if (dst != src) asm.Xor32(dst, dst);
                        asm.Tzcnt32(dst, src);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else
                    {
                        var src = GetGprOrLoad(ins.Src0, Tmp1, false);
                        asm.MovImm32(Tmp2, 32);
                        asm.Bsf32(Tmp0, src);
                        asm.Cmovcc32(X64Cond.E, Tmp0, Tmp2);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                case IrOp.PopcntI32:
                    if (IsConstI32(ins.Src0, out int pop32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, BitOperations.PopCount((uint)pop32)); }
                    else if (hasPopcnt)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var src = GetGprOrLoad(ins.Src0, dst, false);
                        if (dst != src) asm.Xor32(dst, dst);
                        asm.Popcnt32(dst, src);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, false);
                        EmitSwarPopcnt32(Tmp0, Tmp1);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;

                // --- I64 ALU ---
                case IrOp.AddI64:
                    if (IsConstI64(ins.Src0, out long ca64) && IsConstI64(ins.Src1, out long cb64))
                    { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, unchecked(ca64 + cb64)); }
                    else if (IsConstI64(ins.Src1, out long a64Imm) && a64Imm >= int.MinValue && a64Imm <= int.MaxValue)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        if (enablePeepholes && vals[ins.Src0].Kind is ValKind.Gpr or ValKind.FixedGpr && (X64Reg)vals[ins.Src0].Reg != dst)
                        { var lhs = GetGprOrLoad(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.Lea(dst, lhs, (int)a64Imm); }
                        else
                        { LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.AddImm64(dst, (int)a64Imm); }
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else if (IsConstI64(ins.Src0, out long a64ImmL) && a64ImmL >= int.MinValue && a64ImmL <= int.MaxValue)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df);
                        FreeValueIfDead(ins.Src0);
                        if (enablePeepholes && vals[ins.Src1].Kind is ValKind.Gpr or ValKind.FixedGpr && (X64Reg)vals[ins.Src1].Reg != dst)
                        { var rhs = GetGprOrLoad(ins.Src1, dst, true); asm.Lea(dst, rhs, (int)a64ImmL); }
                        else
                        { LoadGprInto(ins.Src1, dst, true); asm.AddImm64(dst, (int)a64ImmL); }
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df);
                        if (enablePeepholes
                            && vals[ins.Src0].Kind is ValKind.Gpr or ValKind.FixedGpr
                            && vals[ins.Src1].Kind is ValKind.Gpr or ValKind.FixedGpr
                            && (X64Reg)vals[ins.Src0].Reg != dst
                            && (X64Reg)vals[ins.Src1].Reg != dst)
                        { var lhs = GetGprOrLoad(ins.Src0, dst, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.LeaSib(dst, lhs, rhs); }
                        else
                        { LoadGprInto(ins.Src0, dst, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Add64(dst, rhs); }
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    break;
                case IrOp.SubI64:
                    if (IsConstI64(ins.Src0, out long sa64) && IsConstI64(ins.Src1, out long sb64))
                    { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, unchecked(sa64 - sb64)); }
                    else if (IsConstI64(ins.Src1, out long s64Imm) && s64Imm >= int.MinValue && s64Imm <= int.MaxValue)
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.SubImm64(dst, (int)s64Imm); CommitGprDest(ins.Dest, dst, df, true); }
                    else
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Sub64(dst, rhs); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.MulI64:
                    if (IsConstI64(ins.Src0, out long ma64) && IsConstI64(ins.Src1, out long mb64))
                    { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, unchecked(ma64 * mb64)); }
                    else if (IsConstI64(ins.Src1, out long m64ImmR) && m64ImmR >= int.MinValue && m64ImmR <= int.MaxValue)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var lhs = GetGprOrLoad(ins.Src0, dst, true);
                        FreeValueIfDead(ins.Src1);
                        if (enablePeepholes && m64ImmR is 3 or 5 or 9)
                            asm.LeaSib(dst, lhs, lhs, m64ImmR == 3 ? 1 : (m64ImmR == 5 ? 2 : 3));
                        else
                            asm.ImulImm64(dst, lhs, (int)m64ImmR);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else if (IsConstI64(ins.Src0, out long m64ImmL) && m64ImmL >= int.MinValue && m64ImmL <= int.MaxValue)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df);
                        FreeValueIfDead(ins.Src0);
                        var rhs = GetGprOrLoad(ins.Src1, dst, true);
                        if (enablePeepholes && m64ImmL is 3 or 5 or 9)
                            asm.LeaSib(dst, rhs, rhs, m64ImmL == 3 ? 1 : (m64ImmL == 5 ? 2 : 3));
                        else
                            asm.ImulImm64(dst, rhs, (int)m64ImmL);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Imul64(dst, rhs); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.DivSI64:
                case IrOp.RemSI64:
                {
                    bool isRem = ins.Op == IrOp.RemSI64;
                    if (IsConstI64(ins.Src0, out long cDiv64L) && IsConstI64(ins.Src1, out long cDiv64R))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cDiv64R == 0) { asm.Jmp(lblTrapDivZero); DefineConstI64(ins.Dest, 0); }
                        else if (cDiv64L == long.MinValue && cDiv64R == -1) { asm.Jmp(lblTrapIntOverflow); DefineConstI64(ins.Dest, 0); }
                        else DefineConstI64(ins.Dest, isRem ? (cDiv64L % cDiv64R) : (cDiv64L / cDiv64R));
                    }
                    else if (IsConstI64(ins.Src1, out long constDiv64))
                    {
                        FreeValueIfDead(ins.Src1);
                        if (constDiv64 == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            asm.Jmp(lblTrapDivZero);
                            DefineConstI64(ins.Dest, 0);
                        }
                        else if (constDiv64 == 1)
                        {
                            if (isRem) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, 0); }
                            else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); CommitGprDest(ins.Dest, dst, df, true); }
                        }
                        else if (constDiv64 == -1)
                        {
                            LoadGprInto(ins.Src0, Tmp0, true);
                            asm.MovImm64(Tmp3, long.MinValue);
                            asm.Cmp64(Tmp0, Tmp3);
                            asm.Jcc(X64Cond.E, lblTrapIntOverflow);
                            if (isRem) DefineConstI64(ins.Dest, 0);
                            else { asm.Neg64(Tmp0); DefineGprResult(ins.Dest, Tmp0, true); }
                        }
                        else if (constDiv64 > 1 && (constDiv64 & (constDiv64 - 1)) == 0)
                        {
                            int k = BitOperations.TrailingZeroCount((ulong)constDiv64);
                            LoadGprInto(ins.Src0, Tmp3, true);
                            asm.Mov64(Tmp0, Tmp3);
                            asm.Sar64Imm(Tmp0, 63);
                            asm.Shr64Imm(Tmp0, (byte)(64 - k));
                            asm.Add64(Tmp0, Tmp3);
                            asm.Sar64Imm(Tmp0, (byte)k);
                            if (isRem)
                            {
                                asm.Shl64Imm(Tmp0, (byte)k);
                                asm.Sub64(Tmp3, Tmp0);
                                DefineGprResult(ins.Dest, Tmp3, true);
                            }
                            else
                            {
                                DefineGprResult(ins.Dest, Tmp0, true);
                            }
                        }
                        else
                        {
                            // Non-zero constant divisor != -1: elide both DivideByZero and IntegerOverflow checks!
                            LoadGprInto(ins.Src0, Tmp0, true);
                            asm.MovImm64(Tmp1, constDiv64);
                            asm.Cqo();
                            asm.Idiv64(Tmp1);
                            DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, true);
                        }
                    }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, true);
                        LoadGprInto(ins.Src1, Tmp1, true);
                        asm.Test64(Tmp1, Tmp1);
                        asm.Jcc(X64Cond.E, lblTrapDivZero);
                        int lblOk = asm.CreateLabel();
                        asm.CmpImm64(Tmp1, -1);
                        asm.Jcc(X64Cond.NE, lblOk);
                        asm.MovImm64(Tmp3, long.MinValue);
                        asm.Cmp64(Tmp0, Tmp3);
                        asm.Jcc(X64Cond.E, lblTrapIntOverflow);
                        asm.BindLabel(lblOk);
                        asm.Cqo();
                        asm.Idiv64(Tmp1);
                        DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, true);
                    }
                    break;
                }

                case IrOp.DivUI64:
                case IrOp.RemUI64:
                {
                    bool isRem = ins.Op == IrOp.RemUI64;
                    if (IsConstI64(ins.Src0, out long cuDiv64L) && IsConstI64(ins.Src1, out long cuDiv64R))
                    {
                        FreeValueIfDead(ins.Src0);
                        FreeValueIfDead(ins.Src1);
                        if (cuDiv64R == 0) { asm.Jmp(lblTrapDivZero); DefineConstI64(ins.Dest, 0); }
                        else DefineConstI64(ins.Dest, isRem ? (long)((ulong)cuDiv64L % (ulong)cuDiv64R) : (long)((ulong)cuDiv64L / (ulong)cuDiv64R));
                    }
                    else if (IsConstI64(ins.Src1, out long constUDiv64))
                    {
                        FreeValueIfDead(ins.Src1);
                        ulong ud = (ulong)constUDiv64;
                        if (ud == 0)
                        {
                            FreeValueIfDead(ins.Src0);
                            asm.Jmp(lblTrapDivZero);
                            DefineConstI64(ins.Dest, 0);
                        }
                        else if (ud == 1)
                        {
                            if (isRem) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, 0); }
                            else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); CommitGprDest(ins.Dest, dst, df, true); }
                        }
                        else if ((ud & (ud - 1)) == 0)
                        {
                            int k = BitOperations.TrailingZeroCount(ud);
                            var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                            LoadGprInto(ins.Src0, dst, true);
                            if (isRem)
                            {
                                ulong mask = ud - 1;
                                if (mask <= int.MaxValue) asm.AndImm64(dst, (int)mask);
                                else { asm.MovImm64(Tmp1, (long)mask); asm.And64(dst, Tmp1); }
                            }
                            else
                            {
                                asm.Shr64Imm(dst, (byte)k);
                            }
                            CommitGprDest(ins.Dest, dst, df, true);
                        }
                        else
                        {
                            LoadGprInto(ins.Src0, Tmp0, true);
                            asm.MovImm64(Tmp1, constUDiv64);
                            asm.Xor32(X64Reg.Rdx, X64Reg.Rdx);
                            asm.Div64(Tmp1);
                            DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, true);
                        }
                    }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, true);
                        LoadGprInto(ins.Src1, Tmp1, true);
                        asm.Test64(Tmp1, Tmp1);
                        asm.Jcc(X64Cond.E, lblTrapDivZero);
                        asm.Xor32(X64Reg.Rdx, X64Reg.Rdx);
                        asm.Div64(Tmp1);
                        DefineGprResult(ins.Dest, isRem ? X64Reg.Rdx : X64Reg.Rax, true);
                    }
                    break;
                }

                case IrOp.NegI64:
                    if (IsConstI64(ins.Src0, out long na64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, unchecked(-na64)); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); asm.Neg64(dst); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.AndI64:
                    if (IsConstI64(ins.Src0, out long aa64) && IsConstI64(ins.Src1, out long ab64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, aa64 & ab64); }
                    else if (IsConstI64(ins.Src1, out long and64R) && and64R >= int.MinValue && and64R <= int.MaxValue)
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.AndImm64(dst, (int)and64R); CommitGprDest(ins.Dest, dst, df, true); }
                    else if (IsConstI64(ins.Src0, out long and64L) && and64L >= int.MinValue && and64L <= int.MaxValue)
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadGprInto(ins.Src1, dst, true); asm.AndImm64(dst, (int)and64L); CommitGprDest(ins.Dest, dst, df, true); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.And64(dst, rhs); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.OrI64:
                    if (IsConstI64(ins.Src0, out long oa64) && IsConstI64(ins.Src1, out long ob64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, oa64 | ob64); }
                    else if (IsConstI64(ins.Src1, out long or64R) && or64R >= int.MinValue && or64R <= int.MaxValue)
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.OrImm64(dst, (int)or64R); CommitGprDest(ins.Dest, dst, df, true); }
                    else if (IsConstI64(ins.Src0, out long or64L) && or64L >= int.MinValue && or64L <= int.MaxValue)
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadGprInto(ins.Src1, dst, true); asm.OrImm64(dst, (int)or64L); CommitGprDest(ins.Dest, dst, df, true); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Or64(dst, rhs); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.XorI64:
                    if (IsConstI64(ins.Src0, out long xa64) && IsConstI64(ins.Src1, out long xb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, xa64 ^ xb64); }
                    else if (IsConstI64(ins.Src1, out long xor64R) && xor64R >= int.MinValue && xor64R <= int.MaxValue)
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.XorImm64(dst, (int)xor64R); CommitGprDest(ins.Dest, dst, df, true); }
                    else if (IsConstI64(ins.Src0, out long xor64L) && xor64L >= int.MinValue && xor64L <= int.MaxValue)
                    { var dst = PrepareGprDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadGprInto(ins.Src1, dst, true); asm.XorImm64(dst, (int)xor64L); CommitGprDest(ins.Dest, dst, df, true); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadGprInto(ins.Src0, dst, true); var rhs = GetGprOrLoad(ins.Src1, Tmp1, true); asm.Xor64(dst, rhs); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.ShlI64:
                    if (IsConstI64(ins.Src0, out long la64) && IsConstI64(ins.Src1, out long lb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, la64 << ((int)lb64 & 63)); }
                    else if (IsConstI64(ins.Src1, out long s64l)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.Shl64Imm(dst, (byte)((int)s64l & 63)); CommitGprDest(ins.Dest, dst, df, true); }
                    else { LoadGprInto(ins.Src0, Tmp0, true); LoadGprInto(ins.Src1, X64Reg.Rcx, true); asm.Shl64Cl(Tmp0); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.ShrSI64:
                    if (IsConstI64(ins.Src0, out long ra64) && IsConstI64(ins.Src1, out long rb64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, ra64 >> ((int)rb64 & 63)); }
                    else if (IsConstI64(ins.Src1, out long s64sar)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.Sar64Imm(dst, (byte)((int)s64sar & 63)); CommitGprDest(ins.Dest, dst, df, true); }
                    else { LoadGprInto(ins.Src0, Tmp0, true); LoadGprInto(ins.Src1, X64Reg.Rcx, true); asm.Sar64Cl(Tmp0); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.ShrUI64:
                    if (IsConstI64(ins.Src0, out long ua64) && IsConstI64(ins.Src1, out long ub64)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstI64(ins.Dest, (long)((ulong)ua64 >> ((int)ub64 & 63))); }
                    else if (IsConstI64(ins.Src1, out long s64u)) { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadGprInto(ins.Src0, dst, true); FreeValueIfDead(ins.Src1); asm.Shr64Imm(dst, (byte)((int)s64u & 63)); CommitGprDest(ins.Dest, dst, df, true); }
                    else { LoadGprInto(ins.Src0, Tmp0, true); LoadGprInto(ins.Src1, X64Reg.Rcx, true); asm.Shr64Cl(Tmp0); DefineGprResult(ins.Dest, Tmp0, true); }
                    break;
                case IrOp.ClzI64:
                    if (IsConstI64(ins.Src0, out long clz64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, BitOperations.LeadingZeroCount((ulong)clz64)); }
                    else if (hasLzcnt)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var src = GetGprOrLoad(ins.Src0, dst, true);
                        if (dst != src) asm.Xor32(dst, dst);
                        asm.Lzcnt64(dst, src);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    {
                        var src = GetGprOrLoad(ins.Src0, Tmp1, true);
                        asm.MovImm32(Tmp2, 127);
                        asm.Bsr64(Tmp0, src);
                        asm.Cmovcc64(X64Cond.E, Tmp0, Tmp2);
                        asm.XorImm32(Tmp0, 63);
                        DefineGprResult(ins.Dest, Tmp0, true);
                    }
                    break;
                case IrOp.CtzI64:
                    if (IsConstI64(ins.Src0, out long ctz64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, BitOperations.TrailingZeroCount((ulong)ctz64)); }
                    else if (hasTzcnt)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var src = GetGprOrLoad(ins.Src0, dst, true);
                        if (dst != src) asm.Xor32(dst, dst);
                        asm.Tzcnt64(dst, src);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    {
                        var src = GetGprOrLoad(ins.Src0, Tmp1, true);
                        asm.MovImm32(Tmp2, 64);
                        asm.Bsf64(Tmp0, src);
                        asm.Cmovcc64(X64Cond.E, Tmp0, Tmp2);
                        DefineGprResult(ins.Dest, Tmp0, true);
                    }
                    break;
                case IrOp.PopcntI64:
                    if (IsConstI64(ins.Src0, out long pop64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, BitOperations.PopCount((ulong)pop64)); }
                    else if (hasPopcnt)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        var src = GetGprOrLoad(ins.Src0, dst, true);
                        if (dst != src) asm.Xor32(dst, dst);
                        asm.Popcnt64(dst, src);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    {
                        LoadGprInto(ins.Src0, Tmp0, true);
                        asm.Mov64(Tmp2, Tmp0);
                        asm.Shr64Imm(Tmp2, 32);
                        EmitSwarPopcnt32(Tmp0, Tmp1);
                        EmitSwarPopcnt32(Tmp2, Tmp1);
                        asm.Add32(Tmp0, Tmp2);
                        DefineGprResult(ins.Dest, Tmp0, true);
                    }
                    break;

                // --- Branchless Select ---
                case IrOp.SelectI32:
                case IrOp.SelectI64:
                case IrOp.SelectObj:
                {
                    bool is64 = ins.Op is IrOp.SelectI64 or IrOp.SelectObj;
                    if (IsConstI32(ins.Src0, out int cCond))
                    {
                        FreeValueIfDead(ins.Src0);
                        int chosen = cCond != 0 ? ins.Src1 : ins.Src2;
                        int dropped = cCond != 0 ? ins.Src2 : ins.Src1;
                        FreeValueIfDead(dropped);
                        if (!is64 && IsConstI32(chosen, out int ci32)) { FreeValueIfDead(chosen); DefineConstI32(ins.Dest, ci32); }
                        else if (is64 && IsConstI64(chosen, out long ci64)) { FreeValueIfDead(chosen); DefineConstI64(ins.Dest, ci64); }
                        else
                        {
                            var dst = PrepareGprDest(ins.Dest, i, chosen, -1, out bool df);
                            LoadGprInto(chosen, dst, is64);
                            CommitGprDest(ins.Dest, dst, df, is64);
                        }
                    }
                    else
                    {
                        // Load all three operands BEFORE Test32 because MovImm(0) uses Xor32 which modifies EFLAGS!
                        LoadGprInto(ins.Src2, Tmp0, is64);
                        var trueReg = GetGprOrLoad(ins.Src1, Tmp1, is64);
                        var condReg = GetGprOrLoad(ins.Src0, Tmp2, false);
                        asm.Test32(condReg, condReg);
                        if (is64) asm.Cmovcc64(X64Cond.NE, Tmp0, trueReg);
                        else asm.Cmovcc32(X64Cond.NE, Tmp0, trueReg);
                        DefineGprResult(ins.Dest, Tmp0, is64);
                    }
                    break;
                }

                case IrOp.SelectF32:
                {
                    if (IsConstI32(ins.Src0, out int cCondF32))
                    {
                        FreeValueIfDead(ins.Src0);
                        int chosen = cCondF32 != 0 ? ins.Src1 : ins.Src2;
                        int dropped = cCondF32 != 0 ? ins.Src2 : ins.Src1;
                        FreeValueIfDead(dropped);
                        if (IsConstF32(chosen, out float cf32)) { FreeValueIfDead(chosen); DefineConstF32(ins.Dest, cf32); }
                        else
                        {
                            var dst = PrepareXmmDest(ins.Dest, i, chosen, -1, out bool df);
                            LoadXmmInto(chosen, dst);
                            CommitXmmDest(ins.Dest, dst, df);
                        }
                    }
                    else
                    {
                        if (IsConstF32Bits(ins.Src2, out int fBits)) { FreeValueIfDead(ins.Src2); asm.MovImm32(Tmp0, fBits); }
                        else { var fx = GetXmmOrLoad(ins.Src2, FpTmp0); asm.MovdGpr32FromXmm(Tmp0, fx); }

                        if (IsConstF32Bits(ins.Src1, out int tBits)) { FreeValueIfDead(ins.Src1); asm.MovImm32(Tmp1, tBits); }
                        else { var tx = GetXmmOrLoad(ins.Src1, FpTmp0); asm.MovdGpr32FromXmm(Tmp1, tx); }

                        var condReg = GetGprOrLoad(ins.Src0, Tmp2, false);
                        asm.Test32(condReg, condReg);
                        asm.Cmovcc32(X64Cond.NE, Tmp0, Tmp1);
                        var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovdXmmFromGpr32(dst, Tmp0);
                        CommitXmmDest(ins.Dest, dst, df);
                    }
                    break;
                }

                case IrOp.SelectF64:
                {
                    if (IsConstI32(ins.Src0, out int cCondF64))
                    {
                        FreeValueIfDead(ins.Src0);
                        int chosen = cCondF64 != 0 ? ins.Src1 : ins.Src2;
                        int dropped = cCondF64 != 0 ? ins.Src2 : ins.Src1;
                        FreeValueIfDead(dropped);
                        if (IsConstF64(chosen, out double cf64)) { FreeValueIfDead(chosen); DefineConstF64(ins.Dest, cf64); }
                        else
                        {
                            var dst = PrepareXmmDest(ins.Dest, i, chosen, -1, out bool df);
                            LoadXmmInto(chosen, dst);
                            CommitXmmDest(ins.Dest, dst, df);
                        }
                    }
                    else
                    {
                        if (IsConstF64Bits(ins.Src2, out long fBits)) { FreeValueIfDead(ins.Src2); asm.MovImm64(Tmp0, fBits); }
                        else { var fx = GetXmmOrLoad(ins.Src2, FpTmp0); asm.MovqGprFromXmm(Tmp0, fx); }

                        if (IsConstF64Bits(ins.Src1, out long tBits)) { FreeValueIfDead(ins.Src1); asm.MovImm64(Tmp1, tBits); }
                        else { var tx = GetXmmOrLoad(ins.Src1, FpTmp0); asm.MovqGprFromXmm(Tmp1, tx); }

                        var condReg = GetGprOrLoad(ins.Src0, Tmp2, false);
                        asm.Test32(condReg, condReg);
                        asm.Cmovcc64(X64Cond.NE, Tmp0, Tmp1);
                        var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovqXmmFromGpr(dst, Tmp0);
                        CommitXmmDest(ins.Dest, dst, df);
                    }
                    break;
                }

                // --- F32 ALU & Math ---
                case IrOp.AddF32:
                    if (IsConstF32(ins.Src0, out float f32a0) && IsConstF32(ins.Src1, out float f32b0)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, f32a0 + f32b0); }
                    else if (IsConstF32Bits(ins.Src1, out int add32R)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.AddssRipLabel(dst, GetF32ConstLabel(add32R)); CommitXmmDest(ins.Dest, dst, df); }
                    else if (IsConstF32Bits(ins.Src0, out int add32L)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadXmmInto(ins.Src1, dst); asm.AddssRipLabel(dst, GetF32ConstLabel(add32L)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Addss(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.SubF32:
                    if (IsConstF32(ins.Src0, out float f32a1) && IsConstF32(ins.Src1, out float f32b1)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, f32a1 - f32b1); }
                    else if (IsConstF32Bits(ins.Src1, out int sub32R)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.SubssRipLabel(dst, GetF32ConstLabel(sub32R)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Subss(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.MulF32:
                    if (IsConstF32(ins.Src0, out float f32a2) && IsConstF32(ins.Src1, out float f32b2)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, f32a2 * f32b2); }
                    else if (IsConstF32Bits(ins.Src1, out int mul32R)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.MulssRipLabel(dst, GetF32ConstLabel(mul32R)); CommitXmmDest(ins.Dest, dst, df); }
                    else if (IsConstF32Bits(ins.Src0, out int mul32L)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadXmmInto(ins.Src1, dst); asm.MulssRipLabel(dst, GetF32ConstLabel(mul32L)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Mulss(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.DivF32:
                    if (IsConstF32(ins.Src0, out float f32a3) && IsConstF32(ins.Src1, out float f32b3)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, f32a3 / f32b3); }
                    else if (IsConstF32Bits(ins.Src1, out int div32R)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.DivssRipLabel(dst, GetF32ConstLabel(div32R)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Divss(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.NegF32:
                {
                    if (IsConstF32(ins.Src0, out float fn32)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, -fn32); break; }
                    if (negMaskF32Label < 0) negMaskF32Label = asm.CreateLabel();
                    var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df);
                    LoadXmmInto(ins.Src0, dst);
                    asm.XorpsRipLabel(dst, negMaskF32Label);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.AbsF32:
                {
                    if (IsConstF32(ins.Src0, out float fabs32)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, MathF.Abs(fabs32)); break; }
                    if (absMaskF32Label < 0) absMaskF32Label = asm.CreateLabel();
                    var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df);
                    LoadXmmInto(ins.Src0, dst);
                    asm.AndpsRipLabel(dst, absMaskF32Label);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.SqrtF32:
                {
                    var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df);
                    var src = GetXmmOrLoad(ins.Src0, dst);
                    asm.Sqrtss(dst, src);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.FloorF32:
                    if (hasSse41) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetXmmOrLoad(ins.Src0, dst); asm.Roundss(dst, src, 1); CommitXmmDest(ins.Dest, dst, df); }
                    else
                    {
                        LoadXmmInto(ins.Src0, FpTmp0); SpillAllLiveRegs();
                        asm.MovdGpr32FromXmm(Tmp0, FpTmp0); asm.Xor32(Tmp1, Tmp1); asm.Xor32(Tmp2, Tmp2);
                        EmitCallBuiltInHelper(BuiltInHelperIndex.FloorF32);
                        asm.MovdXmmFromGpr32(FpTmp0, X64Reg.Rax); DefineXmmResult(ins.Dest, FpTmp0);
                    }
                    break;
                case IrOp.CeilF32:
                    if (hasSse41) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetXmmOrLoad(ins.Src0, dst); asm.Roundss(dst, src, 2); CommitXmmDest(ins.Dest, dst, df); }
                    else
                    {
                        LoadXmmInto(ins.Src0, FpTmp0); SpillAllLiveRegs();
                        asm.MovdGpr32FromXmm(Tmp0, FpTmp0); asm.Xor32(Tmp1, Tmp1); asm.Xor32(Tmp2, Tmp2);
                        EmitCallBuiltInHelper(BuiltInHelperIndex.CeilF32);
                        asm.MovdXmmFromGpr32(FpTmp0, X64Reg.Rax); DefineXmmResult(ins.Dest, FpTmp0);
                    }
                    break;
                case IrOp.MinF32:
                    if (IsConstF32(ins.Src0, out float min32L) && IsConstF32(ins.Src1, out float min32R)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, min32L < min32R ? min32L : min32R); }
                    else if (IsConstF32Bits(ins.Src1, out int min32BitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.MinssRipLabel(dst, GetF32ConstLabel(min32BitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Minss(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.MaxF32:
                    if (IsConstF32(ins.Src0, out float max32L) && IsConstF32(ins.Src1, out float max32R)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF32(ins.Dest, max32L > max32R ? max32L : max32R); }
                    else if (IsConstF32Bits(ins.Src1, out int max32BitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.MaxssRipLabel(dst, GetF32ConstLabel(max32BitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Maxss(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.FmaF32:
                {
                    if (IsConstF32(ins.Src0, out float fma32A) && IsConstF32(ins.Src1, out float fma32B) && IsConstF32(ins.Src2, out float fma32C))
                    {
                        FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); FreeValueIfDead(ins.Src2);
                        DefineConstF32(ins.Dest, MathF.FusedMultiplyAdd(fma32A, fma32B, fma32C));
                    }
                    else if (hasFma)
                    {
                        LoadXmmInto(ins.Src0, FpTmp0);
                        var mulReg = GetXmmOrLoad(ins.Src1, FpTmp1);
                        ref var addSt = ref vals[ins.Src2];
                        if (addSt.Kind is ValKind.Xmm or ValKind.FixedXmm)
                        {
                            var addReg = (X64Xmm)addSt.Reg;
                            FreeValueIfDead(ins.Src2);
                            asm.Vfmadd213ss(FpTmp0, mulReg, addReg);
                        }
                        else if (addSt.Kind == ValKind.ConstF32)
                        {
                            int cBits = (int)addSt.ConstVal;
                            FreeValueIfDead(ins.Src2);
                            asm.Vfmadd213ssRipLabel(FpTmp0, mulReg, GetF32ConstLabel(cBits));
                        }
                        else
                        {
                            int disp = addSt.StackDisp;
                            FreeValueIfDead(ins.Src2);
                            asm.Vfmadd213ssMem(FpTmp0, mulReg, frameBase, disp);
                        }
                        DefineXmmResult(ins.Dest, FpTmp0);
                    }
                    else
                    {
                        var cXmm = GetXmmOrLoad(ins.Src2, FpTmp0);
                        asm.MovdGpr32FromXmm(Tmp2, cXmm);
                        LoadXmmInto(ins.Src0, X64Xmm.Xmm0);
                        LoadXmmInto(ins.Src1, X64Xmm.Xmm1);
                        SpillAllLiveRegs();
                        asm.MovdXmmFromGpr32(X64Xmm.Xmm2, Tmp2);
                        asm.MovImm64(Tmp0, NativeMathTable.GetFunctionPointer(IrOp.FmaF32));
                        asm.CallReg(Tmp0);
                        DefineXmmResult(ins.Dest, X64Xmm.Xmm0);
                    }
                    break;
                }

                // --- F64 ALU (compute-in-place dest + constant folding + RIP-relative memory operands) ---
                case IrOp.AddF64:
                    if (IsConstF64(ins.Src0, out double fa0) && IsConstF64(ins.Src1, out double fb0)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa0 + fb0); }
                    else if (IsConstF64Bits(ins.Src1, out long addBitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.AddsdRipLabel(dst, GetF64ConstLabel(addBitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else if (IsConstF64Bits(ins.Src0, out long addBitsL)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadXmmInto(ins.Src1, dst); asm.AddsdRipLabel(dst, GetF64ConstLabel(addBitsL)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Addsd(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.SubF64:
                    if (IsConstF64(ins.Src0, out double fa1) && IsConstF64(ins.Src1, out double fb1)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa1 - fb1); }
                    else if (IsConstF64Bits(ins.Src1, out long subBitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.SubsdRipLabel(dst, GetF64ConstLabel(subBitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Subsd(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.MulF64:
                    if (IsConstF64(ins.Src0, out double fa2) && IsConstF64(ins.Src1, out double fb2)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa2 * fb2); }
                    else if (IsConstF64Bits(ins.Src1, out long mulBitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.MulsdRipLabel(dst, GetF64ConstLabel(mulBitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else if (IsConstF64Bits(ins.Src0, out long mulBitsL)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src1, -1, out bool df); FreeValueIfDead(ins.Src0); LoadXmmInto(ins.Src1, dst); asm.MulsdRipLabel(dst, GetF64ConstLabel(mulBitsL)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Mulsd(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.DivF64:
                    if (IsConstF64(ins.Src0, out double fa3) && IsConstF64(ins.Src1, out double fb3)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, fa3 / fb3); }
                    else if (IsConstF64Bits(ins.Src1, out long divBitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.DivsdRipLabel(dst, GetF64ConstLabel(divBitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Divsd(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.NegF64:
                {
                    if (IsConstF64(ins.Src0, out double fn0)) { FreeValueIfDead(ins.Src0); DefineConstF64(ins.Dest, -fn0); break; }
                    if (negMaskLabel < 0) negMaskLabel = asm.CreateLabel();
                    var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df);
                    LoadXmmInto(ins.Src0, dst);
                    asm.XorpdRipLabel(dst, negMaskLabel);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.AbsF64:
                {
                    if (IsConstF64(ins.Src0, out double fabs0)) { FreeValueIfDead(ins.Src0); DefineConstF64(ins.Dest, Math.Abs(fabs0)); break; }
                    if (absMaskLabel < 0) absMaskLabel = asm.CreateLabel();
                    var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df);
                    LoadXmmInto(ins.Src0, dst);
                    asm.AndpdRipLabel(dst, absMaskLabel);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.SqrtF64:
                {
                    var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df);
                    var src = GetXmmOrLoad(ins.Src0, dst);
                    asm.Sqrtsd(dst, src);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.FloorF64:
                    if (hasSse41) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetXmmOrLoad(ins.Src0, dst); asm.Roundsd(dst, src, 1); CommitXmmDest(ins.Dest, dst, df); }
                    else
                    {
                        LoadXmmInto(ins.Src0, FpTmp0); SpillAllLiveRegs();
                        asm.MovqGprFromXmm(Tmp0, FpTmp0); asm.Xor32(Tmp1, Tmp1); asm.Xor32(Tmp2, Tmp2);
                        EmitCallBuiltInHelper(BuiltInHelperIndex.FloorF64);
                        asm.MovqXmmFromGpr(FpTmp0, X64Reg.Rax); DefineXmmResult(ins.Dest, FpTmp0);
                    }
                    break;
                case IrOp.CeilF64:
                    if (hasSse41) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetXmmOrLoad(ins.Src0, dst); asm.Roundsd(dst, src, 2); CommitXmmDest(ins.Dest, dst, df); }
                    else
                    {
                        LoadXmmInto(ins.Src0, FpTmp0); SpillAllLiveRegs();
                        asm.MovqGprFromXmm(Tmp0, FpTmp0); asm.Xor32(Tmp1, Tmp1); asm.Xor32(Tmp2, Tmp2);
                        EmitCallBuiltInHelper(BuiltInHelperIndex.CeilF64);
                        asm.MovqXmmFromGpr(FpTmp0, X64Reg.Rax); DefineXmmResult(ins.Dest, FpTmp0);
                    }
                    break;
                case IrOp.MinF64:
                    if (IsConstF64(ins.Src0, out double minL) && IsConstF64(ins.Src1, out double minR)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, minL < minR ? minL : minR); }
                    else if (IsConstF64Bits(ins.Src1, out long minBitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.MinsdRipLabel(dst, GetF64ConstLabel(minBitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Minsd(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.MaxF64:
                    if (IsConstF64(ins.Src0, out double maxL) && IsConstF64(ins.Src1, out double maxR)) { FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); DefineConstF64(ins.Dest, maxL > maxR ? maxL : maxR); }
                    else if (IsConstF64Bits(ins.Src1, out long maxBitsR)) { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); LoadXmmInto(ins.Src0, dst); FreeValueIfDead(ins.Src1); asm.MaxsdRipLabel(dst, GetF64ConstLabel(maxBitsR)); CommitXmmDest(ins.Dest, dst, df); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, ins.Src1, out bool df); LoadXmmInto(ins.Src0, dst); var rhs = GetXmmOrLoad(ins.Src1, FpTmp1); asm.Maxsd(dst, rhs); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.FmaF64:
                {
                    if (IsConstF64(ins.Src0, out double fma64A) && IsConstF64(ins.Src1, out double fma64B) && IsConstF64(ins.Src2, out double fma64C))
                    {
                        FreeValueIfDead(ins.Src0); FreeValueIfDead(ins.Src1); FreeValueIfDead(ins.Src2);
                        DefineConstF64(ins.Dest, Math.FusedMultiplyAdd(fma64A, fma64B, fma64C));
                    }
                    else if (hasFma)
                    {
                        LoadXmmInto(ins.Src0, FpTmp0);
                        var mulReg = GetXmmOrLoad(ins.Src1, FpTmp1);
                        ref var addSt = ref vals[ins.Src2];
                        if (addSt.Kind is ValKind.Xmm or ValKind.FixedXmm)
                        {
                            var addReg = (X64Xmm)addSt.Reg;
                            FreeValueIfDead(ins.Src2);
                            asm.Vfmadd213sd(FpTmp0, mulReg, addReg);
                        }
                        else if (addSt.Kind == ValKind.ConstF64)
                        {
                            long cBits = addSt.ConstVal;
                            FreeValueIfDead(ins.Src2);
                            asm.Vfmadd213sdRipLabel(FpTmp0, mulReg, GetF64ConstLabel(cBits));
                        }
                        else
                        {
                            int disp = addSt.StackDisp;
                            FreeValueIfDead(ins.Src2);
                            asm.Vfmadd213sdMem(FpTmp0, mulReg, frameBase, disp);
                        }
                        DefineXmmResult(ins.Dest, FpTmp0);
                    }
                    else
                    {
                        var cXmm = GetXmmOrLoad(ins.Src2, FpTmp0);
                        asm.MovqGprFromXmm(Tmp2, cXmm);
                        LoadXmmInto(ins.Src0, X64Xmm.Xmm0);
                        LoadXmmInto(ins.Src1, X64Xmm.Xmm1);
                        SpillAllLiveRegs();
                        asm.MovqXmmFromGpr(X64Xmm.Xmm2, Tmp2);
                        asm.MovImm64(Tmp0, NativeMathTable.GetFunctionPointer(IrOp.FmaF64));
                        asm.CallReg(Tmp0);
                        DefineXmmResult(ins.Dest, X64Xmm.Xmm0);
                    }
                    break;
                }
                case IrOp.SinF64: case IrOp.CosF64: case IrOp.TanF64:
                case IrOp.AsinF64: case IrOp.AcosF64: case IrOp.AtanF64:
                case IrOp.SinhF64: case IrOp.CoshF64: case IrOp.TanhF64:
                case IrOp.ExpF64: case IrOp.LogF64: case IrOp.Log10F64: case IrOp.Log2F64:
                    LoadXmmInto(ins.Src0, X64Xmm.Xmm0);
                    SpillAllLiveRegs();
                    asm.MovImm64(Tmp0, NativeMathTable.GetFunctionPointer(ins.Op));
                    asm.CallReg(Tmp0);
                    DefineXmmResult(ins.Dest, X64Xmm.Xmm0);
                    break;
                case IrOp.PowF64:
                case IrOp.Atan2F64:
                    LoadXmmInto(ins.Src0, X64Xmm.Xmm0);
                    LoadXmmInto(ins.Src1, X64Xmm.Xmm1);
                    SpillAllLiveRegs();
                    asm.MovImm64(Tmp0, NativeMathTable.GetFunctionPointer(ins.Op));
                    asm.CallReg(Tmp0);
                    DefineXmmResult(ins.Dest, X64Xmm.Xmm0);
                    break;

                // --- Conversions & Bitcasts ---
                case IrOp.I32ToI64:
                    if (IsConstI32(ins.Src0, out int c32to64)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, c32to64); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetGprOrLoad(ins.Src0, dst, false); asm.Movsxd(dst, src); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.I32ToI64U:
                    if (IsConstI32(ins.Src0, out int c32to64u)) { FreeValueIfDead(ins.Src0); DefineConstI64(ins.Dest, (uint)c32to64u); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetGprOrLoad(ins.Src0, dst, false); asm.Mov32(dst, src); CommitGprDest(ins.Dest, dst, df, true); }
                    break;
                case IrOp.I64ToI32:
                    if (IsConstI64(ins.Src0, out long c64to32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, (int)c64to32); }
                    else { var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetGprOrLoad(ins.Src0, dst, true); asm.Mov32(dst, src); CommitGprDest(ins.Dest, dst, df, false); }
                    break;
                case IrOp.F32ToF64:
                    if (IsConstF32(ins.Src0, out float cf32To64)) { FreeValueIfDead(ins.Src0); DefineConstF64(ins.Dest, cf32To64); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetXmmOrLoad(ins.Src0, dst); asm.Cvtss2sd(dst, src); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.F64ToF32:
                    if (IsConstF64(ins.Src0, out double cf64To32)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, (float)cf64To32); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, ins.Src0, -1, out bool df); var src = GetXmmOrLoad(ins.Src0, dst); asm.Cvtsd2ss(dst, src); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.I32ToF32:
                    if (IsConstI32(ins.Src0, out int ci32ToF32)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, ci32ToF32); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df); var src = GetGprOrLoad(ins.Src0, Tmp0, false); asm.Cvtsi2ss32(dst, src); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.I64ToF32:
                    if (IsConstI64(ins.Src0, out long ci64ToF32)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, ci64ToF32); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df); var src = GetGprOrLoad(ins.Src0, Tmp0, true); asm.Cvtsi2ss64(dst, src); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.F32ToI32:
                {
                    var src = GetXmmOrLoad(ins.Src0, FpTmp0);
                    asm.Cvttss2si32(Tmp0, src);
                    asm.Xor32(Tmp2, Tmp2);
                    asm.MovImm32(Tmp1, int.MaxValue);
                    asm.UcomissRipLabel(src, GetF32ConstLabel(0x4F00_0000)); // 2147483648.0f
                    asm.Cmovcc32(X64Cond.AE, Tmp0, Tmp1);
                    asm.Cmovcc32(X64Cond.P, Tmp0, Tmp2);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.F32ToI64:
                {
                    var src = GetXmmOrLoad(ins.Src0, FpTmp0);
                    asm.Cvttss2si64(Tmp0, src);
                    asm.Xor32(Tmp2, Tmp2);
                    asm.MovImm64(Tmp1, long.MaxValue);
                    asm.UcomissRipLabel(src, GetF32ConstLabel(0x5F00_0000)); // 9223372036854775808.0f
                    asm.Cmovcc64(X64Cond.AE, Tmp0, Tmp1);
                    asm.Cmovcc64(X64Cond.P, Tmp0, Tmp2);
                    DefineGprResult(ins.Dest, Tmp0, true);
                    break;
                }
                case IrOp.BitCastI32ToF32:
                    if (IsConstI32(ins.Src0, out int cbcI32)) { FreeValueIfDead(ins.Src0); DefineConstF32(ins.Dest, BitConverter.Int32BitsToSingle(cbcI32)); }
                    else { var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df); var src = GetGprOrLoad(ins.Src0, Tmp0, false); asm.MovdXmmFromGpr32(dst, src); CommitXmmDest(ins.Dest, dst, df); }
                    break;
                case IrOp.BitCastF32ToI32:
                    if (IsConstF32Bits(ins.Src0, out int cbcF32)) { FreeValueIfDead(ins.Src0); DefineConstI32(ins.Dest, cbcF32); }
                    else { var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df); var src = GetXmmOrLoad(ins.Src0, FpTmp0); asm.MovdGpr32FromXmm(dst, src); CommitGprDest(ins.Dest, dst, df, false); }
                    break;
                case IrOp.I32ToF64:
                {
                    var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                    var src = GetGprOrLoad(ins.Src0, Tmp0, false);
                    asm.Cvtsi2sd32(dst, src);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.I64ToF64:
                {
                    var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                    var src = GetGprOrLoad(ins.Src0, Tmp0, true);
                    asm.Cvtsi2sd64(dst, src);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.F64ToI32:
                {
                    var src = GetXmmOrLoad(ins.Src0, FpTmp0);
                    asm.Cvttsd2si32(Tmp0, src);
                    asm.Xor32(Tmp2, Tmp2);
                    asm.MovImm32(Tmp1, int.MaxValue);
                    asm.UcomisdRipLabel(src, GetF64ConstLabel(BitConverter.DoubleToInt64Bits(2147483648.0)));
                    asm.Cmovcc32(X64Cond.AE, Tmp0, Tmp1);
                    asm.Cmovcc32(X64Cond.P, Tmp0, Tmp2);
                    DefineGprResult(ins.Dest, Tmp0, false);
                    break;
                }
                case IrOp.F64ToI64:
                {
                    var src = GetXmmOrLoad(ins.Src0, FpTmp0);
                    asm.Cvttsd2si64(Tmp0, src);
                    asm.Xor32(Tmp2, Tmp2);
                    asm.MovImm64(Tmp1, long.MaxValue);
                    asm.UcomisdRipLabel(src, GetF64ConstLabel(BitConverter.DoubleToInt64Bits(9223372036854775808.0)));
                    asm.Cmovcc64(X64Cond.AE, Tmp0, Tmp1);
                    asm.Cmovcc64(X64Cond.P, Tmp0, Tmp2);
                    DefineGprResult(ins.Dest, Tmp0, true);
                    break;
                }
                case IrOp.BitCastI64ToF64:
                {
                    var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                    var src = GetGprOrLoad(ins.Src0, Tmp0, true);
                    asm.MovqXmmFromGpr(dst, src);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.BitCastF64ToI64:
                {
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    var src = GetXmmOrLoad(ins.Src0, FpTmp0);
                    asm.MovqGprFromXmm(dst, src);
                    CommitGprDest(ins.Dest, dst, df, true);
                    break;
                }

                // --- Comparisons (with fused Compare-and-Branch + Immediate Compare!) ---
                case IrOp.EqI32: case IrOp.NeI32: case IrOp.LtSI32: case IrOp.LeSI32:
                case IrOp.GtSI32: case IrOp.GeSI32: case IrOp.LtUI32: case IrOp.LeUI32:
                case IrOp.GtUI32: case IrOp.GeUI32:
                {
                    var cond = ins.Op switch
                    {
                        IrOp.EqI32 => X64Cond.E, IrOp.NeI32 => X64Cond.NE,
                        IrOp.LtSI32 => X64Cond.L, IrOp.LeSI32 => X64Cond.LE,
                        IrOp.GtSI32 => X64Cond.G, IrOp.GeSI32 => X64Cond.GE,
                        IrOp.LtUI32 => X64Cond.B, IrOp.LeUI32 => X64Cond.BE,
                        IrOp.GtUI32 => X64Cond.A, _ => X64Cond.AE,
                    };

                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (IsConstI32(ins.Src1, out int cmpImm))
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                        FreeValueIfDead(ins.Src1);
                        asm.CmpImm32(lhs, cmpImm);
                    }
                    else
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, false);
                        var rhs = GetGprOrLoad(ins.Src1, Tmp1, false);
                        asm.Cmp32(lhs, rhs);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.Jcc(br.Op == IrOp.BranchIfTrue ? cond : InvertCond(cond), irLabels[br.Src1]);
                        RecordBoundsFromBranchFallthrough(ins.Op, ins.Src0, ins.Src1, br.Op == IrOp.BranchIfTrue, defIndex);
                    }
                    else
                    {
                        asm.Setcc(cond, Tmp0);
                        asm.Movzx8To32(Tmp0, Tmp0);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }

                case IrOp.EqI64: case IrOp.NeI64: case IrOp.EqObj: case IrOp.NeObj:
                case IrOp.LtSI64: case IrOp.LeSI64:
                case IrOp.GtSI64: case IrOp.GeSI64: case IrOp.LtUI64: case IrOp.LeUI64:
                case IrOp.GtUI64: case IrOp.GeUI64:
                {
                    var cond = ins.Op switch
                    {
                        IrOp.EqI64 or IrOp.EqObj => X64Cond.E, IrOp.NeI64 or IrOp.NeObj => X64Cond.NE,
                        IrOp.LtSI64 => X64Cond.L, IrOp.LeSI64 => X64Cond.LE,
                        IrOp.GtSI64 => X64Cond.G, IrOp.GeSI64 => X64Cond.GE,
                        IrOp.LtUI64 => X64Cond.B, IrOp.LeUI64 => X64Cond.BE,
                        IrOp.GtUI64 => X64Cond.A, _ => X64Cond.AE,
                    };

                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (IsConstI64(ins.Src1, out long cmpImm64) && cmpImm64 >= int.MinValue && cmpImm64 <= int.MaxValue)
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, true);
                        FreeValueIfDead(ins.Src1);
                        asm.CmpImm64(lhs, (int)cmpImm64);
                    }
                    else
                    {
                        var lhs = GetGprOrLoad(ins.Src0, Tmp0, true);
                        var rhs = GetGprOrLoad(ins.Src1, Tmp1, true);
                        asm.Cmp64(lhs, rhs);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.Jcc(br.Op == IrOp.BranchIfTrue ? cond : InvertCond(cond), irLabels[br.Src1]);
                    }
                    else
                    {
                        asm.Setcc(cond, Tmp0);
                        asm.Movzx8To32(Tmp0, Tmp0);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }

                // --- F32 Comparisons (NaN-safe, RIP-relative const compare, fused compare-and-branch!) ---
                case IrOp.EqF32:
                case IrOp.NeF32:
                {
                    bool isEq = ins.Op == IrOp.EqF32;
                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (IsConstF32Bits(ins.Src1, out int eq32R))
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0); FreeValueIfDead(ins.Src1);
                        asm.UcomissRipLabel(a, GetF32ConstLabel(eq32R));
                    }
                    else if (IsConstF32Bits(ins.Src0, out int eq32L))
                    {
                        FreeValueIfDead(ins.Src0); var b = GetXmmOrLoad(ins.Src1, FpTmp0);
                        asm.UcomissRipLabel(b, GetF32ConstLabel(eq32L));
                    }
                    else
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0);
                        var b = GetXmmOrLoad(ins.Src1, FpTmp1);
                        asm.Ucomiss(a, b);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        int target = irLabels[br.Src1];
                        bool jumpOnEqual = (isEq && br.Op == IrOp.BranchIfTrue) || (!isEq && br.Op == IrOp.BranchIfFalse);
                        if (jumpOnEqual)
                        {
                            int lblSkip = asm.CreateLabel();
                            asm.Jcc(X64Cond.P, lblSkip);
                            asm.Jcc(X64Cond.E, target);
                            asm.BindLabel(lblSkip);
                        }
                        else
                        {
                            asm.Jcc(X64Cond.P, target);
                            asm.Jcc(X64Cond.NE, target);
                        }
                    }
                    else if (isEq)
                    {
                        asm.Setcc(X64Cond.E, Tmp0); asm.Setcc(X64Cond.NP, Tmp1); asm.And32(Tmp0, Tmp1); asm.Movzx8To32(Tmp0, Tmp0);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    else
                    {
                        asm.Setcc(X64Cond.NE, Tmp0); asm.Setcc(X64Cond.P, Tmp1); asm.Or32(Tmp0, Tmp1); asm.Movzx8To32(Tmp0, Tmp0);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }
                case IrOp.GtF32:
                case IrOp.GeF32:
                case IrOp.LtF32:
                case IrOp.LeF32:
                {
                    bool swap = ins.Op is IrOp.LtF32 or IrOp.LeF32;
                    var cond = ins.Op is IrOp.GtF32 or IrOp.LtF32 ? X64Cond.A : X64Cond.AE;

                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (!swap && IsConstF32Bits(ins.Src1, out int cmp32R))
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0); FreeValueIfDead(ins.Src1);
                        asm.UcomissRipLabel(a, GetF32ConstLabel(cmp32R));
                    }
                    else if (swap && IsConstF32Bits(ins.Src0, out int cmp32L))
                    {
                        FreeValueIfDead(ins.Src0);
                        var b = GetXmmOrLoad(ins.Src1, FpTmp0);
                        asm.UcomissRipLabel(b, GetF32ConstLabel(cmp32L));
                    }
                    else
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0);
                        var b = GetXmmOrLoad(ins.Src1, FpTmp1);
                        if (swap) asm.Ucomiss(b, a);
                        else asm.Ucomiss(a, b);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.Jcc(br.Op == IrOp.BranchIfTrue ? cond : InvertCond(cond), irLabels[br.Src1]);
                    }
                    else
                    {
                        asm.Setcc(cond, Tmp0); asm.Movzx8To32(Tmp0, Tmp0); DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }

                // --- F64 Comparisons (NaN-safe, RIP-relative const compare, fused compare-and-branch!) ---
                case IrOp.EqF64:
                case IrOp.NeF64:
                {
                    bool isEq = ins.Op == IrOp.EqF64;
                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (IsConstF64Bits(ins.Src1, out long eqBitsR))
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0); FreeValueIfDead(ins.Src1);
                        asm.UcomisdRipLabel(a, GetF64ConstLabel(eqBitsR));
                    }
                    else if (IsConstF64Bits(ins.Src0, out long eqBitsL))
                    {
                        FreeValueIfDead(ins.Src0); var b = GetXmmOrLoad(ins.Src1, FpTmp0);
                        asm.UcomisdRipLabel(b, GetF64ConstLabel(eqBitsL));
                    }
                    else
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0);
                        var b = GetXmmOrLoad(ins.Src1, FpTmp1);
                        asm.Ucomisd(a, b);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        int target = irLabels[br.Src1];
                        bool jumpOnEqual = (isEq && br.Op == IrOp.BranchIfTrue) || (!isEq && br.Op == IrOp.BranchIfFalse);
                        if (jumpOnEqual)
                        {
                            int lblSkip = asm.CreateLabel();
                            asm.Jcc(X64Cond.P, lblSkip);
                            asm.Jcc(X64Cond.E, target);
                            asm.BindLabel(lblSkip);
                        }
                        else
                        {
                            asm.Jcc(X64Cond.P, target);
                            asm.Jcc(X64Cond.NE, target);
                        }
                    }
                    else if (isEq)
                    {
                        asm.Setcc(X64Cond.E, Tmp0); asm.Setcc(X64Cond.NP, Tmp1); asm.And32(Tmp0, Tmp1); asm.Movzx8To32(Tmp0, Tmp0);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    else
                    {
                        asm.Setcc(X64Cond.NE, Tmp0); asm.Setcc(X64Cond.P, Tmp1); asm.Or32(Tmp0, Tmp1); asm.Movzx8To32(Tmp0, Tmp0);
                        DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }
                case IrOp.GtF64:
                case IrOp.GeF64:
                case IrOp.LtF64:
                case IrOp.LeF64:
                {
                    bool swap = ins.Op is IrOp.LtF64 or IrOp.LeF64;
                    var cond = ins.Op is IrOp.GtF64 or IrOp.LtF64 ? X64Cond.A : X64Cond.AE;

                    bool fused = i + 1 < instrs.Length
                        && instrs[i + 1].Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse
                        && instrs[i + 1].Src0 == ins.Dest
                        && vals[ins.Dest].RemainingUses == 1;

                    if (!swap && IsConstF64Bits(ins.Src1, out long cmpBitsR))
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0); FreeValueIfDead(ins.Src1);
                        asm.UcomisdRipLabel(a, GetF64ConstLabel(cmpBitsR));
                    }
                    else if (swap && IsConstF64Bits(ins.Src0, out long cmpBitsL))
                    {
                        FreeValueIfDead(ins.Src0);
                        var b = GetXmmOrLoad(ins.Src1, FpTmp0);
                        asm.UcomisdRipLabel(b, GetF64ConstLabel(cmpBitsL));
                    }
                    else
                    {
                        var a = GetXmmOrLoad(ins.Src0, FpTmp0);
                        var b = GetXmmOrLoad(ins.Src1, FpTmp1);
                        if (swap) asm.Ucomisd(b, a);
                        else asm.Ucomisd(a, b);
                    }

                    if (fused)
                    {
                        stillInDominatingEntry = false;
                        ref readonly var br = ref instrs[++i];
                        vals[ins.Dest].RemainingUses = 0;
                        asm.Jcc(br.Op == IrOp.BranchIfTrue ? cond : InvertCond(cond), irLabels[br.Src1]);
                    }
                    else
                    {
                        asm.Setcc(cond, Tmp0); asm.Movzx8To32(Tmp0, Tmp0); DefineGprResult(ins.Dest, Tmp0, false);
                    }
                    break;
                }

                // --- Bounds-Checked Buffers ---
                case IrOp.BufLen:
                {
                    EmitCheckedBufferExistence(ins.Aux);
                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        if ((uint)ins.Aux < (uint)bufLenReg.Length && bufLenReg[ins.Aux] >= 0)
                        {
                            var lenReg = (X64Reg)bufLenReg[ins.Aux];
                            if (dst != lenReg)
                                asm.Mov32(dst, lenReg);
                        }
                        else
                        {
                            asm.MovLoad64(Tmp4, RegCtx, NativeExecContext.OffsetBuffers);
                            long descOff64 = (long)ins.Aux * NativeBufferDescriptor.StructSize;
                            if (descOff64 + NativeBufferDescriptor.OffsetByteLength <= int.MaxValue)
                            {
                                asm.MovLoad32(dst, Tmp4, (int)descOff64 + NativeBufferDescriptor.OffsetByteLength);
                            }
                            else
                            {
                                asm.MovImm64(Tmp3, descOff64);
                                asm.Add64(Tmp4, Tmp3);
                                asm.MovLoad32(dst, Tmp4, NativeBufferDescriptor.OffsetByteLength);
                            }
                        }
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    break;
                }
                case IrOp.BufLoadU8:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 1, false, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        if (useSib) asm.MovLoadU8Sib(dst, bReg, iReg, sh, disp);
                        else asm.MovLoadU8(dst, bReg, disp);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadU16:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 2, false, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        if (useSib) asm.MovLoadU16Sib(dst, bReg, iReg, sh, disp);
                        else asm.MovLoadU16(dst, bReg, disp);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadI32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, false, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        if (useSib) asm.MovLoad32Sib(dst, bReg, iReg, sh, disp);
                        else asm.MovLoad32(dst, bReg, disp);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadI64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, false, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        if (useSib) asm.MovLoad64Sib(dst, bReg, iReg, sh, disp);
                        else asm.MovLoad64(dst, bReg, disp);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else DefineConstI64(ins.Dest, 0);
                    break;
                }
                case IrOp.BufLoadF32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, false, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    {
                        var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                        if (useSib) asm.MovssLoadSib(dst, bReg, iReg, sh, disp);
                        else asm.MovssLoad(dst, bReg, disp);
                        CommitXmmDest(ins.Dest, dst, df);
                    }
                    else DefineConstF32(ins.Dest, 0f);
                    break;
                }
                case IrOp.BufLoadF64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, false, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    {
                        var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                        if (useSib) asm.MovsdLoadSib(dst, bReg, iReg, sh, disp);
                        else asm.MovsdLoad(dst, bReg, disp);
                        CommitXmmDest(ins.Dest, dst, df);
                    }
                    else DefineConstF64(ins.Dest, 0.0);
                    break;
                }

                case IrOp.BufStoreU8:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 1, true, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, false); if (useSib) asm.MovStore8Sib(bReg, iReg, src, sh, disp); else asm.MovStore8(bReg, disp, src); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreU16:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 2, true, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, false); if (useSib) asm.MovStore16Sib(bReg, iReg, src, sh, disp); else asm.MovStore16(bReg, disp, src); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreI32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, true, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, false); if (useSib) asm.MovStore32Sib(bReg, iReg, src, sh, disp); else asm.MovStore32(bReg, disp, src); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreI64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, true, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    { var src = GetGprOrLoad(ins.Src1, Tmp0, true); if (useSib) asm.MovStore64Sib(bReg, iReg, src, sh, disp); else asm.MovStore64(bReg, disp, src); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreF32:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 4, true, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    { var src = GetXmmOrLoad(ins.Src1, FpTmp0); if (useSib) asm.MovssStoreSib(bReg, iReg, src, sh, disp); else asm.MovssStore(bReg, disp, src); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }
                case IrOp.BufStoreF64:
                {
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, 8, true, out var bReg, out var iReg, out int sh, out int disp, out bool useSib))
                    { var src = GetXmmOrLoad(ins.Src1, FpTmp0); if (useSib) asm.MovsdStoreSib(bReg, iReg, src, sh, disp); else asm.MovsdStore(bReg, disp, src); }
                    else FreeValueIfDead(ins.Src1);
                    break;
                }

                // --- Hoisted Bounds-Checked Buffer Windows (zero per-access bounds check!) ---
                case IrOp.CheckBufWindow:
                    if (TryPrepareBufferAccess(ins.Aux, ins.Src0, (int)ins.Imm, ins.Src1 != 0, out var wbReg, out var wiReg, out int wSh, out int wDisp, out bool wSib))
                    {
                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                        {
                            var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                            if (wSib) asm.LeaSib(dst, wbReg, wiReg, wSh, wDisp);
                            else if (wDisp != 0) asm.Lea(dst, wbReg, wDisp);
                            else if (dst != wbReg) asm.Mov64(dst, wbReg);
                            CommitGprDest(ins.Dest, dst, df, true);
                        }
                    }
                    else DefineConstI64(ins.Dest, 0);
                    break;
                case IrOp.WindowLoadU8:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoadU8(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, false);
                    break;
                }
                case IrOp.WindowLoadU16:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoadU16(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, false);
                    break;
                }
                case IrOp.WindowLoadI32:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoad32(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, false);
                    break;
                }
                case IrOp.WindowLoadI64:
                case IrOp.WindowLoadObj:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoad64(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, true);
                    break;
                }
                case IrOp.WindowLoadF32:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovssLoad(dst, baseReg, (int)ins.Imm);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.WindowLoadF64:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovsdLoad(dst, baseReg, (int)ins.Imm);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.WindowStoreU8:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore8(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.WindowStoreU16:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore16(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.WindowStoreI32:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore32(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.WindowStoreI64:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, true);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore64(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.WindowStoreF32:
                {
                    var src = GetXmmOrLoad(ins.Src1, FpTmp0);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovssStore(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.WindowStoreF64:
                {
                    var src = GetXmmOrLoad(ins.Src1, FpTmp0);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovsdStore(baseReg, (int)ins.Imm, src);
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
                        X64Reg baseReg = LoadWindowBase(ins.Src0);
                        asm.MovStoreMem64Imm32(baseReg, (int)ins.Imm, 0);
                        break;
                    }
                    LoadGprInto(ins.Src2, Tmp0, true); // arrayObj
                    LoadGprInto(ins.Src0, Tmp1, true); // window base
                    if ((int)ins.Imm != 0)
                        asm.Lea(Tmp1, Tmp1, (int)ins.Imm); // slotAddr
                    LoadGprInto(ins.Src1, Tmp2, true); // valueObj
                    SpillAllLiveRegs();
                    int lblNull = asm.CreateLabel();
                    int lblDone = asm.CreateLabel();
                    asm.Test64(Tmp2, Tmp2);
                    asm.Jcc(X64Cond.E, lblNull);
                    EmitCallBuiltInHelper(BuiltInHelperIndex.WriteBarrierArrayElem);
                    asm.Jmp(lblDone);
                    asm.BindLabel(lblNull);
                    asm.MovStoreMem64Imm32(Tmp1, 0, 0);
                    asm.BindLabel(lblDone);
                    break;
                }

                // --- Cooperative Managed Object Access (CheckNotNull, Direct Field Loads/Stores, String/Array Slice Windows) ---
                case IrOp.CheckNotNull:
                {
                    if (IsConstI64(ins.Src0, out long nullCheckConst))
                    {
                        FreeValueIfDead(ins.Src0);
                        if (nullCheckConst == 0) asm.Jmp(lblTrapNullRef);
                        DefineConstI64(ins.Dest, nullCheckConst);
                    }
                    else if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        LoadGprInto(ins.Src0, dst, true);
                        asm.Test64(dst, dst);
                        asm.Jcc(X64Cond.E, lblTrapNullRef);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    {
                        var src = GetGprOrLoad(ins.Src0, Tmp0, true);
                        asm.Test64(src, src);
                        asm.Jcc(X64Cond.E, lblTrapNullRef);
                    }
                    break;
                }
                case IrOp.ObjLoadTypeToken:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoad64(dst, baseReg, ClrObjectLayout.TypeTokenOffset);
                    CommitGprDest(ins.Dest, dst, df, true);
                    break;
                }
                case IrOp.CheckExactType:
                {
                    long expected = ins.Imm;
                    if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                    {
                        var dst = PrepareGprDest(ins.Dest, i, ins.Src0, -1, out bool df);
                        LoadGprInto(ins.Src0, dst, true);
                        if (expected >= int.MinValue && expected <= int.MaxValue)
                        {
                            asm.CmpMem64Imm(dst, ClrObjectLayout.TypeTokenOffset, (int)expected);
                        }
                        else
                        {
                            X64Reg cmpReg = dst == Tmp1 ? Tmp0 : Tmp1;
                            asm.MovImm64(cmpReg, expected);
                            asm.CmpMem64Reg(dst, ClrObjectLayout.TypeTokenOffset, cmpReg);
                        }
                        asm.Jcc(X64Cond.NE, lblTrapTypeMismatch);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else
                    {
                        var src = GetGprOrLoad(ins.Src0, Tmp0, true);
                        if (expected >= int.MinValue && expected <= int.MaxValue)
                        {
                            asm.CmpMem64Imm(src, ClrObjectLayout.TypeTokenOffset, (int)expected);
                        }
                        else
                        {
                            X64Reg cmpReg = src == Tmp1 ? Tmp0 : Tmp1;
                            asm.MovImm64(cmpReg, expected);
                            asm.CmpMem64Reg(src, ClrObjectLayout.TypeTokenOffset, cmpReg);
                        }
                        asm.Jcc(X64Cond.NE, lblTrapTypeMismatch);
                    }
                    break;
                }
                case IrOp.GuardTypeToken:
                {
                    stillInDominatingEntry = false;
                    var objReg = GetGprOrLoad(ins.Src0, Tmp0, true);
                    long expected = ins.Imm;
                    if (expected >= int.MinValue && expected <= int.MaxValue)
                    {
                        asm.CmpMem64Imm(objReg, ClrObjectLayout.TypeTokenOffset, (int)expected);
                    }
                    else
                    {
                        X64Reg cmpReg = objReg == Tmp1 ? Tmp0 : Tmp1;
                        asm.MovImm64(cmpReg, expected);
                        asm.CmpMem64Reg(objReg, ClrObjectLayout.TypeTokenOffset, cmpReg);
                    }
                    asm.Jcc(X64Cond.NE, irLabels[ins.Src1]);
                    break;
                }
                case IrOp.ProfileTypeToken:
                {
                    if (typeProfilesAddress != 0)
                    {
                        var objReg = GetGprOrLoad(ins.Src0, Tmp0, true);
                        asm.MovLoad64(Tmp0, objReg, ClrObjectLayout.TypeTokenOffset);
                        nint slotAddr = typeProfilesAddress + (nint)ins.Aux * NativeTypeProfileSlot.StructSize;
                        asm.MovImm64(Tmp1, slotAddr);

                        if (ins.Src1 != 0)
                        {
                            asm.AddMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetMissCount, 1);
                            if (deoptCounterAddress != 0)
                            {
                                asm.MovImm64(Tmp2, deoptCounterAddress);
                                asm.SubMem64Imm(Tmp2, 0, 1);
                            }
                        }

                        int lblCheckT0Zero = asm.CreateLabel();
                        int lblCheckT1 = asm.CreateLabel();
                        int lblCheckT1Zero = asm.CreateLabel();
                        int lblMarkMega = asm.CreateLabel();
                        int lblDone = asm.CreateLabel();

                        asm.CmpMem64Reg(Tmp1, NativeTypeProfileSlot.OffsetToken0, Tmp0);
                        asm.Jcc(X64Cond.NE, lblCheckT0Zero);
                        asm.AddMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetCount0, 1);
                        asm.Jmp(lblDone);

                        asm.BindLabel(lblCheckT0Zero);
                        asm.CmpMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetToken0, 0);
                        asm.Jcc(X64Cond.NE, lblCheckT1);
                        asm.MovStore64(Tmp1, NativeTypeProfileSlot.OffsetToken0, Tmp0);
                        asm.AddMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetCount0, 1);
                        asm.Jmp(lblDone);

                        asm.BindLabel(lblCheckT1);
                        asm.CmpMem64Reg(Tmp1, NativeTypeProfileSlot.OffsetToken1, Tmp0);
                        asm.Jcc(X64Cond.NE, lblCheckT1Zero);
                        asm.AddMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetCount1, 1);
                        asm.Jmp(lblDone);

                        asm.BindLabel(lblCheckT1Zero);
                        asm.CmpMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetToken1, 0);
                        asm.Jcc(X64Cond.NE, lblMarkMega);
                        asm.MovStore64(Tmp1, NativeTypeProfileSlot.OffsetToken1, Tmp0);
                        asm.AddMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetCount1, 1);
                        asm.Jmp(lblDone);

                        asm.BindLabel(lblMarkMega);
                        asm.MovStoreMem64Imm32(Tmp1, NativeTypeProfileSlot.OffsetToken1, -1);
                        asm.AddMem64Imm(Tmp1, NativeTypeProfileSlot.OffsetCount1, 1);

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
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoadU8(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, false);
                    break;
                }
                case IrOp.ObjLoadU16:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoadU16(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, false);
                    break;
                }
                case IrOp.ObjLoadI32:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoad32(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, false);
                    break;
                }
                case IrOp.ObjLoadI64:
                case IrOp.ObjLoadObj:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovLoad64(dst, baseReg, (int)ins.Imm);
                    CommitGprDest(ins.Dest, dst, df, true);
                    break;
                }
                case IrOp.ObjLoadF32:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovssLoad(dst, baseReg, (int)ins.Imm);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.ObjLoadF64:
                {
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                    asm.MovsdLoad(dst, baseReg, (int)ins.Imm);
                    CommitXmmDest(ins.Dest, dst, df);
                    break;
                }
                case IrOp.ObjStoreU8:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore8(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.ObjStoreU16:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore16(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.ObjStoreI32:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, false);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore32(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.ObjStoreI64:
                {
                    var src = GetGprOrLoad(ins.Src1, Tmp0, true);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovStore64(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.ObjStoreF32:
                {
                    var src = GetXmmOrLoad(ins.Src1, FpTmp0);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovssStore(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.ObjStoreF64:
                {
                    var src = GetXmmOrLoad(ins.Src1, FpTmp0);
                    X64Reg baseReg = LoadWindowBase(ins.Src0);
                    asm.MovsdStore(baseReg, (int)ins.Imm, src);
                    break;
                }
                case IrOp.ObjStoreObj:
                {
                    bool isConstNull = ((uint)ins.Src1 < (uint)valCount && defIndex[ins.Src1] >= 0 && instrs[defIndex[ins.Src1]].Op == IrOp.ConstNullObj)
                        || (IsConstI64(ins.Src1, out long cVal) && cVal == 0);
                    if (isConstNull)
                    {
                        FreeValueIfDead(ins.Src1);
                        X64Reg baseReg = LoadWindowBase(ins.Src0);
                        asm.MovStoreMem64Imm32(baseReg, (int)ins.Imm, 0);
                        break;
                    }
                    LoadGprInto(ins.Src0, Tmp0, true); // objBase
                    LoadGprInto(ins.Src1, Tmp1, true); // valueObj
                    if ((int)ins.Imm != 0)
                        asm.Lea(Tmp0, Tmp0, (int)ins.Imm); // slotAddr
                    SpillAllLiveRegs();
                    int lblNull = asm.CreateLabel();
                    int lblDone = asm.CreateLabel();
                    asm.Test64(Tmp1, Tmp1);
                    asm.Jcc(X64Cond.E, lblNull);
                    if (isWindows)
                    {
                        // Order matters: Tmp1 == Rcx, so copy Tmp1 -> Rdx BEFORE overwriting Rcx with Tmp0!
                        asm.Mov64(X64Reg.Rdx, Tmp1);
                        asm.Mov64(X64Reg.Rcx, Tmp0);
                    }
                    else
                    {
                        asm.Mov64(X64Reg.Rdi, Tmp0);
                        asm.Mov64(X64Reg.Rsi, Tmp1);
                    }
                    asm.MovLoad64(Tmp4, RegCtx, NativeExecContext.OffsetBuiltInHelpers);
                    asm.CallMem(Tmp4, BuiltInHelperIndex.WriteBarrierObj * 8);
                    asm.Jmp(lblDone);
                    asm.BindLabel(lblNull);
                    asm.MovStoreMem64Imm32(Tmp0, 0, 0);
                    asm.BindLabel(lblDone);
                    break;
                }
                case IrOp.ObjSliceWindow:
                {
                    int sliceCount = ins.Aux;
                    ClrObjectLayout.UnpackSliceOffsets(ins.Imm, out int lengthOffset, out int dataOffset);
                    ClrObjectLayout.UnpackSliceMeta(ins.Src2, out int elemSize, out _, out _);

                    if (IsConstI32(ins.Src1, out int cIdx))
                    {
                        FreeValueIfDead(ins.Src1);
                        if (cIdx < 0 || (long)cIdx + sliceCount > int.MaxValue)
                        {
                            FreeValueIfDead(ins.Src0);
                            asm.Jmp(lblTrapBufOob);
                            DefineConstI64(ins.Dest, 0);
                        }
                        else
                        {
                            int reqLen = cIdx + sliceCount;
                            var objReg = GetGprOrLoad(ins.Src0, Tmp4, true);
                            asm.MovLoad32(Tmp0, objReg, lengthOffset);
                            asm.CmpImm32(Tmp0, reqLen);
                            asm.Jcc(X64Cond.B, lblTrapBufOob);
                            if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                            {
                                long totalDisp = (long)dataOffset + (long)cIdx * elemSize;
                                var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                                if (totalDisp <= int.MaxValue)
                                {
                                    asm.Lea(dst, objReg, (int)totalDisp);
                                }
                                else
                                {
                                    if (dst != objReg) asm.Mov64(dst, objReg);
                                    asm.MovImm64(Tmp1, totalDisp);
                                    asm.Add64(dst, Tmp1);
                                }
                                CommitGprDest(ins.Dest, dst, df, true);
                            }
                        }
                    }
                    else
                    {
                        var objReg = GetGprOrLoad(ins.Src0, Tmp4, true);
                        LoadGprInto(ins.Src1, Tmp1, false);
                        asm.MovLoad32(Tmp0, objReg, lengthOffset);
                        if (sliceCount == 1)
                        {
                            asm.Cmp32(Tmp1, Tmp0);
                            asm.Jcc(X64Cond.AE, lblTrapBufOob);
                        }
                        else
                        {
                            asm.Lea(Tmp2, Tmp1, sliceCount);
                            asm.Cmp64(Tmp2, Tmp0);
                            asm.Jcc(X64Cond.A, lblTrapBufOob);
                        }

                        if (ins.Dest >= 0 && vals[ins.Dest].RemainingUses > 0)
                        {
                            var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                            if (elemSize is 1 or 2 or 4 or 8)
                            {
                                int shift = elemSize switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
                                asm.LeaSib(dst, objReg, Tmp1, scaleShift: shift, disp: dataOffset);
                            }
                            else if ((elemSize & (elemSize - 1)) == 0)
                            {
                                asm.Shl64Imm(Tmp1, (byte)BitOperations.TrailingZeroCount((uint)elemSize));
                                asm.LeaSib(dst, objReg, Tmp1, scaleShift: 0, disp: dataOffset);
                            }
                            else
                            {
                                asm.ImulImm64(Tmp1, Tmp1, elemSize);
                                asm.LeaSib(dst, objReg, Tmp1, scaleShift: 0, disp: dataOffset);
                            }
                            CommitGprDest(ins.Dest, dst, df, true);
                        }
                    }
                    break;
                }

                // --- Read-Only Constant Data ---
                case IrOp.DataLen:
                    DefineConstI32(ins.Dest, module.ConstData[ins.Aux].Length);
                    break;
                case IrOp.DataLoadU8:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 1, out int dDisp8))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovLoadU8(dst, Tmp3, dDisp8);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                case IrOp.DataLoadU16:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 2, out int dDisp16))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovLoadU16(dst, Tmp3, dDisp16);
                        CommitGprDest(ins.Dest, dst, df, false);
                    }
                    else DefineConstI32(ins.Dest, 0);
                    break;
                case IrOp.DataLoadF32:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 4, out int dDispF32))
                    {
                        var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovssLoad(dst, Tmp3, dDispF32);
                        CommitXmmDest(ins.Dest, dst, df);
                    }
                    else DefineConstF32(ins.Dest, 0f);
                    break;
                case IrOp.DataLoadI64:
                    if (EmitCheckedDataAddress(ins.Aux, ins.Src0, 8, out int dDisp64))
                    {
                        var dst = PrepareGprDest(ins.Dest, i, -1, -1, out bool df);
                        asm.MovLoad64(dst, Tmp3, dDisp64);
                        CommitGprDest(ins.Dest, dst, df, true);
                    }
                    else DefineConstI64(ins.Dest, 0);
                    break;

                // --- High-Level Scan Intrinsics (slab-resident native SIMD stubs!) ---
                case IrOp.MatchBytes:
                {
                    LoadGprInto(ins.Src0, Tmp3, false);
                    LoadGprInto(ins.Src1, Tmp1, false);
                    LoadGprInto(ins.Src2, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.Mov32(Tmp3, Tmp3);
                    asm.Shl64Imm(Tmp1, 32);
                    asm.Or64(Tmp1, Tmp3);
                    asm.MovImm64(Tmp0, ins.Imm);
                    EmitCallBuiltInHelper(BuiltInHelperIndex.MatchBytes);
                    DefineGprResult(ins.Dest, X64Reg.Rax, false);
                    break;
                }
                case IrOp.CopyDataToBuf:
                {
                    LoadGprInto(ins.Src0, Tmp3, false);
                    LoadGprInto(ins.Src1, Tmp1, false);
                    LoadGprInto(ins.Src2, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.Mov32(Tmp3, Tmp3);
                    asm.Shl64Imm(Tmp1, 32);
                    asm.Or64(Tmp1, Tmp3);
                    asm.MovImm64(Tmp0, ins.Imm);
                    EmitCallBuiltInHelper(BuiltInHelperIndex.CopyDataToBuf);
                    break;
                }
                case IrOp.FindCharU16:
                case IrOp.FindByteU8:
                {
                    LoadGprInto(ins.Src0, Tmp1, false);
                    LoadGprInto(ins.Src1, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.MovImm32(Tmp0, ins.Aux);
                    EmitCallBuiltInHelper(ins.Op == IrOp.FindCharU16 ? BuiltInHelperIndex.FindCharU16 : BuiltInHelperIndex.FindByteU8);
                    DefineGprResult(ins.Dest, X64Reg.Rax, false);
                    break;
                }
                case IrOp.FindCharRangeU16:
                case IrOp.SkipCharRangeU16:
                {
                    LoadGprInto(ins.Src0, Tmp1, false);
                    LoadGprInto(ins.Src1, Tmp3, false);
                    LoadGprInto(ins.Src2, Tmp2, false);
                    SpillAllLiveRegs();
                    asm.MovImm32(Tmp0, 0xFFFF);
                    asm.And32(Tmp3, Tmp0);
                    asm.And32(Tmp2, Tmp0);
                    asm.Shl64Imm(Tmp2, 16);
                    asm.Or64(Tmp2, Tmp3);
                    asm.MovImm32(Tmp0, ins.Aux);
                    EmitCallBuiltInHelper(ins.Op == IrOp.FindCharRangeU16 ? BuiltInHelperIndex.FindCharRangeU16 : BuiltInHelperIndex.SkipCharRangeU16);
                    DefineGprResult(ins.Dest, X64Reg.Rax, false);
                    break;
                }
                case IrOp.FindCharBitmapU16:
                case IrOp.SkipCharBitmapU16:
                {
                    LoadGprInto(ins.Src0, Tmp1, false);
                    SpillAllLiveRegs();
                    asm.MovImm32(Tmp0, ins.Aux);
                    asm.MovImm32(Tmp2, (int)ins.Imm);
                    EmitCallBuiltInHelper(ins.Op == IrOp.FindCharBitmapU16 ? BuiltInHelperIndex.FindCharBitmapU16 : BuiltInHelperIndex.SkipCharBitmapU16);
                    DefineGprResult(ins.Dest, X64Reg.Rax, false);
                    break;
                }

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
                        asm.Jmp(irLabels[ins.Src0]);
                    break;
                case IrOp.BranchIfTrue:
                {
                    stillInDominatingEntry = false;
                    var condReg = GetGprOrLoad(ins.Src0, Tmp0, false);
                    asm.Test32(condReg, condReg);
                    asm.Jcc(X64Cond.NE, irLabels[ins.Src1]);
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
                    asm.Test32(condReg, condReg);
                    asm.Jcc(X64Cond.E, irLabels[ins.Src1]);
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
                    asm.CmpImm32(Tmp0, tbl.TargetLabels.Length);
                    asm.Jcc(X64Cond.AE, irLabels[tbl.DefaultLabel]);
                    int tableLabel = asm.CreateLabel();
                    pendingSwitchTables ??= new List<(int, int[])>(2);
                    pendingSwitchTables.Add((tableLabel, tbl.TargetLabels));
                    asm.Mov32(Tmp0, Tmp0);
                    asm.LeaRipLabel(Tmp3, tableLabel);
                    asm.MovLoadS32Sib(Tmp4, Tmp3, Tmp0, scaleShift: 2);
                    asm.Add64(Tmp3, Tmp4);
                    asm.JmpReg(Tmp3);
                    break;
                }

                case IrOp.CheckFuel:
                    asm.SubMem64Imm(RegCtx, NativeExecContext.OffsetFuel, (int)ins.Imm);
                    asm.Jcc(X64Cond.LE, lblTrapFuel);
                    break;

                case IrOp.Trap:
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: false);
                    asm.MovStoreMemImm32(RegCtx, NativeExecContext.OffsetTrapCode, (int)ins.Imm);
                    asm.Xor32(X64Reg.Rax, X64Reg.Rax);
                    if (i != instrs.Length - 1)
                        asm.Jmp(lblEpilogueDec);
                    break;

                case IrOp.Return:
                    stillInDominatingEntry = false;
                    ResetBlockBufferState(restoreEntryMetadata: false);
                    if (ins.Src0 >= 0)
                    {
                        if (fn.Signature.ReturnType == IrType.F64)
                        {
                            var xmm = GetXmmOrLoad(ins.Src0, FpTmp0);
                            asm.MovqGprFromXmm(X64Reg.Rax, xmm);
                        }
                        else if (fn.Signature.ReturnType == IrType.F32)
                        {
                            var xmm = GetXmmOrLoad(ins.Src0, FpTmp0);
                            asm.MovdGpr32FromXmm(X64Reg.Rax, xmm);
                        }
                        else if (fn.Signature.ReturnType is IrType.I64 or IrType.ObjPtr)
                        {
                            LoadGprInto(ins.Src0, X64Reg.Rax, true);
                            if (fn.Signature.ReturnType == IrType.ObjPtr)
                            {
                                int lblSkipSlot = asm.CreateLabel();
                                asm.MovLoad64(Tmp3, RegCtx, NativeExecContext.OffsetReturnObjectSlot);
                                asm.Test64(Tmp3, Tmp3);
                                asm.Jcc(X64Cond.E, lblSkipSlot);
                                asm.MovStore64(Tmp3, 0, X64Reg.Rax);
                                asm.BindLabel(lblSkipSlot);
                            }
                        }
                        else
                        {
                            LoadGprInto(ins.Src0, X64Reg.Rax, false);
                            asm.Movsxd(X64Reg.Rax, X64Reg.Rax);
                        }
                    }
                    else asm.Xor32(X64Reg.Rax, X64Reg.Rax);
                    if (i != instrs.Length - 1)
                        asm.Jmp(lblEpilogueDec);
                    break;

                // --- Calls & Zero-Stack-Growth Tail Calls ---
                case IrOp.CallLocal:
                {
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    bool canLoadDirect = argIds.Length <= 4;
                    for (int a = 0; a < argIds.Length && canLoadDirect; a++)
                    {
                        if (isWindows && a == 3) continue;
                        var target = GetCallArgReg(isWindows, a);
                        for (int b = a + 1; b < argIds.Length; b++)
                        {
                            int bv = argIds[b];
                            if (bv != argIds[a] && vals[bv].Kind is ValKind.Gpr or ValKind.FixedGpr && (X64Reg)vals[bv].Reg == target)
                            {
                                canLoadDirect = false;
                                break;
                            }
                        }
                    }

                    if (canLoadDirect)
                    {
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            int argVal = argIds[a];
                            if (isWindows && a == 3)
                                EmitStoreRawArgToStack(argVal, X64Reg.Rsp, 32);
                            else
                                EmitLoadRawArgIntoReg(argVal, GetCallArgReg(isWindows, a));
                        }
                        SpillAllLiveRegs();
                        asm.Mov64(isWindows ? X64Reg.Rcx : X64Reg.Rdi, RegCtx);
                    }
                    else
                    {
                        for (int a = 0; a < argIds.Length; a++)
                            EmitStoreRawArgToStack(argIds[a], X64Reg.Rsp, 32 + a * 8);
                        SpillAllLiveRegs();

                        for (int a = 4; a < argIds.Length; a++)
                        {
                            asm.MovLoad64(Tmp0, X64Reg.Rsp, 32 + a * 8);
                            asm.MovStore64(RegCtx, NativeExecContext.OffsetExtraArgs + (a - 4) * 8, Tmp0);
                        }

                        if (isWindows)
                        {
                            asm.Mov64(X64Reg.Rcx, RegCtx);
                            if (argIds.Length > 0) asm.MovLoad64(X64Reg.Rdx, X64Reg.Rsp, 32);
                            if (argIds.Length > 1) asm.MovLoad64(X64Reg.R8, X64Reg.Rsp, 40);
                            if (argIds.Length > 2) asm.MovLoad64(X64Reg.R9, X64Reg.Rsp, 48);
                            if (argIds.Length > 3) { asm.MovLoad64(Tmp0, X64Reg.Rsp, 56); asm.MovStore64(X64Reg.Rsp, 32, Tmp0); }
                        }
                        else
                        {
                            asm.Mov64(X64Reg.Rdi, RegCtx);
                            if (argIds.Length > 0) asm.MovLoad64(X64Reg.Rsi, X64Reg.Rsp, 32);
                            if (argIds.Length > 1) asm.MovLoad64(X64Reg.Rdx, X64Reg.Rsp, 40);
                            if (argIds.Length > 2) asm.MovLoad64(X64Reg.Rcx, X64Reg.Rsp, 48);
                            if (argIds.Length > 3) asm.MovLoad64(X64Reg.R8, X64Reg.Rsp, 56);
                        }
                    }

                    if (indirectCrossFunctionCalls && ins.Aux != fn.Id)
                    {
                        asm.MovLoad64(Tmp0, RegCtx, NativeExecContext.OffsetLocalFunctions);
                        asm.CallMem(Tmp0, ins.Aux * 8);
                    }
                    else
                    {
                        asm.CallLabel(funcEntryLabels[ins.Aux]);
                    }
                    asm.CmpMem32Imm(RegCtx, NativeExecContext.OffsetTrapCode, 0);
                    asm.Jcc(X64Cond.NE, lblEpilogueDec);

                    if (ins.Dest >= 0)
                    {
                        if (ins.ResultType == IrType.F64)
                        {
                            var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                            asm.MovqXmmFromGpr(dst, X64Reg.Rax);
                            CommitXmmDest(ins.Dest, dst, df);
                        }
                        else if (ins.ResultType == IrType.F32)
                        {
                            var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                            asm.MovdXmmFromGpr32(dst, X64Reg.Rax);
                            CommitXmmDest(ins.Dest, dst, df);
                        }
                        else
                        {
                            DefineGprResult(ins.Dest, X64Reg.Rax, ins.ResultType is IrType.I64 or IrType.ObjPtr);
                        }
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
                        asm.SubMem64Imm(RegCtx, NativeExecContext.OffsetFuel, (int)ins.Imm);
                        asm.Jcc(X64Cond.LE, lblTrapFuel);
                    }

                    if (ins.Aux == fn.Id)
                    {
                        // Self-tail-call: update own frame argument slots in place and jump directly to post-prologue loop header!
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            if ((argUsedMask & (1u << a)) != 0)
                                EmitStoreRawArgToStack(argIds[a], X64Reg.Rsp, 32 + a * 8);
                            else
                                FreeValueIfDead(argIds[a]);
                        }
                        SpillAllLiveRegs();

                        for (int a = 0; a < argIds.Length; a++)
                        {
                            if ((argUsedMask & (1u << a)) != 0)
                            {
                                asm.MovLoad64(Tmp0, X64Reg.Rsp, 32 + a * 8);
                                asm.MovStore64(frameBase, argsBaseDisp - a * 8, Tmp0);
                            }
                        }
                        asm.Jmp(lblSelfTailEntry);
                    }
                    else
                    {
                        // Cross-function tail-call: stage args, decrement RecursionDepth, restore callee-saved frame, and jump!
                        for (int a = 0; a < argIds.Length; a++)
                            EmitStoreRawArgToStack(argIds[a], X64Reg.Rsp, 32 + a * 8);
                        SpillAllLiveRegs();

                        for (int a = 4; a < argIds.Length; a++)
                        {
                            asm.MovLoad64(Tmp0, X64Reg.Rsp, 32 + a * 8);
                            asm.MovStore64(RegCtx, NativeExecContext.OffsetExtraArgs + (a - 4) * 8, Tmp0);
                        }

                        if (isWindows)
                        {
                            asm.Mov64(X64Reg.Rcx, RegCtx);
                            if (argIds.Length > 0) asm.MovLoad64(X64Reg.Rdx, X64Reg.Rsp, 32);
                            if (argIds.Length > 1) asm.MovLoad64(X64Reg.R8, X64Reg.Rsp, 40);
                            if (argIds.Length > 2) asm.MovLoad64(X64Reg.R9, X64Reg.Rsp, 48);
                            if (argIds.Length > 3) { asm.MovLoad64(Tmp0, X64Reg.Rsp, 56); asm.MovStore64(frameBase, winArg3Disp, Tmp0); }
                        }
                        else
                        {
                            asm.Mov64(X64Reg.Rdi, RegCtx);
                            if (argIds.Length > 0) asm.MovLoad64(X64Reg.Rsi, X64Reg.Rsp, 32);
                            if (argIds.Length > 1) asm.MovLoad64(X64Reg.Rdx, X64Reg.Rsp, 40);
                            if (argIds.Length > 2) asm.MovLoad64(X64Reg.Rcx, X64Reg.Rsp, 48);
                            if (argIds.Length > 3) asm.MovLoad64(X64Reg.R8, X64Reg.Rsp, 56);
                        }

                        if (needsRecursionGuard)
                            asm.AddMem32Imm(RegCtx, NativeExecContext.OffsetRecursionDepth, -1);

                        if (indirectCrossFunctionCalls)
                        {
                            asm.MovLoad64(Tmp0, RegCtx, NativeExecContext.OffsetLocalFunctions);
                            asm.MovLoad64(Tmp0, Tmp0, ins.Aux * 8);
                        }

                        EmitRestoreFrameAndPop();
                        if (indirectCrossFunctionCalls)
                            asm.JmpReg(Tmp0);
                        else
                            asm.Jmp(funcEntryLabels[ins.Aux]);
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
                        // Direct native C-ABI register call (zero DispatchUserHelper marshaling!)
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            int argVal = argIds[a];
                            var vt = fn.ValueTypes[argVal];
                            if (vt == IrType.F64) { var xmm = GetXmmOrLoad(argVal, FpTmp0); asm.MovsdStore(X64Reg.Rsp, 32 + a * 8, xmm); }
                            else if (vt == IrType.F32) { var xmm = GetXmmOrLoad(argVal, FpTmp0); asm.MovssStore(X64Reg.Rsp, 32 + a * 8, xmm); }
                            else if (vt == IrType.I64) { var gpr = GetGprOrLoad(argVal, Tmp0, true); asm.MovStore64(X64Reg.Rsp, 32 + a * 8, gpr); }
                            else { LoadGprInto(argVal, Tmp0, false); asm.Movsxd(Tmp0, Tmp0); asm.MovStore64(X64Reg.Rsp, 32 + a * 8, Tmp0); }
                        }
                        SpillAllLiveRegs();

                        if (isWindows)
                        {
                            ReadOnlySpan<X64Reg> winGprs = [X64Reg.Rcx, X64Reg.Rdx, X64Reg.R8, X64Reg.R9];
                            for (int a = 0; a < argIds.Length; a++)
                            {
                                var vt = fn.ValueTypes[argIds[a]];
                                if (vt == IrType.F64) asm.MovsdLoad((X64Xmm)a, X64Reg.Rsp, 32 + a * 8);
                                else if (vt == IrType.F32) asm.MovssLoad((X64Xmm)a, X64Reg.Rsp, 32 + a * 8);
                                else if (vt == IrType.I64) asm.MovLoad64(winGprs[a], X64Reg.Rsp, 32 + a * 8);
                                else asm.MovLoad32(winGprs[a], X64Reg.Rsp, 32 + a * 8);
                            }
                        }
                        else
                        {
                            ReadOnlySpan<X64Reg> sysVGprs = [X64Reg.Rdi, X64Reg.Rsi, X64Reg.Rdx, X64Reg.Rcx];
                            int intIdx = 0;
                            int fpIdx = 0;
                            for (int a = 0; a < argIds.Length; a++)
                            {
                                var vt = fn.ValueTypes[argIds[a]];
                                if (vt == IrType.F64) asm.MovsdLoad((X64Xmm)(fpIdx++), X64Reg.Rsp, 32 + a * 8);
                                else if (vt == IrType.F32) asm.MovssLoad((X64Xmm)(fpIdx++), X64Reg.Rsp, 32 + a * 8);
                                else if (vt == IrType.I64) asm.MovLoad64(sysVGprs[intIdx++], X64Reg.Rsp, 32 + a * 8);
                                else asm.MovLoad32(sysVGprs[intIdx++], X64Reg.Rsp, 32 + a * 8);
                            }
                        }

                        asm.MovImm64(Tmp0, unmanagedPtr);
                        asm.CallReg(Tmp0);

                        if (ins.Dest >= 0)
                        {
                            if (ins.ResultType is IrType.F64 or IrType.F32)
                                DefineXmmResult(ins.Dest, X64Xmm.Xmm0);
                            else
                                DefineGprResult(ins.Dest, X64Reg.Rax, ins.ResultType == IrType.I64);
                        }
                    }
                    else
                    {
                        for (int a = 0; a < argIds.Length; a++)
                            EmitStoreRawArgToStack(argIds[a], X64Reg.Rsp, 32 + a * 8);
                        SpillAllLiveRegs();

                        asm.MovImm32(Tmp0, ins.Aux);
                        asm.Lea(Tmp1, X64Reg.Rsp, 32);
                        asm.MovImm32(Tmp2, argIds.Length);
                        EmitCallBuiltInHelper(BuiltInHelperIndex.DispatchUserHelper);

                        if (ins.Dest >= 0)
                        {
                            if (ins.ResultType == IrType.F64)
                            {
                                var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                                asm.MovqXmmFromGpr(dst, X64Reg.Rax);
                                CommitXmmDest(ins.Dest, dst, df);
                            }
                            else if (ins.ResultType == IrType.F32)
                            {
                                var dst = PrepareXmmDest(ins.Dest, i, -1, -1, out bool df);
                                asm.MovdXmmFromGpr32(dst, X64Reg.Rax);
                                CommitXmmDest(ins.Dest, dst, df);
                            }
                            else
                            {
                                DefineGprResult(ins.Dest, X64Reg.Rax, ins.ResultType == IrType.I64);
                            }
                        }
                    }
                    break;
                }

                default:
                    throw new NotSupportedException($"Opcode {ins.Op} not supported in X64BaselineCompiler.");
            }
        }

        // --- Epilogue ---
        asm.BindLabel(lblEpilogueDec);
        if (needsRecursionGuard)
            asm.AddMem32Imm(RegCtx, NativeExecContext.OffsetRecursionDepth, -1);

        asm.BindLabel(lblEpilogueNoDec);
        EmitRestoreFrameAndPop();
        asm.Ret();

        // --- Trap Stubs (emit only stubs actually referenced by this function) ---
        void EmitTrapStub(int lbl, TrapKind kind, bool decDepth)
        {
            if (!asm.IsLabelReferenced(lbl)) return;
            asm.BindLabel(lbl);
            asm.MovStoreMemImm32(RegCtx, NativeExecContext.OffsetTrapCode, (int)kind);
            asm.Xor32(X64Reg.Rax, X64Reg.Rax);
            asm.Jmp(decDepth ? lblEpilogueDec : lblEpilogueNoDec);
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
            asm.MovStore32(RegCtx, NativeExecContext.OffsetTrapCode, X64Reg.Rax);
            asm.Xor32(X64Reg.Rax, X64Reg.Rax);
            asm.Jmp(lblEpilogueDec);

            void EmitCompactTrapStub(int lbl, TrapKind kind)
            {
                if (!asm.IsLabelReferenced(lbl)) return;
                asm.BindLabel(lbl);
                asm.MovImm32(X64Reg.Rax, (int)kind);
                asm.Jmp(lblTrapShared);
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

        // --- 16-Byte Aligned Vector Sign Masks (for Andpd/Xorpd/Andps/Xorps Abs/Neg) ---
        if (absMaskLabel >= 0 || negMaskLabel >= 0 || absMaskF32Label >= 0 || negMaskF32Label >= 0)
        {
            asm.Align(16, 0xCC);
            if (absMaskLabel >= 0)
            {
                asm.BindLabel(absMaskLabel);
                asm.Emit64(0x7FFF_FFFF_FFFF_FFFFL);
                asm.Emit64(0x7FFF_FFFF_FFFF_FFFFL);
            }
            if (negMaskLabel >= 0)
            {
                asm.BindLabel(negMaskLabel);
                asm.Emit64(unchecked((long)0x8000_0000_0000_0000UL));
                asm.Emit64(unchecked((long)0x8000_0000_0000_0000UL));
            }
            if (absMaskF32Label >= 0)
            {
                asm.BindLabel(absMaskF32Label);
                asm.Emit64(0x7FFF_FFFF_7FFF_FFFFL);
                asm.Emit64(0x7FFF_FFFF_7FFF_FFFFL);
            }
            if (negMaskF32Label >= 0)
            {
                asm.BindLabel(negMaskF32Label);
                asm.Emit64(unchecked((long)0x8000_0000_8000_0000UL));
                asm.Emit64(unchecked((long)0x8000_0000_8000_0000UL));
            }
        }

        // --- 8-Byte Aligned F64 Constant Pool ---
        if (pendingF64Consts is not null)
        {
            asm.Align(8, 0xCC);
            for (int k = 0; k < pendingF64Consts.Count; k++)
            {
                var (bits, lbl) = pendingF64Consts[k];
                asm.BindLabel(lbl);
                asm.Emit64(bits);
            }
        }

        // --- 4-Byte Aligned F32 Constant Pool ---
        if (pendingF32Consts is not null)
        {
            asm.Align(4, 0xCC);
            for (int k = 0; k < pendingF32Consts.Count; k++)
            {
                var (bits, lbl) = pendingF32Consts[k];
                asm.BindLabel(lbl);
                asm.Emit32(bits);
            }
        }

        // --- Switch Jump Tables ---
        if (pendingSwitchTables is not null)
        {
            for (int k = 0; k < pendingSwitchTables.Count; k++)
            {
                var (tableLabel, targets) = pendingSwitchTables[k];
                asm.Align(4, 0xCC);
                asm.BindLabel(tableLabel);
                int tableBasePos = asm.Position;
                for (int t = 0; t < targets.Length; t++)
                    asm.Emit32(asm.GetLabelOffset(irLabels[targets[t]]) - tableBasePos);
            }
        }
    }
}
