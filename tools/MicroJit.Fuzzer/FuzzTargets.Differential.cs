using System.Runtime.InteropServices;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Fuzzer;

internal sealed record FuzzFinding(string Suite, int Iteration, int Seed, string Summary);

internal sealed record SuiteResult(string Name, long Iterations, long Checks, TimeSpan Elapsed, List<FuzzFinding> Findings);

internal static class DifferentialFuzzTargets
{
    private static readonly int[] EdgeI32 =
    [
        0, 1, -1, 2, -2, 7, 15, 16, 31, 32, 33, 63, 64, 127, 128, -128, 255, 256,
        short.MaxValue, short.MinValue, int.MaxValue, int.MinValue, int.MinValue + 1, int.MaxValue - 1,
        0x5555_5555, unchecked((int)0xAAAA_AAAA), unchecked((int)0x8000_0001),
    ];

    private static readonly long[] EdgeI64 =
    [
        0L, 1L, -1L, 2L, -2L, 31L, 32L, 63L, 64L, -64L,
        int.MaxValue, int.MinValue, (long)int.MaxValue + 1, (long)int.MinValue - 1,
        uint.MaxValue, (long)uint.MaxValue + 1,
        long.MaxValue, long.MinValue, long.MinValue + 1, long.MaxValue - 1,
        0x0123_4567_89AB_CDEFL, unchecked((long)0xFEDC_BA98_7654_3210UL),
    ];

    private static readonly double[] EdgeF64 =
    [
        0.0, -0.0, 1.0, -1.0, 0.5, -0.5, 2.5, -2.5, 42.75, -42.75,
        1e-10, -1e-10, 1e12, -1e12, 2147483647.0, -2147483648.0,
        double.Epsilon, -double.Epsilon, double.PositiveInfinity, double.NegativeInfinity, double.NaN,
    ];

    private static readonly float[] EdgeF32 =
    [
        0.0f, -0.0f, 1.0f, -1.0f, 0.5f, -0.5f, 2.5f, -2.5f, 42.75f, -42.75f,
        1e-6f, -1e-6f, 1e6f, -1e6f, 2147483648.0f, -2147483648.0f,
        float.Epsilon, -float.Epsilon, float.PositiveInfinity, float.NegativeInfinity, float.NaN,
    ];

    private static readonly int[] ConstDivisors32 = [1, -1, 2, -2, 3, -3, 4, -5, 7, -8, 10, 13, -17, 64, 100, 1000];
    private static readonly long[] ConstDivisors64 = [1L, -1L, 2L, -2L, 3L, -3L, 5L, -7L, 8L, 10L, -13L, 64L, 1000L, 1_000_000_007L];

    private readonly record struct ExecOutcome(bool Trapped, TrapKind Trap, string? HostExType, long RawValue);

    private static ExecOutcome RunRaw(ref ExecutionSession s, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0)
    {
        try { return new ExecOutcome(false, TrapKind.None, null, s.InvokeRaw(a0, a1, a2, a3)); }
        catch (JitTrapException ex) { return new ExecOutcome(true, ex.Trap, null, 0); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("FUZZ_HOST_EX:", StringComparison.Ordinal))
        { return new ExecOutcome(true, TrapKind.HostException, ex.Message, 0); }
    }

    private static ExecOutcome RunI64(ref ExecutionSession s, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0)
    {
        try { return new ExecOutcome(false, TrapKind.None, null, s.InvokeI64(a0, a1, a2, a3)); }
        catch (JitTrapException ex) { return new ExecOutcome(true, ex.Trap, null, 0); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("FUZZ_HOST_EX:", StringComparison.Ordinal))
        { return new ExecOutcome(true, TrapKind.HostException, ex.Message, 0); }
    }

    private static ExecOutcome RunRoBytes(ref ExecutionSession s, ReadOnlySpan<byte> buf, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0)
    {
        try { return new ExecOutcome(false, TrapKind.None, null, s.InvokeWithReadOnlyBytes(buf, a0, a1, a2, a3)); }
        catch (JitTrapException ex) { return new ExecOutcome(true, ex.Trap, null, 0); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("FUZZ_HOST_EX:", StringComparison.Ordinal))
        { return new ExecOutcome(true, TrapKind.HostException, ex.Message, 0); }
    }

    private static ExecOutcome RunBytes(ref ExecutionSession s, Span<byte> buf, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0)
    {
        try { return new ExecOutcome(false, TrapKind.None, null, s.InvokeWithBytes(buf, a0, a1, a2, a3)); }
        catch (JitTrapException ex) { return new ExecOutcome(true, ex.Trap, null, 0); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("FUZZ_HOST_EX:", StringComparison.Ordinal))
        { return new ExecOutcome(true, TrapKind.HostException, ex.Message, 0); }
    }

    private static ExecOutcome RunRoChars(ref ExecutionSession s, ReadOnlySpan<char> buf, long a0 = 0, long a1 = 0, long a2 = 0, long a3 = 0)
    {
        try { return new ExecOutcome(false, TrapKind.None, null, s.InvokeWithReadOnlyChars(buf, a0, a1, a2, a3)); }
        catch (JitTrapException ex) { return new ExecOutcome(true, ex.Trap, null, 0); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("FUZZ_HOST_EX:", StringComparison.Ordinal))
        { return new ExecOutcome(true, TrapKind.HostException, ex.Message, 0); }
    }

    private static bool OutcomesMatch(ExecOutcome a, ExecOutcome b, IrType retType)
    {
        if (a.Trapped != b.Trapped) return false;
        if (a.Trapped) return a.Trap == b.Trap && a.HostExType == b.HostExType;

        if (retType == IrType.I32)
            return (int)a.RawValue == (int)b.RawValue;

        if (retType == IrType.F32)
        {
            float fa = BitConverter.Int32BitsToSingle((int)a.RawValue);
            float fb = BitConverter.Int32BitsToSingle((int)b.RawValue);
            if (float.IsNaN(fa) && float.IsNaN(fb)) return true;
            return (int)a.RawValue == (int)b.RawValue;
        }

        if (retType == IrType.F64)
        {
            double da = BitConverter.Int64BitsToDouble(a.RawValue);
            double db = BitConverter.Int64BitsToDouble(b.RawValue);
            if (double.IsNaN(da) && double.IsNaN(db)) return true;
            return a.RawValue == b.RawValue;
        }

        return a.RawValue == b.RawValue;
    }

    private static string FormatOutcome(ExecOutcome o, IrType retType)
    {
        if (o.Trapped) return o.HostExType is not null ? $"HostEx({o.HostExType})" : $"Trap({o.Trap})";
        return retType switch
        {
            IrType.I32 => $"I32({(int)o.RawValue} / 0x{(uint)(int)o.RawValue:X8})",
            IrType.F32 => $"F32({BitConverter.Int32BitsToSingle((int)o.RawValue):R} / 0x{(uint)(int)o.RawValue:X8})",
            IrType.F64 => $"F64({BitConverter.Int64BitsToDouble(o.RawValue):R} / 0x{(ulong)o.RawValue:X16})",
            _ => $"I64({o.RawValue} / 0x{(ulong)o.RawValue:X16})",
        };
    }

    /// <summary>
    /// Suite 1: Mixed I32/I64/F32/F64 scalars, conversions, bitcasts, variable shifts, signed/unsigned comparisons,
    /// constant-divisor strength reduction, Clz/Ctz/Popcnt, Select, Fma, FP edge cases, register spilling, and trap parity.
    /// </summary>
    public static SuiteResult RunMixedScalarAndEdgeFuzz(int baseSeed, int iterations, bool stopOnFirst)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var findings = new List<FuzzFinding>();
        long checks = 0;

        for (int iter = 0; iter < iterations; iter++)
        {
            int seed = unchecked(baseSeed + iter * 7919);
            var rng = new Random(seed);

            IrType retType = (iter % 4) switch { 0 => IrType.I32, 1 => IrType.I64, 2 => IrType.F32, _ => IrType.F64 };
            int paramCount = rng.Next(1, 5);
            var paramTypes = new IrType[paramCount];
            for (int p = 0; p < paramCount; p++)
                paramTypes[p] = rng.Next(4) switch { 0 => IrType.I32, 1 => IrType.I64, 2 => IrType.F32, _ => IrType.F64 };

            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction($"mix_{iter}", retType, paramTypes);

            var i32s = new List<ValI32> { fn.ConstI32(PickI32(rng)), fn.ConstI32(PickI32(rng)) };
            var i64s = new List<ValI64> { fn.ConstI64(PickI64(rng)), fn.ConstI64(PickI64(rng)) };
            var f32s = new List<ValF32> { fn.ConstF32(PickF32(rng)), fn.ConstF32(PickF32(rng)) };
            var f64s = new List<ValF64> { fn.ConstF64(PickF64(rng)), fn.ConstF64(PickF64(rng)) };

            for (int p = 0; p < paramCount; p++)
            {
                switch (paramTypes[p])
                {
                    case IrType.I32: i32s.Add(fn.ArgI32(p)); break;
                    case IrType.I64: i64s.Add(fn.ArgI64(p)); break;
                    case IrType.F32: f32s.Add(fn.ArgF32(p)); break;
                    case IrType.F64: f64s.Add(fn.ArgF64(p)); break;
                }
            }

            // Declare 2..12 locals across I32/I64/F32/F64 to exercise loop-weighted pinning and stack spilling
            int locCount = rng.Next(2, 13);
            var locI32 = new List<LocalI32>();
            var locI64 = new List<LocalI64>();
            var locF32 = new List<LocalF32>();
            var locF64 = new List<LocalF64>();
            for (int l = 0; l < locCount; l++)
            {
                switch (rng.Next(4))
                {
                    case 0:
                        var l32 = fn.DeclareLocalI32();
                        fn.StoreLocal(l32, i32s[rng.Next(i32s.Count)]);
                        locI32.Add(l32);
                        break;
                    case 1:
                        var l64 = fn.DeclareLocalI64();
                        fn.StoreLocal(l64, i64s[rng.Next(i64s.Count)]);
                        locI64.Add(l64);
                        break;
                    case 2:
                        var lf32 = fn.DeclareLocalF32();
                        fn.StoreLocal(lf32, f32s[rng.Next(f32s.Count)]);
                        locF32.Add(lf32);
                        break;
                    default:
                        var lf = fn.DeclareLocalF64();
                        fn.StoreLocal(lf, f64s[rng.Next(f64s.Count)]);
                        locF64.Add(lf);
                        break;
                }
            }

            int steps = rng.Next(12, 36);
            bool allowTraps = (iter % 5) == 0; // 20% intentionally allow div-by-zero / INT_MIN / -1 traps

            for (int s = 0; s < steps; s++)
            {
                int kind = rng.Next(6);
                if (kind == 0)
                {
                    var a = i32s[rng.Next(i32s.Count)];
                    var b = i32s[rng.Next(i32s.Count)];
                    var c = i32s[rng.Next(i32s.Count)];
                    int cd = ConstDivisors32[rng.Next(ConstDivisors32.Length)];
                    if (!allowTraps && cd == -1) cd = 3;
                    ValI32 v = rng.Next(30) switch
                    {
                        0 => fn.Add(a, b),
                        1 => fn.Sub(a, b),
                        2 => fn.Mul(a, b),
                        3 => allowTraps ? fn.DivS(a, b) : fn.DivS(a, fn.Or(b, fn.ConstI32(1))),
                        4 => allowTraps ? fn.RemS(a, b) : fn.RemS(a, fn.Or(b, fn.ConstI32(1))),
                        5 => allowTraps ? fn.DivU(a, b) : fn.DivU(a, fn.Or(b, fn.ConstI32(1))),
                        6 => allowTraps ? fn.RemU(a, b) : fn.RemU(a, fn.Or(b, fn.ConstI32(1))),
                        7 => fn.DivS(a, fn.ConstI32(cd)),
                        8 => fn.RemS(a, fn.ConstI32(cd)),
                        9 => fn.DivU(a, fn.ConstI32(cd)),
                        10 => fn.RemU(a, fn.ConstI32(cd)),
                        11 => fn.Neg(a),
                        12 => fn.And(a, b),
                        13 => fn.Or(a, b),
                        14 => fn.Xor(a, b),
                        15 => fn.Shl(a, b),
                        16 => fn.ShrS(a, b),
                        17 => fn.ShrU(a, b),
                        18 => fn.Clz(a),
                        19 => fn.Ctz(a),
                        20 => fn.Popcnt(a),
                        21 => fn.Select(c, a, b),
                        22 => fn.Eq(a, b),
                        23 => fn.Ne(a, b),
                        24 => fn.LtS(a, b),
                        25 => fn.LeS(a, b),
                        26 => fn.GtS(a, b),
                        27 => fn.GeS(a, b),
                        28 => fn.LtU(a, b),
                        _ => rng.Next(3) switch { 0 => fn.LeU(a, b), 1 => fn.GtU(a, b), _ => fn.GeU(a, b) },
                    };
                    i32s.Add(v);
                    if (locI32.Count > 0 && rng.Next(3) == 0)
                    {
                        var l = locI32[rng.Next(locI32.Count)];
                        fn.StoreLocal(l, v);
                        i32s.Add(fn.LoadLocal(l));
                    }
                }
                else if (kind == 1)
                {
                    var a = i64s[rng.Next(i64s.Count)];
                    var b = i64s[rng.Next(i64s.Count)];
                    var cond = i32s[rng.Next(i32s.Count)];
                    long cd = ConstDivisors64[rng.Next(ConstDivisors64.Length)];
                    if (!allowTraps && cd == -1L) cd = 5L;
                    int op = rng.Next(30);
                    if (op < 20)
                    {
                        ValI64 v = op switch
                        {
                            0 => fn.Add(a, b),
                            1 => fn.Sub(a, b),
                            2 => fn.Mul(a, b),
                            3 => allowTraps ? fn.DivS(a, b) : fn.DivS(a, fn.Or(b, fn.ConstI64(1))),
                            4 => allowTraps ? fn.RemS(a, b) : fn.RemS(a, fn.Or(b, fn.ConstI64(1))),
                            5 => allowTraps ? fn.DivU(a, b) : fn.DivU(a, fn.Or(b, fn.ConstI64(1))),
                            6 => allowTraps ? fn.RemU(a, b) : fn.RemU(a, fn.Or(b, fn.ConstI64(1))),
                            7 => fn.DivS(a, fn.ConstI64(cd)),
                            8 => fn.RemS(a, fn.ConstI64(cd)),
                            9 => fn.DivU(a, fn.ConstI64(cd)),
                            10 => fn.RemU(a, fn.ConstI64(cd)),
                            11 => fn.Neg(a),
                            12 => fn.And(a, b),
                            13 => fn.Or(a, b),
                            14 => fn.Xor(a, b),
                            15 => fn.Shl(a, b),
                            16 => fn.ShrS(a, b),
                            17 => fn.ShrU(a, b),
                            18 => rng.Next(3) switch { 0 => fn.Clz(a), 1 => fn.Ctz(a), _ => fn.Popcnt(a) },
                            _ => fn.Select(cond, a, b),
                        };
                        i64s.Add(v);
                        if (locI64.Count > 0 && rng.Next(3) == 0)
                        {
                            var l = locI64[rng.Next(locI64.Count)];
                            fn.StoreLocal(l, v);
                            i64s.Add(fn.LoadLocal(l));
                        }
                    }
                    else
                    {
                        ValI32 cmp = op switch
                        {
                            20 => fn.Eq(a, b),
                            21 => fn.Ne(a, b),
                            22 => fn.LtS(a, b),
                            23 => fn.LeS(a, b),
                            24 => fn.GtS(a, b),
                            25 => fn.GeS(a, b),
                            26 => fn.LtU(a, b),
                            27 => fn.LeU(a, b),
                            28 => fn.GtU(a, b),
                            _ => fn.GeU(a, b),
                        };
                        i32s.Add(cmp);
                    }
                }
                else if (kind == 2)
                {
                    var a = f64s[rng.Next(f64s.Count)];
                    var b = f64s[rng.Next(f64s.Count)];
                    var c = f64s[rng.Next(f64s.Count)];
                    var cond = i32s[rng.Next(i32s.Count)];
                    int op = rng.Next(19);
                    if (op < 13)
                    {
                        ValF64 v = op switch
                        {
                            0 => fn.Add(a, b),
                            1 => fn.Sub(a, b),
                            2 => fn.Mul(a, b),
                            3 => fn.Div(a, b),
                            4 => fn.Neg(a),
                            5 => fn.Sqrt(a),
                            6 => fn.Abs(a),
                            7 => fn.Floor(a),
                            8 => fn.Ceil(a),
                            9 => fn.Min(a, b),
                            10 => fn.Max(a, b),
                            11 => fn.Fma(a, b, c),
                            _ => fn.Select(cond, a, b),
                        };
                        f64s.Add(v);
                        if (locF64.Count > 0 && rng.Next(3) == 0)
                        {
                            var l = locF64[rng.Next(locF64.Count)];
                            fn.StoreLocal(l, v);
                            f64s.Add(fn.LoadLocal(l));
                        }
                    }
                    else
                    {
                        ValI32 cmp = op switch
                        {
                            13 => fn.Eq(a, b),
                            14 => fn.Ne(a, b),
                            15 => fn.Lt(a, b),
                            16 => fn.Le(a, b),
                            17 => fn.Gt(a, b),
                            _ => fn.Ge(a, b),
                        };
                        i32s.Add(cmp);
                    }
                }
                else if (kind == 3)
                {
                    // F32 ops & comparisons
                    var a = f32s[rng.Next(f32s.Count)];
                    var b = f32s[rng.Next(f32s.Count)];
                    var c = f32s[rng.Next(f32s.Count)];
                    var cond = i32s[rng.Next(i32s.Count)];
                    int op = rng.Next(19);
                    if (op < 13)
                    {
                        ValF32 v = op switch
                        {
                            0 => fn.Add(a, b),
                            1 => fn.Sub(a, b),
                            2 => fn.Mul(a, b),
                            3 => fn.Div(a, b),
                            4 => fn.Neg(a),
                            5 => fn.Sqrt(a),
                            6 => fn.Abs(a),
                            7 => fn.Floor(a),
                            8 => fn.Ceil(a),
                            9 => fn.Min(a, b),
                            10 => fn.Max(a, b),
                            11 => fn.Fma(a, b, c),
                            _ => fn.Select(cond, a, b),
                        };
                        f32s.Add(v);
                        if (locF32.Count > 0 && rng.Next(3) == 0)
                        {
                            var l = locF32[rng.Next(locF32.Count)];
                            fn.StoreLocal(l, v);
                            f32s.Add(fn.LoadLocal(l));
                        }
                    }
                    else
                    {
                        ValI32 cmp = op switch
                        {
                            13 => fn.Eq(a, b),
                            14 => fn.Ne(a, b),
                            15 => fn.Lt(a, b),
                            16 => fn.Le(a, b),
                            17 => fn.Gt(a, b),
                            _ => fn.Ge(a, b),
                        };
                        i32s.Add(cmp);
                    }
                }
                else if (kind == 4)
                {
                    // Conversions & BitCasts (including F32 saturating conversions & bitcasts)
                    switch (rng.Next(15))
                    {
                        case 0: i64s.Add(fn.ToI64(i32s[rng.Next(i32s.Count)])); break;
                        case 1: i64s.Add(fn.ToI64Unsigned(i32s[rng.Next(i32s.Count)])); break;
                        case 2: i32s.Add(fn.ToI32(i64s[rng.Next(i64s.Count)])); break;
                        case 3: f64s.Add(fn.ToF64(i32s[rng.Next(i32s.Count)])); break;
                        case 4: f64s.Add(fn.ToF64(i64s[rng.Next(i64s.Count)])); break;
                        case 5: i32s.Add(fn.ToI32(f64s[rng.Next(f64s.Count)])); break;
                        case 6: i64s.Add(fn.ToI64(f64s[rng.Next(f64s.Count)])); break;
                        case 7: f64s.Add(fn.BitCastToF64(i64s[rng.Next(i64s.Count)])); break;
                        case 8: i64s.Add(fn.BitCastToI64(f64s[rng.Next(f64s.Count)])); break;
                        case 9: f32s.Add(fn.ToF32(i32s[rng.Next(i32s.Count)])); break;
                        case 10: f32s.Add(fn.ToF32(i64s[rng.Next(i64s.Count)])); break;
                        case 11: f32s.Add(fn.ToF32(f64s[rng.Next(f64s.Count)])); break;
                        case 12: f64s.Add(fn.ToF64(f32s[rng.Next(f32s.Count)])); break;
                        case 13: i32s.Add(fn.ToI32(f32s[rng.Next(f32s.Count)])); i64s.Add(fn.ToI64(f32s[rng.Next(f32s.Count)])); break;
                        default: f32s.Add(fn.BitCastToF32(i32s[rng.Next(i32s.Count)])); i32s.Add(fn.BitCastToI32(f32s[rng.Next(f32s.Count)])); break;
                    }
                }
                else
                {
                    // Conditional branch updating a local
                    var cond = i32s[rng.Next(i32s.Count)];
                    if (locI32.Count > 0 && rng.Next(2) == 0)
                    {
                        var l = locI32[rng.Next(locI32.Count)];
                        var t = i32s[rng.Next(i32s.Count)];
                        var e = i32s[rng.Next(i32s.Count)];
                        fn.IfElse(cond, () => fn.StoreLocal(l, fn.Xor(fn.LoadLocal(l), t)), () => fn.StoreLocal(l, fn.Add(fn.LoadLocal(l), e)));
                    }
                    else if (locI64.Count > 0)
                    {
                        var l = locI64[rng.Next(locI64.Count)];
                        var t = i64s[rng.Next(i64s.Count)];
                        fn.If(cond, () => fn.StoreLocal(l, fn.Sub(fn.LoadLocal(l), t)));
                    }
                }
            }

            switch (retType)
            {
                case IrType.I32:
                {
                    var r = i32s[^1];
                    foreach (var l in locI32) r = fn.Xor(r, fn.LoadLocal(l));
                    fn.Return(r);
                    break;
                }
                case IrType.I64:
                {
                    var r = i64s[^1];
                    foreach (var l in locI64) r = fn.Xor(r, fn.LoadLocal(l));
                    fn.Return(r);
                    break;
                }
                case IrType.F32:
                {
                    var r = f32s[^1];
                    foreach (var l in locF32) r = fn.Add(r, fn.LoadLocal(l));
                    fn.Return(r);
                    break;
                }
                default:
                {
                    var r = f64s[^1];
                    foreach (var l in locF64) r = fn.Add(r, fn.LoadLocal(l));
                    fn.Return(r);
                    break;
                }
            }

            var mod = mb.Build();
            using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
            using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);
            var sInterp = interp.CreateSession(new FuncId(0));
            var sNative = native.CreateSession(new FuncId(0));
            try
            {
                // Run 3 diverse input vectors per compiled module
                for (int run = 0; run < 3; run++)
                {
                    long[] args = new long[4];
                    for (int p = 0; p < paramCount; p++)
                    {
                        args[p] = paramTypes[p] switch
                        {
                            IrType.I32 => PickI32(rng),
                            IrType.I64 => PickI64(rng),
                            IrType.F32 => (uint)BitConverter.SingleToInt32Bits(PickF32(rng)),
                            _ => BitConverter.DoubleToInt64Bits(PickF64(rng)),
                        };
                    }

                    var oi = RunRaw(ref sInterp, args[0], args[1], args[2], args[3]);
                    var on = RunRaw(ref sNative, args[0], args[1], args[2], args[3]);
                    checks++;

                    if (!OutcomesMatch(oi, on, retType))
                    {
                        findings.Add(new FuzzFinding(
                            "MixedScalar",
                            iter,
                            seed,
                            $"run={run} ret={retType} params=({string.Join(",", paramTypes)}) args=({args[0]},{args[1]},{args[2]},{args[3]}): Interp={FormatOutcome(oi, retType)} vs Native={FormatOutcome(on, retType)}"));
                        if (stopOnFirst) { sw.Stop(); return new SuiteResult("MixedScalar", iter + 1, checks, sw.Elapsed, findings); }
                        break;
                    }
                }
            }
            finally
            {
                sNative.Dispose();
                sInterp.Dispose();
            }
        }

        sw.Stop();
        return new SuiteResult("MixedScalar", iterations, checks, sw.Elapsed, findings);
    }

    /// <summary>
    /// Suite 2: Mutable buffers, hoisted CheckBufWindow / WindowLoad* / WindowStore*, ConstData, and read-only traps.
    /// Compares BOTH return/trap outcomes AND resulting buffer bytes between Interpreter and NativeJit.
    /// </summary>
    public static SuiteResult RunBufferAndWindowFuzz(int baseSeed, int iterations, bool stopOnFirst)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var findings = new List<FuzzFinding>();
        long checks = 0;

        for (int iter = 0; iter < iterations; iter++)
        {
            int seed = unchecked(baseSeed + iter * 104729);
            var rng = new Random(seed);

            var mb = new IrModuleBuilder();
            byte[] constBlob = new byte[rng.Next(1, 140)];
            rng.NextBytes(constBlob);
            var dataId = mb.AddConstData(constBlob);
            var bufId = new BufferId(0);

            var fn = mb.DefineFunction($"buf_{iter}", IrType.I64, IrType.I32, IrType.I32);
            var offArg = fn.ArgI32(0);
            var valArg = fn.ArgI32(1);
            var acc = fn.DeclareLocalI64();
            fn.StoreLocal(acc, fn.ToI64(fn.BufLen(bufId)));

            bool readOnlyCall = (iter % 4) == 0;
            int winLen = rng.Next(8, 33);

            // Mix of direct BufLoad/BufStore, DataLoad, hoisted CheckBufWindow, MatchBytes, and CopyDataToBuf
            int ops = rng.Next(4, 14);
            for (int k = 0; k < ops; k++)
            {
                int kind = rng.Next(7);
                if (kind == 0)
                {
                    var off = fn.Add(offArg, fn.ConstI32(rng.Next(-2, 12)));
                    ValI64 loaded = rng.Next(5) switch
                    {
                        0 => fn.ToI64(fn.BufLoadU8(bufId, off)),
                        1 => fn.ToI64(fn.BufLoadU16(bufId, off)),
                        2 => fn.ToI64(fn.BufLoadI32(bufId, off)),
                        3 => fn.BufLoadI64(bufId, off),
                        _ => fn.BitCastToI64(fn.BufLoadF64(bufId, off)),
                    };
                    fn.StoreLocal(acc, fn.Xor(fn.LoadLocal(acc), loaded));
                }
                else if (kind == 1)
                {
                    var off = fn.Add(offArg, fn.ConstI32(rng.Next(-1, 10)));
                    switch (rng.Next(5))
                    {
                        case 0: fn.BufStoreU8(bufId, off, valArg); break;
                        case 1: fn.BufStoreU16(bufId, off, valArg); break;
                        case 2: fn.BufStoreI32(bufId, off, valArg); break;
                        case 3: fn.BufStoreI64(bufId, off, fn.LoadLocal(acc)); break;
                        default: fn.BufStoreF64(bufId, off, fn.ToF64(valArg)); break;
                    }
                }
                else if (kind == 2)
                {
                    // Hoisted read-only window
                    var win = fn.CheckBufWindow(bufId, offArg, winLen, writable: false);
                    for (int r = 0; r < 3; r++)
                    {
                        int sz = rng.Next(5);
                        ValI64 v = sz switch
                        {
                            0 => fn.ToI64(fn.WindowLoadU8(win, rng.Next(0, winLen))),
                            1 => fn.ToI64(fn.WindowLoadU16(win, rng.Next(0, winLen - 1))),
                            2 => fn.ToI64(fn.WindowLoadI32(win, rng.Next(0, winLen - 3))),
                            3 => fn.WindowLoadI64(win, rng.Next(0, winLen - 7)),
                            _ => fn.BitCastToI64(fn.WindowLoadF64(win, rng.Next(0, winLen - 7))),
                        };
                        fn.StoreLocal(acc, fn.Add(fn.LoadLocal(acc), v));
                    }
                }
                else if (kind == 3)
                {
                    // Hoisted writable window
                    var win = fn.CheckBufWindow(bufId, offArg, winLen, writable: true);
                    int woff = rng.Next(0, winLen - 7);
                    switch (rng.Next(5))
                    {
                        case 0: fn.WindowStoreU8(win, woff, valArg); break;
                        case 1: fn.WindowStoreU16(win, woff, valArg); break;
                        case 2: fn.WindowStoreI32(win, woff, valArg); break;
                        case 3: fn.WindowStoreI64(win, woff, fn.LoadLocal(acc)); break;
                        default: fn.WindowStoreF64(win, woff, fn.ToF64(valArg)); break;
                    }
                    fn.StoreLocal(acc, fn.Xor(fn.LoadLocal(acc), fn.WindowLoadI64(win, woff)));
                }
                else if (kind == 4)
                {
                    // Constant data loads (including boundary / trap offsets)
                    var doff = fn.ConstI32(rng.Next(-1, constBlob.Length + 2));
                    ValI64 dv = rng.Next(4) switch
                    {
                        0 => fn.ToI64(fn.DataLen(dataId)),
                        1 => fn.ToI64(fn.DataLoadU8(dataId, doff)),
                        2 => fn.ToI64(fn.DataLoadU16(dataId, doff)),
                        _ => fn.DataLoadI64(dataId, doff),
                    };
                    fn.StoreLocal(acc, fn.Xor(fn.LoadLocal(acc), dv));
                }
                else if (kind == 5)
                {
                    // MatchBytes
                    var m = fn.MatchBytes(
                        bufId,
                        offArg,
                        dataId,
                        fn.ConstI32(rng.Next(-1, Math.Max(1, constBlob.Length))),
                        fn.ConstI32(rng.Next(-1, Math.Min(16, constBlob.Length) + 2)));
                    fn.StoreLocal(acc, fn.Add(fn.LoadLocal(acc), fn.ToI64(m)));
                }
                else
                {
                    // CopyDataToBuf (exercises AVX2 64B/32B, SSE2 16B, GPR 8B/1B, and OOB/ReadOnly traps)
                    fn.CopyDataToBuf(
                        bufId,
                        offArg,
                        dataId,
                        fn.ConstI32(rng.Next(-1, Math.Max(1, constBlob.Length))),
                        fn.ConstI32(rng.Next(-1, constBlob.Length + 2)));
                }
            }

            fn.Return(fn.LoadLocal(acc));
            var mod = mb.Build();

            using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
            using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);
            var sInterp = interp.CreateSession(new FuncId(0));
            var sNative = native.CreateSession(new FuncId(0));
            try
            {
                int bufLen = rng.Next(0, 140);
                byte[] initial = new byte[bufLen];
                rng.NextBytes(initial);

                int[] testOffsets = [0, 1, Math.Max(0, bufLen - winLen), Math.Max(0, bufLen - winLen + 1), -1, int.MaxValue];
                foreach (int testOff in testOffsets)
                {
                    byte[] bInterp = (byte[])initial.Clone();
                    byte[] bNative = (byte[])initial.Clone();
                    int testVal = rng.Next();

                    ExecOutcome oi = readOnlyCall
                        ? RunRoBytes(ref sInterp, bInterp, testOff, testVal)
                        : RunBytes(ref sInterp, bInterp, testOff, testVal);

                    ExecOutcome on = readOnlyCall
                        ? RunRoBytes(ref sNative, bNative, testOff, testVal)
                        : RunBytes(ref sNative, bNative, testOff, testVal);

                    checks++;
                    bool memEqual = bInterp.AsSpan().SequenceEqual(bNative);
                    if (!OutcomesMatch(oi, on, IrType.I64) || !memEqual)
                    {
                        findings.Add(new FuzzFinding(
                            "BufferWindow",
                            iter,
                            seed,
                            $"ro={readOnlyCall} bufLen={bufLen} off={testOff}: Interp={FormatOutcome(oi, IrType.I64)} vs Native={FormatOutcome(on, IrType.I64)} memEqual={memEqual}"));
                        if (stopOnFirst) { sw.Stop(); return new SuiteResult("BufferWindow", iter + 1, checks, sw.Elapsed, findings); }
                        break;
                    }
                }
            }
            finally
            {
                sNative.Dispose();
                sInterp.Dispose();
            }
        }

        sw.Stop();
        return new SuiteResult("BufferWindow", iterations, checks, sw.Elapsed, findings);
    }

    /// <summary>
    /// Suite 3: Exhaustive + randomized differential fuzzing of AVX2/SSE2 SIMD scan stubs vs Interpreter:
    /// FindCharU16, FindCharRangeU16, FindCharBitmapU16, SkipCharRangeU16, SkipCharBitmapU16, FindByteU8, MatchBytes.
    /// Explicitly tests non-ASCII high-byte aliasing (e.g. 0x0161 vs 'a'=0x0061), odd byte lengths, and all SIMD tail lengths.
    /// </summary>
    public static SuiteResult RunSimdScanFuzz(int baseSeed, int iterations, bool stopOnFirst)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var findings = new List<FuzzFinding>();
        long checks = 0;

        byte[] bmp = new byte[16];

        for (int iter = 0; iter < iterations; iter++)
        {
            int seed = unchecked(baseSeed + iter * 31337);
            var r = new Random(seed);

            var mb = new IrModuleBuilder();
            // Build random ASCII bitmap (empty, single char, full 0..127, or random subset)
            Array.Clear(bmp);
            int bmpMode = iter % 5;
            if (bmpMode == 0) { /* all zeros */ }
            else if (bmpMode == 1) { Array.Fill(bmp, (byte)0xFF); }
            else if (bmpMode == 2)
            {
                int c = r.Next(0, 128);
                bmp[c >> 3] |= (byte)(1 << (c & 7));
            }
            else
            {
                r.NextBytes(bmp);
            }
            var bmpId = mb.AddConstData(bmp);

            int opKind = iter % 6;
            var fn = mb.DefineFunction($"scan_{iter}", IrType.I32, IrType.I32, IrType.I32, IrType.I32);
            var start = fn.ArgI32(0);
            var p1 = fn.ArgI32(1);
            var p2 = fn.ArgI32(2);
            var buf = new BufferId(0);

            ValI32 res = opKind switch
            {
                0 => fn.FindCharU16(buf, start, p1),
                1 => fn.FindCharRangeU16(buf, start, p1, p2),
                2 => fn.FindCharBitmapU16(buf, start, bmpId),
                3 => fn.SkipCharRangeU16(buf, start, p1, p2),
                4 => fn.SkipCharBitmapU16(buf, start, bmpId),
                _ => fn.FindByteU8(buf, start, p1),
            };
            fn.Return(res);

            var mod = mb.Build();
            using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
            using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);
            var sInterp = interp.CreateSession(new FuncId(0));
            var sNative = native.CreateSession(new FuncId(0));
            try
            {
                // Critical lengths covering scalar peel, SSE2 8-char, AVX2 16-char, and tail boundaries
                int[] lengths = [0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 129];
                int len = lengths[r.Next(lengths.Length)];

                if (opKind == 5)
                {
                    // FindByteU8
                    byte[] bytes = new byte[len];
                    r.NextBytes(bytes);
                    int target = r.Next(0, 256);
                    int[] starts = [-3, -1, 0, 1, Math.Max(0, len / 2), Math.Max(0, len - 1), len, len + 5, int.MaxValue];
                    foreach (int st in starts)
                    {
                        var oi = RunRoBytes(ref sInterp, bytes, st, target);
                        var on = RunRoBytes(ref sNative, bytes, st, target);
                        checks++;
                        if (!OutcomesMatch(oi, on, IrType.I32))
                        {
                            findings.Add(new FuzzFinding("SimdScan", iter, seed,
                                $"FindByteU8 len={len} start={st} target={target}: Interp={FormatOutcome(oi, IrType.I32)} vs Native={FormatOutcome(on, IrType.I32)}"));
                            if (stopOnFirst) { sw.Stop(); return new SuiteResult("SimdScan", iter + 1, checks, sw.Elapsed, findings); }
                        }
                    }
                }
                else
                {
                    // UTF-16 scan ops: deliberately inject non-ASCII chars whose low byte aliases ASCII (0x0161, 0xFF61, 0x0080, 0xFFFF)
                    char[] chars = new char[len];
                    int fillMode = r.Next(4);
                    for (int i = 0; i < len; i++)
                    {
                        chars[i] = fillMode switch
                        {
                            0 => (char)r.Next(0, 128),                                    // Pure ASCII
                            1 => (char)(r.Next(0, 128) | (r.Next(0, 4) == 0 ? 0x0100 : 0)), // Mixed ASCII + high-byte alias!
                            2 => (char)r.Next(0, 0x10000),                                 // Full BMP including surrogates & 0xFFFF
                            _ => (char)(0x0080 + r.Next(0, 256)),                          // Just above ASCII boundary
                        };
                    }
                    // Sometimes plant a match specifically near the end of the buffer
                    if (len > 0 && r.Next(2) == 0)
                        chars[len - 1] = (char)r.Next(0, 128);

                    int a1 = r.Next(0, 2) == 0 ? r.Next(0, 128) : r.Next(0, 0x10000);
                    int a2 = r.Next(0, 4) == 0 ? a1 - r.Next(1, 20) : Math.Min(0xFFFF, a1 + r.Next(0, 64)); // Includes lo > hi!
                    if (a2 < 0) a2 = 0;

                    int[] starts = [-5, -1, 0, 1, 3, 4, 15, 16, Math.Max(0, len - 1), len, len + 1, int.MaxValue];
                    foreach (int st in starts)
                    {
                        var oi = RunRoChars(ref sInterp, chars, st, a1, a2);
                        var on = RunRoChars(ref sNative, chars, st, a1, a2);
                        checks++;
                        if (!OutcomesMatch(oi, on, IrType.I32))
                        {
                            findings.Add(new FuzzFinding("SimdScan", iter, seed,
                                $"op={opKind} len={len} fill={fillMode} start={st} a1=0x{a1:X4} a2=0x{a2:X4}: Interp={FormatOutcome(oi, IrType.I32)} vs Native={FormatOutcome(on, IrType.I32)}"));
                            if (stopOnFirst) { sw.Stop(); return new SuiteResult("SimdScan", iter + 1, checks, sw.Elapsed, findings); }
                            break;
                        }
                    }

                    // Also test odd-byte-length raw byte buffer passed to UTF-16 scan!
                    if (iter % 10 == 0)
                    {
                        byte[] oddBytes = new byte[len * 2 + 1];
                        r.NextBytes(oddBytes);
                        var oi = RunRoBytes(ref sInterp, oddBytes, 0, a1, a2);
                        var on = RunRoBytes(ref sNative, oddBytes, 0, a1, a2);
                        checks++;
                        if (!OutcomesMatch(oi, on, IrType.I32))
                        {
                            findings.Add(new FuzzFinding("SimdScan", iter, seed,
                                $"OddByteBuf op={opKind} byteLen={oddBytes.Length}: Interp={FormatOutcome(oi, IrType.I32)} vs Native={FormatOutcome(on, IrType.I32)}"));
                            if (stopOnFirst) { sw.Stop(); return new SuiteResult("SimdScan", iter + 1, checks, sw.Elapsed, findings); }
                        }
                    }
                }
            }
            finally
            {
                sNative.Dispose();
                sInterp.Dispose();
            }
        }

        sw.Stop();
        return new SuiteResult("SimdScan", iterations, checks, sw.Elapsed, findings);
    }

    /// <summary>
    /// Suite 4: Switch jump tables (0..24 cases), nested While loops + fuel exhaustion, multi-function recursion + StackOverflow,
    /// and HostHelperRegistry callbacks (including HandleTable operations and managed exceptions across the native boundary).
    /// </summary>
    public static SuiteResult RunControlFlowCallsAndHelpersFuzz(int baseSeed, int iterations, bool stopOnFirst)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var findings = new List<FuzzFinding>();
        long checks = 0;

        for (int iter = 0; iter < iterations; iter++)
        {
            int seed = unchecked(baseSeed + iter * 65537);
            var rng = new Random(seed);

            var helpers = new HostHelperRegistry();
            helpers.RegisterI64(x =>
            {
                if (x == 1337) throw new InvalidOperationException("FUZZ_HOST_EX:boom");
                return unchecked(x * 31 + 7);
            });
            helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32), (host, args) =>
            {
                int v = (int)args[0];
                var h = host.Handles.Alloc($"val:{v}");
                string s = host.Handles.Get<string>(h);
                host.Handles.Free(h);
                return s.Length + v;
            });

            var mb = new IrModuleBuilder();
            var hMath = mb.DeclareHelper(IrType.I64, IrType.I64);
            var hStr = mb.DeclareHelper(IrType.I32, IrType.I32);

            var fRecId = mb.DeclareFunction("rec", IrType.I64, IrType.I32, IrType.I64);
            var fEntryId = mb.DeclareFunction("entry", IrType.I64, IrType.I32, IrType.I32, IrType.I64);

            // Recursive helper function exercising MaxRecursionDepth + Switch
            {
                var fn = mb.GetBuilder(fRecId);
                var depth = fn.ArgI32(0);
                var acc = fn.ArgI64(1);
                fn.If(fn.LeS(depth, fn.ConstI32(0)), () => fn.Return(acc));

                int caseCount = rng.Next(0, 18);
                var labels = new IrLabel[caseCount];
                for (int c = 0; c < caseCount; c++) labels[c] = fn.DefineLabel();
                var lblDef = fn.DefineLabel();
                var lblJoin = fn.DefineLabel();
                var locNext = fn.DeclareLocalI64();

                fn.Switch(fn.And(depth, fn.ConstI32(31)), lblDef, labels);
                for (int c = 0; c < caseCount; c++)
                {
                    fn.MarkLabel(labels[c]);
                    fn.StoreLocal(locNext, fn.Add(acc, fn.ConstI64((c + 1) * 3)));
                    fn.Jump(lblJoin);
                }
                fn.MarkLabel(lblDef);
                fn.StoreLocal(locNext, fn.Xor(acc, fn.ToI64(depth)));
                fn.Jump(lblJoin);

                fn.MarkLabel(lblJoin);
                var sub = fn.CallLocalI64(fRecId, fn.Sub(depth, fn.ConstI32(1)).AsValue(), fn.LoadLocal(locNext).AsValue());
                fn.Return(fn.Add(sub, fn.ConstI64(1)));
            }

            // Entry function exercising nested While + Fuel + HostHelper + CallLocal
            {
                var fn = mb.GetBuilder(fEntryId);
                var n = fn.ArgI32(0);
                var depth = fn.ArgI32(1);
                var seedVal = fn.ArgI64(2);

                var acc = fn.DeclareLocalI64();
                var i = fn.DeclareLocalI32();
                fn.StoreLocal(acc, seedVal);
                fn.StoreLocal(i, fn.ConstI32(0));

                fn.While(() => fn.LtS(fn.LoadLocal(i), n), () =>
                {
                    var cur = fn.LoadLocal(i);
                    fn.IfElse(
                        fn.Eq(fn.And(cur, fn.ConstI32(1)), fn.ConstI32(0)),
                        () => fn.StoreLocal(acc, fn.CallHelperI64(hMath, fn.Add(fn.LoadLocal(acc), fn.ToI64(cur)).AsValue())),
                        () => fn.StoreLocal(acc, fn.Add(fn.LoadLocal(acc), fn.ToI64(fn.CallHelperI32(hStr, cur.AsValue())))));
                    fn.StoreLocal(i, fn.Add(cur, fn.ConstI32(1)));
                }, fuelPerIteration: 1);

                var recRes = fn.CallLocalI64(fRecId, depth.AsValue(), fn.LoadLocal(acc).AsValue());
                fn.Return(recRes);
            }

            var mod = mb.Build();
            using var interp = JitCompiler.Compile(mod, helpers, JitBackendKind.Interpreter);
            using var native = JitCompiler.Compile(mod, helpers, JitBackendKind.NativeJit);

            // Test normal, fuel exhaustion, recursion overflow, and host exception propagation!
            (int n, int depth, long sv, ExecutionOptions opts)[] cases =
            [
                (rng.Next(0, 12), rng.Next(0, 12), rng.NextInt64(-1000, 1000), ExecutionOptions.Default),
                (50, 2, 10, new ExecutionOptions { Fuel = 12, MaxRecursionDepth = 32 }),          // FuelExhausted
                (1, 25, 10, new ExecutionOptions { Fuel = 10_000, MaxRecursionDepth = 8 }),       // StackOverflow
                (2, 0, 1337, ExecutionOptions.Default),                                           // HostException!
            ];

            foreach (var tc in cases)
            {
                var hI = new HandleTable();
                var hN = new HandleTable();
                var sInterp = interp.CreateSession("entry", tc.opts, hI);
                var sNative = native.CreateSession("entry", tc.opts, hN);
                ExecOutcome oi;
                ExecOutcome on;
                try
                {
                    oi = RunI64(ref sInterp, tc.n, tc.depth, tc.sv);
                    on = RunI64(ref sNative, tc.n, tc.depth, tc.sv);
                }
                finally
                {
                    sNative.Dispose();
                    sInterp.Dispose();
                }
                checks++;

                if (!OutcomesMatch(oi, on, IrType.I64) || hI.LiveCount != hN.LiveCount)
                {
                    findings.Add(new FuzzFinding("ControlFlowCallsHelpers", iter, seed,
                        $"n={tc.n} depth={tc.depth} sv={tc.sv} fuel={tc.opts.Fuel} maxRec={tc.opts.MaxRecursionDepth}: Interp={FormatOutcome(oi, IrType.I64)} (handles={hI.LiveCount}) vs Native={FormatOutcome(on, IrType.I64)} (handles={hN.LiveCount})"));
                    if (stopOnFirst) { sw.Stop(); return new SuiteResult("ControlFlowCallsHelpers", iter + 1, checks, sw.Elapsed, findings); }
                }
            }
        }

        sw.Stop();
        return new SuiteResult("ControlFlowCallsHelpers", iterations, checks, sw.Elapsed, findings);
    }

    /// <summary>
    /// Suite 5: Cross-architecture machine-code emission stress (SysV x64, Windows x64, ARM64),
    /// including huge functions (&gt; 32 KB code) with large branch displacements, many locals, and wide switch tables.
    /// </summary>
    public static SuiteResult RunCrossArchEmitterFuzz(int baseSeed, int iterations, bool stopOnFirst)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var findings = new List<FuzzFinding>();
        long checks = 0;

        for (int iter = 0; iter < iterations; iter++)
        {
            int seed = unchecked(baseSeed + iter * 49999);
            var rng = new Random(seed);

            var mb = new IrModuleBuilder();
            var bmp = mb.AddAsciiBitmapRanges(('0', '9'), ('a', 'z'));
            var fn = mb.DefineFunction($"xarch_{iter}", IrType.I64, IrType.I64, IrType.F64, IrType.I32, IrType.I32);

            // Include a few huge functions (1500+ instructions) to stress > 32 KB branch displacements and huge frames
            bool huge = (iter % 20) == 0;
            int bodyOps = huge ? 1200 : rng.Next(20, 120);
            int localCount = huge ? 40 : rng.Next(4, 16);

            var locals = new LocalI64[localCount];
            for (int l = 0; l < localCount; l++)
            {
                locals[l] = fn.DeclareLocalI64();
                fn.StoreLocal(locals[l], fn.ConstI64(l));
            }

            var acc = fn.ArgI64(0);
            var f = fn.ArgF64(1);
            var idx = fn.ArgI32(2);

            var lblSkip = fn.DefineLabel();
            fn.BranchIfTrue(fn.Eq(idx, fn.ConstI32(-999)), lblSkip);

            for (int s = 0; s < bodyOps; s++)
            {
                var l = locals[s % localCount];
                acc = (s % 7) switch
                {
                    0 => fn.Add(acc, fn.LoadLocal(l)),
                    1 => fn.Xor(acc, fn.ConstI64(rng.NextInt64())),
                    2 => fn.Mul(acc, fn.ConstI64(3)),
                    3 => fn.ShrS(acc, fn.ConstI64(s & 15)),
                    4 => fn.BitCastToI64(fn.Floor(fn.Sqrt(fn.Abs(f)))),
                    5 => fn.ToI64(fn.FindCharBitmapU16(new BufferId(0), fn.ConstI32(0), bmp)),
                    _ => fn.Sub(acc, fn.ToI64(idx)),
                };
                fn.StoreLocal(l, acc);
            }

            fn.MarkLabel(lblSkip);
            fn.Return(fn.LoadLocal(locals[0]));

            var mod = mb.Build();
            try
            {
                byte[] sysv = JitCompiler.EmitX64MachineCode(mod, windowsAbi: false);
                byte[] win64 = JitCompiler.EmitX64MachineCode(mod, windowsAbi: true);
                byte[] arm64 = JitCompiler.EmitArm64MachineCode(mod);
                checks += 3;

                if (sysv.Length == 0 || win64.Length == 0 || arm64.Length == 0 || (arm64.Length % 4) != 0)
                {
                    findings.Add(new FuzzFinding("CrossArchEmitter", iter, seed,
                        $"Invalid machine code lengths: sysv={sysv.Length} win64={win64.Length} arm64={arm64.Length}"));
                    if (stopOnFirst) break;
                }
            }
            catch (Exception ex)
            {
                findings.Add(new FuzzFinding("CrossArchEmitter", iter, seed,
                    $"huge={huge} threw {ex.GetType().Name}: {ex.Message}"));
                if (stopOnFirst) break;
            }
        }

        // Targeted cross-arch probes:
        // 1) Large BufferId (>= 1025) and large DataId (>= 1025) on ARM64 (imm12*4 = 16380 limit!) & x64
        try
        {
            var mb = new IrModuleBuilder();
            DataId lastData = default;
            for (int d = 0; d < 1030; d++)
                lastData = mb.AddConstData([1, 2, 3, 4, 5, 6, 7, 8]);
            var fn = mb.DefineFunction("large_ids", IrType.I32, IrType.I32);
            var a = fn.BufLen(new BufferId(1050));
            var b = fn.BufLoadI32(new BufferId(1050), fn.ArgI32(0));
            var c = fn.DataLoadU8(lastData, fn.ConstI32(0));
            fn.Return(fn.Add(fn.Add(a, b), c));
            var mod = mb.Build();

            _ = JitCompiler.EmitX64MachineCode(mod, windowsAbi: false);
            _ = JitCompiler.EmitX64MachineCode(mod, windowsAbi: true);
            _ = JitCompiler.EmitArm64MachineCode(mod);
            checks += 3;
        }
        catch (Exception ex)
        {
            findings.Add(new FuzzFinding("CrossArchEmitter", iterations, baseSeed,
                $"Large BufferId/DataId emission failed: {ex.GetType().Name}: {ex.Message}"));
        }

        // 2) Windows x64 ABI check: a leaf function with 4 pinned locals + 2 live temps uses RSI/RDI on x64.
        //    Verify Win64 prologue preserves RSI (0x56) and RDI (0x57) if RSI/RDI are allocatable!
        try
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("win64_abi_probe", IrType.I64, IrType.I64, IrType.I64);
            fn.CheckFuel(1);
            var l0 = fn.DeclareLocalI64(); var l1 = fn.DeclareLocalI64();
            var l2 = fn.DeclareLocalI64(); var l3 = fn.DeclareLocalI64();
            fn.StoreLocal(l0, fn.ArgI64(0)); fn.StoreLocal(l1, fn.ArgI64(1));
            fn.StoreLocal(l2, fn.Add(fn.ArgI64(0), fn.ConstI64(1)));
            fn.StoreLocal(l3, fn.Add(fn.ArgI64(1), fn.ConstI64(2)));
            var t0 = fn.Add(fn.LoadLocal(l0), fn.LoadLocal(l1));
            var t1 = fn.Add(fn.LoadLocal(l2), fn.LoadLocal(l3));
            fn.Return(fn.Add(t0, t1));

            byte[] win64 = JitCompiler.EmitX64MachineCode(mb.Build(), windowsAbi: true);
            // Prologue: 55 (push rbp), 48 89 E5 (mov rbp, rsp), 53 (push rbx), 41 54..41 57 (push r12..r15), 56 (push rsi), 57 (push rdi), then sub rsp
            bool hasPushRsi = false, hasPushRdi = false;
            int scanLimit = Math.Min(32, win64.Length);
            for (int b = 4; b < scanLimit; b++)
            {
                if (win64[b] == 0x41 && b + 1 < scanLimit)
                {
                    b++; // Skip REX.B prefix + extended reg push (r12..r15)
                    continue;
                }
                if (win64[b] == 0x56) hasPushRsi = true;
                if (win64[b] == 0x57) hasPushRdi = true;
                if (b + 2 < scanLimit && win64[b] == 0x48 && (win64[b + 1] == 0x83 || win64[b + 1] == 0x81) && win64[b + 2] == 0xEC)
                    break;
            }
            checks++;
            if (!hasPushRsi || !hasPushRdi)
            {
                findings.Add(new FuzzFinding("CrossArchEmitter", iterations + 1, baseSeed,
                    $"Windows x64 ABI violation: prologue does not save callee-saved RSI/RDI (pushRsi={hasPushRsi}, pushRdi={hasPushRdi}) while AllAllocatableGprs allocates Rsi/Rdi!"));
            }
        }
        catch (Exception ex)
        {
            findings.Add(new FuzzFinding("CrossArchEmitter", iterations + 1, baseSeed,
                $"Win64 ABI probe failed: {ex.GetType().Name}: {ex.Message}"));
        }

        // 3) ARM64 large-frame SP arithmetic probe (> 4095 byte stack frame must emit Windows 4 KB stack probes on Windows
        //    or extended-register SUB SP, SP, X9 = 0xCB2963FF on non-Windows, and NEVER shifted-register SUB XZR, XZR, X9 = 0xCB0903FF!)
        try
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("arm64_large_frame", IrType.I64, IrType.I64);
            var locs = new LocalI64[600]; // 600 * 8 = 4800 bytes > 4095!
            for (int l = 0; l < locs.Length; l++)
                locs[l] = fn.DeclareLocalI64();
            fn.StoreLocal(locs[599], fn.ArgI64(0));
            fn.Return(fn.LoadLocal(locs[599]));

            byte[] arm64 = JitCompiler.EmitArm64MachineCode(mb.Build());
            bool foundSubSpExt = false;
            bool foundSubSp4096 = false;
            bool foundStackProbe = false;
            bool foundBogusSubXzr = false;
            int words = Math.Min(32, arm64.Length / 4);
            for (int w = 0; w < words; w++)
            {
                uint insn = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(arm64.AsSpan(w * 4, 4));
                if (insn == 0xCB29_63FFu) foundSubSpExt = true;
                if (insn == 0xD140_07FFu) foundSubSp4096 = true;
                if (insn == 0xF940_03FFu) foundStackProbe = true;
                if (insn == 0xCB09_03FFu) foundBogusSubXzr = true;
            }
            checks++;
            bool validSpAdjust = OperatingSystem.IsWindows()
                ? (foundSubSp4096 && foundStackProbe)
                : foundSubSpExt;
            if (!validSpAdjust || foundBogusSubXzr)
            {
                findings.Add(new FuzzFinding("CrossArchEmitter", iterations + 2, baseSeed,
                    $"ARM64 large-frame SP probe failed: isWindows={OperatingSystem.IsWindows()}, foundSubSpExt={foundSubSpExt}, foundSubSp4096={foundSubSp4096}, foundStackProbe={foundStackProbe}, foundBogusSubXzr={foundBogusSubXzr}"));
            }
        }
        catch (Exception ex)
        {
            findings.Add(new FuzzFinding("CrossArchEmitter", iterations + 2, baseSeed,
                $"ARM64 large-frame SP probe threw {ex.GetType().Name}: {ex.Message}"));
        }

        sw.Stop();
        return new SuiteResult("CrossArchEmitter", iterations, checks, sw.Elapsed, findings);
    }

    /// <summary>
    /// Suite 6: Pure all-F64 DAG functions (Direct-F64 ABI) and all 15 libm transcendentals
    /// with register-pinned + spilled locals, forward branches, comparisons, NaN/Inf/-0.0 edge cases,
    /// comparing NativeJit (both ExecutionSession.InvokeF64 and CompiledFunction.InvokeF64) against Interpreter.
    /// </summary>
    public static SuiteResult RunDirectF64AndTranscendentalsFuzz(int baseSeed, int iterations, bool stopOnFirst)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var findings = new List<FuzzFinding>();
        long checks = 0;

        for (int iter = 0; iter < iterations; iter++)
        {
            int seed = unchecked(baseSeed + iter * 104729);
            var rng = new Random(seed);

            int paramCount = rng.Next(0, 5);
            var paramTypes = new IrType[paramCount];
            Array.Fill(paramTypes, IrType.F64);

            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction($"direct_f64_{iter}", IrType.F64, paramTypes);

            var f64s = new List<ValF64> { fn.ConstF64(PickF64(rng)), fn.ConstF64(PickF64(rng)) };
            for (int p = 0; p < paramCount; p++)
                f64s.Add(fn.ArgF64(p));

            // 0..8 F64 locals to test both zero-frame register-only and stack-spilled direct-F64 frames
            int locCount = rng.Next(0, 9);
            var locs = new List<LocalF64>(locCount);
            for (int l = 0; l < locCount; l++)
            {
                var loc = fn.DeclareLocalF64();
                fn.StoreLocal(loc, f64s[rng.Next(f64s.Count)]);
                locs.Add(loc);
            }

            // Include transcendentals in half the iterations so both pure-leaf (frame=0) and libm-calling paths are hammered
            bool includeLibm = (iter & 1) == 1;
            int steps = rng.Next(8, 28);

            for (int s = 0; s < steps; s++)
            {
                var a = f64s[rng.Next(f64s.Count)];
                var b = f64s[rng.Next(f64s.Count)];

                int choice = rng.Next(includeLibm ? 30 : 14);
                if (choice < 11)
                {
                    ValF64 v = choice switch
                    {
                        0 => fn.Add(a, b),
                        1 => fn.Sub(a, b),
                        2 => fn.Mul(a, b),
                        3 => fn.Div(a, b),
                        4 => fn.Neg(a),
                        5 => fn.Sqrt(a),
                        6 => fn.Abs(a),
                        7 => fn.Floor(a),
                        8 => fn.Ceil(a),
                        9 => fn.Min(a, b),
                        _ => fn.Max(a, b),
                    };
                    f64s.Add(v);
                }
                else if (choice < 14 && locs.Count > 0)
                {
                    // Strictly-forward conditional branch comparing F64 values
                    ValI32 cond = rng.Next(6) switch
                    {
                        0 => fn.Eq(a, b),
                        1 => fn.Ne(a, b),
                        2 => fn.Lt(a, b),
                        3 => fn.Le(a, b),
                        4 => fn.Gt(a, b),
                        _ => fn.Ge(a, b),
                    };
                    var l = locs[rng.Next(locs.Count)];
                    var t = f64s[rng.Next(f64s.Count)];
                    var e = f64s[rng.Next(f64s.Count)];
                    if (rng.Next(2) == 0)
                    {
                        fn.IfElse(cond,
                            () => fn.StoreLocal(l, fn.Add(fn.LoadLocal(l), t)),
                            () => fn.StoreLocal(l, fn.Sub(fn.LoadLocal(l), e)));
                    }
                    else
                    {
                        fn.If(cond, () => fn.StoreLocal(l, fn.Mul(fn.LoadLocal(l), t)));
                    }
                    f64s.Add(fn.LoadLocal(l));
                }
                else if (includeLibm)
                {
                    ValF64 v = (choice - 14) switch
                    {
                        0 => fn.Sin(a),
                        1 => fn.Cos(a),
                        2 => fn.Tan(a),
                        3 => fn.Asin(a),
                        4 => fn.Acos(a),
                        5 => fn.Atan(a),
                        6 => fn.Sinh(a),
                        7 => fn.Cosh(a),
                        8 => fn.Tanh(a),
                        9 => fn.Exp(a),
                        10 => fn.Log(a),
                        11 => fn.Log10(a),
                        12 => fn.Log2(a),
                        13 => fn.Pow(a, b),
                        _ => fn.Atan2(a, b),
                    };
                    f64s.Add(v);
                }

                if (locs.Count > 0 && rng.Next(4) == 0)
                {
                    var l = locs[rng.Next(locs.Count)];
                    fn.StoreLocal(l, f64s[^1]);
                    f64s.Add(fn.LoadLocal(l));
                }
            }

            var result = f64s[^1];
            foreach (var l in locs)
                result = fn.Add(result, fn.LoadLocal(l));
            fn.Return(result);

            var mod = mb.Build();
            using var interp = JitCompiler.Compile(mod, null, JitBackendKind.Interpreter);
            using var native = JitCompiler.Compile(mod, null, JitBackendKind.NativeJit);
            var fInterp = interp.GetFunction(new FuncId(0));
            var fNative = native.GetFunction(new FuncId(0));

            if (JitCompiler.IsNativeJitSupported && !fNative.UsesDirectF64Abi)
            {
                findings.Add(new FuzzFinding("DirectF64AndLibm", iter, seed,
                    "Expected pure F64 DAG function to activate DirectF64 ABI, but UsesDirectF64Abi was false."));
                if (stopOnFirst) break;
            }

            var sInterp = interp.CreateSession(new FuncId(0));
            var sNative = native.CreateSession(new FuncId(0));
            try
            {
                for (int run = 0; run < 3; run++)
                {
                    double a0 = paramCount > 0 ? PickF64(rng) : 0.0;
                    double a1 = paramCount > 1 ? PickF64(rng) : 0.0;
                    double a2 = paramCount > 2 ? PickF64(rng) : 0.0;
                    double a3 = paramCount > 3 ? PickF64(rng) : 0.0;

                    double expected = sInterp.InvokeF64(a0, a1, a2, a3);
                    double actualSession = sNative.InvokeF64(a0, a1, a2, a3);
                    double actualOneOff = fNative.InvokeF64(a0, a1, a2, a3);
                    checks += 2;

                    static bool MatchF64(double x, double y) =>
                        (double.IsNaN(x) && double.IsNaN(y)) ||
                        BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y);

                    if (!MatchF64(expected, actualSession) || !MatchF64(expected, actualOneOff))
                    {
                        findings.Add(new FuzzFinding("DirectF64AndLibm", iter, seed,
                            $"Mismatch on run={run} args=({a0:R}, {a1:R}, {a2:R}, {a3:R}): " +
                            $"Interp={expected:R} (0x{(ulong)BitConverter.DoubleToInt64Bits(expected):X16}) " +
                            $"Session={actualSession:R} (0x{(ulong)BitConverter.DoubleToInt64Bits(actualSession):X16}) " +
                            $"OneOff={actualOneOff:R} (0x{(ulong)BitConverter.DoubleToInt64Bits(actualOneOff):X16})"));
                        if (stopOnFirst) break;
                    }
                }
            }
            finally
            {
                sInterp.Dispose();
                sNative.Dispose();
            }

            if (stopOnFirst && findings.Count > 0) break;
        }

        sw.Stop();
        return new SuiteResult("DirectF64AndLibm", iterations, checks, sw.Elapsed, findings);
    }

    private static int PickI32(Random rng) => rng.Next(3) == 0 ? EdgeI32[rng.Next(EdgeI32.Length)] : rng.Next(int.MinValue, int.MaxValue);
    private static long PickI64(Random rng) => rng.Next(3) == 0 ? EdgeI64[rng.Next(EdgeI64.Length)] : rng.NextInt64(long.MinValue, long.MaxValue);
    private static float PickF32(Random rng) => rng.Next(3) == 0 ? EdgeF32[rng.Next(EdgeF32.Length)] : (float)(rng.NextDouble() * 200.0 - 100.0);
    private static double PickF64(Random rng) => rng.Next(3) == 0 ? EdgeF64[rng.Next(EdgeF64.Length)] : (rng.NextDouble() * 200.0 - 100.0);
}
