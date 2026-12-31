using System.Collections.Immutable;
using System.Numerics;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace MicroJit.Expressions;

/// <summary>
/// Lowers high-level <see cref="JitExpression"/> AST trees into verified, target-independent <see cref="IrModule"/> IR.
/// </summary>
internal static class JitExpressionCompiler
{
    internal sealed class InvokeHelperSink
    {
        private readonly IrModuleBuilder _mb;
        private readonly HostHelperRegistry? _baseHelpers;
        private HostHelperRegistry? _combinedHelpers;
        private readonly bool _mutateBase;
        private Dictionary<JitInvokeExpression, HelperId>? _assigned;

        public InvokeHelperSink(IrModuleBuilder mb, HostHelperRegistry? baseHelpers, bool mutateBase = true)
        {
            _mb = mb;
            _baseHelpers = baseHelpers;
            _mutateBase = mutateBase;
        }

        public HostHelperRegistry? EffectiveHelpers => _combinedHelpers ?? _baseHelpers;

        public HelperId Register(JitInvokeExpression invoke)
        {
            if (_assigned is not null && _assigned.TryGetValue(invoke, out var existing))
                return existing;

            var sig = invoke.HelperSignature;
            var id = _mb.DeclareHelperSignature(sig);

            HostHelperRegistry target;
            if (_mutateBase && _baseHelpers is not null)
            {
                target = _baseHelpers;
            }
            else
            {
                _combinedHelpers ??= _baseHelpers?.Clone() ?? new HostHelperRegistry();
                target = _combinedHelpers;
            }

            target.RegisterWithHost(sig, invoke.Invoker);
            _assigned ??= new(ReferenceEqualityComparer.Instance);
            _assigned[invoke] = id;
            return id;
        }
    }

    public static IrModule LowerSingleLambda(JitLambdaExpression lambda, JitCompileOptions? options)
        => LowerSingleLambdaWithHelpers(lambda, options, verify: true).Module;

    public static (IrModule Module, HostHelperRegistry? Helpers) LowerSingleLambdaWithHelpers(
        JitLambdaExpression lambda,
        JitCompileOptions? options,
        bool verify = true)
    {
        var mb = new IrModuleBuilder();

        if (options?.ConstData is not null)
        {
            foreach (var blob in options.ConstData)
                mb.AddConstData(blob);
        }

        if (options?.Helpers is not null)
        {
            // Declare every registered helper signature in slot order so HelperId indices align 1:1
            var helperCount = options.Helpers.Count;
            for (int i = 0; i < helperCount; i++)
                mb.DeclareHelperSignature(options.Helpers.GetSignature(i));
        }

        var irParamTypes = new IrType[lambda.Parameters.Length];
        for (int i = 0; i < lambda.Parameters.Length; i++)
            irParamTypes[i] = lambda.Parameters[i].Type.ToIrType();

        var invokeSink = new InvokeHelperSink(mb, options?.Helpers, mutateBase: false);
        var fn = mb.DefineFunction(lambda.Name, lambda.ReturnType.ToIrType(), irParamTypes);
        LowerFunctionBody(fn, lambda, invokeSink);
        return (mb.Build(verify: verify), invokeSink.EffectiveHelpers);
    }

    public static void LowerFunctionBody(IrFunctionBuilder fn, JitLambdaExpression lambda, InvokeHelperSink invokeSink)
    {
        var lowerer = new FunctionLowerer(fn, lambda, invokeSink);
        lowerer.Lower();
    }

    private struct FunctionLowerer
    {
        private readonly IrFunctionBuilder _fn;
        private readonly JitLambdaExpression _lambda;
        private readonly InvokeHelperSink _invokeSink;

        // Pre-scanned metadata (lazily allocated only when mutated params, labels, or promoted structs exist)
        private HashSet<JitParameterExpression>? _mutatedParams;
        private Dictionary<JitLabelTarget, LabelSlot>? _labels;
        private Dictionary<JitParameterExpression, List<JitField>>? _structTouchedFields;
        private List<(JitParameterExpression Dest, JitParameterExpression Src)>? _structCopyEdges;

        // Lexical variable scopes (lazily allocated when locals/windows/structs or mutated params exist)
        private Dictionary<JitParameterExpression, VarBinding>? _vars;
        private Dictionary<JitParameterExpression, ValWindow>? _windows;
        private Dictionary<JitParameterExpression, Dictionary<StructFieldKey, PromotedFieldSlot>>? _structLocals;

        private bool _terminated;

        private readonly record struct LabelSlot(IrLabel Label, LocalSlot? ValueLocal);

        private readonly record struct LocalSlot(JitType Type, LocalI32 I32, LocalI64 I64, LocalF32 F32, LocalF64 F64);

        private readonly record struct VarBinding(bool IsParam, int ParamIndex, LocalSlot Local);

        private readonly record struct StructFieldKey(int ByteOffset, JitFieldStorageKind StorageKind);

        private readonly record struct PromotedFieldSlot(JitField Field, LocalSlot Local);

        public FunctionLowerer(IrFunctionBuilder fn, JitLambdaExpression lambda, InvokeHelperSink invokeSink)
        {
            _fn = fn;
            _lambda = lambda;
            _invokeSink = invokeSink;
        }

        public void Lower()
        {
            // Pass 1: discover mutated parameters, label targets, and physically-promoted struct fields
            PreScan(_lambda.Body);
            FinalizeStructPromotion();

            // Bind lambda parameters (copy mutated parameters into local slots at entry)
            if (_mutatedParams is not null)
            {
                _vars ??= new(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < _lambda.Parameters.Length; i++)
                {
                    var p = _lambda.Parameters[i];
                    if (_mutatedParams.Contains(p))
                    {
                        var slot = DeclareLocal(p.Type);
                        StoreLocal(slot, EmitArg(i, p.Type));
                        _vars[p] = new VarBinding(IsParam: false, ParamIndex: i, Local: slot);
                    }
                    else
                    {
                        _vars[p] = new VarBinding(IsParam: true, ParamIndex: i, Local: default);
                    }
                }
            }

            // Pass 2: emit body
            var bodyVal = Emit(_lambda.Body, needValue: _lambda.ReturnType != JitType.Void);

            if (!_terminated)
            {
                if (_lambda.ReturnType == JitType.Void)
                    _fn.Return();
                else
                    EmitReturnValue(_lambda.ReturnType, bodyVal);
            }
        }

        private void RecordStructField(JitParameterExpression structVar, JitField field)
        {
            _structTouchedFields ??= new(ReferenceEqualityComparer.Instance);
            if (!_structTouchedFields.TryGetValue(structVar, out var list))
            {
                list = new List<JitField>(4);
                _structTouchedFields[structVar] = list;
            }

            for (int i = 0; i < list.Count; i++)
            {
                var existing = list[i];
                if (existing.ByteOffset == field.ByteOffset && existing.StorageKind == field.StorageKind)
                    return;
            }

            list.Add(field);
        }

        private void FinalizeStructPromotion()
        {
            if (_structTouchedFields is null)
                return;

            // Propagate demanded fields backwards across struct-to-struct copy edges (dest = src)
            if (_structCopyEdges is not null)
            {
                bool changed = true;
                while (changed)
                {
                    changed = false;
                    for (int e = 0; e < _structCopyEdges.Count; e++)
                    {
                        var (dest, src) = _structCopyEdges[e];
                        if (!_structTouchedFields.TryGetValue(dest, out var destFields))
                            continue;

                        for (int i = 0; i < destFields.Count; i++)
                        {
                            var f = destFields[i];
                            int before = _structTouchedFields.TryGetValue(src, out var srcFields) ? srcFields.Count : 0;
                            RecordStructField(src, f);
                            if (_structTouchedFields[src].Count > before)
                                changed = true;
                        }
                    }
                }
            }

            // Verify no promoted struct local accesses overlapping explicit-layout fields
            foreach (var kvp in _structTouchedFields)
            {
                var fields = kvp.Value;
                for (int i = 0; i < fields.Count; i++)
                {
                    var a = fields[i];
                    for (int j = i + 1; j < fields.Count; j++)
                    {
                        var b = fields[j];
                        if (a.ByteOffset < b.ByteOffset + b.ByteSize && b.ByteOffset < a.ByteOffset + a.ByteSize)
                        {
                            throw new NotSupportedException(
                                $"Physically-promoted struct local '{kvp.Key}' accesses overlapping fields '{a}' and '{b}'. " +
                                "Overlapping [FieldOffset] union fields must be accessed through a buffer window (UsingStruct / UsingStructElement).");
                        }
                    }
                }
            }
        }

        private void PreScan(JitExpression? expr)
        {
            if (expr is null) return;
            switch (expr)
            {
                case JitUnaryExpression u:
                    if (u.NodeType is JitExpressionType.PreIncrementAssign or JitExpressionType.PreDecrementAssign
                        or JitExpressionType.PostIncrementAssign or JitExpressionType.PostDecrementAssign
                        && u.Operand is JitParameterExpression up)
                    {
                        (_mutatedParams ??= new(ReferenceEqualityComparer.Instance)).Add(up);
                    }
                    PreScan(u.Operand);
                    break;

                case JitBinaryExpression b:
                    if (IsAssignmentOp(b.NodeType) && b.Left is JitParameterExpression bp)
                    {
                        if (bp.Type == JitType.Struct)
                        {
                            if (b.Right is JitParameterExpression rp && rp.Type == JitType.Struct)
                                (_structCopyEdges ??= new()).Add((bp, rp));
                        }
                        else
                        {
                            (_mutatedParams ??= new(ReferenceEqualityComparer.Instance)).Add(bp);
                        }
                    }
                    PreScan(b.Left);
                    PreScan(b.Right);
                    break;

                case JitFmaExpression fma:
                    PreScan(fma.A);
                    PreScan(fma.B);
                    PreScan(fma.C);
                    break;

                case JitConditionalExpression c:
                    PreScan(c.Test);
                    PreScan(c.IfTrue);
                    PreScan(c.IfFalse);
                    break;

                case JitBlockExpression blk:
                    foreach (var e in blk.Expressions) PreScan(e);
                    break;

                case JitLoopExpression lp:
                    RegisterLabel(lp.BreakLabel);
                    RegisterLabel(lp.ContinueLabel);
                    PreScan(lp.Body);
                    break;

                case JitWhileExpression wh:
                    RegisterLabel(wh.BreakLabel);
                    RegisterLabel(wh.ContinueLabel);
                    PreScan(wh.Test);
                    PreScan(wh.Body);
                    break;

                case JitForExpression fr:
                    RegisterLabel(fr.BreakLabel);
                    RegisterLabel(fr.ContinueLabel);
                    PreScan(fr.Initializer);
                    PreScan(fr.Test);
                    PreScan(fr.Step);
                    PreScan(fr.Body);
                    break;

                case JitSwitchExpression sw:
                    PreScan(sw.SwitchValue);
                    foreach (var sc in sw.Cases) PreScan(sc.Body);
                    PreScan(sw.DefaultBody);
                    break;

                case JitGotoExpression g:
                    PreScan(g.Value);
                    break;

                case JitLabelExpression lbl:
                    RegisterLabel(lbl.Target);
                    PreScan(lbl.DefaultValue);
                    break;

                case JitCallExpression call:
                    foreach (var a in call.Arguments) PreScan(a);
                    break;

                case JitInvokeExpression invoke:
                    PreScan(invoke.Callback);
                    foreach (var a in invoke.Arguments) PreScan(a);
                    break;

                case JitBufferLoadExpression bl:
                    PreScan(bl.ByteOffset);
                    break;

                case JitBufferStoreExpression bs:
                    PreScan(bs.ByteOffset);
                    PreScan(bs.Value);
                    break;

                case JitWindowScopeExpression ws:
                    PreScan(ws.ByteOffset);
                    PreScan(ws.Body);
                    break;

                case JitWindowStoreExpression wst:
                    PreScan(wst.Value);
                    break;

                case JitDataLoadExpression dl:
                    PreScan(dl.ByteOffset);
                    break;

                case JitScanExpression sc:
                    PreScan(sc.StartIndex);
                    PreScan(sc.Arg1);
                    PreScan(sc.Arg2);
                    break;

                case JitFieldAccessExpression fa:
                    if (fa.Target is JitParameterExpression sp && sp.Type == JitType.Struct)
                        RecordStructField(sp, fa.Field);
                    PreScan(fa.Target);
                    break;

                case JitStructScopeExpression ss:
                    PreScan(ss.ElementIndex);
                    PreScan(ss.Body);
                    break;

                case JitForEachStructExpression fe:
                    RegisterLabel(fe.BreakLabel);
                    RegisterLabel(fe.ContinueLabel);
                    PreScan(fe.Body);
                    break;

                case JitNewStructExpression ns:
                    foreach (var init in ns.Initializers)
                        PreScan(init.Value);
                    break;

                case JitStoreStructExpression st:
                    if (st.Value is JitParameterExpression stVar && stVar.Type == JitType.Struct)
                    {
                        foreach (var f in st.Fields)
                            RecordStructField(stVar, f);
                    }
                    PreScan(st.Value);
                    break;

                case JitLambdaExpression:
                    throw new NotSupportedException("Nested lambdas are not supported inside MicroJit expressions. Declare separate functions via JitProgramBuilder instead.");
            }
        }

        private void RegisterLabel(JitLabelTarget? target)
        {
            if (target is null) return;
            _labels ??= new(ReferenceEqualityComparer.Instance);
            if (_labels.ContainsKey(target))
                throw new InvalidOperationException($"Label target '{target}' is defined more than once in lambda '{_lambda.Name}'.");
            var irLabel = _fn.DefineLabel();
            LocalSlot? valLocal = target.Type != JitType.Void ? DeclareLocal(target.Type) : null;
            _labels[target] = new LabelSlot(irLabel, valLocal);
        }

        private LabelSlot GetLabelSlot(JitLabelTarget target)
        {
            if (_labels is null || !_labels.TryGetValue(target, out var slot))
                throw new InvalidOperationException($"Jump target label '{target}' is not defined anywhere in lambda '{_lambda.Name}'.");
            return slot;
        }

        private bool TryGetVar(JitParameterExpression p, out VarBinding binding)
        {
            if (_vars is not null && _vars.TryGetValue(p, out binding))
                return true;
            if (_mutatedParams is null)
            {
                var ps = _lambda.Parameters;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (ReferenceEquals(ps[i], p))
                    {
                        binding = new VarBinding(IsParam: true, ParamIndex: i, Local: default);
                        return true;
                    }
                }
            }
            binding = default;
            return false;
        }

        private LocalSlot DeclareLocal(JitType type) => type switch
        {
            JitType.Bool or JitType.Int32 => new LocalSlot(type, _fn.DeclareLocalI32(), default, default, default),
            JitType.Int64 or JitType.Object => new LocalSlot(type, default, _fn.DeclareLocalI64(), default, default),
            JitType.Single => new LocalSlot(type, default, default, _fn.DeclareLocalF32(), default),
            JitType.Double => new LocalSlot(type, default, default, default, _fn.DeclareLocalF64()),
            _ => throw new InvalidOperationException($"Cannot declare local of type {type}."),
        };

        private void StoreLocal(LocalSlot slot, IrValue val)
        {
            switch (slot.Type)
            {
                case JitType.Bool or JitType.Int32: _fn.StoreLocal(slot.I32, AsI32(val)); break;
                case JitType.Int64 or JitType.Object: _fn.StoreLocal(slot.I64, AsI64(val)); break;
                case JitType.Single: _fn.StoreLocal(slot.F32, AsF32(val)); break;
                case JitType.Double: _fn.StoreLocal(slot.F64, AsF64(val)); break;
            }
        }

        private void StoreDefaultLocal(LocalSlot slot)
        {
            switch (slot.Type)
            {
                case JitType.Bool or JitType.Int32: _fn.StoreLocal(slot.I32, _fn.ConstI32(0)); break;
                case JitType.Int64 or JitType.Object: _fn.StoreLocal(slot.I64, _fn.ConstI64(0)); break;
                case JitType.Single: _fn.StoreLocal(slot.F32, _fn.ConstF32(0f)); break;
                case JitType.Double: _fn.StoreLocal(slot.F64, _fn.ConstF64(0.0)); break;
            }
        }

        private IrValue LoadLocal(LocalSlot slot) => slot.Type switch
        {
            JitType.Bool or JitType.Int32 => _fn.LoadLocal(slot.I32).AsValue(),
            JitType.Int64 or JitType.Object => _fn.LoadLocal(slot.I64).AsValue(),
            JitType.Single => _fn.LoadLocal(slot.F32).AsValue(),
            JitType.Double => _fn.LoadLocal(slot.F64).AsValue(),
            _ => throw new InvalidOperationException($"Cannot load local of type {slot.Type}."),
        };

        private IrValue EmitArg(int index, JitType type) => type switch
        {
            JitType.Bool => _fn.Ne(_fn.ArgI32(index), _fn.ConstI32(0)).AsValue(),
            JitType.Int32 => _fn.ArgI32(index).AsValue(),
            JitType.Int64 or JitType.Object => _fn.ArgI64(index).AsValue(),
            JitType.Single => _fn.ArgF32(index).AsValue(),
            JitType.Double => _fn.ArgF64(index).AsValue(),
            _ => throw new InvalidOperationException($"Unsupported parameter type {type}."),
        };

        private IrValue Emit(JitExpression expr, bool needValue)
        {
            switch (expr)
            {
                case JitConstantExpression c:
                    if (!needValue) return IrValue.None;
                    return c.Type switch
                    {
                        JitType.Bool => _fn.ConstI32(c.RawBits != 0 ? 1 : 0).AsValue(),
                        JitType.Int32 => _fn.ConstI32((int)c.RawBits).AsValue(),
                        JitType.Int64 => _fn.ConstI64(c.RawBits).AsValue(),
                        JitType.Single => _fn.ConstF32(BitConverter.Int32BitsToSingle((int)c.RawBits)).AsValue(),
                        JitType.Double => _fn.ConstF64(BitConverter.Int64BitsToDouble(c.RawBits)).AsValue(),
                        _ => IrValue.None,
                    };

                case JitDefaultExpression d:
                    if (!needValue || d.Type == JitType.Void) return IrValue.None;
                    return d.Type switch
                    {
                        JitType.Bool or JitType.Int32 => _fn.ConstI32(0).AsValue(),
                        JitType.Int64 or JitType.Object => _fn.ConstI64(0).AsValue(),
                        JitType.Single => _fn.ConstF32(0f).AsValue(),
                        JitType.Double => _fn.ConstF64(0.0).AsValue(),
                        _ => IrValue.None,
                    };

                case JitParameterExpression p:
                    if (!needValue) return IrValue.None;
                    if (!TryGetVar(p, out var binding))
                        throw new InvalidOperationException($"Variable or parameter '{p}' is not in scope in lambda '{_lambda.Name}'.");
                    return binding.IsParam ? EmitArg(binding.ParamIndex, p.Type) : LoadLocal(binding.Local);

                case JitUnaryExpression u:
                    return EmitUnary(u, needValue);

                case JitBinaryExpression b:
                    return EmitBinary(b, needValue);

                case JitFmaExpression fma:
                    return EmitFma(fma, needValue);

                case JitConditionalExpression cond:
                    return EmitConditional(cond, needValue);

                case JitBlockExpression blk:
                    return EmitBlock(blk, needValue);

                case JitLoopExpression lp:
                    return EmitLoop(lp, needValue);

                case JitWhileExpression wh:
                    return EmitWhile(wh);

                case JitForExpression fr:
                    return EmitFor(fr);

                case JitSwitchExpression sw:
                    return EmitSwitch(sw, needValue);

                case JitGotoExpression g:
                    return EmitGoto(g);

                case JitLabelExpression lbl:
                    return EmitLabel(lbl, needValue);

                case JitTrapExpression tr:
                    _fn.Trap(tr.TrapKind);
                    _terminated = true;
                    return IrValue.None;

                case JitCheckFuelExpression cf:
                    _fn.CheckFuel(cf.Cost);
                    return IrValue.None;

                case JitCallExpression call:
                    return EmitCall(call, needValue);

                case JitInvokeExpression invoke:
                    return EmitInvoke(invoke, needValue);

                case JitBufferLengthExpression blen:
                    return _fn.BufLen(blen.Buffer).AsValue();

                case JitBufferLoadExpression bl:
                    return EmitBufferLoad(bl);

                case JitBufferStoreExpression bs:
                    EmitBufferStore(bs);
                    return IrValue.None;

                case JitWindowScopeExpression ws:
                    return EmitWindowScope(ws, needValue);

                case JitWindowLoadExpression wl:
                    return EmitWindowLoad(wl);

                case JitWindowStoreExpression wst:
                    EmitWindowStore(wst);
                    return IrValue.None;

                case JitDataLengthExpression dlen:
                    return _fn.DataLen(dlen.Data).AsValue();

                case JitDataLoadExpression dl:
                    return EmitDataLoad(dl);

                case JitScanExpression sc:
                    return EmitScan(sc);

                case JitFieldAccessExpression fa:
                    return EmitFieldAccess(fa, needValue);

                case JitStructScopeExpression ss:
                    return EmitStructScope(ss, needValue);

                case JitForEachStructExpression fe:
                    return EmitForEachStruct(fe, needValue);

                case JitNewStructExpression ns:
                    EmitNewStructDiscarded(ns);
                    return IrValue.None;

                case JitStoreStructExpression st:
                    EmitStoreStruct(st);
                    return IrValue.None;

                default:
                    throw new NotSupportedException($"Unsupported expression node '{expr.GetType().Name}'.");
            }
        }

        private IrValue EmitUnary(JitUnaryExpression u, bool needValue)
        {
            if (u.NodeType is JitExpressionType.PreIncrementAssign or JitExpressionType.PreDecrementAssign
                or JitExpressionType.PostIncrementAssign or JitExpressionType.PostDecrementAssign)
            {
                bool isInc = u.NodeType is JitExpressionType.PreIncrementAssign or JitExpressionType.PostIncrementAssign;
                bool isPost = u.NodeType is JitExpressionType.PostIncrementAssign or JitExpressionType.PostDecrementAssign;

                if (u.Operand is JitFieldAccessExpression fieldTarget)
                    return EmitFieldIncDec(fieldTarget, isInc, isPost, needValue);

                var target = (JitParameterExpression)u.Operand;
                var slot = GetMutableLocal(target);
                var oldVal = LoadLocal(slot);

                IrValue newVal = target.Type switch
                {
                    JitType.Int32 => (isInc ? _fn.Add(AsI32(oldVal), _fn.ConstI32(1)) : _fn.Sub(AsI32(oldVal), _fn.ConstI32(1))).AsValue(),
                    JitType.Int64 => (isInc ? _fn.Add(AsI64(oldVal), _fn.ConstI64(1)) : _fn.Sub(AsI64(oldVal), _fn.ConstI64(1))).AsValue(),
                    JitType.Single => (isInc ? _fn.Add(AsF32(oldVal), _fn.ConstF32(1f)) : _fn.Sub(AsF32(oldVal), _fn.ConstF32(1f))).AsValue(),
                    JitType.Double => (isInc ? _fn.Add(AsF64(oldVal), _fn.ConstF64(1.0)) : _fn.Sub(AsF64(oldVal), _fn.ConstF64(1.0))).AsValue(),
                    _ => throw new InvalidOperationException(),
                };
                StoreLocal(slot, newVal);
                return needValue ? (isPost ? oldVal : newVal) : IrValue.None;
            }

            var v = Emit(u.Operand, needValue: true);
            if (_terminated) return IrValue.None;

            return u.NodeType switch
            {
                JitExpressionType.UnaryPlus => v,
                JitExpressionType.Negate => u.Type switch
                {
                    JitType.Int32 => _fn.Neg(AsI32(v)).AsValue(),
                    JitType.Int64 => _fn.Neg(AsI64(v)).AsValue(),
                    JitType.Single => _fn.Neg(AsF32(v)).AsValue(),
                    JitType.Double => _fn.Neg(AsF64(v)).AsValue(),
                    _ => throw new InvalidOperationException(),
                },
                JitExpressionType.Not => _fn.Eq(AsI32(v), _fn.ConstI32(0)).AsValue(),
                JitExpressionType.OnesComplement => u.Type switch
                {
                    JitType.Int32 => _fn.Xor(AsI32(v), _fn.ConstI32(-1)).AsValue(),
                    JitType.Int64 => _fn.Xor(AsI64(v), _fn.ConstI64(-1L)).AsValue(),
                    _ => throw new InvalidOperationException(),
                },
                JitExpressionType.LeadingZeroCount => u.Type switch
                {
                    JitType.Int32 => _fn.Clz(AsI32(v)).AsValue(),
                    JitType.Int64 => _fn.Clz(AsI64(v)).AsValue(),
                    _ => throw new InvalidOperationException(),
                },
                JitExpressionType.TrailingZeroCount => u.Type switch
                {
                    JitType.Int32 => _fn.Ctz(AsI32(v)).AsValue(),
                    JitType.Int64 => _fn.Ctz(AsI64(v)).AsValue(),
                    _ => throw new InvalidOperationException(),
                },
                JitExpressionType.PopCount => u.Type switch
                {
                    JitType.Int32 => _fn.Popcnt(AsI32(v)).AsValue(),
                    JitType.Int64 => _fn.Popcnt(AsI64(v)).AsValue(),
                    _ => throw new InvalidOperationException(),
                },
                JitExpressionType.Convert => EmitConvert(v, u.Operand.Type, u.Type),
                JitExpressionType.ConvertUnsigned => _fn.ToI64Unsigned(AsI32(v)).AsValue(),
                JitExpressionType.BitCast => (u.Operand.Type, u.Type) switch
                {
                    (JitType.Double, JitType.Int64) => _fn.BitCastToI64(AsF64(v)).AsValue(),
                    (JitType.Int64, JitType.Double) => _fn.BitCastToF64(AsI64(v)).AsValue(),
                    (JitType.Single, JitType.Int32) => _fn.BitCastToI32(AsF32(v)).AsValue(),
                    (JitType.Int32, JitType.Single) => _fn.BitCastToF32(AsI32(v)).AsValue(),
                    _ => throw new NotSupportedException($"Unsupported BitCast {u.Operand.Type} -> {u.Type}."),
                },
                JitExpressionType.Sqrt => u.Type == JitType.Single ? _fn.Sqrt(AsF32(v)).AsValue() : _fn.Sqrt(AsF64(v)).AsValue(),
                JitExpressionType.Abs => u.Type == JitType.Single ? _fn.Abs(AsF32(v)).AsValue() : _fn.Abs(AsF64(v)).AsValue(),
                JitExpressionType.Floor => u.Type == JitType.Single ? _fn.Floor(AsF32(v)).AsValue() : _fn.Floor(AsF64(v)).AsValue(),
                JitExpressionType.Ceiling => u.Type == JitType.Single ? _fn.Ceil(AsF32(v)).AsValue() : _fn.Ceil(AsF64(v)).AsValue(),
                JitExpressionType.Sin => _fn.Sin(AsF64(v)).AsValue(),
                JitExpressionType.Cos => _fn.Cos(AsF64(v)).AsValue(),
                JitExpressionType.Tan => _fn.Tan(AsF64(v)).AsValue(),
                JitExpressionType.Asin => _fn.Asin(AsF64(v)).AsValue(),
                JitExpressionType.Acos => _fn.Acos(AsF64(v)).AsValue(),
                JitExpressionType.Atan => _fn.Atan(AsF64(v)).AsValue(),
                JitExpressionType.Sinh => _fn.Sinh(AsF64(v)).AsValue(),
                JitExpressionType.Cosh => _fn.Cosh(AsF64(v)).AsValue(),
                JitExpressionType.Tanh => _fn.Tanh(AsF64(v)).AsValue(),
                JitExpressionType.Exp => _fn.Exp(AsF64(v)).AsValue(),
                JitExpressionType.Log => _fn.Log(AsF64(v)).AsValue(),
                JitExpressionType.Log10 => _fn.Log10(AsF64(v)).AsValue(),
                JitExpressionType.Log2 => _fn.Log2(AsF64(v)).AsValue(),
                _ => throw new NotSupportedException($"Unsupported unary operator {u.NodeType}."),
            };
        }

        private IrValue EmitFma(JitFmaExpression fma, bool needValue)
        {
            var a = Emit(fma.A, needValue: true);
            if (_terminated) return IrValue.None;
            var b = Emit(fma.B, needValue: true);
            if (_terminated) return IrValue.None;
            var c = Emit(fma.C, needValue: true);
            if (_terminated || !needValue) return IrValue.None;
            return fma.Type == JitType.Single
                ? _fn.Fma(AsF32(a), AsF32(b), AsF32(c)).AsValue()
                : _fn.Fma(AsF64(a), AsF64(b), AsF64(c)).AsValue();
        }

        private IrValue EmitConvert(IrValue val, JitType from, JitType to)
        {
            if (from == to) return val;
            return (from, to) switch
            {
                (JitType.Bool, JitType.Int32) => val,
                (JitType.Bool, JitType.Int64) => _fn.ToI64(AsI32(val)).AsValue(),
                (JitType.Bool, JitType.Single) => _fn.ToF32(AsI32(val)).AsValue(),
                (JitType.Bool, JitType.Double) => _fn.ToF64(AsI32(val)).AsValue(),

                (JitType.Int32, JitType.Bool) => _fn.Ne(AsI32(val), _fn.ConstI32(0)).AsValue(),
                (JitType.Int32, JitType.Int64) => _fn.ToI64(AsI32(val)).AsValue(),
                (JitType.Int32, JitType.Single) => _fn.ToF32(AsI32(val)).AsValue(),
                (JitType.Int32, JitType.Double) => _fn.ToF64(AsI32(val)).AsValue(),

                (JitType.Int64, JitType.Bool) => _fn.Ne(AsI64(val), _fn.ConstI64(0)).AsValue(),
                (JitType.Int64, JitType.Int32) => _fn.ToI32(AsI64(val)).AsValue(),
                (JitType.Int64, JitType.Single) => _fn.ToF32(AsI64(val)).AsValue(),
                (JitType.Int64, JitType.Double) => _fn.ToF64(AsI64(val)).AsValue(),

                (JitType.Single, JitType.Bool) => _fn.Ne(AsF32(val), _fn.ConstF32(0f)).AsValue(),
                (JitType.Single, JitType.Int32) => _fn.ToI32(AsF32(val)).AsValue(),
                (JitType.Single, JitType.Int64) => _fn.ToI64(AsF32(val)).AsValue(),
                (JitType.Single, JitType.Double) => _fn.ToF64(AsF32(val)).AsValue(),

                (JitType.Double, JitType.Bool) => _fn.Ne(AsF64(val), _fn.ConstF64(0.0)).AsValue(),
                (JitType.Double, JitType.Int32) => _fn.ToI32(AsF64(val)).AsValue(),
                (JitType.Double, JitType.Int64) => _fn.ToI64(AsF64(val)).AsValue(),
                (JitType.Double, JitType.Single) => _fn.ToF32(AsF64(val)).AsValue(),

                _ => throw new NotSupportedException($"Unsupported conversion {from} -> {to}."),
            };
        }

        private IrValue EmitBinary(JitBinaryExpression b, bool needValue)
        {
            // Short-circuiting logical operators
            if (b.NodeType is JitExpressionType.AndAlso or JitExpressionType.OrElse)
                return EmitShortCircuit(b, needValue);

            // Assignment & compound assignments
            if (IsAssignmentOp(b.NodeType))
                return EmitAssignment(b, needValue);

            var l = Emit(b.Left, needValue: true);
            if (_terminated) return IrValue.None;
            var r = Emit(b.Right, needValue: true);
            if (_terminated) return IrValue.None;

            return EmitBinaryOp(b.NodeType, b.Left.Type, l, r);
        }

        private IrValue EmitShortCircuit(JitBinaryExpression b, bool needValue)
        {
            bool isAndAlso = b.NodeType == JitExpressionType.AndAlso;
            var resultLocal = needValue ? DeclareLocal(JitType.Bool) : default;
            var lblShort = _fn.DefineLabel();
            var lblEnd = _fn.DefineLabel();

            var lv = Emit(b.Left, needValue: true);
            if (_terminated) return IrValue.None;

            if (isAndAlso)
                _fn.BranchIfFalse(AsI32(lv), lblShort);
            else
                _fn.BranchIfTrue(AsI32(lv), lblShort);

            var rv = Emit(b.Right, needValue: needValue);
            if (!_terminated)
            {
                if (needValue) StoreLocal(resultLocal, rv);
                _fn.Jump(lblEnd);
            }

            _fn.MarkLabel(lblShort);
            _terminated = false;
            if (needValue)
                _fn.StoreLocal(resultLocal.I32, _fn.ConstI32(isAndAlso ? 0 : 1));

            _fn.MarkLabel(lblEnd);
            return needValue ? LoadLocal(resultLocal) : IrValue.None;
        }

        private IrValue EmitAssignment(JitBinaryExpression b, bool needValue)
        {
            if (b.Left is JitFieldAccessExpression fieldTarget)
                return EmitFieldAssignment(b, fieldTarget, needValue);

            var target = (JitParameterExpression)b.Left;
            if (target.Type == JitType.Struct)
            {
                EmitStructAssign(target, b.Right);
                return IrValue.None;
            }

            var slot = GetMutableLocal(target);

            if (b.NodeType == JitExpressionType.Assign)
            {
                var rv = Emit(b.Right, needValue: true);
                if (_terminated) return IrValue.None;
                StoreLocal(slot, rv);
                return needValue ? rv : IrValue.None;
            }

            var cur = LoadLocal(slot);
            var rhs = Emit(b.Right, needValue: true);
            if (_terminated) return IrValue.None;

            var innerOp = CompoundAssignToBinaryOp(b.NodeType);
            var computed = EmitBinaryOp(innerOp, target.Type, cur, rhs);
            StoreLocal(slot, computed);
            return needValue ? computed : IrValue.None;
        }

        private static JitExpressionType CompoundAssignToBinaryOp(JitExpressionType op) => op switch
        {
            JitExpressionType.AddAssign => JitExpressionType.Add,
            JitExpressionType.SubtractAssign => JitExpressionType.Subtract,
            JitExpressionType.MultiplyAssign => JitExpressionType.Multiply,
            JitExpressionType.DivideAssign => JitExpressionType.Divide,
            JitExpressionType.ModuloAssign => JitExpressionType.Modulo,
            JitExpressionType.AndAssign => JitExpressionType.And,
            JitExpressionType.OrAssign => JitExpressionType.Or,
            JitExpressionType.ExclusiveOrAssign => JitExpressionType.ExclusiveOr,
            JitExpressionType.LeftShiftAssign => JitExpressionType.LeftShift,
            JitExpressionType.RightShiftAssign => JitExpressionType.RightShift,
            _ => throw new NotSupportedException(),
        };

        private IrValue EmitBinaryOp(JitExpressionType op, JitType operandType, IrValue l, IrValue r)
        {
            return (op, operandType) switch
            {
                // Int32
                (JitExpressionType.Add, JitType.Int32) => _fn.Add(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.Subtract, JitType.Int32) => _fn.Sub(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.Multiply, JitType.Int32) => _fn.Mul(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.Divide, JitType.Int32) => _fn.DivS(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.Modulo, JitType.Int32) => _fn.RemS(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.DivideUnsigned, JitType.Int32) => _fn.DivU(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.ModuloUnsigned, JitType.Int32) => _fn.RemU(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.And, JitType.Int32 or JitType.Bool) => _fn.And(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.Or, JitType.Int32 or JitType.Bool) => _fn.Or(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.ExclusiveOr, JitType.Int32 or JitType.Bool) => _fn.Xor(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.LeftShift, JitType.Int32) => _fn.Shl(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.RightShift, JitType.Int32) => _fn.ShrS(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.UnsignedRightShift, JitType.Int32) => _fn.ShrU(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.Equal, JitType.Int32 or JitType.Bool) => _fn.Eq(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.NotEqual, JitType.Int32 or JitType.Bool) => _fn.Ne(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.LessThan, JitType.Int32) => _fn.LtS(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.LessThanOrEqual, JitType.Int32) => _fn.LeS(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.GreaterThan, JitType.Int32) => _fn.GtS(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.GreaterThanOrEqual, JitType.Int32) => _fn.GeS(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.LessThanUnsigned, JitType.Int32) => _fn.LtU(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.LessThanOrEqualUnsigned, JitType.Int32) => _fn.LeU(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.GreaterThanUnsigned, JitType.Int32) => _fn.GtU(AsI32(l), AsI32(r)).AsValue(),
                (JitExpressionType.GreaterThanOrEqualUnsigned, JitType.Int32) => _fn.GeU(AsI32(l), AsI32(r)).AsValue(),

                // Int64
                (JitExpressionType.Add, JitType.Int64) => _fn.Add(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.Subtract, JitType.Int64) => _fn.Sub(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.Multiply, JitType.Int64) => _fn.Mul(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.Divide, JitType.Int64) => _fn.DivS(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.Modulo, JitType.Int64) => _fn.RemS(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.DivideUnsigned, JitType.Int64) => _fn.DivU(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.ModuloUnsigned, JitType.Int64) => _fn.RemU(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.And, JitType.Int64) => _fn.And(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.Or, JitType.Int64) => _fn.Or(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.ExclusiveOr, JitType.Int64) => _fn.Xor(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.LeftShift, JitType.Int64) => _fn.Shl(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.RightShift, JitType.Int64) => _fn.ShrS(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.UnsignedRightShift, JitType.Int64) => _fn.ShrU(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.Equal, JitType.Int64 or JitType.Object) => _fn.Eq(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.NotEqual, JitType.Int64 or JitType.Object) => _fn.Ne(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.LessThan, JitType.Int64) => _fn.LtS(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.LessThanOrEqual, JitType.Int64) => _fn.LeS(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.GreaterThan, JitType.Int64) => _fn.GtS(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.GreaterThanOrEqual, JitType.Int64) => _fn.GeS(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.LessThanUnsigned, JitType.Int64) => _fn.LtU(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.LessThanOrEqualUnsigned, JitType.Int64) => _fn.LeU(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.GreaterThanUnsigned, JitType.Int64) => _fn.GtU(AsI64(l), AsI64(r)).AsValue(),
                (JitExpressionType.GreaterThanOrEqualUnsigned, JitType.Int64) => _fn.GeU(AsI64(l), AsI64(r)).AsValue(),

                // Single
                (JitExpressionType.Add, JitType.Single) => _fn.Add(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.Subtract, JitType.Single) => _fn.Sub(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.Multiply, JitType.Single) => _fn.Mul(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.Divide, JitType.Single) => _fn.Div(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.Min, JitType.Single) => _fn.Min(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.Max, JitType.Single) => _fn.Max(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.Equal, JitType.Single) => _fn.Eq(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.NotEqual, JitType.Single) => _fn.Ne(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.LessThan, JitType.Single) => _fn.Lt(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.LessThanOrEqual, JitType.Single) => _fn.Le(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.GreaterThan, JitType.Single) => _fn.Gt(AsF32(l), AsF32(r)).AsValue(),
                (JitExpressionType.GreaterThanOrEqual, JitType.Single) => _fn.Ge(AsF32(l), AsF32(r)).AsValue(),

                // Double
                (JitExpressionType.Add, JitType.Double) => _fn.Add(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Subtract, JitType.Double) => _fn.Sub(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Multiply, JitType.Double) => _fn.Mul(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Divide, JitType.Double) => _fn.Div(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Min, JitType.Double) => _fn.Min(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Max, JitType.Double) => _fn.Max(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Pow, JitType.Double) => _fn.Pow(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Atan2, JitType.Double) => _fn.Atan2(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.Equal, JitType.Double) => _fn.Eq(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.NotEqual, JitType.Double) => _fn.Ne(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.LessThan, JitType.Double) => _fn.Lt(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.LessThanOrEqual, JitType.Double) => _fn.Le(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.GreaterThan, JitType.Double) => _fn.Gt(AsF64(l), AsF64(r)).AsValue(),
                (JitExpressionType.GreaterThanOrEqual, JitType.Double) => _fn.Ge(AsF64(l), AsF64(r)).AsValue(),

                _ => throw new NotSupportedException($"Unsupported binary operation {op} on {operandType}."),
            };
        }

        private IrValue EmitConditional(JitConditionalExpression cond, bool needValue)
        {
            if (cond.IsBranchless)
            {
                var cVal = Emit(cond.Test, needValue: true);
                if (_terminated) return IrValue.None;
                var tVal = Emit(cond.IfTrue, needValue: needValue);
                if (_terminated) return IrValue.None;
                var fVal = Emit(cond.IfFalse, needValue: needValue);
                if (_terminated || !needValue) return IrValue.None;
                var cI32 = AsI32(cVal);
                return cond.Type switch
                {
                    JitType.Bool or JitType.Int32 => _fn.Select(cI32, AsI32(tVal), AsI32(fVal)).AsValue(),
                    JitType.Int64 or JitType.Object => _fn.Select(cI32, AsI64(tVal), AsI64(fVal)).AsValue(),
                    JitType.Single => _fn.Select(cI32, AsF32(tVal), AsF32(fVal)).AsValue(),
                    JitType.Double => _fn.Select(cI32, AsF64(tVal), AsF64(fVal)).AsValue(),
                    _ => throw new NotSupportedException($"Select does not support {cond.Type}."),
                };
            }

            bool producesValue = needValue && cond.Type != JitType.Void;
            var resultLocal = producesValue ? DeclareLocal(cond.Type) : default;

            var testVal = Emit(cond.Test, needValue: true);
            if (_terminated) return IrValue.None;

            bool hasElse = !(cond.IfFalse is JitDefaultExpression d && d.Type == JitType.Void && !producesValue);
            var lblElse = _fn.DefineLabel();
            var lblEnd = hasElse ? _fn.DefineLabel() : lblElse;

            _fn.BranchIfFalse(AsI32(testVal), lblElse);

            var trueVal = Emit(cond.IfTrue, needValue: producesValue);
            bool trueTerminated = _terminated;
            if (!trueTerminated)
            {
                if (producesValue) StoreLocal(resultLocal, trueVal);
                if (hasElse) _fn.Jump(lblEnd);
            }

            if (hasElse)
            {
                _fn.MarkLabel(lblElse);
                _terminated = false;
                var falseVal = Emit(cond.IfFalse, needValue: producesValue);
                bool falseTerminated = _terminated;
                if (!falseTerminated && producesValue)
                    StoreLocal(resultLocal, falseVal);

                _fn.MarkLabel(lblEnd);
                _terminated = trueTerminated && falseTerminated;
            }
            else
            {
                _fn.MarkLabel(lblEnd);
                _terminated = false;
            }

            return producesValue && !_terminated ? LoadLocal(resultLocal) : IrValue.None;
        }

        private IrValue EmitBlock(JitBlockExpression blk, bool needValue)
        {
            // Push lexically scoped locals (saving shadowed outer bindings)
            (JitParameterExpression Var, bool HadPrev, VarBinding Prev)[]? savedScalars = null;
            int savedScalarCount = 0;
            (JitParameterExpression Var, bool HadPrev, Dictionary<StructFieldKey, PromotedFieldSlot>? Prev)[]? savedStructs = null;
            int savedStructCount = 0;

            if (blk.Variables.Length > 0)
            {
                for (int i = 0; i < blk.Variables.Length; i++)
                {
                    var v = blk.Variables[i];
                    if (v.Type == JitType.Struct)
                    {
                        savedStructs ??= new (JitParameterExpression, bool, Dictionary<StructFieldKey, PromotedFieldSlot>?)[blk.Variables.Length];
                        _structLocals ??= new(ReferenceEqualityComparer.Instance);
                        bool hadPrev = _structLocals.TryGetValue(v, out var prevMap);
                        savedStructs[savedStructCount++] = (v, hadPrev, prevMap);

                        // Allocate independent scalar IR locals only for fields actually touched on this struct variable
                        var fieldMap = new Dictionary<StructFieldKey, PromotedFieldSlot>();
                        if (_structTouchedFields is not null && _structTouchedFields.TryGetValue(v, out var touched))
                        {
                            for (int fIdx = 0; fIdx < touched.Count; fIdx++)
                            {
                                var field = touched[fIdx];
                                var slot = DeclareLocal(field.JitType);
                                StoreDefaultLocal(slot);
                                fieldMap[new StructFieldKey(field.ByteOffset, field.StorageKind)] = new PromotedFieldSlot(field, slot);
                            }
                        }
                        _structLocals[v] = fieldMap;
                    }
                    else
                    {
                        savedScalars ??= new (JitParameterExpression, bool, VarBinding)[blk.Variables.Length];
                        _vars ??= new(ReferenceEqualityComparer.Instance);
                        bool hadPrev = TryGetVar(v, out var prev);
                        savedScalars[savedScalarCount++] = (v, hadPrev, prev);
                        var slot = DeclareLocal(v.Type);
                        StoreDefaultLocal(slot); // Zero-initialize on every block entry (safe inside loops!)
                        _vars[v] = new VarBinding(IsParam: false, ParamIndex: -1, Local: slot);
                    }
                }
            }

            IrValue lastVal = IrValue.None;
            for (int i = 0; i < blk.Expressions.Length; i++)
            {
                bool isLast = i == blk.Expressions.Length - 1;
                lastVal = Emit(blk.Expressions[i], needValue: isLast && needValue && blk.Type != JitType.Void);
            }

            // Pop lexical bindings
            if (savedStructs is not null)
            {
                for (int i = savedStructCount - 1; i >= 0; i--)
                {
                    if (savedStructs[i].HadPrev) _structLocals![savedStructs[i].Var] = savedStructs[i].Prev!;
                    else _structLocals!.Remove(savedStructs[i].Var);
                }
            }

            if (savedScalars is not null)
            {
                for (int i = savedScalarCount - 1; i >= 0; i--)
                {
                    if (savedScalars[i].HadPrev) _vars![savedScalars[i].Var] = savedScalars[i].Prev;
                    else _vars!.Remove(savedScalars[i].Var);
                }
            }

            return needValue && blk.Type != JitType.Void && !_terminated ? lastVal : IrValue.None;
        }

        private IrValue EmitLoop(JitLoopExpression lp, bool needValue)
        {
            var lblTop = lp.ContinueLabel is not null ? GetLabelSlot(lp.ContinueLabel).Label : _fn.DefineLabel();
            var breakSlot = lp.BreakLabel is not null ? GetLabelSlot(lp.BreakLabel) : (LabelSlot?)null;

            _fn.MarkLabel(lblTop);
            _terminated = false;
            if (lp.FuelPerIteration > 0)
                _fn.CheckFuel(lp.FuelPerIteration);

            Emit(lp.Body, needValue: false);
            if (!_terminated)
                _fn.Jump(lblTop);

            if (breakSlot is not null)
            {
                _fn.MarkLabel(breakSlot.Value.Label);
                _terminated = false;
                if (needValue && breakSlot.Value.ValueLocal is { } valLocal)
                    return LoadLocal(valLocal);
            }
            else
            {
                _terminated = true; // Infinite loop with no break label never falls through
            }
            return IrValue.None;
        }

        private IrValue EmitWhile(JitWhileExpression wh)
        {
            var lblContinue = wh.ContinueLabel is not null ? GetLabelSlot(wh.ContinueLabel).Label : _fn.DefineLabel();
            var lblBreak = wh.BreakLabel is not null ? GetLabelSlot(wh.BreakLabel).Label : _fn.DefineLabel();

            _fn.MarkLabel(lblContinue);
            _terminated = false;

            var condVal = Emit(wh.Test, needValue: true);
            if (!_terminated)
            {
                _fn.BranchIfFalse(AsI32(condVal), lblBreak);
                if (wh.FuelPerIteration > 0)
                    _fn.CheckFuel(wh.FuelPerIteration);

                Emit(wh.Body, needValue: false);
                if (!_terminated)
                    _fn.Jump(lblContinue);
            }

            _fn.MarkLabel(lblBreak);
            _terminated = false;
            return IrValue.None;
        }

        private IrValue EmitFor(JitForExpression fr)
        {
            bool hadPrev = TryGetVar(fr.Variable, out var prev);
            var loopLocal = DeclareLocal(fr.Variable.Type);

            var initVal = Emit(fr.Initializer, needValue: true);
            if (!_terminated)
                StoreLocal(loopLocal, initVal);

            _vars ??= new(ReferenceEqualityComparer.Instance);
            _vars[fr.Variable] = new VarBinding(IsParam: false, ParamIndex: -1, Local: loopLocal);

            var lblTest = _fn.DefineLabel();
            var lblContinue = fr.ContinueLabel is not null ? GetLabelSlot(fr.ContinueLabel).Label : _fn.DefineLabel();
            var lblBreak = fr.BreakLabel is not null ? GetLabelSlot(fr.BreakLabel).Label : _fn.DefineLabel();

            _fn.MarkLabel(lblTest);
            _terminated = false;

            var condVal = Emit(fr.Test, needValue: true);
            if (!_terminated)
            {
                _fn.BranchIfFalse(AsI32(condVal), lblBreak);
                if (fr.FuelPerIteration > 0)
                    _fn.CheckFuel(fr.FuelPerIteration);

                Emit(fr.Body, needValue: false);
                _fn.MarkLabel(lblContinue);
                _terminated = false;

                Emit(fr.Step, needValue: false);
                if (!_terminated)
                    _fn.Jump(lblTest);
            }

            _fn.MarkLabel(lblBreak);
            _terminated = false;

            if (hadPrev) _vars[fr.Variable] = prev;
            else _vars.Remove(fr.Variable);

            return IrValue.None;
        }

        private IrValue EmitSwitch(JitSwitchExpression sw, bool needValue)
        {
            bool producesValue = needValue && sw.Type != JitType.Void;
            var resultLocal = producesValue ? DeclareLocal(sw.Type) : default;

            var selVal = Emit(sw.SwitchValue, needValue: true);
            if (_terminated) return IrValue.None;

            var caseLabels = new IrLabel[sw.Cases.Length];
            for (int i = 0; i < sw.Cases.Length; i++)
                caseLabels[i] = _fn.DefineLabel();

            var lblDefault = _fn.DefineLabel();
            var lblEnd = _fn.DefineLabel();

            // Check if all case keys fit in a dense jump table (span <= 256)
            int minKey = int.MaxValue;
            int maxKey = int.MinValue;
            int totalKeys = 0;
            foreach (var c in sw.Cases)
            {
                foreach (int k in c.TestValues)
                {
                    if (k < minKey) minKey = k;
                    if (k > maxKey) maxKey = k;
                    totalKeys++;
                }
            }

            long span = (long)maxKey - minKey + 1;
            if (totalKeys >= 2 && span > 0 && span <= 256)
            {
                var table = new IrLabel[(int)span];
                Array.Fill(table, lblDefault);
                for (int i = 0; i < sw.Cases.Length; i++)
                {
                    foreach (int k in sw.Cases[i].TestValues)
                        table[k - minKey] = caseLabels[i];
                }
                var idx = minKey == 0 ? AsI32(selVal) : _fn.Sub(AsI32(selVal), _fn.ConstI32(minKey));
                _fn.Switch(idx, lblDefault, table);
            }
            else
            {
                var sel = AsI32(selVal);
                for (int i = 0; i < sw.Cases.Length; i++)
                {
                    foreach (int k in sw.Cases[i].TestValues)
                        _fn.BranchIfTrue(_fn.Eq(sel, _fn.ConstI32(k)), caseLabels[i]);
                }
                _fn.Jump(lblDefault);
            }

            bool allTerminated = true;
            for (int i = 0; i < sw.Cases.Length; i++)
            {
                _fn.MarkLabel(caseLabels[i]);
                _terminated = false;
                var cv = Emit(sw.Cases[i].Body, needValue: producesValue);
                if (!_terminated)
                {
                    allTerminated = false;
                    if (producesValue) StoreLocal(resultLocal, cv);
                    _fn.Jump(lblEnd);
                }
            }

            _fn.MarkLabel(lblDefault);
            _terminated = false;
            if (sw.DefaultBody is not null)
            {
                var dv = Emit(sw.DefaultBody, needValue: producesValue);
                if (!_terminated)
                {
                    allTerminated = false;
                    if (producesValue) StoreLocal(resultLocal, dv);
                }
            }
            else
            {
                allTerminated = false;
            }

            _fn.MarkLabel(lblEnd);
            _terminated = allTerminated;
            return producesValue && !_terminated ? LoadLocal(resultLocal) : IrValue.None;
        }

        private IrValue EmitGoto(JitGotoExpression g)
        {
            if (g.Target is null)
            {
                // Direct early return from enclosing lambda
                if (g.Value is null)
                {
                    if (_lambda.ReturnType != JitType.Void)
                        throw new InvalidOperationException($"Lambda '{_lambda.Name}' returns {_lambda.ReturnType}, so Return() requires a value.");
                    _fn.Return();
                }
                else
                {
                    if (g.Value.Type != _lambda.ReturnType)
                        throw new InvalidOperationException($"Return value type {g.Value.Type} does not match lambda '{_lambda.Name}' return type {_lambda.ReturnType}.");
                    var rv = Emit(g.Value, needValue: true);
                    if (!_terminated)
                        EmitReturnValue(_lambda.ReturnType, rv);
                }
                _terminated = true;
                return IrValue.None;
            }

            var slot = GetLabelSlot(g.Target);
            if (g.Value is not null)
            {
                var v = Emit(g.Value, needValue: true);
                if (_terminated) return IrValue.None;
                StoreLocal(slot.ValueLocal!.Value, v);
            }
            _fn.Jump(slot.Label);
            _terminated = true;
            return IrValue.None;
        }

        private IrValue EmitLabel(JitLabelExpression lbl, bool needValue)
        {
            var slot = GetLabelSlot(lbl.Target);
            if (!_terminated && lbl.DefaultValue is not null && slot.ValueLocal is { } valLocal)
            {
                var dv = Emit(lbl.DefaultValue, needValue: true);
                if (!_terminated)
                    StoreLocal(valLocal, dv);
            }

            _fn.MarkLabel(slot.Label);
            _terminated = false;

            if (needValue && slot.ValueLocal is { } resLocal)
                return LoadLocal(resLocal);
            return IrValue.None;
        }

        private IrValue EmitCall(JitCallExpression call, bool needValue)
        {
            var argVals = new IrValue[call.Arguments.Length];
            for (int i = 0; i < call.Arguments.Length; i++)
            {
                argVals[i] = Emit(call.Arguments[i], needValue: true);
                if (_terminated) return IrValue.None;
            }

            if (call.IsTailCall)
            {
                if (call.Function is null)
                    throw new InvalidOperationException("TailCall is only supported for local module functions.");
                if (call.Type != _lambda.ReturnType)
                    throw new InvalidOperationException($"TailCall target '{call.Function.Name}' returns {call.Type}, which does not match enclosing lambda '{_lambda.Name}' return type {_lambda.ReturnType}.");
                _fn.TailCallLocal(call.Function.Id, call.FuelCost, argVals);
                _terminated = true;
                return IrValue.None;
            }

            var ret = call.Function is not null
                ? _fn.CallLocal(call.Function.Id, argVals)
                : _fn.CallHelper(call.Helper!.Id, argVals);

            if (!needValue || call.Type == JitType.Void)
                return IrValue.None;
            return call.Type == JitType.Bool ? _fn.Ne(AsI32(ret), _fn.ConstI32(0)).AsValue() : ret;
        }

        private IrValue EmitInvoke(JitInvokeExpression invoke, bool needValue)
        {
            int offset = invoke.Callback is not null ? 1 : 0;
            var argVals = new IrValue[offset + invoke.Arguments.Length];

            if (invoke.Callback is not null)
            {
                argVals[0] = Emit(invoke.Callback, needValue: true);
                if (_terminated) return IrValue.None;
            }

            for (int i = 0; i < invoke.Arguments.Length; i++)
            {
                argVals[offset + i] = Emit(invoke.Arguments[i], needValue: true);
                if (_terminated) return IrValue.None;
            }

            var helperId = _invokeSink.Register(invoke);
            var ret = _fn.CallHelper(helperId, argVals);

            if (!needValue || invoke.Type == JitType.Void)
                return IrValue.None;
            return invoke.Type == JitType.Bool ? _fn.Ne(AsI32(ret), _fn.ConstI32(0)).AsValue() : ret;
        }

        private IrValue EmitBufferLoad(JitBufferLoadExpression bl)
        {
            var off = Emit(bl.ByteOffset, needValue: true);
            if (_terminated) return IrValue.None;
            var offI32 = AsI32(off);
            return bl.ElementKind switch
            {
                JitMemoryElementKind.UInt8 => _fn.BufLoadU8(bl.Buffer, offI32).AsValue(),
                JitMemoryElementKind.UInt16 => _fn.BufLoadU16(bl.Buffer, offI32).AsValue(),
                JitMemoryElementKind.Int32 => _fn.BufLoadI32(bl.Buffer, offI32).AsValue(),
                JitMemoryElementKind.Int64 => _fn.BufLoadI64(bl.Buffer, offI32).AsValue(),
                JitMemoryElementKind.Single => _fn.BufLoadF32(bl.Buffer, offI32).AsValue(),
                JitMemoryElementKind.Double => _fn.BufLoadF64(bl.Buffer, offI32).AsValue(),
                _ => throw new NotSupportedException(),
            };
        }

        private void EmitBufferStore(JitBufferStoreExpression bs)
        {
            var off = Emit(bs.ByteOffset, needValue: true);
            if (_terminated) return;
            var val = Emit(bs.Value, needValue: true);
            if (_terminated) return;
            var offI32 = AsI32(off);
            switch (bs.ElementKind)
            {
                case JitMemoryElementKind.UInt8: _fn.BufStoreU8(bs.Buffer, offI32, AsI32(val)); break;
                case JitMemoryElementKind.UInt16: _fn.BufStoreU16(bs.Buffer, offI32, AsI32(val)); break;
                case JitMemoryElementKind.Int32: _fn.BufStoreI32(bs.Buffer, offI32, AsI32(val)); break;
                case JitMemoryElementKind.Int64: _fn.BufStoreI64(bs.Buffer, offI32, AsI64(val)); break;
                case JitMemoryElementKind.Single: _fn.BufStoreF32(bs.Buffer, offI32, AsF32(val)); break;
                case JitMemoryElementKind.Double: _fn.BufStoreF64(bs.Buffer, offI32, AsF64(val)); break;
            }
        }

        private IrValue EmitWindowScope(JitWindowScopeExpression ws, bool needValue)
        {
            var off = Emit(ws.ByteOffset, needValue: true);
            if (_terminated) return IrValue.None;

            var win = _fn.CheckBufWindow(ws.Buffer, AsI32(off), ws.ByteLength, ws.Writable);
            _windows ??= new(ReferenceEqualityComparer.Instance);
            bool hadPrev = _windows.TryGetValue(ws.WindowVariable, out var prev);
            _windows[ws.WindowVariable] = win;
            try
            {
                return Emit(ws.Body, needValue: needValue);
            }
            finally
            {
                if (hadPrev) _windows[ws.WindowVariable] = prev;
                else _windows.Remove(ws.WindowVariable);
            }
        }

        private IrValue EmitWindowLoad(JitWindowLoadExpression wl)
        {
            if (_windows is null || !_windows.TryGetValue(wl.Window, out var win))
                throw new InvalidOperationException($"Buffer window '{wl.Window}' is used outside its UsingWindow scope.");
            return wl.ElementKind switch
            {
                JitMemoryElementKind.UInt8 => _fn.WindowLoadU8(win, wl.ConstantByteOffset).AsValue(),
                JitMemoryElementKind.UInt16 => _fn.WindowLoadU16(win, wl.ConstantByteOffset).AsValue(),
                JitMemoryElementKind.Int32 => _fn.WindowLoadI32(win, wl.ConstantByteOffset).AsValue(),
                JitMemoryElementKind.Int64 => _fn.WindowLoadI64(win, wl.ConstantByteOffset).AsValue(),
                JitMemoryElementKind.Single => _fn.WindowLoadF32(win, wl.ConstantByteOffset).AsValue(),
                JitMemoryElementKind.Double => _fn.WindowLoadF64(win, wl.ConstantByteOffset).AsValue(),
                _ => throw new NotSupportedException(),
            };
        }

        private void EmitWindowStore(JitWindowStoreExpression wst)
        {
            if (_windows is null || !_windows.TryGetValue(wst.Window, out var win))
                throw new InvalidOperationException($"Buffer window '{wst.Window}' is used outside its UsingWindow scope.");
            var val = Emit(wst.Value, needValue: true);
            if (_terminated) return;
            switch (wst.ElementKind)
            {
                case JitMemoryElementKind.UInt8: _fn.WindowStoreU8(win, wst.ConstantByteOffset, AsI32(val)); break;
                case JitMemoryElementKind.UInt16: _fn.WindowStoreU16(win, wst.ConstantByteOffset, AsI32(val)); break;
                case JitMemoryElementKind.Int32: _fn.WindowStoreI32(win, wst.ConstantByteOffset, AsI32(val)); break;
                case JitMemoryElementKind.Int64: _fn.WindowStoreI64(win, wst.ConstantByteOffset, AsI64(val)); break;
                case JitMemoryElementKind.Single: _fn.WindowStoreF32(win, wst.ConstantByteOffset, AsF32(val)); break;
                case JitMemoryElementKind.Double: _fn.WindowStoreF64(win, wst.ConstantByteOffset, AsF64(val)); break;
            }
        }

        private IrValue EmitDataLoad(JitDataLoadExpression dl)
        {
            var off = Emit(dl.ByteOffset, needValue: true);
            if (_terminated) return IrValue.None;
            var offI32 = AsI32(off);
            return dl.ElementKind switch
            {
                JitMemoryElementKind.UInt8 => _fn.DataLoadU8(dl.Data, offI32).AsValue(),
                JitMemoryElementKind.UInt16 => _fn.DataLoadU16(dl.Data, offI32).AsValue(),
                JitMemoryElementKind.Int64 => _fn.DataLoadI64(dl.Data, offI32).AsValue(),
                JitMemoryElementKind.Single => _fn.DataLoadF32(dl.Data, offI32).AsValue(),
                _ => throw new NotSupportedException($"DataLoad does not support element kind {dl.ElementKind}."),
            };
        }

        private IrValue EmitScan(JitScanExpression sc)
        {
            var start = Emit(sc.StartIndex, needValue: true);
            if (_terminated) return IrValue.None;
            var a1 = sc.Arg1 is not null ? Emit(sc.Arg1, needValue: true) : IrValue.None;
            if (_terminated) return IrValue.None;
            var a2 = sc.Arg2 is not null ? Emit(sc.Arg2, needValue: true) : IrValue.None;
            if (_terminated) return IrValue.None;

            if (sc.NodeType == JitExpressionType.CopyDataToBuf)
            {
                _fn.CopyDataToBuf(sc.Buffer, AsI32(start), sc.Data!.Value, AsI32(a1), AsI32(a2));
                return IrValue.None;
            }

            return sc.NodeType switch
            {
                JitExpressionType.MatchBytes => _fn.MatchBytes(sc.Buffer, AsI32(start), sc.Data!.Value, AsI32(a1), AsI32(a2)).AsValue(),
                JitExpressionType.FindChar => _fn.FindCharU16(sc.Buffer, AsI32(start), AsI32(a1)).AsValue(),
                JitExpressionType.FindCharRange => _fn.FindCharRangeU16(sc.Buffer, AsI32(start), AsI32(a1), AsI32(a2)).AsValue(),
                JitExpressionType.FindCharBitmap => _fn.FindCharBitmapU16(sc.Buffer, AsI32(start), sc.Data!.Value).AsValue(),
                JitExpressionType.SkipCharRange => _fn.SkipCharRangeU16(sc.Buffer, AsI32(start), AsI32(a1), AsI32(a2)).AsValue(),
                JitExpressionType.SkipCharBitmap => _fn.SkipCharBitmapU16(sc.Buffer, AsI32(start), sc.Data!.Value).AsValue(),
                JitExpressionType.FindByte => _fn.FindByteU8(sc.Buffer, AsI32(start), AsI32(a1)).AsValue(),
                _ => throw new NotSupportedException($"Unsupported scan op {sc.NodeType}."),
            };
        }

        private Dictionary<StructFieldKey, PromotedFieldSlot> GetPromotedStructLocals(JitParameterExpression structVar)
        {
            if (_structLocals is null || !_structLocals.TryGetValue(structVar, out var map))
                throw new InvalidOperationException($"Struct variable '{structVar}' is not in scope in lambda '{_lambda.Name}'.");
            return map;
        }

        private ValWindow GetBoundWindow(JitParameterExpression winVar)
        {
            if (_windows is null || !_windows.TryGetValue(winVar, out var win))
                throw new InvalidOperationException($"Struct window '{winVar}' is used outside its UsingStruct / ForEachStruct scope.");
            return win;
        }

        private IrValue EmitFieldAccess(JitFieldAccessExpression fa, bool needValue)
        {
            if (fa.Target is JitNewStructExpression ns)
            {
                IrValue matched = IrValue.None;
                bool found = false;
                var targetKey = new StructFieldKey(fa.Field.ByteOffset, fa.Field.StorageKind);

                for (int i = 0; i < ns.Initializers.Length; i++)
                {
                    var init = ns.Initializers[i];
                    var key = new StructFieldKey(init.Field.ByteOffset, init.Field.StorageKind);
                    bool isMatch = key == targetKey;
                    if (!isMatch && FieldsOverlap(init.Field, fa.Field))
                    {
                        throw new NotSupportedException(
                            $"Cannot read field '{fa.Field}' from NewStruct<{ns.StructType.Name}> initialized with overlapping field '{init.Field}'. " +
                            "Overlapping [FieldOffset] union fields must be accessed through a buffer window (UsingStruct / UsingStructElement).");
                    }
                    var v = Emit(init.Value, needValue: needValue && isMatch);
                    if (_terminated) return IrValue.None;
                    if (isMatch && needValue)
                    {
                        matched = NormalizeFieldValueForStorage(fa.Field.StorageKind, v);
                        found = true;
                    }
                }

                if (!needValue) return IrValue.None;
                return found ? matched : EmitScalarDefault(fa.Field.JitType);
            }

            if (fa.Target is JitParameterExpression p)
            {
                if (p.Type == JitType.BufferWindow)
                {
                    var win = GetBoundWindow(p);
                    return needValue ? EmitWindowFieldLoad(win, fa.Field) : IrValue.None;
                }

                if (p.Type == JitType.Struct)
                {
                    var map = GetPromotedStructLocals(p);
                    if (!needValue) return IrValue.None;
                    var key = new StructFieldKey(fa.Field.ByteOffset, fa.Field.StorageKind);
                    return map.TryGetValue(key, out var promoted)
                        ? LoadLocal(promoted.Local)
                        : EmitScalarDefault(fa.Field.JitType);
                }
            }

            throw new NotSupportedException($"Unsupported field access target '{fa.Target}'.");
        }

        private void EmitFieldStore(JitFieldAccessExpression fieldTarget, IrValue normalizedVal)
        {
            var p = (JitParameterExpression)fieldTarget.Target;
            if (p.Type == JitType.BufferWindow)
            {
                var win = GetBoundWindow(p);
                EmitWindowFieldStore(win, fieldTarget.Field, normalizedVal);
                return;
            }

            if (p.Type == JitType.Struct)
            {
                var map = GetPromotedStructLocals(p);
                var key = new StructFieldKey(fieldTarget.Field.ByteOffset, fieldTarget.Field.StorageKind);
                if (map.TryGetValue(key, out var promoted))
                    StoreLocal(promoted.Local, normalizedVal);
                return;
            }

            throw new NotSupportedException($"Unsupported field store target '{fieldTarget.Target}'.");
        }

        private IrValue EmitFieldAssignment(JitBinaryExpression b, JitFieldAccessExpression fieldTarget, bool needValue)
        {
            if (b.NodeType == JitExpressionType.Assign)
            {
                var rv = Emit(b.Right, needValue: true);
                if (_terminated) return IrValue.None;
                var normalized = NormalizeFieldValueForStorage(fieldTarget.Field.StorageKind, rv);
                EmitFieldStore(fieldTarget, normalized);
                return needValue ? normalized : IrValue.None;
            }

            var cur = EmitFieldAccess(fieldTarget, needValue: true);
            if (_terminated) return IrValue.None;
            var rhs = Emit(b.Right, needValue: true);
            if (_terminated) return IrValue.None;

            var innerOp = CompoundAssignToBinaryOp(b.NodeType);
            var computed = EmitBinaryOp(innerOp, fieldTarget.Type, cur, rhs);
            var normalizedComputed = NormalizeFieldValueForStorage(fieldTarget.Field.StorageKind, computed);
            EmitFieldStore(fieldTarget, normalizedComputed);
            return needValue ? normalizedComputed : IrValue.None;
        }

        private IrValue EmitFieldIncDec(JitFieldAccessExpression fieldTarget, bool isInc, bool isPost, bool needValue)
        {
            var oldVal = EmitFieldAccess(fieldTarget, needValue: true);
            if (_terminated) return IrValue.None;

            IrValue rawNewVal = fieldTarget.Type switch
            {
                JitType.Int32 => (isInc ? _fn.Add(AsI32(oldVal), _fn.ConstI32(1)) : _fn.Sub(AsI32(oldVal), _fn.ConstI32(1))).AsValue(),
                JitType.Int64 => (isInc ? _fn.Add(AsI64(oldVal), _fn.ConstI64(1)) : _fn.Sub(AsI64(oldVal), _fn.ConstI64(1))).AsValue(),
                JitType.Single => (isInc ? _fn.Add(AsF32(oldVal), _fn.ConstF32(1f)) : _fn.Sub(AsF32(oldVal), _fn.ConstF32(1f))).AsValue(),
                JitType.Double => (isInc ? _fn.Add(AsF64(oldVal), _fn.ConstF64(1.0)) : _fn.Sub(AsF64(oldVal), _fn.ConstF64(1.0))).AsValue(),
                _ => throw new InvalidOperationException(),
            };

            var newVal = NormalizeFieldValueForStorage(fieldTarget.Field.StorageKind, rawNewVal);
            EmitFieldStore(fieldTarget, newVal);
            return needValue ? (isPost ? oldVal : newVal) : IrValue.None;
        }

        private void EmitNewStructDiscarded(JitNewStructExpression ns)
        {
            for (int i = 0; i < ns.Initializers.Length; i++)
            {
                Emit(ns.Initializers[i].Value, needValue: false);
                if (_terminated) return;
            }
        }

        private void EmitStructAssign(JitParameterExpression destVar, JitExpression right)
        {
            var destMap = GetPromotedStructLocals(destVar);

            if (right is JitNewStructExpression ns)
            {
                Dictionary<StructFieldKey, IrValue>? evaluated = null;
                for (int i = 0; i < ns.Initializers.Length; i++)
                {
                    var init = ns.Initializers[i];
                    var key = new StructFieldKey(init.Field.ByteOffset, init.Field.StorageKind);
                    bool isLive = destMap.ContainsKey(key);
                    if (!isLive)
                    {
                        foreach (var kvp in destMap)
                        {
                            if (FieldsOverlap(init.Field, kvp.Value.Field))
                            {
                                throw new NotSupportedException(
                                    $"Physically-promoted struct local '{destVar}' accesses field '{kvp.Value.Field}' overlapping NewStruct initializer '{init.Field}'. " +
                                    "Overlapping [FieldOffset] union fields must be accessed through a buffer window (UsingStruct / UsingStructElement).");
                            }
                        }
                    }
                    var v = Emit(init.Value, needValue: isLive);
                    if (_terminated) return;
                    if (isLive)
                    {
                        evaluated ??= new Dictionary<StructFieldKey, IrValue>(ns.Initializers.Length);
                        evaluated[key] = NormalizeFieldValueForStorage(init.Field.StorageKind, v);
                    }
                }

                foreach (var kvp in destMap)
                {
                    if (evaluated is not null && evaluated.TryGetValue(kvp.Key, out var val))
                        StoreLocal(kvp.Value.Local, val);
                    else
                        StoreDefaultLocal(kvp.Value.Local);
                }
                return;
            }

            if (right is JitParameterExpression rp)
            {
                if (rp.Type == JitType.Struct)
                {
                    if (ReferenceEquals(destVar, rp))
                        return;
                    var srcMap = GetPromotedStructLocals(rp);
                    foreach (var kvp in destMap)
                    {
                        if (srcMap.TryGetValue(kvp.Key, out var srcSlot))
                            StoreLocal(kvp.Value.Local, LoadLocal(srcSlot.Local));
                        else
                            StoreDefaultLocal(kvp.Value.Local);
                    }
                    return;
                }

                if (rp.Type == JitType.BufferWindow)
                {
                    var win = GetBoundWindow(rp);
                    foreach (var kvp in destMap)
                    {
                        var loaded = EmitWindowFieldLoad(win, kvp.Value.Field);
                        StoreLocal(kvp.Value.Local, loaded);
                    }
                    return;
                }
            }

            throw new NotSupportedException($"Unsupported struct assignment source '{right}'.");
        }

        private void EmitStoreStruct(JitStoreStructExpression st)
        {
            var dstWin = GetBoundWindow(st.Window);

            if (st.Value is JitNewStructExpression ns)
            {
                if (st.Fields.IsEmpty)
                {
                    for (int i = 0; i < ns.Initializers.Length; i++)
                    {
                        var init = ns.Initializers[i];
                        var v = Emit(init.Value, needValue: true);
                        if (_terminated) return;
                        EmitWindowFieldStore(dstWin, init.Field, v);
                    }
                    return;
                }

                var evaluated = new Dictionary<StructFieldKey, IrValue>(ns.Initializers.Length);
                for (int i = 0; i < ns.Initializers.Length; i++)
                {
                    var init = ns.Initializers[i];
                    var key = new StructFieldKey(init.Field.ByteOffset, init.Field.StorageKind);
                    for (int j = 0; j < st.Fields.Length; j++)
                    {
                        var lf = st.Fields[j];
                        if (key != new StructFieldKey(lf.ByteOffset, lf.StorageKind) && FieldsOverlap(init.Field, lf))
                        {
                            throw new NotSupportedException(
                                $"StoreStruct layout field '{lf}' overlaps NewStruct initializer '{init.Field}'. " +
                                "Use StoreStruct(window, newStruct) without a conflicting layout or assign union fields individually.");
                        }
                    }
                    var v = Emit(init.Value, needValue: true);
                    if (_terminated) return;
                    evaluated[key] = v;
                }

                for (int i = 0; i < st.Fields.Length; i++)
                {
                    var f = st.Fields[i];
                    var key = new StructFieldKey(f.ByteOffset, f.StorageKind);
                    var val = evaluated.TryGetValue(key, out var initVal) ? initVal : EmitScalarDefault(f.JitType);
                    EmitWindowFieldStore(dstWin, f, val);
                }
                return;
            }

            if (st.Value is JitParameterExpression sp)
            {
                if (sp.Type == JitType.Struct)
                {
                    var srcMap = GetPromotedStructLocals(sp);
                    for (int i = 0; i < st.Fields.Length; i++)
                    {
                        var f = st.Fields[i];
                        var key = new StructFieldKey(f.ByteOffset, f.StorageKind);
                        var val = srcMap.TryGetValue(key, out var slot) ? LoadLocal(slot.Local) : EmitScalarDefault(f.JitType);
                        EmitWindowFieldStore(dstWin, f, val);
                    }
                    return;
                }

                if (sp.Type == JitType.BufferWindow)
                {
                    var srcWin = GetBoundWindow(sp);
                    for (int i = 0; i < st.Fields.Length; i++)
                    {
                        var f = st.Fields[i];
                        var val = EmitWindowFieldLoad(srcWin, f);
                        EmitWindowFieldStore(dstWin, f, val);
                    }
                    return;
                }
            }

            throw new NotSupportedException($"Unsupported StoreStruct value '{st.Value}'.");
        }

        private IrValue EmitStructScope(JitStructScopeExpression ss, bool needValue)
        {
            ValI32 byteOffset;
            int stride = ss.StructByteSize;

            if (ss.ElementIndex is JitConstantExpression cIdx)
            {
                int k = cIdx.Int32Value;
                long rawOff = (long)k * stride;
                if (k < 0 || rawOff + stride > int.MaxValue)
                {
                    _fn.Trap(TrapKind.BufferOutOfBounds);
                    _terminated = true;
                    return IrValue.None;
                }
                byteOffset = _fn.ConstI32((int)rawOff);
            }
            else
            {
                var idxVal = Emit(ss.ElementIndex, needValue: true);
                if (_terminated) return IrValue.None;
                var idxI32 = AsI32(idxVal);

                if (stride == 1)
                {
                    byteOffset = idxI32;
                }
                else
                {
                    // Guard against signed 32-bit overflow in (index * stride) or negative indices before CheckBufWindow
                    int maxSafeIdx = (int.MaxValue - stride) / stride;
                    var lblSafe = _fn.DefineLabel();
                    _fn.BranchIfFalse(_fn.GtU(idxI32, _fn.ConstI32(maxSafeIdx)), lblSafe);
                    _fn.Trap(TrapKind.BufferOutOfBounds);
                    _fn.MarkLabel(lblSafe);

                    byteOffset = (stride & (stride - 1)) == 0
                        ? _fn.Shl(idxI32, _fn.ConstI32(BitOperations.TrailingZeroCount((uint)stride)))
                        : _fn.Mul(idxI32, _fn.ConstI32(stride));
                }
            }

            var win = _fn.CheckBufWindow(ss.Buffer, byteOffset, stride, ss.Writable);
            _windows ??= new(ReferenceEqualityComparer.Instance);
            bool hadPrev = _windows.TryGetValue(ss.StructVariable, out var prev);
            _windows[ss.StructVariable] = win;
            try
            {
                return Emit(ss.Body, needValue: needValue);
            }
            finally
            {
                if (hadPrev) _windows[ss.StructVariable] = prev;
                else _windows.Remove(ss.StructVariable);
            }
        }

        private IrValue EmitForEachStruct(JitForEachStructExpression fe, bool needValue)
        {
            int stride = fe.StructByteSize;
            var locOff = _fn.DeclareLocalI32();
            var locLimit = _fn.DeclareLocalI32();
            _fn.StoreLocal(locOff, _fn.ConstI32(0));
            _fn.StoreLocal(locLimit, _fn.Sub(_fn.BufLen(fe.Buffer), _fn.ConstI32(stride)));

            var breakSlot = fe.BreakLabel is not null ? GetLabelSlot(fe.BreakLabel) : (LabelSlot?)null;
            if (breakSlot is { ValueLocal: { } initValLocal })
                StoreDefaultLocal(initValLocal);

            bool hadPrevIdx = false;
            VarBinding prevIdxBinding = default;
            LocalI32 locIdx = default;
            if (fe.IndexVariable is not null)
            {
                hadPrevIdx = TryGetVar(fe.IndexVariable, out prevIdxBinding);
                var idxSlot = DeclareLocal(JitType.Int32);
                locIdx = idxSlot.I32;
                _fn.StoreLocal(locIdx, _fn.ConstI32(0));
                _vars ??= new(ReferenceEqualityComparer.Instance);
                _vars[fe.IndexVariable] = new VarBinding(IsParam: false, ParamIndex: -1, Local: idxSlot);
            }

            var lblTest = _fn.DefineLabel();
            var lblContinue = fe.ContinueLabel is not null ? GetLabelSlot(fe.ContinueLabel).Label : _fn.DefineLabel();
            var lblBreak = breakSlot?.Label ?? _fn.DefineLabel();

            try
            {
                _fn.MarkLabel(lblTest);
                _terminated = false;

                var curOff = _fn.LoadLocal(locOff);
                _fn.BranchIfFalse(_fn.LeS(curOff, _fn.LoadLocal(locLimit)), lblBreak);
                if (fe.FuelPerIteration > 0)
                    _fn.CheckFuel(fe.FuelPerIteration);

                var win = _fn.CheckBufWindow(fe.Buffer, curOff, stride, fe.Writable);
                _windows ??= new(ReferenceEqualityComparer.Instance);
                bool hadPrevWin = _windows.TryGetValue(fe.ElementVariable, out var prevWin);
                _windows[fe.ElementVariable] = win;
                try
                {
                    Emit(fe.Body, needValue: false);
                }
                finally
                {
                    if (hadPrevWin) _windows[fe.ElementVariable] = prevWin;
                    else _windows.Remove(fe.ElementVariable);
                }

                _fn.MarkLabel(lblContinue);
                _terminated = false;

                _fn.StoreLocal(locOff, _fn.Add(_fn.LoadLocal(locOff), _fn.ConstI32(stride)));
                if (fe.IndexVariable is not null)
                    _fn.StoreLocal(locIdx, _fn.Add(_fn.LoadLocal(locIdx), _fn.ConstI32(1)));
                _fn.Jump(lblTest);

                _fn.MarkLabel(lblBreak);
                _terminated = false;

                if (needValue && breakSlot is { ValueLocal: { } resLocal })
                    return LoadLocal(resLocal);
                return IrValue.None;
            }
            finally
            {
                if (fe.IndexVariable is not null)
                {
                    if (hadPrevIdx) _vars![fe.IndexVariable] = prevIdxBinding;
                    else _vars!.Remove(fe.IndexVariable);
                }
            }
        }

        private IrValue EmitWindowFieldLoad(ValWindow win, JitField field) => field.StorageKind switch
        {
            JitFieldStorageKind.Bool => _fn.Ne(_fn.WindowLoadU8(win, field.ByteOffset), _fn.ConstI32(0)).AsValue(),
            JitFieldStorageKind.UInt8 => _fn.WindowLoadU8(win, field.ByteOffset).AsValue(),
            JitFieldStorageKind.Int8 => _fn.ShrS(_fn.Shl(_fn.WindowLoadU8(win, field.ByteOffset), _fn.ConstI32(24)), _fn.ConstI32(24)).AsValue(),
            JitFieldStorageKind.UInt16 => _fn.WindowLoadU16(win, field.ByteOffset).AsValue(),
            JitFieldStorageKind.Int16 => _fn.ShrS(_fn.Shl(_fn.WindowLoadU16(win, field.ByteOffset), _fn.ConstI32(16)), _fn.ConstI32(16)).AsValue(),
            JitFieldStorageKind.Int32 => _fn.WindowLoadI32(win, field.ByteOffset).AsValue(),
            JitFieldStorageKind.Int64 => _fn.WindowLoadI64(win, field.ByteOffset).AsValue(),
            JitFieldStorageKind.Single => _fn.WindowLoadF32(win, field.ByteOffset).AsValue(),
            JitFieldStorageKind.Double => _fn.WindowLoadF64(win, field.ByteOffset).AsValue(),
            _ => throw new NotSupportedException($"Unsupported field storage kind {field.StorageKind}."),
        };

        private void EmitWindowFieldStore(ValWindow win, JitField field, IrValue val)
        {
            switch (field.StorageKind)
            {
                case JitFieldStorageKind.Bool:
                case JitFieldStorageKind.UInt8:
                case JitFieldStorageKind.Int8:
                    _fn.WindowStoreU8(win, field.ByteOffset, AsI32(val));
                    break;
                case JitFieldStorageKind.UInt16:
                case JitFieldStorageKind.Int16:
                    _fn.WindowStoreU16(win, field.ByteOffset, AsI32(val));
                    break;
                case JitFieldStorageKind.Int32:
                    _fn.WindowStoreI32(win, field.ByteOffset, AsI32(val));
                    break;
                case JitFieldStorageKind.Int64:
                    _fn.WindowStoreI64(win, field.ByteOffset, AsI64(val));
                    break;
                case JitFieldStorageKind.Single:
                    _fn.WindowStoreF32(win, field.ByteOffset, AsF32(val));
                    break;
                case JitFieldStorageKind.Double:
                    _fn.WindowStoreF64(win, field.ByteOffset, AsF64(val));
                    break;
                default:
                    throw new NotSupportedException($"Unsupported field storage kind {field.StorageKind}.");
            }
        }

        private IrValue NormalizeFieldValueForStorage(JitFieldStorageKind kind, IrValue val) => kind switch
        {
            JitFieldStorageKind.UInt8 => _fn.And(AsI32(val), _fn.ConstI32(0xFF)).AsValue(),
            JitFieldStorageKind.Int8 => _fn.ShrS(_fn.Shl(AsI32(val), _fn.ConstI32(24)), _fn.ConstI32(24)).AsValue(),
            JitFieldStorageKind.UInt16 => _fn.And(AsI32(val), _fn.ConstI32(0xFFFF)).AsValue(),
            JitFieldStorageKind.Int16 => _fn.ShrS(_fn.Shl(AsI32(val), _fn.ConstI32(16)), _fn.ConstI32(16)).AsValue(),
            _ => val,
        };

        private IrValue EmitScalarDefault(JitType type) => type switch
        {
            JitType.Bool or JitType.Int32 => _fn.ConstI32(0).AsValue(),
            JitType.Int64 or JitType.Object => _fn.ConstI64(0).AsValue(),
            JitType.Single => _fn.ConstF32(0f).AsValue(),
            JitType.Double => _fn.ConstF64(0.0).AsValue(),
            _ => throw new InvalidOperationException($"Cannot emit default value for {type}."),
        };

        private LocalSlot GetMutableLocal(JitParameterExpression p)
        {
            if (_vars is null || !_vars.TryGetValue(p, out var binding) || binding.IsParam)
                throw new InvalidOperationException($"Variable or parameter '{p}' is not a mutable local in scope in lambda '{_lambda.Name}'.");
            return binding.Local;
        }

        private void EmitReturnValue(JitType returnType, IrValue val)
        {
            switch (returnType)
            {
                case JitType.Bool or JitType.Int32: _fn.Return(AsI32(val)); break;
                case JitType.Int64 or JitType.Object: _fn.Return(AsI64(val)); break;
                case JitType.Single: _fn.Return(AsF32(val)); break;
                case JitType.Double: _fn.Return(AsF64(val)); break;
                default: _fn.Return(); break;
            }
        }

        private static bool IsAssignmentOp(JitExpressionType op) => op is
            JitExpressionType.Assign or JitExpressionType.AddAssign or JitExpressionType.SubtractAssign
            or JitExpressionType.MultiplyAssign or JitExpressionType.DivideAssign or JitExpressionType.ModuloAssign
            or JitExpressionType.AndAssign or JitExpressionType.OrAssign or JitExpressionType.ExclusiveOrAssign
            or JitExpressionType.LeftShiftAssign or JitExpressionType.RightShiftAssign;

        private static bool FieldsOverlap(JitField a, JitField b)
            => a.ByteOffset < b.ByteOffset + b.ByteSize && b.ByteOffset < a.ByteOffset + a.ByteSize;

        private static ValI32 AsI32(IrValue v) => new(v.Id, v.FunctionId);
        private static ValI64 AsI64(IrValue v) => new(v.Id, v.FunctionId);
        private static ValF32 AsF32(IrValue v) => new(v.Id, v.FunctionId);
        private static ValF64 AsF64(IrValue v) => new(v.Id, v.FunctionId);
    }
}
