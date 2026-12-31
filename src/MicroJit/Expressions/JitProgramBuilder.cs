using System.Collections.Immutable;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Expressions;

/// <summary>
/// Builds a multi-function MicroJit module from high-level <see cref="JitLambdaExpression"/> trees, supporting
/// direct and mutual recursion, embedded constant data / ASCII bitmaps, and managed host helpers.
/// </summary>
/// <example>
/// <code language="csharp">
/// var program = new JitProgramBuilder();
/// var fib = program.DeclareFunction("fib", JitType.Int64, JitType.Int32);
/// var n = JitExpression.Parameter(JitType.Int32, "n");
///
/// program.DefineFunction(fib, JitExpression.Lambda(
///     JitExpression.Condition(
///         JitExpression.LessThanOrEqual(n, 1),
///         JitExpression.Convert(n, JitType.Int64),
///         JitExpression.Call(fib, n - 1) + JitExpression.Call(fib, n - 2)),
///     n));
///
/// using var module = program.Compile();
/// long result = module.GetFunction("fib").InvokeI64(10); // 55
/// </code>
/// </example>
public sealed class JitProgramBuilder
{
    private readonly IrModuleBuilder _irBuilder = new();
    private readonly HostHelperRegistry _helpers = new();
    private readonly List<JitFunctionSymbol> _functions = new();
    private readonly List<JitLambdaExpression?> _bodies = new();

    /// <summary>
    /// Forward-declares a function signature so it can be called recursively or mutually via <see cref="JitExpression.Call(JitFunctionSymbol, JitExpression[])"/>
    /// before its body is supplied with <see cref="DefineFunction(JitFunctionSymbol, JitLambdaExpression)"/>.
    /// </summary>
    public JitFunctionSymbol DeclareFunction(string name, JitType returnType, params JitType[] parameterTypes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (returnType.IsNonEscapingType())
            throw new ArgumentException($"Function return type cannot be {returnType}.", nameof(returnType));
        if (parameterTypes.Length > IrFunctionSignature.MaxParameters)
            throw new ArgumentException($"Functions support at most {IrFunctionSignature.MaxParameters} parameters.", nameof(parameterTypes));

        var irParams = new IrType[parameterTypes.Length];
        for (int i = 0; i < parameterTypes.Length; i++)
        {
            if (!parameterTypes[i].IsStorableValue())
                throw new ArgumentException($"Parameter {i} must be Bool, Int32, Int64, Single, Double, or Object (got {parameterTypes[i]}).", nameof(parameterTypes));
            irParams[i] = parameterTypes[i].ToIrType();
        }

        var funcId = _irBuilder.DeclareFunction(name, returnType.ToIrType(), irParams);
        var sym = new JitFunctionSymbol(funcId, name, returnType, [.. parameterTypes]);
        _functions.Add(sym);
        _bodies.Add(null);
        return sym;
    }

    /// <summary>
    /// Attaches a <see cref="JitLambdaExpression"/> body to a function previously declared with <see cref="DeclareFunction"/>.
    /// </summary>
    public void DefineFunction(JitFunctionSymbol function, JitLambdaExpression lambda)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(lambda);

        if ((uint)function.Id.Index >= (uint)_functions.Count || !ReferenceEquals(_functions[function.Id.Index], function))
            throw new ArgumentException($"Function symbol '{function.Name}' does not belong to this JitProgramBuilder.", nameof(function));
        if (_bodies[function.Id.Index] is not null)
            throw new InvalidOperationException($"Function '{function.Name}' has already been defined.");
        if (lambda.ReturnType != function.ReturnType)
            throw new ArgumentException($"Lambda return type {lambda.ReturnType} does not match declared return type {function.ReturnType}.", nameof(lambda));
        if (lambda.Parameters.Length != function.ParameterTypes.Length)
            throw new ArgumentException($"Lambda has {lambda.Parameters.Length} parameter(s), expected {function.ParameterTypes.Length}.", nameof(lambda));
        for (int i = 0; i < function.ParameterTypes.Length; i++)
        {
            if (lambda.Parameters[i].Type != function.ParameterTypes[i])
                throw new ArgumentException($"Lambda parameter {i} has type {lambda.Parameters[i].Type}, expected {function.ParameterTypes[i]}.", nameof(lambda));
        }

        _bodies[function.Id.Index] = lambda;
    }

    /// <summary>
    /// Declares and immediately defines a function from a <see cref="JitLambdaExpression"/>.
    /// </summary>
    public JitFunctionSymbol DefineFunction(string name, JitLambdaExpression lambda)
    {
        ArgumentNullException.ThrowIfNull(lambda);
        var pTypes = new JitType[lambda.Parameters.Length];
        for (int i = 0; i < pTypes.Length; i++) pTypes[i] = lambda.Parameters[i].Type;
        var sym = DeclareFunction(name, lambda.ReturnType, pTypes);
        DefineFunction(sym, lambda);
        return sym;
    }

    /// <summary>Embeds an immutable byte blob into the module's constant data section.</summary>
    public DataId AddConstData(ReadOnlySpan<byte> bytes) => _irBuilder.AddConstData(bytes);

    /// <summary>Embeds a 16-byte (128-bit) ASCII character bitmap from a set of characters for SIMD scan nodes.</summary>
    public DataId AddAsciiBitmap(ReadOnlySpan<char> chars) => _irBuilder.AddAsciiBitmap(chars);

    /// <summary>Embeds a 16-byte (128-bit) ASCII character bitmap from inclusive character ranges for SIMD scan nodes.</summary>
    public DataId AddAsciiBitmapRanges(params (char Low, char High)[] ranges) => _irBuilder.AddAsciiBitmapRanges(ranges);

    /// <summary>Registers a managed 1-argument <c>int -&gt; int</c> host helper callable via <see cref="JitExpression.Call(JitHelperSymbol, JitExpression[])"/>.</summary>
    public JitHelperSymbol AddHelper(Func<int, int> callback, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _irBuilder.DeclareHelper(IrType.I32, IrType.I32);
        _helpers.RegisterI32(callback);
        return new JitHelperSymbol(id, name, JitType.Int32, [JitType.Int32]);
    }

    /// <summary>Registers a managed 1-argument <c>long -&gt; long</c> host helper.</summary>
    public JitHelperSymbol AddHelper(Func<long, long> callback, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _irBuilder.DeclareHelper(IrType.I64, IrType.I64);
        _helpers.RegisterI64(callback);
        return new JitHelperSymbol(id, name, JitType.Int64, [JitType.Int64]);
    }

    /// <summary>Registers a managed 1-argument <c>float -&gt; float</c> host helper.</summary>
    public JitHelperSymbol AddHelper(Func<float, float> callback, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _irBuilder.DeclareHelper(IrType.F32, IrType.F32);
        _helpers.RegisterF32(callback);
        return new JitHelperSymbol(id, name, JitType.Single, [JitType.Single]);
    }

    /// <summary>Registers a managed 2-argument <c>(float, float) -&gt; float</c> host helper.</summary>
    public JitHelperSymbol AddHelper(Func<float, float, float> callback, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _irBuilder.DeclareHelper(IrType.F32, IrType.F32, IrType.F32);
        _helpers.RegisterF32(callback);
        return new JitHelperSymbol(id, name, JitType.Single, [JitType.Single, JitType.Single]);
    }

    /// <summary>Registers a managed 1-argument <c>double -&gt; double</c> host helper.</summary>
    public JitHelperSymbol AddHelper(Func<double, double> callback, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _irBuilder.DeclareHelper(IrType.F64, IrType.F64);
        _helpers.RegisterF64(callback);
        return new JitHelperSymbol(id, name, JitType.Double, [JitType.Double]);
    }

    /// <summary>Registers a managed 2-argument <c>(double, double) -&gt; double</c> host helper.</summary>
    public JitHelperSymbol AddHelper(Func<double, double, double> callback, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = _irBuilder.DeclareHelper(IrType.F64, IrType.F64, IrType.F64);
        _helpers.RegisterF64(callback);
        return new JitHelperSymbol(id, name, JitType.Double, [JitType.Double, JitType.Double]);
    }

    /// <summary>
    /// Registers an arbitrary managed host helper receiving <see cref="ExecutionHost"/> (including its <see cref="HandleTable"/>)
    /// and raw 64-bit scalar or <see cref="JitType.Object"/> handle arguments.
    /// </summary>
    public JitHelperSymbol AddHelper(
        JitType returnType,
        JitType[] parameterTypes,
        HostHelperDelegate callback,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        ArgumentNullException.ThrowIfNull(callback);
        if (returnType.IsNonEscapingType())
            throw new ArgumentException($"Helper return type cannot be {returnType}.", nameof(returnType));

        var irParams = new IrType[parameterTypes.Length];
        for (int i = 0; i < parameterTypes.Length; i++)
        {
            if (!parameterTypes[i].IsStorableValue())
                throw new ArgumentException($"Helper parameter {i} must be Bool, Int32, Int64, Single, Double, or Object.");
            irParams[i] = parameterTypes[i].ToIrType();
        }

        var id = _irBuilder.DeclareHelper(returnType.ToIrType(), irParams);
        _helpers.RegisterWithHost(new IrFunctionSignature(returnType.ToIrType(), irParams), callback);
        return new JitHelperSymbol(id, name, returnType, [.. parameterTypes]);
    }

    /// <summary>
    /// Registers a direct native C-ABI function pointer (up to 4 scalar parameters, invoked directly in hardware registers on x64 and ARM64)
    /// with an explicit interpreter/WebAssembly fallback delegate.
    /// </summary>
    public JitHelperSymbol AddUnmanagedHelper(
        JitType returnType,
        JitType[] parameterTypes,
        nint unmanagedFunctionPointer,
        HostHelperDelegate fallback,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        ArgumentNullException.ThrowIfNull(fallback);
        if (returnType != JitType.Void && !returnType.IsScalarValue())
            throw new ArgumentException("Unmanaged helper return type must be Void, Bool, Int32, Int64, Single, or Double.", nameof(returnType));
        if (parameterTypes.Length > 4)
            throw new ArgumentException("Direct unmanaged C-ABI helpers support at most 4 scalar parameters.", nameof(parameterTypes));

        var irParams = new IrType[parameterTypes.Length];
        for (int i = 0; i < parameterTypes.Length; i++)
        {
            if (!parameterTypes[i].IsScalarValue())
                throw new ArgumentException($"Unmanaged helper parameter {i} must be Bool, Int32, Int64, Single, or Double.");
            irParams[i] = parameterTypes[i].ToIrType();
        }

        var sig = new IrFunctionSignature(returnType.ToIrType(), irParams);
        var id = _irBuilder.DeclareHelperSignature(sig);
        _helpers.RegisterUnmanaged(sig, unmanagedFunctionPointer, fallback);
        return new JitHelperSymbol(id, name, returnType, [.. parameterTypes]);
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Registers a direct native C-ABI function pointer (up to 4 scalar parameters, invoked directly in hardware registers on x64 and ARM64)
    /// with an automatically synthesized NativeAOT-safe interpreter/WebAssembly fallback.
    /// </summary>
    public JitHelperSymbol AddUnmanagedHelper(
        JitType returnType,
        JitType[] parameterTypes,
        nint unmanagedFunctionPointer,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        if (returnType != JitType.Void && !returnType.IsScalarValue())
            throw new ArgumentException("Unmanaged helper return type must be Void, Bool, Int32, Int64, Single, or Double.", nameof(returnType));
        if (parameterTypes.Length > 4)
            throw new ArgumentException("Direct unmanaged C-ABI helpers support at most 4 scalar parameters.", nameof(parameterTypes));

        var irParams = new IrType[parameterTypes.Length];
        for (int i = 0; i < parameterTypes.Length; i++)
        {
            if (!parameterTypes[i].IsScalarValue())
                throw new ArgumentException($"Unmanaged helper parameter {i} must be Bool, Int32, Int64, Single, or Double.");
            irParams[i] = parameterTypes[i].ToIrType();
        }

        var sig = new IrFunctionSignature(returnType.ToIrType(), irParams);
        var id = _irBuilder.DeclareHelperSignature(sig);
        _helpers.RegisterUnmanaged(sig, unmanagedFunctionPointer);
        return new JitHelperSymbol(id, name, returnType, [.. parameterTypes]);
    }
#endif

    /// <summary>
    /// Lowers all defined functions into a verified <see cref="IrModule"/>.
    /// </summary>
    public IrModule ToIrModule() => BuildIrModuleCore(verify: true);

    private IrModule BuildIrModuleCore(bool verify)
    {
        int count = _functions.Count;
        var directObj = new bool[count];
        var usesHelper = new bool[count];
        var callTargets = new List<int>?[count];

        for (int i = 0; i < count; i++)
        {
            var body = _bodies[i]
                ?? throw new InvalidOperationException($"Declared function '{_functions[i].Name}' was never defined via DefineFunction.");
            JitExpressionCompiler.DetectDirectObjectUsage(
                body.Body,
                out directObj[i],
                out usesHelper[i],
                callTargets,
                callerIndex: i);
        }

        // Propagate direct-object mode across CallLocal/TailCallLocal edges so caller and callee
        // agree on IrType.ObjPtr vs IrType.I64 signatures, and validate helper exclusion.
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < count; i++)
            {
                var targets = callTargets[i];
                if (targets is null) continue;
                for (int t = 0; t < targets.Count; t++)
                {
                    int callee = targets[t];
                    if ((uint)callee >= (uint)count) continue;
                    if (directObj[i] && !directObj[callee])
                    {
                        directObj[callee] = true;
                        changed = true;
                    }
                    if (directObj[callee] && !directObj[i])
                    {
                        directObj[i] = true;
                        changed = true;
                    }
                    if (usesHelper[callee] && !usesHelper[i])
                    {
                        usesHelper[i] = true;
                        changed = true;
                    }
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (directObj[i] && usesHelper[i])
                throw new NotSupportedException(
                    $"Function '{_functions[i].Name}' combines direct managed object access (JitField.Class, string/array accessors) " +
                    "with managed host helpers or JitExpression.Invoke, which is not permitted inside a cooperative no-GC region.");

            if (directObj[i])
            {
                var sym = _functions[i];
                bool hasObjectInSig = sym.ReturnType == JitType.Object;
                for (int p = 0; !hasObjectInSig && p < sym.ParameterTypes.Length; p++)
                    hasObjectInSig = sym.ParameterTypes[p] == JitType.Object;

                if (hasObjectInSig)
                {
                    var irParams = new IrType[sym.ParameterTypes.Length];
                    for (int p = 0; p < sym.ParameterTypes.Length; p++)
                        irParams[p] = sym.ParameterTypes[p].ToIrType(useDirectObjectPtr: true);
                    _irBuilder.ReplaceFunctionSignature(sym.Id, sym.ReturnType.ToIrType(useDirectObjectPtr: true), irParams);
                }
            }
        }

        var invokeSink = new JitExpressionCompiler.InvokeHelperSink(_irBuilder, _helpers);
        for (int i = 0; i < count; i++)
        {
            var fnBuilder = _irBuilder.GetBuilder(_functions[i].Id);
            JitExpressionCompiler.LowerFunctionBody(fnBuilder, _bodies[i]!, invokeSink, useDirectObjectPtr: directObj[i]);
        }
        return _irBuilder.Build(verify: verify);
    }

    /// <summary>
    /// Lowers, verifies, and compiles all functions in this program into a disposable <see cref="CompiledModule"/>.
    /// </summary>
    /// <param name="backend">Target execution backend (<see cref="JitBackendKind.Auto"/> by default).</param>
    /// <returns>A disposable <see cref="CompiledModule"/> containing all compiled functions.</returns>
    public CompiledModule Compile(JitBackendKind backend = JitBackendKind.Auto)
        => Compile(new CompilationOptions { Backend = backend });

    /// <summary>
    /// Lowers, verifies, and compiles all functions in this program into a disposable <see cref="CompiledModule"/>
    /// with the specified <see cref="CompilationOptions"/>.
    /// </summary>
    /// <param name="options">Compilation options controlling backend, IR retention, module state, and code arena.</param>
    /// <returns>A disposable <see cref="CompiledModule"/> containing all compiled functions.</returns>
    public CompiledModule Compile(CompilationOptions options)
    {
        var irModule = BuildIrModuleCore(verify: false);
        return JitCompiler.Compile(irModule, _helpers.Count > 0 ? _helpers : null, options);
    }
}
