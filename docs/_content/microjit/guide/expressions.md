---
title: Expression Trees API
description: Build and compile NativeAOT-safe C# expression trees with MicroJit.Expressions — a high-level AST inspired by System.Linq.Expressions that lowers to verified MicroJit IR.
---

Alongside the low-level `MicroJit.Ir` builder, MicroJit includes **`MicroJit.Expressions`** — a high-level, reflection-free expression tree AST modeled after `System.Linq.Expressions`.

Every node lives in its own `Jit`-prefixed hierarchy (`JitExpression`, `JitParameterExpression`, `JitBinaryExpression`, `JitLambdaExpression`, `JitType`, `JitExpressionVisitor`) so it can coexist in the same file as `System.Linq.Expressions` without `CS0104` ambiguities, while staying **100% NativeAOT-compatible** (zero `System.Reflection`, zero `MakeGenericType`, zero `Reflection.Emit`).

## Quick Start

```csharp
using MicroJit.Expressions;

var x = JitExpression.Parameter(JitType.Double, "x");
var y = JitExpression.Parameter(JitType.Double, "y");

// Supports both C# operator overloads and System.Linq.Expressions-style factories
var expr = JitExpression.Func<double, double, double>(
    JitExpression.Sqrt(x * x + y * y),
    x, y);

// Option 1: Explicit lifetime management + ExecutionSession for hot loops
using var compiled = expr.Compile();
double h1 = compiled.Delegate(3.0, 4.0); // 5.0

// Option 2: Standard .NET delegate directly (GC reclaims executable memory when collected)
Func<double, double, double> hypot = expr.CompileDelegate();
double h2 = hypot(5.0, 12.0); // 13.0
```

## Type System (`JitType`)

`MicroJit.Expressions` defines its own compact, reflection-free value type enum:

| `JitType` | C# Type | Lowered `IrType` | Notes |
| --- | --- | --- | --- |
| `JitType.Void` | `void` | `IrType.Void` | Statements, void blocks, `Action` lambdas |
| `JitType.Bool` | `bool` | `IrType.I32` (`0` / `1`) | First-class boolean type for comparisons, `AndAlso`, `OrElse`, `Not`, `Condition` |
| `JitType.Int32` | `int` | `IrType.I32` | Signed 32-bit integer (plus unsigned compare/shift helpers) |
| `JitType.Int64` | `long` | `IrType.I64` | Signed 64-bit integer |
| `JitType.Double` | `double` | `IrType.F64` | IEEE-754 double with hardware `Sqrt`, `Abs`, `Floor`, `Ceiling`, `Min`, `Max` and direct `libm` transcendentals (`Sin`, `Cos`, `Tan`, `Asin`, `Acos`, `Atan`, `Sinh`, `Cosh`, `Tanh`, `Exp`, `Log`, `Log10`, `Log2`, `Pow`, `Atan2`) |
| `JitType.BufferWindow` | *(scoped handle)* | `IrType.Ptr` | Lexically scoped hoisted buffer slice created by `UsingWindow`, `UsingStruct`, `UsingStructElement`, or `ForEachStruct` |
| `JitType.Struct` | Any `unmanaged` .NET `struct` | *(promoted scalars)* | Block-scoped local value type (`StructVariable<T>` / `NewStruct<T>`) physically promoted into independent scalar IR locals |
| `JitType.Object` | Any .NET reference type or delegate | `IrType.I64` | GC-safe generational handle (`0L` = `null`) backed by a per-call `HandleTable` |

Implicit conversions from `bool`, `int`, `long`, and `double` literals let you write `x * 2 + 1` or `JitExpression.LessThan(i, 10)` without repetitive `Constant(...)` calls. Use `JitExpression.Parameter<T>("name")` / `JitExpression.Variable<T>("name")` for any scalar, .NET reference type, or delegate, and `JitExpression.Null()` for a null `JitType.Object` handle. Equality operators (`==`, `!=`) are intentionally **not** overloaded so reference identity on `JitParameterExpression` and `JitLabelTarget` works just like `System.Linq.Expressions`.

## Interoperability with .NET Delegates & Objects

Compiled `MicroJit.Expressions` functions can accept **arbitrary .NET objects** (`string`, domain classes/records, collections) and **.NET delegates** (`Func<...>`, `Action<...>`, or even another MicroJit-compiled delegate) as parameters, pass them through native control flow and locals, invoke managed C# code from inside generated machine code, and return .NET objects back to C# — with **zero reflection** and **100% NativeAOT compatibility**.

### 1. Per-Call Delegate Parameters & .NET Objects

```csharp
sealed record Order(string Customer, double Subtotal, bool IsVip);
sealed record Receipt(string Label, double Total);

var order = JitExpression.Parameter<Order>("order");
var getDiscount = JitExpression.Parameter<Func<Order, double>>("getDiscount");

// Invoke a compile-time bound C# delegate (C# infers the generic type arguments)
var subtotal = JitExpression.Invoke((Order o) => o.Subtotal, order);

// Invoke a per-call delegate parameter supplied dynamically on every call
var finalTotal = subtotal * (1.0 - JitExpression.Invoke<Order, double>(getDiscount, order));

var makeReceipt = JitExpression.Invoke(
    (Order o, double total) => new Receipt(o.IsVip ? $"VIP:{o.Customer}" : o.Customer, total),
    order, finalTotal);

var body = JitExpression.Condition(
    JitExpression.Equal(order, JitExpression.Null()),
    JitExpression.Null(),
    makeReceipt);

using var compiled = JitExpression
    .Func<Order, Func<Order, double>, Receipt>(body, order, getDiscount)
    .Compile();

// Pass different C# lambdas or closures on every invocation:
Receipt? vip = compiled.Delegate(new Order("Ada", 200.0, true), o => o.IsVip ? 0.25 : 0.0);
// vip == Receipt { Label = "VIP:Ada", Total = 150.0 }

Receipt? none = compiled.Delegate(null!, _ => 0.0);
// none == null
```

### 2. Higher-Order Composition & Void Callbacks

Per-call callbacks work inside compiled loops (`For`, `While`, `Loop`) and can be either C# closures or **another MicroJit-compiled delegate**:

```csharp
var n = JitExpression.Parameter<int>("n");
var transform = JitExpression.Parameter<Func<int, int>>("f");
var i = JitExpression.Variable<int>("i");
var acc = JitExpression.Variable<int>("acc");

var sumMap = JitExpression.Func<int, Func<int, int>, int>(
    JitExpression.Block(
        [acc],
        JitExpression.For(
            i, 1, JitExpression.LessThanOrEqual(i, n), JitExpression.PreIncrementAssign(i),
            JitExpression.AddAssign(acc, JitExpression.Invoke<int, int>(transform, i))),
        acc),
    n, transform).CompileDelegate();

int squares = sumMap(5, x => x * x); // 55

// Pass a second MicroJit-compiled native delegate as the callback:
var xParam = JitExpression.Parameter<int>("x");
Func<int, int> jitCube = JitExpression.Func<int, int>(xParam * xParam * xParam, xParam).CompileDelegate();
int cubes = sumMap(5, jitCube); // 225
```

For `Action` callbacks passed as parameters, use `JitExpression.InvokeAction(cb)` through `JitExpression.InvokeAction<T1, T2, T3>(cb, a0, a1, a2)`. For compile-time bound delegates (no extra parameter slot required), `JitExpression.Invoke(callback, ...)` supports up to 4 arguments for both `Func` and `Action`.

### How It Stays NativeAOT-Safe & GC-Safe

- **Zero reflection**: Each generic `Invoke` / `Func` / `Action` factory captures strongly-typed marshaling logic at compile time and routes calls through MicroJit's single static `[UnmanagedCallersOnly]` helper trampoline (zero `DynamicInvoke`, zero `Marshal.GetFunctionPointerForDelegate`).
- **GC-safe generational handles**: Native code never sees raw managed pointers. Reference-type arguments and callbacks are stored in a thread-local pooled `HandleTable` for the duration of the call, passed through native registers/stack as opaque 64-bit handles (`0L` = `null`), and cleared automatically in `finally` — so GC compaction mid-callback is completely safe and no references can leak.
- **Clean exception unwinding**: Any managed exception thrown inside a callback (including `NullReferenceException` if a `null` delegate is invoked) unwinds the native frame cleanly and is rethrown to the C# caller with its original stack trace.
- **Zero overhead for pure scalar lambdas**: Lambdas whose parameters and return type are strictly `bool`/`int`/`long`/`double` use the zero-allocation `ExecuteScalar` (`SuppressGCTransition`) fast path; trap-free all-`double` lambdas (including direct `libm` transcendentals) automatically dispatch through the register-only Direct-F64 ABI (`XMM0..XMM3 → XMM0` / `D0..D3 → D0`).

## Blocks, Variables, Assignments & Short-Circuit Logic

```csharp
var n = JitExpression.Parameter(JitType.Int32, "n");
var sum = JitExpression.Variable(JitType.Int32, "sum");
var i = JitExpression.Variable(JitType.Int32, "i");

var sumEven = JitExpression.Func<int, int>(
    JitExpression.Block(
        [sum],
        JitExpression.For(
            i, 1,
            JitExpression.LessThanOrEqual(i, n),
            JitExpression.PreIncrementAssign(i),
            JitExpression.IfThen(
                JitExpression.AndAlso(
                    JitExpression.GreaterThan(i, 0),
                    JitExpression.Equal(i % 2, 0)),
                JitExpression.AddAssign(sum, i)),
            fuelPerIteration: 1),
        sum),
    n).CompileDelegate();

int total = sumEven(10); // 30
```

- **Lexical scoping & shadowing**: `Block` variables are zero-initialized on every entry (safe inside loops) and restore shadowed outer bindings on exit.
- **Short-circuiting**: `AndAlso` (`&&`) and `OrElse` (`||`) skip evaluating the right-hand side whenever the left-hand side decides the result.
- **Compound assignments & inc/dec**: `Assign`, `AddAssign`, `SubtractAssign`, `MultiplyAssign`, `DivideAssign`, `ModuloAssign`, `AndAssign`, `OrAssign`, `ExclusiveOrAssign`, `LeftShiftAssign`, `RightShiftAssign`, `PreIncrementAssign`, `PreDecrementAssign`, `PostIncrementAssign`, and `PostDecrementAssign` all work on block variables and lambda parameters.

## Loops, Switch, Goto/Label & Early Return

- **`Loop(body, breakLabel, continueLabel, fuelPerIteration)`**: Supports valued `breakLabel` targets (e.g. `JitExpression.Label(JitType.Int32, "result")` + `JitExpression.Break(breakLabel, value)`).
- **`While` / `For`**: Structured loops with optional `breakLabel`, `continueLabel`, and automatic `fuelPerIteration` sandboxing.
- **`Switch`**: Supports both statements and valued expressions, multiple keys per `SwitchCase(body, 1, 2, 3)`, and non-zero-based ranges. Dense ranges (span ≤ 256) automatically lower to an O(1) native jump table.
- **`Return(value)` & `Trap(kind, type)`**: Direct early return from the enclosing lambda or clean sandboxed runtime traps (`JitTrapException`).

## Multi-Function Programs, Recursion & Host Helpers

Use `JitProgramBuilder` when you need multiple functions, recursion, constant data / ASCII bitmaps, or managed C# host callbacks:

```csharp
var program = new JitProgramBuilder();
var hSin = program.AddHelper(Math.Sin, "sin");

var fib = program.DeclareFunction("fib", JitType.Int64, JitType.Int32);
var n = JitExpression.Parameter(JitType.Int32, "n");
program.DefineFunction(fib, JitExpression.Lambda(
    JitExpression.Condition(
        JitExpression.LessThanOrEqual(n, 1),
        JitExpression.Convert(n, JitType.Int64),
        JitExpression.Call(fib, n - 1) + JitExpression.Call(fib, n - 2)),
    n));

var x = JitExpression.Parameter(JitType.Double, "x");
program.DefineFunction("sin_plus_one", JitExpression.Lambda(
    JitExpression.Call(hSin, x) + 1.0,
    x));

using var module = program.Compile();
long f10 = module.GetFunction("fib").InvokeI64(10);                // 55
double s = module.GetFunction("sin_plus_one").InvokeF64(Math.PI / 2); // 2.0
```

## Memory-Safe Buffers, Hoisted Windows & SIMD Scans

`MicroJit.Expressions` exposes MicroJit's bounds-checked buffers, lexically scoped `UsingWindow` slices, and AVX2/SSE2 scan intrinsics directly:

```csharp
var buf = new BufferId(0);
var off = JitExpression.Parameter(JitType.Int32, "off");

// Validate an 8-byte writable slice once, then read & write with zero per-element bounds checks
var scaleInPlace = JitExpression.Lambda(
    "scale_in_place",
    JitExpression.UsingWindow(buf, off, byteLength: 8, writable: true, w =>
        JitExpression.Block(
            JitExpression.WindowStoreInt32(w, 4, JitExpression.WindowLoadInt32(w, 0) * 3),
            JitExpression.WindowLoadInt32(w, 4))),
    [off]);

using var compiled = scaleInPlace.Compile();
int result = compiled.InvokeInt32(myByteSpan, 4);
```

Because `UsingWindow` binds the `BufferWindow` parameter strictly within its callback scope, leaking a window handle out of scope is rejected statically during lowering and IR verification.

## Zero-Reflection .NET Struct Accessors & Physical Promotion

For hot loops over `unmanaged` .NET `struct` values and `Span<T>` / `ReadOnlySpan<T>` buffers, `MicroJit.Expressions` compiles typed field reads and writes straight into native register loads and stores — with **zero reflection**, **zero managed-transition overhead**, and **100% NativeAOT compatibility**.

### 1. Probing Runtime Field Offsets (`JitField.Struct`)

Define cached `static readonly` field descriptors once using a `ref`-returning (or `in` / `ref readonly`) lambda. MicroJit computes the exact runtime byte offset via `Unsafe.ByteOffset` against a stack sample, honoring `LayoutKind.Auto`, `LayoutKind.Sequential`, `LayoutKind.Explicit`, nested structs, alignment padding, and primitive-backed `enum`s on both CoreCLR and NativeAOT:

```csharp
struct OrderLine
{
    public double UnitPrice;
    public int Quantity;
    public bool IsTaxable;
}

struct Totals
{
    public double Net;
    public int Items;
}

static readonly JitField<OrderLine, double> FPrice   = JitField.Struct((ref OrderLine x) => ref x.UnitPrice, "UnitPrice");
static readonly JitField<OrderLine, int>    FQty     = JitField.Struct((ref OrderLine x) => ref x.Quantity, "Quantity");
static readonly JitField<OrderLine, bool>   FTaxable = JitField.Struct((ref OrderLine x) => ref x.IsTaxable, "IsTaxable");

static readonly JitField<Totals, double> FTotNet   = JitField.Struct((ref Totals t) => ref t.Net, "Net");
static readonly JitField<Totals, int>    FTotItems = JitField.Struct((ref Totals t) => ref t.Items, "Items");
```

### 2. Hoisted Struct Windows, `ForEachStruct<T>` & Physical Promotion

- **`UsingStruct<T>` / `UsingStructElement<T>`**: Validates bounds (and signed 32-bit stride overflow) once and binds a lexically scoped `BufferWindow` so every `JitExpression.Field(win, field)` read or compound write (`Assign`, `AddAssign`, `PreIncrementAssign`, etc.) emits a direct `[base + offset]` instruction with zero per-field bounds checks. Acyclic `UsingStruct` functions automatically run with `[SuppressGCTransition]`.
- **`ForEachStruct<T>`**: Emits a byte-offset stepped loop (`off += sizeof(T)`, zero multiplication per iteration) with optional `(index, elem)` binding, valued `Break`, `Continue`, and automatic `fuelPerIteration` sandboxing.
- **Physical Promotion (`StructVariable<T>` + `NewStruct<T>`)**: Inspired by RyuJIT struct physical promotion, local `StructVariable<T>` bindings are scalar-replaced during lowering into independent scalar IR locals (register-allocated with zero stack-frame struct copies). Pure scalar functions using `StructVariable<T>` remain eligible for the register-only Direct-F64 ABI and columnar AVX2/SSE2/NEON `InvokeBatch`.

```csharp
var buf = new BufferId(0);
var taxRate = JitExpression.Parameter<double>("taxRate");
var acc = JitExpression.StructVariable<Totals>("acc");

var scanExpr = JitExpression.Lambda(
    "order_totals",
    JitExpression.Block(
        [acc],
        JitExpression.ForEachStruct<OrderLine>(buf, writable: false, line =>
            JitExpression.Block(
                JitExpression.AddAssign(
                    JitExpression.Field(acc, FTotNet),
                    JitExpression.Field(line, FPrice)
                    * JitExpression.Convert(JitExpression.Field(line, FQty), JitType.Double)
                    * JitExpression.Condition(JitExpression.Field(line, FTaxable), 1.0 + taxRate, 1.0)),
                JitExpression.AddAssign(
                    JitExpression.Field(acc, FTotItems),
                    JitExpression.Field(line, FQty)))),
        JitExpression.Field(acc, FTotNet)),
    taxRate);

using var compiled = scanExpr.Compile();
using var handle = compiled.CreateHandle();

// Zero-allocation invocation pinning the ReadOnlySpan<OrderLine> directly to BufferId(0):
double total = handle.InvokeF64WithReadOnlySpan<OrderLine>(orderLines, BitConverter.DoubleToInt64Bits(0.0825));
```

For single structs, two-buffer pipelines (`ReadOnlySpan<TIn>` → `Span<TOut>`), and in-place mutations, use `InvokeDoubleWithReadOnlyStruct<T>(in value)` / `InvokeDoubleWithStruct<T>(ref value)`, `InvokeVoid<T>(Span<T>)`, `InvokeInt32<TRead, TWrite>(readSpan, writeSpan)`, or the corresponding `ExecutionHandle` / `ExecutionSession` / `CompiledFunction` `InvokeWithReadOnlySpan<T>`, `InvokeWithSpan<T>`, `InvokeWithReadOnlyStruct<T>`, `InvokeWithStruct<T>`, and `InvokeWithReadAndWriteSpans<TRead, TWrite>` overloads.

## Zero-Reflection .NET Class, String & Array Accessors

`MicroJit.Expressions` also compiles direct, GC-safe field reads, primitive field mutations, `string` reads, and `T[]` array loops over managed .NET reference types (`class`, `string`, `T[]`) straight into native x64/ARM64 machine code — with **zero reflection**, **zero hardcoded CLR internal offsets**, **zero managed-transition callbacks**, and **100% NativeAOT compatibility**.

### 1. Probing Runtime Class & Layout Offsets (`JitField.Class` & `ClrObjectLayout`)

- **`JitField.Class<TClass, TField>` / `JitField.ReadOnlyClass<TClass, TField>`**: Probes the exact runtime byte offset from the managed object reference address (`MethodTable*` / `EEType*` at `+0`) using `Unsafe.ByteOffset` across live sample instances, supporting primitives, `bool`, `enum`s, nested unmanaged struct scalar sub-fields (`c => ref c.Bounds.Width`), inheritance, and nested `ObjectRef` class/string/array references. For classes without a parameterless constructor, pass a sample instance to `JitField.Class(sample, c => ref c.Field)`.
- **Auto-properties on .NET 8+**: Pair `[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Prop>k__BackingField")]` with `JitField.Class` to access C# auto-property backing fields with zero reflection and full NativeAOT safety.
- **`ClrObjectLayout`**: Dynamically probes and caches `ObjectDataOffset`, `StringLengthOffset`, `StringFirstCharOffset`, and per-type `GetArrayLayout<T>()` offsets at startup with zero hardcoded CLR constants.

```csharp
sealed class Customer { public string Name { get; set; } = ""; }
sealed class OrderLine
{
    public Customer Customer = null!;
    public double UnitPrice;
    public int Quantity;
    public bool IsTaxable;
}

[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Name>k__BackingField")]
static extern ref string CustomerNameRef(Customer c);

static readonly JitField<Customer, string>    FCustName = JitField.Class((Customer c) => ref CustomerNameRef(c), "Name");
static readonly JitField<OrderLine, Customer> FCustomer = JitField.Class((OrderLine o) => ref o.Customer, "Customer");
static readonly JitField<OrderLine, double>   FPrice    = JitField.Class((OrderLine o) => ref o.UnitPrice, "UnitPrice");
static readonly JitField<OrderLine, int>      FQty      = JitField.Class((OrderLine o) => ref o.Quantity, "Quantity");
static readonly JitField<OrderLine, bool>     FTaxable  = JitField.Class((OrderLine o) => ref o.IsTaxable, "IsTaxable");
```

### 2. Direct Class Fields, Strings, Arrays & Cooperative-GC Execution

- **Null safety + GVN elimination**: Every dereference (`Field`, `StringLength`, `StringChar`, `ArrayLength`, `ArrayGet`, `ArraySet`, `ForEachArray`, or explicit `CheckNotNull`) is verified by `IrVerifier` to be dominated by a `CheckNotNull` instruction trapping cleanly with `TrapKind.NullReference`. At `O1+`, GVN collapses repeated null checks on the same object to a single check.
- **Zero-copy `string` & `T[]` slices**: `StringLength(s)`, `StringChar(s, i)`, `UsingStringSlice(s, start, count, win => ...)` (enabling 4-char `WindowLoadInt64` bulk UTF-16 reads), `ArrayLength<T>(a)`, `ArrayGet<T>(a, i)`, `ArraySet<T>(a, i, val)`, `UsingArraySlice<T>`, `UsingArrayElement<TStruct>`, and `ForEachArray<T>` lower to hoisted `ObjSliceWindow` range checks.
- **GC-sound cooperative execution**: Functions using direct managed object access automatically compile to cooperative no-GC `IrType.ObjPtr` mode (`[SuppressGCTransition]` with pinned root arguments and stack-rooted `ReturnObjectSlot` for returned objects), executing with **0 bytes allocated per call** via `Func<...>` delegates, `ExecutionHandle.Invoke*WithObject`, or `ExecutionSession.Invoke*WithObject` (including `InvokeWithCharsAndObject` for zero-copy template rendering directly into `Span<char>`).
- **GC write-barrier reference stores**: Assigning writable managed reference fields (`JitExpression.Assign(JitExpression.Field(obj, refField), newValue)`) and reference-type array elements (`JitExpression.ArraySet<T>(arr, index, newValue)`) routes non-null writes through the runtime's native card-table write barrier (`JIT_CheckedWriteBarrier` on CoreCLR / `RhpCheckedAssignRef` on NativeAOT), uses a zero-barrier fast path for `null` stores, and enforces full runtime CLR array covariance checks on reference-array writes (trapping cleanly with `TrapKind.TypeMismatch` instead of corrupting the heap when writing an incompatible object into a covariant array).
- **Embedded struct-inside-class zero-copy access**: Probe embedded unmanaged `TStruct` fields inside a class via `JitField.ClassStruct<TClass, TStruct>` / `JitField.ReadOnlyClassStruct<TClass, TStruct>` (or `JitField.Class<TClass, TStruct>` on .NET 8+), then read and mutate sub-fields directly at `classFieldOffset + structSubfieldOffset` with zero copying via `JitField.SubField`, chained `JitExpression.Field(JitExpression.Field(obj, structField), subField)` expressions, or `Assign`/`StoreStruct` transfers with physically-promoted `StructVariable<TStruct>` locals.
- **Cooperative-mode boundary**: Because direct object access runs inside a cooperative no-GC region without GC safepoints, combining `JitField.Class`/string/array accessors with arbitrary managed host helpers (`JitExpression.Invoke` / `AddHelper`) in the same function is disallowed.

```csharp
var linesParam = JitExpression.Parameter<OrderLine[]>("lines");
var total = JitExpression.Variable<double>("total");

var scanExpr = JitExpression.Func<OrderLine[], double>(
    JitExpression.Block(
        [total],
        JitExpression.ForEachArray<OrderLine>(linesParam, line =>
            JitExpression.AddAssign(
                total,
                JitExpression.Field(line, FPrice)
                * JitExpression.Convert(JitExpression.Field(line, FQty), JitType.Double)
                * JitExpression.Condition(JitExpression.Field(line, FTaxable), 1.0825, 1.0)
                + JitExpression.Convert(JitExpression.StringLength(JitExpression.Field(JitExpression.Field(line, FCustomer), FCustName)), JitType.Double))),
        total),
    linesParam);

using var compiled = scanExpr.Compile();
double sum = compiled.Delegate(orderLines); // Zero HandleTable, zero reflection, 0 B allocated!
```

### 3. GC-Safe Reference Mutations & Embedded Struct-in-Class Access

```csharp
struct Bounds { public double Width; public double Height; }
sealed class Widget
{
    public string Label = "";
    public Bounds Bounds;
}

static readonly JitField<Widget, string> FLabel  = JitField.Class((Widget w) => ref w.Label, "Label");
static readonly JitField<Widget, Bounds> FBounds = JitField.ClassStruct((Widget w) => ref w.Bounds, "Bounds");
static readonly JitField<Bounds, double> FWidth  = JitField.Struct((ref Bounds b) => ref b.Width, "Width");
static readonly JitField<Bounds, double> FHeight = JitField.Struct((ref Bounds b) => ref b.Height, "Height");

// 1. Write-barrier-safe reference field store + zero-copy embedded struct subfield mutation:
var wParam = JitExpression.Parameter<Widget>("w");
var labelParam = JitExpression.Parameter<string>("label");
var scaleParam = JitExpression.Parameter<double>("scale");

var updateWidget = JitExpression.Action<Widget, string, double>(
    JitExpression.Block(
        JitExpression.Assign(JitExpression.Field(wParam, FLabel), labelParam),
        JitExpression.MultiplyAssign(JitExpression.Field(JitExpression.Field(wParam, FBounds), FWidth), scaleParam),
        JitExpression.MultiplyAssign(JitExpression.Field(JitExpression.Field(wParam, FBounds), FHeight), scaleParam)),
    wParam, labelParam, scaleParam);

// 2. Covariance-safe & GC-write-barrier-safe reference-array swap (traps TrapKind.TypeMismatch on bad covariant writes):
var arrParam = JitExpression.Parameter<Widget[]>("arr");
var iParam = JitExpression.Parameter<int>("i");
var jParam = JitExpression.Parameter<int>("j");
var tmp = JitExpression.Variable<Widget>("tmp");

var swapWidgets = JitExpression.Action<Widget[], int, int>(
    JitExpression.Block(
        [tmp],
        JitExpression.Assign(tmp, JitExpression.ArrayGet<Widget>(arrParam, iParam)),
        JitExpression.ArraySet<Widget>(arrParam, iParam, JitExpression.ArrayGet<Widget>(arrParam, jParam)),
        JitExpression.ArraySet<Widget>(arrParam, jParam, tmp)),
    arrParam, iParam, jParam);
```

## Guarded Devirtualization (GDV) & Inline Caches

When working with interface, base-class, or `object` references (such as heterogeneous arrays, dynamic AST nodes, or polymorphic template models), MicroJit supports zero-reflection **guarded devirtualization** and **Tier-0 / Tier-1 inline caches** directly in cooperative-GC native code — inspired by RyuJIT's PGO GDV pipeline and 100% NativeAOT-safe.

### 1. Exact Runtime Type Tokens (`JitTypeToken` & `ClrObjectLayout`)

- **`ClrObjectLayout.GetExactTypeToken<T>()` / `JitTypeToken.For<T>()`**: Probes and caches the exact runtime `MethodTable*` / `EEType*` identity stored in the CLR object header (verified at startup across sealed, base, derived, `string`, and array probes — zero hardcoded layout assumptions, with automatic interpreter fallback if unavailable).
- **`ClrObjectLayout.GetExactTypeToken<T>(sample)` / `JitTypeToken.For(sample)`**: Obtains a verified token for classes without a parameterless constructor and validates `sample.GetType() == typeof(T)`.
- **`JitTypeToken.String` & `JitTypeToken.ForArray<T>()`**: Exact tokens for `string` and single-dimensional arrays `T[]`.

### 2. Type-Guarded Expressions & Inline-Cached Dispatch

- **`JitExpression.IsExactType<T>(obj)`**: Exact runtime type predicate (`obj != null && obj.GetType() == typeof(T)`), returning `JitType.Bool` without trapping on `null`.
- **`JitExpression.CheckExactType<T>(obj)`**: Asserts an exact concrete runtime type, trapping with `TrapKind.NullReference` on `null` or `TrapKind.TypeMismatch` on mismatch, and narrows CLR type metadata for direct `JitField.Class` access.
- **`JitExpression.GuardType<T>(obj, typed => fastPath, fallback)`**: Evaluates `obj` once, executes `fastPath` with a concrete-typed read-only variable on exact-type hit (`cmp [reg], MethodTable*; jne fallback`), and falls back cleanly on `null` or type mismatch.
- **`JitExpression.TypeDispatch(obj, fallback, cases...)`**: Multi-way exact-type dispatch using `JitExpression.TypeCase<T>(typed => body)` with Tier-0 inline-cache profiling enabled by default (`enableInlineCache: true`).

```csharp
var arrParam = JitExpression.Parameter<IPricedLine[]>("lines");
var total = JitExpression.Variable<double>("total");

var polyScan = JitExpression.Func<IPricedLine[], double>(
    JitExpression.Block(
        [total],
        JitExpression.ForEachArray<IPricedLine>(arrParam, item =>
            JitExpression.AddAssign(
                total,
                JitExpression.TypeDispatch(
                    item,
                    fallback: JitExpression.Constant(0.0),
                    JitExpression.TypeCase<StandardLine>(s => JitExpression.Field(s, FStdPrice) * JitExpression.Convert(JitExpression.Field(s, FStdQty), JitType.Double)),
                    JitExpression.TypeCase<VipLine>(v => JitExpression.Field(v, FVipPrice) * JitExpression.Convert(JitExpression.Field(v, FVipQty), JitType.Double) * 0.85)))),
        total),
    arrParam);

using var compiled = polyScan.Compile(new JitCompileOptions
{
    Tiering = new TieringOptions
    {
        Enabled = true,
        HotThreshold = 16,
        DeoptMissThreshold = 16, // Re-specializes Mono -> Bi -> Megamorphic on traffic shift
    },
});
```

### 3. Dominator GVN Elimination & Tier-0 → Tier-1 Inline-Cache Lifecycle

- **Dominator exact-type folding**: At `O2+`, `IrOptimizer` tracks proven exact types along dominator paths so redundant `CheckExactType`, `GuardTypeToken`, and `ObjLoadTypeToken` checks on the same object collapse to a single inline comparison, and `IsExactType` + conditional branch patterns fuse directly into `GuardTypeToken`.
- **Adaptive inline-cache specialization (`TieringOptions`)**: With `TieringOptions.EnableInlineCacheSpecialization = true` (default), Tier 0 records observed concrete types into fixed-size unmanaged `NativeTypeProfileSlot` counters (0 B managed allocation). On Tier-1 promotion, MicroJit hoists the hottest monomorphic or bimorphic concrete case(s) to the front of the native guard chain and strips profiling from the hot path.
- **Bounded miss-triggered deoptimization**: When `TieringOptions.DeoptMissThreshold > 0` (default `16`), cold-path guard misses decrement a per-function counter and trigger bounded background re-specialization (monomorphic → bimorphic → megamorphic, capped at 2 re-specializations) before finalizing into zero-overhead steady-state native code. Inspect live inline-cache telemetry via `compiled.GetTypeProfile(siteId)`, `compiled.GetTypeProfiles()`, and `compiled.DeoptCount`.

## AST Rewriting with `JitExpressionVisitor`

Subclass `JitExpressionVisitor` to inspect, optimize, constant-fold, or substitute parameters before lowering to IR:

```csharp
sealed class DoubleConstantsVisitor : JitExpressionVisitor
{
    protected internal override JitExpression VisitConstant(JitConstantExpression node)
        => node.Type == JitType.Int32
            ? JitExpression.Constant(node.Int32Value * 2)
            : node;
}
```

Every node implements an allocation-free `Update(...)` fast path that returns `this` unchanged when no child was rewritten.

## Choosing Between `MicroJit.Expressions` and `MicroJit.Ir`

- Use **`MicroJit.Expressions`** when you want familiar C# expression-tree ergonomics, `JitType.Bool`, short-circuiting `AndAlso`/`OrElse`, lexical `Block` scoping, `JitExpressionVisitor` transforms, or direct `Func<...>` / `Action<...>` delegates.
- Use **`MicroJit.Ir`** directly when you want zero-AST-allocation streaming emission straight from your own bytecode/AST compiler (e.g., a regex compiler or template engine). Both compile through the exact same `IrVerifier` and native x64/ARM64 backends with identical runtime performance.
