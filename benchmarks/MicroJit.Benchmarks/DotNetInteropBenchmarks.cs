using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Benchmarks;

/// <summary>
/// Apples-to-apples .NET interoperability benchmarks comparing direct C# (RyuJIT),
/// pre-Phase-1 managed delegate callbacks (<see cref="JitExpression.Invoke(Func{int}, JitExpression)"/>),
/// and Phase 1 zero-reflection unmanaged struct accessors (<see cref="JitField.Struct{TStruct, TField}"/>,
/// <see cref="JitExpression.UsingStruct{TStruct}"/>, <see cref="JitExpression.ForEachStruct{TStruct}(BufferId, bool, Func{JitParameterExpression, JitExpression}, JitLabelTarget?, JitLabelTarget?, int)"/>,
/// and physical promotion via <see cref="JitExpression.StructVariable{TStruct}"/>).
/// </summary>
/// <remarks>
/// Serves as the continuous measurement suite across Phases 1–4 of the .NET interop roadmap.
/// </remarks>
[BenchmarkCategory("interop", "runtime")]
public class DotNetInteropBenchmarks
{
    private const int SingleOps = 1024;
    private const int SpanLength = 1024;
    private const double TaxRate = 0.0825;

    [StructLayout(LayoutKind.Sequential)]
    public struct BenchOrderLine
    {
        public double UnitPrice;
        public int Quantity;
        public float Discount;
        public bool IsTaxable;
        public byte Tier;
        public short Category;
    }

    public sealed class BenchOrderLineClass
    {
        public double UnitPrice;
        public int Quantity;
        public float Discount;
        public bool IsTaxable;
        public byte Tier;
    }

    public struct BenchAccumulator
    {
        public double TotalNet;
        public int TotalQty;
    }

    public struct BenchVec2
    {
        public double X;
        public double Y;
    }

    private static readonly JitField<BenchOrderLine, double> FPrice = JitField.Struct((ref BenchOrderLine l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<BenchOrderLine, int> FQty = JitField.Struct((ref BenchOrderLine l) => ref l.Quantity, "Quantity");
    private static readonly JitField<BenchOrderLine, float> FDiscount = JitField.Struct((ref BenchOrderLine l) => ref l.Discount, "Discount");
    private static readonly JitField<BenchOrderLine, bool> FTaxable = JitField.Struct((ref BenchOrderLine l) => ref l.IsTaxable, "IsTaxable");
    private static readonly JitField<BenchOrderLine, byte> FTier = JitField.Struct((ref BenchOrderLine l) => ref l.Tier, "Tier");

    private static readonly JitField<BenchAccumulator, double> FAccNet = JitField.Struct((ref BenchAccumulator a) => ref a.TotalNet, "TotalNet");
    private static readonly JitField<BenchAccumulator, int> FAccQty = JitField.Struct((ref BenchAccumulator a) => ref a.TotalQty, "TotalQty");

    private static readonly JitField<BenchVec2, double> FVecX = JitField.Struct((ref BenchVec2 v) => ref v.X, "X");
    private static readonly JitField<BenchVec2, double> FVecY = JitField.Struct((ref BenchVec2 v) => ref v.Y, "Y");

    private BenchOrderLine[] _lines = null!;
    private BenchOrderLine[] _mutateWork = null!;
    private BenchOrderLineClass[] _classLines = null!;
    private double[] _vecX = null!;
    private double[] _vecY = null!;

    private CompiledExpression _singleStructCompiled = null!;
    private ExecutionHandle _singleStructHandle = null!;

    private CompiledExpression<Func<BenchOrderLineClass, double, double>> _singleClassCallbackCompiled = null!;

    private CompiledExpression _spanScanCompiled = null!;
    private ExecutionHandle _spanScanHandle = null!;

    private CompiledExpression<Func<BenchOrderLineClass[], double, double>> _spanCallbackCompiled = null!;

    private CompiledExpression _spanMutateCompiled = null!;
    private ExecutionHandle _spanMutateHandle = null!;

    private CompiledExpression<Func<double, double, double>> _promotedVec2Compiled = null!;

    public static IrModule BuildStructOrderScanIr()
    {
        var buf = new BufferId(0);
        var taxRate = JitExpression.Parameter<double>("taxRate");
        var acc = JitExpression.StructVariable<BenchAccumulator>("acc");
        var lineNet = JitExpression.Variable<double>("lineNet");

        var lambda = JitExpression.Lambda(
            "struct_order_scan",
            JitExpression.Block(
                [acc],
                JitExpression.ForEachStruct<BenchOrderLine>(buf, writable: false, line =>
                    JitExpression.Block(
                        [lineNet],
                        JitExpression.Assign(
                            lineNet,
                            JitExpression.Field(line, FPrice)
                            * JitExpression.Convert(JitExpression.Field(line, FQty), JitType.Double)
                            * (1.0 - JitExpression.Convert(JitExpression.Field(line, FDiscount), JitType.Double))),
                        JitExpression.IfThen(
                            JitExpression.Field(line, FTaxable),
                            JitExpression.MultiplyAssign(lineNet, 1.0 + taxRate)),
                        JitExpression.AddAssign(JitExpression.Field(acc, FAccNet), lineNet),
                        JitExpression.AddAssign(JitExpression.Field(acc, FAccQty), JitExpression.Field(line, FQty))),
                    fuelPerIteration: 0),
                JitExpression.Field(acc, FAccNet) + JitExpression.Convert(JitExpression.Field(acc, FAccQty), JitType.Double) * 0.01),
            taxRate);

        return lambda.ToIrModule();
    }

    [GlobalSetup]
    public void Setup()
    {
        _lines = new BenchOrderLine[SpanLength];
        _mutateWork = new BenchOrderLine[SpanLength];
        _classLines = new BenchOrderLineClass[SpanLength];
        _vecX = new double[SingleOps];
        _vecY = new double[SingleOps];

        for (int i = 0; i < SpanLength; i++)
        {
            double price = 12.5 + (i % 19) * 1.75;
            int qty = 1 + (i % 9);
            float discount = (i % 5) * 0.04f;
            bool taxable = (i % 3) != 0;
            byte tier = (byte)(i % 4);

            _lines[i] = new BenchOrderLine
            {
                UnitPrice = price,
                Quantity = qty,
                Discount = discount,
                IsTaxable = taxable,
                Tier = tier,
                Category = (short)(i % 11),
            };
            _mutateWork[i] = _lines[i];
            _classLines[i] = new BenchOrderLineClass
            {
                UnitPrice = price,
                Quantity = qty,
                Discount = discount,
                IsTaxable = taxable,
                Tier = tier,
            };
            _vecX[i] = 1.5 + (i & 31) * 0.25;
            _vecY[i] = 2.0 + (i & 15) * 0.5;
        }

        var compileOpts = new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            Optimization = OptimizationLevel.O2,
        };

        var buf = new BufferId(0);
        var taxRate = JitExpression.Parameter<double>("taxRate");

        // 1. Single-struct pricing (Phase 1 UsingStruct -> acyclic SuppressGCTransition!)
        var singleStructExpr = JitExpression.Lambda(
            "single_struct_price",
            JitExpression.UsingStruct<BenchOrderLine>(buf, writable: false, line =>
            {
                var net = JitExpression.Field(line, FPrice)
                    * JitExpression.Convert(JitExpression.Field(line, FQty), JitType.Double)
                    * (1.0 - JitExpression.Convert(JitExpression.Field(line, FDiscount), JitType.Double));
                return JitExpression.Condition(JitExpression.Field(line, FTaxable), net * (1.0 + taxRate), net);
            }),
            taxRate);
        _singleStructCompiled = singleStructExpr.Compile(compileOpts);
        _singleStructHandle = _singleStructCompiled.CreateHandle();

        // 1b. Pre-Phase-1 baseline: object + JitExpression.Invoke managed getters (baseline for Phase 2!)
        var objParam = JitExpression.Parameter<BenchOrderLineClass>("line");
        var objNet = JitExpression.Invoke((BenchOrderLineClass l) => l.UnitPrice, objParam)
            * JitExpression.Convert(JitExpression.Invoke((BenchOrderLineClass l) => l.Quantity, objParam), JitType.Double)
            * (1.0 - JitExpression.Invoke((BenchOrderLineClass l) => (double)l.Discount, objParam));
        var singleClassExpr = JitExpression.Func<BenchOrderLineClass, double, double>(
            JitExpression.Condition(
                JitExpression.Invoke((BenchOrderLineClass l) => l.IsTaxable, objParam),
                objNet * (1.0 + taxRate),
                objNet),
            objParam, taxRate);
        _singleClassCallbackCompiled = singleClassExpr.Compile(compileOpts);

        // 2. 1,024-struct span aggregation (Phase 1 ForEachStruct + physically-promoted BenchAccumulator)
        var acc = JitExpression.StructVariable<BenchAccumulator>("acc");
        var lineNet = JitExpression.Variable<double>("lineNet");
        var spanScanExpr = JitExpression.Lambda(
            "struct_order_scan",
            JitExpression.Block(
                [acc],
                JitExpression.ForEachStruct<BenchOrderLine>(buf, writable: false, line =>
                    JitExpression.Block(
                        [lineNet],
                        JitExpression.Assign(
                            lineNet,
                            JitExpression.Field(line, FPrice)
                            * JitExpression.Convert(JitExpression.Field(line, FQty), JitType.Double)
                            * (1.0 - JitExpression.Convert(JitExpression.Field(line, FDiscount), JitType.Double))),
                        JitExpression.IfThen(
                            JitExpression.Field(line, FTaxable),
                            JitExpression.MultiplyAssign(lineNet, 1.0 + taxRate)),
                        JitExpression.AddAssign(JitExpression.Field(acc, FAccNet), lineNet),
                        JitExpression.AddAssign(JitExpression.Field(acc, FAccQty), JitExpression.Field(line, FQty))),
                    fuelPerIteration: 0),
                JitExpression.Field(acc, FAccNet) + JitExpression.Convert(JitExpression.Field(acc, FAccQty), JitType.Double) * 0.01),
            taxRate);
        _spanScanCompiled = spanScanExpr.Compile(compileOpts);
        _spanScanHandle = _spanScanCompiled.CreateHandle();

        // 2b. Pre-Phase-1 baseline: scanning class array via JitExpression.Invoke per element
        var arrParam = JitExpression.Parameter<BenchOrderLineClass[]>("arr");
        var idx = JitExpression.Variable<int>("i");
        var len = JitExpression.Variable<int>("len");
        var curObj = JitExpression.Variable<BenchOrderLineClass>("cur");
        var sumNet = JitExpression.Variable<double>("sumNet");
        var sumQty = JitExpression.Variable<int>("sumQty");
        var elemNet = JitExpression.Variable<double>("elemNet");
        var spanCallbackExpr = JitExpression.Func<BenchOrderLineClass[], double, double>(
            JitExpression.Block(
                [len, curObj, sumNet, sumQty, elemNet],
                JitExpression.Assign(len, JitExpression.Invoke((BenchOrderLineClass[] a) => a.Length, arrParam)),
                JitExpression.For(
                    idx, 0, JitExpression.LessThan(idx, len), JitExpression.PreIncrementAssign(idx),
                    JitExpression.Block(
                        JitExpression.Assign(curObj, JitExpression.Invoke((BenchOrderLineClass[] a, int k) => a[k], arrParam, idx)),
                        JitExpression.Assign(
                            elemNet,
                            JitExpression.Invoke((BenchOrderLineClass l) => l.UnitPrice, curObj)
                            * JitExpression.Convert(JitExpression.Invoke((BenchOrderLineClass l) => l.Quantity, curObj), JitType.Double)
                            * (1.0 - JitExpression.Invoke((BenchOrderLineClass l) => (double)l.Discount, curObj))),
                        JitExpression.IfThen(
                            JitExpression.Invoke((BenchOrderLineClass l) => l.IsTaxable, curObj),
                            JitExpression.MultiplyAssign(elemNet, 1.0 + taxRate)),
                        JitExpression.AddAssign(sumNet, elemNet),
                        JitExpression.AddAssign(sumQty, JitExpression.Invoke((BenchOrderLineClass l) => l.Quantity, curObj))),
                    fuelPerIteration: 0),
                sumNet + JitExpression.Convert(sumQty, JitType.Double) * 0.01),
            arrParam, taxRate);
        _spanCallbackCompiled = spanCallbackExpr.Compile(compileOpts);

        // 3. 1,024-struct in-place mutation (Phase 1 writable ForEachStruct)
        var spanMutateExpr = JitExpression.Lambda(
            "struct_span_mutate",
            JitExpression.Block(
                JitExpression.ForEachStruct<BenchOrderLine>(buf, writable: true, line =>
                    JitExpression.Block(
                        JitExpression.IfThen(
                            JitExpression.GreaterThan(JitExpression.Field(line, FTier), 1),
                            JitExpression.Assign(
                                JitExpression.Field(line, FPrice),
                                JitExpression.Field(line, FPrice) * 1.0001)),
                        JitExpression.PreIncrementAssign(JitExpression.Field(line, FQty))),
                    fuelPerIteration: 0),
                JitExpression.StructCount<BenchOrderLine>(buf)));
        _spanMutateCompiled = spanMutateExpr.Compile(compileOpts);
        _spanMutateHandle = _spanMutateCompiled.CreateHandle();

        // 4. Pure scalar physical promotion (Vec2 -> Direct-F64 ABI)
        var px = JitExpression.Parameter<double>("x");
        var py = JitExpression.Parameter<double>("y");
        var v = JitExpression.StructVariable<BenchVec2>("v");
        var promotedVec2Expr = JitExpression.Func<double, double, double>(
            JitExpression.Block(
                [v],
                JitExpression.Assign(v, JitExpression.NewStruct<BenchVec2>((FVecX, px * 1.5 + 0.25), (FVecY, py * 0.75 + 1.0))),
                JitExpression.Sqrt(
                    JitExpression.Field(v, FVecX) * JitExpression.Field(v, FVecX)
                    + JitExpression.Field(v, FVecY) * JitExpression.Field(v, FVecY))),
            px, py);
        _promotedVec2Compiled = promotedVec2Expr.Compile(compileOpts);

        // Verify strict parity against C# direct baselines before timing
        double expectedSingle = SingleStruct_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("SingleStruct_UsingStruct", SingleStruct_MicroJit_UsingStruct(), expectedSingle, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("SingleStruct_DelegateCallback", SingleStruct_MicroJit_DelegateCallback(), expectedSingle, 1e-9);

        double expectedScan = StructSpanScan_1024_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("StructSpanScan_ForEachStruct", StructSpanScan_1024_MicroJit_ForEachStruct(), expectedScan, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("StructSpanScan_DelegateCallbacks", StructSpanScan_1024_MicroJit_DelegateCallbacks(), expectedScan, 1e-9);

        double expectedVec = PromotedVec2_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("PromotedVec2_StructVariable", PromotedVec2_MicroJit_StructVariable(), expectedVec, 1e-9);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _singleStructHandle.Dispose();
        _singleStructCompiled.Dispose();
        _singleClassCallbackCompiled.Dispose();
        _spanScanHandle.Dispose();
        _spanScanCompiled.Dispose();
        _spanCallbackCompiled.Dispose();
        _spanMutateHandle.Dispose();
        _spanMutateCompiled.Dispose();
        _promotedVec2Compiled.Dispose();
    }

    // -------------------------------------------------------------------------
    // 1. Single-struct pricing (1,024 calls/invoke)
    // -------------------------------------------------------------------------

    [Benchmark(OperationsPerInvoke = SingleOps)]
    public double SingleStruct_CSharp_Direct()
    {
        double sum = 0.0;
        var lines = _lines;
        for (int i = 0; i < SingleOps; i++)
            sum += PriceSingleDirect(in lines[i], TaxRate);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double PriceSingleDirect(in BenchOrderLine line, double taxRate)
    {
        double net = line.UnitPrice * line.Quantity * (1.0 - (double)line.Discount);
        return line.IsTaxable ? net * (1.0 + taxRate) : net;
    }

    [Benchmark(OperationsPerInvoke = SingleOps)]
    [BenchmarkCategory("pr")]
    public double SingleStruct_MicroJit_UsingStruct()
    {
        using var session = _singleStructCompiled.CreateSession();
        long taxBits = BitConverter.DoubleToInt64Bits(TaxRate);
        double sum = 0.0;
        var lines = _lines;
        for (int i = 0; i < SingleOps; i++)
            sum += session.InvokeF64WithReadOnlyStruct(in lines[i], taxBits);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = SingleOps)]
    public double SingleStruct_MicroJit_DelegateCallback()
    {
        var fn = _singleClassCallbackCompiled.Delegate;
        double sum = 0.0;
        var lines = _classLines;
        for (int i = 0; i < SingleOps; i++)
            sum += fn(lines[i], TaxRate);
        return sum;
    }

    // -------------------------------------------------------------------------
    // 2. 1,024-struct span aggregation (ForEachStruct + promoted accumulator)
    // -------------------------------------------------------------------------

    [Benchmark]
    public double StructSpanScan_1024_CSharp_Direct()
    {
        ReadOnlySpan<BenchOrderLine> span = _lines;
        BenchAccumulator acc = default;
        for (int i = 0; i < span.Length; i++)
        {
            ref readonly var line = ref span[i];
            double net = line.UnitPrice * line.Quantity * (1.0 - (double)line.Discount);
            if (line.IsTaxable)
                net *= (1.0 + TaxRate);
            acc.TotalNet += net;
            acc.TotalQty += line.Quantity;
        }
        return acc.TotalNet + acc.TotalQty * 0.01;
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public double StructSpanScan_1024_MicroJit_ForEachStruct()
        => _spanScanHandle.InvokeF64WithReadOnlySpan<BenchOrderLine>(_lines, BitConverter.DoubleToInt64Bits(TaxRate));

    [Benchmark]
    public double StructSpanScan_1024_MicroJit_DelegateCallbacks()
        => _spanCallbackCompiled.Delegate(_classLines, TaxRate);

    // -------------------------------------------------------------------------
    // 3. 1,024-struct in-place span mutation
    // -------------------------------------------------------------------------

    [Benchmark]
    public int StructSpanMutate_1024_CSharp_Direct()
    {
        Span<BenchOrderLine> span = _mutateWork;
        for (int i = 0; i < span.Length; i++)
        {
            ref var line = ref span[i];
            if (line.Tier > 1)
                line.UnitPrice *= 1.0001;
            line.Quantity++;
        }
        return span.Length;
    }

    [Benchmark]
    [BenchmarkCategory("pr")]
    public int StructSpanMutate_1024_MicroJit_ForEachStruct()
        => (int)_spanMutateHandle.InvokeWithSpan<BenchOrderLine>(_mutateWork);

    // -------------------------------------------------------------------------
    // 4. Pure scalar Vec2 physical promotion -> Direct-F64 ABI (1,024 calls/invoke)
    // -------------------------------------------------------------------------

    [Benchmark(OperationsPerInvoke = SingleOps)]
    public double PromotedVec2_CSharp_Direct()
    {
        double sum = 0.0;
        var xs = _vecX;
        var ys = _vecY;
        for (int i = 0; i < SingleOps; i++)
            sum += EvalVec2Direct(xs[i], ys[i]);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double EvalVec2Direct(double x, double y)
    {
        var v = new BenchVec2 { X = x * 1.5 + 0.25, Y = y * 0.75 + 1.0 };
        return Math.Sqrt(v.X * v.X + v.Y * v.Y);
    }

    [Benchmark(OperationsPerInvoke = SingleOps)]
    [BenchmarkCategory("pr")]
    public double PromotedVec2_MicroJit_StructVariable()
    {
        using var session = _promotedVec2Compiled.CreateSession();
        double sum = 0.0;
        var xs = _vecX;
        var ys = _vecY;
        for (int i = 0; i < SingleOps; i++)
            sum += session.InvokeF64(xs[i], ys[i]);
        return sum;
    }
}
