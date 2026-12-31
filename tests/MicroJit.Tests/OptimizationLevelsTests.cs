using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class OptimizationLevelsTests
{
    private static readonly OptimizationLevel[] AllLevels =
    [
        OptimizationLevel.O0,
        OptimizationLevel.O1,
        OptimizationLevel.O2,
        OptimizationLevel.O3,
        OptimizationLevel.Os,
        OptimizationLevel.Oz,
    ];

    [Fact]
    public void OptimizationOptions_DefaultIsO1_AndPresetsAreComposable()
    {
        OptimizationOptions def = default;
        Assert.Equal(OptimizationLevel.O1, def.Level);
        Assert.False(def.HasCustomOverrides);
        Assert.Equal(OptimizationOptions.O1, def);

        // Implicit conversion from enum O0 preserves O0 even though (byte)O0 == 0
        OptimizationOptions o0 = OptimizationLevel.O0;
        Assert.Equal(OptimizationLevel.O0, o0.Level);
        Assert.False(o0.EnableDirectAbi);
        Assert.Equal(RegisterAllocationMode.None, o0.RegisterAllocation);
        Assert.Equal(BatchSimdMode.Disabled, o0.BatchSimd);
        Assert.Equal(BoundsCheckMode.None, o0.BoundsCheckElimination);
        Assert.False(o0.EnableMagicConstantDivision);

        // O1 defaults
        Assert.True(def.EnableDirectAbi);
        Assert.Equal(RegisterAllocationMode.LocalCacheAndPinning, def.RegisterAllocation);
        Assert.Equal(BatchSimdMode.Lazy, def.BatchSimd);
        Assert.Equal(BoundsCheckMode.Full, def.BoundsCheckElimination);
        Assert.True(def.EnableMagicConstantDivision);
        Assert.False(def.EnableConstantFoldingAndAlgebraic);

        // O2 / O3 / Os / Oz presets
        Assert.Equal(RegisterAllocationMode.LinearScan, OptimizationOptions.O2.RegisterAllocation);
        Assert.Equal(BatchSimdMode.Lazy, OptimizationOptions.O2.BatchSimd);
        Assert.Equal(1, OptimizationOptions.O2.MaxLoopUnrollFactor);
        Assert.Equal(25, OptimizationOptions.O2.MaxInlineInstructions);

        Assert.Equal(BatchSimdMode.Eager, OptimizationOptions.O3.BatchSimd);
        Assert.Equal(4, OptimizationOptions.O3.MaxLoopUnrollFactor);
        Assert.True(OptimizationOptions.O3.EnableFuelCheckCoalescing);
        Assert.True(OptimizationOptions.O3.AlignHotLoops);
        Assert.Equal(80, OptimizationOptions.O3.MaxInlineInstructions);

        Assert.False(OptimizationOptions.Os.EnableMagicConstantDivision);
        Assert.False(OptimizationOptions.Os.AlignFunctions);
        Assert.Equal(BatchSimdMode.Disabled, OptimizationOptions.Os.BatchSimd);
        Assert.False(OptimizationOptions.Os.ShareTrapStubs);

        Assert.True(OptimizationOptions.Oz.ShareTrapStubs);
        Assert.Equal(BoundsCheckMode.Local, OptimizationOptions.Oz.BoundsCheckElimination);
        Assert.Equal(4, OptimizationOptions.Oz.MaxInlineInstructions);

        // Composable `with` customization
        var custom = OptimizationOptions.O2 with
        {
            EnableMagicConstantDivision = false,
            BatchSimd = BatchSimdMode.Disabled,
            StrictRecursionDepth = true,
        };
        Assert.Equal(OptimizationLevel.O2, custom.Level);
        Assert.True(custom.HasCustomOverrides);
        Assert.False(custom.EnableMagicConstantDivision);
        Assert.Equal(BatchSimdMode.Disabled, custom.BatchSimd);
        Assert.True(custom.StrictRecursionDepth);
        Assert.True(custom.EnableValueNumberingAndLoadCse);
    }

    [Fact]
    public void IrOptimizer_InliningAndIfConversion_UnlockDirectAbiAndBatchSimd()
    {
        var mb = new IrModuleBuilder();

        // Helper: double square_plus(double x, double c) => x * x + c
        var fHelper = mb.DefineFunction("square_plus", IrType.F64, IrType.F64, IrType.F64);
        fHelper.Return(fHelper.Add(fHelper.Mul(fHelper.ArgF64(0), fHelper.ArgF64(0)), fHelper.ArgF64(1)));

        // Entry: if (x > y) return square_plus(x, 1.0); else return square_plus(y, 2.0);
        var fMain = mb.DefineFunction("main", IrType.F64, IrType.F64, IrType.F64);
        var resLoc = fMain.DeclareLocalF64();
        var x = fMain.ArgF64(0);
        var y = fMain.ArgF64(1);
        fMain.IfElse(
            fMain.Gt(x, y),
            () => fMain.StoreLocal(resLoc, fMain.CallLocalF64(new FuncId(fHelper.Id), x.AsValue(), fMain.ConstF64(1.0).AsValue())),
            () => fMain.StoreLocal(resLoc, fMain.CallLocalF64(new FuncId(fHelper.Id), y.AsValue(), fMain.ConstF64(2.0).AsValue())));
        fMain.Return(fMain.LoadLocal(resLoc));

        var ir = mb.Build();

        // Optimize at O2 and verify IR passes IrVerifier and collapsed to 0 labels, 0 locals, 0 CallLocals!
        var optIr = JitCompiler.OptimizeIr(ir, OptimizationOptions.O2);
        IrVerifier.Verify(optIr);
        var optMain = optIr.Functions[1];
        Assert.Equal(0, optMain.LabelCount);
        Assert.Empty(optMain.Locals);
        Assert.DoesNotContain(optMain.Instructions, i => i.Op == IrOp.CallLocal);
        Assert.Contains(optMain.Instructions, i => i.Op == IrOp.SelectF64);

        if (!JitCompiler.IsNativeJitSupported) return;

        // At O1 (no inlining / if-conversion): CallLocal prevents DirectAbi & BatchSimd
        using var modO1 = JitCompiler.Compile(ir, new CompilationOptions { Optimization = OptimizationOptions.O1 });
        Assert.False(modO1.GetFunction("main").UsesDirectF64Abi);
        Assert.False(modO1.GetFunction("main").CanCompileSimdBatchKernel);

        // At O2: inlined + if-converted => unlocks DirectF64Abi AND lazy BatchSimd!
        using var modO2 = JitCompiler.Compile(ir, new CompilationOptions { Optimization = OptimizationOptions.O2 });
        var fnO2 = modO2.GetFunction("main");
        Assert.True(fnO2.UsesDirectF64Abi);
        Assert.True(fnO2.CanCompileSimdBatchKernel);
        Assert.False(fnO2.HasSimdBatchKernel);
        Assert.Equal(OptimizationLevel.O2, fnO2.CurrentOptimizationLevel);

        // Original IrModule is still preserved untouched on CompiledModule
        Assert.Equal(ir.Functions[1].Instructions.Length, modO2.IrModule.Functions[1].Instructions.Length);

        // At O3: BatchSimd is compiled eagerly!
        using var modO3 = JitCompiler.Compile(ir, new CompilationOptions { Optimization = OptimizationOptions.O3 });
        Assert.True(modO3.GetFunction("main").HasSimdBatchKernel);

        // Verify bit-exact parity across all 6 levels (native + interpreter) and InvokeBatch
        double[] c0 = [3.0, -2.0, 5.5, 0.0, double.NaN, -0.0, 1.25, 9.0, -4.5];
        double[] c1 = [1.0, 4.0, 5.5, -0.0, 2.0, 0.0, 3.75, 2.0, -4.5];
        double[] expected = new double[c0.Length];
        using (var interpRef = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O0 }))
            interpRef.GetFunction("main").InvokeBatch(c0, c1, expected);

        foreach (var level in AllLevels)
        {
            using var nat = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = level });
            using var interp = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = level });
            double[] actNat = new double[c0.Length];
            double[] actInt = new double[c0.Length];
            nat.GetFunction("main").InvokeBatch(c0, c1, actNat);
            interp.GetFunction("main").InvokeBatch(c0, c1, actInt);

            for (int i = 0; i < c0.Length; i++)
            {
                Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i]), BitConverter.DoubleToInt64Bits(actNat[i]));
                Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i]), BitConverter.DoubleToInt64Bits(actInt[i]));
            }
        }

        // After InvokeBatch on modO2, lazy SIMD kernel is now compiled
        double[] o2Out = new double[c0.Length];
        fnO2.InvokeBatch(c0, c1, o2Out);
        Assert.True(fnO2.HasSimdBatchKernel);
    }

    [Fact]
    public void StrictRecursionDepth_ControlsNonRecursiveInliningTrapBehavior()
    {
        var mb = new IrModuleBuilder();
        var leaf = mb.DefineFunction("leaf", IrType.I32, IrType.I32);
        leaf.Return(leaf.Add(leaf.ArgI32(0), leaf.ConstI32(1)));

        var mid = mb.DefineFunction("mid", IrType.I32, IrType.I32);
        mid.Return(mid.CallLocalI32(new FuncId(leaf.Id), mid.ArgI32(0).AsValue()));

        var top = mb.DefineFunction("top", IrType.I32, IrType.I32);
        top.Return(top.CallLocalI32(new FuncId(mid.Id), top.ArgI32(0).AsValue()));
        var ir = mb.Build();

        // Default O2 (StrictRecursionDepth = false): inlines leaf & mid, so MaxRecursionDepth = 2 succeeds
        var optApprox = JitCompiler.OptimizeIr(ir, OptimizationOptions.O2);
        IrVerifier.Verify(optApprox);
        Assert.DoesNotContain(optApprox.Functions[2].Instructions, i => i.Op == IrOp.CallLocal);

        // StrictRecursionDepth = true: refuses to inline CallLocal, preserving exact depth trap
        var strictOpts = OptimizationOptions.O2 with { StrictRecursionDepth = true };
        var optStrict = JitCompiler.OptimizeIr(ir, strictOpts);
        IrVerifier.Verify(optStrict);
        Assert.Contains(optStrict.Functions[2].Instructions, i => i.Op == IrOp.CallLocal);

        var tightDepth = new ExecutionOptions { MaxRecursionDepth = 2 };
        using var strictMod = JitCompiler.Compile(ir, new CompilationOptions { Optimization = strictOpts });
        var ex = Assert.Throws<JitTrapException>(() => strictMod.GetFunction("top").InvokeI32(41, options: tightDepth));
        Assert.Equal(TrapKind.StackOverflow, ex.Trap);

        using var approxMod = JitCompiler.Compile(ir, new CompilationOptions { Optimization = OptimizationOptions.O2 });
        Assert.Equal(42, approxMod.GetFunction("top").InvokeI32(41, options: tightDepth));
    }

    [Fact]
    public void IrOptimizer_GvnLicmAndUnrolling_PreserveExactFuelAndOverflowTraps()
    {
        var mb = new IrModuleBuilder();
        var dataId = mb.AddConstData([10, 20, 30, 40, 50, 60, 70, 80]);

        // Counted loop computing sum over i in [start..limit):
        // includes loop-invariant DataLoad, pure algebra, duplicate GVN expression, and CheckFuel(1).
        var fn = mb.DefineFunction("sum_loop", IrType.I32, IrType.I32, IrType.I32);
        var iLoc = fn.DeclareLocalI32();
        var sumLoc = fn.DeclareLocalI32();
        var stepFactorLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, fn.ArgI32(0));
        fn.StoreLocal(sumLoc, fn.ConstI32(0));
        fn.StoreLocal(stepFactorLoc, fn.ConstI32(3));

        var lblHdr = fn.DefineLabel();
        var lblExit = fn.DefineLabel();
        fn.MarkLabel(lblHdr);
        var iv = fn.LoadLocal(iLoc);
        fn.BranchIfFalse(fn.LtS(iv, fn.ArgI32(1)), lblExit);
        fn.CheckFuel(1);
        var d0 = fn.DataLoadU8(dataId, fn.ConstI32(2)); // 30 (constant-folded!)
        var factor = fn.LoadLocal(stepFactorLoc);        // hoisted / promoted!
        var t1 = fn.Add(iv, factor);
        var t2 = fn.Add(factor, iv);                     // commutative GVN duplicate of t1!
        var term = fn.Add(fn.Add(t1, t2), d0);
        fn.StoreLocal(sumLoc, fn.Add(fn.LoadLocal(sumLoc), term));
        fn.StoreLocal(iLoc, fn.Add(iv, fn.ConstI32(1)));
        fn.Jump(lblHdr);
        fn.MarkLabel(lblExit);
        fn.Return(fn.LoadLocal(sumLoc));

        var ir = mb.Build();
        var optO2 = JitCompiler.OptimizeIr(ir, OptimizationOptions.O2);
        var optO3 = JitCompiler.OptimizeIr(ir, OptimizationOptions.O3);
        IrVerifier.Verify(optO2);
        IrVerifier.Verify(optO3);

        // O3 must unroll the loop and coalesce CheckFuel(4)
        Assert.Contains(optO3.Functions[0].Instructions, i => i.Op == IrOp.CheckFuel && i.Imm == 4);

        // Verify exact result AND exact FuelExhausted trap boundary across all 6 levels (native + interpreter)
        using var oracle = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O0 });
        var testCases = new (int Start, int Limit, long Fuel)[]
        {
            (0, 0, 100),
            (0, 1, 100),
            (0, 3, 100),
            (0, 4, 100),
            (0, 5, 100),
            (0, 19, 100),
            (-5, 12, 100),
            (int.MaxValue - 3, int.MaxValue, 100),
            (int.MaxValue - 5, int.MaxValue, 100),
            (int.MinValue, int.MinValue + 6, 100),
            // Exact fuel boundary checks (CheckFuel traps when remaining <= 0)
            (0, 4, 3),
            (0, 4, 4),
            (0, 4, 5),
            (0, 10, 8),
            (0, 10, 10),
            (0, 10, 11),
        };

        foreach (var level in AllLevels)
        {
            using var interp = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = level });
            using var native = JitCompiler.IsNativeJitSupported
                ? JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = level })
                : null;

            foreach (var (start, limit, fuel) in testCases)
            {
                var execOpts = new ExecutionOptions { Fuel = fuel };
                (int? Val, TrapKind Trap) expected = InvokeCatchTrap(() => oracle.GetFunction(new FuncId(0)).InvokeI32(start, limit, options: execOpts));
                (int? Val, TrapKind Trap) actInterp = InvokeCatchTrap(() => interp.GetFunction(new FuncId(0)).InvokeI32(start, limit, options: execOpts));
                Assert.Equal(expected, actInterp);

                if (native is not null)
                {
                    (int? Val, TrapKind Trap) actNative = InvokeCatchTrap(() => native.GetFunction(new FuncId(0)).InvokeI32(start, limit, options: execOpts));
                    Assert.Equal(expected, actNative);
                }
            }
        }
    }

    [Fact]
    public void LazyBatchSimd_GracefullyFallsBack_WhenScopedCodeArenaDisposedBeforeFirstBatch()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("scale", IrType.F64, IrType.F64);
        fn.Return(fn.Add(fn.Mul(fn.ArgF64(0), fn.ConstF64(2.5)), fn.ConstF64(1.0)));
        var ir = mb.Build();

        var arena = new CodeArena();
        using var mod = JitCompiler.Compile(ir, new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Optimization = OptimizationOptions.O1,
            CodeArena = arena,
            RetainIr = false, // Also verifies lazy BatchSimd works even with RetainIr = false!
        });
        var f = mod.GetFunction("scale");
        Assert.False(mod.HasRetainedIr);
        Assert.True(f.CanCompileSimdBatchKernel);
        Assert.False(f.HasSimdBatchKernel);

        // Dispose scoped arena BEFORE first InvokeBatch -> must gracefully fall back to scalar execution (no throw!)
        arena.Dispose();

        double[] input = [1.0, 2.0, 3.0, 4.0, 5.0];
        double[] output = new double[input.Length];
        f.InvokeBatch(input, output);
        Assert.False(f.HasSimdBatchKernel);
        Assert.False(f.CanCompileSimdBatchKernel);
        for (int i = 0; i < input.Length; i++)
            Assert.Equal(input[i] * 2.5 + 1.0, output[i]);
    }

    [Fact]
    public void CrossArchEmission_AllSixPresets_AndSizeReduction_OsOzSmallerThanO1()
    {
        var mb = new IrModuleBuilder();
        for (int k = 0; k < 3; k++)
        {
            var fn = mb.DefineFunction($"div_work_{k}", IrType.I32, IrType.I32, IrType.I32);
            var acc = fn.DeclareLocalI32();
            fn.StoreLocal(acc, fn.DivS(fn.ArgI32(0), fn.ConstI32(7 + k * 2)));
            fn.StoreLocal(acc, fn.Add(fn.LoadLocal(acc), fn.RemS(fn.ArgI32(1), fn.ConstI32(13 + k * 4))));
            fn.StoreLocal(acc, fn.Add(fn.LoadLocal(acc), fn.BufLoadI32(new BufferId(0), fn.ConstI32(0))));
            fn.StoreLocal(acc, fn.Add(fn.LoadLocal(acc), fn.BufLoadI32(new BufferId(0), fn.ConstI32(4))));
            fn.Return(fn.LoadLocal(acc));
        }
        var ir = mb.Build();

        byte[] x64O1 = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, OptimizationOptions.O1);
        byte[] x64Os = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, OptimizationOptions.Os);
        byte[] x64Oz = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, OptimizationOptions.Oz);
        Assert.True(x64Os.Length < x64O1.Length, $"Expected x64 Os ({x64Os.Length} B) < O1 ({x64O1.Length} B)");
        Assert.True(x64Oz.Length <= x64Os.Length, $"Expected x64 Oz ({x64Oz.Length} B) <= Os ({x64Os.Length} B)");

        byte[] armO1 = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.O1);
        byte[] armOz = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.Oz);
        Assert.True(armOz.Length < armO1.Length, $"Expected ARM64 Oz ({armOz.Length} B) < O1 ({armO1.Length} B)");

        byte[] wasmO0 = JitCompiler.EmitWasmModule(ir, OptimizationOptions.O0);
        byte[] wasmO1 = JitCompiler.EmitWasmModule(ir, OptimizationOptions.O1);
        byte[] wasmOz = JitCompiler.EmitWasmModule(ir, OptimizationOptions.Oz);
        Assert.True(wasmO1.Length < wasmO0.Length, $"Expected Wasm O1 ({wasmO1.Length} B) < O0 ({wasmO0.Length} B)");
        Assert.True(wasmOz.Length <= wasmO1.Length, $"Expected Wasm Oz ({wasmOz.Length} B) <= O1 ({wasmO1.Length} B)");

        // Smoke-emit every preset across SysV x64, Win64, ARM64, and Wasm
        foreach (var level in AllLevels)
        {
            Assert.NotEmpty(JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, level));
            Assert.NotEmpty(JitCompiler.EmitX64MachineCode(ir, windowsAbi: true, level));
            Assert.NotEmpty(JitCompiler.EmitArm64MachineCode(ir, level));
            Assert.NotEmpty(JitCompiler.EmitWasmModule(ir, level));
        }
    }

    [Fact]
    public void DifferentialFuzz_120RandomPrograms_AllSixPresets_BitExactParity()
    {
        var rng = new Random(20261230);
        for (int iter = 0; iter < 120; iter++)
        {
            var mb = new IrModuleBuilder();
            var helper = mb.DefineFunction("h", IrType.I64, IrType.I64);
            helper.Return(helper.Xor(helper.Mul(helper.ArgI64(0), helper.ConstI64(3)), helper.ConstI64(7)));

            var fn = mb.DefineFunction($"fuzz_opt_{iter}", IrType.I64, IrType.I64, IrType.I64);
            var vals = new List<ValI64>
            {
                fn.ArgI64(0),
                fn.ArgI64(1),
                fn.ConstI64(rng.Next(-32, 32)),
                fn.ConstI64(1L << rng.Next(0, 12)),
            };
            var locA = fn.DeclareLocalI64();
            var locB = fn.DeclareLocalI64();
            var locCnt = fn.DeclareLocalI32();
            fn.StoreLocal(locA, vals[0]);
            fn.StoreLocal(locB, vals[1]);

            int steps = rng.Next(8, 22);
            for (int s = 0; s < steps; s++)
            {
                var lhs = vals[rng.Next(vals.Count)];
                var rhs = vals[rng.Next(vals.Count)];
                ValI64 next = rng.Next(18) switch
                {
                    0 => fn.Add(lhs, rhs),
                    1 => fn.Sub(lhs, rhs),
                    2 => fn.Mul(lhs, rhs),
                    3 => fn.And(lhs, rhs),
                    4 => fn.Or(lhs, rhs),
                    5 => fn.Xor(lhs, rhs),
                    6 => fn.Shl(lhs, fn.ConstI64(rng.Next(0, 63))),
                    7 => fn.ShrS(lhs, fn.ConstI64(rng.Next(0, 63))),
                    8 => fn.ShrU(lhs, fn.ConstI64(rng.Next(0, 63))),
                    9 => fn.Neg(lhs),
                    10 => fn.DivS(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    11 => fn.RemS(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    12 => fn.DivU(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    13 => fn.RemU(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    14 => fn.Select(fn.LtS(lhs, rhs), lhs, rhs),
                    15 => fn.CallLocalI64(new FuncId(helper.Id), lhs.AsValue()),
                    16 => fn.Add(fn.LoadLocal(locA), fn.LoadLocal(locB)),
                    _ => fn.Add(lhs, fn.ConstI64(0)),
                };
                vals.Add(next);

                if (rng.Next(4) == 0)
                {
                    fn.IfElse(fn.LtS(next, fn.ConstI64(100)),
                        () => fn.StoreLocal(locA, fn.Add(fn.LoadLocal(locA), next)),
                        () => fn.StoreLocal(locA, fn.Sub(fn.LoadLocal(locA), next)));
                }
            }

            // Counted loop
            int trip = rng.Next(0, 11);
            fn.StoreLocal(locCnt, fn.ConstI32(0));
            fn.While(() => fn.LtS(fn.LoadLocal(locCnt), fn.ConstI32(trip)), () =>
            {
                fn.StoreLocal(locB, fn.Add(fn.LoadLocal(locB), fn.ToI64(fn.LoadLocal(locCnt))));
                fn.StoreLocal(locCnt, fn.Add(fn.LoadLocal(locCnt), fn.ConstI32(1)));
            });

            fn.Return(fn.Xor(vals[^1], fn.Add(fn.LoadLocal(locA), fn.LoadLocal(locB))));
            var mod = mb.Build();

            long a0 = rng.NextInt64(-50_000, 50_000);
            long a1 = rng.NextInt64(-50_000, 50_000);

            var fnId = new FuncId(fn.Id);
            using var oracle = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O0 });
            long expected = oracle.GetFunction(fnId).InvokeI64(a0, a1);

            foreach (var level in AllLevels)
            {
                var optIr = JitCompiler.OptimizeIr(mod, level);
                IrVerifier.Verify(optIr);

                using var interpMod = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = level });
                Assert.Equal(expected, interpMod.GetFunction(fnId).InvokeI64(a0, a1));

                if (JitCompiler.IsNativeJitSupported)
                {
                    using var natMod = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = level });
                    Assert.Equal(expected, natMod.GetFunction(fnId).InvokeI64(a0, a1));
                }
            }
        }
    }

    [Fact]
    public void X64_OmitFramePointer_And_Lsra_ProduceBitExactResults_AndSmallerPrologue()
    {
        // 8-arg function with high register pressure, stack locals, loop, and cross-function TailCallLocal
        var mb = new IrModuleBuilder();
        var fTarget = mb.DefineFunction("target", IrType.I64,
            IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64);
        var sumT = fTarget.Add(
            fTarget.Add(fTarget.ArgI64(0), fTarget.ArgI64(1)),
            fTarget.Add(fTarget.Add(fTarget.ArgI64(2), fTarget.ArgI64(3)),
                fTarget.Add(fTarget.ArgI64(4), fTarget.ArgI64(5))));
        fTarget.Return(sumT);

        var fn = mb.DefineFunction("main", IrType.I64,
            IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64);
        var locI = fn.DeclareLocalI32();
        var locAcc = fn.DeclareLocalI64();
        fn.StoreLocal(locI, fn.ConstI32(0));
        fn.StoreLocal(locAcc, fn.ConstI64(0));

        // High simultaneous live SSA values across loop body to stress LSRA + frame-pointer omission
        var a0 = fn.ArgI64(0);
        var a1 = fn.ArgI64(1);
        var a2 = fn.ArgI64(2);
        var a3 = fn.ArgI64(3);
        var a4 = fn.ArgI64(4);
        var a5 = fn.ArgI64(5);
        var k0 = fn.Mul(a0, fn.ConstI64(3)); // LEA *3
        var k1 = fn.Mul(a1, fn.ConstI64(5)); // LEA *5
        var k2 = fn.Mul(a2, fn.ConstI64(9)); // LEA *9
        var k3 = fn.Add(a3, fn.ConstI64(17)); // LEA +imm
        var k4 = fn.Add(a4, a5); // LEA reg+reg

        var lblLoop = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblLoop);
        fn.CheckFuel(1);
        var iv = fn.LoadLocal(locI);
        fn.BranchIfTrue(fn.GeS(iv, fn.ConstI32(12)), lblDone);
        var step = fn.Add(fn.Add(k0, k1), fn.Add(k2, fn.Add(k3, k4)));
        fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), fn.Add(step, fn.ToI64(iv))));
        fn.StoreLocal(locI, fn.Add(iv, fn.ConstI32(1)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblDone);
        fn.TailCallLocal(new FuncId(fTarget.Id), 1,
            fn.LoadLocal(locAcc).AsValue(),
            a1.AsValue(),
            a2.AsValue(),
            a3.AsValue(),
            a4.AsValue(),
            a5.AsValue());

        var ir = mb.Build();

        // Cross-check both SysV and Win64 x64 code emission with OmitFramePointer=true vs false
        byte[] sysvOmitFp = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, OptimizationOptions.O2 with { OmitFramePointer = true });
        byte[] sysvKeepFp = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, OptimizationOptions.O2 with { OmitFramePointer = false });
        byte[] winOmitFp = JitCompiler.EmitX64MachineCode(ir, windowsAbi: true, OptimizationOptions.O2 with { OmitFramePointer = true });
        byte[] winKeepFp = JitCompiler.EmitX64MachineCode(ir, windowsAbi: true, OptimizationOptions.O2 with { OmitFramePointer = false });

        Assert.True(sysvOmitFp.Length > 0 && sysvKeepFp.Length > 0);
        Assert.True(winOmitFp.Length > 0 && winKeepFp.Length > 0);
        // Frame-pointer omission avoids push rbp (55) + mov rbp, rsp (48 89 E5) at function entry when rbp isn't needed as a save
        Assert.NotEqual(sysvOmitFp, sysvKeepFp);
        Assert.NotEqual(winOmitFp, winKeepFp);

        using var interp = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O1 });
        long expected = interp.GetFunction("main").InvokeI64(1, 2, 3, 4, 5, 6);

        if (JitCompiler.IsNativeJitSupported)
        {
            foreach (var opt in new[]
            {
                OptimizationOptions.O2 with { OmitFramePointer = true },
                OptimizationOptions.O2 with { OmitFramePointer = false },
                OptimizationOptions.O3,
                OptimizationOptions.Os,
                OptimizationOptions.Oz,
            })
            {
                using var mod = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
                long actual = mod.GetFunction("main").InvokeI64(1, 2, 3, 4, 5, 6);
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void X64_LeaPeepholes_I32ZeroExtension_And_I64_AreBitExact()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("lea_mix", IrType.I64, IrType.I32, IrType.I32, IrType.I64);
        var a = fn.ArgI32(0);
        var b = fn.ArgI32(1);
        var c = fn.ArgI64(2);

        // Exercise MulI32 by 3, 5, 9 and AddI32 (preserving upper-32 zero extension!) + MulI64 by 3, 5, 9
        var m3 = fn.Mul(a, fn.ConstI32(3));
        var m5 = fn.Mul(a, fn.ConstI32(5));
        var m9 = fn.Mul(b, fn.ConstI32(9));
        var s32 = fn.Add(fn.Add(m3, m5), fn.Add(m9, fn.ConstI32(123)));
        var zext = fn.ToI64Unsigned(s32);

        var c3 = fn.Mul(c, fn.ConstI64(3));
        var c5 = fn.Mul(c, fn.ConstI64(5));
        var c9 = fn.Mul(c, fn.ConstI64(9));
        fn.Return(fn.Add(zext, fn.Add(fn.Add(c3, c5), c9)));

        var ir = mb.Build();
        using var interp = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O1 });

        (int A, int B, long C)[] cases =
        [
            (0, 0, 0),
            (-1, -7, -13),
            (int.MaxValue, int.MinValue, long.MaxValue / 16),
            (0x4000_0001, 0x7FFF_FFFF, -0x1234_5678_9ABC_DEF0L),
        ];

        foreach (var level in AllLevels)
        {
            using var mod = JitCompiler.Compile(ir, new CompilationOptions { Optimization = level });
            foreach (var (aVal, bVal, cVal) in cases)
            {
                long expected = interp.GetFunction("lea_mix").InvokeI64(aVal, bVal, cVal);
                long actual = mod.GetFunction("lea_mix").InvokeI64(aVal, bVal, cVal);
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void Arm64_Codegen_Madd_Cbz_ShiftedAlu_Lsra_And_O3Alignment_EmitValidInstructions()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("arm64_peepholes", IrType.I64, IrType.I64, IrType.I64, IrType.I32);
        var x = fn.ArgI64(0);
        var y = fn.ArgI64(1);
        var n = fn.ArgI32(2);

        var locI = fn.DeclareLocalI32();
        var locAcc = fn.DeclareLocalI64();
        fn.StoreLocal(locI, n);
        fn.StoreLocal(locAcc, fn.ConstI64(0));

        var lblLoop = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblLoop);
        fn.CheckFuel(1);
        var curI = fn.LoadLocal(locI);
        // CBZ pattern: Eq(curI, 0) + BranchIfTrue
        fn.BranchIfTrue(fn.Eq(curI, fn.ConstI32(0)), lblDone);

        // MADD pattern: acc + (x * y), MSUB pattern: - (x * 3)
        var prod = fn.Mul(x, y);
        var madd = fn.Add(fn.LoadLocal(locAcc), prod);
        // Shifted-ALU pattern: madd + (x << 3) ^ (y >>> 2)
        var shl = fn.Shl(x, fn.ConstI64(3));
        var added = fn.Add(madd, shl);
        var shr = fn.ShrU(y, fn.ConstI64(2));
        var xored = fn.Xor(added, shr);
        fn.StoreLocal(locAcc, xored);
        fn.StoreLocal(locI, fn.Sub(curI, fn.ConstI32(1)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblDone);
        fn.Return(fn.LoadLocal(locAcc));

        var ir = mb.Build();
        byte[] armO0 = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.O0);
        byte[] armO1 = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.O1);
        byte[] armO2 = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.O2);
        byte[] armO3 = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.O3);
        byte[] armOs = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.Os);
        byte[] armOz = JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.Oz);

        // All AArch64 images must be 4-byte aligned instruction streams
        foreach (var img in new[] { armO0, armO1, armO2, armO3, armOs, armOz })
        {
            Assert.True(img.Length >= 16);
            Assert.Equal(0, img.Length % 4);
        }

        // O2/Os should differ from O0/O1 due to LSRA + IR passes + ARM64 peepholes (MADD/CBZ/shifted ALU)
        Assert.NotEqual(armO0, armO2);
        Assert.NotEqual(armO1, armO2);
        Assert.True(armOz.Length <= armO1.Length, $"Expected ARM64 Oz ({armOz.Length}) <= O1 ({armO1.Length})");
    }

    [Fact]
    public void Wasm_StructuredLoopRecovery_ValidatesAndExecutesInNodeJs_AcrossAllSixPresets()
    {
        // Build a module with: (1) counted loop (unrolled + remainder at O3 -> 2 sequential loops!),
        // (2) loop containing a Switch, and (3) nested loop (clean pcLocal fallback).
        var mb = new IrModuleBuilder();

        // fn 0: counted loop sum(0..n-1)
        var fCounted = mb.DefineFunction("sum_counted", IrType.I32, IrType.I32);
        var cI = fCounted.DeclareLocalI32();
        var cS = fCounted.DeclareLocalI32();
        fCounted.StoreLocal(cI, fCounted.ConstI32(0));
        fCounted.StoreLocal(cS, fCounted.ConstI32(0));
        var cHdr = fCounted.DefineLabel();
        var cEnd = fCounted.DefineLabel();
        fCounted.MarkLabel(cHdr);
        fCounted.CheckFuel(1);
        var iv = fCounted.LoadLocal(cI);
        fCounted.BranchIfTrue(fCounted.GeS(iv, fCounted.ArgI32(0)), cEnd);
        fCounted.StoreLocal(cS, fCounted.Add(fCounted.LoadLocal(cS), iv));
        fCounted.StoreLocal(cI, fCounted.Add(iv, fCounted.ConstI32(1)));
        fCounted.Jump(cHdr);
        fCounted.MarkLabel(cEnd);
        fCounted.Return(fCounted.LoadLocal(cS));

        // fn 1: loop with Switch inside
        var fSwitch = mb.DefineFunction("switch_loop", IrType.I32, IrType.I32);
        var sI = fSwitch.DeclareLocalI32();
        var sAcc = fSwitch.DeclareLocalI32();
        fSwitch.StoreLocal(sI, fSwitch.ConstI32(0));
        fSwitch.StoreLocal(sAcc, fSwitch.ConstI32(0));
        var sHdr = fSwitch.DefineLabel();
        var sCase0 = fSwitch.DefineLabel();
        var sCase1 = fSwitch.DefineLabel();
        var sDef = fSwitch.DefineLabel();
        var sNext = fSwitch.DefineLabel();
        var sDone = fSwitch.DefineLabel();
        fSwitch.MarkLabel(sHdr);
        fSwitch.CheckFuel(1);
        var si = fSwitch.LoadLocal(sI);
        fSwitch.BranchIfTrue(fSwitch.GeS(si, fSwitch.ArgI32(0)), sDone);
        fSwitch.Switch(fSwitch.And(si, fSwitch.ConstI32(3)), sDef, sCase0, sCase1);
        fSwitch.MarkLabel(sCase0);
        fSwitch.StoreLocal(sAcc, fSwitch.Add(fSwitch.LoadLocal(sAcc), fSwitch.ConstI32(10)));
        fSwitch.Jump(sNext);
        fSwitch.MarkLabel(sCase1);
        fSwitch.StoreLocal(sAcc, fSwitch.Add(fSwitch.LoadLocal(sAcc), fSwitch.ConstI32(20)));
        fSwitch.Jump(sNext);
        fSwitch.MarkLabel(sDef);
        fSwitch.StoreLocal(sAcc, fSwitch.Add(fSwitch.LoadLocal(sAcc), fSwitch.ConstI32(1)));
        fSwitch.MarkLabel(sNext);
        fSwitch.StoreLocal(sI, fSwitch.Add(si, fSwitch.ConstI32(1)));
        fSwitch.Jump(sHdr);
        fSwitch.MarkLabel(sDone);
        fSwitch.Return(fSwitch.LoadLocal(sAcc));

        // fn 2: nested loop (tests fallback path)
        var fNested = mb.DefineFunction("nested_sum", IrType.I32, IrType.I32);
        var nOuter = fNested.DeclareLocalI32();
        var nInner = fNested.DeclareLocalI32();
        var nAcc = fNested.DeclareLocalI32();
        fNested.StoreLocal(nOuter, fNested.ConstI32(0));
        fNested.StoreLocal(nAcc, fNested.ConstI32(0));
        var nOHdr = fNested.DefineLabel();
        var nIHdr = fNested.DefineLabel();
        var nIEnd = fNested.DefineLabel();
        var nOEnd = fNested.DefineLabel();
        fNested.MarkLabel(nOHdr);
        fNested.CheckFuel(1);
        var ov = fNested.LoadLocal(nOuter);
        fNested.BranchIfTrue(fNested.GeS(ov, fNested.ArgI32(0)), nOEnd);
        fNested.StoreLocal(nInner, fNested.ConstI32(0));
        fNested.MarkLabel(nIHdr);
        fNested.CheckFuel(1);
        var jv = fNested.LoadLocal(nInner);
        fNested.BranchIfTrue(fNested.GeS(jv, ov), nIEnd);
        fNested.StoreLocal(nAcc, fNested.Add(fNested.LoadLocal(nAcc), fNested.Add(ov, jv)));
        fNested.StoreLocal(nInner, fNested.Add(jv, fNested.ConstI32(1)));
        fNested.Jump(nIHdr);
        fNested.MarkLabel(nIEnd);
        fNested.StoreLocal(nOuter, fNested.Add(ov, fNested.ConstI32(1)));
        fNested.Jump(nOHdr);
        fNested.MarkLabel(nOEnd);
        fNested.Return(fNested.LoadLocal(nAcc));

        var ir = mb.Build();
        using var interp = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O1 });
        int expCounted = interp.GetFunction("sum_counted").InvokeI32(25);
        int expSwitch = interp.GetFunction("switch_loop").InvokeI32(25);
        int expNested = interp.GetFunction("nested_sum").InvokeI32(10);

        // Emit valid Wasm binaries across all 6 presets
        var wasmByLevel = new Dictionary<OptimizationLevel, byte[]>();
        foreach (var level in AllLevels)
        {
            byte[] wasm = JitCompiler.EmitWasmModule(ir, level);
            Assert.True(wasm.Length >= 8);
            Assert.Equal((byte)0x00, wasm[0]);
            Assert.Equal((byte)'a', wasm[1]);
            Assert.Equal((byte)'s', wasm[2]);
            Assert.Equal((byte)'m', wasm[3]);
            wasmByLevel[level] = wasm;
        }

        // If Node.js is installed, validate and execute every emitted .wasm binary in V8!
        if (TryRunNodeWasmCheck(wasmByLevel, expCounted, expSwitch, expNested, out string? error))
            Assert.Null(error);
    }

    private static bool TryRunNodeWasmCheck(
        Dictionary<OptimizationLevel, byte[]> wasmByLevel,
        int expCounted,
        int expSwitch,
        int expNested,
        out string? error)
    {
        error = null;
        string tempDir = Path.Combine(Path.GetTempPath(), $"microjit_wasm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var scriptLines = new List<string>
            {
                "const fs = require('fs');",
                "const mem = new WebAssembly.Memory({ initial: 1 });",
                "const dv = new DataView(mem.buffer);",
                "const imports = { env: { memory: mem, call_helper: () => 0n } };",
                "function initCtx() { dv.setBigInt64(0, 1000000n, true); dv.setInt32(8, 0, true); dv.setInt32(12, 0, true); dv.setInt32(16, 256, true); }"
            };

            foreach (var (level, bytes) in wasmByLevel)
            {
                string wasmPath = Path.Combine(tempDir, $"{level}.wasm");
                File.WriteAllBytes(wasmPath, bytes);
                string escaped = wasmPath.Replace("\\", "\\\\");
                scriptLines.Add("{");
                scriptLines.Add($"  const bytes = fs.readFileSync('{escaped}');");
                scriptLines.Add("  const mod = new WebAssembly.Module(bytes);");
                scriptLines.Add("  const inst = new WebAssembly.Instance(mod, imports);");
                scriptLines.Add("  initCtx(); const r0 = Number(inst.exports.f0(0, 25n, 0n, 0n, 0n));");
                scriptLines.Add($"  if (r0 !== {expCounted}) throw new Error('{level} sum_counted expected {expCounted} got ' + r0);");
                scriptLines.Add("  initCtx(); const r1 = Number(inst.exports.f1(0, 25n, 0n, 0n, 0n));");
                scriptLines.Add($"  if (r1 !== {expSwitch}) throw new Error('{level} switch_loop expected {expSwitch} got ' + r1);");
                scriptLines.Add("  initCtx(); const r2 = Number(inst.exports.f2(0, 10n, 0n, 0n, 0n));");
                scriptLines.Add($"  if (r2 !== {expNested}) throw new Error('{level} nested_sum expected {expNested} got ' + r2);");
                scriptLines.Add("}");
            }

            string scriptPath = Path.Combine(tempDir, "check.js");
            File.WriteAllText(scriptPath, string.Join('\n', scriptLines));

            var psi = new System.Diagnostics.ProcessStartInfo("node", $"\"{scriptPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
                return false;
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(15_000);
            if (proc.ExitCode != 0)
                error = $"Node.js Wasm validation failed (exit {proc.ExitCode}): {stderr}";
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // Node.js not installed in this environment
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void O3_LoopUnrolling_HeaderCheckFuel_PreservesExactFuelAndTrapOrder()
    {
        // 1. Pure loop with header CheckFuel(1): O3 unrolls 4x and coalesces CheckFuel(4) while keeping exact exit-check fuel!
        var mbPure = new IrModuleBuilder();
        var fPure = mbPure.DefineFunction("pure_sum", IrType.I32, IrType.I32);
        var locI = fPure.DeclareLocalI32();
        var locS = fPure.DeclareLocalI32();
        fPure.StoreLocal(locI, fPure.ConstI32(0));
        fPure.StoreLocal(locS, fPure.ConstI32(0));
        var lHdr = fPure.DefineLabel();
        var lDone = fPure.DefineLabel();
        fPure.MarkLabel(lHdr);
        fPure.CheckFuel(1);
        var iv = fPure.LoadLocal(locI);
        fPure.BranchIfTrue(fPure.GeS(iv, fPure.ArgI32(0)), lDone);
        fPure.StoreLocal(locS, fPure.Add(fPure.LoadLocal(locS), iv));
        fPure.StoreLocal(locI, fPure.Add(iv, fPure.ConstI32(1)));
        fPure.Jump(lHdr);
        fPure.MarkLabel(lDone);
        fPure.Return(fPure.LoadLocal(locS));

        var irPure = mbPure.Build();
        var optPure = JitCompiler.OptimizeIr(irPure, OptimizationOptions.O3);
        IrVerifier.Verify(optPure);
        Assert.Contains(optPure.Functions[0].Instructions, ins => ins.Op == IrOp.CheckFuel && ins.Imm == 4);

        using var interpPure = JitCompiler.Compile(irPure, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O0 });
        using var o3Pure = JitCompiler.Compile(irPure, new CompilationOptions { Backend = JitBackendKind.Auto, Optimization = OptimizationOptions.O3 });

        foreach (int n in new[] { 0, 1, 3, 4, 5, 8, 9, 12 })
        {
            foreach (long fuel in new long[] { 1, 2, 3, 4, 5, 6, 8, 9, 12, 13, 100 })
            {
                var execOpts = new ExecutionOptions { Fuel = fuel };
                var exp = InvokeCatchTrap(() =>
                {
                    using var s = interpPure.CreateSession("pure_sum", execOpts);
                    return s.InvokeI32(n);
                });
                var got = InvokeCatchTrap(() =>
                {
                    using var s = o3Pure.CreateSession("pure_sum", execOpts);
                    return s.InvokeI32(n);
                });
                Assert.Equal(exp, got);
            }
        }

        // 2. Trapping buffer loop with header CheckFuel(1): O3 unrolls 4x WITHOUT coalescing CheckFuel so OOB vs FuelExhausted order stays bit-exact!
        var mbBuf = new IrModuleBuilder();
        var fBuf = mbBuf.DefineFunction("buf_sum", IrType.I32, IrType.I32);
        var buf = new BufferId(0);
        var bi = fBuf.DeclareLocalI32();
        var bs = fBuf.DeclareLocalI32();
        fBuf.StoreLocal(bi, fBuf.ConstI32(0));
        fBuf.StoreLocal(bs, fBuf.ConstI32(0));
        var bHdr = fBuf.DefineLabel();
        var bDone = fBuf.DefineLabel();
        fBuf.MarkLabel(bHdr);
        fBuf.CheckFuel(1);
        var biv = fBuf.LoadLocal(bi);
        fBuf.BranchIfTrue(fBuf.GeS(biv, fBuf.ArgI32(0)), bDone);
        var bv = fBuf.BufLoadI32(buf, fBuf.Shl(biv, fBuf.ConstI32(2)));
        fBuf.StoreLocal(bs, fBuf.Add(fBuf.LoadLocal(bs), bv));
        fBuf.StoreLocal(bi, fBuf.Add(biv, fBuf.ConstI32(1)));
        fBuf.Jump(bHdr);
        fBuf.MarkLabel(bDone);
        fBuf.Return(fBuf.LoadLocal(bs));

        var irBuf = mbBuf.Build();
        var optBuf = JitCompiler.OptimizeIr(irBuf, OptimizationOptions.O3);
        IrVerifier.Verify(optBuf);
        // Must have unrolled (more than 1 BufLoadI32), and must NOT have coalesced CheckFuel(4)
        Assert.True(optBuf.Functions[0].Instructions.Count(ins => ins.Op == IrOp.BufLoadI32) >= 4);
        Assert.DoesNotContain(optBuf.Functions[0].Instructions, ins => ins.Op == IrOp.CheckFuel && ins.Imm == 4);

        byte[] smallBuf = new byte[8]; // only 2 I32s -> index 2 traps BufferOutOfBounds!
        smallBuf[0] = 10;
        smallBuf[4] = 20;

        using var interpBuf = JitCompiler.Compile(irBuf, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O0 });
        using var o3Buf = JitCompiler.Compile(irBuf, new CompilationOptions { Backend = JitBackendKind.Auto, Optimization = OptimizationOptions.O3 });

        foreach (int n in new[] { 0, 1, 2, 4, 8 })
        {
            foreach (long fuel in new long[] { 1, 2, 3, 4, 10 })
            {
                var execOpts = new ExecutionOptions { Fuel = fuel };
                var exp = InvokeCatchTrap(() =>
                {
                    using var s = interpBuf.CreateSession("buf_sum", execOpts);
                    return (int)s.InvokeWithReadOnlyBytes(smallBuf, n);
                });
                var got = InvokeCatchTrap(() =>
                {
                    using var s = o3Buf.CreateSession("buf_sum", execOpts);
                    return (int)s.InvokeWithReadOnlyBytes(smallBuf, n);
                });
                Assert.Equal(exp, got);
            }
        }
    }

    [Fact]
    public void IrOptimizer_OutOfOrderDominatingBlocks_PreservesLinearDefBeforeUse_AcrossAllPassesAndTargets()
    {
        // 1. RunLocalForwarding: single-store local in dominating block linearly after LoadLocal
        static (IrModule Mod, FuncId Fn, int Expected) BuildLocalForwardingRepro()
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("local_fwd_repro", IrType.I32, IrType.I32);
            var arg = fn.ArgI32(0);
            var loc = fn.DeclareLocalI32();
            var lblBody = fn.DefineLabel();
            var lblDom = fn.DefineLabel();

            fn.Jump(lblDom);

            fn.MarkLabel(lblBody); // linearly BEFORE lblDom, dominated by lblDom
            var loaded = fn.LoadLocal(loc);
            fn.Return(fn.Add(loaded, fn.ConstI32(1)));

            fn.MarkLabel(lblDom); // dominates lblBody
            var computed = fn.Add(arg, fn.ConstI32(10));
            fn.StoreLocal(loc, computed);
            fn.Jump(lblBody);

            return (mb.Build(), new FuncId(fn.Id), 16);
        }

        // 2. RunGvnAndLoadCse: identical pure op in dominating block linearly after dominated block
        static (IrModule Mod, FuncId Fn, int Expected) BuildGvnRepro()
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("gvn_repro", IrType.I32, IrType.I32);
            var arg = fn.ArgI32(0);
            var lblBody = fn.DefineLabel();
            var lblDom = fn.DefineLabel();

            fn.Jump(lblDom);

            fn.MarkLabel(lblBody);
            var x2 = fn.Add(arg, fn.ConstI32(10));
            fn.Return(x2);

            fn.MarkLabel(lblDom);
            var x1 = fn.Add(arg, fn.ConstI32(10));
            fn.BranchIfTrue(fn.Eq(x1, fn.ConstI32(0)), lblBody);
            fn.Jump(lblBody);

            return (mb.Build(), new FuncId(fn.Id), 15);
        }

        // 3. RunLicm: loop header linearly after loop body block
        static (IrModule Mod, FuncId Fn, int Expected) BuildLicmRepro()
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("licm_repro", IrType.I32, IrType.I32);
            var arg = fn.ArgI32(0);
            var locI = fn.DeclareLocalI32();
            var locAcc = fn.DeclareLocalI32();
            var lblBody = fn.DefineLabel();
            var lblHeader = fn.DefineLabel();
            var lblExit = fn.DefineLabel();

            fn.StoreLocal(locI, fn.ConstI32(0));
            fn.StoreLocal(locAcc, fn.ConstI32(0));
            fn.Jump(lblHeader);

            fn.MarkLabel(lblBody); // linearly BEFORE lblHeader
            var inv = fn.Add(arg, fn.ConstI32(7));
            fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), inv));
            fn.StoreLocal(locI, fn.Add(fn.LoadLocal(locI), fn.ConstI32(1)));
            fn.Jump(lblHeader);

            fn.MarkLabel(lblExit);
            fn.Return(fn.LoadLocal(locAcc));

            fn.MarkLabel(lblHeader); // dominates lblBody
            fn.BranchIfTrue(fn.LtS(fn.LoadLocal(locI), fn.ConstI32(3)), lblBody);
            fn.Jump(lblExit);

            return (mb.Build(), new FuncId(fn.Id), 36);
        }

        // 4. RunLicm: outside dominating block D placed linearly between loop header and loop body (header < D < body)
        static (IrModule Mod, FuncId Fn, int Expected) BuildLicmMidDomRepro()
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("licm_mid_dom_repro", IrType.I32, IrType.I32);
            var arg = fn.ArgI32(0);
            var locI = fn.DeclareLocalI32();
            var locAcc = fn.DeclareLocalI32();
            var lblHeader = fn.DefineLabel();
            var lblDom = fn.DefineLabel();
            var lblBody = fn.DefineLabel();
            var lblExit = fn.DefineLabel();

            fn.StoreLocal(locI, fn.ConstI32(0));
            fn.StoreLocal(locAcc, fn.ConstI32(0));
            fn.Jump(lblDom);

            fn.MarkLabel(lblHeader); // block 1
            fn.BranchIfTrue(fn.LtS(fn.LoadLocal(locI), fn.ConstI32(3)), lblBody);
            fn.Jump(lblExit);

            fn.MarkLabel(lblDom); // block 2: dominates lblHeader AND lblBody, linearly after lblHeader
            var outerDef = fn.Add(arg, fn.ConstI32(10));
            fn.Jump(lblHeader);

            fn.MarkLabel(lblBody); // block 3: uses outerDef (block 2 < block 3), hoisting to preheader before block 1 would break def-before-use without guard!
            var inv = fn.Add(outerDef, fn.ConstI32(1));
            fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), inv));
            fn.StoreLocal(locI, fn.Add(fn.LoadLocal(locI), fn.ConstI32(1)));
            fn.Jump(lblHeader);

            fn.MarkLabel(lblExit);
            fn.Return(fn.LoadLocal(locAcc));

            return (mb.Build(), new FuncId(fn.Id), 48);
        }

        // 5. RunLocalForwarding: unreachable LoadLocal linearly before StoreLocal with DCE disabled
        static (IrModule Mod, FuncId Fn, int Expected) BuildUnreachableLoadBeforeStoreRepro()
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("dead_load_before_store", IrType.I32, IrType.I32);
            var arg = fn.ArgI32(0);
            var loc = fn.DeclareLocalI32();
            var lblLive = fn.DefineLabel();
            var lblDead = fn.DefineLabel();

            fn.Jump(lblLive);

            fn.MarkLabel(lblDead); // unreachable, linearly before StoreLocal
            var deadLoad = fn.LoadLocal(loc);
            fn.Return(fn.Add(deadLoad, fn.ConstI32(99)));

            fn.MarkLabel(lblLive);
            var v = fn.Add(arg, fn.ConstI32(4));
            fn.StoreLocal(loc, v);
            fn.Return(fn.Add(fn.LoadLocal(loc), fn.ConstI32(1)));

            return (mb.Build(), new FuncId(fn.Id), 10);
        }

        var singlePassOpts = new[]
        {
            OptimizationOptions.O1 with { EnableLocalForwarding = true },
            OptimizationOptions.O1 with { EnableValueNumberingAndLoadCse = true },
            OptimizationOptions.O1 with { EnableLoopInvariantCodeMotion = true },
            OptimizationOptions.O2,
            OptimizationOptions.O3,
            OptimizationOptions.Os,
            OptimizationOptions.Oz,
        };

        var samples = new[]
        {
            BuildLocalForwardingRepro(),
            BuildGvnRepro(),
            BuildLicmRepro(),
            BuildLicmMidDomRepro(),
            BuildUnreachableLoadBeforeStoreRepro(),
        };

        foreach (var (mod, fnId, expected) in samples)
        {
            IrVerifier.Verify(mod);

            // 1. Defense-in-depth check: per-pass guards preserve IrVerifier invariants even WITHOUT RPO canonicalization!
            foreach (var opt in singlePassOpts)
            {
                var optNoRpo = IrOptimizer.OptimizeModuleWithoutRpo(mod, opt);
                IrVerifier.Verify(optNoRpo);
            }

            // 2. Full pipeline (with RPO canonicalization): verifies IR, cross-arch emission, Interpreter, and NativeJit across all 6 presets!
            foreach (var level in AllLevels)
            {
                var optIr = JitCompiler.OptimizeIr(mod, level);
                IrVerifier.Verify(optIr);

                Assert.NotEmpty(JitCompiler.EmitX64MachineCode(mod, windowsAbi: false, level));
                Assert.NotEmpty(JitCompiler.EmitX64MachineCode(mod, windowsAbi: true, level));
                Assert.NotEmpty(JitCompiler.EmitArm64MachineCode(mod, level));
                Assert.NotEmpty(JitCompiler.EmitWasmModule(mod, level));

                using var interpMod = JitCompiler.Compile(mod, new CompilationOptions
                {
                    Backend = JitBackendKind.Interpreter,
                    Optimization = level,
                });
                Assert.Equal(expected, interpMod.GetFunction(fnId).InvokeI32(5));

                if (JitCompiler.IsNativeJitSupported)
                {
                    using var natMod = JitCompiler.Compile(mod, new CompilationOptions
                    {
                        Backend = JitBackendKind.NativeJit,
                        Optimization = level,
                        Tiering = TieringOptions.Disabled,
                    });
                    Assert.Equal(expected, natMod.GetFunction(fnId).InvokeI32(5));
                }
            }
        }

        // Verify RPO canonicalization unlocks full optimization on jump-to-bottom CFGs:
        // local_fwd_repro eliminates the local completely at O2!
        var optLocalFwd = JitCompiler.OptimizeIr(samples[0].Mod, OptimizationOptions.O2);
        Assert.Empty(optLocalFwd.Functions[0].Locals);

        // gvn_repro eliminates the duplicate AddI32 at O2!
        var optGvn = JitCompiler.OptimizeIr(samples[1].Mod, OptimizationOptions.O2);
        Assert.Equal(1, optGvn.Functions[0].Instructions.Count(i => i.Op == IrOp.AddI32));

        // 6. CheckBufWindow GVN with dominating block linearly after dominated block
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("gvn_window_repro", IrType.I32, IrType.I32);
            var buf = new BufferId(0);
            var off = fn.ArgI32(0);
            var lblBody = fn.DefineLabel();
            var lblDom = fn.DefineLabel();

            fn.Jump(lblDom);

            fn.MarkLabel(lblBody);
            var w2 = fn.CheckBufWindow(buf, off, 4, writable: false);
            fn.Return(fn.WindowLoadI32(w2, 0));

            fn.MarkLabel(lblDom);
            var w1 = fn.CheckBufWindow(buf, off, 8, writable: false);
            var first = fn.WindowLoadI32(w1, 4);
            fn.BranchIfTrue(fn.Eq(first, fn.ConstI32(0)), lblBody);
            fn.Jump(lblBody);

            var winMod = mb.Build();
            IrVerifier.Verify(winMod);

            var optWinNoRpo = IrOptimizer.OptimizeModuleWithoutRpo(winMod, OptimizationOptions.O2);
            IrVerifier.Verify(optWinNoRpo);

            var optWinO2 = JitCompiler.OptimizeIr(winMod, OptimizationOptions.O2);
            IrVerifier.Verify(optWinO2);
            Assert.Equal(1, optWinO2.Functions[0].Instructions.Count(i => i.Op == IrOp.CheckBufWindow));

            byte[] data = new byte[12];
            BitConverter.TryWriteBytes(data.AsSpan(0, 4), 12345);
            BitConverter.TryWriteBytes(data.AsSpan(4, 4), 77);
            using var natWin = JitCompiler.Compile(winMod, new CompilationOptions
            {
                Backend = JitBackendKind.Auto,
                Optimization = OptimizationOptions.O2,
            });
            Assert.Equal(12345L, natWin.GetFunction("gvn_window_repro").InvokeWithReadOnlyBytes(data, 0));
        }
    }

    [Fact]
    public async Task TieredCompilation_OutOfOrderDominatingBlock_PromotesToO2InBackground()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("local_fwd_tiered", IrType.I32, IrType.I32);
        var arg = fn.ArgI32(0);
        var loc = fn.DeclareLocalI32();
        var lblBody = fn.DefineLabel();
        var lblDom = fn.DefineLabel();

        fn.Jump(lblDom);
        fn.MarkLabel(lblBody);
        fn.Return(fn.Add(fn.LoadLocal(loc), fn.ConstI32(1)));
        fn.MarkLabel(lblDom);
        fn.StoreLocal(loc, fn.Add(arg, fn.ConstI32(10)));
        fn.Jump(lblBody);

        using var cm = JitCompiler.Compile(mb.Build(), new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 4,
                BackgroundCompilation = true,
            },
        });

        var f = cm.GetFunction("local_fwd_tiered");
        for (int i = 0; i < 10; i++)
            Assert.Equal(16, f.InvokeI32(5));

        await cm.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(OptimizationLevel.O2, f.CurrentOptimizationLevel);
        Assert.Equal(16, f.InvokeI32(5));
    }

    [Fact]
    public void X64RegisterAllocation_NestedLoopBailoutsAndHighLocalPressure_ParityAcrossModes()
    {
        // Models SharpES OSR nested loop with overflow/fuel bailouts, prologue/epilogue buffer spills,
        // and 9 GPR locals (Issue #5.1 & #5.2).
        static IrModule BuildOsrNestedLoop(int extraColdLocals, int outerLimit, int innerLimit)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("osr_nested", IrType.I64, IrType.I64, IrType.I64);
            var heapBuf = new BufferId(0);
            var regBaseOff = fn.ToI32(fn.ArgI64(0));
            var locFuel = fn.DeclareLocalI32();
            fn.StoreLocal(locFuel, fn.ToI32(fn.ArgI64(1)));

            int regCount = 5 + extraColdLocals;
            var locs = new LocalI32[regCount];
            for (int k = 0; k < regCount; k++)
                locs[k] = fn.DeclareLocalI32();
            var locRetPc = fn.DeclareLocalI64();

            var lblExit = fn.DefineLabel();
            var lblOuter = fn.DefineLabel();
            var lblInner = fn.DefineLabel();

            void EmitBailout(long pc)
            {
                fn.StoreLocal(locRetPc, fn.ConstI64(pc));
                fn.Jump(lblExit);
            }

            for (int k = 0; k < regCount; k++)
            {
                var off = fn.Add(regBaseOff, fn.ConstI32(k * 4));
                fn.StoreLocal(locs[k], fn.BufLoadI32(heapBuf, off));
            }

            var locS = locs[0];
            var locI = locs[1];
            var locJ = locs[2];
            var locT1 = locs[3];
            var locT2 = locs[4];

            fn.MarkLabel(lblOuter);
            fn.StoreLocal(locJ, fn.ConstI32(0));
            fn.MarkLabel(lblInner);

            fn.StoreLocal(locT1, fn.Xor(fn.LoadLocal(locJ), fn.LoadLocal(locI)));
            fn.StoreLocal(locT2, fn.And(fn.LoadLocal(locT1), fn.ConstI32(255)));

            {
                var res64 = fn.Add(fn.ToI64(fn.LoadLocal(locS)), fn.ToI64(fn.LoadLocal(locT2)));
                fn.If(fn.Ne(fn.ToI64(fn.ToI32(res64)), res64), () => EmitBailout(100));
                fn.StoreLocal(locS, fn.ToI32(res64));
            }
            {
                var cur = fn.LoadLocal(locJ);
                fn.If(fn.Eq(cur, fn.ConstI32(int.MaxValue)), () => EmitBailout(101));
                var next = fn.Add(cur, fn.ConstI32(1));
                fn.StoreLocal(locJ, next);
                fn.If(fn.LtS(next, fn.ConstI32(innerLimit)), () =>
                {
                    var fuel = fn.LoadLocal(locFuel);
                    fn.If(fn.LeS(fuel, fn.ConstI32(0)), () => EmitBailout(102));
                    fn.StoreLocal(locFuel, fn.Sub(fuel, fn.ConstI32(1)));
                    fn.Jump(lblInner);
                });
            }
            {
                var cur = fn.LoadLocal(locI);
                fn.If(fn.Eq(cur, fn.ConstI32(int.MaxValue)), () => EmitBailout(103));
                var next = fn.Add(cur, fn.ConstI32(1));
                fn.StoreLocal(locI, next);
                fn.If(fn.LtS(next, fn.ConstI32(outerLimit)), () =>
                {
                    var fuel = fn.LoadLocal(locFuel);
                    fn.If(fn.LeS(fuel, fn.ConstI32(0)), () => EmitBailout(104));
                    fn.StoreLocal(locFuel, fn.Sub(fuel, fn.ConstI32(1)));
                    fn.Jump(lblOuter);
                });
            }

            fn.StoreLocal(locRetPc, fn.ConstI64(200));
            fn.Jump(lblExit);

            fn.MarkLabel(lblExit);
            for (int k = 0; k < regCount; k++)
                fn.BufStoreI32(heapBuf, fn.Add(regBaseOff, fn.ConstI32(k * 4)), fn.LoadLocal(locs[k]));
            fn.Return(fn.Add(fn.LoadLocal(locRetPc), fn.ToI64(fn.LoadLocal(locS))));
            return mb.Build(verify: true);
        }

        // Dense buffer-access loop with 9 GPR locals where buffer is hot inside the loop (Issue #5.1).
        static IrModule BuildDenseLoop()
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("dense_loop", IrType.I64, IrType.I64, IrType.I64);
            var heapBuf = new BufferId(0);
            var baseOff = fn.ToI32(fn.ArgI64(0));
            var locFuel = fn.DeclareLocalI32();
            fn.StoreLocal(locFuel, fn.ToI32(fn.ArgI64(1)));
            var locS = fn.DeclareLocalI32();
            var locI = fn.DeclareLocalI32();
            var locArrBase = fn.DeclareLocalI32();
            var locArrLen = fn.DeclareLocalI32();
            var locElem = fn.DeclareLocalI32();
            var locCold1 = fn.DeclareLocalI32();
            var locCold2 = fn.DeclareLocalI32();
            var locRet = fn.DeclareLocalI64();
            var lblLoop = fn.DefineLabel();
            var lblExit = fn.DefineLabel();

            fn.StoreLocal(locS, fn.ConstI32(0));
            fn.StoreLocal(locI, fn.ConstI32(0));
            fn.StoreLocal(locArrBase, fn.ConstI32(16));
            fn.StoreLocal(locArrLen, fn.ConstI32(32));
            fn.StoreLocal(locCold1, fn.BufLoadI32(heapBuf, baseOff));
            fn.StoreLocal(locCold2, fn.BufLoadI32(heapBuf, fn.Add(baseOff, fn.ConstI32(4))));

            fn.MarkLabel(lblLoop);
            var idx = fn.LoadLocal(locI);
            fn.If(fn.GeS(idx, fn.LoadLocal(locArrLen)), () => { fn.StoreLocal(locRet, fn.ConstI64(1)); fn.Jump(lblExit); });
            var elem = fn.BufLoadI32(heapBuf, fn.Add(fn.LoadLocal(locArrBase), fn.Shl(idx, fn.ConstI32(2))));
            fn.StoreLocal(locElem, elem);
            fn.StoreLocal(locS, fn.Add(fn.LoadLocal(locS), fn.Xor(fn.LoadLocal(locElem), idx)));
            fn.StoreLocal(locI, fn.Add(idx, fn.ConstI32(1)));
            var fuel = fn.LoadLocal(locFuel);
            fn.If(fn.LeS(fuel, fn.ConstI32(0)), () => { fn.StoreLocal(locRet, fn.ConstI64(2)); fn.Jump(lblExit); });
            fn.StoreLocal(locFuel, fn.Sub(fuel, fn.ConstI32(1)));
            fn.Jump(lblLoop);

            fn.MarkLabel(lblExit);
            fn.BufStoreI32(heapBuf, baseOff, fn.LoadLocal(locS));
            fn.BufStoreI32(heapBuf, fn.Add(baseOff, fn.ConstI32(4)), fn.Add(fn.LoadLocal(locCold1), fn.LoadLocal(locCold2)));
            fn.Return(fn.Add(fn.LoadLocal(locRet), fn.ToI64(fn.LoadLocal(locS))));
            return mb.Build(verify: true);
        }

        var modes = new[]
        {
            OptimizationOptions.O0,
            OptimizationOptions.O1,
            OptimizationOptions.O2,
            OptimizationOptions.O3,
            OptimizationOptions.Os,
            OptimizationOptions.Oz,
            OptimizationOptions.O2 with { EnableLocalForwarding = false },
            OptimizationOptions.O2 with { OmitFramePointer = false },
            OptimizationOptions.O2 with { RegisterAllocation = RegisterAllocationMode.LocalCacheAndPinning },
        };

        var nested7 = BuildOsrNestedLoop(extraColdLocals: 0, outerLimit: 25, innerLimit: 40);
        var nested9 = BuildOsrNestedLoop(extraColdLocals: 2, outerLimit: 25, innerLimit: 40);
        var dense = BuildDenseLoop();

        // Cross-target codegen smoke checks (SysV x64, Win64 x64, ARM64, Wasm)
        foreach (var mod in new[] { nested7, nested9, dense })
        {
            foreach (var opt in new[] { OptimizationOptions.O1, OptimizationOptions.O2, OptimizationOptions.O2 with { OmitFramePointer = false } })
            {
                IrVerifier.Verify(JitCompiler.OptimizeIr(mod, opt));
                Assert.NotEmpty(JitCompiler.EmitX64MachineCode(mod, windowsAbi: false, opt));
                Assert.NotEmpty(JitCompiler.EmitX64MachineCode(mod, windowsAbi: true, opt));
                Assert.NotEmpty(JitCompiler.EmitArm64MachineCode(mod, opt));
                Assert.NotEmpty(JitCompiler.EmitWasmModule(mod, opt));
            }
        }

        if (!JitCompiler.IsNativeJitSupported) return;

        // Test normal completion, overflow bailout, and fuel exhaustion bailout against Interpreter.
        var nestedCases = new (int InitS, long Fuel)[]
        {
            (0, 10_000),              // completes normally
            (int.MaxValue - 5, 10_000), // triggers int32 overflow bailout (pc=100)
            (0, 17),                  // triggers fuel bailout (pc=102)
        };

        foreach (var mod in new[] { nested7, nested9 })
        {
            using var interp = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.Interpreter });
            using var interpH = interp.CreateHandle("osr_nested");

            foreach (var opt in modes)
            {
                using var jit = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
                using var jitH = jit.CreateHandle("osr_nested");

                foreach (var (initS, fuel) in nestedCases)
                {
                    byte[] expBuf = new byte[64];
                    byte[] actBuf = new byte[64];
                    BitConverter.TryWriteBytes(expBuf.AsSpan(0, 4), initS);
                    BitConverter.TryWriteBytes(expBuf.AsSpan(20, 4), 123);
                    BitConverter.TryWriteBytes(expBuf.AsSpan(24, 4), 456);
                    expBuf.CopyTo(actBuf, 0);

                    long exp = interpH.InvokeWithBytes(expBuf, 0, fuel);
                    long act = jitH.InvokeWithBytes(actBuf, 0, fuel);
                    Assert.Equal(exp, act);
                    Assert.Equal(expBuf, actBuf);
                }
            }
        }

        // Dense loop parity across all modes (full run and fuel bailout).
        using var denseInterp = JitCompiler.Compile(dense, new CompilationOptions { Backend = JitBackendKind.Interpreter });
        using var denseInterpH = denseInterp.CreateHandle("dense_loop");
        foreach (var opt in modes)
        {
            using var denseJit = JitCompiler.Compile(dense, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
            using var denseJitH = denseJit.CreateHandle("dense_loop");
            foreach (long fuel in new[] { 1000L, 10L })
            {
                byte[] expBuf = new byte[16 + 32 * 4];
                byte[] actBuf = new byte[16 + 32 * 4];
                for (int i = 0; i < 36; i++)
                    BitConverter.TryWriteBytes(expBuf.AsSpan(i * 4, 4), i * 17 + 3);
                expBuf.CopyTo(actBuf, 0);

                long exp = denseInterpH.InvokeWithBytes(expBuf, 0, fuel);
                long act = denseJitH.InvokeWithBytes(actBuf, 0, fuel);
                Assert.Equal(exp, act);
                Assert.Equal(expBuf, actBuf);
            }
        }
    }

    [Fact]
    public void PinnedLocalAliasing_AdversarialEdgeCases_MatchesInterpreter()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        // 1. Multi-use value followed by StoreLocal(locA), where locA is overwritten before the value's last use:
        //    must NOT alias locA, must preserve the original value!
        var mb = new IrModuleBuilder();
        {
            var fn = mb.DefineFunction("store_overwrite_before_last_use", IrType.I32, IrType.I32);
            var a = fn.ArgI32(0);
            var locA = fn.DeclareLocalI32();
            var locB = fn.DeclareLocalI32();
            var v1 = fn.Add(a, fn.ConstI32(10));
            fn.StoreLocal(locA, v1);
            fn.StoreLocal(locB, fn.Add(v1, fn.ConstI32(1)));
            fn.StoreLocal(locA, fn.ConstI32(999)); // overwrites locA before v1's last use!
            fn.Return(fn.Add(v1, fn.Add(fn.LoadLocal(locA), fn.LoadLocal(locB))));
        }

        // 2. LoadLocal(locI) before inner loop where inner loop mutates locI (must NOT alias locI across loop!).
        {
            var fn = mb.DefineFunction("loop_mutates_loaded_local", IrType.I32, IrType.I32);
            var locI = fn.DeclareLocalI32();
            var locAcc = fn.DeclareLocalI32();
            var lblLoop = fn.DefineLabel();
            fn.StoreLocal(locI, fn.ArgI32(0));
            fn.StoreLocal(locAcc, fn.ConstI32(0));
            var snap = fn.LoadLocal(locI);
            fn.MarkLabel(lblLoop);
            fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), snap)); // must always add initial snapshot!
            fn.StoreLocal(locI, fn.Sub(fn.LoadLocal(locI), fn.ConstI32(1)));
            fn.BranchIfTrue(fn.GtS(fn.LoadLocal(locI), fn.ConstI32(0)), lblLoop);
            fn.Return(fn.Add(fn.LoadLocal(locAcc), snap));
        }

        // 3. LoadLocal(locX) spanning a label that has a predecessor BEFORE the LoadLocal (external entry into span):
        //    must NOT alias locX!
        {
            var fn = mb.DefineFunction("external_jump_into_span", IrType.I32, IrType.I32);
            var a = fn.ArgI32(0);
            var locX = fn.DeclareLocalI32();
            var lblMid = fn.DefineLabel();
            var lblEnd = fn.DefineLabel();
            fn.StoreLocal(locX, fn.ConstI32(50));
            var v0 = fn.LoadLocal(locX);
            fn.If(fn.Eq(a, fn.ConstI32(0)), () =>
            {
                fn.StoreLocal(locX, fn.ConstI32(77));
                fn.Jump(lblMid);
            });
            fn.StoreLocal(locX, fn.ConstI32(10));
            fn.MarkLabel(lblMid);
            fn.If(fn.LtS(a, fn.ConstI32(0)), () => fn.Jump(lblEnd));
            fn.StoreLocal(locX, fn.Add(v0, fn.LoadLocal(locX)));
            fn.MarkLabel(lblEnd);
            fn.Return(fn.Add(v0, fn.LoadLocal(locX)));
        }

        var mod = mb.Build(verify: true);
        using var interp = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.Interpreter });
        foreach (var opt in new[] { OptimizationOptions.O1, OptimizationOptions.O2, OptimizationOptions.O2 with { OmitFramePointer = false } })
        {
            using var jit = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
            foreach (int x in new[] { -2, 0, 1, 5 })
            {
                Assert.Equal(interp.GetFunction("store_overwrite_before_last_use").InvokeI32(x), jit.GetFunction("store_overwrite_before_last_use").InvokeI32(x));
                Assert.Equal(interp.GetFunction("loop_mutates_loaded_local").InvokeI32(Math.Max(1, x + 3)), jit.GetFunction("loop_mutates_loaded_local").InvokeI32(Math.Max(1, x + 3)));
                Assert.Equal(interp.GetFunction("external_jump_into_span").InvokeI32(x), jit.GetFunction("external_jump_into_span").InvokeI32(x));
            }
        }
    }

    private static (int? Val, TrapKind Trap) InvokeCatchTrap(Func<int> action)
    {
        try
        {
            return (action(), TrapKind.None);
        }
        catch (JitTrapException ex)
        {
            return (null, ex.Trap);
        }
    }
}
