---
title: Architecture
description: How MicroJit lowers IR through static verification, six optimization presets (O0–Oz), optional IR optimization and global linear-scan regalloc, opt-in per-function tiered compilation, and W^X executable slabs.
---

MicroJit is an **embeddable compiler backend** inspired by **Cranelift** (*Wasmtime*'s verified, target-independent IR-to-machine-code backend), **SLJIT** (*PCRE2*'s portable runtime code generator), **Wasmtime Winch** / **V8 Sparkplug**-style single-pass baseline compilers, and **.NET RyuJIT** adaptive tiering. Callers can choose from **six explicit optimization presets** (`O0`, `O1`, `O2`, `O3`, `Os`, `Oz`) with composable overrides — spanning **5–15 µs** single-pass baseline compilation up to IR optimization + global linear-scan register allocation and 4× loop unrolling — or enable **opt-in per-function tiered compilation** so hot functions promote automatically in the background.

## Compilation Pipeline

```text
Your AST / Bytecode
   │  (lowering: host library via IrModuleBuilder / IrFunctionBuilder)
   ▼
IrModule (compact 32-byte flat IrInstruction[] stream)
   │
   ▼
IrVerifier (static type, SSA, label, window bounds & exact CFG dominance)
   │
   ├──► [O2 / O3 / Os / Oz] IrOptimizer (inlining, local→SSA, const-fold/algebraic,
   │        if-conversion→Select, dominator GVN/CSE, LICM, O3 4× loop unrolling, DCE/CFG)
   │
   ├──► X64BaselineCompiler   (SysV Linux/macOS + Windows x64, SSE2/SSE4.1/AVX2, O0/O1/LSRA + Direct-ABI + Lazy/Eager BatchSimd)
   ├──► Arm64BaselineCompiler (AAPCS64 Linux/macOS/Windows ARM64, O0/O1/LSRA + MADD/CBZ/shifted-ALU + NEON BatchSimd)
   ├──► WasmBaselineCompiler  (WebAssembly 2.0 `.wasm`, operand-stack forwarding & structured loop recovery)
   └──► IrInterpreter         (bit-identical reference oracle at O0/O1; IR-optimized at O2/O3/Os/Oz)
   │
   ▼
ExecutableCodeArena (dual-mapped W^X 64 KB ref-counted slabs) / Browser Wasm Table
   │
   ▼
CompiledModule / TieringController (opt-in atomic FunctionDispatchSlot promotion)
   │
   ▼
ExecutionSession / ExecutionHandle ([SuppressGCTransition] leaf & Direct-ABI fast-paths)
```

## Flat Strongly-Typed IR

Every instruction in `MicroJit.Ir` is a 32-byte value-type struct (`IrInstruction`) stored in a contiguous array — zero per-instruction heap allocations.

The public builder API (`IrFunctionBuilder`) prevents type mismatches and cross-function value mixing at C# compile time via distinct handle structs:

| Handle | IR Type | Role |
|---|---|---|
| `ValI32`, `ValI64`, `ValF32`, `ValF64` | `I32`, `I64`, `F32`, `F64` | SSA scalar values |
| `ValWindow` | `Ptr` (internal) | Statically bounded memory window — cannot escape functions or be forged from integers |
| `LocalI32`, `LocalI64`, `LocalF32`, `LocalF64` | `I32`, `I64`, `F32`, `F64` | Mutable function-scoped local variables |
| `BufferId`, `DataId` | — | Scoped runtime spans and module-embedded immutable byte blobs |
| `FuncId`, `HelperId`, `IrLabel` | — | Local functions, registered managed helpers, and branch targets |

## Static Verification (`IrVerifier`)

Before a single byte of machine code is emitted (or interpreted), `IrVerifier.Verify(module)` guarantees:

1. Every label is defined and marked **exactly once**, and every jump/branch/switch targets a valid label.
2. Every SSA value is defined before use, never redefined, and matches the exact operand type required by each instruction.
3. Every `CallLocal`, `TailCallLocal`, and `CallHelper` matches its declared signature.
4. Every `WindowLoad*` and `WindowStore*` has constant offset `[off .. off + width)` within the window's verified byte length, writes only to writable windows, and is **strictly dominated** by its `CheckBufWindow` definition across all paths in the control-flow graph.
5. Every function terminates cleanly (`Return`, `Trap`, `Jump`, `Switch`, or `TailCallLocal`).

## Multi-Tier Optimization & Code Generation

MicroJit scales smoothly from ultra-fast single-pass streaming codegen (`O0`) to full IR optimization and global register allocation (`O2`/`O3`) and size-minimized emission (`Os`/`Oz`). See [Optimization Levels & Tiered Compilation](optimization-levels.md) for the complete pass matrix, cost trade-offs, and benchmarks.

- **Target-independent IR optimizer (`IrOptimizer`, `O2`/`O3`/`Os`/`Oz`)**: Runs pure-C# (`netstandard2.0` + `net10.0` + `net11.0`) passes before backend lowering — benefiting x64, ARM64, WebAssembly, and even `JitBackendKind.Interpreter`: non-recursive `CallLocal` inlining, local-to-SSA promotion and store-to-load forwarding, constant folding and strict IEEE-754 algebraic simplification, diamond-branch if-conversion to `Select` (which also unlocks AVX2/NEON `InvokeBatch`), dominator-tree GVN and safe load CSE, loop-invariant code motion (`O2`/`O3`), counted 4× loop unrolling with sound `CheckFuel` coalescing (`O3`), and CFG jump threading / DCE / dense compaction.
- **Scalable register allocation (`None` / `LocalCacheAndPinning` / `LinearScan`)**:
  - **`O0`**: Stack-homed locals with minimal scratch registers and zero secondary analysis passes for the fastest possible native emission.
  - **`O1` (default)**: Single-pass Winch-style local register cache with loop-depth-weighted pinned locals (`RBX`, `R15`, unused `R13`/`R14`, plus leaf scratch regs on x64; `X22..X25` + `D6..D7` on ARM64) and cached buffer descriptors.
  - **`O2`/`O3`/`Os`/`Oz`**: Hybrid `O(N log N)` global linear-scan register allocation across labels and loops (no Phi nodes required), plus x64 `RBP` frame-pointer omission, x64 `LEA` / ARM64 `MADD`/`MSUB`/`CBZ`/`CBNZ`/shifted-ALU peepholes, compact `rel8` short branches, `O3` 16-byte hot loop alignment, and `Oz` module-shared trap stubs.
- **Compile-time constant folding & immediate ALU**: Right-hand constants encode directly into x64/ARM64 immediate ALU (`add`, `sub`, `and`, `or`, `xor`, `shl`, `shr`, `cmp`) without materializing registers; `O1`–`O3` also expand constant integer division/remainder into Lemire/Granlund reciprocal-multiply sequences (`Os`/`Oz` keep compact hardware divide).
- **Fused compare-and-branch & PC-relative jump tables**: Adjacent comparison + `BranchIfTrue`/`BranchIfFalse` pairs fuse into a single `cmp` + `jcc` (or ARM64 `cbz`/`cbnz`); `Switch` emits compact RIP-relative (x64) or `ADR`-relative (ARM64) 32-bit offset tables with bounds checks to the default label.
- **Leaf `[SuppressGCTransition]` & Direct-ABI fast-paths**: `CompiledModule` statically flags pure acyclic leaf functions so `ExecutionSession` invokes them without a P/Invoke GC transition. At `O1` and above, trap-free strictly-acyclic functions with supported signatures (`F64`, `F64Predicate`, `F32`, `Scalar64`) emit direct-register entry points (`XMM0..XMM3 → XMM0` / `RDI..RCX → RAX` on x64, `D0..D3 → D0` / `X0..X3 → X0` on ARM64) with a **0-byte stack frame** — skipping `NativeExecContext` entirely.
- **Lazy & Eager Auto-Vectorized `InvokeBatch`**: Eligible straight-line `F64`/`F32` functions compile 256-bit AVX2 / 128-bit SSE2 / 128-bit NEON columnar SIMD batch kernels **lazily** on the first `InvokeBatch` at `O1`/`O2` (keeping scalar-only startup fast and compact) and **eagerly** at `O3` (zero first-batch pause), and omit them at `O0`/`Os`/`Oz`.
- **Direct `libm` transcendental intrinsics**: All 15 transcendental IR ops (`SinF64`, `CosF64`, `TanF64`, `AsinF64`, `AcosF64`, `AtanF64`, `SinhF64`, `CoshF64`, `TanhF64`, `ExpF64`, `LogF64`, `Log10F64`, `Log2F64`, `PowF64`, `Atan2F64`) resolve native OS `libm` exports once at startup via NativeAOT-safe `NativeLibrary.TryLoad` / `TryGetExport` (`libm.so.6`, `libSystem.B.dylib`, `ucrtbase.dll`), emitting direct native `call`/`blr` instructions with zero managed transitions and falling back to `[UnmanagedCallersOnly]` `Math.*` shims if an export is unavailable.
- **Opt-in Per-Function Adaptive Tiered Compilation (`TieringOptions`)**: Disabled by default. When enabled (`Tiering = TieringOptions.Default`), acyclic functions start at `O0` and loop-containing functions start at `O1` (RyuJIT-style native-first 2-step tiering, or optionally starting in `ExecutionTier.Interpreter` for zero initial code bytes). Non-final native tiers decrement an unmanaged 64-bit per-function counter (`[SuppressGCTransition]`-safe), promoting hot functions asynchronously in the background via atomic `FunctionDispatchSlot` and `_nativeFuncPointers` swaps — 100% W^X-safe with zero self-modifying code patching and zero steady-state overhead once finalized.

## WebAssembly 2.0 Backend (`browser-wasm` & Standalone `.wasm`)

WebAssembly is a Harvard architecture: code cannot be written into linear memory and executed via `mmap`/`VirtualAlloc`. Instead, MicroJit includes a zero-dependency **WebAssembly 2.0 binary compiler** (`WasmBaselineCompiler`) with two ways to use it:

- **Browser WebAssembly (`browser-wasm` / Blazor WebAssembly)**:
  - Call `await JitCompiler.InitializeBrowserWasmAsync()` once at startup (loads an embedded ES module via `JSHost.ImportAsync` with zero external asset files) to enable synchronous `JitCompiler.Compile(...)`, or call `await JitCompiler.CompileAsync(...)` directly (which also bypasses Chrome's 4 KB main-thread synchronous `WebAssembly.Module` cap via asynchronous `WebAssembly.instantiate`).
  - MicroJit instantiates each `.wasm` module against Mono-WASM's shared linear `WebAssembly.Memory`, binds `env.call_helper` directly to `[UnmanagedCallersOnly] DispatchUserHelperWasm`, and registers exported functions into `__indirect_function_table` (with slot recycling on `CompiledModule.Dispose()`). Both C# → Wasm and Wasm → C# calls stay inside WebAssembly (`call_indirect`) with **zero JS interop per invocation**.
  - Direct-F64 functions omit `env.memory` altogether, `CopyDataToBuf` lowers to bulk-memory `memory.copy`, non-trapping `trunc_sat` matches C# float-to-int conversions, all 15 transcendentals bind lazily to JS `Math.*`, operand-stack value forwarding eliminates redundant `local.set`/`local.get` pairs (`O1`+), and `O2`/`O3`/`Os`/`Oz` recover native structured Wasm `block`/`loop` constructs for reducible loops instead of falling back to a `pcLocal` `br_table` dispatcher.
  - On non-browser Wasm runtimes (such as WASI) or before initialization, `JitBackendKind.Auto` falls back transparently to `IrInterpreter`.
  - All `[JSImport]` bridge code is guarded by `OperatingSystem.IsBrowser()` and `[SupportedOSPlatform("browser")]`, so it trims completely away with zero AOT/trim warnings on desktop and server NativeAOT builds.
- **Standalone `.wasm` Emission (any platform)**:
  - `JitCompiler.EmitWasmModule(irModule, optimization)` verifies and compiles any `IrModule` into raw WebAssembly 2.0 binary bytes on Linux, Windows, macOS, or browser hosts for inspection, ahead-of-time serialization, or execution in V8, Node.js, or Wasmtime.

## Cross-Platform ABI Support

`NativeExecContext` is a fixed-layout sequential struct (72 bytes on 64-bit hosts, 52 bytes on `wasm32`) passed in `Arg0` and pinned in a dedicated callee-saved register (`R12` on x64, `X19` on ARM64, local `0` on Wasm). Every built-in runtime helper takes at most 4 register arguments so argument passing is uniform across **System V x64**, **Windows x64**, and **AAPCS64 ARM64**. Eligible strictly-acyclic functions bypass `NativeExecContext` entirely via the Direct-ABI above (`O1`+).
