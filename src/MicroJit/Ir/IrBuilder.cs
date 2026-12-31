using System.Collections.Immutable;
using MicroJit.Runtime;

namespace MicroJit.Ir;

/// <summary>
/// Imperative builder for an immutable, statically verifiable <see cref="IrModule"/>.
/// </summary>
/// <remarks>
/// Declare all functions (via <see cref="DeclareFunction"/> for mutually recursive calls or <see cref="DefineFunction"/>),
/// embed any read-only byte tables or ASCII bitmaps, declare expected host helper signatures, and call <see cref="Build"/>
/// to produce an immutable <see cref="IrModule"/> ready for <see cref="Runtime.JitCompiler.Compile(IrModule, Runtime.HostHelperRegistry?, Runtime.JitBackendKind)"/>.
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
    private readonly List<IrFunctionBuilder> _functions = new(1);
    private List<byte[]>? _constData;
    private List<IrFunctionSignature>? _declaredHelpers;
    private int _typeProfileSiteCount;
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
        => DeclareHelperSignature(new IrFunctionSignature(returnType, parameterTypes));

    internal HelperId DeclareHelperSignature(IrFunctionSignature signature)
    {
        EnsureNotBuilt();
        if (signature.ReturnType == IrType.ObjPtr)
            throw new ArgumentException("Host helpers cannot return IrType.ObjPtr (managed callbacks cannot run inside a cooperative no-GC object-access region).", nameof(signature));
        for (int i = 0; i < signature.Parameters.Length; i++)
        {
            if (signature.Parameters[i] == IrType.ObjPtr)
                throw new ArgumentException($"Host helper parameter {i} cannot be IrType.ObjPtr (managed callbacks cannot run inside a cooperative no-GC object-access region).", nameof(signature));
        }
        _declaredHelpers ??= new();
        var id = _declaredHelpers.Count;
        _declaredHelpers.Add(signature);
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
        _constData ??= new();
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
    /// Allocates a new zero-based inline-cache type-profiling site identifier for use with
    /// <see cref="IrFunctionBuilder.ProfileTypeToken(ValObj, int)"/>.
    /// </summary>
    /// <returns>The allocated type-profile site identifier.</returns>
    public int AllocateTypeProfileSite()
    {
        EnsureNotBuilt();
        return _typeProfileSiteCount++;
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

        var builtFuncs = new IrFunction[_functions.Count];
        for (int i = 0; i < builtFuncs.Length; i++)
            builtFuncs[i] = _functions[i].BuildInternal();

#if NET8_0_OR_GREATER
        var funcsImm = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(builtFuncs);
        var dataImm = _constData is { Count: > 0 }
            ? System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(_constData.ToArray())
            : ImmutableArray<byte[]>.Empty;
        var helpersImm = _declaredHelpers is { Count: > 0 }
            ? System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(_declaredHelpers.ToArray())
            : ImmutableArray<IrFunctionSignature>.Empty;
#else
        var funcsImm = ImmutableArray.Create(builtFuncs);
        var dataImm = _constData is { Count: > 0 } ? [.. _constData] : ImmutableArray<byte[]>.Empty;
        var helpersImm = _declaredHelpers is { Count: > 0 } ? [.. _declaredHelpers] : ImmutableArray<IrFunctionSignature>.Empty;
#endif

        var module = new IrModule(funcsImm, dataImm, helpersImm, _typeProfileSiteCount);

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
    internal void ReplaceFunctionSignature(FuncId funcId, IrType returnType, IrType[] parameterTypes)
    {
        EnsureNotBuilt();
        var existing = _functions[funcId.Index];
        _functions[funcId.Index] = new IrFunctionBuilder(this, funcId.Index, existing.Name, new IrFunctionSignature(returnType, parameterTypes));
    }
    internal IrFunctionSignature GetHelperSignature(HelperId helperId)
    {
        if (_declaredHelpers is null || (uint)helperId.Index >= (uint)_declaredHelpers.Count)
            throw new ArgumentOutOfRangeException(nameof(helperId));
        return _declaredHelpers[helperId.Index];
    }
    internal int DataCount => _constData?.Count ?? 0;
}

/// <summary>
/// Zero-AST imperative builder emitting flat IR instructions for a single function.
/// </summary>
/// <remarks>
/// Uses distinct strongly-typed value handles (<see cref="ValI32"/>, <see cref="ValI64"/>, <see cref="ValF64"/>,
/// <see cref="ValWindow"/>) and local handles (<see cref="LocalI32"/>, <see cref="LocalI64"/>, <see cref="LocalF64"/>)
/// so type mismatches are caught at C# compile time. Prefer structured control-flow helpers (<see cref="If"/>,
/// <see cref="IfElse"/>, <see cref="While"/>, <see cref="Switch"/>) over raw labels whenever possible.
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

    internal int AllocateTypeProfileSite() => _module.AllocateTypeProfileSite();
    private List<IrType>? _locals;
    private readonly List<IrInstruction> _instructions = new(16);
    private readonly List<IrType> _valueTypes = new(16);
    private List<IrSwitchTable>? _switchTables;
    private List<IrCallArgs>? _callArgs;
    private Dictionary<int, int>? _objSliceWindowOwners;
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
        _instructions.Add(new IrInstruction { Op = op, ResultType = IrType.I32, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValI32(dest, Id);
    }

    private ValI64 EmitI64(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(IrType.I64);
        _instructions.Add(new IrInstruction { Op = op, ResultType = IrType.I64, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValI64(dest, Id);
    }

    private ValF32 EmitF32(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(IrType.F32);
        _instructions.Add(new IrInstruction { Op = op, ResultType = IrType.F32, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValF32(dest, Id);
    }

    private ValF64 EmitF64(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(IrType.F64);
        _instructions.Add(new IrInstruction { Op = op, ResultType = IrType.F64, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValF64(dest, Id);
    }

    private ValObj EmitObj(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        int dest = AllocValue(IrType.ObjPtr);
        _instructions.Add(new IrInstruction { Op = op, ResultType = IrType.ObjPtr, Dest = dest, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
        return new ValObj(dest, Id);
    }

    private void EmitVoid(IrOp op, int src0 = -1, int src1 = -1, int src2 = -1, int aux = 0, long imm = 0)
    {
        _instructions.Add(new IrInstruction { Op = op, ResultType = IrType.Void, Dest = -1, Src0 = src0, Src1 = src1, Src2 = src2, Aux = aux, Imm = imm });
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

    /// <summary>Loads the <see cref="IrType.F32"/> parameter at zero-based <paramref name="index"/>.</summary>
    /// <param name="index">Zero-based parameter index.</param>
    /// <returns>The parameter value handle.</returns>
    public ValF32 ArgF32(int index)
    {
        ValidateArg(index, IrType.F32);
        return EmitF32(IrOp.Arg, src0: index);
    }

    /// <summary>Loads the <see cref="IrType.F64"/> parameter at zero-based <paramref name="index"/>.</summary>
    /// <param name="index">Zero-based parameter index.</param>
    /// <returns>The parameter value handle.</returns>
    public ValF64 ArgF64(int index)
    {
        ValidateArg(index, IrType.F64);
        return EmitF64(IrOp.Arg, src0: index);
    }

    /// <summary>Loads the <see cref="IrType.ObjPtr"/> parameter at zero-based <paramref name="index"/>.</summary>
    /// <param name="index">Zero-based parameter index.</param>
    /// <returns>The managed object reference parameter handle.</returns>
    public ValObj ArgObj(int index)
    {
        ValidateArg(index, IrType.ObjPtr);
        return EmitObj(IrOp.Arg, src0: index);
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

    /// <summary>Emits a 32-bit IEEE-754 single-precision floating-point constant.</summary>
    /// <param name="value">Constant value.</param>
    /// <returns>An <see cref="IrType.F32"/> value handle.</returns>
    public ValF32 ConstF32(float value) => EmitF32(IrOp.ConstF32, imm: (uint)BitConverter.SingleToInt32Bits(value));

    /// <summary>Emits a 64-bit IEEE-754 floating-point constant.</summary>
    /// <param name="value">Constant value.</param>
    /// <returns>An <see cref="IrType.F64"/> value handle.</returns>
    public ValF64 ConstF64(double value) => EmitF64(IrOp.ConstF64, imm: BitConverter.DoubleToInt64Bits(value));

    /// <summary>Emits a <see langword="null"/> managed object reference constant (<see cref="IrType.ObjPtr"/>).</summary>
    /// <returns>A <see langword="null"/> <see cref="ValObj"/> handle.</returns>
    public ValObj ConstNullObj() => EmitObj(IrOp.ConstNullObj);

    // --- Locals ---

    /// <summary>Declares a mutable <see cref="IrType.I32"/> local variable (zero-initialized on function entry).</summary>
    /// <returns>A typed local variable handle.</returns>
    public LocalI32 DeclareLocalI32() { _locals ??= new(); int idx = _locals.Count; _locals.Add(IrType.I32); return new LocalI32(idx, Id); }

    /// <summary>Declares a mutable <see cref="IrType.I64"/> local variable (zero-initialized on function entry).</summary>
    /// <returns>A typed local variable handle.</returns>
    public LocalI64 DeclareLocalI64() { _locals ??= new(); int idx = _locals.Count; _locals.Add(IrType.I64); return new LocalI64(idx, Id); }

    /// <summary>Declares a mutable <see cref="IrType.F32"/> local variable (zero-initialized on function entry).</summary>
    /// <returns>A typed local variable handle.</returns>
    public LocalF32 DeclareLocalF32() { _locals ??= new(); int idx = _locals.Count; _locals.Add(IrType.F32); return new LocalF32(idx, Id); }

    /// <summary>Declares a mutable <see cref="IrType.F64"/> local variable (zero-initialized on function entry).</summary>
    /// <returns>A typed local variable handle.</returns>
    public LocalF64 DeclareLocalF64() { _locals ??= new(); int idx = _locals.Count; _locals.Add(IrType.F64); return new LocalF64(idx, Id); }

    /// <summary>Declares a mutable <see cref="IrType.ObjPtr"/> local variable (initialized to <see langword="null"/> on function entry).</summary>
    /// <returns>A typed local object variable handle.</returns>
    public LocalObj DeclareLocalObj() { _locals ??= new(); int idx = _locals.Count; _locals.Add(IrType.ObjPtr); return new LocalObj(idx, Id); }

    /// <summary>Loads the current value of an <see cref="IrType.I32"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded value handle.</returns>
    public ValI32 LoadLocal(LocalI32 local) { CheckFn(local.FunctionId); return EmitI32(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Loads the current value of an <see cref="IrType.I64"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded value handle.</returns>
    public ValI64 LoadLocal(LocalI64 local) { CheckFn(local.FunctionId); return EmitI64(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Loads the current value of an <see cref="IrType.F32"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded value handle.</returns>
    public ValF32 LoadLocal(LocalF32 local) { CheckFn(local.FunctionId); return EmitF32(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Loads the current value of an <see cref="IrType.F64"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded value handle.</returns>
    public ValF64 LoadLocal(LocalF64 local) { CheckFn(local.FunctionId); return EmitF64(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Loads the current value of an <see cref="IrType.ObjPtr"/> local variable.</summary>
    /// <param name="local">The local variable to read.</param>
    /// <returns>The loaded managed object reference handle.</returns>
    public ValObj LoadLocal(LocalObj local) { CheckFn(local.FunctionId); return EmitObj(IrOp.LoadLocal, src0: local.Index); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.I32"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Value to store.</param>
    public void StoreLocal(LocalI32 local, ValI32 value) { CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.I64"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Value to store.</param>
    public void StoreLocal(LocalI64 local, ValI64 value) { CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.F32"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Value to store.</param>
    public void StoreLocal(LocalF32 local, ValF32 value) { CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.F64"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Value to store.</param>
    public void StoreLocal(LocalF64 local, ValF64 value) { CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

    /// <summary>Stores <paramref name="value"/> into an <see cref="IrType.ObjPtr"/> local variable.</summary>
    /// <param name="local">Target local variable.</param>
    /// <param name="value">Managed object reference to store.</param>
    public void StoreLocal(LocalObj local, ValObj value) { CheckFn(local.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.StoreLocal, src0: local.Index, src1: value.Id); }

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

    /// <summary>Emits direct native <c>libm</c> sine (<c>Math.Sin(a)</c>).</summary>
    /// <param name="a">Angle in radians.</param>
    /// <returns>The sine of <paramref name="a"/>.</returns>
    public ValF64 Sin(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.SinF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> cosine (<c>Math.Cos(a)</c>).</summary>
    /// <param name="a">Angle in radians.</param>
    /// <returns>The cosine of <paramref name="a"/>.</returns>
    public ValF64 Cos(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.CosF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> tangent (<c>Math.Tan(a)</c>).</summary>
    /// <param name="a">Angle in radians.</param>
    /// <returns>The tangent of <paramref name="a"/>.</returns>
    public ValF64 Tan(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.TanF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> arcsine (<c>Math.Asin(a)</c>).</summary>
    /// <param name="a">Sine value in <c>[-1, 1]</c>.</param>
    /// <returns>The arcsine in radians.</returns>
    public ValF64 Asin(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.AsinF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> arccosine (<c>Math.Acos(a)</c>).</summary>
    /// <param name="a">Cosine value in <c>[-1, 1]</c>.</param>
    /// <returns>The arccosine in radians.</returns>
    public ValF64 Acos(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.AcosF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> arctangent (<c>Math.Atan(a)</c>).</summary>
    /// <param name="a">Tangent value.</param>
    /// <returns>The arctangent in radians.</returns>
    public ValF64 Atan(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.AtanF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> hyperbolic sine (<c>Math.Sinh(a)</c>).</summary>
    /// <param name="a">Input angle in radians.</param>
    /// <returns>The hyperbolic sine of <paramref name="a"/>.</returns>
    public ValF64 Sinh(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.SinhF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> hyperbolic cosine (<c>Math.Cosh(a)</c>).</summary>
    /// <param name="a">Input angle in radians.</param>
    /// <returns>The hyperbolic cosine of <paramref name="a"/>.</returns>
    public ValF64 Cosh(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.CoshF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> hyperbolic tangent (<c>Math.Tanh(a)</c>).</summary>
    /// <param name="a">Input angle in radians.</param>
    /// <returns>The hyperbolic tangent of <paramref name="a"/>.</returns>
    public ValF64 Tanh(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.TanhF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> exponential (<c>Math.Exp(a)</c>).</summary>
    /// <param name="a">Exponent power of <c>e</c>.</param>
    /// <returns><c>e</c> raised to <paramref name="a"/>.</returns>
    public ValF64 Exp(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.ExpF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> natural logarithm (<c>Math.Log(a)</c>).</summary>
    /// <param name="a">Input value.</param>
    /// <returns>The natural logarithm (base <c>e</c>) of <paramref name="a"/>.</returns>
    public ValF64 Log(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.LogF64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> base-10 logarithm (<c>Math.Log10(a)</c>).</summary>
    /// <param name="a">Input value.</param>
    /// <returns>The base-10 logarithm of <paramref name="a"/>.</returns>
    public ValF64 Log10(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.Log10F64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> base-2 logarithm (<c>Math.Log2(a)</c>).</summary>
    /// <param name="a">Input value.</param>
    /// <returns>The base-2 logarithm of <paramref name="a"/>.</returns>
    public ValF64 Log2(ValF64 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.Log2F64, a.Id); }

    /// <summary>Emits direct native <c>libm</c> power (<c>Math.Pow(x, y)</c>).</summary>
    /// <param name="x">Base value.</param>
    /// <param name="y">Exponent value.</param>
    /// <returns><paramref name="x"/> raised to the power <paramref name="y"/>.</returns>
    public ValF64 Pow(ValF64 x, ValF64 y) { CheckFn(x.FunctionId); CheckFn(y.FunctionId); return EmitF64(IrOp.PowF64, x.Id, y.Id); }

    /// <summary>Emits direct native <c>libm</c> two-argument arctangent (<c>Math.Atan2(y, x)</c>).</summary>
    /// <param name="y">Y coordinate.</param>
    /// <param name="x">X coordinate.</param>
    /// <returns>The angle in radians whose tangent is <c>y / x</c>.</returns>
    public ValF64 Atan2(ValF64 y, ValF64 x) { CheckFn(y.FunctionId); CheckFn(x.FunctionId); return EmitF64(IrOp.Atan2F64, y.Id, x.Id); }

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
    public void BufStoreU8(BufferId buf, ValI32 byteOffset, ValI32 value) { CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreU8, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of the low 16 bits of <paramref name="value"/> to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">16-bit value (e.g. UTF-16 char) to write.</param>
    public void BufStoreU16(BufferId buf, ValI32 byteOffset, ValI32 value) { CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreU16, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of a 32-bit integer to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">32-bit integer to write.</param>
    public void BufStoreI32(BufferId buf, ValI32 byteOffset, ValI32 value) { CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreI32, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of a 64-bit integer to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">64-bit integer to write.</param>
    public void BufStoreI64(BufferId buf, ValI32 byteOffset, ValI64 value) { CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreI64, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of an IEEE-754 double to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="buf">Writable target buffer slot.</param>
    /// <param name="byteOffset">Zero-based byte offset.</param>
    /// <param name="value">Double value to write.</param>
    public void BufStoreF64(BufferId buf, ValI32 byteOffset, ValF64 value) { CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreF64, byteOffset.Id, value.Id, aux: buf.Index); }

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
    public ValWindow CheckBufWindow(BufferId buf, ValI32 byteOffset, int constByteLen, bool writable = false)
    {
        CheckFn(byteOffset.FunctionId);
        if (constByteLen <= 0)
            throw new ArgumentOutOfRangeException(nameof(constByteLen), "Window byte length must be > 0.");
        int dest = AllocValue(IrType.Ptr);
        _instructions.Add(new IrInstruction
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
    public ValI32 WindowLoadU8(ValWindow window, int constByteOffset) { CheckFn(window.FunctionId); return EmitI32(IrOp.WindowLoadU8, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of an unsigned 16-bit value (UTF-16 char) from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The zero-extended 16-bit value as <see cref="IrType.I32"/>.</returns>
    public ValI32 WindowLoadU16(ValWindow window, int constByteOffset) { CheckFn(window.FunctionId); return EmitI32(IrOp.WindowLoadU16, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of a 32-bit integer from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The loaded 32-bit integer.</returns>
    public ValI32 WindowLoadI32(ValWindow window, int constByteOffset) { CheckFn(window.FunctionId); return EmitI32(IrOp.WindowLoadI32, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of a 64-bit integer from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The loaded 64-bit integer.</returns>
    public ValI64 WindowLoadI64(ValWindow window, int constByteOffset) { CheckFn(window.FunctionId); return EmitI64(IrOp.WindowLoadI64, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check load of an IEEE-754 double from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="CheckBufWindow"/>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <returns>The loaded double.</returns>
    public ValF64 WindowLoadF64(ValWindow window, int constByteOffset) { CheckFn(window.FunctionId); return EmitF64(IrOp.WindowLoadF64, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a byte into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">Byte value to store.</param>
    public void WindowStoreU8(ValWindow window, int constByteOffset, ValI32 value) { CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreU8, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a 16-bit value into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">16-bit value to store.</param>
    public void WindowStoreU16(ValWindow window, int constByteOffset, ValI32 value) { CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreU16, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a 32-bit integer into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">32-bit integer to store.</param>
    public void WindowStoreI32(ValWindow window, int constByteOffset, ValI32 value) { CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreI32, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of a 64-bit integer into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">64-bit integer to store.</param>
    public void WindowStoreI64(ValWindow window, int constByteOffset, ValI64 value) { CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreI64, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of an IEEE-754 double into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    /// <param name="window">Dominating writable <see cref="ValWindow"/> created with <c>writable: true</c>.</param>
    /// <param name="constByteOffset">Compile-time constant byte offset within the window.</param>
    /// <param name="value">Double value to store.</param>
    public void WindowStoreF64(ValWindow window, int constByteOffset, ValF64 value) { CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreF64, window.Id, value.Id, imm: constByteOffset); }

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
    /// Performs a bounds- and writability-checked bulk copy of <paramref name="byteLen"/> bytes from embedded
    /// constant data blob <paramref name="srcData"/> at <paramref name="srcByteOffset"/> into writable buffer
    /// <paramref name="dstBuf"/> at <paramref name="dstByteOffset"/> using SIMD (AVX2/SSE2) where available.
    /// </summary>
    /// <param name="dstBuf">Writable destination buffer slot.</param>
    /// <param name="dstByteOffset">Starting byte offset in <paramref name="dstBuf"/>.</param>
    /// <param name="srcData">Source embedded constant data blob.</param>
    /// <param name="srcByteOffset">Starting byte offset in <paramref name="srcData"/>.</param>
    /// <param name="byteLen">Number of bytes to copy (traps if negative or out of bounds).</param>
    public void CopyDataToBuf(BufferId dstBuf, ValI32 dstByteOffset, DataId srcData, ValI32 srcByteOffset, ValI32 byteLen)
    {
        CheckFn(dstByteOffset.FunctionId);
        CheckFn(srcByteOffset.FunctionId);
        CheckFn(byteLen.FunctionId);
        long packedIds = ((long)(uint)srcData.Index << 32) | (uint)dstBuf.Index;
        EmitVoid(IrOp.CopyDataToBuf, dstByteOffset.Id, srcByteOffset.Id, byteLen.Id, aux: dstBuf.Index, imm: packedIds);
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
    public IrLabel DefineLabel() => new(_labelCount++, Id);

    /// <summary>Marks the current instruction position as the branch destination of <paramref name="label"/>.</summary>
    /// <param name="label">The label to mark (each defined label must be marked exactly once).</param>
    public void MarkLabel(IrLabel label)
    {
        CheckFn(label.FunctionId);
        EmitVoid(IrOp.Label, src0: label.Id);
    }

    /// <summary>Emits an unconditional jump to <paramref name="label"/>.</summary>
    /// <param name="label">Destination label.</param>
    public void Jump(IrLabel label)
    {
        CheckFn(label.FunctionId);
        EmitVoid(IrOp.Jump, src0: label.Id);
    }

    /// <summary>Branches to <paramref name="target"/> if <paramref name="condition"/> is non-zero.</summary>
    /// <param name="condition">Condition value (<c>!= 0</c> branches).</param>
    /// <param name="target">Destination label.</param>
    public void BranchIfTrue(ValI32 condition, IrLabel target)
    {
        CheckFn(condition.FunctionId);
        CheckFn(target.FunctionId);
        EmitVoid(IrOp.BranchIfTrue, src0: condition.Id, src1: target.Id);
    }

    /// <summary>Branches to <paramref name="target"/> if <paramref name="condition"/> is zero.</summary>
    /// <param name="condition">Condition value (<c>== 0</c> branches).</param>
    /// <param name="target">Destination label.</param>
    public void BranchIfFalse(ValI32 condition, IrLabel target)
    {
        CheckFn(condition.FunctionId);
        CheckFn(target.FunctionId);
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
        _switchTables ??= new();
        int tableIdx = _switchTables.Count;
        _switchTables.Add(new IrSwitchTable(defaultLabel.Id, ids));
        EmitVoid(IrOp.Switch, src0: index.Id, aux: tableIdx);
    }

    /// <summary>
    /// Decrements execution fuel by <paramref name="cost"/> and traps cleanly with <see cref="TrapKind.FuelExhausted"/> when fuel reaches zero.
    /// </summary>
    /// <param name="cost">Positive number of fuel units to charge (default <c>1</c>).</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="cost"/> is less than or equal to zero.</exception>
    public void CheckFuel(int cost = 1)
    {
        if (cost <= 0) throw new ArgumentOutOfRangeException(nameof(cost));
        EmitVoid(IrOp.CheckFuel, imm: cost);
    }

    /// <summary>Immediately aborts execution and raises a <see cref="Runtime.JitTrapException"/> with <paramref name="kind"/>.</summary>
    /// <param name="kind">Trap code to report (defaults to <see cref="TrapKind.ExplicitTrap"/>).</param>
    public void Trap(TrapKind kind = TrapKind.ExplicitTrap)
    {
        EmitVoid(IrOp.Trap, imm: (int)kind);
    }

    /// <summary>Returns from a <see cref="IrType.Void"/> function.</summary>
    public void Return()
    {
        if (Signature.ReturnType != IrType.Void)
            throw new InvalidOperationException($"Function '{Name}' must return {Signature.ReturnType}.");
        EmitVoid(IrOp.Return);
    }

    /// <summary>Returns an <see cref="IrType.I32"/> value from this function.</summary>
    /// <param name="value">Return value.</param>
    public void Return(ValI32 value)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.I32)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not I32.");
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    /// <summary>Returns an <see cref="IrType.I64"/> value from this function.</summary>
    /// <param name="value">Return value.</param>
    public void Return(ValI64 value)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.I64)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not I64.");
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    /// <summary>Returns an <see cref="IrType.F64"/> value from this function.</summary>
    /// <param name="value">Return value.</param>
    public void Return(ValF64 value)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.F64)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not F64.");
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    // --- Structured Control-Flow Convenience Helpers (zero AST allocation) ---

    /// <summary>
    /// Emits a structured <c>if (condition) { thenBody }</c> block without manually managing labels.
    /// </summary>
    /// <param name="condition">Non-zero executes <paramref name="thenBody"/>; zero skips it.</param>
    /// <param name="thenBody">Callback that emits the body instructions.</param>
    /// <example>
    /// <code language="csharp">
    /// fn.If(fn.LtS(x, fn.ConstI32(0)), () =&gt;
    /// {
    ///     fn.Return(fn.Neg(x));
    /// });
    /// fn.Return(x);
    /// </code>
    /// </example>
    public void If(ValI32 condition, Action thenBody)
    {
        var end = DefineLabel();
        BranchIfFalse(condition, end);
        thenBody();
        MarkLabel(end);
    }

    /// <summary>
    /// Emits a structured <c>if (condition) { thenBody } else { elseBody }</c> block without manually managing labels.
    /// </summary>
    /// <param name="condition">Non-zero executes <paramref name="thenBody"/>; zero executes <paramref name="elseBody"/>.</param>
    /// <param name="thenBody">Callback emitting the true branch.</param>
    /// <param name="elseBody">Callback emitting the false branch.</param>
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
    public void IfElse(ValI32 condition, Action thenBody, Action elseBody)
    {
        var elseLbl = DefineLabel();
        var endLbl = DefineLabel();
        BranchIfFalse(condition, elseLbl);
        thenBody();
        Jump(endLbl);
        MarkLabel(elseLbl);
        elseBody();
        MarkLabel(endLbl);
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
    public void While(Func<ValI32> condition, Action body, int fuelPerIteration = 1)
    {
        var loopStart = DefineLabel();
        var loopEnd = DefineLabel();
        MarkLabel(loopStart);
        if (fuelPerIteration > 0)
            CheckFuel(fuelPerIteration);
        var cond = condition();
        BranchIfFalse(cond, loopEnd);
        body();
        Jump(loopStart);
        MarkLabel(loopEnd);
    }

    // --- Local & Host Helper Calls ---

    /// <summary>Calls another function within the same <see cref="IrModule"/> and returns its tagged <see cref="IrValue"/> result (or <see cref="IrValue.None"/> for void).</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's <see cref="IrFunctionSignature"/>.</param>
    /// <returns>The tagged return value, or <see cref="IrValue.None"/>.</returns>
    public IrValue CallLocal(FuncId callee, params IrValue[] args)
    {
        var sig = _module.GetFunctionSignature(callee);
        return EmitCall(IrOp.CallLocal, callee.Index, sig, args);
    }

    /// <summary>Calls a local function returning <see cref="IrType.I32"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValI32"/> returned by <paramref name="callee"/>.</returns>
    public ValI32 CallLocalI32(FuncId callee, params IrValue[] args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.I32) throw new InvalidOperationException($"Expected I32 return, got {v.Type}.");
        return new ValI32(v.Id, Id);
    }

    /// <summary>Calls a local function returning <see cref="IrType.I64"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValI64"/> returned by <paramref name="callee"/>.</returns>
    public ValI64 CallLocalI64(FuncId callee, params IrValue[] args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.I64) throw new InvalidOperationException($"Expected I64 return, got {v.Type}.");
        return new ValI64(v.Id, Id);
    }

    /// <summary>Calls a local function returning <see cref="IrType.F64"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValF64"/> returned by <paramref name="callee"/>.</returns>
    public ValF64 CallLocalF64(FuncId callee, params IrValue[] args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.F64) throw new InvalidOperationException($"Expected F64 return, got {v.Type}.");
        return new ValF64(v.Id, Id);
    }

    /// <summary>Calls a managed host helper declared via <see cref="IrModuleBuilder.DeclareHelper"/> and returns its tagged <see cref="IrValue"/> result.</summary>
    /// <param name="helper">Helper identifier declared on the module builder.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The tagged return value, or <see cref="IrValue.None"/>.</returns>
    public IrValue CallHelper(HelperId helper, params IrValue[] args)
    {
        var sig = _module.GetHelperSignature(helper);
        return EmitCall(IrOp.CallHelper, helper.Index, sig, args);
    }

    /// <summary>Calls a managed host helper returning <see cref="IrType.I32"/>.</summary>
    /// <param name="helper">Helper identifier.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The <see cref="ValI32"/> returned by the helper.</returns>
    public ValI32 CallHelperI32(HelperId helper, params IrValue[] args)
    {
        var v = CallHelper(helper, args);
        if (v.Type != IrType.I32) throw new InvalidOperationException($"Expected I32 return, got {v.Type}.");
        return new ValI32(v.Id, Id);
    }

    /// <summary>Calls a managed host helper returning <see cref="IrType.I64"/>.</summary>
    /// <param name="helper">Helper identifier.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The <see cref="ValI64"/> returned by the helper.</returns>
    public ValI64 CallHelperI64(HelperId helper, params IrValue[] args)
    {
        var v = CallHelper(helper, args);
        if (v.Type != IrType.I64) throw new InvalidOperationException($"Expected I64 return, got {v.Type}.");
        return new ValI64(v.Id, Id);
    }

    /// <summary>Calls a managed host helper returning <see cref="IrType.F64"/>.</summary>
    /// <param name="helper">Helper identifier.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The <see cref="ValF64"/> returned by the helper.</returns>
    public ValF64 CallHelperF64(HelperId helper, params IrValue[] args)
    {
        var v = CallHelper(helper, args);
        if (v.Type != IrType.F64) throw new InvalidOperationException($"Expected F64 return, got {v.Type}.");
        return new ValF64(v.Id, Id);
    }

    /// <summary>Calls a local function returning <see cref="IrType.F32"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValF32"/> returned by <paramref name="callee"/>.</returns>
    public ValF32 CallLocalF32(FuncId callee, params IrValue[] args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.F32) throw new InvalidOperationException($"Expected F32 return, got {v.Type}.");
        return new ValF32(v.Id, Id);
    }

    /// <summary>Calls a host helper returning <see cref="IrType.F32"/>.</summary>
    /// <param name="helper">Helper identifier.</param>
    /// <param name="args">Arguments matching the helper's signature.</param>
    /// <returns>The <see cref="ValF32"/> returned by the helper.</returns>
    public ValF32 CallHelperF32(HelperId helper, params IrValue[] args)
    {
        var v = CallHelper(helper, args);
        if (v.Type != IrType.F32) throw new InvalidOperationException($"Expected F32 return, got {v.Type}.");
        return new ValF32(v.Id, Id);
    }

    /// <summary>
    /// Emits a zero-stack-growth tail call to <paramref name="callee"/> within the same <see cref="IrModule"/>
    /// (whose return type must match this function's <see cref="IrFunctionSignature.ReturnType"/>) and terminates the current block.
    /// </summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="fuelCost">Fuel units charged before tail-jumping (default <c>1</c>; pass <c>0</c> for trusted bounded state transitions).</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    public void TailCallLocal(FuncId callee, int fuelCost, params IrValue[] args)
    {
        if (fuelCost < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelCost), "Fuel cost must be >= 0.");
        var sig = _module.GetFunctionSignature(callee);
        if (sig.ReturnType != Signature.ReturnType)
            throw new InvalidOperationException($"TailCallLocal target returns {sig.ReturnType}, but '{Name}' returns {Signature.ReturnType}.");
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

        _callArgs ??= new();
        int callArgsIdx = _callArgs.Count;
        _callArgs.Add(new IrCallArgs(argIds));
        EmitVoid(IrOp.TailCallLocal, src0: callArgsIdx, aux: callee.Index, imm: fuelCost);
    }

    /// <summary>
    /// Emits a zero-stack-growth tail call to <paramref name="callee"/> charging 1 fuel unit by default.
    /// </summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    public void TailCallLocal(FuncId callee, params IrValue[] args)
        => TailCallLocal(callee, fuelCost: 1, args);

    /// <summary>Returns an <see cref="IrType.F32"/> value from this function.</summary>
    /// <param name="value">Return value.</param>
    public void Return(ValF32 value)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.F32)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not F32.");
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    // --- Branchless Select ---

    /// <summary>Emits a branchless 32-bit integer conditional select (<c>condition != 0 ? ifTrue : ifFalse</c>).</summary>
    public ValI32 Select(ValI32 condition, ValI32 ifTrue, ValI32 ifFalse)
    {
        CheckFn(condition.FunctionId); CheckFn(ifTrue.FunctionId); CheckFn(ifFalse.FunctionId);
        return EmitI32(IrOp.SelectI32, condition.Id, ifTrue.Id, ifFalse.Id);
    }

    /// <summary>Emits a branchless 64-bit integer conditional select (<c>condition != 0 ? ifTrue : ifFalse</c>).</summary>
    public ValI64 Select(ValI32 condition, ValI64 ifTrue, ValI64 ifFalse)
    {
        CheckFn(condition.FunctionId); CheckFn(ifTrue.FunctionId); CheckFn(ifFalse.FunctionId);
        return EmitI64(IrOp.SelectI64, condition.Id, ifTrue.Id, ifFalse.Id);
    }

    /// <summary>Emits a branchless single-precision float conditional select (<c>condition != 0 ? ifTrue : ifFalse</c>).</summary>
    public ValF32 Select(ValI32 condition, ValF32 ifTrue, ValF32 ifFalse)
    {
        CheckFn(condition.FunctionId); CheckFn(ifTrue.FunctionId); CheckFn(ifFalse.FunctionId);
        return EmitF32(IrOp.SelectF32, condition.Id, ifTrue.Id, ifFalse.Id);
    }

    /// <summary>Emits a branchless double-precision float conditional select (<c>condition != 0 ? ifTrue : ifFalse</c>).</summary>
    public ValF64 Select(ValI32 condition, ValF64 ifTrue, ValF64 ifFalse)
    {
        CheckFn(condition.FunctionId); CheckFn(ifTrue.FunctionId); CheckFn(ifFalse.FunctionId);
        return EmitF64(IrOp.SelectF64, condition.Id, ifTrue.Id, ifFalse.Id);
    }

    // --- Unsigned Division, Remainder & Extended Unsigned Comparisons ---

    /// <summary>Emits unsigned 32-bit integer division (<c>(uint)a / (uint)b</c>), trapping with <see cref="TrapKind.DivideByZero"/> on zero.</summary>
    public ValI32 DivU(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.DivUI32, a.Id, b.Id); }

    /// <summary>Emits unsigned 32-bit integer remainder (<c>(uint)a % (uint)b</c>), trapping with <see cref="TrapKind.DivideByZero"/> on zero.</summary>
    public ValI32 RemU(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.RemUI32, a.Id, b.Id); }

    /// <summary>Emits unsigned 64-bit integer division (<c>(ulong)a / (ulong)b</c>), trapping with <see cref="TrapKind.DivideByZero"/> on zero.</summary>
    public ValI64 DivU(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.DivUI64, a.Id, b.Id); }

    /// <summary>Emits unsigned 64-bit integer remainder (<c>(ulong)a % (ulong)b</c>), trapping with <see cref="TrapKind.DivideByZero"/> on zero.</summary>
    public ValI64 RemU(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI64(IrOp.RemUI64, a.Id, b.Id); }

    /// <summary>Unsigned 32-bit less-than-or-equal comparison (<c>(uint)a &lt;= (uint)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    public ValI32 LeU(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LeUI32, a.Id, b.Id); }

    /// <summary>Unsigned 32-bit greater-than-or-equal comparison (<c>(uint)a &gt;= (uint)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    public ValI32 GeU(ValI32 a, ValI32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GeUI32, a.Id, b.Id); }

    /// <summary>Unsigned 64-bit less-than comparison (<c>(ulong)a &lt; (ulong)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    public ValI32 LtU(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LtUI64, a.Id, b.Id); }

    /// <summary>Unsigned 64-bit less-than-or-equal comparison (<c>(ulong)a &lt;= (ulong)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    public ValI32 LeU(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LeUI64, a.Id, b.Id); }

    /// <summary>Unsigned 64-bit greater-than comparison (<c>(ulong)a &gt; (ulong)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    public ValI32 GtU(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GtUI64, a.Id, b.Id); }

    /// <summary>Unsigned 64-bit greater-than-or-equal comparison (<c>(ulong)a &gt;= (ulong)b</c>), returning <c>1</c> or <c>0</c>.</summary>
    public ValI32 GeU(ValI64 a, ValI64 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GeUI64, a.Id, b.Id); }

    // --- Bit Manipulation & FMA ---

    /// <summary>Counts leading zero bits in <paramref name="a"/> (<c>0..32</c>; returns <c>32</c> when <paramref name="a"/> is <c>0</c>).</summary>
    public ValI32 Clz(ValI32 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.ClzI32, a.Id); }

    /// <summary>Counts trailing zero bits in <paramref name="a"/> (<c>0..32</c>; returns <c>32</c> when <paramref name="a"/> is <c>0</c>).</summary>
    public ValI32 Ctz(ValI32 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.CtzI32, a.Id); }

    /// <summary>Counts set 1-bits (population count) in <paramref name="a"/> (<c>0..32</c>).</summary>
    public ValI32 Popcnt(ValI32 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.PopcntI32, a.Id); }

    /// <summary>Counts leading zero bits in <paramref name="a"/> (<c>0..64</c>; returns <c>64</c> when <paramref name="a"/> is <c>0</c>).</summary>
    public ValI64 Clz(ValI64 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.ClzI64, a.Id); }

    /// <summary>Counts trailing zero bits in <paramref name="a"/> (<c>0..64</c>; returns <c>64</c> when <paramref name="a"/> is <c>0</c>).</summary>
    public ValI64 Ctz(ValI64 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.CtzI64, a.Id); }

    /// <summary>Counts set 1-bits (population count) in <paramref name="a"/> (<c>0..64</c>).</summary>
    public ValI64 Popcnt(ValI64 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.PopcntI64, a.Id); }

    /// <summary>Emits IEEE-754 double-precision fused multiply-add (<c>a * b + c</c>).</summary>
    public ValF64 Fma(ValF64 a, ValF64 b, ValF64 c)
    {
        CheckFn(a.FunctionId); CheckFn(b.FunctionId); CheckFn(c.FunctionId);
        return EmitF64(IrOp.FmaF64, a.Id, b.Id, c.Id);
    }

    // --- F32 Arithmetic, Math, Conversions, Comparisons & Memory ---

    /// <summary>Emits IEEE-754 single addition (<c>a + b</c>).</summary>
    public ValF32 Add(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF32(IrOp.AddF32, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 single subtraction (<c>a - b</c>).</summary>
    public ValF32 Sub(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF32(IrOp.SubF32, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 single multiplication (<c>a * b</c>).</summary>
    public ValF32 Mul(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF32(IrOp.MulF32, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 single division (<c>a / b</c>).</summary>
    public ValF32 Div(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF32(IrOp.DivF32, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 single negation (<c>-a</c>).</summary>
    public ValF32 Neg(ValF32 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.NegF32, a.Id); }

    /// <summary>Emits IEEE-754 single square root (<c>MathF.Sqrt(a)</c>).</summary>
    public ValF32 Sqrt(ValF32 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.SqrtF32, a.Id); }

    /// <summary>Emits IEEE-754 single absolute value (<c>MathF.Abs(a)</c>).</summary>
    public ValF32 Abs(ValF32 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.AbsF32, a.Id); }

    /// <summary>Emits IEEE-754 single floor (<c>MathF.Floor(a)</c>).</summary>
    public ValF32 Floor(ValF32 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.FloorF32, a.Id); }

    /// <summary>Emits IEEE-754 single ceiling (<c>MathF.Ceiling(a)</c>).</summary>
    public ValF32 Ceil(ValF32 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.CeilF32, a.Id); }

    /// <summary>Emits IEEE-754 single minimum (<c>a &lt; b ? a : b</c>).</summary>
    public ValF32 Min(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF32(IrOp.MinF32, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 single maximum (<c>a &gt; b ? a : b</c>).</summary>
    public ValF32 Max(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitF32(IrOp.MaxF32, a.Id, b.Id); }

    /// <summary>Emits IEEE-754 single-precision fused multiply-add (<c>a * b + c</c>).</summary>
    public ValF32 Fma(ValF32 a, ValF32 b, ValF32 c)
    {
        CheckFn(a.FunctionId); CheckFn(b.FunctionId); CheckFn(c.FunctionId);
        return EmitF32(IrOp.FmaF32, a.Id, b.Id, c.Id);
    }

    /// <summary>Widens an <see cref="IrType.F32"/> value to <see cref="IrType.F64"/>.</summary>
    public ValF64 ToF64(ValF32 a) { CheckFn(a.FunctionId); return EmitF64(IrOp.F32ToF64, a.Id); }

    /// <summary>Narrows an <see cref="IrType.F64"/> value to <see cref="IrType.F32"/>.</summary>
    public ValF32 ToF32(ValF64 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.F64ToF32, a.Id); }

    /// <summary>Converts a signed <see cref="IrType.I32"/> to <see cref="IrType.F32"/>.</summary>
    public ValF32 ToF32(ValI32 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.I32ToF32, a.Id); }

    /// <summary>Converts a signed <see cref="IrType.I64"/> to <see cref="IrType.F32"/>.</summary>
    public ValF32 ToF32(ValI64 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.I64ToF32, a.Id); }

    /// <summary>Truncates an <see cref="IrType.F32"/> toward zero to <see cref="IrType.I32"/>.</summary>
    public ValI32 ToI32(ValF32 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.F32ToI32, a.Id); }

    /// <summary>Truncates an <see cref="IrType.F32"/> toward zero to <see cref="IrType.I64"/>.</summary>
    public ValI64 ToI64(ValF32 a) { CheckFn(a.FunctionId); return EmitI64(IrOp.F32ToI64, a.Id); }

    /// <summary>Reinterprets the raw 32 bits of an <see cref="IrType.I32"/> as an <see cref="IrType.F32"/> without conversion.</summary>
    public ValF32 BitCastToF32(ValI32 a) { CheckFn(a.FunctionId); return EmitF32(IrOp.BitCastI32ToF32, a.Id); }

    /// <summary>Reinterprets the raw 32 bits of an <see cref="IrType.F32"/> as an <see cref="IrType.I32"/> without conversion.</summary>
    public ValI32 BitCastToI32(ValF32 a) { CheckFn(a.FunctionId); return EmitI32(IrOp.BitCastF32ToI32, a.Id); }

    /// <summary>Ordered IEEE-754 single equality (<c>a == b</c>; returns <c>0</c> if either operand is NaN).</summary>
    public ValI32 Eq(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.EqF32, a.Id, b.Id); }

    /// <summary>Unordered IEEE-754 single inequality (<c>a != b</c>; returns <c>1</c> if either operand is NaN).</summary>
    public ValI32 Ne(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.NeF32, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 single less-than comparison (<c>a &lt; b</c>).</summary>
    public ValI32 Lt(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LtF32, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 single less-than-or-equal comparison (<c>a &lt;= b</c>).</summary>
    public ValI32 Le(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.LeF32, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 single greater-than comparison (<c>a &gt; b</c>).</summary>
    public ValI32 Gt(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GtF32, a.Id, b.Id); }

    /// <summary>Ordered IEEE-754 single greater-than-or-equal comparison (<c>a &gt;= b</c>).</summary>
    public ValI32 Ge(ValF32 a, ValF32 b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.GeF32, a.Id, b.Id); }

    /// <summary>Bounds-checked load of an IEEE-754 single from <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    public ValF32 BufLoadF32(BufferId buf, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitF32(IrOp.BufLoadF32, byteOffset.Id, aux: buf.Index); }

    /// <summary>Bounds- and writability-checked store of an IEEE-754 single to <paramref name="buf"/> at <paramref name="byteOffset"/>.</summary>
    public void BufStoreF32(BufferId buf, ValI32 byteOffset, ValF32 value) { CheckFn(byteOffset.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.BufStoreF32, byteOffset.Id, value.Id, aux: buf.Index); }

    /// <summary>Zero-bounds-check load of an IEEE-754 single from verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    public ValF32 WindowLoadF32(ValWindow window, int constByteOffset) { CheckFn(window.FunctionId); return EmitF32(IrOp.WindowLoadF32, window.Id, imm: constByteOffset); }

    /// <summary>Zero-bounds-check store of an IEEE-754 single into a writable verified <paramref name="window"/> at constant <paramref name="constByteOffset"/>.</summary>
    public void WindowStoreF32(ValWindow window, int constByteOffset, ValF32 value) { CheckFn(window.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.WindowStoreF32, window.Id, value.Id, imm: constByteOffset); }

    /// <summary>Bounds-checked load of an IEEE-754 single from constant data blob <paramref name="data"/> at <paramref name="byteOffset"/>.</summary>
    public ValF32 DataLoadF32(DataId data, ValI32 byteOffset) { CheckFn(byteOffset.FunctionId); return EmitF32(IrOp.DataLoadF32, byteOffset.Id, aux: data.Index); }

    // --- Cooperative Managed Object Operations (ObjPtr) ---

    /// <summary>Returns an <see cref="IrType.ObjPtr"/> value from this function.</summary>
    /// <param name="value">Managed object reference to return.</param>
    public void Return(ValObj value)
    {
        CheckFn(value.FunctionId);
        if (Signature.ReturnType != IrType.ObjPtr)
            throw new InvalidOperationException($"Function '{Name}' returns {Signature.ReturnType}, not ObjPtr.");
        EmitVoid(IrOp.Return, src0: value.Id);
    }

    /// <summary>Calls a local function returning <see cref="IrType.ObjPtr"/>.</summary>
    /// <param name="callee">Target function identifier.</param>
    /// <param name="args">Arguments matching the callee's signature.</param>
    /// <returns>The <see cref="ValObj"/> returned by <paramref name="callee"/>.</returns>
    public ValObj CallLocalObj(FuncId callee, params IrValue[] args)
    {
        var v = CallLocal(callee, args);
        if (v.Type != IrType.ObjPtr) throw new InvalidOperationException($"Expected ObjPtr return, got {v.Type}.");
        return new ValObj(v.Id, Id);
    }

    /// <summary>Reference equality comparison (<c>ReferenceEquals(a, b)</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left object reference.</param>
    /// <param name="b">Right object reference.</param>
    /// <returns><c>1</c> if both references point to the same object (or are both <see langword="null"/>), otherwise <c>0</c>.</returns>
    public ValI32 Eq(ValObj a, ValObj b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.EqObj, a.Id, b.Id); }

    /// <summary>Reference inequality comparison (<c>!ReferenceEquals(a, b)</c>), returning <c>1</c> or <c>0</c>.</summary>
    /// <param name="a">Left object reference.</param>
    /// <param name="b">Right object reference.</param>
    /// <returns><c>1</c> if references differ, otherwise <c>0</c>.</returns>
    public ValI32 Ne(ValObj a, ValObj b) { CheckFn(a.FunctionId); CheckFn(b.FunctionId); return EmitI32(IrOp.NeObj, a.Id, b.Id); }

    /// <summary>Emits a branchless <see cref="IrType.ObjPtr"/> conditional select (<c>condition != 0 ? ifTrue : ifFalse</c>).</summary>
    /// <param name="condition">Condition value (<c>!= 0</c> selects <paramref name="ifTrue"/>).</param>
    /// <param name="ifTrue">Object reference when condition is non-zero.</param>
    /// <param name="ifFalse">Object reference when condition is zero.</param>
    /// <returns>The selected object reference.</returns>
    public ValObj Select(ValI32 condition, ValObj ifTrue, ValObj ifFalse)
    {
        CheckFn(condition.FunctionId); CheckFn(ifTrue.FunctionId); CheckFn(ifFalse.FunctionId);
        return EmitObj(IrOp.SelectObj, condition.Id, ifTrue.Id, ifFalse.Id);
    }

    /// <summary>
    /// Verifies that <paramref name="obj"/> is non-null, trapping with <see cref="TrapKind.NullReference"/> if null,
    /// and returns a verified non-null <see cref="ValObj"/> handle required by <c>ObjLoad*</c>, <c>ObjStore*</c>, and <see cref="ObjSliceWindow"/>.
    /// </summary>
    /// <param name="obj">Object reference to null-check.</param>
    /// <returns>A dominating non-null object reference handle.</returns>
    public ValObj CheckNotNull(ValObj obj)
    {
        CheckFn(obj.FunctionId);
        return EmitObj(IrOp.CheckNotNull, obj.Id);
    }

    /// <summary>Loads an unsigned 8-bit byte from verified non-null object <paramref name="nonNullObj"/> at runtime-measured <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <returns>The zero-extended byte as <see cref="IrType.I32"/>.</returns>
    public ValI32 ObjLoadU8(ValObj nonNullObj, int byteOffset) { CheckFn(nonNullObj.FunctionId); return EmitI32(IrOp.ObjLoadU8, nonNullObj.Id, imm: byteOffset); }

    /// <summary>Loads an unsigned 16-bit integer (e.g. <see cref="char"/> or <see cref="ushort"/>) from verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <returns>The zero-extended 16-bit value as <see cref="IrType.I32"/>.</returns>
    public ValI32 ObjLoadU16(ValObj nonNullObj, int byteOffset) { CheckFn(nonNullObj.FunctionId); return EmitI32(IrOp.ObjLoadU16, nonNullObj.Id, imm: byteOffset); }

    /// <summary>Loads a 32-bit integer from verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <returns>The loaded 32-bit integer.</returns>
    public ValI32 ObjLoadI32(ValObj nonNullObj, int byteOffset) { CheckFn(nonNullObj.FunctionId); return EmitI32(IrOp.ObjLoadI32, nonNullObj.Id, imm: byteOffset); }

    /// <summary>Loads a 64-bit integer from verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <returns>The loaded 64-bit integer.</returns>
    public ValI64 ObjLoadI64(ValObj nonNullObj, int byteOffset) { CheckFn(nonNullObj.FunctionId); return EmitI64(IrOp.ObjLoadI64, nonNullObj.Id, imm: byteOffset); }

    /// <summary>Loads an IEEE-754 single from verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <returns>The loaded single-precision float.</returns>
    public ValF32 ObjLoadF32(ValObj nonNullObj, int byteOffset) { CheckFn(nonNullObj.FunctionId); return EmitF32(IrOp.ObjLoadF32, nonNullObj.Id, imm: byteOffset); }

    /// <summary>Loads an IEEE-754 double from verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <returns>The loaded double-precision float.</returns>
    public ValF64 ObjLoadF64(ValObj nonNullObj, int byteOffset) { CheckFn(nonNullObj.FunctionId); return EmitF64(IrOp.ObjLoadF64, nonNullObj.Id, imm: byteOffset); }

    /// <summary>Loads a nested managed object reference (<see cref="IrType.ObjPtr"/>) from verified non-null object <paramref name="nonNullObj"/> at pointer-aligned <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Pointer-aligned byte offset measured from the managed object reference address.</param>
    /// <returns>The loaded nested managed object reference (may be <see langword="null"/>; call <see cref="CheckNotNull"/> before dereferencing).</returns>
    public ValObj ObjLoadObj(ValObj nonNullObj, int byteOffset) { CheckFn(nonNullObj.FunctionId); return EmitObj(IrOp.ObjLoadObj, nonNullObj.Id, imm: byteOffset); }

    /// <summary>Stores an 8-bit primitive value into verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <param name="value">Byte value (low 8 bits) to store.</param>
    public void ObjStoreU8(ValObj nonNullObj, int byteOffset, ValI32 value) { CheckFn(nonNullObj.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.ObjStoreU8, nonNullObj.Id, value.Id, imm: byteOffset); }

    /// <summary>Stores a 16-bit primitive value into verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <param name="value">16-bit value (low 16 bits) to store.</param>
    public void ObjStoreU16(ValObj nonNullObj, int byteOffset, ValI32 value) { CheckFn(nonNullObj.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.ObjStoreU16, nonNullObj.Id, value.Id, imm: byteOffset); }

    /// <summary>Stores a 32-bit primitive integer into verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <param name="value">32-bit integer to store.</param>
    public void ObjStoreI32(ValObj nonNullObj, int byteOffset, ValI32 value) { CheckFn(nonNullObj.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.ObjStoreI32, nonNullObj.Id, value.Id, imm: byteOffset); }

    /// <summary>Stores a 64-bit primitive integer into verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <param name="value">64-bit integer to store.</param>
    public void ObjStoreI64(ValObj nonNullObj, int byteOffset, ValI64 value) { CheckFn(nonNullObj.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.ObjStoreI64, nonNullObj.Id, value.Id, imm: byteOffset); }

    /// <summary>Stores a 32-bit IEEE-754 single into verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <param name="value">Single-precision float to store.</param>
    public void ObjStoreF32(ValObj nonNullObj, int byteOffset, ValF32 value) { CheckFn(nonNullObj.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.ObjStoreF32, nonNullObj.Id, value.Id, imm: byteOffset); }

    /// <summary>Stores a 64-bit IEEE-754 double into verified non-null object <paramref name="nonNullObj"/> at <paramref name="byteOffset"/>.</summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Byte offset measured from the managed object reference address.</param>
    /// <param name="value">Double-precision float to store.</param>
    public void ObjStoreF64(ValObj nonNullObj, int byteOffset, ValF64 value) { CheckFn(nonNullObj.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.ObjStoreF64, nonNullObj.Id, value.Id, imm: byteOffset); }

    /// <summary>
    /// Stores a managed object reference (<paramref name="value"/>, which may be <see langword="null"/>) into verified
    /// non-null object <paramref name="nonNullObj"/> at pointer-aligned <paramref name="byteOffset"/> using the CLR/NativeAOT
    /// GC write barrier (card-table safe across generations, with a zero-barrier fast path for <see langword="null"/>).
    /// </summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="byteOffset">Pointer-aligned byte offset measured from the managed object reference address.</param>
    /// <param name="value">Managed object reference (or <see cref="ConstNullObj"/>) to store.</param>
    public void ObjStoreObj(ValObj nonNullObj, int byteOffset, ValObj value) { CheckFn(nonNullObj.FunctionId); CheckFn(value.FunctionId); EmitVoid(IrOp.ObjStoreObj, nonNullObj.Id, value.Id, imm: byteOffset); }

    /// <summary>
    /// Validates once at runtime that <paramref name="sliceElementCount"/> contiguous elements starting at
    /// <paramref name="startElementIndex"/> lie within a verified non-null <see cref="string"/> or <c>T[]</c> object,
    /// returning a statically-bounded <see cref="ValWindow"/> handle usable with zero-bounds-check <c>WindowLoad*</c> / <c>WindowStore*</c>.
    /// </summary>
    /// <param name="nonNullObj">Dominating non-null <see cref="string"/> or <c>T[]</c> handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="startElementIndex">Zero-based element index of the slice start.</param>
    /// <param name="sliceElementCount">Compile-time constant element count (&gt; 0) of the slice to validate.</param>
    /// <param name="lengthOffset">Runtime-measured byte offset of the 32-bit length field (from <see cref="ClrObjectLayout"/>).</param>
    /// <param name="dataOffset">Runtime-measured byte offset of element 0 (from <see cref="ClrObjectLayout"/>).</param>
    /// <param name="elementSize">Element size in bytes (&gt; 0).</param>
    /// <param name="writable">When <see langword="true"/>, permits <c>WindowStore*</c> writes (primitive stores when <paramref name="allowObjLoad"/> is <see langword="false"/>, or GC-write-barrier-protected <see cref="WindowStoreObj"/> when <paramref name="allowObjLoad"/> is <see langword="true"/>).</param>
    /// <param name="allowObjLoad">When <see langword="true"/>, marks this window as a reference-type array slice permitting <see cref="WindowLoadObj"/> and (when <paramref name="writable"/> is <see langword="true"/>) <see cref="WindowStoreObj"/>, while disallowing raw primitive loads/stores to prevent pointer forgery.</param>
    /// <returns>A statically-bounded <see cref="ValWindow"/> handle spanning <c>sliceElementCount * elementSize</c> bytes.</returns>
    public ValWindow ObjSliceWindow(
        ValObj nonNullObj,
        ValI32 startElementIndex,
        int sliceElementCount,
        int lengthOffset,
        int dataOffset,
        int elementSize,
        bool writable = false,
        bool allowObjLoad = false)
    {
        CheckFn(nonNullObj.FunctionId);
        CheckFn(startElementIndex.FunctionId);
        if (sliceElementCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(sliceElementCount), "Slice element count must be > 0.");
        if (elementSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(elementSize), "Element size must be > 0.");
        long byteLen64 = (long)sliceElementCount * elementSize;
        if (byteLen64 > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(sliceElementCount), "Window byte length exceeds Int32.MaxValue.");

        int dest = AllocValue(IrType.Ptr);
        (_objSliceWindowOwners ??= new Dictionary<int, int>(4))[dest] = nonNullObj.Id;
        _instructions.Add(new IrInstruction
        {
            Op = IrOp.ObjSliceWindow,
            ResultType = IrType.Ptr,
            Dest = dest,
            Src0 = nonNullObj.Id,
            Src1 = startElementIndex.Id,
            Src2 = ClrObjectLayout.PackSliceMeta(elementSize, writable, allowObjLoad),
            Aux = sliceElementCount,
            Imm = ClrObjectLayout.PackSliceOffsets(lengthOffset, dataOffset),
        });
        return new ValWindow(dest, Id, (int)byteLen64, writable);
    }

    /// <summary>
    /// Zero-bounds-check load of a managed object reference (<see cref="IrType.ObjPtr"/>) from a reference-array
    /// <see cref="ValWindow"/> created with <c>allowObjLoad: true</c> at pointer-aligned <paramref name="constByteOffset"/>.
    /// </summary>
    /// <param name="window">Dominating <see cref="ValWindow"/> created by <see cref="ObjSliceWindow"/> with <c>allowObjLoad: true</c>.</param>
    /// <param name="constByteOffset">Pointer-aligned compile-time constant byte offset within the window.</param>
    /// <returns>The loaded managed object reference (may be <see langword="null"/>; call <see cref="CheckNotNull"/> before dereferencing).</returns>
    public ValObj WindowLoadObj(ValWindow window, int constByteOffset)
    {
        CheckFn(window.FunctionId);
        return EmitObj(IrOp.WindowLoadObj, window.Id, imm: constByteOffset);
    }

    /// <summary>
    /// Zero-bounds-check, covariance-verified, GC-write-barrier-protected store of a managed object reference
    /// (<paramref name="value"/>, which may be <see langword="null"/>) into a writable reference-array
    /// <see cref="ValWindow"/> created by <see cref="ObjSliceWindow"/> with <c>writable: true, allowObjLoad: true</c>.
    /// Traps with <see cref="TrapKind.TypeMismatch"/> if a non-null <paramref name="value"/> is not assignable to the
    /// array's actual runtime element type.
    /// </summary>
    /// <param name="window">Dominating writable reference-array <see cref="ValWindow"/> created by <see cref="ObjSliceWindow"/>.</param>
    /// <param name="constByteOffset">Pointer-aligned compile-time constant byte offset within the window.</param>
    /// <param name="value">Managed object reference (or <see cref="ConstNullObj"/>) to store.</param>
    public void WindowStoreObj(ValWindow window, int constByteOffset, ValObj value)
    {
        CheckFn(window.FunctionId);
        CheckFn(value.FunctionId);
        int ownerObjId = _objSliceWindowOwners is not null && _objSliceWindowOwners.TryGetValue(window.Id, out int owner) ? owner : -1;
        EmitVoid(IrOp.WindowStoreObj, window.Id, value.Id, src2: ownerObjId, imm: constByteOffset);
    }

    // --- Guarded Devirtualization (GDV) & Inline-Cache Type Profiling ---

    /// <summary>
    /// Loads the exact runtime type token (<c>MethodTable*</c> / <c>EEType*</c>) at header offset <c>0</c>
    /// from verified non-null managed object <paramref name="nonNullObj"/> as an <see cref="IrType.I64"/>.
    /// </summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <returns>The exact runtime type token as <see cref="ValI64"/>.</returns>
    public ValI64 ObjLoadTypeToken(ValObj nonNullObj)
    {
        CheckFn(nonNullObj.FunctionId);
        return EmitI64(IrOp.ObjLoadTypeToken, nonNullObj.Id);
    }

    /// <summary>
    /// Verifies that verified non-null managed object <paramref name="nonNullObj"/> has exact runtime type token
    /// <paramref name="expectedTypeToken"/>, trapping with <see cref="TrapKind.TypeMismatch"/> otherwise,
    /// and returns a verified non-null, exact-type-checked <see cref="ValObj"/> handle.
    /// </summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="expectedTypeToken">Non-zero exact runtime type token obtained from <see cref="JitTypeToken"/> or <see cref="ClrObjectLayout"/>.</param>
    /// <returns>The verified <see cref="ValObj"/> handle.</returns>
    public ValObj CheckExactType(ValObj nonNullObj, long expectedTypeToken)
    {
        CheckFn(nonNullObj.FunctionId);
        if (expectedTypeToken == 0 || expectedTypeToken == NativeTypeProfileSlot.MegamorphicSentinel)
            throw new ArgumentOutOfRangeException(nameof(expectedTypeToken), "Expected type token must be a valid non-zero type token.");
        return EmitObj(IrOp.CheckExactType, nonNullObj.Id, imm: expectedTypeToken);
    }

    /// <summary>
    /// Verifies that <paramref name="nonNullObj"/> has exact runtime type <paramref name="expectedType"/>,
    /// trapping with <see cref="TrapKind.TypeMismatch"/> otherwise.
    /// </summary>
    public ValObj CheckExactType(ValObj nonNullObj, JitTypeToken expectedType)
    {
        if (!expectedType.IsValid)
            throw new ArgumentException("Expected type token is invalid.", nameof(expectedType));
        return CheckExactType(nonNullObj, expectedType.TokenValue);
    }

    /// <summary>
    /// Verifies that <paramref name="nonNullObj"/> has exact runtime type <typeparamref name="T"/>,
    /// trapping with <see cref="TrapKind.TypeMismatch"/> otherwise.
    /// </summary>
    public ValObj CheckExactType<T>(ValObj nonNullObj, JitTypeToken<T> expectedType) where T : class
    {
        if (!expectedType.IsValid)
            throw new ArgumentException("Expected type token is invalid.", nameof(expectedType));
        return CheckExactType(nonNullObj, expectedType.TokenValue);
    }

    /// <summary>
    /// Emits a guarded devirtualization branch: compares the exact runtime type token of verified non-null object
    /// <paramref name="nonNullObj"/> against <paramref name="expectedTypeToken"/> and branches to <paramref name="mismatchLabel"/>
    /// if they differ; falls through when they match.
    /// </summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="expectedTypeToken">Non-zero exact runtime type token to match.</param>
    /// <param name="mismatchLabel">Fallback label jumped to on type mismatch.</param>
    public void GuardTypeToken(ValObj nonNullObj, long expectedTypeToken, IrLabel mismatchLabel)
    {
        CheckFn(nonNullObj.FunctionId);
        CheckFn(mismatchLabel.FunctionId);
        if (expectedTypeToken == 0 || expectedTypeToken == NativeTypeProfileSlot.MegamorphicSentinel)
            throw new ArgumentOutOfRangeException(nameof(expectedTypeToken), "Expected type token must be a valid non-zero type token.");
        EmitVoid(IrOp.GuardTypeToken, src0: nonNullObj.Id, src1: mismatchLabel.Id, imm: expectedTypeToken);
    }

    /// <summary>
    /// Emits a guarded devirtualization branch matching exact runtime type <paramref name="expectedType"/>,
    /// branching to <paramref name="mismatchLabel"/> on mismatch.
    /// </summary>
    public void GuardTypeToken(ValObj nonNullObj, JitTypeToken expectedType, IrLabel mismatchLabel)
    {
        if (!expectedType.IsValid)
            throw new ArgumentException("Expected type token is invalid.", nameof(expectedType));
        GuardTypeToken(nonNullObj, expectedType.TokenValue, mismatchLabel);
    }

    /// <summary>
    /// Emits a guarded devirtualization branch matching exact runtime type <typeparamref name="T"/>,
    /// branching to <paramref name="mismatchLabel"/> on mismatch.
    /// </summary>
    public void GuardTypeToken<T>(ValObj nonNullObj, JitTypeToken<T> expectedType, IrLabel mismatchLabel) where T : class
    {
        if (!expectedType.IsValid)
            throw new ArgumentException("Expected type token is invalid.", nameof(expectedType));
        GuardTypeToken(nonNullObj, expectedType.TokenValue, mismatchLabel);
    }

    /// <summary>
    /// Emits a Tier-0 inline-cache type-profiling hook recording the observed runtime type token of verified non-null
    /// object <paramref name="nonNullObj"/> into profile site <paramref name="siteId"/> (allocated via
    /// <see cref="IrModuleBuilder.AllocateTypeProfileSite"/>). Compiled to zero instructions when tiering is disabled
    /// or after Tier-1 PGO specialization.
    /// </summary>
    /// <param name="nonNullObj">Dominating non-null object handle returned by <see cref="CheckNotNull"/>.</param>
    /// <param name="siteId">Zero-based profile site identifier allocated on the owning <see cref="IrModuleBuilder"/>.</param>
    public void ProfileTypeToken(ValObj nonNullObj, int siteId)
    {
        CheckFn(nonNullObj.FunctionId);
        if (siteId < 0)
            throw new ArgumentOutOfRangeException(nameof(siteId), "Type profile site ID must be non-negative.");
        EmitVoid(IrOp.ProfileTypeToken, src0: nonNullObj.Id, src1: 0, aux: siteId);
    }

    private IrValue EmitCall(IrOp op, int targetId, IrFunctionSignature sig, IrValue[] args)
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

        _callArgs ??= new();
        int callArgsIdx = _callArgs.Count;
        _callArgs.Add(new IrCallArgs(argIds));

        if (sig.ReturnType == IrType.Void)
        {
            EmitVoid(op, src0: callArgsIdx, aux: targetId);
            return IrValue.None;
        }

        int dest = AllocValue(sig.ReturnType);
        _instructions.Add(new IrInstruction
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
            _locals is { Count: > 0 } ? _locals.ToArray() : [],
            _instructions.ToArray(),
            _valueTypes.ToArray(),
            _labelCount,
            _switchTables is { Count: > 0 } ? _switchTables.ToArray() : [],
            _callArgs is { Count: > 0 } ? _callArgs.ToArray() : []);
    }
}
