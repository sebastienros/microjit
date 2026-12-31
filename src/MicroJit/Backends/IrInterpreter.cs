using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Backends;

internal struct InterpreterObjArgs8
{
    public object? A0;
    public object? A1;
    public object? A2;
    public object? A3;
    public object? A4;
    public object? A5;
    public object? A6;
    public object? A7;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InterpreterObjArgs8(object? a0)
    {
        A0 = a0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InterpreterObjArgs8(object? a0, object? a1)
    {
        A0 = a0;
        A1 = a1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InterpreterObjArgs8(object? a0, object? a1, object? a2)
    {
        A0 = a0;
        A1 = a1;
        A2 = a2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InterpreterObjArgs8(object? a0, object? a1, object? a2, object? a3)
    {
        A0 = a0;
        A1 = a1;
        A2 = a2;
        A3 = a3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InterpreterObjArgs8(object? a0, object? a1, object? a2, object? a3, object? a4, object? a5, object? a6, object? a7)
    {
        A0 = a0;
        A1 = a1;
        A2 = a2;
        A3 = a3;
        A4 = a4;
        A5 = a5;
        A6 = a6;
        A7 = a7;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int index, object? value)
    {
        switch (index)
        {
            case 0: A0 = value; break;
            case 1: A1 = value; break;
            case 2: A2 = value; break;
            case 3: A3 = value; break;
            case 4: A4 = value; break;
            case 5: A5 = value; break;
            case 6: A6 = value; break;
            case 7: A7 = value; break;
        }
    }
}

/// <summary>
/// Reference IR interpreter backend.
/// - Works everywhere (including iOS, WASM, and W^X-restricted environments).
/// - Serves as the bit-exact ground-truth oracle for differential fuzzing of native JIT backends.
/// </summary>
internal static unsafe class IrInterpreter
{
    public static long Execute(
        IrModule module,
        int funcIndex,
        NativeExecContext* ctx,
        ExecutionHost host,
        long arg0,
        long arg1,
        long arg2,
        long arg3)
    {
        InterpreterObjArgs8 emptyObjArgs = default;
        return Execute(module, funcIndex, ctx, host, arg0, arg1, arg2, arg3, in emptyObjArgs, out _);
    }

    public static long Execute(
        IrModule module,
        int funcIndex,
        NativeExecContext* ctx,
        ExecutionHost host,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        in InterpreterObjArgs8 objArgs,
        out object? objReturn,
        NativeTypeProfileSlot* typeProfiles = null,
        int typeProfileCount = 0,
        long* deoptCounters = null)
    {
        if (ctx->RecursionDepth >= ctx->MaxRecursionDepth)
        {
            ctx->TrapCode = (int)TrapKind.StackOverflow;
            objReturn = null;
            return 0;
        }

        ctx->RecursionDepth++;
        try
        {
            return ExecuteFunction(module, module.Functions[funcIndex], ctx, host, arg0, arg1, arg2, arg3, in objArgs, out objReturn, typeProfiles, typeProfileCount, deoptCounters);
        }
        finally
        {
            ctx->RecursionDepth--;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? GetObj(object?[]? objValues, int id)
        => objValues is not null ? objValues[id] : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetObj(ref object?[]? objValues, int valueCount, int id, object? value)
    {
        objValues ??= new object?[valueCount];
        objValues[id] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetObjFieldRef(object target, long byteOffset)
    {
        ref byte dataRef = ref Unsafe.As<ClrObjectLayout.RawObjectData>(target).Data;
        return ref Unsafe.AddByteOffset(ref dataRef, (nint)(byteOffset - ClrObjectLayout.ObjectDataOffset));
    }

    private static long ExecuteFunction(
        IrModule module,
        IrFunction fn,
        NativeExecContext* ctx,
        ExecutionHost host,
        long arg0,
        long arg1,
        long arg2,
        long arg3,
        in InterpreterObjArgs8 objArgs,
        out object? objReturn,
        NativeTypeProfileSlot* typeProfiles,
        int typeProfileCount,
        long* deoptCounters)
    {
        objReturn = null;
        long arg4 = ctx->ExtraArg4;
        long arg5 = ctx->ExtraArg5;
        long arg6 = ctx->ExtraArg6;
        long arg7 = ctx->ExtraArg7;

        object? oArg0 = objArgs.A0;
        object? oArg1 = objArgs.A1;
        object? oArg2 = objArgs.A2;
        object? oArg3 = objArgs.A3;
        object? oArg4 = objArgs.A4;
        object? oArg5 = objArgs.A5;
        object? oArg6 = objArgs.A6;
        object? oArg7 = objArgs.A7;

        long[] values = [];
        long[] locals = [];
        int[] labelIp = [];
        object?[]? objValues = null;
        object?[]? objLocals = null;
        object?[]? windowObjs = null;
        long[]? windowBaseOffsets = null;

        static float AsF32(long bits) => BitConverter.Int32BitsToSingle((int)bits);
        static long FromF32(float val) => (uint)BitConverter.SingleToInt32Bits(val);
        static double AsF64(long bits) => BitConverter.Int64BitsToDouble(bits);
        static long FromF64(double val) => BitConverter.DoubleToInt64Bits(val);

    TailEntry:
        var instrs = fn.Instructions;
        if (fn.LabelCount > 0)
        {
            if (labelIp.Length < fn.LabelCount)
                labelIp = new int[fn.LabelCount];
            for (int i = 0; i < instrs.Length; i++)
            {
                if (instrs[i].Op == IrOp.Label)
                    labelIp[instrs[i].Src0] = i;
            }
        }

        if (fn.ValueTypes.Length > values.Length)
            values = new long[fn.ValueTypes.Length];

        if (objValues is not null)
        {
            if (objValues.Length < fn.ValueTypes.Length)
                objValues = new object?[fn.ValueTypes.Length];
            else
                objValues.AsSpan(0, fn.ValueTypes.Length).Clear();
        }

        if (windowObjs is not null)
        {
            if (windowObjs.Length < fn.ValueTypes.Length)
            {
                windowObjs = new object?[fn.ValueTypes.Length];
                windowBaseOffsets = new long[fn.ValueTypes.Length];
            }
            else
            {
                windowObjs.AsSpan(0, fn.ValueTypes.Length).Clear();
            }
        }

        if (fn.Locals.Length > 0)
        {
            if (locals.Length < fn.Locals.Length)
                locals = new long[fn.Locals.Length];
            else
                locals.AsSpan(0, fn.Locals.Length).Clear();

            if (objLocals is not null)
            {
                if (objLocals.Length < fn.Locals.Length)
                    objLocals = new object?[fn.Locals.Length];
                else
                    objLocals.AsSpan(0, fn.Locals.Length).Clear();
            }
        }

        int ip = 0;
        while ((uint)ip < (uint)instrs.Length)
        {
            ref readonly var ins = ref instrs[ip++];
            switch (ins.Op)
            {
                case IrOp.Nop:
                case IrOp.Label:
                    break;

                case IrOp.ConstI32:
                    values[ins.Dest] = (int)ins.Imm;
                    break;

                case IrOp.ConstF32:
                    values[ins.Dest] = (uint)(int)ins.Imm;
                    break;

                case IrOp.ConstI64:
                case IrOp.ConstF64:
                    values[ins.Dest] = ins.Imm;
                    break;

                case IrOp.ConstNullObj:
                    SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest, null);
                    break;

                case IrOp.Arg:
                    if (ins.ResultType == IrType.ObjPtr)
                    {
                        SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest, ins.Src0 switch
                        {
                            0 => oArg0,
                            1 => oArg1,
                            2 => oArg2,
                            3 => oArg3,
                            4 => oArg4,
                            5 => oArg5,
                            6 => oArg6,
                            7 => oArg7,
                            _ => null,
                        });
                    }
                    else
                    {
                        values[ins.Dest] = ins.Src0 switch
                        {
                            0 => arg0,
                            1 => arg1,
                            2 => arg2,
                            3 => arg3,
                            4 => arg4,
                            5 => arg5,
                            6 => arg6,
                            7 => arg7,
                            _ => 0,
                        };
                    }
                    break;

                case IrOp.LoadLocal:
                    if (ins.ResultType == IrType.ObjPtr)
                        SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest, objLocals is not null ? objLocals[ins.Src0] : null);
                    else
                        values[ins.Dest] = locals[ins.Src0];
                    break;

                case IrOp.StoreLocal:
                    if (fn.Locals[ins.Src0] == IrType.ObjPtr)
                    {
                        objLocals ??= new object?[fn.Locals.Length];
                        objLocals[ins.Src0] = GetObj(objValues, ins.Src1);
                    }
                    else
                    {
                        locals[ins.Src0] = values[ins.Src1];
                    }
                    break;

                // --- Select ---
                case IrOp.SelectI32:
                    values[ins.Dest] = (int)values[ins.Src0] != 0 ? (int)values[ins.Src1] : (int)values[ins.Src2];
                    break;
                case IrOp.SelectI64:
                case IrOp.SelectF64:
                    values[ins.Dest] = (int)values[ins.Src0] != 0 ? values[ins.Src1] : values[ins.Src2];
                    break;
                case IrOp.SelectF32:
                    values[ins.Dest] = (int)values[ins.Src0] != 0 ? (uint)(int)values[ins.Src1] : (uint)(int)values[ins.Src2];
                    break;
                case IrOp.SelectObj:
                    SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest,
                        (int)values[ins.Src0] != 0 ? GetObj(objValues, ins.Src1) : GetObj(objValues, ins.Src2));
                    break;

                // --- I32 ---
                case IrOp.AddI32: values[ins.Dest] = unchecked((int)values[ins.Src0] + (int)values[ins.Src1]); break;
                case IrOp.SubI32: values[ins.Dest] = unchecked((int)values[ins.Src0] - (int)values[ins.Src1]); break;
                case IrOp.MulI32: values[ins.Dest] = unchecked((int)values[ins.Src0] * (int)values[ins.Src1]); break;
                case IrOp.DivSI32:
                {
                    int a = (int)values[ins.Src0];
                    int b = (int)values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    if (a == int.MinValue && b == -1) { ctx->TrapCode = (int)TrapKind.IntegerOverflow; return 0; }
                    values[ins.Dest] = a / b;
                    break;
                }
                case IrOp.RemSI32:
                {
                    int a = (int)values[ins.Src0];
                    int b = (int)values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    if (a == int.MinValue && b == -1) { ctx->TrapCode = (int)TrapKind.IntegerOverflow; return 0; }
                    values[ins.Dest] = a % b;
                    break;
                }
                case IrOp.DivUI32:
                {
                    uint a = (uint)(int)values[ins.Src0];
                    uint b = (uint)(int)values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    values[ins.Dest] = (int)(a / b);
                    break;
                }
                case IrOp.RemUI32:
                {
                    uint a = (uint)(int)values[ins.Src0];
                    uint b = (uint)(int)values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    values[ins.Dest] = (int)(a % b);
                    break;
                }
                case IrOp.NegI32: values[ins.Dest] = unchecked(-(int)values[ins.Src0]); break;
                case IrOp.AndI32: values[ins.Dest] = (int)values[ins.Src0] & (int)values[ins.Src1]; break;
                case IrOp.OrI32: values[ins.Dest] = (int)values[ins.Src0] | (int)values[ins.Src1]; break;
                case IrOp.XorI32: values[ins.Dest] = (int)values[ins.Src0] ^ (int)values[ins.Src1]; break;
                case IrOp.ShlI32: values[ins.Dest] = (int)values[ins.Src0] << ((int)values[ins.Src1] & 31); break;
                case IrOp.ShrSI32: values[ins.Dest] = (int)values[ins.Src0] >> ((int)values[ins.Src1] & 31); break;
                case IrOp.ShrUI32: values[ins.Dest] = (int)((uint)(int)values[ins.Src0] >> ((int)values[ins.Src1] & 31)); break;
                case IrOp.ClzI32: values[ins.Dest] = BitOperations.LeadingZeroCount((uint)(int)values[ins.Src0]); break;
                case IrOp.CtzI32: values[ins.Dest] = BitOperations.TrailingZeroCount((uint)(int)values[ins.Src0]); break;
                case IrOp.PopcntI32: values[ins.Dest] = BitOperations.PopCount((uint)(int)values[ins.Src0]); break;

                // --- I64 ---
                case IrOp.AddI64: values[ins.Dest] = unchecked(values[ins.Src0] + values[ins.Src1]); break;
                case IrOp.SubI64: values[ins.Dest] = unchecked(values[ins.Src0] - values[ins.Src1]); break;
                case IrOp.MulI64: values[ins.Dest] = unchecked(values[ins.Src0] * values[ins.Src1]); break;
                case IrOp.DivSI64:
                {
                    long a = values[ins.Src0];
                    long b = values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    if (a == long.MinValue && b == -1) { ctx->TrapCode = (int)TrapKind.IntegerOverflow; return 0; }
                    values[ins.Dest] = a / b;
                    break;
                }
                case IrOp.RemSI64:
                {
                    long a = values[ins.Src0];
                    long b = values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    if (a == long.MinValue && b == -1) { ctx->TrapCode = (int)TrapKind.IntegerOverflow; return 0; }
                    values[ins.Dest] = a % b;
                    break;
                }
                case IrOp.DivUI64:
                {
                    ulong a = (ulong)values[ins.Src0];
                    ulong b = (ulong)values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    values[ins.Dest] = (long)(a / b);
                    break;
                }
                case IrOp.RemUI64:
                {
                    ulong a = (ulong)values[ins.Src0];
                    ulong b = (ulong)values[ins.Src1];
                    if (b == 0) { ctx->TrapCode = (int)TrapKind.DivideByZero; return 0; }
                    values[ins.Dest] = (long)(a % b);
                    break;
                }
                case IrOp.NegI64: values[ins.Dest] = unchecked(-values[ins.Src0]); break;
                case IrOp.AndI64: values[ins.Dest] = values[ins.Src0] & values[ins.Src1]; break;
                case IrOp.OrI64: values[ins.Dest] = values[ins.Src0] | values[ins.Src1]; break;
                case IrOp.XorI64: values[ins.Dest] = values[ins.Src0] ^ values[ins.Src1]; break;
                case IrOp.ShlI64: values[ins.Dest] = values[ins.Src0] << ((int)values[ins.Src1] & 63); break;
                case IrOp.ShrSI64: values[ins.Dest] = values[ins.Src0] >> ((int)values[ins.Src1] & 63); break;
                case IrOp.ShrUI64: values[ins.Dest] = (long)((ulong)values[ins.Src0] >> ((int)values[ins.Src1] & 63)); break;
                case IrOp.ClzI64: values[ins.Dest] = BitOperations.LeadingZeroCount((ulong)values[ins.Src0]); break;
                case IrOp.CtzI64: values[ins.Dest] = BitOperations.TrailingZeroCount((ulong)values[ins.Src0]); break;
                case IrOp.PopcntI64: values[ins.Dest] = BitOperations.PopCount((ulong)values[ins.Src0]); break;

                // --- F32 ---
                case IrOp.AddF32: values[ins.Dest] = FromF32(AsF32(values[ins.Src0]) + AsF32(values[ins.Src1])); break;
                case IrOp.SubF32: values[ins.Dest] = FromF32(AsF32(values[ins.Src0]) - AsF32(values[ins.Src1])); break;
                case IrOp.MulF32: values[ins.Dest] = FromF32(AsF32(values[ins.Src0]) * AsF32(values[ins.Src1])); break;
                case IrOp.DivF32: values[ins.Dest] = FromF32(AsF32(values[ins.Src0]) / AsF32(values[ins.Src1])); break;
                case IrOp.NegF32: values[ins.Dest] = (uint)((int)values[ins.Src0] ^ unchecked((int)0x8000_0000)); break;
                case IrOp.AbsF32: values[ins.Dest] = (uint)((int)values[ins.Src0] & 0x7FFF_FFFF); break;
                case IrOp.SqrtF32: values[ins.Dest] = FromF32(MathF.Sqrt(AsF32(values[ins.Src0]))); break;
                case IrOp.FloorF32: values[ins.Dest] = FromF32(MathF.Floor(AsF32(values[ins.Src0]))); break;
                case IrOp.CeilF32: values[ins.Dest] = FromF32(MathF.Ceiling(AsF32(values[ins.Src0]))); break;
                case IrOp.MinF32:
                {
                    float a = AsF32(values[ins.Src0]);
                    float b = AsF32(values[ins.Src1]);
                    values[ins.Dest] = FromF32(a < b ? a : b);
                    break;
                }
                case IrOp.MaxF32:
                {
                    float a = AsF32(values[ins.Src0]);
                    float b = AsF32(values[ins.Src1]);
                    values[ins.Dest] = FromF32(a > b ? a : b);
                    break;
                }
                case IrOp.FmaF32:
                    values[ins.Dest] = FromF32(MathF.FusedMultiplyAdd(AsF32(values[ins.Src0]), AsF32(values[ins.Src1]), AsF32(values[ins.Src2])));
                    break;

                // --- F64 ---
                case IrOp.AddF64: values[ins.Dest] = FromF64(AsF64(values[ins.Src0]) + AsF64(values[ins.Src1])); break;
                case IrOp.SubF64: values[ins.Dest] = FromF64(AsF64(values[ins.Src0]) - AsF64(values[ins.Src1])); break;
                case IrOp.MulF64: values[ins.Dest] = FromF64(AsF64(values[ins.Src0]) * AsF64(values[ins.Src1])); break;
                case IrOp.DivF64: values[ins.Dest] = FromF64(AsF64(values[ins.Src0]) / AsF64(values[ins.Src1])); break;
                case IrOp.NegF64: values[ins.Dest] = values[ins.Src0] ^ unchecked((long)0x8000_0000_0000_0000UL); break;
                case IrOp.SqrtF64: values[ins.Dest] = FromF64(Math.Sqrt(AsF64(values[ins.Src0]))); break;
                case IrOp.AbsF64: values[ins.Dest] = values[ins.Src0] & 0x7FFF_FFFF_FFFF_FFFFL; break;
                case IrOp.FloorF64: values[ins.Dest] = FromF64(Math.Floor(AsF64(values[ins.Src0]))); break;
                case IrOp.CeilF64: values[ins.Dest] = FromF64(Math.Ceiling(AsF64(values[ins.Src0]))); break;
                case IrOp.MinF64:
                {
                    double a = AsF64(values[ins.Src0]);
                    double b = AsF64(values[ins.Src1]);
                    values[ins.Dest] = FromF64(a < b ? a : b); // Matches x86 minsd / ARM64 fcmp+fcsel
                    break;
                }
                case IrOp.MaxF64:
                {
                    double a = AsF64(values[ins.Src0]);
                    double b = AsF64(values[ins.Src1]);
                    values[ins.Dest] = FromF64(a > b ? a : b);
                    break;
                }
                case IrOp.FmaF64:
                    values[ins.Dest] = FromF64(Math.FusedMultiplyAdd(AsF64(values[ins.Src0]), AsF64(values[ins.Src1]), AsF64(values[ins.Src2])));
                    break;
                case IrOp.SinF64: values[ins.Dest] = FromF64(Math.Sin(AsF64(values[ins.Src0]))); break;
                case IrOp.CosF64: values[ins.Dest] = FromF64(Math.Cos(AsF64(values[ins.Src0]))); break;
                case IrOp.TanF64: values[ins.Dest] = FromF64(Math.Tan(AsF64(values[ins.Src0]))); break;
                case IrOp.AsinF64: values[ins.Dest] = FromF64(Math.Asin(AsF64(values[ins.Src0]))); break;
                case IrOp.AcosF64: values[ins.Dest] = FromF64(Math.Acos(AsF64(values[ins.Src0]))); break;
                case IrOp.AtanF64: values[ins.Dest] = FromF64(Math.Atan(AsF64(values[ins.Src0]))); break;
                case IrOp.SinhF64: values[ins.Dest] = FromF64(Math.Sinh(AsF64(values[ins.Src0]))); break;
                case IrOp.CoshF64: values[ins.Dest] = FromF64(Math.Cosh(AsF64(values[ins.Src0]))); break;
                case IrOp.TanhF64: values[ins.Dest] = FromF64(Math.Tanh(AsF64(values[ins.Src0]))); break;
                case IrOp.ExpF64: values[ins.Dest] = FromF64(Math.Exp(AsF64(values[ins.Src0]))); break;
                case IrOp.LogF64: values[ins.Dest] = FromF64(Math.Log(AsF64(values[ins.Src0]))); break;
                case IrOp.Log10F64: values[ins.Dest] = FromF64(Math.Log10(AsF64(values[ins.Src0]))); break;
                case IrOp.Log2F64: values[ins.Dest] = FromF64(Math.Log2(AsF64(values[ins.Src0]))); break;
                case IrOp.PowF64: values[ins.Dest] = FromF64(Math.Pow(AsF64(values[ins.Src0]), AsF64(values[ins.Src1]))); break;
                case IrOp.Atan2F64: values[ins.Dest] = FromF64(Math.Atan2(AsF64(values[ins.Src0]), AsF64(values[ins.Src1]))); break;

                // --- Conversions & Bitcasts ---
                case IrOp.I32ToI64: values[ins.Dest] = (long)(int)values[ins.Src0]; break;
                case IrOp.I32ToI64U: values[ins.Dest] = (long)(uint)(int)values[ins.Src0]; break;
                case IrOp.I64ToI32: values[ins.Dest] = (int)values[ins.Src0]; break;
                case IrOp.I32ToF32: values[ins.Dest] = FromF32((float)(int)values[ins.Src0]); break;
                case IrOp.I64ToF32: values[ins.Dest] = FromF32((float)values[ins.Src0]); break;
                case IrOp.F32ToI32: values[ins.Dest] = SaturateF32ToI32(AsF32(values[ins.Src0])); break;
                case IrOp.F32ToI64: values[ins.Dest] = SaturateF32ToI64(AsF32(values[ins.Src0])); break;
                case IrOp.F32ToF64: values[ins.Dest] = FromF64((double)AsF32(values[ins.Src0])); break;
                case IrOp.F64ToF32: values[ins.Dest] = FromF32((float)AsF64(values[ins.Src0])); break;
                case IrOp.I32ToF64: values[ins.Dest] = FromF64((double)(int)values[ins.Src0]); break;
                case IrOp.I64ToF64: values[ins.Dest] = FromF64((double)values[ins.Src0]); break;
                case IrOp.F64ToI32: values[ins.Dest] = SaturateF64ToI32(AsF64(values[ins.Src0])); break;
                case IrOp.F64ToI64: values[ins.Dest] = SaturateF64ToI64(AsF64(values[ins.Src0])); break;
                case IrOp.BitCastI32ToF32: values[ins.Dest] = (uint)(int)values[ins.Src0]; break;
                case IrOp.BitCastF32ToI32: values[ins.Dest] = (int)values[ins.Src0]; break;
                case IrOp.BitCastI64ToF64:
                case IrOp.BitCastF64ToI64:
                    values[ins.Dest] = values[ins.Src0];
                    break;

                // --- Comparisons ---
                case IrOp.EqI32: values[ins.Dest] = (int)values[ins.Src0] == (int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.NeI32: values[ins.Dest] = (int)values[ins.Src0] != (int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.LtSI32: values[ins.Dest] = (int)values[ins.Src0] < (int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.LeSI32: values[ins.Dest] = (int)values[ins.Src0] <= (int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.GtSI32: values[ins.Dest] = (int)values[ins.Src0] > (int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.GeSI32: values[ins.Dest] = (int)values[ins.Src0] >= (int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.LtUI32: values[ins.Dest] = (uint)(int)values[ins.Src0] < (uint)(int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.LeUI32: values[ins.Dest] = (uint)(int)values[ins.Src0] <= (uint)(int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.GtUI32: values[ins.Dest] = (uint)(int)values[ins.Src0] > (uint)(int)values[ins.Src1] ? 1 : 0; break;
                case IrOp.GeUI32: values[ins.Dest] = (uint)(int)values[ins.Src0] >= (uint)(int)values[ins.Src1] ? 1 : 0; break;

                case IrOp.EqI64: values[ins.Dest] = values[ins.Src0] == values[ins.Src1] ? 1 : 0; break;
                case IrOp.NeI64: values[ins.Dest] = values[ins.Src0] != values[ins.Src1] ? 1 : 0; break;
                case IrOp.LtSI64: values[ins.Dest] = values[ins.Src0] < values[ins.Src1] ? 1 : 0; break;
                case IrOp.LeSI64: values[ins.Dest] = values[ins.Src0] <= values[ins.Src1] ? 1 : 0; break;
                case IrOp.GtSI64: values[ins.Dest] = values[ins.Src0] > values[ins.Src1] ? 1 : 0; break;
                case IrOp.GeSI64: values[ins.Dest] = values[ins.Src0] >= values[ins.Src1] ? 1 : 0; break;
                case IrOp.LtUI64: values[ins.Dest] = (ulong)values[ins.Src0] < (ulong)values[ins.Src1] ? 1 : 0; break;
                case IrOp.LeUI64: values[ins.Dest] = (ulong)values[ins.Src0] <= (ulong)values[ins.Src1] ? 1 : 0; break;
                case IrOp.GtUI64: values[ins.Dest] = (ulong)values[ins.Src0] > (ulong)values[ins.Src1] ? 1 : 0; break;
                case IrOp.GeUI64: values[ins.Dest] = (ulong)values[ins.Src0] >= (ulong)values[ins.Src1] ? 1 : 0; break;

                case IrOp.EqF32: values[ins.Dest] = AsF32(values[ins.Src0]) == AsF32(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.NeF32: values[ins.Dest] = AsF32(values[ins.Src0]) != AsF32(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.LtF32: values[ins.Dest] = AsF32(values[ins.Src0]) < AsF32(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.LeF32: values[ins.Dest] = AsF32(values[ins.Src0]) <= AsF32(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.GtF32: values[ins.Dest] = AsF32(values[ins.Src0]) > AsF32(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.GeF32: values[ins.Dest] = AsF32(values[ins.Src0]) >= AsF32(values[ins.Src1]) ? 1 : 0; break;

                case IrOp.EqF64: values[ins.Dest] = AsF64(values[ins.Src0]) == AsF64(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.NeF64: values[ins.Dest] = AsF64(values[ins.Src0]) != AsF64(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.LtF64: values[ins.Dest] = AsF64(values[ins.Src0]) < AsF64(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.LeF64: values[ins.Dest] = AsF64(values[ins.Src0]) <= AsF64(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.GtF64: values[ins.Dest] = AsF64(values[ins.Src0]) > AsF64(values[ins.Src1]) ? 1 : 0; break;
                case IrOp.GeF64: values[ins.Dest] = AsF64(values[ins.Src0]) >= AsF64(values[ins.Src1]) ? 1 : 0; break;

                case IrOp.EqObj: values[ins.Dest] = ReferenceEquals(GetObj(objValues, ins.Src0), GetObj(objValues, ins.Src1)) ? 1 : 0; break;
                case IrOp.NeObj: values[ins.Dest] = !ReferenceEquals(GetObj(objValues, ins.Src0), GetObj(objValues, ins.Src1)) ? 1 : 0; break;

                // --- Cooperative Managed Object Access (GC-tracked interior refs) ---
                case IrOp.CheckNotNull:
                {
                    object? o = GetObj(objValues, ins.Src0);
                    if (o is null)
                    {
                        ctx->TrapCode = (int)TrapKind.NullReference;
                        return 0;
                    }
                    SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest, o);
                    break;
                }
                case IrOp.ObjLoadTypeToken:
                    values[ins.Dest] = (long)ClrObjectLayout.GetRuntimeTypeToken(objValues![ins.Src0]!);
                    break;
                case IrOp.CheckExactType:
                {
                    object o = objValues![ins.Src0]!;
                    if ((long)ClrObjectLayout.GetRuntimeTypeToken(o) != ins.Imm)
                    {
                        ctx->TrapCode = (int)TrapKind.TypeMismatch;
                        return 0;
                    }
                    SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest, o);
                    break;
                }
                case IrOp.GuardTypeToken:
                {
                    object o = objValues![ins.Src0]!;
                    if ((long)ClrObjectLayout.GetRuntimeTypeToken(o) != ins.Imm)
                        ip = labelIp[ins.Src1];
                    break;
                }
                case IrOp.ProfileTypeToken:
                {
                    if (typeProfiles != null && (uint)ins.Aux < (uint)typeProfileCount)
                    {
                        nint mt = ClrObjectLayout.GetRuntimeTypeToken(objValues![ins.Src0]!);
                        NativeTypeProfileSlot.RecordSample(typeProfiles + ins.Aux, mt, isMiss: ins.Src1 != 0);
                        if (ins.Src1 != 0 && deoptCounters != null)
                            deoptCounters[fn.Id]--;
                    }
                    break;
                }
                case IrOp.ObjLoadU8:
                    values[ins.Dest] = GetObjFieldRef(objValues![ins.Src0]!, ins.Imm);
                    break;
                case IrOp.ObjLoadU16:
                    values[ins.Dest] = Unsafe.ReadUnaligned<ushort>(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm));
                    break;
                case IrOp.ObjLoadI32:
                    values[ins.Dest] = Unsafe.ReadUnaligned<int>(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm));
                    break;
                case IrOp.ObjLoadF32:
                    values[ins.Dest] = Unsafe.ReadUnaligned<uint>(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm));
                    break;
                case IrOp.ObjLoadI64:
                case IrOp.ObjLoadF64:
                    values[ins.Dest] = Unsafe.ReadUnaligned<long>(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm));
                    break;
                case IrOp.ObjLoadObj:
                    SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest,
                        Unsafe.As<byte, object?>(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm)));
                    break;

                case IrOp.ObjStoreU8:
                    GetObjFieldRef(objValues![ins.Src0]!, ins.Imm) = (byte)values[ins.Src1];
                    break;
                case IrOp.ObjStoreU16:
                    Unsafe.WriteUnaligned(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm), (ushort)values[ins.Src1]);
                    break;
                case IrOp.ObjStoreI32:
                case IrOp.ObjStoreF32:
                    Unsafe.WriteUnaligned(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm), (int)values[ins.Src1]);
                    break;
                case IrOp.ObjStoreI64:
                case IrOp.ObjStoreF64:
                    Unsafe.WriteUnaligned(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm), values[ins.Src1]);
                    break;
                case IrOp.ObjStoreObj:
                    Unsafe.As<byte, object?>(ref GetObjFieldRef(objValues![ins.Src0]!, ins.Imm)) = objValues![ins.Src1];
                    break;

                case IrOp.ObjSliceWindow:
                {
                    object target = objValues![ins.Src0]!;
                    int idx = (int)values[ins.Src1];
                    int sliceCount = ins.Aux;
                    ClrObjectLayout.UnpackSliceOffsets(ins.Imm, out int lengthOffset, out int dataOffset);
                    ClrObjectLayout.UnpackSliceMeta(ins.Src2, out int elemSize, out _, out _);
                    int len = Unsafe.ReadUnaligned<int>(ref GetObjFieldRef(target, lengthOffset));
                    if (idx < 0 || (long)idx + sliceCount > len)
                    {
                        ctx->TrapCode = (int)TrapKind.BufferOutOfBounds;
                        return 0;
                    }
                    if (windowObjs is null)
                    {
                        windowObjs = new object?[fn.ValueTypes.Length];
                        windowBaseOffsets = new long[fn.ValueTypes.Length];
                    }
                    windowObjs[ins.Dest] = target;
                    windowBaseOffsets![ins.Dest] = (long)dataOffset + (long)idx * elemSize;
                    break;
                }

                // --- Bounds-Checked Buffers ---
                case IrOp.BufLen:
                {
                    if ((uint)ins.Aux >= (uint)ctx->BufferCount) { ctx->TrapCode = (int)TrapKind.InvalidBufferId; return 0; }
                    values[ins.Dest] = ctx->Buffers[ins.Aux].ByteLength;
                    break;
                }
                case IrOp.BufLoadU8:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 1, false, out byte* pU8)) return 0;
                    values[ins.Dest] = *pU8;
                    break;
                case IrOp.BufLoadU16:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 2, false, out byte* pU16)) return 0;
                    values[ins.Dest] = Unsafe.ReadUnaligned<ushort>(pU16);
                    break;
                case IrOp.BufLoadI32:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 4, false, out byte* pI32)) return 0;
                    values[ins.Dest] = Unsafe.ReadUnaligned<int>(pI32);
                    break;
                case IrOp.BufLoadF32:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 4, false, out byte* pF32)) return 0;
                    values[ins.Dest] = Unsafe.ReadUnaligned<uint>(pF32);
                    break;
                case IrOp.BufLoadI64:
                case IrOp.BufLoadF64:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 8, false, out byte* pI64)) return 0;
                    values[ins.Dest] = Unsafe.ReadUnaligned<long>(pI64);
                    break;

                case IrOp.BufStoreU8:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 1, true, out byte* wU8)) return 0;
                    *wU8 = (byte)values[ins.Src1];
                    break;
                case IrOp.BufStoreU16:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 2, true, out byte* wU16)) return 0;
                    Unsafe.WriteUnaligned(wU16, (ushort)values[ins.Src1]);
                    break;
                case IrOp.BufStoreI32:
                case IrOp.BufStoreF32:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 4, true, out byte* wI32)) return 0;
                    Unsafe.WriteUnaligned(wI32, (int)values[ins.Src1]);
                    break;
                case IrOp.BufStoreI64:
                case IrOp.BufStoreF64:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], 8, true, out byte* wI64)) return 0;
                    Unsafe.WriteUnaligned(wI64, values[ins.Src1]);
                    break;

                // --- Hoisted Bounds-Checked Buffer & Object Slice Windows ---
                case IrOp.CheckBufWindow:
                    if (!TryCheckBuf(ctx, ins.Aux, (int)values[ins.Src0], (int)ins.Imm, ins.Src1 != 0, out byte* pWin)) return 0;
                    values[ins.Dest] = (long)(nuint)pWin;
                    if (windowObjs is not null) windowObjs[ins.Dest] = null;
                    break;
                case IrOp.WindowLoadU8:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wObjU8)
                        values[ins.Dest] = GetObjFieldRef(wObjU8, windowBaseOffsets![ins.Src0] + ins.Imm);
                    else
                        values[ins.Dest] = *((byte*)(nuint)values[ins.Src0] + (int)ins.Imm);
                    break;
                case IrOp.WindowLoadU16:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wObjU16)
                        values[ins.Dest] = Unsafe.ReadUnaligned<ushort>(ref GetObjFieldRef(wObjU16, windowBaseOffsets![ins.Src0] + ins.Imm));
                    else
                        values[ins.Dest] = Unsafe.ReadUnaligned<ushort>((byte*)(nuint)values[ins.Src0] + (int)ins.Imm);
                    break;
                case IrOp.WindowLoadI32:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wObjI32)
                        values[ins.Dest] = Unsafe.ReadUnaligned<int>(ref GetObjFieldRef(wObjI32, windowBaseOffsets![ins.Src0] + ins.Imm));
                    else
                        values[ins.Dest] = Unsafe.ReadUnaligned<int>((byte*)(nuint)values[ins.Src0] + (int)ins.Imm);
                    break;
                case IrOp.WindowLoadF32:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wObjF32)
                        values[ins.Dest] = Unsafe.ReadUnaligned<uint>(ref GetObjFieldRef(wObjF32, windowBaseOffsets![ins.Src0] + ins.Imm));
                    else
                        values[ins.Dest] = Unsafe.ReadUnaligned<uint>((byte*)(nuint)values[ins.Src0] + (int)ins.Imm);
                    break;
                case IrOp.WindowLoadI64:
                case IrOp.WindowLoadF64:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wObjI64)
                        values[ins.Dest] = Unsafe.ReadUnaligned<long>(ref GetObjFieldRef(wObjI64, windowBaseOffsets![ins.Src0] + ins.Imm));
                    else
                        values[ins.Dest] = Unsafe.ReadUnaligned<long>((byte*)(nuint)values[ins.Src0] + (int)ins.Imm);
                    break;
                case IrOp.WindowLoadObj:
                    SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest,
                        Unsafe.As<byte, object?>(ref GetObjFieldRef(windowObjs![ins.Src0]!, windowBaseOffsets![ins.Src0] + ins.Imm)));
                    break;
                case IrOp.WindowStoreU8:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wsObjU8)
                        GetObjFieldRef(wsObjU8, windowBaseOffsets![ins.Src0] + ins.Imm) = (byte)values[ins.Src1];
                    else
                        *((byte*)(nuint)values[ins.Src0] + (int)ins.Imm) = (byte)values[ins.Src1];
                    break;
                case IrOp.WindowStoreU16:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wsObjU16)
                        Unsafe.WriteUnaligned(ref GetObjFieldRef(wsObjU16, windowBaseOffsets![ins.Src0] + ins.Imm), (ushort)values[ins.Src1]);
                    else
                        Unsafe.WriteUnaligned((byte*)(nuint)values[ins.Src0] + (int)ins.Imm, (ushort)values[ins.Src1]);
                    break;
                case IrOp.WindowStoreI32:
                case IrOp.WindowStoreF32:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wsObjI32)
                        Unsafe.WriteUnaligned(ref GetObjFieldRef(wsObjI32, windowBaseOffsets![ins.Src0] + ins.Imm), (int)values[ins.Src1]);
                    else
                        Unsafe.WriteUnaligned((byte*)(nuint)values[ins.Src0] + (int)ins.Imm, (int)values[ins.Src1]);
                    break;
                case IrOp.WindowStoreI64:
                case IrOp.WindowStoreF64:
                    if (windowObjs is not null && windowObjs[ins.Src0] is { } wsObjI64)
                        Unsafe.WriteUnaligned(ref GetObjFieldRef(wsObjI64, windowBaseOffsets![ins.Src0] + ins.Imm), values[ins.Src1]);
                    else
                        Unsafe.WriteUnaligned((byte*)(nuint)values[ins.Src0] + (int)ins.Imm, values[ins.Src1]);
                    break;
                case IrOp.WindowStoreObj:
                {
                    object arrObj = windowObjs![ins.Src0]!;
                    object? valObj = objValues![ins.Src1];
                    if (!ClrObjectLayout.IsArrayElementAssignableManaged(arrObj, valObj))
                    {
                        ctx->TrapCode = (int)TrapKind.TypeMismatch;
                        return 0;
                    }
                    Unsafe.As<byte, object?>(ref GetObjFieldRef(arrObj, windowBaseOffsets![ins.Src0] + ins.Imm)) = valObj;
                    break;
                }

                // --- Const Data ---
                case IrOp.DataLen:
                    values[ins.Dest] = ctx->Data[ins.Aux].ByteLength;
                    break;
                case IrOp.DataLoadU8:
                    if (!TryCheckData(ctx, ins.Aux, (int)values[ins.Src0], 1, out byte* dU8)) return 0;
                    values[ins.Dest] = *dU8;
                    break;
                case IrOp.DataLoadU16:
                    if (!TryCheckData(ctx, ins.Aux, (int)values[ins.Src0], 2, out byte* dU16)) return 0;
                    values[ins.Dest] = Unsafe.ReadUnaligned<ushort>(dU16);
                    break;
                case IrOp.DataLoadF32:
                    if (!TryCheckData(ctx, ins.Aux, (int)values[ins.Src0], 4, out byte* dF32)) return 0;
                    values[ins.Dest] = Unsafe.ReadUnaligned<uint>(dF32);
                    break;
                case IrOp.DataLoadI64:
                    if (!TryCheckData(ctx, ins.Aux, (int)values[ins.Src0], 8, out byte* dI64)) return 0;
                    values[ins.Dest] = Unsafe.ReadUnaligned<long>(dI64);
                    break;

                // --- Scan Intrinsics (same SIMD helpers!) ---
                case IrOp.MatchBytes:
                {
                    long packedOff = ((long)(uint)(int)values[ins.Src1] << 32) | (uint)(int)values[ins.Src0];
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, long, long, int, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.MatchBytes];
                    values[ins.Dest] = fnPtr(ctx, ins.Imm, packedOff, (int)values[ins.Src2]);
#else
                    values[ins.Dest] = BuiltInRuntimeHelpers.MatchBytes(ctx, ins.Imm, packedOff, (int)values[ins.Src2]);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }
                case IrOp.CopyDataToBuf:
                {
                    long packedOff = ((long)(uint)(int)values[ins.Src1] << 32) | (uint)(int)values[ins.Src0];
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, long, long, int, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.CopyDataToBuf];
                    fnPtr(ctx, ins.Imm, packedOff, (int)values[ins.Src2]);
#else
                    BuiltInRuntimeHelpers.CopyDataToBuf(ctx, ins.Imm, packedOff, (int)values[ins.Src2]);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }
                case IrOp.FindCharU16:
                {
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, int, int, int, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.FindCharU16];
                    values[ins.Dest] = fnPtr(ctx, ins.Aux, (int)values[ins.Src0], (int)values[ins.Src1]);
#else
                    values[ins.Dest] = BuiltInRuntimeHelpers.FindCharU16(ctx, ins.Aux, (int)values[ins.Src0], (int)values[ins.Src1]);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }
                case IrOp.FindCharRangeU16:
                {
                    long packedLoHi = ((long)((uint)values[ins.Src2] & 0xFFFF) << 16) | ((uint)values[ins.Src1] & 0xFFFF);
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, int, int, long, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.FindCharRangeU16];
                    values[ins.Dest] = fnPtr(ctx, ins.Aux, (int)values[ins.Src0], packedLoHi);
#else
                    values[ins.Dest] = BuiltInRuntimeHelpers.FindCharRangeU16(ctx, ins.Aux, (int)values[ins.Src0], packedLoHi);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }
                case IrOp.FindCharBitmapU16:
                {
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, int, int, int, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.FindCharBitmapU16];
                    values[ins.Dest] = fnPtr(ctx, ins.Aux, (int)values[ins.Src0], (int)ins.Imm);
#else
                    values[ins.Dest] = BuiltInRuntimeHelpers.FindCharBitmapU16(ctx, ins.Aux, (int)values[ins.Src0], (int)ins.Imm);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }
                case IrOp.SkipCharRangeU16:
                {
                    long packedLoHi = ((long)((uint)values[ins.Src2] & 0xFFFF) << 16) | ((uint)values[ins.Src1] & 0xFFFF);
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, int, int, long, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.SkipCharRangeU16];
                    values[ins.Dest] = fnPtr(ctx, ins.Aux, (int)values[ins.Src0], packedLoHi);
#else
                    values[ins.Dest] = BuiltInRuntimeHelpers.SkipCharRangeU16(ctx, ins.Aux, (int)values[ins.Src0], packedLoHi);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }
                case IrOp.SkipCharBitmapU16:
                {
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, int, int, int, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.SkipCharBitmapU16];
                    values[ins.Dest] = fnPtr(ctx, ins.Aux, (int)values[ins.Src0], (int)ins.Imm);
#else
                    values[ins.Dest] = BuiltInRuntimeHelpers.SkipCharBitmapU16(ctx, ins.Aux, (int)values[ins.Src0], (int)ins.Imm);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }
                case IrOp.FindByteU8:
                {
#if NET8_0_OR_GREATER
                    var fnPtr = (delegate* unmanaged<NativeExecContext*, int, int, int, long>)ctx->BuiltInHelpers[BuiltInHelperIndex.FindByteU8];
                    values[ins.Dest] = fnPtr(ctx, ins.Aux, (int)values[ins.Src0], (int)values[ins.Src1]);
#else
                    values[ins.Dest] = BuiltInRuntimeHelpers.FindByteU8(ctx, ins.Aux, (int)values[ins.Src0], (int)values[ins.Src1]);
#endif
                    if (ctx->TrapCode != 0) return 0;
                    break;
                }

                // --- Control Flow ---
                case IrOp.Jump:
                    ip = labelIp[ins.Src0];
                    break;

                case IrOp.BranchIfTrue:
                    if ((int)values[ins.Src0] != 0)
                        ip = labelIp[ins.Src1];
                    break;

                case IrOp.BranchIfFalse:
                    if ((int)values[ins.Src0] == 0)
                        ip = labelIp[ins.Src1];
                    break;

                case IrOp.Switch:
                {
                    int idx = (int)values[ins.Src0];
                    var tbl = fn.SwitchTables[ins.Aux];
                    int targetLbl = (uint)idx < (uint)tbl.TargetLabels.Length ? tbl.TargetLabels[idx] : tbl.DefaultLabel;
                    ip = labelIp[targetLbl];
                    break;
                }

                case IrOp.CheckFuel:
                    ctx->Fuel -= ins.Imm;
                    if (ctx->Fuel <= 0)
                    {
                        ctx->TrapCode = (int)TrapKind.FuelExhausted;
                        return 0;
                    }
                    break;

                case IrOp.Trap:
                    ctx->TrapCode = (int)ins.Imm;
                    return 0;

                case IrOp.Return:
                    if (fn.Signature.ReturnType == IrType.ObjPtr)
                    {
                        objReturn = GetObj(objValues, ins.Src0);
                        return 0;
                    }
                    return ins.Src0 >= 0 ? values[ins.Src0] : 0;

                // --- Calls ---
                case IrOp.CallLocal:
                {
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    long ca0 = argIds.Length > 0 ? values[argIds[0]] : 0;
                    long ca1 = argIds.Length > 1 ? values[argIds[1]] : 0;
                    long ca2 = argIds.Length > 2 ? values[argIds[2]] : 0;
                    long ca3 = argIds.Length > 3 ? values[argIds[3]] : 0;
                    if (argIds.Length > 4)
                    {
                        ctx->ExtraArg4 = values[argIds[4]];
                        ctx->ExtraArg5 = argIds.Length > 5 ? values[argIds[5]] : 0;
                        ctx->ExtraArg6 = argIds.Length > 6 ? values[argIds[6]] : 0;
                        ctx->ExtraArg7 = argIds.Length > 7 ? values[argIds[7]] : 0;
                    }
                    InterpreterObjArgs8 callObjArgs = default;
                    if (objValues is not null)
                    {
                        var calleeParams = module.Functions[ins.Aux].Signature.Parameters;
                        for (int a = 0; a < argIds.Length; a++)
                        {
                            if (calleeParams[a] == IrType.ObjPtr)
                                callObjArgs.Set(a, objValues[argIds[a]]);
                        }
                    }
                    long res = Execute(module, ins.Aux, ctx, host, ca0, ca1, ca2, ca3, in callObjArgs, out object? calleeObjRet, typeProfiles, typeProfileCount, deoptCounters);
                    if (ctx->TrapCode != 0) return 0;
                    if (ins.Dest >= 0)
                    {
                        if (ins.ResultType == IrType.ObjPtr)
                            SetObj(ref objValues, fn.ValueTypes.Length, ins.Dest, calleeObjRet);
                        else
                            values[ins.Dest] = res;
                    }
                    break;
                }

                case IrOp.TailCallLocal:
                {
                    if (ins.Imm > 0)
                    {
                        ctx->Fuel -= ins.Imm;
                        if (ctx->Fuel <= 0)
                        {
                            ctx->TrapCode = (int)TrapKind.FuelExhausted;
                            return 0;
                        }
                    }

                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    long na0 = argIds.Length > 0 ? values[argIds[0]] : 0;
                    long na1 = argIds.Length > 1 ? values[argIds[1]] : 0;
                    long na2 = argIds.Length > 2 ? values[argIds[2]] : 0;
                    long na3 = argIds.Length > 3 ? values[argIds[3]] : 0;
                    long na4 = argIds.Length > 4 ? values[argIds[4]] : 0;
                    long na5 = argIds.Length > 5 ? values[argIds[5]] : 0;
                    long na6 = argIds.Length > 6 ? values[argIds[6]] : 0;
                    long na7 = argIds.Length > 7 ? values[argIds[7]] : 0;

                    var targetFn = module.Functions[ins.Aux];
                    if (objValues is not null)
                    {
                        var calleeParams = targetFn.Signature.Parameters;
                        oArg0 = argIds.Length > 0 && calleeParams[0] == IrType.ObjPtr ? objValues[argIds[0]] : null;
                        oArg1 = argIds.Length > 1 && calleeParams[1] == IrType.ObjPtr ? objValues[argIds[1]] : null;
                        oArg2 = argIds.Length > 2 && calleeParams[2] == IrType.ObjPtr ? objValues[argIds[2]] : null;
                        oArg3 = argIds.Length > 3 && calleeParams[3] == IrType.ObjPtr ? objValues[argIds[3]] : null;
                        oArg4 = argIds.Length > 4 && calleeParams[4] == IrType.ObjPtr ? objValues[argIds[4]] : null;
                        oArg5 = argIds.Length > 5 && calleeParams[5] == IrType.ObjPtr ? objValues[argIds[5]] : null;
                        oArg6 = argIds.Length > 6 && calleeParams[6] == IrType.ObjPtr ? objValues[argIds[6]] : null;
                        oArg7 = argIds.Length > 7 && calleeParams[7] == IrType.ObjPtr ? objValues[argIds[7]] : null;
                    }
                    else
                    {
                        oArg0 = oArg1 = oArg2 = oArg3 = oArg4 = oArg5 = oArg6 = oArg7 = null;
                    }

                    arg0 = na0; arg1 = na1; arg2 = na2; arg3 = na3;
                    arg4 = na4; arg5 = na5; arg6 = na6; arg7 = na7;
                    fn = targetFn;
                    goto TailEntry;
                }

                case IrOp.CallHelper:
                {
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    Span<long> callArgs = stackalloc long[argIds.Length];
                    for (int a = 0; a < argIds.Length; a++)
                        callArgs[a] = values[argIds[a]];

                    if (host.Registry is null || (uint)ins.Aux >= (uint)host.Registry.Count)
                    {
                        ctx->TrapCode = (int)TrapKind.InvalidHelperId;
                        return 0;
                    }

                    try
                    {
                        long res = host.Registry.InvokeManaged(ins.Aux, host, callArgs);
                        if (ins.Dest >= 0) values[ins.Dest] = res;
                    }
                    catch (Exception ex)
                    {
                        host.CapturedException = ex;
                        ctx->TrapCode = (int)TrapKind.HostException;
                        return 0;
                    }
                    break;
                }

                default:
                    ctx->TrapCode = (int)TrapKind.Unreachable;
                    return 0;
            }
        }

        ctx->TrapCode = (int)TrapKind.Unreachable;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCheckBuf(NativeExecContext* ctx, int bufId, int offset, int width, bool write, out byte* ptr)
    {
        if ((uint)bufId >= (uint)ctx->BufferCount)
        {
            ctx->TrapCode = (int)TrapKind.InvalidBufferId;
            ptr = null;
            return false;
        }
        ref readonly var b = ref ctx->Buffers[bufId];
        if (write && (b.Flags & (uint)BufferFlags.Writable) == 0)
        {
            ctx->TrapCode = (int)TrapKind.ReadOnlyBuffer;
            ptr = null;
            return false;
        }
        if (offset < 0 || (long)offset + width > b.ByteLength)
        {
            ctx->TrapCode = (int)TrapKind.BufferOutOfBounds;
            ptr = null;
            return false;
        }
        ptr = b.Ptr + offset;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCheckData(NativeExecContext* ctx, int dataId, int offset, int width, out byte* ptr)
    {
        if ((uint)dataId >= (uint)ctx->DataCount)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            ptr = null;
            return false;
        }
        ref readonly var d = ref ctx->Data[dataId];
        if (offset < 0 || (long)offset + width > d.ByteLength)
        {
            ctx->TrapCode = (int)TrapKind.DataOutOfBounds;
            ptr = null;
            return false;
        }
        ptr = d.Ptr + offset;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SaturateF32ToI32(float v)
    {
        if (float.IsNaN(v)) return 0;
        if (v >= 2147483648.0f) return int.MaxValue;
        if (v <= -2147483648.0f) return int.MinValue;
        return (int)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SaturateF32ToI64(float v)
    {
        if (float.IsNaN(v)) return 0L;
        if (v >= 9223372036854775808.0f) return long.MaxValue;
        if (v <= -9223372036854775808.0f) return long.MinValue;
        return (long)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SaturateF64ToI32(double v)
    {
        if (double.IsNaN(v)) return 0;
        if (v >= 2147483648.0) return int.MaxValue;
        if (v <= -2147483648.0) return int.MinValue;
        return (int)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SaturateF64ToI64(double v)
    {
        if (double.IsNaN(v)) return 0L;
        if (v >= 9223372036854775808.0) return long.MaxValue;
        if (v <= -9223372036854775808.0) return long.MinValue;
        return (long)v;
    }
}
