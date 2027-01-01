using System.Buffers.Binary;
using MicroJit.Backends.X64;
using MicroJit.Ir;
using MicroJit.Runtime;
using Xunit;

namespace MicroJit.Tests;

public sealed class VerifierAndCrossArchTests
{
    [Fact]
    public void Verifier_RejectsUnmarkedLabel()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("bad_label", IrType.I32);
        var l = fn.DefineLabel();
        fn.Jump(l);

        Assert.Throws<IrVerificationException>(() => mb.Build());
    }

    [Fact]
    public void Verifier_RejectsDuplicateLabel()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("dup_label", IrType.I32);
        var l = fn.DefineLabel();
        fn.MarkLabel(l);
        fn.MarkLabel(l);
        fn.Return(fn.ConstI32(0));

        Assert.Throws<IrVerificationException>(() => mb.Build());
    }

    [Fact]
    public void Verifier_RejectsMissingTerminator()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("no_ret", IrType.I32);
        fn.ConstI32(1);

        Assert.Throws<IrVerificationException>(() => mb.Build());
    }

    [Fact]
    public void Verifier_RejectsSmallBitmapData()
    {
        var mb = new IrModuleBuilder();
        var smallData = mb.AddConstData([1, 2, 3]); // < 16 bytes
        var fn = mb.DefineFunction("bad_bmp", IrType.I32);
        fn.Return(fn.FindCharBitmapU16(new BufferId(0), fn.ConstI32(0), smallData));

        Assert.Throws<IrVerificationException>(() => mb.Build());
    }

    [Fact]
    public void Builder_RejectsCrossFunctionValueHandles()
    {
        var mb = new IrModuleBuilder();
        var f1 = mb.DefineFunction("f1", IrType.I32, IrType.I32);
        var f2 = mb.DefineFunction("f2", IrType.I32);
        var foreignArg = f1.ArgI32(0);

        Assert.Throws<InvalidOperationException>(() => f2.Add(foreignArg, f2.ConstI32(1)));
    }

    [Fact]
    public void Compiler_RejectsHelperSignatureMismatch()
    {
        var mb = new IrModuleBuilder();
        var h = mb.DeclareHelper(IrType.F64, IrType.F64);
        var fn = mb.DefineFunction("f", IrType.F64, IrType.F64);
        fn.Return(fn.CallHelperF64(h, fn.ArgF64(0).AsValue()));
        var mod = mb.Build();

        Assert.Throws<InvalidOperationException>(() => JitCompiler.Compile(mod, helpers: null));

        var wrongReg = new HostHelperRegistry();
        wrongReg.RegisterI32(x => x);
        Assert.Throws<InvalidOperationException>(() => JitCompiler.Compile(mod, wrongReg));
    }

    [Fact]
    public void IrDumper_ProducesReadableOutput()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("add1", IrType.I32, IrType.I32);
        fn.Return(fn.Add(fn.ArgI32(0), fn.ConstI32(1)));
        string dump = IrVerifier.Dump(mb.Build());

        Assert.Contains("fn add1(i32) -> i32", dump);
        Assert.Contains("AddI32", dump);
        Assert.Contains("Return", dump);
    }

    [Fact]
    public void Arm64Codegen_EmitsValidAlignedARMv8Instructions()
    {
        var mb = new IrModuleBuilder();
        var bmp = mb.AddAsciiBitmapRanges(('a', 'z'));
        var h = mb.DeclareHelper(IrType.I32, IrType.I32);

        var fn = mb.DefineFunction("arm_full", IrType.F64, IrType.F64, IrType.F64, IrType.I32);
        var locSum = fn.DeclareLocalF64();
        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locSum, fn.Add(fn.Sqrt(fn.ArgF64(0)), fn.Floor(fn.Ceil(fn.ArgF64(1)))));
        fn.StoreLocal(locIdx, fn.FindCharBitmapU16(new BufferId(0), fn.ArgI32(2), bmp));
        var hRes = fn.CallHelperI32(h, fn.LoadLocal(locIdx).AsValue());
        fn.Return(fn.Min(fn.LoadLocal(locSum), fn.ToF64(hRes)));

        var mod = mb.Build();
        byte[] arm64 = JitCompiler.EmitArm64MachineCode(mod);

        Assert.Equal(0, arm64.Length % 4);
        Assert.True(arm64.Length >= 128);

        bool hasRet = false, hasFsqrt = false, hasFrintm = false, hasFrintp = false, hasFadd = false, hasFcsel = false;
        for (int off = 0; off < arm64.Length; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(arm64.AsSpan(off, 4));
            if (insn == 0xD65F_03C0u) hasRet = true;
            if (insn == 0x1E61_C000u) hasFsqrt = true;
            if (insn == 0x1E65_4000u) hasFrintm = true;
            if (insn == 0x1E64_C000u) hasFrintp = true;
            if (insn == 0x1E61_2800u) hasFadd = true;
            if ((insn & 0xFFE0_0C00u) == 0x1E60_0C00u) hasFcsel = true;
        }

        Assert.True(hasRet, "Expected ARM64 RET");
        Assert.True(hasFsqrt, "Expected ARM64 FSQRT");
        Assert.True(hasFrintm, "Expected ARM64 FRINTM (Floor)");
        Assert.True(hasFrintp, "Expected ARM64 FRINTP (Ceil)");
        Assert.True(hasFadd, "Expected ARM64 FADD");
        Assert.True(hasFcsel, "Expected ARM64 FCSEL (Min)");
    }

    [Fact]
    public void X64Codegen_WindowsAbiAndNoSse41Fallback_EmitCleanly()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("win_nosse41", IrType.F64, IrType.F64, IrType.F64, IrType.F64, IrType.F64);
        var r = fn.Add(fn.Floor(fn.ArgF64(0)), fn.Ceil(fn.ArgF64(1)));
        r = fn.Add(r, fn.Mul(fn.ArgF64(2), fn.ArgF64(3)));
        fn.Return(r);
        var mod = mb.Build();

        var winImg = X64BaselineCompiler.CompileModule(mod, forceWindowsAbi: true, forceSse41: false);
        Assert.True(winImg.MachineCode.Length > 64);

        var sysvNoSse41 = X64BaselineCompiler.CompileModule(mod, forceWindowsAbi: false, forceSse41: false);
        Assert.True(sysvNoSse41.MachineCode.Length > 64);
    }

    [Fact]
    public void Verifier_RejectsInvalidWindowOffsetsAndReadOnlyWindowStore()
    {
        // Offset + width exceeds verified window byte length
        var mb1 = new IrModuleBuilder();
        var fn1 = mb1.DefineFunction("win_oob_static", IrType.I32);
        var w1 = fn1.CheckBufWindow(new BufferId(0), fn1.ConstI32(0), 10);
        fn1.Return(fn1.WindowLoadI32(w1, 8)); // [8..12) > 10!
        Assert.Throws<IrVerificationException>(() => mb1.Build());

        // Negative window offset
        var mb2 = new IrModuleBuilder();
        var fn2 = mb2.DefineFunction("win_neg_off", IrType.I32);
        var w2 = fn2.CheckBufWindow(new BufferId(0), fn2.ConstI32(0), 10);
        fn2.Return(fn2.WindowLoadU8(w2, -1));
        Assert.Throws<IrVerificationException>(() => mb2.Build());

        // Writing to a read-only window
        var mb3 = new IrModuleBuilder();
        var fn3 = mb3.DefineFunction("win_ro_store", IrType.I32);
        var w3 = fn3.CheckBufWindow(new BufferId(0), fn3.ConstI32(0), 10, writable: false);
        fn3.WindowStoreU8(w3, 0, fn3.ConstI32(42));
        fn3.Return(fn3.ConstI32(0));
        Assert.Throws<IrVerificationException>(() => mb3.Build());

        // IrType.Ptr cannot appear in function signatures
        Assert.Throws<ArgumentException>(() => new IrFunctionSignature(IrType.Ptr));
        Assert.Throws<ArgumentException>(() => new IrFunctionSignature(IrType.I32, IrType.Ptr));
    }

    [Fact]
    public void Verifier_RejectsNonDominatingWindowUseAcrossBranchMerge()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("win_bad_dom", IrType.I32, IrType.I32);
        var lblSkip = fn.DefineLabel();

        fn.BranchIfTrue(fn.ArgI32(0), lblSkip);
        var win = fn.CheckBufWindow(new BufferId(0), fn.ConstI32(0), 8);
        fn.MarkLabel(lblSkip);
        // Unsafe! When ArgI32(0) != 0, CheckBufWindow was bypassed, so win does NOT dominate this load.
        fn.Return(fn.WindowLoadI32(win, 0));

        Assert.Throws<IrVerificationException>(() => mb.Build());
    }

    [Fact]
    public void CrossArch_BufWindowAndAvx2Sse2ScanStubs_EmitCleanly()
    {
        // ARM64 with both small (<= 4095) and large (> 4095) window lengths & unaligned offsets
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("arm_win", IrType.I32, IrType.I32);
        var w = fn.CheckBufWindow(new BufferId(0), fn.ArgI32(0), 8192, writable: true);
        fn.WindowStoreU16(w, 3, fn.ConstI32(0x1234));     // unaligned offset
        fn.WindowStoreI32(w, 5000, fn.ConstI32(0x5678));  // > 4095 offset
        fn.Return(fn.Add(fn.WindowLoadU16(w, 3), fn.WindowLoadI32(w, 5000)));
        var mod = mb.Build();

        string dump = IrVerifier.Dump(mod);
        Assert.Contains("CheckBufWindow", dump);
        Assert.Contains("WindowLoadU16", dump);
        Assert.Contains("WindowStoreI32", dump);

        byte[] arm64 = JitCompiler.EmitArm64MachineCode(mod);
        Assert.Equal(0, arm64.Length % 4);
        Assert.True(arm64.Length >= 128);

        var winImg = X64BaselineCompiler.CompileModule(mod, forceWindowsAbi: true, forceSse41: true);
        Assert.True(winImg.MachineCode.Length > 64);

        // Verify all 4 combinations of X64ScanStubs (SysV/Win64 x AVX2/SSE2) compile & patch labels cleanly
        foreach (bool isWin in new[] { false, true })
        {
            foreach (bool useAvx2 in new[] { false, true })
            {
                var stubs = X64ScanStubs.Build(forceWindowsAbi: isWin, forceAvx2: useAvx2);
                try
                {
                    Assert.Equal(useAvx2, stubs.UsesAvx2);
                    Assert.True(stubs.CodeBlock.CodeLength > 256);
                    Assert.NotEqual(nint.Zero, stubs.FindCharBitmapU16);
                    Assert.NotEqual(nint.Zero, stubs.SkipCharBitmapU16);
                }
                finally
                {
                    stubs.CodeBlock.Dispose();
                }
            }
        }
    }

    [Fact]
    public void X64Codegen_WindowsAbi_SavesAndRestoresCalleeSavedRsiAndRdi()
    {
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("win64_callee_saved", IrType.I64, IrType.I64, IrType.I64);
        fn.CheckFuel(1);
        var l0 = fn.DeclareLocalI64(); var l1 = fn.DeclareLocalI64();
        var l2 = fn.DeclareLocalI64(); var l3 = fn.DeclareLocalI64();
        fn.StoreLocal(l0, fn.ArgI64(0)); fn.StoreLocal(l1, fn.ArgI64(1));
        fn.StoreLocal(l2, fn.Add(fn.ArgI64(0), fn.ConstI64(1)));
        fn.StoreLocal(l3, fn.Add(fn.ArgI64(1), fn.ConstI64(2)));
        var t0 = fn.Add(fn.LoadLocal(l0), fn.LoadLocal(l1));
        var t1 = fn.Add(fn.LoadLocal(l2), fn.LoadLocal(l3));
        fn.Return(fn.Add(t0, t1));
        var mod = mb.Build();

        byte[] win64 = JitCompiler.EmitX64MachineCode(mod, windowsAbi: true);
        byte[] sysv = JitCompiler.EmitX64MachineCode(mod, windowsAbi: false);

        static (bool PushRsi, bool PushRdi) ScanProloguePushes(byte[] code)
        {
            bool pushRsi = false, pushRdi = false;
            int limit = Math.Min(32, code.Length);
            for (int b = 4; b < limit; b++)
            {
                if (code[b] == 0x41 && b + 1 < limit) { b++; continue; } // Skip REX.B push r12..r15
                if (code[b] == 0x56) pushRsi = true;
                if (code[b] == 0x57) pushRdi = true;
                if (b + 2 < limit && code[b] == 0x48 && (code[b + 1] == 0x83 || code[b + 1] == 0x81) && code[b + 2] == 0xEC)
                    break;
            }
            return (pushRsi, pushRdi);
        }

        var winPushes = ScanProloguePushes(win64);
        Assert.True(winPushes.PushRsi, "Win64 prologue must push callee-saved RSI (0x56).");
        Assert.True(winPushes.PushRdi, "Win64 prologue must push callee-saved RDI (0x57).");

        // Verify Win64 epilogue pops RDI (0x5F) then RSI (0x5E) before R15..RBP + RET
        bool foundWinEpiloguePops = false;
        for (int b = 0; b + 6 < win64.Length; b++)
        {
            if (win64[b] == 0x5F && win64[b + 1] == 0x5E && win64[b + 2] == 0x41 && win64[b + 3] == 0x5F)
            {
                foundWinEpiloguePops = true;
                break;
            }
        }
        Assert.True(foundWinEpiloguePops, "Win64 epilogue must pop RDI (0x5F) and RSI (0x5E) before R15.");

        var sysvPushes = ScanProloguePushes(sysv);
        Assert.False(sysvPushes.PushRsi, "SysV prologue does not need to save caller-saved RSI.");
        Assert.False(sysvPushes.PushRdi, "SysV prologue does not need to save caller-saved RDI.");
    }

    [Fact]
    public void Verifier_RejectsNonDominatingScalarSsaAcrossBranchesAndLoops()
    {
        // 1) ValI32 defined inside If branch, returned after merge
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("bad_i32_dom", IrType.I32, IrType.I32);
            var x = fn.ArgI32(0);
            ValI32 leaked = default;
            fn.If(fn.GtS(x, fn.ConstI32(0)), () => leaked = fn.Add(x, fn.ConstI32(1)));
            fn.Return(leaked);
            Assert.Throws<IrVerificationException>(() => mb.Build());
        }

        // 2) ValI64 defined inside While body, returned after loop
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("bad_i64_dom", IrType.I64, IrType.I32);
            var n = fn.ArgI32(0);
            var i = fn.DeclareLocalI32();
            ValI64 leaked = default;
            fn.While(() => fn.LtS(fn.LoadLocal(i), n), () =>
            {
                leaked = fn.Add(fn.ToI64(fn.LoadLocal(i)), fn.ConstI64(7));
                fn.StoreLocal(i, fn.Add(fn.LoadLocal(i), fn.ConstI32(1)));
            });
            fn.Return(leaked);
            Assert.Throws<IrVerificationException>(() => mb.Build());
        }

        // 3) ValF64 defined inside Switch case 0, used after merge
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("bad_f64_dom", IrType.F64, IrType.I32);
            var x = fn.ArgI32(0);
            var c0 = fn.DefineLabel();
            var c1 = fn.DefineLabel();
            var join = fn.DefineLabel();
            fn.Switch(x, c1, c0);
            fn.MarkLabel(c0);
            var leaked = fn.Add(fn.ToF64(x), fn.ConstF64(2.5));
            fn.Jump(join);
            fn.MarkLabel(c1);
            fn.Jump(join);
            fn.MarkLabel(join);
            fn.Return(leaked);
            Assert.Throws<IrVerificationException>(() => mb.Build());
        }
    }

    [Fact]
    public void Verifier_RejectsWindowOffsetInt64OverflowAndOversizedCheckFuel()
    {
        // WindowLoadI64 with constOffset = long.MaxValue - 2 would overflow signed long addition constOffset + 8!
        var winFn = new IrFunction(
            id: 0,
            name: "win_i64_overflow",
            signature: new IrFunctionSignature(IrType.I64),
            locals: [],
            instructions:
            [
                new IrInstruction { Op = IrOp.ConstI32, ResultType = IrType.I32, Dest = 0, Imm = 0 },
                new IrInstruction { Op = IrOp.CheckBufWindow, ResultType = IrType.Ptr, Dest = 1, Src0 = 0, Src1 = 0, Aux = 0, Imm = 16 },
                new IrInstruction { Op = IrOp.WindowLoadI64, ResultType = IrType.I64, Dest = 2, Src0 = 1, Imm = long.MaxValue - 2 },
                new IrInstruction { Op = IrOp.Return, ResultType = IrType.Void, Dest = -1, Src0 = 2 },
            ],
            valueTypes: [IrType.I32, IrType.Ptr, IrType.I64],
            labelCount: 0,
            switchTables: [],
            callArgs: []);
        var winMod = new IrModule([winFn], [], []);
        Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(winMod));

        // CheckFuel with cost > int.MaxValue would truncate (and potentially become negative!) in x64 SubMem64Imm
        var fuelFn = new IrFunction(
            id: 0,
            name: "fuel_overflow",
            signature: new IrFunctionSignature(IrType.I32),
            locals: [],
            instructions:
            [
                new IrInstruction { Op = IrOp.CheckFuel, ResultType = IrType.Void, Dest = -1, Imm = (long)int.MaxValue + 1 },
                new IrInstruction { Op = IrOp.ConstI32, ResultType = IrType.I32, Dest = 0, Imm = 1 },
                new IrInstruction { Op = IrOp.Return, ResultType = IrType.Void, Dest = -1, Src0 = 0 },
            ],
            valueTypes: [IrType.I32],
            labelCount: 0,
            switchTables: [],
            callArgs: []);
        var fuelMod = new IrModule([fuelFn], [], []);
        Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(fuelMod));
    }

    [Fact]
    public void Verifier_MalformedLaterBranchOrSwitch_ThrowsIrVerificationExceptionNotIndexOutOfRange()
    {
        // Triggers DoesDefDominate at instruction #4 while instruction #5 has an out-of-range SwitchTable index!
        var badSwitchFn = new IrFunction(
            id: 0,
            name: "bad_later_switch",
            signature: new IrFunctionSignature(IrType.I32, IrType.I32),
            locals: [],
            instructions:
            [
                new IrInstruction { Op = IrOp.Arg, ResultType = IrType.I32, Dest = 0, Src0 = 0 },
                new IrInstruction { Op = IrOp.BranchIfTrue, ResultType = IrType.Void, Dest = -1, Src0 = 0, Src1 = 0 },
                new IrInstruction { Op = IrOp.ConstI32, ResultType = IrType.I32, Dest = 1, Imm = 42 },
                new IrInstruction { Op = IrOp.Label, ResultType = IrType.Void, Dest = -1, Src0 = 0 },
                new IrInstruction { Op = IrOp.Return, ResultType = IrType.Void, Dest = -1, Src0 = 1 },
                new IrInstruction { Op = IrOp.Switch, ResultType = IrType.Void, Dest = -1, Src0 = 0, Aux = 99 },
            ],
            valueTypes: [IrType.I32, IrType.I32],
            labelCount: 1,
            switchTables: [],
            callArgs: []);
        var mod = new IrModule([badSwitchFn], [], []);

        // Must throw IrVerificationException (from Pass 1b), never IndexOutOfRangeException!
        Assert.Throws<IrVerificationException>(() => IrVerifier.Verify(mod));
    }

    [Fact]
    public void CrossArch_LargeBufferDataAndFuncIds_EmitCleanlyAndAssemblerValidatesOffsets()
    {
        var mb = new IrModuleBuilder();
        DataId lastData = default;
        for (int d = 0; d < 1030; d++)
            lastData = mb.AddConstData([1, 2, 3, 4, 5, 6, 7, 8]);

        var fn = mb.DefineFunction("large_ids", IrType.I32, IrType.I32);
        var a = fn.BufLen(new BufferId(1050));              // > ARM64 Ldr32 imm12*4 (16380)
        var b = fn.BufLoadI32(new BufferId(200_000_000), fn.ArgI32(0)); // > Int32.MaxValue when * 16!
        var c = fn.DataLoadU8(lastData, fn.ConstI32(0));    // > ARM64 LdrSw imm12*4 (16380)
        fn.Return(fn.Add(fn.Add(a, b), c));
        var mod = mb.Build();

        byte[] sysv = JitCompiler.EmitX64MachineCode(mod, windowsAbi: false);
        byte[] win64 = JitCompiler.EmitX64MachineCode(mod, windowsAbi: true);
        byte[] arm64 = JitCompiler.EmitArm64MachineCode(mod);

        Assert.True(sysv.Length > 64);
        Assert.True(win64.Length > 64);
        Assert.True(arm64.Length > 64 && arm64.Length % 4 == 0);

        // Ensure Arm64Assembler throws loudly rather than silently truncating out-of-range offsets
        var asm = new MicroJit.Backends.Arm64.Arm64Assembler();
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.Ldr32(MicroJit.Backends.Arm64.Arm64Reg.X0, MicroJit.Backends.Arm64.Arm64Reg.X1, 16384));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.Ldr64(MicroJit.Backends.Arm64.Arm64Reg.X0, MicroJit.Backends.Arm64.Arm64Reg.X1, 32768));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.AddImm64(MicroJit.Backends.Arm64.Arm64Reg.X0, MicroJit.Backends.Arm64.Arm64Reg.X1, 4096));
    }

    [Fact]
    public void Arm64Codegen_LargeStackFrameAndCheckBufWindowSpill_EmitsValidExtendedSpArithmetic()
    {
        // > 32 KB frame (4200 * 8 = 33,600 bytes) + hoisted CheckBufWindow spilled across a label above SP+32760!
        var mb = new IrModuleBuilder();
        var fn = mb.DefineFunction("arm64_huge_frame_win", IrType.I64, IrType.I32);
        var locs = new LocalI64[4200];
        for (int i = 0; i < locs.Length; i++)
            locs[i] = fn.DeclareLocalI64();

        var win = fn.CheckBufWindow(new BufferId(0), fn.ArgI32(0), 16);
        var lbl = fn.DefineLabel();
        fn.Jump(lbl);
        fn.MarkLabel(lbl);
        fn.StoreLocal(locs[^1], fn.WindowLoadI64(win, 0));
        fn.Return(fn.LoadLocal(locs[^1]));

        IrModule ir = mb.Build();

        // Non-Windows ARM64 emits single extended-register SUB SP, SP, X9, UXTX #0 for >4095 byte frames.
        byte[] arm64Posix = MicroJit.Backends.Arm64.Arm64BaselineCompiler.CompileModule(ir, forceWindowsAbi: false).MachineCode;
        Assert.Equal(0, arm64Posix.Length % 4);

        bool hasSubSpExt = false;  // SUB SP, SP, X9, UXTX #0  = 0xCB29_63FF
        bool hasAddSpExt = false;  // ADD X14, SP, X14, UXTX #0 = 0x8B2E_63EE
        bool hasBogusSubXzr = false;
        bool hasBogusAddXzr = false;

        for (int off = 0; off < arm64Posix.Length; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(arm64Posix.AsSpan(off, 4));
            if (insn == 0xCB29_63FFu) hasSubSpExt = true;
            if (insn == 0x8B2E_63EEu) hasAddSpExt = true;
            if (insn == 0xCB09_03FFu) hasBogusSubXzr = true;
            if (insn == 0x8B0E_03EEu) hasBogusAddXzr = true;
        }

        Assert.True(hasSubSpExt, "Expected extended-register SUB SP, SP, X9 for >4095 byte non-Windows frame.");
        Assert.True(hasAddSpExt, "Expected extended-register ADD X14, SP, X14 for >32KB stack slot addressing.");
        Assert.False(hasBogusSubXzr, "Must never emit shifted-register SUB XZR, XZR, X9 for SP adjustment.");
        Assert.False(hasBogusAddXzr, "Must never emit shifted-register ADD X14, XZR, X14 for SP slot addressing.");

        // Windows ARM64 emits 4 KB stack guard-page probes (SUB SP, SP, #1, LSL #12 + LDR XZR, [SP]) and extended SP slot addressing.
        byte[] arm64Win = MicroJit.Backends.Arm64.Arm64BaselineCompiler.CompileModule(ir, forceWindowsAbi: true).MachineCode;
        Assert.Equal(0, arm64Win.Length % 4);

        bool winHasSubSp4096 = false; // SUB SP, SP, #1, LSL #12 = 0xD140_07FF
        bool winHasStackProbe = false; // LDR XZR, [SP]          = 0xF940_03FF
        bool winHasAddSpExt = false;
        bool winHasBogusSubXzr = false;
        bool winHasBogusAddXzr = false;

        for (int off = 0; off < arm64Win.Length; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(arm64Win.AsSpan(off, 4));
            if (insn == 0xD140_07FFu) winHasSubSp4096 = true;
            if (insn == 0xF940_03FFu) winHasStackProbe = true;
            if (insn == 0x8B2E_63EEu) winHasAddSpExt = true;
            if (insn == 0xCB09_03FFu) winHasBogusSubXzr = true;
            if (insn == 0x8B0E_03EEu) winHasBogusAddXzr = true;
        }

        Assert.True(winHasSubSp4096, "Expected SUB SP, SP, #4096 in Windows ARM64 stack probe loop.");
        Assert.True(winHasStackProbe, "Expected LDR XZR, [SP] in Windows ARM64 stack probe loop.");
        Assert.True(winHasAddSpExt, "Expected extended-register ADD X14, SP, X14 for >32KB stack slot addressing.");
        Assert.False(winHasBogusSubXzr, "Must never emit shifted-register SUB XZR, XZR, X9 for SP adjustment.");
        Assert.False(winHasBogusAddXzr, "Must never emit shifted-register ADD X14, XZR, X14 for SP slot addressing.");

        byte[] arm64Host = JitCompiler.EmitArm64MachineCode(ir);
        Assert.Equal(0, arm64Host.Length % 4);
    }

    [Fact]
    public void Arm64Codegen_AllOpcodesSpillsAndLargeOffsets_EmitCleanly()
    {
        var mb = new IrModuleBuilder();
        var data = mb.AddConstData([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        var hId = mb.DeclareHelper(IrType.F64, IrType.F64, IrType.I64, IrType.I32);
        var callee = mb.DeclareFunction("arm_callee", IrType.F64, IrType.I32, IrType.I64, IrType.F64, IrType.I32);
        {
            var cf = mb.GetBuilder(callee);
            cf.Return(cf.Add(cf.ToF64(cf.Add(cf.ArgI32(0), cf.ArgI32(3))), cf.Add(cf.ToF64(cf.ArgI64(1)), cf.ArgF64(2))));
        }

        var fn = mb.DefineFunction("arm_all_ops", IrType.I64, IrType.I32, IrType.I64, IrType.F64, IrType.I32);
        var buf = new BufferId(0);

        // Declare enough locals to trigger both pinned and stack-backed GPR & FP locals + spill pressure
        var lI32 = new LocalI32[8];
        var lI64 = new LocalI64[8];
        var lF64 = new LocalF64[6];
        for (int i = 0; i < lI32.Length; i++) lI32[i] = fn.DeclareLocalI32();
        for (int i = 0; i < lI64.Length; i++) lI64[i] = fn.DeclareLocalI64();
        for (int i = 0; i < lF64.Length; i++) lF64[i] = fn.DeclareLocalF64();

        var a = fn.ArgI32(0);
        var b = fn.ArgI64(1);
        var f = fn.ArgF64(2);
        var c = fn.ArgI32(3);

        // All I32 arithmetic, bitwise, shifts, comparisons, conversions
        var i32 = fn.Add(a, c);
        i32 = fn.Sub(i32, fn.ConstI32(3));
        i32 = fn.Mul(i32, fn.ConstI32(5));
        i32 = fn.DivS(i32, fn.ConstI32(2));
        i32 = fn.RemS(i32, fn.ConstI32(7));
        i32 = fn.And(i32, fn.ConstI32(0xFF));
        i32 = fn.Or(i32, fn.ConstI32(0x10));
        i32 = fn.Xor(i32, fn.ConstI32(0x0F));
        i32 = fn.Shl(i32, fn.ConstI32(1));
        i32 = fn.ShrS(i32, fn.ConstI32(1));
        i32 = fn.ShrU(i32, fn.ConstI32(1));
        i32 = fn.Neg(i32);
        i32 = fn.Add(i32, fn.Eq(a, c));
        i32 = fn.Add(i32, fn.Ne(a, c));
        i32 = fn.Add(i32, fn.LtS(a, c));
        i32 = fn.Add(i32, fn.LeS(a, c));
        i32 = fn.Add(i32, fn.GtS(a, c));
        i32 = fn.Add(i32, fn.GeS(a, c));
        i32 = fn.Add(i32, fn.LtU(a, c));
        i32 = fn.Add(i32, fn.GtU(a, c));
        fn.StoreLocal(lI32[7], i32);

        // All I64 arithmetic, bitwise, shifts, comparisons, conversions
        var i64 = fn.Add(b, fn.ToI64(i32));
        i64 = fn.Add(i64, fn.ToI64Unsigned(i32));
        i64 = fn.Sub(i64, fn.ConstI64(10));
        i64 = fn.Mul(i64, fn.ConstI64(3));
        i64 = fn.DivS(i64, fn.ConstI64(2));
        i64 = fn.RemS(i64, fn.ConstI64(5));
        i64 = fn.And(i64, fn.ConstI64(0xFFFF));
        i64 = fn.Or(i64, fn.ConstI64(1));
        i64 = fn.Xor(i64, fn.ConstI64(2));
        i64 = fn.Shl(i64, fn.ConstI64(1));
        i64 = fn.ShrS(i64, fn.ConstI64(1));
        i64 = fn.ShrU(i64, fn.ConstI64(1));
        i64 = fn.Neg(i64);
        i64 = fn.Add(i64, fn.ToI64(fn.Eq(b, i64)));
        i64 = fn.Add(i64, fn.ToI64(fn.Ne(b, i64)));
        i64 = fn.Add(i64, fn.ToI64(fn.LtS(b, i64)));
        i64 = fn.Add(i64, fn.ToI64(fn.LeS(b, i64)));
        i64 = fn.Add(i64, fn.ToI64(fn.GtS(b, i64)));
        i64 = fn.Add(i64, fn.ToI64(fn.GeS(b, i64)));
        fn.StoreLocal(lI64[7], i64);

        // All F64 ops & comparisons & conversions
        var f2 = fn.Add(f, fn.ConstF64(1.5));
        f2 = fn.Sub(f2, fn.ConstF64(0.5));
        f2 = fn.Mul(f2, fn.ConstF64(2.0));
        f2 = fn.Div(f2, fn.ConstF64(3.0));
        f2 = fn.Neg(fn.Abs(fn.Sqrt(fn.Max(fn.Min(f2, fn.ConstF64(10.0)), fn.ConstF64(1.0)))));
        f2 = fn.BitCastToF64(fn.BitCastToI64(f2));
        var fc = fn.Add(fn.Eq(f, f2), fn.Add(fn.Ne(f, f2), fn.Add(fn.Lt(f, f2), fn.Add(fn.Le(f, f2), fn.Add(fn.Gt(f, f2), fn.Ge(f, f2))))));
        fn.StoreLocal(lF64[5], f2);
        var fromF = fn.Add(fn.ToI64(fn.ToI32(f2)), fn.ToI64(f2));

        // Buffers, Windows (all 5 widths), Data, Scan intrinsics
        var bLen = fn.BufLen(buf);
        fn.BufStoreU8(buf, fn.ConstI32(0), fc);
        fn.BufStoreU16(buf, fn.ConstI32(2), fc);
        fn.BufStoreI32(buf, fn.ConstI32(4), fc);
        fn.BufStoreI64(buf, fn.ConstI32(8), fromF);
        fn.BufStoreF64(buf, fn.ConstI32(16), f2);
        var bRead = fn.Add(fn.BufLoadU8(buf, fn.ConstI32(0)),
            fn.Add(fn.BufLoadU16(buf, fn.ConstI32(2)),
            fn.Add(fn.BufLoadI32(buf, fn.ConstI32(4)),
            fn.Add(fn.ToI32(fn.BufLoadI64(buf, fn.ConstI32(8))), fn.ToI32(fn.BufLoadF64(buf, fn.ConstI32(16)))))));

        var w = fn.CheckBufWindow(buf, fn.ConstI32(0), 64, writable: true);
        fn.WindowStoreU8(w, 0, bRead);
        fn.WindowStoreU16(w, 2, bRead);
        fn.WindowStoreI32(w, 4, bRead);
        fn.WindowStoreI64(w, 8, fromF);
        fn.WindowStoreF64(w, 16, f2);
        var wRead = fn.Add(fn.WindowLoadU8(w, 0),
            fn.Add(fn.WindowLoadU16(w, 2),
            fn.Add(fn.WindowLoadI32(w, 4),
            fn.Add(fn.ToI32(fn.WindowLoadI64(w, 8)), fn.ToI32(fn.WindowLoadF64(w, 16))))));

        var dRead = fn.Add(fn.DataLen(data),
            fn.Add(fn.DataLoadU8(data, fn.ConstI32(0)),
            fn.Add(fn.DataLoadU16(data, fn.ConstI32(2)), fn.ToI32(fn.DataLoadI64(data, fn.ConstI32(8))))));

        var scans = fn.Add(fn.MatchBytes(buf, fn.ConstI32(0), data, fn.ConstI32(0), fn.ConstI32(4)),
            fn.Add(fn.FindCharU16(buf, fn.ConstI32(0), fn.ConstI32('a')),
            fn.Add(fn.FindByteU8(buf, fn.ConstI32(0), fn.ConstI32(65)),
            fn.Add(fn.FindCharRangeU16(buf, fn.ConstI32(0), fn.ConstI32('a'), fn.ConstI32('z')),
            fn.Add(fn.SkipCharRangeU16(buf, fn.ConstI32(0), fn.ConstI32('0'), fn.ConstI32('9')),
            fn.Add(fn.FindCharBitmapU16(buf, fn.ConstI32(0), data), fn.SkipCharBitmapU16(buf, fn.ConstI32(0), data)))))));

        // Switch, CheckFuel, CallLocal, CallHelper, Trap
        fn.CheckFuel(1);
        var l0 = fn.DefineLabel();
        var l1 = fn.DefineLabel();
        var lDef = fn.DefineLabel();
        fn.Switch(bLen, lDef, l0, l1);
        fn.MarkLabel(l0); fn.Trap(TrapKind.ExplicitTrap);
        fn.MarkLabel(l1); fn.Jump(lDef);
        fn.MarkLabel(lDef);

        var cRes = fn.CallLocalF64(callee, wRead.AsValue(), fromF.AsValue(), fn.LoadLocal(lF64[5]).AsValue(), dRead.AsValue());
        var hRes = fn.CallHelperF64(hId, cRes.AsValue(), fn.LoadLocal(lI64[7]).AsValue(), scans.AsValue());
        fn.Return(fn.Add(fn.ToI64(hRes), fn.ToI64(fn.LoadLocal(lI32[7]))));

        byte[] arm64 = JitCompiler.EmitArm64MachineCode(mb.Build());
        Assert.True(arm64.Length > 512 && arm64.Length % 4 == 0);
    }

    [Fact]
    public void Arm64Assembler_RangeValidation_AndIrTypesToString_Covered()
    {
        var asm = new MicroJit.Backends.Arm64.Arm64Assembler();
        var r0 = MicroJit.Backends.Arm64.Arm64Reg.X0;
        var r1 = MicroJit.Backends.Arm64.Arm64Reg.X1;

        // Pair offset bounds & alignment
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.Stp(r0, r1, r0, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.Stp(r0, r1, r0, -520));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.Stp(r0, r1, r0, 4));
        // Memory scaled offset alignment & negative checks
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.Ldr64(r0, r1, -8));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.Ldr64(r0, r1, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.LdrU16(r0, r1, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.LdrU8(r0, r1, 4096));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.AddImm32(r0, r1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => asm.CmpImm(true, r0, 5000));
        // Unbound label throws
        int lbl = asm.CreateLabel();
        asm.B(lbl);
        Assert.Throws<InvalidOperationException>(() => asm.PatchAllLabels());

        // IrTypes handle ToString() formatting
        Assert.Equal("v1:i32", new ValI32(1, 0).ToString());
        Assert.Equal("v2:i64", new ValI64(2, 0).ToString());
        Assert.Equal("v3:f64", new ValF64(3, 0).ToString());
        Assert.Equal("w4:win[r,16]", new ValWindow(4, 0, 16, false).ToString());
        Assert.Equal("w5:win[rw,32]", new ValWindow(5, 0, 32, true).ToString());
        Assert.Equal("void", IrValue.None.ToString());
        Assert.Equal("v1:i32", new ValI32(1, 0).AsValue().ToString());
        Assert.Equal("loc0:i32", new LocalI32(0, 0).ToString());
        Assert.Equal("loc1:i64", new LocalI64(1, 0).ToString());
        Assert.Equal("loc2:f64", new LocalF64(2, 0).ToString());
        Assert.Equal("L0", new IrLabel(0, 0).ToString());
        Assert.Equal("buf0", new BufferId(0).ToString());
        Assert.Equal("data0", new DataId(0).ToString());
        Assert.Equal("helper0", new HelperId(0).ToString());
        Assert.Equal("fn0", new FuncId(0).ToString());
    }

    [Fact]
    public void Verifier_LargeCfgDominance_AcceptsValidAndRejectsInvalidAcrossMoreThan64Blocks()
    {
        // Case 1: Valid >80-block CFG with branches, switch, loop, cross-block dominating SSA uses, and unreachable use
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("large_valid", IrType.I32, IrType.I32);
            var locAcc = fn.DeclareLocalI32();
            fn.StoreLocal(locAcc, fn.ArgI32(0));

            var lblLoop = fn.DefineLabel();
            var lblExit = fn.DefineLabel();
            var lblDead = fn.DefineLabel();
            fn.MarkLabel(lblLoop);

            // Defined in loop header (dominates all blocks inside the loop)
            var hdrVal = fn.Add(fn.LoadLocal(locAcc), fn.ConstI32(1));
            for (int b = 0; b < 35; b++)
            {
                var cur = fn.LoadLocal(locAcc);
                fn.If(fn.LtS(cur, fn.ConstI32(-10000 - b)), () =>
                {
                    fn.StoreLocal(locAcc, fn.Add(hdrVal, fn.ConstI32(b)));
                    fn.Jump(lblExit);
                });
                fn.StoreLocal(locAcc, fn.Xor(fn.Add(cur, hdrVal), fn.ConstI32(b + 3)));
            }

            // Add a Switch block to exercise deduplicated switch edges in ComputeLargeDomTimestamps
            var s0 = fn.DefineLabel();
            var s1 = fn.DefineLabel();
            var sEnd = fn.DefineLabel();
            fn.Switch(fn.And(hdrVal, fn.ConstI32(3)), sEnd, s0, s0, s1);
            fn.MarkLabel(s0);
            fn.StoreLocal(locAcc, fn.Add(fn.LoadLocal(locAcc), hdrVal));
            fn.Jump(sEnd);
            fn.MarkLabel(s1);
            fn.StoreLocal(locAcc, fn.Sub(fn.LoadLocal(locAcc), hdrVal));
            fn.MarkLabel(sEnd);

            fn.If(fn.LtS(fn.LoadLocal(locAcc), fn.ConstI32(0)), () => fn.Jump(lblLoop));
            fn.Jump(lblExit);

            // Unreachable block using hdrVal defined earlier (vacuously dominated)
            fn.MarkLabel(lblDead);
            fn.Return(fn.Add(hdrVal, fn.ConstI32(99)));

            fn.MarkLabel(lblExit);
            fn.Return(fn.LoadLocal(locAcc));

            var mod = mb.Build(verify: true);
            using var interp = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.Interpreter, Optimization = OptimizationOptions.O0 });
            using var o1 = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationOptions.O1 });
            using var o2 = JitCompiler.Compile(mod, new CompilationOptions { Backend = JitBackendKind.NativeJit, Optimization = OptimizationOptions.O2 });
            var optMod = JitCompiler.OptimizeIr(mod, OptimizationOptions.O2);
            IrVerifier.Verify(optMod);

            using var hInterp = interp.CreateHandle("large_valid");
            using var hO1 = o1.CreateHandle("large_valid");
            using var hO2 = o2.CreateHandle("large_valid");

            foreach (int input in new[] { 0, 1, 7, 42, -5 })
            {
                int expected = hInterp.InvokeI32(input);
                Assert.Equal(expected, hO1.InvokeI32(input));
                Assert.Equal(expected, hO2.InvokeI32(input));
            }
        }

        // Case 2: Invalid >80-block CFG where a value defined inside a branch does NOT dominate a merge use
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("large_bad_merge", IrType.I32, IrType.I32);
            var loc = fn.DeclareLocalI32();
            fn.StoreLocal(loc, fn.ArgI32(0));
            for (int b = 0; b < 35; b++)
            {
                fn.If(fn.Eq(fn.LoadLocal(loc), fn.ConstI32(b)), () =>
                    fn.StoreLocal(loc, fn.Add(fn.LoadLocal(loc), fn.ConstI32(1))));
            }
            var lblSkip = fn.DefineLabel();
            fn.BranchIfTrue(fn.ArgI32(0), lblSkip);
            var branchDef = fn.Add(fn.LoadLocal(loc), fn.ConstI32(123));
            fn.MarkLabel(lblSkip);
            fn.Return(branchDef);

            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }

        // Case 3: Invalid >80-block CFG where a value defined in an unreachable block is used in a reachable block
        {
            var mb = new IrModuleBuilder();
            var fn = mb.DefineFunction("large_bad_unreach_def", IrType.I32, IrType.I32);
            var loc = fn.DeclareLocalI32();
            fn.StoreLocal(loc, fn.ArgI32(0));
            for (int b = 0; b < 35; b++)
            {
                fn.If(fn.Eq(fn.LoadLocal(loc), fn.ConstI32(b)), () =>
                    fn.StoreLocal(loc, fn.Add(fn.LoadLocal(loc), fn.ConstI32(1))));
            }
            var lblAfterDead = fn.DefineLabel();
            fn.Jump(lblAfterDead);
            var deadDef = fn.Add(fn.ArgI32(0), fn.ConstI32(7));
            fn.MarkLabel(lblAfterDead);
            fn.Return(deadDef);

            Assert.Throws<IrVerificationException>(() => mb.Build(verify: true));
        }
    }
}
