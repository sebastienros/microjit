using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class StructAccessorsTests
{
    public static IEnumerable<object[]> AllBackends()
    {
        yield return [JitBackendKind.Interpreter];
        if (JitCompiler.IsNativeJitSupported)
            yield return [JitBackendKind.NativeJit];
    }

    public static IEnumerable<object[]> AllBackendsAndLevels()
    {
        OptimizationLevel[] levels =
        [
            OptimizationLevel.O0,
            OptimizationLevel.O1,
            OptimizationLevel.O2,
            OptimizationLevel.O3,
            OptimizationLevel.Os,
            OptimizationLevel.Oz,
        ];

        foreach (var level in levels)
        {
            yield return [JitBackendKind.Interpreter, level];
            if (JitCompiler.IsNativeJitSupported)
                yield return [JitBackendKind.NativeJit, level];
        }
    }

    // =========================================================================
    // Test Struct Definitions
    // =========================================================================

    private enum StatusByte : byte { Pending = 1, Approved = 200, Rejected = 255 }
    private enum DeltaSByte : sbyte { Negative = -42, Zero = 0, Positive = 42 }
    private enum CodeShort : short { Min = -30000, Mid = 1234 }
    private enum FlagsUShort : ushort { None = 0, High = 60000 }
    private enum CategoryInt : int { Alpha = -100, Beta = 500 }
    private enum MaskLong : long { Low = 1L, High = 1L << 40 }

    private struct AllPrimitivesStruct
    {
        public bool Flag;
        public byte U8;
        public sbyte I8;
        public ushort U16;
        public short I16;
        public char Ch;
        public int I32;
        public uint U32;
        public long I64;
        public ulong U64;
        public float F32;
        public double F64;
        public StatusByte Status;
        public DeltaSByte Delta;
        public CodeShort Code;
        public FlagsUShort Flags;
        public CategoryInt Category;
        public MaskLong Mask;
    }

    [StructLayout(LayoutKind.Auto)]
    private struct AutoLayoutRecord
    {
        public byte Tag;
        public double Amount;
        public bool Active;
        public short Weight;
        public long Id;
    }

    private readonly struct ReadOnlyPoint
    {
        public readonly double X;
        public readonly double Y;
        public readonly int Id;

        public ReadOnlyPoint(double x, double y, int id)
        {
            X = x;
            Y = y;
            Id = id;
        }
    }

    private struct InnerCoords
    {
        public double Lat;
        public double Lon;
    }

    private struct OuterSensor
    {
        public int SensorId;
        public InnerCoords Position;
        public float Temperature;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct FloatIntUnion
    {
        [FieldOffset(0)] public int IntBits;
        [FieldOffset(0)] public float FloatVal;
        [FieldOffset(4)] public int Tag;
    }

    // 24-byte non-power-of-2 struct (stride 24)
    [StructLayout(LayoutKind.Sequential)]
    private struct OrderLine24
    {
        public double UnitPrice;
        public int Quantity;
        public float Discount;
        public bool IsTaxable;
        public byte Tier;
        public short Category;
        public int Flags;
    }

    private struct OrderSummary
    {
        public double NetTotal;
        public int Quantity;
        public bool WasTaxed;
    }

    private struct Vec2
    {
        public double X;
        public double Y;
    }

    private struct NarrowCounters
    {
        public byte U8;
        public sbyte I8;
        public ushort U16;
        public short I16;
        public bool Flag;
    }

    private struct ByteStruct
    {
        public byte Value;
    }

    private static int s_staticFieldForForgeryTest;

    // Cached JitField descriptors (zero-reflection, NativeAOT-safe)
    private static readonly JitField<AllPrimitivesStruct, bool> FFlag = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Flag, nameof(AllPrimitivesStruct.Flag));
    private static readonly JitField<AllPrimitivesStruct, byte> FU8 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.U8, nameof(AllPrimitivesStruct.U8));
    private static readonly JitField<AllPrimitivesStruct, sbyte> FI8 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.I8, nameof(AllPrimitivesStruct.I8));
    private static readonly JitField<AllPrimitivesStruct, ushort> FU16 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.U16, nameof(AllPrimitivesStruct.U16));
    private static readonly JitField<AllPrimitivesStruct, short> FI16 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.I16, nameof(AllPrimitivesStruct.I16));
    private static readonly JitField<AllPrimitivesStruct, char> FCh = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Ch, nameof(AllPrimitivesStruct.Ch));
    private static readonly JitField<AllPrimitivesStruct, int> FI32 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.I32, nameof(AllPrimitivesStruct.I32));
    private static readonly JitField<AllPrimitivesStruct, uint> FU32 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.U32, nameof(AllPrimitivesStruct.U32));
    private static readonly JitField<AllPrimitivesStruct, long> FI64 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.I64, nameof(AllPrimitivesStruct.I64));
    private static readonly JitField<AllPrimitivesStruct, ulong> FU64 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.U64, nameof(AllPrimitivesStruct.U64));
    private static readonly JitField<AllPrimitivesStruct, float> FF32 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.F32, nameof(AllPrimitivesStruct.F32));
    private static readonly JitField<AllPrimitivesStruct, double> FF64 = JitField.Struct((ref AllPrimitivesStruct s) => ref s.F64, nameof(AllPrimitivesStruct.F64));
    private static readonly JitField<AllPrimitivesStruct, StatusByte> FStatus = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Status, nameof(AllPrimitivesStruct.Status));
    private static readonly JitField<AllPrimitivesStruct, DeltaSByte> FDelta = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Delta, nameof(AllPrimitivesStruct.Delta));
    private static readonly JitField<AllPrimitivesStruct, CodeShort> FCode = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Code, nameof(AllPrimitivesStruct.Code));
    private static readonly JitField<AllPrimitivesStruct, FlagsUShort> FFlags = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Flags, nameof(AllPrimitivesStruct.Flags));
    private static readonly JitField<AllPrimitivesStruct, CategoryInt> FCategory = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Category, nameof(AllPrimitivesStruct.Category));
    private static readonly JitField<AllPrimitivesStruct, MaskLong> FMask = JitField.Struct((ref AllPrimitivesStruct s) => ref s.Mask, nameof(AllPrimitivesStruct.Mask));

    private static readonly JitField<AutoLayoutRecord, byte> AutoTag = JitField.Struct((ref AutoLayoutRecord r) => ref r.Tag, "Tag");
    private static readonly JitField<AutoLayoutRecord, double> AutoAmount = JitField.Struct((ref AutoLayoutRecord r) => ref r.Amount, "Amount");
    private static readonly JitField<AutoLayoutRecord, bool> AutoActive = JitField.Struct((ref AutoLayoutRecord r) => ref r.Active, "Active");
    private static readonly JitField<AutoLayoutRecord, short> AutoWeight = JitField.Struct((ref AutoLayoutRecord r) => ref r.Weight, "Weight");
    private static readonly JitField<AutoLayoutRecord, long> AutoId = JitField.Struct((ref AutoLayoutRecord r) => ref r.Id, "Id");

    private static readonly JitField<ReadOnlyPoint, double> RoPtX = JitField.ReadOnlyStruct((in ReadOnlyPoint p) => ref p.X, "X");
    private static readonly JitField<ReadOnlyPoint, double> RoPtY = JitField.ReadOnlyStruct((in ReadOnlyPoint p) => ref p.Y, "Y");
    private static readonly JitField<ReadOnlyPoint, int> RoPtId = JitField.ReadOnlyStruct((in ReadOnlyPoint p) => ref p.Id, "Id");

    private static readonly JitField<OuterSensor, int> SensorIdF = JitField.Struct((ref OuterSensor s) => ref s.SensorId, "SensorId");
    private static readonly JitField<OuterSensor, double> SensorLatF = JitField.Struct((ref OuterSensor s) => ref s.Position.Lat, "Position.Lat");
    private static readonly JitField<OuterSensor, double> SensorLonF = JitField.Struct((ref OuterSensor s) => ref s.Position.Lon, "Position.Lon");
    private static readonly JitField<OuterSensor, float> SensorTempF = JitField.Struct((ref OuterSensor s) => ref s.Temperature, "Temperature");

    private static readonly JitField<FloatIntUnion, int> UnionIntBits = JitField.Struct((ref FloatIntUnion u) => ref u.IntBits, "IntBits");
    private static readonly JitField<FloatIntUnion, float> UnionFloatVal = JitField.Struct((ref FloatIntUnion u) => ref u.FloatVal, "FloatVal");
    private static readonly JitField<FloatIntUnion, int> UnionTag = JitField.Struct((ref FloatIntUnion u) => ref u.Tag, "Tag");

    private static readonly JitField<OrderLine24, double> LinePrice = JitField.Struct((ref OrderLine24 l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<OrderLine24, int> LineQty = JitField.Struct((ref OrderLine24 l) => ref l.Quantity, "Quantity");
    private static readonly JitField<OrderLine24, float> LineDiscount = JitField.Struct((ref OrderLine24 l) => ref l.Discount, "Discount");
    private static readonly JitField<OrderLine24, bool> LineTaxable = JitField.Struct((ref OrderLine24 l) => ref l.IsTaxable, "IsTaxable");
    private static readonly JitField<OrderLine24, byte> LineTier = JitField.Struct((ref OrderLine24 l) => ref l.Tier, "Tier");
    private static readonly JitField<OrderLine24, short> LineCategory = JitField.Struct((ref OrderLine24 l) => ref l.Category, "Category");
    private static readonly JitField<OrderLine24, int> LineFlags = JitField.Struct((ref OrderLine24 l) => ref l.Flags, "Flags");

    private static readonly JitField<OrderSummary, double> SumNet = JitField.Struct((ref OrderSummary s) => ref s.NetTotal, "NetTotal");
    private static readonly JitField<OrderSummary, int> SumQty = JitField.Struct((ref OrderSummary s) => ref s.Quantity, "Quantity");
    private static readonly JitField<OrderSummary, bool> SumTaxed = JitField.Struct((ref OrderSummary s) => ref s.WasTaxed, "WasTaxed");
    private static readonly JitStructLayout<OrderSummary> SummaryLayout = new(SumNet, SumQty, SumTaxed);

    private static readonly JitField<Vec2, double> Vec2X = JitField.Struct((ref Vec2 v) => ref v.X, "X");
    private static readonly JitField<Vec2, double> Vec2Y = JitField.Struct((ref Vec2 v) => ref v.Y, "Y");
    private static readonly JitStructLayout<Vec2> Vec2Layout = new(Vec2X, Vec2Y);

    private static readonly JitField<NarrowCounters, byte> NarrowU8 = JitField.Struct((ref NarrowCounters n) => ref n.U8, "U8");
    private static readonly JitField<NarrowCounters, sbyte> NarrowI8 = JitField.Struct((ref NarrowCounters n) => ref n.I8, "I8");
    private static readonly JitField<NarrowCounters, ushort> NarrowU16 = JitField.Struct((ref NarrowCounters n) => ref n.U16, "U16");
    private static readonly JitField<NarrowCounters, short> NarrowI16 = JitField.Struct((ref NarrowCounters n) => ref n.I16, "I16");
    private static readonly JitField<NarrowCounters, bool> NarrowFlag = JitField.Struct((ref NarrowCounters n) => ref n.Flag, "Flag");

    private static readonly JitField<ByteStruct, byte> ByteVal = JitField.Struct((ref ByteStruct b) => ref b.Value, "Value");

    // =========================================================================
    // 1. Field Storage Kinds, Sign/Zero-Extension & Layout Variants
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void AllPrimitivesAndEnums_LoadSignZeroExtensionAndStoreRoundTrip(JitBackendKind backend)
    {
        var buf = new BufferId(0);

        // Read all 18 fields, combine into a deterministic double checksum, and mutate fields in-place
        var body = JitExpression.UsingStruct<AllPrimitivesStruct>(buf, writable: true, s =>
        {
            var flagTerm = JitExpression.Condition(JitExpression.Field(s, FFlag), 1000.0, 0.0);
            var intTerms =
                JitExpression.Convert(JitExpression.Field(s, FU8), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FI8), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FU16), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FI16), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FCh), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FI32), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FU32), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FI64), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FU64), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FF32), JitType.Double)
                + JitExpression.Field(s, FF64)
                + JitExpression.Convert(JitExpression.Field(s, FStatus), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FDelta), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FCode), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FFlags), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FCategory), JitType.Double)
                + JitExpression.Convert(JitExpression.Field(s, FMask), JitType.Double);

            var sumVar = JitExpression.Variable<double>("sum");
            return JitExpression.Block(
                [sumVar],
                JitExpression.Assign(sumVar, flagTerm + intTerms),
                // Mutate narrow & wide fields (testing truncation and sign wrap)
                JitExpression.Assign(JitExpression.Field(s, FFlag), JitExpression.Not(JitExpression.Field(s, FFlag))),
                JitExpression.AddAssign(JitExpression.Field(s, FU8), 10),         // 250 + 10 -> 4
                JitExpression.SubtractAssign(JitExpression.Field(s, FI8), 10),    // -120 - 10 -> +126
                JitExpression.AddAssign(JitExpression.Field(s, FU16), 10000),     // 60000 + 10000 -> 4464
                JitExpression.SubtractAssign(JitExpression.Field(s, FI16), 5000), // -30000 - 5000 -> +30536
                JitExpression.AddAssign(JitExpression.Field(s, FCh), 1),          // '€' (8364) + 1 -> 8365
                JitExpression.Assign(JitExpression.Field(s, FF32), JitExpression.Convert(JitExpression.Constant(-3.25), JitType.Single)),
                JitExpression.MultiplyAssign(JitExpression.Field(s, FF64), 2.0),
                JitExpression.Assign(JitExpression.Field(s, FStatus), (int)StatusByte.Approved),
                JitExpression.Assign(JitExpression.Field(s, FDelta), (int)DeltaSByte.Positive),
                sumVar);
        });

        using var compiled = JitExpression.Lambda("all_prims", body).Compile(new JitCompileOptions { Backend = backend });

        var item = new AllPrimitivesStruct
        {
            Flag = true,
            U8 = 250,
            I8 = -120,
            U16 = 60000,
            I16 = -30000,
            Ch = '€', // 8364
            I32 = -123456,
            U32 = 42,
            I64 = -9_000_000_000L,
            U64 = 123_456_789L,
            F32 = 1.5f,
            F64 = 2.75,
            Status = StatusByte.Rejected, // 255 (unsigned)
            Delta = DeltaSByte.Negative,  // -42 (signed)
            Code = CodeShort.Min,         // -30000 (signed)
            Flags = FlagsUShort.High,     // 60000 (unsigned)
            Category = CategoryInt.Alpha, // -100
            Mask = MaskLong.High,         // 1L << 40
        };

        // Also test non-canonical bool byte (0x7F) normalization on load
        MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref item, 1))[FFlag.ByteOffset] = 0x7F;

        double expected =
            1000.0
            + (double)250 + (-120) + 60000 + (-30000) + 8364
            + (-123456) + 42 + (-9_000_000_000L) + 123_456_789L
            + 1.5 + 2.75
            + 255 + (-42) + (-30000) + 60000 + (-100) + (double)(1L << 40);

        double actual = compiled.InvokeDoubleWithStruct(ref item);
        BackendTestData.AssertDoubleBitsEqual(expected, actual);

        Assert.False(item.Flag);
        Assert.Equal((byte)0, MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref item, 1))[FFlag.ByteOffset]);
        Assert.Equal((byte)4, item.U8);
        Assert.Equal((sbyte)126, item.I8);
        Assert.Equal((ushort)4464, item.U16);
        Assert.Equal((short)30536, item.I16);
        Assert.Equal((char)('€' + 1), item.Ch);
        Assert.Equal(-3.25f, item.F32);
        Assert.Equal(5.5, item.F64);
        Assert.Equal(StatusByte.Approved, item.Status);
        Assert.Equal(DeltaSByte.Positive, item.Delta);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void AutoLayout_ReadOnlyStruct_NestedStruct_And_ExplicitUnionOnWindow(JitBackendKind backend)
    {
        var buf = new BufferId(0);

        // 1. LayoutKind.Auto (runtime may reorder fields arbitrarily)
        var autoLambda = JitExpression.Lambda(
            "auto_layout",
            JitExpression.UsingStruct<AutoLayoutRecord>(buf, writable: true, r =>
                JitExpression.Block(
                    JitExpression.AddAssign(JitExpression.Field(r, AutoAmount), JitExpression.Convert(JitExpression.Field(r, AutoWeight), JitType.Double)),
                    JitExpression.Condition(
                        JitExpression.Field(r, AutoActive),
                        JitExpression.Field(r, AutoAmount) + JitExpression.Convert(JitExpression.Field(r, AutoTag), JitType.Double) + JitExpression.Convert(JitExpression.Field(r, AutoId), JitType.Double),
                        -1.0))));

        using (var compiled = autoLambda.Compile(new JitCompileOptions { Backend = backend }))
        {
            var rec = new AutoLayoutRecord { Tag = 7, Amount = 10.5, Active = true, Weight = -3, Id = 1000L };
            double res = compiled.InvokeDoubleWithStruct(ref rec);
            Assert.Equal(7.5, rec.Amount, precision: 12);
            Assert.Equal(1014.5, res, precision: 12);
        }

        // 2. readonly struct with JitField.ReadOnlyStruct
        var roLambda = JitExpression.Lambda(
            "ro_point",
            JitExpression.UsingStruct<ReadOnlyPoint>(buf, writable: false, p =>
                JitExpression.Sqrt(
                    JitExpression.Field(p, RoPtX) * JitExpression.Field(p, RoPtX)
                    + JitExpression.Field(p, RoPtY) * JitExpression.Field(p, RoPtY))
                + JitExpression.Convert(JitExpression.Field(p, RoPtId), JitType.Double)));

        using (var compiled = roLambda.Compile(new JitCompileOptions { Backend = backend }))
        {
            var pt = new ReadOnlyPoint(3.0, 4.0, 10);
            Assert.Equal(15.0, compiled.InvokeDoubleWithReadOnlyStruct(in pt), precision: 12);
        }

        // 3. Nested unmanaged struct fields (OuterSensor.Position.Lat / .Lon)
        var nestedLambda = JitExpression.Lambda(
            "nested_sensor",
            JitExpression.UsingStruct<OuterSensor>(buf, writable: true, s =>
                JitExpression.Block(
                    JitExpression.AddAssign(JitExpression.Field(s, SensorLatF), 1.5),
                    JitExpression.Field(s, SensorLatF) + JitExpression.Field(s, SensorLonF)
                    + JitExpression.Convert(JitExpression.Field(s, SensorTempF), JitType.Double)
                    + JitExpression.Convert(JitExpression.Field(s, SensorIdF), JitType.Double))));

        using (var compiled = nestedLambda.Compile(new JitCompileOptions { Backend = backend }))
        {
            var sensor = new OuterSensor { SensorId = 5, Position = new InnerCoords { Lat = 10.0, Lon = -2.5 }, Temperature = 20.5f };
            double res = compiled.InvokeDoubleWithStruct(ref sensor);
            Assert.Equal(11.5, sensor.Position.Lat, precision: 12);
            Assert.Equal(11.5 - 2.5 + 20.5 + 5.0, res, precision: 12);
        }

        // 4. Overlapping [FieldOffset] explicit union WORKS on buffer windows (reinterprets memory bits!)
        var unionLambda = JitExpression.Lambda(
            "union_window",
            JitExpression.UsingStruct<FloatIntUnion>(buf, writable: true, u =>
                JitExpression.Block(
                    JitExpression.Assign(JitExpression.Field(u, UnionIntBits), BitConverter.SingleToInt32Bits(3.5f)),
                    JitExpression.Assign(JitExpression.Field(u, UnionTag), 99),
                    JitExpression.Convert(JitExpression.Field(u, UnionFloatVal), JitType.Double))));

        using (var compiled = unionLambda.Compile(new JitCompileOptions { Backend = backend }))
        {
            var u = default(FloatIntUnion);
            double res = compiled.InvokeDoubleWithStruct(ref u);
            Assert.Equal(3.5, res, precision: 12);
            Assert.Equal(3.5f, u.FloatVal);
            Assert.Equal(99, u.Tag);
        }
    }

    // =========================================================================
    // 2. UsingStructElement, StructCount, StructLoad/Store & ForEachStruct
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void StructCount_UsingStructElement_And_StructLoadStore_WithNonPow2AndByteStrides(JitBackendKind backend)
    {
        var buf = new BufferId(0);
        var idx = JitExpression.Parameter<int>("idx");

        // StructCount for non-pow2 (24B), pow2 (16B Vec2), and 1B (ByteStruct)
        using var count24 = JitExpression.Lambda("count24", JitExpression.StructCount<OrderLine24>(buf))
            .Compile(new JitCompileOptions { Backend = backend });
        using var count16 = JitExpression.Lambda("count16", JitExpression.StructCount<Vec2>(buf))
            .Compile(new JitCompileOptions { Backend = backend });
        using var count1 = JitExpression.Lambda("count1", JitExpression.StructCount<ByteStruct>(buf))
            .Compile(new JitCompileOptions { Backend = backend });

        // Test trailing unaligned bytes (e.g., 24*3 + 17 = 89 bytes -> 3 elements)
        Assert.Equal(3, count24.InvokeInt32((ReadOnlySpan<byte>)new byte[Unsafe.SizeOf<OrderLine24>() * 3 + 17]));
        Assert.Equal(0, count24.InvokeInt32((ReadOnlySpan<byte>)new byte[Unsafe.SizeOf<OrderLine24>() - 1]));
        Assert.Equal(5, count16.InvokeInt32((ReadOnlySpan<byte>)new byte[Unsafe.SizeOf<Vec2>() * 5 + 9]));
        Assert.Equal(11, count1.InvokeInt32((ReadOnlySpan<byte>)new byte[11]));

        // Dynamic index UsingStructElement + StructLoad + StructStore
        var elemLambda = JitExpression.Lambda(
            "elem_rw",
            JitExpression.Block(
                JitExpression.StructStore(buf, idx, LineQty, JitExpression.StructLoad(buf, idx, LineQty) + 5),
                JitExpression.UsingStructElement<OrderLine24>(buf, idx, writable: false, e =>
                    JitExpression.Field(e, LinePrice) * JitExpression.Convert(JitExpression.Field(e, LineQty), JitType.Double))),
            idx);

        using var compiled = elemLambda.Compile(new JitCompileOptions { Backend = backend });
        var lines = new OrderLine24[]
        {
            new() { UnitPrice = 10.0, Quantity = 2 },
            new() { UnitPrice = 25.5, Quantity = 4 },
            new() { UnitPrice = 3.0, Quantity = 1 },
        };

        Assert.Equal(25.5 * 9, compiled.InvokeDouble<OrderLine24>(lines.AsSpan(), 1), precision: 12);
        Assert.Equal(9, lines[1].Quantity);

        // Constant non-zero index fast path
        var constIdxLambda = JitExpression.Lambda(
            "const_idx",
            JitExpression.UsingStructElement<OrderLine24>(buf, 2, writable: false, e => JitExpression.Field(e, LinePrice)));
        using var compiledConst = constIdxLambda.Compile(new JitCompileOptions { Backend = backend });
        Assert.Equal(3.0, compiledConst.InvokeDouble<OrderLine24>(lines.AsSpan()), precision: 12);

        // Stride-1 dynamic index
        var byteElem = JitExpression.Lambda(
            "byte_elem",
            JitExpression.UsingStructElement<ByteStruct>(buf, idx, writable: false, e => JitExpression.Field(e, ByteVal)),
            idx);
        using var compiledByte = byteElem.Compile(new JitCompileOptions { Backend = backend });
        var bytes = new ByteStruct[] { new() { Value = 10 }, new() { Value = 42 }, new() { Value = 99 } };
        Assert.Equal(42, compiledByte.InvokeInt32<ByteStruct>(bytes, 1));
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void ForEachStruct_ReadOnlyScan_IndexedScan_InPlaceMutation_BreakContinue_And_TwoBufferTransform(JitBackendKind backend)
    {
        var inBuf = new BufferId(0);
        var outBuf = new BufferId(1);

        // 1. Read-only scan with promoted accumulator, Break with value, and Continue
        var breakLbl = JitExpression.Label(JitType.Double, "done");
        var contLbl = JitExpression.Label(JitType.Void, "next");
        var total = JitExpression.Variable<double>("total");

        var scanBody = JitExpression.Block(
            [total],
            JitExpression.ForEachStruct<OrderLine24>(
                inBuf,
                writable: false,
                (index, elem) => JitExpression.Block(
                    // Skip tier 0 via Continue
                    JitExpression.IfThen(
                        JitExpression.Equal(JitExpression.Field(elem, LineTier), 0),
                        JitExpression.Continue(contLbl)),
                    // Early exit via valued Break when Category == 999
                    JitExpression.IfThen(
                        JitExpression.Equal(JitExpression.Field(elem, LineCategory), 999),
                        JitExpression.Break(breakLbl, total + JitExpression.Convert(index, JitType.Double) * 1000.0)),
                    JitExpression.AddAssign(
                        total,
                        JitExpression.Field(elem, LinePrice)
                        * JitExpression.Convert(JitExpression.Field(elem, LineQty), JitType.Double)
                        * (1.0 - JitExpression.Convert(JitExpression.Field(elem, LineDiscount), JitType.Double))
                        * JitExpression.Condition(JitExpression.Field(elem, LineTaxable), 1.1, 1.0))),
                breakLabel: breakLbl,
                continueLabel: contLbl));

        var scanExpr = JitExpression.Lambda("scan_break_cont",
            JitExpression.Block(
                [total],
                JitExpression.Assign(total, scanBody),
                // If loop ran to completion without Break, BreakLabel holds default 0.0 -> check both cases separately
                total));

        // Better: return a result variable or use breakLabel directly for early exit and fallthrough check
        var resBreak = JitExpression.Label(JitType.Int32, "found");
        var findFirstTaxable = JitExpression.Lambda(
            "find_first_taxable",
            JitExpression.Block(
                JitExpression.ForEachStruct<OrderLine24>(
                    inBuf,
                    writable: false,
                    (index, elem) => JitExpression.Block(
                        JitExpression.IfThen(
                            JitExpression.Equal(JitExpression.Field(elem, LineTier), 0),
                            JitExpression.Continue(contLbl)),
                        JitExpression.IfThen(
                            JitExpression.Field(elem, LineTaxable),
                            JitExpression.Break(resBreak, index + 1))),
                    breakLabel: resBreak,
                    continueLabel: contLbl)));

        var items = new OrderLine24[]
        {
            new() { UnitPrice = 10.0, Quantity = 2, Discount = 0.0f, IsTaxable = true, Tier = 0, Category = 1 },  // skipped (Tier 0)
            new() { UnitPrice = 20.0, Quantity = 3, Discount = 0.1f, IsTaxable = false, Tier = 1, Category = 1 }, // not taxable
            new() { UnitPrice = 50.0, Quantity = 1, Discount = 0.2f, IsTaxable = true, Tier = 2, Category = 1 },  // match at index 2 -> returns 3
            new() { UnitPrice = 99.0, Quantity = 9, Discount = 0.0f, IsTaxable = true, Tier = 2, Category = 999 },
        };

        using (var compiledFind = findFirstTaxable.Compile(new JitCompileOptions { Backend = backend }))
        {
            Assert.Equal(3, compiledFind.InvokeInt32<OrderLine24>(items));
            // Empty span returns default 0
            Assert.Equal(0, compiledFind.InvokeInt32<OrderLine24>(ReadOnlySpan<OrderLine24>.Empty));
            // Trailing incomplete bytes (< sizeof(OrderLine24)) are safely ignored
            Assert.Equal(0, compiledFind.InvokeInt32((ReadOnlySpan<byte>)new byte[Unsafe.SizeOf<OrderLine24>() - 1]));
        }

        // 2. In-place mutation testing all compound assignments and pre/post inc/dec on window fields
        var mutateLambda = JitExpression.Lambda(
            "mutate_lines",
            JitExpression.Block(
                JitExpression.ForEachStruct<OrderLine24>(inBuf, writable: true, e =>
                    JitExpression.Block(
                        JitExpression.PreIncrementAssign(JitExpression.Field(e, LineQty)),
                        JitExpression.AddAssign(JitExpression.Field(e, LineFlags), JitExpression.PostIncrementAssign(JitExpression.Field(e, LineQty))),
                        JitExpression.OrAssign(JitExpression.Field(e, LineFlags), 0x100),
                        JitExpression.AndAssign(JitExpression.Field(e, LineFlags), 0x1FF),
                        JitExpression.ExclusiveOrAssign(JitExpression.Field(e, LineFlags), 0x01),
                        JitExpression.LeftShiftAssign(JitExpression.Field(e, LineCategory), 1),
                        JitExpression.RightShiftAssign(JitExpression.Field(e, LineCategory), 1),
                        JitExpression.ModuloAssign(JitExpression.Field(e, LineTier), 3),
                        JitExpression.MultiplyAssign(JitExpression.Field(e, LinePrice), 1.5),
                        JitExpression.DivideAssign(JitExpression.Field(e, LinePrice), 3.0),
                        JitExpression.PreDecrementAssign(JitExpression.Field(e, LineQty)),
                        JitExpression.SubtractAssign(JitExpression.Field(e, LineFlags), JitExpression.PostDecrementAssign(JitExpression.Field(e, LineQty))))),
                JitExpression.StructCount<OrderLine24>(inBuf)));

        var mutableItems = new OrderLine24[]
        {
            new() { UnitPrice = 12.0, Quantity = 5, Tier = 7, Category = 42, Flags = 10 },
            new() { UnitPrice = 30.0, Quantity = 10, Tier = 5, Category = -12, Flags = 4 },
        };

        using (var compiledMut = mutateLambda.Compile(new JitCompileOptions { Backend = backend }))
        {
            int processed = compiledMut.InvokeInt32<OrderLine24>(mutableItems.AsSpan());
            Assert.Equal(2, processed);

            // Trace item 0:
            // qty: 5 -> ++qty (6) -> post++ returns 6, qty=7 -> flags=10+6=16 -> |0x100=272 -> &0x1FF=272 -> ^1=273
            // qty: --qty (6) -> post-- returns 6, qty=5 -> flags=273-6=267
            // price: 12 * 1.5 / 3.0 = 6.0; tier: 7 % 3 = 1; cat: (42 << 1) >> 1 = 42
            Assert.Equal(5, mutableItems[0].Quantity);
            Assert.Equal(267, mutableItems[0].Flags);
            Assert.Equal(6.0, mutableItems[0].UnitPrice, precision: 12);
            Assert.Equal((byte)1, mutableItems[0].Tier);
            Assert.Equal((short)42, mutableItems[0].Category);

            // Trace item 1:
            // qty: 10 -> 11 -> post++ returns 11, qty=12 -> flags=4+11=15 -> |0x100=271 -> &0x1FF=271 -> ^1=270
            // qty: 11 -> post-- returns 11, qty=10 -> flags=270-11=259
            Assert.Equal(10, mutableItems[1].Quantity);
            Assert.Equal(259, mutableItems[1].Flags);
            Assert.Equal(15.0, mutableItems[1].UnitPrice, precision: 12);
            Assert.Equal((byte)2, mutableItems[1].Tier);
            Assert.Equal((short)-12, mutableItems[1].Category);
        }

        // 3. Two-buffer transform: ReadOnlySpan<OrderLine24> -> Span<OrderSummary> using StoreStruct
        var written = JitExpression.Variable<int>("written");
        var tmpSummary = JitExpression.StructVariable<OrderSummary>("tmp");
        var transformLambda = JitExpression.Lambda(
            "transform_orders",
            JitExpression.Block(
                [written, tmpSummary],
                JitExpression.ForEachStruct<OrderLine24>(inBuf, writable: false, (idx, src) =>
                    JitExpression.Block(
                        JitExpression.Assign(tmpSummary, JitExpression.NewStruct<OrderSummary>(
                            (SumNet, JitExpression.Field(src, LinePrice) * JitExpression.Convert(JitExpression.Field(src, LineQty), JitType.Double)),
                            (SumQty, JitExpression.Field(src, LineQty)),
                            (SumTaxed, JitExpression.Field(src, LineTaxable)))),
                        JitExpression.IfThen(
                            JitExpression.Field(tmpSummary, SumTaxed),
                            JitExpression.MultiplyAssign(JitExpression.Field(tmpSummary, SumNet), 1.08)),
                        JitExpression.UsingStructElement<OrderSummary>(outBuf, idx, writable: true, dst =>
                            JitExpression.Condition(
                                JitExpression.Equal(idx % 2, 0),
                                // Even indices: StoreStruct from promoted local + layout
                                JitExpression.Block(JitExpression.StoreStruct(dst, tmpSummary, SummaryLayout), JitExpression.Constant(0)),
                                // Odd indices: StoreStruct directly from NewStruct
                                JitExpression.Block(
                                    JitExpression.StoreStruct(dst, JitExpression.NewStruct<OrderSummary>(
                                        (SumNet, JitExpression.Field(tmpSummary, SumNet)),
                                        (SumQty, JitExpression.Field(tmpSummary, SumQty)),
                                        (SumTaxed, JitExpression.Field(tmpSummary, SumTaxed)))),
                                    JitExpression.Constant(0)))),
                        JitExpression.PreIncrementAssign(written))),
                written));

        using (var compiledTransform = transformLambda.Compile(new JitCompileOptions { Backend = backend }))
        {
            var output = new OrderSummary[items.Length];
            int count = compiledTransform.InvokeInt32<OrderLine24, OrderSummary>(items, output);
            Assert.Equal(items.Length, count);

            for (int i = 0; i < items.Length; i++)
            {
                double expectedNet = items[i].UnitPrice * items[i].Quantity * (items[i].IsTaxable ? 1.08 : 1.0);
                Assert.Equal(expectedNet, output[i].NetTotal, precision: 12);
                Assert.Equal(items[i].Quantity, output[i].Quantity);
                Assert.Equal(items[i].IsTaxable, output[i].WasTaxed);
            }

            // Also verify ExecutionHandle & CompiledFunction overloads
            using var handle = compiledTransform.CreateHandle();
            var output2 = new OrderSummary[items.Length];
            Assert.Equal(items.Length, (int)handle.InvokeWithReadAndWriteSpans<OrderLine24, OrderSummary>(items, output2));
            Assert.Equal(output, output2);
        }
    }

    // =========================================================================
    // 3. RyuJIT-Style Physical Promotion (Scalar Replacement)
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void PhysicalPromotion_PureScalarVec2_EnablesDirectF64AbiAndSimdBatch(JitBackendKind backend)
    {
        var a = JitExpression.Parameter<double>("a");
        var b = JitExpression.Parameter<double>("b");
        var v1 = JitExpression.StructVariable<Vec2>("v1");
        var v2 = JitExpression.StructVariable<Vec2>("v2");

        // Construct v1, mutate fields, copy v2 = v1 (transitive field propagation), compute hypot-like result
        var lambda = JitExpression.Func<double, double, double>(
            JitExpression.Block(
                [v1, v2],
                JitExpression.Assign(v1, JitExpression.NewStruct<Vec2>((Vec2X, a * 2.0), (Vec2Y, b + 1.5))),
                JitExpression.AddAssign(JitExpression.Field(v1, Vec2X), 3.0),
                JitExpression.Assign(v2, v1),
                JitExpression.MultiplyAssign(JitExpression.Field(v2, Vec2Y), 0.5),
                JitExpression.Sqrt(
                    JitExpression.Field(v2, Vec2X) * JitExpression.Field(v2, Vec2X)
                    + JitExpression.Field(v2, Vec2Y) * JitExpression.Field(v2, Vec2Y))),
            a, b);

        using var compiled = lambda.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });

        if (backend == JitBackendKind.NativeJit)
        {
            // Promoted struct locals lower to pure F64 SSA scalars -> eligible for DirectF64 ABI and SIMD batch!
            Assert.True(compiled.UsesDirectF64Abi);
            Assert.True(compiled.CanCompileSimdBatchKernel);
        }

        double Expected(double x, double y)
        {
            double vx = x * 2.0 + 3.0;
            double vy = (y + 1.5) * 0.5;
            return Math.Sqrt(vx * vx + vy * vy);
        }

        Assert.Equal(Expected(4.0, 5.5), compiled.Delegate(4.0, 5.5), precision: 12);
        Assert.Equal(Expected(-1.25, 8.0), compiled.InvokeDouble(-1.25, 8.0), precision: 12);

        // Verify InvokeBatch columnar SIMD parity
        double[] colA = [1.0, 2.5, -3.0, 4.0, 5.5, 6.25, -7.0, 8.0, 9.5];
        double[] colB = [0.5, -1.5, 2.0, 3.5, 4.0, -5.25, 6.0, 7.5, -8.5];
        double[] dst = new double[colA.Length];
        compiled.InvokeBatch(colA, colB, dst);
        for (int i = 0; i < colA.Length; i++)
            Assert.Equal(Expected(colA[i], colB[i]), dst[i], precision: 12);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void PhysicalPromotion_PartialInitZeroing_DeadFieldSideEffects_InlineField_Shadowing_And_WindowCopy(JitBackendKind backend)
    {
        // 1. Partial NewStruct zeroes omitted fields AND evaluates side effects in dead/unread initializers left-to-right
        var sideEffects = JitExpression.Variable<int>("sideEffects");
        var v = JitExpression.StructVariable<Vec2>("v");
        var i = JitExpression.Variable<int>("i");
        var accum = JitExpression.Variable<double>("accum");

        var sideEffectExpr = JitExpression.Func<int, double>(
            JitExpression.Block(
                [sideEffects, v, accum],
                JitExpression.For(
                    i, 0, JitExpression.LessThan(i, 3), JitExpression.PreIncrementAssign(i),
                    JitExpression.Block(
                        // Assign both X and Y first
                        JitExpression.Assign(v, JitExpression.NewStruct<Vec2>((Vec2X, 10.0), (Vec2Y, 20.0))),
                        // Re-assign with ONLY X -> Y must be zeroed back to 0.0!
                        JitExpression.Assign(v, JitExpression.NewStruct<Vec2>((Vec2X, 5.0))),
                        JitExpression.AddAssign(accum, JitExpression.Field(v, Vec2X) + JitExpression.Field(v, Vec2Y)))),
                // Inline r-value projection: Field(NewStruct((Vec2X, sideEffect1), (Vec2Y, sideEffect2)), Vec2X)
                // Both initializers must execute in order even though only Vec2X is projected!
                JitExpression.AddAssign(
                    accum,
                    JitExpression.Field(
                        JitExpression.NewStruct<Vec2>(
                            (Vec2X, JitExpression.Convert(JitExpression.Assign(sideEffects, sideEffects * 10 + 1), JitType.Double)),
                            (Vec2Y, JitExpression.Convert(JitExpression.Assign(sideEffects, sideEffects * 10 + 2), JitType.Double))),
                        Vec2X)),
                // Discarded NewStruct statement still executes initializer side effects
                JitExpression.NewStruct<Vec2>(
                    (Vec2X, JitExpression.Convert(JitExpression.Assign(sideEffects, sideEffects * 10 + 3), JitType.Double))),
                accum + JitExpression.Convert(sideEffects, JitType.Double)),
            JitExpression.Parameter<int>("unused"));

        using (var compiled = sideEffectExpr.Compile(new JitCompileOptions { Backend = backend }))
        {
            // Loop: 3 * (5.0 + 0.0) = 15.0
            // Inline Field: sideEffects 0 -> 1 (Vec2X=1.0), then 1 -> 12 (Vec2Y discarded) => accum = 16.0
            // Discarded NewStruct: sideEffects 12 -> 123
            // Total = 16.0 + 123.0 = 139.0
            Assert.Equal(139.0, compiled.Delegate(0), precision: 12);
        }

        // 2. Lexical shadowing of promoted StructVariable inside nested Block
        var outerSum = JitExpression.Variable<double>("outerSum");
        var shadowLambda = JitExpression.Func<double>(
            JitExpression.Block(
                [v, outerSum],
                JitExpression.Assign(v, JitExpression.NewStruct<Vec2>((Vec2X, 100.0), (Vec2Y, 1.0))),
                // Nested block shadows 'v' (must start zero-initialized, and restore outer 'v' on exit)
                JitExpression.Block(
                    [v],
                    JitExpression.AddAssign(outerSum, JitExpression.Field(v, Vec2X)), // 0.0
                    JitExpression.Assign(JitExpression.Field(v, Vec2X), 7.0),
                    JitExpression.AddAssign(outerSum, JitExpression.Field(v, Vec2X))), // 7.0
                outerSum + JitExpression.Field(v, Vec2X) + JitExpression.Field(v, Vec2Y))); // 7 + 100 + 1 = 108

        using (var compiled = shadowLambda.Compile(new JitCompileOptions { Backend = backend }))
            Assert.Equal(108.0, compiled.Delegate(), precision: 12);

        // 3. Window-to-local copy does NOT mutate memory until StoreStruct
        var buf = new BufferId(0);
        var copyLocal = JitExpression.StructVariable<Vec2>("copyLocal");
        var winCopyLambda = JitExpression.Lambda(
            "win_copy_local",
            JitExpression.UsingStruct<Vec2>(buf, writable: true, w =>
                JitExpression.Block(
                    [copyLocal],
                    JitExpression.Assign(copyLocal, w),
                    JitExpression.AddAssign(JitExpression.Field(copyLocal, Vec2X), 10.0),
                    // Return sum BEFORE writing back, then overwrite w only if Y > 0
                    JitExpression.IfThen(
                        JitExpression.GreaterThan(JitExpression.Field(copyLocal, Vec2Y), 0.0),
                        JitExpression.StoreStruct(w, copyLocal, Vec2Layout)),
                    JitExpression.Field(copyLocal, Vec2X) + JitExpression.Field(copyLocal, Vec2Y))));

        using (var compiled = winCopyLambda.Compile(new JitCompileOptions { Backend = backend }))
        {
            var vNeg = new Vec2 { X = 2.0, Y = -5.0 };
            Assert.Equal(7.0, compiled.InvokeDoubleWithStruct(ref vNeg), precision: 12);
            Assert.Equal(2.0, vNeg.X); // NOT modified because Y <= 0

            var vPos = new Vec2 { X = 2.0, Y = 5.0 };
            Assert.Equal(17.0, compiled.InvokeDoubleWithStruct(ref vPos), precision: 12);
            Assert.Equal(12.0, vPos.X); // Modified via StoreStruct
            Assert.Equal(5.0, vPos.Y);
        }

        // 4. Narrow field wraparound on promoted StructVariable matches memory window semantics
        var nc = JitExpression.StructVariable<NarrowCounters>("nc");
        var narrowLambda = JitExpression.Func<int>(
            JitExpression.Block(
                [nc],
                JitExpression.Assign(nc, JitExpression.NewStruct<NarrowCounters>(
                    (NarrowU8, 255),
                    (NarrowI8, 127),
                    (NarrowU16, 65535),
                    (NarrowI16, -32768),
                    (NarrowFlag, JitExpression.Constant(true)))),
                JitExpression.PreIncrementAssign(JitExpression.Field(nc, NarrowU8)),    // 255 -> 0
                JitExpression.PreIncrementAssign(JitExpression.Field(nc, NarrowI8)),    // 127 -> -128
                JitExpression.AddAssign(JitExpression.Field(nc, NarrowU16), 2),         // 65535 + 2 -> 1
                JitExpression.PreDecrementAssign(JitExpression.Field(nc, NarrowI16)),   // -32768 -> 32767
                JitExpression.ExclusiveOrAssign(JitExpression.Field(nc, NarrowFlag), JitExpression.Constant(true)), // false
                JitExpression.Field(nc, NarrowU8)
                + JitExpression.Field(nc, NarrowI8)
                + JitExpression.Field(nc, NarrowU16)
                + JitExpression.Field(nc, NarrowI16)
                + JitExpression.Condition(JitExpression.Field(nc, NarrowFlag), 1000, 0)));

        using (var compiled = narrowLambda.Compile(new JitCompileOptions { Backend = backend }))
            Assert.Equal(0 + (-128) + 1 + 32767 + 0, compiled.Delegate());
    }

    // =========================================================================
    // 4. Safety Traps & Compile-Time Validation
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void RuntimeTraps_Bounds_Overflow_ReadOnly_And_Fuel(JitBackendKind backend)
    {
        var buf = new BufferId(0);
        var idx = JitExpression.Parameter<int>("idx");

        // 1. Out-of-bounds: buffer too small for UsingStruct<OrderLine24>
        using (var small = JitExpression.Lambda("too_small",
            JitExpression.UsingStruct<OrderLine24>(buf, writable: false, e => JitExpression.Field(e, LineQty)))
            .Compile(new JitCompileOptions { Backend = backend }))
        {
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () =>
                small.InvokeInt32((ReadOnlySpan<byte>)new byte[Unsafe.SizeOf<OrderLine24>() - 1]));
        }

        // 2. Negative index, out-of-range index, AND 32-bit signed-overflow index (0x4000_0000 * 16 == 0 in 32-bit!)
        using (var elemRead = JitExpression.Lambda("elem_oob",
            JitExpression.UsingStructElement<Vec2>(buf, idx, writable: false, e => JitExpression.Field(e, Vec2X)),
            idx).Compile(new JitCompileOptions { Backend = backend }))
        {
            var data = new Vec2[] { new() { X = 1.0, Y = 2.0 }, new() { X = 3.0, Y = 4.0 } };
            Assert.Equal(3.0, elemRead.InvokeDouble<Vec2>(data, 1));
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => elemRead.InvokeDouble<Vec2>(data, -1));
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => elemRead.InvokeDouble<Vec2>(data, 2));
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => elemRead.InvokeDouble<Vec2>(data, 0x1000_0000)); // 0x1000_0000 * 16 overflows 32-bit to 0!
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => elemRead.InvokeDouble<Vec2>(data, int.MaxValue));
        }

        // 3. Constant negative / overflow index trap
        using (var constNeg = JitExpression.Lambda("const_neg",
            JitExpression.UsingStructElement<Vec2>(buf, -1, writable: false, e => JitExpression.Field(e, Vec2X)))
            .Compile(new JitCompileOptions { Backend = backend }))
        {
            var data = new Vec2[] { new() { X = 1.0, Y = 2.0 } };
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => constNeg.InvokeDouble<Vec2>(data));
        }

        // 4. ReadOnlyBuffer trap when writing via UsingStruct / ForEachStruct / StructStore on ReadOnlySpan<T>
        using (var writeSingle = JitExpression.Lambda("write_ro",
            JitExpression.UsingStruct<Vec2>(buf, writable: true, e =>
                JitExpression.Assign(JitExpression.Field(e, Vec2X), 99.0)))
            .Compile(new JitCompileOptions { Backend = backend }))
        {
            var ro = new Vec2 { X = 1.0, Y = 2.0 };
            BackendTestData.AssertTrap(TrapKind.ReadOnlyBuffer, () => writeSingle.InvokeDoubleWithReadOnlyStruct(in ro));
            BackendTestData.AssertTrap(TrapKind.ReadOnlyBuffer, () => writeSingle.InvokeDouble<Vec2>(new[] { ro }));
        }

        using (var writeLoop = JitExpression.Lambda("write_loop_ro",
            JitExpression.ForEachStruct<Vec2>(buf, writable: true, e =>
                JitExpression.Assign(JitExpression.Field(e, Vec2X), 0.0)))
            .Compile(new JitCompileOptions { Backend = backend }))
        {
            var arr = new Vec2[] { new() { X = 1.0, Y = 2.0 } };
            BackendTestData.AssertTrap(TrapKind.ReadOnlyBuffer, () => writeLoop.InvokeInt32<Vec2>(arr));
        }

        // 5. FuelExhausted trap in ForEachStruct
        using (var fuelLoop = JitExpression.Lambda("fuel_loop",
            JitExpression.ForEachStruct<Vec2>(buf, writable: false, e => JitExpression.Field(e, Vec2X), fuelPerIteration: 1))
            .Compile(new JitCompileOptions { Backend = backend }))
        {
            var arr = new Vec2[20];
            BackendTestData.AssertTrap(TrapKind.FuelExhausted, () =>
                fuelLoop.InvokeInt32<Vec2>(arr, options: new ExecutionOptions { Fuel = 5 }));
        }
    }

    [Fact]
    public void CompileTimeValidation_RejectsInvalidDescriptors_ReadOnlyWrites_EscapingStructs_And_OverlappingPromotedUnions()
    {
        // Forged static field ref outside struct bounds
        Assert.Throws<ArgumentException>(() => JitField.Struct((ref Vec2 _) => ref s_staticFieldForForgeryTest));
        Assert.Throws<ArgumentException>(() => JitField.ReadOnlyStruct((in Vec2 _) => ref s_staticFieldForForgeryTest));

        // Unsupported non-scalar field type (nested struct directly instead of leaf primitive)
        Assert.Throws<NotSupportedException>(() => JitField.Struct((ref OuterSensor s) => ref s.Position));

        // Assigning to read-only field descriptor
        var buf = new BufferId(0);
        Assert.Throws<ArgumentException>(() =>
            JitExpression.UsingStruct<ReadOnlyPoint>(buf, writable: true, p =>
                JitExpression.Assign(JitExpression.Field(p, RoPtX), 1.0)));
        Assert.Throws<ArgumentException>(() => JitExpression.StructStore(buf, 0, RoPtX, 1.0));

        // Assigning to temporary r-value NewStruct field
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(
                JitExpression.Field(JitExpression.NewStruct<Vec2>((Vec2X, 1.0)), Vec2X),
                2.0));

        // Default(JitType.Struct) and Label(JitType.Struct) disallowed
        Assert.Throws<ArgumentException>(() => JitExpression.Default(JitType.Struct));
        Assert.Throws<ArgumentException>(() => JitExpression.Label(JitType.Struct, "bad"));

        // Escaping StructVariable / NewStruct from lambda, Block, Condition, or Switch
        var sv = JitExpression.StructVariable<Vec2>("sv");
        Assert.Throws<ArgumentException>(() => JitExpression.Lambda("bad_ret", sv));
        Assert.Throws<ArgumentException>(() => JitExpression.Block([sv], sv));
        Assert.Throws<ArgumentException>(() => JitExpression.Condition(JitExpression.Constant(true), sv, sv));

        // JitStructLayout validation: empty, wrong owner, overlapping fields
        Assert.Throws<ArgumentException>(() => new JitStructLayout<Vec2>());
        Assert.Throws<ArgumentException>(() => new JitStructLayout<Vec2>(LinePrice));
        Assert.Throws<ArgumentException>(() => new JitStructLayout<FloatIntUnion>(UnionIntBits, UnionFloatVal));

        // Overlapping [FieldOffset] union on physically-promoted StructVariable is rejected
        var u = JitExpression.StructVariable<FloatIntUnion>("u");
        var overlappingDirect = JitExpression.Lambda(
            "overlap_promoted",
            JitExpression.Block(
                [u],
                JitExpression.Assign(JitExpression.Field(u, UnionIntBits), 0x3F800000),
                JitExpression.Convert(JitExpression.Field(u, UnionFloatVal), JitType.Double)));
        Assert.Throws<NotSupportedException>(() => overlappingDirect.Compile());

        // Overlapping via NewStruct assignment into StructVariable is also rejected
        var overlappingNewStruct = JitExpression.Lambda(
            "overlap_newstruct",
            JitExpression.Block(
                [u],
                JitExpression.Assign(u, JitExpression.NewStruct<FloatIntUnion>((UnionIntBits, 0x3F800000))),
                JitExpression.Convert(JitExpression.Field(u, UnionFloatVal), JitType.Double)));
        Assert.Throws<NotSupportedException>(() => overlappingNewStruct.Compile());

        // Overlapping via inline Field(NewStruct(...), overlappingField) is also rejected
        var overlappingInline = JitExpression.Lambda(
            "overlap_inline",
            JitExpression.Convert(
                JitExpression.Field(JitExpression.NewStruct<FloatIntUnion>((UnionIntBits, 0x3F800000)), UnionFloatVal),
                JitType.Double));
        Assert.Throws<NotSupportedException>(() => overlappingInline.Compile());
    }

    // =========================================================================
    // 5. All 6 Optimization Presets, WebAssembly Emission & Visitor Rewriting
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackendsAndLevels))]
    public void CrossBackendAndAllSixOptLevels_OrderAggregationParity(JitBackendKind backend, OptimizationLevel level)
    {
        var buf = new BufferId(0);
        var acc = JitExpression.StructVariable<OrderSummary>("acc");
        var taxRate = JitExpression.Parameter<double>("taxRate");

        var expr = JitExpression.Lambda(
            "order_agg",
            JitExpression.Block(
                [acc],
                JitExpression.ForEachStruct<OrderLine24>(buf, writable: false, line =>
                {
                    var lineNet = JitExpression.Variable<double>("lineNet");
                    return JitExpression.Block(
                        [lineNet],
                        JitExpression.Assign(
                            lineNet,
                            JitExpression.Field(line, LinePrice)
                            * JitExpression.Convert(JitExpression.Field(line, LineQty), JitType.Double)
                            * (1.0 - JitExpression.Convert(JitExpression.Field(line, LineDiscount), JitType.Double))),
                        JitExpression.IfThen(
                            JitExpression.Field(line, LineTaxable),
                            JitExpression.Block(
                                JitExpression.MultiplyAssign(lineNet, 1.0 + taxRate),
                                JitExpression.Assign(JitExpression.Field(acc, SumTaxed), JitExpression.Constant(true)))),
                        JitExpression.AddAssign(JitExpression.Field(acc, SumNet), lineNet),
                        JitExpression.AddAssign(JitExpression.Field(acc, SumQty), JitExpression.Field(line, LineQty)));
                }),
                JitExpression.Field(acc, SumNet) + JitExpression.Convert(JitExpression.Field(acc, SumQty), JitType.Double)),
            taxRate);

        var lines = new OrderLine24[64];
        double expectedNet = 0.0;
        int expectedQty = 0;
        const double rate = 0.0825;
        for (int i = 0; i < lines.Length; i++)
        {
            double price = 5.0 + (i % 13) * 2.25;
            int qty = 1 + (i % 7);
            float disc = (i % 4) * 0.05f;
            bool tax = (i % 3) != 0;
            lines[i] = new OrderLine24 { UnitPrice = price, Quantity = qty, Discount = disc, IsTaxable = tax };

            double net = price * qty * (1.0 - (double)disc);
            if (tax) net *= (1.0 + rate);
            expectedNet += net;
            expectedQty += qty;
        }

        using var compiled = expr.Compile(new JitCompileOptions { Backend = backend, Optimization = level });
        double actual = compiled.InvokeDouble<OrderLine24>(lines, BitConverter.DoubleToInt64Bits(rate));
        Assert.Equal(expectedNet + expectedQty, actual, precision: 10);
    }

    [Fact]
    public void WebAssemblyEmission_And_ExpressionVisitorRewrite_AllStructNodes()
    {
        var inBuf = new BufferId(0);
        var outBuf = new BufferId(1);
        var tmp = JitExpression.StructVariable<Vec2>("tmp");

        var expr = JitExpression.Lambda(
            "wasm_and_visitor",
            JitExpression.Block(
                [tmp],
                JitExpression.ForEachStruct<Vec2>(inBuf, writable: false, (idx, elem) =>
                    JitExpression.Block(
                        JitExpression.Assign(tmp, JitExpression.NewStruct<Vec2>(
                            (Vec2X, JitExpression.Field(elem, Vec2X) + JitExpression.Convert(JitExpression.Constant(3), JitType.Double)),
                            (Vec2Y, JitExpression.Field(elem, Vec2Y) * 2.0))),
                        JitExpression.UsingStructElement<Vec2>(outBuf, idx, writable: true, dst =>
                            JitExpression.StoreStruct(dst, tmp, Vec2Layout)))),
                JitExpression.StructCount<Vec2>(inBuf)));

        // 1. Verify valid WebAssembly binary emission
        var ir = expr.ToIrModule();
        byte[] wasm = JitCompiler.EmitWasmModule(ir, OptimizationOptions.O2);
        Assert.True(wasm.Length > 8);
        Assert.Equal((byte)0x00, wasm[0]);
        Assert.Equal((byte)'a', wasm[1]);
        Assert.Equal((byte)'s', wasm[2]);
        Assert.Equal((byte)'m', wasm[3]);

        // 2. Identity visitor returns exact same root reference (zero-allocation Update fast path)
        var identity = new IdentityVisitor();
        Assert.Same(expr, identity.Visit(expr));

        // 3. Rewriting visitor doubles Int32 constant 3 -> 6 inside NewStruct inside ForEachStruct
        var doubler = new DoubleInt32ConstantsVisitor();
        var rewritten = (JitLambdaExpression)doubler.Visit(expr);
        Assert.NotSame(expr, rewritten);

        using var compiled = rewritten.Compile();
        var src = new Vec2[] { new() { X = 10.0, Y = 4.0 } };
        var dst = new Vec2[1];
        Assert.Equal(1, compiled.InvokeInt32<Vec2, Vec2>(src, dst));
        Assert.Equal(16.0, dst[0].X, precision: 12); // 10 + (3 * 2)
        Assert.Equal(8.0, dst[0].Y, precision: 12);
    }

    private sealed class IdentityVisitor : JitExpressionVisitor;

    private sealed class DoubleInt32ConstantsVisitor : JitExpressionVisitor
    {
        protected internal override JitExpression VisitConstant(JitConstantExpression node)
            => node.Type == JitType.Int32 && node.Int32Value == 3 ? JitExpression.Constant(node.Int32Value * 2) : node;
    }
}
