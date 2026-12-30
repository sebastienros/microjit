---
title: Getting Started
description: Install MicroJit, compile your first dynamic function to native machine code, and run it identically in CoreCLR and NativeAOT.
---

MicroJit is a pure C#, zero-dependency, memory-safe **embeddable compiler backend** for .NET and NativeAOT. It compiles a verified, target-independent IR into sandboxed **x86-64** and **ARM64** machine code at runtime — including inside **NativeAOT** binaries where `System.Reflection.Emit`, `DynamicMethod`, and `Expression.Compile()` are unavailable.

Think of it as a pure-C# counterpart to **Cranelift** (*Wasmtime*), **SLJIT** (*PCRE2*), and single-pass baseline compilers like **Winch** and **V8 Sparkplug**, designed to be embedded inside .NET libraries such as expression evaluators, regex engines, templates, and scripting runtimes.

## Installation

Install the stable package from NuGet:

```bash
dotnet add package MicroJit
```

Or install the latest preview build from Feedz.io:

```bash
dotnet add package MicroJit --prerelease --source https://f.feedz.io/sebastienros/microjit/nuget/index.json
```

MicroJit targets `net10.0` and `net11.0`, has **zero external dependencies**, and exposes a 100% memory-safe public API (`AllowUnsafeBlocks=false` in consumer code).

## Your First Dynamic Function

Use `IrModuleBuilder` to declare one or more functions, `IrFunctionBuilder` to emit strongly-typed IR operations, and `JitCompiler.Compile` to verify and emit native machine code:

```csharp
using MicroJit.Ir;
using MicroJit.Runtime;

// 1. Build an IR module dynamically at runtime
var mb = new IrModuleBuilder();
var fn = mb.DefineFunction("discount", IrType.F64, IrType.F64, IrType.F64);

var price = fn.ArgF64(0);
var qty = fn.ArgF64(1);
var subtotal = fn.Mul(price, qty);

var result = fn.DeclareLocalF64();
fn.IfElse(
    fn.Gt(subtotal, fn.ConstF64(100.0)),
    () => fn.StoreLocal(result, fn.Mul(subtotal, fn.ConstF64(0.85))),
    () => fn.StoreLocal(result, subtotal));

fn.Return(fn.LoadLocal(result));

// 2. Statically verify and compile to native machine code (x64 or ARM64)
using var module = JitCompiler.Compile(mb.Build());
var discountFn = module.GetFunction("discount");

// 3. Execute safely
double total = discountFn.InvokeF64(25.0, 5.0); // 106.25
```

## Reuse `ExecutionSession` for Hot Loops

For repeated calls, create a stack-only `ref struct ExecutionSession`. It acquires a single reference-count lease on the compiled module and automatically uses the `[SuppressGCTransition]` fast-path (~14 ns/call) for statically verified pure acyclic leaf functions:

```csharp
using var session = module.CreateSession("discount");

double sum = 0;
for (int i = 0; i < 1_000_000; i++)
{
    sum += session.InvokeF64(25.0, 5.0);
}
```

> [!TIP]
> Always dispose `CompiledModule` (with `using`) when you are finished with the compiled code so its executable arena slab space can be reclaimed. Even if another thread is mid-execution when `Dispose()` is called, MicroJit's lock-free reference counting guarantees the code page stays mapped until every active invocation returns.

## Selecting a Backend

By default, `JitCompiler.Compile(module)` uses `JitBackendKind.Auto`, which emits native x86-64 or ARM64 machine code on supported CPUs and falls back transparently to `JitBackendKind.Interpreter` otherwise:

```csharp
// Force the reference interpreter (useful for differential testing)
using var interpreted = JitCompiler.Compile(ir, backend: JitBackendKind.Interpreter);

// Inspect which backend is active
Console.WriteLine($"Backend: {interpreted.ActiveBackend}, Code bytes: {interpreted.MachineCodeBytes}");
```

## Works Identically in NativeAOT

MicroJit is built from the ground up as a NativeAOT-ready library:

- **Full AOT & Trim Metadata**: Annotated with `IsAotCompatible=true` (emitting both `IsTrimmable` and `IsAotCompatible` assembly metadata) and passes `EnableAotAnalyzer`, `EnableTrimAnalyzer`, `EnableSingleFileAnalyzer`, `VerifyReferenceAotCompatibility`, and `VerifyReferenceTrimCompatibility` with zero warnings.
- **Zero Runtime P/Invoke Marshaling**: Uses `[assembly: DisableRuntimeMarshalling]` and strictly blittable source-generated `[LibraryImport]` P/Invokes so consuming NativeAOT binaries don't pull in legacy runtime marshaling stubs.
- **Automatic Backend Tree-Shaking**: Dispatches via `X86Base.X64.IsSupported` / `ArmBase.Arm64.IsSupported`, allowing ILC to automatically strip the ARM64 backend from x64 binaries and the x64 backend + AVX2 scan stubs from ARM64 binaries.
- **Optional Interpreter Trimming**: NativeAOT apps targeting x64 or ARM64 that never need `JitBackendKind.Interpreter` can strip the managed IR interpreter via a built-in feature switch:

```xml
<PropertyGroup>
  <MicroJitEnableInterpreter>false</MicroJitEnableInterpreter>
</PropertyGroup>
```

See `samples/MicroJit.NativeAotSmoke` in the repository for a full `PublishAot=true` standalone binary that dynamically compiles formulas, AVX2 + `BufWindow` regexes, `.NET` object & delegate interop, host callbacks, and trap handling while `RuntimeFeature.IsDynamicCodeCompiled == false`.

## Next Steps

- Build trees with C# operators & `CompileDelegate()` in [Expression Trees API](expressions.md)
- Explore structured branches, loops, and jump tables in [Control Flow](control-flow.md)
- Learn how the pipeline works in [Architecture](architecture.md)
- Tune compile speed, runtime throughput, code size, and adaptive tiering in [Optimization Levels & Tiered Compilation](optimization-levels.md)
- Understand MicroJit's safety model in [Memory Safety & Lifetimes](memory-safety.md)
- Follow a real frontend walkthrough in [Writing a Frontend (Lowering)](writing-a-frontend.md)
- Browse the complete [.NET API Reference](/microjit/api/)
