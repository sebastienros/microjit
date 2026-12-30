using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class DifferentialFuzzerTests
{
    [Fact]
    public void DifferentialFuzz_300RandomIntegerAndControlFlowPrograms_BitExactParity()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var rng = new Random(20261218);
        for (int iter = 0; iter < 300; iter++)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction($"fuzz_int_{iter}", IrType.I64, IrType.I64, IrType.I64);
            var vals = new List<ValI64>
            {
                fn.ArgI64(0),
                fn.ArgI64(1),
                fn.ConstI64(rng.Next(-100, 100)),
                fn.ConstI64(rng.NextInt64(-10_000_000_000L, 10_000_000_000L)),
            };
            var locA = fn.DeclareLocalI64();
            var locB = fn.DeclareLocalI64();
            var locCnt = fn.DeclareLocalI32();
            fn.StoreLocal(locA, vals[0]);
            fn.StoreLocal(locB, vals[1]);

            int steps = rng.Next(12, 32);
            for (int s = 0; s < steps; s++)
            {
                var lhs = vals[rng.Next(vals.Count)];
                var rhs = vals[rng.Next(vals.Count)];
                int constDiv = rng.Next(6) switch { 0 => 3, 1 => -7, 2 => 10, 3 => 16, 4 => -13, _ => 97 };
                ValI64 next = rng.Next(21) switch
                {
                    0 => fn.Add(lhs, rhs),
                    1 => fn.Sub(lhs, rhs),
                    2 => fn.Mul(lhs, rhs),
                    3 => fn.And(lhs, rhs),
                    4 => fn.Or(lhs, rhs),
                    5 => fn.Xor(lhs, rhs),
                    6 => fn.Shl(lhs, fn.ConstI64(rng.Next(0, 63))),
                    7 => fn.ShrS(lhs, fn.ConstI64(rng.Next(0, 63))),
                    8 => fn.ShrU(lhs, fn.ConstI64(rng.Next(0, 63))),
                    9 => fn.Neg(lhs),
                    10 => fn.DivS(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    11 => fn.RemS(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    12 => fn.DivU(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    13 => fn.RemU(lhs, fn.Or(rhs, fn.ConstI64(1))),
                    14 => fn.DivS(lhs, fn.ConstI64(constDiv)),
                    15 => fn.RemS(lhs, fn.ConstI64(constDiv)),
                    16 => fn.DivU(lhs, fn.ConstI64(Math.Abs(constDiv))),
                    17 => fn.RemU(lhs, fn.ConstI64(Math.Abs(constDiv))),
                    18 => fn.Select(fn.LtU(lhs, rhs), lhs, rhs),
                    19 => fn.Add(fn.Clz(lhs), fn.Add(fn.Ctz(rhs), fn.Popcnt(lhs))),
                    _ => fn.Add(fn.LoadLocal(locA), fn.LoadLocal(locB)),
                };
                vals.Add(next);

                if (rng.Next(4) == 0)
                {
                    fn.IfElse(fn.LtS(next, fn.ConstI64(500)),
                        () => fn.StoreLocal(locA, fn.Xor(fn.LoadLocal(locA), next)),
                        () => fn.StoreLocal(locB, fn.Add(fn.LoadLocal(locB), fn.ConstI64(3))));
                }
            }

            // Small bounded loop to exercise backward edges + register-pinned loop counters
            fn.While(() => fn.LtS(fn.LoadLocal(locCnt), fn.ConstI32(5)), () =>
            {
                fn.StoreLocal(locA, fn.Add(fn.LoadLocal(locA), fn.ToI64(fn.LoadLocal(locCnt))));
                fn.StoreLocal(locCnt, fn.Add(fn.LoadLocal(locCnt), fn.ConstI32(1)));
            });

            fn.Return(fn.Xor(vals[^1], fn.Add(fn.LoadLocal(locA), fn.LoadLocal(locB))));
            var mod = mb.Build();

            long a0 = rng.NextInt64(-100_000, 100_000);
            long a1 = rng.NextInt64(-100_000, 100_000);

            using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
            using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);

            long rInterp = interp.GetFunction(new FuncId(0)).InvokeI64(a0, a1);
            long rNative = native.GetFunction(new FuncId(0)).InvokeI64(a0, a1);
            Assert.Equal(rInterp, rNative);
        }
    }

    [Fact]
    public void DifferentialFuzz_150RandomFloatAndBufferPrograms_BitExactParity()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var rng = new Random(99887766);
        for (int iter = 0; iter < 150; iter++)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction($"fuzz_fp_{iter}", IrType.F64, IrType.F64, IrType.F64);
            var vals = new List<ValF64>
            {
                fn.ArgF64(0),
                fn.ArgF64(1),
                fn.ConstF64(rng.NextDouble() * 50.0 - 25.0),
                fn.BufLoadF64(new BufferId(0), fn.ConstI32(0)),
                fn.BufLoadF64(new BufferId(0), fn.ConstI32(8)),
            };

            int steps = rng.Next(8, 20);
            for (int s = 0; s < steps; s++)
            {
                var a = vals[rng.Next(vals.Count)];
                var b = vals[rng.Next(vals.Count)];
                var c = vals[rng.Next(vals.Count)];
                ValF64 next = rng.Next(13) switch
                {
                    0 => fn.Add(a, b),
                    1 => fn.Sub(a, b),
                    2 => fn.Mul(a, b),
                    3 => fn.Div(a, fn.Add(fn.Abs(b), fn.ConstF64(1.0))),
                    4 => fn.Sqrt(fn.Abs(a)),
                    5 => fn.Abs(a),
                    6 => fn.Neg(a),
                    7 => fn.Floor(a),
                    8 => fn.Ceil(a),
                    9 => fn.Min(a, b),
                    10 => fn.Fma(a, b, c),
                    11 => fn.Select(fn.Lt(a, b), a, c),
                    _ => fn.Max(a, b),
                };
                vals.Add(next);
            }
            fn.Return(vals[^1]);
            var mod = mb.Build();

            double[] buf = [rng.NextDouble() * 10.0 - 5.0, rng.NextDouble() * 10.0 - 5.0];
            double x = rng.NextDouble() * 20.0 - 10.0;
            double y = rng.NextDouble() * 20.0 - 10.0;

            using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
            using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);

            long bitsI = interp.GetFunction(new FuncId(0)).InvokeWithDoubles(buf, BitConverter.DoubleToInt64Bits(x), BitConverter.DoubleToInt64Bits(y));
            long bitsN = native.GetFunction(new FuncId(0)).InvokeWithDoubles(buf, BitConverter.DoubleToInt64Bits(x), BitConverter.DoubleToInt64Bits(y));

            Assert.Equal(bitsI, bitsN);
        }
    }

    [Fact]
    public void DifferentialFuzz_150RandomF32_8Arg_AndBatchSimdPrograms_BitExactParity()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        var rng = new Random(0xF32_8A26);
        for (int iter = 0; iter < 150; iter++)
        {
            // (a) 4-arg F32 SIMD-eligible DAG tested both scalar AND via InvokeBatch!
            if ((iter & 1) == 0)
            {
                var mb = new IrModuleBuilder();
                var fn = mb.DefineFunction($"fuzz_f32_simd_{iter}", IrType.F32, IrType.F32, IrType.F32, IrType.F32, IrType.F32);
                var vals = new List<ValF32>
                {
                    fn.ArgF32(0),
                    fn.ArgF32(1),
                    fn.ArgF32(2),
                    fn.ArgF32(3),
                    fn.ConstF32((float)(rng.NextDouble() * 20.0 - 10.0)),
                };
                int steps = rng.Next(6, 16);
                for (int s = 0; s < steps; s++)
                {
                    var a = vals[rng.Next(vals.Count)];
                    var b = vals[rng.Next(vals.Count)];
                    var c = vals[rng.Next(vals.Count)];
                    ValF32 next = rng.Next(12) switch
                    {
                        0 => fn.Add(a, b),
                        1 => fn.Sub(a, b),
                        2 => fn.Mul(a, b),
                        3 => fn.Div(a, fn.Add(fn.Abs(b), fn.ConstF32(0.5f))),
                        4 => fn.Sqrt(fn.Abs(a)),
                        5 => fn.Abs(a),
                        6 => fn.Neg(a),
                        7 => fn.Floor(a),
                        8 => fn.Ceil(a),
                        9 => fn.Min(a, b),
                        10 => fn.Max(a, b),
                        _ => fn.Select(fn.And(fn.Ge(a, b), fn.Ne(c, fn.ConstF32(0f))), fn.Fma(a, b, c), a),
                    };
                    vals.Add(next);
                }
                fn.Return(vals[^1]);
                var mod = mb.Build();

                using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
                using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);
                var fi = interp.GetFunction(new FuncId(0));
                var fnat = native.GetFunction(new FuncId(0));
                Assert.True(fnat.UsesDirectAbi);
                Assert.True(fnat.CanCompileSimdBatchKernel);
                Assert.False(fnat.HasSimdBatchKernel);

                int n = 19; // exercises full AVX2/SSE2/NEON vectors + remainder tail!
                var c0 = new float[n]; var c1 = new float[n]; var c2 = new float[n]; var c3 = new float[n];
                for (int i = 0; i < n; i++)
                {
                    c0[i] = i == 5 ? float.NaN : (float)(rng.NextDouble() * 16.0 - 8.0);
                    c1[i] = (float)(rng.NextDouble() * 16.0 - 8.0);
                    c2[i] = i == 17 ? -0.0f : (float)(rng.NextDouble() * 16.0 - 8.0);
                    c3[i] = (float)(rng.NextDouble() * 16.0 - 8.0);
                }

                var outI = new float[n];
                var outN = new float[n];
                fi.InvokeBatch(c0, c1, c2, c3, outI);
                fnat.InvokeBatch(c0, c1, c2, c3, outN);
                Assert.True(fnat.HasSimdBatchKernel);

                for (int i = 0; i < n; i++)
                {
                    float scalarN = fnat.InvokeF32(c0[i], c1[i], c2[i], c3[i]);
                    if (float.IsNaN(outI[i]))
                    {
                        Assert.True(float.IsNaN(outN[i]));
                        Assert.True(float.IsNaN(scalarN));
                    }
                    else
                    {
                        Assert.Equal(BitConverter.SingleToInt32Bits(outI[i]), BitConverter.SingleToInt32Bits(outN[i]));
                        Assert.Equal(BitConverter.SingleToInt32Bits(outI[i]), BitConverter.SingleToInt32Bits(scalarN));
                    }
                }
            }
            else
            {
                // (b) Mixed 8-parameter I32/I64/F32/F64 function with nested loop hot locals & I32 strength reduction
                var paramTypes = new IrType[8];
                for (int p = 0; p < 8; p++)
                    paramTypes[p] = (p & 3) switch { 0 => IrType.I32, 1 => IrType.I64, 2 => IrType.F32, _ => IrType.F64 };

                var mb = new IrModuleBuilder();
                var fn = mb.DefineFunction($"fuzz_8arg_{iter}", IrType.I64, paramTypes);

                // Cold entry locals (declared first) + hot nested-loop locals (declared later!)
                var cold = new LocalI64[6];
                for (int k = 0; k < cold.Length; k++)
                {
                    cold[k] = fn.DeclareLocalI64();
                    fn.StoreLocal(cold[k], fn.ConstI64(k + 1));
                }
                var hotAcc = fn.DeclareLocalI64();
                var hotF32 = fn.DeclareLocalF32();
                var outerIdx = fn.DeclareLocalI32();
                var innerIdx = fn.DeclareLocalI32();

                int div32 = rng.Next(4) switch { 0 => 5, 1 => -9, 2 => 8, _ => 11 };
                var seed32 = fn.Add(fn.DivS(fn.ArgI32(0), fn.ConstI32(div32)), fn.RemU(fn.ArgI32(4), fn.ConstI32(7)));
                var bits32 = fn.Add(fn.Clz(seed32), fn.Xor(fn.Ctz(fn.ArgI32(0)), fn.Popcnt(fn.ArgI32(4))));
                fn.StoreLocal(hotAcc, fn.Add(fn.ArgI64(1), fn.Add(fn.ArgI64(5), fn.ToI64(bits32))));
                fn.StoreLocal(hotF32, fn.Fma(fn.ArgF32(2), fn.ArgF32(6), fn.ToF32(fn.Add(fn.ArgF64(3), fn.ArgF64(7)))));

                fn.StoreLocal(outerIdx, fn.ConstI32(0));
                fn.While(() => fn.LtS(fn.LoadLocal(outerIdx), fn.ConstI32(3)), () =>
                {
                    fn.StoreLocal(innerIdx, fn.ConstI32(0));
                    fn.While(() => fn.LtS(fn.LoadLocal(innerIdx), fn.ConstI32(4)), () =>
                    {
                        var cur = fn.LoadLocal(hotAcc);
                        var step = fn.ToI64(fn.Add(fn.LoadLocal(outerIdx), fn.LoadLocal(innerIdx)));
                        fn.StoreLocal(hotAcc, fn.Select(fn.GeU(cur, step), fn.Add(cur, step), fn.Xor(cur, step)));
                        fn.StoreLocal(hotF32, fn.Add(fn.LoadLocal(hotF32), fn.ConstF32(0.25f)));
                        fn.StoreLocal(innerIdx, fn.Add(fn.LoadLocal(innerIdx), fn.ConstI32(1)));
                    });
                    fn.StoreLocal(outerIdx, fn.Add(fn.LoadLocal(outerIdx), fn.ConstI32(1)));
                });

                var res = fn.Add(fn.LoadLocal(hotAcc), fn.ToI64(fn.BitCastToI32(fn.LoadLocal(hotF32))));
                for (int k = 0; k < cold.Length; k++)
                    res = fn.Add(res, fn.LoadLocal(cold[k]));
                fn.Return(res);

                var mod = mb.Build();
                using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
                using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);

                long a0 = rng.Next(-50_000, 50_000);
                long a1 = rng.NextInt64(-1_000_000, 1_000_000);
                long a2 = (uint)BitConverter.SingleToInt32Bits((float)(rng.NextDouble() * 10.0 - 5.0));
                long a3 = BitConverter.DoubleToInt64Bits(rng.NextDouble() * 10.0 - 5.0);
                long a4 = rng.Next(-50_000, 50_000);
                long a5 = rng.NextInt64(-1_000_000, 1_000_000);
                long a6 = (uint)BitConverter.SingleToInt32Bits((float)(rng.NextDouble() * 10.0 - 5.0));
                long a7 = BitConverter.DoubleToInt64Bits(rng.NextDouble() * 10.0 - 5.0);

                long rI = interp.GetFunction(new FuncId(0)).InvokeRaw(a0, a1, a2, a3, a4, a5, a6, a7);
                long rN = native.GetFunction(new FuncId(0)).InvokeRaw(a0, a1, a2, a3, a4, a5, a6, a7);
                Assert.Equal(rI, rN);
            }
        }
    }
}
