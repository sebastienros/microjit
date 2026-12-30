---
title: Optimization Levels & Tiered Compilation
description: Choose among six optimization presets (O0, O1, O2, O3, Os, Oz), build custom speed/size profiles, or enable RyuJIT-style per-function adaptive tiered compilation.
---

MicroJit lets you tune the exact trade-off between **compilation latency**, **steady-state runtime throughput**, and **emitted machine/WebAssembly code size** — either statically via **six named presets** (`O0`, `O1`, `O2`, `O3`, `Os`, `Oz`) and composable per-pass overrides, or dynamically via **opt-in per-function adaptive tiered compilation** (`TieringOptions`).

## Quick Comparison of the 6 Presets

| Preset | Primary Goal | Pipeline Summary | Compile Cost *(vs. O1)* | Code Size *(vs. O1)* | Runtime Speed *(vs. O1)* | Best For |
|---|---|---|---:|---:|---:|---|
| **`O0`** | **Fastest possible codegen** | Pure 1-pass streaming emitter: stack-homed locals, scratch regs only, zero IR passes, no Direct-ABI, no BCE, no magic-div, no SIMD batch. | **0.6×–0.9×** *(5–30 µs)* | **1.1×–2.5×** *(larger)* | **0.15×–0.65×** *(still 10–50× faster than interp)* | One-shot expressions, cold startup, **Tier-0** in tiered JIT |
| **`O1`** *(Default)* | **Fast single-pass baseline** | Single-pass Winch-style emitter: Pass 0 liveness, loop-weighted local pinning, buffer caching, Direct-ABI, full BCE, magic-div, **lazy** SIMD batch. | **1.0×** *(8–35 µs)* | **1.0×** | **1.0×** | Default `JitCompiler.Compile()`; NCalc, Fluid, Regine; **loop initial tier** |
| **`O2`** | **High speed, JIT-friendly compile** | Target-independent **IR optimizer** (inlining, local→SSA, const-fold/algebraic, if-conversion→`Select`, GVN/CSE, LICM, DCE/CFG) + **Global LSRA** + `RBP` omission + machine peepholes + short branches + **lazy** SIMD batch. | **2.2×–3.5×** *(18–90 µs)* | **0.75×–1.05×** *(smaller Wasm)* | **1.3×–2.5×** *(up to **9×** on if-converted `InvokeBatch`)* | **Tier-2** hot functions; long-lived scripts, queries, regexes |
| **`O3`** | **Peak steady-state throughput** | Everything in `O2` + wider inlining (≤80 insns), **4× counted loop unrolling** with sound `CheckFuel` coalescing, 16-byte hot loop alignment, and **eager** AVX2/SSE2/NEON SIMD batch kernels. | **3.0×–5.0×** *(35–100 µs)* | **1.1×–3.7×** *(larger)* | **1.5×–3.1×** on tight numeric/call loops | Scorching kernels, AOT-style hot math/columnar batch pipelines |
| **`Os`** | **Compact code with strong speed** | Size-reducing IR passes (const-fold, algebraic, local→SSA, GVN/CSE, DCE/CFG, compact inlining ≤10 insns) + Global LSRA + Direct-ABI + `RBP` omission + short branches + Wasm stack forwarding. **No** LICM, unrolling, magic-div, SIMD batch, or alignment padding. | **2.0×–2.8×** | **0.65×–0.90×** | **0.80×–1.30×** | High-density template/rule caches, tight `CodeArena` budgets |
| **`Oz`** | **Minimum emitted code size** | Everything in `Os` + **module-shared trap stubs**, local-only BCE, trivial inlining (≤4 insns, no single-caller growth), and suppression of dual Standard+Direct bodies on locally-called functions. | **1.6×–2.5×** | **0.60×–0.85×** *(smallest native & Wasm)* | **0.75×–1.15×** | Browser Wasm **4 KB synchronous compile cap**, extreme multi-tenant slab density |

> [!TIP]
> Pass any `OptimizationLevel` directly to `CompilationOptions.Optimization` (implicit conversion to `OptimizationOptions`) or omit it to use `O1`:
> ```csharp
> using var mod = JitCompiler.Compile(ir, new CompilationOptions
> {
>     Optimization = OptimizationLevel.O2,
> });
> ```

---

## Exact Optimization Pass Matrix

### Target-Independent IR Passes (`IrOptimizer`)

These pure-C# passes run before backend code generation — benefiting **x86-64**, **ARM64**, **WebAssembly 2.0**, and **`JitBackendKind.Interpreter`** alike, bounded by `MaxIrOptimizerInstructions` to prevent compile-time DoS on untrusted inputs:

| IR Optimization | `OptimizationOptions` Property | `O0` | `O1` | `O2` | `O3` | `Os` | `Oz` |
|---|---|:---:|:---:|:---:|:---:|:---:|:---:|
| Static verification & dominance (`IrVerifier`) | *(mandatory)* | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| Local-to-SSA forwarding & dead local elimination | `EnableLocalForwarding` | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| Constant folding, copy prop & strict IEEE-754 algebraic rules | `EnableConstantFoldingAndAlgebraic` | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| DCE, unreachable block pruning, CFG jump threading & compaction | `EnableDeadCodeAndCfgCleanup` | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| Dominator-tree GVN & safe load CSE (`DataLoad*`, `CheckBufWindow`, `BufLoad*`) | `EnableValueNumberingAndLoadCse` | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| Diamond branch → `Select` if-conversion *(unlocks `BatchSimd`)* | `EnableIfConversion` | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| Loop-invariant code motion (LICM) | `EnableLoopInvariantCodeMotion` | ❌ | ❌ | ✅ | ✅ | ❌ | ❌ |
| Non-recursive `CallLocal` inlining budget (IR ops) | `MaxInlineInstructions` | `0` | `0` | `25` | `80` | `10` | `4` |
| Single-caller `CallLocal` inlining | `InlineSingleCaller` | ❌ | ❌ | ✅ | ✅ | ✅ | ❌ |
| Counted loop unrolling factor *(body ≤ 18 IR ops)* | `MaxLoopUnrollFactor` | `1` | `1` | `1` | `4` | `1` | `1` |
| Sound `CheckFuel` coalescing in unrolled pure loops | `EnableFuelCheckCoalescing` | ❌ | ❌ | ❌ | ✅ | ❌ | ❌ |
| FP multiply-add contraction (`a*b+c → Fma`) | `AllowFpContraction` | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ |
| Anti-DoS per-function IR instruction cap | `MaxIrOptimizerInstructions` | `0` | `0` | `4,096` | `8,192` | `4,096` | `4,096` |

### Backend & Target-Specific Passes

| Backend Optimization | `OptimizationOptions` Property | `O0` | `O1` | `O2` | `O3` | `Os` | `Oz` |
|---|---|:---:|:---:|:---:|:---:|:---:|:---:|
| Register allocation (`X64` / `ARM64`) | `RegisterAllocation` | `None` | `LocalCacheAndPinning` | `LinearScan` | `LinearScan` | `LinearScan` | `LinearScan` |
| Direct context-free ABI (`F64`/`F64Predicate`/`F32`/`Scalar64`) | `EnableDirectAbi` | ❌ | ✅ | ✅ | ✅ | ✅ | ✅ *(no dual body)* |
| Columnar SIMD batch kernels (`AVX2`/`SSE2`/`NEON`) | `BatchSimd` | `Disabled` | `Lazy` | `Lazy` | `Eager` | `Disabled` | `Disabled` |
| Buffer bounds-check elimination | `BoundsCheckElimination` | `None` | `Full` | `Full` | `Full` | `Full` | `Local` |
| Constant-divisor Lemire/Granlund magic multiply | `EnableMagicConstantDivision` | ❌ | ✅ | ✅ | ✅ | ❌ | ❌ |
| x64 `RBP` frame-pointer omission (fixed frames) | `OmitFramePointer` | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| Machine peepholes (`LEA` *3/*5/*9, ARM64 `MADD`/`MSUB`/`CBZ`/shifted-ALU) | *(tied to preset)* | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| Compact short-displacement branches (`rel8`) | `EnableShortBranches` | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |
| 16-byte function entry alignment | `AlignFunctions` | ❌ | ✅ | ✅ | ✅ | ❌ | ❌ |
| 16-byte hot loop header alignment | `AlignHotLoops` | ❌ | ❌ | ❌ | ✅ | ❌ | ❌ |
| Module-shared trap epilogue stubs & no dual bodies | `ShareTrapStubs` | ❌ | ❌ | ❌ | ❌ | ❌ | ✅ |
| Wasm operand-stack value forwarding | *(automatic at O1+)* | ❌ | ✅ | ✅ | ✅ | ✅ | ✅ |
| Wasm structured `block`/`loop` recovery (reducible loops) | *(automatic at O2/O3/Os/Oz)* | ❌ | ❌ | ✅ | ✅ | ✅ | ✅ |

---

## Preset Deep-Dive

### `O0` — Fastest Possible Codegen
- **Goal**: Minimize compilation latency to single-digit microseconds.
- **What runs**: `IrVerifier` + pure single-pass streaming machine-code emission (`RegisterAllocationMode.None`). Skips all IR optimization passes, Pass 0b loop/induction analysis, register pinning, buffer descriptor caching, Direct-ABI specialization, bounds-check hoisting, magic-multiply division, and SIMD batch compilation.
- **Trade-offs**: Emits more bytes (stack-homed locals and standard `NativeExecContext` frames) and runs ~1.5×–6× slower than `O1`/`O2`, while remaining **10×–50× faster than `IrInterpreter`**. Note that on tiny pure-`F64` leaf expressions, `O1`'s Direct-ABI emits *fewer* bytes than `O0`'s full frame and can compile just as fast; on functions with loops, locals, calls, or buffers, `O0` is the fastest native emitter.
- **When to use**: One-shot dynamic queries/expressions executed only a few times, ultra-cold serverless startup, and as the default **Tier-0** for acyclic functions in tiered compilation.

### `O1` — Fast Single-Pass Baseline *(Default)*
- **Goal**: Best out-of-the-box balance of sub-40 µs compile latency and high runtime speed without running multi-pass IR analysis.
- **What runs**: Winch-style single-pass emitter with Pass 0 liveness, loop-depth-weighted local pinning (including reclaimed `R13`/`R14` when buffer caching is unused), hot buffer ptr/len caching, constant folding, immediate ALU, fused compare-and-branch, Direct-ABI specialization, full bounds-check elimination, Lemire/Granlund magic-multiply constant division, Wasm operand-stack forwarding, and **lazy** `BatchSimd` (compiled only if `InvokeBatch` is called).
- **When to use**: General-purpose default for expression evaluators (`NCalc`), regex engines (`Regine`), template engines (`Fluid`), and as `LoopInitialTier` in tiered compilation so functions with loops avoid any Tier-0 single-call loop penalty.

### `O2` — Optimizing Speed Tier
- **Goal**: High steady-state execution speed with JIT-friendly compile times (Cranelift `speed` / QBE / V8 Maglev sweet spot).
- **What runs**: Full target-independent `IrOptimizer` pipeline (non-recursive `CallLocal` inlining up to 25 ops + single-caller helpers, local-to-SSA promotion and store-to-load forwarding, constant folding and strict IEEE-754 algebraic identities, diamond-branch → `Select` if-conversion, dominator-tree GVN and safe load CSE, loop-invariant code motion, CFG jump threading, DCE, and compaction) followed by hybrid `O(N log N)` **global linear-scan register allocation (LSRA)** across basic blocks and loops, x64 `RBP` frame-pointer omission, x64 `LEA` / ARM64 `MADD`/`MSUB`/`CBZ`/shifted-ALU peepholes, `rel8` short branches, Wasm structured loop recovery, and **lazy** `BatchSimd`.
- **When to use**: Default `TargetOptimization` for tiered compilation, long-lived compiled rules/scripts/regexes, and `JitBackendKind.Interpreter` hosts (`netstandard2.0`) that want faster interpreted execution via IR optimization.

### `O3` — Peak Steady-State Throughput
- **Goal**: Maximum execution throughput when compile time and code size are secondary.
- **What runs**: Everything in `O2`, plus wider `CallLocal` inlining (up to 80 IR ops), **4× counted loop unrolling** (for compact hot loops up to 18 IR ops, with a scalar remainder tail and sound `CheckFuel` coalescing when the loop body has no other traps or observable side effects), **16-byte hot loop header alignment**, an expanded 8,192-instruction IR optimizer cap, and **eager** `BatchSimd` compilation (zero first-batch compile pause; works even when `RetainIr = false`).
- **When to use**: Long-running numeric loops, columnar `InvokeBatch` pipelines where first-batch latency matters, or as `TargetOptimization` with `ScorchingThreshold` in tiered mode.

### `Os` — Compact Code with Fast Execution
- **Goal**: Minimize native and WebAssembly code footprint without sacrificing core speed optimizations (Cranelift `speed_and_size` / Clang `-Os`).
- **What runs**: All size-reducing IR passes (local forwarding, constant/algebraic folding, DCE/CFG cleanup, GVN/CSE, if-conversion, compact inlining ≤10 ops + single-caller), global LSRA, Direct-ABI, `RBP` omission, `rel8` short branches, full BCE, and Wasm structured loop recovery. **Disables** code-expanding transforms: LICM, loop unrolling, magic-multiply division (uses compact hardware divide), `BatchSimd`, and 16-byte function/loop alignment padding.
- **When to use**: High-density caches holding thousands of compiled templates, pricing rules, or expressions inside a bounded `CodeArena`.

### `Oz` — Minimum Possible Code Size
- **Goal**: Absolute smallest emitted binary size (Clang `-Oz`).
- **What runs**: Everything in `Os`, plus **module-shared trap epilogue stubs**, suppression of duplicate Standard + Direct-ABI bodies on functions targeted by `CallLocal`, local-only BCE (`BoundsCheckMode.Local`), and trivial-wrapper-only inlining (`MaxInlineInstructions = 4`, `InlineSingleCaller = false`).
- **When to use**: Browser WebAssembly modules targeting Chrome/V8's **4 KB synchronous `WebAssembly.Module` cap**, or ultra-dense multi-tenant native slab caches.

---

## Optimizations Intentionally Excluded

MicroJit is an embeddable sub-millisecond JIT backend, not an ahead-of-time C++ compiler. Several heavyweight optimizations were deliberately left out because their compile-time cost outweighs their value on MicroJit's verified, statically typed flat IR:

| Excluded Optimization | Why It Was Omitted | MicroJit's Alternative |
|---|---|---|
| **Graph-coloring regalloc** *(Chaitin-Briggs / IRC)* | `O(N²)` interference graph construction hurts JIT compile latency (likewise avoided by Cranelift, RyuJIT, QBE, and V8 for JIT tiers). | `O(N log N)` hybrid global linear-scan (`LinearScan`) with loop-weighted spill costs. |
| **Full equality-saturation e-graphs** | Exponential rewrite blowup and high GC pressure. | Single-pass dominator-tree GVN + algebraic peepholes + LICM. |
| **Machine instruction scheduling** | `O(N²)` latency/pressure modeling yields ~0–2% on modern wide OoO x64/ARM64 cores while increasing spills. | Hardware OoO execution + clean LSRA register assignment. |
| **General polyhedral / SLP loop auto-vectorization** | High complexity, slow compile times, and runtime pointer-alias versioning. | `O(N)` domain-specific SIMD (`X64ScanStubs` AVX2/SSE2 + `BatchSimdCompiler` AVX2/SSE2/NEON). |
| **Points-to / escape / SROA analysis** | MicroJit IR has no heap objects, raw pointers, or aggregates. | Per-block buffer write-barrier tracking + immutable `DataLoad*` CSE. |
| **On-Stack Replacement (OSR)** | Live frame state deoptimization/reconstruction adds large runtime complexity. | Loop-aware initial tiering (`LoopInitialTier = ExecutionTier.O1`) eliminates the single-call Tier-0 loop cliff. |
| **Speculative type guards & deopt** | MicroJit IR is already statically, strongly typed and verified before codegen. | None needed. |

---

## Measured Benchmarks

All numbers below were measured in **Release** mode (median of 5 runs after CoreCLR Tier-1 warmup) on **Ubuntu 24.04.5 LTS, Intel Xeon Platinum 8581C (x86-64, AVX2 + FMA), .NET 10.0.15**, with bit-exact result parity verified against unoptimized `IrInterpreter` (`O0`).

### 1. Expression DAG + Diamond Branch + 4,096-Element `InvokeBatch` (`PricingExpr`)

An `F64(F64, F64, F64)` expression with duplicate subexpressions, foldable constants, and an `if/else` discount diamond branch:

| Preset | Compile (µs) | Scalar (ns/call) | Steady Batch 4096 (µs) | First Batch (µs) | x64 Bytes *(init → post-batch)* | Wasm Bytes | Direct-ABI | `HasSimdBatchKernel` *(init → post)* |
|---|---:|---:|---:|---:|---:|---:|:---:|:---:|
| **`O0`** | 17.8 | 22.00 | 94.53 | 122.1 | 392 → 392 | 254 | `false` | `false → false` |
| **`O1`** | **8.9** | **2.95** | 26.00 | 27.6 | 192 → 192 | 192 | `true` | `false → false` |
| **`O2`** | 29.6 | **2.96** | **2.60** | 19.3 | **160** → 720 | **156** | `true` | `false → true` *(lazy)* |
| **`O3`** | 36.8 | 2.97 | 2.81 | **11.7** | 704 → 704 | **156** | `true` | `true → true` *(eager)* |
| **`Os`** | 17.3 | 3.02 | 23.62 | 26.3 | **160** → 160 | **156** | `true` | `false → false` |
| **`Oz`** | 13.4 | 3.00 | 24.13 | 25.1 | **160** → 160 | **156** | `true` | `false → false` |

- `O1` Direct-ABI cuts scalar invocation latency **7.5×** (`22.00 ns → 2.95 ns`) and shrinks code size **51%** (`392 B → 192 B`).
- `O2` if-conversion collapses the diamond branch into `SelectF64`, unlocking **lazy AVX2 `InvokeBatch`** — accelerating 4,096-element batch evaluation **36.4× over `O0`** and **10.0× over `O1`** (`26.00 µs → 2.60 µs`), while cutting initial scalar size to **160 B x64 / 156 B Wasm**.
- `O3` compiles the AVX2 kernel eagerly at `Compile()`, cutting first-batch latency from `19.3 µs` to **`11.7 µs`**.

### 2. Counted Loop with Invariants, Register Pressure & Header `CheckFuel` (`N = 2000`)

An `I64(I32, I64, I64)` loop with loop-invariant `a*5 + b*9` / `a*3 ^ (b+17)` expressions, duplicate subexpressions, multiple live locals, and `CheckFuel(1)` in the header:

| Preset | Compile (µs) | Native Run (µs) | `IrInterpreter` Run (µs) | x64 Bytes | Wasm Bytes |
|---|---:|---:|---:|---:|---:|
| **`O0`** | **8.7** | 9.69 | 119.0 | 483 | 325 |
| **`O1`** | 11.5 | 3.40 *(2.9×)* | 118.4 | **189** | 293 |
| **`O2`** | 29.3 | 1.65 *(5.9×)* | 65.1 *(1.8×)* | 201 | **253** |
| **`O3`** | 68.2 | **1.58 *(6.1×)*** | **33.8 *(3.5×)*** | 495 | 467 |
| **`Os`** | 26.9 | 2.63 *(3.7×)* | 98.1 | 204 | **253** |
| **`Oz`** | 23.5 | 2.51 *(3.9×)* | 98.4 | 204 | **253** |

- `O2` combines LICM, GVN/CSE, global LSRA, and x64 `LEA` `*3`/`*5`/`*9` peepholes to run **2.1× faster than `O1`** and **5.9× faster than `O0`**, while accelerating `JitBackendKind.Interpreter` **1.8×** (`118.4 µs → 65.1 µs`).
- `O3` adds 4× counted loop unrolling with sound header `CheckFuel(4)` coalescing and 16-byte loop alignment, reaching **6.1× faster native execution** and **3.5× faster interpreted execution** (`119.0 µs → 33.8 µs`).

### 3. Multi-Function Call Graph (6 Helpers + Loop Caller, `N = 1000`)

A module with small, medium, single-caller, and cold helper functions called from a hot loop — comparing all 6 static presets and both tiered compilation modes:

| Preset / Mode | Cold Compile (µs) | Steady Run (µs) | x64 Bytes | Wasm Bytes |
|---|---:|---:|---:|---:|
| **`O0`** | 33.3 | 9.29 | 1,921 | 1,363 |
| **`O1`** | 35.3 | 6.03 | 1,829 | 1,471 |
| **`O2`** | 91.3 | 4.65 | 1,443 | **848** |
| **`O3`** | 89.9 | **3.11 *(3.0×)*** | 1,446 | **848** |
| **`Os`** | 86.9 | 4.62 | 1,426 | 856 |
| **`Oz`** | 76.3 | 5.35 | **1,349** | 1,058 |
| **Tiered (`O0/O1 → O2`)** | 40.4 | 4.17 | 1,993 → 3,392 | — |
| **Tiered (`Interpreter → O2`)** | **12.3** | **4.13** | **0 → 671** | — |

- `O2`/`O3` inline hot helpers and recover structured Wasm loops, shrinking the `.wasm` binary by **42%** (`1,471 B → 848 B`), while `O3` achieves **3.0× faster execution** than `O0`, **1.94× faster** than `O1`, and **1.50× faster** than `O2`.
- `Oz` emits the smallest full-module native footprint (**1,349 B**, 30% smaller than `O0`).
- **Tiered (`Interpreter → O2`)** compiles only the hot call-graph closure once warm, cutting cold startup **7.4×** vs. `O2` (`91.3 µs → 12.3 µs`) and emitting **65% less machine code** (`671 B` vs. `1,921 B`) while matching full `O2` steady-state speed!

### 4. Buffer Checksum Loop (4,096-Byte Buffer, 1,024 `I32` Loads)

| Preset | Compile (µs) | Native Run (µs) | x64 Bytes | Wasm Bytes |
|---|---:|---:|---:|---:|
| **`O0`** | **5.1** | 2.42 | 270 | 280 |
| **`O1`** | 6.5 | 1.17 *(2.1×)* | 202 | 252 |
| **`O2`** | 17.4 | **0.87 *(2.8×)*** | 185 | **237** |
| **`O3`** | 38.4 | 0.96 *(2.5×)* | 421 | 741 |
| **`Os`** | 16.1 | 0.97 *(2.5×)* | 185 | **237** |
| **`Oz`** | 15.4 | 0.97 *(2.5×)* | **176** | **237** |

### 5. Cold Startup on a 20-Function Module (Only 2 Functions Hot)

| Mode | Startup Compile (µs) | Initial x64 Bytes | Post-Hot x64 Bytes |
|---|---:|---:|---:|
| **`O0`** *(all 20 up-front)* | 237.9 | 22,512 | 22,512 |
| **`O1`** *(all 20 up-front)* | 170.5 | 19,584 | 19,584 |
| **`O2`** *(all 20 up-front)* | 594.6 | 13,207 | 13,207 |
| **`O3`** *(all 20 up-front)* | 623.3 | 13,623 | 13,623 |
| **`Os` / `Oz`** *(all 20 up-front)* | 552–559 | 13,058 | 13,058 |
| **Tiered (`O0/O1 → O2`, 2 hot)** | 257.8 | 22,572 | 22,826 |
| **Tiered (`Interpreter → O2`, 2 hot)** | **54.3** *(11.0× faster than O2)* | **0** | **254** *(98% smaller!)* |

---

## Custom Optimization Profiles (`OptimizationOptions`)

`OptimizationOptions` is a zero-allocation `readonly struct` backed by a base `OptimizationLevel` plus a per-field override bitmask:

- `default(OptimizationOptions)` resolves cleanly to **`OptimizationLevel.O1`**.
- Start from any preset (`OptimizationOptions.O0` … `OptimizationOptions.Oz`, or `OptimizationOptions.FromLevel(level)`) and override individual speed or size knobs with C# `with` expressions:

```csharp
// O2 speed, but compact hardware division and no SIMD batch kernels
var compactFast = OptimizationOptions.O2 with
{
    EnableMagicConstantDivision = false,
    BatchSimd = BatchSimdMode.Disabled,
};

// O1 fast compile, but eager SIMD batch kernel (works even with RetainIr = false)
var eagerBatch = OptimizationOptions.O1 with
{
    BatchSimd = BatchSimdMode.Eager,
};

using var mod = JitCompiler.Compile(ir, new CompilationOptions
{
    Optimization = eagerBatch,
    RetainIr = false,
});
```

### Important Semantic Opt-In Flags

1. **`StrictRecursionDepth`** *(default `false`)*:
   - By default, `ExecutionOptions.MaxRecursionDepth` acts as an approximate stack-safety guard so `O2`/`O3`/`Os`/`Oz` can freely inline non-recursive `CallLocal` helpers (recursive calls are never inlined and always enforce `MaxRecursionDepth`).
   - Set `StrictRecursionDepth = true` if your sandbox requires non-recursive call chains to trap at the exact same call depth as unoptimized `IrInterpreter`.
2. **`AllowFpContraction`** *(default `false`)*:
   - By default, all six presets preserve **strict bit-identical IEEE-754 results** matching `IrInterpreter` (`x + 0.0`, `x * 0.0`, and `x - x` are never unsafely folded, and `(a * b) + c` keeps separate rounding).
   - Set `AllowFpContraction = true` to contract `(a * b) + c` into fused multiply-add (`FmaF64`/`FmaF32`) for extra numeric throughput when single-rounding precision is acceptable.
3. **`BatchSimd` (`Disabled` / `Lazy` / `Eager`)**:
   - `CompiledFunction.HasSimdBatchKernel` (and `ExecutionSession` / `ExecutionHandle` / `CompiledExpression`) reports whether the native SIMD batch kernel is **currently compiled** (`false` before the first `InvokeBatch` in `Lazy` mode; `true` immediately in `Eager` mode at `O3`).
   - `CanCompileSimdBatchKernel` reports whether the function is already compiled or eligible for lazy SIMD compilation on first `InvokeBatch`.
   - Note: `Lazy` SIMD compilation requires retained IR (`RetainIr = true`, the default). If you set `RetainIr = false` and still want SIMD batch kernels, use `OptimizationOptions.O3` or `BatchSimd = BatchSimdMode.Eager`.

### Standalone IR Optimization, Cross-Arch Emission & Interpreter Optimization

```csharp
// 1. Inspect or test the target-independent IR optimizer directly (re-verified by IrVerifier)
IrModule optimizedIr = JitCompiler.OptimizeIr(ir, OptimizationOptions.O2);

// 2. Emit standalone machine code or WebAssembly with any optimization preset
byte[] x64Bytes  = JitCompiler.EmitX64MachineCode(ir, optimization: OptimizationOptions.Os);
byte[] armBytes  = JitCompiler.EmitArm64MachineCode(ir, optimization: OptimizationOptions.O2);
byte[] wasmBytes = JitCompiler.EmitWasmModule(ir, optimization: OptimizationOptions.Oz);

// 3. Accelerate JitBackendKind.Interpreter (including netstandard2.0) with O2/O3 IR passes
//    (O0/O1 execute unoptimized IR as the reference oracle; mod.IrModule always preserves input IR)
using var fastInterp = JitCompiler.Compile(ir, new CompilationOptions
{
    Backend = JitBackendKind.Interpreter,
    Optimization = OptimizationLevel.O3,
});
```

---

## Opt-In Per-Function Adaptive Tiered Compilation (`TieringOptions`)

Tiered compilation is **opt-in** (`TieringOptions.Disabled` by default). When enabled, MicroJit tracks invocation hotness per function and automatically recompiles hot functions to higher optimization levels while cold functions stay at their lightweight initial tier.

### RyuJIT-Style Native-First Default (`TieringOptions.Default`)

```csharp
using var module = JitCompiler.Compile(ir, new CompilationOptions
{
    Tiering = TieringOptions.Default,
});

var fn = module.GetFunction("hot_kernel");
Console.WriteLine(fn.CurrentOptimizationLevel); // O0 (acyclic) or O1 (contains loops)

// After HotThreshold (64) calls, hot_kernel promotes asynchronously in the background to O2!
for (int i = 0; i < 100; i++)
    fn.InvokeI64(1000, i, 7);

// Optional: await any in-flight background promotions (useful in benchmarks & tests)
await module.WaitForPendingTierUpsAsync();
Console.WriteLine(fn.CurrentOptimizationLevel); // O2
```

Why does `TieringOptions.Default` start acyclic functions at **`O0`** and loop-containing functions at **`O1`**?
- Just like **.NET RyuJIT**, starting loops at `O1` (`LoopInitialTier = ExecutionTier.O1`) avoids the "single-call loop performance cliff" (executing a 100,000-iteration loop inside unoptimized `O0` on its very first call) without the complexity of On-Stack Replacement (OSR).
- Acyclic functions start at `O0` for fast startup and promote directly to `O2` (`TargetOptimization = OptimizationOptions.O2`) after `HotThreshold` (64) calls — upgrading seamlessly from Standard ABI to Direct-ABI on promotion!

### Customizing Tiering Policies

Every tier, threshold, and concurrency setting in `TieringOptions` is customizable:

```csharp
// 1. Zero-startup-codegen mode: interpret cold functions (0 native bytes!), JIT only hot ones to O2
var interpreterStart = new TieringOptions
{
    Enabled = true,
    InitialTier = ExecutionTier.Interpreter,
    LoopInitialTier = ExecutionTier.Interpreter,
    TargetOptimization = OptimizationOptions.O2,
    HotThreshold = 16,
};

// 2. 3-step + Scorching O3 tiering: O0 -> O1 (at 16 calls) -> O2 (at 64 calls) -> O3 (at 4096 calls)
var multiTier = TieringOptions.Default with
{
    WarmThreshold = 16,
    HotThreshold = 64,
    TargetOptimization = OptimizationOptions.O3,
    ScorchingThreshold = 4096,
    MaxConcurrentCompilations = 2,
};

// 3. Deterministic synchronous tiering (for benchmarks & unit tests)
var syncTiering = TieringOptions.Default with
{
    HotThreshold = 32,
    BackgroundCompilation = false,
};
```

Works identically with `MicroJit.Expressions` via `JitCompileOptions`:

```csharp
using var compiled = expr.Compile(new JitCompileOptions
{
    Tiering = TieringOptions.Default,
});
await compiled.WaitForPendingTierUpsAsync();
```

### How Live Tier Promotion Works Safely

1. **Zero-callback `[SuppressGCTransition]`-safe counters**: Non-final native tiers (`O0`/`O1`) decrement an unmanaged 64-bit counter in the function prologue (`sub qword [rax], 1` on x64) — no locks, no branches, no managed callbacks inside `[SuppressGCTransition]`. Once a function reaches its final `TargetOptimization`, the recompiled machine code removes the counter entirely for **zero steady-state overhead**.
2. **W^X-safe atomic hot-swapping**: MicroJit never patches live executable pages in place (keeping full compatibility with Linux/macOS W^X and Apple Silicon `MAP_JIT`). Each function publishes an immutable `FunctionDispatchSlot` via `Volatile.Write` and updates the module's unmanaged `_nativeFuncPointers` table atomically. Cross-function `CallLocal`/`TailCallLocal` calls in tiered modules route through `_nativeFuncPointers`, while self-recursion keeps direct PC-relative jumps.
3. **Live `ExecutionSession` & `ExecutionHandle` observation**: Existing open `ExecutionSession` and `ExecutionHandle` instances automatically observe mid-flight promotions (including `O0` Standard-ABI → `O2` Direct-ABI upgrades) without re-creating the session or handle.
4. **Mutual recursion & callee hotness**: When starting in `ExecutionTier.Interpreter`, promoting a function atomically compiles its transitive `CallLocal`/`TailCallLocal` closure (including mutually recursive cycles) before publishing any native slot. Hot callees invoked inside a cold caller's loop also promote automatically via reachable-callee polling.
5. **Batch SIMD awareness**: `InvokeBatch` with `count >= 16` weights tier hotness by batch length so large columnar calls promote rapidly and unlock lazy `BatchSimd` kernels.
6. **Safe disposal & automatic IR reclamation**: Background compilations acquire a module execution lease, respect `MaxConcurrentCompilations` (default `2`), and abort cleanly if the `CompiledModule` or scoped `CodeArena` is disposed mid-compile. When `RetainIr = false`, MicroJit retains the internal IR only until every function reaches its final tier, then automatically releases it for GC.
7. **Browser WebAssembly (`browser-wasm`)**: Single-threaded browser hosts automatically run tier promotions synchronously (`BackgroundCompilation = false`).

---

## Observability & Profiling

- **`System.Diagnostics.Metrics` (`JitMetrics.MeterName == "MicroJit"`)**:
  - `microjit.compile.duration` (`Histogram<double>`) is tagged with both `microjit.backend` and `microjit.opt_level` (`"o0"`, `"o1"`, `"o2"`, `"o3"`, `"os"`, `"oz"`).
  - `microjit.tiering.promotions` (`Counter<long>`) records every per-function tier promotion tagged with `microjit.from_level` and `microjit.to_level` (including `"interpreter"` when promoting from `ExecutionTier.Interpreter`).
  - `JitMetrics.GetMemoryStats()` and `CompiledModule.MachineCodeBytes` dynamically update across tier-ups and lazy `BatchSimd` compilations.
- **Linux `perf` symbols (`EmitPerfMap = true`)**: Promoted functions emit distinct tier-tagged entries (`microjit::{name}$tier_O2`, `microjit::{name}$tier_O2$direct`, `microjit::{name}$batch_simd`) to `/tmp/perf-<pid>.map`.
