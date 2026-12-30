using MicroJit.Ir;
using MicroJit.Runtime;

#if MICROJIT_LEGACY_BASE
namespace MicroJit.Runtime
{
    /// <summary>
    /// Compatibility placeholder used only when the PR benchmark workflow compiles this harness
    /// against a pre-preset base commit (such as <c>main</c> prior to <see cref="OptimizationLevel"/>)
    /// so default (<c>O1</c>) benchmarks compare under identical BenchmarkDotNet parameter keys.
    /// </summary>
    public enum OptimizationLevel : byte
    {
        O0 = 0,
        O1 = 1,
        O2 = 2,
        O3 = 3,
        Os = 4,
        Oz = 5,
    }
}
#endif

namespace MicroJit.Benchmarks
{
    internal static class BenchmarkCompat
    {
        public static CompilationOptions CreateOptions(JitBackendKind backend, OptimizationLevel level)
        {
#if MICROJIT_LEGACY_BASE
            _ = level;
            return new CompilationOptions
            {
                Backend = backend,
            };
#else
            return new CompilationOptions
            {
                Backend = backend,
                Optimization = OptimizationOptions.FromLevel(level),
            };
#endif
        }

        public static byte[] EmitX64(IrModule ir, OptimizationLevel level)
        {
#if MICROJIT_LEGACY_BASE
            _ = level;
            return JitCompiler.EmitX64MachineCode(ir, windowsAbi: false);
#else
            return JitCompiler.EmitX64MachineCode(ir, windowsAbi: false, OptimizationOptions.FromLevel(level));
#endif
        }

        public static byte[] EmitArm64(IrModule ir, OptimizationLevel level)
        {
#if MICROJIT_LEGACY_BASE
            _ = level;
            return JitCompiler.EmitArm64MachineCode(ir);
#else
            return JitCompiler.EmitArm64MachineCode(ir, OptimizationOptions.FromLevel(level));
#endif
        }

        public static byte[] EmitWasm(IrModule ir, OptimizationLevel level)
        {
#if MICROJIT_LEGACY_BASE
            _ = level;
            return JitCompiler.EmitWasmModule(ir);
#else
            return JitCompiler.EmitWasmModule(ir, OptimizationOptions.FromLevel(level));
#endif
        }

        public static int CountOptimizedIrInstructions(IrModule ir, OptimizationLevel level)
        {
#if MICROJIT_LEGACY_BASE
            _ = level;
            var optIr = ir;
#else
            var optIr = JitCompiler.OptimizeIr(ir, OptimizationOptions.FromLevel(level));
#endif
            int irOps = 0;
            for (int i = 0; i < optIr.Functions.Length; i++)
                irOps += optIr.Functions[i].Instructions.Length;
            return irOps;
        }
    }
}
