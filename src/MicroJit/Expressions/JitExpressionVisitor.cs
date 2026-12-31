using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace MicroJit.Expressions;

/// <summary>
/// Represents a visitor or rewriter for <see cref="JitExpression"/> trees, mirroring <c>System.Linq.Expressions.ExpressionVisitor</c>.
/// </summary>
/// <remarks>
/// Subclass <see cref="JitExpressionVisitor"/> and override individual <c>Visit*</c> methods to inspect, fold constants,
/// substitute parameters, or transform <see cref="JitExpression"/> trees before lowering to <see cref="Ir.IrModule"/>.
/// Unmodified subtrees are preserved by reference via each node's <c>Update</c> method.
/// </remarks>
public abstract class JitExpressionVisitor
{
    /// <summary>Dispatches <paramref name="node"/> to the appropriate <c>Visit*</c> method, or returns <see langword="null"/> if <paramref name="node"/> is <see langword="null"/>.</summary>
    [return: NotNullIfNotNull(nameof(node))]
    public virtual JitExpression? Visit(JitExpression? node) => node?.Accept(this);

    /// <summary>Visits every element in <paramref name="nodes"/>, returning the original array if no element changed.</summary>
    public ImmutableArray<JitExpression> Visit(ImmutableArray<JitExpression> nodes)
    {
        ImmutableArray<JitExpression>.Builder? builder = null;
        for (int i = 0; i < nodes.Length; i++)
        {
            var cur = nodes[i];
            var visited = Visit(cur)!;
            if (builder is not null)
            {
                builder.Add(visited);
            }
            else if (!ReferenceEquals(visited, cur))
            {
                builder = ImmutableArray.CreateBuilder<JitExpression>(nodes.Length);
                for (int j = 0; j < i; j++)
                    builder.Add(nodes[j]);
                builder.Add(visited);
            }
        }
        return builder?.MoveToImmutable() ?? nodes;
    }

    /// <summary>Visits a <see cref="JitConstantExpression"/>.</summary>
    protected internal virtual JitExpression VisitConstant(JitConstantExpression node) => node;

    /// <summary>Visits a <see cref="JitDefaultExpression"/>.</summary>
    protected internal virtual JitExpression VisitDefault(JitDefaultExpression node) => node;

    /// <summary>Visits a <see cref="JitParameterExpression"/>.</summary>
    protected internal virtual JitExpression VisitParameter(JitParameterExpression node) => node;

    /// <summary>Visits a <see cref="JitUnaryExpression"/>.</summary>
    protected internal virtual JitExpression VisitUnary(JitUnaryExpression node)
        => node.Update(Visit(node.Operand)!);

    /// <summary>Visits a <see cref="JitBinaryExpression"/>.</summary>
    protected internal virtual JitExpression VisitBinary(JitBinaryExpression node)
        => node.Update(Visit(node.Left)!, Visit(node.Right)!);

    /// <summary>Visits a <see cref="JitFmaExpression"/>.</summary>
    protected internal virtual JitExpression VisitFma(JitFmaExpression node)
        => node.Update(Visit(node.A)!, Visit(node.B)!, Visit(node.C)!);

    /// <summary>Visits a <see cref="JitConditionalExpression"/>.</summary>
    protected internal virtual JitExpression VisitConditional(JitConditionalExpression node)
        => node.Update(Visit(node.Test)!, Visit(node.IfTrue)!, Visit(node.IfFalse)!);

    /// <summary>Visits a <see cref="JitBlockExpression"/>.</summary>
    protected internal virtual JitExpression VisitBlock(JitBlockExpression node)
        => node.Update(node.Variables, Visit(node.Expressions));

    /// <summary>Visits a <see cref="JitLoopExpression"/>.</summary>
    protected internal virtual JitExpression VisitLoop(JitLoopExpression node)
        => node.Update(Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitWhileExpression"/>.</summary>
    protected internal virtual JitExpression VisitWhile(JitWhileExpression node)
        => node.Update(Visit(node.Test)!, Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitForExpression"/>.</summary>
    protected internal virtual JitExpression VisitFor(JitForExpression node)
        => node.Update(node.Variable, Visit(node.Initializer)!, Visit(node.Test)!, Visit(node.Step)!, Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitSwitchCase"/>.</summary>
    protected virtual JitSwitchCase VisitSwitchCase(JitSwitchCase node)
        => node.Update(Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitSwitchExpression"/>.</summary>
    protected internal virtual JitExpression VisitSwitch(JitSwitchExpression node)
    {
        var switchVal = Visit(node.SwitchValue)!;
        var defBody = Visit(node.DefaultBody);
        ImmutableArray<JitSwitchCase>.Builder? builder = null;
        for (int i = 0; i < node.Cases.Length; i++)
        {
            var c = node.Cases[i];
            var vc = VisitSwitchCase(c);
            if (builder is not null)
                builder.Add(vc);
            else if (!ReferenceEquals(vc, c))
            {
                builder = ImmutableArray.CreateBuilder<JitSwitchCase>(node.Cases.Length);
                for (int j = 0; j < i; j++) builder.Add(node.Cases[j]);
                builder.Add(vc);
            }
        }
        return node.Update(switchVal, builder?.MoveToImmutable() ?? node.Cases, defBody);
    }

    /// <summary>Visits a <see cref="JitGotoExpression"/>.</summary>
    protected internal virtual JitExpression VisitGoto(JitGotoExpression node)
        => node.Update(Visit(node.Value));

    /// <summary>Visits a <see cref="JitLabelExpression"/>.</summary>
    protected internal virtual JitExpression VisitLabel(JitLabelExpression node)
        => node.Update(Visit(node.DefaultValue));

    /// <summary>Visits a <see cref="JitTrapExpression"/>.</summary>
    protected internal virtual JitExpression VisitTrap(JitTrapExpression node) => node;

    /// <summary>Visits a <see cref="JitCheckFuelExpression"/>.</summary>
    protected internal virtual JitExpression VisitCheckFuel(JitCheckFuelExpression node) => node;

    /// <summary>Visits a <see cref="JitCallExpression"/>.</summary>
    protected internal virtual JitExpression VisitCall(JitCallExpression node)
        => node.Update(Visit(node.Arguments));

    /// <summary>Visits a <see cref="JitInvokeExpression"/>.</summary>
    protected internal virtual JitExpression VisitInvoke(JitInvokeExpression node)
        => node.Update(Visit(node.Callback), Visit(node.Arguments));

    /// <summary>Visits a <see cref="JitLambdaExpression"/>.</summary>
    protected internal virtual JitExpression VisitLambda(JitLambdaExpression node)
        => node.Update(Visit(node.Body)!, node.Parameters);

    /// <summary>Visits a <see cref="JitBufferLengthExpression"/>.</summary>
    protected internal virtual JitExpression VisitBufferLength(JitBufferLengthExpression node) => node;

    /// <summary>Visits a <see cref="JitBufferLoadExpression"/>.</summary>
    protected internal virtual JitExpression VisitBufferLoad(JitBufferLoadExpression node)
        => node.Update(Visit(node.ByteOffset)!);

    /// <summary>Visits a <see cref="JitBufferStoreExpression"/>.</summary>
    protected internal virtual JitExpression VisitBufferStore(JitBufferStoreExpression node)
        => node.Update(Visit(node.ByteOffset)!, Visit(node.Value)!);

    /// <summary>Visits a <see cref="JitWindowScopeExpression"/>.</summary>
    protected internal virtual JitExpression VisitWindowScope(JitWindowScopeExpression node)
        => node.Update(Visit(node.ByteOffset)!, Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitWindowLoadExpression"/>.</summary>
    protected internal virtual JitExpression VisitWindowLoad(JitWindowLoadExpression node) => node;

    /// <summary>Visits a <see cref="JitWindowStoreExpression"/>.</summary>
    protected internal virtual JitExpression VisitWindowStore(JitWindowStoreExpression node)
        => node.Update(node.Window, Visit(node.Value)!);

    /// <summary>Visits a <see cref="JitDataLengthExpression"/>.</summary>
    protected internal virtual JitExpression VisitDataLength(JitDataLengthExpression node) => node;

    /// <summary>Visits a <see cref="JitDataLoadExpression"/>.</summary>
    protected internal virtual JitExpression VisitDataLoad(JitDataLoadExpression node)
        => node.Update(Visit(node.ByteOffset)!);

    /// <summary>Visits a <see cref="JitScanExpression"/>.</summary>
    protected internal virtual JitExpression VisitScan(JitScanExpression node)
        => node.Update(Visit(node.StartIndex)!, Visit(node.Arg1), Visit(node.Arg2));

    /// <summary>Visits a <see cref="JitFieldAccessExpression"/>.</summary>
    protected internal virtual JitExpression VisitFieldAccess(JitFieldAccessExpression node)
        => node.Update(Visit(node.Target)!);

    /// <summary>Visits a <see cref="JitStructScopeExpression"/>.</summary>
    protected internal virtual JitExpression VisitStructScope(JitStructScopeExpression node)
        => node.Update(Visit(node.ElementIndex)!, Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitForEachStructExpression"/>.</summary>
    protected internal virtual JitExpression VisitForEachStruct(JitForEachStructExpression node)
        => node.Update(Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitFieldInit"/> binding inside a <see cref="JitNewStructExpression"/>.</summary>
    protected virtual JitFieldInit VisitFieldInit(JitFieldInit init)
        => init.Update(Visit(init.Value)!);

    /// <summary>Visits a <see cref="JitNewStructExpression"/>.</summary>
    protected internal virtual JitExpression VisitNewStruct(JitNewStructExpression node)
    {
        ImmutableArray<JitFieldInit>.Builder? builder = null;
        for (int i = 0; i < node.Initializers.Length; i++)
        {
            var cur = node.Initializers[i];
            var visited = VisitFieldInit(cur);
            if (builder is not null)
            {
                builder.Add(visited);
            }
            else if (!ReferenceEquals(visited.Value, cur.Value))
            {
                builder = ImmutableArray.CreateBuilder<JitFieldInit>(node.Initializers.Length);
                for (int j = 0; j < i; j++) builder.Add(node.Initializers[j]);
                builder.Add(visited);
            }
        }
        return node.Update(builder?.MoveToImmutable() ?? node.Initializers);
    }

    /// <summary>Visits a <see cref="JitStoreStructExpression"/>.</summary>
    protected internal virtual JitExpression VisitStoreStruct(JitStoreStructExpression node)
        => node.Update(node.Window, Visit(node.Value)!);

    /// <summary>Visits a <see cref="JitCheckNotNullExpression"/>.</summary>
    protected internal virtual JitExpression VisitCheckNotNull(JitCheckNotNullExpression node)
        => node.Update(Visit(node.Target)!);

    /// <summary>Visits a <see cref="JitStringLengthExpression"/>.</summary>
    protected internal virtual JitExpression VisitStringLength(JitStringLengthExpression node)
        => node.Update(Visit(node.Target)!);

    /// <summary>Visits a <see cref="JitStringCharExpression"/>.</summary>
    protected internal virtual JitExpression VisitStringChar(JitStringCharExpression node)
        => node.Update(Visit(node.Target)!, Visit(node.Index)!);

    /// <summary>Visits a <see cref="JitStringSliceScopeExpression"/>.</summary>
    protected internal virtual JitExpression VisitStringSliceScope(JitStringSliceScopeExpression node)
        => node.Update(Visit(node.Target)!, Visit(node.StartIndex)!, Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitArrayLengthExpression"/>.</summary>
    protected internal virtual JitExpression VisitArrayLength(JitArrayLengthExpression node)
        => node.Update(Visit(node.Target)!);

    /// <summary>Visits a <see cref="JitArrayGetExpression"/>.</summary>
    protected internal virtual JitExpression VisitArrayGet(JitArrayGetExpression node)
        => node.Update(Visit(node.Target)!, Visit(node.Index)!);

    /// <summary>Visits a <see cref="JitArraySetExpression"/>.</summary>
    protected internal virtual JitExpression VisitArraySet(JitArraySetExpression node)
        => node.Update(Visit(node.Target)!, Visit(node.Index)!, Visit(node.Value)!);

    /// <summary>Visits a <see cref="JitArraySliceScopeExpression"/>.</summary>
    protected internal virtual JitExpression VisitArraySliceScope(JitArraySliceScopeExpression node)
        => node.Update(Visit(node.Target)!, Visit(node.StartIndex)!, Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitForEachArrayExpression"/>.</summary>
    protected internal virtual JitExpression VisitForEachArray(JitForEachArrayExpression node)
        => node.Update(Visit(node.Target)!, Visit(node.Body)!);

    /// <summary>Visits a <see cref="JitIsExactTypeExpression"/>.</summary>
    protected internal virtual JitExpression VisitIsExactType(JitIsExactTypeExpression node)
        => node.Update(Visit(node.Target)!);

    /// <summary>Visits a <see cref="JitCheckExactTypeExpression"/>.</summary>
    protected internal virtual JitExpression VisitCheckExactType(JitCheckExactTypeExpression node)
        => node.Update(Visit(node.Target)!);

    /// <summary>Visits a <see cref="JitGuardTypeExpression"/>.</summary>
    protected internal virtual JitExpression VisitGuardType(JitGuardTypeExpression node)
        => node.Update(Visit(node.Target)!, Visit(node.FastPath)!, Visit(node.Fallback)!);

    /// <summary>Visits a <see cref="JitTypeCase"/> clause inside a <see cref="JitTypeDispatchExpression"/>.</summary>
    protected virtual JitTypeCase VisitTypeCase(JitTypeCase typeCase)
        => typeCase.Update(Visit(typeCase.Body)!);

    /// <summary>Visits a <see cref="JitTypeDispatchExpression"/>.</summary>
    protected internal virtual JitExpression VisitTypeDispatch(JitTypeDispatchExpression node)
    {
        var target = Visit(node.Target)!;
        var fallback = Visit(node.Fallback)!;
        ImmutableArray<JitTypeCase>.Builder? builder = null;
        for (int i = 0; i < node.Cases.Length; i++)
        {
            var cur = node.Cases[i];
            var visited = VisitTypeCase(cur);
            if (builder is not null)
            {
                builder.Add(visited);
            }
            else if (!ReferenceEquals(visited, cur))
            {
                builder = ImmutableArray.CreateBuilder<JitTypeCase>(node.Cases.Length);
                for (int j = 0; j < i; j++) builder.Add(node.Cases[j]);
                builder.Add(visited);
            }
        }
        return node.Update(target, builder?.MoveToImmutable() ?? node.Cases, fallback);
    }
}
