using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using MicroJit.Backends;
using MicroJit.Backends.Arm64;
using MicroJit.Backends.X64;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class RuntimeAndOptimizationTests
{
    // =========================================================================
    // 1. GC Transition Suppression & FunctionCallFlags Analysis
    // =========================================================================

    [Fact]
    public void AnalyzeCallFlags_ClassifiesAcyclicFuelBoundedUnboundedHelpersAndMutualRecursion()
    {
        var mb = new IrModuleBuilder();
        var bmp = mb.AddAsciiBitmapRanges(('0', '9'));
        var hManaged = mb.DeclareHelper(IrType.I32, IrType.I32);

        // 0: Pure acyclic leaf
        var fLeaf = mb.DefineFunction("leaf", IrType.I32, IrType.I32);
        fLeaf.Return(fLeaf.Add(fLeaf.ArgI32(0), fLeaf.ConstI32(1)));

        // 1: Fuel-bounded single-function loop
        var fFuelLoop = mb.DefineFunction("fuel_loop", IrType.I32, IrType.I32);
        var locI = fFuelLoop.DeclareLocalI32();
        fFuelLoop.StoreLocal(locI, fFuelLoop.ArgI32(0));
        var lblFuelLoop = fFuelLoop.DefineLabel();
        var lblFuelDone = fFuelLoop.DefineLabel();
        fFuelLoop.MarkLabel(lblFuelLoop);
        fFuelLoop.CheckFuel(1);
        var curI = fFuelLoop.LoadLocal(locI);
        fFuelLoop.BranchIfTrue(fFuelLoop.LeS(curI, fFuelLoop.ConstI32(0)), lblFuelDone);
        fFuelLoop.StoreLocal(locI, fFuelLoop.Sub(curI, fFuelLoop.ConstI32(1)));
        fFuelLoop.Jump(lblFuelLoop);
        fFuelLoop.MarkLabel(lblFuelDone);
        fFuelLoop.Return(fFuelLoop.LoadLocal(locI));

        // 2: Unbounded (fuel-free) loop
        var fNoFuelLoop = mb.DefineFunction("nofuel_loop", IrType.I32, IrType.I32);
        var locJ = fNoFuelLoop.DeclareLocalI32();
        fNoFuelLoop.StoreLocal(locJ, fNoFuelLoop.ArgI32(0));
        var lblNfLoop = fNoFuelLoop.DefineLabel();
        var lblNfDone = fNoFuelLoop.DefineLabel();
        fNoFuelLoop.MarkLabel(lblNfLoop);
        var curJ = fNoFuelLoop.LoadLocal(locJ);
        fNoFuelLoop.BranchIfTrue(fNoFuelLoop.LeS(curJ, fNoFuelLoop.ConstI32(0)), lblNfDone);
        fNoFuelLoop.StoreLocal(locJ, fNoFuelLoop.Sub(curJ, fNoFuelLoop.ConstI32(1)));
        fNoFuelLoop.Jump(lblNfLoop);
        fNoFuelLoop.MarkLabel(lblNfDone);
        fNoFuelLoop.Return(fNoFuelLoop.LoadLocal(locJ));

        // 3 & 4: Mutual recursion with CheckFuel in entry of mutualA -> FuelBounded + HasCycles + NeedsRecursionGuard
        var idMutualA = mb.DeclareFunction("mutual_a", IrType.I32, IrType.I32);
        var idMutualB = mb.DeclareFunction("mutual_b", IrType.I32, IrType.I32);
        var fMutA = mb.GetBuilder(idMutualA);
        fMutA.CheckFuel(1);
        var lblMutADone = fMutA.DefineLabel();
        fMutA.BranchIfTrue(fMutA.LeS(fMutA.ArgI32(0), fMutA.ConstI32(0)), lblMutADone);
        fMutA.Return(fMutA.CallLocalI32(idMutualB, fMutA.Sub(fMutA.ArgI32(0), fMutA.ConstI32(1)).AsValue()));
        fMutA.MarkLabel(lblMutADone);
        fMutA.Return(fMutA.ConstI32(0));

        var fMutB = mb.GetBuilder(idMutualB);
        fMutB.Return(fMutB.CallLocalI32(idMutualA, fMutB.ArgI32(0).AsValue()));

        // 5 & 6: Self tail-call with fuelCost=1 vs fuelCost=0
        var idTailFuel = mb.DeclareFunction("tail_fuel", IrType.I32, IrType.I32);
        var fTailFuel = mb.GetBuilder(idTailFuel);
        var lblTfDone = fTailFuel.DefineLabel();
        fTailFuel.BranchIfTrue(fTailFuel.LeS(fTailFuel.ArgI32(0), fTailFuel.ConstI32(0)), lblTfDone);
        fTailFuel.TailCallLocal(idTailFuel, fuelCost: 1, fTailFuel.Sub(fTailFuel.ArgI32(0), fTailFuel.ConstI32(1)).AsValue());
        fTailFuel.MarkLabel(lblTfDone);
        fTailFuel.Return(fTailFuel.ConstI32(0));

        var idTailNoFuel = mb.DeclareFunction("tail_nofuel", IrType.I32, IrType.I32);
        var fTailNoFuel = mb.GetBuilder(idTailNoFuel);
        var lblTnfDone = fTailNoFuel.DefineLabel();
        fTailNoFuel.BranchIfTrue(fTailNoFuel.LeS(fTailNoFuel.ArgI32(0), fTailNoFuel.ConstI32(0)), lblTnfDone);
        fTailNoFuel.TailCallLocal(idTailNoFuel, fuelCost: 0, fTailNoFuel.Sub(fTailNoFuel.ArgI32(0), fTailNoFuel.ConstI32(1)).AsValue());
        fTailNoFuel.MarkLabel(lblTnfDone);
        fTailNoFuel.Return(fTailNoFuel.ConstI32(0));

        // 7 & 8: Host helper & transitive caller
        var idHelperFn = mb.DeclareFunction("uses_helper", IrType.I32, IrType.I32);
        var fHelper = mb.GetBuilder(idHelperFn);
        fHelper.Return(fHelper.CallHelperI32(hManaged, fHelper.ArgI32(0).AsValue()));

        var fCallsHelper = mb.DefineFunction("calls_helper_fn", IrType.I32, IrType.I32);
        fCallsHelper.Return(fCallsHelper.CallLocalI32(idHelperFn, fCallsHelper.ArgI32(0).AsValue()));

        // 9: Scan intrinsic
        var fScan = mb.DefineFunction("uses_scan", IrType.I32, IrType.I32);
        fScan.Return(fScan.FindCharBitmapU16(new BufferId(0), fScan.ArgI32(0), bmp));

        var mod = mb.Build();
        var flagsNative = DirectF64AbiAnalyzer.AnalyzeCallFlags(
            mod,
            hasNativeCodeBlock: true,
            hasHardwareFloorCeil: true,
            hasHardwareFma: true,
            usingNativeScanStubs: true,
            directOffsets: null,
            wasmDirectPtrs: null);

        Assert.True((flagsNative[0] & FunctionCallFlags.PureAcyclicLeaf) != 0);
        Assert.True((flagsNative[0] & FunctionCallFlags.NoManagedCallbacks) != 0);
        Assert.True((flagsNative[0] & FunctionCallFlags.FuelBounded) != 0);
        Assert.Equal(FunctionCallFlags.None, flagsNative[0] & FunctionCallFlags.HasCycles);

        Assert.Equal(FunctionCallFlags.None, flagsNative[1] & FunctionCallFlags.PureAcyclicLeaf);
        Assert.True((flagsNative[1] & FunctionCallFlags.NoManagedCallbacks) != 0);
        Assert.True((flagsNative[1] & FunctionCallFlags.FuelBounded) != 0);
        Assert.True((flagsNative[1] & FunctionCallFlags.HasCycles) != 0);

        Assert.True((flagsNative[2] & FunctionCallFlags.NoManagedCallbacks) != 0);
        Assert.True((flagsNative[2] & FunctionCallFlags.HasCycles) != 0);
        Assert.Equal(FunctionCallFlags.None, flagsNative[2] & FunctionCallFlags.FuelBounded);

        Assert.True((flagsNative[3] & FunctionCallFlags.FuelBounded) != 0);
        Assert.True((flagsNative[3] & FunctionCallFlags.HasCycles) != 0);
        Assert.True((flagsNative[3] & FunctionCallFlags.NeedsRecursionGuard) != 0);
        Assert.True((flagsNative[4] & FunctionCallFlags.FuelBounded) != 0);
        Assert.True((flagsNative[4] & FunctionCallFlags.HasCycles) != 0);

        Assert.True((flagsNative[5] & FunctionCallFlags.FuelBounded) != 0);
        Assert.True((flagsNative[5] & FunctionCallFlags.HasCycles) != 0);
        Assert.Equal(FunctionCallFlags.None, flagsNative[6] & FunctionCallFlags.FuelBounded);
        Assert.True((flagsNative[6] & FunctionCallFlags.HasCycles) != 0);

        Assert.Equal(FunctionCallFlags.None, flagsNative[7] & FunctionCallFlags.NoManagedCallbacks);
        Assert.Equal(FunctionCallFlags.None, flagsNative[8] & FunctionCallFlags.NoManagedCallbacks);

        Assert.True((flagsNative[9] & FunctionCallFlags.UsesScanIntrinsics) != 0);
        Assert.True((flagsNative[9] & FunctionCallFlags.NoManagedCallbacks) != 0);

        // Without native scan stubs, scan intrinsics fall back to managed dispatch so NoManagedCallbacks must be cleared.
        var flagsNoNativeStubs = DirectF64AbiAnalyzer.AnalyzeCallFlags(
            mod,
            hasNativeCodeBlock: true,
            hasHardwareFloorCeil: true,
            hasHardwareFma: true,
            usingNativeScanStubs: false,
            directOffsets: null,
            wasmDirectPtrs: null);
        Assert.True((flagsNoNativeStubs[9] & FunctionCallFlags.UsesScanIntrinsics) != 0);
        Assert.Equal(FunctionCallFlags.None, flagsNoNativeStubs[9] & FunctionCallFlags.NoManagedCallbacks);
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void SuppressGcTransition_LoopedScanAndManagedHelper_ExecuteAndTrapSafely(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var digitBmp = mb.AddAsciiBitmapRanges(('0', '9'));
        var hAlloc = mb.DeclareHelper(IrType.I32, IrType.I32);

        // Fuel-bounded character sum loop
        var fSum = mb.DefineFunction("sum_chars", IrType.I32);
        var buf0 = new BufferId(0);
        var len = fSum.ShrU(fSum.BufLen(buf0), fSum.ConstI32(1));
        var locI = fSum.DeclareLocalI32();
        var locAcc = fSum.DeclareLocalI32();
        var lblLoop = fSum.DefineLabel();
        var lblDone = fSum.DefineLabel();
        fSum.MarkLabel(lblLoop);
        fSum.CheckFuel(1);
        var i = fSum.LoadLocal(locI);
        fSum.BranchIfTrue(fSum.GeU(i, len), lblDone);
        var ch = fSum.BufLoadU16(buf0, fSum.Shl(i, fSum.ConstI32(1)));
        fSum.StoreLocal(locAcc, fSum.Add(fSum.LoadLocal(locAcc), ch));
        fSum.StoreLocal(locI, fSum.Add(i, fSum.ConstI32(1)));
        fSum.Jump(lblLoop);
        fSum.MarkLabel(lblDone);
        fSum.Return(fSum.LoadLocal(locAcc));

        // Scan intrinsic function
        var fFind = mb.DefineFunction("find_digit", IrType.I32, IrType.I32);
        fFind.Return(fFind.FindCharBitmapU16(buf0, fFind.ArgI32(0), digitBmp));

        // Managed helper that allocates & triggers GC; must NEVER suppress GC transition even when requested
        var fHelper = mb.DefineFunction("with_gc_helper", IrType.I32, IrType.I32);
        fHelper.Return(fHelper.CallHelperI32(hAlloc, fHelper.ArgI32(0).AsValue()));

        var reg = new HostHelperRegistry();
        reg.RegisterI32(x =>
        {
            var tmp = new byte[1024];
            tmp[0] = (byte)x;
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            return tmp[0] + 100;
        });

        using var cm = JitCompiler.Compile(mb.Build(), reg, backend);
        var fnSum = cm.GetFunction("sum_chars");
        var fnFind = cm.GetFunction("find_digit");
        var fnHelper = cm.GetFunction("with_gc_helper");

        const string sample = "hello world 12345!";
        int expectedSum = 0;
        foreach (char c in sample) expectedSum += c;

        var optSuppress = new ExecutionOptions { Fuel = 100_000, MaxRecursionDepth = 64, SuppressGcTransition = true };
        var optBounded = new ExecutionOptions { Fuel = 2048, MaxRecursionDepth = 64 };
        var optTightFuel = new ExecutionOptions { Fuel = 5, MaxRecursionDepth = 64, SuppressGcTransition = true };

        // One-shot invocations: default, auto-bounded fuel, and explicit SuppressGcTransition
        Assert.Equal(expectedSum, fnSum.InvokeWithReadOnlyChars(sample));
        Assert.Equal(expectedSum, fnSum.InvokeWithReadOnlyChars(sample, options: optBounded));
        Assert.Equal(expectedSum, fnSum.InvokeWithReadOnlyChars(sample, options: optSuppress));
        BackendTestData.AssertTrap(TrapKind.FuelExhausted, () => fnSum.InvokeWithReadOnlyChars(sample, options: optTightFuel));

        Assert.Equal(12, fnFind.InvokeWithReadOnlyChars(sample, 0));
        Assert.Equal(12, fnFind.InvokeWithReadOnlyChars(sample, 0, options: optSuppress));

        // Managed helper with SuppressGcTransition = true must still transition safely without corrupting GC
        Assert.Equal(142, fnHelper.InvokeI32(42, options: optSuppress));

        // Session and ExecutionHandle with SuppressGcTransition = true (including FuelExhausted recovery)
        using (var session = cm.CreateSession("sum_chars", optSuppress))
        {
            Assert.Equal(expectedSum, session.InvokeWithReadOnlyChars(sample));
        }

        using (var tightSession = cm.CreateSession("sum_chars", optTightFuel))
        {
            TrapKind? caught = null;
            try { tightSession.InvokeWithReadOnlyChars(sample); }
            catch (JitTrapException ex) { caught = ex.Trap; }
            Assert.Equal(TrapKind.FuelExhausted, caught);
            // Short 3-char string fits within Fuel = 5 and succeeds on the same session
            Assert.Equal('a' + 'b' + 'c', tightSession.InvokeWithReadOnlyChars("abc"));
        }

        using var handle = cm.CreateHandle("sum_chars", optSuppress);
        Assert.Equal(expectedSum, handle.InvokeWithReadOnlyChars(sample));
        handle.SetOptions(optTightFuel);
        BackendTestData.AssertTrap(TrapKind.FuelExhausted, () => handle.InvokeWithReadOnlyChars(sample));
        handle.SetOptions(optBounded);
        Assert.Equal(expectedSum, handle.InvokeWithReadOnlyChars(sample));
    }

    // =========================================================================
    // 2. ExecutionHandle, FastExecutionGuard, and Memory Reclamation
    // =========================================================================

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void ExecutionHandle_AllInvokeOverloadsAndStateUpdates_WorkAcrossBackends(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var hState = mb.DeclareHelper(IrType.I32, IrType.I32);

        var fI32 = mb.DefineFunction("add_i32_8", IrType.I32,
            IrType.I32, IrType.I32, IrType.I32, IrType.I32, IrType.I32, IrType.I32, IrType.I32, IrType.I32);
        var s32 = fI32.ArgI32(0);
        for (int a = 1; a < 8; a++) s32 = fI32.Add(s32, fI32.ArgI32(a));
        fI32.Return(s32);

        var fI64 = mb.DefineFunction("add_i64_8", IrType.I64,
            IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64);
        var s64 = fI64.ArgI64(0);
        for (int a = 1; a < 8; a++) s64 = fI64.Add(s64, fI64.ArgI64(a));
        fI64.Return(s64);

        var fF32 = mb.DefineFunction("f32_4", IrType.F32, IrType.F32, IrType.F32, IrType.F32, IrType.F32);
        fF32.Return(fF32.Add(fF32.Add(fF32.ArgF32(0), fF32.ArgF32(1)), fF32.Add(fF32.ArgF32(2), fF32.ArgF32(3))));

        var fF32_8 = mb.DefineFunction("f32_8", IrType.F32,
            IrType.F32, IrType.F32, IrType.F32, IrType.F32, IrType.F32, IrType.F32, IrType.F32, IrType.F32);
        var sf32 = fF32_8.ArgF32(0);
        for (int a = 1; a < 8; a++) sf32 = fF32_8.Add(sf32, fF32_8.ArgF32(a));
        fF32_8.Return(sf32);

        var fF64 = mb.DefineFunction("f64_4", IrType.F64, IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        fF64.Return(fF64.Add(fF64.Mul(fF64.ArgF64(0), fF64.ArgF64(1)), fF64.Add(fF64.ArgF64(2), fF64.ArgF64(3))));

        var fF64_8 = mb.DefineFunction("f64_8", IrType.F64,
            IrType.F64, IrType.F64, IrType.F64, IrType.F64, IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        var sf64 = fF64_8.ArgF64(0);
        for (int a = 1; a < 8; a++) sf64 = fF64_8.Add(sf64, fF64_8.ArgF64(a));
        fF64_8.Return(sf64);

        var fPred = mb.DefineFunction("pred_f64", IrType.I32, IrType.F64, IrType.F64);
        fPred.Return(fPred.Gt(fPred.ArgF64(0), fPred.ArgF64(1)));

        var fRoChars = mb.DefineFunction("ro_chars", IrType.I32, IrType.I32);
        fRoChars.Return(fRoChars.BufLoadU16(new BufferId(0), fRoChars.Shl(fRoChars.ArgI32(0), fRoChars.ConstI32(1))));

        var fRoBytes = mb.DefineFunction("ro_bytes", IrType.I32, IrType.I32);
        fRoBytes.Return(fRoBytes.BufLoadU8(new BufferId(0), fRoBytes.ArgI32(0)));

        var fRwBytes = mb.DefineFunction("rw_bytes", IrType.I32, IrType.I32, IrType.I32);
        fRwBytes.BufStoreU8(new BufferId(0), fRwBytes.ArgI32(0), fRwBytes.ArgI32(1));
        fRwBytes.Return(fRwBytes.BufLoadU8(new BufferId(0), fRwBytes.ArgI32(0)));

        var fDoublesI64 = mb.DefineFunction("doubles_len", IrType.I32);
        fDoublesI64.Return(fDoublesI64.ShrU(fDoublesI64.BufLen(new BufferId(0)), fDoublesI64.ConstI32(3)));

        var fDoublesF64 = mb.DefineFunction("doubles_sum2", IrType.F64);
        fDoublesF64.Return(fDoublesF64.Add(
            fDoublesF64.BufLoadF64(new BufferId(0), fDoublesF64.ConstI32(0)),
            fDoublesF64.BufLoadF64(new BufferId(0), fDoublesF64.ConstI32(8))));

        var fRwChars = mb.DefineFunction("rw_chars", IrType.I32, IrType.I32);
        var c0 = fRwChars.BufLoadU16(new BufferId(0), fRwChars.ConstI32(0));
        var cOut = fRwChars.Add(c0, fRwChars.ArgI32(0));
        fRwChars.BufStoreU16(new BufferId(1), fRwChars.ConstI32(0), cOut);
        fRwChars.Return(cOut);

        var fCallState = mb.DefineFunction("read_state", IrType.I32, IrType.I32);
        fCallState.Return(fCallState.CallHelperI32(hState, fCallState.ArgI32(0).AsValue()));

        var fBatch1D = mb.DefineFunction("batch1d", IrType.F64, IrType.F64);
        fBatch1D.Return(fBatch1D.Add(fBatch1D.Mul(fBatch1D.ArgF64(0), fBatch1D.ConstF64(2.0)), fBatch1D.ConstF64(1.0)));

        var fBatch2D = mb.DefineFunction("batch2d", IrType.F64, IrType.F64, IrType.F64);
        fBatch2D.Return(fBatch2D.Add(fBatch2D.ArgF64(0), fBatch2D.ArgF64(1)));

        var fBatch3D = mb.DefineFunction("batch3d", IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        fBatch3D.Return(fBatch3D.Add(fBatch3D.Add(fBatch3D.ArgF64(0), fBatch3D.ArgF64(1)), fBatch3D.ArgF64(2)));

        var fBatch1F = mb.DefineFunction("batch1f", IrType.F32, IrType.F32);
        fBatch1F.Return(fBatch1F.Mul(fBatch1F.ArgF32(0), fBatch1F.ConstF32(3.0f)));

        var fBatch2F = mb.DefineFunction("batch2f", IrType.F32, IrType.F32, IrType.F32);
        fBatch2F.Return(fBatch2F.Add(fBatch2F.ArgF32(0), fBatch2F.ArgF32(1)));

        var fBatch3F = mb.DefineFunction("batch3f", IrType.F32, IrType.F32, IrType.F32, IrType.F32);
        fBatch3F.Return(fBatch3F.Add(fBatch3F.Add(fBatch3F.ArgF32(0), fBatch3F.ArgF32(1)), fBatch3F.ArgF32(2)));

        var reg = new HostHelperRegistry();
        reg.Register(new IrFunctionSignature(IrType.I32, IrType.I32), (host, args) => args[0] + ((int?)host.CallState ?? 0));

        using var cm = JitCompiler.Compile(mb.Build(), reg, backend);

        using (var h = cm.CreateHandle("add_i32_8"))
        {
            Assert.Equal(10, h.InvokeI32(1, 2, 3, 4));
            Assert.Equal(36, h.InvokeI32(1, 2, 3, 4, 5, 6, 7, 8));
            Assert.Equal(36L, h.InvokeRaw(1, 2, 3, 4, 5, 6, 7, 8));
            Assert.Equal(36L, h.InvokeRaw([1, 2, 3, 4, 5, 6, 7, 8]));
        }

        using (var h = cm.CreateHandle("add_i64_8"))
        {
            Assert.Equal(10L, h.InvokeI64(1, 2, 3, 4));
            Assert.Equal(36L, h.InvokeI64(1, 2, 3, 4, 5, 6, 7, 8));
        }

        using (var h = cm.CreateHandle("f32_4"))
            Assert.Equal(10.0f, h.InvokeF32(1f, 2f, 3f, 4f));

        using (var h = cm.CreateHandle("f32_8"))
            Assert.Equal(36.0f, h.InvokeF32(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f));

        using (var h = cm.CreateHandle("f64_4"))
        {
            Assert.Equal(13.0, h.InvokeF64(2.0, 3.0, 4.0, 3.0));
            double[] col0 = [1, 2, 3, 4, 5];
            double[] col1 = [2, 3, 4, 5, 6];
            double[] col2 = [1, 1, 1, 1, 1];
            double[] col3 = [10, 10, 10, 10, 10];
            double[] dst = new double[5];
            h.InvokeBatch(col0, col1, col2, col3, dst);
            for (int i = 0; i < 5; i++) Assert.Equal(col0[i] * col1[i] + col2[i] + col3[i], dst[i]);
        }

        using (var h = cm.CreateHandle("f64_8"))
            Assert.Equal(36.0, h.InvokeF64(1, 2, 3, 4, 5, 6, 7, 8));

        using (var h = cm.CreateHandle("pred_f64"))
        {
            Assert.Equal(1, h.InvokeF64Predicate(5.0, 2.0));
            Assert.Equal(0, h.InvokeF64Predicate(1.0, 2.0));
        }

        using (var h = cm.GetFunction("ro_chars").CreateHandle())
            Assert.Equal('Z', h.InvokeWithReadOnlyChars("abZde", 2));

        using (var h = cm.CreateHandle("ro_bytes"))
            Assert.Equal(0xAB, h.InvokeWithReadOnlyBytes([0x10, 0xAB, 0x20], 1));

        using (var h = cm.CreateHandle("rw_bytes"))
        {
            byte[] buf = [1, 2, 3];
            Assert.Equal(99, h.InvokeWithBytes(buf, 1, 99));
            Assert.Equal(99, buf[1]);
        }

        using (var h = cm.CreateHandle("doubles_len"))
            Assert.Equal(4, h.InvokeWithDoubles([1.0, 2.0, 3.0, 4.0]));

        using (var h = cm.CreateHandle("doubles_sum2"))
            Assert.Equal(7.5, h.InvokeF64WithDoubles([2.25, 5.25]));

        using (var h = cm.CreateHandle("rw_chars"))
        {
            char[] dst = new char[4];
            Assert.Equal('D', h.InvokeWithCharsReadAndWrite("A", dst, 3));
            Assert.Equal('D', dst[0]);
        }

        using (var h = cm.CreateHandle("read_state", callState: 100))
        {
            Assert.Equal(105, h.InvokeI32(5));
            h.SetCallState(200);
            Assert.Equal(205, h.InvokeI32(5));
        }

        // Remaining batch arities (1D, 2D, 3D, 1F, 2F, 3F, 4F)
        double[] dA = [1, 2, 3, 4, 5], dB = [10, 20, 30, 40, 50], dC = [100, 200, 300, 400, 500], dOut = new double[5];
        using (var h = cm.CreateHandle("batch1d")) { h.InvokeBatch(dA, dOut); Assert.Equal(11.0, dOut[4]); }
        using (var h = cm.CreateHandle("batch2d")) { h.InvokeBatch(dA, dB, dOut); Assert.Equal(55.0, dOut[4]); }
        using (var h = cm.CreateHandle("batch3d")) { h.InvokeBatch(dA, dB, dC, dOut); Assert.Equal(555.0, dOut[4]); }

        float[] fA = [1, 2, 3, 4, 5], fB = [10, 20, 30, 40, 50], fC = [100, 200, 300, 400, 500], fD = [1, 1, 1, 1, 1], fOut = new float[5];
        using (var h = cm.CreateHandle("batch1f")) { h.InvokeBatch(fA, fOut); Assert.Equal(15.0f, fOut[4]); }
        using (var h = cm.CreateHandle("batch2f")) { h.InvokeBatch(fA, fB, fOut); Assert.Equal(55.0f, fOut[4]); }
        using (var h = cm.CreateHandle("batch3f")) { h.InvokeBatch(fA, fB, fC, fOut); Assert.Equal(555.0f, fOut[4]); }
        using (var h = cm.CreateHandle("f32_4")) { h.InvokeBatch(fA, fB, fC, fD, fOut); Assert.Equal(556.0f, fOut[4]); }
    }

    [Fact]
    public async Task ExecutionHandle_LifetimeDisposalFinalizerAndConcurrentInvocations()
    {
        var ct = TestContext.Current.CancellationToken;
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("mul_add", IrType.I32, IrType.I32, IrType.I32);
        fn.Return(fn.Add(fn.Mul(fn.ArgI32(0), fn.ConstI32(3)), fn.ArgI32(1)));
        var ir = mb.Build();

        // 1. Deferred disposal: module.Dispose() while handle is open keeps native code alive until handle.Dispose()
        var cm = JitCompiler.Compile(ir, backend: JitBackendKind.Auto);
        var handle = cm.CreateHandle("mul_add");
        Assert.False(handle.IsDisposed);
        Assert.Equal(1, cm.ActiveExecutionCount);

        cm.Dispose();
        Assert.True(cm.IsDisposed);
        Assert.Equal(1, cm.ActiveExecutionCount);
        Assert.Throws<ObjectDisposedException>(() => cm.CreateHandle("mul_add"));

        // Concurrent invocations across 8 threads on the open handle
        var tasks = new Task[8];
        for (int t = 0; t < tasks.Length; t++)
        {
            int tid = t;
            tasks[t] = Task.Run(() =>
            {
                for (int k = 0; k < 1000; k++)
                {
                    int actual = handle.InvokeI32(k, tid);
                    Assert.Equal(k * 3 + tid, actual);
                }
            }, ct);
        }
        await Task.WhenAll(tasks);

        // Idempotent Dispose()
        handle.Dispose();
        handle.Dispose();
        Assert.True(handle.IsDisposed);
        Assert.Equal(0, cm.ActiveExecutionCount);
        Assert.Throws<ObjectDisposedException>(() => handle.InvokeI32(1, 2));
        Assert.Throws<ObjectDisposedException>(() => handle.SetOptions(ExecutionOptions.Default));

        // 2. Finalizer fallback: if an ExecutionHandle is abandoned without Dispose(), GC releases the lease
        var cmLeak = JitCompiler.Compile(ir, backend: JitBackendKind.Auto);
        CreateAndAbandonHandle(cmLeak);
        Assert.Equal(1, cmLeak.ActiveExecutionCount);
        cmLeak.Dispose(); // Deferred until finalizer runs

        for (int attempt = 0; attempt < 10 && cmLeak.ActiveExecutionCount != 0; attempt++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.Equal(0, cmLeak.ActiveExecutionCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateAndAbandonHandle(CompiledModule cm)
    {
        var h = cm.CreateHandle("mul_add");
        Assert.Equal(13, h.InvokeI32(4, 1));
    }

    [Fact]
    public async Task FastExecutionGuard_ConcurrentOneShotDisposeAndThreadChurn_NeverUafOrLeak()
    {
        if (!JitCompiler.IsNativeJitSupported) return;
        var ct = TestContext.Current.CancellationToken;

        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("read_char", IrType.I32, IrType.I32);
        var buf0 = new BufferId(0);
        fn.Return(fn.BufLoadU16(buf0, fn.Shl(fn.ArgI32(0), fn.ConstI32(1))));
        var ir = mb.Build();

        // Race 6 reader threads doing zero-atomic FastExecutionGuard one-shot calls against Dispose() across 30 modules
        for (int iter = 0; iter < 30; iter++)
        {
            var cm = JitCompiler.Compile(ir, backend: JitBackendKind.NativeJit);
            var f = cm.GetFunction("read_char");
            using var go = new ManualResetEventSlim(false);
            var workers = new Task[6];
            for (int w = 0; w < workers.Length; w++)
            {
                workers[w] = Task.Run(() =>
                {
                    go.Wait(ct);
                    for (int k = 0; k < 500; k++)
                    {
                        try
                        {
                            long ch = f.InvokeWithReadOnlyChars("MicroJitFastGuard!", k % 18);
                            Assert.Equal("MicroJitFastGuard!"[k % 18], (char)ch);
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                    }
                }, ct);
            }

            go.Set();
            Thread.SpinWait(500);
            cm.Dispose();
            await Task.WhenAll(workers);
            Assert.Equal(0, cm.ActiveExecutionCount);
        }

        // Thread churn: short-lived threads allocate & recycle TLS slots cleanly on exit
        using (var cm = JitCompiler.Compile(ir, backend: JitBackendKind.NativeJit))
        {
            var f = cm.GetFunction("read_char");
            for (int wave = 0; wave < 2; wave++)
            {
                var threads = new Thread[24];
                for (int t = 0; t < threads.Length; t++)
                {
                    int idx = t % 10;
                    threads[t] = new Thread(() =>
                    {
                        Assert.Equal("0123456789"[idx], (char)f.InvokeWithReadOnlyChars("0123456789", idx));
                    });
                    threads[t].Start();
                }
                foreach (var th in threads) th.Join();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.Equal(0, cm.ActiveExecutionCount);
        }
    }

    [Fact]
    public void MemoryReclamation_ModulesHandlesAndSessions_ReclaimSlabsAndStandaloneBlocks()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var smallMb = new IrModuleBuilder();
        var sFn = smallMb.DefineFunction("small", IrType.I32, IrType.I32);
        sFn.Return(sFn.Add(sFn.ArgI32(0), sFn.ConstI32(7)));
        var smallIr = smallMb.Build();

        var largeMb = new IrModuleBuilder();
        var lFn = largeMb.DefineFunction("large", IrType.I32, IrType.I32);
        var acc = lFn.ArgI32(0);
        var one = lFn.ConstI32(1);
        for (int k = 0; k < 12_000; k++) acc = lFn.Add(acc, one);
        lFn.Return(acc);
        var largeIr = largeMb.Build();

        var before = JitCompiler.GetMemoryStats();

        // 1. Batch of 32 small modules using one-shot, ExecutionSession, and deferred-dispose ExecutionHandle
        const int smallCount = 32;
        for (int i = 0; i < smallCount; i++)
        {
            var cm = JitCompiler.Compile(smallIr, backend: JitBackendKind.NativeJit);
            Assert.Equal(i + 7, cm.GetFunction("small").InvokeI32(i));

            using (var session = cm.CreateSession("small"))
                Assert.Equal(i + 8, session.InvokeI32(i + 1));

            using (var handle = cm.CreateHandle("small"))
            {
                cm.Dispose(); // Defer until handle disposes
                Assert.Equal(i + 9, handle.InvokeI32(i + 2));
            }
            Assert.Equal(0, cm.ActiveExecutionCount);
        }

        // 2. Standalone >32 KB module with ExecutionHandle verifies OS unmap reclamation
        long unmappedBefore = JitCompiler.GetMemoryStats().TotalExecutableBytesUnmapped;
        var largeMod = JitCompiler.Compile(largeIr, backend: JitBackendKind.NativeJit);
        int largeCodeBytes = largeMod.MachineCodeBytes;
        Assert.True(largeCodeBytes > 32 * 1024);
        using (var largeHandle = largeMod.CreateHandle("large"))
        {
            largeMod.Dispose();
            Assert.Equal(12_005, largeHandle.InvokeI32(5));
        }
        Assert.Equal(0, largeMod.ActiveExecutionCount);

        var after = JitCompiler.GetMemoryStats();
        Assert.True(after.TotalModulesCompiled >= before.TotalModulesCompiled + smallCount + 1);
        Assert.True(after.TotalModulesFreed >= before.TotalModulesFreed + smallCount + 1);
        Assert.True(after.TotalExecutableBytesUnmapped >= unmappedBefore + 32 * 1024);
    }

    // =========================================================================
    // 3. FindCharBitmapU16 / SkipCharBitmapU16 AVX2 32/64-char & ARM64 NEON
    // =========================================================================

    [Fact]
    public void CharBitmapU16_BoundaryNonAsciiAndAllAsciiBitmap_ExactParityWithInterpreter()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var mb = new IrModuleBuilder();
        var bmpNull = mb.AddAsciiBitmapRanges(('\0', '\0'), ('a', 'a'), ('\x7F', '\x7F'));
        var bmpAllAscii = mb.AddAsciiBitmapRanges(('\0', '\x7F'));
        var bmpEmpty = mb.AddConstData(new byte[16]);

        var fFindNull = mb.DefineFunction("find_null", IrType.I32, IrType.I32);
        fFindNull.Return(fFindNull.FindCharBitmapU16(new BufferId(0), fFindNull.ArgI32(0), bmpNull));

        var fSkipNull = mb.DefineFunction("skip_null", IrType.I32, IrType.I32);
        fSkipNull.Return(fSkipNull.SkipCharBitmapU16(new BufferId(0), fSkipNull.ArgI32(0), bmpNull));

        var fFindAll = mb.DefineFunction("find_all", IrType.I32, IrType.I32);
        fFindAll.Return(fFindAll.FindCharBitmapU16(new BufferId(0), fFindAll.ArgI32(0), bmpAllAscii));

        var fSkipAll = mb.DefineFunction("skip_all", IrType.I32, IrType.I32);
        fSkipAll.Return(fSkipAll.SkipCharBitmapU16(new BufferId(0), fSkipAll.ArgI32(0), bmpAllAscii));

        var fFindEmpty = mb.DefineFunction("find_empty", IrType.I32, IrType.I32);
        fFindEmpty.Return(fFindEmpty.FindCharBitmapU16(new BufferId(0), fFindEmpty.ArgI32(0), bmpEmpty));

        var fSkipEmpty = mb.DefineFunction("skip_empty", IrType.I32, IrType.I32);
        fSkipEmpty.Return(fSkipEmpty.SkipCharBitmapU16(new BufferId(0), fSkipEmpty.ArgI32(0), bmpEmpty));

        var ir = mb.Build();
        using var nativeMod = JitCompiler.Compile(ir, backend: JitBackendKind.NativeJit);
        using var interpMod = JitCompiler.Compile(ir, backend: JitBackendKind.Interpreter);

        // Non-ASCII code points whose low byte collides with '\0', 'a', '\x7F', etc.
        char[] nonAsciiHazards = ['\u0080', '\u0081', '\u00E1', '\u00FF', '\u0100', '\u0161', '\u017F', '\u7FFF', '\u8000', '\uFF00', '\uFFFF'];

        foreach (int len in new[] { 1, 7, 15, 16, 17, 31, 32, 33, 63, 64, 65, 95, 96, 128, 135 })
        {
            // All non-ASCII buffer: FindAll must return -1, SkipAll must return 0
            var bufNonAscii = new char[len];
            for (int i = 0; i < len; i++) bufNonAscii[i] = nonAsciiHazards[i % nonAsciiHazards.Length];

            foreach (string fnName in new[] { "find_null", "skip_null", "find_all", "skip_all", "find_empty", "skip_empty" })
            {
                long exp = interpMod.GetFunction(fnName).InvokeWithReadOnlyChars(bufNonAscii, 0);
                long act = nativeMod.GetFunction(fnName).InvokeWithReadOnlyChars(bufNonAscii, 0);
                Assert.Equal(exp, act);
            }

            // All-ASCII buffer with a single non-ASCII hazard placed at start, middle, and end
            foreach (int pos in new[] { 0, len / 2, len - 1 })
            {
                foreach (char hazard in new[] { '\u0080', '\u00FF', '\u0100', '\u0161', '\uFFFF' })
                {
                    var buf = new char[len];
                    Array.Fill(buf, 'x');
                    buf[pos] = hazard;

                    Assert.Equal(pos, nativeMod.GetFunction("skip_all").InvokeWithReadOnlyChars(buf, 0));
                    Assert.Equal(-1, nativeMod.GetFunction("find_null").InvokeWithReadOnlyChars(buf, 0));

                    // Place '\0' or '\x7F' after the non-ASCII hazard to ensure scanning doesn't get confused
                    if (pos + 1 < len)
                    {
                        buf[pos + 1] = '\0';
                        Assert.Equal(pos + 1, nativeMod.GetFunction("find_null").InvokeWithReadOnlyChars(buf, 0));
                        buf[pos + 1] = '\x7F';
                        Assert.Equal(pos + 1, nativeMod.GetFunction("find_null").InvokeWithReadOnlyChars(buf, 0));
                    }
                }
            }
        }
    }

    [Fact]
    public void CharBitmapU16_ExhaustiveLengthsStartOffsetsAndPositions_MatchesInterpreter()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var mb = new IrModuleBuilder();
        var wordBmp = mb.AddAsciiBitmapRanges(('a', 'z'), ('A', 'Z'), ('0', '9'));

        var fFind = mb.DefineFunction("find_word", IrType.I32, IrType.I32);
        fFind.Return(fFind.FindCharBitmapU16(new BufferId(0), fFind.ArgI32(0), wordBmp));

        var fSkip = mb.DefineFunction("skip_word", IrType.I32, IrType.I32);
        fSkip.Return(fSkip.SkipCharBitmapU16(new BufferId(0), fSkip.ArgI32(0), wordBmp));

        var ir = mb.Build();
        using var nativeMod = JitCompiler.Compile(ir, backend: JitBackendKind.NativeJit);
        using var interpMod = JitCompiler.Compile(ir, backend: JitBackendKind.Interpreter);

        using var hNatFind = nativeMod.CreateHandle("find_word");
        using var hIntFind = interpMod.CreateHandle("find_word");
        using var hNatSkip = nativeMod.CreateHandle("skip_word");
        using var hIntSkip = interpMod.CreateHandle("skip_word");

        // Lengths spanning scalar (<16), VEX-128 (16..63), AVX2 64-char/32-char/overlap (64..140)
        int[] lengths = [0, 1, 2, 7, 8, 15, 16, 17, 24, 31, 32, 33, 47, 48, 63, 64, 65, 95, 96, 97, 127, 128, 129, 137];
        foreach (int len in lengths)
        {
            var findBuf = new char[len];
            var skipBuf = new char[len];
            Array.Fill(findBuf, '-');
            Array.Fill(skipBuf, 'a');

            // No-hit / full-skip baseline
            Assert.Equal(hIntFind.InvokeWithReadOnlyChars(findBuf, 0), hNatFind.InvokeWithReadOnlyChars(findBuf, 0));
            Assert.Equal(hIntSkip.InvokeWithReadOnlyChars(skipBuf, 0), hNatSkip.InvokeWithReadOnlyChars(skipBuf, 0));

            // Negative & past-end start indices
            Assert.Equal(hIntFind.InvokeWithReadOnlyChars(findBuf, -5), hNatFind.InvokeWithReadOnlyChars(findBuf, -5));
            Assert.Equal(hIntSkip.InvokeWithReadOnlyChars(skipBuf, -5), hNatSkip.InvokeWithReadOnlyChars(skipBuf, -5));
            Assert.Equal(hIntFind.InvokeWithReadOnlyChars(findBuf, len + 5), hNatFind.InvokeWithReadOnlyChars(findBuf, len + 5));
            Assert.Equal(hIntSkip.InvokeWithReadOnlyChars(skipBuf, len + 5), hNatSkip.InvokeWithReadOnlyChars(skipBuf, len + 5));

            // Sweep every single hit/stop position
            for (int pos = 0; pos < len; pos++)
            {
                findBuf[pos] = 'Z';
                skipBuf[pos] = (pos & 1) == 0 ? '!' : '\u03B1'; // alternate ASCII non-member & non-ASCII

                Assert.Equal(hIntFind.InvokeWithReadOnlyChars(findBuf, 0), hNatFind.InvokeWithReadOnlyChars(findBuf, 0));
                Assert.Equal(hIntSkip.InvokeWithReadOnlyChars(skipBuf, 0), hNatSkip.InvokeWithReadOnlyChars(skipBuf, 0));

                // Also test a non-zero start index before pos when possible
                if (pos > 0)
                {
                    int start = pos > 33 ? pos - 33 : pos / 2;
                    Assert.Equal(hIntFind.InvokeWithReadOnlyChars(findBuf, start), hNatFind.InvokeWithReadOnlyChars(findBuf, start));
                    Assert.Equal(hIntSkip.InvokeWithReadOnlyChars(skipBuf, start), hNatSkip.InvokeWithReadOnlyChars(skipBuf, start));
                }

                findBuf[pos] = '-';
                skipBuf[pos] = 'a';
            }
        }
    }

    [Fact]
    public void Arm64ScanStubs_EmitsUpgradedNeonUqxtn2TblCmtstShrnBitmapKernels()
    {
        byte[] image = Arm64ScanStubs.EmitStubsImage(
            out int offMatchBytes,
            out int offFindCharU16,
            out int offFindCharRange,
            out int offFindCharBmp,
            out int offSkipCharRange,
            out int offSkipCharBmp,
            out int offFindByteU8,
            out int offCopyDataToBuf);

        Assert.Equal(0, image.Length % 4);
        Assert.True(offMatchBytes >= 16);
        Assert.True(offFindCharU16 > offMatchBytes);
        Assert.True(offFindCharRange > offFindCharU16);
        Assert.True(offFindCharBmp > offFindCharRange);
        Assert.True(offSkipCharRange > offFindCharBmp);
        Assert.True(offSkipCharBmp > offSkipCharRange);
        Assert.True(offFindByteU8 > offSkipCharBmp);
        Assert.True(offCopyDataToBuf > offFindByteU8);

        bool hasUqxtn2 = false, hasUshr16B = false, hasTbl16B = false, hasCmtst16B = false, hasShrn8B = false;
        for (int off = offFindCharBmp; off < offSkipCharRange; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(off, 4));
            if ((insn & 0xFFFF_FC00u) == 0x6E21_4800u) hasUqxtn2 = true;
            if ((insn & 0xFF80_FC00u) == 0x6F00_0400u) hasUshr16B = true;
            if ((insn & 0xFFE0_FC00u) == 0x4E00_0000u) hasTbl16B = true;
            if ((insn & 0xFFE0_FC00u) == 0x4E20_8C00u) hasCmtst16B = true;
            if ((insn & 0xFF80_FC00u) == 0x0F00_8400u) hasShrn8B = true;
        }

        Assert.True(hasUqxtn2, "Expected NEON UQXTN2 Vd.16B, Vn.8H");
        Assert.True(hasUshr16B, "Expected NEON USHR Vd.16B, Vn.16B, #3");
        Assert.True(hasTbl16B, "Expected NEON TBL Vd.16B, {Vn.16B}, Vm.16B");
        Assert.True(hasCmtst16B, "Expected NEON CMTST Vd.16B, Vn.16B, Vm.16B");
        Assert.True(hasShrn8B, "Expected NEON SHRN Vd.8B, Vn.8H, #4");
    }

    // =========================================================================
    // 4. Inner-Loop Buffer Caching, Bounds-Check Elision, & ValWindow Reg Live
    // =========================================================================

    [Fact]
    public void BufferOptimization_UnsignedAndSignedLoopsWithShlFusion_ParityAndSoundness()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var mb = new IrModuleBuilder();
        var buf0 = new BufferId(0);

        // Unsigned loop summing U16 elements (p < (ByteLen >> 1))
        var fSumU16U = mb.DefineFunction("sum_u16_u", IrType.I32, IrType.I32);
        {
            var len = fSumU16U.ShrU(fSumU16U.BufLen(buf0), fSumU16U.ConstI32(1));
            var locI = fSumU16U.DeclareLocalI32();
            var locSum = fSumU16U.DeclareLocalI32();
            fSumU16U.StoreLocal(locI, fSumU16U.ArgI32(0));
            var lblLoop = fSumU16U.DefineLabel();
            var lblDone = fSumU16U.DefineLabel();
            fSumU16U.MarkLabel(lblLoop);
            fSumU16U.CheckFuel(1);
            var i = fSumU16U.LoadLocal(locI);
            fSumU16U.BranchIfTrue(fSumU16U.GeU(i, len), lblDone);
            var v = fSumU16U.BufLoadU16(buf0, fSumU16U.Shl(i, fSumU16U.ConstI32(1)));
            fSumU16U.StoreLocal(locSum, fSumU16U.Add(fSumU16U.LoadLocal(locSum), v));
            fSumU16U.StoreLocal(locI, fSumU16U.Add(i, fSumU16U.ConstI32(1)));
            fSumU16U.Jump(lblLoop);
            fSumU16U.MarkLabel(lblDone);
            fSumU16U.Return(fSumU16U.LoadLocal(locSum));
        }

        // Signed loop with arg start index (MUST still trap BufferOutOfBounds when ArgI32(0) < 0!)
        var fSumU16S = mb.DefineFunction("sum_u16_s", IrType.I32, IrType.I32);
        {
            var len = fSumU16S.ShrU(fSumU16S.BufLen(buf0), fSumU16S.ConstI32(1));
            var locI = fSumU16S.DeclareLocalI32();
            var locSum = fSumU16S.DeclareLocalI32();
            fSumU16S.StoreLocal(locI, fSumU16S.ArgI32(0));
            var lblLoop = fSumU16S.DefineLabel();
            var lblDone = fSumU16S.DefineLabel();
            fSumU16S.MarkLabel(lblLoop);
            fSumU16S.CheckFuel(1);
            var i = fSumU16S.LoadLocal(locI);
            fSumU16S.BranchIfTrue(fSumU16S.GeS(i, len), lblDone);
            var v = fSumU16S.BufLoadU16(buf0, fSumU16S.Shl(i, fSumU16S.ConstI32(1)));
            fSumU16S.StoreLocal(locSum, fSumU16S.Add(fSumU16S.LoadLocal(locSum), v));
            fSumU16S.StoreLocal(locI, fSumU16S.Add(i, fSumU16S.ConstI32(1)));
            fSumU16S.Jump(lblLoop);
            fSumU16S.MarkLabel(lblDone);
            fSumU16S.Return(fSumU16S.LoadLocal(locSum));
        }

        // Unsigned Sub-bound guard hazard: if ByteLen < 4, unsigned (len - 4) wraps to huge uint!
        // Bounds check MUST NOT be elided, so accessing buf0 must trap BufferOutOfBounds on small buffers.
        var fUnsignedSubHazard = mb.DefineFunction("unsigned_sub_hazard", IrType.I32, IrType.I32);
        {
            var len = fUnsignedSubHazard.BufLen(buf0);
            var limit = fUnsignedSubHazard.Sub(len, fUnsignedSubHazard.ConstI32(4));
            var lblDone = fUnsignedSubHazard.DefineLabel();
            var p = fUnsignedSubHazard.ArgI32(0);
            fUnsignedSubHazard.BranchIfTrue(fUnsignedSubHazard.GeU(p, limit), lblDone);
            fUnsignedSubHazard.Return(fUnsignedSubHazard.BufLoadI32(buf0, p));
            fUnsignedSubHazard.MarkLabel(lblDone);
            fUnsignedSubHazard.Return(fUnsignedSubHazard.ConstI32(-1));
        }

        // F64 Shl(i, 3) scaled load loop
        var fSumF64 = mb.DefineFunction("sum_f64", IrType.F64);
        {
            var len = fSumF64.ShrU(fSumF64.BufLen(buf0), fSumF64.ConstI32(3));
            var locI = fSumF64.DeclareLocalI32();
            var locAcc = fSumF64.DeclareLocalF64();
            var lblLoop = fSumF64.DefineLabel();
            var lblDone = fSumF64.DefineLabel();
            fSumF64.MarkLabel(lblLoop);
            fSumF64.CheckFuel(1);
            var i = fSumF64.LoadLocal(locI);
            fSumF64.BranchIfTrue(fSumF64.GeU(i, len), lblDone);
            var d = fSumF64.BufLoadF64(buf0, fSumF64.Shl(i, fSumF64.ConstI32(3)));
            fSumF64.StoreLocal(locAcc, fSumF64.Add(fSumF64.LoadLocal(locAcc), d));
            fSumF64.StoreLocal(locI, fSumF64.Add(i, fSumF64.ConstI32(1)));
            fSumF64.Jump(lblLoop);
            fSumF64.MarkLabel(lblDone);
            fSumF64.Return(fSumF64.LoadLocal(locAcc));
        }

        var ir = mb.Build();
        using var nativeMod = JitCompiler.Compile(ir, backend: JitBackendKind.NativeJit);
        using var interpMod = JitCompiler.Compile(ir, backend: JitBackendKind.Interpreter);

        // Odd byte lengths (0, 1, 2, 3, 5, 7, 16 bytes)
        byte[][] byteBuffers = [[], [0xAA], [0x01, 0x02], [0x01, 0x02, 0xFF], [1, 0, 2, 0, 0x77], [1, 2, 3, 4, 5, 6, 7], [1, 0, 2, 0, 3, 0, 4, 0, 5, 0, 6, 0, 7, 0, 8, 0]];
        foreach (var buf in byteBuffers)
        {
            Assert.Equal(
                interpMod.GetFunction("sum_u16_u").InvokeWithReadOnlyBytes(buf, 0),
                nativeMod.GetFunction("sum_u16_u").InvokeWithReadOnlyBytes(buf, 0));
            Assert.Equal(
                interpMod.GetFunction("sum_u16_s").InvokeWithReadOnlyBytes(buf, 0),
                nativeMod.GetFunction("sum_u16_s").InvokeWithReadOnlyBytes(buf, 0));
        }

        // Negative start index on signed loop MUST trap BufferOutOfBounds (not silently read before buffer!)
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => nativeMod.GetFunction("sum_u16_s").InvokeWithReadOnlyChars("hello", -1));
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => interpMod.GetFunction("sum_u16_s").InvokeWithReadOnlyChars("hello", -1));

        // Unsigned wrap hazard on 2-byte buffer: (2 - 4) wraps to 0xFFFFFFFE, p=0 < limit is true, BufLoadI32 MUST trap OOB!
        byte[] twoBytes = [1, 2];
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => nativeMod.GetFunction("unsigned_sub_hazard").InvokeWithReadOnlyBytes(twoBytes, 0));
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => interpMod.GetFunction("unsigned_sub_hazard").InvokeWithReadOnlyBytes(twoBytes, 0));

        // F64 scaled loop parity
        double[] dblBuf = [1.5, 2.25, -0.75, 10.0, 3.5];
        Assert.Equal(
            interpMod.GetFunction("sum_f64").InvokeF64WithDoubles(dblBuf),
            nativeMod.GetFunction("sum_f64").InvokeF64WithDoubles(dblBuf));
    }

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void BufferOptimization_ConstantOffsetAndExactTrapOrdering_PreservedOnCachedBuffers(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();
        var buf0 = new BufferId(0);
        var buf1 = new BufferId(1);

        // Multi-access cached buffer0: entry accesses offset 8 (proving ByteLen >= 12), loop reads offsets 0, 4, 8
        var fConstFold = mb.DefineFunction("const_fold", IrType.I32, IrType.I32);
        var initVal = fConstFold.BufLoadI32(buf0, fConstFold.ConstI32(8));
        var locSum = fConstFold.DeclareLocalI32();
        var locK = fConstFold.DeclareLocalI32();
        fConstFold.StoreLocal(locSum, initVal);
        fConstFold.StoreLocal(locK, fConstFold.ArgI32(0));
        var lblL = fConstFold.DefineLabel();
        var lblD = fConstFold.DefineLabel();
        fConstFold.MarkLabel(lblL);
        fConstFold.CheckFuel(1);
        var k = fConstFold.LoadLocal(locK);
        fConstFold.BranchIfTrue(fConstFold.LeS(k, fConstFold.ConstI32(0)), lblD);
        var s = fConstFold.Add(fConstFold.BufLoadI32(buf0, fConstFold.ConstI32(0)), fConstFold.BufLoadI32(buf0, fConstFold.ConstI32(4)));
        fConstFold.StoreLocal(locSum, fConstFold.Add(fConstFold.LoadLocal(locSum), s));
        fConstFold.StoreLocal(locK, fConstFold.Sub(k, fConstFold.ConstI32(1)));
        fConstFold.Jump(lblL);
        fConstFold.MarkLabel(lblD);
        fConstFold.Return(fConstFold.LoadLocal(locSum));

        // Exact trap ordering on cached multi-access buffer:
        // Negative constant offset on write to buf0 -> ReadOnlyBuffer MUST win over BufferOutOfBounds!
        var fTrapRoNeg = mb.DefineFunction("trap_ro_neg", IrType.I32);
        fTrapRoNeg.BufStoreI32(buf0, fTrapRoNeg.ConstI32(-4), fTrapRoNeg.ConstI32(1));
        fTrapRoNeg.BufStoreI32(buf0, fTrapRoNeg.ConstI32(0), fTrapRoNeg.ConstI32(2));
        fTrapRoNeg.Return(fTrapRoNeg.ConstI32(0));

        // Invalid buffer ID with negative constant offset -> InvalidBufferId MUST win over BufferOutOfBounds!
        var fTrapInvalidNeg = mb.DefineFunction("trap_invalid_neg", IrType.I32);
        fTrapInvalidNeg.BufStoreI32(buf1, fTrapInvalidNeg.ConstI32(-4), fTrapInvalidNeg.ConstI32(1));
        fTrapInvalidNeg.BufStoreI32(buf1, fTrapInvalidNeg.ConstI32(0), fTrapInvalidNeg.ConstI32(2));
        fTrapInvalidNeg.Return(fTrapInvalidNeg.ConstI32(0));

        // Read-only buffer with int.MaxValue offset -> ReadOnlyBuffer MUST win over BufferOutOfBounds!
        var fTrapRoMax = mb.DefineFunction("trap_ro_max", IrType.I32);
        fTrapRoMax.BufStoreI32(buf0, fTrapRoMax.ConstI32(int.MaxValue), fTrapRoMax.ConstI32(1));
        fTrapRoMax.BufStoreI32(buf0, fTrapRoMax.ConstI32(0), fTrapRoMax.ConstI32(2));
        fTrapRoMax.Return(fTrapRoMax.ConstI32(0));

        using var cm = JitCompiler.Compile(mb.Build(), backend: backend);

        byte[] data12 = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(data12.AsSpan(0, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(data12.AsSpan(4, 4), 20);
        BinaryPrimitives.WriteInt32LittleEndian(data12.AsSpan(8, 4), 5);
        Assert.Equal(5 + 3 * (10 + 20), cm.GetFunction("const_fold").InvokeWithReadOnlyBytes(data12, 3));

        byte[] data8 = new byte[8];
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => cm.GetFunction("const_fold").InvokeWithReadOnlyBytes(data8, 1));

        // Exact trap ordering checks
        BackendTestData.AssertTrap(TrapKind.ReadOnlyBuffer, () => cm.GetFunction("trap_ro_neg").InvokeWithReadOnlyBytes(data12));
        BackendTestData.AssertTrap(TrapKind.ReadOnlyBuffer, () => cm.GetFunction("trap_ro_max").InvokeWithReadOnlyBytes(data12));
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => cm.GetFunction("trap_ro_neg").InvokeWithBytes(data12));
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => cm.GetFunction("trap_ro_max").InvokeWithBytes(data12));
        BackendTestData.AssertTrap(TrapKind.InvalidBufferId, () => cm.GetFunction("trap_invalid_neg").InvokeWithReadOnlyBytes(data12));
    }

    [Fact]
    public void BufferOptimization_CheckBufWindowIsoDateAndTwoBufAndCallSurvival_MatchesInterpreter()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var mb = new IrModuleBuilder();
        var buf0 = new BufferId(0);
        var buf1 = new BufferId(1);
        var bmpDigit = mb.AddAsciiBitmapRanges(('0', '9'));

        // 1. ISO date (\d{4}-\d{2}-\d{2}) with SubConst=10 + CheckBufWindow + 10 fallthrough branches keeping ValWindow in GPR
        var fIso = mb.DefineFunction("count_iso_dates", IrType.I32, IrType.I32);
        {
            var len = fIso.ShrU(fIso.BufLen(buf0), fIso.ConstI32(1));
            var limit = fIso.Sub(len, fIso.ConstI32(10));
            var locP = fIso.DeclareLocalI32();
            var locCount = fIso.DeclareLocalI32();
            fIso.StoreLocal(locP, fIso.ArgI32(0));
            var lblLoop = fIso.DefineLabel();
            var lblNext = fIso.DefineLabel();
            var lblDone = fIso.DefineLabel();

            fIso.MarkLabel(lblLoop);
            fIso.CheckFuel(1);
            var p = fIso.LoadLocal(locP);
            fIso.BranchIfTrue(fIso.GtS(p, limit), lblDone);

            var win = fIso.CheckBufWindow(buf0, fIso.Shl(p, fIso.ConstI32(1)), 20);
            int[] digitSlots = [0, 1, 2, 3, 5, 6, 8, 9];
            foreach (int slot in digitSlots)
            {
                var c = fIso.WindowLoadU16(win, slot * 2);
                fIso.BranchIfTrue(fIso.GeU(fIso.Sub(c, fIso.ConstI32('0')), fIso.ConstI32(10)), lblNext);
            }
            fIso.BranchIfTrue(fIso.Ne(fIso.WindowLoadU16(win, 4 * 2), fIso.ConstI32('-')), lblNext);
            fIso.BranchIfTrue(fIso.Ne(fIso.WindowLoadU16(win, 7 * 2), fIso.ConstI32('-')), lblNext);
            fIso.StoreLocal(locCount, fIso.Add(fIso.LoadLocal(locCount), fIso.ConstI32(1)));

            fIso.MarkLabel(lblNext);
            fIso.StoreLocal(locP, fIso.Add(p, fIso.ConstI32(1)));
            fIso.Jump(lblLoop);

            fIso.MarkLabel(lblDone);
            fIso.Return(fIso.LoadLocal(locCount));
        }

        // 2. Two-buffer histogram (hot0 = read chars, hot1 = write i32 counters with same-block Load+Store elision)
        var fHist = mb.DefineFunction("ascii_hist", IrType.I32);
        {
            var len = fHist.ShrU(fHist.BufLen(buf0), fHist.ConstI32(1));
            var locI = fHist.DeclareLocalI32();
            var lblLoop = fHist.DefineLabel();
            var lblDone = fHist.DefineLabel();
            fHist.MarkLabel(lblLoop);
            fHist.CheckFuel(1);
            var i = fHist.LoadLocal(locI);
            fHist.BranchIfTrue(fHist.GeU(i, len), lblDone);
            var c = fHist.And(fHist.BufLoadU16(buf0, fHist.Shl(i, fHist.ConstI32(1))), fHist.ConstI32(15));
            var off = fHist.Shl(c, fHist.ConstI32(2));
            var prev = fHist.BufLoadI32(buf1, off);
            fHist.BufStoreI32(buf1, off, fHist.Add(prev, fHist.ConstI32(1)));
            fHist.StoreLocal(locI, fHist.Add(i, fHist.ConstI32(1)));
            fHist.Jump(lblLoop);
            fHist.MarkLabel(lblDone);
            fHist.Return(fHist.BufLoadI32(buf1, fHist.ConstI32(0)));
        }

        // 3. Cached buffer surviving CallLocal and FindCharBitmapU16 inside a loop
        var idHelper = mb.DeclareFunction("mix_char", IrType.I32, IrType.I32);
        var fMix = mb.GetBuilder(idHelper);
        fMix.Return(fMix.Xor(fMix.ArgI32(0), fMix.ConstI32(0x55)));

        var fSurvive = mb.DefineFunction("survive_calls", IrType.I32);
        {
            var len = fSurvive.ShrU(fSurvive.BufLen(buf0), fSurvive.ConstI32(1));
            var locP = fSurvive.DeclareLocalI32();
            var locSum = fSurvive.DeclareLocalI32();
            var lblLoop = fSurvive.DefineLabel();
            var lblDone = fSurvive.DefineLabel();
            fSurvive.MarkLabel(lblLoop);
            fSurvive.CheckFuel(1);
            var p = fSurvive.FindCharBitmapU16(buf0, fSurvive.LoadLocal(locP), bmpDigit);
            fSurvive.BranchIfTrue(fSurvive.LtS(p, fSurvive.ConstI32(0)), lblDone);
            fSurvive.BranchIfTrue(fSurvive.GeU(p, len), lblDone);
            var ch = fSurvive.BufLoadU16(buf0, fSurvive.Shl(p, fSurvive.ConstI32(1)));
            var mixed = fSurvive.CallLocalI32(idHelper, ch.AsValue());
            var chAfter = fSurvive.BufLoadU16(buf0, fSurvive.Shl(p, fSurvive.ConstI32(1)));
            fSurvive.StoreLocal(locSum, fSurvive.Add(fSurvive.LoadLocal(locSum), fSurvive.Add(mixed, chAfter)));
            fSurvive.StoreLocal(locP, fSurvive.Add(p, fSurvive.ConstI32(1)));
            fSurvive.Jump(lblLoop);
            fSurvive.MarkLabel(lblDone);
            fSurvive.Return(fSurvive.LoadLocal(locSum));
        }

        var ir = mb.Build();
        using var nativeMod = JitCompiler.Compile(ir, backend: JitBackendKind.NativeJit);
        using var interpMod = JitCompiler.Compile(ir, backend: JitBackendKind.Interpreter);

        // ISO date parity across short, exact, non-match, and multi-match inputs
        string[] inputs = ["", "2026-12-2", "2026-12-26", "x2026-12-26y2025-01-01z1999-99-99!", "9999-99-9a9999-99-99"];
        foreach (string s in inputs)
        {
            Assert.Equal(
                interpMod.GetFunction("count_iso_dates").InvokeWithReadOnlyChars(s, 0),
                nativeMod.GetFunction("count_iso_dates").InvokeWithReadOnlyChars(s, 0));
        }
        // Negative start index on ISO date MUST trap BufferOutOfBounds (NeedsNonNegCheck on CheckBufWindow!)
        BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => nativeMod.GetFunction("count_iso_dates").InvokeWithReadOnlyChars("2026-12-26", -1));
        // Odd byte-length buffer (< 20 bytes) with 19 bytes -> len = 9 chars, limit = -1, loop terminates safely with 0
        Assert.Equal(0, nativeMod.GetFunction("count_iso_dates").InvokeWithReadOnlyBytes(new byte[19], 0));

        // Two-buffer histogram parity
        char[] natCounters = new char[32]; // 64 bytes = 16 int32 buckets
        char[] intCounters = new char[32];
        const string histInput = "The quick brown fox jumps over 1234567890 lazy dogs!";
        long natRet = nativeMod.GetFunction("ascii_hist").InvokeWithCharsReadAndWrite(histInput, natCounters);
        long intRet = interpMod.GetFunction("ascii_hist").InvokeWithCharsReadAndWrite(histInput, intCounters);
        Assert.Equal(intRet, natRet);
        Assert.Equal(intCounters, natCounters);

        // Cached buffer surviving CallLocal + FindCharBitmapU16
        const string mixedInput = "abc1def23ghi4567jkl890";
        Assert.Equal(
            interpMod.GetFunction("survive_calls").InvokeWithReadOnlyChars(mixedInput),
            nativeMod.GetFunction("survive_calls").InvokeWithReadOnlyChars(mixedInput));
    }

    [Fact]
    public void BufferOptimization_Arm64Codegen_EmitsUxtwScaledMemoryAndWindowAddressOps()
    {
        var mb = new IrModuleBuilder();
        var buf0 = new BufferId(0);
        var buf1 = new BufferId(1);

        // Function 1: U16 loop + CheckBufWindow with Shl(p, 1) + I32 loop on buf1 with single-use Shl(q, 2)
        var fn = mb.DefineFunction("arm_buf_opt", IrType.I32);
        var len0 = fn.ShrU(fn.BufLen(buf0), fn.ConstI32(1));
        var len1 = fn.ShrU(fn.BufLen(buf1), fn.ConstI32(2));
        var limit = fn.Sub(len0, fn.ConstI32(10));
        var locP = fn.DeclareLocalI32();
        var locAcc = fn.DeclareLocalI32();
        var lblLoop = fn.DefineLabel();
        var lblLoop2 = fn.DefineLabel();
        var lblDone = fn.DefineLabel();

        fn.MarkLabel(lblLoop);
        fn.CheckFuel(1);
        var p = fn.LoadLocal(locP);
        fn.BranchIfTrue(fn.GtS(p, limit), lblLoop2);
        var ch = fn.BufLoadU16(buf0, fn.Shl(p, fn.ConstI32(1)));
        var win = fn.CheckBufWindow(buf0, fn.Shl(p, fn.ConstI32(1)), 20);
        var wch = fn.WindowLoadU16(win, 2);
        fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), fn.Add(ch, wch)));
        fn.StoreLocal(locP, fn.Add(p, fn.ConstI32(1)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblLoop2);
        fn.StoreLocal(locP, fn.ConstI32(0));
        var lblLoop2Body = fn.DefineLabel();
        fn.MarkLabel(lblLoop2Body);
        fn.CheckFuel(1);
        var q = fn.LoadLocal(locP);
        fn.BranchIfTrue(fn.GeU(q, len1), lblDone);
        var prev = fn.BufLoadI32(buf1, fn.Shl(q, fn.ConstI32(2)));
        var nextVal = fn.Add(prev, fn.ConstI32(1));
        fn.BufStoreI32(buf1, fn.Shl(q, fn.ConstI32(2)), nextVal);
        fn.StoreLocal(locP, fn.Add(q, fn.ConstI32(1)));
        fn.Jump(lblLoop2Body);

        fn.MarkLabel(lblDone);
        fn.Return(fn.LoadLocal(locAcc));

        byte[] arm64 = JitCompiler.EmitArm64MachineCode(mb.Build());
        Assert.Equal(0, arm64.Length % 4);

        bool hasLdrU16UxtwScaled = false;
        bool hasLdr32UxtwScaled = false;
        bool hasStr32UxtwScaled = false;
        bool hasAdd64UxtwShift1 = false;

        for (int off = 0; off < arm64.Length; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(arm64.AsSpan(off, 4));
            if ((insn & 0xFFE0_FC00u) == 0x7860_5800u) hasLdrU16UxtwScaled = true;
            if ((insn & 0xFFE0_FC00u) == 0xB860_5800u) hasLdr32UxtwScaled = true;
            if ((insn & 0xFFE0_FC00u) == 0xB820_5800u) hasStr32UxtwScaled = true;
            if ((insn & 0xFFE0_FC00u) == 0x8B20_4400u) hasAdd64UxtwShift1 = true;
        }

        Assert.True(hasLdrU16UxtwScaled, "Expected ARM64 LDRH Wt, [Xn, Wm, UXTW #1]");
        Assert.True(hasLdr32UxtwScaled, "Expected ARM64 LDR Wt, [Xn, Wm, UXTW #2]");
        Assert.True(hasStr32UxtwScaled, "Expected ARM64 STR Wt, [Xn, Wm, UXTW #2]");
        Assert.True(hasAdd64UxtwShift1, "Expected ARM64 ADD Xd, Xn, Wm, UXTW #1 for CheckBufWindow");
    }
}
