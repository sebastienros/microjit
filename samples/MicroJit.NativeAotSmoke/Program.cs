using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;

Console.WriteLine($"=== MicroJit End-to-End NativeAOT Verification ({RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.OSDescription}) ===");
Console.WriteLine($"  RuntimeFeature.IsDynamicCodeCompiled  = {RuntimeFeature.IsDynamicCodeCompiled}");
Console.WriteLine($"  RuntimeFeature.IsDynamicCodeSupported = {RuntimeFeature.IsDynamicCodeSupported}");

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException($"ASSERTION FAILED: {message}");
}

// 1. Dynamic formula JIT compilation & ExecutionSession (pure acyclic leaf -> SuppressGCTransition!)
{
    var mb = new IrModuleBuilder();
    var fn = mb.DefineFunction("eval_formula", IrType.F64, IrType.F64, IrType.F64);
    var x = fn.ArgF64(0);
    var y = fn.ArgF64(1);
    fn.Return(fn.Add(fn.Sqrt(fn.Add(fn.Mul(x, x), fn.Mul(y, y))), fn.Floor(fn.Div(x, fn.ConstF64(2.0)))));

    using var mod = JitCompiler.Compile(mb.Build());
    Require(mod.ActiveBackend == JitBackendKind.NativeJit, "Expected NativeJit backend inside NativeAOT!");
    var evalFn = mod.GetFunction("eval_formula");

    using var session = evalFn.CreateSession();
    double actual = session.InvokeF64(3.0, 4.0);
    Require(actual == 6.0, $"Expected 6.0, got {actual}");
    Console.WriteLine($"  [PASS] Dynamic F64 formula JIT + ExecutionSession: eval(3, 4) = {actual} ({mod.MachineCodeBytes} bytes)");
}

// 2. Dynamic ISO-date regex (\d{4}-\d{2}-\d{2}) with AVX2 FindCharU16 + Hoisted CheckBufWindow + AVX2 VPSHUFB SkipCharBitmapU16
{
    var mb = new IrModuleBuilder();
    var wordBmp = mb.AddAsciiBitmapRanges(('a', 'z'), ('A', 'Z'), ('0', '9'), ('_', '_'));

    var fn = mb.DefineFunction("count_dates_and_words", IrType.I32);
    var buf = new BufferId(0);
    var textLen = fn.ShrU(fn.BufLen(buf), fn.ConstI32(1));

    var locPos = fn.DeclareLocalI32();
    var locCount = fn.DeclareLocalI32();
    var lblLoop = fn.DefineLabel();
    var lblFail = fn.DefineLabel();
    var lblDone = fn.DefineLabel();

    fn.MarkLabel(lblLoop);
    var scanFrom = fn.Add(fn.LoadLocal(locPos), fn.ConstI32(4));
    var hit = fn.FindCharU16(buf, scanFrom, fn.ConstI32('-'));
    fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblDone);
    var cand = fn.Sub(hit, fn.ConstI32(4));
    fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(10)), textLen), lblDone);

    // Single hoisted 20-byte bounds-checked window for all 10 UTF-16 chars!
    var win = fn.CheckBufWindow(buf, fn.Shl(cand, fn.ConstI32(1)), 20);
    int[] digitOffsets = [0, 2, 4, 6, 10, 12, 16, 18];
    foreach (int off in digitOffsets)
    {
        var ch = fn.WindowLoadU16(win, off);
        fn.BranchIfTrue(fn.GtU(fn.Sub(ch, fn.ConstI32('0')), fn.ConstI32(9)), lblFail);
    }
    fn.BranchIfTrue(fn.Ne(fn.WindowLoadU16(win, 14), fn.ConstI32('-')), lblFail);

    fn.StoreLocal(locCount, fn.Add(fn.LoadLocal(locCount), fn.ConstI32(1)));
    fn.StoreLocal(locPos, fn.Add(cand, fn.ConstI32(10)));
    fn.Jump(lblLoop);

    fn.MarkLabel(lblFail);
    fn.StoreLocal(locPos, fn.Add(cand, fn.ConstI32(1)));
    fn.Jump(lblLoop);

    fn.MarkLabel(lblDone);
    fn.Return(fn.LoadLocal(locCount));

    // Second function testing AVX2 VPSHUFB SkipCharBitmapU16
    var fnSkip = mb.DefineFunction("skip_word", IrType.I32, IrType.I32);
    fnSkip.Return(fnSkip.SkipCharBitmapU16(buf, fnSkip.ArgI32(0), wordBmp));

    using var mod = JitCompiler.Compile(mb.Build());
    var dateFn = mod.GetFunction("count_dates_and_words");
    var skipFn = mod.GetFunction("skip_word");

    string corpus = string.Concat(Enumerable.Repeat("event=deploy date=2026-12-18 user=sebastien_ros note=not-a-date-1234 ", 500));
    var sw = Stopwatch.StartNew();
    int matches = 0;
    for (int i = 0; i < 100; i++)
        matches = (int)dateFn.InvokeWithReadOnlyChars(corpus);
    sw.Stop();

    Require(matches == 500, $"Expected 500 ISO dates, got {matches}");
    int wordEnd = (int)skipFn.InvokeWithReadOnlyChars("supercalifragilistic_12345!!!", 0);
    Require(wordEnd == 26, $"Expected wordEnd=26, got {wordEnd}");
    Console.WriteLine($"  [PASS] Dynamic AVX2 + BufWindow regex JIT: {matches} matches in {sw.Elapsed.TotalMicroseconds / 100:F1} us/run, SkipCharBitmapU16={wordEnd}");
}

// 3. Memory-safety traps (OOB, ReadOnly, DivByZero, Fuel) unwind cleanly in NativeAOT
{
    var mb = new IrModuleBuilder();

    var fOob = mb.DefineFunction("oob", IrType.I32, IrType.I32);
    var w = fOob.CheckBufWindow(new BufferId(0), fOob.ArgI32(0), 16);
    fOob.Return(fOob.WindowLoadU8(w, 15));

    var fRo = mb.DefineFunction("ro", IrType.I32);
    var wRo = fRo.CheckBufWindow(new BufferId(0), fRo.ConstI32(0), 4, writable: true);
    fRo.WindowStoreI32(wRo, 0, fRo.ConstI32(1));
    fRo.Return(fRo.ConstI32(1));

    var fDiv = mb.DefineFunction("div0", IrType.I32, IrType.I32);
    fDiv.Return(fDiv.DivS(fDiv.ConstI32(10), fDiv.ArgI32(0)));

    var fFuel = mb.DefineFunction("inf", IrType.I32);
    var lbl = fFuel.DefineLabel();
    fFuel.MarkLabel(lbl);
    fFuel.CheckFuel(1);
    fFuel.Jump(lbl);

    using var mod = JitCompiler.Compile(mb.Build());
    byte[] data = new byte[16];

    static void ExpectTrap(TrapKind expected, Action action)
    {
        try
        {
            action();
            throw new InvalidOperationException($"Expected trap {expected} but succeeded!");
        }
        catch (JitTrapException ex) when (ex.Trap == expected) { }
    }

    ExpectTrap(TrapKind.BufferOutOfBounds, () => mod.GetFunction("oob").InvokeWithReadOnlyBytes(data, 1));
    ExpectTrap(TrapKind.ReadOnlyBuffer, () => mod.GetFunction("ro").InvokeWithReadOnlyBytes(data));
    ExpectTrap(TrapKind.DivideByZero, () => mod.GetFunction("div0").InvokeI32(0));
    ExpectTrap(TrapKind.FuelExhausted, () => mod.GetFunction("inf").InvokeI32(options: new ExecutionOptions { Fuel = 100 }));
    Console.WriteLine("  [PASS] Memory-safety traps (BufferOutOfBounds, ReadOnlyBuffer, DivideByZero, FuelExhausted)");
}

// 4. NativeAOT [UnmanagedCallersOnly] host helper callback + managed exception propagation + HandleTable
{
    var handles = new HandleTable();
    var handle = handles.Alloc("MicroJitAot");

    var registry = new HostHelperRegistry();
    var hAdd = registry.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32, IrType.I32), (_, args) =>
    {
        int rawHandle = (int)args[0];
        int b = (int)args[1];
        if (b < 0) throw new ArgumentOutOfRangeException(nameof(b), "negative b");
        var tag = handles.Get<string>(new ObjectHandle((uint)rawHandle));
        return tag.Length + b;
    });

    var mb = new IrModuleBuilder();
    var mh = mb.DeclareHelper(IrType.I32, IrType.I32, IrType.I32);
    Require(mh == hAdd, "Helper ID mismatch");
    var fn = mb.DefineFunction("call_host", IrType.I32, IrType.I32, IrType.I32);
    fn.Return(fn.CallHelperI32(mh, fn.ArgI32(0).AsValue(), fn.ArgI32(1).AsValue()));

    using var mod = JitCompiler.Compile(mb.Build(), registry);
    int res = mod.GetFunction("call_host").InvokeI32((int)handle.Raw, 31);
    Require(res == 42, $"Expected 42, got {res}");

    // Verify exception propagation across native JIT frame
    bool caughtManaged = false;
    try
    {
        mod.GetFunction("call_host").InvokeI32((int)handle.Raw, -1);
    }
    catch (ArgumentOutOfRangeException)
    {
        caughtManaged = true;
    }
    Require(caughtManaged, "Expected ArgumentOutOfRangeException to propagate cleanly!");

    // Verify generational ABA protection on HandleTable
    Require(handles.Free(handle), "Expected Free to succeed");
    var reused = handles.Alloc("ReusedSlot");
    Require(reused.Index == handle.Index && reused.Generation != handle.Generation, "Expected slot reuse with bumped generation");
    Require(!handles.TryGet(handle, out _), "Expected stale generation handle to be rejected!");
    Console.WriteLine("  [PASS] NativeAOT host helper trampoline, exception propagation & generational HandleTable");
}

// 5. Concurrent Invoke + Dispose ref-counted lifetime safety
{
    using var enteredNative = new ManualResetEventSlim(false);
    using var disposeRequested = new ManualResetEventSlim(false);

    var helpers = new HostHelperRegistry();
    var hBarrier = helpers.Register(new IrFunctionSignature(IrType.I32), (_, _) =>
    {
        enteredNative.Set();
        Require(disposeRequested.Wait(TimeSpan.FromSeconds(10)), "Timed out waiting for main thread Dispose()");
        return 0;
    });

    var mb = new IrModuleBuilder();
    var hBarrierId = mb.DeclareHelper(IrType.I32);
    var fn = mb.DefineFunction("spin", IrType.I32, IrType.I32);
    fn.CallHelperI32(hBarrierId);
    var locI = fn.DeclareLocalI32();
    fn.StoreLocal(locI, fn.ArgI32(0));
    fn.While(() => fn.GtS(fn.LoadLocal(locI), fn.ConstI32(0)), () =>
    {
        fn.StoreLocal(locI, fn.Sub(fn.LoadLocal(locI), fn.ConstI32(1)));
    }, fuelPerIteration: 1);
    fn.Return(fn.ConstI32(7));

    var mod = JitCompiler.Compile(mb.Build(), helpers);
    var f = mod.GetFunction("spin");
    var t = Task.Run(() => f.InvokeI32(50_000, options: new ExecutionOptions { Fuel = 1_000_000 }));
    Require(enteredNative.Wait(TimeSpan.FromSeconds(10)), "Timed out waiting for worker to enter native JIT frame");
    Require(mod.ActiveExecutionCount == 1, "Expected active execution lease while worker is inside native JIT frame");
    mod.Dispose(); // Must NOT unmap executable memory until t completes!
    Require(mod.IsDisposed && mod.ActiveExecutionCount == 1, "Expected deferred release while execution is still active");
    disposeRequested.Set();
    Require(t.GetAwaiter().GetResult() == 7, "Concurrent invocation result mismatch");
    Require(mod.IsDisposed && mod.ActiveExecutionCount == 0, "Expected clean ref-count release after concurrent Dispose");
    Console.WriteLine("  [PASS] Concurrent Invoke + Dispose ref-counted executable memory lifetime");
}

// 6. High-level MicroJit.Expressions API (zero-reflection Compile + CompileDelegate inside NativeAOT)
{
    var x = JitExpression.Parameter(JitType.Double, "x");
    var y = JitExpression.Parameter(JitType.Double, "y");
    var hypotExpr = JitExpression.Func<double, double, double>(
        JitExpression.Sqrt(x * x + y * y),
        x, y);

    using var compiled = hypotExpr.Compile();
    Require(compiled.ActiveBackend == JitBackendKind.NativeJit, "Expected NativeJit for JitExpression in NativeAOT!");
    Require(compiled.Delegate(3.0, 4.0) == 5.0, "Expected hypot(3, 4) == 5.0");

    Func<double, double, double> del = hypotExpr.CompileDelegate();
    Require(del(5.0, 12.0) == 13.0, "Expected CompileDelegate hypot(5, 12) == 13.0");
    Console.WriteLine($"  [PASS] High-level MicroJit.Expressions zero-reflection Compile & CompileDelegate ({compiled.MachineCodeBytes} bytes)");
}

// 7. MicroJit.Expressions .NET object + per-call & bound delegate interoperability in NativeAOT
{
    var order = JitExpression.Parameter<SmokeOrder>("order");
    var getDiscount = JitExpression.Parameter<Func<SmokeOrder, double>>("getDiscount");
    var formatReceipt = (SmokeOrder o, double total) => $"{o.Customer}:{total:F2}";

    var rawTotal = JitExpression.Invoke((SmokeOrder o) => o.UnitPrice * o.Quantity, order);
    var finalTotal = rawTotal * (1.0 - JitExpression.Invoke<SmokeOrder, double>(getDiscount, order));
    var receiptExpr = JitExpression.Func<SmokeOrder, Func<SmokeOrder, double>, string>(
        JitExpression.Condition(
            JitExpression.Equal(order, JitExpression.Null()),
            JitExpression.Null(),
            JitExpression.Invoke(formatReceipt, order, finalTotal)),
        order, getDiscount);

    using var compiled = receiptExpr.Compile();
    Require(compiled.ActiveBackend == JitBackendKind.NativeJit, "Expected NativeJit for delegate interop in NativeAOT!");
    string? vipReceipt = compiled.Delegate(new SmokeOrder("Ada", 25.0, 4), o => o.Quantity >= 4 ? 0.2 : 0.0);
    Require(vipReceipt == "Ada:80.00", $"Expected 'Ada:80.00', got '{vipReceipt}'");
    Require(compiled.Delegate(null!, _ => 0.0) is null, "Expected null receipt for null order");
    Console.WriteLine($"  [PASS] MicroJit.Expressions .NET object & delegate interop in NativeAOT: {vipReceipt}");
}

// 8. JitMemoryStats & default System.Diagnostics.Metrics Meter ("MicroJit") inside NativeAOT
{
    int publishedCount = 0;
    long observedCompiled = 0;
    using var listener = new System.Diagnostics.Metrics.MeterListener();
    listener.InstrumentPublished = (instrument, ml) =>
    {
        if (instrument.Meter.Name == JitMetrics.MeterName)
        {
            publishedCount++;
            ml.EnableMeasurementEvents(instrument);
        }
    };
    listener.SetMeasurementEventCallback<long>((inst, val, _, _) =>
    {
        if (inst.Name == JitMetrics.ModulesCompiledInstrument)
            observedCompiled = val;
    });
    JitMetrics.Initialize();
    listener.Start();
    listener.RecordObservableInstruments();

    var stats = JitCompiler.GetMemoryStats();
    Require(publishedCount == 13, $"Expected 13 published MicroJit instruments, got {publishedCount}");
    Require(observedCompiled == stats.TotalModulesCompiled && stats.TotalModulesCompiled >= 7,
        $"Expected TotalModulesCompiled >= 7 matching meter, got stats={stats.TotalModulesCompiled}, meter={observedCompiled}");
    Require(stats.MappedExecutableBytes > 0, $"Expected MappedExecutableBytes > 0, got {stats.MappedExecutableBytes}");
    Console.WriteLine($"  [PASS] JitMemoryStats & Meter '{JitMetrics.MeterName}': {publishedCount} instruments, compiled={stats.TotalModulesCompiled}, mapped={stats.MappedExecutableBytes} B");
}

// 9. High-density frontend features in NativeAOT: CopyDataToBuf, RetainIr=false, ThreadStatic ExecutionHost, shared sealed HostHelperRegistry + ModuleState/CallState, scoped CodeArena
{
    var sharedRegistry = new HostHelperRegistry();
    var hRender = sharedRegistry.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32), static (host, args) =>
    {
        var modTag = (string)host.ModuleState!;
        var callTag = (string)host.CallState!;
        return (int)args[0] + modTag.Length + callTag.Length;
    });
    sharedRegistry.Seal();

    byte[] htmlChunk = "<!DOCTYPE html><html><body><h1>MicroJit High-Density Bulk Copy</h1></body></html>"u8.ToArray();
    var mb = new IrModuleBuilder();
    var dataId = mb.AddConstData(htmlChunk);
    var mh = mb.DeclareHelper(IrType.I32, IrType.I32);
    Require(mh == hRender, "Expected matching HelperId");

    var fn = mb.DefineFunction("render", IrType.I32, IrType.I32);
    fn.CopyDataToBuf(new BufferId(0), fn.ConstI32(0), dataId, fn.ConstI32(0), fn.ConstI32(htmlChunk.Length));
    fn.Return(fn.CallHelperI32(mh, fn.ArgI32(0).AsValue()));

    using var arena = new CodeArena(slabSizeBytes: 16 * 1024);
    using (var mod = JitCompiler.Compile(mb.Build(), sharedRegistry, new CompilationOptions
    {
        Backend = JitBackendKind.NativeJit,
        RetainIr = false,
        ModuleState = "TemplateA",
        CodeArena = arena,
    }))
    {
        Require(!mod.HasRetainedIr, "Expected HasRetainedIr == false");
        Require(arena.GetStats().LiveBlockCount == 1, "Expected 1 live block in scoped CodeArena");

        byte[] outBuf = new byte[128];
        var renderFn = mod.GetFunction("render");
        int res = (int)renderFn.InvokeWithBytes(outBuf, 10, callState: "Req1");
        Require(res == 10 + "TemplateA".Length + "Req1".Length, $"Unexpected render result {res}");
        Require(outBuf.AsSpan(0, htmlChunk.Length).SequenceEqual(htmlChunk), "CopyDataToBuf payload mismatch in NativeAOT");

        // Verify zero-allocation steady-state host helper dispatch in NativeAOT
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
            Require((int)renderFn.InvokeWithBytes(outBuf, i, callState: "Req1") == i + 13, "Steady-state call mismatch");
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocBytes == 0, $"Expected 0 bytes allocated in steady-state host dispatch, got {allocBytes}");
    }
    arena.Dispose();
    Require(arena.GetStats().MappedBytes == 0 && arena.GetStats().ActiveSlabCount == 0, "Expected CodeArena to unmap cleanly after dispose");
    Console.WriteLine("  [PASS] High-density frontend features (CopyDataToBuf, RetainIr=false, 0-alloc ExecutionHost, ModuleState/CallState, CodeArena)");
}

// 10. Trap-free direct-XMM/FP leaf ABI + direct native libm transcendentals in NativeAOT
{
    var x = JitExpression.Parameter(JitType.Double, "x");
    var y = JitExpression.Parameter(JitType.Double, "y");
    var z = JitExpression.Parameter(JitType.Double, "z");
    var transExpr = JitExpression.Func<double, double, double, double>(
        JitExpression.Sin(x) * JitExpression.Cos(y) + JitExpression.Pow(JitExpression.Abs(z), 0.5) + JitExpression.Exp(JitExpression.Log(2.0)),
        x, y, z);

    using var compiled = transExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, RetainIr = false });
    Require(compiled.Function.UsesDirectF64Abi, "Expected direct-F64 ABI for transcendental formula in NativeAOT!");
    double expected = Math.Sin(1.25) * Math.Cos(0.75) + Math.Pow(Math.Abs(-9.0), 0.5) + Math.Exp(Math.Log(2.0));
    double actualDel = compiled.Delegate(1.25, 0.75, -9.0);
    using var sess = compiled.CreateSession();
    double actualSess = sess.InvokeF64(1.25, 0.75, -9.0);
    Require(Math.Abs(actualDel - expected) < 1e-12 && Math.Abs(actualSess - expected) < 1e-12,
        $"Expected {expected:G17}, got del={actualDel:G17}, sess={actualSess:G17}");
    Console.WriteLine($"  [PASS] Trap-free direct-F64 ABI + direct libm transcendentals in NativeAOT: {actualSess:F6}");
}

// 11. F32 + FMA + Select + Lazy Auto-Vectorized InvokeBatch SIMD + 8-arg Expressions + TailCall + RegisterUnmanaged in NativeAOT
{
    // (a) Single (float) + Fma + Select + Lazy Auto-vectorized SIMD batch execution (InvokeBatch)
    var fx = JitExpression.Parameter<float>("fx");
    var fy = JitExpression.Parameter<float>("fy");
    var fz = JitExpression.Parameter<float>("fz");
    var f32Expr = JitExpression.Func<float, float, float, float>(
        JitExpression.Select(
            JitExpression.GreaterThan(fx, fy),
            JitExpression.Fma(fx, fy, fz),
            JitExpression.Min(JitExpression.Abs(fx), JitExpression.Sqrt(JitExpression.Abs(fz)))),
        fx, fy, fz);

    using var compiledF32 = f32Expr.Compile();
    Require(compiledF32.UsesDirectAbi && !compiledF32.UsesDirectF64Abi, "Expected DirectAbiKind.F32 in NativeAOT!");
    Require(compiledF32.CanCompileSimdBatchKernel && !compiledF32.HasSimdBatchKernel, "Expected lazy SIMD batch kernel eligibility at O1 before first InvokeBatch!");

    float[] c0 = [4f, -1.5f, 3f, -8f, 2.5f, 0.25f, 10f, -0.5f, 6f, 1.25f, -3.5f];
    float[] c1 = [2f, 2f, 1f, 0f, 4f, 1f, 3f, 2f, 6f, 0.5f, 1.0f];
    float[] c2 = [0.5f, 9f, -2f, 16f, 1f, 4f, 0.25f, 25f, 1f, 2.0f, 49.0f];
    float[] dst = new float[c0.Length];
    compiledF32.InvokeBatch(c0, c1, c2, dst);
    Require(compiledF32.HasSimdBatchKernel, "Expected lazy SIMD batch kernel to compile on first InvokeBatch in NativeAOT!");
    for (int i = 0; i < c0.Length; i++)
        Require(dst[i] == compiledF32.Delegate(c0[i], c1[i], c2[i]), $"SIMD batch mismatch at index {i}");

    // (b) 8-parameter JitExpression.Func + constant-divisor strength reduction + PopCount/Clz/Ctz + DivideUnsigned
    var p1 = JitExpression.Parameter<int>("p1");
    var p2 = JitExpression.Parameter<long>("p2");
    var p3 = JitExpression.Parameter<float>("p3");
    var p4 = JitExpression.Parameter<double>("p4");
    var p5 = JitExpression.Parameter<int>("p5");
    var p6 = JitExpression.Parameter<long>("p6");
    var p7 = JitExpression.Parameter<string>("p7");
    var p8 = JitExpression.Parameter<Func<string, int, string>>("p8");
    var sumInt = (p1 / 3)
        + JitExpression.PopCount(p5)
        + JitExpression.LeadingZeroCount(p5)
        + JitExpression.TrailingZeroCount(p5)
        + JitExpression.DivideUnsigned(p5, 2)
        + JitExpression.Convert(p3, JitType.Int32)
        + JitExpression.Convert(p4, JitType.Int32)
        + JitExpression.Convert((p2 + p6) / 5L, JitType.Int32);
    using var compiled8 = JitExpression.Func<int, long, float, double, int, long, string, Func<string, int, string>, string>(
        JitExpression.Invoke<string, int, string>(p8, p7, sumInt),
        p1, p2, p3, p4, p5, p6, p7, p8).Compile();
    string res8 = compiled8.Delegate(9, 15L, 2.5f, 4.5, 8, 10L, "aot8", static (t, v) => $"{t}:{v}");
    // 9/3=3, pop(8)=1, clz(8)=28, ctz(8)=3, 8u/2=4, (int)2.5f=2, (int)4.5=4, (15+10)/5=5 => 50
    Require(res8 == "aot8:50", $"Expected 'aot8:50', got '{res8}'");

    // (c) 100,000-step zero-stack-growth JitExpression.TailCall with MaxRecursionDepth = 4
    var prog = new JitProgramBuilder();
    var sumTail = prog.DeclareFunction("sum_tail", JitType.Int64, JitType.Int32, JitType.Int64);
    var tn = JitExpression.Parameter<int>("tn");
    var tacc = JitExpression.Parameter<long>("tacc");
    prog.DefineFunction(sumTail, JitExpression.Lambda(
        JitExpression.Condition(
            JitExpression.LessThanOrEqual(tn, 0),
            tacc,
            JitExpression.TailCall(sumTail, tn - 1, tacc + JitExpression.Convert(tn, JitType.Int64))),
        tn, tacc));
    using var tailMod = prog.Compile();
    long tri = tailMod.GetFunction("sum_tail").InvokeI64(100_000, 0L, options: new ExecutionOptions { Fuel = 200_000, MaxRecursionDepth = 4 });
    Require(tri == 5_000_050_000L, $"Expected 5000050000 from 100k tail call, got {tri}");

    // (d) Direct C-ABI HostHelperRegistry.RegisterUnmanaged resolving native C libm hypot(double, double)
    nint libm = 0;
    if (OperatingSystem.IsWindows()) NativeLibrary.TryLoad("ucrtbase.dll", out libm);
    else if (OperatingSystem.IsMacOS()) NativeLibrary.TryLoad("libSystem.B.dylib", out libm);
    else if (!NativeLibrary.TryLoad("libm.so.6", out libm)) NativeLibrary.TryLoad("libm.so", out libm);

    if (libm != 0 && NativeLibrary.TryGetExport(libm, "hypot", out nint hypotPtr) && hypotPtr != 0)
    {
        var umReg = new HostHelperRegistry();
        var sigHypot = new IrFunctionSignature(IrType.F64, IrType.F64, IrType.F64);
        var hHypot = umReg.RegisterUnmanaged(sigHypot, hypotPtr);

        var umMb = new IrModuleBuilder();
        Require(umMb.DeclareHelper(IrType.F64, IrType.F64, IrType.F64) == hHypot, "Helper signature ID mismatch");
        var umFn = umMb.DefineFunction("native_hypot", IrType.F64, IrType.F64, IrType.F64);
        umFn.Return(umFn.CallHelperF64(hHypot, umFn.ArgF64(0).AsValue(), umFn.ArgF64(1).AsValue()));

        using var umMod = JitCompiler.Compile(umMb.Build(), umReg);
        double hVal = umMod.GetFunction("native_hypot").InvokeF64(5.0, 12.0);
        Require(Math.Abs(hVal - 13.0) < 1e-12, $"Expected native hypot(5, 12) == 13.0, got {hVal}");
    }

    Console.WriteLine($"  [PASS] F32 + FMA + Select + Lazy Auto-Vectorized InvokeBatch + 8-arg + 100k TailCall + RegisterUnmanaged");
}

// 12. All 6 Optimization Presets (O0, O1, O2, O3, Os, Oz) + Adaptive Tiered Compilation in NativeAOT
{
    var mb = new IrModuleBuilder();
    var fn = mb.DefineFunction("poly_sum", IrType.I64, IrType.I32);
    var locI = fn.DeclareLocalI32();
    var locS = fn.DeclareLocalI64();
    fn.StoreLocal(locI, fn.ConstI32(0));
    fn.StoreLocal(locS, fn.ConstI64(0));
    var lblH = fn.DefineLabel();
    var lblD = fn.DefineLabel();
    fn.MarkLabel(lblH);
    fn.CheckFuel(1);
    var iv = fn.LoadLocal(locI);
    fn.BranchIfTrue(fn.GeS(iv, fn.ArgI32(0)), lblD);
    var v64 = fn.ToI64(iv);
    fn.StoreLocal(locS, fn.Add(fn.LoadLocal(locS), fn.Add(fn.Mul(v64, fn.ConstI64(3)), fn.ConstI64(1))));
    fn.StoreLocal(locI, fn.Add(iv, fn.ConstI32(1)));
    fn.Jump(lblH);
    fn.MarkLabel(lblD);
    fn.Return(fn.LoadLocal(locS));

    var ir = mb.Build();
    long expected = 0;
    for (int i = 0; i < 100; i++) expected += i * 3L + 1L;

    foreach (var level in new[] { OptimizationLevel.O0, OptimizationLevel.O1, OptimizationLevel.O2, OptimizationLevel.O3, OptimizationLevel.Os, OptimizationLevel.Oz })
    {
        using var m = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = level });
        Require(m.GetFunction("poly_sum").InvokeI64(100) == expected, $"Preset {level} result mismatch");
    }

    using var tieredMod = JitCompiler.Compile(ir, new CompilationOptions
    {
        Backend = JitBackendKind.NativeJit,
        Tiering = TieringOptions.Default with { HotThreshold = 8, BackgroundCompilation = true },
    });
    var tieredFn = tieredMod.GetFunction("poly_sum");
    Require(tieredFn.CurrentOptimizationLevel == OptimizationLevel.O1, "Expected loop function to start at O1");
    for (int i = 0; i < 16; i++)
        Require(tieredFn.InvokeI64(100) == expected, "Tiered invocation result mismatch");
    tieredMod.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();
    Require(tieredFn.CurrentOptimizationLevel == OptimizationLevel.O2, "Expected loop function to promote to O2 in NativeAOT");
    Console.WriteLine("  [PASS] All 6 optimization presets (O0..Oz) + background tiered compilation in NativeAOT");
}

// 13. Zero-reflection Unmanaged Struct Accessors, ForEachStruct, Physical Promotion & 0-Byte Span Interop
{
    var fPrice = JitField.Struct((ref SmokeLineItem x) => ref x.UnitPrice, "UnitPrice");
    var fQty = JitField.Struct((ref SmokeLineItem x) => ref x.Quantity, "Quantity");
    var fTaxable = JitField.Struct((ref SmokeLineItem x) => ref x.IsTaxable, "IsTaxable");
    var fTier = JitField.Struct((ref SmokeLineItem x) => ref x.Tier, "Tier");

    var fVecX = JitField.Struct((ref SmokeVec2 v) => ref v.X, "X");
    var fVecY = JitField.Struct((ref SmokeVec2 v) => ref v.Y, "Y");

    var buf = new BufferId(0);

    // 13a. Single-struct read-only & mutable window access (LayoutKind.Auto)
    var singlePriceExpr = JitExpression.Lambda(
        "smoke_single_line",
        JitExpression.UsingStruct<SmokeLineItem>(buf, writable: true, item =>
        {
            var net = JitExpression.Variable<double>("net");
            return JitExpression.Block(
                [net],
                JitExpression.Assign(
                    net,
                    JitExpression.Field(item, fPrice)
                    * JitExpression.Convert(JitExpression.Field(item, fQty), JitType.Double)
                    * JitExpression.Condition(JitExpression.Field(item, fTaxable), 1.1, 1.0)),
                JitExpression.PreIncrementAssign(JitExpression.Field(item, fQty)),
                net);
        }));

    using (var compiledSingle = singlePriceExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        var single = new SmokeLineItem { UnitPrice = 25.0, Quantity = 4, IsTaxable = true, Tier = SmokeTier.Gold };
        double p = compiledSingle.InvokeDoubleWithStruct(ref single);
        Require(Math.Abs(p - 110.0) < 1e-12, $"Expected single struct price 110.0, got {p}");
        Require(single.Quantity == 5, $"Expected mutated Quantity == 5, got {single.Quantity}");
    }

    // 13b. ForEachStruct<T> aggregation into a physically-promoted StructVariable<SmokeVec2> with 0B steady-state allocations
    var acc = JitExpression.StructVariable<SmokeVec2>("acc");
    var aggExpr = JitExpression.Lambda(
        "smoke_agg_lines",
        JitExpression.Block(
            [acc],
            JitExpression.ForEachStruct<SmokeLineItem>(buf, writable: false, item =>
                JitExpression.Block(
                    JitExpression.AddAssign(
                        JitExpression.Field(acc, fVecX),
                        JitExpression.Field(item, fPrice)
                        * JitExpression.Convert(JitExpression.Field(item, fQty), JitType.Double)
                        * JitExpression.Condition(JitExpression.Field(item, fTaxable), 1.08, 1.0)),
                    JitExpression.AddAssign(
                        JitExpression.Field(acc, fVecY),
                        JitExpression.Convert(JitExpression.Field(item, fTier), JitType.Double)))),
            JitExpression.Field(acc, fVecX) + JitExpression.Field(acc, fVecY)));

    var items = new SmokeLineItem[128];
    double expectedAgg = 0.0;
    for (int i = 0; i < items.Length; i++)
    {
        double price = 10.0 + (i % 7) * 3.5;
        int qty = 1 + (i % 5);
        bool tax = (i & 1) == 0;
        var tier = (SmokeTier)(i % 3);
        items[i] = new SmokeLineItem { UnitPrice = price, Quantity = qty, IsTaxable = tax, Tier = tier };
        expectedAgg += price * qty * (tax ? 1.08 : 1.0) + (int)tier;
    }

    using (var compiledAgg = aggExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    using (var handle = compiledAgg.CreateHandle())
    {
        double warm = handle.InvokeF64WithReadOnlySpan<SmokeLineItem>(items);
        Require(Math.Abs(warm - expectedAgg) < 1e-9, $"Expected span agg {expectedAgg}, got {warm}");

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        double totalCheck = 0.0;
        for (int i = 0; i < 1000; i++)
            totalCheck += handle.InvokeF64WithReadOnlySpan<SmokeLineItem>(items);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Require(allocAfter - allocBefore == 0, $"Expected 0 bytes allocated across 1000 span invocations, got {allocAfter - allocBefore} B");
        Require(Math.Abs(totalCheck - expectedAgg * 1000.0) < 1e-6, "Steady-state span agg sum mismatch");
    }

    // 13c. Pure scalar physical promotion preserves DirectF64 ABI + SIMD batch eligibility in NativeAOT
    var ax = JitExpression.Parameter<double>("ax");
    var ay = JitExpression.Parameter<double>("ay");
    var v = JitExpression.StructVariable<SmokeVec2>("v");
    var promotedScalar = JitExpression.Func<double, double, double>(
        JitExpression.Block(
            [v],
            JitExpression.Assign(v, JitExpression.NewStruct<SmokeVec2>((fVecX, ax * 2.0), (fVecY, ay + 3.0))),
            JitExpression.Sqrt(
                JitExpression.Field(v, fVecX) * JitExpression.Field(v, fVecX)
                + JitExpression.Field(v, fVecY) * JitExpression.Field(v, fVecY))),
        ax, ay);

    using (var compiledScalar = promotedScalar.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        Require(compiledScalar.UsesDirectF64Abi, "Expected physically-promoted scalar Vec2 function to use DirectF64 ABI");
        Require(compiledScalar.CanCompileSimdBatchKernel, "Expected physically-promoted scalar Vec2 function to support SIMD batch kernel");
        double res = compiledScalar.Delegate(1.5, 1.0); // sqrt(3^2 + 4^2) = 5.0
        Require(Math.Abs(res - 5.0) < 1e-12, $"Expected promoted Vec2 hypot == 5.0, got {res}");
    }

    Console.WriteLine("  [PASS] Zero-reflection struct accessors (LayoutKind.Auto), ForEachStruct (0 B alloc), and physical promotion (DirectF64 + SIMD)");
}

// 14. Phase 2: Zero-reflection Class, Nested ObjectRef, String & Array Accessors in Cooperative-GC NativeAOT
{
    Require(ClrObjectLayout.ObjectDataOffset == IntPtr.Size, $"Unexpected ObjectDataOffset {ClrObjectLayout.ObjectDataOffset}");
    Require(ClrObjectLayout.StringLengthOffset >= ClrObjectLayout.ObjectDataOffset, "Invalid StringLengthOffset");
    Require(ClrObjectLayout.StringFirstCharOffset > ClrObjectLayout.StringLengthOffset, "Invalid StringFirstCharOffset");

    var fCustName = JitField.Class((SmokeCustomerClass c) => ref SmokeClassAccessors.CustomerName(c), "Name");
    var fCustTier = JitField.Class((SmokeCustomerClass c) => ref c.Tier, "Tier");
    var fOrdCust = JitField.Class((SmokeOrderClass o) => ref o.Customer, "Customer");
    var fOrdPrice = JitField.Class((SmokeOrderClass o) => ref o.UnitPrice, "UnitPrice");
    var fOrdQty = JitField.Class((SmokeOrderClass o) => ref o.Quantity, "Quantity");
    var fOrdTax = JitField.Class((SmokeOrderClass o) => ref o.IsTaxable, "IsTaxable");

    // 14a. ForEachArray<SmokeOrderClass> + nested ObjectRef + StringLength/StringChar + 0-byte steady-state allocations
    var arrParam = JitExpression.Parameter<SmokeOrderClass[]>("orders");
    var total = JitExpression.Variable<double>("total");
    var custVar = JitExpression.Variable<SmokeCustomerClass>("cust");
    var nameVar = JitExpression.Variable<string>("name");
    var scanExpr = JitExpression.Func<SmokeOrderClass[], double>(
        JitExpression.Block(
            [total],
            JitExpression.ForEachArray<SmokeOrderClass>(arrParam, ord =>
                JitExpression.Block(
                    [custVar, nameVar],
                    JitExpression.Assign(custVar, JitExpression.Field(ord, fOrdCust)),
                    JitExpression.Assign(nameVar, JitExpression.Field(custVar, fCustName)),
                    JitExpression.AddAssign(
                        total,
                        JitExpression.Field(ord, fOrdPrice)
                        * JitExpression.Convert(JitExpression.Field(ord, fOrdQty), JitType.Double)
                        * JitExpression.Condition(JitExpression.Field(ord, fOrdTax), 1.08, 1.0)
                        + JitExpression.Convert(JitExpression.Field(custVar, fCustTier) + JitExpression.StringLength(nameVar) + JitExpression.StringChar(nameVar, 0), JitType.Double)))),
            total),
        arrParam, "smoke_class_scan");

    var orders = new SmokeOrderClass[64];
    double expectedTotal = 0.0;
    for (int i = 0; i < orders.Length; i++)
    {
        var cust = new SmokeCustomerClass { Name = (i & 1) == 0 ? "Alice" : "Sebastien", Tier = (SmokeTier)(i % 3) };
        double price = 15.0 + (i % 5) * 2.5;
        int qty = 1 + (i % 4);
        bool tax = (i % 3) != 0;
        orders[i] = new SmokeOrderClass { Customer = cust, UnitPrice = price, Quantity = qty, IsTaxable = tax };
        expectedTotal += price * qty * (tax ? 1.08 : 1.0) + (int)cust.Tier + cust.Name.Length + cust.Name[0];
    }

    using (var compiledScan = scanExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        Require(compiledScan.UsesDirectObjectAbi, "Expected direct object ABI for SmokeOrderClass[] scan");
        var fn = compiledScan.Delegate;
        double warm = fn(orders);
        Require(Math.Abs(warm - expectedTotal) < 1e-9, $"Expected class scan {expectedTotal}, got {warm}");

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        double sumCheck = 0.0;
        for (int i = 0; i < 1000; i++)
            sumCheck += fn(orders);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Require(allocAfter - allocBefore == 0, $"Expected 0 bytes allocated across 1000 class-array invocations, got {allocAfter - allocBefore} B");
        Require(Math.Abs(sumCheck - expectedTotal * 1000.0) < 1e-5, "Steady-state class scan sum mismatch");

        bool gotNullTrap = false;
        try { _ = fn(null!); }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.NullReference) { gotNullTrap = true; }
        Require(gotNullTrap, "Expected TrapKind.NullReference on null SmokeOrderClass[]");
    }

    // 14b. Direct primitive field mutation + ObjPtr return under NativeAOT
    var ordParam = JitExpression.Parameter<SmokeOrderClass>("ord");
    var mutateAndReturnCust = JitExpression.Func<SmokeOrderClass, SmokeCustomerClass>(
        JitExpression.Block(
            JitExpression.PreIncrementAssign(JitExpression.Field(ordParam, fOrdQty)),
            JitExpression.Field(ordParam, fOrdCust)),
        ordParam, "smoke_obj_return");

    using (var compiledRet = mutateAndReturnCust.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        var sampleOrder = orders[0];
        int prevQty = sampleOrder.Quantity;
        var returnedCust = compiledRet.Delegate(sampleOrder);
        Require(ReferenceEquals(returnedCust, sampleOrder.Customer), "Expected returned ObjPtr to be identical Customer instance");
        Require(sampleOrder.Quantity == prevQty + 1, "Expected mutated Quantity on SmokeOrderClass");
    }

    Console.WriteLine("  [PASS] Phase 2 class/nested-ObjectRef/string/T[] accessors ([UnsafeAccessor], 0 B alloc, ObjPtr return, NullReference trap) in NativeAOT");
}

// 15. Phase 3: Zero-Reflection MethodTable* Type Tokens, GDV & Tiered Inline Caches
{
    Require(ClrObjectLayout.IsTypeTokenSupported, "Expected ClrObjectLayout.IsTypeTokenSupported == true in NativeAOT");
    Require(ClrObjectLayout.TypeTokenOffset >= 0, $"Expected non-negative TypeTokenOffset, got {ClrObjectLayout.TypeTokenOffset}");

    var tokBase = ClrObjectLayout.GetExactTypeToken<SmokePolyBase>();
    var tokAlpha = ClrObjectLayout.GetExactTypeToken<SmokePolyAlpha>();
    var tokBeta = ClrObjectLayout.GetExactTypeToken<SmokePolyBeta>();
    var tokGamma = ClrObjectLayout.GetExactTypeToken<SmokePolyGamma>();
    var tokStr = JitTypeToken.String;
    var tokIntArr = JitTypeToken.ForArray<int>();
    Require(tokBase.IsValid && tokAlpha.IsValid && tokBeta.IsValid && tokGamma.IsValid, "Expected valid NativeAOT type tokens");
    Require(tokBase.RawToken != tokAlpha.RawToken && tokAlpha.RawToken != tokBeta.RawToken && tokBeta.RawToken != tokGamma.RawToken,
        "Expected distinct NativeAOT exact type tokens for base and concrete derived classes");
    Require(tokStr.IsValid && tokIntArr.IsValid && tokStr.RawToken != tokIntArr.RawToken, "Expected distinct string and array type tokens");

    var fBaseId = JitField.Class((SmokePolyBase b) => ref b.BaseId, "BaseId");
    var fAlphaScale = JitField.Class((SmokePolyAlpha a) => ref a.Scale, "Scale");
    var fBetaBonus = JitField.Class((SmokePolyBeta b) => ref b.Bonus, "Bonus");
    var fGammaMul = JitField.Class((SmokePolyGamma g) => ref g.Multiplier, "Multiplier");

    // 15a. IsExactType<T> & CheckExactType<T>
    var objParam = JitExpression.Parameter<SmokePolyBase>("obj");
    var isAlphaExpr = JitExpression.Func<SmokePolyBase, bool>(JitExpression.IsExactType(objParam, tokAlpha), objParam, "smoke_is_alpha");
    using (var compiledIs = isAlphaExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        Require(compiledIs.Delegate(new SmokePolyAlpha { BaseId = 1, Scale = 2.0 }), "Expected IsExactType<Alpha>(alpha) == true");
        Require(!compiledIs.Delegate(new SmokePolyBase { BaseId = 1 }), "Expected IsExactType<Alpha>(base) == false");
        Require(!compiledIs.Delegate(new SmokePolyBeta { BaseId = 1, Bonus = 5.0 }), "Expected IsExactType<Alpha>(beta) == false");
        Require(!compiledIs.Delegate(null!), "Expected IsExactType<Alpha>(null) == false");
    }

    var checkAlphaExpr = JitExpression.Func<SmokePolyBase, double>(
        JitExpression.Field(JitExpression.CheckExactType(objParam, tokAlpha), fAlphaScale),
        objParam, "smoke_check_alpha");
    using (var compiledChk = checkAlphaExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        Require(Math.Abs(compiledChk.Delegate(new SmokePolyAlpha { BaseId = 2, Scale = 3.5 }) - 3.5) < 1e-12, "Expected CheckExactType hit");
        bool gotTypeMismatch = false;
        try { _ = compiledChk.Delegate(new SmokePolyBeta { BaseId = 2, Bonus = 9.0 }); }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.TypeMismatch) { gotTypeMismatch = true; }
        Require(gotTypeMismatch, "Expected TrapKind.TypeMismatch on CheckExactType mismatch");
    }

    // 15b. Tier-0 -> Tier-1 Monomorphic IC -> Deopt to Bimorphic -> Megamorphic + 0 B steady-state alloc
    var arrParam = JitExpression.Parameter<SmokePolyBase[]>("items");
    var sumVar = JitExpression.Variable<double>("sum");
    var dispatchExpr = JitExpression.Func<SmokePolyBase[], double>(
        JitExpression.Block(
            [sumVar],
            JitExpression.ForEachArray<SmokePolyBase>(arrParam, item =>
                JitExpression.AddAssign(
                    sumVar,
                    JitExpression.TypeDispatch(
                        item,
                        fallback: JitExpression.Constant(-1.0),
                        JitExpression.TypeCase(tokAlpha, a => JitExpression.Convert(JitExpression.Field(a, fBaseId), JitType.Double) * JitExpression.Field(a, fAlphaScale)),
                        JitExpression.TypeCase(tokBeta, b => JitExpression.Convert(JitExpression.Field(b, fBaseId), JitType.Double) + JitExpression.Field(b, fBetaBonus)),
                        JitExpression.TypeCase(tokGamma, g => JitExpression.Convert(JitExpression.Field(g, fBaseId), JitType.Double) * JitExpression.Convert(JitExpression.Field(g, fGammaMul), JitType.Double)))),
                fuelPerIteration: 0),
            sumVar),
        arrParam, "smoke_poly_ic");

    var gammaOnly = new SmokePolyBase[32];
    var betaOnly = new SmokePolyBase[32];
    var mixed = new SmokePolyBase[32];
    double expGamma = 0, expBeta = 0, expMixed = 0;
    for (int i = 0; i < 32; i++)
    {
        var g = new SmokePolyGamma { BaseId = i + 1, Multiplier = 3 };
        var b = new SmokePolyBeta { BaseId = i + 1, Bonus = 7.5 };
        var a = new SmokePolyAlpha { BaseId = i + 1, Scale = 2.5 };
        gammaOnly[i] = g;
        expGamma += (i + 1) * 3.0;
        betaOnly[i] = b;
        expBeta += (i + 1) + 7.5;
        mixed[i] = (i % 3) switch { 0 => a, 1 => b, _ => g };
        expMixed += (i % 3) switch { 0 => (i + 1) * 2.5, 1 => (i + 1) + 7.5, _ => (i + 1) * 3.0 };
    }

    using var compiledIc = dispatchExpr.Compile(new JitCompileOptions
    {
        Backend = JitBackendKind.NativeJit,
        Optimization = OptimizationLevel.O2,
        Tiering = new TieringOptions
        {
            Enabled = true,
            InitialTier = ExecutionTier.O0,
            LoopInitialTier = ExecutionTier.O1,
            HotThreshold = 4,
            DeoptMissThreshold = 8,
            BackgroundCompilation = false,
        },
    });

    Require(compiledIc.TypeProfileSiteCount == 1, $"Expected 1 type profile site, got {compiledIc.TypeProfileSiteCount}");
    var icFn = compiledIc.Delegate;

    // Warm monomorphically on Gamma (registered LAST!) -> promotes to O2 with Monomorphic IC
    for (int i = 0; i < 6; i++)
        Require(Math.Abs(icFn(gammaOnly) - expGamma) < 1e-9, "Gamma monomorphic IC result mismatch");

    Require(compiledIc.CurrentOptimizationLevel == OptimizationLevel.O2, "Expected O2 after Tier-1 IC promotion");
    var monoSnap = compiledIc.GetTypeProfile(0);
    Require(monoSnap.State == TypeProfileState.Monomorphic && monoSnap.PrimaryToken == tokGamma.RawToken,
        $"Expected Monomorphic Gamma profile, got {monoSnap}");

    // Steady-state 0 B allocation on monomorphic IC hit
    long allocStart = GC.GetAllocatedBytesForCurrentThread();
    double icAcc = 0;
    for (int i = 0; i < 500; i++)
        icAcc += icFn(gammaOnly);
    long allocEnd = GC.GetAllocatedBytesForCurrentThread();
    Require(allocEnd - allocStart == 0, $"Expected 0 B allocated across 500 IC calls, got {allocEnd - allocStart} B");
    Require(Math.Abs(icAcc - expGamma * 500.0) < 1e-5, "Steady-state monomorphic IC sum mismatch");

    // Shift traffic to Beta -> triggers bounded deopt #1 (Monomorphic -> Bimorphic)
    for (int i = 0; i < 4; i++)
        Require(Math.Abs(icFn(betaOnly) - expBeta) < 1e-9, "Beta fallback/deopt result mismatch");
    Require(compiledIc.DeoptCount >= 1, $"Expected DeoptCount >= 1 after type shift, got {compiledIc.DeoptCount}");
    Require(compiledIc.GetTypeProfile(0).State == TypeProfileState.Bimorphic, $"Expected Bimorphic profile, got {compiledIc.GetTypeProfile(0)}");

    // Shift traffic to 3-way mixed -> transitions to Megamorphic and stabilizes cleanly
    for (int i = 0; i < 4; i++)
        Require(Math.Abs(icFn(mixed) - expMixed) < 1e-9, "Mixed megamorphic result mismatch");
    Require(compiledIc.GetTypeProfile(0).State == TypeProfileState.Megamorphic, $"Expected Megamorphic profile, got {compiledIc.GetTypeProfile(0)}");

    Console.WriteLine($"  [PASS] Phase 3 GDV & inline caches (MethodTable* offset={ClrObjectLayout.TypeTokenOffset}, Mono->Bi->Mega deopts={compiledIc.DeoptCount}, 0 B alloc) in NativeAOT");
}

// 16. Phase 4: GC Write-Barrier Reference Field/Array Stores, Array Covariance & Embedded Struct-in-Class in NativeAOT
{
    Require(ClrObjectLayout.IsWriteBarrierSupported, "Expected ClrObjectLayout.IsWriteBarrierSupported == true in NativeAOT");
    Require(ClrObjectLayout.IsArrayCovarianceSupported, "Expected ClrObjectLayout.IsArrayCovarianceSupported == true in NativeAOT");

    var fBoxChild = JitField.Class((SmokeRefBox b) => ref b.Child, "Child");
    var fBoxTag = JitField.Class((SmokeRefBox b) => ref b.Tag, "Tag");
    var fBoxBounds = JitField.ClassStruct((SmokeRefBox b) => ref b.Bounds, "Bounds");
    var fBoundsW = JitField.Struct((ref SmokeBounds b) => ref b.Width, "Width");
    var fBoundsH = JitField.Struct((ref SmokeBounds b) => ref b.Height, "Height");
    var boundsLayout = new JitStructLayout<SmokeBounds>(fBoundsW, fBoundsH);

    // 16a. Gen 2 <- Gen 0 GC write-barrier stress on ObjStoreObj & WindowStoreObj in NativeAOT
    const int StressN = 256;
    var gen2Boxes = new SmokeRefBox[StressN];
    var gen2Arr = new SmokePolyAlpha?[StressN];
    for (int i = 0; i < StressN; i++)
        gen2Boxes[i] = new SmokeRefBox { Id = i };

    for (int g = 0; g < 16 && (GC.GetGeneration(gen2Boxes[0]) < 2 || GC.GetGeneration(gen2Arr) < 2); g++)
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    Require(GC.GetGeneration(gen2Boxes[0]) == 2 && GC.GetGeneration(gen2Arr) == 2, "Expected Gen 2 promotion in NativeAOT stress");

    var pBox = JitExpression.Parameter<SmokeRefBox>("box");
    var pChild = JitExpression.Parameter<SmokePolyAlpha>("child");
    var pTag = JitExpression.Parameter<string>("tag");
    var setRefFields = JitExpression.Action<SmokeRefBox, SmokePolyAlpha, string>(
        JitExpression.Block(
            JitExpression.Assign(JitExpression.Field(pBox, fBoxChild), pChild),
            JitExpression.Assign(JitExpression.Field(pBox, fBoxTag), pTag),
            JitExpression.Empty()),
        pBox, pChild, pTag, "smoke_set_ref_fields");

    var pAlphaArr = JitExpression.Parameter<SmokePolyAlpha[]>("arr");
    var pIdx = JitExpression.Parameter<int>("idx");
    var setAlphaElem = JitExpression.Action<SmokePolyAlpha[], int, SmokePolyAlpha>(
        JitExpression.ArraySet<SmokePolyAlpha>(pAlphaArr, pIdx, pChild),
        pAlphaArr, pIdx, pChild, "smoke_set_ref_elem");

    using (var cSetFields = setRefFields.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    using (var cSetElem = setAlphaElem.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        var fnFields = cSetFields.Delegate;
        var fnElem = cSetElem.Delegate;

        for (int round = 1; round <= 4; round++)
        {
            for (int i = 0; i < StressN; i++)
            {
                var c = new SmokePolyAlpha { BaseId = round * 10_000 + i, Scale = i * 1.5 };
                string tag = string.Create(null, $"aot-{round}-{i}");
                fnFields(gen2Boxes[i], c, tag);
                fnElem(gen2Arr!, i, c);
            }

            // Allocate Gen 0 noise and force full compacting GC
            long noise = 0;
            for (int k = 0; k < 2000; k++)
                noise += (new byte[128 + (k & 31)])[0];
            GC.KeepAlive(noise);
            GC.Collect(0, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            for (int i = 0; i < StressN; i++)
            {
                int expId = round * 10_000 + i;
                Require(gen2Boxes[i].Child is not null && gen2Boxes[i].Child!.BaseId == expId, $"Gen2 box child corrupted at {i}");
                Require(gen2Boxes[i].Tag == $"aot-{round}-{i}", $"Gen2 box tag corrupted at {i}");
                Require(ReferenceEquals(gen2Arr[i], gen2Boxes[i].Child), $"Gen2 array slot corrupted at {i}");
            }
        }
    }

    // 16b. Array covariance type safety in NativeAOT (class, interface & jagged value-type array rejection)
    var pBaseArr = JitExpression.Parameter<SmokePolyBase[]>("baseArr");
    var pBaseVal = JitExpression.Parameter<SmokePolyBase>("baseVal");
    var setBaseElem = JitExpression.Action<SmokePolyBase[], int, SmokePolyBase>(
        JitExpression.ArraySet<SmokePolyBase>(pBaseArr, pIdx, pBaseVal),
        pBaseArr, pIdx, pBaseVal, "smoke_cov_base");

    using (var cCov = setBaseElem.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        SmokePolyBase[] covAlphas = new SmokePolyAlpha[] { new() { BaseId = 1 }, new() { BaseId = 2 } };
        var goodAlpha = new SmokePolyAlpha { BaseId = 99 };
        cCov.Delegate(covAlphas, 0, goodAlpha);
        Require(ReferenceEquals(covAlphas[0], goodAlpha), "Expected covariant SmokePolyAlpha store to succeed");
        cCov.Delegate(covAlphas, 1, null!);
        Require(covAlphas[1] is null, "Expected null store into covariant array to succeed");

        bool trappedCov = false;
        try { cCov.Delegate(covAlphas, 0, new SmokePolyBeta { BaseId = 7 }); }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.TypeMismatch) { trappedCov = true; }
        Require(trappedCov, "Expected TrapKind.TypeMismatch storing SmokePolyBeta into SmokePolyAlpha[] in NativeAOT");
        Require(ReferenceEquals(covAlphas[0], goodAlpha), "Expected slot unchanged after covariant trap");
    }

    // Interface array covariance (NativeAOT inline interface map!)
    var pIfaceArr = JitExpression.Parameter<ISmokeTag[]>("iArr");
    var pIfaceVal = JitExpression.Parameter<ISmokeTag>("iVal");
    var setIfaceElem = JitExpression.Action<ISmokeTag[], int, ISmokeTag>(
        JitExpression.ArraySet<ISmokeTag>(pIfaceArr, pIdx, pIfaceVal),
        pIfaceArr, pIdx, pIfaceVal, "smoke_cov_iface");

    using (var cIface = setIfaceElem.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        ISmokeTag[] subIfaceArr = new ISmokeSubTag[2];
        var goodSub = new SmokeSubTagImpl();
        cIface.Delegate(subIfaceArr, 0, goodSub);
        Require(ReferenceEquals(subIfaceArr[0], goodSub), "Expected interface covariant store in NativeAOT");

        bool trappedIface = false;
        try { cIface.Delegate(subIfaceArr, 0, new SmokeBaseTagImpl()); }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.TypeMismatch) { trappedIface = true; }
        Require(trappedIface, "Expected TrapKind.TypeMismatch on interface covariance mismatch in NativeAOT");
    }

    // Array[] superclass covariance & jagged object[][] vs int[] rejection (exercises NativeAOT union-MT array flags!)
    var pObjArr = JitExpression.Parameter<object[]>("objArr");
    var pObjVal = JitExpression.Parameter<object>("objVal");
    var setObjElem = JitExpression.Action<object[], int, object>(
        JitExpression.ArraySet<object>(pObjArr, pIdx, pObjVal),
        pObjArr, pIdx, pObjVal, "smoke_cov_obj");

    using (var cObj = setObjElem.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        object[] arrOfArray = new Array[2];
        var strArr = new[] { "ok" };
        cObj.Delegate(arrOfArray, 0, strArr);
        Require(ReferenceEquals(arrOfArray[0], strArr), "Expected string[] into Array[] to succeed in NativeAOT");

        bool trappedNonArr = false;
        try { cObj.Delegate(arrOfArray, 1, new SmokePolyAlpha()); }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.TypeMismatch) { trappedNonArr = true; }
        Require(trappedNonArr, "Expected TrapKind.TypeMismatch storing non-array into Array[] in NativeAOT");

        object[] jaggedObj = new object[2][];
        cObj.Delegate(jaggedObj, 0, strArr);
        Require(ReferenceEquals(jaggedObj[0], strArr), "Expected string[] into object[][] to succeed in NativeAOT");

        bool trappedIntArr = false;
        try { cObj.Delegate(jaggedObj, 1, new int[] { 1, 2 }); }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.TypeMismatch) { trappedIntArr = true; }
        Require(trappedIntArr, "Expected TrapKind.TypeMismatch storing int[] into object[][] in NativeAOT");
    }

    // 16c. Embedded struct-in-class zero-copy chained access + StructVariable + StoreStruct (0 B alloc)
    var localB = JitExpression.StructVariable<SmokeBounds>("b");
    var fSubWidth = fBoxBounds.SubField(fBoundsW);
    var mutateEmbedded = JitExpression.Func<SmokeRefBox, double>(
        JitExpression.Block(
            [localB],
            JitExpression.Assign(localB, JitExpression.Field(pBox, fBoxBounds)),
            JitExpression.MultiplyAssign(JitExpression.Field(localB, fBoundsW), 2.0),
            JitExpression.AddAssign(JitExpression.Field(localB, fBoundsH), 1.5),
            JitExpression.StoreStruct(JitExpression.Field(pBox, fBoxBounds), localB, boundsLayout),
            JitExpression.Field(pBox, fSubWidth) + JitExpression.Field(JitExpression.Field(pBox, fBoxBounds), fBoundsH)),
        pBox, "smoke_embedded_struct");

    using (var cEmb = mutateEmbedded.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 }))
    {
        var sampleBox = new SmokeRefBox { Bounds = new SmokeBounds { Width = 3.0, Height = 4.0 } };
        double areaSum = cEmb.Delegate(sampleBox); // Width=6.0, Height=5.5 => 11.5
        Require(Math.Abs(areaSum - 11.5) < 1e-12, $"Expected embedded struct result 11.5, got {areaSum}");
        Require(Math.Abs(sampleBox.Bounds.Width - 6.0) < 1e-12 && Math.Abs(sampleBox.Bounds.Height - 5.5) < 1e-12, "Embedded struct mutation mismatch");

        long a0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
        {
            sampleBox.Bounds.Width = 3.0;
            sampleBox.Bounds.Height = 4.0;
            _ = cEmb.Delegate(sampleBox);
        }
        long a1 = GC.GetAllocatedBytesForCurrentThread();
        Require(a1 - a0 == 0, $"Expected 0 B allocated across 500 embedded struct calls in NativeAOT, got {a1 - a0} B");
    }

    Console.WriteLine("  [PASS] Phase 4 GC write barriers (Gen2<-Gen0 stress), class/interface array covariance, and embedded struct-in-class (0 B alloc) in NativeAOT");
}

Console.WriteLine("=== ALL NATIVEAOT CHECKS PASSED! ===");

sealed record SmokeOrder(string Customer, double UnitPrice, int Quantity);

enum SmokeTier : byte { Standard = 0, Gold = 1, Platinum = 2 }

[StructLayout(LayoutKind.Auto)]
struct SmokeLineItem
{
    public double UnitPrice;
    public int Quantity;
    public bool IsTaxable;
    public SmokeTier Tier;
}

struct SmokeVec2
{
    public double X;
    public double Y;
}

sealed class SmokeCustomerClass
{
    public string Name { get; set; } = string.Empty;
    public SmokeTier Tier;
}

sealed class SmokeOrderClass
{
    public SmokeCustomerClass Customer = null!;
    public double UnitPrice;
    public int Quantity;
    public bool IsTaxable;
}

class SmokePolyBase
{
    public int BaseId;
}

sealed class SmokePolyAlpha : SmokePolyBase
{
    public double Scale;
}

sealed class SmokePolyBeta : SmokePolyBase
{
    public double Bonus;
}

sealed class SmokePolyGamma : SmokePolyBase
{
    public int Multiplier;
}

struct SmokeBounds
{
    public double Width;
    public double Height;
}

sealed class SmokeRefBox
{
    public int Id;
    public SmokePolyAlpha? Child;
    public string? Tag;
    public SmokeBounds Bounds;
}

interface ISmokeTag { }
interface ISmokeSubTag : ISmokeTag { }
sealed class SmokeBaseTagImpl : ISmokeTag { }
sealed class SmokeSubTagImpl : ISmokeSubTag { }

static class SmokeClassAccessors
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Name>k__BackingField")]
    public static extern ref string CustomerName(SmokeCustomerClass c);
}
