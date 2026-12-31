using System.Runtime.CompilerServices;
using Fluid;
using Fluid.Ast;
using Fluid.Ast.BinaryExpressions;
using Fluid.Parser;
using Fluid.Values;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Sample.Fluid;

/// <summary>
/// Zero-reflection schema describing fields on a .NET class exposed to <see cref="FluidDirectObjectCompiler"/>.
/// Supports <see cref="int"/> fields, <see cref="string"/> fields, nested object references, and single-dimensional
/// reference-type arrays (<c>T[]</c>) — all compiled straight into cooperative-GC native <see cref="IrType.ObjPtr"/> code
/// with zero <see cref="HostHelperRegistry"/> callbacks and zero unsafe code.
/// </summary>
public sealed class FluidModelSchema
{
    internal enum MemberKind
    {
        Int32,
        String,
        Object,
        Array,
    }

    internal readonly record struct MemberBinding(
        MemberKind Kind,
        JitField Field,
        FluidModelSchema? ChildSchema,
        ClrArrayLayout ArrayLayout);

    internal readonly record struct PolymorphicVariant(
        JitTypeToken TypeToken,
        FluidModelSchema Schema);

    private readonly Dictionary<string, MemberBinding> _members = new(StringComparer.Ordinal);
    private List<PolymorphicVariant>? _variants;

    internal bool TryGetMember(string name, out MemberBinding binding) => _members.TryGetValue(name, out binding);
    internal bool IsPolymorphic => _variants is { Count: > 0 };
    internal IReadOnlyList<PolymorphicVariant>? Variants => _variants;

    public FluidModelSchema AddInt32(string templateName, JitField field)
    {
        if (field.IsValueTypeOwner || field.StorageKind != JitFieldStorageKind.Int32)
            throw new ArgumentException($"Expected a class Int32 JitField for '{templateName}'.", nameof(field));
        _members[templateName] = new MemberBinding(MemberKind.Int32, field, null, default);
        return this;
    }

    public FluidModelSchema AddString(string templateName, JitField field)
    {
        if (field.IsValueTypeOwner || field.StorageKind != JitFieldStorageKind.ObjectRef)
            throw new ArgumentException($"Expected a class string JitField for '{templateName}'.", nameof(field));
        _members[templateName] = new MemberBinding(MemberKind.String, field, null, default);
        return this;
    }

    public FluidModelSchema AddObject(string templateName, JitField field, FluidModelSchema childSchema)
    {
        if (field.IsValueTypeOwner || field.StorageKind != JitFieldStorageKind.ObjectRef)
            throw new ArgumentException($"Expected a class ObjectRef JitField for '{templateName}'.", nameof(field));
        _members[templateName] = new MemberBinding(MemberKind.Object, field, childSchema, default);
        return this;
    }

    public FluidModelSchema AddArray<TElement>(string templateName, JitField field, FluidModelSchema elementSchema)
        where TElement : class
    {
        if (field.IsValueTypeOwner || field.StorageKind != JitFieldStorageKind.ObjectRef)
            throw new ArgumentException($"Expected a class array JitField for '{templateName}'.", nameof(field));
        _members[templateName] = new MemberBinding(MemberKind.Array, field, elementSchema, ClrObjectLayout.GetArrayLayout<TElement>());
        return this;
    }

    /// <summary>
    /// Registers a concrete runtime class variant for a polymorphic interface, base-class, or <see cref="object"/>
    /// template schema. Lowered to guarded devirtualization (<see cref="IrOp.ProfileTypeToken"/> + <see cref="IrOp.GuardTypeToken"/>)
    /// with zero reflection and Tier-1 monomorphic/bimorphic inline-cache hoisting.
    /// </summary>
    public FluidModelSchema AddPolymorphicVariant<TConcrete>(FluidModelSchema variantSchema)
        where TConcrete : class, new()
        => AddPolymorphicVariant((JitTypeToken)ClrObjectLayout.GetExactTypeToken<TConcrete>(), variantSchema);

    public FluidModelSchema AddPolymorphicVariant(JitTypeToken typeToken, FluidModelSchema variantSchema)
    {
        if (!typeToken.IsValid)
            throw new ArgumentException("Variant type token is invalid.", nameof(typeToken));
        _variants ??= new List<PolymorphicVariant>(4);
        _variants.Add(new PolymorphicVariant(typeToken, variantSchema));
        return this;
    }
}

/// <summary>
/// Phase 2 &amp; Phase 3 NativeAOT-compatible Fluid Liquid template compiler targeting MicroJit cooperative-GC
/// <see cref="IrType.ObjPtr"/> instructions directly — including zero-reflection guarded devirtualization
/// (<see cref="IrOp.GuardTypeToken"/>) and Tier-0/Tier-1 inline-cache specialization for heterogeneous interface/base-class arrays.
///
/// Reads .NET class properties, nested objects, managed <see cref="string"/> characters (4-char 64-bit bulk
/// <c>ObjSliceWindow</c> copies + inline native ASCII <c>upcase</c>/<c>downcase</c>), and <c>T[]</c> array loops
/// entirely inside native x64/ARM64 machine code with ZERO managed host callbacks and ZERO steady-state allocations.
/// </summary>
public static class FluidDirectObjectCompiler
{
    private static readonly TemplateContext s_literalEvalCtx = new();

    public sealed class CompiledDirectFluidTemplate<TModel> : IDisposable
        where TModel : class
    {
        public CompiledModule Module { get; }
        public CompiledFunction RenderFn { get; }

        internal CompiledDirectFluidTemplate(CompiledModule module, CompiledFunction renderFn)
        {
            Module = module;
            RenderFn = renderFn;
        }

        public string Render(TModel model, int initialCharCapacity = 4096)
        {
            char[] buf = new char[initialCharCapacity];
            int charsWritten = RenderToSpan(buf, model);
            return new string(buf, 0, charsWritten);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int RenderToSpan(Span<char> output, TModel model)
            => (int)RenderFn.InvokeWithCharsAndObject(output, model,
                options: new ExecutionOptions { Fuel = 10_000_000 });

        public ExecutionSession CreateSession()
            => RenderFn.CreateSession(new ExecutionOptions { Fuel = 10_000_000 });

        public void Dispose() => Module.Dispose();
    }

    public static CompiledDirectFluidTemplate<TModel> Compile<TModel>(
        IFluidTemplate template,
        FluidModelSchema rootSchema,
        JitBackendKind backend = JitBackendKind.NativeJit,
        TieringOptions? tiering = null)
        where TModel : class
    {
        if (template is not FluidTemplate fluidTemplate)
            throw new NotSupportedException($"Expected FluidTemplate, got {template.GetType().Name}.");

        var mb = new IrModuleBuilder();
        var bufOut = new BufferId(0);

        FuncId fnWriteI32 = EmitWriteI32Helper(mb, bufOut);
        FuncId fnWriteStr = EmitWriteDirectStringHelper(mb, bufOut);

        // render(model: ObjPtr) -> charsWritten: I32
        var fn = mb.DefineFunction("render_direct", IrType.I32, IrType.ObjPtr);
        var rootObj = fn.CheckNotNull(fn.ArgObj(0));
        var locPos = fn.DeclareLocalI32();
        fn.StoreLocal(locPos, fn.ConstI32(0));

        var ctx = new DirectLoweringContext(
            mb,
            fn,
            bufOut,
            locPos,
            fnWriteI32,
            fnWriteStr,
            rootObj,
            rootSchema,
            new Dictionary<string, LocalI32>(StringComparer.Ordinal),
            new Dictionary<string, (LocalObj ObjLocal, FluidModelSchema Schema)>(StringComparer.Ordinal));

        EmitStatements(ctx, fluidTemplate.Statements);
        fn.Return(fn.LoadLocal(locPos));

        var module = mb.Build(verify: true);
        var compiled = JitCompiler.Compile(module, new CompilationOptions
        {
            Backend = backend,
            Optimization = OptimizationLevel.O2,
            Tiering = tiering ?? TieringOptions.Disabled,
        });
        return new CompiledDirectFluidTemplate<TModel>(compiled, compiled.GetFunction("render_direct"));
    }

    private sealed record DirectLoweringContext(
        IrModuleBuilder ModuleBuilder,
        IrFunctionBuilder Fn,
        BufferId BufOut,
        LocalI32 LocPos,
        FuncId FnWriteI32,
        FuncId FnWriteStr,
        ValObj RootObj,
        FluidModelSchema RootSchema,
        Dictionary<string, LocalI32> IntVars,
        Dictionary<string, (LocalObj ObjLocal, FluidModelSchema Schema)> ObjVars);

    private static void EmitStatements(DirectLoweringContext ctx, IReadOnlyList<Statement> statements)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case TextSpanStatement textStmt:
                {
                    string text = textStmt.Text.ToString();
                    if (text.Length > 0)
                        EmitCopyLiteralText(ctx, text);
                    break;
                }

                case OutputStatement outStmt:
                    EmitOutputExpression(ctx, outStmt.Expression);
                    break;

                case AssignStatement assignStmt:
                {
                    var val = EmitIntExpr(ctx, assignStmt.Value);
                    if (!ctx.IntVars.TryGetValue(assignStmt.Identifier, out var loc))
                    {
                        loc = ctx.Fn.DeclareLocalI32();
                        ctx.IntVars[assignStmt.Identifier] = loc;
                    }
                    ctx.Fn.StoreLocal(loc, val);
                    break;
                }

                case IfStatement ifStmt:
                {
                    var fn = ctx.Fn;
                    var lblEnd = fn.DefineLabel();
                    var lblNext = fn.DefineLabel();

                    fn.BranchIfFalse(EmitBoolExpr(ctx, ifStmt.Condition), lblNext);
                    EmitStatements(ctx, ifStmt.Statements);
                    fn.Jump(lblEnd);
                    fn.MarkLabel(lblNext);

                    foreach (var elseIf in ifStmt.ElseIfs)
                    {
                        var lblAfterElseIf = fn.DefineLabel();
                        fn.BranchIfFalse(EmitBoolExpr(ctx, elseIf.Condition), lblAfterElseIf);
                        EmitStatements(ctx, elseIf.Statements);
                        fn.Jump(lblEnd);
                        fn.MarkLabel(lblAfterElseIf);
                    }

                    if (ifStmt.Else is not null)
                        EmitStatements(ctx, ifStmt.Else.Statements);

                    fn.MarkLabel(lblEnd);
                    break;
                }

                case ForStatement forStmt:
                    EmitForStatement(ctx, forStmt);
                    break;

                default:
                    throw new NotSupportedException($"Fluid statement {stmt.GetType().Name} is not supported in FluidDirectObjectCompiler.");
            }
        }
    }

    private static void EmitForStatement(DirectLoweringContext ctx, ForStatement forStmt)
    {
        var fn = ctx.Fn;

        if (forStmt.Source is RangeExpression range)
        {
            var startVal = EmitIntExpr(ctx, range.From);
            var endVal = EmitIntExpr(ctx, range.To);

            var locEnd = fn.DeclareLocalI32();
            fn.StoreLocal(locEnd, endVal);

            bool existed = ctx.IntVars.TryGetValue(forStmt.Identifier, out var prevLoc);
            var locIter = fn.DeclareLocalI32();
            fn.StoreLocal(locIter, startVal);
            ctx.IntVars[forStmt.Identifier] = locIter;

            fn.While(
                () => fn.LeS(fn.LoadLocal(locIter), fn.LoadLocal(locEnd)),
                () =>
                {
                    EmitStatements(ctx, forStmt.Statements);
                    fn.StoreLocal(locIter, fn.Add(fn.LoadLocal(locIter), fn.ConstI32(1)));
                },
                fuelPerIteration: 1);

            if (existed) ctx.IntVars[forStmt.Identifier] = prevLoc;
            else ctx.IntVars.Remove(forStmt.Identifier);
            return;
        }

        if (forStmt.Source is MemberExpression arrayMember)
        {
            var (arrRef, binding) = ResolveMember(ctx, arrayMember);
            if (binding.Kind != FluidModelSchema.MemberKind.Array || binding.ChildSchema is null)
                throw new NotSupportedException($"ForStatement source '{arrayMember}' is not a registered array field.");

            var lblSkip = fn.DefineLabel();
            fn.BranchIfTrue(fn.Eq(arrRef, fn.ConstNullObj()), lblSkip);

            var arrNonNull = fn.CheckNotNull(arrRef);
            var layout = binding.ArrayLayout;
            var lenVal = fn.ObjLoadI32(arrNonNull, layout.LengthOffset);
            var locIdx = fn.DeclareLocalI32();
            fn.StoreLocal(locIdx, fn.ConstI32(0));

            bool existed = ctx.ObjVars.TryGetValue(forStmt.Identifier, out var prevObj);
            var locElem = fn.DeclareLocalObj();
            ctx.ObjVars[forStmt.Identifier] = (locElem, binding.ChildSchema);

            fn.While(
                () => fn.LtS(fn.LoadLocal(locIdx), lenVal),
                () =>
                {
                    var idx = fn.LoadLocal(locIdx);
                    var win = fn.ObjSliceWindow(
                        arrNonNull,
                        idx,
                        sliceElementCount: 1,
                        layout.LengthOffset,
                        layout.DataOffset,
                        layout.ElementSize,
                        writable: false,
                        allowObjLoad: true);
                    var elemObj = fn.WindowLoadObj(win, 0);

                    if (binding.ChildSchema.IsPolymorphic && binding.ChildSchema.Variants is { Count: > 0 } variants)
                    {
                        var lblElemDone = fn.DefineLabel();
                        fn.BranchIfTrue(fn.Eq(elemObj, fn.ConstNullObj()), lblElemDone);
                        var elemNonNull = fn.CheckNotNull(elemObj);
                        // Store BEFORE ProfileTypeToken so GuardTypeToken immediately follows ProfileTypeToken
                        // and Tier-1 PGO monomorphic/bimorphic inline-cache arm hoisting triggers cleanly.
                        fn.StoreLocal(locElem, elemNonNull);
                        int siteId = ctx.ModuleBuilder.AllocateTypeProfileSite();
                        fn.ProfileTypeToken(elemNonNull, siteId);

                        for (int vi = 0; vi < variants.Count; vi++)
                        {
                            var variant = variants[vi];
                            var lblNextVariant = fn.DefineLabel();
                            fn.GuardTypeToken(elemNonNull, variant.TypeToken.TokenValue, lblNextVariant);
                            ctx.ObjVars[forStmt.Identifier] = (locElem, variant.Schema);
                            EmitStatements(ctx, forStmt.Statements);
                            fn.Jump(lblElemDone);
                            fn.MarkLabel(lblNextVariant);
                        }

                        fn.MarkLabel(lblElemDone);
                    }
                    else
                    {
                        fn.StoreLocal(locElem, elemObj);
                        EmitStatements(ctx, forStmt.Statements);
                    }

                    fn.StoreLocal(locIdx, fn.Add(idx, fn.ConstI32(1)));
                },
                fuelPerIteration: 1);

            if (existed) ctx.ObjVars[forStmt.Identifier] = prevObj;
            else ctx.ObjVars.Remove(forStmt.Identifier);

            fn.MarkLabel(lblSkip);
            return;
        }

        throw new NotSupportedException($"ForStatement source {forStmt.Source.GetType().Name} is not supported.");
    }

    private static void EmitCopyLiteralText(DirectLoweringContext ctx, string text)
    {
        var fn = ctx.Fn;
        var pos = fn.LoadLocal(ctx.LocPos);
        int byteLen = text.Length * 2;
        var win = fn.CheckBufWindow(ctx.BufOut, fn.Shl(pos, fn.ConstI32(1)), byteLen, writable: true);

        int i = 0;
        while (i + 4 <= text.Length)
        {
            long packed = (long)text[i]
                | ((long)text[i + 1] << 16)
                | ((long)text[i + 2] << 32)
                | ((long)text[i + 3] << 48);
            fn.WindowStoreI64(win, i * 2, fn.ConstI64(packed));
            i += 4;
        }
        while (i + 2 <= text.Length)
        {
            int packed = text[i] | (text[i + 1] << 16);
            fn.WindowStoreI32(win, i * 2, fn.ConstI32(packed));
            i += 2;
        }
        if (i < text.Length)
            fn.WindowStoreU16(win, i * 2, fn.ConstI32(text[i]));

        fn.StoreLocal(ctx.LocPos, fn.Add(pos, fn.ConstI32(text.Length)));
    }

    private static void EmitOutputExpression(DirectLoweringContext ctx, Expression expr)
    {
        if (expr is LiteralExpression lit && lit.Value is StringValue sv)
        {
            string s = sv.ToStringValue(s_literalEvalCtx);
            if (s.Length > 0) EmitCopyLiteralText(ctx, s);
            return;
        }

        if (TryEmitStringExpr(ctx, expr, out ValObj strObj, out int mode))
        {
            var newPos = ctx.Fn.CallLocalI32(
                ctx.FnWriteStr,
                ctx.Fn.LoadLocal(ctx.LocPos).AsValue(),
                strObj.AsValue(),
                ctx.Fn.ConstI32(mode).AsValue());
            ctx.Fn.StoreLocal(ctx.LocPos, newPos);
            return;
        }

        var intVal = EmitIntExpr(ctx, expr);
        var nextPos = ctx.Fn.CallLocalI32(
            ctx.FnWriteI32,
            ctx.Fn.LoadLocal(ctx.LocPos).AsValue(),
            intVal.AsValue());
        ctx.Fn.StoreLocal(ctx.LocPos, nextPos);
    }

    private static bool TryEmitStringExpr(DirectLoweringContext ctx, Expression expr, out ValObj strObj, out int mode)
    {
        if (expr is FilterExpression fe && fe.Name is "upcase" or "downcase")
        {
            if (TryEmitStringExpr(ctx, fe.Input, out strObj, out _))
            {
                mode = fe.Name == "upcase" ? 1 : 2;
                return true;
            }
        }

        if (expr is MemberExpression me && TryResolveMember(ctx, me, out var valObj, out var binding)
            && binding.Kind == FluidModelSchema.MemberKind.String)
        {
            strObj = valObj;
            mode = 0;
            return true;
        }

        strObj = default;
        mode = 0;
        return false;
    }

    private static ValI32 EmitIntExpr(DirectLoweringContext ctx, Expression expr)
    {
        var fn = ctx.Fn;
        switch (expr)
        {
            case LiteralExpression lit:
                return fn.ConstI32((int)lit.Value.ToNumberValue(s_literalEvalCtx));

            case MemberExpression me:
            {
                if (me.Segments.Count == 1 && me.Segments[0] is IdentifierSegment idSeg
                    && ctx.IntVars.TryGetValue(idSeg.Identifier, out var loc))
                {
                    return fn.LoadLocal(loc);
                }

                var (ownerNonNull, binding) = ResolveOwnerAndBinding(ctx, me);
                if (binding.Kind != FluidModelSchema.MemberKind.Int32)
                    throw new NotSupportedException($"Member '{me}' is not an Int32 field.");
                return fn.ObjLoadI32(ownerNonNull, binding.Field.ByteOffset);
            }

            case FilterExpression fe:
            {
                var input = EmitIntExpr(ctx, fe.Input);
                var arg = fe.Parameters.Count > 0 ? EmitIntExpr(ctx, fe.Parameters[0].Expression) : fn.ConstI32(0);
                return fe.Name switch
                {
                    "plus" => fn.Add(input, arg),
                    "minus" => fn.Sub(input, arg),
                    "times" => fn.Mul(input, arg),
                    "divided_by" => fn.DivS(input, arg),
                    "modulo" => fn.RemS(input, arg),
                    _ => throw new NotSupportedException($"Filter '{fe.Name}' is not supported on integers."),
                };
            }

            default:
                throw new NotSupportedException($"Fluid expression {expr.GetType().Name} is not supported.");
        }
    }

    private static (ValObj Value, FluidModelSchema.MemberBinding Binding) ResolveMember(DirectLoweringContext ctx, MemberExpression me)
    {
        if (!TryResolveMember(ctx, me, out var val, out var binding))
            throw new KeyNotFoundException($"Unknown template member '{me}'.");
        return (val, binding);
    }

    private static bool TryResolveMember(
        DirectLoweringContext ctx,
        MemberExpression me,
        out ValObj loadedObj,
        out FluidModelSchema.MemberBinding binding)
    {
        if (!TryResolveOwnerAndBinding(ctx, me, out var ownerNonNull, out binding))
        {
            loadedObj = default;
            return false;
        }
        if (binding.Kind is FluidModelSchema.MemberKind.String or FluidModelSchema.MemberKind.Object or FluidModelSchema.MemberKind.Array)
        {
            loadedObj = ctx.Fn.ObjLoadObj(ownerNonNull, binding.Field.ByteOffset);
            return true;
        }
        loadedObj = default;
        return false;
    }

    private static (ValObj OwnerNonNull, FluidModelSchema.MemberBinding Binding) ResolveOwnerAndBinding(DirectLoweringContext ctx, MemberExpression me)
    {
        if (!TryResolveOwnerAndBinding(ctx, me, out var ownerNonNull, out var binding))
            throw new KeyNotFoundException($"Unknown template member '{me}'.");
        return (ownerNonNull, binding);
    }

    private static bool TryResolveOwnerAndBinding(
        DirectLoweringContext ctx,
        MemberExpression me,
        out ValObj ownerNonNull,
        out FluidModelSchema.MemberBinding binding)
    {
        ownerNonNull = default;
        binding = default;
        if (me.Segments.Count == 0 || me.Segments[0] is not IdentifierSegment firstSeg)
            return false;

        ValObj curObj;
        FluidModelSchema curSchema;
        int startIdx;

        if (ctx.ObjVars.TryGetValue(firstSeg.Identifier, out var scoped))
        {
            if (me.Segments.Count < 2)
                return false;
            curObj = ctx.Fn.CheckNotNull(ctx.Fn.LoadLocal(scoped.ObjLocal));
            curSchema = scoped.Schema;
            startIdx = 1;
        }
        else
        {
            curObj = ctx.RootObj;
            curSchema = ctx.RootSchema;
            startIdx = 0;
        }

        for (int i = startIdx; i < me.Segments.Count; i++)
        {
            if (me.Segments[i] is not IdentifierSegment seg)
                return false;
            if (!curSchema.TryGetMember(seg.Identifier, out var member))
                return false;

            if (i == me.Segments.Count - 1)
            {
                ownerNonNull = curObj;
                binding = member;
                return true;
            }

            if (member.Kind != FluidModelSchema.MemberKind.Object || member.ChildSchema is null)
                return false;
            curObj = ctx.Fn.CheckNotNull(ctx.Fn.ObjLoadObj(curObj, member.Field.ByteOffset));
            curSchema = member.ChildSchema;
        }

        return false;
    }

    private static ValI32 EmitBoolExpr(DirectLoweringContext ctx, Expression expr)
    {
        var fn = ctx.Fn;
        return expr switch
        {
            EqualBinaryExpression eq => fn.Eq(EmitIntExpr(ctx, eq.Left), EmitIntExpr(ctx, eq.Right)),
            NotEqualBinaryExpression ne => fn.Ne(EmitIntExpr(ctx, ne.Left), EmitIntExpr(ctx, ne.Right)),
            LowerThanBinaryExpression lt => lt.Strict
                ? fn.LtS(EmitIntExpr(ctx, lt.Left), EmitIntExpr(ctx, lt.Right))
                : fn.LeS(EmitIntExpr(ctx, lt.Left), EmitIntExpr(ctx, lt.Right)),
            GreaterThanBinaryExpression gt => gt.Strict
                ? fn.GtS(EmitIntExpr(ctx, gt.Left), EmitIntExpr(ctx, gt.Right))
                : fn.GeS(EmitIntExpr(ctx, gt.Left), EmitIntExpr(ctx, gt.Right)),
            AndBinaryExpression and => EmitShortCircuitAnd(ctx, and.Left, and.Right),
            OrBinaryExpression or => EmitShortCircuitOr(ctx, or.Left, or.Right),
            _ => fn.Ne(EmitIntExpr(ctx, expr), fn.ConstI32(0)),
        };
    }

    private static ValI32 EmitShortCircuitAnd(DirectLoweringContext ctx, Expression left, Expression right)
    {
        var fn = ctx.Fn;
        var res = fn.DeclareLocalI32();
        fn.IfElse(
            EmitBoolExpr(ctx, left),
            () => fn.StoreLocal(res, EmitBoolExpr(ctx, right)),
            () => fn.StoreLocal(res, fn.ConstI32(0)));
        return fn.LoadLocal(res);
    }

    private static ValI32 EmitShortCircuitOr(DirectLoweringContext ctx, Expression left, Expression right)
    {
        var fn = ctx.Fn;
        var res = fn.DeclareLocalI32();
        fn.IfElse(
            EmitBoolExpr(ctx, left),
            () => fn.StoreLocal(res, fn.ConstI32(1)),
            () => fn.StoreLocal(res, EmitBoolExpr(ctx, right)));
        return fn.LoadLocal(res);
    }

    private static FuncId EmitWriteI32Helper(IrModuleBuilder mb, BufferId bufOut)
    {
        var fn = mb.DefineFunction("write_i32_direct", IrType.I32, IrType.I32, IrType.I32);
        var locPos = fn.DeclareLocalI32();
        var locVal = fn.DeclareLocalI32();
        var locStart = fn.DeclareLocalI32();
        var locEnd = fn.DeclareLocalI32();

        fn.StoreLocal(locPos, fn.ArgI32(0));
        fn.StoreLocal(locVal, fn.ArgI32(1));

        var lblNonZero = fn.DefineLabel();
        fn.BranchIfTrue(fn.Ne(fn.LoadLocal(locVal), fn.ConstI32(0)), lblNonZero);
        var p0 = fn.LoadLocal(locPos);
        fn.BufStoreU16(bufOut, fn.Shl(p0, fn.ConstI32(1)), fn.ConstI32('0'));
        fn.Return(fn.Add(p0, fn.ConstI32(1)));

        fn.MarkLabel(lblNonZero);
        fn.If(fn.LtS(fn.LoadLocal(locVal), fn.ConstI32(0)), () =>
        {
            var pn = fn.LoadLocal(locPos);
            fn.BufStoreU16(bufOut, fn.Shl(pn, fn.ConstI32(1)), fn.ConstI32('-'));
            fn.StoreLocal(locPos, fn.Add(pn, fn.ConstI32(1)));
            fn.StoreLocal(locVal, fn.Neg(fn.LoadLocal(locVal)));
        });

        fn.StoreLocal(locStart, fn.LoadLocal(locPos));
        fn.While(
            () => fn.GtS(fn.LoadLocal(locVal), fn.ConstI32(0)),
            () =>
            {
                var v = fn.LoadLocal(locVal);
                var q = fn.DivS(v, fn.ConstI32(10));
                var digit = fn.Sub(v, fn.Mul(q, fn.ConstI32(10)));
                var p = fn.LoadLocal(locPos);
                fn.BufStoreU16(bufOut, fn.Shl(p, fn.ConstI32(1)), fn.Add(digit, fn.ConstI32('0')));
                fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                fn.StoreLocal(locVal, q);
            },
            fuelPerIteration: 0);

        fn.StoreLocal(locEnd, fn.Sub(fn.LoadLocal(locPos), fn.ConstI32(1)));
        fn.While(
            () => fn.LtS(fn.LoadLocal(locStart), fn.LoadLocal(locEnd)),
            () =>
            {
                var lo = fn.LoadLocal(locStart);
                var hi = fn.LoadLocal(locEnd);
                var cLo = fn.BufLoadU16(bufOut, fn.Shl(lo, fn.ConstI32(1)));
                var cHi = fn.BufLoadU16(bufOut, fn.Shl(hi, fn.ConstI32(1)));
                fn.BufStoreU16(bufOut, fn.Shl(lo, fn.ConstI32(1)), cHi);
                fn.BufStoreU16(bufOut, fn.Shl(hi, fn.ConstI32(1)), cLo);
                fn.StoreLocal(locStart, fn.Add(lo, fn.ConstI32(1)));
                fn.StoreLocal(locEnd, fn.Sub(hi, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.LoadLocal(locPos));
        return fn.FuncId;
    }

    /// <summary>
    /// Pure cooperative-GC native UTF-16 string writer: copies 4 UTF-16 chars at once via
    /// <c>ObjSliceWindow</c> + <c>WindowLoadI64</c> -&gt; <c>WindowStoreI64</c> for raw strings,
    /// and transforms ASCII <c>upcase</c>/<c>downcase</c> directly in registers with zero host calls!
    /// </summary>
    private static FuncId EmitWriteDirectStringHelper(IrModuleBuilder mb, BufferId bufOut)
    {
        int strLenOff = ClrObjectLayout.StringLengthOffset;
        int strDataOff = ClrObjectLayout.StringFirstCharOffset;

        var fn = mb.DefineFunction("write_str_direct", IrType.I32, IrType.I32, IrType.ObjPtr, IrType.I32);
        var argPos = fn.ArgI32(0);
        var argStr = fn.ArgObj(1);
        var argMode = fn.ArgI32(2); // 0=raw, 1=upcase, 2=downcase

        var lblNotNull = fn.DefineLabel();
        fn.BranchIfFalse(fn.Eq(argStr, fn.ConstNullObj()), lblNotNull);
        fn.Return(argPos);

        fn.MarkLabel(lblNotNull);
        var strNonNull = fn.CheckNotNull(argStr);
        var lenVal = fn.ObjLoadI32(strNonNull, strLenOff);
        var locPos = fn.DeclareLocalI32();
        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locPos, argPos);
        fn.StoreLocal(locIdx, fn.ConstI32(0));

        // Mode 0 (raw): bulk copy 4 UTF-16 chars (8 bytes) per iteration via ObjSliceWindow + CheckBufWindow
        fn.IfElse(
            fn.Eq(argMode, fn.ConstI32(0)),
            () =>
            {
                fn.While(
                    () => fn.LeS(fn.Add(fn.LoadLocal(locIdx), fn.ConstI32(4)), lenVal),
                    () =>
                    {
                        var i = fn.LoadLocal(locIdx);
                        var p = fn.LoadLocal(locPos);
                        var srcWin = fn.ObjSliceWindow(strNonNull, i, sliceElementCount: 4, strLenOff, strDataOff, sizeof(char));
                        var dstWin = fn.CheckBufWindow(bufOut, fn.Shl(p, fn.ConstI32(1)), 8, writable: true);
                        fn.WindowStoreI64(dstWin, 0, fn.WindowLoadI64(srcWin, 0));
                        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(4)));
                        fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(4)));
                    },
                    fuelPerIteration: 0);

                fn.While(
                    () => fn.LtS(fn.LoadLocal(locIdx), lenVal),
                    () =>
                    {
                        var i = fn.LoadLocal(locIdx);
                        var p = fn.LoadLocal(locPos);
                        var srcWin = fn.ObjSliceWindow(strNonNull, i, sliceElementCount: 1, strLenOff, strDataOff, sizeof(char));
                        fn.BufStoreU16(bufOut, fn.Shl(p, fn.ConstI32(1)), fn.WindowLoadU16(srcWin, 0));
                        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                        fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
                    },
                    fuelPerIteration: 0);
            },
            () =>
            {
                // Mode 1 (upcase) or Mode 2 (downcase): pure native UTF-16 char loop
                var isUpcase = fn.Eq(argMode, fn.ConstI32(1));
                var loBound = fn.Select(isUpcase, fn.ConstI32('a'), fn.ConstI32('A'));
                var hiBound = fn.Select(isUpcase, fn.ConstI32('z'), fn.ConstI32('Z'));
                var delta = fn.Select(isUpcase, fn.ConstI32(-32), fn.ConstI32(32));

                fn.While(
                    () => fn.LtS(fn.LoadLocal(locIdx), lenVal),
                    () =>
                    {
                        var i = fn.LoadLocal(locIdx);
                        var p = fn.LoadLocal(locPos);
                        var srcWin = fn.ObjSliceWindow(strNonNull, i, sliceElementCount: 1, strLenOff, strDataOff, sizeof(char));
                        var ch = fn.WindowLoadU16(srcWin, 0);
                        var inRange = fn.And(fn.GeS(ch, loBound), fn.LeS(ch, hiBound));
                        var mapped = fn.Select(inRange, fn.Add(ch, delta), ch);
                        fn.BufStoreU16(bufOut, fn.Shl(p, fn.ConstI32(1)), mapped);
                        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                        fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
                    },
                    fuelPerIteration: 0);
            });

        fn.Return(fn.LoadLocal(locPos));
        return fn.FuncId;
    }
}
