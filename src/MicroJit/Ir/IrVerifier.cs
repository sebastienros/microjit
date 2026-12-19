using System.Text;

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
        : this(functionName, instructionIndex, message, default)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="IrVerificationException"/> that also reports where the offending instruction was built.
    /// </summary>
    /// <param name="functionName">The name of the function that failed verification.</param>
    /// <param name="instructionIndex">The offending instruction index, or <c>-1</c> for function-level errors.</param>
    /// <param name="message">Description of the violated invariant.</param>
    /// <param name="sourceLocation">Position of the builder call nearest to the offending instruction, if known.</param>
    public IrVerificationException(string functionName, int instructionIndex, string message, IrSourceLocation sourceLocation)
        : base(sourceLocation.IsKnown
            ? $"IR verification failed in '{functionName}' at instruction #{instructionIndex}: {message} (built near {sourceLocation})"
            : $"IR verification failed in '{functionName}' at instruction #{instructionIndex}: {message}")
    {
        FunctionName = functionName;
        InstructionIndex = instructionIndex;
        Detail = message;
        SourceLocation = sourceLocation;
    }

    /// <summary>
    /// Gets the description of the violated invariant, without the function, instruction and source position prefix.
    /// </summary>
    public string Detail { get; }

    /// <summary>
    /// Gets the C# source position of the builder call nearest to the offending instruction, captured through
    /// caller-info attributes. <see cref="IrSourceLocation.IsKnown"/> is <see langword="false"/> when none was captured.
    /// </summary>
    public IrSourceLocation SourceLocation { get; }
}

/// <summary>
/// Statically verifies every function in an <see cref="IrModule"/> before interpretation or machine-code emission.
/// </summary>
/// <remarks>
/// Guarantees SSA value defined-before-use, operand type safety, valid label and switch targets,
/// static <see cref="ValWindow"/> bounds and writability, exact CFG dominance of window definitions,
/// and proper block termination on every control-flow path.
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

        for (int f = 0; f < module.Functions.Length; f++)
        {
            var fn = module.Functions[f];
            try
            {
                VerifyFunction(module, fn);
            }
            catch (IrVerificationException ex) when (!ex.SourceLocation.IsKnown && fn.TryGetSourceLocation(ex.InstructionIndex, out var location))
            {
                // Point the failure at the frontend line that built the instruction.
                throw new IrVerificationException(ex.FunctionName, ex.InstructionIndex, ex.Detail, location);
            }
        }
    }

    private static void VerifyFunction(IrModule module, IrFunction fn)
    {
        if (fn.Signature.ReturnType == IrType.Ptr)
            throw new IrVerificationException(fn.Name, -1, "Function return type cannot be Ptr.");
        for (int p = 0; p < fn.Signature.Parameters.Length; p++)
        {
            if (fn.Signature.Parameters[p] is IrType.Void or IrType.Ptr)
                throw new IrVerificationException(fn.Name, -1, $"Parameter {p} cannot be {fn.Signature.Parameters[p]}.");
        }
        for (int loc = 0; loc < fn.Locals.Length; loc++)
        {
            if (fn.Locals[loc] is IrType.Void or IrType.Ptr)
                throw new IrVerificationException(fn.Name, -1, $"Local {loc} cannot be {fn.Locals[loc]}.");
        }

        var labelMarks = new int[fn.LabelCount];
        Array.Fill(labelMarks, -1);

        var valDefIdx = new int[fn.ValueTypes.Length];
        Array.Fill(valDefIdx, -1);
        var instrs = fn.Instructions;

        // Pass 1a: label definitions must occur exactly once; prefix count of labels & first branch for O(1) dominance fast-paths
        var labelPrefix = new int[instrs.Length + 1];
        int firstBranchIdx = instrs.Length;
        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            int isLbl = 0;
            if (ins.Op == IrOp.Label)
            {
                isLbl = 1;
                if ((uint)ins.Src0 >= (uint)fn.LabelCount)
                    throw new IrVerificationException(fn.Name, i, $"Invalid label ID {ins.Src0}.");
                if (labelMarks[ins.Src0] != -1)
                    throw new IrVerificationException(fn.Name, i, $"Label L{ins.Src0} is marked more than once.");
                labelMarks[ins.Src0] = i;
            }
            else if (firstBranchIdx == instrs.Length && ins.Op is IrOp.Jump or IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.Switch or IrOp.Return or IrOp.Trap)
            {
                firstBranchIdx = i;
            }
            labelPrefix[i + 1] = labelPrefix[i] + isLbl;
        }

        for (int l = 0; l < labelMarks.Length; l++)
        {
            if (labelMarks[l] == -1)
                throw new IrVerificationException(fn.Name, -1, $"Label L{l} was defined but never marked.",
                    l < fn.LabelLocations.Length ? fn.LabelLocations[l] : default);
        }

        void ExpectLabel(int lbl, int idx)
        {
            if ((uint)lbl >= (uint)fn.LabelCount)
                throw new IrVerificationException(fn.Name, idx, $"Invalid branch target label L{lbl}.");
        }

        // Pass 1b: validate all control-flow label & switch-table targets upfront so CFG dominance traversal is always safe
        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.Jump:
                    ExpectLabel(ins.Src0, i);
                    break;
                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                    ExpectLabel(ins.Src1, i);
                    break;
                case IrOp.Switch:
                    if ((uint)ins.Aux >= (uint)fn.SwitchTables.Length)
                        throw new IrVerificationException(fn.Name, i, "Invalid switch table index.");
                    var tbl = fn.SwitchTables[ins.Aux];
                    ExpectLabel(tbl.DefaultLabel, i);
                    foreach (int target in tbl.TargetLabels)
                        ExpectLabel(target, i);
                    break;
            }
        }

        // Window metadata for statically verified hoisted slices
        int[]? windowByteLen = null;
        bool[]? windowWritable = null;
        Dictionary<int, bool[]>? bypassReachableCache = null;

        bool DoesDefDominate(int defIdx, int useIdx)
        {
            if (defIdx < 0 || defIdx >= useIdx) return false;
            // Fast path 1: defined in the entry block before any branch/terminator -> dominates everything after it.
            if (defIdx < firstBranchIdx)
                return true;
            // Fast path 2: no Label between defIdx and useIdx -> only reachable by falling through from defIdx.
            if (labelPrefix[useIdx + 1] == labelPrefix[defIdx + 1])
                return true;

            bypassReachableCache ??= new Dictionary<int, bool[]>();
            if (!bypassReachableCache.TryGetValue(defIdx, out var reachable))
            {
                // Compute exact set of instructions reachable from entry 0 WITHOUT executing defIdx.
                reachable = new bool[instrs.Length];
                var queue = new Queue<int>();
                if (defIdx != 0)
                {
                    reachable[0] = true;
                    queue.Enqueue(0);
                }

                void Visit(int target)
                {
                    if ((uint)target < (uint)instrs.Length && target != defIdx && !reachable[target])
                    {
                        reachable[target] = true;
                        queue.Enqueue(target);
                    }
                }

                while (queue.Count > 0)
                {
                    int pc = queue.Dequeue();
                    ref readonly var cur = ref instrs[pc];
                    switch (cur.Op)
                    {
                        case IrOp.Return:
                        case IrOp.Trap:
                            break;
                        case IrOp.Jump:
                            Visit(labelMarks[cur.Src0]);
                            break;
                        case IrOp.BranchIfTrue:
                        case IrOp.BranchIfFalse:
                            Visit(pc + 1);
                            Visit(labelMarks[cur.Src1]);
                            break;
                        case IrOp.Switch:
                            var tbl = fn.SwitchTables[cur.Aux];
                            Visit(labelMarks[tbl.DefaultLabel]);
                            foreach (int t in tbl.TargetLabels)
                                Visit(labelMarks[t]);
                            break;
                        default:
                            Visit(pc + 1);
                            break;
                    }
                }

                bypassReachableCache[defIdx] = reachable;
            }

            return !reachable[useIdx];
        }

        void ExpectVal(int valId, IrType expected, int idx)
        {
            if ((uint)valId >= (uint)fn.ValueTypes.Length || valDefIdx[valId] < 0)
                throw new IrVerificationException(fn.Name, idx, $"Value v{valId} used before definition or out of range.");
            if (fn.ValueTypes[valId] != expected)
                throw new IrVerificationException(fn.Name, idx, $"Value v{valId} has type {fn.ValueTypes[valId]}, expected {expected}.");
            if (!DoesDefDominate(valDefIdx[valId], idx))
                throw new IrVerificationException(fn.Name, idx, $"Value v{valId} defined at #{valDefIdx[valId]} does not dominate its use at #{idx}.");
        }

        void ExpectWindow(int winId, long constOffset, int width, bool requireWritable, int idx)
        {
            ExpectVal(winId, IrType.Ptr, idx);
            if (windowByteLen == null || windowWritable == null || windowByteLen[winId] <= 0)
                throw new IrVerificationException(fn.Name, idx, $"Value v{winId} is not a verified buffer window.");
            if (requireWritable && !windowWritable[winId])
                throw new IrVerificationException(fn.Name, idx, $"Window v{winId} is read-only and cannot be written to.");
            if (constOffset < 0 || width > windowByteLen[winId] || constOffset > windowByteLen[winId] - width)
                throw new IrVerificationException(fn.Name, idx, $"Window v{winId} access [{constOffset}..{constOffset} + {width}) exceeds verified window length {windowByteLen[winId]}.");
        }

        void ExpectData(int dataId, int idx, int minLen = 0)
        {
            if ((uint)dataId >= (uint)module.ConstData.Length)
                throw new IrVerificationException(fn.Name, idx, $"Invalid DataId {dataId}.");
            if (module.ConstData[dataId].Length < minLen)
                throw new IrVerificationException(fn.Name, idx, $"DataId {dataId} length {module.ConstData[dataId].Length} is smaller than required {minLen} bytes.");
        }

        // Pass 2: validate operands, types, data/helper/func IDs
        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];

            switch (ins.Op)
            {
                case IrOp.Nop:
                case IrOp.Label:
                case IrOp.Trap:
                    break;

                case IrOp.CheckFuel:
                    if (ins.Imm <= 0 || ins.Imm > int.MaxValue)
                        throw new IrVerificationException(fn.Name, i, $"CheckFuel cost {ins.Imm} must be in [1..Int32.MaxValue].");
                    break;

                case IrOp.ConstI32:
                case IrOp.ConstI64:
                case IrOp.ConstF64:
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
                    ExpectVal(ins.Src1, fn.Locals[ins.Src0], i);
                    break;

                case IrOp.AddI32: case IrOp.SubI32: case IrOp.MulI32: case IrOp.DivSI32: case IrOp.RemSI32:
                case IrOp.AndI32: case IrOp.OrI32: case IrOp.XorI32: case IrOp.ShlI32: case IrOp.ShrSI32: case IrOp.ShrUI32:
                case IrOp.EqI32: case IrOp.NeI32: case IrOp.LtSI32: case IrOp.LeSI32: case IrOp.GtSI32: case IrOp.GeSI32:
                case IrOp.LtUI32: case IrOp.GtUI32:
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    break;

                case IrOp.NegI32:
                case IrOp.I32ToI64:
                case IrOp.I32ToI64U:
                case IrOp.I32ToF64:
                    ExpectVal(ins.Src0, IrType.I32, i);
                    break;

                case IrOp.AddI64: case IrOp.SubI64: case IrOp.MulI64: case IrOp.DivSI64: case IrOp.RemSI64:
                case IrOp.AndI64: case IrOp.OrI64: case IrOp.XorI64: case IrOp.ShlI64: case IrOp.ShrSI64: case IrOp.ShrUI64:
                case IrOp.EqI64: case IrOp.NeI64: case IrOp.LtSI64: case IrOp.LeSI64: case IrOp.GtSI64: case IrOp.GeSI64:
                    ExpectVal(ins.Src0, IrType.I64, i);
                    ExpectVal(ins.Src1, IrType.I64, i);
                    break;

                case IrOp.NegI64:
                case IrOp.I64ToI32:
                case IrOp.I64ToF64:
                case IrOp.BitCastI64ToF64:
                    ExpectVal(ins.Src0, IrType.I64, i);
                    break;

                case IrOp.AddF64: case IrOp.SubF64: case IrOp.MulF64: case IrOp.DivF64:
                case IrOp.MinF64: case IrOp.MaxF64:
                case IrOp.EqF64: case IrOp.NeF64: case IrOp.LtF64: case IrOp.LeF64: case IrOp.GtF64: case IrOp.GeF64:
                    ExpectVal(ins.Src0, IrType.F64, i);
                    ExpectVal(ins.Src1, IrType.F64, i);
                    break;

                case IrOp.NegF64: case IrOp.SqrtF64: case IrOp.AbsF64: case IrOp.FloorF64: case IrOp.CeilF64:
                case IrOp.F64ToI32: case IrOp.F64ToI64: case IrOp.BitCastF64ToI64:
                    ExpectVal(ins.Src0, IrType.F64, i);
                    break;

                case IrOp.BufLen:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    break;

                case IrOp.BufLoadU8: case IrOp.BufLoadU16: case IrOp.BufLoadI32: case IrOp.BufLoadI64: case IrOp.BufLoadF64:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    break;

                case IrOp.BufStoreU8: case IrOp.BufStoreU16: case IrOp.BufStoreI32:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    break;

                case IrOp.BufStoreI64:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectVal(ins.Src1, IrType.I64, i);
                    break;

                case IrOp.BufStoreF64:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectVal(ins.Src1, IrType.F64, i);
                    break;

                case IrOp.CheckBufWindow:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    if (ins.Dest < 0 || ins.ResultType != IrType.Ptr)
                        throw new IrVerificationException(fn.Name, i, "CheckBufWindow must define a Ptr value.");
                    if ((uint)ins.Dest >= (uint)fn.ValueTypes.Length)
                        throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} out of range.");
                    if (ins.Imm <= 0 || ins.Imm > int.MaxValue)
                        throw new IrVerificationException(fn.Name, i, $"CheckBufWindow length {ins.Imm} must be in [1..Int32.MaxValue].");
                    if (ins.Src1 is not (0 or 1))
                        throw new IrVerificationException(fn.Name, i, "CheckBufWindow writable flag must be 0 or 1.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    windowByteLen ??= new int[fn.ValueTypes.Length];
                    windowWritable ??= new bool[fn.ValueTypes.Length];
                    windowByteLen[ins.Dest] = (int)ins.Imm;
                    windowWritable[ins.Dest] = ins.Src1 != 0;
                    break;

                case IrOp.WindowLoadU8:
                    ExpectWindow(ins.Src0, ins.Imm, 1, requireWritable: false, i);
                    break;
                case IrOp.WindowLoadU16:
                    ExpectWindow(ins.Src0, ins.Imm, 2, requireWritable: false, i);
                    break;
                case IrOp.WindowLoadI32:
                    ExpectWindow(ins.Src0, ins.Imm, 4, requireWritable: false, i);
                    break;
                case IrOp.WindowLoadI64:
                case IrOp.WindowLoadF64:
                    ExpectWindow(ins.Src0, ins.Imm, 8, requireWritable: false, i);
                    break;

                case IrOp.WindowStoreU8:
                    ExpectWindow(ins.Src0, ins.Imm, 1, requireWritable: true, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    break;
                case IrOp.WindowStoreU16:
                    ExpectWindow(ins.Src0, ins.Imm, 2, requireWritable: true, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    break;
                case IrOp.WindowStoreI32:
                    ExpectWindow(ins.Src0, ins.Imm, 4, requireWritable: true, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    break;
                case IrOp.WindowStoreI64:
                    ExpectWindow(ins.Src0, ins.Imm, 8, requireWritable: true, i);
                    ExpectVal(ins.Src1, IrType.I64, i);
                    break;
                case IrOp.WindowStoreF64:
                    ExpectWindow(ins.Src0, ins.Imm, 8, requireWritable: true, i);
                    ExpectVal(ins.Src1, IrType.F64, i);
                    break;

                case IrOp.DataLen:
                    ExpectData(ins.Aux, i);
                    break;

                case IrOp.DataLoadU8: case IrOp.DataLoadU16: case IrOp.DataLoadI64:
                    ExpectData(ins.Aux, i);
                    ExpectVal(ins.Src0, IrType.I32, i);
                    break;

                case IrOp.MatchBytes:
                {
                    int bufId = (int)(ins.Imm & 0xFFFFFFFF);
                    int dataId = (int)((ulong)ins.Imm >> 32);
                    if (bufId < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectData(dataId, i);
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    ExpectVal(ins.Src2, IrType.I32, i);
                    break;
                }

                case IrOp.FindCharU16:
                case IrOp.FindByteU8:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    break;

                case IrOp.FindCharRangeU16:
                case IrOp.SkipCharRangeU16:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectVal(ins.Src1, IrType.I32, i);
                    ExpectVal(ins.Src2, IrType.I32, i);
                    break;

                case IrOp.FindCharBitmapU16:
                case IrOp.SkipCharBitmapU16:
                    if (ins.Aux < 0) throw new IrVerificationException(fn.Name, i, "Negative BufferId.");
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectData((int)ins.Imm, i, minLen: 16);
                    break;

                case IrOp.Jump:
                    ExpectLabel(ins.Src0, i);
                    break;

                case IrOp.BranchIfTrue:
                case IrOp.BranchIfFalse:
                    ExpectVal(ins.Src0, IrType.I32, i);
                    ExpectLabel(ins.Src1, i);
                    break;

                case IrOp.Switch:
                {
                    ExpectVal(ins.Src0, IrType.I32, i);
                    if ((uint)ins.Aux >= (uint)fn.SwitchTables.Length)
                        throw new IrVerificationException(fn.Name, i, "Invalid switch table index.");
                    var tbl = fn.SwitchTables[ins.Aux];
                    ExpectLabel(tbl.DefaultLabel, i);
                    foreach (int target in tbl.TargetLabels)
                        ExpectLabel(target, i);
                    break;
                }

                case IrOp.Return:
                    if (fn.Signature.ReturnType != IrType.Void)
                        ExpectVal(ins.Src0, fn.Signature.ReturnType, i);
                    break;

                case IrOp.CallLocal:
                {
                    if ((uint)ins.Aux >= (uint)module.Functions.Length)
                        throw new IrVerificationException(fn.Name, i, $"Invalid FuncId {ins.Aux}.");
                    var sig = module.Functions[ins.Aux].Signature;
                    VerifyCall(fn, sig, ins, i, ExpectVal);
                    break;
                }

                case IrOp.CallHelper:
                {
                    if ((uint)ins.Aux >= (uint)module.ExpectedHelpers.Length)
                        throw new IrVerificationException(fn.Name, i, $"Invalid HelperId {ins.Aux}.");
                    var sig = module.ExpectedHelpers[ins.Aux];
                    VerifyCall(fn, sig, ins, i, ExpectVal);
                    break;
                }

                default:
                    throw new IrVerificationException(fn.Name, i, $"Unknown opcode {ins.Op}.");
            }

            if (ins.Dest >= 0)
            {
                if ((uint)ins.Dest >= (uint)valDefIdx.Length)
                    throw new IrVerificationException(fn.Name, i, $"Dest v{ins.Dest} out of range.");
                if (valDefIdx[ins.Dest] >= 0)
                    throw new IrVerificationException(fn.Name, i, $"Value v{ins.Dest} defined more than once (violates SSA).");
                valDefIdx[ins.Dest] = i;
            }
        }

        // Pass 3: ensure function cannot fall off the end without Return/Trap/Jump
        if (instrs.Length == 0)
            throw new IrVerificationException(fn.Name, 0, "Function has no instructions.");

        var lastOp = instrs[^1].Op;
        if (lastOp is not (IrOp.Return or IrOp.Trap or IrOp.Jump or IrOp.Switch))
            throw new IrVerificationException(fn.Name, instrs.Length - 1, $"Function must end with Return, Trap, Jump, or Switch (ended with {lastOp}).");
    }

    private static void VerifyCall(
        IrFunction fn,
        IrFunctionSignature sig,
        in IrInstruction ins,
        int idx,
        Action<int, IrType, int> expectVal)
    {
        if ((uint)ins.Src0 >= (uint)fn.CallArgs.Length)
            throw new IrVerificationException(fn.Name, idx, "Invalid call args index.");
        var args = fn.CallArgs[ins.Src0].ArgValueIds;
        if (args.Length != sig.Parameters.Length)
            throw new IrVerificationException(fn.Name, idx, $"Call arg count mismatch: expected {sig.Parameters.Length}, got {args.Length}.");
        for (int a = 0; a < args.Length; a++)
            expectVal(args[a], sig.Parameters[a], idx);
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
                else if (ins.Op is IrOp.ConstI32 or IrOp.ConstI64 or IrOp.CheckFuel)
                    sb.Append($" {ins.Imm}");
                else if (ins.Op == IrOp.Trap)
                    sb.Append($" {(TrapKind)ins.Imm}");
                else if (ins.Op == IrOp.Jump)
                    sb.Append($" L{ins.Src0}");
                else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse)
                    sb.Append($" v{ins.Src0}, L{ins.Src1}");
                else if (ins.Op == IrOp.LoadLocal)
                    sb.Append($" loc{ins.Src0}");
                else if (ins.Op == IrOp.StoreLocal)
                    sb.Append($" loc{ins.Src0}, v{ins.Src1}");
                else if (ins.Op == IrOp.Arg)
                    sb.Append($" #{ins.Src0}");
                else if (ins.Op == IrOp.CheckBufWindow)
                    sb.Append($" buf{ins.Aux}, v{ins.Src0}, len={ins.Imm}{(ins.Src1 != 0 ? ", rw" : "")}");
                else if (ins.Op is IrOp.WindowLoadU8 or IrOp.WindowLoadU16 or IrOp.WindowLoadI32 or IrOp.WindowLoadI64 or IrOp.WindowLoadF64)
                    sb.Append($" v{ins.Src0} + {ins.Imm}");
                else if (ins.Op is IrOp.WindowStoreU8 or IrOp.WindowStoreU16 or IrOp.WindowStoreI32 or IrOp.WindowStoreI64 or IrOp.WindowStoreF64)
                    sb.Append($" v{ins.Src0} + {ins.Imm}, v{ins.Src1}");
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
