using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Backends.Arm64;
using MicroJit.Backends.X64;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

/// <summary>
/// Comprehensive Phase 4 tests covering GC-safe managed reference-field writes (<see cref="IrOp.ObjStoreObj"/>),
/// covariance-checked reference-array element writes (<see cref="IrOp.WindowStoreObj"/>), aggressive generational
/// Gen 2 &lt;- Gen 0 GC write-barrier stress, embedded unmanaged struct-in-class zero-copy interop,
/// optimizer load/store invalidation, cross-arch x64/ARM64/Wasm + V8 validation, and IR verifier anti-forgery rules.
/// </summary>
public class WriteBarrierAndHybridInteropTests
{
    public static TheoryData<JitBackendKind> AllBackends => BackendTestData.AllBackends();

    public static TheoryData<JitBackendKind, OptimizationLevel> AllBackendsAndOptLevels()
    {
        var data = new TheoryData<JitBackendKind, OptimizationLevel>();
        foreach (var row in BackendTestData.AllBackends())
        {
            var backend = row.Data;
            foreach (var opt in new[]
            {
                OptimizationLevel.O0,
                OptimizationLevel.O1,
                OptimizationLevel.O2,
                OptimizationLevel.O3,
                OptimizationLevel.Os,
                OptimizationLevel.Oz,
            })
            {
                data.Add(backend, opt);
            }
        }
        return data;
    }

    // =========================================================================
    // Test Domain Types
    // =========================================================================

    private interface IAnimal { int Legs { get; } }
    private interface IDog : IAnimal { int BarkLevel { get; } }
    private interface ICat : IAnimal { int PurrLevel { get; } }

    private class Animal : IAnimal
    {
        public string Name = string.Empty;
        public int Legs => 4;
    }

    private class Dog : Animal, IDog
    {
        public int BarkLevel => 5;
    }

    private sealed class Puppy : Dog
    {
        public int AgeMonths;
    }

    private sealed class Cat : Animal, ICat
    {
        public int PurrLevel => 9;
    }

    private enum SampleColor : byte { Red = 1, Green = 2, Blue = 3 }

    private sealed class RefNode
    {
        public int Id;
        public string? Label;
        public RefNode? Next;
        public Animal? Pet;
        public IAnimal? InterfacePet;
        public object? Anything;
        public string[]? Tags;
        public readonly string? ReadOnlyLabel;

        public RefNode() { }
        public RefNode(string? readOnlyLabel) { ReadOnlyLabel = readOnlyLabel; }
    }

    private sealed class ChildPayload
    {
        public int Id;
        public long Checksum;
        public string Text = string.Empty;
    }

    private sealed class Gen2Container
    {
        public int SlotId;
        public ChildPayload? Child;
        public string? Note;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point2D
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Auto)]
    private struct AutoBounds
    {
        public byte Flags;
        public double Width;
        public int Id;
        public double Height;
        public readonly int FixedCode;

        public AutoBounds(int fixedCode)
        {
            Flags = 0;
            Width = 0;
            Id = 0;
            Height = 0;
            FixedCode = fixedCode;
        }
    }

    private struct NestedFrame
    {
        public int Tag;
        public Point2D Origin;
        public AutoBounds Bounds;
    }

    private struct ManagedStructWithRef
    {
        public int Code;
        public string Text;
    }

    private sealed class WidgetClass
    {
        public int WidgetId;
        public string? Name;
        public AutoBounds Bounds;
        public readonly AutoBounds FixedBounds;
        public NestedFrame Frame;

        public WidgetClass()
        {
            FixedBounds = new AutoBounds(77) { Width = 12.5, Height = 4.0, Id = 99, Flags = 3 };
        }

        public WidgetClass(int widgetId, AutoBounds fixedBounds)
        {
            WidgetId = widgetId;
            FixedBounds = fixedBounds;
        }
    }

    private sealed class CtorOnlyWidget
    {
        public AutoBounds Bounds;
        public readonly AutoBounds FixedBounds;

        public CtorOnlyWidget(AutoBounds bounds, AutoBounds fixedBounds)
        {
            Bounds = bounds;
            FixedBounds = fixedBounds;
        }
    }

    private sealed class WidgetEnvelope
    {
        public WidgetClass? Widget;
    }

    private static readonly JitField<RefNode, int> FNodeId = JitField.Class((RefNode n) => ref n.Id, "Id");
    private static readonly JitField<RefNode, string?> FNodeLabel = JitField.Class((RefNode n) => ref n.Label, "Label");
    private static readonly JitField<RefNode, RefNode?> FNodeNext = JitField.Class((RefNode n) => ref n.Next, "Next");
    private static readonly JitField<RefNode, Animal?> FNodePet = JitField.Class((RefNode n) => ref n.Pet, "Pet");
    private static readonly JitField<RefNode, IAnimal?> FNodeIfacePet = JitField.Class((RefNode n) => ref n.InterfacePet, "InterfacePet");
    private static readonly JitField<RefNode, object?> FNodeAnything = JitField.Class((RefNode n) => ref n.Anything, "Anything");
    private static readonly JitField<RefNode, string[]?> FNodeTags = JitField.Class((RefNode n) => ref n.Tags, "Tags");
    private static readonly JitField<RefNode, string?> FNodeRoLabel = JitField.ReadOnlyClass((RefNode n) => ref n.ReadOnlyLabel, "ReadOnlyLabel");

    private static readonly JitField<Gen2Container, ChildPayload?> FContChild = JitField.Class((Gen2Container c) => ref c.Child, "Child");
    private static readonly JitField<Gen2Container, string?> FContNote = JitField.Class((Gen2Container c) => ref c.Note, "Note");

    private static readonly JitField<Point2D, double> FPtX = JitField.Struct((ref Point2D p) => ref p.X, "X");
    private static readonly JitField<Point2D, double> FPtY = JitField.Struct((ref Point2D p) => ref p.Y, "Y");

    private static readonly JitField<AutoBounds, byte> FBoundsFlags = JitField.Struct((ref AutoBounds b) => ref b.Flags, "Flags");
    private static readonly JitField<AutoBounds, double> FBoundsWidth = JitField.Struct((ref AutoBounds b) => ref b.Width, "Width");
    private static readonly JitField<AutoBounds, int> FBoundsId = JitField.Struct((ref AutoBounds b) => ref b.Id, "Id");
    private static readonly JitField<AutoBounds, double> FBoundsHeight = JitField.Struct((ref AutoBounds b) => ref b.Height, "Height");
    private static readonly JitField<AutoBounds, int> FBoundsFixedCode = JitField.ReadOnlyStruct((in AutoBounds b) => ref b.FixedCode, "FixedCode");
    private static readonly JitStructLayout<AutoBounds> BoundsLayout = new(FBoundsFlags, FBoundsWidth, FBoundsId, FBoundsHeight);

    private static readonly JitField<NestedFrame, int> FFrameTag = JitField.Struct((ref NestedFrame f) => ref f.Tag, "Tag");
    private static readonly JitField<NestedFrame, Point2D> FFrameOrigin = JitField.NestedStruct((ref NestedFrame f) => ref f.Origin, "Origin");
    private static readonly JitField<NestedFrame, AutoBounds> FFrameBounds = JitField.NestedStruct((ref NestedFrame f) => ref f.Bounds, "Bounds");

    private static readonly JitField<WidgetClass, int> FWidgetId = JitField.Class((WidgetClass w) => ref w.WidgetId, "WidgetId");
    private static readonly JitField<WidgetClass, string?> FWidgetName = JitField.Class((WidgetClass w) => ref w.Name, "Name");
    private static readonly JitField<WidgetClass, AutoBounds> FWidgetBounds = JitField.ClassStruct((WidgetClass w) => ref w.Bounds, "Bounds");
    private static readonly JitField<WidgetClass, AutoBounds> FWidgetBoundsViaClass = JitField.Class((WidgetClass w) => ref w.Bounds, "BoundsViaClass");
    private static readonly JitField<WidgetClass, AutoBounds> FWidgetFixedBounds = JitField.ReadOnlyClassStruct((WidgetClass w) => ref w.FixedBounds, "FixedBounds");
    private static readonly JitField<WidgetClass, NestedFrame> FWidgetFrame = JitField.ClassStruct((WidgetClass w) => ref w.Frame, "Frame");
    private static readonly JitField<WidgetEnvelope, WidgetClass?> FEnvWidget = JitField.Class((WidgetEnvelope e) => ref e.Widget, "Widget");

    // =========================================================================
    // 1. Runtime Capabilities
    // =========================================================================

    [Fact]
    public void RuntimeCapabilities_WriteBarrierAndArrayCovarianceSupportedOn64BitNet8Plus()
    {
        if (IntPtr.Size == 8 && !OperatingSystem.IsBrowser())
        {
            Assert.True(ClrObjectLayout.IsWriteBarrierSupported, "Expected native cooperative write barrier support on 64-bit .NET");
            Assert.True(ClrObjectLayout.IsArrayCovarianceSupported, "Expected startup-verified array covariance probing on 64-bit .NET");
            if (JitCompiler.IsNativeJitSupported)
                Assert.True(BuiltInRuntimeHelpers.UsingNativeArrayWriteBarrierStub, "Expected native array write-barrier stub on supported JIT architecture");
        }
    }

    // =========================================================================
    // 2. Reference-Field Stores (ObjStoreObj) Across Backends & All Opt Levels
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackendsAndOptLevels))]
    public void ObjStoreObj_AllReferenceFieldKinds_NullFastPath_And_SelfCycles(JitBackendKind backend, OptimizationLevel opt)
    {
        var node = JitExpression.Parameter<RefNode>("node");
        var label = JitExpression.Parameter<string>("label");
        var dog = JitExpression.Parameter<Dog>("dog");
        var tags = JitExpression.Parameter<string[]>("tags");
        var clear = JitExpression.Parameter<bool>("clear");

        // Assign derived Dog -> Animal field, Dog -> IAnimal field, string -> object field, self-cycle, conditional null, and const null
        var mutator = JitExpression.Func<RefNode, string, Dog, string[], bool, RefNode>(
            JitExpression.Block(
                JitExpression.Assign(JitExpression.Field(node, FNodeLabel), JitExpression.Condition(clear, JitExpression.Null(), label)),
                JitExpression.Assign(JitExpression.Field(node, FNodePet), dog),
                JitExpression.Assign(JitExpression.Field(node, FNodeIfacePet), dog),
                JitExpression.Assign(JitExpression.Field(node, FNodeAnything), label),
                JitExpression.Assign(JitExpression.Field(node, FNodeTags), tags),
                JitExpression.IfThenElse(
                    clear,
                    JitExpression.Assign(JitExpression.Field(node, FNodeNext), JitExpression.Null()),
                    JitExpression.Assign(JitExpression.Field(node, FNodeNext), node)),
                JitExpression.Field(node, FNodeNext)),
            node, label, dog, tags, clear, "ref_field_mutate");

        using var compiled = mutator.Compile(new JitCompileOptions { Backend = backend, Optimization = opt });
        var fn = compiled.Delegate;

        var n = new RefNode { Id = 7 };
        var d = new Dog { Name = "Rex" };
        string[] t = ["alpha", "beta"];

        // Non-null stores + self-reference cycle
        var ret1 = fn(n, "hello", d, t, false);
        Assert.Same(n, ret1);
        Assert.Same(n, n.Next);
        Assert.Equal("hello", n.Label);
        Assert.Same(d, n.Pet);
        Assert.Same(d, n.InterfacePet);
        Assert.Equal("hello", n.Anything);
        Assert.Same(t, n.Tags);

        // Dynamic null + const-null fast path
        var ret2 = fn(n, "ignored", null!, null!, true);
        Assert.Null(ret2);
        Assert.Null(n.Next);
        Assert.Null(n.Label);
        Assert.Null(n.Pet);
        Assert.Null(n.InterfacePet);
        Assert.Equal("ignored", n.Anything);
        Assert.Null(n.Tags);

        // Null target traps cleanly
        BackendTestData.AssertTrap(TrapKind.NullReference, () => fn(null!, "x", d, t, false));

        // Steady-state 0 B allocation on NativeJit
        if (backend == JitBackendKind.NativeJit)
        {
            _ = fn(n, "warm", d, t, false);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                _ = fn(n, "warm", d, t, (i & 1) == 0);
            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0, after - before);
        }
    }

    [Fact]
    public void ObjStoreObj_CompileTimeTypeSafety_And_ConstNullFastPathCodeSize()
    {
        var node = JitExpression.Parameter<RefNode>("node");
        var cat = JitExpression.Parameter<Cat>("cat");
        var obj = JitExpression.Parameter<object>("obj");
        var untyped = JitExpression.Parameter(JitType.Object, "untyped");
        var dog = JitExpression.Parameter<Dog>("dog");

        // Reject ReadOnlyClass ObjectRef field
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(node, FNodeRoLabel), JitExpression.Null()));

        // Reject incompatible CLR types and untyped/object values into typed reference fields
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(node, FNodeLabel), cat));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(node, FNodeLabel), obj));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(node, FNodeLabel), untyped));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(node, FNodePet), untyped));

        // Allow narrowing via CheckExactType<string> and GuardType<Dog>, and allow anything into object field
        var narrowed = JitExpression.Assign(JitExpression.Field(node, FNodeLabel), JitExpression.CheckExactType(obj, JitTypeToken.String));
        Assert.Equal(JitType.Object, narrowed.Type);
        var toAny = JitExpression.Assign(JitExpression.Field(node, FNodeAnything), untyped);
        Assert.Equal(JitType.Object, toAny.Type);
        var guarded = JitExpression.Assign(
            JitExpression.Field(node, FNodePet),
            JitExpression.GuardType<Dog>(obj, d => d, JitExpression.Null()));
        Assert.Equal(JitType.Object, guarded.Type);

        // Verify ConstNullObj store emits smaller native leaf code than general non-null ObjStoreObj
        if (JitCompiler.IsNativeJitSupported)
        {
            var clearExpr = JitExpression.Action<RefNode>(
                JitExpression.Block(
                    JitExpression.Assign(JitExpression.Field(node, FNodePet), JitExpression.Null()),
                    JitExpression.Empty()),
                node, "clear_pet");
            var setExpr = JitExpression.Action<RefNode, Dog>(
                JitExpression.Block(
                    JitExpression.Assign(JitExpression.Field(node, FNodePet), dog),
                    JitExpression.Empty()),
                node, dog, "set_pet");

            using var cClear = clearExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 });
            using var cSet = setExpr.Compile(new JitCompileOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationLevel.O2 });
            Assert.True(
                cClear.Module.MachineCodeBytes < cSet.Module.MachineCodeBytes,
                $"Expected const-null fast path ({cClear.Module.MachineCodeBytes} B) to be smaller than write-barrier store ({cSet.Module.MachineCodeBytes} B)");
        }
    }

    // =========================================================================
    // 3. Reference-Array Element Stores (WindowStoreObj / ArraySet<T>) & Covariance
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackendsAndOptLevels))]
    public void ArraySet_ReferenceArray_InPlaceReverseAndNullStores(JitBackendKind backend, OptimizationLevel opt)
    {
        var arr = JitExpression.Parameter<string[]>("arr");
        var lo = JitExpression.Variable<int>("lo");
        var hi = JitExpression.Variable<int>("hi");
        var tmp = JitExpression.Variable<string>("tmp");

        var reverseExpr = JitExpression.Action<string[]>(
            JitExpression.Block(
                [lo, hi, tmp],
                JitExpression.Assign(lo, 0),
                JitExpression.Assign(hi, JitExpression.ArrayLength<string>(arr) - 1),
                JitExpression.While(
                    JitExpression.LessThan(lo, hi),
                    JitExpression.Block(
                        JitExpression.Assign(tmp, JitExpression.ArrayGet<string>(arr, lo)),
                        JitExpression.ArraySet<string>(arr, lo, JitExpression.ArrayGet<string>(arr, hi)),
                        JitExpression.ArraySet<string>(arr, hi, tmp),
                        JitExpression.PreIncrementAssign(lo),
                        JitExpression.PreDecrementAssign(hi)),
                    fuelPerIteration: 0)),
            arr, "reverse_strings");

        using var compiled = reverseExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = opt });
        var fn = compiled.Delegate;

        string?[] data = ["one", null, "three", "four", "five"];
        fn(data!);
        Assert.Equal(["five", "four", "three", null, "one"], data);

        // Reverse back
        fn(data!);
        Assert.Equal(["one", null, "three", "four", "five"], data);

        // Empty and single-element arrays
        fn([]);
        string[] single = ["solo"];
        fn(single);
        Assert.Equal(["solo"], single);

        // Null array traps
        BackendTestData.AssertTrap(TrapKind.NullReference, () => fn(null!));

        // 0 B allocation on NativeJit
        if (backend == JitBackendKind.NativeJit)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 500; i++)
                fn(data!);
            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0, after - before);
        }
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void ArraySet_CovarianceMatrix_EnforcesClrAssignabilityAndPreservesSlotOnTrap(JitBackendKind backend)
    {
        // 3a. Animal[] backed by Dog[]
        {
            var arr = JitExpression.Parameter<Animal[]>("arr");
            var idx = JitExpression.Parameter<int>("idx");
            var val = JitExpression.Parameter<Animal>("val");
            var setAnimal = JitExpression.Action<Animal[], int, Animal>(
                JitExpression.ArraySet<Animal>(arr, idx, val),
                arr, idx, val, "set_animal");

            using var compiled = setAnimal.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
            var fn = compiled.Delegate;

            var d0 = new Dog { Name = "D0" };
            var d1 = new Dog { Name = "D1" };
            var puppy = new Puppy { Name = "Pup", AgeMonths = 3 };
            var cat = new Cat { Name = "Whiskers" };
            var baseAnimal = new Animal { Name = "Generic" };

            Animal[] covariantDogs = new Dog[] { d0, d1, d0, d1 };

            // Exact & derived & null succeed
            fn(covariantDogs, 0, d1);
            Assert.Same(d1, covariantDogs[0]);
            fn(covariantDogs, 1, puppy);
            Assert.Same(puppy, covariantDogs[1]);
            fn(covariantDogs, 2, null!);
            Assert.Null(covariantDogs[2]);

            // Sibling Cat and base Animal MUST trap TypeMismatch and leave slot untouched!
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(covariantDogs, 0, cat));
            Assert.Same(d1, covariantDogs[0]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(covariantDogs, 1, baseAnimal));
            Assert.Same(puppy, covariantDogs[1]);

            // Out-of-bounds traps BufferOutOfBounds
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => fn(covariantDogs, -1, d0));
            BackendTestData.AssertTrap(TrapKind.BufferOutOfBounds, () => fn(covariantDogs, 4, d0));
        }

        // 3b. object[] backed by string[], ValueType[], Enum[], and object[]
        {
            var arr = JitExpression.Parameter<object[]>("arr");
            var idx = JitExpression.Parameter<int>("idx");
            var val = JitExpression.Parameter<object>("val");
            var setObj = JitExpression.Action<object[], int, object>(
                JitExpression.ArraySet<object>(arr, idx, val),
                arr, idx, val, "set_obj");

            using var compiled = setObj.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
            var fn = compiled.Delegate;

            object[] strAsObj = new string[] { "init", "keep" };
            fn(strAsObj, 0, "updated");
            Assert.Equal("updated", strAsObj[0]);
            fn(strAsObj, 1, null!);
            Assert.Null(strAsObj[1]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(strAsObj, 0, new Dog()));
            Assert.Equal("updated", strAsObj[0]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(strAsObj, 0, new object()));
            Assert.Equal("updated", strAsObj[0]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(strAsObj, 0, new int[2]));
            Assert.Equal("updated", strAsObj[0]);

            // Genuine object[] accepts any reference or boxed value
            object[] realObj = new object[2];
            var dog = new Dog();
            fn(realObj, 0, "hi");
            fn(realObj, 1, dog);
            Assert.Equal("hi", realObj[0]);
            Assert.Same(dog, realObj[1]);

            // ValueType[] and Enum[] reference arrays (ECMA-335 ValueType/Enum edge cases!)
            object[] vtArr = new ValueType[2];
            fn(vtArr, 0, 42);
            fn(vtArr, 1, SampleColor.Blue);
            Assert.Equal(42, vtArr[0]);
            Assert.Equal(SampleColor.Blue, vtArr[1]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(vtArr, 0, "not-a-valuetype"));
            Assert.Equal(42, vtArr[0]);

            object[] enumArr = new Enum[2];
            fn(enumArr, 0, SampleColor.Green);
            Assert.Equal(SampleColor.Green, enumArr[0]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(enumArr, 0, 42));
            Assert.Equal(SampleColor.Green, enumArr[0]);
        }

        // 3c. Interface array covariance: IAnimal[] backed by IDog[]
        {
            var arr = JitExpression.Parameter<IAnimal[]>("arr");
            var idx = JitExpression.Parameter<int>("idx");
            var val = JitExpression.Parameter<IAnimal>("val");
            var setIface = JitExpression.Action<IAnimal[], int, IAnimal>(
                JitExpression.ArraySet<IAnimal>(arr, idx, val),
                arr, idx, val, "set_iface");

            using var compiled = setIface.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
            var fn = compiled.Delegate;

            var d = new Dog { Name = "Spot" };
            var p = new Puppy { Name = "Tiny" };
            var c = new Cat { Name = "Mittens" };
            IAnimal[] dogIfaces = new IDog[] { d, d };

            fn(dogIfaces, 0, p);
            Assert.Same(p, dogIfaces[0]);
            fn(dogIfaces, 1, null!);
            Assert.Null(dogIfaces[1]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fn(dogIfaces, 0, c));
            Assert.Same(p, dogIfaces[0]);
        }

        // 3d. Nested jagged array covariance: object[][] rejects int[] while accepting string[], Animal[][] backed by Dog[][]
        {
            var arr = JitExpression.Parameter<object[][]>("arr");
            var idx = JitExpression.Parameter<int>("idx");
            var val = JitExpression.Parameter<object>("val");
            var setJagged = JitExpression.Action<object[][], int, object>(
                JitExpression.ArraySet<object[]>(arr, idx, val),
                arr, idx, val, "set_jagged_obj");

            using var cObjJagged = setJagged.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
            var fnJagged = cObjJagged.Delegate;

            var outerObj = new object[2][];
            var strInner = new[] { "ok" };
            var dogInner = new[] { new Dog() };
            fnJagged(outerObj, 0, strInner);
            fnJagged(outerObj, 1, dogInner);
            Assert.Same(strInner, outerObj[0]);
            Assert.Same(dogInner, outerObj[1]);

            // int[] is NOT covariant with object[] in CLR!
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fnJagged(outerObj, 0, new int[] { 1, 2 }));
            Assert.Same(strInner, outerObj[0]);

            // Animal[][] backed by Dog[][]
            var aArr = JitExpression.Parameter<Animal[][]>("aArr");
            var aVal = JitExpression.Parameter<Animal[]>("aVal");
            var setAnimalJagged = JitExpression.Action<Animal[][], int, Animal[]>(
                JitExpression.ArraySet<Animal[]>(aArr, idx, aVal),
                aArr, idx, aVal, "set_jagged_animal");

            using var cAnimalJagged = setAnimalJagged.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
            var fnAnimalJagged = cAnimalJagged.Delegate;

            Animal[][] dogRows = new Dog[2][];
            var puppyRow = new[] { new Puppy() };
            var catRow = new[] { new Cat() };
            fnAnimalJagged(dogRows, 0, dogInner);
            fnAnimalJagged(dogRows, 1, puppyRow);
            Assert.Same(dogInner, dogRows[0]);
            Assert.Same(puppyRow, dogRows[1]);
            BackendTestData.AssertTrap(TrapKind.TypeMismatch, () => fnAnimalJagged(dogRows, 0, catRow));
            Assert.Same(dogInner, dogRows[0]);
        }
    }

    // =========================================================================
    // 4. Aggressive Generational GC Write-Barrier Stress (Gen 2 <- Gen 0 + Compacting GC)
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void GenerationalGcStress_Gen2ContainersAndArraysFilledWithGen0ChildrenSurviveCompactingGc(JitBackendKind backend)
    {
        const int Count = 1024;
        const int Rounds = 6;

        // Allocate long-lived containers and reference array and force promotion to Gen 2
        var containers = new Gen2Container[Count];
        var arraySlots = new ChildPayload?[Count];
        for (int i = 0; i < Count; i++)
            containers[i] = new Gen2Container { SlotId = i };

        ForcePromoteToGen2(containers, containers[0], containers[Count - 1], arraySlots);
        Assert.Equal(2, GC.GetGeneration(containers));
        Assert.Equal(2, GC.GetGeneration(containers[0]));
        Assert.Equal(2, GC.GetGeneration(containers[Count - 1]));
        Assert.Equal(2, GC.GetGeneration(arraySlots));

        var pCont = JitExpression.Parameter<Gen2Container>("c");
        var pChild = JitExpression.Parameter<ChildPayload>("child");
        var pNote = JitExpression.Parameter<string>("note");
        var setFieldsExpr = JitExpression.Action<Gen2Container, ChildPayload, string>(
            JitExpression.Block(
                JitExpression.Assign(JitExpression.Field(pCont, FContChild), pChild),
                JitExpression.Assign(JitExpression.Field(pCont, FContNote), pNote),
                JitExpression.Empty()),
            pCont, pChild, pNote, "gc_stress_set_fields");

        var pArr = JitExpression.Parameter<ChildPayload[]>("arr");
        var pIdx = JitExpression.Parameter<int>("idx");
        var setElemExpr = JitExpression.Action<ChildPayload[], int, ChildPayload>(
            JitExpression.ArraySet<ChildPayload>(pArr, pIdx, pChild),
            pArr, pIdx, pChild, "gc_stress_set_elem");

        var swapArrExpr = JitExpression.Action<ChildPayload[], int, int>(
            JitExpression.Block(
                [pChild],
                JitExpression.Assign(pChild, JitExpression.ArrayGet<ChildPayload>(pArr, pIdx)),
                JitExpression.ArraySet<ChildPayload>(pArr, pIdx, JitExpression.ArrayGet<ChildPayload>(pArr, pIdx + 1)),
                JitExpression.ArraySet<ChildPayload>(pArr, pIdx + 1, pChild)),
            pArr, pIdx, JitExpression.Parameter<int>("unused"), "gc_stress_swap");

        using var cSetFields = setFieldsExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        using var cSetElem = setElemExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });
        using var cSwap = swapArrExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 });

        var fnSetFields = cSetFields.Delegate;
        var fnSetElem = cSetElem.Delegate;
        var fnSwap = cSwap.Delegate;

        for (int round = 1; round <= Rounds; round++)
        {
            // Fill Gen 2 containers & array with brand-new Gen 0 children & non-interned strings,
            // keeping NO managed stack/local array pointing to the children!
            AllocateAndWriteGen0Round(containers, arraySlots!, fnSetFields, fnSetElem, fnSwap, round);

            // Churn Gen 0 aggressively and trigger Gen 0, Gen 1, and compacting Gen 2 GCs
            AllocateGarbageNoise(round);
            GC.Collect(0, GCCollectionMode.Forced, blocking: true, compacting: true);
            AllocateGarbageNoise(round + 100);
            GC.Collect(1, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            // Verify every single Gen 2 -> Gen 0 edge survived compaction with 100% intact data
            for (int i = 0; i < Count; i++)
            {
                var c = containers[i];
                if ((i & 31) == 0 && (round & 1) == 0)
                {
                    Assert.Null(c.Child);
                    Assert.Null(c.Note);
                }
                else
                {
                    int expectedId = round * 100_000 + i;
                    long expectedChecksum = (long)expectedId * 1_000_003L + round;
                    Assert.NotNull(c.Child);
                    Assert.Equal(expectedId, c.Child!.Id);
                    Assert.Equal(expectedChecksum, c.Child.Checksum);
                    Assert.Equal($"r{round}-c{i}", c.Child.Text);
                    Assert.Equal($"note-{round}-{i}", c.Note);
                }

                // Adjacent pairs (2k, 2k+1) were swapped via WindowStoreObj
                int origIdx = i ^ 1;
                int expectedArrId = round * 200_000 + origIdx;
                var slot = arraySlots[i];
                Assert.NotNull(slot);
                Assert.Equal(expectedArrId, slot!.Id);
                Assert.Equal((long)expectedArrId * 997L, slot.Checksum);
                Assert.Equal($"arr-{round}-{origIdx}", slot.Text);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForcePromoteToGen2(params object[] roots)
    {
        for (int attempt = 0; attempt < 24; attempt++)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();

            bool allGen2 = true;
            for (int r = 0; r < roots.Length; r++)
            {
                if (GC.GetGeneration(roots[r]) < 2)
                {
                    allGen2 = false;
                    break;
                }
            }
            if (allGen2)
                return;

            if (attempt >= 2)
                Thread.Sleep(1);
            else
                Thread.Yield();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateAndWriteGen0Round(
        Gen2Container[] containers,
        ChildPayload[] arraySlots,
        Action<Gen2Container, ChildPayload, string> fnSetFields,
        Action<ChildPayload[], int, ChildPayload> fnSetElem,
        Action<ChildPayload[], int, int> fnSwap,
        int round)
    {
        for (int i = 0; i < containers.Length; i++)
        {
            if ((i & 31) == 0 && (round & 1) == 0)
            {
                fnSetFields(containers[i], null!, null!);
            }
            else
            {
                int id = round * 100_000 + i;
                var child = new ChildPayload
                {
                    Id = id,
                    Checksum = (long)id * 1_000_003L + round,
                    Text = string.Create(null, $"r{round}-c{i}"),
                };
                string note = string.Create(null, $"note-{round}-{i}");
                fnSetFields(containers[i], child, note);
            }

            int arrId = round * 200_000 + i;
            var arrChild = new ChildPayload
            {
                Id = arrId,
                Checksum = (long)arrId * 997L,
                Text = string.Create(null, $"arr-{round}-{i}"),
            };
            fnSetElem(arraySlots, i, arrChild);
        }

        // Swap every adjacent pair (0<->1, 2<->3, ...) inside the Gen 2 array
        for (int i = 0; i < arraySlots.Length; i += 2)
            fnSwap(arraySlots, i, 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateGarbageNoise(int seed)
    {
        long acc = 0;
        for (int i = 0; i < 4000; i++)
        {
            var tmp = new byte[128 + ((i + seed) & 63)];
            tmp[0] = (byte)(i + seed);
            acc += tmp[0];
        }
        GC.KeepAlive(acc);
    }

    // =========================================================================
    // 5. Embedded Struct-Inside-Class & Multi-Level Nested Struct Zero-Copy Interop
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackendsAndOptLevels))]
    public void EmbeddedStructInClass_ChainedFieldAndSubField_DirectZeroCopyReadWriteAndCompoundOps(JitBackendKind backend, OptimizationLevel opt)
    {
        // Both ClassStruct and NET8+ Class<TClass, TStruct> produce identical offsets
        Assert.Equal(FWidgetBounds.ByteOffset, FWidgetBoundsViaClass.ByteOffset);
        Assert.Equal(JitFieldStorageKind.Struct, FWidgetBounds.StorageKind);
        Assert.Equal(JitType.Struct, FWidgetBounds.JitType);
        Assert.Equal(Unsafe.SizeOf<AutoBounds>(), FWidgetBounds.ByteSize);

        // Pre-composed SubField descriptors (single-level & 2-level nesting!)
        var fComposedWidth = FWidgetBounds.SubField(FBoundsWidth);
        var fComposedOriginX = FWidgetFrame.SubField(FFrameOrigin).SubField(FPtX);
        var fComposedFrameH = FWidgetFrame.SubField(FFrameBounds).SubField(FBoundsHeight);
        var fComposedFixedW = FWidgetFixedBounds.SubField(FBoundsWidth);
        Assert.True(fComposedFixedW.IsReadOnly);
        Assert.False(fComposedWidth.IsReadOnly);
        Assert.Equal(FWidgetBounds.ByteOffset + FBoundsWidth.ByteOffset, fComposedWidth.ByteOffset);
        Assert.Equal(FWidgetFrame.ByteOffset + FFrameOrigin.ByteOffset + FPtX.ByteOffset, fComposedOriginX.ByteOffset);

        // Chained JitExpression.Field(Field(...)) on class -> AutoBounds AND class -> NestedFrame -> Point2D/AutoBounds,
        // plus nested class -> Widget -> Bounds -> Width!
        var env = JitExpression.Parameter<WidgetEnvelope>("env");
        var scale = JitExpression.Parameter<double>("scale");

        var widgetExpr = JitExpression.Field(env, FEnvWidget);
        var boundsExpr = JitExpression.Field(widgetExpr, FWidgetBounds);
        var frameExpr = JitExpression.Field(widgetExpr, FWidgetFrame);
        var originExpr = JitExpression.Field(frameExpr, FFrameOrigin);
        var frameBoundsExpr = JitExpression.Field(frameExpr, FFrameBounds);

        var mutateAndCompute = JitExpression.Func<WidgetEnvelope, double, double>(
            JitExpression.Block(
                JitExpression.MultiplyAssign(JitExpression.Field(boundsExpr, FBoundsWidth), scale),
                JitExpression.AddAssign(JitExpression.Field(boundsExpr, FBoundsHeight), 3.0),
                JitExpression.PreIncrementAssign(JitExpression.Field(boundsExpr, FBoundsId)),
                JitExpression.Assign(JitExpression.Field(boundsExpr, FBoundsFlags), JitExpression.Constant(5)),
                JitExpression.AddAssign(JitExpression.Field(originExpr, FPtX), 10.5),
                JitExpression.SubtractAssign(JitExpression.Field(originExpr, FPtY), 2.5),
                JitExpression.MultiplyAssign(JitExpression.Field(frameBoundsExpr, FBoundsHeight), scale),
                // Read back via both chained Field and SubField descriptors
                JitExpression.Field(widgetExpr, fComposedWidth)
                    + JitExpression.Field(boundsExpr, FBoundsHeight)
                    + JitExpression.Convert(JitExpression.Field(boundsExpr, FBoundsId), JitType.Double)
                    + JitExpression.Convert(JitExpression.Field(boundsExpr, FBoundsFlags), JitType.Double)
                    + JitExpression.Field(widgetExpr, fComposedOriginX)
                    + JitExpression.Field(originExpr, FPtY)
                    + JitExpression.Field(widgetExpr, fComposedFrameH)
                    + JitExpression.Field(widgetExpr, fComposedFixedW)
                    + JitExpression.Convert(JitExpression.Field(JitExpression.Field(widgetExpr, FWidgetFixedBounds), FBoundsFixedCode), JitType.Double)),
            env, scale, "embedded_struct_chain");

        using var compiled = mutateAndCompute.Compile(new JitCompileOptions { Backend = backend, Optimization = opt });
        var w = new WidgetClass
        {
            WidgetId = 1,
            Bounds = new AutoBounds(1) { Width = 4.0, Height = 5.0, Id = 10, Flags = 1 },
            Frame = new NestedFrame
            {
                Tag = 2,
                Origin = new Point2D { X = 1.5, Y = 8.5 },
                Bounds = new AutoBounds(2) { Height = 6.0 },
            },
        };
        var e = new WidgetEnvelope { Widget = w };

        double res = compiled.Delegate(e, 2.0);
        // After mutation:
        // Bounds.Width = 8.0, Bounds.Height = 8.0, Bounds.Id = 11, Bounds.Flags = 5
        // Origin.X = 12.0, Origin.Y = 6.0, Frame.Bounds.Height = 12.0
        // FixedBounds.Width = 12.5, FixedBounds.FixedCode = 77
        Assert.Equal(8.0, w.Bounds.Width);
        Assert.Equal(8.0, w.Bounds.Height);
        Assert.Equal(11, w.Bounds.Id);
        Assert.Equal((byte)5, w.Bounds.Flags);
        Assert.Equal(12.0, w.Frame.Origin.X);
        Assert.Equal(6.0, w.Frame.Origin.Y);
        Assert.Equal(12.0, w.Frame.Bounds.Height);
        Assert.Equal(8.0 + 8.0 + 11.0 + 5.0 + 12.0 + 6.0 + 12.0 + 12.5 + 77.0, res, 12);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public void EmbeddedStructInClass_WholeStructTransfersWithStructVariable_NewStruct_And_BufferWindow(JitBackendKind backend)
    {
        // 5a. Class embedded struct -> StructVariable -> mutate promoted locals -> StoreStruct back into another Widget (and self-alias)
        var src = JitExpression.Parameter<WidgetClass>("src");
        var dst = JitExpression.Parameter<WidgetClass>("dst");
        var localB = JitExpression.StructVariable<AutoBounds>("localB");

        var transferExpr = JitExpression.Action<WidgetClass, WidgetClass>(
            JitExpression.Block(
                [localB],
                JitExpression.Assign(localB, JitExpression.Field(src, FWidgetBounds)),
                JitExpression.MultiplyAssign(JitExpression.Field(localB, FBoundsWidth), 3.0),
                JitExpression.AddAssign(JitExpression.Field(localB, FBoundsId), 100),
                JitExpression.StoreStruct(JitExpression.Field(dst, FWidgetBounds), localB, BoundsLayout)),
            src, dst, "transfer_embedded_struct");

        using (var compiled = transferExpr.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            var w1 = new WidgetClass { Bounds = new AutoBounds(0) { Flags = 7, Width = 5.0, Id = 42, Height = 9.5 } };
            var w2 = new WidgetClass();
            compiled.Delegate(w1, w2);
            Assert.Equal((byte)7, w2.Bounds.Flags);
            Assert.Equal(15.0, w2.Bounds.Width);
            Assert.Equal(142, w2.Bounds.Id);
            Assert.Equal(9.5, w2.Bounds.Height);
            // Source untouched
            Assert.Equal(5.0, w1.Bounds.Width);
            Assert.Equal(42, w1.Bounds.Id);
        }

        // 5b. Assign NewStruct<AutoBounds> directly into embedded struct field + copy embedded->embedded (with aliasing)
        var initAndAlias = JitExpression.Action<WidgetClass, WidgetClass>(
            JitExpression.Block(
                JitExpression.Assign(
                    JitExpression.Field(src, FWidgetBounds),
                    JitExpression.NewStruct<AutoBounds>(
                        (FBoundsFlags, JitExpression.Constant(9)),
                        (FBoundsWidth, JitExpression.Constant(21.5)),
                        (FBoundsId, JitExpression.Constant(33)),
                        (FBoundsHeight, JitExpression.Constant(4.25)))),
                JitExpression.StoreStruct(
                    JitExpression.Field(dst, FWidgetBounds),
                    JitExpression.Field(src, FWidgetBounds),
                    BoundsLayout)),
            src, dst, "init_and_copy_embedded");

        using (var compiled = initAndAlias.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            var w = new WidgetClass();
            compiled.Delegate(w, w); // self-alias!
            Assert.Equal((byte)9, w.Bounds.Flags);
            Assert.Equal(21.5, w.Bounds.Width);
            Assert.Equal(33, w.Bounds.Id);
            Assert.Equal(4.25, w.Bounds.Height);
        }

        // 5c. Bidirectional Class embedded struct <-> unmanaged Span<AutoBounds> window!
        var buf = new BufferId(0);
        var copyClassToSpan = JitExpression.Lambda(
            "class_to_span",
            JitExpression.UsingStruct<AutoBounds>(buf, writable: true, win =>
                JitExpression.StoreStruct(win, JitExpression.Field(src, FWidgetBounds), BoundsLayout)),
            src);

        using (var compiled = copyClassToSpan.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            var w = new WidgetClass { Bounds = new AutoBounds(0) { Flags = 11, Width = 88.5, Id = 7, Height = 19.25 } };
            AutoBounds destStruct = default;
            Span<AutoBounds> span = MemoryMarshal.CreateSpan(ref destStruct, 1);
            using var handle = compiled.CreateHandle();
            handle.InvokeWithBytesAndObject(MemoryMarshal.AsBytes(span), w);
            Assert.Equal((byte)11, destStruct.Flags);
            Assert.Equal(88.5, destStruct.Width);
            Assert.Equal(7, destStruct.Id);
            Assert.Equal(19.25, destStruct.Height);
        }

        // 5d. Sample-based ClassStruct / ReadOnlyClassStruct for classes without parameterless constructors
        var sampleCtorOnly = new CtorOnlyWidget(
            new AutoBounds(1) { Width = 3.0, Height = 4.0 },
            new AutoBounds(2) { Width = 9.0, Height = 10.0 });
        var fCtorBounds = JitField.ClassStruct(sampleCtorOnly, c => ref c.Bounds, "Bounds");
        var fCtorFixed = JitField.ReadOnlyClassStruct(sampleCtorOnly, c => ref c.FixedBounds, "FixedBounds");
        var pCtor = JitExpression.Parameter<CtorOnlyWidget>("cw");

        var ctorSum = JitExpression.Func<CtorOnlyWidget, double>(
            JitExpression.Block(
                JitExpression.AddAssign(JitExpression.Field(JitExpression.Field(pCtor, fCtorBounds), FBoundsWidth), 2.0),
                JitExpression.Field(JitExpression.Field(pCtor, fCtorBounds), FBoundsWidth)
                    + JitExpression.Field(JitExpression.Field(pCtor, fCtorFixed), FBoundsHeight)),
            pCtor, "ctor_only_embedded");

        using (var compiled = ctorSum.Compile(new JitCompileOptions { Backend = backend, Optimization = OptimizationLevel.O2 }))
        {
            Assert.Equal(15.0, compiled.Delegate(sampleCtorOnly));
            Assert.Equal(5.0, sampleCtorOnly.Bounds.Width);
        }
    }

    [Fact]
    public void EmbeddedStruct_ValidationRejectsReadOnlyMutationsAndManagedStructs()
    {
        var w = JitExpression.Parameter<WidgetClass>("w");

        // Writing to ReadOnlyClassStruct field directly or through any chained subfield MUST fail
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(JitExpression.Field(w, FWidgetFixedBounds), FBoundsWidth), 1.0));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.AddAssign(JitExpression.Field(JitExpression.Field(w, FWidgetFixedBounds), FBoundsWidth), 1.0));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(w, FWidgetFixedBounds), JitExpression.NewStruct<AutoBounds>((FBoundsWidth, 1.0))));
        Assert.Throws<ArgumentException>(() =>
            JitExpression.StoreStruct(JitExpression.Field(w, FWidgetFixedBounds), JitExpression.NewStruct<AutoBounds>((FBoundsWidth, 1.0)), BoundsLayout));

        // Writing to a readonly subfield inside a mutable ClassStruct MUST fail
        Assert.Throws<ArgumentException>(() =>
            JitExpression.Assign(JitExpression.Field(JitExpression.Field(w, FWidgetBounds), FBoundsFixedCode), 5));

        // SubField on a non-struct field (ObjectRef) rejected
        var fAnimalName = JitField.Class((Animal a) => ref a.Name, "Name");
        Assert.Throws<ArgumentException>(() => FNodePet.SubField(fAnimalName!));

        // JitStructLayout rejects embedded struct fields (requires scalar leaves)
        Assert.Throws<ArgumentException>(() => new JitStructLayout<NestedFrame>(FFrameOrigin));

        // Class field with a managed struct containing references is rejected
        Assert.Throws<NotSupportedException>(() =>
            JitField.Class((ClassWithManagedStruct c) => ref c.Bad));
    }

    private sealed class ClassWithManagedStruct
    {
        public ManagedStructWithRef Bad;
    }

    // =========================================================================
    // 6. Optimizer CSE / Load-Store Invalidation Across ObjStoreObj & WindowStoreObj
    // =========================================================================

    [Theory]
    [MemberData(nameof(AllBackendsAndOptLevels))]
    public void Optimizer_InvalidatesObjLoadObjAndWindowLoadObjAcrossStores(JitBackendKind backend, OptimizationLevel opt)
    {
        // 6a. Load node.Label -> Store newLabel -> Load node.Label (must NOT CSE to old label!)
        var node = JitExpression.Parameter<RefNode>("node");
        var newLabel = JitExpression.Parameter<string>("newLabel");
        var beforeLen = JitExpression.Variable<int>("beforeLen");
        var afterLen = JitExpression.Variable<int>("afterLen");

        var fieldTest = JitExpression.Func<RefNode, string, int>(
            JitExpression.Block(
                [beforeLen, afterLen],
                JitExpression.Assign(beforeLen, JitExpression.StringLength(JitExpression.Field(node, FNodeLabel))),
                JitExpression.Assign(JitExpression.Field(node, FNodeLabel), newLabel),
                JitExpression.Assign(afterLen, JitExpression.StringLength(JitExpression.Field(node, FNodeLabel))),
                beforeLen * 100 + afterLen),
            node, newLabel, "cse_inval_obj_field");

        using (var compiled = fieldTest.Compile(new JitCompileOptions { Backend = backend, Optimization = opt }))
        {
            var n = new RefNode { Label = "ab" }; // len 2
            int r = compiled.Delegate(n, "abcdefg"); // len 7
            Assert.Equal(207, r);
        }

        // 6b. Load arr[0] -> ArraySet arr[0] = newStr -> Load arr[0] (must NOT CSE to old element!)
        var arr = JitExpression.Parameter<string[]>("arr");
        var arrTest = JitExpression.Func<string[], string, int>(
            JitExpression.Block(
                [beforeLen, afterLen],
                JitExpression.Assign(beforeLen, JitExpression.StringLength(JitExpression.ArrayGet<string>(arr, 0))),
                JitExpression.ArraySet<string>(arr, 0, newLabel),
                JitExpression.Assign(afterLen, JitExpression.StringLength(JitExpression.ArrayGet<string>(arr, 0))),
                beforeLen * 100 + afterLen),
            arr, newLabel, "cse_inval_ref_array");

        using (var compiled = arrTest.Compile(new JitCompileOptions { Backend = backend, Optimization = opt }))
        {
            string[] a = ["xyz"]; // len 3
            int r = compiled.Delegate(a, "12345678"); // len 8
            Assert.Equal(308, r);
        }
    }

    // =========================================================================
    // 7. Cross-Arch Codegen (x64 SysV/Win64, ARM64, Wasm + V8 Validate) & Stubs
    // =========================================================================

    [Fact]
    public void CrossArchCodegen_X64_Arm64_WasmV8_And_Stubs()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("phase4_cross_arch", IrType.F64, IrType.ObjPtr, IrType.ObjPtr, IrType.ObjPtr);
        var node = fn.CheckNotNull(fn.ArgObj(0));
        var arr = fn.CheckNotNull(fn.ArgObj(1));
        var val = fn.ArgObj(2);

        // Dynamic ObjStoreObj + ConstNullObj fast-path ObjStoreObj (including large >4095 offset for ARM64)
        fn.ObjStoreObj(node, FNodeLabel.ByteOffset, val);
        fn.ObjStoreObj(node, FNodeNext.ByteOffset, fn.ConstNullObj());
        fn.ObjStoreObj(node, 4120, val);
        fn.ObjStoreObj(node, 4128, fn.ConstNullObj());

        // Dynamic WindowStoreObj + ConstNullObj fast-path WindowStoreObj
        var strLayout = ClrObjectLayout.GetArrayLayout<string>();
        var win0 = fn.ObjSliceWindow(arr, fn.ConstI32(0), 1, strLayout.LengthOffset, strLayout.DataOffset, strLayout.ElementSize, writable: true, allowObjLoad: true);
        fn.WindowStoreObj(win0, 0, val);
        var win1 = fn.ObjSliceWindow(arr, fn.ConstI32(1), 1, strLayout.LengthOffset, strLayout.DataOffset, strLayout.ElementSize, writable: true, allowObjLoad: true);
        fn.WindowStoreObj(win1, 0, fn.ConstNullObj());

        // Embedded struct field load/store on object
        int wOff = FWidgetBounds.ByteOffset + FBoundsWidth.ByteOffset;
        var w = fn.ObjLoadF64(node, wOff);
        fn.ObjStoreF64(node, wOff, fn.Add(w, fn.ConstF64(1.0)));
        fn.Return(w);

        var ir = mb.Build(verify: true);

        foreach (var opt in new[]
        {
            OptimizationLevel.O0,
            OptimizationLevel.O1,
            OptimizationLevel.O2,
            OptimizationLevel.O3,
            OptimizationLevel.Os,
            OptimizationLevel.Oz,
        })
        {
            byte[] x64SysV = JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, optimization: opt);
            byte[] x64Win = JitCompiler.EmitX64MachineCode(ir, windowsAbi: true, optimization: opt);
            byte[] arm64 = JitCompiler.EmitArm64MachineCode(ir, opt);
            byte[] wasm = JitCompiler.EmitWasmModule(ir, opt);

            Assert.NotEmpty(x64SysV);
            Assert.NotEmpty(x64Win);
            Assert.NotEmpty(arm64);
            Assert.Equal(0, arm64.Length % 4);
            Assert.True(wasm.Length >= 8 && wasm[0] == 0x00 && wasm[1] == 0x61 && wasm[2] == 0x73 && wasm[3] == 0x6D);

            // Validate Wasm binary via V8 WebAssembly.validate if node is available
            ValidateWasmWithNode(wasm);
        }

        // Verify X64ScanStubs.Build across all 4 ABI/AVX combinations and Arm64ScanStubs.EmitStubsImage (8-param & 9-param)
        var covLayout = ClrObjectLayout.ArrayCovarianceLayout;
        if (covLayout.IsSupported)
        {
            foreach (bool winAbi in new[] { false, true })
            {
                foreach (bool avx2 in new[] { false, true })
                {
                    var x64Img = X64ScanStubs.Build(winAbi, avx2);
                    using (x64Img.CodeBlock)
                    {
                        Assert.True(x64Img.CodeBlock.CodeLength > 0);
                        Assert.True(x64Img.WriteBarrierArrayElem != 0);
                    }
                }
            }

            byte[] armImg9 = Arm64ScanStubs.EmitStubsImage(
                out int o1, out int o2, out int o3, out int o4, out int o5, out int o6, out int o7, out int o8, out int wbArrOff);
            Assert.NotEmpty(armImg9);
            Assert.Equal(0, armImg9.Length % 4);
            Assert.True(o1 >= 0 && o2 > 0 && o3 > 0 && o4 > 0 && o5 > 0 && o6 > 0 && o7 > 0 && o8 > 0);
            Assert.True(wbArrOff > 0);

            // Preserve 8-param overload compatibility
            byte[] armImg8 = Arm64ScanStubs.EmitStubsImage(
                out _, out _, out _, out _, out _, out _, out _, out _);
            Assert.Equal(armImg9.Length, armImg8.Length);
        }
    }

    private static void ValidateWasmWithNode(byte[] wasm)
    {
        try
        {
            var psi = new ProcessStartInfo("node", "-e \"const b = Buffer.from(process.argv[1], 'base64'); if (!WebAssembly.validate(b)) { console.error('WebAssembly.validate failed'); process.exit(1); }\" " + Convert.ToBase64String(wasm))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return;
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10_000);
            Assert.True(proc.ExitCode == 0, $"Emitted Phase 4 WebAssembly module failed WebAssembly.validate: {stderr}");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Node.js not installed in host environment; skip V8 validation
        }
    }

    // =========================================================================
    // 8. IR Verifier Security & Anti-Forgery Rules
    // =========================================================================

    [Fact]
    public void IrVerifier_EnforcesWriteBarrierAndAntiForgeryInvariants()
    {
        var strLayout = ClrObjectLayout.GetArrayLayout<string>();
        var intLayout = ClrObjectLayout.GetArrayLayout<int>();

        // 1. ObjStoreObj without dominating CheckNotNull
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("no_null_store", IrType.Void, IrType.ObjPtr, IrType.ObjPtr);
            fn.ObjStoreObj(fn.ArgObj(0), ClrObjectLayout.ObjectDataOffset, fn.ArgObj(1));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 2. ObjStoreObj inside object header (< ObjectDataOffset)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("header_store", IrType.Void, IrType.ObjPtr, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            fn.ObjStoreObj(nn, 0, fn.ArgObj(1));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 3. ObjStoreObj with unaligned offset
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("unaligned_store", IrType.Void, IrType.ObjPtr, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            fn.ObjStoreObj(nn, ClrObjectLayout.ObjectDataOffset + 1, fn.ArgObj(1));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 4. WindowStoreObj on read-only ObjSliceWindow (writable: false)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("ro_win_store_obj", IrType.Void, IrType.ObjPtr, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var win = fn.ObjSliceWindow(nn, fn.ConstI32(0), 1, strLayout.LengthOffset, strLayout.DataOffset, strLayout.ElementSize, writable: false, allowObjLoad: true);
            fn.WindowStoreObj(win, 0, fn.ArgObj(1));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 5. WindowStoreObj on primitive ObjSliceWindow (allowObjLoad: false)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("prim_win_store_obj", IrType.Void, IrType.ObjPtr, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var win = fn.ObjSliceWindow(nn, fn.ConstI32(0), 1, intLayout.LengthOffset, intLayout.DataOffset, intLayout.ElementSize, writable: true, allowObjLoad: false);
            fn.WindowStoreObj(win, 0, fn.ArgObj(1));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 6. WindowStoreObj on CheckBufWindow (unmanaged buffer)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("buf_win_store_obj", IrType.Void, IrType.ObjPtr);
            var win = fn.CheckBufWindow(new BufferId(0), fn.ConstI32(0), 16, writable: true);
            fn.WindowStoreObj(win, 0, fn.ArgObj(0));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 7. WindowStoreObj with unaligned offset inside reference-array window
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("unaligned_win_store_obj", IrType.Void, IrType.ObjPtr, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var win = fn.ObjSliceWindow(nn, fn.ConstI32(0), 2, strLayout.LengthOffset, strLayout.DataOffset, strLayout.ElementSize, writable: true, allowObjLoad: true);
            fn.WindowStoreObj(win, 1, fn.ArgObj(1));
            fn.Return();
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 8. Primitive WindowLoadI64 / WindowStoreU8 forbidden on allowObjLoad=true reference-array window
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("prim_load_on_ref_win", IrType.I64, IrType.ObjPtr);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            var win = fn.ObjSliceWindow(nn, fn.ConstI32(0), 1, strLayout.LengthOffset, strLayout.DataOffset, strLayout.ElementSize, writable: false, allowObjLoad: true);
            fn.Return(fn.WindowLoadI64(win, 0));
            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // 9. Hand-crafted decoy-array forgery: WindowStoreObj with Src2 != owning array of window Src0 MUST be rejected!
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("decoy_array_bypass", IrType.Void, IrType.ObjPtr, IrType.ObjPtr, IrType.ObjPtr);
            var realArr = fn.CheckNotNull(fn.ArgObj(0));
            var decoyArr = fn.CheckNotNull(fn.ArgObj(1));
            var win = fn.ObjSliceWindow(realArr, fn.ConstI32(0), 1, strLayout.LengthOffset, strLayout.DataOffset, strLayout.ElementSize, writable: true, allowObjLoad: true);
            fn.WindowStoreObj(win, 0, fn.ArgObj(2));
            fn.Return();

            var validMod = mb.Build(verify: true);
            var origFn = validMod.Functions[0];
            var forgedIns = origFn.Instructions.ToArray();
            for (int i = 0; i < forgedIns.Length; i++)
            {
                if (forgedIns[i].Op == IrOp.WindowStoreObj)
                {
                    // Forge Src2 to point to decoyArr (object[]) instead of realArr (string[])!
                    forgedIns[i] = forgedIns[i] with { Src2 = decoyArr.Id };
                }
            }
            var forgedFn = new IrFunction(origFn.Id, origFn.Name, origFn.Signature, origFn.Locals, forgedIns, origFn.ValueTypes, origFn.LabelCount, origFn.SwitchTables, origFn.CallArgs);
            var forgedMod = new IrModule([forgedFn], validMod.ConstData, validMod.ExpectedHelpers, validMod.TypeProfileSiteCount);
            Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(forgedMod));
        }

        // 10. Hand-crafted non-ObjPtr value forgery on ObjStoreObj MUST be rejected!
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("forge_obj_field", IrType.Void, IrType.ObjPtr, IrType.I64);
            var nn = fn.CheckNotNull(fn.ArgObj(0));
            fn.ObjStoreObj(nn, ClrObjectLayout.ObjectDataOffset, fn.ConstNullObj());
            fn.Return();

            var validMod = mb.Build(verify: true);
            var origFn = validMod.Functions[0];
            var forgedIns = origFn.Instructions.ToArray();
            int rawI64ArgId = fn.ArgI64(1).Id;
            for (int i = 0; i < forgedIns.Length; i++)
            {
                if (forgedIns[i].Op == IrOp.ObjStoreObj)
                {
                    forgedIns[i] = forgedIns[i] with { Src1 = rawI64ArgId };
                }
            }
            var forgedFn = new IrFunction(origFn.Id, origFn.Name, origFn.Signature, origFn.Locals, forgedIns, origFn.ValueTypes, origFn.LabelCount, origFn.SwitchTables, origFn.CallArgs);
            var forgedMod = new IrModule([forgedFn], validMod.ConstData, validMod.ExpectedHelpers, validMod.TypeProfileSiteCount);
            Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(forgedMod));
        }
    }
}
