using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class ObjectAccessorsTests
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
    // Test Classes, Inheritance, Records & Structs
    // =========================================================================

    private enum StatusByte : byte { Pending = 1, Approved = 200, Rejected = 255 }
    private enum DeltaSByte : sbyte { Negative = -42, Zero = 0, Positive = 42 }
    private enum CodeShort : short { Min = -30000, Mid = 1234 }
    private enum FlagsUShort : ushort { None = 0, High = 60000 }
    private enum CategoryInt : int { Alpha = -100, Beta = 500 }
    private enum MaskLong : long { Low = 1L, High = 1L << 40 }

    private struct NestedBounds
    {
        public int Width;
        public double Scale;
    }

    private sealed class AllTypesClass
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
        public NestedBounds Bounds;
        public string? Label;
        public AllTypesClass? Next;
    }

    private class BaseEntity
    {
        public int BaseId;
        public string? BaseTag;
    }

    private sealed class DerivedEntity : BaseEntity
    {
        public double DerivedScore;
    }

    private sealed class ReadOnlyAndCtorOnlyClass
    {
        public readonly int Id;
        public readonly double Weight;
        public readonly string Name;

        public ReadOnlyAndCtorOnlyClass(int id, double weight, string name)
        {
            Id = id;
            Weight = weight;
            Name = name;
        }
    }

    private sealed class AutoPropModel
    {
        public string Title { get; set; } = string.Empty;
        public int Count { get; set; }
        public double Factor { get; set; }
    }

    private sealed class OrderLineClass
    {
        public double UnitPrice;
        public int Quantity;
        public float Discount;
        public bool IsTaxable;
        public byte Tier;
        public string Name = string.Empty;
        public OrderLineClass? Next;
    }

    private sealed class CustomerNode
    {
        public string Name = string.Empty;
        public int LoyaltyPoints;
        public OrderLineClass? PrimaryLine;
    }

    private sealed class StressNode
    {
        public int Id;
        public long Accum;
        public string Payload = string.Empty;
        public int[] Weights = [];
        public StressNode? Child;
    }

    private struct StructElement
    {
        public double Price;
        public int Qty;
        public bool Active;
    }

    private interface ITestInterface
    {
        int Value { get; }
    }

    private sealed class TestInterfaceImpl : ITestInterface
    {
        public int Value => 1;
    }

    private static int s_staticFieldForRejection;
    private static readonly OrderLineClass s_externalInstance = new();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Title>k__BackingField")]
    private static extern ref string AutoPropTitleRef(AutoPropModel m);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Count>k__BackingField")]
    private static extern ref int AutoPropCountRef(AutoPropModel m);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Factor>k__BackingField")]
    private static extern ref double AutoPropFactorRef(AutoPropModel m);

    // Cached JitField.Class descriptors
    private static readonly JitField<AllTypesClass, bool> FFlag = JitField.Class((AllTypesClass c) => ref c.Flag, nameof(AllTypesClass.Flag));
    private static readonly JitField<AllTypesClass, byte> FU8 = JitField.Class((AllTypesClass c) => ref c.U8, nameof(AllTypesClass.U8));
    private static readonly JitField<AllTypesClass, sbyte> FI8 = JitField.Class((AllTypesClass c) => ref c.I8, nameof(AllTypesClass.I8));
    private static readonly JitField<AllTypesClass, ushort> FU16 = JitField.Class((AllTypesClass c) => ref c.U16, nameof(AllTypesClass.U16));
    private static readonly JitField<AllTypesClass, short> FI16 = JitField.Class((AllTypesClass c) => ref c.I16, nameof(AllTypesClass.I16));
    private static readonly JitField<AllTypesClass, char> FCh = JitField.Class((AllTypesClass c) => ref c.Ch, nameof(AllTypesClass.Ch));
    private static readonly JitField<AllTypesClass, int> FI32 = JitField.Class((AllTypesClass c) => ref c.I32, nameof(AllTypesClass.I32));
    private static readonly JitField<AllTypesClass, uint> FU32 = JitField.Class((AllTypesClass c) => ref c.U32, nameof(AllTypesClass.U32));
    private static readonly JitField<AllTypesClass, long> FI64 = JitField.Class((AllTypesClass c) => ref c.I64, nameof(AllTypesClass.I64));
    private static readonly JitField<AllTypesClass, ulong> FU64 = JitField.Class((AllTypesClass c) => ref c.U64, nameof(AllTypesClass.U64));
    private static readonly JitField<AllTypesClass, float> FF32 = JitField.Class((AllTypesClass c) => ref c.F32, nameof(AllTypesClass.F32));
    private static readonly JitField<AllTypesClass, double> FF64 = JitField.Class((AllTypesClass c) => ref c.F64, nameof(AllTypesClass.F64));
    private static readonly JitField<AllTypesClass, StatusByte> FStatus = JitField.Class((AllTypesClass c) => ref c.Status, nameof(AllTypesClass.Status));
    private static readonly JitField<AllTypesClass, DeltaSByte> FDelta = JitField.Class((AllTypesClass c) => ref c.Delta, nameof(AllTypesClass.Delta));
    private static readonly JitField<AllTypesClass, CodeShort> FCode = JitField.Class((AllTypesClass c) => ref c.Code, nameof(AllTypesClass.Code));
    private static readonly JitField<AllTypesClass, FlagsUShort> FFlags = JitField.Class((AllTypesClass c) => ref c.Flags, nameof(AllTypesClass.Flags));
    private static readonly JitField<AllTypesClass, CategoryInt> FCategory = JitField.Class((AllTypesClass c) => ref c.Category, nameof(AllTypesClass.Category));
    private static readonly JitField<AllTypesClass, MaskLong> FMask = JitField.Class((AllTypesClass c) => ref c.Mask, nameof(AllTypesClass.Mask));
    private static readonly JitField<AllTypesClass, int> FBoundsWidth = JitField.Class((AllTypesClass c) => ref c.Bounds.Width, "Bounds.Width");
    private static readonly JitField<AllTypesClass, double> FBoundsScale = JitField.Class((AllTypesClass c) => ref c.Bounds.Scale, "Bounds.Scale");
    private static readonly JitField<AllTypesClass, string?> FLabel = JitField.Class((AllTypesClass c) => ref c.Label, nameof(AllTypesClass.Label));
    private static readonly JitField<AllTypesClass, AllTypesClass?> FNext = JitField.Class((AllTypesClass c) => ref c.Next, nameof(AllTypesClass.Next));

    private static readonly JitField<BaseEntity, int> FBaseId = JitField.Class((BaseEntity b) => ref b.BaseId, nameof(BaseEntity.BaseId));
    private static readonly JitField<BaseEntity, string?> FBaseTag = JitField.Class((BaseEntity b) => ref b.BaseTag, nameof(BaseEntity.BaseTag));
    private static readonly JitField<DerivedEntity, double> FDerivedScore = JitField.Class((DerivedEntity d) => ref d.DerivedScore, nameof(DerivedEntity.DerivedScore));

    private static readonly JitField<OrderLineClass, double> FLinePrice = JitField.Class((OrderLineClass l) => ref l.UnitPrice, "UnitPrice");
    private static readonly JitField<OrderLineClass, int> FLineQty = JitField.Class((OrderLineClass l) => ref l.Quantity, "Quantity");
    private static readonly JitField<OrderLineClass, float> FLineDiscount = JitField.Class((OrderLineClass l) => ref l.Discount, "Discount");
    private static readonly JitField<OrderLineClass, bool> FLineTaxable = JitField.Class((OrderLineClass l) => ref l.IsTaxable, "IsTaxable");
    private static readonly JitField<OrderLineClass, byte> FLineTier = JitField.Class((OrderLineClass l) => ref l.Tier, "Tier");
    private static readonly JitField<OrderLineClass, string> FLineName = JitField.Class((OrderLineClass l) => ref l.Name, "Name");
    private static readonly JitField<OrderLineClass, OrderLineClass?> FLineNext = JitField.Class((OrderLineClass l) => ref l.Next, "Next");

    private static readonly JitField<CustomerNode, string> FCustName = JitField.Class((CustomerNode c) => ref c.Name, "Name");
    private static readonly JitField<CustomerNode, int> FCustPoints = JitField.Class((CustomerNode c) => ref c.LoyaltyPoints, "LoyaltyPoints");
    private static readonly JitField<CustomerNode, OrderLineClass?> FCustLine = JitField.Class((CustomerNode c) => ref c.PrimaryLine, "PrimaryLine");

    private static readonly JitField<StressNode, int> FStressId = JitField.Class((StressNode n) => ref n.Id, "Id");
    private static readonly JitField<StressNode, long> FStressAccum = JitField.Class((StressNode n) => ref n.Accum, "Accum");
    private static readonly JitField<StressNode, string> FStressPayload = JitField.Class((StressNode n) => ref n.Payload, "Payload");
    private static readonly JitField<StressNode, int[]> FStressWeights = JitField.Class((StressNode n) => ref n.Weights, "Weights");
    private static readonly JitField<StressNode, StressNode?> FStressChild = JitField.Class((StressNode n) => ref n.Child, "Child");

    private static readonly JitField<StructElement, double> FElemPrice = JitField.Struct((ref StructElement s) => ref s.Price, "Price");
    private static readonly JitField<StructElement, int> FElemQty = JitField.Struct((ref StructElement s) => ref s.Qty, "Qty");
    private static readonly JitField<StructElement, bool> FElemActive = JitField.Struct((ref StructElement s) => ref s.Active, "Active");

    // =========================================================================
    // 1. ClrObjectLayout & JitField.Class Probing + Validation
    // =========================================================================

    [Fact]
    public void ClrObjectLayout_ProbesStringAndArrayLayoutsAccurately()
    {
        Assert.Equal(IntPtr.Size, ClrObjectLayout.ObjectDataOffset);
        Assert.Equal(IntPtr.Size, ClrObjectLayout.ReferenceSize);
        Assert.True(ClrObjectLayout.StringLengthOffset >= ClrObjectLayout.ObjectDataOffset);
        Assert.True(ClrObjectLayout.StringFirstCharOffset >= ClrObjectLayout.StringLengthOffset + sizeof(int));

        var byteLayout = ClrObjectLayout.GetArrayLayout<byte>();
        Assert.Equal(1, byteLayout.ElementSize);
        Assert.False(byteLayout.IsReferenceElement);
        Assert.True(byteLayout.DataOffset >= byteLayout.LengthOffset + sizeof(int));

        var intLayout = ClrObjectLayout.GetArrayLayout<int>();
        Assert.Equal(4, intLayout.ElementSize);
        Assert.False(intLayout.IsReferenceElement);

        var doubleLayout = ClrObjectLayout.GetArrayLayout<double>();
        Assert.Equal(8, doubleLayout.ElementSize);
        Assert.False(doubleLayout.IsReferenceElement);

        var structLayout = ClrObjectLayout.GetArrayLayout<StructElement>();
        Assert.Equal(Unsafe.SizeOf<StructElement>(), structLayout.ElementSize);
        Assert.False(structLayout.IsReferenceElement);

        var strArrLayout = ClrObjectLayout.GetArrayLayout<string>();
        Assert.Equal(IntPtr.Size, strArrLayout.ElementSize);
        Assert.True(strArrLayout.IsReferenceElement);
        Assert.Equal(0, strArrLayout.DataOffset % IntPtr.Size);

        var objArrLayout = ClrObjectLayout.GetArrayLayout<OrderLineClass>();
        Assert.Equal(IntPtr.Size, objArrLayout.ElementSize);
        Assert.True(objArrLayout.IsReferenceElement);
    }

    [Fact]
    public void JitField_Class_ValidationAndEdgeCases()
    {
        // Parameterless-ctor-less readonly class via sample overload
        var sample = new ReadOnlyAndCtorOnlyClass(7, 3.5, "alpha");
        var fId = JitField.ReadOnlyClass(sample, c => ref c.Id, "Id");
        var fWeight = JitField.ReadOnlyClass(sample, c => ref c.Weight, "Weight");
        var fName = JitField.ReadOnlyClass(sample, c => ref c.Name, "Name");
        Assert.False(fId.IsValueTypeOwner);
        Assert.True(fId.IsReadOnly);
        Assert.Equal(JitFieldStorageKind.Int32, fId.StorageKind);
        Assert.Equal(JitFieldStorageKind.Double, fWeight.StorageKind);
        Assert.Equal(JitFieldStorageKind.ObjectRef, fName.StorageKind);

        // Static field rejected by 2-instance consistency check
        Assert.Throws<ArgumentException>(() =>
            JitField.Class((OrderLineClass _) => ref s_staticFieldForRejection));

        // External instance field rejected by 2-instance consistency check
        Assert.Throws<ArgumentException>(() =>
            JitField.Class((OrderLineClass _) => ref s_externalInstance.Quantity));

        // Reject string / array / interface owner types on sample overload
        Assert.Throws<ArgumentException>(() =>
            JitField.ReadOnlyClass("hello", s => ref MemoryMarshal.GetReference(s.AsSpan())));
        Assert.Throws<ArgumentException>(() =>
            JitField.Class(new int[4], a => ref a[0]));
        ITestInterface iface = new TestInterfaceImpl();
        Assert.Throws<ArgumentException>(() =>
            JitField.Class(iface, _ => ref s_staticFieldForRejection));

        // Reject writing to ReadOnlyClass field
        var pRo = JitExpression.Parameter<ReadOnlyAndCtorOnlyClass>("ro");
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(pRo, fId), 99));

        // Phase 4: writable ObjectRef field & ArraySet<string> are supported via GC write barriers;
        // mismatched CLR types and untyped Object values assigned to typed reference fields are rejected.
        var pLine = JitExpression.Parameter<OrderLineClass>("line");
        var pBadCust = JitExpression.Parameter<CustomerNode>("badCust");
        var pUntypedObj = JitExpression.Parameter(JitType.Object, "untyped");
        Assert.NotNull(JitExpression.Assign(JitExpression.Field(pLine, FLineName), JitExpression.Null()));
        Assert.NotNull(JitExpression.Assign(JitExpression.Field(pLine, FLineNext), JitExpression.Null()));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(pLine, FLineName), pBadCust));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(pLine, FLineName), pUntypedObj));

        var pArr = JitExpression.Parameter<string[]>("arr");
        Assert.NotNull(JitExpression.ArraySet<string>(pArr, 0, JitExpression.Null()));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.ArraySet<string>(pArr, 0, pBadCust));

        // Reject mismatched CLR type on JitExpression.Field
        var pCust = JitExpression.Parameter<CustomerNode>("cust");
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Field(pCust, FLinePrice));

        // Reject combining direct class access with JitExpression.Invoke in same lambda
        var mixed = JitExpression.Func<OrderLineClass, double>(
            JitExpression.Field(pLine, FLinePrice) + JitExpression.Invoke((OrderLineClass l) => l.UnitPrice, pLine),
            pLine);
        Assert.Throws<NotSupportedException>(() => mixed.Compile());
    }

    // =========================================================================
    // 2. Direct Class Field Reads, Writes, Compound Assigns, Inheritance & Auto-Properties
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void ClassFields_AllPrimitivesEnumsNestedStructsAndMutations(JitBackendKind backend)
    {
        var p = JitExpression.Parameter<AllTypesClass>("obj");

        // Read every scalar/enum/nested-struct field and compute a deterministic checksum
        var sumExpr = JitExpression.Func<AllTypesClass, double>(
            JitExpression.Convert(JitExpression.Condition(JitExpression.Field(p, FFlag), 1000, 0), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FU8), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FI8), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FU16), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FI16), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FCh), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FI32), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FU32), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FI64), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FU64), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FF32), JitType.Double)
            + JitExpression.Field(p, FF64)
            + JitExpression.Convert(JitExpression.Field(p, FStatus), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FDelta), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FCode), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FFlags), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FCategory), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FMask), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FBoundsWidth), JitType.Double)
            + JitExpression.Field(p, FBoundsScale),
            p);

        var obj = new AllTypesClass
        {
            Flag = true,
            U8 = 250,
            I8 = -100,
            U16 = 60000,
            I16 = -25000,
            Ch = 'Z',
            I32 = -12345,
            U32 = 1000,
            I64 = 100_000L,
            U64 = 50_000UL,
            F32 = 2.5f,
            F64 = 3.25,
            Status = StatusByte.Approved,
            Delta = DeltaSByte.Negative,
            Code = CodeShort.Min,
            Flags = FlagsUShort.High,
            Category = CategoryInt.Alpha,
            Mask = MaskLong.Low,
            Bounds = new NestedBounds { Width = 77, Scale = 1.5 },
        };

        double expected =
            1000.0 + 250 + (-100) + 60000 + (-25000) + (int)'Z'
            + (-12345) + 1000 + 100_000L + 50_000L + 2.5 + 3.25
            + (int)StatusByte.Approved + (int)DeltaSByte.Negative + (int)CodeShort.Min
            + (int)FlagsUShort.High + (int)CategoryInt.Alpha + (long)MaskLong.Low
            + 77 + 1.5;

        using var compiledRead = sumExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        Assert.True(compiledRead.UsesDirectObjectAbi);
        Assert.Equal(expected, compiledRead.Delegate(obj), precision: 6);

        // Mutate primitive fields, compound assign, pre/post inc/dec, and nested struct fields
        var postOld = JitExpression.Variable<int>("postOld");
        var mutateExpr = JitExpression.Func<AllTypesClass, int>(
            JitExpression.Block(
                [postOld],
                JitExpression.Assign(JitExpression.Field(p, FFlag), false),
                JitExpression.Assign(JitExpression.Field(p, FU8), 255 + 2), // truncates to 1
                JitExpression.Assign(JitExpression.Field(p, FI8), -120),
                JitExpression.Assign(JitExpression.Field(p, FU16), 50000),
                JitExpression.Assign(JitExpression.Field(p, FI16), -1234),
                JitExpression.AddAssign(JitExpression.Field(p, FI32), 100),
                JitExpression.MultiplyAssign(JitExpression.Field(p, FI64), 3L),
                JitExpression.SubtractAssign(JitExpression.Field(p, FF32), 0.5f),
                JitExpression.AddAssign(JitExpression.Field(p, FF64), 6.75),
                JitExpression.Assign(postOld, JitExpression.PostIncrementAssign(JitExpression.Field(p, FBoundsWidth))),
                JitExpression.PreDecrementAssign(JitExpression.Field(p, FBoundsScale)),
                postOld),
            p);

        using var compiledMutate = mutateExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        int oldWidth = compiledMutate.Delegate(obj);
        Assert.Equal(77, oldWidth);
        Assert.False(obj.Flag);
        Assert.Equal((byte)1, obj.U8);
        Assert.Equal((sbyte)-120, obj.I8);
        Assert.Equal((ushort)50000, obj.U16);
        Assert.Equal((short)-1234, obj.I16);
        Assert.Equal(-12245, obj.I32);
        Assert.Equal(300_000L, obj.I64);
        Assert.Equal(2.0f, obj.F32);
        Assert.Equal(10.0, obj.F64, precision: 12);
        Assert.Equal(78, obj.Bounds.Width);
        Assert.Equal(0.5, obj.Bounds.Scale, precision: 12);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void ClassFields_InheritanceReadOnlyAutoPropAndChainedObjectRef(JitBackendKind backend)
    {
        // Inheritance: DerivedEntity accessing BaseEntity fields
        var d = JitExpression.Parameter<DerivedEntity>("d");
        var inhExpr = JitExpression.Func<DerivedEntity, double>(
            JitExpression.Convert(JitExpression.Field(d, FBaseId) + JitExpression.StringLength(JitExpression.Field(d, FBaseTag)), JitType.Double)
            + JitExpression.Field(d, FDerivedScore),
            d);

        using (var compiled = inhExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            var derived = new DerivedEntity { BaseId = 10, BaseTag = "hello", DerivedScore = 4.5 };
            Assert.Equal(19.5, compiled.Delegate(derived), precision: 12);
        }

        // Auto-properties via [UnsafeAccessor]
        var fTitle = JitField.Class((AutoPropModel m) => ref AutoPropTitleRef(m), "Title");
        var fCount = JitField.Class((AutoPropModel m) => ref AutoPropCountRef(m), "Count");
        var fFactor = JitField.Class((AutoPropModel m) => ref AutoPropFactorRef(m), "Factor");

        var ap = JitExpression.Parameter<AutoPropModel>("m");
        var apExpr = JitExpression.Func<AutoPropModel, double>(
            JitExpression.Block(
                JitExpression.AddAssign(JitExpression.Field(ap, fCount), 3),
                JitExpression.Convert(JitExpression.StringLength(JitExpression.Field(ap, fTitle)) + JitExpression.Field(ap, fCount), JitType.Double)
                * JitExpression.Field(ap, fFactor)),
            ap);

        using (var compiled = apExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            var model = new AutoPropModel { Title = "MicroJit", Count = 2, Factor = 2.5 };
            Assert.Equal((8 + 5) * 2.5, compiled.Delegate(model), precision: 12);
            Assert.Equal(5, model.Count);
        }

        // Chained nested ObjectRef mutation + ObjPtr return (customer -> primaryLine -> next)
        var cParam = JitExpression.Parameter<CustomerNode>("c");
        var nextLineExpr = JitExpression.Func<CustomerNode, OrderLineClass?>(
            JitExpression.Block(
                JitExpression.PreIncrementAssign(JitExpression.Field(JitExpression.Field(cParam, FCustLine), FLineQty)),
                JitExpression.Field(JitExpression.Field(cParam, FCustLine), FLineNext)),
            cParam);

        using (var compiled = nextLineExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            var tail = new OrderLineClass { UnitPrice = 99.0, Quantity = 1, Name = "Tail" };
            var head = new OrderLineClass { UnitPrice = 10.0, Quantity = 4, Name = "Head", Next = tail };
            var cust = new CustomerNode { Name = "Bob", LoyaltyPoints = 50, PrimaryLine = head };

            OrderLineClass? returned = compiled.Delegate(cust);
            Assert.Same(tail, returned);
            Assert.Equal(5, head.Quantity);

            // Also verify returning null safely through InvokeObjectWithObject on CompiledExpression, Session, Handle
            head.Next = null;
            Assert.Null(compiled.Delegate(cust));
            Assert.Null(compiled.InvokeObjectWithObject<OrderLineClass>(cust));
            using (var session = compiled.CreateSession())
            {
                head.Next = tail;
                Assert.Same(tail, session.InvokeObjectWithObject<OrderLineClass>(cust));
                bool threwInvalidCast = false;
                try { _ = session.InvokeObjectWithObject<string>(cust); }
                catch (InvalidCastException) { threwInvalidCast = true; }
                Assert.True(threwInvalidCast);
            }
            using (var handle = compiled.CreateHandle())
            {
                Assert.Same(tail, handle.InvokeObjectWithObject<OrderLineClass>(cust));
                Assert.Throws<InvalidCastException>(() => handle.InvokeObjectWithObject<string>(cust));
            }
        }
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void ObjPtr_EqualitySelectConditionAndMultiFunctionProgram(JitBackendKind backend)
    {
        var program = new JitProgramBuilder();
        var pickSym = program.DeclareFunction("pick", JitType.Object, JitType.Bool, JitType.Object, JitType.Object);
        var sumSym = program.DeclareFunction("sum_picked", JitType.Int32, JitType.Bool, JitType.Object, JitType.Object);

        var flag = JitExpression.Parameter<bool>("flag");
        var a = JitExpression.Parameter<OrderLineClass>("a");
        var b = JitExpression.Parameter<OrderLineClass>("b");

        // pick(flag, a, b) -> Select(flag, a, b) (propagated to ObjPtr by caller sum_picked!)
        program.DefineFunction(pickSym, JitExpression.Lambda(
            JitExpression.Select(flag, a, b),
            flag, a, b));

        var chosen = JitExpression.Variable<OrderLineClass>("chosen");
        program.DefineFunction(sumSym, JitExpression.Lambda(
            JitExpression.Block(
                [chosen],
                JitExpression.Assign(chosen, JitExpression.Call(pickSym, flag, a, b)),
                JitExpression.Condition(
                    JitExpression.Equal(chosen, JitExpression.Null()),
                    -1,
                    JitExpression.Field(chosen, FLineQty)
                    + JitExpression.Condition(JitExpression.NotEqual(a, b), 100, 0))),
            flag, a, b));

        using var module = program.Compile(new CompilationOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        var fnPick = module.GetFunction("pick");
        var fnSum = module.GetFunction("sum_picked");
        Assert.True(fnPick.UsesDirectObjectAbi);
        Assert.True(fnSum.UsesDirectObjectAbi);

        var l1 = new OrderLineClass { Quantity = 7 };
        var l2 = new OrderLineClass { Quantity = 42 };

        // Test two-object helper with (a, b, flag) returning ObjPtr
        var prog2 = new JitProgramBuilder();
        var choose2 = prog2.DeclareFunction("choose2", JitType.Object, JitType.Object, JitType.Object, JitType.Bool);
        prog2.DefineFunction(choose2, JitExpression.Lambda(
            JitExpression.CheckNotNull(JitExpression.Select(flag, a, b)),
            a, b, flag));
        using var mod2 = prog2.Compile(new CompilationOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        var fChoose2 = mod2.GetFunction("choose2");
        Assert.Same(l1, fChoose2.InvokeObjectWithObjects<OrderLineClass>(l1, l2, 1));
        Assert.Same(l2, fChoose2.InvokeObjectWithObjects<OrderLineClass>(l1, l2, 0));

        // Also test Equal/NotEqual/Null via Func<OrderLineClass, OrderLineClass, bool, int>
        var cmpExpr = JitExpression.Func<OrderLineClass?, OrderLineClass?, bool, int>(
            JitExpression.Block(
                [chosen],
                JitExpression.Assign(chosen, JitExpression.Select(flag, a, b)),
                JitExpression.Condition(
                    JitExpression.Equal(chosen, JitExpression.Null()),
                    -1,
                    JitExpression.Field(chosen, FLineQty) + JitExpression.Condition(JitExpression.NotEqual(a, b), 100, 0))),
            a, b, flag);

        using var compiledCmp = cmpExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        Assert.Equal(107, compiledCmp.Delegate(l1, l2, true));
        Assert.Equal(142, compiledCmp.Delegate(l1, l2, false));
        Assert.Equal(7, compiledCmp.Delegate(l1, l1, true));
        Assert.Equal(-1, compiledCmp.Delegate(null, l2, true));
    }

    // =========================================================================
    // 3. String & Array Accessors + Bounds/Null Traps
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void StringAccessors_LengthCharSliceAndTraps(JitBackendKind backend)
    {
        var s = JitExpression.Parameter<string>("s");
        var idx = JitExpression.Parameter<int>("idx");

        // Length + char indexing
        var lenAndChar = JitExpression.Func<string, int, int>(
            JitExpression.StringLength(s) * 100000 + JitExpression.StringChar(s, idx),
            s, idx);

        using (var compiled = lenAndChar.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            Assert.Equal(5 * 100000 + 'e', compiled.Delegate("Hello", 1));
            Assert.Equal(3 * 100000 + '\u00E9', compiled.Delegate("a\u00E9b", 1)); // non-ASCII UTF-16

            var nullTrap = Assert.Throws<JitTrapException>(() => compiled.Delegate(null!, 0));
            Assert.Equal(TrapKind.NullReference, nullTrap.Trap);

            var negTrap = Assert.Throws<JitTrapException>(() => compiled.Delegate("Hello", -1));
            Assert.Equal(TrapKind.BufferOutOfBounds, negTrap.Trap);

            var oobTrap = Assert.Throws<JitTrapException>(() => compiled.Delegate("Hello", 5));
            Assert.Equal(TrapKind.BufferOutOfBounds, oobTrap.Trap);

            var emptyTrap = Assert.Throws<JitTrapException>(() => compiled.Delegate("", 0));
            Assert.Equal(TrapKind.BufferOutOfBounds, emptyTrap.Trap);
        }

        // UsingStringSlice: read 4 UTF-16 chars via WindowLoadInt64 + WindowLoadUInt16
        var sliceExpr = JitExpression.Func<string, int, long>(
            JitExpression.UsingStringSlice(s, idx, charCount: 4, win =>
                JitExpression.WindowLoadInt64(win, 0)
                + JitExpression.Convert(JitExpression.WindowLoadUInt16(win, 6), JitType.Int64)),
            s, idx);

        using (var compiled = sliceExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            string text = "ABCDEF";
            long expectedPacked = (long)'B' | ((long)'C' << 16) | ((long)'D' << 32) | ((long)'E' << 48);
            Assert.Equal(expectedPacked + 'E', compiled.Delegate(text, 1));

            // idx=3 with count=4 exceeds length 6 -> BufferOutOfBounds
            var oob = Assert.Throws<JitTrapException>(() => compiled.Delegate(text, 3));
            Assert.Equal(TrapKind.BufferOutOfBounds, oob.Trap);

            // Overflow check: int.MaxValue - 1 with count=4 -> BufferOutOfBounds
            var ovf = Assert.Throws<JitTrapException>(() => compiled.Delegate(text, int.MaxValue - 1));
            Assert.Equal(TrapKind.BufferOutOfBounds, ovf.Trap);
        }
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void ArrayAccessors_PrimitivesEnumsClassesStructsSlicesAndForEach(JitBackendKind backend)
    {
        // 1. Primitive & enum array length/get/set + UsingArraySlice
        var iArr = JitExpression.Parameter<int[]>("arr");
        var idx = JitExpression.Parameter<int>("idx");
        var val = JitExpression.Parameter<int>("val");
        var intOps = JitExpression.Func<int[], int, int, int>(
            JitExpression.Block(
                JitExpression.ArraySet<int>(iArr, idx, val),
                JitExpression.UsingArraySlice<int>(iArr, idx, elementCount: 2, writable: true, win =>
                {
                    var sum = JitExpression.WindowLoadInt32(win, 0) + JitExpression.WindowLoadInt32(win, 4);
                    return JitExpression.Block(
                        JitExpression.WindowStoreInt32(win, 4, sum),
                        JitExpression.ArrayLength<int>(iArr) * 1000 + JitExpression.ArrayGet<int>(iArr, idx + 1));
                })),
            iArr, idx, val);

        using (var compiled = intOps.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            int[] data = [10, 20, 30, 40];
            Assert.Equal(4000 + 35, compiled.Delegate(data, 1, 5));
            Assert.Equal(5, data[1]);
            Assert.Equal(35, data[2]);

            Assert.Equal(TrapKind.NullReference, Assert.Throws<JitTrapException>(() => compiled.Delegate(null!, 0, 1)).Trap);
            Assert.Equal(TrapKind.BufferOutOfBounds, Assert.Throws<JitTrapException>(() => compiled.Delegate(data, 3, 1)).Trap);
            Assert.Equal(TrapKind.BufferOutOfBounds, Assert.Throws<JitTrapException>(() => compiled.Delegate(data, -1, 1)).Trap);
        }

        // 2. Narrow signed/unsigned & enum arrays (sbyte[], StatusByte[])
        var sbArr = JitExpression.Parameter<sbyte[]>("sb");
        var sbExpr = JitExpression.Func<sbyte[], int>(
            JitExpression.Block(
                JitExpression.ArraySet<sbyte>(sbArr, 0, -55),
                JitExpression.ArrayGet<sbyte>(sbArr, 0) + JitExpression.ArrayGet<sbyte>(sbArr, 1)),
            sbArr);
        using (var compiled = sbExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            sbyte[] sbs = [1, -10];
            Assert.Equal(-65, compiled.Delegate(sbs));
            Assert.Equal((sbyte)-55, sbs[0]);
        }

        // 3. ForEachArray<int> with Break(value) and Continue
        var breakLbl = JitExpression.Label(JitType.Int32, "found");
        var contLbl = JitExpression.Label(JitType.Void, "next");
        var acc = JitExpression.Variable<int>("acc");
        var forEachInt = JitExpression.Func<int[], int>(
            JitExpression.Block(
                [acc],
                JitExpression.ForEachArray<int>(
                    iArr,
                    (i, elem) => JitExpression.Block(
                        JitExpression.IfThen(JitExpression.LessThan(elem, 0), JitExpression.Continue(contLbl)),
                        JitExpression.AddAssign(acc, elem * (i + 1)),
                        JitExpression.IfThen(JitExpression.GreaterThan(acc, 50), JitExpression.Break(breakLbl, acc))),
                    breakLabel: breakLbl,
                    continueLabel: contLbl)),
            iArr);

        using (var compiled = forEachInt.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            // i=0: 5*1=5; i=1: -99 skipped; i=2: 20*3=60 -> acc=65 > 50 -> break(65)
            Assert.Equal(65, compiled.Delegate([5, -99, 20, 100]));
            // Empty array -> breakLabel default 0
            Assert.Equal(0, compiled.Delegate([]));
        }

        // 4. ForEachArray<StructElement> (writable!) + UsingArrayElement<StructElement>
        var sArr = JitExpression.Parameter<StructElement[]>("structs");
        var total = JitExpression.Variable<double>("total");
        var forEachStructArr = JitExpression.Func<StructElement[], double>(
            JitExpression.Block(
                [total],
                JitExpression.ForEachArray<StructElement>(sArr, writable: true, (i, elem) =>
                    JitExpression.Block(
                        JitExpression.IfThen(
                            JitExpression.Field(elem, FElemActive),
                            JitExpression.Block(
                                JitExpression.AddAssign(JitExpression.Field(elem, FElemQty), i + 1),
                                JitExpression.AddAssign(
                                    total,
                                    JitExpression.Field(elem, FElemPrice) * JitExpression.Convert(JitExpression.Field(elem, FElemQty), JitType.Double)))))),
                JitExpression.UsingArrayElement<StructElement>(sArr, 0, writable: false, first =>
                    total + JitExpression.Field(first, FElemPrice))),
            sArr);

        using (var compiled = forEachStructArr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            StructElement[] elems =
            [
                new() { Price = 10.0, Qty = 2, Active = true },  // qty -> 3, +30
                new() { Price = 20.0, Qty = 5, Active = false }, // skipped
                new() { Price = 4.5, Qty = 1, Active = true },   // qty -> 4, +18
            ];
            Assert.Equal(30.0 + 18.0 + 10.0, compiled.Delegate(elems), precision: 12);
            Assert.Equal(3, elems[0].Qty);
            Assert.Equal(5, elems[1].Qty);
            Assert.Equal(4, elems[2].Qty);
        }

        // 5. Reference-type array ArrayGet<OrderLineClass> including null element handling
        var oArr = JitExpression.Parameter<OrderLineClass[]>("orders");
        var elemVar = JitExpression.Variable<OrderLineClass>("e");
        var refGet = JitExpression.Func<OrderLineClass[], int, int>(
            JitExpression.Block(
                [elemVar],
                JitExpression.Assign(elemVar, JitExpression.ArrayGet<OrderLineClass>(oArr, idx)),
                JitExpression.Condition(
                    JitExpression.Equal(elemVar, JitExpression.Null()),
                    -1,
                    JitExpression.Field(elemVar, FLineQty))),
            oArr, idx);

        using (var compiled = refGet.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            OrderLineClass?[] arr = [new() { Quantity = 11 }, null, new() { Quantity = 33 }];
            Assert.Equal(11, compiled.Delegate(arr!, 0));
            Assert.Equal(-1, compiled.Delegate(arr!, 1));
            Assert.Equal(33, compiled.Delegate(arr!, 2));
        }
    }

    // =========================================================================
    // 4. GVN / Dominator Redundant Null-Check Elimination
    // =========================================================================

    [Fact]
    public void Optimizer_GVN_EliminatesRedundantDominatingCheckNotNull()
    {
        var p = JitExpression.Parameter<OrderLineClass>("line");
        var expr = JitExpression.Func<OrderLineClass, double>(
            JitExpression.Field(p, FLinePrice)
            + JitExpression.Convert(JitExpression.Field(p, FLineQty), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FLineDiscount), JitType.Double)
            + JitExpression.Convert(JitExpression.Field(p, FLineTier), JitType.Double)
            + JitExpression.Condition(JitExpression.Field(p, FLineTaxable), 1.0, 0.0),
            p, "five_fields");

        var rawIr = expr.ToIrModule();
        int rawNullChecks = CountOp(rawIr.Functions[0], IrOp.CheckNotNull);
        Assert.Equal(5, rawNullChecks);

        var optIr = JitCompiler.OptimizeIr(rawIr, OptimizationLevel.O2);
        int optNullChecks = CountOp(optIr.Functions[0], IrOp.CheckNotNull);
        Assert.Equal(1, optNullChecks);

        // Verify optimized IR passes strict verification and executes identically
        IrVerifier.Verify(optIr);
        using var compiled = expr.Compile(new JitCompileOptions { Backend = JitBackendKind.Auto, Optimization = OptimizationLevel.O2 });
        var sample = new OrderLineClass { UnitPrice = 12.5, Quantity = 3, Discount = 0.25f, Tier = 2, IsTaxable = true };
        Assert.Equal(12.5 + 3 + 0.25 + 2 + 1.0, compiled.Delegate(sample), precision: 12);
    }

    private static int CountOp(IrFunction fn, IrOp op)
    {
        int count = 0;
        for (int i = 0; i < fn.Instructions.Length; i++)
        {
            if (fn.Instructions[i].Op == op)
                count++;
        }
        return count;
    }

    // =========================================================================
    // 5. Concurrent GC Compaction Stress & Zero-Allocation Steady State
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task ConcurrentGcCompactionStress_CooperativeObjPtrAndObjReturn(JitBackendKind backend)
    {
        var p = JitExpression.Parameter<StressNode>("root");
        var child = JitExpression.Variable<StressNode>("child");
        var sum = JitExpression.Variable<long>("sum");

        // Walks root -> child, reads string length & chars, sums int[] weights, mutates root.Accum, returns child
        var walkAndReturn = JitExpression.Func<StressNode, StressNode?>(
            JitExpression.Block(
                [child, sum],
                JitExpression.Assign(sum, JitExpression.Convert(JitExpression.Field(p, FStressId), JitType.Int64)),
                JitExpression.AddAssign(sum, JitExpression.Convert(JitExpression.StringLength(JitExpression.Field(p, FStressPayload)), JitType.Int64)),
                JitExpression.ForEachArray<int>(JitExpression.Field(p, FStressWeights), w =>
                    JitExpression.AddAssign(sum, JitExpression.Convert(w, JitType.Int64)),
                    fuelPerIteration: 0),
                JitExpression.Assign(child, JitExpression.Field(p, FStressChild)),
                JitExpression.IfThen(
                    JitExpression.NotEqual(child, JitExpression.Null()),
                    JitExpression.AddAssign(sum, JitExpression.Convert(JitExpression.Field(child, FStressId), JitType.Int64))),
                JitExpression.Assign(JitExpression.Field(p, FStressAccum), sum),
                child),
            p);

        using var compiled = walkAndReturn.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        var fn = compiled.Delegate;

        // Allocate fragmented heap objects so compacting GC aggressively relocates them
        const int NodeCount = 256;
        var nodes = new StressNode[NodeCount];
        var expectedAccums = new long[NodeCount];
        for (int i = 0; i < NodeCount; i++)
        {
            _ = new byte[128 + (i % 7) * 64]; // ephemeral garbage to create compaction holes
            var c = new StressNode { Id = i * 3 + 1 };
            var payload = $"node_{i:D4}_payload";
            int[] weights = [i, i + 1, i + 2, 7];
            nodes[i] = new StressNode { Id = i + 10, Payload = payload, Weights = weights, Child = c };
            expectedAccums[i] = (i + 10) + payload.Length + (long)i + (i + 1) + (i + 2) + 7 + c.Id;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var gcThread = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = new byte[4096];
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                Thread.Yield();
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            int rounds = backend == JitBackendKind.NativeJit ? 40 : 12;
            for (int r = 0; r < rounds; r++)
            {
                for (int i = 0; i < NodeCount; i++)
                {
                    var node = nodes[i];
                    StressNode? ret = fn(node);
                    Assert.Same(node.Child, ret);
                    Assert.Equal(expectedAccums[i], node.Accum);
                }
            }
        }
        finally
        {
            await cts.CancelAsync();
            await gcThread;
        }
    }

    [Fact]
    public void ZeroAllocationSteadyState_DirectClassDelegateAndHandle()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var p = JitExpression.Parameter<OrderLineClass>("line");
        var tax = JitExpression.Parameter<double>("tax");
        var expr = JitExpression.Func<OrderLineClass, double, double>(
            JitExpression.Field(p, FLinePrice) * JitExpression.Convert(JitExpression.Field(p, FLineQty), JitType.Double) * (1.0 + tax),
            p, tax);

        using var compiled = expr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 });
        using var handle = compiled.CreateHandle();

        var line = new OrderLineClass { UnitPrice = 19.5, Quantity = 4 };
        var fn = compiled.Delegate;

        // Warmup
        _ = fn(line, 0.1);
        _ = handle.InvokeF64WithObject(line, BitConverter.DoubleToInt64Bits(0.1));

        long beforeDel = GC.GetAllocatedBytesForCurrentThread();
        double sumDel = 0;
        for (int i = 0; i < 1000; i++)
            sumDel += fn(line, 0.1);
        long afterDel = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, afterDel - beforeDel);
        Assert.Equal(19.5 * 4 * 1.1 * 1000, sumDel, precision: 6);

        long taxBits = BitConverter.DoubleToInt64Bits(0.1);
        long beforeHandle = GC.GetAllocatedBytesForCurrentThread();
        double sumHandle = 0;
        for (int i = 0; i < 1000; i++)
            sumHandle += handle.InvokeF64WithObject(line, taxBits);
        long afterHandle = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, afterHandle - beforeHandle);
        Assert.Equal(sumDel, sumHandle, precision: 6);
    }

    // =========================================================================
    // 6. Cross-Backend Parity Across All 6 Opt Levels, Tiering & Multi-Target Emission
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackendsAndLevels))]
    public void CrossBackendAndAllSixOptLevels_NestedGraphStringAndArrayParity(JitBackendKind backend, OptimizationLevel level)
    {
        var arr = JitExpression.Parameter<OrderLineClass[]>("lines");
        var taxRate = JitExpression.Parameter<double>("tax");
        var accNet = JitExpression.Variable<double>("net");
        var accChars = JitExpression.Variable<int>("chars");
        var ci = JitExpression.Variable<int>("ci");
        var nameVar = JitExpression.Variable<string>("name");
        var nameLen = JitExpression.Variable<int>("nameLen");

        var expr = JitExpression.Func<OrderLineClass[], double, double>(
            JitExpression.Block(
                [accNet, accChars],
                JitExpression.ForEachArray<OrderLineClass>(arr, line =>
                    JitExpression.Block(
                        [nameVar, nameLen],
                        JitExpression.Assign(nameVar, JitExpression.Field(line, FLineName)),
                        JitExpression.Assign(nameLen, JitExpression.StringLength(nameVar)),
                        JitExpression.For(
                            ci, 0, JitExpression.LessThan(ci, nameLen), JitExpression.PreIncrementAssign(ci),
                            JitExpression.AddAssign(accChars, JitExpression.StringChar(nameVar, ci)),
                            fuelPerIteration: 0),
                        JitExpression.AddAssign(
                            accNet,
                            JitExpression.Field(line, FLinePrice)
                            * JitExpression.Convert(JitExpression.Field(line, FLineQty), JitType.Double)
                            * (1.0 - JitExpression.Convert(JitExpression.Field(line, FLineDiscount), JitType.Double))
                            * JitExpression.Condition(JitExpression.Field(line, FLineTaxable), 1.0 + taxRate, 1.0))),
                    fuelPerIteration: 0),
                accNet + JitExpression.Convert(accChars, JitType.Double) * 0.01),
            arr, taxRate);

        var lines = new OrderLineClass[32];
        const double rate = 0.0825;
        double expectedNet = 0;
        int expectedChars = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string nm = $"Item_{i}";
            double p = 10.0 + i * 1.25;
            int q = 1 + (i % 5);
            float d = (i % 4) * 0.05f;
            bool tx = (i & 1) == 0;
            lines[i] = new OrderLineClass { UnitPrice = p, Quantity = q, Discount = d, IsTaxable = tx, Name = nm };
            expectedNet += p * q * (1.0 - (double)d) * (tx ? 1.0 + rate : 1.0);
            foreach (char ch in nm) expectedChars += ch;
        }

        using var compiled = expr.Compile(new JitCompileOptions { Backend = backend, Optimization = level });
        double actual = compiled.Delegate(lines, rate);
        Assert.Equal(expectedNet + expectedChars * 0.01, actual, precision: 9);
    }

    [Fact]
    public async Task AdaptiveTiering_PromotesCooperativeGcObjPtrLoop()
    {
        if (!JitCompiler.IsNativeJitSupported)
            return;

        var arr = JitExpression.Parameter<OrderLineClass[]>("lines");
        var total = JitExpression.Variable<double>("total");
        var expr = JitExpression.Func<OrderLineClass[], double>(
            JitExpression.Block(
                [total],
                JitExpression.ForEachArray<OrderLineClass>(arr, line =>
                    JitExpression.AddAssign(total, JitExpression.Field(line, FLinePrice) * JitExpression.Convert(JitExpression.Field(line, FLineQty), JitType.Double))),
                total),
            arr, "tiered_obj_sum");

        OrderLineClass[] data = [new() { UnitPrice = 2.5, Quantity = 4 }, new() { UnitPrice = 10.0, Quantity = 3 }];
        const double expected = 40.0;

        using var compiled = expr.Compile(new JitCompileOptions
        {
            Backend = JitBackendKind.NativeJit,
            Tiering = TieringOptions.Default with { HotThreshold = 8, BackgroundCompilation = true },
        });

        for (int i = 0; i < 20; i++)
            Assert.Equal(expected, compiled.Delegate(data), precision: 12);

        await compiled.Module.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(OptimizationLevel.O2, compiled.Function.CurrentOptimizationLevel);
        Assert.Equal(expected, compiled.Delegate(data), precision: 12);
    }

    [Fact]
    public void CrossTargetCodegen_X64Arm64AndWasmEmitValidObjPtrModules()
    {
        var p = JitExpression.Parameter<OrderLineClass>("line");
        var arr = JitExpression.Parameter<OrderLineClass[]>("arr");
        var acc = JitExpression.Variable<double>("acc");
        var expr = JitExpression.Func<OrderLineClass[], OrderLineClass, OrderLineClass?>(
            JitExpression.Block(
                [acc],
                JitExpression.ForEachArray<OrderLineClass>(arr, elem =>
                    JitExpression.Block(
                        JitExpression.AddAssign(JitExpression.Field(elem, FLinePrice), 1.0),
                        JitExpression.AddAssign(acc, JitExpression.Convert(JitExpression.StringLength(JitExpression.Field(elem, FLineName)), JitType.Double)))),
                JitExpression.Select(JitExpression.GreaterThan(acc, 0.0), JitExpression.Field(p, FLineNext), p)),
            arr, p, "cross_target_obj");

        var ir = expr.ToIrModule();
        foreach (var opt in new[] { OptimizationOptions.O0, OptimizationOptions.O2 })
        {
            byte[] x64SysV = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, optimization: opt);
            Assert.True(x64SysV.Length > 32);

            byte[] x64Win = JitCompiler.EmitX64MachineCode(ir, windowsAbi: true, optimization: opt);
            Assert.True(x64Win.Length > 32);

            byte[] arm64 = JitCompiler.EmitArm64MachineCode(ir, opt);
            Assert.True(arm64.Length > 32);
            Assert.Equal(0, arm64.Length % 4); // ARM64 instructions are fixed 32-bit width

            byte[] wasm = JitCompiler.EmitWasmModule(ir, opt);
            Assert.True(wasm.Length > 16);
            Assert.Equal((byte)0x00, wasm[0]);
            Assert.Equal((byte)'a', wasm[1]);
            Assert.Equal((byte)'s', wasm[2]);
            Assert.Equal((byte)'m', wasm[3]);
            AssertWasmModuleValidIfNodeAvailable(wasm);
        }
    }

    private static void AssertWasmModuleValidIfNodeAvailable(byte[] wasm)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("node", "-e \"const b = Buffer.from(process.argv[1], 'base64'); if (!WebAssembly.validate(b)) { console.error('WebAssembly.validate failed'); process.exit(1); }\" " + Convert.ToBase64String(wasm))
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
                return;
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10_000);
            Assert.True(proc.ExitCode == 0, $"Emitted WebAssembly module failed WebAssembly.validate: {stderr}");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Node.js not installed in this environment; header check above still ran.
        }
    }

    // =========================================================================
    // 7. IR Verifier Security & Anti-Forgery Runtime Tests
    // =========================================================================

    [Fact]
    public void IrVerifier_RejectsInvalidObjPtrPatterns()
    {
        // 1. ObjLoad without CheckNotNull
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("no_null_check", IrType.I32, IrType.ObjPtr);
            fn.Return(fn.ObjLoadI32(fn.ArgObj(0), ClrObjectLayout.ObjectDataOffset));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 2. ObjLoad with offset inside object header (< ObjectDataOffset)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("header_read", IrType.I32, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            fn.Return(fn.ObjLoadI32(nn, 0));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 3. ObjLoadObj with unaligned offset
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("unaligned_ref", IrType.ObjPtr, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            fn.Return(fn.ObjLoadObj(nn, ClrObjectLayout.ObjectDataOffset + 1));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 4. Primitive WindowStoreI64 / WindowLoadI64 on an allowObjLoad=true reference-array window is forbidden (anti-forgery)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("forge_obj_slice_store", IrType.Void, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var layout = ClrObjectLayout.GetArrayLayout<string>();
            var win = fn.ObjSliceWindow(nn, fn.ConstI32(0), 1, layout.LengthOffset, layout.DataOffset, layout.ElementSize, writable: true, allowObjLoad: true);
            fn.WindowStoreI64(win, 0, fn.ConstI64(0x12345678));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 5. WindowLoadObj on a CheckBufWindow (non-object window!)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("buf_win_obj", IrType.ObjPtr);
            var win = fn.CheckBufWindow(new BufferId(0), fn.ConstI32(0), 16, writable: false);
            fn.Return(fn.WindowLoadObj(win, 0));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 6. Helper signature with ObjPtr rejected at IrModuleBuilder
        {
            var mb = new IrModuleBuilder();
            Assert.Throws<ArgumentException>(() => mb.DeclareHelper(IrType.ObjPtr));
            Assert.Throws<ArgumentException>(() => mb.DeclareHelper(IrType.I32, IrType.ObjPtr));
        }

        // 7. Transitive CallHelper from ObjPtr function rejected by IrVerifier
        {
            var mb = new IrModuleBuilder();
            var h = mb.DeclareHelper(IrType.I32, IrType.I32);
            var callee = mb.DefineFunction("calls_helper", IrType.I32, IrType.I32);
            callee.Return(callee.CallHelperI32(h, callee.ArgI32(0).AsValue()));

            var caller = mb.DefineFunction("obj_calls_helper_transitively", IrType.I32, IrType.ObjPtr);
            var nn = caller.CheckNotNull(caller.ArgObj(0));
            var x = caller.ObjLoadI32(nn, ClrObjectLayout.ObjectDataOffset);
            caller.Return(caller.CallLocalI32(callee.FuncId, x.AsValue()));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void AntiForgery_RejectsScalarOrMismatchedObjectInvocations(JitBackendKind backend)
    {
        var p = JitExpression.Parameter<OrderLineClass>("line");
        var expr = JitExpression.Func<OrderLineClass, int>(
            JitExpression.Field(p, FLineQty),
            p, "get_qty");

        using var compiled = expr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        var fn = compiled.Function;
        var sample = new OrderLineClass { Quantity = 9 };

        // Scalar / raw integer invocations MUST be rejected to prevent forging raw ObjPtrs
        Assert.Throws<InvalidOperationException>(() => fn.InvokeI32(0x12345678));
        Assert.Throws<InvalidOperationException>(() => fn.InvokeI64(0));

        // Mismatched object mask (2 objects instead of 1) and mismatched return (expects ObjPtr return)
        Assert.Throws<InvalidOperationException>(() => fn.InvokeI32WithObjects(sample, sample));
        Assert.Throws<InvalidOperationException>(() => fn.InvokeObjectWithObject<OrderLineClass>(sample));

        using (var session = fn.CreateSession())
        {
            bool threwScalar = false;
            try { _ = session.InvokeI32(0x1234); }
            catch (InvalidOperationException) { threwScalar = true; }
            Assert.True(threwScalar);

            bool threwMask = false;
            try { _ = session.InvokeI32WithObjects(sample, sample); }
            catch (InvalidOperationException) { threwMask = true; }
            Assert.True(threwMask);

            bool threwRet = false;
            try { _ = session.InvokeObjectWithObject<OrderLineClass>(sample); }
            catch (InvalidOperationException) { threwRet = true; }
            Assert.True(threwRet);

            Assert.Equal(9, session.InvokeI32WithObject(sample));
        }

        using (var handle = fn.CreateHandle())
        {
            Assert.Throws<InvalidOperationException>(() => handle.InvokeI32(0x1234));
            Assert.Throws<InvalidOperationException>(() => handle.InvokeI32WithObjects(sample, sample));
            Assert.Throws<InvalidOperationException>(() => handle.InvokeObjectWithObject<OrderLineClass>(sample));
            Assert.Equal(9, handle.InvokeI32WithObject(sample));
        }
    }

    // =========================================================================
    // 8. JitExpressionVisitor Coverage for All 9 New Phase 2 AST Nodes
    // =========================================================================

    [Fact]
    public void ExpressionVisitor_IdentityAndRewriteAcrossAllPhase2Nodes()
    {
        var s = JitExpression.Parameter<string>("s");
        var arr = JitExpression.Parameter<int[]>("arr");
        var sum = JitExpression.Variable<int>("sum");

        var tree = JitExpression.Func<string, int[], int>(
            JitExpression.Block(
                [sum],
                JitExpression.ArraySet<int>(arr, 0, JitExpression.Constant(3)),
                JitExpression.AddAssign(sum, JitExpression.StringLength(JitExpression.CheckNotNull(s))),
                JitExpression.AddAssign(sum, JitExpression.StringChar(s, 0)),
                JitExpression.AddAssign(sum, JitExpression.UsingStringSlice(s, 0, 1, w => JitExpression.WindowLoadUInt16(w, 0))),
                JitExpression.AddAssign(sum, JitExpression.ArrayLength<int>(arr)),
                JitExpression.AddAssign(sum, JitExpression.ArrayGet<int>(arr, 0)),
                JitExpression.AddAssign(sum, JitExpression.UsingArraySlice<int>(arr, 0, 1, writable: false, w => JitExpression.WindowLoadInt32(w, 0))),
                JitExpression.ForEachArray<int>(arr, elem => JitExpression.AddAssign(sum, elem)),
                sum),
            s, arr);

        // Identity visitor preserves exact reference (zero-allocation Update fast path)
        var identity = new IdentityVisitor();
        Assert.Same(tree, identity.Visit(tree));

        // Rewriting visitor doubles Int32 constant 3 -> 6 inside ArraySet
        var doubler = new DoubleThreeVisitor();
        var rewritten = (JitLambdaExpression<Func<string, int[], int>>)doubler.Visit(tree);
        Assert.NotSame(tree, rewritten);

        using var compiled = rewritten.Compile();
        int[] nums = [0, 10];
        // len("AB")=2 + 'A'=65 + slice('A')=65 + arr.Len=2 + arr[0]=6 + slice(arr[0])=6 + ForEach(6+10)=16
        Assert.Equal(2 + 65 + 65 + 2 + 6 + 6 + 16, compiled.Delegate("AB", nums));
        Assert.Equal(6, nums[0]);
    }

    private sealed class IdentityVisitor : JitExpressionVisitor;

    private sealed class DoubleThreeVisitor : JitExpressionVisitor
    {
        protected internal override JitExpression VisitConstant(JitConstantExpression node)
            => node.Type == JitType.Int32 && node.Int32Value == 3 ? JitExpression.Constant(6) : node;
    }
}
