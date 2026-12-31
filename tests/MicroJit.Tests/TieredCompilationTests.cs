using System.Diagnostics.Metrics;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public class TieredCompilationTests
{
    private static IrModule BuildAcyclicAndLoopModule()
    {
        var mb = new IrModuleBuilder();

        // fn 0: acyclic F64 expression (x * x + y * y) -> starts at O0 (no Direct-ABI), promotes to O2 (Direct-ABI + lazy BatchSimd!)
        var fAcyclic = mb.DefineFunction("acyclic_f64", IrType.F64, IrType.F64, IrType.F64);
        var x = fAcyclic.ArgF64(0);
        var y = fAcyclic.ArgF64(1);
        fAcyclic.Return(fAcyclic.Add(fAcyclic.Mul(x, x), fAcyclic.Mul(y, y)));

        // fn 1: counted loop sum(0..n-1) -> starts at O1 (LoopInitialTier), promotes to O2
        var fLoop = mb.DefineFunction("counted_loop", IrType.I32, IrType.I32);
        var locI = fLoop.DeclareLocalI32();
        var locS = fLoop.DeclareLocalI32();
        fLoop.StoreLocal(locI, fLoop.ConstI32(0));
        fLoop.StoreLocal(locS, fLoop.ConstI32(0));
        var lblHdr = fLoop.DefineLabel();
        var lblDone = fLoop.DefineLabel();
        fLoop.MarkLabel(lblHdr);
        fLoop.CheckFuel(1);
        var iv = fLoop.LoadLocal(locI);
        fLoop.BranchIfTrue(fLoop.GeS(iv, fLoop.ArgI32(0)), lblDone);
        fLoop.StoreLocal(locS, fLoop.Add(fLoop.LoadLocal(locS), iv));
        fLoop.StoreLocal(locI, fLoop.Add(iv, fLoop.ConstI32(1)));
        fLoop.Jump(lblHdr);
        fLoop.MarkLabel(lblDone);
        fLoop.Return(fLoop.LoadLocal(locS));

        return mb.Build();
    }

    [Fact]
    public void DefaultRyuJitTiering_AcyclicStartsAtO0_LoopStartsAtO1_PromotesIndependentlyToO2()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ir = BuildAcyclicAndLoopModule();
        using var mod = JitCompiler.Compile(ir, new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 16,
                BackgroundCompilation = false,
            },
        });

        var fAcyclic = mod.GetFunction("acyclic_f64");
        var fLoop = mod.GetFunction("counted_loop");

        // RyuJIT-style starting tiers: acyclic -> O0 (no Direct-ABI yet), loop -> O1
        Assert.Equal(OptimizationLevel.O0, fAcyclic.CurrentOptimizationLevel);
        Assert.False(fAcyclic.UsesDirectF64Abi);
        Assert.False(fAcyclic.CanCompileSimdBatchKernel);
        Assert.Equal(OptimizationLevel.O1, fLoop.CurrentOptimizationLevel);

        int initialCodeBytes = mod.MachineCodeBytes;
        Assert.True(initialCodeBytes > 0);

        // Warm up only acyclic function past HotThreshold=16
        for (int i = 0; i < 16; i++)
            Assert.Equal(i * i + 4.0, fAcyclic.InvokeF64(i, 2.0));

        // Acyclic promoted to O2 (unlocking Direct-ABI + Lazy BatchSimd!), while cold loop stays at O1!
        Assert.Equal(OptimizationLevel.O2, fAcyclic.CurrentOptimizationLevel);
        Assert.True(fAcyclic.UsesDirectF64Abi);
        Assert.True(fAcyclic.CanCompileSimdBatchKernel);
        Assert.Equal(OptimizationLevel.O1, fLoop.CurrentOptimizationLevel);
        Assert.True(mod.MachineCodeBytes > initialCodeBytes);

        // Verify post-promotion Direct-ABI execution is exact
        Assert.Equal(25.0, fAcyclic.InvokeF64(3.0, 4.0));

        // Now warm up loop function past HotThreshold=16
        for (int i = 0; i < 16; i++)
            Assert.Equal(45, fLoop.InvokeI32(10));

        Assert.Equal(OptimizationLevel.O2, fLoop.CurrentOptimizationLevel);
        Assert.Equal(190, fLoop.InvokeI32(20));
    }

    [Fact]
    public void ThreeStepAndScorchingO3_PromotesThroughO0_O1_O2_O3()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ir = BuildAcyclicAndLoopModule();
        using var mod = JitCompiler.Compile(ir, new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.O0,
                LoopInitialTier = ExecutionTier.O1,
                TargetOptimization = OptimizationOptions.O3,
                WarmThreshold = 5,
                HotThreshold = 15,
                ScorchingThreshold = 30,
                BackgroundCompilation = false,
            },
        });

        var fn = mod.GetFunction("acyclic_f64");
        Assert.Equal(OptimizationLevel.O0, fn.CurrentOptimizationLevel);

        // Calls 1..5 -> promotes to O1
        for (int i = 0; i < 5; i++)
            Assert.Equal(13.0, fn.InvokeF64(2.0, 3.0));
        Assert.Equal(OptimizationLevel.O1, fn.CurrentOptimizationLevel);
        Assert.True(fn.UsesDirectF64Abi);
        Assert.False(fn.HasSimdBatchKernel); // O1 is Lazy

        // Calls 6..15 -> promotes to O2
        for (int i = 0; i < 10; i++)
            Assert.Equal(13.0, fn.InvokeF64(2.0, 3.0));
        Assert.Equal(OptimizationLevel.O2, fn.CurrentOptimizationLevel);
        Assert.False(fn.HasSimdBatchKernel); // O2 is Lazy

        // Calls 16..30 -> promotes to O3 (Eager BatchSimd!)
        for (int i = 0; i < 15; i++)
            Assert.Equal(13.0, fn.InvokeF64(2.0, 3.0));
        Assert.Equal(OptimizationLevel.O3, fn.CurrentOptimizationLevel);
        Assert.True(fn.HasSimdBatchKernel); // O3 eagerly compiles BatchSimd!
        Assert.Equal(25.0, fn.InvokeF64(3.0, 4.0));
    }

    [Fact]
    public void InterpreterInitialTier_ZeroInitialCodeBytes_PromotesToNative_IncludingCrossFunctionAndMutualRecursion()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        // Module with mutual recursion (is_even <-> is_odd) AND an independent cold leaf
        var mb = new IrModuleBuilder();
        var fEven = mb.DefineFunction("is_even", IrType.I32, IrType.I32);
        var fOdd = mb.DefineFunction("is_odd", IrType.I32, IrType.I32);
        var fCold = mb.DefineFunction("cold_leaf", IrType.I32, IrType.I32);

        // is_even(n): n == 0 ? 1 : is_odd(n - 1)
        var eZero = fEven.DefineLabel();
        fEven.CheckFuel(1);
        fEven.BranchIfTrue(fEven.Eq(fEven.ArgI32(0), fEven.ConstI32(0)), eZero);
        fEven.Return(fEven.CallLocalI32(new FuncId(fOdd.Id), fEven.Sub(fEven.ArgI32(0), fEven.ConstI32(1)).AsValue()));
        fEven.MarkLabel(eZero);
        fEven.Return(fEven.ConstI32(1));

        // is_odd(n): n == 0 ? 0 : is_even(n - 1)
        var oZero = fOdd.DefineLabel();
        fOdd.CheckFuel(1);
        fOdd.BranchIfTrue(fOdd.Eq(fOdd.ArgI32(0), fOdd.ConstI32(0)), oZero);
        fOdd.Return(fOdd.CallLocalI32(new FuncId(fEven.Id), fOdd.Sub(fOdd.ArgI32(0), fOdd.ConstI32(1)).AsValue()));
        fOdd.MarkLabel(oZero);
        fOdd.Return(fOdd.ConstI32(0));

        // cold_leaf(n): n + 7
        fCold.Return(fCold.Add(fCold.ArgI32(0), fCold.ConstI32(7)));

        using var mod = JitCompiler.Compile(mb.Build(), new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.Interpreter,
                LoopInitialTier = ExecutionTier.Interpreter,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 8,
                BackgroundCompilation = false,
            },
        });

        Assert.Equal(JitBackendKind.NativeJit, mod.ActiveBackend);
        // Zero native machine code emitted at startup!
        Assert.Equal(0, mod.MachineCodeBytes);

        var fnEven = mod.GetFunction("is_even");
        var fnOdd = mod.GetFunction("is_odd");
        var fnCold = mod.GetFunction("cold_leaf");

        // Run 7 calls in interpreter -> still 0 code bytes
        for (int i = 0; i < 7; i++)
            Assert.Equal(1, fnEven.InvokeI32(10));
        Assert.Equal(0, mod.MachineCodeBytes);

        // 8th call promotes is_even AND its mutually-recursive callee is_odd atomically!
        Assert.Equal(0, fnEven.InvokeI32(11));
        Assert.True(mod.MachineCodeBytes > 0);
        Assert.Equal(OptimizationLevel.O2, fnEven.CurrentOptimizationLevel);
        Assert.Equal(OptimizationLevel.O2, fnOdd.CurrentOptimizationLevel);
        // Uncalled cold_leaf remains uncompiled at O0!
        Assert.Equal(OptimizationLevel.O0, fnCold.CurrentOptimizationLevel);

        // Verify native mutual recursion works seamlessly
        Assert.Equal(1, fnEven.InvokeI32(20));
        Assert.Equal(0, fnEven.InvokeI32(21));
        Assert.Equal(1, fnOdd.InvokeI32(21));
        Assert.Equal(0, fnOdd.InvokeI32(20));

        // Cold leaf still runs accurately in interpreter until hot
        Assert.Equal(17, fnCold.InvokeI32(10));
    }

    [Fact]
    public void ActiveExecutionSessionAndHandle_ObserveMidFlightPromotion_O0StdAbi_To_O2DirectAbi()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ir = BuildAcyclicAndLoopModule();
        using var mod = JitCompiler.Compile(ir, new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 10,
                BackgroundCompilation = false,
            },
        });

        using var session = mod.CreateSession("acyclic_f64");
        using var handle = mod.CreateHandle("acyclic_f64");

        Assert.Equal(OptimizationLevel.O0, session.CurrentOptimizationLevel);
        Assert.Equal(OptimizationLevel.O0, handle.CurrentOptimizationLevel);

        // First 6 calls on session, next 4 on handle -> reaches HotThreshold=10 mid-session!
        for (int i = 0; i < 6; i++)
            Assert.Equal(i * i + 1.0, session.InvokeF64(i, 1.0));
        Assert.Equal(OptimizationLevel.O0, session.CurrentOptimizationLevel);

        for (int i = 0; i < 4; i++)
            Assert.Equal(i * i + 9.0, handle.InvokeF64(i, 3.0));

        // Both the already-open session and handle immediately observe O2 Direct-ABI!
        Assert.Equal(OptimizationLevel.O2, session.CurrentOptimizationLevel);
        Assert.Equal(OptimizationLevel.O2, handle.CurrentOptimizationLevel);
        Assert.True(mod.GetFunction("acyclic_f64").UsesDirectF64Abi);

        // Continue invoking through BOTH already-open session & handle after promotion
        for (int i = 0; i < 50; i++)
        {
            Assert.Equal(i * i + 16.0, session.InvokeF64(i, 4.0));
            Assert.Equal(i * i + 25.0, handle.InvokeF64(i, 5.0));
        }
    }

    [Fact]
    public void CrossFunctionCallLocal_HotCalleeInColdCallerLoop_PromotesWithoutDirectManagedCall()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        // Caller calls callee 50 times in a loop; caller is invoked only ONCE from C#,
        // yet callee's counter expires via CallLocal and promotes to O2!
        var mb = new IrModuleBuilder();
        var fCallee = mb.DefineFunction("hot_callee", IrType.I32, IrType.I32);
        fCallee.Return(fCallee.Add(fCallee.Mul(fCallee.ArgI32(0), fCallee.ConstI32(3)), fCallee.ConstI32(1)));

        var fCaller = mb.DefineFunction("cold_caller", IrType.I32, IrType.I32);
        var locI = fCaller.DeclareLocalI32();
        var locS = fCaller.DeclareLocalI32();
        fCaller.StoreLocal(locI, fCaller.ConstI32(0));
        fCaller.StoreLocal(locS, fCaller.ConstI32(0));
        var lblHdr = fCaller.DefineLabel();
        var lblDone = fCaller.DefineLabel();
        fCaller.MarkLabel(lblHdr);
        fCaller.CheckFuel(1);
        var iv = fCaller.LoadLocal(locI);
        fCaller.BranchIfTrue(fCaller.GeS(iv, fCaller.ArgI32(0)), lblDone);
        var v = fCaller.CallLocalI32(new FuncId(fCallee.Id), iv.AsValue());
        fCaller.StoreLocal(locS, fCaller.Add(fCaller.LoadLocal(locS), v));
        fCaller.StoreLocal(locI, fCaller.Add(iv, fCaller.ConstI32(1)));
        fCaller.Jump(lblHdr);
        fCaller.MarkLabel(lblDone);
        fCaller.Return(fCaller.LoadLocal(locS));

        using var mod = JitCompiler.Compile(mb.Build(), new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 20,
                BackgroundCompilation = false,
            },
        });

        var caller = mod.GetFunction("cold_caller");
        var callee = mod.GetFunction("hot_callee");

        Assert.Equal(OptimizationLevel.O1, caller.CurrentOptimizationLevel); // has loop
        Assert.Equal(OptimizationLevel.O0, callee.CurrentOptimizationLevel); // acyclic

        // Single call to cold_caller loops 50 times calling hot_callee!
        int expected = 0;
        for (int i = 0; i < 50; i++) expected += i * 3 + 1;

        Assert.Equal(expected, caller.InvokeI32(50));

        // Caller stays at O1 (called once), while callee promoted to O2!
        Assert.Equal(OptimizationLevel.O1, caller.CurrentOptimizationLevel);
        Assert.Equal(OptimizationLevel.O2, callee.CurrentOptimizationLevel);

        // Second call to cold_caller calls the newly promoted O2 callee through ctx.LocalFunctions[1]
        Assert.Equal(expected, caller.InvokeI32(50));
    }

    [Fact]
    public void DefaultRyuJitTiering_SelfRecursiveCallLocal_StartsAtLoopInitialTier_AndPromotesToO2()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        // Non-tail self-recursive fib(n): n <= 1 ? n : fib(n - 1) + fib(n - 2)
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("fib", IrType.I32, IrType.I32);
        var n = fn.ArgI32(0);
        var lblRec = fn.DefineLabel();
        fn.BranchIfTrue(fn.GtS(n, fn.ConstI32(1)), lblRec);
        fn.Return(n);
        fn.MarkLabel(lblRec);
        var a = fn.CallLocalI32(new FuncId(fn.Id), fn.Sub(n, fn.ConstI32(1)).AsValue());
        var b = fn.CallLocalI32(new FuncId(fn.Id), fn.Sub(n, fn.ConstI32(2)).AsValue());
        fn.Return(fn.Add(a, b));

        var ir = mb.Build();
        using var mod = JitCompiler.Compile(ir, new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 16,
                BackgroundCompilation = false,
            },
        });

        var fib = mod.GetFunction("fib");
        // Self-recursive CallLocal must start at LoopInitialTier (O1), not O0!
        Assert.Equal(OptimizationLevel.O1, fib.CurrentOptimizationLevel);

        // Single call fib(10) executes 177 internal invocations, expiring HotThreshold=16 on return
        Assert.Equal(55, fib.InvokeI32(10));
        Assert.Equal(OptimizationLevel.O2, fib.CurrentOptimizationLevel);
        Assert.Equal(6765, fib.InvokeI32(20));
    }

    [Fact]
    public void InvokeBatch_PromotesTierAndUnlocksLazySimdBatchKernel()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        // Diamond branch expression: cannot vectorize at O0/O1, becomes Select at O2 -> unlocks BatchSimd!
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("relu", IrType.F64, IrType.F64);
        var loc = fn.DeclareLocalF64();
        var lblNeg = fn.DefineLabel();
        var lblMerge = fn.DefineLabel();
        var x = fn.ArgF64(0);
        fn.BranchIfTrue(fn.Lt(x, fn.ConstF64(0.0)), lblNeg);
        fn.StoreLocal(loc, x);
        fn.Jump(lblMerge);
        fn.MarkLabel(lblNeg);
        fn.StoreLocal(loc, fn.ConstF64(0.0));
        fn.MarkLabel(lblMerge);
        fn.Return(fn.LoadLocal(loc));

        using var mod = JitCompiler.Compile(mb.Build(), new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 32,
                BackgroundCompilation = false,
            },
        });

        var relu = mod.GetFunction("relu");
        Assert.Equal(OptimizationLevel.O0, relu.CurrentOptimizationLevel);
        Assert.False(relu.HasSimdBatchKernel);

        double[] input = new double[64];
        double[] output = new double[64];
        for (int i = 0; i < input.Length; i++)
            input[i] = i - 32.0;

        // Single batch of 64 >= HotThreshold(32) promotes to O2 AND unlocks & runs SIMD batch kernel!
        relu.InvokeBatch(input, output);

        Assert.Equal(OptimizationLevel.O2, relu.CurrentOptimizationLevel);
        Assert.True(relu.HasSimdBatchKernel);
        for (int i = 0; i < input.Length; i++)
            Assert.Equal(Math.Max(0.0, input[i]), output[i]);
    }

    [Fact]
    public async Task BackgroundTiering_WaitForPendingTierUpsAsync_RetainIrFalseReclamation_And_Metrics()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ct = TestContext.Current.CancellationToken;
        long recordedPromotions = 0;
        var promotionPairs = new List<(string From, string To)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, ml) =>
        {
            if (instrument.Meter.Name == JitMetrics.MeterName && instrument.Name == JitMetrics.TierPromotionsInstrument)
                ml.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            if (inst.Name == JitMetrics.TierPromotionsInstrument)
            {
                string from = "", to = "";
                foreach (var kv in tags)
                {
                    if (kv.Key == "microjit.from_level") from = kv.Value?.ToString() ?? "";
                    if (kv.Key == "microjit.to_level") to = kv.Value?.ToString() ?? "";
                }
                lock (promotionPairs)
                {
                    recordedPromotions += val;
                    promotionPairs.Add((from, to));
                }
            }
        });
        JitMetrics.Initialize();
        listener.Start();

        var ir = BuildAcyclicAndLoopModule();
        using var mod = JitCompiler.Compile(ir, new CompilationOptions
        {
            Backend = JitBackendKind.NativeJit,
            RetainIr = false,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 8,
                BackgroundCompilation = true,
                MaxConcurrentCompilations = 2,
            },
        });

        // Public RetainIr=false is honored immediately, while internal tier source IR is retained until all functions hit max tier.
        Assert.False(mod.HasRetainedIr);
        Assert.True(mod.HasTierSourceIr);

        var fAcyclic = mod.GetFunction("acyclic_f64");
        var fLoop = mod.GetFunction("counted_loop");

        for (int i = 0; i < 12; i++)
        {
            Assert.Equal(25.0, fAcyclic.InvokeF64(3.0, 4.0));
            Assert.Equal(45, fLoop.InvokeI32(10));
        }

        await mod.WaitForPendingTierUpsAsync(ct);

        Assert.Equal(OptimizationLevel.O2, fAcyclic.CurrentOptimizationLevel);
        Assert.Equal(OptimizationLevel.O2, fLoop.CurrentOptimizationLevel);
        // Once all functions reach final tier with RetainIr=false, internal source IR is automatically reclaimed!
        Assert.False(mod.HasTierSourceIr);

        Assert.True(recordedPromotions >= 2, $"Expected >= 2 recorded tier promotions, got {recordedPromotions}");
        lock (promotionPairs)
        {
            Assert.Contains(promotionPairs, p => p.From == "o0" && p.To == "o2");
            Assert.Contains(promotionPairs, p => p.From == "o1" && p.To == "o2");
        }
    }

    [Fact]
    public async Task ConcurrentStress_BackgroundTierUp_WithActiveCalls_ModuleDispose_AndScopedCodeArenaDispose()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ct = TestContext.Current.CancellationToken;
        var ir = BuildAcyclicAndLoopModule();

        // Stress 1: 8 concurrent threads invoking via one-shot, ExecutionSession, and shared ExecutionHandle
        // while background tier-ups run and module is disposed mid-flight.
        for (int round = 0; round < 6; round++)
        {
            using var arena = new CodeArena(slabSizeBytes: 32 * 1024);
            var mod = JitCompiler.Compile(ir, new CompilationOptions
            {
                Backend = JitBackendKind.NativeJit,
                CodeArena = arena,
                RetainIr = false,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    InitialTier = round % 2 == 0 ? ExecutionTier.O0 : ExecutionTier.Interpreter,
                    LoopInitialTier = round % 2 == 0 ? ExecutionTier.O1 : ExecutionTier.Interpreter,
                    TargetOptimization = OptimizationOptions.O3,
                    WarmThreshold = 4,
                    HotThreshold = 12,
                    ScorchingThreshold = 28,
                    BackgroundCompilation = true,
                    MaxConcurrentCompilations = 2,
                },
            });

            using var sharedHandle = mod.CreateHandle("acyclic_f64");
            var tasks = new Task[8];
            for (int t = 0; t < tasks.Length; t++)
            {
                int tid = t;
                tasks[t] = Task.Run(() =>
                {
                    using var session = mod.CreateSession(tid % 2 == 0 ? "acyclic_f64" : "counted_loop");
                    for (int i = 0; i < 60; i++)
                    {
                        if (tid % 2 == 0)
                        {
                            double r1 = session.InvokeF64(tid, i);
                            double r2 = sharedHandle.InvokeF64(tid, i);
                            Assert.Equal(tid * tid + i * i, r1);
                            Assert.Equal(tid * tid + i * i, r2);
                        }
                        else
                        {
                            int n = (i % 15) + 1;
                            int expected = n * (n - 1) / 2;
                            Assert.Equal(expected, session.InvokeI32(n));
                        }
                    }
                }, ct);
            }

            await Task.WhenAll(tasks);
            await mod.WaitForPendingTierUpsAsync(ct);
            sharedHandle.Dispose();
            mod.Dispose();
            Assert.Equal(0, mod.ActiveExecutionCount);
        }

        // Stress 2: Scoped CodeArena disposed BEFORE tier-up triggers -> must gracefully keep running at initial tier!
        using (var earlyArena = new CodeArena(slabSizeBytes: 16 * 1024))
        {
            using var mod = JitCompiler.Compile(ir, new CompilationOptions
            {
                Backend = JitBackendKind.NativeJit,
                CodeArena = earlyArena,
                Tiering = TieringOptions.Default with
                {
                    HotThreshold = 4,
                    BackgroundCompilation = false,
                },
            });

            earlyArena.Dispose(); // Disposes arena for future allocations while existing slab stays ref-counted alive!
            var fn = mod.GetFunction("acyclic_f64");
            for (int i = 0; i < 20; i++)
                Assert.Equal(i * i + 4.0, fn.InvokeF64(i, 2.0));
        }
    }

    [Fact]
    public async Task JitExpression_WithTieringOptions_PromotesAndMatchesResults()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ct = TestContext.Current.CancellationToken;
        var x = JitExpression.Parameter<double>("x");
        var y = JitExpression.Parameter<double>("y");
        var expr = JitExpression.Func<double, double, double>(x * x + y * y + 2.0 * x * y, x, y);

        using var compiled = expr.Compile(new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with
            {
                HotThreshold = 8,
                BackgroundCompilation = true,
            },
        });

        Assert.Equal(OptimizationLevel.O0, compiled.CurrentOptimizationLevel);
        for (int i = 0; i < 20; i++)
            Assert.Equal((i + 3.0) * (i + 3.0), compiled.Delegate(i, 3.0), precision: 10);

        await compiled.WaitForPendingTierUpsAsync(ct);
        Assert.Equal(OptimizationLevel.O2, compiled.CurrentOptimizationLevel);
        Assert.Equal(100.0, compiled.Delegate(4.0, 6.0), precision: 10);
    }

    [Fact]
    public async Task DifferentialFuzzing_TieredSyncAndBackground_MatchesUnoptimizedInterpreter()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(0x71E2_2026);
        for (int prog = 0; prog < 40; prog++)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("fuzz_tier", IrType.I64, IrType.I64, IrType.I64);
            var locAcc = fn.DeclareLocalI64();
            var locI = fn.DeclareLocalI32();
            fn.StoreLocal(locAcc, fn.ArgI64(0));
            fn.StoreLocal(locI, fn.ConstI32(0));

            bool hasLoop = (prog % 2) == 1;
            IrLabel lblHdr = default, lblEnd = default;
            if (hasLoop)
            {
                lblHdr = fn.DefineLabel();
                lblEnd = fn.DefineLabel();
                fn.MarkLabel(lblHdr);
                fn.CheckFuel(1);
                fn.BranchIfTrue(fn.GeS(fn.LoadLocal(locI), fn.ConstI32(rng.Next(3, 9))), lblEnd);
            }

            var v = fn.LoadLocal(locAcc);
            var b = fn.ArgI64(1);
            int ops = rng.Next(4, 12);
            for (int k = 0; k < ops; k++)
            {
                int kind = rng.Next(7);
                v = kind switch
                {
                    0 => fn.Add(v, b),
                    1 => fn.Sub(v, fn.ConstI64(rng.Next(-50, 50))),
                    2 => fn.Mul(v, fn.ConstI64(rng.Next(2, 10))),
                    3 => fn.Xor(v, fn.Add(b, fn.ConstI64(k))),
                    4 => fn.And(v, fn.ConstI64(0xFFFF_FFFFL)),
                    5 => fn.Select(fn.GtS(v, b), fn.Add(v, fn.ConstI64(7)), fn.Sub(v, fn.ConstI64(3))),
                    _ => fn.Add(v, fn.Shl(fn.And(b, fn.ConstI64(0xFF)), fn.ConstI64(rng.Next(1, 5)))),
                };
            }
            fn.StoreLocal(locAcc, v);

            if (hasLoop)
            {
                fn.StoreLocal(locI, fn.Add(fn.LoadLocal(locI), fn.ConstI32(1)));
                fn.Jump(lblHdr);
                fn.MarkLabel(lblEnd);
            }

            fn.Return(fn.LoadLocal(locAcc));
            var ir = mb.Build();

            using var interp = JitCompiler.Compile(ir, new CompilationOptions
            {
                Backend = JitBackendKind.Interpreter,
                Optimization = OptimizationOptions.O1,
            });

            bool useBg = (prog % 3) == 0;
            bool startInterp = (prog % 4) == 0;
            using var tiered = JitCompiler.Compile(ir, new CompilationOptions
            {
                Backend = JitBackendKind.NativeJit,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    InitialTier = startInterp ? ExecutionTier.Interpreter : ExecutionTier.O0,
                    LoopInitialTier = startInterp ? ExecutionTier.Interpreter : ExecutionTier.O1,
                    TargetOptimization = (prog % 5 == 0) ? OptimizationOptions.O3 : OptimizationOptions.O2,
                    WarmThreshold = (prog % 3 == 1) ? 3 : 0,
                    HotThreshold = 7,
                    ScorchingThreshold = 14,
                    BackgroundCompilation = useBg,
                },
            });

            var iFn = interp.GetFunction("fuzz_tier");
            var tFn = tiered.GetFunction("fuzz_tier");
            using (var sess = tiered.CreateSession("fuzz_tier"))
            {
                for (int call = 0; call < 20; call++)
                {
                    long a0 = rng.Next(-1000, 1000);
                    long a1 = rng.Next(-1000, 1000);
                    long expected = iFn.InvokeI64(a0, a1);
                    long actual = (call % 2 == 0) ? tFn.InvokeI64(a0, a1) : sess.InvokeI64(a0, a1);
                    Assert.Equal(expected, actual);
                }
            }

            await tiered.WaitForPendingTierUpsAsync(ct);
            long finalExp = iFn.InvokeI64(123, -456);
            Assert.Equal(finalExp, tFn.InvokeI64(123, -456));
            using (var sessAfter = tiered.CreateSession("fuzz_tier"))
                Assert.Equal(finalExp, sessAfter.InvokeI64(123, -456));
        }
    }
}
