using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace MicroJit.Ir;

/// <summary>
/// Imperative builder for an immutable, statically verifiable <see cref="IrModule"/>.
/// </summary>
/// <remarks>
/// Declare all functions (via <see cref="DeclareFunction"/> for mutually recursive calls or <see cref="DefineFunction"/>),
/// embed any read-only byte tables or ASCII bitmaps, declare expected host helper signatures, and call <see cref="Build"/>
/// to produce an immutable <see cref="IrModule"/> ready for <see cref="Runtime.JitCompiler.Compile"/>.
/// </remarks>
/// <example>
/// <code language="csharp">
/// var mb = new IrModuleBuilder();
/// var fn = mb.DefineFunction("sum_to_n", IrType.I32, IrType.I32);
/// var n = fn.ArgI32(0);
/// var acc = fn.DeclareLocalI32();
/// var i = fn.DeclareLocalI32();
/// fn.StoreLocal(acc, fn.ConstI32(0));
/// fn.StoreLocal(i, fn.ConstI32(1));
///
/// fn.While(
///     () =&gt; fn.LeS(fn.LoadLocal(i), n),
///     () =&gt;
///     {
///         fn.StoreLocal(acc, fn.Add(fn.LoadLocal(acc), fn.LoadLocal(i)));
///         fn.StoreLocal(i, fn.Add(fn.LoadLocal(i), fn.ConstI32(1)));
///     });
///
/// fn.Return(fn.LoadLocal(acc));
/// using var module = JitCompiler.Compile(mb.Build());
/// </code>
/// </example>
public sealed class IrModuleBuilder
{
    private readonly List<IrFunctionBuilder> _functions = new();
    private readonly List<byte[]> _constData = new();
    private readonly List<IrFunctionSignature> _declaredHelpers = new();
    private bool _built;

    /// <summary>
    /// Declares a function signature in the module without emitting its body yet, enabling forward and mutually recursive calls.
    /// </summary>
    /// <param name="name">Unique function name used when looking up or creating sessions on <see cref="Runtime.CompiledModule"/>.</param>
    /// <param name="returnType">The function's scalar return type (or <see cref="IrType.Void"/>).</param>
    /// <param name="parameterTypes">Up to <see cref="IrFunctionSignature.MaxParameters"/> scalar parameter types.</param>
    /// <returns>A <see cref="FuncId"/> that can be passed to <see cref="GetBuilder"/> or <see cref="IrFunctionBuilder.CallLocal"/>.</returns>
    public FuncId DeclareFunction(string name, IrType returnType, params IrType[] parameterTypes)
    {
        EnsureNotBuilt();
        var id = _functions.Count;
        var sig = new IrFunctionSignature(returnType, parameterTypes);
        _functions.Add(new IrFunctionBuilder(this, id, name, sig));
        return new FuncId(id);
    }

    /// <summary>
    /// Retrieves the <see cref="IrFunctionBuilder"/> for a function previously declared via <see cref="DeclareFunction"/>.
    /// </summary>
    /// <param name="funcId">The identifier returned by <see cref="DeclareFunction"/>.</param>
    /// <returns>The builder used to emit instructions for that function.</returns>
    public IrFunctionBuilder GetBuilder(FuncId funcId)
    {
        EnsureNotBuilt();
        return _functions[funcId.Index];
    }

    /// <summary>
    /// Declares a function and immediately returns its <see cref="IrFunctionBuilder"/>.
    /// </summary>
    /// <param name="name">Function name.</param>
    /// <param name="returnType">The function's scalar return type (or <see cref="IrType.Void"/>).</param>
    /// <param name="parameterTypes">Up to <see cref="IrFunctionSignature.MaxParameters"/> scalar parameter types.</param>
    /// <returns>A new <see cref="IrFunctionBuilder"/> for emitting the function body.</returns>
    public IrFunctionBuilder DefineFunction(string name, IrType returnType, params IrType[] parameterTypes)
    {
        var id = DeclareFunction(name, returnType, parameterTypes);
        return _functions[id.Index];
    }

    /// <summary>
    /// Declares a managed host helper signature expected at the returned <see cref="HelperId"/> index.
    /// </summary>
    /// <param name="returnType">The helper's scalar return type (or <see cref="IrType.Void"/>).</param>
    /// <param name="parameterTypes">Up to <see cref="IrFunctionSignature.MaxParameters"/> scalar parameter types.</param>
    /// <returns>The assigned <see cref="HelperId"/>, verified against <see cref="Runtime.HostHelperRegistry"/> at compile time.</returns>
    public HelperId DeclareHelper(IrType returnType, params IrType[] parameterTypes)
    {
        EnsureNotBuilt();
        var id = _declaredHelpers.Count;
        _declaredHelpers.Add(new IrFunctionSignature(returnType, parameterTypes));
        return new HelperId(id);
    }

    /// <summary>
    /// Embeds an immutable read-only byte blob in the module's constant data section.
    /// </summary>
    /// <param name="bytes">The bytes to copy into the module's read-only data arena.</param>
    /// <returns>A <see cref="DataId"/> referencing the embedded blob for <see cref="IrFunctionBuilder.MatchBytes"/> or <c>DataLoad*</c>.</returns>
    public DataId AddConstData(ReadOnlySpan<byte> bytes)
    {
        EnsureNotBuilt();
        var id = _constData.Count;
        _constData.Add(bytes.ToArray());
        return new DataId(id);
    }

    /// <summary>
    /// Embeds a 128-bit (16-byte) ASCII character membership bitmap containing every ASCII character in <paramref name="chars"/>.
    /// </summary>
    /// <param name="chars">Characters to include in the bitmap (non-ASCII characters &gt;= 128 are ignored).</param>
    /// <returns>A <see cref="DataId"/> suitable for <see cref="IrFunctionBuilder.FindCharBitmapU16"/> and <see cref="IrFunctionBuilder.SkipCharBitmapU16"/>.</returns>
    public DataId AddAsciiBitmap(ReadOnlySpan<char> chars)
    {
        Span<byte> bitmap = stackalloc byte[16];
        foreach (char c in chars)
        {
            if (c < 128)
                bitmap[c >> 3] |= (byte)(1 << (c & 7));
        }
        return AddConstData(bitmap);
    }

    /// <summary>
    /// Embeds a 128-bit (16-byte) ASCII character membership bitmap for one or more inclusive ranges <c>[Lo..Hi]</c>.
    /// </summary>
    /// <param name="ranges">Inclusive ASCII character ranges to set in the bitmap.</param>
    /// <returns>A <see cref="DataId"/> suitable for <see cref="IrFunctionBuilder.FindCharBitmapU16"/> and <see cref="IrFunctionBuilder.SkipCharBitmapU16"/>.</returns>
    /// <example>
    /// <code language="csharp">
    /// // Word-character bitmap matching [0-9A-Za-z_]
    /// var wordBmp = mb.AddAsciiBitmapRanges(('0', '9'), ('A', 'Z'), ('a', 'z'), ('_', '_'));
    /// </code>
    /// </example>
    public DataId AddAsciiBitmapRanges(params (char Lo, char Hi)[] ranges)
    {
        Span<byte> bitmap = stackalloc byte[16];
        foreach (var (lo, hi) in ranges)
        {
            int start = Math.Max(0, (int)lo);
            int end = Math.Min(127, (int)hi);
            for (int c = start; c <= end; c++)
                bitmap[c >> 3] |= (byte)(1 << (c & 7));
        }
        return AddConstData(bitmap);
    }

    /// <summary>
    /// Finalizes this builder into an immutable <see cref="IrModule"/> and optionally runs <see cref="IrVerifier.Verify"/>.
    /// </summary>
    /// <param name="verify">When <see langword="true"/> (default), validates all functions immediately and throws <see cref="IrVerificationException"/> on invalid IR.</param>
    /// <returns>The immutable <see cref="IrModule"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown if <see cref="Build"/> has already been called on this instance.</exception>
    /// <exception cref="IrVerificationException">Thrown when <paramref name="verify"/> is <see langword="true"/> and verification fails.</exception>
    public IrModule Build(bool verify = true)
    {
        EnsureNotBuilt();
        _built = true;

        var builtFuncs = ImmutableArray.CreateBuilder<IrFunction>(_functions.Count);
        foreach (var fb in _functions)
            builtFuncs.Add(fb.BuildInternal());

        var module = new IrModule(
            builtFuncs.MoveToImmutable(),
            [.. _constData],
            [.. _declaredHelpers]);

        if (verify)
            IrVerifier.Verify(module);

        return module;
    }

    private void EnsureNotBuilt()
    {
        if (_built)
            throw new InvalidOperationException("IrModuleBuilder has already been built.");
    }

    internal IrFunctionSignature GetFunctionSignature(FuncId funcId) => _functions[funcId.Index].Signature;
    internal IrFunctionSignature GetHelperSignature(HelperId helperId) => _declaredHelpers[helperId.Index];
    internal int DataCount => _constData.Count;
}

/// <summary>
/// Zero-AST imperative builder emitting flat IR instructions for a single function.
/// </summary>
/// <remarks>
/// Uses distinct strongly-typed value handles (<see cref="ValI32"/>, <see cref="ValI64"/>, <see cref="ValF64"/>,
/// <see cref="ValWindow"/>) and local handles (<see cref="LocalI32"/>, <see cref="LocalI64"/>, <see cref="LocalF64"/>)
/// so type mismatches are caught at C# compile time. Prefer structured control-flow helpers (<see cref="If"/>,
/// <see cref="IfElse(ValI32, Action, Action, string, int)"/>, <see cref="While(Func{ValI32}, Action, int, string, int)"/>, <see cref="Switch"/>) over raw labels whenever possible.
/// </remarks>
/// <example>
/// <code language="csharp">
/// var mb = new IrModuleBuilder();
/// var fn = mb.DefineFunction("clamp", IrType.F64, IrType.F64, IrType.F64, IrType.F64);
/// var x = fn.ArgF64(0);
/// var lo = fn.ArgF64(1);
/// var hi = fn.ArgF64(2);
/// var result = fn.DeclareLocalF64();
/// fn.StoreLocal(result, x);
///
/// fn.If(fn.Lt(x, lo), () =&gt; fn.StoreLocal(result, lo));
/// fn.If(fn.Gt(fn.LoadLocal(result), hi), () =&gt; fn.StoreLocal(result, hi));
/// fn.Return(fn.LoadLocal(result));
/// </code>
/// </example>
public sealed class IrFunctionBuilder
{
    private readonly IrModuleBuilder _module;
    private readonly List<IrType> _locals = new();
    private readonly List<IrInstruction> _instructions = new();
    private readonly List<IrType> _valueTypes = new();
    private readonly List<IrSwitchTable> _switchTables = new();
    private readonly List<IrCallArgs> _callArgs = new();
    private readonly List<IrSourceLocation> _labelLocations = new();
    private List<IrSourceMark>? _sourceMarks;
    private IrSourceLocation _pendingLocation;
    private int _labelCount;

    /// <summary>Gets the zero-based integer index of this function within its <see cref="IrModuleBuilder"/>.</summary>
    public int Id { get; }

    /// <summary>Gets the strongly-typed <see cref="Ir.FuncId"/> handle for this function.</summary>
    public FuncId FuncId => new(Id);

    /// <summary>Gets the function's name.</summary>
    public string Name { get; }

    /// <summary>Gets the function's parameter and return type signature.</summary>
    public IrFunctionSignature Signature { get; }

    internal IrFunctionBuilder(IrModuleBuilder module, int id, string name, IrFunctionSignature signature)
    {
        _module = module;
        Id = id;
        Name = name;
        Signature = signature;
    }

    private void AddInstr(IrInstruction instruction)
    {
        if (_pendingLocation.Line > 0)
        {
            (_sourceMarks ??= new()).Add(new IrSourceMark(_instructions.Count, _pendingLocation));
            _pendingLocation = default;
        }
        _instructions.Add(instruction);
    }

    /// <summary>Records the caller's source position for the next emitted instruction (used by verifier diagnostics).</summary>
    private void Mark(string callerFile, int callerLine)
    {
        if (callerLine > 0)
            _pendingLocation = new IrSourceLocation(callerFile, callerLine);
    }

    /// <summary>Emits a value-producing instruction of an explicit type and returns its value id (typed layer entry point).</summary>
    internal int EmitValue(IrOp op, IrType type, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(type);
        AddInstr(new IrInstruction { Op = op, ResultType = type, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return dest;
    }

    /// <summary>Declares a local of an explicit type and returns its slot index (typed layer entry point).</summary>
    internal int DeclareLocal(IrType type)
    {
        int idx = _locals.Count;
        _locals.Add(type);
        return idx;
    }

    internal IrModuleBuilder Module => _module;

    private int AllocValue(IrType type)
    {
        int id = _valueTypes.Count;
        _valueTypes.Add(type);
        return id;
    }

    private void CheckFn(int functionId)
    {
        if (functionId != Id)
            throw new InvalidOperationException($"Handle belongs to function {functionId}, not current function {Id} ('{Name}').");
    }

    private ValI32 EmitI32(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(IrType.I32);
        AddInstr(new IrInstruction { Op = op, ResultType = IrType.I32, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValI32(dest, Id);
    }

    private ValI64 EmitI64(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(IrType.I64);
        AddInstr(new IrInstruction { Op = op, ResultType = IrType.I64, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValI64(dest, Id);
    }

    private ValF64 EmitF64(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(IrType.F64);
        AddInstr(new IrInstruction { Op = op, ResultType = IrType.F64, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValF64(dest, Id);
    }

    private void EmitVoid(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        AddInstr(new IrInstruction { Op = op, ResultType = IrType.Void, Dest = -1, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
    }

    // --- Arguments & Constants ---

    /// <summary>Loads the <see cref="IrType.I32"/> parameter at zero-based <paramref name="index"/>.</summary>
    /// <param name="index">Zero-based parameter index.</param>
    /// <returns>The parameter value handle.</returns>
    public ValI32 ArgI32(int index)
    {
        ValidateArg(index, IrType.I32);
        return EmitI32(IrOp.Arg, src0: index);
    }

    /// <summary>Loads the <see cref="IrType.I64"/> parameter at zero-based <paramref name="index"/>.</summary>
    /// <param name="index">Zero-based parameter index.</param>
    /// <returns>The parameter value handle.</returns>
    public ValI64 ArgI64(int index)
    {
        ValidateArg(index, IrType.I64);
        return EmitI64(IrOp.Arg, src0: index);
    }

    /// <summary>Loads the <see cref="IrType.F64"/> parameter at zero-based <paramref name="index"/>.</summary>
    /// <param name="index">Zero-based parameter index.</param>
    /// <returns>The parameter value handle.</returns>
    public ValF64 ArgF64(int index)
    {
        ValidateArg(index, IrType.F64);
        return EmitF64(IrOp.Arg, src0: index);
    }

    private void ValidateArg(int index, IrType expected)
    {
        if ((uint)index >= (uint)Signature.Parameters.Length)
            throw new ArgumentOutOfRangeException(nameof(index), $"Function '{Name}' has {Signature.Parameters.Length} parameters.");
        if (Signature.Parameters[index] != expected)
            throw new InvalidOperationException($"Parameter {index} of '{Name}' is {Signature.Parameters[index]}, not {expected}.");
    }

    /// <summary>Emits a 32-bit integer constant.</summary>
    /// <param name="value">Constant value.</param>
    /// <returns>An <see cref="IrType.I32"/> value handle.</returns>
    public ValI32 ConstI32(int value) => EmitI32(IrOp.ConstI32, imm: value);

    /// <summary>Emits a 64-bit integer constant.</summary>
    /// <param name="value">Constant value.</param>
    /// <returns>An <see cref="IrType.I64"/> value handle.</returns>
    public ValI64 ConstI64(long value) => EmitI64(IrOp.ConstI64, imm: value);

    /// <summary>Emits a 64-bit IEEE-754 floating-point constant.</summary>
    /// <param name="value">Constant value.</param>
    /// <returns>An <see cref="IrType.F64"/> value handle.</returns>
    public ValF64 ConstF64(double value) => EmitF64(IrOp.ConstF64, imm: BitConverter.DoubleToInt64Bits(value));

    // --- Locals ---

    /// <summary>Declares a mutable <see cref="IrType.I32"/> local variable (zero-initialized on function entry).</summary>
    /// <remarks>Declare hot loop counters and accumulators first so the x64/ARM64 backends pin them in callee-saved registers.</remarks>
    /// <returns>A typed local variable handle.</returns>
    public LocalI32 DeclareLocalI32() { int idx = _locals.Count; _locals.Add(IrType.I32); return new LocalI32(idx, Id); }

    /// <summary>Declares a mutable <see cref="IrType.I64"/> local variable (zero-initialized on function entry).</summary>
    /// <returns>A typed local variable handle.</returns>
    public LocalI64 DeclareLocalI64() { int idx = _locals.Count; _locals.Add(IrType.I64); return new LocalI64(idx, Id); }

    /// <summary>Declares a mutable <see cref="IrType.F64"/> local variable (zero-initialized on function entry).</summary>
    /// <returns>A typed local variable handle.</returns>
    public LocalF64 DeclareLocalF64() { int idx = _locals.Count; _locals.Add(IrType.F64); return new LocalF64(idx, Id); }

    /// <summary>Loads the current value of an <see cref="IrType.I32"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded value handle.</returns>
    public ValI32 LoadLocal(LocalI32 local) { CheckFn(local.FunctionId); return EmitI32(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Loads the current value of an <see cref="IrType.I64"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded value handle.</returns>
    public ValI64 LoadLocal(LocalI64 local) { CheckFn(local.FunctionId); return EmitI64(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Loads the current value of an <see cref="IrType.F64"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded value handle.</returns>
    public ValF64 LoadLocal(LocalF64 local) { CheckFn(local.FunctionId); return EmitF64(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.I32"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Value to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void StoreLocal(LocalI32 local, ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.I64"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Value to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void StoreLocal(LocalI64 local, ValI64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.F64"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Value to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void StoreLocal(LocalF64 local, ValF64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

    // --- I32 Arithmetic & Bitwise ---

    /// <summary>Emits wrapping 32-bit integer addition (<c>a + b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The sum.</returns>
    public ValI32 Add(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.AddI32, a.Id, b.Id); }

    /// <summary>Emits wrapping 32-bit integer subtraction (<c>a - b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The difference.</returns>
    public ValI32 Sub(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.SubI32, a.Id, b.Id); }

    /// <summary>Emits wrapping 32-bit integer multiplication (<c>a * b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The product.</returns>
    public ValI32 Mul(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.MulI32, a.Id, b.Id); }

    /// <summary>Emits signed 32-bit integer division (<c>a / b</c>), trapping with <see cref="TrapKind.DivideByZero"/> or <see cref="TrapKind.IntegerOverflow"/> on invalid inputs.</summary>
    /// <param name="a">Dividend.</param>
    /// <param name="b">Divisor.</param>
    /// <returns>The signed quotient truncated toward zero.</returns>
    public ValI32 DivS(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.DivSI32, a.Id, b.Id); }

    /// <summary>Emits signed 32-bit integer remainder (<c>a % b</c>), trapping with <see cref="TrapKind.DivideByZero"/> or <see cref="TrapKind.IntegerOverflow"/> on invalid inputs.</summary>
    /// <param name="a">Dividend.</param>
    /// <param name="b">Divisor.</param>
    /// <returns>The signed remainder.</returns>
    public ValI32 RemS(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.RemSI32, a.Id, b.Id); }

    /// <summary>Emits wrapping 32-bit integer negation (<c>-a</c>).</summary>
    /// <param name="a">Operand to negate.</param>
    /// <returns>The negated value.</returns>
    public ValI32 Neg(ValI32 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.NegI32, a.Id); }

    /// <summary>Emits 32-bit bitwise AND (<c>a &amp; b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The bitwise AND result.</returns>
    public ValI32 And(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.AndI32, a.Id, b.Id); }

    /// <summary>Emits 32-bit bitwise OR (<c>a | b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The bitwise OR result.</returns>
    public ValI32 Or(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.OrI32, a.Id, b.Id); }

    /// <summary>Emits 32-bit bitwise XOR (<c>a ^ b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The bitwise XOR result.</returns>
    public ValI32 Xor(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.XorI32, a.Id, b.Id); }

    /// <summary>Emits 32-bit left shift (<c>a &lt;&lt; (b &amp; 31)</c>).</summary>
    /// <param name="a">Value to shift.</param>
    /// <param name="b">Shift amount (masked to 5 bits).</param>
    /// <returns>The shifted value.</returns>
    public ValI32 Shl(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.ShlI32, a.Id, b.Id); }

    /// <summary>Emits 32-bit arithmetic (sign-extending) right shift (<c>a &gt;&gt; (b &amp; 31)</c>).</summary>
    /// <param name="a">Value to shift.</param>
    /// <param name="b">Shift amount (masked to 5 bits).</param>
    /// <returns>The shifted value.</returns>
    public ValI32 ShrS(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.ShrSI32, a.Id, b.Id); }

    /// <summary>Emits 32-bit logical (zero-extending) right shift (<c>a &gt;&gt;&gt; (b &amp; 31)</c>).</summary>
    /// <param name="a">Value to shift.</param>
    /// <param name="b">Shift amount (masked to 5 bits).</param>
    /// <returns>The shifted value.</returns>
    public ValI32 ShrU(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.ShrUI32, a.Id, b.Id); }

    // --- I64 Arithmetic & Bitwise ---

    /// <summary>Emits wrapping 64-bit integer addition (<c>a + b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The sum.</returns>
    public ValI64 Add(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.AddI64, a.Id, b.Id); }

    /// <summary>Emits wrapping 64-bit integer subtraction (<c>a - b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The difference.</returns>
    public ValI64 Sub(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.SubI64, a.Id, b.Id); }

    /// <summary>Emits wrapping 64-bit integer multiplication (<c>a * b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The product.</returns>
    public ValI64 Mul(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.MulI64, a.Id, b.Id); }

    /// <summary>Emits signed 64-bit integer division (<c>a / b</c>), trapping with <see cref="TrapKind.DivideByZero"/> or <see cref="TrapKind.IntegerOverflow"/> on invalid inputs.</summary>
    /// <param name="a">Dividend.</param>
    /// <param name="b">Divisor.</param>
    /// <returns>The signed quotient truncated toward zero.</returns>
    public ValI64 DivS(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.DivSI64, a.Id, b.Id); }

    /// <summary>Emits signed 64-bit integer remainder (<c>a % b</c>), trapping with <see cref="TrapKind.DivideByZero"/> or <see cref="TrapKind.IntegerOverflow"/> on invalid inputs.</summary>
    /// <param name="a">Dividend.</param>
    /// <param name="b">Divisor.</param>
    /// <returns>The signed remainder.</returns>
    public ValI64 RemS(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.RemSI64, a.Id, b.Id); }

    /// <summary>Emits wrapping 64-bit integer negation (<c>-a</c>).</summary>
    /// <param name="a">Operand to negate.</param>
    /// <returns>The negated value.</returns>
    public ValI64 Neg(ValI64 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.NegI64, a.Id); }

    /// <summary>Emits 64-bit bitwise AND (<c>a &amp; b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The bitwise AND result.</returns>
    public ValI64 And(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.AndI64, a.Id, b.Id); }

    /// <summary>Emits 64-bit bitwise OR (<c>a | b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The bitwise OR result.</returns>
    public ValI64 Or(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.OrI64, a.Id, b.Id); }

    /// <summary>Emits 64-bit bitwise XOR (<c>a ^ b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The bitwise XOR result.</returns>
    public ValI64 Xor(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.XorI64, a.Id, b.Id); }

    /// <summary>Emits 64-bit left shift (<c>a &lt;&lt; (b &amp; 63)</c>).</summary>
    /// <param name="a">Value to shift.</param>
    /// <param name="b">Shift amount (masked to 6 bits).</param>
    /// <returns>The shifted value.</returns>
    public ValI64 Shl(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.ShlI64, a.Id, b.Id); }

    /// <summary>Emits 64-bit arithmetic (sign-extending) right shift (<c>a &gt;&gt; (b &amp; 63)</c>).</summary>
    /// <param name="a">Value to shift.</param>
    /// <param name="b">Shift amount (masked to 6 bits).</param>
    /// <returns>The shifted value.</returns>
    public ValI64 ShrS(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.ShrSI64, a.Id, b.Id); }

    /// <summary>Emits 64-bit logical (zero-extending) right shift (<c>a &gt;&gt;&gt; (b &amp; 63)</c>).</summary>
    /// <param name="a">Value to shift.</param>
    /// <param name="b">Shift amount (masked to 6 bits).</param>
    /// <returns>The shifted value.</returns>
    public ValI64 ShrU(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.ShrUI64, a.Id, b.Id); }

    // --- F64 Arithmetic & Math ---

    /// <summary>Emits IEEE-754 double addition (<c>a + b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The sum.</returns>
    public ValF64 Add(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF64(IrOp.AddF64, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 double subtraction (<c>a - b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The difference.</returns>
    public ValF64 Sub(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF64(IrOp.SubF64, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 double multiplication (<c>a * b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns>The product.</returns>
    public ValF64 Mul(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF64(IrOp.MulF64, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 double division (<c>a / b</c>).</summary>
    /// <param name="a">Dividend.</param>
    /// <param name="b">Divisor.</param>
    /// <returns>The quotient.</returns>
    public ValF64 Div(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF64(IrOp.DivF64, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 double negation (<c>-a</c>).</summary>
    /// <param name="a">Operand to negate.</param>
    /// <returns>The negated value.</returns>
    public ValF64 Neg(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.NegF64, a.Id); }

    /// <summary>Emits hardware IEEE-754 double square root (<c>Math.Sqrt(a)</c>).</summary>
    /// <param name="a">Input value.</param>
    /// <returns>The square root.</returns>
    public ValF64 Sqrt(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.SqrtF64, a.Id); }

    /// <summary>Emits IEEE-754 double absolute value (<c>Math.Abs(a)</c>).</summary>
    /// <param name="a">Input value.</param>
    /// <returns>The absolute value.</returns>
    public ValF64 Abs(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.AbsF64, a.Id); }

    /// <summary>Emits IEEE-754 double floor (<c>Math.Floor(a)</c>).</summary>
    /// <param name="a">Input value.</param>
    /// <returns>The largest integral value less than or equal to <paramref name="a"/>.</returns>
    public ValF64 Floor(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.FloorF64, a.Id); }

    /// <summary>Emits IEEE-754 double ceiling (<c>Math.Ceiling(a)</c>).</summary>
    /// <param name="a">Input value.</param>
    /// <returns>The smallest integral value greater than or equal to <paramref name="a"/>.</returns>
    public ValF64 Ceil(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.CeilF64, a.Id); }

    /// <summary>Emits IEEE-754 double minimum (<c>Math.Min(a, b)</c>).</summary>
    /// <param name="a">First operand.</param>
    /// <param name="b">Second operand.</param>
    /// <returns>The smaller of <paramref name="a"/> and <paramref name="b"/>.</returns>
    public ValF64 Min(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF64(IrOp.MinF64, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 double maximum (<c>Math.Max(a, b)</c>).</summary>
    /// <param name="a">First operand.</param>
    /// <param name="b">Second operand.</param>
    /// <returns>The larger of <paramref name="a"/> and <paramref name="b"/>.</returns>
    public ValF64 Max(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF64(IrOp.MaxF64, a.Id, b.Id); }

    // --- Conversions & Bitcasts ---

    /// <summary>Sign-extends an <see cref="IrType.I32"/> to <see cref="IrType.I64"/>.</summary>
    /// <param name="a">Value to convert.</param>
    /// <returns>The sign-extended 64-bit integer.</returns>
    public ValI64 ToI64(ValI32 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.I32ToI64, a.Id); }

    /// <summary>Zero-extends an <see cref="IrType.I32"/> to <see cref="IrType.I64"/>.</summary>
    /// <param name="a">Value to convert.</param>
    /// <returns>The zero-extended 64-bit integer.</returns>
    public ValI64 ToI64Unsigned(ValI32 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.I32ToI64U, a.Id); }

    /// <summary>Truncates an <see cref="IrType.I64"/> to its lower 32 bits (<see cref="IrType.I32"/>).</summary>
    /// <param name="a">Value to truncate.</param>
    /// <returns>The lower 32-bit integer.</returns>
    public ValI32 ToI32(ValI64 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.I64ToI32, a.Id); }

    /// <summary>Converts a signed <see cref="IrType.I32"/> to <see cref="IrType.F64"/>.</summary>
    /// <param name="a">Value to convert.</param>
    /// <returns>The double-precision floating-point value.</returns>
    public ValF64 ToF64(ValI32 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.I32ToF64, a.Id); }

    /// <summary>Converts a signed <see cref="IrType.I64"/> to <see cref="IrType.F64"/>.</summary>
    /// <param name="a">Value to convert.</param>
    /// <returns>The double-precision floating-point value.</returns>
    public ValF64 ToF64(ValI64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.I64ToF64, a.Id); }

    /// <summary>Truncates an <see cref="IrType.F64"/> toward zero to <see cref="IrType.I32"/>.</summary>
    /// <param name="a">Value to convert.</param>
    /// <returns>The truncated 32-bit integer.</returns>
    public ValI32 ToI32(ValF64 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.F64ToI32, a.Id); }

    /// <summary>Truncates an <see cref="IrType.F64"/> toward zero to <see cref="IrType.I64"/>.</summary>
    /// <param name="a">Value to convert.</param>
    /// <returns>The truncated 64-bit integer.</returns>
    public ValI64 ToI64(ValF64 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.F64ToI64, a.Id); }

    /// <summary>Reinterprets the raw 64 bits of an <see cref="IrType.I64"/> as an <see cref="IrType.F64"/> without conversion.</summary>
    /// <param name="a">Bit pattern to reinterpret.</param>
    /// <returns>The reinterpreted double value.</returns>
    public ValF64 BitCastToF64(ValI64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.BitCastI64ToF64, a.Id); }

    /// <summary>Reinterprets the raw 64 bits of an <see cref="IrType.F64"/> as an <see cref="IrType.I64"/> without conversion.</summary>
    /// <param name="a">Double value to reinterpret.</param>
    /// <returns>The raw 64-bit integer bit pattern.</returns>
    public ValI64 BitCastToI64(ValF64 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.BitCastF64ToI64, a.Id); }

    // --- Comparisons ---

    /// <summary>Compares two 32-bit integers for equality (<c>a == b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if equal, otherwise <c>0</c>.</returns>
    public ValI32 Eq(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.EqI32, a.Id, b.Id); }

    /// <summary>Compares two 32-bit integers for inequality (<c>a != b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if unequal, otherwise <c>0</c>.</returns>
    public ValI32 Ne(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.NeI32, a.Id, b.Id); }

    /// <summary>Signed 32-bit less-than comparison (<c>a &lt; b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is less than <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 LtS(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LtSI32, a.Id, b.Id); }

    /// <summary>Signed 32-bit less-than-or-equal comparison (<c>a &lt;= b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is less than or equal to <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 LeS(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LeSI32, a.Id, b.Id); }

    /// <summary>Signed 32-bit greater-than comparison (<c>a &gt; b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is greater than <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 GtS(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GtSI32, a.Id, b.Id); }

    /// <summary>Signed 32-bit greater-than-or-equal comparison (<c>a &gt;= b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is greater than or equal to <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 GeS(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GeSI32, a.Id, b.Id); }

    /// <summary>Unsigned 32-bit less-than comparison (<c>(uint)a &lt; (uint)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if unsigned <paramref name="a"/> is less than unsigned <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 LtU(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LtUI32, a.Id, b.Id); }

    /// <summary>Unsigned 32-bit greater-than comparison (<c>(uint)a &gt; (uint)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if unsigned <paramref name="a"/> is greater than unsigned <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 GtU(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GtUI32, a.Id, b.Id); }

    /// <summary>Compares two 64-bit integers for equality (<c>a == b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if equal, otherwise <c>0</c>.</returns>
    public ValI32 Eq(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.EqI64, a.Id, b.Id); }

    /// <summary>Compares two 64-bit integers for inequality (<c>a != b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if unequal, otherwise <c>0</c>.</returns>
    public ValI32 Ne(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.NeI64, a.Id, b.Id); }

    /// <summary>Signed 64-bit less-than comparison (<c>a &lt; b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is less than <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 LtS(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LtSI64, a.Id, b.Id); }

    /// <summary>Signed 64-bit less-than-or-equal comparison (<c>a &lt;= b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is less than or equal to <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 LeS(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LeSI64, a.Id, b.Id); }

    /// <summary>Signed 64-bit greater-than comparison (<c>a &gt; b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is greater than <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 GtS(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GtSI64, a.Id, b.Id); }

    /// <summary>Signed 64-bit greater-than-or-equal comparison (<c>a &gt;= b</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if <paramref name="a"/> is greater than or equal to <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 GeS(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GeSI64, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 double equality (<c>a == b</c>; returns <c>0</c> if either operand is NaN).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if ordered and equal, otherwise <c>0</c>.</returns>
    public ValI32 Eq(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.EqF64, a.Id, b.Id); }

    /// <summary>Unordered IEEE-754 double inequality (<c>a != b</c>; returns <c>1</c> if either operand is NaN).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if unequal or unordered, otherwise <c>0</c>.</returns>
    public ValI32 Ne(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.NeF64, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 double less-than comparison (<c>a &lt; b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if ordered and <paramref name="a"/> &lt; <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 Lt(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LtF64, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 double less-than-or-equal comparison (<c>a &lt;= b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if ordered and <paramref name="a"/> &lt;= <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 Le(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LeF64, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 double greater-than comparison (<c>a &gt; b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if ordered and <paramref name="a"/> &gt; <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 Gt(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GtF64, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 double greater-than-or-equal comparison (<c>a &gt;= b</c>).</summary>
    /// <param name="a">Left operand.</param>
    /// <param name="b">Right operand.</param>
    /// <returns><c>1</c> if ordered and <paramref name="a"/> &gt;= <paramref name="b"/>, otherwise <c>0</c>.</returns>
    public ValI32 Ge(ValF64 a, ValF64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GeF64, a.Id, b.Id); }

    // --- Bounds-Checked Buffer Operations ---

    /// <summary>Returns the length in bytes of the runtime buffer bound to <paramref name="buf"/>.</summary>
    /// <param name="buf">Target buffer slot.</param>
    /// <returns>The buffer byte length as <see cref="IrType.I32"/>.</returns>
    public ValI32 BufLen(BufferId buf) => EmitI32(IrOp.BufLen, aux: buf.Index);

    /// <summary>Bounds-checked load of an unsigned byte from <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <returns>The zero-extended byte value as <see cref="IrType.I32"/>.</returns>
    public ValI32 BufLoadU8(BufferId buf, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitI32(IrOp.BufLoadU8, byteOffset.Id, aux: buf.Index); }

    /// <summary>Bounds-checked load of an unsigned 16-bit integer (e.g. a UTF-16 <see cref="char"/>) from <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset (for char index <c>i</c>, pass <c>i * 2</c>).</param>
    /// <returns>The zero-extended 16-bit value as <see cref="IrType.I32"/>.</returns>
    public ValI32 BufLoadU16(BufferId buf, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitI32(IrOp.BufLoadU16, byteOffset.Id, aux: buf.Index); }

    /// <summary>Bounds-checked load of a 32-bit integer from <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <returns>The loaded 32-bit integer.</returns>
    public ValI32 BufLoadI32(BufferId buf, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitI32(IrOp.BufLoadI32, byteOffset.Id, aux: buf.Index); }

    /// <summary>Bounds-checked load of a 64-bit integer from <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <returns>The loaded 64-bit integer.</returns>
    public ValI64 BufLoadI64(BufferId buf, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitI64(IrOp.BufLoadI64, byteOffset.Id, aux: buf.Index); }

    /// <summary>Bounds-checked load of an IEEE-754 double from <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset (for double index <c>i</c>, pass <c>i * 8</c>).</param>
    /// <returns>The loaded double.</returns>
    public ValF64 BufLoadF64(BufferId buf, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitF64(IrOp.BufLoadF64, byteOffset.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of the low 8 bits of <paramref name="value"/> to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">Byte value to write.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void BufStoreU8(BufferId buf, ValI32 byteOffset, ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreU8, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of the low 16 bits of <paramref name="value"/> to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">16-bit value (e.g. UTF-16 char) to write.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void BufStoreU16(BufferId buf, ValI32 byteOffset, ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreU16, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of a 32-bit integer to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">32-bit integer to write.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void BufStoreI32(BufferId buf, ValI32 byteOffset, ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreI32, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of a 64-bit integer to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">64-bit integer to write.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void BufStoreI64(BufferId buf, ValI32 byteOffset, ValI64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreI64, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of an IEEE-754 double to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">Double value to write.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void BufStoreF64(BufferId buf, ValI32 byteOffset, ValF64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreF64, byteOffset.Id, value.Id, aux: buf.Index); }

    // --- Hoisted Bounds-Checked Buffer Windows ---

    /// <summary>
    /// Validates once at runtime that <c>buf[byteOffset .. byteOffset + constByteLen]</c> is in bounds
    /// (and writable if requested), returning a statically-bounded <see cref="ValWindow"/> handle.
    /// </summary>
    /// <param name="buf">Target buffer slot.</param>
    /// <param name="byteOffset">Starting byte offset within <paramref name="buf"/>.</param>
    /// <param name="constByteLen">Compile-time constant byte length (&gt; 0) of the slice to validate.</param>
    /// <param name="writable">When <see langword="true"/>, also validates that the buffer has <see cref="BufferFlags.Writable"/> so <c>WindowStore*</c> is permitted.</param>
    /// <returns>A statically-bounded <see cref="ValWindow"/> handle whose subsequent constant-offset accesses emit zero runtime bounds checks.</returns>
    /// <remarks>
    /// <see cref="IrVerifier"/> statically proves every <c>WindowLoad*</c> and <c>WindowStore*</c> offset lies within
    /// <c>[0, constByteLen - accessSize]</c>, respects <paramref name="writable"/>, and is dominated in the CFG by this instruction.
    /// </remarks>
    /// <example>
    /// <code language="csharp">
    /// // Check a 20-byte slice (10 UTF-16 chars) once, then read individual characters with zero per-char bounds checks:
    /// var win = fn.CheckBufWindow(new BufferId(0), fn.Shl(pos, fn.ConstI32(1)), constByteLen: 20);
    /// var y0 = fn.WindowLoadU16(win, 0);
    /// var dash = fn.WindowLoadU16(win, 8);
    /// </code>
    /// </example>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public ValWindow CheckBufWindow(BufferId buf, ValI32 byteOffset, int constByteLen, bool writable = false, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(byteOffset.FunctionId);
        if (constByteLen <= 0)
            throw new ArgumentOutOfRangeException(nameof(constByteLen), "Window byte length must be > 0.");
        Mark(callerFile, callerLine);
        int dest = AllocValue(IrType.Ptr);
        AddInstr(new IrInstruction
        {
            Op = IrOp.CheckBufWindow,
            ResultType = IrType.Ptr,
            Dest = dest,
            Src0 = byteOffset.Id,
            Src1 = writable ? 1 : 0,
            Src2 = -1,
            Aux = buf.Index,
            Imm = constByteLen,
        });
        return new ValWindow(dest, Id, constByteLen, writable);
    }

    /// <summary>Zero-bounds-check load of an unsigned byte from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The zero-extended byte as <see cref="IrType.I32"/>.</returns>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public ValI32 WindowLoadU8(ValWindow window, int constByteOffset, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); return EmitI32(IrOp.WindowLoadU8, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of an unsigned 16-bit value (UTF-16 char) from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The zero-extended 16-bit value as <see cref="IrType.I32"/>.</returns>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public ValI32 WindowLoadU16(ValWindow window, int constByteOffset, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); return EmitI32(IrOp.WindowLoadU16, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of a 32-bit integer from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The loaded 32-bit integer.</returns>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public ValI32 WindowLoadI32(ValWindow window, int constByteOffset, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); return EmitI32(IrOp.WindowLoadI32, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of a 64-bit integer from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The loaded 64-bit integer.</returns>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public ValI64 WindowLoadI64(ValWindow window, int constByteOffset, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); return EmitI64(IrOp.WindowLoadI64, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of an IEEE-754 double from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The loaded double.</returns>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public ValF64 WindowLoadF64(ValWindow window, int constByteOffset, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); return EmitF64(IrOp.WindowLoadF64, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a byte into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">Byte value to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void WindowStoreU8(ValWindow window, int constByteOffset, ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreU8, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a 16-bit value into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">16-bit value to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void WindowStoreU16(ValWindow window, int constByteOffset, ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreU16, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a 32-bit integer into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">32-bit integer to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void WindowStoreI32(ValWindow window, int constByteOffset, ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreI32, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a 64-bit integer into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">64-bit integer to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void WindowStoreI64(ValWindow window, int constByteOffset, ValI64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreI64, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of an IEEE-754 double into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">Double value to store.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void WindowStoreF64(ValWindow window, int constByteOffset, ValF64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) { Mark(callerFile, callerLine); CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreF64, window.Id, value.Id, imm: constByteOffset); }

    // --- Read-Only Constant Data Operations ---

    /// <summary>Returns the length in bytes of the embedded constant data blob <paramref name="data"/>.</summary>
    /// <param name="data">Constant data handle returned by <see cref="IrModuleBuilder.AddConstData"/>.</param>
    /// <returns>The blob byte length as <see cref="IrType.I32"/>.</returns>
    public ValI32 DataLen(DataId data) => EmitI32(IrOp.DataLen, aux: data.Index);

    /// <summary>Bounds-checked load of an unsigned byte from constant data blob <paramref name="data"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="data">Constant data handle.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <returns>The zero-extended byte as <see cref="IrType.I32"/>.</returns>
    public ValI32 DataLoadU8(DataId data, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitI32(IrOp.DataLoadU8, byteOffset.Id, aux: data.Index); }

    /// <summary>Bounds-checked load of an unsigned 16-bit value from constant data blob <paramref name="data"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="data">Constant data handle.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <returns>The zero-extended 16-bit value as <see cref="IrType.I32"/>.</returns>
    public ValI32 DataLoadU16(DataId data, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitI32(IrOp.DataLoadU16, byteOffset.Id, aux: data.Index); }

    /// <summary>Bounds-checked load of a 64-bit integer from constant data blob <paramref name="data"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="data">Constant data handle.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <returns>The loaded 64-bit integer.</returns>
    public ValI64 DataLoadI64(DataId data, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitI64(IrOp.DataLoadI64, byteOffset.Id, aux: data.Index); }

    // --- High-Level Regex / String Scan Intrinsics (SIMD-backed) ---

    /// <summary>
    /// Compares <paramref name="byteLen"/> bytes between <c>buf[bufByteOffset..]</c> and <c>data[dataByteOffset..]</c>.
    /// </summary>
    /// <param name="buf">Runtime buffer slot.</param>
    /// <param name="bufByteOffset">Starting byte offset in <paramref name="buf"/>.</param>
    /// <param name="data">Constant data blob handle.</param>
    /// <param name="dataByteOffset">Starting byte offset in <paramref name="data"/>.</param>
    /// <param name="byteLen">Number of bytes to compare.</param>
    /// <returns><c>1</c> if the slices are equal; <c>0</c> if they differ or <paramref name="buf"/> has fewer than <paramref name="byteLen"/> bytes remaining.</returns>
    public ValI32 MatchBytes(BufferId buf, ValI32 bufByteOffset, DataId data, ValI32 dataByteOffset, ValI32 byteLen)
    {
        CheckFn(bufByteOffset.FunctionId);
        CheckFn(dataByteOffset.FunctionId);
        CheckFn(byteLen.FunctionId);
        long packedIds = ((long)data.Index << 32) | (uint)buf.Index;
        return EmitI32(IrOp.MatchBytes, bufByteOffset.Id, dataByteOffset.Id, byteLen.Id, aux: buf.Index, imm: packedIds);
    }

    /// <summary>
    /// SIMD-accelerated search for <paramref name="targetChar"/> in UTF-16 buffer <paramref name="buf"/> starting at <paramref name="startCharIndex"/>.
    /// </summary>
    /// <param name="buf">UTF-16 character buffer slot.</param>
    /// <param name="startCharIndex">Starting UTF-16 character index (not byte offset).</param>
    /// <param name="targetChar">Target UTF-16 code unit (<c>0..65535</c>).</param>
    /// <returns>The character index of the first match, or <c>-1</c> if not found.</returns>
    public ValI32 FindCharU16(BufferId buf, ValI32 startCharIndex, ValI32 targetChar)
    {
        CheckFn(startCharIndex.FunctionId);
        CheckFn(targetChar.FunctionId);
        return EmitI32(IrOp.FindCharU16, startCharIndex.Id, targetChar.Id, aux: buf.Index);
    }

    /// <summary>
    /// SIMD-accelerated search for the first UTF-16 character in the inclusive range <c>[loChar, hiChar]</c>.
    /// </summary>
    /// <param name="buf">UTF-16 character buffer slot.</param>
    /// <param name="startCharIndex">Starting UTF-16 character index.</param>
    /// <param name="loChar">Inclusive lower UTF-16 bound.</param>
    /// <param name="hiChar">Inclusive upper UTF-16 bound.</param>
    /// <returns>The character index of the first matching character, or <c>-1</c> if not found.</returns>
    public ValI32 FindCharRangeU16(BufferId buf, ValI32 startCharIndex, ValI32 loChar, ValI32 hiChar)
    {
        CheckFn(startCharIndex.FunctionId);
        CheckFn(loChar.FunctionId);
        CheckFn(hiChar.FunctionId);
        return EmitI32(IrOp.FindCharRangeU16, startCharIndex.Id, loChar.Id, hiChar.Id, aux: buf.Index);
    }

    /// <summary>
    /// SIMD-accelerated search (AVX2 <c>VPSHUFB</c> nibble-LUT / SSE2) for the first ASCII UTF-16 character whose bit is set in <paramref name="asciiBitmap16Bytes"/>.
    /// </summary>
    /// <param name="buf">UTF-16 character buffer slot.</param>
    /// <param name="startCharIndex">Starting UTF-16 character index.</param>
    /// <param name="asciiBitmap16Bytes">A 16-byte ASCII bitmap created via <see cref="IrModuleBuilder.AddAsciiBitmap"/> or <see cref="IrModuleBuilder.AddAsciiBitmapRanges"/>.</param>
    /// <returns>The character index of the first matching ASCII character, or <c>-1</c> if none is found.</returns>
    /// <example>
    /// <code language="csharp">
    /// var wordBmp = mb.AddAsciiBitmapRanges(('0', '9'), ('A', 'Z'), ('a', 'z'), ('_', '_'));
    /// var wordStart = fn.FindCharBitmapU16(new BufferId(0), pos, wordBmp);
    /// </code>
    /// </example>
    public ValI32 FindCharBitmapU16(BufferId buf, ValI32 startCharIndex, DataId asciiBitmap16Bytes)
    {
        CheckFn(startCharIndex.FunctionId);
        return EmitI32(IrOp.FindCharBitmapU16, startCharIndex.Id, aux: buf.Index, imm: asciiBitmap16Bytes.Index);
    }

    /// <summary>
    /// SIMD-accelerated scan advancing past all contiguous UTF-16 characters in <c>[loChar, hiChar]</c>.
    /// </summary>
    /// <param name="buf">UTF-16 character buffer slot.</param>
    /// <param name="startCharIndex">Starting UTF-16 character index.</param>
    /// <param name="loChar">Inclusive lower UTF-16 bound.</param>
    /// <param name="hiChar">Inclusive upper UTF-16 bound.</param>
    /// <returns>The first character index at or after <paramref name="startCharIndex"/> that falls outside <c>[loChar, hiChar]</c> (or the buffer's char length).</returns>
    public ValI32 SkipCharRangeU16(BufferId buf, ValI32 startCharIndex, ValI32 loChar, ValI32 hiChar)
    {
        CheckFn(startCharIndex.FunctionId);
        CheckFn(loChar.FunctionId);
        CheckFn(hiChar.FunctionId);
        return EmitI32(IrOp.SkipCharRangeU16, startCharIndex.Id, loChar.Id, hiChar.Id, aux: buf.Index);
    }

    /// <summary>
    /// SIMD-accelerated scan (AVX2 <c>VPSHUFB</c> nibble-LUT / SSE2) advancing past all contiguous ASCII UTF-16 characters present in <paramref name="asciiBitmap16Bytes"/>.
    /// </summary>
    /// <param name="buf">UTF-16 character buffer slot.</param>
    /// <param name="startCharIndex">Starting UTF-16 character index.</param>
    /// <param name="asciiBitmap16Bytes">A 16-byte ASCII bitmap created via <see cref="IrModuleBuilder.AddAsciiBitmap"/> or <see cref="IrModuleBuilder.AddAsciiBitmapRanges"/>.</param>
    /// <returns>The first character index at or after <paramref name="startCharIndex"/> that is not in the bitmap (or the buffer's char length).</returns>
    public ValI32 SkipCharBitmapU16(BufferId buf, ValI32 startCharIndex, DataId asciiBitmap16Bytes)
    {
        CheckFn(startCharIndex.FunctionId);
        return EmitI32(IrOp.SkipCharBitmapU16, startCharIndex.Id, aux: buf.Index, imm: asciiBitmap16Bytes.Index);
    }

    /// <summary>
    /// SIMD-accelerated search for <paramref name="targetByte"/> in byte buffer <paramref name="buf"/> starting at <paramref name="startByteIndex"/>.
    /// </summary>
    /// <param name="buf">Byte buffer slot.</param>
    /// <param name="startByteIndex">Starting byte index.</param>
    /// <param name="targetByte">Target byte value (<c>0..255</c>).</param>
    /// <returns>The byte index of the first match, or <c>-1</c> if not found.</returns>
    public ValI32 FindByteU8(BufferId buf, ValI32 startByteIndex, ValI32 targetByte)
    {
        CheckFn(startByteIndex.FunctionId);
        CheckFn(targetByte.FunctionId);
        return EmitI32(IrOp.FindByteU8, startByteIndex.Id, targetByte.Id, aux: buf.Index);
    }

    // --- Control Flow ---

    /// <summary>Allocates a new <see cref="IrLabel"/> within this function that must later be placed exactly once via <see cref="MarkLabel"/>.</summary>
    /// <returns>A fresh label handle.</returns>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public IrLabel DefineLabel([CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        _labelLocations.Add(callerLine > 0 ? new IrSourceLocation(callerFile, callerLine) : default);
        return new(_labelCount++, Id);
    }

    /// <summary>Marks the current instruction position as the branch destination of <paramref name="label"/>.</summary>
    /// <param name="label">The label to mark (each defined label must be marked exactly once).</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void MarkLabel(IrLabel label, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(label.FunctionId);
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.Label, src0: label.Id);
    }

    /// <summary>Emits an unconditional jump to <paramref name="label"/>.</summary>
    /// <param name="label">Destination label.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void Jump(IrLabel label, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(label.FunctionId);
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.Jump, src0: label.Id);
    }

    /// <summary>Branches to <paramref name="target"/> if <paramref name="condition"/> is non-zero.</summary>
    /// <param name="condition">Condition value (<c>!= 0</c> branches).</param>
    /// <param name="target">Destination label.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void BranchIfTrue(ValI32 condition, IrLabel target, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(condition.FunctionId);
        CheckFn(target.FunctionId);
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.BranchIfTrue, src0: condition.Id, src1: target.Id);
    }

    /// <summary>Branches to <paramref name="target"/> if <paramref name="condition"/> is zero.</summary>
    /// <param name="condition">Condition value (<c>== 0</c> branches).</param>
    /// <param name="target">Destination label.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void BranchIfFalse(ValI32 condition, IrLabel target, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(condition.FunctionId);
        CheckFn(target.FunctionId);
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.BranchIfFalse, src0: condition.Id, src1: target.Id);
    }

    /// <summary>
    /// Emits an O(1) PC-relative jump-table dispatch on <paramref name="index"/>, jumping to
    /// <c>targetLabels[index]</c> when <c>0 &lt;= index &lt; targetLabels.Length</c>, or to <paramref name="defaultLabel"/> otherwise.
    /// </summary>
    /// <param name="index">Zero-based case selector.</param>
    /// <param name="defaultLabel">Fallback label when <paramref name="index"/> is out of range.</param>
    /// <param name="targetLabels">Ordered destination labels for dense integer cases <c>0, 1, 2, ...</c>.</param>
    /// <example>
    /// <code language="csharp">
    /// var lblAdd = fn.DefineLabel();
    /// var lblSub = fn.DefineLabel();
    /// var lblDefault = fn.DefineLabel();
    /// fn.Switch(opCode, lblDefault, lblAdd, lblSub);
    ///
    /// fn.MarkLabel(lblAdd); fn.Return(fn.Add(a, b));
    /// fn.MarkLabel(lblSub); fn.Return(fn.Sub(a, b));
    /// fn.MarkLabel(lblDefault); fn.Return(fn.ConstI32(0));
    /// </code>
    /// </example>
    public void Switch(ValI32 index, IrLabel defaultLabel, params IrLabel[] targetLabels)
    {
        CheckFn(index.FunctionId);
        CheckFn(defaultLabel.FunctionId);
        var ids = new int[targetLabels.Length];
        for (int i = 0; i < targetLabels.Length; i++)
        {
            CheckFn(targetLabels[i].FunctionId);
            ids[i] = targetLabels[i].Id;
        }
        int tableIdx = _switchTables.Count;
        _switchTables.Add(new IrSwitchTable(defaultLabel.Id, ids));
        EmitVoid(IrOp.Switch, src0: index.Id, aux: tableIdx);
    }

    /// <summary>
    /// Decrements execution fuel by <paramref name="cost"/> and traps cleanly with <see cref="TrapKind.FuelExhausted"/> when fuel reaches zero.
    /// </summary>
    /// <param name="cost">Positive number of fuel units to charge (default <c>1</c>).</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="cost"/> is less than or equal to zero.</exception>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void CheckFuel(int cost = 1, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        if (cost <= 0) throw new ArgumentOutOfRangeException(nameof(cost));
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.CheckFuel, imm: cost);
    }

    /// <summary>Immediately aborts execution and raises a <see cref="Runtime.JitTrapException"/> with <paramref name="kind"/>.</summary>
    /// <param name="kind">Trap code to report (defaults to <see cref="TrapKind.ExplicitTrap"/>).</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void Trap(TrapKind kind = TrapKind.ExplicitTrap, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.Trap, imm: (int)kind);
    }

    /// <summary>Returns from a <see cref="IrType.Void"/> function.</summary>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void Return([CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        if (Signature.ReturnType != IrType.Void)
            throw new InvalidOperationException($"Function '{Name}' must return {Signature.ReturnType}.");
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.Return);
    }

    /// <summary>Returns an <see cref="IrType.I32"/> value from this function.</summary>
    /// <param name="value">Return value.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void Return(ValI32 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.I32)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not I32.");
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    /// <summary>Returns an <see cref="IrType.I64"/> value from this function.</summary>
    /// <param name="value">Return value.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void Return(ValI64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.I64)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not I64.");
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    /// <summary>Returns an <see cref="IrType.F64"/> value from this function.</summary>
    /// <param name="value">Return value.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void Return(ValF64 value, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.F64)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not F64.");
        Mark(callerFile, callerLine);
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    // --- Structured Control-Flow Convenience Helpers (zero AST allocation) ---

    /// <summary>
    /// Emits a structured <c>if (condition) { thenBody }</c> block without manually managing labels.
    /// </summary>
    /// <param name="condition">Non-zero executes <paramref name="thenBody"/>; zero skips it.</param>
    /// <param name="thenBody">Callback that emits the body instructions.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <example>
    /// <code language="csharp">
    /// fn.If(fn.LtS(x, fn.ConstI32(0)), () =&gt;
    /// {
    ///     fn.Return(fn.Neg(x));
    /// });
    /// fn.Return(x);
    /// </code>
    /// </example>
    public void If(ValI32 condition, Action thenBody, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(thenBody);
        var end = DefineLabel(callerFile, callerLine);
        BranchIfFalse(condition, end, callerFile, callerLine);
        thenBody();
        MarkLabel(end, callerFile, callerLine);
    }

    /// <summary>
    /// Emits a structured <c>if (condition) { thenBody } else { elseBody }</c> block without manually managing labels.
    /// </summary>
    /// <param name="condition">Non-zero executes <paramref name="thenBody"/>; zero executes <paramref name="elseBody"/>.</param>
    /// <param name="thenBody">Callback emitting the true branch.</param>
    /// <param name="elseBody">Callback emitting the false branch.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <example>
    /// <code language="csharp">
    /// var result = fn.DeclareLocalF64();
    /// fn.IfElse(
    ///     fn.Ge(qty, fn.ConstF64(10.0)),
    ///     () =&gt; fn.StoreLocal(result, fn.Mul(subtotal, fn.ConstF64(0.9))),
    ///     () =&gt; fn.StoreLocal(result, subtotal));
    /// fn.Return(fn.LoadLocal(result));
    /// </code>
    /// </example>
    public void IfElse(ValI32 condition, Action thenBody, Action elseBody, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(thenBody);
        ArgumentNullException.ThrowIfNull(elseBody);
        var elseLbl = DefineLabel(callerFile, callerLine);
        var endLbl = DefineLabel(callerFile, callerLine);
        BranchIfFalse(condition, elseLbl, callerFile, callerLine);
        thenBody();
        Jump(endLbl, callerFile, callerLine);
        MarkLabel(elseLbl, callerFile, callerLine);
        elseBody();
        MarkLabel(endLbl, callerFile, callerLine);
    }

    /// <summary>
    /// Emits a value-producing <c>condition ? thenValue() : elseValue()</c> conditional returning <see cref="IrType.I32"/>.
    /// Only the selected branch executes; the result is carried in a hidden local.
    /// </summary>
    /// <param name="condition">Non-zero selects <paramref name="thenValue"/>; zero selects <paramref name="elseValue"/>.</param>
    /// <param name="thenValue">Callback emitting the true branch and returning its value.</param>
    /// <param name="elseValue">Callback emitting the false branch and returning its value.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <returns>The value produced by the branch that executed.</returns>
    /// <example>
    /// <code language="csharp">
    /// var abs = fn.IfElse(fn.LtS(x, fn.ConstI32(0)), () =&gt; fn.Neg(x), () =&gt; x);
    /// </code>
    /// </example>
    public ValI32 IfElse(ValI32 condition, Func<ValI32> thenValue, Func<ValI32> elseValue, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(thenValue);
        ArgumentNullException.ThrowIfNull(elseValue);
        var result = DeclareLocalI32();
        IfElse(condition,
            () => StoreLocal(result, thenValue(), callerFile, callerLine),
            () => StoreLocal(result, elseValue(), callerFile, callerLine),
            callerFile, callerLine);
        return LoadLocal(result);
    }

    /// <summary>
    /// Emits a value-producing <c>condition ? thenValue() : elseValue()</c> conditional returning <see cref="IrType.I64"/>.
    /// Only the selected branch executes; the result is carried in a hidden local.
    /// </summary>
    /// <param name="condition">Non-zero selects <paramref name="thenValue"/>; zero selects <paramref name="elseValue"/>.</param>
    /// <param name="thenValue">Callback emitting the true branch and returning its value.</param>
    /// <param name="elseValue">Callback emitting the false branch and returning its value.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <returns>The value produced by the branch that executed.</returns>
    public ValI64 IfElse(ValI32 condition, Func<ValI64> thenValue, Func<ValI64> elseValue, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(thenValue);
        ArgumentNullException.ThrowIfNull(elseValue);
        var result = DeclareLocalI64();
        IfElse(condition,
            () => StoreLocal(result, thenValue(), callerFile, callerLine),
            () => StoreLocal(result, elseValue(), callerFile, callerLine),
            callerFile, callerLine);
        return LoadLocal(result);
    }

    /// <summary>
    /// Emits a value-producing <c>condition ? thenValue() : elseValue()</c> conditional returning <see cref="IrType.F64"/>.
    /// Only the selected branch executes; the result is carried in a hidden local.
    /// </summary>
    /// <param name="condition">Non-zero selects <paramref name="thenValue"/>; zero selects <paramref name="elseValue"/>.</param>
    /// <param name="thenValue">Callback emitting the true branch and returning its value.</param>
    /// <param name="elseValue">Callback emitting the false branch and returning its value.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <returns>The value produced by the branch that executed.</returns>
    /// <example>
    /// <code language="csharp">
    /// // Lowering a ternary without declaring a result local by hand:
    /// var price = fn.IfElse(fn.Ge(qty, fn.ConstF64(10.0)), () =&gt; fn.Mul(subtotal, fn.ConstF64(0.9)), () =&gt; subtotal);
    /// </code>
    /// </example>
    public ValF64 IfElse(ValI32 condition, Func<ValF64> thenValue, Func<ValF64> elseValue, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(thenValue);
        ArgumentNullException.ThrowIfNull(elseValue);
        var result = DeclareLocalF64();
        IfElse(condition,
            () => StoreLocal(result, thenValue(), callerFile, callerLine),
            () => StoreLocal(result, elseValue(), callerFile, callerLine),
            callerFile, callerLine);
        return LoadLocal(result);
    }

    /// <summary>
    /// Emits a structured <c>while (condition()) { body() }</c> loop with automatic fuel-budget checking on every iteration.
    /// </summary>
    /// <param name="condition">Callback evaluated at the top of every iteration; returns non-zero to continue or zero to exit.</param>
    /// <param name="body">Callback emitting the loop body instructions.</param>
    /// <param name="fuelPerIteration">
    /// Fuel units charged per iteration via <see cref="CheckFuel"/> (default <c>1</c>).
    /// Pass <c>0</c> to omit fuel checks for trusted bounded loops.
    /// </param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <example>
    /// <code language="csharp">
    /// var sum = fn.DeclareLocalI32();
    /// var i = fn.DeclareLocalI32();
    /// fn.StoreLocal(sum, fn.ConstI32(0));
    /// fn.StoreLocal(i, fn.ConstI32(1));
    ///
    /// fn.While(
    ///     () =&gt; fn.LeS(fn.LoadLocal(i), n),
    ///     () =&gt;
    ///     {
    ///         fn.StoreLocal(sum, fn.Add(fn.LoadLocal(sum), fn.LoadLocal(i)));
    ///         fn.StoreLocal(i, fn.Add(fn.LoadLocal(i), fn.ConstI32(1)));
    ///     },
    ///     fuelPerIteration: 1);
    /// </code>
    /// </example>
    public void While(Func<ValI32> condition, Action body, int fuelPerIteration = 1, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(body);
        EmitLoop(condition, null, _ => body(), fuelPerIteration, callerFile, callerLine);
    }

    /// <summary>
    /// Emits a structured <c>while</c> loop whose body receives an <see cref="IrLoop"/> handle for <c>break</c> and <c>continue</c>.
    /// </summary>
    /// <param name="condition">Callback evaluated at the top of every iteration; returns non-zero to continue or zero to exit.</param>
    /// <param name="body">Callback emitting the loop body; call <see cref="IrLoop.Break"/> or <see cref="IrLoop.Continue"/> on its argument.</param>
    /// <param name="fuelPerIteration">Fuel units charged per iteration (default <c>1</c>); pass <c>0</c> for trusted bounded loops.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <example>
    /// <code language="csharp">
    /// fn.While(
    ///     () =&gt; fn.LtS(fn.LoadLocal(i), limit),
    ///     loop =&gt;
    ///     {
    ///         var cur = fn.LoadLocal(i);
    ///         fn.StoreLocal(i, fn.Add(cur, fn.ConstI32(1)));
    ///         fn.If(fn.Eq(fn.And(cur, fn.ConstI32(1)), fn.ConstI32(0)), loop.Continue); // skip even numbers
    ///         fn.StoreLocal(sum, fn.Add(fn.LoadLocal(sum), cur));
    ///         fn.If(fn.GeS(fn.LoadLocal(sum), fn.ConstI32(100)), loop.Break);
    ///     });
    /// </code>
    /// </example>
    public void While(Func<ValI32> condition, Action<IrLoop> body, int fuelPerIteration = 1, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
        => EmitLoop(condition, null, body, fuelPerIteration, callerFile, callerLine);

    /// <summary>
    /// Emits a structured <c>for (; condition(); step()) { body() }</c> loop with automatic fuel-budget checking.
    /// </summary>
    /// <param name="condition">Callback evaluated at the top of every iteration; returns non-zero to continue or zero to exit.</param>
    /// <param name="step">Callback emitting the increment that runs after the body on every iteration.</param>
    /// <param name="body">Callback emitting the loop body instructions.</param>
    /// <param name="fuelPerIteration">Fuel units charged per iteration (default <c>1</c>); pass <c>0</c> for trusted bounded loops.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    public void For(Func<ValI32> condition, Action step, Action body, int fuelPerIteration = 1, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(body);
        EmitLoop(condition, step, _ => body(), fuelPerIteration, callerFile, callerLine);
    }

    /// <summary>
    /// Emits a structured <c>for (; condition(); step()) { body(loop) }</c> loop whose <see cref="IrLoop.Continue"/>
    /// jumps to <paramref name="step"/>, matching the semantics of <c>continue</c> inside a C-style <c>for</c> loop.
    /// </summary>
    /// <param name="condition">Callback evaluated at the top of every iteration; returns non-zero to continue or zero to exit.</param>
    /// <param name="step">Callback emitting the increment that runs after the body, and after <see cref="IrLoop.Continue"/>.</param>
    /// <param name="body">Callback emitting the loop body; call <see cref="IrLoop.Break"/> or <see cref="IrLoop.Continue"/> on its argument.</param>
    /// <param name="fuelPerIteration">Fuel units charged per iteration (default <c>1</c>); pass <c>0</c> for trusted bounded loops.</param>
    /// <param name="callerFile">Caller's source file, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <param name="callerLine">Caller's source line, captured by the compiler for verifier diagnostics; do not pass it explicitly.</param>
    /// <example>
    /// <code language="csharp">
    /// fn.StoreLocal(i, fn.ConstI32(0));
    /// fn.For(
    ///     () =&gt; fn.LtS(fn.LoadLocal(i), n),
    ///     () =&gt; fn.StoreLocal(i, fn.Add(fn.LoadLocal(i), fn.ConstI32(1))),
    ///     loop =&gt;
    ///     {
    ///         fn.If(fn.Eq(fn.LoadLocal(i), fn.ConstI32(3)), loop.Continue); // still runs the increment
    ///         fn.StoreLocal(sum, fn.Add(fn.LoadLocal(sum), fn.LoadLocal(i)));
    ///     });
    /// </code>
    /// </example>
    public void For(Func<ValI32> condition, Action step, Action<IrLoop> body, int fuelPerIteration = 1, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        ArgumentNullException.ThrowIfNull(step);
        EmitLoop(condition, step, body, fuelPerIteration, callerFile, callerLine);
    }

    private void EmitLoop(Func<ValI32> condition, Action? step, Action<IrLoop> body, int fuelPerIteration, string callerFile, int callerLine)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(body);

        var loopStart = DefineLabel(callerFile, callerLine);
        var loopEnd = DefineLabel(callerFile, callerLine);
        // Without a step, `continue` re-evaluates the condition directly; with one it must run the step first.
        var loopContinue = step is null ? loopStart : DefineLabel(callerFile, callerLine);

        MarkLabel(loopStart, callerFile, callerLine);
        if (fuelPerIteration > 0)
            CheckFuel(fuelPerIteration, callerFile, callerLine);
        var cond = condition();
        BranchIfFalse(cond, loopEnd, callerFile, callerLine);
        body(new IrLoop(this, loopEnd, loopContinue));
        if (step is not null)
        {
            MarkLabel(loopContinue, callerFile, callerLine);
            step();
        }
        Jump(loopStart, callerFile, callerLine);
        MarkLabel(loopEnd, callerFile, callerLine);
    }

    // --- Local & Host Helper Calls ---

    /// <summary>Calls another function within the same <see cref="IrModule"/> and returns its tagged <see cref="IrValue"/> result (or <see cref="IrValue.None"/> for void).</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's <see cref="IrFunctionSignature"/>.</param>
    /// <returns>The tagged return value, or <see cref="IrValue.None"/>.</returns>
    public IrValue CallLocal(FuncId callee, params ReadOnlySpan<IrValue> args)
    {
        var sig = _module.GetFunctionSignature(callee);
        return EmitCall(IrOp.CallLocal, callee.Index, sig, args);
    }

    /// <summary>Calls a local function returning <see cref="IrType.I32"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValI32"/> returned by <paramref name="callee"/>.</returns>
    public ValI32 CallLocalI32(FuncId callee, params ReadOnlySpan<IrValue> args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.I32) throw new InvalidOperationException($"Expected I32 return, got {v.Type}.");
        return new ValI32(v.Id, Id);
    }

    /// <summary>Calls a local function returning <see cref="IrType.I64"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValI64"/> returned by <paramref name="callee"/>.</returns>
    public ValI64 CallLocalI64(FuncId callee, params ReadOnlySpan<IrValue> args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.I64) throw new InvalidOperationException($"Expected I64 return, got {v.Type}.");
        return new ValI64(v.Id, Id);
    }

    /// <summary>Calls a local function returning <see cref="IrType.F64"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValF64"/> returned by <paramref name="callee"/>.</returns>
    public ValF64 CallLocalF64(FuncId callee, params ReadOnlySpan<IrValue> args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.F64) throw new InvalidOperationException($"Expected F64 return, got {v.Type}.");
        return new ValF64(v.Id, Id);
    }

    /// <summary>Calls a managed host helper declared via <see cref="IrModuleBuilder.DeclareHelper"/> and returns its tagged <see cref="IrValue"/> result.</summary>
    /// <param name="helper">Helper identifier declared on the module builder.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The tagged return value, or <see cref="IrValue.None"/>.</returns>
    public IrValue CallHelper(HelperId helper, params ReadOnlySpan<IrValue> args)
    {
        var sig = _module.GetHelperSignature(helper);
        return EmitCall(IrOp.CallHelper, helper.Index, sig, args);
    }

    /// <summary>Calls a managed host helper returning <see cref="IrType.I32"/>.</summary>
    /// <param name="helper">Helper identifier.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The <see cref="ValI32"/> returned by the helper.</returns>
    public ValI32 CallHelperI32(HelperId helper, params ReadOnlySpan<IrValue> args)
    {
        var v = CallHelper(helper, args);
        if (v.Type != IrType.I32) throw new InvalidOperationException($"Expected I32 return, got {v.Type}.");
        return new ValI32(v.Id, Id);
    }

    /// <summary>Calls a managed host helper returning <see cref="IrType.I64"/>.</summary>
    /// <param name="helper">Helper identifier.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The <see cref="ValI64"/> returned by the helper.</returns>
    public ValI64 CallHelperI64(HelperId helper, params ReadOnlySpan<IrValue> args)
    {
        var v = CallHelper(helper, args);
        if (v.Type != IrType.I64) throw new InvalidOperationException($"Expected I64 return, got {v.Type}.");
        return new ValI64(v.Id, Id);
    }

    /// <summary>Calls a managed host helper returning <see cref="IrType.F64"/>.</summary>
    /// <param name="helper">Helper identifier.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The <see cref="ValF64"/> returned by the helper.</returns>
    public ValF64 CallHelperF64(HelperId helper, params ReadOnlySpan<IrValue> args)
    {
        var v = CallHelper(helper, args);
        if (v.Type != IrType.F64) throw new InvalidOperationException($"Expected F64 return, got {v.Type}.");
        return new ValF64(v.Id, Id);
    }

    private IrValue EmitCall(IrOp op, int targetId, IrFunctionSignature sig, ReadOnlySpan<IrValue> args)
    {
        if (args.Length != sig.Parameters.Length)
            throw new ArgumentException($"Expected {sig.Parameters.Length} arguments, got {args.Length}.");

        var argIds = new int[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            CheckFn(args[i].FunctionId);
            if (args[i].Type != sig.Parameters[i])
                throw new InvalidOperationException($"Argument {i} expected {sig.Parameters[i]}, got {args[i].Type}.");
            argIds[i] = args[i].Id;
        }

        int callArgsIdx = _callArgs.Count;
        _callArgs.Add(new IrCallArgs(argIds));

        if (sig.ReturnType == IrType.Void)
        {
            EmitVoid(op, src0: callArgsIdx, aux: targetId);
            return IrValue.None;
        }

        int dest = AllocValue(sig.ReturnType);
        AddInstr(new IrInstruction
        {
            Op = op,
            ResultType = sig.ReturnType,
            Dest = dest,
            Src0 = callArgsIdx,
            Src1 = -1,
            Src2 = -1,
            Aux = targetId,
        });
        return new IrValue(dest, Id, sig.ReturnType);
    }

    internal IrFunction BuildInternal()
    {
        return new IrFunction(
            Id,
            Name,
            Signature,
            _locals.ToArray(),
            _instructions.ToArray(),
            _valueTypes.ToArray(),
            _labelCount,
            _switchTables.ToArray(),
            _callArgs.ToArray(),
            _sourceMarks?.ToArray() ?? [],
            _labelLocations.ToArray());
    }
}
