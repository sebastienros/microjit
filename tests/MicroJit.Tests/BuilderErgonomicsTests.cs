using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class BuilderErgonomicsTests
{
    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void ValueReturningIfElse_SelectsBranchForEveryScalarType(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();

        var absI32 = mb.DefineFunction("abs_i32", IrType.I32, IrType.I32);
        var x32 = absI32.ArgI32(0);
        absI32.Return(absI32.IfElse(absI32.LtS(x32, absI32.ConstI32(0)), () => absI32.Neg(x32), () => x32));

        var absI64 = mb.DefineFunction("abs_i64", IrType.I64, IrType.I64);
        var x64 = absI64.ArgI64(0);
        absI64.Return(absI64.IfElse(absI64.LtS(x64, absI64.ConstI64(0)), () => absI64.Neg(x64), () => x64));

        var discount = mb.DefineFunction("discount", IrType.F64, IrType.F64, IrType.F64);
        var qty = discount.ArgF64(0);
        var subtotal = discount.ArgF64(1);
        discount.Return(discount.IfElse(
            discount.Ge(qty, discount.ConstF64(10.0)),
            () => discount.Mul(subtotal, discount.ConstF64(0.5)),
            () => subtotal));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        Assert.Equal(7, cm.GetFunction("abs_i32").InvokeI32(-7));
        Assert.Equal(7, cm.GetFunction("abs_i32").InvokeI32(7));
        Assert.Equal(5_000_000_000L, cm.GetFunction("abs_i64").InvokeI64(-5_000_000_000L));
        Assert.Equal(3L, cm.GetFunction("abs_i64").InvokeI64(3));
        Assert.Equal(50.0, cm.GetFunction("discount").InvokeF64(10.0, 100.0));
        Assert.Equal(100.0, cm.GetFunction("discount").InvokeF64(9.0, 100.0));
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void ValueReturningIfElse_OnlyExecutesTheSelectedBranch(JitBackendKind backend)
    {
        // The untaken branch divides by zero: it must not run.
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("safe_div", IrType.I32, IrType.I32, IrType.I32);
        var a = fn.ArgI32(0);
        var b = fn.ArgI32(1);
        fn.Return(fn.IfElse(fn.Eq(b, fn.ConstI32(0)), () => fn.ConstI32(-1), () => fn.DivS(a, b)));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        var f = cm.GetFunction("safe_div");
        Assert.Equal(-1, f.InvokeI32(10, 0));
        Assert.Equal(5, f.InvokeI32(10, 2));
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void WhileWithLoopHandle_SupportsBreakAndContinue(JitBackendKind backend)
    {
        // Sums the odd numbers below `limit`, stopping once the sum reaches 100.
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("sum_odd_capped", IrType.I32, IrType.I32);
        var limit = fn.ArgI32(0);
        var sum = fn.DeclareLocalI32();
        var i = fn.DeclareLocalI32();

        fn.While(() => fn.LtS(fn.LoadLocal(i), limit), loop =>
        {
            var cur = fn.LoadLocal(i);
            fn.StoreLocal(i, fn.Add(cur, fn.ConstI32(1)));
            fn.If(fn.Eq(fn.And(cur, fn.ConstI32(1)), fn.ConstI32(0)), loop.Continue);
            fn.StoreLocal(sum, fn.Add(fn.LoadLocal(sum), cur));
            fn.If(fn.GeS(fn.LoadLocal(sum), fn.ConstI32(100)), loop.Break);
        });
        fn.Return(fn.LoadLocal(sum));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        var f = cm.GetFunction("sum_odd_capped");
        Assert.Equal(0, f.InvokeI32(0));
        Assert.Equal(1 + 3 + 5 + 7 + 9, f.InvokeI32(10));
        Assert.Equal(100, f.InvokeI32(1_000)); // 1 + 3 + ... + 19 == 100, then break
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void ForLoop_ContinueStillRunsTheStep(JitBackendKind backend)
    {
        // Sums 0..n-1 except 3. If `continue` skipped the step the loop would never end and run out of fuel.
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("sum_skip_3", IrType.I32, IrType.I32);
        var n = fn.ArgI32(0);
        var sum = fn.DeclareLocalI32();
        var i = fn.DeclareLocalI32();

        fn.For(
            () => fn.LtS(fn.LoadLocal(i), n),
            () => fn.StoreLocal(i, fn.Add(fn.LoadLocal(i), fn.ConstI32(1))),
            loop =>
            {
                fn.If(fn.Eq(fn.LoadLocal(i), fn.ConstI32(3)), loop.Continue);
                fn.StoreLocal(sum, fn.Add(fn.LoadLocal(sum), fn.LoadLocal(i)));
            });
        fn.Return(fn.LoadLocal(sum));

        var plain = mb.DefineFunction("sum_plain", IrType.I32, IrType.I32);
        var pn = plain.ArgI32(0);
        var psum = plain.DeclareLocalI32();
        var pi = plain.DeclareLocalI32();
        plain.For(
            () => plain.LtS(plain.LoadLocal(pi), pn),
            () => plain.StoreLocal(pi, plain.Add(plain.LoadLocal(pi), plain.ConstI32(1))),
            () => plain.StoreLocal(psum, plain.Add(plain.LoadLocal(psum), plain.LoadLocal(pi))));
        plain.Return(plain.LoadLocal(psum));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        Assert.Equal(0 + 1 + 2 + 4 + 5, cm.GetFunction("sum_skip_3").InvokeI32(6));
        Assert.Equal(0 + 1 + 2, cm.GetFunction("sum_skip_3").InvokeI32(3));
        Assert.Equal(15, cm.GetFunction("sum_plain").InvokeI32(6));
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void LoopHandle_FuelStillBoundsALoopThatOnlyContinues(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("spin", IrType.I32);
        fn.While(() => fn.ConstI32(1), loop => loop.Continue());
        fn.Return(fn.ConstI32(0));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        BackendTestData.AssertTrap(TrapKind.FuelExhausted,
            () => cm.GetFunction("spin").InvokeI32(options: new ExecutionOptions { Fuel = 1_000 }));
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void Calls_AcceptTypedHandlesWithoutAsValue(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var helpers = new HostHelperRegistry();
        var hPow = mb.DeclareHelper(IrType.F64, IrType.F64, IrType.F64);
        helpers.RegisterF64(Math.Pow);

        var mix = mb.DefineFunction("mix", IrType.F64, IrType.I32, IrType.I64, IrType.F64);
        mix.Return(mix.Add(mix.Add(mix.ToF64(mix.ArgI32(0)), mix.ToF64(mix.ArgI64(1))), mix.ArgF64(2)));

        var fn = mb.DefineFunction("entry", IrType.F64, IrType.F64);
        var x = fn.ArgF64(0);
        // Typed handles of three different types go straight into the argument list.
        var mixed = fn.CallLocalF64(mix.FuncId, fn.ConstI32(1), fn.ConstI64(2), x);
        fn.Return(fn.CallHelperF64(hPow, mixed, fn.ConstF64(2.0)));

        using var cm = JitCompiler.Compile(mb.Build(), helpers, backend);
        Assert.Equal(49.0, cm.GetFunction("entry").InvokeF64(4.0)); // (1 + 2 + 4)^2
    }

    [Fact]
    public void Calls_StillAcceptAnArgumentArray()
    {
        var mb = new IrModuleBuilder();
        var add = mb.DefineFunction("add", IrType.I32, IrType.I32, IrType.I32);
        add.Return(add.Add(add.ArgI32(0), add.ArgI32(1)));

        var fn = mb.DefineFunction("entry", IrType.I32);
        IrValue[] args = [fn.ConstI32(40), fn.ConstI32(2)];
        fn.Return(fn.CallLocalI32(add.FuncId, args));

        using var cm = JitCompiler.Compile(mb.Build(), null, JitBackendKind.Interpreter);
        Assert.Equal(42, cm.GetFunction("entry").InvokeI32());
    }

    [Fact]
    public void VerifierError_PointsAtTheSourceLineThatBuiltTheInstruction()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("leaky", IrType.I32, IrType.I32);
        var x = fn.ArgI32(0);
        ValI32 inner = default;
        fn.If(fn.GtS(x, fn.ConstI32(0)), () => inner = fn.Add(x, fn.ConstI32(1)));
        int returnLine = Line() + 1;
        fn.Return(inner); // `inner` is only defined when the branch ran: it does not dominate this use

        var ex = Assert.Throws<IrVerificationException>(() => mb.Build());
        Assert.Contains("does not dominate", ex.Detail);
        Assert.True(ex.SourceLocation.IsKnown);
        Assert.Equal(returnLine, ex.SourceLocation.Line);
        Assert.EndsWith("BuilderErgonomicsTests.cs", ex.SourceLocation.File);
        Assert.Contains($"BuilderErgonomicsTests.cs:line {returnLine}", ex.Message);
    }

    [Fact]
    public void VerifierError_ExpressionInstructionReportsTheStatementThatConsumesIt()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("leaky_expr", IrType.I32, IrType.I32);
        var x = fn.ArgI32(0);
        ValI32 inner = default;
        fn.If(fn.GtS(x, fn.ConstI32(0)), () => inner = fn.Add(x, fn.ConstI32(1)));
        var doubled = fn.Add(inner, inner); // the offending use: an expression, which captures no position itself
        int returnLine = Line() + 1;
        fn.Return(doubled);

        var ex = Assert.Throws<IrVerificationException>(() => mb.Build());
        Assert.Contains("does not dominate", ex.Detail);
        Assert.Equal(returnLine, ex.SourceLocation.Line);
    }

    [Fact]
    public void VerifierError_UnmarkedLabelPointsAtDefineLabel()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("dangling", IrType.I32);
        int labelLine = Line() + 1;
        var never = fn.DefineLabel();
        fn.Jump(never);
        fn.Return(fn.ConstI32(0));

        var ex = Assert.Throws<IrVerificationException>(() => mb.Build());
        Assert.Contains("never marked", ex.Detail);
        Assert.Equal(-1, ex.InstructionIndex);
        Assert.Equal(labelLine, ex.SourceLocation.Line);
    }

    [Fact]
    public void SourceLocation_IsAbsentForFunctionsBuiltWithoutStatementCalls()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("empty", IrType.I32);
        _ = fn.ConstI32(1); // no terminator and no statement-level call

        var ex = Assert.Throws<IrVerificationException>(() => mb.Build());
        Assert.False(ex.SourceLocation.IsKnown);
        Assert.DoesNotContain("built near", ex.Message);
    }

    private static int Line([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => line;
}
