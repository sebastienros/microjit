using System.Diagnostics;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public class GuardedDevirtualizationTests
{
    // =========================================================================
    // Test Domain Model (distinct field layouts so devirtualization must use exact offsets)
    // =========================================================================

    private interface IShape
    {
        double Area();
    }

    private sealed class Circle : IShape
    {
        public double Radius;
        public double Area() => Math.PI * Radius * Radius;
    }

    private sealed class Rectangle : IShape
    {
        public int Tag = 1;
        public double Width;
        public double Height;
        public double Area() => Width * Height;
    }

    private sealed class Triangle : IShape
    {
        public long Id = 2;
        public double Base;
        public float Padding = 0.5f;
        public double Height;
        public double Area() => 0.5 * Base * Height;
    }

    private sealed class Trapezoid : IShape
    {
        public string Label = string.Empty;
        public double Top;
        public double Bottom;
        public double Height;
        public double Area() => 0.5 * (Top + Bottom) * Height;
    }

    private sealed class Rhombus : IShape
    {
        public byte Flags = 3;
        public double DiagA;
        public double DiagB;
        public double Area() => 0.5 * DiagA * DiagB;
    }

    private sealed class Ellipse : IShape
    {
        public int ExtraA = 4;
        public int ExtraB = 5;
        public double SemiMajor;
        public double SemiMinor;
        public double Area() => Math.PI * SemiMajor * SemiMinor;
    }

    private sealed class UnmatchedShape : IShape
    {
        public double FallbackVal;
        public double Area() => FallbackVal;
    }

    private class BaseEntity
    {
        public int BaseId;
    }

    private class DerivedEntity : BaseEntity
    {
        public int DerivedCode;
    }

    private sealed class SiblingEntity : BaseEntity
    {
        public int SiblingCode;
    }

    private sealed class GenericBox<T>
    {
        public T? Value = default;
    }

    private static readonly JitField<Circle, double> FCircleR = JitField.Class((Circle c) => ref c.Radius, "Radius");
    private static readonly JitField<Rectangle, double> FRectW = JitField.Class((Rectangle r) => ref r.Width, "Width");
    private static readonly JitField<Rectangle, double> FRectH = JitField.Class((Rectangle r) => ref r.Height, "Height");
    private static readonly JitField<Triangle, double> FTriB = JitField.Class((Triangle t) => ref t.Base, "Base");
    private static readonly JitField<Triangle, double> FTriH = JitField.Class((Triangle t) => ref t.Height, "Height");
    private static readonly JitField<Trapezoid, double> FTrapTop = JitField.Class((Trapezoid t) => ref t.Top, "Top");
    private static readonly JitField<Trapezoid, double> FTrapBot = JitField.Class((Trapezoid t) => ref t.Bottom, "Bottom");
    private static readonly JitField<Trapezoid, double> FTrapH = JitField.Class((Trapezoid t) => ref t.Height, "Height");
    private static readonly JitField<Trapezoid, string> FTrapLabel = JitField.Class((Trapezoid t) => ref t.Label, "Label");
    private static readonly JitField<Rhombus, double> FRhomA = JitField.Class((Rhombus r) => ref r.DiagA, "DiagA");
    private static readonly JitField<Rhombus, double> FRhomB = JitField.Class((Rhombus r) => ref r.DiagB, "DiagB");
    private static readonly JitField<Ellipse, double> FEllA = JitField.Class((Ellipse e) => ref e.SemiMajor, "SemiMajor");
    private static readonly JitField<Ellipse, double> FEllB = JitField.Class((Ellipse e) => ref e.SemiMinor, "SemiMinor");
    private static readonly JitField<BaseEntity, int> FBaseId = JitField.Class((BaseEntity e) => ref e.BaseId, "BaseId");
    private static readonly JitField<DerivedEntity, int> FDerivedCode = JitField.Class((DerivedEntity e) => ref e.DerivedCode, "DerivedCode");
    private static readonly JitField<SiblingEntity, int> FSiblingCode = JitField.Class((SiblingEntity e) => ref e.SiblingCode, "SiblingCode");

    public static IEnumerable<object[]> AllOptLevelsAndBackends()
    {
        foreach (var opt in new[]
        {
            OptimizationLevel.O0,
            OptimizationLevel.O1,
            OptimizationLevel.O2,
            OptimizationLevel.O3,
            OptimizationLevel.Os,
            OptimizationLevel.Oz,
        })
        {
            yield return [opt, JitBackendKind.NativeJit];
            yield return [opt, JitBackendKind.Interpreter];
        }
    }

    // =========================================================================
    // 1. Runtime MethodTable* / Exact Type Token Probing
    // =========================================================================

    [Fact]
    public void ClrObjectLayout_TypeTokenProbe_DiscoversExactRuntimeTokens()
    {
        Assert.True(ClrObjectLayout.IsTypeTokenSupported);
        Assert.Equal(0, ClrObjectLayout.TypeTokenOffset);
        Assert.True(ClrObjectLayout.StringTypeToken.IsValid);

        var tCircle = JitTypeToken.For<Circle>();
        var tRect = JitTypeToken.For<Rectangle>();
        var tBase = JitTypeToken.For<BaseEntity>();
        var tDerived = JitTypeToken.For<DerivedEntity>();
        var tSibling = JitTypeToken.For<SiblingEntity>();
        var tStr = JitTypeToken.String;

        Assert.True(tCircle.IsValid);
        Assert.Equal(typeof(Circle), tCircle.ClrType);
        Assert.Equal(ClrObjectLayout.StringTypeToken.RawToken, tStr.RawToken);

        // Distinctness across unrelated classes, inheritance hierarchies, closed generics, and arrays
        var distinct = new HashSet<nint>
        {
            tCircle.RawToken,
            tRect.RawToken,
            tBase.RawToken,
            tDerived.RawToken,
            tSibling.RawToken,
            tStr.RawToken,
            JitTypeToken.For<GenericBox<int>>().RawToken,
            JitTypeToken.For<GenericBox<string>>().RawToken,
            JitTypeToken.For<GenericBox<double>>().RawToken,
            JitTypeToken.ForArray<int>().RawToken,
            JitTypeToken.ForArray<double>().RawToken,
            JitTypeToken.ForArray<string>().RawToken,
            JitTypeToken.ForArray<BaseEntity>().RawToken,
            JitTypeToken.ForArray<DerivedEntity>().RawToken,
            JitTypeToken.ForArray<IShape>().RawToken,
        };
        Assert.Equal(15, distinct.Count);

        // Instance inspection & reverse lookup
        var circle = new Circle { Radius = 3.0 };
        Assert.Equal(tCircle.RawToken, ClrObjectLayout.GetRuntimeTypeToken(circle));
        Assert.Throws<ArgumentNullException>(() => ClrObjectLayout.GetRuntimeTypeToken(null!));
        Assert.Equal((JitTypeToken)tCircle, JitTypeToken.FromInstance(circle));
        Assert.True(ClrObjectLayout.TryGetClrType(tCircle.RawToken, out var resolved));
        Assert.Equal(typeof(Circle), resolved);

        // Value equality, GetHashCode, ToString
        JitTypeToken untyped = tCircle;
        Assert.Equal(untyped, JitTypeToken.For(circle));
        Assert.Equal(untyped.GetHashCode(), JitTypeToken.For(circle).GetHashCode());
        Assert.NotEqual(untyped, (JitTypeToken)tRect);
        Assert.Contains("Circle", tCircle.ToString(), StringComparison.Ordinal);

        // For<T>(sample) must reject derived instance masquerading as base type & null
        Assert.Throws<ArgumentNullException>(() => JitTypeToken.For<Circle>(null!));
        Assert.Throws<ArgumentException>(() => JitTypeToken.For<BaseEntity>(new DerivedEntity()));
        Assert.Throws<ArgumentNullException>(() => JitTypeToken.FromInstance(null!));
    }

    // =========================================================================
    // 2. Direct IR & High-Level Expression GDV APIs (All Opt Levels x Backends)
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllOptLevelsAndBackends))]
    public void Expressions_IsExactType_CheckExactType_GuardType_TypeDispatch_Matrix(
        OptimizationLevel opt,
        JitBackendKind backend)
    {
        var opts = new JitCompileOptions { Backend = backend, Optimization = opt };

        // A. IsExactType<T> (including null -> false, base vs derived exactness)
        {
            var p = JitExpression.Parameter<BaseEntity?>("e");
            var isBase = JitExpression.Func<BaseEntity?, bool>(JitExpression.IsExactType<BaseEntity>(p), p, "is_base");
            var isDerived = JitExpression.Func<BaseEntity?, bool>(JitExpression.IsExactType<DerivedEntity>(p), p, "is_derived");

            using var cBase = isBase.Compile(opts);
            using var cDerived = isDerived.Compile(opts);

            Assert.False(cBase.Delegate(null));
            Assert.True(cBase.Delegate(new BaseEntity()));
            Assert.False(cBase.Delegate(new DerivedEntity()));
            Assert.False(cBase.Delegate(new SiblingEntity()));

            Assert.False(cDerived.Delegate(null));
            Assert.False(cDerived.Delegate(new BaseEntity()));
            Assert.True(cDerived.Delegate(new DerivedEntity()));
            Assert.False(cDerived.Delegate(new SiblingEntity()));
        }

        // B. CheckExactType<T> (returns typed ref on hit; traps TypeMismatch / NullReference on miss)
        {
            var p = JitExpression.Parameter<BaseEntity?>("e");
            var checkedDerived = JitExpression.CheckExactType<DerivedEntity>(p);
            var expr = JitExpression.Func<BaseEntity?, int>(
                JitExpression.Field(checkedDerived, FDerivedCode) + JitExpression.Field(checkedDerived, FBaseId),
                p, "check_derived");

            using var compiled = expr.Compile(opts);
            Assert.Equal(42, compiled.Delegate(new DerivedEntity { BaseId = 10, DerivedCode = 32 }));

            var typeTrap = Assert.Throws<JitTrapException>(() => compiled.Delegate(new BaseEntity { BaseId = 10 }));
            Assert.Equal(TrapKind.TypeMismatch, typeTrap.Trap);

            var sibTrap = Assert.Throws<JitTrapException>(() => compiled.Delegate(new SiblingEntity { BaseId = 10 }));
            Assert.Equal(TrapKind.TypeMismatch, sibTrap.Trap);

            var nullTrap = Assert.Throws<JitTrapException>(() => compiled.Delegate(null));
            Assert.Equal(TrapKind.NullReference, nullTrap.Trap);
        }

        // C. GuardType<T> (value-returning and void-statement, plus null -> fallback)
        {
            var p = JitExpression.Parameter<IShape?>("s");
            var expr = JitExpression.Func<IShape?, double>(
                JitExpression.GuardType<Rectangle>(
                    p,
                    r => JitExpression.Field(r, FRectW) * JitExpression.Field(r, FRectH),
                    JitExpression.Constant(-1.0)),
                p, "guard_rect");

            using var compiled = expr.Compile(opts);
            Assert.Equal(24.0, compiled.Delegate(new Rectangle { Width = 4.0, Height = 6.0 }), precision: 12);
            Assert.Equal(-1.0, compiled.Delegate(new Circle { Radius = 5.0 }), precision: 12);
            Assert.Equal(-1.0, compiled.Delegate(null), precision: 12);
        }

        // D. TypeDispatch (6-way polymorphic value dispatch + null & unmatched fallback)
        {
            var arr = JitExpression.Parameter<IShape?[]>("shapes");
            var acc = JitExpression.Variable<double>("acc");
            var expr = JitExpression.Func<IShape?[], double>(
                JitExpression.Block(
                    [acc],
                    JitExpression.ForEachArray<IShape?>(arr, s =>
                        JitExpression.AddAssign(
                            acc,
                            JitExpression.TypeDispatch(
                                s,
                                fallback: JitExpression.Constant(1000.0),
                                JitExpression.TypeCase<Circle>(c => JitExpression.Constant(Math.PI) * JitExpression.Field(c, FCircleR) * JitExpression.Field(c, FCircleR)),
                                JitExpression.TypeCase<Rectangle>(r => JitExpression.Field(r, FRectW) * JitExpression.Field(r, FRectH)),
                                JitExpression.TypeCase<Triangle>(t => 0.5 * JitExpression.Field(t, FTriB) * JitExpression.Field(t, FTriH)),
                                JitExpression.TypeCase<Trapezoid>(tr => 0.5 * (JitExpression.Field(tr, FTrapTop) + JitExpression.Field(tr, FTrapBot)) * JitExpression.Field(tr, FTrapH)),
                                JitExpression.TypeCase<Rhombus>(rh => 0.5 * JitExpression.Field(rh, FRhomA) * JitExpression.Field(rh, FRhomB)),
                                JitExpression.TypeCase<Ellipse>(el => JitExpression.Constant(Math.PI) * JitExpression.Field(el, FEllA) * JitExpression.Field(el, FEllB)))),
                        fuelPerIteration: 0),
                    acc),
                arr, "shape_dispatch");

            IShape?[] shapes =
            [
                new Circle { Radius = 2.0 },
                new Rectangle { Width = 3.0, Height = 5.0 },
                new Triangle { Base = 6.0, Height = 4.0 },
                new Trapezoid { Label = "tr", Top = 2.0, Bottom = 4.0, Height = 5.0 },
                new Rhombus { DiagA = 8.0, DiagB = 3.0 },
                new Ellipse { SemiMajor = 3.0, SemiMinor = 2.0 },
                new UnmatchedShape { FallbackVal = 999.0 },
                null,
            ];

            double expected = 0.0;
            foreach (var s in shapes)
                expected += s is null or UnmatchedShape ? 1000.0 : s.Area();

            using var compiled = expr.Compile(opts);
            Assert.Equal(expected, compiled.Delegate(shapes), precision: 10);
        }

        // E. Void-statement TypeDispatch & ObjPtr-returning TypeDispatch
        {
            var p = JitExpression.Parameter<BaseEntity?>("e");
            var res = JitExpression.Variable<int>("res");
            var voidDispatch = JitExpression.Func<BaseEntity?, int>(
                JitExpression.Block(
                    [res],
                    JitExpression.TypeDispatch(
                        p,
                        fallback: JitExpression.Assign(res, -99),
                        JitExpression.TypeCase<BaseEntity>(b => JitExpression.Assign(res, JitExpression.Field(b, FBaseId))),
                        JitExpression.TypeCase<DerivedEntity>(d => JitExpression.Assign(res, JitExpression.Field(d, FDerivedCode) * 10)),
                        JitExpression.TypeCase<SiblingEntity>(s => JitExpression.Assign(res, JitExpression.Field(s, FSiblingCode) * 100))),
                    res),
                p, "void_dispatch");

            using var cVoid = voidDispatch.Compile(opts);
            Assert.Equal(7, cVoid.Delegate(new BaseEntity { BaseId = 7 }));
            Assert.Equal(50, cVoid.Delegate(new DerivedEntity { BaseId = 7, DerivedCode = 5 }));
            Assert.Equal(300, cVoid.Delegate(new SiblingEntity { BaseId = 7, SiblingCode = 3 }));
            Assert.Equal(-99, cVoid.Delegate(null));

            var sp = JitExpression.Parameter<IShape?>("s");
            var labelExpr = JitExpression.Func<IShape?, string?>(
                JitExpression.TypeDispatch(
                    sp,
                    fallback: JitExpression.Null(),
                    JitExpression.TypeCase<Trapezoid>(t => JitExpression.Field(t, FTrapLabel))),
                sp, "objptr_dispatch");

            using var cLabel = labelExpr.Compile(opts);
            Assert.Equal("gold", cLabel.Delegate(new Trapezoid { Label = "gold" }));
            Assert.Null(cLabel.Delegate(new Circle { Radius = 1.0 }));
            Assert.Null(cLabel.Delegate(null));
        }
    }

    [Fact]
    public void GuardType_ReadOnlyTypedParameter_RejectsAssignment()
    {
        var p = JitExpression.Parameter<IShape>("s");
        var expr = JitExpression.Func<IShape, double>(
            JitExpression.GuardType<Circle>(
                p,
                c => JitExpression.Block(
                    JitExpression.Assign(c, JitExpression.Null()),
                    JitExpression.Field(c, FCircleR)),
                JitExpression.Constant(0.0)),
            p);

        Assert.Throws<InvalidOperationException>(() => expr.ToIrModule());
    }

    // =========================================================================
    // 3. GVN, Fusion, LICM & Optimizer White-Box Tests
    // =========================================================================

    [Fact]
    public void Optimizer_Gvn_FoldsDuplicateTypeGuardsAndContradictions()
    {
        long tokCircle = ClrObjectLayout.GetExactTypeToken<Circle>().TokenValue;
        long tokRect = ClrObjectLayout.GetExactTypeToken<Rectangle>().TokenValue;

        // 1. Duplicate CheckExactType + duplicate ObjLoadTypeToken + redundant GuardTypeToken collapse to 1 CheckExactType
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("gvn_dedup", IrType.I64, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var c1 = fn.CheckExactType(nn, tokCircle);
            var c2 = fn.CheckExactType(c1, tokCircle); // redundant
            var lblNever = fn.DefineLabel();
            fn.GuardTypeToken(c2, tokCircle, lblNever); // guaranteed match -> eliminated!
            var t1 = fn.ObjLoadTypeToken(c2);
            var t2 = fn.ObjLoadTypeToken(c1); // CSE'd with t1
            fn.Return(fn.Add(t1, t2));
            fn.MarkLabel(lblNever);
            fn.Return(fn.ConstI64(-1));

            var mod = mb.Build(verify: true);
            var opt = IrOptimizer.OptimizeModule(mod, OptimizationOptions.O2);
            var f = opt.Functions[0];

            int checkCount = f.Instructions.Count(i => i.Op == IrOp.CheckExactType);
            int guardCount = f.Instructions.Count(i => i.Op == IrOp.GuardTypeToken);
            int loadTokCount = f.Instructions.Count(i => i.Op == IrOp.ObjLoadTypeToken);

            Assert.Equal(1, checkCount);
            Assert.Equal(0, guardCount);
            Assert.True(loadTokCount <= 1, $"Expected <= 1 ObjLoadTypeToken after GVN/const-fold, got {loadTokCount}.\n{IrVerifier.Dump(opt)}");
        }

        // 2. Contradictory GuardTypeToken inside an already-guarded arm folds to unconditional Jump!
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("gvn_contradict_guard", IrType.I32, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var lblNotCircle = fn.DefineLabel();
            var lblNotRect = fn.DefineLabel();
            fn.GuardTypeToken(nn, tokCircle, lblNotCircle);
            fn.GuardTypeToken(nn, tokRect, lblNotRect); // impossible! must fold to Jump(lblNotRect)
            fn.Return(fn.ConstI32(999));
            fn.MarkLabel(lblNotRect);
            fn.Return(fn.ConstI32(7));
            fn.MarkLabel(lblNotCircle);
            fn.Return(fn.ConstI32(0));

            var mod = mb.Build(verify: true);
            var opt = IrOptimizer.OptimizeModule(mod, OptimizationOptions.O2);
            var f = opt.Functions[0];

            Assert.Equal(1, f.Instructions.Count(i => i.Op == IrOp.GuardTypeToken));
            Assert.DoesNotContain(f.Instructions, i => i.Op == IrOp.ConstI32 && i.Imm == 999);

            using var compiled = JitCompiler.Compile(mod, new CompilationOptions { Optimization = OptimizationLevel.O2 });
            var entry = compiled.GetFunction("gvn_contradict_guard");
            Assert.Equal(7, entry.InvokeI32WithObject(new Circle()));
            Assert.Equal(0, entry.InvokeI32WithObject(new Rectangle()));
        }

        // 3. Contradictory CheckExactType folds directly to Trap(TypeMismatch)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("gvn_contradict_check", IrType.I32, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var c1 = fn.CheckExactType(nn, tokCircle);
            _ = fn.CheckExactType(c1, tokRect); // impossible -> Trap(TypeMismatch)
            fn.Return(fn.ConstI32(1));

            var mod = mb.Build(verify: true);
            var opt = IrOptimizer.OptimizeModule(mod, OptimizationOptions.O2);
            var f = opt.Functions[0];
            Assert.Contains(f.Instructions, i => i.Op == IrOp.Trap && (TrapKind)i.Imm == TrapKind.TypeMismatch);
        }

        // 4. IsExactType<T> + Condition lowers directly to GuardTypeToken (eliminating inner CheckExactType via GVN!),
        //    AND raw IR EqI64(ObjLoadTypeToken, ConstI64) + BranchIfFalse fuses into GuardTypeToken at O2!
        {
            var p = JitExpression.Parameter<IShape?>("s");
            var expr = JitExpression.Func<IShape?, double>(
                JitExpression.Condition(
                    JitExpression.IsExactType<Circle>(p),
                    JitExpression.Field(JitExpression.CheckExactType<Circle>(p), FCircleR) * 2.0,
                    JitExpression.Constant(-1.0)),
                p, "fuse_is_exact");

            var ir = expr.ToIrModule();
            var opt = IrOptimizer.OptimizeModule(ir, OptimizationOptions.O2);
            Assert.Contains(opt.Functions[0].Instructions, i => i.Op == IrOp.GuardTypeToken);
            Assert.DoesNotContain(opt.Functions[0].Instructions, i => i.Op == IrOp.CheckExactType);

            using var compiled = expr.Compile(new JitCompileOptions { Optimization = OptimizationLevel.O2 });
            Assert.Equal(10.0, compiled.Delegate(new Circle { Radius = 5.0 }), precision: 12);
            Assert.Equal(-1.0, compiled.Delegate(new Rectangle()), precision: 12);
            Assert.Equal(-1.0, compiled.Delegate(null), precision: 12);

            // Raw IR fusion: EqI64(ObjLoadTypeToken(nn), ConstI64(tokCircle)) + BranchIfFalse -> GuardTypeToken
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("fuse_ir_tok_cmp", IrType.F64, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var lblElse = fn.DefineLabel();
            fn.BranchIfFalse(fn.Eq(fn.ObjLoadTypeToken(nn), fn.ConstI64(tokCircle)), lblElse);
            fn.Return(fn.ObjLoadF64(nn, FCircleR.ByteOffset));
            fn.MarkLabel(lblElse);
            fn.Return(fn.ConstF64(-1.0));
            var modFuse = mb.Build(verify: true);
            var optFuse = IrOptimizer.OptimizeModule(modFuse, OptimizationOptions.O2);
            Assert.Contains(optFuse.Functions[0].Instructions, i => i.Op == IrOp.GuardTypeToken);
            Assert.DoesNotContain(optFuse.Functions[0].Instructions, i => i.Op == IrOp.ObjLoadTypeToken);
        }

        // 5. LICM hoists loop-invariant ObjLoadTypeToken & CheckExactType out of hot loop
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("licm_tok", IrType.I64, IrType.ObjPtr, IrType.I32);
            var obj = fn.CheckNotNull(fn.ArgObj(0));
            var n = fn.ArgI32(1);
            var locI = fn.DeclareLocalI32();
            var locSum = fn.DeclareLocalI64();
            fn.StoreLocal(locI, fn.ConstI32(0));
            fn.StoreLocal(locSum, fn.ConstI64(0));

            var lblHdr = fn.DefineLabel();
            var lblDone = fn.DefineLabel();
            fn.MarkLabel(lblHdr);
            var iv = fn.LoadLocal(locI);
            fn.BranchIfTrue(fn.GeS(iv, n), lblDone);
            var checkedObj = fn.CheckExactType(obj, tokCircle);
            var tok = fn.ObjLoadTypeToken(checkedObj);
            fn.StoreLocal(locSum, fn.Add(fn.LoadLocal(locSum), tok));
            fn.StoreLocal(locI, fn.Add(iv, fn.ConstI32(1)));
            fn.Jump(lblHdr);
            fn.MarkLabel(lblDone);
            fn.Return(fn.LoadLocal(locSum));

            var mod = mb.Build(verify: true);
            var opt = IrOptimizer.OptimizeModule(mod, OptimizationOptions.O2);
            var f = opt.Functions[0];

            // Locate loop backedge jump and verify ObjLoadTypeToken is hoisted BEFORE the loop header label
            int backedgeIdx = -1;
            int loopHdrLabel = -1;
            for (int i = 0; i < f.Instructions.Length; i++)
            {
                if (f.Instructions[i].Op == IrOp.Jump)
                {
                    int targetLbl = f.Instructions[i].Src0;
                    int lblPos = Array.FindIndex(f.Instructions, x => x.Op == IrOp.Label && x.Src0 == targetLbl);
                    if (lblPos >= 0 && lblPos < i)
                    {
                        backedgeIdx = i;
                        loopHdrLabel = lblPos;
                        break;
                    }
                }
            }
            Assert.True(loopHdrLabel >= 0 && backedgeIdx > loopHdrLabel);
            for (int i = loopHdrLabel; i <= backedgeIdx; i++)
            {
                Assert.NotEqual(IrOp.ObjLoadTypeToken, f.Instructions[i].Op);
            }
        }
    }

    // =========================================================================
    // 4. Tiered Inline Cache Specialization & Bounded Deopt Lifecycle
    // =========================================================================

    private static JitLambdaExpression<Func<IShape[], double>> BuildSixWayShapeScanLambda()
    {
        var arr = JitExpression.Parameter<IShape[]>("shapes");
        var total = JitExpression.Variable<double>("total");
        // Ellipse is registered LAST (6th) so Tier-1 Monomorphic IC hoisting is unmistakably observable.
        return JitExpression.Func<IShape[], double>(
            JitExpression.Block(
                [total],
                JitExpression.ForEachArray<IShape>(arr, s =>
                    JitExpression.AddAssign(
                        total,
                        JitExpression.TypeDispatch(
                            s,
                            fallback: JitExpression.Constant(0.0),
                            JitExpression.TypeCase<Circle>(c => JitExpression.Constant(Math.PI) * JitExpression.Field(c, FCircleR) * JitExpression.Field(c, FCircleR)),
                            JitExpression.TypeCase<Rectangle>(r => JitExpression.Field(r, FRectW) * JitExpression.Field(r, FRectH)),
                            JitExpression.TypeCase<Triangle>(t => 0.5 * JitExpression.Field(t, FTriB) * JitExpression.Field(t, FTriH)),
                            JitExpression.TypeCase<Trapezoid>(tr => 0.5 * (JitExpression.Field(tr, FTrapTop) + JitExpression.Field(tr, FTrapBot)) * JitExpression.Field(tr, FTrapH)),
                            JitExpression.TypeCase<Rhombus>(rh => 0.5 * JitExpression.Field(rh, FRhomA) * JitExpression.Field(rh, FRhomB)),
                            JitExpression.TypeCase<Ellipse>(el => JitExpression.Constant(Math.PI) * JitExpression.Field(el, FEllA) * JitExpression.Field(el, FEllB)))),
                    fuelPerIteration: 0),
                total),
            arr, "six_way_shape_scan");
    }

    private static long[] ExtractGuardTokenOrder(IrFunction fn)
        => fn.Instructions.Where(i => i.Op == IrOp.GuardTypeToken).Select(i => i.Imm).ToArray();

    [Theory]
    [InlineData(ExecutionTier.O0)]
    [InlineData(ExecutionTier.Interpreter)]
    public void Tiering_MonomorphicIc_HoistsLastCaseFirst_AndStripsEntryProfiler(ExecutionTier initialTier)
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var lambda = BuildSixWayShapeScanLambda();
        var opts = new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            RetainIr = true,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = initialTier,
                LoopInitialTier = initialTier,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 5,
                BackgroundCompilation = false,
                DeoptMissThreshold = 16,
            },
        };

        IShape[] ellipses = Enumerable.Range(1, 8).Select(i => (IShape)new Ellipse { SemiMajor = i, SemiMinor = 2.0 }).ToArray();
        double expected = ellipses.Sum(s => s.Area());

        using var compiled = lambda.Compile(opts);
        Assert.Equal(1, compiled.TypeProfileSiteCount);

        for (int i = 0; i < 10; i++)
            Assert.Equal(expected, compiled.Delegate(ellipses), precision: 10);

        Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
        Assert.Equal(0, compiled.DeoptCount);

        var snap = compiled.GetTypeProfile(0);
        long tokEllipse = ClrObjectLayout.GetExactTypeToken<Ellipse>().TokenValue;
        Assert.Equal(TypeProfileState.Monomorphic, snap.State);
        Assert.Equal((nint)tokEllipse, snap.PrimaryToken);
        Assert.True(snap.PrimaryCount >= 40);

        var tier1Ir = compiled.Module.GetLatestTieredIr(0);
        Assert.NotNull(tier1Ir);

        // Ellipse (registered 6th/last) MUST now be the FIRST GuardTypeToken!
        long[] guardOrder = ExtractGuardTokenOrder(tier1Ir!);
        Assert.Equal(6, guardOrder.Length);
        Assert.Equal(tokEllipse, guardOrder[0]);

        // Tier-0 entry profiler (Src1 == 0) must be stripped; Tier-1 miss profiler (Src1 == 1) placed on cold path!
        Assert.DoesNotContain(tier1Ir!.Instructions, i => i.Op == IrOp.ProfileTypeToken && i.Src1 == 0);
        Assert.Contains(tier1Ir.Instructions, i => i.Op == IrOp.ProfileTypeToken && i.Src1 == 1);
    }

    [Fact]
    public async Task Tiering_BackgroundCompilation_SpecializesMonomorphicIc()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var lambda = BuildSixWayShapeScanLambda();
        var opts = new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            RetainIr = true,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.O0,
                LoopInitialTier = ExecutionTier.O0,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 4,
                BackgroundCompilation = true,
            },
        };

        IShape[] rhombuses = [new Rhombus { DiagA = 4, DiagB = 5 }, new Rhombus { DiagA = 6, DiagB = 3 }];
        double expected = rhombuses.Sum(s => s.Area());

        using var compiled = lambda.Compile(opts);
        for (int i = 0; i < 12; i++)
            Assert.Equal(expected, compiled.Delegate(rhombuses), precision: 10);

        await compiled.Module.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
        Assert.Equal(expected, compiled.Delegate(rhombuses), precision: 10);

        var snap = compiled.GetTypeProfile(0);
        long tokRhom = ClrObjectLayout.GetExactTypeToken<Rhombus>().TokenValue;
        Assert.Equal(TypeProfileState.Monomorphic, snap.State);
        Assert.Equal((nint)tokRhom, snap.PrimaryToken);

        var tier1Ir = compiled.Module.GetLatestTieredIr(0);
        Assert.NotNull(tier1Ir);
        Assert.Equal(tokRhom, ExtractGuardTokenOrder(tier1Ir!)[0]);
    }

    [Fact]
    public void Tiering_MonoToBimorphicToMegamorphic_BoundedDeoptLifecycle()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var lambda = BuildSixWayShapeScanLambda();
        var opts = new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            RetainIr = true,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.O0,
                LoopInitialTier = ExecutionTier.O0,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 4,
                BackgroundCompilation = false,
                DeoptMissThreshold = 6,
            },
        };

        IShape[] ellipses = Enumerable.Range(1, 6).Select(i => (IShape)new Ellipse { SemiMajor = i, SemiMinor = 1.5 }).ToArray();
        IShape[] trapezoids = Enumerable.Range(1, 6).Select(i => (IShape)new Trapezoid { Top = i, Bottom = i + 2, Height = 3.0 }).ToArray();
        IShape[] triangles = Enumerable.Range(1, 6).Select(i => (IShape)new Triangle { Base = i + 1, Height = 4.0 }).ToArray();
        IShape[] circles = Enumerable.Range(1, 6).Select(i => (IShape)new Circle { Radius = i }).ToArray();

        long tokEllipse = ClrObjectLayout.GetExactTypeToken<Ellipse>().TokenValue;
        long tokTrap = ClrObjectLayout.GetExactTypeToken<Trapezoid>().TokenValue;

        using var compiled = lambda.Compile(opts);

        // Phase 1: Monomorphic on Ellipse
        for (int i = 0; i < 8; i++)
            Assert.Equal(ellipses.Sum(s => s.Area()), compiled.Delegate(ellipses), precision: 10);

        Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
        Assert.Equal(0, compiled.DeoptCount);
        Assert.Equal(TypeProfileState.Monomorphic, compiled.GetTypeProfile(0).State);
        Assert.Equal(tokEllipse, ExtractGuardTokenOrder(compiled.Module.GetLatestTieredIr(0)!)[0]);

        // Phase 2: Shift to Trapezoid -> triggers Deopt #1 -> Bimorphic IC (Ellipse + Trapezoid as top 2 guards)
        for (int i = 0; i < 4; i++)
            Assert.Equal(trapezoids.Sum(s => s.Area()), compiled.Delegate(trapezoids), precision: 10);

        Assert.Equal(1, compiled.DeoptCount);
        Assert.Equal(TypeProfileState.Bimorphic, compiled.GetTypeProfile(0).State);
        var bimorphicGuards = ExtractGuardTokenOrder(compiled.Module.GetLatestTieredIr(0)!);
        Assert.Contains(tokEllipse, bimorphicGuards[..2]);
        Assert.Contains(tokTrap, bimorphicGuards[..2]);

        // Phase 3: Shift to Triangle -> triggers Deopt #2 -> Megamorphic (bounded at MaxDeoptsPerFunction == 2!)
        for (int i = 0; i < 4; i++)
            Assert.Equal(triangles.Sum(s => s.Area()), compiled.Delegate(triangles), precision: 10);

        Assert.Equal(2, compiled.DeoptCount);
        Assert.Equal(TypeProfileState.Megamorphic, compiled.GetTypeProfile(0).State);

        // Phase 4: Further misses on Circle MUST NOT trigger additional deopts (no deopt thrashing!)
        for (int i = 0; i < 20; i++)
            Assert.Equal(circles.Sum(s => s.Area()), compiled.Delegate(circles), precision: 10);

        Assert.Equal(2, compiled.DeoptCount);
        // After finalization, miss-tracking ProfileTypeToken is completely stripped from Tier-1 IR!
        var finalIr = compiled.Module.GetLatestTieredIr(0)!;
        Assert.DoesNotContain(finalIr.Instructions, i => i.Op == IrOp.ProfileTypeToken);
    }

    [Fact]
    public void Tiering_DeoptOptions_DisableDeopt_DisableIc_RetainIrFalse_AndSingleArmGuardType()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var lambda = BuildSixWayShapeScanLambda();
        IShape[] ellipses = [new Ellipse { SemiMajor = 2, SemiMinor = 3 }, new Ellipse { SemiMajor = 4, SemiMinor = 1 }];
        IShape[] circles = [new Circle { Radius = 2 }, new Circle { Radius = 3 }];

        // 1. DeoptMissThreshold = 0 disables deopt while preserving exact fallback
        {
            using var compiled = lambda.Compile(new JitCompileOptions
            {
                Backend = JitBackendKind.NativeJit,
                RetainIr = false,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    InitialTier = ExecutionTier.O0,
                    LoopInitialTier = ExecutionTier.O0,
                    TargetOptimization = OptimizationOptions.O2,
                    HotThreshold = 3,
                    BackgroundCompilation = false,
                    DeoptMissThreshold = 0,
                },
            });

            for (int i = 0; i < 6; i++)
                Assert.Equal(ellipses.Sum(s => s.Area()), compiled.Delegate(ellipses), precision: 10);
            Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
            // RetainIr == false and DeoptMissThreshold == 0 -> IR immediately reclaimed
            Assert.Null(compiled.Module.GetLatestTieredIr(0));

            for (int i = 0; i < 30; i++)
                Assert.Equal(circles.Sum(s => s.Area()), compiled.Delegate(circles), precision: 10);
            Assert.Equal(0, compiled.DeoptCount);
        }

        // 2. EnableInlineCacheSpecialization = false preserves original guard order and skips deopt
        {
            using var compiled = lambda.Compile(new JitCompileOptions
            {
                Backend = JitBackendKind.NativeJit,
                RetainIr = true,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    InitialTier = ExecutionTier.O0,
                    LoopInitialTier = ExecutionTier.O0,
                    TargetOptimization = OptimizationOptions.O2,
                    HotThreshold = 3,
                    BackgroundCompilation = false,
                    EnableInlineCacheSpecialization = false,
                },
            });

            for (int i = 0; i < 6; i++)
                Assert.Equal(ellipses.Sum(s => s.Area()), compiled.Delegate(ellipses), precision: 10);

            Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
            long tokCircle = ClrObjectLayout.GetExactTypeToken<Circle>().TokenValue;
            var ir = compiled.Module.GetLatestTieredIr(0)!;
            Assert.Equal(tokCircle, ExtractGuardTokenOrder(ir)[0]); // Circle stays first!
            Assert.DoesNotContain(ir.Instructions, i => i.Op == IrOp.ProfileTypeToken);
        }

        // 3. Single-arm TypeDispatch (hotIndices.Count == armCount == 1) missOnlyLabel deopt safety
        {
            var p = JitExpression.Parameter<IShape>("s");
            var singleGuard = JitExpression.Func<IShape, double>(
                JitExpression.TypeDispatch(
                    p,
                    fallback: JitExpression.Constant(-5.0),
                    JitExpression.TypeCase<Circle>(c => JitExpression.Field(c, FCircleR) * 2.0)),
                p, "single_guard_deopt");

            using var compiled = singleGuard.Compile(new JitCompileOptions
            {
                Backend = JitBackendKind.NativeJit,
                RetainIr = true,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    InitialTier = ExecutionTier.O0,
                    LoopInitialTier = ExecutionTier.O0,
                    TargetOptimization = OptimizationOptions.O2,
                    HotThreshold = 4,
                    BackgroundCompilation = false,
                    DeoptMissThreshold = 4,
                },
            });

            var c = new Circle { Radius = 7.0 };
            var r = new Rectangle { Width = 2.0, Height = 3.0 };

            for (int i = 0; i < 8; i++)
                Assert.Equal(14.0, compiled.Delegate(c), precision: 12);
            Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
            Assert.Equal(0, compiled.DeoptCount);

            // Fast-path hits must NEVER fall through into miss profiler!
            for (int i = 0; i < 20; i++)
                Assert.Equal(14.0, compiled.Delegate(c), precision: 12);
            Assert.Equal(0, compiled.DeoptCount);

            // Guard misses DO record via missOnlyLabel and trigger deopt cleanly
            for (int i = 0; i < 10; i++)
                Assert.Equal(-5.0, compiled.Delegate(r), precision: 12);
            Assert.True(compiled.DeoptCount >= 1);
            Assert.Equal(14.0, compiled.Delegate(c), precision: 12);
            Assert.Equal(-5.0, compiled.Delegate(r), precision: 12);
        }
    }

    [Fact]
    public async Task Tiering_ConcurrentMultiThreadedExecution_DuringTierUpAndDeopt()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var lambda = BuildSixWayShapeScanLambda();
        using var compiled = lambda.Compile(new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = new TieringOptions
            {
                Enabled = true,
                HotThreshold = 6,
                BackgroundCompilation = true,
                DeoptMissThreshold = 8,
            },
        });

        IShape[][] workloads =
        [
            Enumerable.Range(1, 16).Select(i => (IShape)new Ellipse { SemiMajor = i, SemiMinor = 1.25 }).ToArray(),
            Enumerable.Range(1, 16).Select(i => (IShape)new Rectangle { Width = i, Height = 2.5 }).ToArray(),
            Enumerable.Range(1, 16).Select(i => (IShape)new Triangle { Base = i, Height = 3.5 }).ToArray(),
            Enumerable.Range(1, 16).Select(i => (IShape)new Circle { Radius = i * 0.5 }).ToArray(),
        ];
        double[] expected = workloads.Select(w => w.Sum(s => s.Area())).ToArray();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task[] tasks = Enumerable.Range(0, 4).Select(tid => Task.Run(() =>
        {
            using var handle = compiled.CreateHandle();
            for (int iter = 0; iter < 150; iter++)
            {
                int w = (iter < 30) ? 0 : ((iter + tid) % workloads.Length);
                double actual = handle.InvokeF64WithObject(workloads[w]);
                Assert.Equal(expected[w], actual, precision: 9);
            }
        }, cts.Token)).ToArray();

        await Task.WhenAll(tasks);
        await compiled.Module.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
        Assert.InRange(compiled.DeoptCount, 0, 2);
    }

    // =========================================================================
    // 5. Concurrent Compacting GC Safety & Zero-Allocation Steady State
    // =========================================================================

    [Fact]
    public async Task CompactingGcStress_AndZeroSteadyStateAllocation_WithGdvInlineCache()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var lambda = BuildSixWayShapeScanLambda();
        using var compiled = lambda.Compile(new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = new TieringOptions
            {
                Enabled = true,
                HotThreshold = 4,
                BackgroundCompilation = false,
            },
        });

        IShape[] shapes = Enumerable.Range(1, 64).Select(i => (IShape)new Ellipse { SemiMajor = i, SemiMinor = 0.5 }).ToArray();
        double expected = shapes.Sum(s => s.Area());

        using var handle = compiled.CreateHandle();
        for (int i = 0; i < 16; i++)
            Assert.Equal(expected, handle.InvokeF64WithObject(shapes), precision: 9);

        Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);

        // Concurrent compacting GC stress while executing native GDV loop
        using var stopGc = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var gcTask = Task.Run(() =>
        {
            var noise = new List<byte[]>(64);
            while (!stopGc.IsCancellationRequested)
            {
                noise.Add(new byte[4096]);
                if (noise.Count >= 64)
                {
                    noise.Clear();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                }
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            for (int iter = 0; iter < 500; iter++)
                Assert.Equal(expected, handle.InvokeF64WithObject(shapes), precision: 9);
        }
        finally
        {
            stopGc.Cancel();
            await gcTask;
        }

        // Verify 0 B steady-state allocation on warm Tier-1 handle invocation
        long before = GC.GetAllocatedBytesForCurrentThread();
        double acc = 0.0;
        for (int i = 0; i < 200; i++)
            acc += handle.InvokeF64WithObject(shapes);
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(acc > 0.0);
        Assert.Equal(0L, after - before);
    }

    // =========================================================================
    // 6. Cross-Target Codegen Smoke (x64 SysV/Win64, ARM64, Wasm 2.0 + V8)
    // =========================================================================

    [Fact]
    public void CrossTargetCodegen_X64Arm64AndWasmEmitValidGdvModules()
    {
        var arr = JitExpression.Parameter<IShape[]>("shapes");
        var total = JitExpression.Variable<double>("total");
        var expr = JitExpression.Func<IShape[], double>(
            JitExpression.Block(
                [total],
                JitExpression.ForEachArray<IShape>(arr, s =>
                    JitExpression.Block(
                        JitExpression.IfThen(
                            JitExpression.IsExactType<Circle>(s),
                            JitExpression.AddAssign(total, JitExpression.Field(JitExpression.CheckExactType<Circle>(s), FCircleR))),
                        JitExpression.AddAssign(
                            total,
                            JitExpression.TypeDispatch(
                                s,
                                fallback: JitExpression.Constant(1.0),
                                JitExpression.TypeCase<Rectangle>(r => JitExpression.Field(r, FRectW) * JitExpression.Field(r, FRectH)),
                                JitExpression.TypeCase<Triangle>(t => 0.5 * JitExpression.Field(t, FTriB) * JitExpression.Field(t, FTriH))))),
                    fuelPerIteration: 0),
                total),
            arr, "cross_target_gdv");

        var ir = expr.ToIrModule();
        foreach (var opt in new[]
        {
            OptimizationOptions.O0,
            OptimizationOptions.O1,
            OptimizationOptions.O2,
            OptimizationOptions.O3,
            OptimizationOptions.Os,
            OptimizationOptions.Oz,
        })
        {
            byte[] x64SysV = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, optimization: opt);
            Assert.True(x64SysV.Length > 32);

            byte[] x64Win = JitCompiler.EmitX64MachineCode(ir, windowsAbi: true, optimization: opt);
            Assert.True(x64Win.Length > 32);

            byte[] arm64 = JitCompiler.EmitArm64MachineCode(ir, opt);
            Assert.True(arm64.Length > 32);
            Assert.Equal(0, arm64.Length % 4);
        }

        foreach (var opt in new[] { OptimizationOptions.O0, OptimizationOptions.O2, OptimizationOptions.Oz })
        {
            byte[] wasm = JitCompiler.EmitWasmModule(ir, opt);
            Assert.True(wasm.Length > 16);
            Assert.Equal((byte)0x00, wasm[0]);
            Assert.Equal((byte)'a', wasm[1]);
            Assert.Equal((byte)'s', wasm[2]);
            Assert.Equal((byte)'m', wasm[3]);
            AssertWasmModuleValidIfNodeAvailable(wasm);
        }
    }

    private static void AssertWasmModuleValidIfNodeAvailable(byte[] wasm)
    {
        try
        {
            var psi = new ProcessStartInfo("node", "-e \"const b = Buffer.from(process.argv[1], 'base64'); if (!WebAssembly.validate(b)) { console.error('WebAssembly.validate failed'); process.exit(1); }\" " + Convert.ToBase64String(wasm))
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return;
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10_000);
            Assert.True(proc.ExitCode == 0, $"Emitted WebAssembly module failed WebAssembly.validate: {stderr}");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Node.js unavailable; magic header check still ran.
        }
    }

    // =========================================================================
    // 7. IR Verifier Security & JitExpressionVisitor Coverage
    // =========================================================================

    [Fact]
    public void IrVerifier_RejectsInvalidGdvPatterns()
    {
        long validTok = ClrObjectLayout.GetExactTypeToken<Circle>().TokenValue;

        // 1. ObjLoadTypeToken without dominating CheckNotNull
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("no_nn_load_tok", IrType.I64, IrType.ObjPtr);
            fn.Return(fn.ObjLoadTypeToken(fn.ArgObj(0)));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 2. CheckExactType without dominating CheckNotNull
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("no_nn_check_type", IrType.ObjPtr, IrType.ObjPtr);
            fn.Return(fn.CheckExactType(fn.ArgObj(0), validTok));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 3. GuardTypeToken without dominating CheckNotNull
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("no_nn_guard_type", IrType.I32, IrType.ObjPtr);
            var lbl = fn.DefineLabel();
            fn.GuardTypeToken(fn.ArgObj(0), validTok, lbl);
            fn.Return(fn.ConstI32(1));
            fn.MarkLabel(lbl);
            fn.Return(fn.ConstI32(0));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 4. ProfileTypeToken without dominating CheckNotNull
        {
            var mb = new IrModuleBuilder();
            int site = mb.AllocateTypeProfileSite();
            var fn = mb.DefineFunction("no_nn_profile", IrType.I32, IrType.ObjPtr);
            fn.ProfileTypeToken(fn.ArgObj(0), site);
            fn.Return(fn.ConstI32(0));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 5. Zero or MegamorphicSentinel (-1) type tokens rejected by both IrFunctionBuilder and IrVerifier
        foreach (long badTok in new[] { 0L, -1L })
        {
            var mb1 = new IrModuleBuilder();
            var f1 = mb1.DefineFunction("bad_check_tok", IrType.ObjPtr, IrType.ObjPtr);
            var nn1 = f1.CheckNotNull(f1.ArgObj(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => f1.CheckExactType(nn1, badTok));
            f1.Return(f1.CheckExactType(nn1, validTok));
            var mod1 = mb1.Build(verify: false);
            int cIdx = Array.FindIndex(mod1.Functions[0].Instructions, i => i.Op == IrOp.CheckExactType);
            mod1.Functions[0].Instructions[cIdx] = mod1.Functions[0].Instructions[cIdx] with { Imm = badTok };
            Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(mod1));

            var mb2 = new IrModuleBuilder();
            var f2 = mb2.DefineFunction("bad_guard_tok", IrType.I32, IrType.ObjPtr);
            var nn2 = f2.CheckNotNull(f2.ArgObj(0));
            var lbl2 = f2.DefineLabel();
            Assert.Throws<ArgumentOutOfRangeException>(() => f2.GuardTypeToken(nn2, badTok, lbl2));
            f2.GuardTypeToken(nn2, validTok, lbl2);
            f2.Return(f2.ConstI32(1));
            f2.MarkLabel(lbl2);
            f2.Return(f2.ConstI32(0));
            var mod2 = mb2.Build(verify: false);
            int gIdx = Array.FindIndex(mod2.Functions[0].Instructions, i => i.Op == IrOp.GuardTypeToken);
            mod2.Functions[0].Instructions[gIdx] = mod2.Functions[0].Instructions[gIdx] with { Imm = badTok };
            Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(mod2));
        }

        // 6. ProfileTypeToken out-of-range siteId rejected
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("bad_site_id", IrType.I32, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            fn.ProfileTypeToken(nn, siteId: 0); // 0 sites allocated!
            fn.Return(fn.ConstI32(0));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 7. ProfileTypeToken invalid mode (Src1 not 0 or 1) rejected
        {
            var mb = new IrModuleBuilder();
            int site = mb.AllocateTypeProfileSite();
            var fn = mb.DefineFunction("bad_profile_mode", IrType.I32, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            fn.ProfileTypeToken(nn, site);
            fn.Return(fn.ConstI32(0));
            var mod = mb.Build(verify: false);
            var instrs = mod.Functions[0].Instructions;
            int idx = Array.FindIndex(instrs, i => i.Op == IrOp.ProfileTypeToken);
            instrs[idx] = instrs[idx] with { Src1 = 2 };
            Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(mod));
        }

        // 8. GuardTypeToken with invalid target label rejected
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("bad_guard_lbl", IrType.I32, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var lbl = fn.DefineLabel();
            fn.GuardTypeToken(nn, validTok, lbl);
            fn.Return(fn.ConstI32(1));
            fn.MarkLabel(lbl);
            fn.Return(fn.ConstI32(0));
            var mod = mb.Build(verify: false);
            var instrs = mod.Functions[0].Instructions;
            int idx = Array.FindIndex(instrs, i => i.Op == IrOp.GuardTypeToken);
            instrs[idx] = instrs[idx] with { Src1 = 99 };
            Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(mod));
        }

        // 9. Combining ObjPtr GDV ops with CallHelper in the same function rejected
        {
            var mb = new IrModuleBuilder();
            var h = mb.DeclareHelper(IrType.I32, IrType.I32);
            var fn = mb.DefineFunction("gdv_with_helper", IrType.I32, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            _ = fn.ObjLoadTypeToken(nn);
            fn.Return(fn.CallHelperI32(h, fn.ConstI32(1).AsValue()));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }
    }

    private sealed class IdentityVisitor : JitExpressionVisitor { }

    private sealed class AddOneToDoublesVisitor : JitExpressionVisitor
    {
        protected internal override JitExpression VisitConstant(JitConstantExpression node)
            => node.Type == JitType.Double
                ? JitExpression.Constant(node.DoubleValue + 1.0)
                : node;
    }

    [Fact]
    public void JitExpressionVisitor_PreservesIdentity_AndRewritesAllGdvNodes()
    {
        var p = JitExpression.Parameter<IShape>("s");
        var isExact = JitExpression.IsExactType<Circle>(p);
        var checkExact = JitExpression.CheckExactType<Circle>(p);
        var guard = JitExpression.GuardType<Circle>(p, c => JitExpression.Field(c, FCircleR) + 10.0, JitExpression.Constant(20.0));
        var dispatch = JitExpression.TypeDispatch(
            p,
            fallback: JitExpression.Constant(5.0),
            JitExpression.TypeCase<Circle>(c => JitExpression.Field(c, FCircleR) + 1.0),
            JitExpression.TypeCase<Rectangle>(r => JitExpression.Field(r, FRectW) + 2.0));

        var id = new IdentityVisitor();
        Assert.Same(isExact, id.Visit(isExact));
        Assert.Same(checkExact, id.Visit(checkExact));
        Assert.Same(guard, id.Visit(guard));
        Assert.Same(dispatch, id.Visit(dispatch));

        var rewriter = new AddOneToDoublesVisitor();
        var rewrittenGuard = rewriter.Visit(guard);
        var rewrittenDispatch = rewriter.Visit(dispatch);
        Assert.NotSame(guard, rewrittenGuard);
        Assert.NotSame(dispatch, rewrittenDispatch);

        using var cGuard = JitExpression.Func<IShape, double>(rewrittenGuard, p).Compile();
        Assert.Equal(14.0, cGuard.Delegate(new Circle { Radius = 3.0 }), precision: 12); // 3 + (10+1)
        Assert.Equal(21.0, cGuard.Delegate(new Rectangle()), precision: 12); // 20+1

        using var cDispatch = JitExpression.Func<IShape, double>(rewrittenDispatch, p).Compile();
        Assert.Equal(5.0, cDispatch.Delegate(new Circle { Radius = 3.0 }), precision: 12); // 3 + (1+1)
        Assert.Equal(7.0, cDispatch.Delegate(new Rectangle { Width = 4.0 }), precision: 12); // 4 + (2+1)
        Assert.Equal(6.0, cDispatch.Delegate(new Triangle()), precision: 12); // 5+1
    }
}
