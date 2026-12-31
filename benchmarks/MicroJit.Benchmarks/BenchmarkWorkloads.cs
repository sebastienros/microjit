using System.Text;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Benchmarks;

/// <summary>
/// Canonical, deterministic IR workloads and input corpora shared across all compilation,
/// runtime, code-size, and tiered-compilation benchmarks.
/// </summary>
internal static class BenchmarkWorkloads
{
    public static IrModule PricingExpr { get; } = BuildPricingExprModule();
    public static IrModule TranscendentalExpr { get; } = BuildTranscendentalModule();
    public static IrModule CountedLoop { get; } = BuildCountedLoopModule();
    public static IrModule CallGraph { get; } = BuildCallGraphModule();
    public static IrModule Mandelbrot { get; } = BuildMandelbrotModule();
    public static IrModule TailRecursion { get; } = BuildTailRecursionModule();
    public static IrModule BufferChecksum { get; } = BuildBufferChecksumModule();
    public static IrModule RegexIsoDate { get; } = BuildRegexIsoDateModule();
    public static IrModule WordCountBitmap { get; } = BuildWordCountBitmapModule();
    public static IrModule TemplateRender { get; } = BuildTemplateRenderModule();
    public static IrModule TwentyFunctions { get; } = BuildTwentyFunctionModule();
    public static IrModule SingleStructPrice { get; } = DotNetInteropBenchmarks.BuildSingleStructPriceIr();
    public static IrModule IndexedStructLookup { get; } = DotNetInteropBenchmarks.BuildIndexedStructLookupIr();
    public static IrModule StructOrderScan { get; } = DotNetInteropBenchmarks.BuildStructOrderScanIr();
    public static IrModule StructOrderMutate { get; } = DotNetInteropBenchmarks.BuildStructOrderMutateIr();
    public static IrModule StructOrderTransform { get; } = DotNetInteropBenchmarks.BuildStructOrderTransformIr();
    public static IrModule PromotedVec2 { get; } = DotNetInteropBenchmarks.BuildPromotedVec2Ir();
    public static IrModule ClassOrderScan { get; } = DotNetInteropBenchmarks.BuildClassOrderScanIr();
    public static IrModule PolymorphicOrderScan { get; } = DotNetInteropBenchmarks.BuildPolymorphicOrderScanIr();
    public static IrModule RefFieldMutate { get; } = DotNetInteropBenchmarks.BuildRefFieldMutateIr();
    public static IrModule RefFieldClearNull { get; } = DotNetInteropBenchmarks.BuildRefFieldClearNullIr();
    public static IrModule RefArraySwap { get; } = DotNetInteropBenchmarks.BuildRefArraySwapIr();
    public static IrModule CovariantInterfaceArraySwap { get; } = DotNetInteropBenchmarks.BuildCovariantInterfaceArraySwapIr();
    public static IrModule CovariantObjectArrayStore { get; } = DotNetInteropBenchmarks.BuildCovariantObjectArrayStoreIr();
    public static IrModule EmbeddedStructInClass { get; } = DotNetInteropBenchmarks.BuildEmbeddedStructInClassIr();
    public static IrModule EmbeddedStructTransform { get; } = DotNetInteropBenchmarks.BuildEmbeddedStructTransformIr();

    public static byte[] ChecksumBuffer4KB { get; } = BuildChecksumBuffer(4096);
    public static char[] LogCorpus50KB { get; } = BuildLogCorpus(25_600); // 25,600 UTF-16 chars (~50 KB)
    public static (double[] X, double[] Y, double[] Z) BatchInputs4096 { get; } = BuildBatchInputs(4096);

    /// <summary>All canonical workloads included in deterministic code-size tracking.</summary>
    public static (string Name, IrModule Module)[] CodeSizeCorpus { get; } =
    [
        ("PricingExpr", PricingExpr),
        ("TranscendentalExpr", TranscendentalExpr),
        ("CountedLoop", CountedLoop),
        ("CallGraph", CallGraph),
        ("Mandelbrot", Mandelbrot),
        ("TailRecursion", TailRecursion),
        ("BufferChecksum", BufferChecksum),
        ("RegexIsoDate", RegexIsoDate),
        ("WordCountBitmap", WordCountBitmap),
        ("TemplateRender", TemplateRender),
        ("TwentyFunctions", TwentyFunctions),
        ("SingleStructPrice", SingleStructPrice),
        ("IndexedStructLookup", IndexedStructLookup),
        ("StructOrderScan", StructOrderScan),
        ("StructOrderMutate", StructOrderMutate),
        ("StructOrderTransform", StructOrderTransform),
        ("PromotedVec2", PromotedVec2),
        ("ClassOrderScan", ClassOrderScan),
        ("PolymorphicOrderScan", PolymorphicOrderScan),
        ("RefFieldMutate", RefFieldMutate),
        ("RefFieldClearNull", RefFieldClearNull),
        ("RefArraySwap", RefArraySwap),
        ("CovariantInterfaceArraySwap", CovariantInterfaceArraySwap),
        ("CovariantObjectArrayStore", CovariantObjectArrayStore),
        ("EmbeddedStructInClass", EmbeddedStructInClass),
        ("EmbeddedStructTransform", EmbeddedStructTransform),
    ];

    public static void VerifyParityF64(string name, double actual, double expected)
    {
        if (BitConverter.DoubleToInt64Bits(actual) != BitConverter.DoubleToInt64Bits(expected))
            throw new InvalidOperationException($"Benchmark parity failure in '{name}': expected {expected} (0x{BitConverter.DoubleToInt64Bits(expected):X16}), got {actual} (0x{BitConverter.DoubleToInt64Bits(actual):X16}).");
    }

    public static void VerifyParityF64Close(string name, double actual, double expected, double tolerance = 1e-12)
    {
        if (double.IsNaN(actual) || Math.Abs(actual - expected) > tolerance)
            throw new InvalidOperationException($"Benchmark parity failure in '{name}': expected {expected}, got {actual}.");
    }

    public static void VerifyParityI64(string name, long actual, long expected)
    {
        if (actual != expected)
            throw new InvalidOperationException($"Benchmark parity failure in '{name}': expected {expected}, got {actual}.");
    }

    // -------------------------------------------------------------------------
    // 1. PricingExpr: F64 expression DAG + CSE + ConstFold + Diamond -> Select
    // -------------------------------------------------------------------------
    private static IrModule BuildPricingExprModule()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("price", IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        var x = fn.ArgF64(0);
        var y = fn.ArgF64(1);
        var z = fn.ArgF64(2);

        var t1 = fn.Add(fn.Mul(x, y), fn.ConstF64(10.0));
        var t2 = fn.Add(fn.Mul(x, y), fn.ConstF64(10.0)); // GVN/CSE opportunity
        var c1 = fn.Mul(fn.ConstF64(1.08), fn.ConstF64(0.95)); // constant folding
        var baseVal = fn.Mul(fn.Add(t1, t2), c1);

        var locDiscount = fn.DeclareLocalF64();
        var lblHigh = fn.DefineLabel();
        var lblEnd = fn.DefineLabel();
        fn.BranchIfTrue(fn.Gt(x, fn.ConstF64(50.0)), lblHigh);
        fn.StoreLocal(locDiscount, fn.Mul(z, fn.ConstF64(0.5)));
        fn.Jump(lblEnd);
        fn.MarkLabel(lblHigh);
        fn.StoreLocal(locDiscount, fn.Mul(z, fn.ConstF64(1.25)));
        fn.MarkLabel(lblEnd);

        var res = fn.Sub(fn.Add(baseVal, fn.Mul(fn.LoadLocal(locDiscount), y)), fn.ConstF64(0.0));
        fn.Return(res);
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 2. TranscendentalExpr: Direct-F64 + direct OS libm Sin/Cos/Sqrt/Abs
    // -------------------------------------------------------------------------
    private static IrModule BuildTranscendentalModule()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("transcendental", IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        var x = fn.ArgF64(0);
        var y = fn.ArgF64(1);
        var z = fn.ArgF64(2);
        fn.Return(fn.Add(fn.Mul(fn.Sin(x), fn.Cos(y)), fn.Sqrt(fn.Abs(z))));
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 3. CountedLoop: LICM + GVN + LSRA + LEA *3/*5/*9 + O3 4x Unroll + Fuel
    // -------------------------------------------------------------------------
    private static IrModule BuildCountedLoopModule()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("loop_accum", IrType.I64, IrType.I32, IrType.I64, IrType.I64);
        var n = fn.ArgI32(0);
        var a = fn.ArgI64(1);
        var b = fn.ArgI64(2);

        var locI = fn.DeclareLocalI32();
        var locAcc = fn.DeclareLocalI64();
        var locExtra = fn.DeclareLocalI64();
        fn.StoreLocal(locI, fn.ConstI32(0));
        fn.StoreLocal(locAcc, fn.ConstI64(0));
        fn.StoreLocal(locExtra, fn.ConstI64(1));

        var lblHdr = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblHdr);
        fn.CheckFuel(1);
        var iv = fn.LoadLocal(locI);
        fn.BranchIfTrue(fn.GeS(iv, n), lblDone);

        var inv1 = fn.Add(fn.Mul(a, fn.ConstI64(5)), fn.Mul(b, fn.ConstI64(9)));
        var inv2 = fn.Xor(fn.Mul(a, fn.ConstI64(3)), fn.Add(b, fn.ConstI64(17)));
        var invDup = fn.Add(fn.Mul(a, fn.ConstI64(5)), fn.Mul(b, fn.ConstI64(9)));
        var term = fn.Add(fn.Add(inv1, inv2), fn.Sub(invDup, fn.ToI64(iv)));

        fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), term));
        fn.StoreLocal(locExtra, fn.Add(fn.LoadLocal(locExtra), fn.ConstI64(3)));
        fn.StoreLocal(locI, fn.Add(iv, fn.ConstI32(1)));
        fn.Jump(lblHdr);

        fn.MarkLabel(lblDone);
        fn.Return(fn.Add(fn.LoadLocal(locAcc), fn.LoadLocal(locExtra)));
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 4. CallGraph: 6 helpers (small/medium/single-caller/cold) + hot loop
    // -------------------------------------------------------------------------
    private static IrModule BuildCallGraphModule()
    {
        var mb = new IrModuleBuilder();

        var fMixA = mb.DefineFunction("mix_a", IrType.I64, IrType.I64, IrType.I64);
        fMixA.Return(fMixA.Add(fMixA.Mul(fMixA.ArgI64(0), fMixA.ConstI64(3)), fMixA.ArgI64(1)));

        var fMixB = mb.DefineFunction("mix_b", IrType.I64, IrType.I64, IrType.I64);
        fMixB.Return(fMixB.Xor(fMixB.Mul(fMixB.ArgI64(0), fMixB.ConstI64(5)), fMixB.Add(fMixB.ArgI64(1), fMixB.ConstI64(7))));

        var fStep = mb.DefineFunction("step_fn", IrType.I64, IrType.I64, IrType.I64, IrType.I64);
        var s0 = fStep.CallLocalI64(new FuncId(fMixA.Id), fStep.ArgI64(0).AsValue(), fStep.ArgI64(1).AsValue());
        var s1 = fStep.CallLocalI64(new FuncId(fMixB.Id), s0.AsValue(), fStep.ArgI64(2).AsValue());
        var s2 = fStep.Add(fStep.ShrU(s1, fStep.ConstI64(2)), fStep.And(s0, fStep.ConstI64(255)));
        fStep.Return(fStep.Add(s1, s2));

        var fFinalize = mb.DefineFunction("finalize", IrType.I64, IrType.I64, IrType.I64);
        var fv = fFinalize.ArgI64(0);
        var fk = fFinalize.ArgI64(1);
        for (int k = 0; k < 5; k++)
        {
            fv = fFinalize.Xor(fv, fFinalize.Add(fFinalize.Mul(fk, fFinalize.ConstI64(3)), fFinalize.ConstI64(k + 1)));
            fv = fFinalize.Add(fv, fFinalize.ShrU(fv, fFinalize.ConstI64(3)));
        }
        fFinalize.Return(fv);

        var fCold1 = mb.DefineFunction("cold_helper_1", IrType.I64, IrType.I64, IrType.I64);
        var c1 = fCold1.ArgI64(0);
        for (int k = 0; k < 10; k++)
            c1 = fCold1.Add(fCold1.Mul(c1, fCold1.ConstI64(5)), fCold1.ArgI64(1));
        fCold1.Return(c1);

        var fCold2 = mb.DefineFunction("cold_helper_2", IrType.I64, IrType.I64, IrType.I64);
        var c2 = fCold2.ArgI64(0);
        for (int k = 0; k < 10; k++)
            c2 = fCold2.Xor(fCold2.Mul(c2, fCold2.ConstI64(9)), fCold2.ArgI64(1));
        fCold2.Return(c2);

        var fn = mb.DefineFunction("pipeline", IrType.I64, IrType.I32, IrType.I64, IrType.I64);
        var locI = fn.DeclareLocalI32();
        var locAcc = fn.DeclareLocalI64();
        fn.StoreLocal(locI, fn.ConstI32(0));
        fn.StoreLocal(locAcc, fn.ConstI64(1));
        var lblHdr = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblHdr);
        fn.CheckFuel(1);
        var iv = fn.LoadLocal(locI);
        fn.BranchIfTrue(fn.GeS(iv, fn.ArgI32(0)), lblDone);
        var step = fn.CallLocalI64(new FuncId(fStep.Id), fn.LoadLocal(locAcc).AsValue(), fn.ArgI64(1).AsValue(), fn.ArgI64(2).AsValue());
        fn.StoreLocal(locAcc, fn.Add(step, fn.ToI64(iv)));
        fn.StoreLocal(locI, fn.Add(iv, fn.ConstI32(1)));
        fn.Jump(lblHdr);
        fn.MarkLabel(lblDone);
        var fin = fn.CallLocalI64(new FuncId(fFinalize.Id), fn.LoadLocal(locAcc).AsValue(), fn.ArgI64(1).AsValue());
        fn.Return(fin);

        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 5. Mandelbrot: Nested FP + integer escape-time loop (size x size grid)
    // -------------------------------------------------------------------------
    private static IrModule BuildMandelbrotModule()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("mandelbrot_grid", IrType.I32, IrType.I32, IrType.I32);
        var size = fn.ArgI32(0);
        var maxIter = fn.ArgI32(1);

        var locTotal = fn.DeclareLocalI32();
        var locY = fn.DeclareLocalI32();
        var locX = fn.DeclareLocalI32();
        var locZr = fn.DeclareLocalF64();
        var locZi = fn.DeclareLocalF64();
        var locIter = fn.DeclareLocalI32();

        fn.StoreLocal(locTotal, fn.ConstI32(0));
        fn.StoreLocal(locY, fn.ConstI32(0));

        var invSize = fn.Div(fn.ConstF64(1.0), fn.ToF64(size));

        var lblY = fn.DefineLabel();
        var lblYDone = fn.DefineLabel();
        fn.MarkLabel(lblY);
        var y = fn.LoadLocal(locY);
        fn.BranchIfTrue(fn.GeS(y, size), lblYDone);

        var cy = fn.Sub(fn.Mul(fn.Mul(fn.ToF64(y), invSize), fn.ConstF64(2.4)), fn.ConstF64(1.2));
        fn.StoreLocal(locX, fn.ConstI32(0));

        var lblX = fn.DefineLabel();
        var lblXDone = fn.DefineLabel();
        fn.MarkLabel(lblX);
        var x = fn.LoadLocal(locX);
        fn.BranchIfTrue(fn.GeS(x, size), lblXDone);

        var cx = fn.Sub(fn.Mul(fn.Mul(fn.ToF64(x), invSize), fn.ConstF64(3.0)), fn.ConstF64(2.0));
        fn.StoreLocal(locZr, fn.ConstF64(0.0));
        fn.StoreLocal(locZi, fn.ConstF64(0.0));
        fn.StoreLocal(locIter, fn.ConstI32(0));

        var lblIter = fn.DefineLabel();
        var lblIterDone = fn.DefineLabel();
        fn.MarkLabel(lblIter);
        fn.CheckFuel(1);
        var it = fn.LoadLocal(locIter);
        fn.BranchIfTrue(fn.GeS(it, maxIter), lblIterDone);

        var zr = fn.LoadLocal(locZr);
        var zi = fn.LoadLocal(locZi);
        var zr2 = fn.Mul(zr, zr);
        var zi2 = fn.Mul(zi, zi);
        fn.BranchIfTrue(fn.Gt(fn.Add(zr2, zi2), fn.ConstF64(4.0)), lblIterDone);

        var newZr = fn.Add(fn.Sub(zr2, zi2), cx);
        var newZi = fn.Add(fn.Mul(fn.Mul(fn.ConstF64(2.0), zr), zi), cy);
        fn.StoreLocal(locZr, newZr);
        fn.StoreLocal(locZi, newZi);
        fn.StoreLocal(locIter, fn.Add(it, fn.ConstI32(1)));
        fn.Jump(lblIter);

        fn.MarkLabel(lblIterDone);
        fn.StoreLocal(locTotal, fn.Add(fn.LoadLocal(locTotal), fn.LoadLocal(locIter)));
        fn.StoreLocal(locX, fn.Add(x, fn.ConstI32(1)));
        fn.Jump(lblX);

        fn.MarkLabel(lblXDone);
        fn.StoreLocal(locY, fn.Add(y, fn.ConstI32(1)));
        fn.Jump(lblY);

        fn.MarkLabel(lblYDone);
        fn.Return(fn.LoadLocal(locTotal));
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 6. TailRecursion: Self TailCallLocal accumulator (10,000 steps)
    // -------------------------------------------------------------------------
    private static IrModule BuildTailRecursionModule()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("sum_tail", IrType.I64, IrType.I64, IrType.I64);
        var n = fn.ArgI64(0);
        var acc = fn.ArgI64(1);
        var lblDone = fn.DefineLabel();
        fn.BranchIfTrue(fn.LeS(n, fn.ConstI64(0)), lblDone);
        var nextN = fn.Sub(n, fn.ConstI64(1));
        var nextAcc = fn.Add(acc, fn.Xor(n, fn.ConstI64(0x5A)));
        fn.TailCallLocal(new FuncId(fn.Id), 1, nextN.AsValue(), nextAcc.AsValue());
        fn.MarkLabel(lblDone);
        fn.Return(acc);
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 7. BufferChecksum: 1024 I32 loads over a 4 KB byte buffer (BCE + SIB)
    // -------------------------------------------------------------------------
    private static IrModule BuildBufferChecksumModule()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("checksum", IrType.I32, IrType.I32);
        var buf = new BufferId(0);
        var count = fn.ArgI32(0);

        var locI = fn.DeclareLocalI32();
        var locSum = fn.DeclareLocalI32();
        fn.StoreLocal(locI, fn.ConstI32(0));
        fn.StoreLocal(locSum, fn.ConstI32(0));

        var lblHdr = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblHdr);
        fn.CheckFuel(1);
        var iv = fn.LoadLocal(locI);
        fn.BranchIfTrue(fn.GeS(iv, count), lblDone);

        var off = fn.Shl(iv, fn.ConstI32(2));
        var val = fn.BufLoadI32(buf, off);
        fn.StoreLocal(locSum, fn.Add(fn.Mul(fn.LoadLocal(locSum), fn.ConstI32(3)), val));
        fn.StoreLocal(locI, fn.Add(iv, fn.ConstI32(1)));
        fn.Jump(lblHdr);

        fn.MarkLabel(lblDone);
        fn.Return(fn.LoadLocal(locSum));
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 8. RegexIsoDate: AVX2/SSE2 FindCharU16 + hoisted CheckBufWindow (\d{4}-\d{2}-\d{2})
    // -------------------------------------------------------------------------
    private static IrModule BuildRegexIsoDateModule()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("count_iso_dates", IrType.I32);
        var buf = new BufferId(0);

        var charLen = fn.ShrU(fn.BufLen(buf), fn.ConstI32(1));
        var locPos = fn.DeclareLocalI32();
        var locCount = fn.DeclareLocalI32();
        fn.StoreLocal(locPos, fn.ConstI32(0));
        fn.StoreLocal(locCount, fn.ConstI32(0));

        var lblLoop = fn.DefineLabel();
        var lblNoMatch = fn.DefineLabel();
        var lblDone = fn.DefineLabel();

        fn.MarkLabel(lblLoop);
        fn.CheckFuel(1);
        var pos = fn.LoadLocal(locPos);
        var searchFrom = fn.Add(pos, fn.ConstI32(4));
        fn.BranchIfTrue(fn.GeS(searchFrom, charLen), lblDone);

        var dashPos = fn.FindCharU16(buf, searchFrom, fn.ConstI32('-'));
        fn.BranchIfTrue(fn.LtS(dashPos, fn.ConstI32(0)), lblDone);

        var cand = fn.Sub(dashPos, fn.ConstI32(4));
        fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(10)), charLen), lblDone);

        var win = fn.CheckBufWindow(buf, fn.Shl(cand, fn.ConstI32(1)), 20);
        // Check second dash at char index 7 (byte offset 14)
        fn.BranchIfTrue(fn.Ne(fn.WindowLoadU16(win, 14), fn.ConstI32('-')), lblNoMatch);

        // Check all 8 digit positions
        foreach (int byteOff in new[] { 0, 2, 4, 6, 10, 12, 16, 18 })
        {
            var ch = fn.WindowLoadU16(win, byteOff);
            fn.BranchIfTrue(fn.GtU(fn.Sub(ch, fn.ConstI32('0')), fn.ConstI32(9)), lblNoMatch);
        }

        fn.StoreLocal(locCount, fn.Add(fn.LoadLocal(locCount), fn.ConstI32(1)));
        fn.StoreLocal(locPos, fn.Add(cand, fn.ConstI32(10)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblNoMatch);
        fn.StoreLocal(locPos, fn.Add(dashPos, fn.ConstI32(1)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblDone);
        fn.Return(fn.LoadLocal(locCount));
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 9. WordCountBitmap: AVX2 VPSHUFB FindCharBitmapU16 + SkipCharBitmapU16
    // -------------------------------------------------------------------------
    private static IrModule BuildWordCountBitmapModule()
    {
        var mb = new IrModuleBuilder();
        var wordBmp = mb.AddAsciiBitmapRanges(('a', 'z'), ('A', 'Z'), ('0', '9'), ('_', '_'));
        var fn = mb.DefineFunction("count_words", IrType.I32);
        var buf = new BufferId(0);

        var locPos = fn.DeclareLocalI32();
        var locCount = fn.DeclareLocalI32();
        fn.StoreLocal(locPos, fn.ConstI32(0));
        fn.StoreLocal(locCount, fn.ConstI32(0));

        var lblLoop = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblLoop);
        fn.CheckFuel(1);
        var start = fn.FindCharBitmapU16(buf, fn.LoadLocal(locPos), wordBmp);
        fn.BranchIfTrue(fn.LtS(start, fn.ConstI32(0)), lblDone);
        var end = fn.SkipCharBitmapU16(buf, start, wordBmp);
        fn.StoreLocal(locCount, fn.Add(fn.LoadLocal(locCount), fn.ConstI32(1)));
        fn.StoreLocal(locPos, end);
        fn.Jump(lblLoop);

        fn.MarkLabel(lblDone);
        fn.Return(fn.LoadLocal(locCount));
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 10. TemplateRender: CopyDataToBuf + WindowStoreI64 + integer formatter
    // -------------------------------------------------------------------------
    private static IrModule BuildTemplateRenderModule()
    {
        var mb = new IrModuleBuilder();
        byte[] prefix = Encoding.Unicode.GetBytes("<div class=\"card\"><span>Order #");
        byte[] middle = Encoding.Unicode.GetBytes("</span><strong>Total: $");
        byte[] suffix = Encoding.Unicode.GetBytes("</strong></div>\n");

        var dPrefix = mb.AddConstData(prefix);
        var dMiddle = mb.AddConstData(middle);
        var dSuffix = mb.AddConstData(suffix);

        var fn = mb.DefineFunction("render_rows", IrType.I32, IrType.I32, IrType.I32);
        var bufOut = new BufferId(0);
        var rowCount = fn.ArgI32(0);
        var baseOrder = fn.ArgI32(1);

        var locRow = fn.DeclareLocalI32();
        var locOut = fn.DeclareLocalI32();
        fn.StoreLocal(locRow, fn.ConstI32(0));
        fn.StoreLocal(locOut, fn.ConstI32(0));

        var lblRow = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblRow);
        fn.CheckFuel(1);
        var r = fn.LoadLocal(locRow);
        fn.BranchIfTrue(fn.GeS(r, rowCount), lblDone);

        var pos = fn.LoadLocal(locOut);
        fn.CopyDataToBuf(bufOut, pos, dPrefix, fn.ConstI32(0), fn.ConstI32(prefix.Length));
        pos = fn.Add(pos, fn.ConstI32(prefix.Length));

        // Write 4-digit order number via hoisted writable window (8 UTF-16 bytes)
        var orderNum = fn.Add(baseOrder, r);
        var w1 = fn.CheckBufWindow(bufOut, pos, 8, writable: true);
        var d0 = fn.Add(fn.ConstI32('0'), fn.RemS(fn.DivS(orderNum, fn.ConstI32(1000)), fn.ConstI32(10)));
        var d1 = fn.Add(fn.ConstI32('0'), fn.RemS(fn.DivS(orderNum, fn.ConstI32(100)), fn.ConstI32(10)));
        var d2 = fn.Add(fn.ConstI32('0'), fn.RemS(fn.DivS(orderNum, fn.ConstI32(10)), fn.ConstI32(10)));
        var d3 = fn.Add(fn.ConstI32('0'), fn.RemS(orderNum, fn.ConstI32(10)));
        fn.WindowStoreU16(w1, 0, d0);
        fn.WindowStoreU16(w1, 2, d1);
        fn.WindowStoreU16(w1, 4, d2);
        fn.WindowStoreU16(w1, 6, d3);
        pos = fn.Add(pos, fn.ConstI32(8));

        fn.CopyDataToBuf(bufOut, pos, dMiddle, fn.ConstI32(0), fn.ConstI32(middle.Length));
        pos = fn.Add(pos, fn.ConstI32(middle.Length));

        // Write 2-digit amount (4 UTF-16 bytes)
        var amt = fn.Add(fn.ConstI32(10), fn.RemS(fn.Mul(r, fn.ConstI32(7)), fn.ConstI32(89)));
        var w2 = fn.CheckBufWindow(bufOut, pos, 4, writable: true);
        fn.WindowStoreU16(w2, 0, fn.Add(fn.ConstI32('0'), fn.DivS(amt, fn.ConstI32(10))));
        fn.WindowStoreU16(w2, 2, fn.Add(fn.ConstI32('0'), fn.RemS(amt, fn.ConstI32(10))));
        pos = fn.Add(pos, fn.ConstI32(4));

        fn.CopyDataToBuf(bufOut, pos, dSuffix, fn.ConstI32(0), fn.ConstI32(suffix.Length));
        fn.StoreLocal(locOut, fn.Add(pos, fn.ConstI32(suffix.Length)));
        fn.StoreLocal(locRow, fn.Add(r, fn.ConstI32(1)));
        fn.Jump(lblRow);

        fn.MarkLabel(lblDone);
        fn.Return(fn.ShrU(fn.LoadLocal(locOut), fn.ConstI32(1))); // char count written
        return mb.Build();
    }

    // -------------------------------------------------------------------------
    // 11. TwentyFunctions: Cold startup scaling & tiered compilation module
    // -------------------------------------------------------------------------
    private static IrModule BuildTwentyFunctionModule()
    {
        var mb = new IrModuleBuilder();
        for (int f = 0; f < 20; f++)
        {
            var fn = mb.DefineFunction($"fn_{f}", IrType.I64, IrType.I32, IrType.I64, IrType.I64);
            var locI = fn.DeclareLocalI32();
            var locAcc = fn.DeclareLocalI64();
            fn.StoreLocal(locI, fn.ConstI32(0));
            fn.StoreLocal(locAcc, fn.ConstI64(f + 1));

            if (f < 2)
            {
                var lblHdr = fn.DefineLabel();
                var lblDone = fn.DefineLabel();
                fn.MarkLabel(lblHdr);
                fn.CheckFuel(1);
                var iv = fn.LoadLocal(locI);
                fn.BranchIfTrue(fn.GeS(iv, fn.ArgI32(0)), lblDone);
                var inv = fn.Add(fn.Mul(fn.ArgI64(1), fn.ConstI64(5)), fn.Mul(fn.ArgI64(2), fn.ConstI64(9)));
                fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), fn.Add(inv, fn.ToI64(iv))));
                fn.StoreLocal(locI, fn.Add(iv, fn.ConstI32(1)));
                fn.Jump(lblHdr);
                fn.MarkLabel(lblDone);
                fn.Return(fn.LoadLocal(locAcc));
            }
            else
            {
                var x = fn.ArgI64(1);
                var y = fn.ArgI64(2);
                var acc = fn.ConstI64(f);
                for (int k = 0; k < 12; k++)
                {
                    var t = fn.Add(fn.Mul(x, fn.ConstI64(3 + (k % 3) * 2)), fn.Xor(y, fn.ConstI64(k * 7 + f)));
                    acc = fn.Add(acc, t);
                    x = fn.Xor(x, t);
                }
                fn.Return(acc);
            }
        }
        return mb.Build();
    }

    private static byte[] BuildChecksumBuffer(int byteLen)
    {
        var buf = new byte[byteLen];
        for (int i = 0; i < buf.Length; i++)
            buf[i] = (byte)((i * 31 + 7) & 0xFF);
        return buf;
    }

    private static char[] BuildLogCorpus(int approxChars)
    {
        var sb = new StringBuilder(approxChars + 256);
        int line = 0;
        while (sb.Length < approxChars)
        {
            int month = (line % 12) + 1;
            int day = (line % 28) + 1;
            if ((line & 3) == 0)
            {
                sb.Append($"[2026-{month:D2}-{day:D2} 12:34:56] INFO worker_node_{line % 16} processed request_id=req-{line:D5} latency=14ms status=ok\n");
            }
            else
            {
                sb.Append($"[non-date-line-{line:D4}] TRACE cache_hit_ratio=98% region=us-west-2 payload_bytes={128 + (line * 13) % 4096}\n");
            }
            line++;
        }
        return sb.ToString().ToCharArray();
    }

    private static (double[] X, double[] Y, double[] Z) BuildBatchInputs(int count)
    {
        var x = new double[count];
        var y = new double[count];
        var z = new double[count];
        for (int i = 0; i < count; i++)
        {
            x[i] = (i % 100) * 0.75 + 1.0;
            y[i] = (i % 37) * 0.25 + 2.0;
            z[i] = (i % 13) * 0.5 + 0.5;
        }
        return (x, y, z);
    }
}
