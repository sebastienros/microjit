using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.Arm;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class MemorySafetyAndLifetimeTests
{
    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void BufferAndDataTraps_AllInvalidAccessesCaughtCleanly(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var dataId = mb.AddConstData([1, 2, 3, 4]);

        var fRead = mb.DefineFunction("read_i32", IrType.I32, IrType.I32);
        fRead.Return(fRead.BufLoadI32(new BufferId(0), fRead.ArgI32(0)));

        var fWrite = mb.DefineFunction("write_u8", IrType.I32, IrType.I32, IrType.I32);
        fWrite.BufStoreU8(new BufferId(0), fWrite.ArgI32(0), fWrite.ArgI32(1));
        fWrite.Return(fWrite.ConstI32(1));

        var fData = mb.DefineFunction("read_data_i64", IrType.I64, IrType.I32);
        fData.Return(fData.DataLoadI64(dataId, fData.ArgI32(0)));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        var read = cm.GetFunction("read_i32");
        var write = cm.GetFunction("write_u8");
        var rdata = cm.GetFunction("read_data_i64");

        byte[] buf = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 4242);
        Assert.Equal(4242L, read.InvokeWithReadOnlyBytes(buf, 4));

        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => read.InvokeWithReadOnlyBytes(buf, 5));
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => read.InvokeWithReadOnlyBytes(buf, -1));
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => read.InvokeWithReadOnlyBytes(buf, int.MaxValue));
        BackendTestData.AssertTrap(TrapKind.InvalidBufferId, () => read.InvokeI32(0));
        BackendTestData.AssertTrap(TrapKind.ReadOnlyBuffer, () => write.InvokeWithReadOnlyBytes(buf, 0, 1));
        BackendTestData.AssertTrap(TrapKind.DataOutOfBounds, () => rdata.InvokeI64(0)); // 4-byte data, 8-byte load
        BackendTestData.AssertTrap(TrapKind.DataOutOfBounds, () => rdata.InvokeI64(-1));
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void DivisionAndRemainder_ZeroAndIntMinOverflowTrap(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var d32 = mb.DefineFunction("d32", IrType.I32, IrType.I32, IrType.I32); d32.Return(d32.DivS(d32.ArgI32(0), d32.ArgI32(1)));
        var r32 = mb.DefineFunction("r32", IrType.I32, IrType.I32, IrType.I32); r32.Return(r32.RemS(r32.ArgI32(0), r32.ArgI32(1)));
        var d64 = mb.DefineFunction("d64", IrType.I64, IrType.I64, IrType.I64); d64.Return(d64.DivS(d64.ArgI64(0), d64.ArgI64(1)));
        var r64 = mb.DefineFunction("r64", IrType.I64, IrType.I64, IrType.I64); r64.Return(r64.RemS(r64.ArgI64(0), r64.ArgI64(1)));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        BackendTestData.AssertTrap(TrapKind.DivideByZero, () => cm.GetFunction("d32").InvokeI32(10, 0));
        BackendTestData.AssertTrap(TrapKind.DivideByZero, () => cm.GetFunction("r32").InvokeI32(10, 0));
        BackendTestData.AssertTrap(TrapKind.IntegerOverflow, () => cm.GetFunction("d32").InvokeI32(int.MinValue, -1));
        BackendTestData.AssertTrap(TrapKind.IntegerOverflow, () => cm.GetFunction("r32").InvokeI32(int.MinValue, -1));

        BackendTestData.AssertTrap(TrapKind.DivideByZero, () => cm.GetFunction("d64").InvokeI64(10, 0));
        BackendTestData.AssertTrap(TrapKind.DivideByZero, () => cm.GetFunction("r64").InvokeI64(10, 0));
        BackendTestData.AssertTrap(TrapKind.IntegerOverflow, () => cm.GetFunction("d64").InvokeI64(long.MinValue, -1));
        BackendTestData.AssertTrap(TrapKind.IntegerOverflow, () => cm.GetFunction("r64").InvokeI64(long.MinValue, -1));
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void FuelAndRecursionGuards_TrapCleanlyAndSessionRecovers(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var fInf = mb.DefineFunction("inf", IrType.I32);
        var lbl = fInf.DefineLabel();
        fInf.MarkLabel(lbl);
        fInf.CheckFuel(1);
        fInf.Jump(lbl);

        var recId = mb.DeclareFunction("rec", IrType.I32, IrType.I32);
        var fRec = mb.GetBuilder(recId);
        var n = fRec.ArgI32(0);
        var res = fRec.DeclareLocalI32();
        fRec.IfElse(fRec.LeS(n, fRec.ConstI32(0)),
            () => fRec.StoreLocal(res, fRec.ConstI32(1)),
            () => fRec.StoreLocal(res, fRec.Add(fRec.CallLocalI32(recId, fRec.Sub(n, fRec.ConstI32(1)).AsValue()), fRec.ConstI32(1))));
        fRec.Return(fRec.LoadLocal(res));

        using var cm = JitCompiler.Compile(mb.Build(), null, backend);
        BackendTestData.AssertTrap(TrapKind.FuelExhausted, () => cm.GetFunction("inf").InvokeI32(options: new ExecutionOptions { Fuel = 200 }));

        // Verify session recovers cleanly after a StackOverflow trap!
        using var session = cm.CreateSession(recId, new ExecutionOptions { MaxRecursionDepth = 16 });
        Assert.Equal(11, session.InvokeI32(10));
        TrapKind? caughtTrap = null;
        try { session.InvokeI32(50); }
        catch (JitTrapException ex) { caughtTrap = ex.Trap; }
        Assert.Equal(TrapKind.StackOverflow, caughtTrap);
        Assert.Equal(6, session.InvokeI32(5));
    }

    [Fact]
    public async Task ConcurrentDispose_WhileNativeCodeActive_NeverUseAfterFree()
    {
        var ct = TestContext.Current.CancellationToken;
        var mb = new IrModuleBuilder();
        var hPause = mb.DeclareHelper(IrType.I32, IrType.I32);
        var fn = mb.DefineFunction("pause_add", IrType.I32, IrType.I32);
        fn.Return(fn.Add(fn.CallHelperI32(hPause, fn.ArgI32(0).AsValue()), fn.ConstI32(10)));

        using var entered = new ManualResetEventSlim(false);
        using var resume = new ManualResetEventSlim(false);

        var reg = new HostHelperRegistry();
        reg.RegisterI32(x =>
        {
            entered.Set();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(5)));
            return x * 2;
        });

        var cm = JitCompiler.Compile(mb.Build(), reg, JitBackendKind.Auto);
        var f = cm.GetFunction("pause_add");

        var task = Task.Run(() => f.InvokeI32(21), ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(1, cm.ActiveExecutionCount);

        // Dispose while background thread is executing native machine code!
        cm.Dispose();
        Assert.True(cm.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => f.InvokeI32(1));
        Assert.Throws<ObjectDisposedException>(() => cm.CreateSession("pause_add"));

        // Resume background thread: executable page must still be mapped until it exits!
        resume.Set();
        Assert.Equal(52, await task);
        Assert.Equal(0, cm.ActiveExecutionCount);
    }

    [Fact]
    public void ExecutionSession_KeepsModuleAliveUntilSessionDisposed()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("inc", IrType.I32, IrType.I32);
        fn.Return(fn.Add(fn.ArgI32(0), fn.ConstI32(1)));

        var cm = JitCompiler.Compile(mb.Build(), null, JitBackendKind.Auto);
        using (var session = cm.CreateSession("inc"))
        {
            Assert.Equal(1, cm.ActiveExecutionCount);
            cm.Dispose(); // Dispose module while session holds lease
            Assert.True(cm.IsDisposed);
            Assert.Equal(42, session.InvokeI32(41)); // Still valid for the lifetime of the session!
        }

        Assert.Equal(0, cm.ActiveExecutionCount);
        Assert.Throws<ObjectDisposedException>(() => cm.CreateSession("inc"));
    }

    [Fact]
    public void HandleTable_GenerationalProtectionAndGrowth()
    {
        var tbl = new HandleTable(4);
        var handles = new ObjectHandle[32];
        for (int i = 0; i < handles.Length; i++)
            handles[i] = tbl.Alloc($"item-{i}");

        Assert.Equal(32, tbl.LiveCount);
        for (int i = 0; i < handles.Length; i++)
            Assert.Equal($"item-{i}", tbl.Get<string>(handles[i]));

        // Free and reuse slot 0 -> generation bumps so old handle is rejected (ABA protection)
        var oldH0 = handles[0];
        Assert.True(tbl.Free(oldH0));
        Assert.False(tbl.Free(oldH0));
        Assert.False(tbl.TryGet(oldH0, out _));

        var newH0 = tbl.Alloc("replacement");
        Assert.Equal(oldH0.Index, newH0.Index);
        Assert.NotEqual(oldH0.Generation, newH0.Generation);
        Assert.False(tbl.TryGet(oldH0, out _));
        Assert.Throws<InvalidOperationException>(() => tbl.Get<string>(oldH0));
        Assert.Throws<InvalidCastException>(() => tbl.Get<List<int>>(newH0));
        Assert.Equal("replacement", tbl.Get<string>(newH0));

        tbl.Clear();
        Assert.Equal(0, tbl.LiveCount);
        Assert.False(tbl.TryGet(newH0, out _));
    }

    [Fact]
    public void SlabArena_ParallelMultiSlabCompilationAndExecutionStress()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        // Compile > 300 distinct modules concurrently across threads to cross multiple 64 KB dual-mapped slabs
        Parallel.For(0, 320, i =>
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("f", IrType.I64, IrType.I64);
            fn.Return(fn.Add(fn.Mul(fn.ArgI64(0), fn.ConstI64(i + 1)), fn.ConstI64(i)));

            using var cm = JitCompiler.Compile(mb.Build(), null, JitBackendKind.NativeJit);
            Assert.Equal(10L * (i + 1) + i, cm.GetFunction("f").InvokeI64(10));
        });
    }

    [Fact]
    public void MacOS_CoreClrArm64_NeverSelectsUnsafeMapJitStrategy()
    {
        if (!OperatingSystem.IsMacOS()) return;

        Assert.Equal(MacExecutableMemoryCapabilities.IsSupported, JitCompiler.IsNativeJitSupported);

        if (ArmBase.Arm64.IsSupported && RuntimeFeature.IsDynamicCodeCompiled)
        {
            // Calling pthread_jit_write_protect_np(0) from CoreCLR-JIT'd managed code causes SIGBUS on Apple Silicon.
            Assert.NotEqual(MacExecMemoryStrategy.MapJit, MacExecutableMemoryCapabilities.Strategy);
        }
    }

    [Fact]
    public async Task SlabArena_ConcurrentExecutionWhileWritingMultiPageSlabAndStandaloneBlock()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var ct = TestContext.Current.CancellationToken;
        using var arena = new CodeArena(slabSizeBytes: 64 * 1024);

        // Compile an initial module into page 0 of the slab and execute it continuously on a background thread
        // while writing additional modules across subsequent OS pages (including 16 KB pages on Apple Silicon)
        // of the exact same dual-mapped slab.
        var baseMb = new IrModuleBuilder();
        var baseFn = baseMb.DefineFunction("base_fn", IrType.I64, IrType.I64);
        baseFn.Return(baseFn.Add(baseFn.Mul(baseFn.ArgI64(0), baseFn.ConstI64(3)), baseFn.ConstI64(7)));

        var modules = new List<CompiledModule>();
        try
        {
            var baseMod = JitCompiler.Compile(baseMb.Build(), new CompilationOptions
            {
                Backend = JitBackendKind.NativeJit,
                CodeArena = arena,
            });
            modules.Add(baseMod);

            using var stop = new CancellationTokenSource();
            using var started = new ManualResetEventSlim(false);
            var readerTask = Task.Run(() =>
            {
                using var session = baseMod.CreateSession("base_fn");
                long iter = 0;
                do
                {
                    long x = iter & 0xFF;
                    long actual = session.InvokeI64(x);
                    if (actual != x * 3 + 7)
                        throw new InvalidOperationException($"Unexpected concurrent execution result {actual} for x={x}.");
                    iter++;
                    if (iter == 1)
                        started.Set();
                } while (!stop.IsCancellationRequested);
                return iter;
            }, ct);

            Assert.True(started.Wait(TimeSpan.FromSeconds(5), ct));

            // Emit enough functions into the same 64 KB slab to span all 4 x 16 KB pages (and rotate at least once).
            for (int i = 0; i < 40; i++)
            {
                var mb = new IrModuleBuilder();
                var fn = mb.DefineFunction("f", IrType.I32, IrType.I32);
                var acc = fn.ArgI32(0);
                var one = fn.ConstI32(1);
                for (int k = 0; k < 400; k++)
                    acc = fn.Add(acc, one);
                fn.Return(fn.Add(acc, fn.ConstI32(i)));

                var mod = JitCompiler.Compile(mb.Build(), new CompilationOptions
                {
                    Backend = JitBackendKind.NativeJit,
                    CodeArena = arena,
                });
                modules.Add(mod);
                Assert.Equal(10 + 400 + i, mod.GetFunction("f").InvokeI32(10));
            }

            // Also allocate a standalone block (> 32 KB) in the same arena to exercise AllocateStandalone / AllocateMacOS.
            var largeMb = new IrModuleBuilder();
            var largeFn = largeMb.DefineFunction("large", IrType.I32, IrType.I32);
            var largeAcc = largeFn.ArgI32(0);
            var largeOne = largeFn.ConstI32(1);
            for (int k = 0; k < 12000; k++)
                largeAcc = largeFn.Add(largeAcc, largeOne);
            largeFn.Return(largeAcc);

            var largeMod = JitCompiler.Compile(largeMb.Build(), new CompilationOptions
            {
                Backend = JitBackendKind.NativeJit,
                CodeArena = arena,
            });
            modules.Add(largeMod);
            Assert.True(largeMod.MachineCodeBytes > 32 * 1024);
            Assert.Equal(12005, largeMod.GetFunction("large").InvokeI32(5));

            stop.Cancel();
            long readerIters = await readerTask;
            Assert.True(readerIters > 0);
        }
        finally
        {
            foreach (var mod in modules)
                mod.Dispose();
        }

        arena.Dispose();
        var finalStats = arena.GetStats();
        Assert.Equal(0, finalStats.ActiveSlabCount);
        Assert.Equal(0, finalStats.MappedBytes);
        Assert.Equal(0, finalStats.LiveBlockCount);
        Assert.Equal(0, finalStats.LiveCodeBytes);
    }
}
