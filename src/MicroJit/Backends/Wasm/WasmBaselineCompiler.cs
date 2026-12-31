using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Backends.Wasm;

internal sealed class CompiledWasmImage
{
    public byte[] WasmBytes { get; }
    public string?[] StandardExportNames { get; }
    public string?[]? DirectF64ExportNames { get; }
    public DirectAbiKind[]? DirectAbiKinds { get; }
    public bool ImportsMemory { get; }
    public bool ImportsCallHelper { get; }

    public CompiledWasmImage(
        byte[] wasmBytes,
        string?[] standardExportNames,
        string?[]? directF64ExportNames,
        DirectAbiKind[]? directAbiKinds,
        bool importsMemory,
        bool importsCallHelper)
    {
        WasmBytes = wasmBytes;
        StandardExportNames = standardExportNames;
        DirectF64ExportNames = directF64ExportNames;
        DirectAbiKinds = directAbiKinds;
        ImportsMemory = importsMemory;
        ImportsCallHelper = importsCallHelper;
    }
}

/// <summary>
/// Pure C# WebAssembly 2.0 compiler lowering verified <see cref="IrModule"/> instances to
/// spec-compliant <c>.wasm</c> binary modules with full memory safety, trap parity,
/// generalized direct trap-free scalar exports, WebAssembly 2.0 SIMD128 (<c>v128</c> / <c>i8x16.swizzle</c>) scan helpers,
/// <c>return_call</c> tail calls, <c>F32</c>, 8 parameters, and JS <c>Math.*</c> transcendentals.
/// </summary>
internal static class WasmBaselineCompiler
{
    // Exact LayoutKind.Sequential offsets on wasm32 (4-byte pointers)
    private const uint CtxOffsetFuel = 0;               // i64
    private const uint CtxOffsetTrapCode = 8;           // i32
    private const uint CtxOffsetRecursionDepth = 12;    // i32
    private const uint CtxOffsetMaxRecursionDepth = 16; // i32
    private const uint CtxOffsetBufferCount = 20;       // i32
    private const uint CtxOffsetBuffers = 24;           // i32 (NativeBufferDescriptor*)
    private const uint CtxOffsetDataCount = 28;         // i32
    private const uint CtxOffsetHelperCount = 32;       // i32
    private const uint CtxOffsetData = 36;              // i32 (NativeDataDescriptor*)
    // BuiltInHelpers=40, LocalFunctions=44, ManagedStateHandle=48, UserHelpers=52
    private const uint CtxOffsetExtraArgs = 56;         // i64[4] (ExtraArg4..ExtraArg7 at +56, +64, +72, +80)
    private const uint CtxOffsetReturnObjectSlot = 88;  // i32 (void** on wasm32)

    private const int BufDescSize = 12;                 // { ptr:i32, len:i32, flags:i32 }
    private const uint BufOffsetPtr = 0;
    private const uint BufOffsetByteLength = 4;
    private const uint BufOffsetFlags = 8;

    private const int DataDescSize = 12;                // { ptr:i32, len:i32, reserved:i32 }
    private const uint DataOffsetPtr = 0;
    private const uint DataOffsetByteLength = 4;

    private static readonly WasmFuncType StandardFuncType = new(
        [WasmValType.I32, WasmValType.I64, WasmValType.I64, WasmValType.I64, WasmValType.I64],
        [WasmValType.I64]);

    private static readonly WasmFuncType DirectF64FuncType = new(
        [WasmValType.F64, WasmValType.F64, WasmValType.F64, WasmValType.F64],
        [WasmValType.F64]);

    private static readonly WasmFuncType DirectF64PredFuncType = new(
        [WasmValType.F64, WasmValType.F64, WasmValType.F64, WasmValType.F64],
        [WasmValType.I32]);

    private static readonly WasmFuncType DirectF32FuncType = new(
        [WasmValType.F32, WasmValType.F32, WasmValType.F32, WasmValType.F32],
        [WasmValType.F32]);

    private static readonly WasmFuncType DirectScalar64FuncType = new(
        [WasmValType.I64, WasmValType.I64, WasmValType.I64, WasmValType.I64],
        [WasmValType.I64]);

    private static readonly WasmFuncType UnaryF64Type = new([WasmValType.F64], [WasmValType.F64]);
    private static readonly WasmFuncType BinaryF64Type = new([WasmValType.F64, WasmValType.F64], [WasmValType.F64]);
    private static readonly WasmFuncType TernaryF64Type = new([WasmValType.F64, WasmValType.F64, WasmValType.F64], [WasmValType.F64]);
    private static readonly WasmFuncType TernaryF32Type = new([WasmValType.F32, WasmValType.F32, WasmValType.F32], [WasmValType.F32]);

    // env.call_helper(ctx: i32, helperId: i32, argCount: i32, a0: i64, a1: i64, a2: i64, a3: i64) -> i64
    private static readonly WasmFuncType CallHelperImportType = new(
        [WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I64, WasmValType.I64, WasmValType.I64, WasmValType.I64],
        [WasmValType.I64]);

    private static readonly WasmFuncType CopyDataHelperType = new(
        [WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32],
        []);

    private static readonly WasmFuncType MatchBytesHelperType = new(
        [WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32],
        [WasmValType.I32]);

    private static readonly WasmFuncType Scan4HelperType = new(
        [WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32],
        [WasmValType.I32]);

    private static readonly WasmFuncType Scan5HelperType = new(
        [WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32, WasmValType.I32],
        [WasmValType.I32]);

    private static readonly byte[] SimdBitMaskLut16 = [1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] SimdMask7Bytes16 = [7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7];
    private static readonly byte[] SimdMax255U16 = [255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255, 0];
    private static readonly byte[] SimdZero16 = new byte[16];

    private static readonly IrOp[] MathImportOps =
    [
        IrOp.SinF64, IrOp.CosF64, IrOp.TanF64,
        IrOp.AsinF64, IrOp.AcosF64, IrOp.AtanF64,
        IrOp.SinhF64, IrOp.CoshF64, IrOp.TanhF64,
        IrOp.ExpF64, IrOp.LogF64, IrOp.Log10F64, IrOp.Log2F64,
        IrOp.PowF64, IrOp.Atan2F64, IrOp.FmaF64,
    ];

    private static int GetMathImportSlot(IrOp op) => op switch
    {
        IrOp.SinF64 => 0,
        IrOp.CosF64 => 1,
        IrOp.TanF64 => 2,
        IrOp.AsinF64 => 3,
        IrOp.AcosF64 => 4,
        IrOp.AtanF64 => 5,
        IrOp.SinhF64 => 6,
        IrOp.CoshF64 => 7,
        IrOp.TanhF64 => 8,
        IrOp.ExpF64 => 9,
        IrOp.LogF64 => 10,
        IrOp.Log10F64 => 11,
        IrOp.Log2F64 => 12,
        IrOp.PowF64 => 13,
        IrOp.Atan2F64 => 14,
        IrOp.FmaF64 => 15,
        _ => -1,
    };

    private static WasmFuncType GetDirectWasmFuncType(DirectAbiKind kind) => kind switch
    {
        DirectAbiKind.F64 => DirectF64FuncType,
        DirectAbiKind.F64Predicate => DirectF64PredFuncType,
        DirectAbiKind.F32 => DirectF32FuncType,
        DirectAbiKind.Scalar64 => DirectScalar64FuncType,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static CompiledWasmImage CompileModule(IrModule module, OptimizationOptions optimization = default)
    {
        int fnCount = module.Functions.Length;
        bool[]? callLocalTargets = DirectF64AbiAnalyzer.FindCallLocalTargets(module);

        DirectAbiKind[]? directKinds = null;
        Span<bool> emitStandard = fnCount <= 64 ? stackalloc bool[fnCount] : new bool[fnCount];
        bool anyDirect = false;
        bool anyStandard = false;
        bool needsCallHelper = false;
        bool needsFmaF32 = false;

        uint usedMathMask = 0;
        bool needsCopyData = false, needsMatchBytes = false;
        bool needsFindChar = false, needsFindCharRange = false, needsFindCharBitmap = false;
        bool needsSkipCharRange = false, needsSkipCharBitmap = false, needsFindByte = false;

        for (int i = 0; i < fnCount; i++)
        {
            var fn = module.Functions[i];
            bool isCallTarget = callLocalTargets[i];
            bool allowDirect = optimization.EnableDirectAbi && !(optimization.ShareTrapStubs && isCallTarget);
            var kind = allowDirect
                ? DirectF64AbiAnalyzer.Analyze(fn, hasHardwareFloorCeil: true, out _, allowAllTranscendentals: true, hasHardwareFma: true)
                : DirectAbiKind.None;
            if (kind != DirectAbiKind.None)
            {
                directKinds ??= new DirectAbiKind[fnCount];
                directKinds[i] = kind;
                anyDirect = true;
            }

            emitStandard[i] = kind == DirectAbiKind.None || isCallTarget;
            if (emitStandard[i]) anyStandard = true;

            var instrs = fn.Instructions;
            for (int k = 0; k < instrs.Length; k++)
            {
                var op = instrs[k].Op;
                int mathSlot = GetMathImportSlot(op);
                if (mathSlot >= 0) usedMathMask |= 1u << mathSlot;
                else if (op == IrOp.FmaF32) needsFmaF32 = true;
                else if (op == IrOp.CallHelper) needsCallHelper = true;
                else if (op == IrOp.CopyDataToBuf) needsCopyData = true;
                else if (op == IrOp.MatchBytes) needsMatchBytes = true;
                else if (op == IrOp.FindCharU16) needsFindChar = true;
                else if (op == IrOp.FindCharRangeU16) needsFindCharRange = true;
                else if (op == IrOp.FindCharBitmapU16) needsFindCharBitmap = true;
                else if (op == IrOp.SkipCharRangeU16) needsSkipCharRange = true;
                else if (op == IrOp.SkipCharBitmapU16) needsSkipCharBitmap = true;
                else if (op == IrOp.FindByteU8) needsFindByte = true;
            }
        }

        var wasm = new WasmModuleWriter();

        // --- Imports (must precede all defined function reservations) ---
        bool importsMemory = anyStandard;
        if (importsMemory)
            wasm.AddMemoryImport("env", "memory", minPages: 0);

        uint callHelperImportIdx = uint.MaxValue;
        if (needsCallHelper)
            callHelperImportIdx = wasm.AddFuncImport("env", "call_helper", CallHelperImportType);

        uint[]? mathImportIndices = null;
        if (usedMathMask != 0)
        {
            mathImportIndices = new uint[MathImportOps.Length];
            for (int s = 0; s < MathImportOps.Length; s++)
            {
                if ((usedMathMask & (1u << s)) != 0)
                {
                    var op = MathImportOps[s];
                    string jsName = GetJsMathName(op);
                    var sig = op == IrOp.FmaF64
                        ? TernaryF64Type
                        : (NativeMathTable.IsBinaryTranscendental(op) ? BinaryF64Type : UnaryF64Type);
                    mathImportIndices[s] = wasm.AddFuncImport("math", jsName, sig);
                }
            }
        }

        // --- Reserve internal Wasm helper functions ---
        uint fnFmaF32 = needsFmaF32 ? wasm.ReserveDefinedFunc(TernaryF32Type) : uint.MaxValue;
        uint fnCopyData = needsCopyData ? wasm.ReserveDefinedFunc(CopyDataHelperType) : uint.MaxValue;
        uint fnMatchBytes = needsMatchBytes ? wasm.ReserveDefinedFunc(MatchBytesHelperType) : uint.MaxValue;
        uint fnFindChar = needsFindChar ? wasm.ReserveDefinedFunc(Scan4HelperType) : uint.MaxValue;
        uint fnFindCharRange = needsFindCharRange ? wasm.ReserveDefinedFunc(Scan5HelperType) : uint.MaxValue;
        uint fnFindCharBitmap = needsFindCharBitmap ? wasm.ReserveDefinedFunc(Scan4HelperType) : uint.MaxValue;
        uint fnSkipCharRange = needsSkipCharRange ? wasm.ReserveDefinedFunc(Scan5HelperType) : uint.MaxValue;
        uint fnSkipCharBitmap = needsSkipCharBitmap ? wasm.ReserveDefinedFunc(Scan4HelperType) : uint.MaxValue;
        uint fnFindByte = needsFindByte ? wasm.ReserveDefinedFunc(Scan4HelperType) : uint.MaxValue;

        // --- Reserve user IR functions & exports ---
        var stdFuncIndices = new uint[fnCount];
        var stdExports = new string?[fnCount];
        string?[]? directExports = anyDirect ? new string?[fnCount] : null;
        var directFuncIndices = anyDirect ? new uint[fnCount] : null;

        for (int i = 0; i < fnCount; i++)
        {
            if (emitStandard[i])
            {
                stdFuncIndices[i] = wasm.ReserveDefinedFunc(StandardFuncType);
                stdExports[i] = i == 0 ? "f0" : $"f{i}";
                wasm.AddFuncExport(stdExports[i]!, stdFuncIndices[i]);
            }
            else
            {
                stdFuncIndices[i] = uint.MaxValue;
            }

            if (directKinds is not null && directKinds[i] != DirectAbiKind.None)
            {
                directFuncIndices![i] = wasm.ReserveDefinedFunc(GetDirectWasmFuncType(directKinds[i]));
                directExports![i] = i == 0 ? "d0" : $"d{i}";
                wasm.AddFuncExport(directExports[i]!, directFuncIndices[i]);
            }
        }

        // --- Emit internal helper bodies ---
        if (needsFmaF32) wasm.SetDefinedFuncBody(fnFmaF32, EmitFmaF32Helper());
        if (needsCopyData) wasm.SetDefinedFuncBody(fnCopyData, EmitCopyDataHelper());
        if (needsMatchBytes) wasm.SetDefinedFuncBody(fnMatchBytes, EmitMatchBytesHelper());
        if (needsFindChar) wasm.SetDefinedFuncBody(fnFindChar, EmitFindCharU16Helper());
        if (needsFindCharRange) wasm.SetDefinedFuncBody(fnFindCharRange, EmitFindCharRangeU16Helper());
        if (needsFindCharBitmap) wasm.SetDefinedFuncBody(fnFindCharBitmap, EmitFindCharBitmapU16Helper());
        if (needsSkipCharRange) wasm.SetDefinedFuncBody(fnSkipCharRange, EmitSkipCharRangeU16Helper());
        if (needsSkipCharBitmap) wasm.SetDefinedFuncBody(fnSkipCharBitmap, EmitSkipCharBitmapU16Helper());
        if (needsFindByte) wasm.SetDefinedFuncBody(fnFindByte, EmitFindByteU8Helper());

        var helpers = new WasmHelperIndices(
            callHelperImportIdx,
            mathImportIndices,
            stdFuncIndices,
            fnFmaF32,
            fnCopyData,
            fnMatchBytes,
            fnFindChar,
            fnFindCharRange,
            fnFindCharBitmap,
            fnSkipCharRange,
            fnSkipCharBitmap,
            fnFindByte);

        // --- Emit user function bodies ---
        for (int i = 0; i < fnCount; i++)
        {
            var fn = module.Functions[i];
            if (emitStandard[i])
            {
                bool isCallTarget = callLocalTargets[i];
                wasm.SetDefinedFuncBody(stdFuncIndices[i], CompileFunction(fn, DirectAbiKind.None, isCallTarget, helpers, optimization));
            }
            if (directKinds is not null && directKinds[i] != DirectAbiKind.None)
            {
                wasm.SetDefinedFuncBody(directFuncIndices![i], CompileFunction(fn, directKinds[i], isCallLocalTarget: false, helpers, optimization));
            }
        }

        return new CompiledWasmImage(wasm.ToArray(), stdExports, directExports, directKinds, importsMemory, needsCallHelper);
    }

    private readonly record struct WasmHelperIndices(
        uint CallHelperImport,
        uint[]? MathImports,
        uint[] StdFuncIndices,
        uint FmaF32,
        uint CopyData,
        uint MatchBytes,
        uint FindCharU16,
        uint FindCharRangeU16,
        uint FindCharBitmapU16,
        uint SkipCharRangeU16,
        uint SkipCharBitmapU16,
        uint FindByteU8);

    private static string GetJsMathName(IrOp op) => op switch
    {
        IrOp.SinF64 => "sin",
        IrOp.CosF64 => "cos",
        IrOp.TanF64 => "tan",
        IrOp.AsinF64 => "asin",
        IrOp.AcosF64 => "acos",
        IrOp.AtanF64 => "atan",
        IrOp.SinhF64 => "sinh",
        IrOp.CoshF64 => "cosh",
        IrOp.TanhF64 => "tanh",
        IrOp.ExpF64 => "exp",
        IrOp.LogF64 => "log",
        IrOp.Log10F64 => "log10",
        IrOp.Log2F64 => "log2",
        IrOp.PowF64 => "pow",
        IrOp.Atan2F64 => "atan2",
        IrOp.FmaF64 => "fma",
        _ => throw new NotSupportedException($"Not a math import op: {op}"),
    };

    private static WasmValType ToWasmType(IrType t) => t switch
    {
        IrType.I32 => WasmValType.I32,
        IrType.I64 => WasmValType.I64,
        IrType.F32 => WasmValType.F32,
        IrType.F64 => WasmValType.F64,
        IrType.Ptr => WasmValType.I32, // wasm32 linear-memory address
        IrType.ObjPtr => WasmValType.I32, // wasm32 linear-memory object address
        _ => throw new NotSupportedException($"Unsupported Wasm value type: {t}"),
    };

    private static bool CanForwardProducerOnWasmStack(IrOp op) => op is not (
        IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj
        or IrOp.CallLocal or IrOp.CallHelper
        or IrOp.MatchBytes or IrOp.FindCharU16 or IrOp.FindCharRangeU16 or IrOp.FindCharBitmapU16
        or IrOp.SkipCharRangeU16 or IrOp.SkipCharBitmapU16 or IrOp.FindByteU8);

    private static bool ConsumesAsFirstWasmOperand(in IrInstruction next, int v, bool isDirect, bool needsRecursionGuard, bool returnsObjPtr)
    {
        switch (next.Op)
        {
            case IrOp.StoreLocal:
                return next.Src1 == v;
            case IrOp.SelectI32:
            case IrOp.SelectI64:
            case IrOp.SelectF32:
            case IrOp.SelectF64:
            case IrOp.SelectObj:
                return next.Src1 == v;
            case IrOp.Return:
                return !returnsObjPtr && (isDirect || !needsRecursionGuard) && next.Src0 == v;
            case IrOp.AddI32: case IrOp.SubI32: case IrOp.MulI32:
            case IrOp.AndI32: case IrOp.OrI32: case IrOp.XorI32:
            case IrOp.ShlI32: case IrOp.ShrSI32: case IrOp.ShrUI32:
            case IrOp.ClzI32: case IrOp.CtzI32: case IrOp.PopcntI32:
            case IrOp.DivSI32: case IrOp.RemSI32: case IrOp.DivUI32: case IrOp.RemUI32:
            case IrOp.AddI64: case IrOp.SubI64: case IrOp.MulI64:
            case IrOp.AndI64: case IrOp.OrI64: case IrOp.XorI64:
            case IrOp.ShlI64: case IrOp.ShrSI64: case IrOp.ShrUI64:
            case IrOp.ClzI64: case IrOp.CtzI64: case IrOp.PopcntI64:
            case IrOp.DivSI64: case IrOp.RemSI64: case IrOp.DivUI64: case IrOp.RemUI64:
            case IrOp.AddF32: case IrOp.SubF32: case IrOp.MulF32: case IrOp.DivF32:
            case IrOp.NegF32: case IrOp.SqrtF32: case IrOp.AbsF32: case IrOp.FloorF32: case IrOp.CeilF32:
            case IrOp.MinF32: case IrOp.MaxF32: case IrOp.FmaF32:
            case IrOp.AddF64: case IrOp.SubF64: case IrOp.MulF64: case IrOp.DivF64:
            case IrOp.NegF64: case IrOp.SqrtF64: case IrOp.AbsF64: case IrOp.FloorF64: case IrOp.CeilF64:
            case IrOp.MinF64: case IrOp.MaxF64: case IrOp.FmaF64:
            case IrOp.SinF64: case IrOp.CosF64: case IrOp.TanF64:
            case IrOp.AsinF64: case IrOp.AcosF64: case IrOp.AtanF64:
            case IrOp.SinhF64: case IrOp.CoshF64: case IrOp.TanhF64:
            case IrOp.ExpF64: case IrOp.LogF64: case IrOp.Log10F64: case IrOp.Log2F64:
            case IrOp.PowF64: case IrOp.Atan2F64:
            case IrOp.I32ToI64: case IrOp.I32ToI64U: case IrOp.I64ToI32:
            case IrOp.I32ToF32: case IrOp.I64ToF32: case IrOp.F32ToI32: case IrOp.F32ToI64:
            case IrOp.F32ToF64: case IrOp.F64ToF32: case IrOp.BitCastI32ToF32: case IrOp.BitCastF32ToI32:
            case IrOp.I32ToF64: case IrOp.I64ToF64: case IrOp.F64ToI32: case IrOp.F64ToI64:
            case IrOp.BitCastI64ToF64: case IrOp.BitCastF64ToI64:
            case IrOp.EqI32: case IrOp.NeI32: case IrOp.LtSI32: case IrOp.LeSI32:
            case IrOp.GtSI32: case IrOp.GeSI32: case IrOp.LtUI32: case IrOp.LeUI32:
            case IrOp.GtUI32: case IrOp.GeUI32:
            case IrOp.EqI64: case IrOp.NeI64: case IrOp.LtSI64: case IrOp.LeSI64:
            case IrOp.GtSI64: case IrOp.GeSI64: case IrOp.LtUI64: case IrOp.LeUI64:
            case IrOp.GtUI64: case IrOp.GeUI64:
            case IrOp.EqF32: case IrOp.NeF32: case IrOp.LtF32: case IrOp.LeF32: case IrOp.GtF32: case IrOp.GeF32:
            case IrOp.EqF64: case IrOp.NeF64: case IrOp.LtF64: case IrOp.LeF64: case IrOp.GtF64: case IrOp.GeF64:
            case IrOp.EqObj: case IrOp.NeObj:
            case IrOp.CheckNotNull:
            case IrOp.ObjLoadTypeToken: case IrOp.CheckExactType:
            case IrOp.ObjLoadU8: case IrOp.ObjLoadU16: case IrOp.ObjLoadI32: case IrOp.ObjLoadI64:
            case IrOp.ObjLoadF32: case IrOp.ObjLoadF64: case IrOp.ObjLoadObj:
            case IrOp.ObjStoreU8: case IrOp.ObjStoreU16: case IrOp.ObjStoreI32: case IrOp.ObjStoreI64:
            case IrOp.ObjStoreF32: case IrOp.ObjStoreF64: case IrOp.ObjStoreObj:
            case IrOp.ObjSliceWindow:
            case IrOp.BufLoadU8: case IrOp.BufLoadU16: case IrOp.BufLoadI32: case IrOp.BufLoadI64:
            case IrOp.BufLoadF32: case IrOp.BufLoadF64:
            case IrOp.BufStoreU8: case IrOp.BufStoreU16: case IrOp.BufStoreI32: case IrOp.BufStoreI64:
            case IrOp.BufStoreF32: case IrOp.BufStoreF64:
            case IrOp.CheckBufWindow:
            case IrOp.WindowLoadU8: case IrOp.WindowLoadU16: case IrOp.WindowLoadI32: case IrOp.WindowLoadI64:
            case IrOp.WindowLoadF32: case IrOp.WindowLoadF64: case IrOp.WindowLoadObj:
            case IrOp.WindowStoreU8: case IrOp.WindowStoreU16: case IrOp.WindowStoreI32: case IrOp.WindowStoreI64:
            case IrOp.WindowStoreF32: case IrOp.WindowStoreF64: case IrOp.WindowStoreObj:
            case IrOp.DataLoadU8: case IrOp.DataLoadU16: case IrOp.DataLoadI64: case IrOp.DataLoadF32:
            case IrOp.BranchIfTrue: case IrOp.BranchIfFalse: case IrOp.GuardTypeToken:
                return next.Src0 == v;
            default:
                return false;
        }
    }

    private static WasmFuncBodyWriter CompileFunction(
        IrFunction fn,
        DirectAbiKind directKind,
        bool isCallLocalTarget,
        WasmHelperIndices helpers,
        OptimizationOptions opt)
    {
        bool isDirect = directKind != DirectAbiKind.None;
        bool enableStackForwarding = opt.Level != OptimizationLevel.O0;
        var instrs = fn.Instructions;
        var valTypes = fn.ValueTypes;
        int paramCount = isDirect ? 4 : 5; // Direct: (4 params), Standard: (ctx:i32, i64 x4)
        var w = new WasmFuncBodyWriter(
            paramCount,
            estimatedBodyBytes: Math.Max(64, instrs.Length * 6 + 32),
            estimatedLocals: fn.Locals.Length + valTypes.Length + 6);

        const int paramCtx = 0; // Only used when !isDirect

        // Analyze control flow: map each IrLabel to its block index in order of appearance
        var labelToBlock = fn.LabelCount == 0 ? Array.Empty<int>() : new int[fn.LabelCount];
        if (labelToBlock.Length > 0) Array.Fill(labelToBlock, -1);
        int seenLabels = 0;
        bool hasCallOrTailCallLocal = false;
        uint extraArgUsedMask = 0;

        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            if (ins.Op == IrOp.Label)
            {
                labelToBlock[ins.Src0] = ++seenLabels;
            }
            else if (ins.Op is IrOp.CallLocal or IrOp.TailCallLocal)
            {
                hasCallOrTailCallLocal = true;
            }
            else if (ins.Op == IrOp.Arg && ins.Src0 >= 4 && ins.Src0 < 8)
            {
                extraArgUsedMask |= 1u << (ins.Src0 - 4);
            }
        }

        int blockCount = seenLabels + 1;
        bool hasBackwardEdge = false;
        bool enableStructuredLoops = opt.Level is OptimizationLevel.O2 or OptimizationLevel.O3 or OptimizationLevel.Os or OptimizationLevel.Oz;
        bool useStructuredLoops = false;
        int[]? structuredLoopEnd = null;
        bool[]? isInnerLoopBlock = null;

        if (blockCount > 1)
        {
            int[]? loopLastBack = enableStructuredLoops ? new int[blockCount] : null;
            if (loopLastBack is not null) Array.Fill(loopLastBack, -1);

            int curBlock = 0;
            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                if (ins.Op == IrOp.Label)
                {
                    curBlock = labelToBlock[ins.Src0];
                }
                else if (ins.Op == IrOp.Jump)
                {
                    int target = labelToBlock[ins.Src0];
                    if (target <= curBlock)
                    {
                        hasBackwardEdge = true;
                        if (loopLastBack is null) break;
                        if (curBlock > loopLastBack[target]) loopLastBack[target] = curBlock;
                    }
                }
                else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken)
                {
                    int target = labelToBlock[ins.Src1];
                    if (target <= curBlock)
                    {
                        hasBackwardEdge = true;
                        if (loopLastBack is null) break;
                        if (curBlock > loopLastBack[target]) loopLastBack[target] = curBlock;
                    }
                }
                else if (ins.Op == IrOp.Switch)
                {
                    var tbl = fn.SwitchTables[ins.Aux];
                    int defTarget = labelToBlock[tbl.DefaultLabel];
                    if (defTarget <= curBlock)
                    {
                        hasBackwardEdge = true;
                        if (loopLastBack is null) break;
                        if (curBlock > loopLastBack[defTarget]) loopLastBack[defTarget] = curBlock;
                    }
                    var targets = tbl.TargetLabels;
                    for (int t = 0; t < targets.Length; t++)
                    {
                        int tgt = labelToBlock[targets[t]];
                        if (tgt <= curBlock)
                        {
                            hasBackwardEdge = true;
                            if (loopLastBack is null) break;
                            if (curBlock > loopLastBack[tgt]) loopLastBack[tgt] = curBlock;
                        }
                    }
                    if (hasBackwardEdge && loopLastBack is null) break;
                }
            }

            if (hasBackwardEdge && loopLastBack is not null)
            {
                // Verify all backward edges form disjoint single-header reducible loops [H..L] with no external mid-body entries.
                bool ok = loopLastBack[0] < 0;
                var innerFlags = new bool[blockCount];
                var ownerHeader = new int[blockCount];
                Array.Fill(ownerHeader, -1);

                for (int h = 1; h < blockCount && ok; h++)
                {
                    int end = loopLastBack[h];
                    if (end < 0) continue;
                    ownerHeader[h] = h;
                    for (int b = h + 1; b <= end; b++)
                    {
                        if (loopLastBack[b] >= 0) { ok = false; break; } // nested or overlapping loop
                        innerFlags[b] = true;
                        ownerHeader[b] = h;
                    }
                }

                if (ok)
                {
                    curBlock = 0;
                    for (int i = 0; i < instrs.Length && ok; i++)
                    {
                        ref readonly var ins = ref instrs[i];
                        if (ins.Op == IrOp.Label)
                        {
                            curBlock = labelToBlock[ins.Src0];
                        }
                        else if (ins.Op == IrOp.Jump)
                        {
                            int t = labelToBlock[ins.Src0];
                            if (t > curBlock && innerFlags[t] && ownerHeader[curBlock] != ownerHeader[t]) ok = false;
                        }
                        else if (ins.Op is IrOp.BranchIfTrue or IrOp.BranchIfFalse or IrOp.GuardTypeToken)
                        {
                            int t = labelToBlock[ins.Src1];
                            if (t > curBlock && innerFlags[t] && ownerHeader[curBlock] != ownerHeader[t]) ok = false;
                        }
                        else if (ins.Op == IrOp.Switch)
                        {
                            var tbl = fn.SwitchTables[ins.Aux];
                            int dt = labelToBlock[tbl.DefaultLabel];
                            if (dt > curBlock && innerFlags[dt] && ownerHeader[curBlock] != ownerHeader[dt]) { ok = false; break; }
                            var targets = tbl.TargetLabels;
                            for (int k = 0; k < targets.Length; k++)
                            {
                                int t = labelToBlock[targets[k]];
                                if (t > curBlock && innerFlags[t] && ownerHeader[curBlock] != ownerHeader[t]) { ok = false; break; }
                            }
                        }
                    }
                }

                if (ok)
                {
                    useStructuredLoops = true;
                    structuredLoopEnd = loopLastBack;
                    isInnerLoopBlock = innerFlags;
                }
            }
        }

        bool needsRecursionGuard = !isDirect && (hasCallOrTailCallLocal || isCallLocalTarget);

        // Save incoming ExtraArg4..ExtraArg7 into Wasm locals at function entry so nested calls cannot clobber them!
        Span<int> extraParamLocals = stackalloc int[4];
        extraParamLocals.Fill(-1);
        if (!isDirect && extraArgUsedMask != 0)
        {
            for (int e = 0; e < 4; e++)
            {
                if ((extraArgUsedMask & (1u << e)) != 0)
                    extraParamLocals[e] = w.DeclareLocal(WasmValType.I64);
            }
        }

        // Allocate Wasm locals for IR locals
        var irLocalIdx = fn.Locals.Length == 0 ? Array.Empty<int>() : new int[fn.Locals.Length];
        for (int l = 0; l < fn.Locals.Length; l++)
            irLocalIdx[l] = w.DeclareLocal(ToWasmType(fn.Locals[l]));

        // Single compact table for SSA values:
        //   >= 0                  -> allocated Wasm local index
        //   < 0 (> Min + 1)       -> ~constDefInstrIdx (constant immediate read directly from instrs[~slot].Imm!)
        //   int.MinValue + 1      -> forwarded directly on top of the Wasm operand stack (zero local!)
        //   int.MinValue          -> unused/undefined (EmitSetDest emits drop)
        const int UnusedSlot = int.MinValue;
        const int StackForwardedSlot = int.MinValue + 1;

        var valLocalIdx = valTypes.Length == 0 ? Array.Empty<int>() : new int[valTypes.Length];
        if (valLocalIdx.Length > 0) Array.Fill(valLocalIdx, UnusedSlot);

        Span<int> useCount = (enableStackForwarding && valTypes.Length > 0)
            ? (valTypes.Length <= 256 ? stackalloc int[valTypes.Length] : new int[valTypes.Length])
            : default;
        if (!useCount.IsEmpty)
        {
            useCount.Clear();
            static void IncUse(Span<int> uc, int v)
            {
                if ((uint)v < (uint)uc.Length) uc[v]++;
            }
            for (int i = 0; i < instrs.Length; i++)
            {
                ref readonly var ins = ref instrs[i];
                switch (ins.Op)
                {
                    case IrOp.StoreLocal:
                        IncUse(useCount, ins.Src1);
                        break;
                    case IrOp.CallLocal:
                    case IrOp.TailCallLocal:
                    case IrOp.CallHelper:
                    {
                        var args = fn.CallArgs[ins.Src0].ArgValueIds;
                        for (int a = 0; a < args.Length; a++)
                            IncUse(useCount, args[a]);
                        break;
                    }
                    case IrOp.Arg: case IrOp.LoadLocal: case IrOp.Label: case IrOp.Jump:
                    case IrOp.ConstI32: case IrOp.ConstI64: case IrOp.ConstF32: case IrOp.ConstF64: case IrOp.ConstNullObj:
                    case IrOp.BufLen: case IrOp.DataLen: case IrOp.CheckFuel: case IrOp.Trap: case IrOp.Nop:
                    case IrOp.ProfileTypeToken:
                        break;
                    case IrOp.BranchIfTrue: case IrOp.BranchIfFalse: case IrOp.GuardTypeToken: case IrOp.Switch: case IrOp.Return:
                    case IrOp.CheckBufWindow:
                    case IrOp.WindowLoadU8: case IrOp.WindowLoadU16: case IrOp.WindowLoadI32: case IrOp.WindowLoadI64:
                    case IrOp.WindowLoadF32: case IrOp.WindowLoadF64: case IrOp.WindowLoadObj:
                    case IrOp.CheckNotNull:
                    case IrOp.ObjLoadTypeToken: case IrOp.CheckExactType:
                    case IrOp.ObjLoadU8: case IrOp.ObjLoadU16: case IrOp.ObjLoadI32: case IrOp.ObjLoadI64:
                    case IrOp.ObjLoadF32: case IrOp.ObjLoadF64: case IrOp.ObjLoadObj:
                        IncUse(useCount, ins.Src0);
                        break;
                    case IrOp.WindowStoreU8: case IrOp.WindowStoreU16: case IrOp.WindowStoreI32: case IrOp.WindowStoreI64:
                    case IrOp.WindowStoreF32: case IrOp.WindowStoreF64: case IrOp.WindowStoreObj:
                    case IrOp.ObjStoreU8: case IrOp.ObjStoreU16: case IrOp.ObjStoreI32: case IrOp.ObjStoreI64:
                    case IrOp.ObjStoreF32: case IrOp.ObjStoreF64: case IrOp.ObjStoreObj:
                    case IrOp.ObjSliceWindow:
                        IncUse(useCount, ins.Src0);
                        IncUse(useCount, ins.Src1);
                        break;
                    default:
                        IncUse(useCount, ins.Src0);
                        IncUse(useCount, ins.Src1);
                        IncUse(useCount, ins.Src2);
                        break;
                }
            }
        }

        bool returnsObjPtr = fn.Signature.ReturnType == IrType.ObjPtr;

        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            if (ins.Dest < 0) continue;

            if (ins.Op is IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)
            {
                valLocalIdx[ins.Dest] = ~i;
                continue;
            }

            if (!useCount.IsEmpty)
            {
                int uses = useCount[ins.Dest];
                if (uses == 0)
                {
                    valLocalIdx[ins.Dest] = UnusedSlot;
                    continue;
                }
                if (uses == 1 && CanForwardProducerOnWasmStack(ins.Op))
                {
                    int nextIdx = i + 1;
                    while (nextIdx < instrs.Length && instrs[nextIdx].Op is IrOp.Nop or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64 or IrOp.ConstNullObj)
                        nextIdx++;
                    if (nextIdx < instrs.Length && ConsumesAsFirstWasmOperand(in instrs[nextIdx], ins.Dest, isDirect, needsRecursionGuard, returnsObjPtr))
                    {
                        valLocalIdx[ins.Dest] = StackForwardedSlot;
                        continue;
                    }
                }
            }

            valLocalIdx[ins.Dest] = w.DeclareLocal(ToWasmType(valTypes[ins.Dest]));
        }

        // Scratch locals (declared lazily only when needed)
        int pcLocal = (hasBackwardEdge && !useStructuredLoops) ? w.DeclareLocal(WasmValType.I32) : -1;
        int tmpI32A = -1, tmpI32B = -1, tmpI32C = -1;
        int tmpI64A = -1, tmpI64B = -1;
        int tmpF32A = -1, tmpF32B = -1;
        int tmpF64A = -1, tmpF64B = -1;

        int GetTmpI32A() => tmpI32A >= 0 ? tmpI32A : (tmpI32A = w.DeclareLocal(WasmValType.I32));
        int GetTmpI32B() => tmpI32B >= 0 ? tmpI32B : (tmpI32B = w.DeclareLocal(WasmValType.I32));
        int GetTmpI32C() => tmpI32C >= 0 ? tmpI32C : (tmpI32C = w.DeclareLocal(WasmValType.I32));
        int GetTmpI64A() => tmpI64A >= 0 ? tmpI64A : (tmpI64A = w.DeclareLocal(WasmValType.I64));
        int GetTmpI64B() => tmpI64B >= 0 ? tmpI64B : (tmpI64B = w.DeclareLocal(WasmValType.I64));
        int GetTmpF32A() => tmpF32A >= 0 ? tmpF32A : (tmpF32A = w.DeclareLocal(WasmValType.F32));
        int GetTmpF32B() => tmpF32B >= 0 ? tmpF32B : (tmpF32B = w.DeclareLocal(WasmValType.F32));
        int GetTmpF64A() => tmpF64A >= 0 ? tmpF64A : (tmpF64A = w.DeclareLocal(WasmValType.F64));
        int GetTmpF64B() => tmpF64B >= 0 ? tmpF64B : (tmpF64B = w.DeclareLocal(WasmValType.F64));

        bool TryGetConstImm(int v, out long imm)
        {
            int slot = valLocalIdx[v];
            if (slot < 0 && slot > StackForwardedSlot)
            {
                imm = instrs[~slot].Imm;
                return true;
            }
            imm = 0;
            return false;
        }

        // --- Helpers ---
        void EmitGetVal(int v)
        {
            int slot = valLocalIdx[v];
            if (slot == StackForwardedSlot)
                return;
            if (slot < 0)
            {
                long imm = instrs[~slot].Imm;
                switch (valTypes[v])
                {
                    case IrType.I32: w.I32Const((int)imm); break;
                    case IrType.I64: w.I64Const(imm); break;
                    case IrType.F32: w.F32ConstBits((int)imm); break;
                    case IrType.F64: w.F64ConstBits(imm); break;
                    case IrType.ObjPtr: w.I32Const((int)imm); break;
                    default: throw new InvalidOperationException();
                }
            }
            else
            {
                w.LocalGet(slot);
            }
        }

        void EmitGetValAsI64(int v)
        {
            EmitGetVal(v);
            switch (valTypes[v])
            {
                case IrType.I32: w.I64ExtendI32S(); break;
                case IrType.I64: break;
                case IrType.F32: w.I32ReinterpretF32(); w.I64ExtendI32U(); break;
                case IrType.F64: w.I64ReinterpretF64(); break;
                case IrType.ObjPtr: w.I64ExtendI32U(); break;
                default: throw new InvalidOperationException();
            }
        }

        void EmitUnpackI64ToType(IrType t)
        {
            switch (t)
            {
                case IrType.I32: w.I32WrapI64(); break;
                case IrType.I64: break;
                case IrType.F32: w.I32WrapI64(); w.F32ReinterpretI32(); break;
                case IrType.F64: w.F64ReinterpretI64(); break;
                case IrType.ObjPtr: w.I32WrapI64(); break;
                default: throw new InvalidOperationException();
            }
        }

        void EmitSetDest(int dest)
        {
            if (dest >= 0)
            {
                int slot = valLocalIdx[dest];
                if (slot == StackForwardedSlot)
                    return;
                if (slot >= 0)
                {
                    w.LocalSet(slot);
                    return;
                }
            }
            w.Drop();
        }

        void EmitDecRecursionDepth()
        {
            if (!needsRecursionGuard) return;
            w.LocalGet(paramCtx);
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetRecursionDepth);
            w.I32Const(1);
            w.I32Sub();
            w.I32Store(CtxOffsetRecursionDepth);
        }

        void EmitTrapAndReturn(TrapKind kind)
        {
            w.LocalGet(paramCtx);
            w.I32Const((int)kind);
            w.I32Store(CtxOffsetTrapCode);
            EmitDecRecursionDepth();
            w.I64Const(0);
            w.Return();
        }

        void EmitCheckTrapAfterHelperCall()
        {
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetTrapCode);
            w.If();
            EmitDecRecursionDepth();
            w.I64Const(0);
            w.Return();
            w.End();
        }

        // Dominating-entry & intra-block immutable buffer metadata check hoisting (100% trap-order preserving).
        ulong entryValidBufMask = 0;
        ulong entryWritableBufMask = 0;
        ulong curValidBufMask = 0;
        ulong curWritableBufMask = 0;
        bool stillInDominatingEntry = true;

        void EmitCheckedBufferExistence(int bufId)
        {
            ulong bit = (uint)bufId < 64 ? (1UL << bufId) : 0UL;
            if (bit == 0 || (curValidBufMask & bit) == 0)
            {
                w.I32Const(bufId);
                w.LocalGet(paramCtx);
                w.I32Load(CtxOffsetBufferCount);
                w.I32GeU();
                w.If();
                EmitTrapAndReturn(TrapKind.InvalidBufferId);
                w.End();
                if (bit != 0)
                {
                    curValidBufMask |= bit;
                    if (stillInDominatingEntry) entryValidBufMask |= bit;
                }
            }
        }

        // Validates buffer access and leaves effective wasm32 address (i32) in destAddrLocal.
        void EmitCheckedBufferAddress(int bufId, int offsetValId, int width, bool isWrite, int destAddrLocal)
        {
            int offLoc = GetTmpI32A();
            int descLoc = GetTmpI32B();

            EmitGetVal(offsetValId);
            w.LocalSet(offLoc);

            EmitCheckedBufferExistence(bufId);

            // desc = ctx->Buffers + bufId * 12
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetBuffers);
            if (bufId != 0)
            {
                w.I32Const(bufId * BufDescSize);
                w.I32Add();
            }
            w.LocalSet(descLoc);

            if (isWrite)
            {
                ulong bit = (uint)bufId < 64 ? (1UL << bufId) : 0UL;
                if (bit == 0 || (curWritableBufMask & bit) == 0)
                {
                    w.LocalGet(descLoc);
                    w.I32Load(BufOffsetFlags);
                    w.I32Const((int)BufferFlags.Writable);
                    w.I32And();
                    w.I32Eqz();
                    w.If();
                    EmitTrapAndReturn(TrapKind.ReadOnlyBuffer);
                    w.End();
                    if (bit != 0)
                    {
                        curWritableBufMask |= bit;
                        if (stillInDominatingEntry) entryWritableBufMask |= bit;
                    }
                }
            }

            // off < 0 || (i64)off + width > (i64)desc.ByteLength -> BufferOutOfBounds
            w.LocalGet(offLoc);
            w.I32Const(0);
            w.I32LtS();
            w.LocalGet(offLoc);
            w.I64ExtendI32S();
            w.I64Const(width);
            w.I64Add();
            w.LocalGet(descLoc);
            w.I32Load(BufOffsetByteLength);
            w.I64ExtendI32S();
            w.I64GtS();
            w.I32Or();
            w.If();
            EmitTrapAndReturn(TrapKind.BufferOutOfBounds);
            w.End();

            // addr = desc.Ptr + off
            w.LocalGet(descLoc);
            w.I32Load(BufOffsetPtr);
            w.LocalGet(offLoc);
            w.I32Add();
            w.LocalSet(destAddrLocal);
        }

        // Validates const data access and leaves effective wasm32 address (i32) in destAddrLocal.
        void EmitCheckedDataAddress(int dataId, int offsetValId, int width, int destAddrLocal)
        {
            int offLoc = GetTmpI32A();
            int descLoc = GetTmpI32B();

            EmitGetVal(offsetValId);
            w.LocalSet(offLoc);

            // (uint)dataId >= (uint)ctx->DataCount -> DataOutOfBounds
            w.I32Const(dataId);
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetDataCount);
            w.I32GeU();
            w.If();
            EmitTrapAndReturn(TrapKind.DataOutOfBounds);
            w.End();

            // desc = ctx->Data + dataId * 12
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetData);
            if (dataId != 0)
            {
                w.I32Const(dataId * DataDescSize);
                w.I32Add();
            }
            w.LocalSet(descLoc);

            // off < 0 || (i64)off + width > (i64)desc.ByteLength -> DataOutOfBounds
            w.LocalGet(offLoc);
            w.I32Const(0);
            w.I32LtS();
            w.LocalGet(offLoc);
            w.I64ExtendI32S();
            w.I64Const(width);
            w.I64Add();
            w.LocalGet(descLoc);
            w.I32Load(DataOffsetByteLength);
            w.I64ExtendI32S();
            w.I64GtS();
            w.I32Or();
            w.If();
            EmitTrapAndReturn(TrapKind.DataOutOfBounds);
            w.End();

            w.LocalGet(descLoc);
            w.I32Load(DataOffsetPtr);
            w.LocalGet(offLoc);
            w.I32Add();
            w.LocalSet(destAddrLocal);
        }

        // --- Prologue: Save incoming ExtraArg4..ExtraArg7 + Recursion guard ---
        if (!isDirect && extraArgUsedMask != 0)
        {
            for (int e = 0; e < 4; e++)
            {
                if (extraParamLocals[e] >= 0)
                {
                    w.LocalGet(paramCtx);
                    w.I64Load(CtxOffsetExtraArgs + (uint)(e * 8));
                    w.LocalSet(extraParamLocals[e]);
                }
            }
        }

        if (needsRecursionGuard)
        {
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetRecursionDepth);
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetMaxRecursionDepth);
            w.I32GeS();
            w.If();
            w.LocalGet(paramCtx);
            w.I32Const((int)TrapKind.StackOverflow);
            w.I32Store(CtxOffsetTrapCode);
            w.I64Const(0);
            w.Return();
            w.End();

            w.LocalGet(paramCtx);
            w.LocalGet(paramCtx);
            w.I32Load(CtxOffsetRecursionDepth);
            w.I32Const(1);
            w.I32Add();
            w.I32Store(CtxOffsetRecursionDepth);
        }

        // --- Control-Flow Framing ---
        int[]? scopeTargets = useStructuredLoops ? new int[blockCount * 2 + 4] : null;
        int scopeTop = 0;

        if (useStructuredLoops)
        {
            for (int b = blockCount - 1; b >= 1; b--)
            {
                if (!isInnerLoopBlock![b])
                {
                    w.Block();
                    scopeTargets![scopeTop++] = b;
                }
            }
        }
        else if (hasBackwardEdge)
        {
            w.Loop();
            for (int b = 0; b < blockCount; b++)
                w.Block();
            w.LocalGet(pcLocal);
            Span<uint> dispatchTargets = blockCount <= 128 ? stackalloc uint[blockCount] : new uint[blockCount];
            for (uint b = 0; b < (uint)blockCount; b++)
                dispatchTargets[(int)b] = b;
            w.BrTable(dispatchTargets, (uint)(blockCount - 1));
            w.End(); // closes $B_0 -> enters Block 0 code
        }
        else if (blockCount > 1)
        {
            for (int b = 1; b < blockCount; b++)
                w.Block();
        }

        int currentBlock = 0;

        uint GetStructuredBranchDepth(int targetBlock)
        {
            int key = targetBlock <= currentBlock ? ~targetBlock : targetBlock;
            for (int d = 0; d < scopeTop; d++)
            {
                if (scopeTargets![scopeTop - 1 - d] == key)
                    return (uint)d;
            }
            throw new InvalidOperationException($"Structured Wasm CFG missing scope for target block {targetBlock} from block {currentBlock}.");
        }

        void EmitJumpToBlock(int targetBlock)
        {
            if (useStructuredLoops)
            {
                w.Br(GetStructuredBranchDepth(targetBlock));
                return;
            }

            if (targetBlock > currentBlock)
            {
                w.Br((uint)(targetBlock - currentBlock - 1));
            }
            else
            {
                uint dispatchDepth = (uint)(blockCount - 1 - currentBlock);
                w.I32Const(targetBlock);
                w.LocalSet(pcLocal);
                w.Br(dispatchDepth);
            }
        }

        void EmitCondBranchOnTopI32(int targetBlock)
        {
            if (useStructuredLoops)
            {
                w.BrIf(GetStructuredBranchDepth(targetBlock));
                return;
            }

            if (targetBlock > currentBlock)
            {
                w.BrIf((uint)(targetBlock - currentBlock - 1));
            }
            else
            {
                uint dispatchDepth = (uint)(blockCount - currentBlock);
                w.If();
                w.I32Const(targetBlock);
                w.LocalSet(pcLocal);
                w.Br(dispatchDepth);
                w.End();
            }
        }

        void EmitCondBranchToBlock(int condValId, bool branchIfTrue, int targetBlock)
        {
            EmitGetVal(condValId);
            if (!branchIfTrue) w.I32Eqz();
            EmitCondBranchOnTopI32(targetBlock);
        }

        // --- Emit IR Instructions ---
        for (int i = 0; i < instrs.Length; i++)
        {
            ref readonly var ins = ref instrs[i];
            switch (ins.Op)
            {
                case IrOp.Nop:
                case IrOp.ConstI32:
                case IrOp.ConstI64:
                case IrOp.ConstF32:
                case IrOp.ConstF64:
                case IrOp.ConstNullObj:
                    break;

                case IrOp.Label:
                    stillInDominatingEntry = false;
                    curValidBufMask = entryValidBufMask;
                    curWritableBufMask = entryWritableBufMask;
                    if (useStructuredLoops)
                    {
                        int nextBlock = labelToBlock[ins.Src0];
                        if (scopeTop > 0 && scopeTargets![scopeTop - 1] < 0)
                        {
                            w.End(); // closes completed loop $L_H
                            scopeTop--;
                        }
                        w.End(); // closes $B_nextBlock
                        scopeTop--;
                        int loopEndBlock = structuredLoopEnd![nextBlock];
                        if (loopEndBlock >= 0)
                        {
                            w.Loop();
                            scopeTargets![scopeTop++] = ~nextBlock;
                            for (int b = loopEndBlock; b >= nextBlock + 1; b--)
                            {
                                w.Block();
                                scopeTargets[scopeTop++] = b;
                            }
                        }
                        currentBlock = nextBlock;
                    }
                    else
                    {
                        w.End();
                        currentBlock = labelToBlock[ins.Src0];
                    }
                    break;

                case IrOp.Arg:
                {
                    if (directKind is DirectAbiKind.F64 or DirectAbiKind.F64Predicate or DirectAbiKind.F32)
                    {
                        w.LocalGet(ins.Src0); // f64 or f32 param 0..3
                        EmitSetDest(ins.Dest);
                    }
                    else if (directKind == DirectAbiKind.Scalar64)
                    {
                        w.LocalGet(ins.Src0); // i64 param 0..3
                        EmitUnpackI64ToType(ins.ResultType);
                        EmitSetDest(ins.Dest);
                    }
                    else
                    {
                        if (ins.Src0 < 4)
                            w.LocalGet(1 + ins.Src0); // i64 param 1..4 (param 0 is ctx)
                        else
                            w.LocalGet(extraParamLocals[ins.Src0 - 4]);
                        EmitUnpackI64ToType(ins.ResultType);
                        EmitSetDest(ins.Dest);
                    }
                    break;
                }

                case IrOp.LoadLocal:
                    w.LocalGet(irLocalIdx[ins.Src0]);
                    EmitSetDest(ins.Dest);
                    break;

                case IrOp.StoreLocal:
                    EmitGetVal(ins.Src1);
                    w.LocalSet(irLocalIdx[ins.Src0]);
                    break;

                // --- I32 ALU ---
                case IrOp.AddI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Add(); EmitSetDest(ins.Dest); break;
                case IrOp.SubI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Sub(); EmitSetDest(ins.Dest); break;
                case IrOp.MulI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Mul(); EmitSetDest(ins.Dest); break;
                case IrOp.NegI32: w.I32Const(0); EmitGetVal(ins.Src0); w.I32Sub(); EmitSetDest(ins.Dest); break;
                case IrOp.AndI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32And(); EmitSetDest(ins.Dest); break;
                case IrOp.OrI32:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Or();  EmitSetDest(ins.Dest); break;
                case IrOp.XorI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Xor(); EmitSetDest(ins.Dest); break;
                case IrOp.ShlI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Shl(); EmitSetDest(ins.Dest); break;
                case IrOp.ShrSI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32ShrS(); EmitSetDest(ins.Dest); break;
                case IrOp.ShrUI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32ShrU(); EmitSetDest(ins.Dest); break;
                case IrOp.ClzI32: EmitGetVal(ins.Src0); w.I32Clz(); EmitSetDest(ins.Dest); break;
                case IrOp.CtzI32: EmitGetVal(ins.Src0); w.I32Ctz(); EmitSetDest(ins.Dest); break;
                case IrOp.PopcntI32: EmitGetVal(ins.Src0); w.I32Popcnt(); EmitSetDest(ins.Dest); break;

                case IrOp.DivSI32:
                case IrOp.RemSI32:
                {
                    if (TryGetConstImm(ins.Src1, out long cDiv32) && (int)cDiv32 != 0 && (int)cDiv32 != -1)
                    {
                        EmitGetVal(ins.Src0);
                        w.I32Const((int)cDiv32);
                        if (ins.Op == IrOp.DivSI32) w.I32DivS(); else w.I32RemS();
                        EmitSetDest(ins.Dest);
                        break;
                    }
                    int a = GetTmpI32A();
                    int b = GetTmpI32B();
                    EmitGetVal(ins.Src0); w.LocalSet(a);
                    EmitGetVal(ins.Src1); w.LocalSet(b);

                    w.LocalGet(b); w.I32Eqz();
                    w.If(); EmitTrapAndReturn(TrapKind.DivideByZero); w.End();

                    w.LocalGet(a); w.I32Const(int.MinValue); w.I32Eq();
                    w.LocalGet(b); w.I32Const(-1); w.I32Eq();
                    w.I32And();
                    w.If(); EmitTrapAndReturn(TrapKind.IntegerOverflow); w.End();

                    w.LocalGet(a); w.LocalGet(b);
                    if (ins.Op == IrOp.DivSI32) w.I32DivS(); else w.I32RemS();
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.DivUI32:
                case IrOp.RemUI32:
                {
                    if (TryGetConstImm(ins.Src1, out long cuDiv32) && (int)cuDiv32 != 0)
                    {
                        EmitGetVal(ins.Src0);
                        w.I32Const((int)cuDiv32);
                        if (ins.Op == IrOp.DivUI32) w.I32DivU(); else w.I32RemU();
                        EmitSetDest(ins.Dest);
                        break;
                    }
                    int a = GetTmpI32A();
                    int b = GetTmpI32B();
                    EmitGetVal(ins.Src0); w.LocalSet(a);
                    EmitGetVal(ins.Src1); w.LocalSet(b);

                    w.LocalGet(b); w.I32Eqz();
                    w.If(); EmitTrapAndReturn(TrapKind.DivideByZero); w.End();

                    w.LocalGet(a); w.LocalGet(b);
                    if (ins.Op == IrOp.DivUI32) w.I32DivU(); else w.I32RemU();
                    EmitSetDest(ins.Dest);
                    break;
                }

                // --- I64 ALU ---
                case IrOp.AddI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Add(); EmitSetDest(ins.Dest); break;
                case IrOp.SubI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Sub(); EmitSetDest(ins.Dest); break;
                case IrOp.MulI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Mul(); EmitSetDest(ins.Dest); break;
                case IrOp.NegI64: w.I64Const(0); EmitGetVal(ins.Src0); w.I64Sub(); EmitSetDest(ins.Dest); break;
                case IrOp.AndI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64And(); EmitSetDest(ins.Dest); break;
                case IrOp.OrI64:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Or();  EmitSetDest(ins.Dest); break;
                case IrOp.XorI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Xor(); EmitSetDest(ins.Dest); break;
                case IrOp.ShlI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Shl(); EmitSetDest(ins.Dest); break;
                case IrOp.ShrSI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64ShrS(); EmitSetDest(ins.Dest); break;
                case IrOp.ShrUI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64ShrU(); EmitSetDest(ins.Dest); break;
                case IrOp.ClzI64: EmitGetVal(ins.Src0); w.I64Clz(); EmitSetDest(ins.Dest); break;
                case IrOp.CtzI64: EmitGetVal(ins.Src0); w.I64Ctz(); EmitSetDest(ins.Dest); break;
                case IrOp.PopcntI64: EmitGetVal(ins.Src0); w.I64Popcnt(); EmitSetDest(ins.Dest); break;

                case IrOp.DivSI64:
                case IrOp.RemSI64:
                {
                    if (TryGetConstImm(ins.Src1, out long cDiv64) && cDiv64 != 0L && cDiv64 != -1L)
                    {
                        EmitGetVal(ins.Src0);
                        w.I64Const(cDiv64);
                        if (ins.Op == IrOp.DivSI64) w.I64DivS(); else w.I64RemS();
                        EmitSetDest(ins.Dest);
                        break;
                    }
                    int a = GetTmpI64A();
                    int b = GetTmpI64B();
                    EmitGetVal(ins.Src0); w.LocalSet(a);
                    EmitGetVal(ins.Src1); w.LocalSet(b);

                    w.LocalGet(b); w.I64Eqz();
                    w.If(); EmitTrapAndReturn(TrapKind.DivideByZero); w.End();

                    w.LocalGet(a); w.I64Const(long.MinValue); w.I64Eq();
                    w.LocalGet(b); w.I64Const(-1); w.I64Eq();
                    w.I32And();
                    w.If(); EmitTrapAndReturn(TrapKind.IntegerOverflow); w.End();

                    w.LocalGet(a); w.LocalGet(b);
                    if (ins.Op == IrOp.DivSI64) w.I64DivS(); else w.I64RemS();
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.DivUI64:
                case IrOp.RemUI64:
                {
                    if (TryGetConstImm(ins.Src1, out long cuDiv64) && cuDiv64 != 0L)
                    {
                        EmitGetVal(ins.Src0);
                        w.I64Const(cuDiv64);
                        if (ins.Op == IrOp.DivUI64) w.I64DivU(); else w.I64RemU();
                        EmitSetDest(ins.Dest);
                        break;
                    }
                    int a = GetTmpI64A();
                    int b = GetTmpI64B();
                    EmitGetVal(ins.Src0); w.LocalSet(a);
                    EmitGetVal(ins.Src1); w.LocalSet(b);

                    w.LocalGet(b); w.I64Eqz();
                    w.If(); EmitTrapAndReturn(TrapKind.DivideByZero); w.End();

                    w.LocalGet(a); w.LocalGet(b);
                    if (ins.Op == IrOp.DivUI64) w.I64DivU(); else w.I64RemU();
                    EmitSetDest(ins.Dest);
                    break;
                }

                // --- F32 ALU & Math ---
                case IrOp.AddF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Add(); EmitSetDest(ins.Dest); break;
                case IrOp.SubF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Sub(); EmitSetDest(ins.Dest); break;
                case IrOp.MulF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Mul(); EmitSetDest(ins.Dest); break;
                case IrOp.DivF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Div(); EmitSetDest(ins.Dest); break;
                case IrOp.NegF32: EmitGetVal(ins.Src0); w.F32Neg(); EmitSetDest(ins.Dest); break;
                case IrOp.SqrtF32: EmitGetVal(ins.Src0); w.F32Sqrt(); EmitSetDest(ins.Dest); break;
                case IrOp.AbsF32: EmitGetVal(ins.Src0); w.F32Abs(); EmitSetDest(ins.Dest); break;
                case IrOp.FloorF32: EmitGetVal(ins.Src0); w.F32Floor(); EmitSetDest(ins.Dest); break;
                case IrOp.CeilF32: EmitGetVal(ins.Src0); w.F32Ceil(); EmitSetDest(ins.Dest); break;
                case IrOp.MinF32:
                {
                    int a = GetTmpF32A(), b = GetTmpF32B();
                    EmitGetVal(ins.Src0); w.LocalTee(a);
                    EmitGetVal(ins.Src1); w.LocalTee(b);
                    w.LocalGet(a); w.LocalGet(b); w.F32Lt();
                    w.Select();
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.MaxF32:
                {
                    int a = GetTmpF32A(), b = GetTmpF32B();
                    EmitGetVal(ins.Src0); w.LocalTee(a);
                    EmitGetVal(ins.Src1); w.LocalTee(b);
                    w.LocalGet(a); w.LocalGet(b); w.F32Gt();
                    w.Select();
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.FmaF32:
                    EmitGetVal(ins.Src0);
                    EmitGetVal(ins.Src1);
                    EmitGetVal(ins.Src2);
                    w.Call(helpers.FmaF32);
                    EmitSetDest(ins.Dest);
                    break;

                // --- F64 ALU & Math ---
                case IrOp.AddF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Add(); EmitSetDest(ins.Dest); break;
                case IrOp.SubF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Sub(); EmitSetDest(ins.Dest); break;
                case IrOp.MulF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Mul(); EmitSetDest(ins.Dest); break;
                case IrOp.DivF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Div(); EmitSetDest(ins.Dest); break;
                case IrOp.NegF64: EmitGetVal(ins.Src0); w.F64Neg(); EmitSetDest(ins.Dest); break;
                case IrOp.SqrtF64: EmitGetVal(ins.Src0); w.F64Sqrt(); EmitSetDest(ins.Dest); break;
                case IrOp.AbsF64: EmitGetVal(ins.Src0); w.F64Abs(); EmitSetDest(ins.Dest); break;
                case IrOp.FloorF64: EmitGetVal(ins.Src0); w.F64Floor(); EmitSetDest(ins.Dest); break;
                case IrOp.CeilF64: EmitGetVal(ins.Src0); w.F64Ceil(); EmitSetDest(ins.Dest); break;

                case IrOp.MinF64:
                {
                    int a = GetTmpF64A(), b = GetTmpF64B();
                    EmitGetVal(ins.Src0); w.LocalTee(a);
                    EmitGetVal(ins.Src1); w.LocalTee(b);
                    w.LocalGet(a); w.LocalGet(b); w.F64Lt();
                    w.Select();
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.MaxF64:
                {
                    int a = GetTmpF64A(), b = GetTmpF64B();
                    EmitGetVal(ins.Src0); w.LocalTee(a);
                    EmitGetVal(ins.Src1); w.LocalTee(b);
                    w.LocalGet(a); w.LocalGet(b); w.F64Gt();
                    w.Select();
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.FmaF64:
                    EmitGetVal(ins.Src0);
                    EmitGetVal(ins.Src1);
                    EmitGetVal(ins.Src2);
                    w.Call(helpers.MathImports![GetMathImportSlot(IrOp.FmaF64)]);
                    EmitSetDest(ins.Dest);
                    break;

                // --- Transcendentals (JS Math.* imports) ---
                case IrOp.SinF64: case IrOp.CosF64: case IrOp.TanF64:
                case IrOp.AsinF64: case IrOp.AcosF64: case IrOp.AtanF64:
                case IrOp.SinhF64: case IrOp.CoshF64: case IrOp.TanhF64:
                case IrOp.ExpF64: case IrOp.LogF64: case IrOp.Log10F64: case IrOp.Log2F64:
                    EmitGetVal(ins.Src0);
                    w.Call(helpers.MathImports![GetMathImportSlot(ins.Op)]);
                    EmitSetDest(ins.Dest);
                    break;

                case IrOp.PowF64:
                case IrOp.Atan2F64:
                    EmitGetVal(ins.Src0);
                    EmitGetVal(ins.Src1);
                    w.Call(helpers.MathImports![GetMathImportSlot(ins.Op)]);
                    EmitSetDest(ins.Dest);
                    break;

                // --- Branchless Select (Wasm select pops [trueVal, falseVal, cond]) ---
                case IrOp.SelectI32:
                case IrOp.SelectI64:
                case IrOp.SelectF32:
                case IrOp.SelectF64:
                case IrOp.SelectObj:
                    EmitGetVal(ins.Src1);
                    EmitGetVal(ins.Src2);
                    EmitGetVal(ins.Src0);
                    w.Select();
                    EmitSetDest(ins.Dest);
                    break;

                // --- Conversions & Bitcasts ---
                case IrOp.I32ToI64: EmitGetVal(ins.Src0); w.I64ExtendI32S(); EmitSetDest(ins.Dest); break;
                case IrOp.I32ToI64U: EmitGetVal(ins.Src0); w.I64ExtendI32U(); EmitSetDest(ins.Dest); break;
                case IrOp.I64ToI32: EmitGetVal(ins.Src0); w.I32WrapI64(); EmitSetDest(ins.Dest); break;
                case IrOp.I32ToF32: EmitGetVal(ins.Src0); w.F32ConvertI32S(); EmitSetDest(ins.Dest); break;
                case IrOp.I64ToF32: EmitGetVal(ins.Src0); w.F32ConvertI64S(); EmitSetDest(ins.Dest); break;
                case IrOp.F32ToI32: EmitGetVal(ins.Src0); w.I32TruncSatF32S(); EmitSetDest(ins.Dest); break;
                case IrOp.F32ToI64: EmitGetVal(ins.Src0); w.I64TruncSatF32S(); EmitSetDest(ins.Dest); break;
                case IrOp.F32ToF64: EmitGetVal(ins.Src0); w.F64PromoteF32(); EmitSetDest(ins.Dest); break;
                case IrOp.F64ToF32: EmitGetVal(ins.Src0); w.F32DemoteF64(); EmitSetDest(ins.Dest); break;
                case IrOp.BitCastI32ToF32: EmitGetVal(ins.Src0); w.F32ReinterpretI32(); EmitSetDest(ins.Dest); break;
                case IrOp.BitCastF32ToI32: EmitGetVal(ins.Src0); w.I32ReinterpretF32(); EmitSetDest(ins.Dest); break;
                case IrOp.I32ToF64: EmitGetVal(ins.Src0); w.F64ConvertI32S(); EmitSetDest(ins.Dest); break;
                case IrOp.I64ToF64: EmitGetVal(ins.Src0); w.F64ConvertI64S(); EmitSetDest(ins.Dest); break;
                case IrOp.F64ToI32: EmitGetVal(ins.Src0); w.I32TruncSatF64S(); EmitSetDest(ins.Dest); break;
                case IrOp.F64ToI64: EmitGetVal(ins.Src0); w.I64TruncSatF64S(); EmitSetDest(ins.Dest); break;
                case IrOp.BitCastI64ToF64: EmitGetVal(ins.Src0); w.F64ReinterpretI64(); EmitSetDest(ins.Dest); break;
                case IrOp.BitCastF64ToI64: EmitGetVal(ins.Src0); w.I64ReinterpretF64(); EmitSetDest(ins.Dest); break;

                // --- Comparisons ---
                case IrOp.EqI32:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Eq();  EmitSetDest(ins.Dest); break;
                case IrOp.NeI32:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Ne();  EmitSetDest(ins.Dest); break;
                case IrOp.LtSI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32LtS(); EmitSetDest(ins.Dest); break;
                case IrOp.LeSI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32LeS(); EmitSetDest(ins.Dest); break;
                case IrOp.GtSI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32GtS(); EmitSetDest(ins.Dest); break;
                case IrOp.GeSI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32GeS(); EmitSetDest(ins.Dest); break;
                case IrOp.LtUI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32LtU(); EmitSetDest(ins.Dest); break;
                case IrOp.LeUI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32LeU(); EmitSetDest(ins.Dest); break;
                case IrOp.GtUI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32GtU(); EmitSetDest(ins.Dest); break;
                case IrOp.GeUI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32GeU(); EmitSetDest(ins.Dest); break;

                case IrOp.EqI64:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Eq();  EmitSetDest(ins.Dest); break;
                case IrOp.NeI64:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Ne();  EmitSetDest(ins.Dest); break;
                case IrOp.LtSI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64LtS(); EmitSetDest(ins.Dest); break;
                case IrOp.LeSI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64LeS(); EmitSetDest(ins.Dest); break;
                case IrOp.GtSI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64GtS(); EmitSetDest(ins.Dest); break;
                case IrOp.GeSI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64GeS(); EmitSetDest(ins.Dest); break;
                case IrOp.LtUI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64LtU(); EmitSetDest(ins.Dest); break;
                case IrOp.LeUI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64LeU(); EmitSetDest(ins.Dest); break;
                case IrOp.GtUI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64GtU(); EmitSetDest(ins.Dest); break;
                case IrOp.GeUI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64GeU(); EmitSetDest(ins.Dest); break;

                case IrOp.EqF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Eq(); EmitSetDest(ins.Dest); break;
                case IrOp.NeF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Ne(); EmitSetDest(ins.Dest); break;
                case IrOp.LtF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Lt(); EmitSetDest(ins.Dest); break;
                case IrOp.LeF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Le(); EmitSetDest(ins.Dest); break;
                case IrOp.GtF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Gt(); EmitSetDest(ins.Dest); break;
                case IrOp.GeF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Ge(); EmitSetDest(ins.Dest); break;

                case IrOp.EqF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Eq(); EmitSetDest(ins.Dest); break;
                case IrOp.NeF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Ne(); EmitSetDest(ins.Dest); break;
                case IrOp.LtF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Lt(); EmitSetDest(ins.Dest); break;
                case IrOp.LeF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Le(); EmitSetDest(ins.Dest); break;
                case IrOp.GtF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Gt(); EmitSetDest(ins.Dest); break;
                case IrOp.GeF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Ge(); EmitSetDest(ins.Dest); break;

                case IrOp.EqObj: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Eq(); EmitSetDest(ins.Dest); break;
                case IrOp.NeObj: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Ne(); EmitSetDest(ins.Dest); break;

                // --- Bounds-Checked Buffers ---
                case IrOp.BufLen:
                {
                    EmitCheckedBufferExistence(ins.Aux);
                    w.LocalGet(paramCtx);
                    w.I32Load(CtxOffsetBuffers);
                    w.I32Load((uint)(ins.Aux * BufDescSize) + BufOffsetByteLength);
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.BufLoadU8:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 1, false, addr);
                    w.LocalGet(addr); w.I32Load8U(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.BufLoadU16:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 2, false, addr);
                    w.LocalGet(addr); w.I32Load16U(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.BufLoadI32:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 4, false, addr);
                    w.LocalGet(addr); w.I32Load(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.BufLoadI64:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 8, false, addr);
                    w.LocalGet(addr); w.I64Load(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.BufLoadF32:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 4, false, addr);
                    w.LocalGet(addr); w.F32Load(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.BufLoadF64:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 8, false, addr);
                    w.LocalGet(addr); w.F64Load(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.BufStoreU8:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 1, true, addr);
                    w.LocalGet(addr); EmitGetVal(ins.Src1); w.I32Store8();
                    break;
                }
                case IrOp.BufStoreU16:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 2, true, addr);
                    w.LocalGet(addr); EmitGetVal(ins.Src1); w.I32Store16();
                    break;
                }
                case IrOp.BufStoreI32:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 4, true, addr);
                    w.LocalGet(addr); EmitGetVal(ins.Src1); w.I32Store();
                    break;
                }
                case IrOp.BufStoreI64:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 8, true, addr);
                    w.LocalGet(addr); EmitGetVal(ins.Src1); w.I64Store();
                    break;
                }
                case IrOp.BufStoreF32:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 4, true, addr);
                    w.LocalGet(addr); EmitGetVal(ins.Src1); w.F32Store();
                    break;
                }
                case IrOp.BufStoreF64:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, 8, true, addr);
                    w.LocalGet(addr); EmitGetVal(ins.Src1); w.F64Store();
                    break;
                }

                // --- Hoisted Buffer Windows ---
                case IrOp.CheckBufWindow:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedBufferAddress(ins.Aux, ins.Src0, (int)ins.Imm, ins.Src1 != 0, addr);
                    w.LocalGet(addr);
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.WindowLoadU8:  EmitGetVal(ins.Src0); w.I32Load8U((uint)ins.Imm);  EmitSetDest(ins.Dest); break;
                case IrOp.WindowLoadU16: EmitGetVal(ins.Src0); w.I32Load16U((uint)ins.Imm); EmitSetDest(ins.Dest); break;
                case IrOp.WindowLoadI32: EmitGetVal(ins.Src0); w.I32Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.WindowLoadI64: EmitGetVal(ins.Src0); w.I64Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.WindowLoadF32: EmitGetVal(ins.Src0); w.F32Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.WindowLoadF64: EmitGetVal(ins.Src0); w.F64Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.WindowLoadObj: EmitGetVal(ins.Src0); w.I32Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.WindowStoreU8:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store8((uint)ins.Imm);  break;
                case IrOp.WindowStoreU16: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store16((uint)ins.Imm); break;
                case IrOp.WindowStoreI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store((uint)ins.Imm);   break;
                case IrOp.WindowStoreI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Store((uint)ins.Imm);   break;
                case IrOp.WindowStoreF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Store((uint)ins.Imm);   break;
                case IrOp.WindowStoreF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Store((uint)ins.Imm);   break;
                case IrOp.WindowStoreObj: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store((uint)ins.Imm);   break;

                // --- Managed Object Access (Phase 2) ---
                case IrOp.CheckNotNull:
                {
                    int objLoc = GetTmpI32A();
                    EmitGetVal(ins.Src0);
                    w.LocalTee(objLoc);
                    w.I32Eqz();
                    w.If();
                    EmitTrapAndReturn(TrapKind.NullReference);
                    w.End();
                    w.LocalGet(objLoc);
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.ObjLoadTypeToken:
                    EmitGetVal(ins.Src0);
                    w.I64Load((uint)Math.Max(0, ClrObjectLayout.TypeTokenOffset));
                    EmitSetDest(ins.Dest);
                    break;
                case IrOp.CheckExactType:
                {
                    int objLoc = GetTmpI32A();
                    EmitGetVal(ins.Src0);
                    w.LocalTee(objLoc);
                    w.I64Load((uint)Math.Max(0, ClrObjectLayout.TypeTokenOffset));
                    w.I64Const(ins.Imm);
                    w.I64Ne();
                    w.If();
                    EmitTrapAndReturn(TrapKind.TypeMismatch);
                    w.End();
                    w.LocalGet(objLoc);
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.GuardTypeToken:
                {
                    stillInDominatingEntry = false;
                    EmitGetVal(ins.Src0);
                    w.I64Load((uint)Math.Max(0, ClrObjectLayout.TypeTokenOffset));
                    w.I64Const(ins.Imm);
                    w.I64Ne();
                    EmitCondBranchOnTopI32(labelToBlock[ins.Src1]);
                    break;
                }
                case IrOp.ProfileTypeToken:
                    break;
                case IrOp.ObjLoadU8:  EmitGetVal(ins.Src0); w.I32Load8U((uint)ins.Imm);  EmitSetDest(ins.Dest); break;
                case IrOp.ObjLoadU16: EmitGetVal(ins.Src0); w.I32Load16U((uint)ins.Imm); EmitSetDest(ins.Dest); break;
                case IrOp.ObjLoadI32: EmitGetVal(ins.Src0); w.I32Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.ObjLoadI64: EmitGetVal(ins.Src0); w.I64Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.ObjLoadF32: EmitGetVal(ins.Src0); w.F32Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.ObjLoadF64: EmitGetVal(ins.Src0); w.F64Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.ObjLoadObj: EmitGetVal(ins.Src0); w.I32Load((uint)ins.Imm);    EmitSetDest(ins.Dest); break;
                case IrOp.ObjStoreU8:  EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store8((uint)ins.Imm);  break;
                case IrOp.ObjStoreU16: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store16((uint)ins.Imm); break;
                case IrOp.ObjStoreI32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store((uint)ins.Imm);   break;
                case IrOp.ObjStoreI64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I64Store((uint)ins.Imm);   break;
                case IrOp.ObjStoreF32: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F32Store((uint)ins.Imm);   break;
                case IrOp.ObjStoreF64: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.F64Store((uint)ins.Imm);   break;
                case IrOp.ObjStoreObj: EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); w.I32Store((uint)ins.Imm);   break;
                case IrOp.ObjSliceWindow:
                {
                    ClrObjectLayout.UnpackSliceOffsets(ins.Imm, out int lenOff, out int dataOff);
                    ClrObjectLayout.UnpackSliceMeta(ins.Src2, out int elemSize, out _, out _);
                    int sliceCount = ins.Aux;

                    int objLoc = GetTmpI32A();
                    int idxLoc = GetTmpI32B();
                    EmitGetVal(ins.Src0);
                    w.LocalSet(objLoc);
                    EmitGetVal(ins.Src1);
                    w.LocalSet(idxLoc);

                    if (sliceCount == 1)
                    {
                        w.LocalGet(idxLoc);
                        w.LocalGet(objLoc);
                        w.I32Load((uint)lenOff);
                        w.I32GeU();
                        w.If();
                        EmitTrapAndReturn(TrapKind.BufferOutOfBounds);
                        w.End();
                    }
                    else
                    {
                        w.LocalGet(idxLoc);
                        w.I64ExtendI32U();
                        w.I64Const(sliceCount);
                        w.I64Add();
                        w.LocalGet(objLoc);
                        w.I32Load((uint)lenOff);
                        w.I64ExtendI32U();
                        w.I64GtU();
                        w.If();
                        EmitTrapAndReturn(TrapKind.BufferOutOfBounds);
                        w.End();
                    }

                    w.LocalGet(objLoc);
                    if (dataOff != 0)
                    {
                        w.I32Const(dataOff);
                        w.I32Add();
                    }
                    w.LocalGet(idxLoc);
                    if (elemSize != 1)
                    {
                        w.I32Const(elemSize);
                        w.I32Mul();
                    }
                    w.I32Add();
                    EmitSetDest(ins.Dest);
                    break;
                }

                // --- Read-Only Constant Data ---
                case IrOp.DataLen:
                {
                    w.I32Const(ins.Aux);
                    w.LocalGet(paramCtx);
                    w.I32Load(CtxOffsetDataCount);
                    w.I32GeU();
                    w.If(); EmitTrapAndReturn(TrapKind.DataOutOfBounds); w.End();

                    w.LocalGet(paramCtx);
                    w.I32Load(CtxOffsetData);
                    w.I32Load((uint)(ins.Aux * DataDescSize) + DataOffsetByteLength);
                    EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.DataLoadU8:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedDataAddress(ins.Aux, ins.Src0, 1, addr);
                    w.LocalGet(addr); w.I32Load8U(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.DataLoadU16:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedDataAddress(ins.Aux, ins.Src0, 2, addr);
                    w.LocalGet(addr); w.I32Load16U(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.DataLoadI64:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedDataAddress(ins.Aux, ins.Src0, 8, addr);
                    w.LocalGet(addr); w.I64Load(); EmitSetDest(ins.Dest);
                    break;
                }
                case IrOp.DataLoadF32:
                {
                    int addr = GetTmpI32C();
                    EmitCheckedDataAddress(ins.Aux, ins.Src0, 4, addr);
                    w.LocalGet(addr); w.F32Load(); EmitSetDest(ins.Dest);
                    break;
                }

                // --- High-Level Bulk Copy & SIMD128 Scan Intrinsics ---
                case IrOp.CopyDataToBuf:
                {
                    int bufId = (int)(ins.Imm & 0xFFFFFFFF);
                    int dataId = (int)((ulong)ins.Imm >> 32);
                    w.LocalGet(paramCtx);
                    w.I32Const(bufId);
                    w.I32Const(dataId);
                    EmitGetVal(ins.Src0);
                    EmitGetVal(ins.Src1);
                    EmitGetVal(ins.Src2);
                    w.Call(helpers.CopyData);
                    EmitCheckTrapAfterHelperCall();
                    break;
                }
                case IrOp.MatchBytes:
                {
                    int bufId = (int)(ins.Imm & 0xFFFFFFFF);
                    int dataId = (int)((ulong)ins.Imm >> 32);
                    w.LocalGet(paramCtx);
                    w.I32Const(bufId);
                    w.I32Const(dataId);
                    EmitGetVal(ins.Src0);
                    EmitGetVal(ins.Src1);
                    EmitGetVal(ins.Src2);
                    w.Call(helpers.MatchBytes);
                    EmitSetDest(ins.Dest);
                    EmitCheckTrapAfterHelperCall();
                    break;
                }
                case IrOp.FindCharU16:
                    w.LocalGet(paramCtx); w.I32Const(ins.Aux); EmitGetVal(ins.Src0); EmitGetVal(ins.Src1);
                    w.Call(helpers.FindCharU16); EmitSetDest(ins.Dest); EmitCheckTrapAfterHelperCall();
                    break;
                case IrOp.FindCharRangeU16:
                    w.LocalGet(paramCtx); w.I32Const(ins.Aux); EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); EmitGetVal(ins.Src2);
                    w.Call(helpers.FindCharRangeU16); EmitSetDest(ins.Dest); EmitCheckTrapAfterHelperCall();
                    break;
                case IrOp.FindCharBitmapU16:
                    w.LocalGet(paramCtx); w.I32Const(ins.Aux); EmitGetVal(ins.Src0); w.I32Const((int)ins.Imm);
                    w.Call(helpers.FindCharBitmapU16); EmitSetDest(ins.Dest); EmitCheckTrapAfterHelperCall();
                    break;
                case IrOp.SkipCharRangeU16:
                    w.LocalGet(paramCtx); w.I32Const(ins.Aux); EmitGetVal(ins.Src0); EmitGetVal(ins.Src1); EmitGetVal(ins.Src2);
                    w.Call(helpers.SkipCharRangeU16); EmitSetDest(ins.Dest); EmitCheckTrapAfterHelperCall();
                    break;
                case IrOp.SkipCharBitmapU16:
                    w.LocalGet(paramCtx); w.I32Const(ins.Aux); EmitGetVal(ins.Src0); w.I32Const((int)ins.Imm);
                    w.Call(helpers.SkipCharBitmapU16); EmitSetDest(ins.Dest); EmitCheckTrapAfterHelperCall();
                    break;
                case IrOp.FindByteU8:
                    w.LocalGet(paramCtx); w.I32Const(ins.Aux); EmitGetVal(ins.Src0); EmitGetVal(ins.Src1);
                    w.Call(helpers.FindByteU8); EmitSetDest(ins.Dest); EmitCheckTrapAfterHelperCall();
                    break;

                // --- Control Flow ---
                case IrOp.Jump:
                    stillInDominatingEntry = false;
                    EmitJumpToBlock(labelToBlock[ins.Src0]);
                    break;

                case IrOp.BranchIfTrue:
                    stillInDominatingEntry = false;
                    EmitCondBranchToBlock(ins.Src0, branchIfTrue: true, labelToBlock[ins.Src1]);
                    break;

                case IrOp.BranchIfFalse:
                    stillInDominatingEntry = false;
                    EmitCondBranchToBlock(ins.Src0, branchIfTrue: false, labelToBlock[ins.Src1]);
                    break;

                case IrOp.Switch:
                {
                    stillInDominatingEntry = false;
                    var tbl = fn.SwitchTables[ins.Aux];
                    var targets = tbl.TargetLabels;
                    int defBlock = labelToBlock[tbl.DefaultLabel];

                    if (useStructuredLoops)
                    {
                        Span<uint> depths = targets.Length <= 128 ? stackalloc uint[targets.Length] : new uint[targets.Length];
                        for (int k = 0; k < targets.Length; k++)
                            depths[k] = GetStructuredBranchDepth(labelToBlock[targets[k]]);
                        EmitGetVal(ins.Src0);
                        w.BrTable(depths, GetStructuredBranchDepth(defBlock));
                        break;
                    }

                    bool allForward = defBlock > currentBlock;
                    if (allForward)
                    {
                        for (int t = 0; t < targets.Length; t++)
                        {
                            if (labelToBlock[targets[t]] <= currentBlock) { allForward = false; break; }
                        }
                    }

                    if (allForward)
                    {
                        Span<uint> depths = targets.Length <= 128 ? stackalloc uint[targets.Length] : new uint[targets.Length];
                        for (int k = 0; k < targets.Length; k++)
                            depths[k] = (uint)(labelToBlock[targets[k]] - currentBlock - 1);
                        EmitGetVal(ins.Src0);
                        w.BrTable(depths, (uint)(defBlock - currentBlock - 1));
                    }
                    else
                    {
                        int m = targets.Length;
                        uint dispatchDepth = (uint)(blockCount - 1 - currentBlock);
                        w.Block(); // $sw_done
                        w.Block(); // $sw_def
                        for (int k = 0; k < m; k++) w.Block();
                        Span<uint> caseDepths = m <= 128 ? stackalloc uint[m] : new uint[m];
                        for (uint k = 0; k < (uint)m; k++) caseDepths[(int)k] = k;
                        EmitGetVal(ins.Src0);
                        w.BrTable(caseDepths, (uint)m);
                        for (int k = 0; k < m; k++)
                        {
                            w.End(); // closes $sw_k
                            w.I32Const(labelToBlock[targets[k]]);
                            w.LocalSet(pcLocal);
                            w.Br((uint)(m - k)); // exits $sw_done
                        }
                        w.End(); // closes $sw_def
                        w.I32Const(defBlock);
                        w.LocalSet(pcLocal);
                        w.End(); // closes $sw_done
                        w.Br(dispatchDepth);
                    }
                    break;
                }

                case IrOp.CheckFuel:
                {
                    int fuelLoc = GetTmpI64A();
                    w.LocalGet(paramCtx);
                    w.I64Load(CtxOffsetFuel);
                    w.I64Const(ins.Imm);
                    w.I64Sub();
                    w.LocalTee(fuelLoc);
                    w.LocalGet(paramCtx);
                    w.LocalGet(fuelLoc);
                    w.I64Store(CtxOffsetFuel);
                    w.I64Const(0);
                    w.I64LeS();
                    w.If();
                    EmitTrapAndReturn(TrapKind.FuelExhausted);
                    w.End();
                    break;
                }

                case IrOp.Trap:
                    stillInDominatingEntry = false;
                    EmitTrapAndReturn((TrapKind)ins.Imm);
                    break;

                case IrOp.Return:
                {
                    stillInDominatingEntry = false;
                    if (directKind is DirectAbiKind.F64 or DirectAbiKind.F64Predicate or DirectAbiKind.F32)
                    {
                        EmitGetVal(ins.Src0);
                        w.Return();
                    }
                    else if (directKind == DirectAbiKind.Scalar64)
                    {
                        if (ins.Src0 >= 0) EmitGetValAsI64(ins.Src0);
                        else w.I64Const(0);
                        w.Return();
                    }
                    else
                    {
                        EmitDecRecursionDepth();
                        if (ins.Src0 >= 0)
                        {
                            if (returnsObjPtr)
                            {
                                int retObjLoc = GetTmpI32A();
                                int slotLoc = GetTmpI32B();
                                EmitGetVal(ins.Src0);
                                w.LocalSet(retObjLoc);

                                w.LocalGet(paramCtx);
                                w.I32Load(CtxOffsetReturnObjectSlot);
                                w.LocalTee(slotLoc);
                                w.If();
                                w.LocalGet(slotLoc);
                                w.LocalGet(retObjLoc);
                                w.I32Store();
                                w.End();

                                w.LocalGet(retObjLoc);
                                w.I64ExtendI32U();
                            }
                            else
                            {
                                EmitGetValAsI64(ins.Src0);
                            }
                        }
                        else w.I64Const(0);
                        w.Return();
                    }
                    break;
                }

                // --- Calls & WebAssembly 2.0 Tail Calls (return_call) ---
                case IrOp.CallLocal:
                {
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    for (int a = 4; a < argIds.Length; a++)
                    {
                        w.LocalGet(paramCtx);
                        EmitGetValAsI64(argIds[a]);
                        w.I64Store(CtxOffsetExtraArgs + (uint)((a - 4) * 8));
                    }
                    w.LocalGet(paramCtx);
                    for (int a = 0; a < 4; a++)
                    {
                        if (a < argIds.Length) EmitGetValAsI64(argIds[a]);
                        else w.I64Const(0);
                    }
                    w.Call(helpers.StdFuncIndices[ins.Aux]);

                    if (ins.Dest >= 0)
                    {
                        EmitUnpackI64ToType(ins.ResultType);
                        EmitSetDest(ins.Dest);
                    }
                    else
                    {
                        w.Drop();
                    }

                    EmitCheckTrapAfterHelperCall();
                    break;
                }

                case IrOp.TailCallLocal:
                {
                    stillInDominatingEntry = false;
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    if (ins.Imm > 0)
                    {
                        int fuelLoc = GetTmpI64A();
                        w.LocalGet(paramCtx);
                        w.I64Load(CtxOffsetFuel);
                        w.I64Const(ins.Imm);
                        w.I64Sub();
                        w.LocalTee(fuelLoc);
                        w.LocalGet(paramCtx);
                        w.LocalGet(fuelLoc);
                        w.I64Store(CtxOffsetFuel);
                        w.I64Const(0);
                        w.I64LeS();
                        w.If();
                        EmitTrapAndReturn(TrapKind.FuelExhausted);
                        w.End();
                    }

                    for (int a = 4; a < argIds.Length; a++)
                    {
                        w.LocalGet(paramCtx);
                        EmitGetValAsI64(argIds[a]);
                        w.I64Store(CtxOffsetExtraArgs + (uint)((a - 4) * 8));
                    }

                    EmitDecRecursionDepth();

                    w.LocalGet(paramCtx);
                    for (int a = 0; a < 4; a++)
                    {
                        if (a < argIds.Length) EmitGetValAsI64(argIds[a]);
                        else w.I64Const(0);
                    }
                    w.ReturnCall(helpers.StdFuncIndices[ins.Aux]);
                    break;
                }

                case IrOp.CallHelper:
                {
                    var argIds = fn.CallArgs[ins.Src0].ArgValueIds;
                    for (int a = 4; a < argIds.Length; a++)
                    {
                        w.LocalGet(paramCtx);
                        EmitGetValAsI64(argIds[a]);
                        w.I64Store(CtxOffsetExtraArgs + (uint)((a - 4) * 8));
                    }
                    w.LocalGet(paramCtx);
                    w.I32Const(ins.Aux);
                    w.I32Const(argIds.Length);
                    for (int a = 0; a < 4; a++)
                    {
                        if (a < argIds.Length) EmitGetValAsI64(argIds[a]);
                        else w.I64Const(0);
                    }
                    w.Call(helpers.CallHelperImport);

                    if (ins.Dest >= 0)
                    {
                        EmitUnpackI64ToType(ins.ResultType);
                        EmitSetDest(ins.Dest);
                    }
                    else
                    {
                        w.Drop();
                    }

                    EmitCheckTrapAfterHelperCall();
                    break;
                }

                default:
                    throw new NotSupportedException($"Opcode {ins.Op} is not supported in WasmBaselineCompiler.");
            }
        }

        if (useStructuredLoops)
        {
            while (scopeTop > 0)
            {
                w.End();
                scopeTop--;
            }
        }
        else if (hasBackwardEdge)
        {
            w.End(); // closes $dispatch loop
        }

        w.Unreachable();
        return w;
    }

    // --- Pure Native Wasm Internal Intrinsics (SIMD128 + Round-to-Odd FMA32) ---

    // Exact 0-ulp single-rounding IEEE-754 FmaF32 via Boldo-Melquiond round-to-odd in f64 (zero JS crossing!).
    private static WasmFuncBodyWriter EmitFmaF32Helper()
    {
        var w = new WasmFuncBodyWriter(3, estimatedBodyBytes: 160, estimatedLocals: 6);
        int p = w.DeclareLocal(WasmValType.F64);
        int dc = w.DeclareLocal(WasmValType.F64);
        int s = w.DeclareLocal(WasmValType.F64);
        int pPrime = w.DeclareLocal(WasmValType.F64);
        int err = w.DeclareLocal(WasmValType.F64);
        int sBits = w.DeclareLocal(WasmValType.I64);

        // p = (f64)a * (f64)b (100% exact in 53-bit f64!)
        w.LocalGet(0); w.F64PromoteF32();
        w.LocalGet(1); w.F64PromoteF32();
        w.F64Mul();
        w.LocalTee(p);

        // s = p + dc
        w.LocalGet(2); w.F64PromoteF32();
        w.LocalTee(dc);
        w.F64Add();
        w.LocalTee(s);
        w.I64ReinterpretF64();
        w.LocalSet(sBits);

        // If s is finite ((sBits & 0x7FF0_0000_0000_0000) != 0x7FF0_0000_0000_0000) and even ((sBits & 1) == 0):
        w.LocalGet(sBits);
        w.I64Const(0x7FF0_0000_0000_0000L);
        w.I64And();
        w.I64Const(0x7FF0_0000_0000_0000L);
        w.I64Ne();
        w.LocalGet(sBits);
        w.I64Const(1);
        w.I64And();
        w.I64Eqz();
        w.I32And();
        w.If();
        {
            // Knuth TwoSum error: err = (p - (s - dc)) + (dc - (s - (s - dc)))
            w.LocalGet(s); w.LocalGet(dc); w.F64Sub(); w.LocalSet(pPrime);
            w.LocalGet(p); w.LocalGet(pPrime); w.F64Sub();
            w.LocalGet(dc); w.LocalGet(s); w.LocalGet(pPrime); w.F64Sub(); w.F64Sub();
            w.F64Add();
            w.LocalTee(err);
            w.F64ConstBits(0);
            w.F64Ne();
            w.If();
            {
                // Adjust sBits by +1 if err and s share sign, else -1 (round-to-odd)
                w.LocalGet(sBits);
                w.I64Const(1);
                w.I64Const(-1);
                w.LocalGet(err); w.I64ReinterpretF64();
                w.LocalGet(sBits);
                w.I64Xor();
                w.I64Const(0);
                w.I64GeS();
                w.Select();
                w.I64Add();
                w.F64ReinterpretI64();
                w.F32DemoteF64();
                w.Return();
            }
            w.End();
        }
        w.End();

        w.LocalGet(s);
        w.F32DemoteF64();
        return w;
    }

    private static WasmFuncBodyWriter EmitCopyDataHelper()
    {
        var w = new WasmFuncBodyWriter(6, estimatedBodyBytes: 192, estimatedLocals: 2);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int dataDesc = w.DeclareLocal(WasmValType.I32);

        void Trap(TrapKind k) { w.LocalGet(0); w.I32Const((int)k); w.I32Store(CtxOffsetTrapCode); w.Return(); }

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); Trap(TrapKind.InvalidBufferId); w.End();

        w.LocalGet(2); w.LocalGet(0); w.I32Load(CtxOffsetDataCount); w.I32GeU();
        w.If(); Trap(TrapKind.DataOutOfBounds); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(0); w.I32Load(CtxOffsetData); w.LocalGet(2); w.I32Const(DataDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(dataDesc);

        w.LocalGet(bufDesc); w.I32Load(BufOffsetFlags); w.I32Const((int)BufferFlags.Writable); w.I32And(); w.I32Eqz();
        w.If(); Trap(TrapKind.ReadOnlyBuffer); w.End();

        w.LocalGet(5); w.I32Const(0); w.I32LtS();
        w.LocalGet(3); w.I32Const(0); w.I32LtS(); w.I32Or();
        w.LocalGet(3); w.I64ExtendI32S(); w.LocalGet(5); w.I64ExtendI32S(); w.I64Add();
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.I64ExtendI32S(); w.I64GtS(); w.I32Or();
        w.If(); Trap(TrapKind.BufferOutOfBounds); w.End();

        w.LocalGet(4); w.I32Const(0); w.I32LtS();
        w.LocalGet(4); w.I64ExtendI32S(); w.LocalGet(5); w.I64ExtendI32S(); w.I64Add();
        w.LocalGet(dataDesc); w.I32Load(DataOffsetByteLength); w.I64ExtendI32S(); w.I64GtS(); w.I32Or();
        w.If(); Trap(TrapKind.DataOutOfBounds); w.End();

        w.LocalGet(5); w.I32Eqz();
        w.If(); w.Return(); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalGet(3); w.I32Add();
        w.LocalGet(dataDesc); w.I32Load(DataOffsetPtr); w.LocalGet(4); w.I32Add();
        w.LocalGet(5);
        w.MemoryCopy();
        return w;
    }

    private static WasmFuncBodyWriter EmitMatchBytesHelper()
    {
        var w = new WasmFuncBodyWriter(6, estimatedBodyBytes: 288, estimatedLocals: 5);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int dataDesc = w.DeclareLocal(WasmValType.I32);
        int pA = w.DeclareLocal(WasmValType.I32);
        int pB = w.DeclareLocal(WasmValType.I32);
        int rem = w.DeclareLocal(WasmValType.I32);

        void Trap(TrapKind k) { w.LocalGet(0); w.I32Const((int)k); w.I32Store(CtxOffsetTrapCode); w.I32Const(0); w.Return(); }

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); Trap(TrapKind.InvalidBufferId); w.End();

        w.LocalGet(2); w.LocalGet(0); w.I32Load(CtxOffsetDataCount); w.I32GeU();
        w.If(); Trap(TrapKind.DataOutOfBounds); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(0); w.I32Load(CtxOffsetData); w.LocalGet(2); w.I32Const(DataDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(dataDesc);

        w.LocalGet(5); w.I32Const(0); w.I32LtS();
        w.LocalGet(3); w.I32Const(0); w.I32LtS(); w.I32Or();
        w.LocalGet(4); w.I32Const(0); w.I32LtS(); w.I32Or();
        w.LocalGet(3); w.I64ExtendI32S(); w.LocalGet(5); w.I64ExtendI32S(); w.I64Add();
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.I64ExtendI32S(); w.I64GtS(); w.I32Or();
        w.If(); w.I32Const(0); w.Return(); w.End();

        w.LocalGet(4); w.I64ExtendI32S(); w.LocalGet(5); w.I64ExtendI32S(); w.I64Add();
        w.LocalGet(dataDesc); w.I32Load(DataOffsetByteLength); w.I64ExtendI32S(); w.I64GtS();
        w.If(); Trap(TrapKind.DataOutOfBounds); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalGet(3); w.I32Add(); w.LocalSet(pA);
        w.LocalGet(dataDesc); w.I32Load(DataOffsetPtr); w.LocalGet(4); w.I32Add(); w.LocalSet(pB);
        w.LocalGet(5); w.LocalSet(rem);

        // 16-byte SIMD128 fast loop
        w.Block();
        w.Loop();
        w.LocalGet(rem); w.I32Const(16); w.I32LtS(); w.BrIf(1);
        w.LocalGet(pA); w.V128Load(); w.LocalGet(pB); w.V128Load(); w.V128Xor(); w.V128AnyTrue();
        w.If(); w.I32Const(0); w.Return(); w.End();
        w.LocalGet(pA); w.I32Const(16); w.I32Add(); w.LocalSet(pA);
        w.LocalGet(pB); w.I32Const(16); w.I32Add(); w.LocalSet(pB);
        w.LocalGet(rem); w.I32Const(16); w.I32Sub(); w.LocalSet(rem);
        w.Br(0);
        w.End();
        w.End();

        // 8-byte check
        w.LocalGet(rem); w.I32Const(8); w.I32GeS();
        w.If();
        w.LocalGet(pA); w.I64Load(); w.LocalGet(pB); w.I64Load(); w.I64Ne();
        w.If(); w.I32Const(0); w.Return(); w.End();
        w.LocalGet(pA); w.I32Const(8); w.I32Add(); w.LocalSet(pA);
        w.LocalGet(pB); w.I32Const(8); w.I32Add(); w.LocalSet(pB);
        w.LocalGet(rem); w.I32Const(8); w.I32Sub(); w.LocalSet(rem);
        w.End();

        // 1-byte tail loop
        w.Block();
        w.Loop();
        w.LocalGet(rem); w.I32Eqz(); w.BrIf(1);
        w.LocalGet(pA); w.I32Load8U(); w.LocalGet(pB); w.I32Load8U(); w.I32Ne();
        w.If(); w.I32Const(0); w.Return(); w.End();
        w.LocalGet(pA); w.I32Const(1); w.I32Add(); w.LocalSet(pA);
        w.LocalGet(pB); w.I32Const(1); w.I32Add(); w.LocalSet(pB);
        w.LocalGet(rem); w.I32Const(1); w.I32Sub(); w.LocalSet(rem);
        w.Br(0);
        w.End();
        w.End();

        w.I32Const(1);
        return w;
    }

    private static WasmFuncBodyWriter EmitFindCharU16Helper()
    {
        var w = new WasmFuncBodyWriter(4, estimatedBodyBytes: 224, estimatedLocals: 8);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int charLen = w.DeclareLocal(WasmValType.I32);
        int ptr = w.DeclareLocal(WasmValType.I32);
        int idx = w.DeclareLocal(WasmValType.I32);
        int needle = w.DeclareLocal(WasmValType.I32);
        int simdEnd = w.DeclareLocal(WasmValType.I32);
        int mask = w.DeclareLocal(WasmValType.I32);
        int vNeedle = w.DeclareLocal(WasmValType.V128);

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.InvalidBufferId); w.I32Store(CtxOffsetTrapCode); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.I32Const(1); w.I32ShrS(); w.LocalSet(charLen);

        w.LocalGet(2); w.I32Const(0); w.I32LtS();
        w.LocalGet(2); w.LocalGet(charLen); w.I32GeS(); w.I32Or();
        w.If(); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalSet(ptr);
        w.LocalGet(2); w.LocalSet(idx);
        w.LocalGet(3); w.I32Const(0xFFFF); w.I32And(); w.LocalTee(needle);
        w.I16x8Splat(); w.LocalSet(vNeedle);
        w.LocalGet(charLen); w.I32Const(8); w.I32Sub(); w.LocalSet(simdEnd);

        // 8 UTF-16 chars/iter SIMD128 loop
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(simdEnd); w.I32GtS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.V128Load();
        w.LocalGet(vNeedle);
        w.I16x8Eq();
        w.I16x8Bitmask();
        w.LocalTee(mask);
        w.If();
        w.LocalGet(idx); w.LocalGet(mask); w.I32Ctz(); w.I32Add(); w.Return();
        w.End();
        w.LocalGet(idx); w.I32Const(8); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        // Scalar tail
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(charLen); w.I32GeS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.I32Load16U();
        w.LocalGet(needle); w.I32Eq();
        w.If(); w.LocalGet(idx); w.Return(); w.End();
        w.LocalGet(idx); w.I32Const(1); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.I32Const(-1);
        return w;
    }

    private static WasmFuncBodyWriter EmitFindCharRangeU16Helper()
    {
        var w = new WasmFuncBodyWriter(5, estimatedBodyBytes: 256, estimatedLocals: 10);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int charLen = w.DeclareLocal(WasmValType.I32);
        int ptr = w.DeclareLocal(WasmValType.I32);
        int idx = w.DeclareLocal(WasmValType.I32);
        int lo = w.DeclareLocal(WasmValType.I32);
        int span = w.DeclareLocal(WasmValType.I32);
        int simdEnd = w.DeclareLocal(WasmValType.I32);
        int mask = w.DeclareLocal(WasmValType.I32);
        int vLo = w.DeclareLocal(WasmValType.V128);
        int vSpan = w.DeclareLocal(WasmValType.V128);

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.InvalidBufferId); w.I32Store(CtxOffsetTrapCode); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.I32Const(1); w.I32ShrS(); w.LocalSet(charLen);

        w.LocalGet(2); w.I32Const(0); w.I32LtS();
        w.LocalGet(2); w.LocalGet(charLen); w.I32GeS(); w.I32Or();
        w.If(); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(3); w.I32Const(0xFFFF); w.I32And(); w.LocalSet(lo);
        w.LocalGet(4); w.I32Const(0xFFFF); w.I32And(); w.LocalGet(lo); w.I32Sub(); w.LocalTee(span);
        w.I32Const(0); w.I32LtS();
        w.If(); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalSet(ptr);
        w.LocalGet(2); w.LocalSet(idx);
        w.LocalGet(lo); w.I16x8Splat(); w.LocalSet(vLo);
        w.LocalGet(span); w.I16x8Splat(); w.LocalSet(vSpan);
        w.LocalGet(charLen); w.I32Const(8); w.I32Sub(); w.LocalSet(simdEnd);

        // 8 UTF-16 chars/iter SIMD128 unsigned range loop
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(simdEnd); w.I32GtS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.V128Load();
        w.LocalGet(vLo); w.I16x8Sub();
        w.LocalGet(vSpan); w.I16x8LeU();
        w.I16x8Bitmask();
        w.LocalTee(mask);
        w.If();
        w.LocalGet(idx); w.LocalGet(mask); w.I32Ctz(); w.I32Add(); w.Return();
        w.End();
        w.LocalGet(idx); w.I32Const(8); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(charLen); w.I32GeS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.I32Load16U();
        w.LocalGet(lo); w.I32Sub(); w.I32Const(0xFFFF); w.I32And(); w.LocalGet(span); w.I32LeU();
        w.If(); w.LocalGet(idx); w.Return(); w.End();
        w.LocalGet(idx); w.I32Const(1); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.I32Const(-1);
        return w;
    }

    private static WasmFuncBodyWriter EmitFindCharBitmapU16Helper()
    {
        var w = new WasmFuncBodyWriter(4, estimatedBodyBytes: 352, estimatedLocals: 12);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int dataDesc = w.DeclareLocal(WasmValType.I32);
        int charLen = w.DeclareLocal(WasmValType.I32);
        int ptr = w.DeclareLocal(WasmValType.I32);
        int bmp = w.DeclareLocal(WasmValType.I32);
        int idx = w.DeclareLocal(WasmValType.I32);
        int ch = w.DeclareLocal(WasmValType.I32);
        int simdEnd = w.DeclareLocal(WasmValType.I32);
        int mask = w.DeclareLocal(WasmValType.I32);
        int vBmp = w.DeclareLocal(WasmValType.V128);
        int vBytes = w.DeclareLocal(WasmValType.V128);
        int vClamped = w.DeclareLocal(WasmValType.V128);

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.InvalidBufferId); w.I32Store(CtxOffsetTrapCode); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.I32Const(1); w.I32ShrS(); w.LocalSet(charLen);

        w.LocalGet(2); w.I32Const(0); w.I32LtS();
        w.LocalGet(2); w.LocalGet(charLen); w.I32GeS(); w.I32Or();
        w.If(); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(3); w.LocalGet(0); w.I32Load(CtxOffsetDataCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.DataOutOfBounds); w.I32Store(CtxOffsetTrapCode); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetData); w.LocalGet(3); w.I32Const(DataDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(dataDesc);
        w.LocalGet(dataDesc); w.I32Load(DataOffsetByteLength); w.I32Const(16); w.I32LtS();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.DataOutOfBounds); w.I32Store(CtxOffsetTrapCode); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalSet(ptr);
        w.LocalGet(dataDesc); w.I32Load(DataOffsetPtr); w.LocalTee(bmp);
        w.V128Load(); w.LocalSet(vBmp);
        w.LocalGet(2); w.LocalSet(idx);
        w.LocalGet(charLen); w.I32Const(8); w.I32Sub(); w.LocalSet(simdEnd);

        // 8 UTF-16 chars/iter SIMD128 i8x16.swizzle loop (with i16x8.min_u 255 clamp so >=128 saturates to 16..31 -> swizzle 0!)
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(simdEnd); w.I32GtS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.V128Load();
        w.V128Const(SimdMax255U16); w.I16x8MinU(); w.LocalTee(vClamped);
        w.LocalGet(vClamped); w.I8x16NarrowI16x8U(); w.LocalSet(vBytes);

        w.LocalGet(vBmp);
        w.LocalGet(vBytes); w.I32Const(3); w.I8x16ShrU();
        w.I8x16Swizzle();

        w.V128Const(SimdBitMaskLut16);
        w.LocalGet(vBytes); w.V128Const(SimdMask7Bytes16); w.V128And();
        w.I8x16Swizzle();

        w.V128And();
        w.V128Const(SimdZero16);
        w.I8x16Ne();
        w.I8x16Bitmask();
        w.I32Const(0xFF); w.I32And();
        w.LocalTee(mask);
        w.If();
        w.LocalGet(idx); w.LocalGet(mask); w.I32Ctz(); w.I32Add(); w.Return();
        w.End();
        w.LocalGet(idx); w.I32Const(8); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        // Scalar tail
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(charLen); w.I32GeS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.I32Load16U(); w.LocalTee(ch);
        w.I32Const(128); w.I32LtU();
        w.If();
        w.LocalGet(bmp); w.LocalGet(ch); w.I32Const(3); w.I32ShrU(); w.I32Add(); w.I32Load8U();
        w.I32Const(1); w.LocalGet(ch); w.I32Const(7); w.I32And(); w.I32Shl(); w.I32And();
        w.If(); w.LocalGet(idx); w.Return(); w.End();
        w.End();
        w.LocalGet(idx); w.I32Const(1); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.I32Const(-1);
        return w;
    }

    private static WasmFuncBodyWriter EmitSkipCharRangeU16Helper()
    {
        var w = new WasmFuncBodyWriter(5, estimatedBodyBytes: 256, estimatedLocals: 10);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int charLen = w.DeclareLocal(WasmValType.I32);
        int ptr = w.DeclareLocal(WasmValType.I32);
        int idx = w.DeclareLocal(WasmValType.I32);
        int lo = w.DeclareLocal(WasmValType.I32);
        int span = w.DeclareLocal(WasmValType.I32);
        int simdEnd = w.DeclareLocal(WasmValType.I32);
        int mask = w.DeclareLocal(WasmValType.I32);
        int vLo = w.DeclareLocal(WasmValType.V128);
        int vSpan = w.DeclareLocal(WasmValType.V128);

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.InvalidBufferId); w.I32Store(CtxOffsetTrapCode); w.I32Const(0); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.I32Const(1); w.I32ShrS(); w.LocalSet(charLen);

        w.LocalGet(2); w.I32Const(0); w.I32LtS();
        w.If(); w.I32Const(0); w.Return(); w.End();
        w.LocalGet(2); w.LocalGet(charLen); w.I32GeS();
        w.If(); w.LocalGet(2); w.Return(); w.End();

        w.LocalGet(3); w.I32Const(0xFFFF); w.I32And(); w.LocalSet(lo);
        w.LocalGet(4); w.I32Const(0xFFFF); w.I32And(); w.LocalGet(lo); w.I32Sub(); w.LocalTee(span);
        w.I32Const(0); w.I32LtS();
        w.If(); w.LocalGet(2); w.Return(); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalSet(ptr);
        w.LocalGet(2); w.LocalSet(idx);
        w.LocalGet(lo); w.I16x8Splat(); w.LocalSet(vLo);
        w.LocalGet(span); w.I16x8Splat(); w.LocalSet(vSpan);
        w.LocalGet(charLen); w.I32Const(8); w.I32Sub(); w.LocalSet(simdEnd);

        // 8 UTF-16 chars/iter SIMD128 unsigned skip-range loop
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(simdEnd); w.I32GtS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.V128Load();
        w.LocalGet(vLo); w.I16x8Sub();
        w.LocalGet(vSpan); w.I16x8GtU();
        w.I16x8Bitmask();
        w.LocalTee(mask);
        w.If();
        w.LocalGet(idx); w.LocalGet(mask); w.I32Ctz(); w.I32Add(); w.Return();
        w.End();
        w.LocalGet(idx); w.I32Const(8); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(charLen); w.I32GeS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.I32Load16U();
        w.LocalGet(lo); w.I32Sub(); w.I32Const(0xFFFF); w.I32And(); w.LocalGet(span); w.I32GtU(); w.BrIf(1);
        w.LocalGet(idx); w.I32Const(1); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.LocalGet(idx);
        return w;
    }

    private static WasmFuncBodyWriter EmitSkipCharBitmapU16Helper()
    {
        var w = new WasmFuncBodyWriter(4, estimatedBodyBytes: 352, estimatedLocals: 12);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int dataDesc = w.DeclareLocal(WasmValType.I32);
        int charLen = w.DeclareLocal(WasmValType.I32);
        int ptr = w.DeclareLocal(WasmValType.I32);
        int bmp = w.DeclareLocal(WasmValType.I32);
        int idx = w.DeclareLocal(WasmValType.I32);
        int ch = w.DeclareLocal(WasmValType.I32);
        int simdEnd = w.DeclareLocal(WasmValType.I32);
        int mask = w.DeclareLocal(WasmValType.I32);
        int vBmp = w.DeclareLocal(WasmValType.V128);
        int vBytes = w.DeclareLocal(WasmValType.V128);
        int vClamped = w.DeclareLocal(WasmValType.V128);

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.InvalidBufferId); w.I32Store(CtxOffsetTrapCode); w.I32Const(0); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.I32Const(1); w.I32ShrS(); w.LocalSet(charLen);

        w.LocalGet(2); w.I32Const(0); w.I32LtS();
        w.If(); w.I32Const(0); w.Return(); w.End();
        w.LocalGet(2); w.LocalGet(charLen); w.I32GeS();
        w.If(); w.LocalGet(2); w.Return(); w.End();

        w.LocalGet(3); w.LocalGet(0); w.I32Load(CtxOffsetDataCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.DataOutOfBounds); w.I32Store(CtxOffsetTrapCode); w.LocalGet(2); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetData); w.LocalGet(3); w.I32Const(DataDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(dataDesc);
        w.LocalGet(dataDesc); w.I32Load(DataOffsetByteLength); w.I32Const(16); w.I32LtS();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.DataOutOfBounds); w.I32Store(CtxOffsetTrapCode); w.LocalGet(2); w.Return(); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalSet(ptr);
        w.LocalGet(dataDesc); w.I32Load(DataOffsetPtr); w.LocalTee(bmp);
        w.V128Load(); w.LocalSet(vBmp);
        w.LocalGet(2); w.LocalSet(idx);
        w.LocalGet(charLen); w.I32Const(8); w.I32Sub(); w.LocalSet(simdEnd);

        // 8 UTF-16 chars/iter SIMD128 i8x16.swizzle skip loop
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(simdEnd); w.I32GtS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.V128Load();
        w.V128Const(SimdMax255U16); w.I16x8MinU(); w.LocalTee(vClamped);
        w.LocalGet(vClamped); w.I8x16NarrowI16x8U(); w.LocalSet(vBytes);

        w.LocalGet(vBmp);
        w.LocalGet(vBytes); w.I32Const(3); w.I8x16ShrU();
        w.I8x16Swizzle();

        w.V128Const(SimdBitMaskLut16);
        w.LocalGet(vBytes); w.V128Const(SimdMask7Bytes16); w.V128And();
        w.I8x16Swizzle();

        w.V128And();
        w.V128Const(SimdZero16);
        w.I8x16Eq(); // 0xFF where NOT in bitmap / non-ASCII!
        w.I8x16Bitmask();
        w.I32Const(0xFF); w.I32And();
        w.LocalTee(mask);
        w.If();
        w.LocalGet(idx); w.LocalGet(mask); w.I32Ctz(); w.I32Add(); w.Return();
        w.End();
        w.LocalGet(idx); w.I32Const(8); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        // Scalar tail
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(charLen); w.I32GeS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Const(1); w.I32Shl(); w.I32Add(); w.I32Load16U(); w.LocalTee(ch);
        w.I32Const(128); w.I32GeU(); w.BrIf(1);
        w.LocalGet(bmp); w.LocalGet(ch); w.I32Const(3); w.I32ShrU(); w.I32Add(); w.I32Load8U();
        w.I32Const(1); w.LocalGet(ch); w.I32Const(7); w.I32And(); w.I32Shl(); w.I32And();
        w.I32Eqz(); w.BrIf(1);
        w.LocalGet(idx); w.I32Const(1); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.LocalGet(idx);
        return w;
    }

    private static WasmFuncBodyWriter EmitFindByteU8Helper()
    {
        var w = new WasmFuncBodyWriter(4, estimatedBodyBytes: 224, estimatedLocals: 8);
        int bufDesc = w.DeclareLocal(WasmValType.I32);
        int byteLen = w.DeclareLocal(WasmValType.I32);
        int ptr = w.DeclareLocal(WasmValType.I32);
        int idx = w.DeclareLocal(WasmValType.I32);
        int needle = w.DeclareLocal(WasmValType.I32);
        int simdEnd = w.DeclareLocal(WasmValType.I32);
        int mask = w.DeclareLocal(WasmValType.I32);
        int vNeedle = w.DeclareLocal(WasmValType.V128);

        w.LocalGet(1); w.LocalGet(0); w.I32Load(CtxOffsetBufferCount); w.I32GeU();
        w.If(); w.LocalGet(0); w.I32Const((int)TrapKind.InvalidBufferId); w.I32Store(CtxOffsetTrapCode); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(0); w.I32Load(CtxOffsetBuffers); w.LocalGet(1); w.I32Const(BufDescSize); w.I32Mul(); w.I32Add(); w.LocalSet(bufDesc);
        w.LocalGet(bufDesc); w.I32Load(BufOffsetByteLength); w.LocalSet(byteLen);

        w.LocalGet(2); w.I32Const(0); w.I32LtS();
        w.LocalGet(2); w.LocalGet(byteLen); w.I32GeS(); w.I32Or();
        w.If(); w.I32Const(-1); w.Return(); w.End();

        w.LocalGet(bufDesc); w.I32Load(BufOffsetPtr); w.LocalSet(ptr);
        w.LocalGet(2); w.LocalSet(idx);
        w.LocalGet(3); w.I32Const(0xFF); w.I32And(); w.LocalTee(needle);
        w.I8x16Splat(); w.LocalSet(vNeedle);
        w.LocalGet(byteLen); w.I32Const(16); w.I32Sub(); w.LocalSet(simdEnd);

        // 16 bytes/iter SIMD128 loop
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(simdEnd); w.I32GtS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Add(); w.V128Load();
        w.LocalGet(vNeedle);
        w.I8x16Eq();
        w.I8x16Bitmask();
        w.LocalTee(mask);
        w.If();
        w.LocalGet(idx); w.LocalGet(mask); w.I32Ctz(); w.I32Add(); w.Return();
        w.End();
        w.LocalGet(idx); w.I32Const(16); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        // Scalar tail
        w.Block();
        w.Loop();
        w.LocalGet(idx); w.LocalGet(byteLen); w.I32GeS(); w.BrIf(1);
        w.LocalGet(ptr); w.LocalGet(idx); w.I32Add(); w.I32Load8U();
        w.LocalGet(needle); w.I32Eq();
        w.If(); w.LocalGet(idx); w.Return(); w.End();
        w.LocalGet(idx); w.I32Const(1); w.I32Add(); w.LocalSet(idx);
        w.Br(0);
        w.End();
        w.End();

        w.I32Const(-1);
        return w;
    }
}
