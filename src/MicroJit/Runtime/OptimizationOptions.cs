using System.Runtime.CompilerServices;

namespace MicroJit.Runtime;

/// <summary>
/// Preset optimization levels balancing compilation latency, runtime throughput, and emitted code size.
/// </summary>
/// <remarks>
/// Any preset can be passed directly to <see cref="CompilationOptions.Optimization"/> (via implicit conversion)
/// or customized further using <see cref="OptimizationOptions.FromLevel(OptimizationLevel)"/> and C# <c>with</c> expressions.
/// </remarks>
public enum OptimizationLevel : byte
{
    /// <summary>
    /// Fastest possible single-pass code generation with minimal analysis.
    /// Disables IR optimization passes, Direct-ABI specialization, SIMD batch kernels, loop-weighted register pinning,
    /// bounds-check elimination, and constant-divisor magic multiplication. Ideal for one-shot code and Tier-0 compilation.
    /// </summary>
    O0 = 0,

    /// <summary>
    /// Fast single-pass optimizing baseline (default).
    /// Enables Winch-style register caching, loop-weighted local pinning, buffer descriptor caching,
    /// Direct-ABI specialization, bounds-check elimination, constant-divisor strength reduction, and lazy SIMD batch kernels.
    /// </summary>
    O1 = 1,

    /// <summary>
    /// Standard optimizing compiler tier (Cranelift <c>speed</c> / QBE / V8 Maglev sweet spot).
    /// Adds target-independent IR optimization passes (local-to-SSA forwarding, constant/algebraic simplification,
    /// dead-code and CFG cleanup, scoped GVN/CSE, loop-invariant code motion, small function inlining, branch-to-select
    /// if-conversion) plus global linear-scan register allocation, frame-pointer omission, and machine peepholes.
    /// </summary>
    O2 = 2,

    /// <summary>
    /// Aggressive throughput optimization level.
    /// Enables everything in <see cref="O2"/> plus wider function inlining, counted loop unrolling,
    /// side-effect-safe fuel-check coalescing, 16-byte hot loop header alignment, and eager AVX2/SSE2/NEON SIMD batch kernels.
    /// </summary>
    O3 = 3,

    /// <summary>
    /// Optimize for compact machine and WebAssembly code size while preserving strong runtime performance
    /// (Cranelift <c>speed_and_size</c> / Clang <c>-Os</c>).
    /// Runs size-reducing IR passes, global register allocation, Direct-ABI, short branches, and Wasm stack forwarding,
    /// while disabling code-expanding transforms (magic-multiply division, loop unrolling, eager SIMD, alignment padding).
    /// </summary>
    Os = 4,

    /// <summary>
    /// Aggressively minimize emitted code size (Clang <c>-Oz</c>).
    /// Enables everything in <see cref="Os"/> plus module-shared trap stubs, suppression of duplicate Standard+Direct
    /// bodies on locally-called functions, and minimal inlining. Ideal for browser WebAssembly's 4 KB synchronous
    /// compilation cap and ultra-high-density module caches.
    /// </summary>
    Oz = 5,
}

/// <summary>
/// Controls when auto-vectorized columnar SIMD batch kernels (AVX2/SSE2 on x64, NEON on ARM64)
/// are compiled for eligible straight-line <see cref="Ir.IrType.F64"/> and <see cref="Ir.IrType.F32"/> functions.
/// </summary>
public enum BatchSimdMode : byte
{
    /// <summary>Never emit SIMD batch kernels; <c>InvokeBatch</c> falls back to scalar evaluation.</summary>
    Disabled = 0,

    /// <summary>
    /// Compile the SIMD batch kernel lazily on the first <c>InvokeBatch</c> call (requires retained IR and an active code arena).
    /// Avoids compile-time and code-size overhead for scalar-only workloads.
    /// </summary>
    Lazy = 1,

    /// <summary>
    /// Compile the SIMD batch kernel eagerly during <see cref="JitCompiler.Compile(Ir.IrModule, HostHelperRegistry?, CompilationOptions)"/>.
    /// Eliminates first-batch latency and works even when <see cref="CompilationOptions.RetainIr"/> is <see langword="false"/>.
    /// </summary>
    Eager = 2,
}

/// <summary>
/// Selects the backend register allocation strategy for native x86-64 and ARM64 code generation.
/// </summary>
public enum RegisterAllocationMode : byte
{
    /// <summary>
    /// Minimal single-pass stack-homed locals with scratch registers only (fastest compile time, used by <see cref="OptimizationLevel.O0"/>).
    /// </summary>
    None = 0,

    /// <summary>
    /// Single-pass Winch-style local register cache with loop-depth-weighted pinned locals and buffer caching (used by <see cref="OptimizationLevel.O1"/>).
    /// </summary>
    LocalCacheAndPinning = 1,

    /// <summary>
    /// Global O(N log N) linear-scan register allocation across basic blocks and loops, keeping SSA values and hot locals
    /// register-resident across labels without barrier spills (used by <see cref="OptimizationLevel.O2"/>, <see cref="OptimizationLevel.O3"/>, <see cref="OptimizationLevel.Os"/>, and <see cref="OptimizationLevel.Oz"/>).
    /// </summary>
    LinearScan = 2,
}

/// <summary>
/// Controls compile-time bounds-check hoisting and elimination on buffer accesses.
/// </summary>
public enum BoundsCheckMode : byte
{
    /// <summary>Emit straightforward per-access bounds, writability, and buffer-existence checks with no hoisting analysis.</summary>
    None = 0,

    /// <summary>Hoist dominating-entry and intra-block buffer existence, writability, and constant-offset length checks.</summary>
    Local = 1,

    /// <summary>
    /// Full bounds-check elimination including <c>BufLen</c> derivation tracking, non-negative <c>I32</c> loop induction proofs,
    /// branch-fallthrough range propagation, and scaled-index addressing fusion.
    /// </summary>
    Full = 2,
}

/// <summary>
/// Selects the starting execution tier for functions under adaptive tiered compilation (<see cref="TieringOptions"/>).
/// </summary>
public enum ExecutionTier : byte
{
    /// <summary>Execute cold functions in the IR interpreter (zero native compile time and zero executable memory until hot).</summary>
    Interpreter = 0,

    /// <summary>Compile cold functions immediately with <see cref="OptimizationLevel.O0"/> (fastest native codegen).</summary>
    O0 = 1,

    /// <summary>Compile functions immediately with <see cref="OptimizationLevel.O1"/> (fast optimizing baseline; default for functions with loops).</summary>
    O1 = 2,
}

/// <summary>
/// Fine-grained, composable optimization configuration for <see cref="JitCompiler"/>.
/// </summary>
/// <remarks>
/// <para>
/// <c>default(OptimizationOptions)</c> transparently resolves to the <see cref="OptimizationLevel.O1"/> preset,
/// preserving full backward compatibility for <c>new CompilationOptions { ... }</c>.
/// </para>
/// <para>
/// Use any preset directly (<see cref="O0"/>, <see cref="O1"/>, <see cref="O2"/>, <see cref="O3"/>, <see cref="Os"/>, <see cref="Oz"/>),
/// convert implicitly from <see cref="OptimizationLevel"/>, or customize individual speed and size knobs with C# <c>with</c> expressions:
/// </para>
/// <code language="csharp">
/// var custom = OptimizationOptions.O2 with
/// {
///     EnableMagicConstantDivision = false,
///     BatchSimd = BatchSimdMode.Disabled,
/// };
/// </code>
/// </remarks>
public readonly struct OptimizationOptions : IEquatable<OptimizationOptions>
{
    private const uint OverrideConstFold        = 1u << 0;
    private const uint OverrideLocalForwarding  = 1u << 1;
    private const uint OverrideDceCfg           = 1u << 2;
    private const uint OverrideGvnLoadCse       = 1u << 3;
    private const uint OverrideLicm             = 1u << 4;
    private const uint OverrideIfConversion     = 1u << 5;
    private const uint OverrideMaxInline        = 1u << 6;
    private const uint OverrideInlineSingle     = 1u << 7;
    private const uint OverrideMaxUnroll        = 1u << 8;
    private const uint OverrideFuelCoalescing   = 1u << 9;
    private const uint OverrideStrictRecursion  = 1u << 10;
    private const uint OverrideMaxIrOptInsns    = 1u << 11;
    private const uint OverrideRegAlloc         = 1u << 12;
    private const uint OverrideDirectAbi        = 1u << 13;
    private const uint OverrideBatchSimd        = 1u << 14;
    private const uint OverrideBoundsCheck      = 1u << 15;
    private const uint OverrideMagicDiv         = 1u << 16;
    private const uint OverrideShortBranches    = 1u << 17;
    private const uint OverrideOmitFp           = 1u << 18;
    private const uint OverrideAlignFunctions   = 1u << 19;
    private const uint OverrideAlignHotLoops    = 1u << 20;
    private const uint OverrideShareTrapStubs   = 1u << 21;
    private const uint OverrideFpContraction    = 1u << 22;
    private const uint OverrideLevelSet         = 1u << 31;

    private readonly OptimizationLevel _level;
    private readonly uint _overrideMask;
    private readonly uint _boolValues;
    private readonly int _maxInlineInstructions;
    private readonly int _maxLoopUnrollFactor;
    private readonly int _maxIrOptimizerInstructions;
    private readonly RegisterAllocationMode _registerAllocation;
    private readonly BatchSimdMode _batchSimd;
    private readonly BoundsCheckMode _boundsCheckElimination;

    private OptimizationOptions(OptimizationLevel level)
    {
        if ((uint)level > (uint)OptimizationLevel.Oz)
            throw new ArgumentOutOfRangeException(nameof(level), $"Unknown optimization level: {level}");
        _level = level;
        _overrideMask = OverrideLevelSet;
        _boolValues = 0;
        _maxInlineInstructions = 0;
        _maxLoopUnrollFactor = 0;
        _maxIrOptimizerInstructions = 0;
        _registerAllocation = default;
        _batchSimd = default;
        _boundsCheckElimination = default;
    }

    /// <summary>Gets the <see cref="OptimizationLevel.O0"/> preset (fastest single-pass codegen).</summary>
    public static OptimizationOptions O0 => new(OptimizationLevel.O0);

    /// <summary>Gets the <see cref="OptimizationLevel.O1"/> preset (default fast single-pass optimizing baseline).</summary>
    public static OptimizationOptions O1 => new(OptimizationLevel.O1);

    /// <summary>Gets the <see cref="OptimizationLevel.O2"/> preset (IR optimizations + global linear-scan regalloc).</summary>
    public static OptimizationOptions O2 => new(OptimizationLevel.O2);

    /// <summary>Gets the <see cref="OptimizationLevel.O3"/> preset (aggressive speed optimizations + eager SIMD).</summary>
    public static OptimizationOptions O3 => new(OptimizationLevel.O3);

    /// <summary>Gets the <see cref="OptimizationLevel.Os"/> preset (compact code size with fast execution).</summary>
    public static OptimizationOptions Os => new(OptimizationLevel.Os);

    /// <summary>Gets the <see cref="OptimizationLevel.Oz"/> preset (minimum possible code size).</summary>
    public static OptimizationOptions Oz => new(OptimizationLevel.Oz);

    /// <summary>
    /// Creates an <see cref="OptimizationOptions"/> initialized to the specified preset <paramref name="level"/>.
    /// </summary>
    /// <param name="level">The base optimization preset.</param>
    /// <returns>An <see cref="OptimizationOptions"/> configured for <paramref name="level"/>.</returns>
    public static OptimizationOptions FromLevel(OptimizationLevel level) => new(level);

    /// <summary>Implicitly converts an <see cref="OptimizationLevel"/> preset into an <see cref="OptimizationOptions"/>.</summary>
    public static implicit operator OptimizationOptions(OptimizationLevel level) => new(level);

    /// <summary>
    /// Gets or sets the base preset <see cref="OptimizationLevel"/> (<see cref="OptimizationLevel.O1"/> when unconfigured).
    /// </summary>
    public OptimizationLevel Level
    {
        get => (_overrideMask & OverrideLevelSet) != 0 ? _level : OptimizationLevel.O1;
        init
        {
            if ((uint)value > (uint)OptimizationLevel.Oz)
                throw new ArgumentOutOfRangeException(nameof(value), $"Unknown optimization level: {value}");
            _level = value;
            _overrideMask |= OverrideLevelSet;
        }
    }

    /// <summary>Gets a value indicating whether any individual option was customized beyond the base <see cref="Level"/> preset.</summary>
    public bool HasCustomOverrides => (_overrideMask & ~OverrideLevelSet) != 0;

    /// <summary>
    /// Gets or sets whether IR-level constant folding, copy propagation, constant branch folding, and strict IEEE-754
    /// algebraic simplifications are enabled.
    /// </summary>
    public bool EnableConstantFoldingAndAlgebraic
    {
        get => GetBool(OverrideConstFold, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz);
        init { _overrideMask |= OverrideConstFold; _boolValues = value ? (_boolValues | OverrideConstFold) : (_boolValues & ~OverrideConstFold); }
    }

    /// <summary>
    /// Gets or sets whether IR-level single-definition local-to-SSA promotion, intra-block store-to-load forwarding,
    /// and dead local elimination are enabled.
    /// </summary>
    public bool EnableLocalForwarding
    {
        get => GetBool(OverrideLocalForwarding, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz);
        init { _overrideMask |= OverrideLocalForwarding; _boolValues = value ? (_boolValues | OverrideLocalForwarding) : (_boolValues & ~OverrideLocalForwarding); }
    }

    /// <summary>
    /// Gets or sets whether IR-level dead code elimination, unreachable block pruning, SSA/local compaction,
    /// and CFG jump threading are enabled.
    /// </summary>
    public bool EnableDeadCodeAndCfgCleanup
    {
        get => GetBool(OverrideDceCfg, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz);
        init { _overrideMask |= OverrideDceCfg; _boolValues = value ? (_boolValues | OverrideDceCfg) : (_boolValues & ~OverrideDceCfg); }
    }

    /// <summary>
    /// Gets or sets whether scoped dominator-tree value numbering (GVN) and safe redundant-load CSE
    /// (immutable <c>DataLoad*</c>, dominating <c>CheckBufWindow</c>, and store/call-free <c>BufLoad*</c>) are enabled.
    /// </summary>
    public bool EnableValueNumberingAndLoadCse
    {
        get => GetBool(OverrideGvnLoadCse, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz);
        init { _overrideMask |= OverrideGvnLoadCse; _boolValues = value ? (_boolValues | OverrideGvnLoadCse) : (_boolValues & ~OverrideGvnLoadCse); }
    }

    /// <summary>
    /// Gets or sets whether loop-invariant code motion (hoisting pure computations, <c>BufLen</c>, <c>DataLoad*</c>,
    /// and loop-invariant local reads into loop preheaders) is enabled.
    /// </summary>
    public bool EnableLoopInvariantCodeMotion
    {
        get => GetBool(OverrideLicm, Level is OptimizationLevel.O2 or OptimizationLevel.O3);
        init { _overrideMask |= OverrideLicm; _boolValues = value ? (_boolValues | OverrideLicm) : (_boolValues & ~OverrideLicm); }
    }

    /// <summary>
    /// Gets or sets whether simple trap-free diamond branches are converted into branchless <c>Select*</c> instructions
    /// (which can also unlock SIMD batch vectorization).
    /// </summary>
    public bool EnableIfConversion
    {
        get => GetBool(OverrideIfConversion, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz);
        init { _overrideMask |= OverrideIfConversion; _boolValues = value ? (_boolValues | OverrideIfConversion) : (_boolValues & ~OverrideIfConversion); }
    }

    /// <summary>
    /// Gets or sets the maximum IR instruction count of a non-recursive <c>CallLocal</c> callee eligible for inlining
    /// (<c>0</c> disables inlining; defaults: <c>0</c> at O0/O1, <c>25</c> at O2, <c>80</c> at O3, <c>10</c> at Os, <c>4</c> at Oz).
    /// </summary>
    public int MaxInlineInstructions
    {
        get => (_overrideMask & OverrideMaxInline) != 0
            ? _maxInlineInstructions
            : Level switch
            {
                OptimizationLevel.O2 => 25,
                OptimizationLevel.O3 => 80,
                OptimizationLevel.Os => 10,
                OptimizationLevel.Oz => 4,
                _ => 0,
            };
        init
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), "MaxInlineInstructions cannot be negative.");
            _maxInlineInstructions = value;
            _overrideMask |= OverrideMaxInline;
        }
    }

    /// <summary>
    /// Gets or sets whether non-recursive <c>CallLocal</c> callees with a single call site in the module may be inlined
    /// even when they exceed <see cref="MaxInlineInstructions"/> (bounded to avoid bloat).
    /// </summary>
    public bool InlineSingleCaller
    {
        get => GetBool(OverrideInlineSingle, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os);
        init { _overrideMask |= OverrideInlineSingle; _boolValues = value ? (_boolValues | OverrideInlineSingle) : (_boolValues & ~OverrideInlineSingle); }
    }

    /// <summary>
    /// Gets or sets the maximum unrolling factor for small counted loops (<c>1</c> disables unrolling; <c>4</c> at <see cref="OptimizationLevel.O3"/>).
    /// </summary>
    public int MaxLoopUnrollFactor
    {
        get => (_overrideMask & OverrideMaxUnroll) != 0
            ? _maxLoopUnrollFactor
            : (Level == OptimizationLevel.O3 ? 4 : 1);
        init
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), "MaxLoopUnrollFactor must be at least 1.");
            _maxLoopUnrollFactor = value;
            _overrideMask |= OverrideMaxUnroll;
        }
    }

    /// <summary>
    /// Gets or sets whether unrolled side-effect-free loops coalesce multiple <c>CheckFuel</c> decrements into a single check
    /// per unrolled iteration (<see langword="true"/> at <see cref="OptimizationLevel.O3"/>).
    /// </summary>
    public bool EnableFuelCheckCoalescing
    {
        get => GetBool(OverrideFuelCoalescing, Level == OptimizationLevel.O3);
        init { _overrideMask |= OverrideFuelCoalescing; _boolValues = value ? (_boolValues | OverrideFuelCoalescing) : (_boolValues & ~OverrideFuelCoalescing); }
    }

    /// <summary>
    /// Gets or sets whether exact <see cref="ExecutionOptions.MaxRecursionDepth"/> trap depth must be preserved even for
    /// non-recursive <c>CallLocal</c> chains (<see langword="false"/> by default, treating <c>MaxRecursionDepth</c> as an
    /// approximate stack-safety guard so non-recursive helpers can be inlined freely).
    /// </summary>
    public bool StrictRecursionDepth
    {
        get => GetBool(OverrideStrictRecursion, false);
        init { _overrideMask |= OverrideStrictRecursion; _boolValues = value ? (_boolValues | OverrideStrictRecursion) : (_boolValues & ~OverrideStrictRecursion); }
    }

    /// <summary>
    /// Gets or sets the maximum IR instruction count per function for running expensive <see cref="OptimizationLevel.O2"/>/<see cref="OptimizationLevel.O3"/>
    /// IR passes (anti-DoS compile-time guardrail; functions exceeding this threshold gracefully skip heavy IR passes).
    /// </summary>
    public int MaxIrOptimizerInstructions
    {
        get => (_overrideMask & OverrideMaxIrOptInsns) != 0
            ? _maxIrOptimizerInstructions
            : Level switch
            {
                OptimizationLevel.O3 => 8_192,
                OptimizationLevel.O2 or OptimizationLevel.Os or OptimizationLevel.Oz => 4_096,
                _ => 0,
            };
        init
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), "MaxIrOptimizerInstructions cannot be negative.");
            _maxIrOptimizerInstructions = value;
            _overrideMask |= OverrideMaxIrOptInsns;
        }
    }

    /// <summary>
    /// Gets or sets the backend register allocation strategy for native x86-64 and ARM64 compilation.
    /// </summary>
    public RegisterAllocationMode RegisterAllocation
    {
        get => (_overrideMask & OverrideRegAlloc) != 0
            ? _registerAllocation
            : Level switch
            {
                OptimizationLevel.O0 => RegisterAllocationMode.None,
                OptimizationLevel.O1 => RegisterAllocationMode.LocalCacheAndPinning,
                _ => RegisterAllocationMode.LinearScan,
            };
        init
        {
            _registerAllocation = value;
            _overrideMask |= OverrideRegAlloc;
        }
    }

    /// <summary>
    /// Gets or sets whether trap-free strictly-acyclic functions emit direct context-free register ABI entry points
    /// (<c>F64</c>, <c>F64Predicate</c>, <c>F32</c>, <c>Scalar64</c>). Disabled at <see cref="OptimizationLevel.O0"/> for fastest codegen.
    /// </summary>
    public bool EnableDirectAbi
    {
        get => GetBool(OverrideDirectAbi, Level != OptimizationLevel.O0);
        init { _overrideMask |= OverrideDirectAbi; _boolValues = value ? (_boolValues | OverrideDirectAbi) : (_boolValues & ~OverrideDirectAbi); }
    }

    /// <summary>
    /// Gets or sets when auto-vectorized columnar SIMD batch kernels are compiled
    /// (<see cref="BatchSimdMode.Disabled"/> at O0/Os/Oz, <see cref="BatchSimdMode.Lazy"/> at O1/O2, <see cref="BatchSimdMode.Eager"/> at O3).
    /// </summary>
    public BatchSimdMode BatchSimd
    {
        get => (_overrideMask & OverrideBatchSimd) != 0
            ? _batchSimd
            : Level switch
            {
                OptimizationLevel.O1 or OptimizationLevel.O2 => BatchSimdMode.Lazy,
                OptimizationLevel.O3 => BatchSimdMode.Eager,
                _ => BatchSimdMode.Disabled,
            };
        init
        {
            _batchSimd = value;
            _overrideMask |= OverrideBatchSimd;
        }
    }

    /// <summary>
    /// Gets or sets the level of buffer bounds-check hoisting and elimination performed by native backends.
    /// </summary>
    public BoundsCheckMode BoundsCheckElimination
    {
        get => (_overrideMask & OverrideBoundsCheck) != 0
            ? _boundsCheckElimination
            : Level switch
            {
                OptimizationLevel.O0 => BoundsCheckMode.None,
                OptimizationLevel.Oz => BoundsCheckMode.Local,
                _ => BoundsCheckMode.Full,
            };
        init
        {
            _boundsCheckElimination = value;
            _overrideMask |= OverrideBoundsCheck;
        }
    }

    /// <summary>
    /// Gets or sets whether constant integer division and remainder expand to Lemire/Granlund 64-bit reciprocal-multiply sequences
    /// (faster runtime, larger code size; disabled at <see cref="OptimizationLevel.O0"/>, <see cref="OptimizationLevel.Os"/>, and <see cref="OptimizationLevel.Oz"/>).
    /// </summary>
    public bool EnableMagicConstantDivision
    {
        get => GetBool(OverrideMagicDiv, Level is OptimizationLevel.O1 or OptimizationLevel.O2 or OptimizationLevel.O3);
        init { _overrideMask |= OverrideMagicDiv; _boolValues = value ? (_boolValues | OverrideMagicDiv) : (_boolValues & ~OverrideMagicDiv); }
    }

    /// <summary>
    /// Gets or sets whether compact short-displacement branch encodings (x64 2-byte <c>rel8</c> jumps/branches) are enabled.
    /// </summary>
    public bool EnableShortBranches
    {
        get => GetBool(OverrideShortBranches, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz);
        init { _overrideMask |= OverrideShortBranches; _boolValues = value ? (_boolValues | OverrideShortBranches) : (_boolValues & ~OverrideShortBranches); }
    }

    /// <summary>
    /// Gets or sets whether fixed-frame x86-64 functions omit the <c>RBP</c> frame pointer (addressing via <c>RSP</c>
    /// to save prologue/epilogue bytes and free <c>RBP</c> as an extra callee-saved register).
    /// </summary>
    public bool OmitFramePointer
    {
        get => GetBool(OverrideOmitFp, Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz);
        init { _overrideMask |= OverrideOmitFp; _boolValues = value ? (_boolValues | OverrideOmitFp) : (_boolValues & ~OverrideOmitFp); }
    }

    /// <summary>
    /// Gets or sets whether function entry points are padded to 16-byte boundaries (disabled at O0, Os, and Oz to minimize code size).
    /// </summary>
    public bool AlignFunctions
    {
        get => GetBool(OverrideAlignFunctions, Level is OptimizationLevel.O1 or OptimizationLevel.O2 or OptimizationLevel.O3);
        init { _overrideMask |= OverrideAlignFunctions; _boolValues = value ? (_boolValues | OverrideAlignFunctions) : (_boolValues & ~OverrideAlignFunctions); }
    }

    /// <summary>
    /// Gets or sets whether backward-edge hot loop headers are aligned to 16-byte boundaries (<see langword="true"/> at <see cref="OptimizationLevel.O3"/>).
    /// </summary>
    public bool AlignHotLoops
    {
        get => GetBool(OverrideAlignHotLoops, Level == OptimizationLevel.O3);
        init { _overrideMask |= OverrideAlignHotLoops; _boolValues = value ? (_boolValues | OverrideAlignHotLoops) : (_boolValues & ~OverrideAlignHotLoops); }
    }

    /// <summary>
    /// Gets or sets whether trap epilogue stubs are shared across functions in a module and duplicate Standard+Direct
    /// bodies are suppressed for locally-called functions to minimize code size (<see langword="true"/> at <see cref="OptimizationLevel.Oz"/>).
    /// </summary>
    public bool ShareTrapStubs
    {
        get => GetBool(OverrideShareTrapStubs, Level == OptimizationLevel.Oz);
        init { _overrideMask |= OverrideShareTrapStubs; _boolValues = value ? (_boolValues | OverrideShareTrapStubs) : (_boolValues & ~OverrideShareTrapStubs); }
    }

    /// <summary>
    /// Gets or sets whether floating-point <c>(a * b) + c</c> expressions may be contracted into a single fused multiply-add
    /// (<c>FmaF64</c>/<c>FmaF32</c>). Defaults to <see langword="false"/> to guarantee strict bit-identical IEEE-754 parity across all levels.
    /// </summary>
    public bool AllowFpContraction
    {
        get => GetBool(OverrideFpContraction, false);
        init { _overrideMask |= OverrideFpContraction; _boolValues = value ? (_boolValues | OverrideFpContraction) : (_boolValues & ~OverrideFpContraction); }
    }

    /// <summary>
    /// Gets a value indicating whether any target-independent IR optimization pass is enabled by these options.
    /// </summary>
    internal bool HasAnyIrOptimizations =>
        EnableConstantFoldingAndAlgebraic
        || EnableLocalForwarding
        || EnableDeadCodeAndCfgCleanup
        || EnableValueNumberingAndLoadCse
        || EnableLoopInvariantCodeMotion
        || EnableIfConversion
        || MaxInlineInstructions > 0
        || InlineSingleCaller
        || MaxLoopUnrollFactor > 1
        || AllowFpContraction;

    /// <summary>
    /// Gets a short lowercase tag name for metrics and perf-map labels (e.g. <c>"o0"</c>, <c>"o1"</c>, <c>"o2"</c>, <c>"o3"</c>, <c>"os"</c>, <c>"oz"</c>).
    /// </summary>
    internal string MetricTagName => Level switch
    {
        OptimizationLevel.O0 => "o0",
        OptimizationLevel.O1 => "o1",
        OptimizationLevel.O2 => "o2",
        OptimizationLevel.O3 => "o3",
        OptimizationLevel.Os => "os",
        OptimizationLevel.Oz => "oz",
        _ => "o1",
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool GetBool(uint mask, bool defaultValue)
        => (_overrideMask & mask) != 0 ? (_boolValues & mask) != 0 : defaultValue;

    /// <inheritdoc />
    public bool Equals(OptimizationOptions other) =>
        Level == other.Level
        && EnableConstantFoldingAndAlgebraic == other.EnableConstantFoldingAndAlgebraic
        && EnableLocalForwarding == other.EnableLocalForwarding
        && EnableDeadCodeAndCfgCleanup == other.EnableDeadCodeAndCfgCleanup
        && EnableValueNumberingAndLoadCse == other.EnableValueNumberingAndLoadCse
        && EnableLoopInvariantCodeMotion == other.EnableLoopInvariantCodeMotion
        && EnableIfConversion == other.EnableIfConversion
        && MaxInlineInstructions == other.MaxInlineInstructions
        && InlineSingleCaller == other.InlineSingleCaller
        && MaxLoopUnrollFactor == other.MaxLoopUnrollFactor
        && EnableFuelCheckCoalescing == other.EnableFuelCheckCoalescing
        && StrictRecursionDepth == other.StrictRecursionDepth
        && MaxIrOptimizerInstructions == other.MaxIrOptimizerInstructions
        && RegisterAllocation == other.RegisterAllocation
        && EnableDirectAbi == other.EnableDirectAbi
        && BatchSimd == other.BatchSimd
        && BoundsCheckElimination == other.BoundsCheckElimination
        && EnableMagicConstantDivision == other.EnableMagicConstantDivision
        && EnableShortBranches == other.EnableShortBranches
        && OmitFramePointer == other.OmitFramePointer
        && AlignFunctions == other.AlignFunctions
        && AlignHotLoops == other.AlignHotLoops
        && ShareTrapStubs == other.ShareTrapStubs
        && AllowFpContraction == other.AllowFpContraction;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is OptimizationOptions other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Level);
        h.Add(_overrideMask & ~OverrideLevelSet);
        h.Add(_boolValues);
        h.Add(MaxInlineInstructions);
        h.Add(MaxLoopUnrollFactor);
        h.Add(MaxIrOptimizerInstructions);
        h.Add(RegisterAllocation);
        h.Add(BatchSimd);
        h.Add(BoundsCheckElimination);
        return h.ToHashCode();
    }

    /// <summary>Compares two <see cref="OptimizationOptions"/> values for equality.</summary>
    public static bool operator ==(OptimizationOptions left, OptimizationOptions right) => left.Equals(right);

    /// <summary>Compares two <see cref="OptimizationOptions"/> values for inequality.</summary>
    public static bool operator !=(OptimizationOptions left, OptimizationOptions right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => HasCustomOverrides ? $"{Level} (custom)" : Level.ToString();
}

/// <summary>
/// Configuration for opt-in, per-function adaptive tiered compilation on a <see cref="CompiledModule"/>.
/// </summary>
/// <remarks>
/// <para>
/// Disabled by default (<see cref="Disabled"/>). Enable RyuJIT-style native-first 2-step tiering with
/// <see cref="Default"/>: acyclic functions start at <see cref="ExecutionTier.O0"/> and loop-containing functions
/// start at <see cref="ExecutionTier.O1"/>, automatically promoting hot functions in the background to
/// <see cref="OptimizationLevel.O2"/> (or any custom <see cref="TargetOptimization"/>).
/// </para>
/// <para>
/// Every tier, threshold, and background-compilation setting is customizable. Setting <see cref="InitialTier"/> to
/// <see cref="ExecutionTier.Interpreter"/> defers native code generation completely until a function warms up.
/// </para>
/// </remarks>
public readonly struct TieringOptions : IEquatable<TieringOptions>
{
    private const uint SetInitialTier         = 1u << 0;
    private const uint SetLoopInitialTier     = 1u << 1;
    private const uint SetTargetOptimization  = 1u << 2;
    private const uint SetWarmThreshold       = 1u << 3;
    private const uint SetHotThreshold        = 1u << 4;
    private const uint SetScorchingThreshold  = 1u << 5;
    private const uint SetBackgroundCompile   = 1u << 6;
    private const uint SetMaxConcurrency      = 1u << 7;
    private const uint SetEnableInlineCache   = 1u << 8;
    private const uint SetDeoptMissThreshold  = 1u << 9;

    private readonly bool _enabled;
    private readonly uint _setMask;
    private readonly ExecutionTier _initialTier;
    private readonly ExecutionTier _loopInitialTier;
    private readonly OptimizationOptions _targetOptimization;
    private readonly int _warmThreshold;
    private readonly int _hotThreshold;
    private readonly int _scorchingThreshold;
    private readonly bool _backgroundCompilation;
    private readonly int _maxConcurrentCompilations;
    private readonly bool _enableInlineCacheSpecialization;
    private readonly int _deoptMissThreshold;

    /// <summary>Tiered compilation disabled (default; functions compile once at <see cref="CompilationOptions.Optimization"/>).</summary>
    public static TieringOptions Disabled => default;

    /// <summary>
    /// Default RyuJIT-style native-first 2-step tiering: acyclic functions start at <see cref="ExecutionTier.O0"/>,
    /// loop-containing functions start at <see cref="ExecutionTier.O1"/>, and hot functions promote in the background to
    /// <see cref="OptimizationLevel.O2"/> after 64 invocations.
    /// </summary>
    public static TieringOptions Default => new() { Enabled = true };

    /// <summary>Gets or sets a value indicating whether per-function tiered compilation is enabled.</summary>
    public bool Enabled
    {
        get => _enabled;
        init => _enabled = value;
    }

    /// <summary>
    /// Gets or sets the initial execution tier for acyclic functions (<see cref="ExecutionTier.O0"/> by default when enabled).
    /// </summary>
    public ExecutionTier InitialTier
    {
        get => (_setMask & SetInitialTier) != 0 ? _initialTier : ExecutionTier.O0;
        init
        {
            _initialTier = value;
            _setMask |= SetInitialTier;
        }
    }

    /// <summary>
    /// Gets or sets the initial execution tier for functions containing backward-edge loops or self-recursive calls
    /// (<see cref="ExecutionTier.O1"/> by default, avoiding the Tier-0 single-call loop/recursion performance cliff without OSR).
    /// </summary>
    public ExecutionTier LoopInitialTier
    {
        get => (_setMask & SetLoopInitialTier) != 0 ? _loopInitialTier : ExecutionTier.O1;
        init
        {
            _loopInitialTier = value;
            _setMask |= SetLoopInitialTier;
        }
    }

    /// <summary>
    /// Gets or sets the final steady-state <see cref="OptimizationOptions"/> compiled when a function becomes hot
    /// (<see cref="OptimizationOptions.O2"/> by default; set to <see cref="OptimizationOptions.O3"/> or any custom options).
    /// </summary>
    public OptimizationOptions TargetOptimization
    {
        get => (_setMask & SetTargetOptimization) != 0 ? _targetOptimization : OptimizationOptions.O2;
        init
        {
            _targetOptimization = value;
            _setMask |= SetTargetOptimization;
        }
    }

    /// <summary>
    /// Gets or sets the optional intermediate warm invocation threshold for promoting from <see cref="InitialTier"/> to
    /// <see cref="OptimizationLevel.O1"/> before <see cref="TargetOptimization"/>.
    /// Default is <c>0</c> (2-step RyuJIT-style direct jump from <see cref="InitialTier"/> to <see cref="TargetOptimization"/>).
    /// </summary>
    public int WarmThreshold
    {
        get => (_setMask & SetWarmThreshold) != 0 ? _warmThreshold : 0;
        init
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), "WarmThreshold cannot be negative.");
            _warmThreshold = value;
            _setMask |= SetWarmThreshold;
        }
    }

    /// <summary>
    /// Gets or sets the invocation count threshold that promotes a function to <see cref="OptimizationLevel.O2"/>
    /// (or directly to <see cref="TargetOptimization"/> when its level is not <see cref="OptimizationLevel.O3"/>).
    /// Default is <c>64</c>.
    /// </summary>
    public int HotThreshold
    {
        get => (_setMask & SetHotThreshold) != 0 ? _hotThreshold : 64;
        init
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), "HotThreshold must be at least 1.");
            _hotThreshold = value;
            _setMask |= SetHotThreshold;
        }
    }

    /// <summary>
    /// Gets or sets the invocation count threshold that promotes a hot <see cref="OptimizationLevel.O2"/> function
    /// to <see cref="OptimizationLevel.O3"/> when <see cref="TargetOptimization"/> targets <see cref="OptimizationLevel.O3"/>.
    /// Default is <c>4096</c>.
    /// </summary>
    public int ScorchingThreshold
    {
        get => (_setMask & SetScorchingThreshold) != 0 ? _scorchingThreshold : 4_096;
        init
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), "ScorchingThreshold must be at least 1.");
            _scorchingThreshold = value;
            _setMask |= SetScorchingThreshold;
        }
    }

    /// <summary>
    /// Gets or sets whether tier-up recompilation runs asynchronously on background worker threads
    /// (<see langword="true"/> by default on desktop/server; automatically runs synchronously on single-threaded <c>browser-wasm</c>).
    /// Set to <see langword="false"/> for deterministic synchronous tiering in benchmarks and tests.
    /// </summary>
    public bool BackgroundCompilation
    {
        get => (_setMask & SetBackgroundCompile) != 0 ? _backgroundCompilation : true;
        init
        {
            _backgroundCompilation = value;
            _setMask |= SetBackgroundCompile;
        }
    }

    /// <summary>
    /// Gets or sets the maximum number of concurrent background tier-up compilations permitted per module (default <c>2</c>).
    /// </summary>
    public int MaxConcurrentCompilations
    {
        get => (_setMask & SetMaxConcurrency) != 0 ? _maxConcurrentCompilations : 2;
        init
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), "MaxConcurrentCompilations must be at least 1.");
            _maxConcurrentCompilations = value;
            _setMask |= SetMaxConcurrency;
        }
    }

    /// <summary>
    /// Gets or sets whether Tier-0 type profiling feeds profile-guided guarded devirtualization (monomorphic and bimorphic
    /// inline caches) during Tier-1 optimization (<see langword="true"/> by default).
    /// </summary>
    public bool EnableInlineCacheSpecialization
    {
        get => (_setMask & SetEnableInlineCache) != 0 ? _enableInlineCacheSpecialization : true;
        init
        {
            _enableInlineCacheSpecialization = value;
            _setMask |= SetEnableInlineCache;
        }
    }

    /// <summary>
    /// Gets or sets the number of Tier-1 guarded fast-path misses on a specialized inline cache before MicroJit triggers
    /// a bounded re-specialization (e.g., monomorphic to bimorphic to megamorphic). Default is <c>16</c>; set to <c>0</c>
    /// to disable miss-triggered deoptimization recompilation.
    /// </summary>
    public int DeoptMissThreshold
    {
        get => (_setMask & SetDeoptMissThreshold) != 0 ? _deoptMissThreshold : 16;
        init
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), "DeoptMissThreshold cannot be negative.");
            _deoptMissThreshold = value;
            _setMask |= SetDeoptMissThreshold;
        }
    }

    /// <inheritdoc />
    public bool Equals(TieringOptions other) =>
        Enabled == other.Enabled
        && InitialTier == other.InitialTier
        && LoopInitialTier == other.LoopInitialTier
        && TargetOptimization == other.TargetOptimization
        && WarmThreshold == other.WarmThreshold
        && HotThreshold == other.HotThreshold
        && ScorchingThreshold == other.ScorchingThreshold
        && BackgroundCompilation == other.BackgroundCompilation
        && MaxConcurrentCompilations == other.MaxConcurrentCompilations
        && EnableInlineCacheSpecialization == other.EnableInlineCacheSpecialization
        && DeoptMissThreshold == other.DeoptMissThreshold;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TieringOptions other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Enabled);
        h.Add(InitialTier);
        h.Add(LoopInitialTier);
        h.Add(TargetOptimization);
        h.Add(WarmThreshold);
        h.Add(HotThreshold);
        h.Add(ScorchingThreshold);
        h.Add(BackgroundCompilation);
        h.Add(MaxConcurrentCompilations);
        h.Add(EnableInlineCacheSpecialization);
        h.Add(DeoptMissThreshold);
        return h.ToHashCode();
    }

    /// <summary>Compares two <see cref="TieringOptions"/> values for equality.</summary>
    public static bool operator ==(TieringOptions left, TieringOptions right) => left.Equals(right);

    /// <summary>Compares two <see cref="TieringOptions"/> values for inequality.</summary>
    public static bool operator !=(TieringOptions left, TieringOptions right) => !left.Equals(right);
}
