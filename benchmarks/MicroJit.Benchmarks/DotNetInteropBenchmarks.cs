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
/// and every Phase 1 zero-reflection unmanaged struct scenario:
/// <list type="bullet">
///   <item><description><see cref="JitExpression.UsingStruct{TStruct}"/> single-struct hoisted window (<c>SuppressGCTransition</c>)</description></item>
///   <item><description><see cref="JitExpression.UsingStructElement{TStruct}"/> dynamic-index lookup with overflow-safe non-power-of-2 stride</description></item>
///   <item><description><see cref="JitExpression.ForEachStruct{TStruct}(BufferId, bool, Func{JitParameterExpression, JitExpression}, JitLabelTarget?, JitLabelTarget?, int)"/> read-only span scan + promoted accumulator</description></item>
///   <item><description><see cref="JitExpression.ForEachStruct{TStruct}(BufferId, bool, Func{JitParameterExpression, JitExpression}, JitLabelTarget?, JitLabelTarget?, int)"/> writable in-place span mutation</description></item>
///   <item><description>Two-buffer <c>ReadOnlySpan&lt;TIn&gt;</c> → <c>Span&lt;TOut&gt;</c> transform via <see cref="JitExpression.StoreStruct{TStruct}"/> and <c>InvokeWithReadAndWriteSpans</c></description></item>
///   <item><description>RyuJIT-style physical promotion (<see cref="JitExpression.StructVariable{TStruct}"/> + <see cref="JitExpression.NewStruct{TStruct}(ValueTuple{JitField, JitExpression}[])"/>) preserving Direct-F64 ABI and columnar SIMD <c>InvokeBatch</c></description></item>
///   <item><description>End-to-end expression-tree struct lowering + <c>O2</c> native compilation latency and allocations</description></item>
/// </list>
/// </summary>
/// <remarks>
/// Serves as the continuous measurement suite across Phases 1–4 of the .NET interop roadmap.
/// </remarks>
[BenchmarkCategory("interop", "runtime")]
public class DotNetInteropBenchmarks
{
    private const int SingleOps = 1024;
    private const int SpanLength = 1024;
    private const int BatchLength = 4096;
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

    public sealed class BenchCustomer
    {
        public string Name = string.Empty;
        public int LoyaltyTier;
    }

    public sealed class BenchOrderEnvelope
    {
        public BenchCustomer Customer = null!;
        public BenchOrderLineClass Line = null!;
    }

    public struct BenchAccumulator
    {
        public double TotalNet;
        public int TotalQty;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BenchOrderSummary
    {
        public double NetTotal;
        public int Quantity;
        public bool WasTaxed;
        public byte Tier;
    }

    public struct BenchVec2
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BenchBounds
    {
        public double Width;
        public double Height;
        public double Scale;
        public int Revision;
    }

    public sealed class BenchWidget
    {
        public int Id;
        public BenchBounds Bounds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BenchFrame
    {
        public BenchBounds Source;
        public BenchBounds Target;
    }

    public sealed class BenchCanvasNode
    {
        public int Id;
        public BenchFrame Frame;
    }

    public interface IPricedLine
    {
        double ComputeNet(double taxRate);
    }

    public sealed class StandardLine : IPricedLine
    {
        public double UnitPrice;
        public int Quantity;
        public double ComputeNet(double taxRate) => UnitPrice * Quantity * (1.0 + taxRate);
    }

    public sealed class PromoLine : IPricedLine
    {
        public int PromoCode;
        public double UnitPrice;
        public int Quantity;
        public float Discount;
        public double ComputeNet(double taxRate) => UnitPrice * Quantity * (1.0 - (double)Discount);
    }

    public sealed class BulkLine : IPricedLine
    {
        public byte Tier;
        public int Quantity;
        public double UnitPrice;
        public double BulkRebate;
        public double ComputeNet(double taxRate) => UnitPrice * Quantity - BulkRebate;
    }

    public sealed class SubscriptionLine : IPricedLine
    {
        public int Months;
        public double SetupFee;
        public double MonthlyFee;
        public double ComputeNet(double taxRate) => MonthlyFee * Months + SetupFee;
    }

    public sealed class EnterpriseLine : IPricedLine
    {
        public long ContractId;
        public int Seats;
        public double SeatPrice;
        public double SlaMultiplier;
        public double ComputeNet(double taxRate) => Seats * SeatPrice * SlaMultiplier;
    }

    public sealed class VipLine : IPricedLine
    {
        public int VipLevel;
        public double LoyaltyBonus;
        public float Discount;
        public int Quantity;
        public double UnitPrice;
        public double ComputeNet(double taxRate) => (UnitPrice * Quantity * (1.0 - (double)Discount) - LoyaltyBonus) * (1.0 + taxRate);
    }

    private static readonly JitField<BenchOrderLine, double> FPrice = JitField.Struct((ref BenchOrderLine l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<BenchOrderLine, int> FQty = JitField.Struct((ref BenchOrderLine l) => ref l.Quantity, "Quantity");
    private static readonly JitField<BenchOrderLine, float> FDiscount = JitField.Struct((ref BenchOrderLine l) => ref l.Discount, "Discount");
    private static readonly JitField<BenchOrderLine, bool> FTaxable = JitField.Struct((ref BenchOrderLine l) => ref l.IsTaxable, "IsTaxable");
    private static readonly JitField<BenchOrderLine, byte> FTier = JitField.Struct((ref BenchOrderLine l) => ref l.Tier, "Tier");

    private static readonly JitField<BenchOrderLineClass, double> FCPrice = JitField.Class((BenchOrderLineClass l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<BenchOrderLineClass, int> FCQty = JitField.Class((BenchOrderLineClass l) => ref l.Quantity, "Quantity");
    private static readonly JitField<BenchOrderLineClass, float> FCDiscount = JitField.Class((BenchOrderLineClass l) => ref l.Discount, "Discount");
    private static readonly JitField<BenchOrderLineClass, bool> FCTaxable = JitField.Class((BenchOrderLineClass l) => ref l.IsTaxable, "IsTaxable");
    private static readonly JitField<BenchOrderLineClass, byte> FCTier = JitField.Class((BenchOrderLineClass l) => ref l.Tier, "Tier");

    private static readonly JitField<BenchCustomer, string> FCustName = JitField.Class((BenchCustomer c) => ref c.Name, "Name");
    private static readonly JitField<BenchCustomer, int> FCustTier = JitField.Class((BenchCustomer c) => ref c.LoyaltyTier, "LoyaltyTier");
    private static readonly JitField<BenchOrderEnvelope, BenchCustomer> FEnvCustomer = JitField.Class((BenchOrderEnvelope e) => ref e.Customer, "Customer");
    private static readonly JitField<BenchOrderEnvelope, BenchOrderLineClass> FEnvLine = JitField.Class((BenchOrderEnvelope e) => ref e.Line, "Line");

    private static readonly JitField<BenchBounds, double> FBoundsW = JitField.Struct((ref BenchBounds b) => ref b.Width, "Width");
    private static readonly JitField<BenchBounds, double> FBoundsH = JitField.Struct((ref BenchBounds b) => ref b.Height, "Height");
    private static readonly JitField<BenchBounds, double> FBoundsScale = JitField.Struct((ref BenchBounds b) => ref b.Scale, "Scale");
    private static readonly JitField<BenchBounds, int> FBoundsRev = JitField.Struct((ref BenchBounds b) => ref b.Revision, "Revision");
    private static readonly JitStructLayout<BenchBounds> BoundsLayout = new(FBoundsW, FBoundsH, FBoundsScale, FBoundsRev);
    private static readonly JitField<BenchWidget, BenchBounds> FWidgetBounds = JitField.ClassStruct((BenchWidget w) => ref w.Bounds, "Bounds");
    private static readonly JitField<BenchFrame, BenchBounds> FFrameSource = JitField.NestedStruct((ref BenchFrame f) => ref f.Source, "Source");
    private static readonly JitField<BenchFrame, BenchBounds> FFrameTarget = JitField.NestedStruct((ref BenchFrame f) => ref f.Target, "Target");
    private static readonly JitField<BenchCanvasNode, BenchFrame> FNodeFrame = JitField.ClassStruct((BenchCanvasNode n) => ref n.Frame, "Frame");

    private static readonly JitField<StandardLine, double> FStdPrice = JitField.Class((StandardLine l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<StandardLine, int> FStdQty = JitField.Class((StandardLine l) => ref l.Quantity, "Quantity");

    private static readonly JitField<PromoLine, double> FPromoPrice = JitField.Class((PromoLine l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<PromoLine, int> FPromoQty = JitField.Class((PromoLine l) => ref l.Quantity, "Quantity");
    private static readonly JitField<PromoLine, float> FPromoDisc = JitField.Class((PromoLine l) => ref l.Discount, "Discount");

    private static readonly JitField<BulkLine, double> FBulkPrice = JitField.Class((BulkLine l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<BulkLine, int> FBulkQty = JitField.Class((BulkLine l) => ref l.Quantity, "Quantity");
    private static readonly JitField<BulkLine, double> FBulkRebate = JitField.Class((BulkLine l) => ref l.BulkRebate, "BulkRebate");

    private static readonly JitField<SubscriptionLine, int> FSubMonths = JitField.Class((SubscriptionLine l) => ref l.Months, "Months");
    private static readonly JitField<SubscriptionLine, double> FSubMonthly = JitField.Class((SubscriptionLine l) => ref l.MonthlyFee, "MonthlyFee");
    private static readonly JitField<SubscriptionLine, double> FSubSetup = JitField.Class((SubscriptionLine l) => ref l.SetupFee, "SetupFee");

    private static readonly JitField<EnterpriseLine, int> FEntSeats = JitField.Class((EnterpriseLine l) => ref l.Seats, "Seats");
    private static readonly JitField<EnterpriseLine, double> FEntPrice = JitField.Class((EnterpriseLine l) => ref l.SeatPrice, "SeatPrice");
    private static readonly JitField<EnterpriseLine, double> FEntSla = JitField.Class((EnterpriseLine l) => ref l.SlaMultiplier, "SlaMultiplier");

    private static readonly JitField<VipLine, double> FVipPrice = JitField.Class((VipLine l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<VipLine, int> FVipQty = JitField.Class((VipLine l) => ref l.Quantity, "Quantity");
    private static readonly JitField<VipLine, float> FVipDisc = JitField.Class((VipLine l) => ref l.Discount, "Discount");
    private static readonly JitField<VipLine, double> FVipBonus = JitField.Class((VipLine l) => ref l.LoyaltyBonus, "LoyaltyBonus");

    private static readonly JitField<BenchAccumulator, double> FAccNet = JitField.Struct((ref BenchAccumulator a) => ref a.TotalNet, "TotalNet");
    private static readonly JitField<BenchAccumulator, int> FAccQty = JitField.Struct((ref BenchAccumulator a) => ref a.TotalQty, "TotalQty");

    private static readonly JitField<BenchOrderSummary, double> FSumNet = JitField.Struct((ref BenchOrderSummary s) => ref s.NetTotal, "NetTotal");
    private static readonly JitField<BenchOrderSummary, int> FSumQty = JitField.Struct((ref BenchOrderSummary s) => ref s.Quantity, "Quantity");
    private static readonly JitField<BenchOrderSummary, bool> FSumTaxed = JitField.Struct((ref BenchOrderSummary s) => ref s.WasTaxed, "WasTaxed");
    private static readonly JitField<BenchOrderSummary, byte> FSumTier = JitField.Struct((ref BenchOrderSummary s) => ref s.Tier, "Tier");
    private static readonly JitStructLayout<BenchOrderSummary> SummaryLayout = new(FSumNet, FSumQty, FSumTaxed, FSumTier);

    private static readonly JitField<BenchVec2, double> FVecX = JitField.Struct((ref BenchVec2 v) => ref v.X, "X");
    private static readonly JitField<BenchVec2, double> FVecY = JitField.Struct((ref BenchVec2 v) => ref v.Y, "Y");

    private static readonly JitLambdaExpression s_singleStructLambda = BuildSingleStructPriceLambda();
    private static readonly JitLambdaExpression s_indexedStructLambda = BuildIndexedStructLookupLambda();
    private static readonly JitLambdaExpression s_spanScanLambda = BuildStructOrderScanLambda();
    private static readonly JitLambdaExpression s_spanMutateLambda = BuildStructOrderMutateLambda();
    private static readonly JitLambdaExpression s_spanTransformLambda = BuildStructOrderTransformLambda();
    private static readonly JitLambdaExpression<Func<double, double, double>> s_promotedVec2Lambda = BuildPromotedVec2Lambda();
    private static readonly JitLambdaExpression<Func<IPricedLine[], double, double>> s_polyScanLambda = BuildPolymorphicOrderScanLambda();
    private static readonly JitLambdaExpression<Func<BenchOrderEnvelope[], BenchCustomer, int>> s_refFieldMutateLambda = BuildRefFieldMutateLambda();
    private static readonly JitLambdaExpression<Func<BenchOrderEnvelope[], int>> s_refFieldClearNullLambda = BuildRefFieldClearNullLambda();
    private static readonly JitLambdaExpression<Func<BenchOrderLineClass[], int>> s_refArraySwapLambda = BuildRefArraySwapLambda();
    private static readonly JitLambdaExpression<Func<IPricedLine[], int>> s_covariantInterfaceArraySwapLambda = BuildCovariantInterfaceArraySwapLambda();
    private static readonly JitLambdaExpression<Func<object[], BenchCustomer, int>> s_covariantObjectArrayStoreLambda = BuildCovariantObjectArrayStoreLambda();
    private static readonly JitLambdaExpression<Func<BenchWidget[], double>> s_embeddedStructInClassLambda = BuildEmbeddedStructInClassLambda();
    private static readonly JitLambdaExpression<Func<BenchCanvasNode[], double>> s_embeddedStructTransformLambda = BuildEmbeddedStructTransformLambda();

    private BenchOrderLine[] _lines = null!;
    private BenchOrderLine[] _mutateWork = null!;
    private BenchOrderSummary[] _transformOut = null!;
    private BenchOrderLineClass[] _classLines = null!;
    private int[] _lookupIndices = null!;
    private BenchOrderLineClass[] _classMutateWork = null!;
    private BenchOrderEnvelope[] _envelopes = null!;
    private BenchOrderEnvelope[] _refFieldWork = null!;
    private BenchOrderEnvelope[] _refFieldClearWork = null!;
    private BenchCustomer _replacementCustomer = null!;
    private BenchOrderLineClass[] _refArraySwapWork = null!;
    private IPricedLine[] _covIfaceSwapWork = null!;
    private object[] _covObjArrayWork = null!;
    private BenchWidget[] _widgets = null!;
    private BenchCanvasNode[] _canvasNodes = null!;
    private IPricedLine[] _polyMonoLines = null!;
    private IPricedLine[] _polyBimorphicLines = null!;
    private IPricedLine[] _polyMixLines = null!;
    private double[] _vecX = null!;
    private double[] _vecY = null!;
    private double[] _batchX = null!;
    private double[] _batchY = null!;
    private double[] _batchOut = null!;

    private CompiledExpression _singleStructCompiled = null!;
    private ExecutionHandle _singleStructHandle = null!;

    private CompiledExpression _indexedStructCompiled = null!;

    private CompiledExpression<Func<BenchOrderLineClass, double, double>> _singleClassCallbackCompiled = null!;
    private CompiledExpression<Func<BenchOrderLineClass, double, double>> _singleClassDirectCompiled = null!;

    private CompiledExpression _spanScanCompiled = null!;
    private ExecutionHandle _spanScanHandle = null!;

    private CompiledExpression<Func<BenchOrderLineClass[], double, double>> _spanCallbackCompiled = null!;
    private CompiledExpression<Func<BenchOrderLineClass[], double, double>> _classArrayScanCompiled = null!;
    private ExecutionHandle _classArrayScanHandle = null!;

    private CompiledExpression _spanMutateCompiled = null!;
    private ExecutionHandle _spanMutateHandle = null!;

    private CompiledExpression _spanTransformCompiled = null!;
    private ExecutionHandle _spanTransformHandle = null!;

    private CompiledExpression<Func<BenchOrderLineClass[], int>> _classArrayMutateCompiled = null!;
    private ExecutionHandle _classArrayMutateHandle = null!;

    private CompiledExpression<Func<BenchOrderEnvelope[], double>> _nestedClassStringScanCompiled = null!;
    private ExecutionHandle _nestedClassStringScanHandle = null!;

    private CompiledExpression<Func<IPricedLine[], double, double>> _polyDelegateCompiled = null!;
    private CompiledExpression<Func<IPricedLine[], double, double>> _polyMonoGdvCompiled = null!;
    private ExecutionHandle _polyMonoGdvHandle = null!;
    private CompiledExpression<Func<IPricedLine[], double, double>> _polyBimorphicGdvCompiled = null!;
    private ExecutionHandle _polyBimorphicGdvHandle = null!;
    private CompiledExpression<Func<IPricedLine[], double, double>> _polyMixGdvCompiled = null!;
    private ExecutionHandle _polyMixGdvHandle = null!;

    private CompiledExpression<Func<BenchOrderEnvelope[], BenchCustomer, int>> _refFieldMutateDelegateCompiled = null!;
    private CompiledExpression<Func<BenchOrderEnvelope[], BenchCustomer, int>> _refFieldMutateCompiled = null!;
    private ExecutionHandle _refFieldMutateHandle = null!;

    private CompiledExpression<Func<BenchOrderEnvelope[], int>> _refFieldClearNullCompiled = null!;
    private ExecutionHandle _refFieldClearNullHandle = null!;

    private CompiledExpression<Func<BenchOrderLineClass[], int>> _refArraySwapDelegateCompiled = null!;
    private CompiledExpression<Func<BenchOrderLineClass[], int>> _refArraySwapCompiled = null!;
    private ExecutionHandle _refArraySwapHandle = null!;

    private CompiledExpression<Func<IPricedLine[], int>> _covIfaceSwapCompiled = null!;
    private ExecutionHandle _covIfaceSwapHandle = null!;

    private CompiledExpression<Func<object[], BenchCustomer, int>> _covObjStoreCompiled = null!;
    private ExecutionHandle _covObjStoreHandle = null!;

    private CompiledExpression<Func<BenchWidget[], double>> _embeddedStructDelegateCompiled = null!;
    private CompiledExpression<Func<BenchWidget[], double>> _embeddedStructCompiled = null!;
    private ExecutionHandle _embeddedStructHandle = null!;

    private CompiledExpression<Func<BenchCanvasNode[], double>> _embeddedStructTransformCompiled = null!;
    private ExecutionHandle _embeddedStructTransformHandle = null!;

    private CompiledExpression<Func<double, double, double>> _promotedVec2Compiled = null!;
    private ExecutionHandle _promotedVec2Handle = null!;

    private JitCompileOptions _o2CompileOptions = null!;

    // =========================================================================
    // Canonical Expression & IR Builders (shared with CodeSizeCorpus)
    // =========================================================================

    public static JitLambdaExpression BuildSingleStructPriceLambda()
    {
        var buf = new BufferId(0);
        var taxRate = JitExpression.Parameter<double>("taxRate");
        return JitExpression.Lambda(
            "single_struct_price",
            JitExpression.UsingStruct<BenchOrderLine>(buf, writable: false, line =>
            {
                var net = JitExpression.Field(line, FPrice)
                    * JitExpression.Convert(JitExpression.Field(line, FQty), JitType.Double)
                    * (1.0 - JitExpression.Convert(JitExpression.Field(line, FDiscount), JitType.Double));
                return JitExpression.Condition(JitExpression.Field(line, FTaxable), net * (1.0 + taxRate), net);
            }),
            taxRate);
    }

    public static JitLambdaExpression BuildIndexedStructLookupLambda()
    {
        var buf = new BufferId(0);
        var index = JitExpression.Parameter<int>("index");
        var taxRate = JitExpression.Parameter<double>("taxRate");
        return JitExpression.Lambda(
            "indexed_struct_lookup",
            JitExpression.UsingStructElement<BenchOrderLine>(buf, index, writable: false, line =>
            {
                var net = JitExpression.Field(line, FPrice)
                    * JitExpression.Convert(JitExpression.Field(line, FQty), JitType.Double)
                    * (1.0 - JitExpression.Convert(JitExpression.Field(line, FDiscount), JitType.Double));
                return JitExpression.Condition(JitExpression.Field(line, FTaxable), net * (1.0 + taxRate), net);
            }),
            index, taxRate);
    }

    public static JitLambdaExpression BuildStructOrderScanLambda()
    {
        var buf = new BufferId(0);
        var taxRate = JitExpression.Parameter<double>("taxRate");
        var acc = JitExpression.StructVariable<BenchAccumulator>("acc");
        var lineNet = JitExpression.Variable<double>("lineNet");

        return JitExpression.Lambda(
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
    }

    public static JitLambdaExpression BuildStructOrderMutateLambda()
    {
        var buf = new BufferId(0);
        return JitExpression.Lambda(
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
    }

    public static JitLambdaExpression BuildStructOrderTransformLambda()
    {
        var inBuf = new BufferId(0);
        var outBuf = new BufferId(1);
        var taxRate = JitExpression.Parameter<double>("taxRate");
        var tmp = JitExpression.StructVariable<BenchOrderSummary>("tmp");
        var lineNet = JitExpression.Variable<double>("lineNet");

        return JitExpression.Lambda(
            "struct_order_transform",
            JitExpression.Block(
                [tmp],
                JitExpression.ForEachStruct<BenchOrderLine>(inBuf, writable: false, (idx, src) =>
                    JitExpression.Block(
                        [lineNet],
                        JitExpression.Assign(
                            lineNet,
                            JitExpression.Field(src, FPrice)
                            * JitExpression.Convert(JitExpression.Field(src, FQty), JitType.Double)
                            * (1.0 - JitExpression.Convert(JitExpression.Field(src, FDiscount), JitType.Double))),
                        JitExpression.IfThen(
                            JitExpression.Field(src, FTaxable),
                            JitExpression.MultiplyAssign(lineNet, 1.0 + taxRate)),
                        JitExpression.Assign(tmp, JitExpression.NewStruct<BenchOrderSummary>(
                            (FSumNet, lineNet),
                            (FSumQty, JitExpression.Field(src, FQty)),
                            (FSumTaxed, JitExpression.Field(src, FTaxable)),
                            (FSumTier, JitExpression.Field(src, FTier)))),
                        JitExpression.UsingStructElement<BenchOrderSummary>(outBuf, idx, writable: true, dst =>
                            JitExpression.StoreStruct(dst, tmp, SummaryLayout))),
                    fuelPerIteration: 0),
                JitExpression.StructCount<BenchOrderLine>(inBuf)),
            taxRate);
    }

    public static JitLambdaExpression<Func<double, double, double>> BuildPromotedVec2Lambda()
    {
        var px = JitExpression.Parameter<double>("x");
        var py = JitExpression.Parameter<double>("y");
        var v = JitExpression.StructVariable<BenchVec2>("v");
        return JitExpression.Func<double, double, double>(
            JitExpression.Block(
                [v],
                JitExpression.Assign(v, JitExpression.NewStruct<BenchVec2>((FVecX, px * 1.5 + 0.25), (FVecY, py * 0.75 + 1.0))),
                JitExpression.Sqrt(
                    JitExpression.Field(v, FVecX) * JitExpression.Field(v, FVecX)
                    + JitExpression.Field(v, FVecY) * JitExpression.Field(v, FVecY))),
            px, py);
    }

    public static IrModule BuildClassOrderScanIr()
    {
        var arrParam = JitExpression.Parameter<BenchOrderLineClass[]>("lines");
        var taxRate = JitExpression.Parameter<double>("taxRate");
        var acc = JitExpression.StructVariable<BenchAccumulator>("acc");
        var lineNet = JitExpression.Variable<double>("lineNet");

        var lambda = JitExpression.Func<BenchOrderLineClass[], double, double>(
            JitExpression.Block(
                [acc],
                JitExpression.ForEachArray<BenchOrderLineClass>(arrParam, line =>
                    JitExpression.Block(
                        [lineNet],
                        JitExpression.Assign(
                            lineNet,
                            JitExpression.Field(line, FCPrice)
                            * JitExpression.Convert(JitExpression.Field(line, FCQty), JitType.Double)
                            * (1.0 - JitExpression.Convert(JitExpression.Field(line, FCDiscount), JitType.Double))),
                        JitExpression.IfThen(
                            JitExpression.Field(line, FCTaxable),
                            JitExpression.MultiplyAssign(lineNet, 1.0 + taxRate)),
                        JitExpression.AddAssign(JitExpression.Field(acc, FAccNet), lineNet),
                        JitExpression.AddAssign(JitExpression.Field(acc, FAccQty), JitExpression.Field(line, FCQty))),
                    fuelPerIteration: 0),
                JitExpression.Field(acc, FAccNet) + JitExpression.Convert(JitExpression.Field(acc, FAccQty), JitType.Double) * 0.01),
            arrParam, taxRate, "class_order_scan");

        return lambda.ToIrModule();
    }

    public static JitLambdaExpression<Func<IPricedLine[], double, double>> BuildPolymorphicOrderScanLambda()
    {
        var arrParam = JitExpression.Parameter<IPricedLine[]>("lines");
        var taxRate = JitExpression.Parameter<double>("taxRate");
        var total = JitExpression.Variable<double>("total");

        // VipLine is deliberately registered LAST (6th) so Tier-1 Monomorphic IC hoisting is directly observable.
        return JitExpression.Func<IPricedLine[], double, double>(
            JitExpression.Block(
                [total],
                JitExpression.ForEachArray<IPricedLine>(arrParam, line =>
                    JitExpression.AddAssign(
                        total,
                        JitExpression.TypeDispatch(
                            line,
                            fallback: JitExpression.Constant(0.0),
                            JitExpression.TypeCase<StandardLine>(s =>
                                JitExpression.Field(s, FStdPrice)
                                * JitExpression.Convert(JitExpression.Field(s, FStdQty), JitType.Double)
                                * (1.0 + taxRate)),
                            JitExpression.TypeCase<PromoLine>(p =>
                                JitExpression.Field(p, FPromoPrice)
                                * JitExpression.Convert(JitExpression.Field(p, FPromoQty), JitType.Double)
                                * (1.0 - JitExpression.Convert(JitExpression.Field(p, FPromoDisc), JitType.Double))),
                            JitExpression.TypeCase<BulkLine>(b =>
                                JitExpression.Field(b, FBulkPrice)
                                * JitExpression.Convert(JitExpression.Field(b, FBulkQty), JitType.Double)
                                - JitExpression.Field(b, FBulkRebate)),
                            JitExpression.TypeCase<SubscriptionLine>(sub =>
                                JitExpression.Field(sub, FSubMonthly)
                                * JitExpression.Convert(JitExpression.Field(sub, FSubMonths), JitType.Double)
                                + JitExpression.Field(sub, FSubSetup)),
                            JitExpression.TypeCase<EnterpriseLine>(ent =>
                                JitExpression.Convert(JitExpression.Field(ent, FEntSeats), JitType.Double)
                                * JitExpression.Field(ent, FEntPrice)
                                * JitExpression.Field(ent, FEntSla)),
                            JitExpression.TypeCase<VipLine>(v =>
                                (JitExpression.Field(v, FVipPrice)
                                 * JitExpression.Convert(JitExpression.Field(v, FVipQty), JitType.Double)
                                 * (1.0 - JitExpression.Convert(JitExpression.Field(v, FVipDisc), JitType.Double))
                                 - JitExpression.Field(v, FVipBonus))
                                * (1.0 + taxRate)))),
                    fuelPerIteration: 0),
                total),
            arrParam, taxRate, "polymorphic_order_scan");
    }

    public static JitLambdaExpression<Func<BenchOrderEnvelope[], BenchCustomer, int>> BuildRefFieldMutateLambda()
    {
        var arrParam = JitExpression.Parameter<BenchOrderEnvelope[]>("envelopes");
        var custParam = JitExpression.Parameter<BenchCustomer>("customer");
        return JitExpression.Func<BenchOrderEnvelope[], BenchCustomer, int>(
            JitExpression.Block(
                JitExpression.ForEachArray<BenchOrderEnvelope>(arrParam, env =>
                    JitExpression.Assign(JitExpression.Field(env, FEnvCustomer), custParam),
                    fuelPerIteration: 0),
                JitExpression.ArrayLength<BenchOrderEnvelope>(arrParam)),
            arrParam, custParam, "ref_field_mutate");
    }

    public static JitLambdaExpression<Func<BenchOrderEnvelope[], int>> BuildRefFieldClearNullLambda()
    {
        var arrParam = JitExpression.Parameter<BenchOrderEnvelope[]>("envelopes");
        return JitExpression.Func<BenchOrderEnvelope[], int>(
            JitExpression.Block(
                JitExpression.ForEachArray<BenchOrderEnvelope>(arrParam, env =>
                    JitExpression.Assign(JitExpression.Field(env, FEnvCustomer), JitExpression.Null()),
                    fuelPerIteration: 0),
                JitExpression.ArrayLength<BenchOrderEnvelope>(arrParam)),
            arrParam, "ref_field_clear_null");
    }

    public static JitLambdaExpression<Func<BenchOrderLineClass[], int>> BuildRefArraySwapLambda()
    {
        var arrParam = JitExpression.Parameter<BenchOrderLineClass[]>("lines");
        var lo = JitExpression.Variable<int>("lo");
        var hi = JitExpression.Variable<int>("hi");
        var tmp = JitExpression.Variable<BenchOrderLineClass>("tmp");
        return JitExpression.Func<BenchOrderLineClass[], int>(
            JitExpression.Block(
                [lo, hi, tmp],
                JitExpression.Assign(lo, 0),
                JitExpression.Assign(hi, JitExpression.ArrayLength<BenchOrderLineClass>(arrParam) - 1),
                JitExpression.While(
                    JitExpression.LessThan(lo, hi),
                    JitExpression.Block(
                        JitExpression.Assign(tmp, JitExpression.ArrayGet<BenchOrderLineClass>(arrParam, lo)),
                        JitExpression.ArraySet<BenchOrderLineClass>(arrParam, lo, JitExpression.ArrayGet<BenchOrderLineClass>(arrParam, hi)),
                        JitExpression.ArraySet<BenchOrderLineClass>(arrParam, hi, tmp),
                        JitExpression.PreIncrementAssign(lo),
                        JitExpression.PreDecrementAssign(hi)),
                    fuelPerIteration: 0),
                JitExpression.ArrayLength<BenchOrderLineClass>(arrParam)),
            arrParam, "ref_array_swap");
    }

    public static JitLambdaExpression<Func<IPricedLine[], int>> BuildCovariantInterfaceArraySwapLambda()
    {
        var arrParam = JitExpression.Parameter<IPricedLine[]>("lines");
        var lo = JitExpression.Variable<int>("lo");
        var hi = JitExpression.Variable<int>("hi");
        var tmp = JitExpression.Variable<IPricedLine>("tmp");
        return JitExpression.Func<IPricedLine[], int>(
            JitExpression.Block(
                [lo, hi, tmp],
                JitExpression.Assign(lo, 0),
                JitExpression.Assign(hi, JitExpression.ArrayLength<IPricedLine>(arrParam) - 1),
                JitExpression.While(
                    JitExpression.LessThan(lo, hi),
                    JitExpression.Block(
                        JitExpression.Assign(tmp, JitExpression.ArrayGet<IPricedLine>(arrParam, lo)),
                        JitExpression.ArraySet<IPricedLine>(arrParam, lo, JitExpression.ArrayGet<IPricedLine>(arrParam, hi)),
                        JitExpression.ArraySet<IPricedLine>(arrParam, hi, tmp),
                        JitExpression.PreIncrementAssign(lo),
                        JitExpression.PreDecrementAssign(hi)),
                    fuelPerIteration: 0),
                JitExpression.ArrayLength<IPricedLine>(arrParam)),
            arrParam, "covariant_iface_array_swap");
    }

    public static JitLambdaExpression<Func<object[], BenchCustomer, int>> BuildCovariantObjectArrayStoreLambda()
    {
        var arrParam = JitExpression.Parameter<object[]>("items");
        var valParam = JitExpression.Parameter<BenchCustomer>("value");
        var idx = JitExpression.Variable<int>("i");
        var len = JitExpression.Variable<int>("len");
        return JitExpression.Func<object[], BenchCustomer, int>(
            JitExpression.Block(
                [len],
                JitExpression.Assign(len, JitExpression.ArrayLength<object>(arrParam)),
                JitExpression.For(
                    idx, 0, JitExpression.LessThan(idx, len), JitExpression.PreIncrementAssign(idx),
                    JitExpression.ArraySet<object>(arrParam, idx, valParam),
                    fuelPerIteration: 0),
                len),
            arrParam, valParam, "covariant_obj_array_store");
    }

    public static JitLambdaExpression<Func<BenchWidget[], double>> BuildEmbeddedStructInClassLambda()
    {
        var arrParam = JitExpression.Parameter<BenchWidget[]>("widgets");
        var total = JitExpression.Variable<double>("total");
        return JitExpression.Func<BenchWidget[], double>(
            JitExpression.Block(
                [total],
                JitExpression.ForEachArray<BenchWidget>(arrParam, w =>
                {
                    var b = JitExpression.Field(w, FWidgetBounds);
                    return JitExpression.Block(
                        JitExpression.PreIncrementAssign(JitExpression.Field(b, FBoundsRev)),
                        JitExpression.AddAssign(
                            total,
                            JitExpression.Field(b, FBoundsW) * JitExpression.Field(b, FBoundsH) * JitExpression.Field(b, FBoundsScale)));
                },
                fuelPerIteration: 0),
                total),
            arrParam, "embedded_struct_in_class");
    }

    public static JitLambdaExpression<Func<BenchCanvasNode[], double>> BuildEmbeddedStructTransformLambda()
    {
        var arrParam = JitExpression.Parameter<BenchCanvasNode[]>("nodes");
        var total = JitExpression.Variable<double>("total");
        var local = JitExpression.StructVariable<BenchBounds>("b");
        return JitExpression.Func<BenchCanvasNode[], double>(
            JitExpression.Block(
                [total],
                JitExpression.ForEachArray<BenchCanvasNode>(arrParam, node =>
                {
                    var frame = JitExpression.Field(node, FNodeFrame);
                    var src = JitExpression.Field(frame, FFrameSource);
                    var dst = JitExpression.Field(frame, FFrameTarget);
                    return JitExpression.Block(
                        [local],
                        JitExpression.Assign(local, src),
                        JitExpression.MultiplyAssign(JitExpression.Field(local, FBoundsW), JitExpression.Field(local, FBoundsScale)),
                        JitExpression.MultiplyAssign(JitExpression.Field(local, FBoundsH), JitExpression.Field(local, FBoundsScale)),
                        JitExpression.PreIncrementAssign(JitExpression.Field(local, FBoundsRev)),
                        JitExpression.StoreStruct(dst, local, BoundsLayout),
                        JitExpression.AddAssign(total, JitExpression.Field(local, FBoundsW) + JitExpression.Field(local, FBoundsH)));
                },
                fuelPerIteration: 0),
                total),
            arrParam, "embedded_struct_transform");
    }

    public static IrModule BuildSingleStructPriceIr() => s_singleStructLambda.ToIrModule();
    public static IrModule BuildIndexedStructLookupIr() => s_indexedStructLambda.ToIrModule();
    public static IrModule BuildStructOrderScanIr() => s_spanScanLambda.ToIrModule();
    public static IrModule BuildStructOrderMutateIr() => s_spanMutateLambda.ToIrModule();
    public static IrModule BuildStructOrderTransformIr() => s_spanTransformLambda.ToIrModule();
    public static IrModule BuildPromotedVec2Ir() => s_promotedVec2Lambda.ToIrModule();
    public static IrModule BuildPolymorphicOrderScanIr() => s_polyScanLambda.ToIrModule();
    public static IrModule BuildRefFieldMutateIr() => s_refFieldMutateLambda.ToIrModule();
    public static IrModule BuildRefFieldClearNullIr() => s_refFieldClearNullLambda.ToIrModule();
    public static IrModule BuildRefArraySwapIr() => s_refArraySwapLambda.ToIrModule();
    public static IrModule BuildCovariantInterfaceArraySwapIr() => s_covariantInterfaceArraySwapLambda.ToIrModule();
    public static IrModule BuildCovariantObjectArrayStoreIr() => s_covariantObjectArrayStoreLambda.ToIrModule();
    public static IrModule BuildEmbeddedStructInClassIr() => s_embeddedStructInClassLambda.ToIrModule();
    public static IrModule BuildEmbeddedStructTransformIr() => s_embeddedStructTransformLambda.ToIrModule();

    // =========================================================================
    // Setup & Parity Verification
    // =========================================================================
    [GlobalSetup]
    public void Setup()
    {
        _lines = new BenchOrderLine[SpanLength];
        _mutateWork = new BenchOrderLine[SpanLength];
        _transformOut = new BenchOrderSummary[SpanLength];
        _classLines = new BenchOrderLineClass[SpanLength];
        _lookupIndices = new int[SingleOps];
        _classMutateWork = new BenchOrderLineClass[SpanLength];
        _envelopes = new BenchOrderEnvelope[SpanLength];
        _refFieldWork = new BenchOrderEnvelope[SpanLength];
        _refFieldClearWork = new BenchOrderEnvelope[SpanLength];
        _replacementCustomer = new BenchCustomer { Name = "Updated_VIP", LoyaltyTier = 4 };
        _refArraySwapWork = new BenchOrderLineClass[SpanLength];
        _covIfaceSwapWork = new IPricedLine[SpanLength];
        _covObjArrayWork = new object[SpanLength];
        _widgets = new BenchWidget[SpanLength];
        _canvasNodes = new BenchCanvasNode[SpanLength];
        _polyMonoLines = new IPricedLine[SpanLength];
        _polyBimorphicLines = new IPricedLine[SpanLength];
        _polyMixLines = new IPricedLine[SpanLength];
        _vecX = new double[SingleOps];
        _vecY = new double[SingleOps];
        _batchX = new double[BatchLength];
        _batchY = new double[BatchLength];
        _batchOut = new double[BatchLength];

        string[] sampleNames = ["Alice", "Sebastien", "Contoso_VIP", "MicroJit", "RyuJIT_Core", "NativeAOT"];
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
            // Deterministic strided permutation across [0, SpanLength)
            _lookupIndices[i] = (i * 257 + 13) & (SpanLength - 1);
            _classMutateWork[i] = new BenchOrderLineClass
            {
                UnitPrice = price,
                Quantity = qty,
                Discount = discount,
                IsTaxable = taxable,
                Tier = tier,
            };
            _envelopes[i] = new BenchOrderEnvelope
            {
                Customer = new BenchCustomer { Name = sampleNames[i % sampleNames.Length], LoyaltyTier = i % 5 },
                Line = _classLines[i],
            };
            _refFieldWork[i] = new BenchOrderEnvelope
            {
                Customer = _envelopes[i].Customer,
                Line = _classLines[i],
            };
            _refFieldClearWork[i] = new BenchOrderEnvelope
            {
                Customer = _envelopes[i].Customer,
                Line = _classLines[i],
            };
            _refArraySwapWork[i] = _classLines[i];
            _covObjArrayWork[i] = _envelopes[i].Customer;
            var initialBounds = new BenchBounds
            {
                Width = 10.0 + (i % 17) * 1.5,
                Height = 6.0 + (i % 13) * 0.75,
                Scale = 1.0 + (i % 5) * 0.125,
                Revision = i,
            };
            _widgets[i] = new BenchWidget
            {
                Id = i,
                Bounds = initialBounds,
            };
            _canvasNodes[i] = new BenchCanvasNode
            {
                Id = i,
                Frame = new BenchFrame
                {
                    Source = initialBounds,
                    Target = default,
                },
            };
            _polyMonoLines[i] = new VipLine
            {
                VipLevel = 1 + (i % 3),
                LoyaltyBonus = 2.5 + (i % 4) * 0.75,
                Discount = discount,
                Quantity = qty,
                UnitPrice = price,
            };
            _polyBimorphicLines[i] = (i & 1) == 0
                ? new VipLine { VipLevel = 1 + (i % 3), LoyaltyBonus = 2.5 + (i % 4) * 0.75, Discount = discount, Quantity = qty, UnitPrice = price }
                : new EnterpriseLine { ContractId = 1000L + i, Seats = 5 + qty, SeatPrice = price, SlaMultiplier = 1.15 };
            _covIfaceSwapWork[i] = _polyBimorphicLines[i];
            _polyMixLines[i] = (i % 6) switch
            {
                0 => new StandardLine { UnitPrice = price, Quantity = qty },
                1 => new PromoLine { PromoCode = 100 + i, UnitPrice = price, Quantity = qty, Discount = discount },
                2 => new BulkLine { Tier = tier, Quantity = qty, UnitPrice = price, BulkRebate = 1.5 + tier * 0.5 },
                3 => new SubscriptionLine { Months = 1 + (i % 12), SetupFee = 10.0, MonthlyFee = price },
                4 => new EnterpriseLine { ContractId = 1000L + i, Seats = 5 + qty, SeatPrice = price, SlaMultiplier = 1.15 },
                _ => new VipLine { VipLevel = 1 + (i % 3), LoyaltyBonus = 2.5 + (i % 4) * 0.75, Discount = discount, Quantity = qty, UnitPrice = price },
            };
            _vecX[i] = 1.5 + (i & 31) * 0.25;
            _vecY[i] = 2.0 + (i & 15) * 0.5;
        }

        for (int i = 0; i < BatchLength; i++)
        {
            _batchX[i] = 1.5 + (i % 64) * 0.25;
            _batchY[i] = 2.0 + (i % 32) * 0.5;
        }

        _o2CompileOptions = new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            Optimization = OptimizationLevel.O2,
        };

        var taxRate = JitExpression.Parameter<double>("taxRate");

        // 1. Single-struct pricing (Phase 1 UsingStruct -> acyclic SuppressGCTransition)
        _singleStructCompiled = s_singleStructLambda.Compile(_o2CompileOptions);
        _singleStructHandle = _singleStructCompiled.CreateHandle();

        // 1b. Indexed struct lookup (Phase 1 UsingStructElement -> overflow-safe non-pow2 stride)
        _indexedStructCompiled = s_indexedStructLambda.Compile(_o2CompileOptions);

        // 1c. Pre-Phase-1/Phase-2 baseline: object + JitExpression.Invoke managed getters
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
        _singleClassCallbackCompiled = singleClassExpr.Compile(_o2CompileOptions);

        // 1d. Phase 2 direct class field accessors (zero reflection, zero callbacks, cooperative GC)
        var directObjParam = JitExpression.Parameter<BenchOrderLineClass>("line");
        var directObjNet = JitExpression.Field(directObjParam, FCPrice)
            * JitExpression.Convert(JitExpression.Field(directObjParam, FCQty), JitType.Double)
            * (1.0 - JitExpression.Convert(JitExpression.Field(directObjParam, FCDiscount), JitType.Double));
        var singleClassDirectExpr = JitExpression.Func<BenchOrderLineClass, double, double>(
            JitExpression.Condition(
                JitExpression.Field(directObjParam, FCTaxable),
                directObjNet * (1.0 + taxRate),
                directObjNet),
            directObjParam, taxRate, "single_class_direct");
        _singleClassDirectCompiled = singleClassDirectExpr.Compile(_o2CompileOptions);

        // 2. 1,024-struct span aggregation (Phase 1 ForEachStruct + promoted BenchAccumulator)
        _spanScanCompiled = s_spanScanLambda.Compile(_o2CompileOptions);
        _spanScanHandle = _spanScanCompiled.CreateHandle();

        // 2b. Pre-Phase-1/Phase-2 baseline: scanning class array via JitExpression.Invoke per element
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
        _spanCallbackCompiled = spanCallbackExpr.Compile(_o2CompileOptions);

        // 2c. Phase 2 direct class-array aggregation (ForEachArray + JitField.Class + promoted BenchAccumulator)
        var classArrParam = JitExpression.Parameter<BenchOrderLineClass[]>("lines");
        var classAcc = JitExpression.StructVariable<BenchAccumulator>("acc");
        var classLineNet = JitExpression.Variable<double>("lineNet");
        var classArrayScanExpr = JitExpression.Func<BenchOrderLineClass[], double, double>(
            JitExpression.Block(
                [classAcc],
                JitExpression.ForEachArray<BenchOrderLineClass>(classArrParam, line =>
                    JitExpression.Block(
                        [classLineNet],
                        JitExpression.Assign(
                            classLineNet,
                            JitExpression.Field(line, FCPrice)
                            * JitExpression.Convert(JitExpression.Field(line, FCQty), JitType.Double)
                            * (1.0 - JitExpression.Convert(JitExpression.Field(line, FCDiscount), JitType.Double))),
                        JitExpression.IfThen(
                            JitExpression.Field(line, FCTaxable),
                            JitExpression.MultiplyAssign(classLineNet, 1.0 + taxRate)),
                        JitExpression.AddAssign(JitExpression.Field(classAcc, FAccNet), classLineNet),
                        JitExpression.AddAssign(JitExpression.Field(classAcc, FAccQty), JitExpression.Field(line, FCQty))),
                    fuelPerIteration: 0),
                JitExpression.Field(classAcc, FAccNet) + JitExpression.Convert(JitExpression.Field(classAcc, FAccQty), JitType.Double) * 0.01),
            classArrParam, taxRate, "class_order_scan");
        _classArrayScanCompiled = classArrayScanExpr.Compile(_o2CompileOptions);
        _classArrayScanHandle = _classArrayScanCompiled.CreateHandle();

        // 3. 1,024-struct in-place mutation (Phase 1 writable ForEachStruct)
        _spanMutateCompiled = s_spanMutateLambda.Compile(_o2CompileOptions);
        _spanMutateHandle = _spanMutateCompiled.CreateHandle();

        // 3b. Phase 2 1,024-class in-place primitive field mutation
        var mutateArrParam = JitExpression.Parameter<BenchOrderLineClass[]>("lines");
        var classArrayMutateExpr = JitExpression.Func<BenchOrderLineClass[], int>(
            JitExpression.Block(
                JitExpression.ForEachArray<BenchOrderLineClass>(mutateArrParam, line =>
                    JitExpression.Block(
                        JitExpression.IfThen(
                            JitExpression.GreaterThan(JitExpression.Field(line, FCTier), 1),
                            JitExpression.Assign(
                                JitExpression.Field(line, FCPrice),
                                JitExpression.Field(line, FCPrice) * 1.0001)),
                        JitExpression.PreIncrementAssign(JitExpression.Field(line, FCQty))),
                    fuelPerIteration: 0),
                JitExpression.ArrayLength<BenchOrderLineClass>(mutateArrParam)),
            mutateArrParam, "class_array_mutate");
        _classArrayMutateCompiled = classArrayMutateExpr.Compile(_o2CompileOptions);
        _classArrayMutateHandle = _classArrayMutateCompiled.CreateHandle();

        // 4. 1,024-struct two-buffer transform (ReadOnlySpan<OrderLine> -> Span<OrderSummary> via StoreStruct)
        _spanTransformCompiled = s_spanTransformLambda.Compile(_o2CompileOptions);
        _spanTransformHandle = _spanTransformCompiled.CreateHandle();

        // 4b. Phase 2 nested class graph + string scan (Envelope -> Customer -> Name chars + Line.UnitPrice)
        var envArrParam = JitExpression.Parameter<BenchOrderEnvelope[]>("envelopes");
        var totalScore = JitExpression.Variable<double>("totalScore");
        var charAcc = JitExpression.Variable<int>("charAcc");
        var custVar = JitExpression.Variable<BenchCustomer>("cust");
        var nameVar = JitExpression.Variable<string>("name");
        var nameLen = JitExpression.Variable<int>("nameLen");
        var ci = JitExpression.Variable<int>("ci");
        var nestedExpr = JitExpression.Func<BenchOrderEnvelope[], double>(
            JitExpression.Block(
                [totalScore, charAcc],
                JitExpression.ForEachArray<BenchOrderEnvelope>(envArrParam, env =>
                    JitExpression.Block(
                        [custVar, nameVar, nameLen],
                        JitExpression.Assign(custVar, JitExpression.Field(env, FEnvCustomer)),
                        JitExpression.Assign(nameVar, JitExpression.Field(custVar, FCustName)),
                        JitExpression.Assign(nameLen, JitExpression.StringLength(nameVar)),
                        JitExpression.For(
                            ci, 0, JitExpression.LessThan(ci, nameLen), JitExpression.PreIncrementAssign(ci),
                            JitExpression.AddAssign(charAcc, JitExpression.StringChar(nameVar, ci)),
                            fuelPerIteration: 0),
                        JitExpression.AddAssign(
                            totalScore,
                            JitExpression.Field(JitExpression.Field(env, FEnvLine), FCPrice)
                            + JitExpression.Convert(JitExpression.Field(custVar, FCustTier) + nameLen, JitType.Double))),
                    fuelPerIteration: 0),
                totalScore + JitExpression.Convert(charAcc, JitType.Double) * 0.001),
            envArrParam, "nested_class_string_scan");
        _nestedClassStringScanCompiled = nestedExpr.Compile(_o2CompileOptions);
        _nestedClassStringScanHandle = _nestedClassStringScanCompiled.CreateHandle();

        // 4c. Phase 3 polymorphic IPricedLine[] dispatch: delegate callback baseline vs Tier-1 Monomorphic/Megamorphic GDV IC
        {
            var polyArr = JitExpression.Parameter<IPricedLine[]>("lines");
            var pi = JitExpression.Variable<int>("i");
            var plen = JitExpression.Variable<int>("len");
            var curLine = JitExpression.Variable<IPricedLine>("cur");
            var psum = JitExpression.Variable<double>("sum");
            var polyDelegateExpr = JitExpression.Func<IPricedLine[], double, double>(
                JitExpression.Block(
                    [plen, curLine, psum],
                    JitExpression.Assign(plen, JitExpression.Invoke((IPricedLine[] a) => a.Length, polyArr)),
                    JitExpression.For(
                        pi, 0, JitExpression.LessThan(pi, plen), JitExpression.PreIncrementAssign(pi),
                        JitExpression.Block(
                            JitExpression.Assign(curLine, JitExpression.Invoke((IPricedLine[] a, int k) => a[k], polyArr, pi)),
                            JitExpression.AddAssign(psum, JitExpression.Invoke((IPricedLine l, double r) => l.ComputeNet(r), curLine, taxRate))),
                        fuelPerIteration: 0),
                    psum),
                polyArr, taxRate, "poly_delegate_scan");
            _polyDelegateCompiled = polyDelegateExpr.Compile(_o2CompileOptions);

            var tieredOpts = new JitCompileOptions
            {
                Backend = JitBackendKind.NativeJit,
                Optimization = OptimizationLevel.O2,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    InitialTier = ExecutionTier.O0,
                    LoopInitialTier = ExecutionTier.O0,
                    TargetOptimization = OptimizationOptions.O2,
                    HotThreshold = 4,
                    BackgroundCompilation = false,
                },
            };

            _polyMonoGdvCompiled = s_polyScanLambda.Compile(tieredOpts);
            _polyMonoGdvHandle = _polyMonoGdvCompiled.CreateHandle();
            for (int w = 0; w < 8; w++)
                _ = _polyMonoGdvHandle.InvokeF64WithObject(_polyMonoLines, BitConverter.DoubleToInt64Bits(TaxRate));

            var monoProf = _polyMonoGdvCompiled.GetTypeProfile(0);
            if (_polyMonoGdvCompiled.Function.CurrentOptimizationLevel != OptimizationLevel.O2
                || monoProf.State != TypeProfileState.Monomorphic
                || monoProf.PrimaryToken != ClrObjectLayout.GetExactTypeToken<VipLine>().RawToken)
            {
                throw new InvalidOperationException($"Expected Tier-1 O2 Monomorphic VipLine IC, got opt={_polyMonoGdvCompiled.Function.CurrentOptimizationLevel}, state={monoProf.State}.");
            }

            _polyBimorphicGdvCompiled = s_polyScanLambda.Compile(tieredOpts);
            _polyBimorphicGdvHandle = _polyBimorphicGdvCompiled.CreateHandle();
            for (int w = 0; w < 8; w++)
                _ = _polyBimorphicGdvHandle.InvokeF64WithObject(_polyBimorphicLines, BitConverter.DoubleToInt64Bits(TaxRate));

            var biProf = _polyBimorphicGdvCompiled.GetTypeProfile(0);
            nint tokVip = ClrObjectLayout.GetExactTypeToken<VipLine>().RawToken;
            nint tokEnt = ClrObjectLayout.GetExactTypeToken<EnterpriseLine>().RawToken;
            bool hasBothBimorphicTokens =
                (biProf.PrimaryToken == tokVip && biProf.SecondaryToken == tokEnt)
                || (biProf.PrimaryToken == tokEnt && biProf.SecondaryToken == tokVip);
            if (_polyBimorphicGdvCompiled.Function.CurrentOptimizationLevel != OptimizationLevel.O2
                || biProf.State != TypeProfileState.Bimorphic
                || !hasBothBimorphicTokens)
            {
                throw new InvalidOperationException($"Expected Tier-1 O2 Bimorphic VipLine/EnterpriseLine IC, got opt={_polyBimorphicGdvCompiled.Function.CurrentOptimizationLevel}, state={biProf.State}.");
            }

            _polyMixGdvCompiled = s_polyScanLambda.Compile(tieredOpts);
            _polyMixGdvHandle = _polyMixGdvCompiled.CreateHandle();
            for (int w = 0; w < 8; w++)
                _ = _polyMixGdvHandle.InvokeF64WithObject(_polyMixLines, BitConverter.DoubleToInt64Bits(TaxRate));

            var mixProf = _polyMixGdvCompiled.GetTypeProfile(0);
            if (_polyMixGdvCompiled.Function.CurrentOptimizationLevel != OptimizationLevel.O2
                || mixProf.State != TypeProfileState.Megamorphic)
            {
                throw new InvalidOperationException($"Expected Tier-1 O2 Megamorphic IC on mixed lines, got opt={_polyMixGdvCompiled.Function.CurrentOptimizationLevel}, state={mixProf.State}.");
            }
        }

        // 4d. Phase 4: GC write-barrier reference field mutation, covariant reference-array swap, and embedded struct-in-class
        {
            var envArr = JitExpression.Parameter<BenchOrderEnvelope[]>("envelopes");
            var custArg = JitExpression.Parameter<BenchCustomer>("customer");
            var fi = JitExpression.Variable<int>("i");
            var flen = JitExpression.Variable<int>("len");
            var curEnv = JitExpression.Variable<BenchOrderEnvelope>("env");
            var refFieldDelegateExpr = JitExpression.Func<BenchOrderEnvelope[], BenchCustomer, int>(
                JitExpression.Block(
                    [flen, curEnv],
                    JitExpression.Assign(flen, JitExpression.Invoke((BenchOrderEnvelope[] a) => a.Length, envArr)),
                    JitExpression.For(
                        fi, 0, JitExpression.LessThan(fi, flen), JitExpression.PreIncrementAssign(fi),
                        JitExpression.Block(
                            JitExpression.Assign(curEnv, JitExpression.Invoke((BenchOrderEnvelope[] a, int k) => a[k], envArr, fi)),
                            JitExpression.Invoke((BenchOrderEnvelope e, BenchCustomer c) => e.Customer = c, curEnv, custArg)),
                        fuelPerIteration: 0),
                    flen),
                envArr, custArg, "ref_field_mutate_delegate");
            _refFieldMutateDelegateCompiled = refFieldDelegateExpr.Compile(_o2CompileOptions);
            _refFieldMutateCompiled = s_refFieldMutateLambda.Compile(_o2CompileOptions);
            _refFieldMutateHandle = _refFieldMutateCompiled.CreateHandle();

            var swapArr = JitExpression.Parameter<BenchOrderLineClass[]>("lines");
            var slo = JitExpression.Variable<int>("lo");
            var shi = JitExpression.Variable<int>("hi");
            var stmp = JitExpression.Variable<BenchOrderLineClass>("tmp");
            var swapDelegateExpr = JitExpression.Func<BenchOrderLineClass[], int>(
                JitExpression.Block(
                    [slo, shi, stmp],
                    JitExpression.Assign(slo, 0),
                    JitExpression.Assign(shi, JitExpression.Invoke((BenchOrderLineClass[] a) => a.Length, swapArr) - 1),
                    JitExpression.While(
                        JitExpression.LessThan(slo, shi),
                        JitExpression.Block(
                            JitExpression.Assign(stmp, JitExpression.Invoke((BenchOrderLineClass[] a, int k) => a[k], swapArr, slo)),
                            JitExpression.Invoke((BenchOrderLineClass[] a, int k, BenchOrderLineClass v) => a[k] = v, swapArr, slo, JitExpression.Invoke((BenchOrderLineClass[] a, int k) => a[k], swapArr, shi)),
                            JitExpression.Invoke((BenchOrderLineClass[] a, int k, BenchOrderLineClass v) => a[k] = v, swapArr, shi, stmp),
                            JitExpression.PreIncrementAssign(slo),
                            JitExpression.PreDecrementAssign(shi)),
                        fuelPerIteration: 0),
                    JitExpression.Invoke((BenchOrderLineClass[] a) => a.Length, swapArr)),
                swapArr, "ref_array_swap_delegate");
            _refArraySwapDelegateCompiled = swapDelegateExpr.Compile(_o2CompileOptions);
            _refArraySwapCompiled = s_refArraySwapLambda.Compile(_o2CompileOptions);
            _refArraySwapHandle = _refArraySwapCompiled.CreateHandle();

            var wArr = JitExpression.Parameter<BenchWidget[]>("widgets");
            var wi = JitExpression.Variable<int>("i");
            var wlen = JitExpression.Variable<int>("len");
            var wcur = JitExpression.Variable<BenchWidget>("w");
            var wsum = JitExpression.Variable<double>("sum");
            var widgetDelegateExpr = JitExpression.Func<BenchWidget[], double>(
                JitExpression.Block(
                    [wlen, wcur, wsum],
                    JitExpression.Assign(wlen, JitExpression.Invoke((BenchWidget[] a) => a.Length, wArr)),
                    JitExpression.For(
                        wi, 0, JitExpression.LessThan(wi, wlen), JitExpression.PreIncrementAssign(wi),
                        JitExpression.Block(
                            JitExpression.Assign(wcur, JitExpression.Invoke((BenchWidget[] a, int k) => a[k], wArr, wi)),
                            JitExpression.Invoke((BenchWidget w) => w.Bounds.Revision++, wcur),
                            JitExpression.AddAssign(wsum, JitExpression.Invoke((BenchWidget w) => w.Bounds.Width * w.Bounds.Height * w.Bounds.Scale, wcur))),
                        fuelPerIteration: 0),
                    wsum),
                wArr, "embedded_struct_delegate");
            _embeddedStructDelegateCompiled = widgetDelegateExpr.Compile(_o2CompileOptions);
            _embeddedStructCompiled = s_embeddedStructInClassLambda.Compile(_o2CompileOptions);
            _embeddedStructHandle = _embeddedStructCompiled.CreateHandle();

            _refFieldClearNullCompiled = s_refFieldClearNullLambda.Compile(_o2CompileOptions);
            _refFieldClearNullHandle = _refFieldClearNullCompiled.CreateHandle();

            _covIfaceSwapCompiled = s_covariantInterfaceArraySwapLambda.Compile(_o2CompileOptions);
            _covIfaceSwapHandle = _covIfaceSwapCompiled.CreateHandle();

            _covObjStoreCompiled = s_covariantObjectArrayStoreLambda.Compile(_o2CompileOptions);
            _covObjStoreHandle = _covObjStoreCompiled.CreateHandle();

            _embeddedStructTransformCompiled = s_embeddedStructTransformLambda.Compile(_o2CompileOptions);
            _embeddedStructTransformHandle = _embeddedStructTransformCompiled.CreateHandle();
        }

        // 5. Pure scalar physical promotion (Vec2 -> Direct-F64 ABI + columnar SIMD InvokeBatch)
        _promotedVec2Compiled = s_promotedVec2Lambda.Compile(_o2CompileOptions);
        _promotedVec2Handle = _promotedVec2Compiled.CreateHandle();
        // Warm lazy SIMD batch kernel in Setup so steady-state batch throughput is measured cleanly
        _promotedVec2Handle.InvokeBatch(_batchX, _batchY, _batchOut);
        if (!_promotedVec2Handle.HasSimdBatchKernel)
            throw new InvalidOperationException("Expected physically-promoted Vec2 expression to compile a native SIMD batch kernel at O2.");

        // Verify strict parity against C# direct baselines before timing
        double expectedSingle = SingleStruct_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("SingleStruct_UsingStruct", SingleStruct_MicroJit_UsingStruct(), expectedSingle, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("SingleStruct_DelegateCallback", SingleStruct_MicroJit_DelegateCallback(), expectedSingle, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("SingleClass_CSharp_Direct", SingleClass_CSharp_Direct(), expectedSingle, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("SingleClass_ClassFields", SingleClass_MicroJit_ClassFields(), expectedSingle, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("SingleClass_ClassFields_Delegate", SingleClass_MicroJit_ClassFields_Delegate(), expectedSingle, 1e-9);

        double expectedIndexed = IndexedStruct_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("IndexedStruct_UsingStructElement", IndexedStruct_MicroJit_UsingStructElement(), expectedIndexed, 1e-9);

        double expectedScan = StructSpanScan_1024_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("StructSpanScan_ForEachStruct", StructSpanScan_1024_MicroJit_ForEachStruct(), expectedScan, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("StructSpanScan_DelegateCallbacks", StructSpanScan_1024_MicroJit_DelegateCallbacks(), expectedScan, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("ClassArrayScan_CSharp_Direct", ClassArrayScan_1024_CSharp_Direct(), expectedScan, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("ClassArrayScan_ForEachArray", ClassArrayScan_1024_MicroJit_ForEachArray(), expectedScan, 1e-9);

        double expectedNested = NestedClassAndStringScan_1024_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("NestedClassAndStringScan_ObjPtr", NestedClassAndStringScan_1024_MicroJit_ObjPtr(), expectedNested, 1e-9);

        double expectedPolyMono = PolymorphicScan_1024_CSharp_MonoHit();
        BenchmarkWorkloads.VerifyParityF64Close("PolymorphicScan_DelegateCallback", PolymorphicScan_1024_MicroJit_DelegateCallback(), expectedPolyMono, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("PolymorphicScan_GdvMonoIc", PolymorphicScan_1024_MicroJit_GdvMonoIc(), expectedPolyMono, 1e-9);

        double expectedPolyBi = PolymorphicScan_1024_CSharp_BimorphicHit();
        BenchmarkWorkloads.VerifyParityF64Close("PolymorphicScan_GdvBimorphicIc", PolymorphicScan_1024_MicroJit_GdvBimorphicIc(), expectedPolyBi, 1e-9);

        double expectedPolyMix = PolymorphicScan_1024_CSharp_PolyMix();
        BenchmarkWorkloads.VerifyParityF64Close("PolymorphicScan_GdvPolyMix", PolymorphicScan_1024_MicroJit_GdvPolyMix(), expectedPolyMix, 1e-9);

        // Phase 4 parity checks
        BenchmarkWorkloads.VerifyParityI64("RefFieldMutate_CSharp", RefFieldMutate_1024_CSharp_Direct(), SpanLength);
        BenchmarkWorkloads.VerifyParityI64("RefFieldMutate_Delegate", RefFieldMutate_1024_MicroJit_DelegateCallback(), SpanLength);
        BenchmarkWorkloads.VerifyParityI64("RefFieldMutate_ObjStoreObj", RefFieldMutate_1024_MicroJit_ObjStoreObj(), SpanLength);
        for (int i = 0; i < SpanLength; i++)
        {
            if (!ReferenceEquals(_refFieldWork[i].Customer, _replacementCustomer))
                throw new InvalidOperationException($"RefFieldMutate parity failure at index {i}.");
        }

        BenchmarkWorkloads.VerifyParityI64("RefFieldClearNull_CSharp", RefFieldClearNull_1024_CSharp_Direct(), SpanLength);
        for (int i = 0; i < SpanLength; i++)
        {
            if (_refFieldClearWork[i].Customer is not null)
                throw new InvalidOperationException($"RefFieldClearNull_CSharp parity failure at index {i}.");
            _refFieldClearWork[i].Customer = _envelopes[i].Customer;
        }
        BenchmarkWorkloads.VerifyParityI64("RefFieldClearNull_ObjStoreNull", RefFieldClearNull_1024_MicroJit_ObjStoreNull(), SpanLength);
        for (int i = 0; i < SpanLength; i++)
        {
            if (_refFieldClearWork[i].Customer is not null)
                throw new InvalidOperationException($"RefFieldClearNull_ObjStoreNull parity failure at index {i}.");
            _refFieldClearWork[i].Customer = _envelopes[i].Customer;
        }

        var firstBefore = _refArraySwapWork[0];
        var lastBefore = _refArraySwapWork[^1];
        BenchmarkWorkloads.VerifyParityI64("RefArraySwap_CSharp", RefArraySwap_1024_CSharp_Direct(), SpanLength);
        if (!ReferenceEquals(_refArraySwapWork[0], lastBefore) || !ReferenceEquals(_refArraySwapWork[^1], firstBefore))
            throw new InvalidOperationException("RefArraySwap_CSharp did not reverse array.");
        BenchmarkWorkloads.VerifyParityI64("RefArraySwap_WindowStoreObj", RefArraySwap_1024_MicroJit_WindowStoreObj(), SpanLength);
        if (!ReferenceEquals(_refArraySwapWork[0], firstBefore) || !ReferenceEquals(_refArraySwapWork[^1], lastBefore))
            throw new InvalidOperationException("RefArraySwap_WindowStoreObj did not reverse array back.");
        BenchmarkWorkloads.VerifyParityI64("RefArraySwap_Delegate", RefArraySwap_1024_MicroJit_DelegateCallback(), SpanLength);
        BenchmarkWorkloads.VerifyParityI64("RefArraySwap_Restore", RefArraySwap_1024_MicroJit_WindowStoreObj(), SpanLength);

        var firstIface = _covIfaceSwapWork[0];
        var lastIface = _covIfaceSwapWork[^1];
        BenchmarkWorkloads.VerifyParityI64("CovariantInterfaceArraySwap_CSharp", CovariantInterfaceArraySwap_1024_CSharp_Direct(), SpanLength);
        if (!ReferenceEquals(_covIfaceSwapWork[0], lastIface) || !ReferenceEquals(_covIfaceSwapWork[^1], firstIface))
            throw new InvalidOperationException("CovariantInterfaceArraySwap_CSharp did not reverse array.");
        BenchmarkWorkloads.VerifyParityI64("CovariantInterfaceArraySwap_WindowStoreObj", CovariantInterfaceArraySwap_1024_MicroJit_WindowStoreObj(), SpanLength);
        if (!ReferenceEquals(_covIfaceSwapWork[0], firstIface) || !ReferenceEquals(_covIfaceSwapWork[^1], lastIface))
            throw new InvalidOperationException("CovariantInterfaceArraySwap_WindowStoreObj did not reverse array back.");

        BenchmarkWorkloads.VerifyParityI64("CovariantObjectArrayStore_CSharp", CovariantObjectArrayStore_1024_CSharp_Direct(), SpanLength);
        for (int i = 0; i < SpanLength; i++)
        {
            if (!ReferenceEquals(_covObjArrayWork[i], _replacementCustomer))
                throw new InvalidOperationException($"CovariantObjectArrayStore_CSharp parity failure at index {i}.");
            _covObjArrayWork[i] = _envelopes[i].Customer;
        }
        BenchmarkWorkloads.VerifyParityI64("CovariantObjectArrayStore_WindowStoreObj", CovariantObjectArrayStore_1024_MicroJit_WindowStoreObj(), SpanLength);
        for (int i = 0; i < SpanLength; i++)
        {
            if (!ReferenceEquals(_covObjArrayWork[i], _replacementCustomer))
                throw new InvalidOperationException($"CovariantObjectArrayStore_WindowStoreObj parity failure at index {i}.");
        }

        double expectedWidget = EmbeddedStructInClass_1024_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("EmbeddedStructInClass_Delegate", EmbeddedStructInClass_1024_MicroJit_DelegateCallback(), expectedWidget, 1e-9);
        BenchmarkWorkloads.VerifyParityF64Close("EmbeddedStructInClass_ClassStruct", EmbeddedStructInClass_1024_MicroJit_ClassStruct(), expectedWidget, 1e-9);

        var expectedCanvasTargets = new BenchBounds[SpanLength];
        double expectedCanvasSum = EmbeddedStructTransform_1024_CSharp_Direct();
        for (int i = 0; i < SpanLength; i++)
        {
            expectedCanvasTargets[i] = _canvasNodes[i].Frame.Target;
            _canvasNodes[i].Frame.Target = default;
        }
        double gotCanvasSum = EmbeddedStructTransform_1024_MicroJit_StoreStruct();
        BenchmarkWorkloads.VerifyParityF64Close("EmbeddedStructTransform_StoreStruct", gotCanvasSum, expectedCanvasSum, 1e-9);
        for (int i = 0; i < SpanLength; i++)
        {
            ref readonly var exp = ref expectedCanvasTargets[i];
            ref readonly var got = ref _canvasNodes[i].Frame.Target;
            BenchmarkWorkloads.VerifyParityF64Close($"EmbeddedStructTransform[{i}].Width", got.Width, exp.Width, 1e-12);
            BenchmarkWorkloads.VerifyParityF64Close($"EmbeddedStructTransform[{i}].Height", got.Height, exp.Height, 1e-12);
            BenchmarkWorkloads.VerifyParityF64Close($"EmbeddedStructTransform[{i}].Scale", got.Scale, exp.Scale, 1e-12);
            BenchmarkWorkloads.VerifyParityI64($"EmbeddedStructTransform[{i}].Revision", got.Revision, exp.Revision);
        }

        var expectedTransform = new BenchOrderSummary[SpanLength];
        int expTransCount = StructSpanTransform_1024_CSharp_Direct();
        Array.Copy(_transformOut, expectedTransform, SpanLength);
        Array.Clear(_transformOut);
        int gotTransCount = StructSpanTransform_1024_MicroJit_StoreStruct();
        BenchmarkWorkloads.VerifyParityI64("StructSpanTransform.Count", gotTransCount, expTransCount);
        for (int i = 0; i < SpanLength; i++)
        {
            BenchmarkWorkloads.VerifyParityF64Close($"StructSpanTransform[{i}].NetTotal", _transformOut[i].NetTotal, expectedTransform[i].NetTotal, 1e-9);
            BenchmarkWorkloads.VerifyParityI64($"StructSpanTransform[{i}].Quantity", _transformOut[i].Quantity, expectedTransform[i].Quantity);
            if (_transformOut[i].WasTaxed != expectedTransform[i].WasTaxed || _transformOut[i].Tier != expectedTransform[i].Tier)
                throw new InvalidOperationException($"StructSpanTransform[{i}] flag/tier mismatch.");
        }

        double expectedVec = PromotedVec2_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("PromotedVec2_StructVariable", PromotedVec2_MicroJit_StructVariable(), expectedVec, 1e-9);

        double expectedBatchLast = PromotedVec2Batch_4096_CSharp_Direct();
        BenchmarkWorkloads.VerifyParityF64Close("PromotedVec2Batch_InvokeBatch", PromotedVec2Batch_4096_MicroJit_InvokeBatch(), expectedBatchLast, 1e-9);

        // Promote setup-allocated arrays and objects deterministically to Gen2 so write-barrier
        // benchmarks (RefFieldMutate, RefArraySwap, Covariant*) observe identical GC generation
        // state across process launches instead of depending on incidental setup GC triggers.
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _singleStructHandle.Dispose();
        _singleStructCompiled.Dispose();
        _indexedStructCompiled.Dispose();
        _singleClassCallbackCompiled.Dispose();
        _singleClassDirectCompiled.Dispose();
        _spanScanHandle.Dispose();
        _spanScanCompiled.Dispose();
        _spanCallbackCompiled.Dispose();
        _classArrayScanHandle.Dispose();
        _classArrayScanCompiled.Dispose();
        _spanMutateHandle.Dispose();
        _spanMutateCompiled.Dispose();
        _spanTransformHandle.Dispose();
        _spanTransformCompiled.Dispose();
        _classArrayMutateHandle.Dispose();
        _classArrayMutateCompiled.Dispose();
        _nestedClassStringScanHandle.Dispose();
        _nestedClassStringScanCompiled.Dispose();
        _polyDelegateCompiled.Dispose();
        _polyMonoGdvHandle.Dispose();
        _polyMonoGdvCompiled.Dispose();
        _polyBimorphicGdvHandle.Dispose();
        _polyBimorphicGdvCompiled.Dispose();
        _polyMixGdvHandle.Dispose();
        _polyMixGdvCompiled.Dispose();
        _refFieldMutateDelegateCompiled.Dispose();
        _refFieldMutateHandle.Dispose();
        _refFieldMutateCompiled.Dispose();
        _refFieldClearNullHandle.Dispose();
        _refFieldClearNullCompiled.Dispose();
        _refArraySwapDelegateCompiled.Dispose();
        _refArraySwapHandle.Dispose();
        _refArraySwapCompiled.Dispose();
        _covIfaceSwapHandle.Dispose();
        _covIfaceSwapCompiled.Dispose();
        _covObjStoreHandle.Dispose();
        _covObjStoreCompiled.Dispose();
        _embeddedStructDelegateCompiled.Dispose();
        _embeddedStructHandle.Dispose();
        _embeddedStructCompiled.Dispose();
        _embeddedStructTransformHandle.Dispose();
        _embeddedStructTransformCompiled.Dispose();
        _promotedVec2Handle.Dispose();
        _promotedVec2Compiled.Dispose();
    }

    // -------------------------------------------------------------------------
    // 1. Single-struct & single-class pricing (1,024 calls/invoke)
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
    [BenchmarkCategory("pr", "pr-runtime")]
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
    [BenchmarkCategory("pr", "pr-runtime")]
    public double SingleStruct_MicroJit_DelegateCallback()
    {
        var fn = _singleClassCallbackCompiled.Delegate;
        double sum = 0.0;
        var lines = _classLines;
        for (int i = 0; i < SingleOps; i++)
            sum += fn(lines[i], TaxRate);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = SingleOps)]
    public double SingleClass_CSharp_Direct()
    {
        double sum = 0.0;
        var lines = _classLines;
        for (int i = 0; i < SingleOps; i++)
            sum += PriceSingleClassDirect(lines[i], TaxRate);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double PriceSingleClassDirect(BenchOrderLineClass line, double taxRate)
    {
        double net = line.UnitPrice * line.Quantity * (1.0 - (double)line.Discount);
        return line.IsTaxable ? net * (1.0 + taxRate) : net;
    }

    [Benchmark(OperationsPerInvoke = SingleOps)]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double SingleClass_MicroJit_ClassFields()
    {
        using var session = _singleClassDirectCompiled.CreateSession();
        long taxBits = BitConverter.DoubleToInt64Bits(TaxRate);
        double sum = 0.0;
        var lines = _classLines;
        for (int i = 0; i < SingleOps; i++)
            sum += session.InvokeF64WithObject(lines[i], taxBits);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = SingleOps)]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double SingleClass_MicroJit_ClassFields_Delegate()
    {
        var fn = _singleClassDirectCompiled.Delegate;
        double sum = 0.0;
        var lines = _classLines;
        for (int i = 0; i < SingleOps; i++)
            sum += fn(lines[i], TaxRate);
        return sum;
    }

    // -------------------------------------------------------------------------
    // 2. Dynamic-index struct element lookup (UsingStructElement<T>, 1,024 calls/invoke)
    // -------------------------------------------------------------------------

    [Benchmark(OperationsPerInvoke = SingleOps)]
    public double IndexedStruct_CSharp_Direct()
    {
        double sum = 0.0;
        ReadOnlySpan<BenchOrderLine> span = _lines;
        var indices = _lookupIndices;
        for (int i = 0; i < SingleOps; i++)
            sum += PriceIndexedDirect(span, indices[i], TaxRate);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double PriceIndexedDirect(ReadOnlySpan<BenchOrderLine> span, int index, double taxRate)
    {
        ref readonly var line = ref span[index];
        double net = line.UnitPrice * line.Quantity * (1.0 - (double)line.Discount);
        return line.IsTaxable ? net * (1.0 + taxRate) : net;
    }

    [Benchmark(OperationsPerInvoke = SingleOps)]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double IndexedStruct_MicroJit_UsingStructElement()
    {
        using var session = _indexedStructCompiled.CreateSession();
        long taxBits = BitConverter.DoubleToInt64Bits(TaxRate);
        double sum = 0.0;
        ReadOnlySpan<BenchOrderLine> span = _lines;
        var indices = _lookupIndices;
        for (int i = 0; i < SingleOps; i++)
            sum += session.InvokeF64WithReadOnlySpan(span, indices[i], taxBits);
        return sum;
    }

    // -------------------------------------------------------------------------
    // 3. 1,024-struct span & 1,024-class array aggregation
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
    [BenchmarkCategory("pr", "pr-runtime")]
    public double StructSpanScan_1024_MicroJit_ForEachStruct()
        => _spanScanHandle.InvokeF64WithReadOnlySpan<BenchOrderLine>(_lines, BitConverter.DoubleToInt64Bits(TaxRate));

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double StructSpanScan_1024_MicroJit_DelegateCallbacks()
        => _spanCallbackCompiled.Delegate(_classLines, TaxRate);

    [Benchmark]
    public double ClassArrayScan_1024_CSharp_Direct()
    {
        var lines = _classLines;
        BenchAccumulator acc = default;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            double net = line.UnitPrice * line.Quantity * (1.0 - (double)line.Discount);
            if (line.IsTaxable)
                net *= (1.0 + TaxRate);
            acc.TotalNet += net;
            acc.TotalQty += line.Quantity;
        }
        return acc.TotalNet + acc.TotalQty * 0.01;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double ClassArrayScan_1024_MicroJit_ForEachArray()
        => _classArrayScanHandle.InvokeF64WithObject(_classLines, BitConverter.DoubleToInt64Bits(TaxRate));

    // -------------------------------------------------------------------------
    // 4. 1,024-struct & 1,024-class in-place mutation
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
    [BenchmarkCategory("pr", "pr-runtime")]
    public int StructSpanMutate_1024_MicroJit_ForEachStruct()
        => (int)_spanMutateHandle.InvokeWithSpan<BenchOrderLine>(_mutateWork);

    [Benchmark]
    public int ClassArrayMutate_1024_CSharp_Direct()
    {
        var lines = _classMutateWork;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Tier > 1)
                line.UnitPrice *= 1.0001;
            line.Quantity++;
        }
        return lines.Length;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public int ClassArrayMutate_1024_MicroJit_ForEachArray()
        => _classArrayMutateHandle.InvokeI32WithObject(_classMutateWork);

    // -------------------------------------------------------------------------
    // 5. 1,024-struct two-buffer transform (ForEachStruct + NewStruct + StoreStruct)
    // -------------------------------------------------------------------------

    [Benchmark]
    public int StructSpanTransform_1024_CSharp_Direct()
    {
        ReadOnlySpan<BenchOrderLine> src = _lines;
        Span<BenchOrderSummary> dst = _transformOut;
        for (int i = 0; i < src.Length; i++)
        {
            ref readonly var line = ref src[i];
            double net = line.UnitPrice * line.Quantity * (1.0 - (double)line.Discount);
            if (line.IsTaxable)
                net *= (1.0 + TaxRate);
            dst[i] = new BenchOrderSummary
            {
                NetTotal = net,
                Quantity = line.Quantity,
                WasTaxed = line.IsTaxable,
                Tier = line.Tier,
            };
        }
        return src.Length;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public int StructSpanTransform_1024_MicroJit_StoreStruct()
        => (int)_spanTransformHandle.InvokeWithReadAndWriteSpans<BenchOrderLine, BenchOrderSummary>(
            _lines, _transformOut, BitConverter.DoubleToInt64Bits(TaxRate));

    // -------------------------------------------------------------------------
    // 5b. Nested class graph + string scan (1,024 envelopes)
    // -------------------------------------------------------------------------

    [Benchmark]
    public double NestedClassAndStringScan_1024_CSharp_Direct()
    {
        var envs = _envelopes;
        double totalScore = 0.0;
        int charAcc = 0;
        for (int i = 0; i < envs.Length; i++)
        {
            var env = envs[i];
            var cust = env.Customer;
            string name = cust.Name;
            for (int c = 0; c < name.Length; c++)
                charAcc += name[c];
            totalScore += env.Line.UnitPrice + (cust.LoyaltyTier + name.Length);
        }
        return totalScore + charAcc * 0.001;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double NestedClassAndStringScan_1024_MicroJit_ObjPtr()
        => _nestedClassStringScanHandle.InvokeF64WithObject(_envelopes);

    // -------------------------------------------------------------------------
    // 6. Pure scalar Vec2 physical promotion -> Direct-F64 ABI (1,024 calls/invoke)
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
    [BenchmarkCategory("pr", "pr-runtime")]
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

    // -------------------------------------------------------------------------
    // 7. Physical promotion -> Columnar SIMD InvokeBatch (4,096 elements)
    // -------------------------------------------------------------------------

    [Benchmark]
    public double PromotedVec2Batch_4096_CSharp_Direct()
    {
        ReadOnlySpan<double> xs = _batchX;
        ReadOnlySpan<double> ys = _batchY;
        Span<double> dst = _batchOut;
        for (int i = 0; i < dst.Length; i++)
        {
            var v = new BenchVec2 { X = xs[i] * 1.5 + 0.25, Y = ys[i] * 0.75 + 1.0 };
            dst[i] = Math.Sqrt(v.X * v.X + v.Y * v.Y);
        }
        return dst[^1];
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double PromotedVec2Batch_4096_MicroJit_InvokeBatch()
    {
        _promotedVec2Handle.InvokeBatch(_batchX, _batchY, _batchOut);
        return _batchOut[^1];
    }

    // -------------------------------------------------------------------------
    // 8. Phase 3: Polymorphic interface dispatch (1,024 IPricedLine[], 6 variants)
    //    VipLine is registered LAST (6th) and hoisted FIRST by Tier-1 Monomorphic IC.
    // -------------------------------------------------------------------------

    [Benchmark]
    public double PolymorphicScan_1024_CSharp_MonoHit()
    {
        var lines = _polyMonoLines;
        double total = 0.0;
        for (int i = 0; i < lines.Length; i++)
            total += lines[i].ComputeNet(TaxRate);
        return total;
    }

    [Benchmark]
    public double PolymorphicScan_1024_MicroJit_DelegateCallback()
        => _polyDelegateCompiled.Delegate(_polyMonoLines, TaxRate);

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double PolymorphicScan_1024_MicroJit_GdvMonoIc()
        => _polyMonoGdvHandle.InvokeF64WithObject(_polyMonoLines, BitConverter.DoubleToInt64Bits(TaxRate));

    [Benchmark]
    public double PolymorphicScan_1024_CSharp_BimorphicHit()
    {
        var lines = _polyBimorphicLines;
        double total = 0.0;
        for (int i = 0; i < lines.Length; i++)
            total += lines[i].ComputeNet(TaxRate);
        return total;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double PolymorphicScan_1024_MicroJit_GdvBimorphicIc()
        => _polyBimorphicGdvHandle.InvokeF64WithObject(_polyBimorphicLines, BitConverter.DoubleToInt64Bits(TaxRate));

    [Benchmark]
    public double PolymorphicScan_1024_CSharp_PolyMix()
    {
        var lines = _polyMixLines;
        double total = 0.0;
        for (int i = 0; i < lines.Length; i++)
            total += lines[i].ComputeNet(TaxRate);
        return total;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double PolymorphicScan_1024_MicroJit_GdvPolyMix()
        => _polyMixGdvHandle.InvokeF64WithObject(_polyMixLines, BitConverter.DoubleToInt64Bits(TaxRate));

    // -------------------------------------------------------------------------
    // 8b. Phase 4: GC write-barrier reference field mutation, covariant reference-array
    //     in-place swap, and zero-copy embedded struct-in-class access (1,024 elements)
    // -------------------------------------------------------------------------

    [Benchmark]
    public int RefFieldMutate_1024_CSharp_Direct()
    {
        var envs = _refFieldWork;
        var cust = _replacementCustomer;
        for (int i = 0; i < envs.Length; i++)
            envs[i].Customer = cust;
        return envs.Length;
    }

    [Benchmark]
    public int RefFieldMutate_1024_MicroJit_DelegateCallback()
        => _refFieldMutateDelegateCompiled.Delegate(_refFieldWork, _replacementCustomer);

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public int RefFieldMutate_1024_MicroJit_ObjStoreObj()
        => _refFieldMutateHandle.InvokeI32WithObjects(_refFieldWork, _replacementCustomer);

    [Benchmark]
    public int RefFieldClearNull_1024_CSharp_Direct()
    {
        var envs = _refFieldClearWork;
        for (int i = 0; i < envs.Length; i++)
            envs[i].Customer = null!;
        return envs.Length;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public int RefFieldClearNull_1024_MicroJit_ObjStoreNull()
        => _refFieldClearNullHandle.InvokeI32WithObject(_refFieldClearWork);

    [Benchmark]
    public int RefArraySwap_1024_CSharp_Direct()
    {
        var arr = _refArraySwapWork;
        int lo = 0;
        int hi = arr.Length - 1;
        while (lo < hi)
        {
            var tmp = arr[lo];
            arr[lo] = arr[hi];
            arr[hi] = tmp;
            lo++;
            hi--;
        }
        return arr.Length;
    }

    [Benchmark]
    public int RefArraySwap_1024_MicroJit_DelegateCallback()
        => _refArraySwapDelegateCompiled.Delegate(_refArraySwapWork);

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public int RefArraySwap_1024_MicroJit_WindowStoreObj()
        => _refArraySwapHandle.InvokeI32WithObject(_refArraySwapWork);

    [Benchmark]
    public int CovariantInterfaceArraySwap_1024_CSharp_Direct()
    {
        var arr = _covIfaceSwapWork;
        int lo = 0;
        int hi = arr.Length - 1;
        while (lo < hi)
        {
            var tmp = arr[lo];
            arr[lo] = arr[hi];
            arr[hi] = tmp;
            lo++;
            hi--;
        }
        return arr.Length;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public int CovariantInterfaceArraySwap_1024_MicroJit_WindowStoreObj()
        => _covIfaceSwapHandle.InvokeI32WithObject(_covIfaceSwapWork);

    [Benchmark]
    public int CovariantObjectArrayStore_1024_CSharp_Direct()
    {
        var arr = _covObjArrayWork;
        var val = _replacementCustomer;
        for (int i = 0; i < arr.Length; i++)
            arr[i] = val;
        return arr.Length;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public int CovariantObjectArrayStore_1024_MicroJit_WindowStoreObj()
        => _covObjStoreHandle.InvokeI32WithObjects(_covObjArrayWork, _replacementCustomer);

    [Benchmark]
    public double EmbeddedStructInClass_1024_CSharp_Direct()
    {
        var widgets = _widgets;
        double total = 0.0;
        for (int i = 0; i < widgets.Length; i++)
        {
            ref var b = ref widgets[i].Bounds;
            b.Revision++;
            total += b.Width * b.Height * b.Scale;
        }
        return total;
    }

    [Benchmark]
    public double EmbeddedStructInClass_1024_MicroJit_DelegateCallback()
        => _embeddedStructDelegateCompiled.Delegate(_widgets);

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double EmbeddedStructInClass_1024_MicroJit_ClassStruct()
        => _embeddedStructHandle.InvokeF64WithObject(_widgets);

    [Benchmark]
    public double EmbeddedStructTransform_1024_CSharp_Direct()
    {
        var nodes = _canvasNodes;
        double total = 0.0;
        for (int i = 0; i < nodes.Length; i++)
        {
            var b = nodes[i].Frame.Source;
            b.Width *= b.Scale;
            b.Height *= b.Scale;
            b.Revision++;
            nodes[i].Frame.Target = b;
            total += b.Width + b.Height;
        }
        return total;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-runtime")]
    public double EmbeddedStructTransform_1024_MicroJit_StoreStruct()
        => _embeddedStructTransformHandle.InvokeF64WithObject(_canvasNodes);

    // -------------------------------------------------------------------------
    // 9. Expression-tree lowering + O2 compile latency/alloc (Phases 1-4)
    // -------------------------------------------------------------------------

    [GlobalSetup(Targets = [
        nameof(Compile_StructOrderScan_O2),
        nameof(Compile_PolymorphicOrderScan_O2),
        nameof(Compile_RefFieldMutate_O2),
        nameof(Compile_RefArraySwap_O2),
        nameof(Compile_EmbeddedStructInClass_O2),
    ])]
    public void SetupCompileBenchmarks()
    {
        Setup();
        BenchmarkPresets.WarmupTier1(() =>
        {
            using var c1 = s_spanScanLambda.Compile(_o2CompileOptions);
            using var c2 = s_polyScanLambda.Compile(_o2CompileOptions);
            using var c3 = s_refFieldMutateLambda.Compile(_o2CompileOptions);
            using var c4 = s_refArraySwapLambda.Compile(_o2CompileOptions);
            using var c5 = s_embeddedStructInClassLambda.Compile(_o2CompileOptions);
        }, callsPerWave: 35, waves: 3);
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen", "compile", "codegen")]
    public int Compile_StructOrderScan_O2()
    {
        using var compiled = s_spanScanLambda.Compile(_o2CompileOptions);
        return compiled.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen", "compile", "codegen")]
    public int Compile_PolymorphicOrderScan_O2()
    {
        using var compiled = s_polyScanLambda.Compile(_o2CompileOptions);
        return compiled.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen", "compile", "codegen")]
    public int Compile_RefFieldMutate_O2()
    {
        using var compiled = s_refFieldMutateLambda.Compile(_o2CompileOptions);
        return compiled.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen", "compile", "codegen")]
    public int Compile_RefArraySwap_O2()
    {
        using var compiled = s_refArraySwapLambda.Compile(_o2CompileOptions);
        return compiled.MachineCodeBytes;
    }

    [Benchmark]
    [BenchmarkCategory("pr", "pr-codegen", "compile", "codegen")]
    public int Compile_EmbeddedStructInClass_O2()
    {
        using var compiled = s_embeddedStructInClassLambda.Compile(_o2CompileOptions);
        return compiled.MachineCodeBytes;
    }
}
