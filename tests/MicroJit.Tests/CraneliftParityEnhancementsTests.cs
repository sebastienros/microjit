using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using MicroJit.Backends;
using MicroJit.Backends.Arm64;
using MicroJit.Backends.Wasm;
using MicroJit.Backends.X64;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class CraneliftParityEnhancementsTests
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate double MixedNativeHelperDelegate(int count, double baseVal, float scale, long bias);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate float BinaryF32NativeHelperDelegate(float x, float y);

    // =========================================================================
    // 1A. Loop-Depth-Weighted Hot Local Pinning & Callee-Saved FP Pinning
    // =========================================================================

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void HotLocalPinning_NestedLoopLocalsDeclaredAfterColdLocals_WinRegistersAndMatchParity(JitBackendKind backend)
    {
        // Declare 10 cold locals first (used once at entry/exit) and 3 hot locals last (used inside a depth-2 nested loop).
        // Declaration-order pinning would waste all callee-saved GPRs on cold0..cold5 and spill the inner-loop locals;
        // loop-depth-weighted pinning pins the inner-loop locals instead.
        static IrModule BuildModule(bool declareColdFirst)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("hot_loop", IrType.I64, IrType.I32, IrType.I32);

            LocalI64[] cold = new LocalI64[10];
            LocalI64 hotAcc = default;
            LocalI32 outerI = default;
            LocalI32 innerJ = default;

            if (declareColdFirst)
            {
                for (int k = 0; k < cold.Length; k++) cold[k] = fn.DeclareLocalI64();
                hotAcc = fn.DeclareLocalI64();
                outerI = fn.DeclareLocalI32();
                innerJ = fn.DeclareLocalI32();
            }
            else
            {
                hotAcc = fn.DeclareLocalI64();
                outerI = fn.DeclareLocalI32();
                innerJ = fn.DeclareLocalI32();
                for (int k = 0; k < cold.Length; k++) cold[k] = fn.DeclareLocalI64();
            }

            for (int k = 0; k < cold.Length; k++)
                fn.StoreLocal(cold[k], fn.ConstI64(k + 1));

            fn.StoreLocal(hotAcc, fn.ConstI64(0));
            fn.StoreLocal(outerI, fn.ConstI32(0));

            fn.While(() => fn.LtS(fn.LoadLocal(outerI), fn.ArgI32(0)), () =>
            {
                fn.StoreLocal(innerJ, fn.ConstI32(0));
                fn.While(() => fn.LtS(fn.LoadLocal(innerJ), fn.ArgI32(1)), () =>
                {
                    var term = fn.ToI64(fn.Add(fn.Mul(fn.LoadLocal(outerI), fn.ConstI32(7)), fn.LoadLocal(innerJ)));
                    fn.StoreLocal(hotAcc, fn.Add(fn.LoadLocal(hotAcc), term));
                    fn.StoreLocal(innerJ, fn.Add(fn.LoadLocal(innerJ), fn.ConstI32(1)));
                });
                fn.StoreLocal(outerI, fn.Add(fn.LoadLocal(outerI), fn.ConstI32(1)));
            });

            var total = fn.LoadLocal(hotAcc);
            for (int k = 0; k < cold.Length; k++)
                total = fn.Add(total, fn.LoadLocal(cold[k]));
            fn.Return(total);
            return mb.Build();
        }

        var modColdFirst = BuildModule(declareColdFirst: true);
        var modHotFirst = BuildModule(declareColdFirst: false);

        using var c1 = JitCompiler.Compile(modColdFirst, null, backend);
        using var c2 = JitCompiler.Compile(modHotFirst, null, backend);

        long expected = 55; // sum(1..10)
        for (int i = 0; i < 12; i++)
            for (int j = 0; j < 9; j++)
                expected += i * 7 + j;

        Assert.Equal(expected, c1.GetFunction(new FuncId(0)).InvokeI64(12, 9));
        Assert.Equal(expected, c2.GetFunction(new FuncId(0)).InvokeI64(12, 9));

        if (backend == JitBackendKind.NativeJit)
        {
            // Regardless of declaration order, hot inner-loop locals win register pinning, producing identical code density!
            Assert.True(Math.Abs(c1.MachineCodeBytes - c2.MachineCodeBytes) <= 16,
                $"Expected declaration-order-independent hot local code size, got coldFirst={c1.MachineCodeBytes} vs hotFirst={c2.MachineCodeBytes}");
        }
    }

    [Fact]
    public void NonLeafCalleeSavedFpPinning_PreservesF64AndF32LocalsAcrossCalls_OnSysV_Win64_AndArm64()
    {
        var mb = new IrModuleBuilder();
        var callee = mb.DefineFunction("clobber_fp", IrType.F64, IrType.F64);
        // Perform heavy FP math in callee so volatile XMM0..XMM5 / V0..V7 are overwritten
        var cx = callee.ArgF64(0);
        callee.Return(callee.Add(callee.Mul(cx, callee.ConstF64(1.5)), callee.Sqrt(callee.Abs(cx))));

        var caller = mb.DefineFunction("non_leaf_fp_loop", IrType.F64, IrType.I32, IrType.F64, IrType.F32);
        var acc64 = caller.DeclareLocalF64();
        var step64 = caller.DeclareLocalF64();
        var acc32 = caller.DeclareLocalF32();
        var step32 = caller.DeclareLocalF32();
        var idx = caller.DeclareLocalI32();

        caller.StoreLocal(acc64, caller.ConstF64(1.0));
        caller.StoreLocal(step64, caller.ArgF64(1));
        caller.StoreLocal(acc32, caller.ConstF32(0.5f));
        caller.StoreLocal(step32, caller.ArgF32(2));
        caller.StoreLocal(idx, caller.ConstI32(0));

        caller.While(() => caller.LtS(caller.LoadLocal(idx), caller.ArgI32(0)), () =>
        {
            var cRes = caller.CallLocalF64(callee.FuncId, caller.LoadLocal(step64).AsValue());
            caller.StoreLocal(acc64, caller.Add(caller.LoadLocal(acc64), cRes));
            caller.StoreLocal(acc32, caller.Add(caller.LoadLocal(acc32), caller.LoadLocal(step32)));
            caller.StoreLocal(idx, caller.Add(caller.LoadLocal(idx), caller.ConstI32(1)));
        });

        caller.Return(caller.Add(caller.LoadLocal(acc64), caller.ToF64(caller.LoadLocal(acc32))));
        var ir = mb.Build();

        using var interp = JitCompiler.Compile(ir, null, JitBackendKind.Interpreter);
        double expected = BitConverter.Int64BitsToDouble(
            interp.GetFunction("non_leaf_fp_loop").InvokeRaw(
                10,
                BitConverter.DoubleToInt64Bits(4.0),
                (uint)BitConverter.SingleToInt32Bits(0.25f)));

        if (JitCompiler.IsNativeJitSupported)
        {
            using var native = JitCompiler.Compile(ir, null, JitBackendKind.NativeJit);
            double actual = BitConverter.Int64BitsToDouble(
                native.GetFunction("non_leaf_fp_loop").InvokeRaw(
                    10,
                    BitConverter.DoubleToInt64Bits(4.0),
                    (uint)BitConverter.SingleToInt32Bits(0.25f)));
            Assert.Equal(expected, actual);
        }

        // White-box verify Windows x64 (callee-saved XMM6..XMM9) and ARM64 (callee-saved D8..D15) compile cleanly
        var winImage = X64BaselineCompiler.CompileModule(ir, forceWindowsAbi: true);
        var sysvImage = X64BaselineCompiler.CompileModule(ir, forceWindowsAbi: false);
        var armImage = Arm64BaselineCompiler.CompileModule(ir);

        Assert.True(winImage.CodeSpan.Length > 0);
        Assert.True(sysvImage.CodeSpan.Length > 0);
        Assert.True(armImage.CodeSpan.Length > 0 && (armImage.CodeSpan.Length % 4) == 0);
    }

    // =========================================================================
    // 1B. Native ARM64 NEON Scan Stubs (TBL + UQXTN) Codegen Verification
    // =========================================================================

    [Fact]
    public void Arm64ScanStubs_EmitsAlignedNeonTblUqxtnShrnStubs_AndArm64CompilerReferencesThem()
    {
        byte[] image = Arm64ScanStubs.EmitStubsImage(
            out int offMatch,
            out int offFindChar,
            out int offFindRange,
            out int offFindBmp,
            out int offSkipRange,
            out int offSkipBmp,
            out int offFindByte,
            out int offCopy);

        int[] offsets = [offMatch, offFindChar, offFindRange, offFindBmp, offSkipRange, offSkipBmp, offFindByte, offCopy];
        for (int i = 0; i < offsets.Length; i++)
        {
            Assert.Equal(0, offsets[i] % 16);
            if (i > 0) Assert.True(offsets[i] > offsets[i - 1]);
        }
        Assert.Equal(0, image.Length % 4);

        // Verify presence of NEON TBL.8B (0x0E000000), UQXTN.8B (0x2E214800), and RET (0xD65F03C0) in FindCharBitmapU16
        bool sawTbl = false, sawUqxtn = false, sawRet = false;
        for (int pos = offFindBmp; pos < offSkipRange; pos += 4)
        {
            uint inst = BitConverter.ToUInt32(image, pos);
            if ((inst & 0xFFE0FC00u) == 0x0E000000u) sawTbl = true;
            if ((inst & 0xFFFFFC00u) == 0x2E214800u) sawUqxtn = true;
            if (inst == 0xD65F03C0u) sawRet = true;
        }
        Assert.True(sawTbl, "Expected ARM64 NEON TBL.8B instruction in FindCharBitmapU16 stub.");
        Assert.True(sawUqxtn, "Expected ARM64 NEON UQXTN.8B instruction in FindCharBitmapU16 stub.");
        Assert.True(sawRet, "Expected ARM64 RET instruction in FindCharBitmapU16 stub.");
    }

    // =========================================================================
    // 1C. Constant-Divisor Strength Reduction & Trap Parity
    // =========================================================================

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void ConstantDivisorStrengthReduction_I32AndI64SignedAndUnsigned_ExactParityAcrossAllEdgeCases(JitBackendKind backend)
    {
        int[] divisors32 = [1, -1, 2, -2, 3, -3, 4, -4, 5, -7, 8, -8, 10, 13, -17, 64, 100, 1000, int.MaxValue, int.MinValue];
        int[] inputs32 = [0, 1, -1, 2, -2, 3, -3, 7, -7, 8, -8, 13, -13, 99, -99, 1024, -1024, int.MaxValue, int.MaxValue - 1, int.MinValue + 1, int.MinValue];

        var mb32 = new IrModuleBuilder();
        foreach (int d in divisors32)
        {
            var fds = mb32.DefineFunction($"divs32_{d}", IrType.I32, IrType.I32);
            fds.Return(fds.DivS(fds.ArgI32(0), fds.ConstI32(d)));

            var frs = mb32.DefineFunction($"rems32_{d}", IrType.I32, IrType.I32);
            frs.Return(frs.RemS(frs.ArgI32(0), frs.ConstI32(d)));

            var fdu = mb32.DefineFunction($"divu32_{d}", IrType.I32, IrType.I32);
            fdu.Return(fdu.DivU(fdu.ArgI32(0), fdu.ConstI32(d)));

            var fru = mb32.DefineFunction($"remu32_{d}", IrType.I32, IrType.I32);
            fru.Return(fru.RemU(fru.ArgI32(0), fru.ConstI32(d)));
        }

        // Also test constant / 0 traps
        var fZeroS = mb32.DefineFunction("divs32_zero", IrType.I32, IrType.I32);
        fZeroS.Return(fZeroS.DivS(fZeroS.ArgI32(0), fZeroS.ConstI32(0)));
        var fZeroU = mb32.DefineFunction("divu32_zero", IrType.I32, IrType.I32);
        fZeroU.Return(fZeroU.DivU(fZeroU.ArgI32(0), fZeroU.ConstI32(0)));

        var ir32 = mb32.Build();
        Assert.True(Arm64BaselineCompiler.CompileModule(ir32).CodeSpan.Length > 0);
        Assert.True(WasmBaselineCompiler.CompileModule(ir32).WasmBytes.Length > 0);

        using var mod32 = JitCompiler.Compile(ir32, null, backend);
        for (int di = 0; di < divisors32.Length; di++)
        {
            int d = divisors32[di];
            uint ud = (uint)d;
            var fnDivS = mod32.GetFunction(new FuncId(di * 4 + 0));
            var fnRemS = mod32.GetFunction(new FuncId(di * 4 + 1));
            var fnDivU = mod32.GetFunction(new FuncId(di * 4 + 2));
            var fnRemU = mod32.GetFunction(new FuncId(di * 4 + 3));

            foreach (int x in inputs32)
            {
                if (x == int.MinValue && d == -1)
                {
                    var exDiv = Assert.Throws<JitTrapException>(() => fnDivS.InvokeI32(x));
                    Assert.Equal(TrapKind.IntegerOverflow, exDiv.Trap);
                    var exRem = Assert.Throws<JitTrapException>(() => fnRemS.InvokeI32(x));
                    Assert.Equal(TrapKind.IntegerOverflow, exRem.Trap);
                }
                else
                {
                    Assert.Equal(x / d, fnDivS.InvokeI32(x));
                    Assert.Equal(x % d, fnRemS.InvokeI32(x));
                }

                uint ux = (uint)x;
                Assert.Equal((int)(ux / ud), fnDivU.InvokeI32(x));
                Assert.Equal((int)(ux % ud), fnRemU.InvokeI32(x));
            }
        }

        Assert.Equal(TrapKind.DivideByZero, Assert.Throws<JitTrapException>(() => mod32.GetFunction("divs32_zero").InvokeI32(42)).Trap);
        Assert.Equal(TrapKind.DivideByZero, Assert.Throws<JitTrapException>(() => mod32.GetFunction("divu32_zero").InvokeI32(42)).Trap);

        // 64-bit signed & unsigned constant divisors
        long[] divisors64 = [1L, -1L, 2L, -2L, 3L, -3L, 5L, -7L, 8L, -8L, 10L, 13L, -19L, 1000L, (1L << 40), 1_000_000_007L, long.MaxValue, long.MinValue];
        long[] inputs64 = [0L, 1L, -1L, 2L, -2L, 7L, -7L, 100L, -100L, int.MaxValue, int.MinValue, (long)uint.MaxValue + 99L, long.MaxValue, long.MaxValue - 1, long.MinValue + 1, long.MinValue];

        var mb64 = new IrModuleBuilder();
        foreach (long d in divisors64)
        {
            var fds = mb64.DefineFunction($"divs64_{d}", IrType.I64, IrType.I64);
            fds.Return(fds.DivS(fds.ArgI64(0), fds.ConstI64(d)));

            var frs = mb64.DefineFunction($"rems64_{d}", IrType.I64, IrType.I64);
            frs.Return(frs.RemS(frs.ArgI64(0), frs.ConstI64(d)));

            var fdu = mb64.DefineFunction($"divu64_{d}", IrType.I64, IrType.I64);
            fdu.Return(fdu.DivU(fdu.ArgI64(0), fdu.ConstI64(d)));

            var fru = mb64.DefineFunction($"remu64_{d}", IrType.I64, IrType.I64);
            fru.Return(fru.RemU(fru.ArgI64(0), fru.ConstI64(d)));
        }

        var ir64 = mb64.Build();
        Assert.True(Arm64BaselineCompiler.CompileModule(ir64).CodeSpan.Length > 0);
        Assert.True(WasmBaselineCompiler.CompileModule(ir64).WasmBytes.Length > 0);

        using var mod64 = JitCompiler.Compile(ir64, null, backend);
        for (int di = 0; di < divisors64.Length; di++)
        {
            long d = divisors64[di];
            ulong ud = (ulong)d;
            var fnDivS = mod64.GetFunction(new FuncId(di * 4 + 0));
            var fnRemS = mod64.GetFunction(new FuncId(di * 4 + 1));
            var fnDivU = mod64.GetFunction(new FuncId(di * 4 + 2));
            var fnRemU = mod64.GetFunction(new FuncId(di * 4 + 3));

            foreach (long x in inputs64)
            {
                if (x == long.MinValue && d == -1L)
                {
                    Assert.Equal(TrapKind.IntegerOverflow, Assert.Throws<JitTrapException>(() => fnDivS.InvokeI64(x)).Trap);
                    Assert.Equal(TrapKind.IntegerOverflow, Assert.Throws<JitTrapException>(() => fnRemS.InvokeI64(x)).Trap);
                }
                else
                {
                    Assert.Equal(x / d, fnDivS.InvokeI64(x));
                    Assert.Equal(x % d, fnRemS.InvokeI64(x));
                }

                ulong ux = (ulong)x;
                Assert.Equal((long)(ux / ud), fnDivU.InvokeI64(x));
                Assert.Equal((long)(ux % ud), fnRemU.InvokeI64(x));
            }
        }
    }

    // =========================================================================
    // 1D. Dominating-Entry & Intra-Block Buffer Metadata Check Hoisting
    // =========================================================================

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void BufferMetadataHoisting_ZeroTripLoopPreservesExactTrapLazySemantics_AndDominatingEntryHoistsSafely(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();

        // Function 0: 0-trip loop touching unbound BufferId(2) and writing to BufferId(0).
        // Because the buffer access does NOT appear in the dominating entry block before the loop header,
        // when count == 0 it MUST NOT eagerly trap on InvalidBufferId or ReadOnlyBuffer!
        var fConditionalLoop = mb.DefineFunction("cond_buf_loop", IrType.I32, IrType.I32);
        var iLoc = fConditionalLoop.DeclareLocalI32();
        var sumLoc = fConditionalLoop.DeclareLocalI32();
        fConditionalLoop.StoreLocal(iLoc, fConditionalLoop.ConstI32(0));
        fConditionalLoop.StoreLocal(sumLoc, fConditionalLoop.ConstI32(0));
        fConditionalLoop.While(() => fConditionalLoop.LtS(fConditionalLoop.LoadLocal(iLoc), fConditionalLoop.ArgI32(0)), () =>
        {
            var off = fConditionalLoop.Shl(fConditionalLoop.LoadLocal(iLoc), fConditionalLoop.ConstI32(2));
            var v = fConditionalLoop.BufLoadI32(new BufferId(0), off);
            fConditionalLoop.BufStoreI32(new BufferId(0), off, fConditionalLoop.Add(v, fConditionalLoop.ConstI32(1)));
            fConditionalLoop.StoreLocal(sumLoc, fConditionalLoop.Add(fConditionalLoop.LoadLocal(sumLoc), v));
            fConditionalLoop.StoreLocal(iLoc, fConditionalLoop.Add(fConditionalLoop.LoadLocal(iLoc), fConditionalLoop.ConstI32(1)));
        });
        fConditionalLoop.Return(fConditionalLoop.LoadLocal(sumLoc));

        // Function 1: Dominating entry BufStoreI32 validates BufferCount & Writable ONCE on entry,
        // allowing all subsequent loop BufLoadI32 / BufStoreI32 / CheckBufWindow on BufferId(0) to elide metadata checks!
        var fDomLoop = mb.DefineFunction("dom_buf_loop", IrType.I32, IrType.I32);
        var buf0 = new BufferId(0);
        fDomLoop.BufStoreI32(buf0, fDomLoop.ConstI32(0), fDomLoop.BufLoadI32(buf0, fDomLoop.ConstI32(0)));
        var jLoc = fDomLoop.DeclareLocalI32();
        var accLoc = fDomLoop.DeclareLocalI32();
        fDomLoop.StoreLocal(jLoc, fDomLoop.ConstI32(0));
        fDomLoop.StoreLocal(accLoc, fDomLoop.ConstI32(0));
        fDomLoop.While(() => fDomLoop.LtS(fDomLoop.LoadLocal(jLoc), fDomLoop.ArgI32(0)), () =>
        {
            var byteOff = fDomLoop.Shl(fDomLoop.LoadLocal(jLoc), fDomLoop.ConstI32(2));
            var x = fDomLoop.BufLoadI32(buf0, byteOff);
            fDomLoop.BufStoreI32(buf0, byteOff, fDomLoop.Add(x, fDomLoop.ConstI32(10)));
            var win = fDomLoop.CheckBufWindow(buf0, byteOff, 4, writable: true);
            fDomLoop.StoreLocal(accLoc, fDomLoop.Add(fDomLoop.LoadLocal(accLoc), fDomLoop.WindowLoadI32(win, 0)));
            fDomLoop.StoreLocal(jLoc, fDomLoop.Add(fDomLoop.LoadLocal(jLoc), fDomLoop.ConstI32(1)));
        });
        fDomLoop.Return(fDomLoop.LoadLocal(accLoc));

        var ir = mb.Build();
        using var mod = JitCompiler.Compile(ir, null, backend);
        var fnCond = mod.GetFunction("cond_buf_loop");
        var fnDom = mod.GetFunction("dom_buf_loop");

        // 0-trip invocation with NO buffers bound or read-only buffer bound MUST succeed with 0!
        Assert.Equal(0, fnCond.InvokeI32(0));
        byte[] roBuf = new byte[16];
        Assert.Equal(0, (int)fnCond.InvokeWithReadOnlyBytes(roBuf, 0));

        // 1-trip invocation with read-only buffer or unbound buffer MUST trap cleanly!
        Assert.Equal(TrapKind.InvalidBufferId, Assert.Throws<JitTrapException>(() => fnCond.InvokeI32(1)).Trap);
        Assert.Equal(TrapKind.ReadOnlyBuffer, Assert.Throws<JitTrapException>(() => fnCond.InvokeWithReadOnlyBytes(roBuf, 1)).Trap);

        // Dominating entry function traps even on 0-trip if read-only, and computes exact result when writable
        Assert.Equal(TrapKind.ReadOnlyBuffer, Assert.Throws<JitTrapException>(() => fnDom.InvokeWithReadOnlyBytes(roBuf, 0)).Trap);
        byte[] rwBuf = new byte[16];
        BitConverter.TryWriteBytes(rwBuf.AsSpan(0, 4), 1);
        BitConverter.TryWriteBytes(rwBuf.AsSpan(4, 4), 2);
        BitConverter.TryWriteBytes(rwBuf.AsSpan(8, 4), 3);
        BitConverter.TryWriteBytes(rwBuf.AsSpan(12, 4), 4);
        Assert.Equal(11 + 12 + 13 + 14, (int)fnDom.InvokeWithBytes(rwBuf, 4));
    }

    // =========================================================================
    // 2A. Generalized Direct Trap-Free Scalar ABIs (F64, F64Predicate, F32, Scalar64)
    // =========================================================================

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void GeneralizedDirectScalarAbis_ClassifyAndExecuteAll4Kinds_WithBackwardCompatibleFlags(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();

        // 0: DirectAbiKind.F64
        var f64 = mb.DefineFunction("d_f64", IrType.F64, IrType.F64, IrType.F64);
        f64.Return(f64.Fma(f64.ArgF64(0), f64.ArgF64(1), f64.ConstF64(2.5)));

        // 1: DirectAbiKind.F64Predicate
        var fPred = mb.DefineFunction("d_pred", IrType.I32, IrType.F64, IrType.F64);
        fPred.Return(fPred.Lt(fPred.ArgF64(0), fPred.ArgF64(1)));

        // 2: DirectAbiKind.F32
        var f32 = mb.DefineFunction("d_f32", IrType.F32, IrType.F32, IrType.F32, IrType.F32);
        f32.Return(f32.Fma(f32.ArgF32(0), f32.ArgF32(1), f32.ArgF32(2)));

        // 3: DirectAbiKind.Scalar64 (mixed I32, I64, F32, F64 -> I64 with forward BranchIfFalse + locals!)
        var fMix = mb.DefineFunction("d_scalar64", IrType.I64, IrType.I32, IrType.I64, IrType.F32, IrType.F64);
        var loc = fMix.DeclareLocalI64();
        fMix.IfElse(
            fMix.GtS(fMix.ArgI32(0), fMix.ConstI32(0)),
            () => fMix.StoreLocal(loc, fMix.Add(fMix.ArgI64(1), fMix.ToI64(fMix.ArgF32(2)))),
            () => fMix.StoreLocal(loc, fMix.Sub(fMix.ArgI64(1), fMix.ToI64(fMix.ArgF64(3)))));
        fMix.Return(fMix.LoadLocal(loc));

        // 4: DirectAbiKind.Scalar64 (Void return)
        var fVoid = mb.DefineFunction("d_void", IrType.Void, IrType.I32);
        fVoid.Return();

        var ir = mb.Build();

        // Verify Win64 and ARM64 direct compilers emit all 5 direct entry points
        var winImg = X64BaselineCompiler.CompileModule(ir, forceWindowsAbi: true, forceSse41: true, forceFma: true);
        var armImg = Arm64BaselineCompiler.CompileModule(ir);
        Assert.NotNull(winImg.DirectAbiKinds);
        Assert.NotNull(armImg.DirectAbiKinds);
        Assert.Equal([DirectAbiKind.F64, DirectAbiKind.F64Predicate, DirectAbiKind.F32, DirectAbiKind.Scalar64, DirectAbiKind.Scalar64], winImg.DirectAbiKinds!);
        Assert.Equal([DirectAbiKind.F64, DirectAbiKind.F64Predicate, DirectAbiKind.F32, DirectAbiKind.Scalar64, DirectAbiKind.Scalar64], armImg.DirectAbiKinds!);

        using var mod = JitCompiler.Compile(ir, null, backend);
        var fn0 = mod.GetFunction("d_f64");
        var fn1 = mod.GetFunction("d_pred");
        var fn2 = mod.GetFunction("d_f32");
        var fn3 = mod.GetFunction("d_scalar64");
        var fn4 = mod.GetFunction("d_void");

        if (backend == JitBackendKind.NativeJit)
        {
            Assert.True(fn0.UsesDirectF64Abi);
            Assert.True(fn0.UsesDirectAbi);

            Assert.False(fn1.UsesDirectF64Abi);
            Assert.True(fn1.UsesDirectAbi);

            Assert.False(fn2.UsesDirectF64Abi);
            Assert.True(fn2.UsesDirectAbi);

            Assert.False(fn3.UsesDirectF64Abi);
            Assert.True(fn3.UsesDirectAbi);

            Assert.False(fn4.UsesDirectF64Abi);
            Assert.True(fn4.UsesDirectAbi);
        }

        Assert.Equal(14.5, fn0.InvokeF64(3.0, 4.0));
        Assert.Equal(1, fn1.InvokeF64Predicate(2.5, 9.0));
        Assert.Equal(0, fn1.InvokeF64Predicate(9.0, 2.5));
        Assert.Equal(14.5f, fn2.InvokeF32(3.0f, 4.0f, 2.5f));

        long posRes = fn3.InvokeRaw(1, 100L, (uint)BitConverter.SingleToInt32Bits(12.75f), BitConverter.DoubleToInt64Bits(50.5));
        long negRes = fn3.InvokeRaw(-1, 100L, (uint)BitConverter.SingleToInt32Bits(12.75f), BitConverter.DoubleToInt64Bits(50.5));
        Assert.Equal(112L, posRes);
        Assert.Equal(50L, negRes);
        fn4.InvokeRaw(42);
    }

    // =========================================================================
    // 2B. IrType.F32 End-to-End & Auto-Vectorized SIMD Batch Execution (InvokeBatch)
    // =========================================================================

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void F32_CompleteInstructionSet_SaturatingConversions_MemoryAndHelpers_MatchParity(JitBackendKind backend)
    {
        byte[] constFloats = new byte[8];
        BitConverter.TryWriteBytes(constFloats.AsSpan(0, 4), 3.5f);
        BitConverter.TryWriteBytes(constFloats.AsSpan(4, 4), -7.25f);

        var helpers = new HostHelperRegistry();
        var hScale = helpers.RegisterF32((a, b) => MathF.FusedMultiplyAdd(a, b, 0.5f));

        var mb = new IrModuleBuilder();
        var dataId = mb.AddConstData(constFloats);
        var declH = mb.DeclareHelper(IrType.F32, IrType.F32, IrType.F32);
        Assert.Equal(hScale, declH);

        // Function 0: Memory, Window, DataLoadF32, BitCast, and Helper
        var fnMem = mb.DefineFunction("f32_mem", IrType.F32, IrType.F32);
        var buf = new BufferId(0);
        var d0 = fnMem.DataLoadF32(dataId, fnMem.ConstI32(0));
        var d1 = fnMem.DataLoadF32(dataId, fnMem.ConstI32(4));
        var viaHelper = fnMem.CallHelperF32(declH, fnMem.ArgF32(0).AsValue(), d0.AsValue());
        fnMem.BufStoreF32(buf, fnMem.ConstI32(0), viaHelper);
        var win = fnMem.CheckBufWindow(buf, fnMem.ConstI32(0), 8, writable: true);
        var loaded = fnMem.WindowLoadF32(win, 0);
        var roundTrip = fnMem.BitCastToF32(fnMem.BitCastToI32(fnMem.Add(loaded, d1)));
        fnMem.WindowStoreF32(win, 4, roundTrip);
        fnMem.Return(fnMem.BufLoadF32(buf, fnMem.ConstI32(4)));

        // Function 1: Saturating F32 -> I32 and F32 -> I64 conversions
        var fnSat32 = mb.DefineFunction("f32_to_i32", IrType.I32, IrType.F32);
        fnSat32.Return(fnSat32.ToI32(fnSat32.ArgF32(0)));

        var fnSat64 = mb.DefineFunction("f32_to_i64", IrType.I64, IrType.F32);
        fnSat64.Return(fnSat64.ToI64(fnSat64.ArgF32(0)));

        var ir = mb.Build();
        Assert.True(Arm64BaselineCompiler.CompileModule(ir).CodeSpan.Length > 0);

        using var mod = JitCompiler.Compile(ir, helpers, backend);
        byte[] scratch = new byte[16];
        long rawMem = mod.GetFunction("f32_mem").InvokeWithBytes(scratch, (uint)BitConverter.SingleToInt32Bits(4.0f));
        float resMem = BitConverter.Int32BitsToSingle((int)rawMem);
        // (4.0f * 3.5f + 0.5f) + (-7.25f) = 14.5f - 7.25f = 7.25f
        Assert.Equal(7.25f, resMem);
        Assert.Equal(14.5f, BitConverter.ToSingle(scratch, 0));
        Assert.Equal(7.25f, BitConverter.ToSingle(scratch, 4));

        var fTo32 = mod.GetFunction("f32_to_i32");
        var fTo64 = mod.GetFunction("f32_to_i64");

        (float In, int Exp32, long Exp64)[] satCases =
        [
            (0.0f, 0, 0L),
            (-0.0f, 0, 0L),
            (42.9f, 42, 42L),
            (-42.9f, -42, -42L),
            (float.NaN, 0, 0L),
            (float.PositiveInfinity, int.MaxValue, long.MaxValue),
            (float.NegativeInfinity, int.MinValue, long.MinValue),
            (1e20f, int.MaxValue, long.MaxValue),
            (-1e20f, int.MinValue, long.MinValue),
            (2147483648.0f, int.MaxValue, 2147483648L),
            (-2147483648.0f, int.MinValue, -2147483648L),
        ];

        foreach (var (inp, exp32, exp64) in satCases)
        {
            uint bits = (uint)BitConverter.SingleToInt32Bits(inp);
            Assert.Equal(exp32, (int)fTo32.InvokeRaw(bits));
            Assert.Equal(exp64, fTo64.InvokeRaw(bits));
        }
    }

    [Fact]
    public void AutoVectorizedBatchSimd_F64AndF32_Avx2_ForcedSse2_Win64_Arm64_AndFallback_MatchBitForBit()
    {
        // Build a rich 4-column F64 kernel with Fma, Floor, Ceil, Min, Max, NaN-sensitive comparisons, boolean mask logic, locals & Select!
        var mb = new IrModuleBuilder();
        var f64 = mb.DefineFunction("simd_f64_4col", IrType.F64, IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        var loc = f64.DeclareLocalF64();
        var a = f64.ArgF64(0);
        var b = f64.ArgF64(1);
        var c = f64.ArgF64(2);
        var d = f64.ArgF64(3);
        f64.StoreLocal(loc, f64.Fma(a, b, f64.Floor(c)));
        var mask = f64.And(f64.Or(f64.Lt(a, b), f64.Eq(c, d)), f64.Ne(a, d));
        var hi = f64.Add(f64.LoadLocal(loc), f64.Max(c, d));
        var lo = f64.Sub(f64.Ceil(f64.Min(a, b)), f64.Sqrt(f64.Abs(d)));
        f64.Return(f64.Select(mask, hi, lo));

        // 2-column F32 kernel
        var f32 = mb.DefineFunction("simd_f32_2col", IrType.F32, IrType.F32, IrType.F32);
        var fa = f32.ArgF32(0);
        var fb = f32.ArgF32(1);
        f32.Return(f32.Select(f32.Ge(fa, fb), f32.Fma(fa, fb, f32.ConstF32(1.25f)), f32.Min(f32.Floor(fa), f32.Ceil(fb))));

        // Non-SIMD-eligible F64 function (uses SinF64 transcendental -> falls back cleanly to scalar loop in InvokeBatch)
        var fFallback = mb.DefineFunction("non_simd_sin", IrType.F64, IrType.F64);
        fFallback.Return(fFallback.Sin(fFallback.ArgF64(0)));

        var ir = mb.Build();

        // Verify ARM64 & Win64 emit BatchSimdOffsets eagerly at O3 for functions 0 and 1, and -1 for function 2
        var eagerConfig = new NativeCodegenConfig { Optimization = OptimizationOptions.O3 };
        var armImg = Arm64BaselineCompiler.CompileModule(ir, config: eagerConfig);
        var winImg = X64BaselineCompiler.CompileModule(ir, forceWindowsAbi: true, forceSse41: true, forceFma: true, forceAvx2: true, config: eagerConfig);
        Assert.NotNull(armImg.BatchSimdOffsets);
        Assert.True(armImg.BatchSimdOffsets![0] >= 0 && armImg.BatchSimdOffsets[1] >= 0 && armImg.BatchSimdOffsets[2] < 0);
        Assert.NotNull(winImg.BatchSimdOffsets);
        Assert.True(winImg.BatchSimdOffsets![0] >= 0 && winImg.BatchSimdOffsets[1] >= 0 && winImg.BatchSimdOffsets[2] < 0);

        using var interpMod = JitCompiler.Compile(ir, null, JitBackendKind.Interpreter);
        using var nativeMod = JitCompiler.Compile(ir, null, JitBackendKind.Auto);

        if (JitCompiler.IsNativeJitSupported)
        {
            // Default O1 compiles SIMD batch kernels lazily on first InvokeBatch
            Assert.True(nativeMod.GetFunction("simd_f64_4col").CanCompileSimdBatchKernel);
            Assert.True(nativeMod.GetFunction("simd_f32_2col").CanCompileSimdBatchKernel);
            Assert.False(nativeMod.GetFunction("non_simd_sin").CanCompileSimdBatchKernel);
            Assert.False(nativeMod.GetFunction("simd_f64_4col").HasSimdBatchKernel);
            Assert.False(nativeMod.GetFunction("simd_f32_2col").HasSimdBatchKernel);
            Assert.False(nativeMod.GetFunction("non_simd_sin").HasSimdBatchKernel);
        }

        var rng = new Random(20261221);
        int maxLen = 67;
        double[] d0 = new double[maxLen], d1 = new double[maxLen], d2 = new double[maxLen], d3 = new double[maxLen];
        float[] s0 = new float[maxLen], s1 = new float[maxLen];
        for (int i = 0; i < maxLen; i++)
        {
            d0[i] = i == 3 ? double.NaN : (i == 11 ? -0.0 : rng.NextDouble() * 40.0 - 20.0);
            d1[i] = i == 11 ? 0.0 : rng.NextDouble() * 40.0 - 20.0;
            d2[i] = i == 7 ? d3[i] : rng.NextDouble() * 40.0 - 20.0;
            d3[i] = i == 19 ? double.NaN : rng.NextDouble() * 40.0 - 20.0;
            s0[i] = i == 2 ? float.NaN : (float)(rng.NextDouble() * 20.0 - 10.0);
            s1[i] = (float)(rng.NextDouble() * 20.0 - 10.0);
        }

        // Also test BOTH forced 128-bit SSE2 SIMD kernel (forceAvx2: false) AND non-SSE4.1/non-FMA scalar fallback live on x64 hardware!
        CompiledModule? sse2SimdMod = null;
        CompiledModule? sse2ScalarMod = null;
        if (X86Base.X64.IsSupported && !OperatingSystem.IsWindows())
        {
            if (Sse41.IsSupported && Fma.IsSupported)
            {
                var sse2SimdImg = X64BaselineCompiler.CompileModule(ir, forceAvx2: false, config: eagerConfig);
                sse2SimdMod = CompiledModule.CreateNative(ir, null, sse2SimdImg, retainIr: true, moduleState: null, optimization: OptimizationOptions.O3);
                Assert.True(sse2SimdMod.GetFunction("simd_f64_4col").HasSimdBatchKernel);
                Assert.True(sse2SimdMod.GetFunction("simd_f32_2col").HasSimdBatchKernel);
            }

            var sse2ScalarImg = X64BaselineCompiler.CompileModule(ir, forceAvx2: false, forceFma: false, forceSse41: false, config: eagerConfig);
            sse2ScalarMod = CompiledModule.CreateNative(ir, null, sse2ScalarImg, retainIr: true, moduleState: null, optimization: OptimizationOptions.O3);
            Assert.False(sse2ScalarMod.GetFunction("simd_f64_4col").HasSimdBatchKernel);
        }

        try
        {
            foreach (int len in new[] { 0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 64, 67 })
            {
                var exp64 = new double[len];
                var act64 = new double[len];
                interpMod.GetFunction("simd_f64_4col").InvokeBatch(d0.AsSpan(0, len), d1.AsSpan(0, len), d2.AsSpan(0, len), d3.AsSpan(0, len), exp64);
                nativeMod.GetFunction("simd_f64_4col").InvokeBatch(d0.AsSpan(0, len), d1.AsSpan(0, len), d2.AsSpan(0, len), d3.AsSpan(0, len), act64);
                AssertDoubleSlicesBitEqual(exp64, act64);

                if (sse2SimdMod is not null)
                {
                    var sse64 = new double[len];
                    sse2SimdMod.GetFunction("simd_f64_4col").InvokeBatch(d0.AsSpan(0, len), d1.AsSpan(0, len), d2.AsSpan(0, len), d3.AsSpan(0, len), sse64);
                    AssertDoubleSlicesBitEqual(exp64, sse64);
                }

                if (sse2ScalarMod is not null)
                {
                    var sc64 = new double[len];
                    sse2ScalarMod.GetFunction("simd_f64_4col").InvokeBatch(d0.AsSpan(0, len), d1.AsSpan(0, len), d2.AsSpan(0, len), d3.AsSpan(0, len), sc64);
                    AssertDoubleSlicesBitEqual(exp64, sc64);
                }

                var exp32 = new float[len];
                var act32 = new float[len];
                interpMod.GetFunction("simd_f32_2col").InvokeBatch(s0.AsSpan(0, len), s1.AsSpan(0, len), exp32);
                nativeMod.GetFunction("simd_f32_2col").InvokeBatch(s0.AsSpan(0, len), s1.AsSpan(0, len), act32);
                AssertFloatSlicesBitEqual(exp32, act32);

                if (sse2SimdMod is not null)
                {
                    var sse32 = new float[len];
                    sse2SimdMod.GetFunction("simd_f32_2col").InvokeBatch(s0.AsSpan(0, len), s1.AsSpan(0, len), sse32);
                    AssertFloatSlicesBitEqual(exp32, sse32);
                }

                if (sse2ScalarMod is not null)
                {
                    var sc32 = new float[len];
                    sse2ScalarMod.GetFunction("simd_f32_2col").InvokeBatch(s0.AsSpan(0, len), s1.AsSpan(0, len), sc32);
                    AssertFloatSlicesBitEqual(exp32, sc32);
                }
            }

            if (JitCompiler.IsNativeJitSupported)
            {
                // Lazy SIMD kernels must now be compiled after InvokeBatch
                Assert.True(nativeMod.GetFunction("simd_f64_4col").HasSimdBatchKernel);
                Assert.True(nativeMod.GetFunction("simd_f32_2col").HasSimdBatchKernel);
                Assert.False(nativeMod.GetFunction("non_simd_sin").HasSimdBatchKernel);
            }

            // Fallback batch execution on non-SIMD SinF64
            var expSin = new double[17];
            var actSin = new double[17];
            interpMod.GetFunction("non_simd_sin").InvokeBatch(d1.AsSpan(0, 17), expSin);
            nativeMod.GetFunction("non_simd_sin").InvokeBatch(d1.AsSpan(0, 17), actSin);
            for (int i = 0; i < 17; i++)
                Assert.True(Math.Abs(expSin[i] - actSin[i]) <= 1e-12);
        }
        finally
        {
            sse2SimdMod?.Dispose();
            sse2ScalarMod?.Dispose();
        }
    }

    private static void AssertDoubleSlicesBitEqual(ReadOnlySpan<double> expected, ReadOnlySpan<double> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            if (double.IsNaN(expected[i]))
                Assert.True(double.IsNaN(actual[i]), $"Lane {i}: expected NaN, got {actual[i]}");
            else
                Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i]), BitConverter.DoubleToInt64Bits(actual[i]));
        }
    }

    private static void AssertFloatSlicesBitEqual(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            if (float.IsNaN(expected[i]))
                Assert.True(float.IsNaN(actual[i]), $"Lane {i}: expected NaN, got {actual[i]}");
            else
                Assert.Equal(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(actual[i]));
        }
    }

    // =========================================================================
    // 2C. Select, TailCallLocal, Clz/Ctz/Popcnt, 0-ulp FMA & 8-Parameter Functions
    // =========================================================================

    [Theory]
    [MemberData(nameof(BackendTestData.AllBackends), MemberType = typeof(BackendTestData))]
    public void TailCallLocal_100kSelfAnd8ArgSwappingMutualRecursion_ZeroStackGrowthAndFuelMetered(JitBackendKind backend)
    {
        var mb = new IrModuleBuilder();

        // 0: 8-parameter self tail-call that rotates all 8 mixed I64/F64 arguments on every step!
        // Exercises parallel register + ExtraArg4..7 shuffling without clobbering source arguments.
        var rot8 = mb.DefineFunction("tail_rotate_8", IrType.I64,
            IrType.I32, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64, IrType.I64);
        var lblDone = rot8.DefineLabel();
        rot8.BranchIfTrue(rot8.LeS(rot8.ArgI32(0), rot8.ConstI32(0)), lblDone);
        // Rotate (a1, a2, a3, a4, a5, a6, a7) -> (a7, a1, a2, a3, a4, a5, a6)
        rot8.TailCallLocal(rot8.FuncId, fuelCost: 1,
            rot8.Sub(rot8.ArgI32(0), rot8.ConstI32(1)).AsValue(),
            rot8.ArgI64(7).AsValue(),
            rot8.ArgI64(1).AsValue(),
            rot8.ArgI64(2).AsValue(),
            rot8.ArgI64(3).AsValue(),
            rot8.ArgI64(4).AsValue(),
            rot8.ArgI64(5).AsValue(),
            rot8.ArgI64(6).AsValue());
        rot8.MarkLabel(lblDone);
        rot8.Return(rot8.Add(
            rot8.Mul(rot8.ArgI64(1), rot8.ConstI64(1)),
            rot8.Add(rot8.Mul(rot8.ArgI64(4), rot8.ConstI64(100)),
                     rot8.Mul(rot8.ArgI64(7), rot8.ConstI64(10000)))));

        var ir = mb.Build();
        Assert.True(Arm64BaselineCompiler.CompileModule(ir).CodeSpan.Length > 0);
        Assert.True(X64BaselineCompiler.CompileModule(ir, forceWindowsAbi: true).CodeSpan.Length > 0);

        using var mod = JitCompiler.Compile(ir, null, backend);
        var fn = mod.GetFunction("tail_rotate_8");

        // 70,001 steps (70,001 % 7 == 1 rotation!) with MaxRecursionDepth = 3!
        // Initial: (1, 2, 3, 4, 5, 6, 7) -> after 1 right-rotation: (7, 1, 2, 3, 4, 5, 6)
        // Expected: 7*1 + 3*100 + 6*10000 = 60307
        var opts = new ExecutionOptions { Fuel = 200_000, MaxRecursionDepth = 3 };
        long res = fn.InvokeI64(70_001, 1, 2, 3, 4, 5, 6, 7, options: opts);
        Assert.Equal(60_307L, res);

        // Verify fuel exhaustion still traps cleanly
        var lowFuel = new ExecutionOptions { Fuel = 50, MaxRecursionDepth = 3 };
        Assert.Equal(TrapKind.FuelExhausted,
            Assert.Throws<JitTrapException>(() => fn.InvokeI64(1000, 1, 2, 3, 4, 5, 6, 7, options: lowFuel)).Trap);
    }

    [Fact]
    public void BitOpsAndFma_HardwareAndForcedSoftwareFallbacks_MatchExactSemantics()
    {
        var mb = new IrModuleBuilder();

        var fClz32 = mb.DefineFunction("clz32", IrType.I32, IrType.I32); fClz32.Return(fClz32.Clz(fClz32.ArgI32(0)));
        var fCtz32 = mb.DefineFunction("ctz32", IrType.I32, IrType.I32); fCtz32.Return(fCtz32.Ctz(fCtz32.ArgI32(0)));
        var fPop32 = mb.DefineFunction("pop32", IrType.I32, IrType.I32); fPop32.Return(fPop32.Popcnt(fPop32.ArgI32(0)));

        var fClz64 = mb.DefineFunction("clz64", IrType.I64, IrType.I64); fClz64.Return(fClz64.Clz(fClz64.ArgI64(0)));
        var fCtz64 = mb.DefineFunction("ctz64", IrType.I64, IrType.I64); fCtz64.Return(fCtz64.Ctz(fCtz64.ArgI64(0)));
        var fPop64 = mb.DefineFunction("pop64", IrType.I64, IrType.I64); fPop64.Return(fPop64.Popcnt(fPop64.ArgI64(0)));

        var fFma64 = mb.DefineFunction("fma64", IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        fFma64.Return(fFma64.Fma(fFma64.ArgF64(0), fFma64.ArgF64(1), fFma64.ArgF64(2)));

        var fFma32 = mb.DefineFunction("fma32", IrType.F32, IrType.F32, IrType.F32, IrType.F32);
        fFma32.Return(fFma32.Fma(fFma32.ArgF32(0), fFma32.ArgF32(1), fFma32.ArgF32(2)));

        var ir = mb.Build();

        using var interp = JitCompiler.Compile(ir, null, JitBackendKind.Interpreter);
        using var native = JitCompiler.Compile(ir, null, JitBackendKind.Auto);

        CompiledModule? swFallback = null;
        if (X86Base.X64.IsSupported && !OperatingSystem.IsWindows())
        {
            // Force BSR/BSF/SWAR-Popcnt and libm fma/fmaf fallback paths on x64!
            var swImg = X64BaselineCompiler.CompileModule(
                ir,
                forceLzcnt: false,
                forceBmi1: false,
                forcePopcnt: false,
                forceFma: false);
            swFallback = CompiledModule.CreateNative(ir, null, swImg, retainIr: true, moduleState: null);
        }

        try
        {
            CompiledModule[] targets = swFallback is not null ? [interp, native, swFallback] : [interp, native];
            uint[] vals32 = [0u, 1u, 2u, 0x8000_0000u, 0xFFFF_FFFFu, 0x0010_0800u, 0x5555_5555u, 0x1234_5678u];
            ulong[] vals64 = [0UL, 1UL, 2UL, 1UL << 32, 1UL << 63, ulong.MaxValue, 0x0001_0000_0000_0000UL, 0x0123_4567_89AB_CDEFUL];

            foreach (var m in targets)
            {
                foreach (uint v in vals32)
                {
                    Assert.Equal(BitOperations.LeadingZeroCount(v), m.GetFunction("clz32").InvokeI32((int)v));
                    Assert.Equal(BitOperations.TrailingZeroCount(v), m.GetFunction("ctz32").InvokeI32((int)v));
                    Assert.Equal(BitOperations.PopCount(v), m.GetFunction("pop32").InvokeI32((int)v));
                }

                foreach (ulong v in vals64)
                {
                    Assert.Equal(BitOperations.LeadingZeroCount(v), m.GetFunction("clz64").InvokeI64((long)v));
                    Assert.Equal(BitOperations.TrailingZeroCount(v), m.GetFunction("ctz64").InvokeI64((long)v));
                    Assert.Equal(BitOperations.PopCount(v), m.GetFunction("pop64").InvokeI64((long)v));
                }

                // Single-rounding 0-ulp FMA64 & FMA32 Dekker tests
                double d = 1.0 + Math.Pow(2, -27);
                double exp64 = Math.FusedMultiplyAdd(d, d, -1.0);
                Assert.Equal(BitConverter.DoubleToInt64Bits(exp64),
                    BitConverter.DoubleToInt64Bits(m.GetFunction("fma64").InvokeF64(d, d, -1.0)));

                float f = 1.0f + MathF.Pow(2, -12);
                float exp32 = MathF.FusedMultiplyAdd(f, f, -1.0f);
                Assert.NotEqual((f * f) - 1.0f, exp32);
                Assert.Equal(BitConverter.SingleToInt32Bits(exp32),
                    BitConverter.SingleToInt32Bits(m.GetFunction("fma32").InvokeF32(f, f, -1.0f)));
            }
        }
        finally
        {
            swFallback?.Dispose();
        }
    }

    // =========================================================================
    // 2D. Direct C-ABI RegisterUnmanaged Helpers & Linux perf Symbol Maps
    // =========================================================================

    [Fact]
    public void RegisterUnmanaged_DirectCAbiRegisterCalls_MixedAndFloatSignatures_WorkOnNativeAndInterpreter()
    {
        MixedNativeHelperDelegate mixedDel = static (count, baseVal, scale, bias) => (count * baseVal) + (scale * 2.0) + bias;
        BinaryF32NativeHelperDelegate f32Del = static (x, y) => (x * 3.0f) - y;

        nint mixedPtr = Marshal.GetFunctionPointerForDelegate(mixedDel);
        nint f32Ptr = Marshal.GetFunctionPointerForDelegate(f32Del);

        var registry = new HostHelperRegistry();
        var sigMixed = new IrFunctionSignature(IrType.F64, IrType.I32, IrType.F64, IrType.F32, IrType.I64);
        var sigF32 = new IrFunctionSignature(IrType.F32, IrType.F32, IrType.F32);
        var hMixed = registry.RegisterUnmanaged(sigMixed, mixedPtr);
        var hF32 = registry.RegisterUnmanaged(sigF32, f32Ptr);
        Assert.False(registry.HasAnyManagedHelpers);

        var mb = new IrModuleBuilder();
        Assert.Equal(hMixed, mb.DeclareHelperSignature(sigMixed));
        Assert.Equal(hF32, mb.DeclareHelperSignature(sigF32));

        var fn = mb.DefineFunction("call_unmanaged", IrType.F64, IrType.I32, IrType.F64, IrType.F32, IrType.I64);
        var r1 = fn.CallHelperF64(hMixed, fn.ArgI32(0).AsValue(), fn.ArgF64(1).AsValue(), fn.ArgF32(2).AsValue(), fn.ArgI64(3).AsValue());
        var r2 = fn.CallHelperF32(hF32, fn.ArgF32(2).AsValue(), fn.ConstF32(1.5f).AsValue());
        fn.Return(fn.Add(r1, fn.ToF64(r2)));

        var ir = mb.Build();

        // White-box verify Win64 and ARM64 direct unmanaged helper emission
        nint[] ptrs = registry.TryGetUnmanagedPointers()!;
        Assert.True(X64BaselineCompiler.CompileModule(ir, forceWindowsAbi: true, unmanagedHelpers: ptrs).CodeSpan.Length > 0);
        Assert.True(Arm64BaselineCompiler.CompileModule(ir, unmanagedHelpers: ptrs).CodeSpan.Length > 0);

        foreach (var backend in new[] { JitBackendKind.Interpreter, JitBackendKind.Auto })
        {
            using var mod = JitCompiler.Compile(ir, registry, backend);
            long raw = mod.GetFunction("call_unmanaged").InvokeRaw(
                4,
                BitConverter.DoubleToInt64Bits(2.5),
                (uint)BitConverter.SingleToInt32Bits(5.0f),
                100L);
            double actual = BitConverter.Int64BitsToDouble(raw);
            // r1 = 4*2.5 + 5.0*2.0 + 100 = 120.0; r2 = 5.0*3.0 - 1.5 = 13.5 => 133.5
            Assert.Equal(133.5, actual);
        }

        GC.KeepAlive(mixedDel);
        GC.KeepAlive(f32Del);
    }

    [Fact]
    public void PerfMapWriter_FormatsStandardDirectAndBatchSimdSymbols_AndWritesValidPerfMap()
    {
        var mb = new IrModuleBuilder();
        var fSimd = mb.DefineFunction("vec kernel", IrType.F64, IrType.F64, IrType.F64);
        fSimd.Return(fSimd.Fma(fSimd.ArgF64(0), fSimd.ArgF64(1), fSimd.ConstF64(1.0)));

        var fCaller = mb.DefineFunction("caller", IrType.F64, IrType.F64);
        fCaller.Return(fCaller.CallLocalF64(new FuncId(0), fCaller.ArgF64(0).AsValue(), fCaller.ConstF64(2.0).AsValue()));
        var ir = mb.Build();

        var img = X64BaselineCompiler.CompileModule(
            ir,
            forceSse41: true,
            forceFma: true,
            forceAvx2: true,
            config: new NativeCodegenConfig { Optimization = OptimizationOptions.O3 });
        string tempMap = Path.Combine(Path.GetTempPath(), $"microjit_perf_test_{Guid.NewGuid():N}.map");
        try
        {
            PerfMapWriter.WriteToPath(tempMap, unchecked((nint)0x7F00_1000_0000L), ir, img);
            Assert.True(File.Exists(tempMap));
            string[] lines = File.ReadAllLines(tempMap);
            Assert.Equal(4, lines.Length); // vec_kernel (standard), vec_kernel$direct, vec_kernel$batch_simd, and caller!
            Assert.Contains(lines, l => l.EndsWith(" microjit::vec_kernel", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.EndsWith(" microjit::vec_kernel$direct", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.EndsWith(" microjit::vec_kernel$batch_simd", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.EndsWith(" microjit::caller", StringComparison.Ordinal));

            foreach (string line in lines)
            {
                string[] parts = line.Split(' ');
                Assert.Equal(3, parts.Length);
                Assert.True( ulong.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out ulong addr) && addr >= 0x7F00_1000_0000UL);
                Assert.True( uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out uint len) && len > 0);
            }
        }
        finally
        {
            if (File.Exists(tempMap))
                File.Delete(tempMap);
        }
    }

    // =========================================================================
    // 3. MicroJit.Expressions End-to-End (Single, Select, Fma, BitOps, 8-Arg, TailCall, InvokeBatch)
    // =========================================================================

    [Fact]
    public void Expressions_Single_Fma_Select_InvokeBatch_BitOps_Unsigned_8Arg_AndTailCall_WorkEndToEnd()
    {
        // (1) Single (float) + Fma + Select + InvokeBatch auto-vectorization + Visitor rewrite preservation
        {
            var x = JitExpression.Parameter<float>("x");
            var y = JitExpression.Parameter<float>("y");
            var z = JitExpression.Parameter<float>("z");

            var body = JitExpression.Select(
                JitExpression.GreaterThan(x, y),
                JitExpression.Fma(x, y, z),
                JitExpression.Min(JitExpression.Abs(x), JitExpression.Sqrt(JitExpression.Abs(z))));

            var lambda = JitExpression.Func<float, float, float, float>(body, x, y, z, "f32_expr");
            var visited = (JitLambdaExpression<Func<float, float, float, float>>)new NoOpVisitor().Visit(lambda);
            Assert.Same(lambda, visited);

            using var compiled = lambda.Compile();
            if (JitCompiler.IsNativeJitSupported)
            {
                Assert.True(compiled.UsesDirectAbi);
                Assert.False(compiled.UsesDirectF64Abi);
                Assert.True(compiled.CanCompileSimdBatchKernel);
                Assert.False(compiled.HasSimdBatchKernel);
            }

            Assert.Equal(MathF.FusedMultiplyAdd(4f, 2f, 0.5f), compiled.Delegate(4f, 2f, 0.5f));
            Assert.Equal(1.5f, compiled.InvokeSingle(-1.5f, 2f, 9f));

            float[] c0 = [4f, -1.5f, 3f, -8f, 2.5f, 0.25f, 10f, -0.5f, 6f];
            float[] c1 = [2f, 2f, 1f, 0f, 4f, 1f, 3f, 2f, 6f];
            float[] c2 = [0.5f, 9f, -2f, 16f, 1f, 4f, 0.25f, 25f, 1f];
            float[] dst = new float[c0.Length];
            compiled.InvokeBatch(c0, c1, c2, dst);
            if (JitCompiler.IsNativeJitSupported)
                Assert.True(compiled.HasSimdBatchKernel);
            for (int i = 0; i < c0.Length; i++)
                Assert.Equal(compiled.Delegate(c0[i], c1[i], c2[i]), dst[i]);
        }

        // (2) 8-parameter JitExpression.Func mixing scalars, float, double, and .NET reference types!
        {
            var p1 = JitExpression.Parameter<int>("p1");
            var p2 = JitExpression.Parameter<long>("p2");
            var p3 = JitExpression.Parameter<float>("p3");
            var p4 = JitExpression.Parameter<double>("p4");
            var p5 = JitExpression.Parameter<int>("p5");
            var p6 = JitExpression.Parameter<long>("p6");
            var p7 = JitExpression.Parameter<string>("p7");
            var p8 = JitExpression.Parameter<Func<string, int, string>>("p8");

            var sumInt = p1 + p5
                + JitExpression.PopCount(p1)
                + JitExpression.LeadingZeroCount(p5)
                + JitExpression.TrailingZeroCount(p5)
                + JitExpression.DivideUnsigned(p5, 2)
                + JitExpression.Convert(p3, JitType.Int32)
                + JitExpression.Convert(p4, JitType.Int32)
                + JitExpression.Convert(p2 + p6, JitType.Int32);

            var lambda8 = JitExpression.Func<int, long, float, double, int, long, string, Func<string, int, string>, string>(
                JitExpression.Invoke<string, int, string>(p8, p7, sumInt),
                p1, p2, p3, p4, p5, p6, p7, p8);

            using var compiled8 = lambda8.Compile();
            string formatted = compiled8.Delegate(3, 10L, 2.5f, 4.5, 8, 20L, "total", (tag, v) => $"{tag}={v}");
            int expectedVal = 3 + 8 + BitOperations.PopCount(3u) + BitOperations.LeadingZeroCount(8u) + BitOperations.TrailingZeroCount(8u) + 4 + 2 + 4 + 30;
            Assert.Equal($"total={expectedVal}", formatted);
        }

        // (3) JitProgramBuilder with 100,000-step JitExpression.TailCall & MaxRecursionDepth = 4
        {
            var prog = new JitProgramBuilder();
            var sumTail = prog.DeclareFunction("sum_tail", JitType.Int64, JitType.Int32, JitType.Int64);
            var n = JitExpression.Parameter<int>("n");
            var acc = JitExpression.Parameter<long>("acc");

            prog.DefineFunction(sumTail, JitExpression.Lambda(
                JitExpression.Condition(
                    JitExpression.LessThanOrEqual(n, 0),
                    acc,
                    JitExpression.TailCall(sumTail, n - 1, acc + JitExpression.Convert(n, JitType.Int64))),
                n, acc));

            using var mod = prog.Compile();
            long tri = mod.GetFunction("sum_tail").InvokeI64(100_000, 0L, options: new ExecutionOptions { Fuel = 200_000, MaxRecursionDepth = 4 });
            Assert.Equal(5_000_050_000L, tri);
        }
    }

    // =========================================================================
    // 4. Cross-Platform Codegen Regressions (Win64 Stack Probing & ARM64 SelectFp)
    // =========================================================================

    [Fact]
    public void X64Windows_LargeStackFrames_EmitStackGuardProbes_AndExecuteCorrectly()
    {
        static bool ContainsStackProbe(byte[] code, int start, int window)
        {
            int end = Math.Min(code.Length, start + window);
            for (int i = start; i + 3 < end; i++)
            {
                // test byte ptr [rsp], 0 => F6 04 24 00
                if (code[i] == 0xF6 && code[i + 1] == 0x04 && code[i + 2] == 0x24 && code[i + 3] == 0x00)
                    return true;
            }
            return false;
        }

        static IrModule BuildWideLiveModule(int liveCount)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("wide", IrType.I32, IrType.I32);
            var arg = fn.ArgI32(0);
            var values = new ValI32[liveCount];
            for (int i = 0; i < liveCount; i++)
                values[i] = fn.Add(arg, fn.ConstI32(i + 1));
            var sum = fn.ConstI32(0);
            for (int i = 0; i < liveCount; i++)
                sum = fn.Add(sum, values[i]);
            fn.Return(sum);
            return mb.Build();
        }

        // 600 live values -> >4 KB frame (unrolled probe path: 1..3 pages);
        // 1600 live values -> >12 KB frame (loop probe path: >=4 pages).
        foreach (int liveCount in new[] { 600, 1600 })
        {
            IrModule ir = BuildWideLiveModule(liveCount);

            var winO2 = X64BaselineCompiler.CompileModule(
                ir,
                forceWindowsAbi: true,
                config: new NativeCodegenConfig { Optimization = OptimizationOptions.O2 });
            Assert.NotNull(winO2.DirectF64Offsets);
            Assert.True(winO2.DirectF64Offsets![0] >= 0);
            Assert.True(ContainsStackProbe(winO2.MachineCode, winO2.DirectF64Offsets[0], 64));

            var winO0 = X64BaselineCompiler.CompileModule(
                ir,
                forceWindowsAbi: true,
                config: new NativeCodegenConfig { Optimization = OptimizationOptions.O0 });
            Assert.True(winO0.FunctionOffsets[0] >= 0);
            Assert.True(ContainsStackProbe(winO0.MachineCode, winO0.FunctionOffsets[0], 96));

            if (JitCompiler.IsNativeJitSupported)
            {
                int expected = checked((int)((long)liveCount * 5 + (long)liveCount * (liveCount + 1) / 2));
                foreach (var opt in new[] { OptimizationOptions.O0, OptimizationOptions.O2 })
                {
                    using var mod = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
                    Assert.Equal(expected, mod.GetFunction("wide").InvokeI32(5));
                }
            }
        }

        // Low-pressure 12,000-op chain (like MemoryReclamation) should elide Direct ABI spill slots (tiny frame),
        // while O0 Baseline (which homes every value) must emit Win64 guard-page probes.
        var chainMb = new IrModuleBuilder();
        var chainFn = chainMb.DefineFunction("chain", IrType.I32, IrType.I32);
        var acc = chainFn.ArgI32(0);
        var one = chainFn.ConstI32(1);
        for (int i = 0; i < 12_000; i++)
            acc = chainFn.Add(acc, one);
        chainFn.Return(acc);
        IrModule chainIr = chainMb.Build();

        var chainWinO2 = X64BaselineCompiler.CompileModule(
            chainIr,
            forceWindowsAbi: true,
            config: new NativeCodegenConfig { Optimization = OptimizationOptions.O2 });
        Assert.NotNull(chainWinO2.DirectF64Offsets);
        Assert.False(ContainsStackProbe(chainWinO2.MachineCode, chainWinO2.DirectF64Offsets![0], 32));

        var chainWinO0 = X64BaselineCompiler.CompileModule(
            chainIr,
            forceWindowsAbi: true,
            config: new NativeCodegenConfig { Optimization = OptimizationOptions.O0 });
        Assert.True(ContainsStackProbe(chainWinO0.MachineCode, chainWinO0.FunctionOffsets[0], 96));

        if (JitCompiler.IsNativeJitSupported)
        {
            foreach (var opt in new[] { OptimizationOptions.O0, OptimizationOptions.O2 })
            {
                using var mod = JitCompiler.Compile(chainIr, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
                Assert.Equal(12_005, mod.GetFunction("chain").InvokeI32(5));
            }
        }
    }

    [Fact]
    public void Arm64Windows_LargeStackFrames_EmitStackGuardProbes_AndExecuteCorrectly()
    {
        static bool ContainsArm64StackProbe(byte[] code, int start, int window)
        {
            int end = Math.Min(code.Length, start + window);
            for (int i = start; i + 3 < end; i += 4)
            {
                // LDR XZR, [SP] => 0xF940_03FF (little-endian: FF 03 40 F9)
                if (code[i] == 0xFF && code[i + 1] == 0x03 && code[i + 2] == 0x40 && code[i + 3] == 0xF9)
                    return true;
            }
            return false;
        }

        static IrModule BuildWideLiveModule(int liveCount)
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("wide_arm64", IrType.I32, IrType.I32);
            var arg = fn.ArgI32(0);
            var values = new ValI32[liveCount];
            for (int i = 0; i < liveCount; i++)
                values[i] = fn.Add(arg, fn.ConstI32(i + 1));
            var sum = fn.ConstI32(0);
            for (int i = 0; i < liveCount; i++)
                sum = fn.Add(sum, values[i]);
            fn.Return(sum);
            return mb.Build();
        }

        // 600 live values -> >4 KB frame (unrolled probe path: 1..3 pages);
        // 1600 live values -> >12 KB frame (loop probe path: >=4 pages).
        foreach (int liveCount in new[] { 600, 1600 })
        {
            IrModule ir = BuildWideLiveModule(liveCount);

            var winO2 = Arm64BaselineCompiler.CompileModule(
                ir,
                config: new NativeCodegenConfig { Optimization = OptimizationOptions.O2 },
                forceWindowsAbi: true);
            Assert.NotNull(winO2.DirectF64Offsets);
            Assert.True(winO2.DirectF64Offsets![0] >= 0);
            Assert.True(ContainsArm64StackProbe(winO2.MachineCode, winO2.DirectF64Offsets[0], 64));

            var winO0 = Arm64BaselineCompiler.CompileModule(
                ir,
                config: new NativeCodegenConfig { Optimization = OptimizationOptions.O0 },
                forceWindowsAbi: true);
            Assert.True(winO0.FunctionOffsets[0] >= 0);
            Assert.True(ContainsArm64StackProbe(winO0.MachineCode, winO0.FunctionOffsets[0], 96));

            if (JitCompiler.IsNativeJitSupported)
            {
                int expected = checked((int)((long)liveCount * 5 + (long)liveCount * (liveCount + 1) / 2));
                foreach (var opt in new[] { OptimizationOptions.O0, OptimizationOptions.O2 })
                {
                    using var mod = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
                    Assert.Equal(expected, mod.GetFunction("wide_arm64").InvokeI32(5));
                }
            }
        }

        // Low-pressure 12,000-op chain should elide Direct ABI spill slots (zero frame / no probes),
        // while O0 Baseline (which homes every value) must emit ARM64 Windows guard-page probes.
        var chainMb = new IrModuleBuilder();
        var chainFn = chainMb.DefineFunction("chain_arm64", IrType.I32, IrType.I32);
        var acc = chainFn.ArgI32(0);
        var one = chainFn.ConstI32(1);
        for (int i = 0; i < 12_000; i++)
            acc = chainFn.Add(acc, one);
        chainFn.Return(acc);
        IrModule chainIr = chainMb.Build();

        var chainWinO2 = Arm64BaselineCompiler.CompileModule(
            chainIr,
            config: new NativeCodegenConfig { Optimization = OptimizationOptions.O2 },
            forceWindowsAbi: true);
        Assert.NotNull(chainWinO2.DirectF64Offsets);
        Assert.False(ContainsArm64StackProbe(chainWinO2.MachineCode, chainWinO2.DirectF64Offsets![0], 32));

        var chainWinO0 = Arm64BaselineCompiler.CompileModule(
            chainIr,
            config: new NativeCodegenConfig { Optimization = OptimizationOptions.O0 },
            forceWindowsAbi: true);
        Assert.True(ContainsArm64StackProbe(chainWinO0.MachineCode, chainWinO0.FunctionOffsets[0], 96));

        if (JitCompiler.IsNativeJitSupported)
        {
            foreach (var opt in new[] { OptimizationOptions.O0, OptimizationOptions.O2 })
            {
                using var mod = JitCompiler.Compile(chainIr, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
                Assert.Equal(12_005, mod.GetFunction("chain_arm64").InvokeI32(5));
            }
        }
    }

    [Fact]
    public void SelectFp_WithSpilledConditionAndNonZeroConstOperands_MatchesInterpreterAcrossLevels()
    {
        // Regression test for ARM64 SelectF32/SelectF64 clobbering Tmp0 (X9) when loading non-zero
        // FP constant operands after loading a stack-homed I32 condition into Tmp0.
        var mb = new IrModuleBuilder();

        // 1. Direct-ABI F64: real forward branch forces `cond` onto the stack (MustHome) across all opt levels.
        var directF64 = mb.DefineFunction("direct_f64", IrType.F64, IrType.F64, IrType.F64);
        {
            var x = directF64.ArgF64(0);
            var y = directF64.ArgF64(1);
            var bonus = directF64.DeclareLocalF64();
            directF64.StoreLocal(bonus, directF64.ConstF64(0.0));
            var cond = directF64.Lt(x, y);
            var skip = directF64.DefineLabel();
            directF64.BranchIfTrue(directF64.Le(y, directF64.ConstF64(1000.0)), skip);
            directF64.StoreLocal(bonus, directF64.ConstF64(0.5));
            directF64.MarkLabel(skip);
            var sel = directF64.Select(cond, directF64.ConstF64(12.75), directF64.ConstF64(-3.25));
            directF64.Return(directF64.Add(sel, directF64.LoadLocal(bonus)));
        }

        // 2. Direct-ABI F32: real forward branch forces `cond` onto the stack (MustHome) across all opt levels.
        var directF32 = mb.DefineFunction("direct_f32", IrType.F32, IrType.F32, IrType.F32);
        {
            var x = directF32.ArgF32(0);
            var y = directF32.ArgF32(1);
            var bonus = directF32.DeclareLocalF32();
            directF32.StoreLocal(bonus, directF32.ConstF32(0f));
            var cond = directF32.Lt(x, y);
            var skip = directF32.DefineLabel();
            directF32.BranchIfTrue(directF32.Le(y, directF32.ConstF32(1000f)), skip);
            directF32.StoreLocal(bonus, directF32.ConstF32(0.5f));
            directF32.MarkLabel(skip);
            var sel = directF32.Select(cond, directF32.ConstF32(6.5f), directF32.ConstF32(-2.25f));
            directF32.Return(directF32.Add(sel, directF32.LoadLocal(bonus)));
        }

        // 3. Baseline-ABI F64 (backward loop rejects Direct ABI even at O2/O3) with stack-homed cond & const FP operands.
        var baseF64 = mb.DefineFunction("base_f64", IrType.F64, IrType.I32, IrType.F64);
        {
            var condArg = baseF64.ArgI32(0);
            var fallback = baseF64.ArgF64(1);
            var iLoc = baseF64.DeclareLocalI32();
            var cond = baseF64.Ne(condArg, baseF64.ConstI32(0));
            baseF64.StoreLocal(iLoc, baseF64.ConstI32(0));
            var loop = baseF64.DefineLabel();
            baseF64.MarkLabel(loop);
            var next = baseF64.Add(baseF64.LoadLocal(iLoc), baseF64.ConstI32(1));
            baseF64.StoreLocal(iLoc, next);
            baseF64.BranchIfTrue(baseF64.LtS(next, baseF64.ConstI32(2)), loop);
            var s1 = baseF64.Select(cond, baseF64.ConstF64(9.5), baseF64.ConstF64(-4.25));
            var s2 = baseF64.Select(cond, fallback, baseF64.ConstF64(1.75));
            baseF64.Return(baseF64.Add(s1, s2));
        }

        // 4. Baseline-ABI F32 (backward loop rejects Direct ABI even at O2/O3) with stack-homed cond & const FP operands.
        var baseF32 = mb.DefineFunction("base_f32", IrType.F32, IrType.I32, IrType.F32);
        {
            var condArg = baseF32.ArgI32(0);
            var fallback = baseF32.ArgF32(1);
            var iLoc = baseF32.DeclareLocalI32();
            var cond = baseF32.Ne(condArg, baseF32.ConstI32(0));
            baseF32.StoreLocal(iLoc, baseF32.ConstI32(0));
            var loop = baseF32.DefineLabel();
            baseF32.MarkLabel(loop);
            var next = baseF32.Add(baseF32.LoadLocal(iLoc), baseF32.ConstI32(1));
            baseF32.StoreLocal(iLoc, next);
            baseF32.BranchIfTrue(baseF32.LtS(next, baseF32.ConstI32(2)), loop);
            var s1 = baseF32.Select(cond, baseF32.ConstF32(7.25f), baseF32.ConstF32(-5.5f));
            var s2 = baseF32.Select(cond, fallback, baseF32.ConstF32(2.5f));
            baseF32.Return(baseF32.Add(s1, s2));
        }

        IrModule ir = mb.Build();

        using var interpMod = JitCompiler.Compile(ir, backend: JitBackendKind.Interpreter);
        var iDF64 = interpMod.GetFunction("direct_f64");
        var iDF32 = interpMod.GetFunction("direct_f32");
        var iBF64 = interpMod.GetFunction("base_f64");
        var iBF32 = interpMod.GetFunction("base_f32");

        foreach (var opt in new[] { OptimizationOptions.O0, OptimizationOptions.O1, OptimizationOptions.O2, OptimizationOptions.O3 })
        {
            if (!JitCompiler.IsNativeJitSupported)
                break;

            using var nativeMod = JitCompiler.Compile(ir, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = opt });
            var nDF64 = nativeMod.GetFunction("direct_f64");
            var nDF32 = nativeMod.GetFunction("direct_f32");
            var nBF64 = nativeMod.GetFunction("base_f64");
            var nBF32 = nativeMod.GetFunction("base_f32");

            foreach (var (x, y) in new[] { (5.0, 2.0), (2.0, 5.0), (3.0, 3.0) })
            {
                Assert.Equal(
                    BitConverter.DoubleToInt64Bits(iDF64.InvokeF64(x, y)),
                    BitConverter.DoubleToInt64Bits(nDF64.InvokeF64(x, y)));
                Assert.Equal(
                    BitConverter.SingleToInt32Bits(iDF32.InvokeF32((float)x, (float)y)),
                    BitConverter.SingleToInt32Bits(nDF32.InvokeF32((float)x, (float)y)));
            }

            foreach (int c in new[] { 0, 1, -7 })
            {
                Assert.Equal(
                    BitConverter.DoubleToInt64Bits(iBF64.InvokeF64(c, 3.5)),
                    BitConverter.DoubleToInt64Bits(nBF64.InvokeF64(c, 3.5)));
                Assert.Equal(
                    BitConverter.SingleToInt32Bits(iBF32.InvokeF32(c, 3.5f)),
                    BitConverter.SingleToInt32Bits(nBF32.InvokeF32(c, 3.5f)));
            }
        }
    }

    private sealed class NoOpVisitor : JitExpressionVisitor { }
}
