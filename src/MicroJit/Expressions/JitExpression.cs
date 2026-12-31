using System.Collections.Immutable;
using MicroJit.Ir;

namespace MicroJit.Expressions;

/// <summary>
/// Base class and static factory for MicroJit's high-level, NativeAOT-safe expression tree API.
/// </summary>
/// <remarks>
/// Mirrors the ergonomics and structure of <c>System.Linq.Expressions.Expression</c> using MicroJit's own
/// strongly-typed <see cref="JitType"/> system (zero reflection, zero IL emission). Trees lower cleanly to
/// verified <see cref="IrModule"/> IR and compile to native x64/ARM64 machine code or the IR interpreter.
/// </remarks>
/// <example>
/// <code language="csharp">
/// var x = JitExpression.Parameter(JitType.Double, "x");
/// var y = JitExpression.Parameter(JitType.Double, "y");
///
/// var lambda = JitExpression.Func&lt;double, double, double&gt;(
///     JitExpression.Sqrt(x * x + y * y),
///     x, y);
///
/// using var compiled = lambda.Compile();
/// double h = compiled.Delegate(3.0, 4.0); // 5.0
/// </code>
/// </example>
public abstract partial class JitExpression
{
    private static readonly JitDefaultExpression s_empty = new(JitType.Void);
    private static readonly JitDefaultExpression s_null = new(JitType.Object);
    private static readonly JitConstantExpression s_true = new(JitType.Bool, 1);
    private static readonly JitConstantExpression s_false = new(JitType.Bool, 0);

    /// <summary>Gets the node kind of this expression.</summary>
    public abstract JitExpressionType NodeType { get; }

    /// <summary>Gets the static <see cref="JitType"/> produced by evaluating this expression.</summary>
    public abstract JitType Type { get; }

    /// <summary>Dispatches this node to the appropriate visit method on <paramref name="visitor"/>.</summary>
    /// <param name="visitor">The visitor traversing this expression tree.</param>
    /// <returns>The original or rewritten expression.</returns>
    protected internal abstract JitExpression Accept(JitExpressionVisitor visitor);

    // =========================================================================
    // Implicit Constant Conversions & C# Operator Overloads
    // (== and != are intentionally NOT overloaded so reference equality on AST nodes is preserved.)
    // =========================================================================

    /// <summary>Implicitly wraps a <see cref="bool"/> literal as a <see cref="JitConstantExpression"/>.</summary>
    public static implicit operator JitExpression(bool value) => Constant(value);

    /// <summary>Implicitly wraps an <see cref="int"/> literal as a <see cref="JitConstantExpression"/>.</summary>
    public static implicit operator JitExpression(int value) => Constant(value);

    /// <summary>Implicitly wraps a <see cref="long"/> literal as a <see cref="JitConstantExpression"/>.</summary>
    public static implicit operator JitExpression(long value) => Constant(value);

    /// <summary>Implicitly wraps a <see cref="float"/> literal as a <see cref="JitConstantExpression"/>.</summary>
    public static implicit operator JitExpression(float value) => Constant(value);

    /// <summary>Implicitly wraps a <see cref="double"/> literal as a <see cref="JitConstantExpression"/>.</summary>
    public static implicit operator JitExpression(double value) => Constant(value);

    /// <summary>Creates an <see cref="Add"/> expression.</summary>
    public static JitBinaryExpression operator +(JitExpression left, JitExpression right) => Add(left, right);

    /// <summary>Creates a <see cref="Subtract"/> expression.</summary>
    public static JitBinaryExpression operator -(JitExpression left, JitExpression right) => Subtract(left, right);

    /// <summary>Creates a <see cref="Multiply"/> expression.</summary>
    public static JitBinaryExpression operator *(JitExpression left, JitExpression right) => Multiply(left, right);

    /// <summary>Creates a <see cref="Divide"/> expression.</summary>
    public static JitBinaryExpression operator /(JitExpression left, JitExpression right) => Divide(left, right);

    /// <summary>Creates a <see cref="Modulo"/> expression.</summary>
    public static JitBinaryExpression operator %(JitExpression left, JitExpression right) => Modulo(left, right);

    /// <summary>Creates a <see cref="Negate"/> expression.</summary>
    public static JitUnaryExpression operator -(JitExpression operand) => Negate(operand);

    /// <summary>Creates a <see cref="UnaryPlus"/> expression.</summary>
    public static JitUnaryExpression operator +(JitExpression operand) => UnaryPlus(operand);

    /// <summary>Creates a logical <see cref="Not"/> expression on a <see cref="JitType.Bool"/> operand.</summary>
    public static JitUnaryExpression operator !(JitExpression operand) => Not(operand);

    /// <summary>Creates a bitwise <see cref="OnesComplement"/> expression on an integer operand.</summary>
    public static JitUnaryExpression operator ~(JitExpression operand) => OnesComplement(operand);

    /// <summary>Creates a bitwise or boolean <see cref="And"/> expression.</summary>
    public static JitBinaryExpression operator &(JitExpression left, JitExpression right) => And(left, right);

    /// <summary>Creates a bitwise or boolean <see cref="Or"/> expression.</summary>
    public static JitBinaryExpression operator |(JitExpression left, JitExpression right) => Or(left, right);

    /// <summary>Creates a bitwise or boolean <see cref="ExclusiveOr"/> expression.</summary>
    public static JitBinaryExpression operator ^(JitExpression left, JitExpression right) => ExclusiveOr(left, right);

    // =========================================================================
    // Constants, Defaults, Parameters & Labels
    // =========================================================================

    /// <summary>Creates a <see cref="JitType.Bool"/> constant expression.</summary>
    public static JitConstantExpression Constant(bool value) => value ? s_true : s_false;

    /// <summary>Creates a <see cref="JitType.Int32"/> constant expression.</summary>
    public static JitConstantExpression Constant(int value) => new(JitType.Int32, value);

    /// <summary>Creates a <see cref="JitType.Int64"/> constant expression.</summary>
    public static JitConstantExpression Constant(long value) => new(JitType.Int64, value);

    /// <summary>Creates a <see cref="JitType.Single"/> constant expression.</summary>
    public static JitConstantExpression Constant(float value) => new(JitType.Single, (uint)BitConverter.SingleToInt32Bits(value));

    /// <summary>Creates a <see cref="JitType.Double"/> constant expression.</summary>
    public static JitConstantExpression Constant(double value) => new(JitType.Double, BitConverter.DoubleToInt64Bits(value));

    /// <summary>Creates a <see cref="JitDefaultExpression"/> producing the default value of <paramref name="type"/> (<c>false</c>, <c>0</c>, <c>0L</c>, <c>0.0f</c>, <c>0.0</c>, <see langword="null"/>, or <see cref="JitType.Void"/>).</summary>
    public static JitDefaultExpression Default(JitType type)
    {
        if (type.IsNonEscapingType())
            throw new ArgumentException($"{type} has no default value.", nameof(type));
        return type switch
        {
            JitType.Void => s_empty,
            JitType.Object => s_null,
            _ => new JitDefaultExpression(type),
        };
    }

    /// <summary>Returns a <see cref="JitType.Void"/> no-op expression (equivalent to <c>Expression.Empty()</c>).</summary>
    public static JitDefaultExpression Empty() => s_empty;

    /// <summary>Returns a <see cref="JitType.Object"/> <see langword="null"/> handle expression (<c>0L</c>).</summary>
    public static JitDefaultExpression Null() => s_null;

    /// <summary>Creates a <see cref="JitParameterExpression"/> representing a lambda parameter or local variable.</summary>
    /// <param name="type">The value <see cref="JitType"/> of the parameter (<see cref="JitType.Bool"/>, <see cref="JitType.Int32"/>, <see cref="JitType.Int64"/>, <see cref="JitType.Single"/>, <see cref="JitType.Double"/>, or <see cref="JitType.Object"/>).</param>
    /// <param name="name">Optional name used for diagnostics and <see cref="object.ToString"/>.</param>
    public static JitParameterExpression Parameter(JitType type, string? name = null)
    {
        if (!type.IsStorableValue())
            throw new ArgumentException($"Parameter type must be Bool, Int32, Int64, Single, Double, or Object (got {type}).", nameof(type));
        return new JitParameterExpression(type, name);
    }

    /// <summary>
    /// Creates a strongly-typed <see cref="JitParameterExpression"/> inferred from CLR type <typeparamref name="T"/>
    /// (supporting <see cref="bool"/>, <see cref="int"/>, <see cref="long"/>, <see cref="float"/>, <see cref="double"/>, any .NET reference type, and any delegate type).
    /// </summary>
    /// <typeparam name="T">The CLR type of the parameter (value types: <c>bool</c>, <c>int</c>, <c>long</c>, <c>float</c>, <c>double</c>; any reference type or delegate maps to <see cref="JitType.Object"/>).</typeparam>
    /// <param name="name">Optional name used for diagnostics and <see cref="object.ToString"/>.</param>
    public static JitParameterExpression Parameter<T>(string? name = null)
        => new(JitTypeHelpers.FromClrType<T>(), name, typeof(T));

    /// <summary>Creates a <see cref="JitParameterExpression"/> representing a block-scoped mutable local variable (alias for <see cref="Parameter(JitType, string?)"/>).</summary>
    /// <param name="type">The value <see cref="JitType"/> of the variable.</param>
    /// <param name="name">Optional name used for diagnostics and <see cref="object.ToString"/>.</param>
    public static JitParameterExpression Variable(JitType type, string? name = null) => Parameter(type, name);

    /// <summary>
    /// Creates a strongly-typed block-scoped mutable local variable inferred from CLR type <typeparamref name="T"/>
    /// (alias for <see cref="Parameter{T}(string?)"/>).
    /// </summary>
    /// <typeparam name="T">The CLR type of the variable.</typeparam>
    /// <param name="name">Optional name used for diagnostics and <see cref="object.ToString"/>.</param>
    public static JitParameterExpression Variable<T>(string? name = null) => Parameter<T>(name);

    /// <summary>Creates a <see cref="JitType.Void"/> <see cref="JitLabelTarget"/> for <c>goto</c>, <c>break</c>, or <c>continue</c>.</summary>
    public static JitLabelTarget Label(string? name = null) => new(JitType.Void, name);

    /// <summary>Creates a <see cref="JitLabelTarget"/> carrying a value of type <paramref name="type"/>.</summary>
    public static JitLabelTarget Label(JitType type, string? name = null) => new(type, name);

    // =========================================================================
    // Arithmetic
    // =========================================================================

    /// <summary>Creates an addition expression (<c>left + right</c>) on matching numeric operands.</summary>
    public static JitBinaryExpression Add(JitExpression left, JitExpression right) => MakeNumericBinary(JitExpressionType.Add, left, right);

    /// <summary>Creates a subtraction expression (<c>left - right</c>) on matching numeric operands.</summary>
    public static JitBinaryExpression Subtract(JitExpression left, JitExpression right) => MakeNumericBinary(JitExpressionType.Subtract, left, right);

    /// <summary>Creates a multiplication expression (<c>left * right</c>) on matching numeric operands.</summary>
    public static JitBinaryExpression Multiply(JitExpression left, JitExpression right) => MakeNumericBinary(JitExpressionType.Multiply, left, right);

    /// <summary>Creates a division expression (<c>left / right</c>) on matching numeric operands (traps cleanly on integer divide-by-zero or <c>MinValue / -1</c>).</summary>
    public static JitBinaryExpression Divide(JitExpression left, JitExpression right) => MakeNumericBinary(JitExpressionType.Divide, left, right);

    /// <summary>Creates a signed integer remainder expression (<c>left % right</c>) on matching <see cref="JitType.Int32"/> or <see cref="JitType.Int64"/> operands.</summary>
    public static JitBinaryExpression Modulo(JitExpression left, JitExpression right) => MakeIntegerBinary(JitExpressionType.Modulo, left, right);

    /// <summary>Creates an unsigned integer division expression (<c>(uint)left / (uint)right</c> or <c>(ulong)left / (ulong)right</c>) on matching <see cref="JitType.Int32"/> or <see cref="JitType.Int64"/> operands (traps cleanly on divide-by-zero; strength-reduces constant divisors).</summary>
    public static JitBinaryExpression DivideUnsigned(JitExpression left, JitExpression right) => MakeIntegerBinary(JitExpressionType.DivideUnsigned, left, right);

    /// <summary>Creates an unsigned integer remainder expression (<c>(uint)left % (uint)right</c> or <c>(ulong)left % (ulong)right</c>) on matching <see cref="JitType.Int32"/> or <see cref="JitType.Int64"/> operands.</summary>
    public static JitBinaryExpression ModuloUnsigned(JitExpression left, JitExpression right) => MakeIntegerBinary(JitExpressionType.ModuloUnsigned, left, right);

    /// <summary>Creates an arithmetic negation expression (<c>-operand</c>) on a numeric operand.</summary>
    public static JitUnaryExpression Negate(JitExpression operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        if (!operand.Type.IsNumeric())
            throw new ArgumentException($"Negate requires Int32, Int64, Single, or Double operand (got {operand.Type}).", nameof(operand));
        return new JitUnaryExpression(JitExpressionType.Negate, operand, operand.Type);
    }

    /// <summary>Creates a unary plus expression (<c>+operand</c>) on a numeric operand.</summary>
    public static JitUnaryExpression UnaryPlus(JitExpression operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        if (!operand.Type.IsNumeric())
            throw new ArgumentException($"UnaryPlus requires Int32, Int64, Single, or Double operand (got {operand.Type}).", nameof(operand));
        return new JitUnaryExpression(JitExpressionType.UnaryPlus, operand, operand.Type);
    }

    // =========================================================================
    // Bitwise, Bit Manipulation, Shifts & Boolean Logic
    // =========================================================================

    /// <summary>Creates a bitwise (integer) or eager boolean AND expression (<c>left &amp; right</c>).</summary>
    public static JitBinaryExpression And(JitExpression left, JitExpression right) => MakeIntOrBoolBinary(JitExpressionType.And, left, right);

    /// <summary>Creates a bitwise (integer) or eager boolean OR expression (<c>left | right</c>).</summary>
    public static JitBinaryExpression Or(JitExpression left, JitExpression right) => MakeIntOrBoolBinary(JitExpressionType.Or, left, right);

    /// <summary>Creates a bitwise (integer) or boolean XOR expression (<c>left ^ right</c>).</summary>
    public static JitBinaryExpression ExclusiveOr(JitExpression left, JitExpression right) => MakeIntOrBoolBinary(JitExpressionType.ExclusiveOr, left, right);

    /// <summary>Creates a bitwise ones' complement expression (<c>~operand</c>) on an integer operand.</summary>
    public static JitUnaryExpression OnesComplement(JitExpression operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        if (!operand.Type.IsInteger())
            throw new ArgumentException($"OnesComplement requires Int32 or Int64 operand (got {operand.Type}).", nameof(operand));
        return new JitUnaryExpression(JitExpressionType.OnesComplement, operand, operand.Type);
    }

    /// <summary>Counts leading zero bits in an <see cref="JitType.Int32"/> or <see cref="JitType.Int64"/> operand (<c>0..32</c> or <c>0..64</c>), returning the same integer type.</summary>
    public static JitUnaryExpression LeadingZeroCount(JitExpression operand) => MakeIntegerUnary(JitExpressionType.LeadingZeroCount, operand);

    /// <summary>Counts trailing zero bits in an <see cref="JitType.Int32"/> or <see cref="JitType.Int64"/> operand (<c>0..32</c> or <c>0..64</c>), returning the same integer type.</summary>
    public static JitUnaryExpression TrailingZeroCount(JitExpression operand) => MakeIntegerUnary(JitExpressionType.TrailingZeroCount, operand);

    /// <summary>Counts set 1-bits (population count) in an <see cref="JitType.Int32"/> or <see cref="JitType.Int64"/> operand (<c>0..32</c> or <c>0..64</c>), returning the same integer type.</summary>
    public static JitUnaryExpression PopCount(JitExpression operand) => MakeIntegerUnary(JitExpressionType.PopCount, operand);

    /// <summary>Creates a left-shift expression (<c>left &lt;&lt; right</c>) on matching integer operands.</summary>
    public static JitBinaryExpression LeftShift(JitExpression left, JitExpression right) => MakeShiftBinary(JitExpressionType.LeftShift, left, right);

    /// <summary>Creates an arithmetic (sign-extending) right-shift expression (<c>left &gt;&gt; right</c>).</summary>
    public static JitBinaryExpression RightShift(JitExpression left, JitExpression right) => MakeShiftBinary(JitExpressionType.RightShift, left, right);

    /// <summary>Creates a logical (zero-filling) unsigned right-shift expression (<c>left &gt;&gt;&gt; right</c>).</summary>
    public static JitBinaryExpression UnsignedRightShift(JitExpression left, JitExpression right) => MakeShiftBinary(JitExpressionType.UnsignedRightShift, left, right);

    /// <summary>Creates a short-circuiting boolean AND expression (<c>left &amp;&amp; right</c>); <paramref name="right"/> is not evaluated if <paramref name="left"/> is <see langword="false"/>.</summary>
    public static JitBinaryExpression AndAlso(JitExpression left, JitExpression right)
    {
        RequireType(left, JitType.Bool, nameof(left));
        RequireType(right, JitType.Bool, nameof(right));
        return new JitBinaryExpression(JitExpressionType.AndAlso, left, right, JitType.Bool);
    }

    /// <summary>Creates a short-circuiting boolean OR expression (<c>left || right</c>); <paramref name="right"/> is not evaluated if <paramref name="left"/> is <see langword="true"/>.</summary>
    public static JitBinaryExpression OrElse(JitExpression left, JitExpression right)
    {
        RequireType(left, JitType.Bool, nameof(left));
        RequireType(right, JitType.Bool, nameof(right));
        return new JitBinaryExpression(JitExpressionType.OrElse, left, right, JitType.Bool);
    }

    /// <summary>Creates a logical boolean NOT expression (<c>!operand</c>) or bitwise NOT when <paramref name="operand"/> is an integer.</summary>
    public static JitUnaryExpression Not(JitExpression operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        if (operand.Type == JitType.Bool)
            return new JitUnaryExpression(JitExpressionType.Not, operand, JitType.Bool);
        if (operand.Type.IsInteger())
            return new JitUnaryExpression(JitExpressionType.OnesComplement, operand, operand.Type);
        throw new ArgumentException($"Not requires Bool, Int32, or Int64 operand (got {operand.Type}).", nameof(operand));
    }

    // =========================================================================
    // Comparisons (produce JitType.Bool)
    // =========================================================================

    /// <summary>Creates an equality comparison (<c>left == right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression Equal(JitExpression left, JitExpression right) => MakeEqualityComparison(JitExpressionType.Equal, left, right);

    /// <summary>Creates an inequality comparison (<c>left != right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression NotEqual(JitExpression left, JitExpression right) => MakeEqualityComparison(JitExpressionType.NotEqual, left, right);

    /// <summary>Creates a signed or floating-point less-than comparison (<c>left &lt; right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression LessThan(JitExpression left, JitExpression right) => MakeOrderedComparison(JitExpressionType.LessThan, left, right);

    /// <summary>Creates a signed or floating-point less-than-or-equal comparison (<c>left &lt;= right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression LessThanOrEqual(JitExpression left, JitExpression right) => MakeOrderedComparison(JitExpressionType.LessThanOrEqual, left, right);

    /// <summary>Creates a signed or floating-point greater-than comparison (<c>left &gt; right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression GreaterThan(JitExpression left, JitExpression right) => MakeOrderedComparison(JitExpressionType.GreaterThan, left, right);

    /// <summary>Creates a signed or floating-point greater-than-or-equal comparison (<c>left &gt;= right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression GreaterThanOrEqual(JitExpression left, JitExpression right) => MakeOrderedComparison(JitExpressionType.GreaterThanOrEqual, left, right);

    /// <summary>Creates an unsigned 32-bit or 64-bit less-than comparison (<c>(uint)left &lt; (uint)right</c> or <c>(ulong)left &lt; (ulong)right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression LessThanUnsigned(JitExpression left, JitExpression right) => MakeUnsignedComparison(JitExpressionType.LessThanUnsigned, left, right);

    /// <summary>Creates an unsigned 32-bit or 64-bit less-than-or-equal comparison (<c>(uint)left &lt;= (uint)right</c> or <c>(ulong)left &lt;= (ulong)right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression LessThanOrEqualUnsigned(JitExpression left, JitExpression right) => MakeUnsignedComparison(JitExpressionType.LessThanOrEqualUnsigned, left, right);

    /// <summary>Creates an unsigned 32-bit or 64-bit greater-than comparison (<c>(uint)left &gt; (uint)right</c> or <c>(ulong)left &gt; (ulong)right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression GreaterThanUnsigned(JitExpression left, JitExpression right) => MakeUnsignedComparison(JitExpressionType.GreaterThanUnsigned, left, right);

    /// <summary>Creates an unsigned 32-bit or 64-bit greater-than-or-equal comparison (<c>(uint)left &gt;= (uint)right</c> or <c>(ulong)left &gt;= (ulong)right</c>) returning <see cref="JitType.Bool"/>.</summary>
    public static JitBinaryExpression GreaterThanOrEqualUnsigned(JitExpression left, JitExpression right) => MakeUnsignedComparison(JitExpressionType.GreaterThanOrEqualUnsigned, left, right);

    // =========================================================================
    // Conversions & Floating-Point Math
    // =========================================================================

    /// <summary>Creates a scalar type conversion expression between any two scalar types (<see cref="JitType.Bool"/>, <see cref="JitType.Int32"/>, <see cref="JitType.Int64"/>, <see cref="JitType.Single"/>, <see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Convert(JitExpression operand, JitType targetType)
    {
        ArgumentNullException.ThrowIfNull(operand);
        if (!operand.Type.IsScalarValue())
            throw new ArgumentException($"Cannot convert from {operand.Type}.", nameof(operand));
        if (!targetType.IsScalarValue())
            throw new ArgumentException($"Cannot convert to {targetType}.", nameof(targetType));
        return new JitUnaryExpression(JitExpressionType.Convert, operand, targetType);
    }

    /// <summary>Creates a zero-extending conversion from <see cref="JitType.Int32"/> to <see cref="JitType.Int64"/>.</summary>
    public static JitUnaryExpression ConvertUnsignedToInt64(JitExpression operand)
    {
        RequireType(operand, JitType.Int32, nameof(operand));
        return new JitUnaryExpression(JitExpressionType.ConvertUnsigned, operand, JitType.Int64);
    }

    /// <summary>Reinterprets the 64-bit IEEE-754 representation of a <see cref="JitType.Double"/> as a <see cref="JitType.Int64"/>.</summary>
    public static JitUnaryExpression BitCastToInt64(JitExpression operand)
    {
        RequireType(operand, JitType.Double, nameof(operand));
        return new JitUnaryExpression(JitExpressionType.BitCast, operand, JitType.Int64);
    }

    /// <summary>Reinterprets the 64-bit pattern of a <see cref="JitType.Int64"/> as a <see cref="JitType.Double"/>.</summary>
    public static JitUnaryExpression BitCastToDouble(JitExpression operand)
    {
        RequireType(operand, JitType.Int64, nameof(operand));
        return new JitUnaryExpression(JitExpressionType.BitCast, operand, JitType.Double);
    }

    /// <summary>Reinterprets the 32-bit IEEE-754 representation of a <see cref="JitType.Single"/> as an <see cref="JitType.Int32"/>.</summary>
    public static JitUnaryExpression BitCastToInt32(JitExpression operand)
    {
        RequireType(operand, JitType.Single, nameof(operand));
        return new JitUnaryExpression(JitExpressionType.BitCast, operand, JitType.Int32);
    }

    /// <summary>Reinterprets the 32-bit pattern of an <see cref="JitType.Int32"/> as a <see cref="JitType.Single"/>.</summary>
    public static JitUnaryExpression BitCastToSingle(JitExpression operand)
    {
        RequireType(operand, JitType.Int32, nameof(operand));
        return new JitUnaryExpression(JitExpressionType.BitCast, operand, JitType.Single);
    }

    /// <summary>Creates a hardware single- or double-precision square root expression (<see cref="JitType.Single"/> or <see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Sqrt(JitExpression operand) => MakeFloatingPointUnary(JitExpressionType.Sqrt, operand);

    /// <summary>Creates a single- or double-precision absolute value expression (<see cref="JitType.Single"/> or <see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Abs(JitExpression operand) => MakeFloatingPointUnary(JitExpressionType.Abs, operand);

    /// <summary>Creates a single- or double-precision floor expression (<see cref="JitType.Single"/> or <see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Floor(JitExpression operand) => MakeFloatingPointUnary(JitExpressionType.Floor, operand);

    /// <summary>Creates a single- or double-precision ceiling expression (<see cref="JitType.Single"/> or <see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Ceiling(JitExpression operand) => MakeFloatingPointUnary(JitExpressionType.Ceiling, operand);

    /// <summary>Creates a single- or double-precision minimum expression on matching <see cref="JitType.Single"/> or <see cref="JitType.Double"/> operands.</summary>
    public static JitBinaryExpression Min(JitExpression left, JitExpression right) => MakeFloatingPointBinary(JitExpressionType.Min, left, right);

    /// <summary>Creates a single- or double-precision maximum expression on matching <see cref="JitType.Single"/> or <see cref="JitType.Double"/> operands.</summary>
    public static JitBinaryExpression Max(JitExpression left, JitExpression right) => MakeFloatingPointBinary(JitExpressionType.Max, left, right);

    /// <summary>Creates an IEEE-754 single-rounding fused multiply-add expression (<c>a * b + c</c>) on matching <see cref="JitType.Single"/> or <see cref="JitType.Double"/> operands.</summary>
    public static JitFmaExpression FusedMultiplyAdd(JitExpression a, JitExpression b, JitExpression c)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(c);
        if (!a.Type.IsFloatingPoint() || b.Type != a.Type || c.Type != a.Type)
            throw new ArgumentException($"FusedMultiplyAdd requires matching Single or Double operands (got {a.Type}, {b.Type}, and {c.Type}).");
        return new JitFmaExpression(a, b, c, a.Type);
    }

    /// <summary>Creates an IEEE-754 single-rounding fused multiply-add expression (<c>a * b + c</c>; alias for <see cref="FusedMultiplyAdd"/>).</summary>
    public static JitFmaExpression Fma(JitExpression a, JitExpression b, JitExpression c) => FusedMultiplyAdd(a, b, c);

    /// <summary>Creates a direct native <c>libm</c> sine expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Sin(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Sin, operand);

    /// <summary>Creates a direct native <c>libm</c> cosine expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Cos(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Cos, operand);

    /// <summary>Creates a direct native <c>libm</c> tangent expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Tan(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Tan, operand);

    /// <summary>Creates a direct native <c>libm</c> arcsine expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Asin(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Asin, operand);

    /// <summary>Creates a direct native <c>libm</c> arccosine expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Acos(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Acos, operand);

    /// <summary>Creates a direct native <c>libm</c> arctangent expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Atan(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Atan, operand);

    /// <summary>Creates a direct native <c>libm</c> hyperbolic sine expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Sinh(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Sinh, operand);

    /// <summary>Creates a direct native <c>libm</c> hyperbolic cosine expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Cosh(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Cosh, operand);

    /// <summary>Creates a direct native <c>libm</c> hyperbolic tangent expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Tanh(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Tanh, operand);

    /// <summary>Creates a direct native <c>libm</c> exponential expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Exp(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Exp, operand);

    /// <summary>Creates a direct native <c>libm</c> natural logarithm expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Log(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Log, operand);

    /// <summary>Creates a direct native <c>libm</c> base-10 logarithm expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Log10(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Log10, operand);

    /// <summary>Creates a direct native <c>libm</c> base-2 logarithm expression (<see cref="JitType.Double"/>).</summary>
    public static JitUnaryExpression Log2(JitExpression operand) => MakeDoubleUnary(JitExpressionType.Log2, operand);

    /// <summary>Creates a direct native <c>libm</c> power expression (<c>Math.Pow(x, y)</c>, <see cref="JitType.Double"/>).</summary>
    public static JitBinaryExpression Pow(JitExpression left, JitExpression right)
    {
        RequireType(left, JitType.Double, nameof(left));
        RequireType(right, JitType.Double, nameof(right));
        return new JitBinaryExpression(JitExpressionType.Pow, left, right, JitType.Double);
    }

    /// <summary>Creates a direct native <c>libm</c> two-argument arctangent expression (<c>Math.Atan2(y, x)</c>, <see cref="JitType.Double"/>).</summary>
    public static JitBinaryExpression Atan2(JitExpression y, JitExpression x)
    {
        RequireType(y, JitType.Double, nameof(y));
        RequireType(x, JitType.Double, nameof(x));
        return new JitBinaryExpression(JitExpressionType.Atan2, y, x, JitType.Double);
    }

    // =========================================================================
    // Assignments & Compound Assignments
    // =========================================================================

    /// <summary>Creates an assignment expression (<c>left = right</c>) targeting a mutable <see cref="JitParameterExpression"/> (including physically-promoted <see cref="JitType.Struct"/> locals).</summary>
    public static JitBinaryExpression Assign(JitParameterExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Type == JitType.Struct)
        {
            Type? rightClr = GetExpressionClrType(right);
            if ((right.Type is not (JitType.Struct or JitType.BufferWindow)) || rightClr != left.ClrType)
                throw new ArgumentException(
                    $"Struct variable '{left}' of type '{left.ClrType?.Name}' can only be assigned a NewStruct, StructVariable, or struct window of the same type (got {right.Type} '{rightClr?.Name}').",
                    nameof(right));
            return new JitBinaryExpression(JitExpressionType.Assign, left, right, JitType.Void);
        }

        RequireAssignable(left, nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(JitExpressionType.Assign, left, right, left.Type);
    }

    /// <summary>Creates a compound addition assignment (<c>left += right</c>).</summary>
    public static JitBinaryExpression AddAssign(JitParameterExpression left, JitExpression right) => MakeNumericCompoundAssign(JitExpressionType.AddAssign, left, right);

    /// <summary>Creates a compound subtraction assignment (<c>left -= right</c>).</summary>
    public static JitBinaryExpression SubtractAssign(JitParameterExpression left, JitExpression right) => MakeNumericCompoundAssign(JitExpressionType.SubtractAssign, left, right);

    /// <summary>Creates a compound multiplication assignment (<c>left *= right</c>).</summary>
    public static JitBinaryExpression MultiplyAssign(JitParameterExpression left, JitExpression right) => MakeNumericCompoundAssign(JitExpressionType.MultiplyAssign, left, right);

    /// <summary>Creates a compound division assignment (<c>left /= right</c>).</summary>
    public static JitBinaryExpression DivideAssign(JitParameterExpression left, JitExpression right) => MakeNumericCompoundAssign(JitExpressionType.DivideAssign, left, right);

    /// <summary>Creates a compound remainder assignment (<c>left %= right</c>) on an integer variable.</summary>
    public static JitBinaryExpression ModuloAssign(JitParameterExpression left, JitExpression right) => MakeIntegerCompoundAssign(JitExpressionType.ModuloAssign, left, right);

    /// <summary>Creates a compound bitwise/boolean AND assignment (<c>left &amp;= right</c>).</summary>
    public static JitBinaryExpression AndAssign(JitParameterExpression left, JitExpression right) => MakeIntOrBoolCompoundAssign(JitExpressionType.AndAssign, left, right);

    /// <summary>Creates a compound bitwise/boolean OR assignment (<c>left |= right</c>).</summary>
    public static JitBinaryExpression OrAssign(JitParameterExpression left, JitExpression right) => MakeIntOrBoolCompoundAssign(JitExpressionType.OrAssign, left, right);

    /// <summary>Creates a compound bitwise/boolean XOR assignment (<c>left ^= right</c>).</summary>
    public static JitBinaryExpression ExclusiveOrAssign(JitParameterExpression left, JitExpression right) => MakeIntOrBoolCompoundAssign(JitExpressionType.ExclusiveOrAssign, left, right);

    /// <summary>Creates a compound left-shift assignment (<c>left &lt;&lt;= right</c>) on an integer variable.</summary>
    public static JitBinaryExpression LeftShiftAssign(JitParameterExpression left, JitExpression right) => MakeShiftCompoundAssign(JitExpressionType.LeftShiftAssign, left, right);

    /// <summary>Creates a compound right-shift assignment (<c>left &gt;&gt;= right</c>) on an integer variable.</summary>
    public static JitBinaryExpression RightShiftAssign(JitParameterExpression left, JitExpression right) => MakeShiftCompoundAssign(JitExpressionType.RightShiftAssign, left, right);

    /// <summary>Creates a prefix increment expression (<c>++variable</c>) that increments and returns the new value.</summary>
    public static JitUnaryExpression PreIncrementAssign(JitParameterExpression variable) => MakeIncDec(JitExpressionType.PreIncrementAssign, variable);

    /// <summary>Creates a prefix decrement expression (<c>--variable</c>) that decrements and returns the new value.</summary>
    public static JitUnaryExpression PreDecrementAssign(JitParameterExpression variable) => MakeIncDec(JitExpressionType.PreDecrementAssign, variable);

    /// <summary>Creates a postfix increment expression (<c>variable++</c>) that increments and returns the previous value.</summary>
    public static JitUnaryExpression PostIncrementAssign(JitParameterExpression variable) => MakeIncDec(JitExpressionType.PostIncrementAssign, variable);

    /// <summary>Creates a postfix decrement expression (<c>variable--</c>) that decrements and returns the previous value.</summary>
    public static JitUnaryExpression PostDecrementAssign(JitParameterExpression variable) => MakeIncDec(JitExpressionType.PostDecrementAssign, variable);

    // =========================================================================
    // Control Flow: Blocks, Conditionals, Loops, Switch, Goto, Label, Trap, Fuel
    // =========================================================================

    /// <summary>Creates a block expression whose type is the type of its last expression.</summary>
    public static JitBlockExpression Block(params JitExpression[] expressions)
        => Block([], (IEnumerable<JitExpression>)expressions);

    /// <summary>Creates a block expression declaring lexically scoped local <paramref name="variables"/>.</summary>
    public static JitBlockExpression Block(IEnumerable<JitParameterExpression> variables, params JitExpression[] expressions)
        => Block(variables, (IEnumerable<JitExpression>)expressions);

    /// <summary>Creates a block expression declaring lexically scoped local <paramref name="variables"/> and evaluating <paramref name="expressions"/> in order.</summary>
    public static JitBlockExpression Block(IEnumerable<JitParameterExpression> variables, IEnumerable<JitExpression> expressions)
    {
        ArgumentNullException.ThrowIfNull(variables);
        ArgumentNullException.ThrowIfNull(expressions);
        var exprList = expressions.ToImmutableArray();
        if (exprList.Length == 0)
            throw new ArgumentException("Block must contain at least one expression.", nameof(expressions));
        return Block(exprList[^1].Type, variables, exprList);
    }

    /// <summary>Creates a block expression with an explicit result <paramref name="type"/> (which may be <see cref="JitType.Void"/> to discard the last expression's value).</summary>
    public static JitBlockExpression Block(JitType type, IEnumerable<JitParameterExpression> variables, IEnumerable<JitExpression> expressions)
    {
        ArgumentNullException.ThrowIfNull(variables);
        ArgumentNullException.ThrowIfNull(expressions);
        if (type.IsNonEscapingType())
            throw new ArgumentException($"Block cannot return a {type}.", nameof(type));

        var varList = variables.ToImmutableArray();
        var seen = new HashSet<JitParameterExpression>(ReferenceEqualityComparer.Instance);
        foreach (var v in varList)
        {
            RequireBlockVariable(v, nameof(variables));
            if (!seen.Add(v))
                throw new ArgumentException($"Duplicate local variable '{v}' in block.", nameof(variables));
        }

        var exprList = expressions.ToImmutableArray();
        if (exprList.Length == 0)
            throw new ArgumentException("Block must contain at least one expression.", nameof(expressions));
        foreach (var e in exprList)
            ArgumentNullException.ThrowIfNull(e, nameof(expressions));

        if (type != JitType.Void && exprList[^1].Type != type)
            throw new ArgumentException($"Block result type {type} does not match last expression type {exprList[^1].Type}.", nameof(type));

        return new JitBlockExpression(varList, exprList, type);
    }

    /// <summary>Creates a ternary conditional expression (<c>test ? ifTrue : ifFalse</c>) whose branches have the same type.</summary>
    public static JitConditionalExpression Condition(JitExpression test, JitExpression ifTrue, JitExpression ifFalse)
    {
        RequireType(test, JitType.Bool, nameof(test));
        ArgumentNullException.ThrowIfNull(ifTrue);
        ArgumentNullException.ThrowIfNull(ifFalse);
        if (ifTrue.Type != ifFalse.Type)
            throw new ArgumentException($"Condition branches must have identical types (got {ifTrue.Type} and {ifFalse.Type}).");
        if (ifTrue.Type.IsNonEscapingType())
            throw new ArgumentException($"Condition cannot return a {ifTrue.Type}.");
        return new JitConditionalExpression(test, ifTrue, ifFalse, ifTrue.Type);
    }

    /// <summary>
    /// Creates a branchless eager conditional selection expression (<c>test ? ifTrue : ifFalse</c>) that evaluates both
    /// <paramref name="ifTrue"/> and <paramref name="ifFalse"/> and selects using hardware conditional moves / SIMD blend masks
    /// (preserving SIMD batch auto-vectorization and direct trap-free scalar ABI eligibility).
    /// </summary>
    public static JitConditionalExpression Select(JitExpression test, JitExpression ifTrue, JitExpression ifFalse)
    {
        RequireType(test, JitType.Bool, nameof(test));
        ArgumentNullException.ThrowIfNull(ifTrue);
        ArgumentNullException.ThrowIfNull(ifFalse);
        if (!ifTrue.Type.IsStorableValue() || ifTrue.Type != ifFalse.Type)
            throw new ArgumentException($"Select requires matching storable value branches (Bool, Int32, Int64, Single, Double, or Object); got {ifTrue.Type} and {ifFalse.Type}.");
        return new JitConditionalExpression(test, ifTrue, ifFalse, ifTrue.Type, isBranchless: true);
    }

    /// <summary>Creates a conditional expression with an explicit result <paramref name="type"/> (allowing <see cref="JitType.Void"/> to discard branch values).</summary>
    public static JitConditionalExpression Condition(JitExpression test, JitExpression ifTrue, JitExpression ifFalse, JitType type)
    {
        RequireType(test, JitType.Bool, nameof(test));
        ArgumentNullException.ThrowIfNull(ifTrue);
        ArgumentNullException.ThrowIfNull(ifFalse);
        if (type.IsNonEscapingType())
            throw new ArgumentException($"Condition cannot return a {type}.", nameof(type));
        if (type != JitType.Void && (ifTrue.Type != type || ifFalse.Type != type))
            throw new ArgumentException($"Both branches must match explicit condition type {type} (got {ifTrue.Type} and {ifFalse.Type}).");
        return new JitConditionalExpression(test, ifTrue, ifFalse, type);
    }

    /// <summary>Creates a void <c>if (test) { ifTrue }</c> statement expression.</summary>
    public static JitConditionalExpression IfThen(JitExpression test, JitExpression ifTrue)
        => Condition(test, ifTrue, Empty(), JitType.Void);

    /// <summary>Creates a void <c>if (test) { ifTrue } else { ifFalse }</c> statement expression.</summary>
    public static JitConditionalExpression IfThenElse(JitExpression test, JitExpression ifTrue, JitExpression ifFalse)
        => Condition(test, ifTrue, ifFalse, JitType.Void);

    /// <summary>
    /// Creates an unconditional <see cref="JitLoopExpression"/> (exited via <paramref name="breakLabel"/> and optionally metered by <paramref name="fuelPerIteration"/>).
    /// </summary>
    public static JitLoopExpression Loop(
        JitExpression body,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 0)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (continueLabel is not null && continueLabel.Type != JitType.Void)
            throw new ArgumentException("Continue label must have Void type.", nameof(continueLabel));
        if (fuelPerIteration < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelPerIteration), "Fuel per iteration cannot be negative.");
        return new JitLoopExpression(body, breakLabel, continueLabel, fuelPerIteration);
    }

    /// <summary>
    /// Creates a structured <c>while (test) { body }</c> loop with optional <paramref name="breakLabel"/>, <paramref name="continueLabel"/>, and <paramref name="fuelPerIteration"/>.
    /// </summary>
    public static JitWhileExpression While(
        JitExpression test,
        JitExpression body,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 0)
    {
        RequireType(test, JitType.Bool, nameof(test));
        ArgumentNullException.ThrowIfNull(body);
        if (breakLabel is not null && breakLabel.Type != JitType.Void)
            throw new ArgumentException("While break label must have Void type (use Loop for valued break labels).", nameof(breakLabel));
        if (continueLabel is not null && continueLabel.Type != JitType.Void)
            throw new ArgumentException("Continue label must have Void type.", nameof(continueLabel));
        if (fuelPerIteration < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelPerIteration), "Fuel per iteration cannot be negative.");
        return new JitWhileExpression(test, body, breakLabel, continueLabel, fuelPerIteration);
    }

    /// <summary>
    /// Creates a structured C#-style <c>for (var variable = initializer; test; step) { body }</c> loop.
    /// </summary>
    public static JitForExpression For(
        JitParameterExpression variable,
        JitExpression initializer,
        JitExpression test,
        JitExpression step,
        JitExpression body,
        JitLabelTarget? breakLabel = null,
        JitLabelTarget? continueLabel = null,
        int fuelPerIteration = 0)
    {
        RequireAssignable(variable, nameof(variable));
        RequireType(initializer, variable.Type, nameof(initializer));
        RequireType(test, JitType.Bool, nameof(test));
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(body);
        if (breakLabel is not null && breakLabel.Type != JitType.Void)
            throw new ArgumentException("For break label must have Void type.", nameof(breakLabel));
        if (continueLabel is not null && continueLabel.Type != JitType.Void)
            throw new ArgumentException("Continue label must have Void type.", nameof(continueLabel));
        if (fuelPerIteration < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelPerIteration), "Fuel per iteration cannot be negative.");
        return new JitForExpression(variable, initializer, test, step, body, breakLabel, continueLabel, fuelPerIteration);
    }

    /// <summary>Creates a <see cref="JitSwitchCase"/> matching one or more distinct 32-bit integer <paramref name="testValues"/>.</summary>
    public static JitSwitchCase SwitchCase(JitExpression body, params int[] testValues)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(testValues);
        if (testValues.Length == 0)
            throw new ArgumentException("SwitchCase must specify at least one test value.", nameof(testValues));
        var set = new HashSet<int>();
        foreach (int v in testValues)
        {
            if (!set.Add(v))
                throw new ArgumentException($"Duplicate test value {v} in SwitchCase.", nameof(testValues));
        }
        return new JitSwitchCase([.. testValues], body);
    }

    /// <summary>Creates a void or valued <see cref="JitSwitchExpression"/> dispatching on an <see cref="JitType.Int32"/> selector.</summary>
    public static JitSwitchExpression Switch(JitExpression switchValue, JitExpression? defaultBody, params JitSwitchCase[] cases)
        => Switch(switchValue, defaultBody, (IEnumerable<JitSwitchCase>)cases);

    /// <summary>Creates a void or valued <see cref="JitSwitchExpression"/> dispatching on an <see cref="JitType.Int32"/> selector.</summary>
    public static JitSwitchExpression Switch(JitExpression switchValue, JitExpression? defaultBody, IEnumerable<JitSwitchCase> cases)
    {
        RequireType(switchValue, JitType.Int32, nameof(switchValue));
        ArgumentNullException.ThrowIfNull(cases);
        var caseArr = cases.ToImmutableArray();
        if (caseArr.Length == 0)
            throw new ArgumentException("Switch must contain at least one case.", nameof(cases));

        JitType resultType = defaultBody?.Type ?? JitType.Void;
        if (resultType.IsNonEscapingType())
            throw new ArgumentException($"Switch cannot return a {resultType}.", nameof(defaultBody));

        var allKeys = new HashSet<int>();
        foreach (var c in caseArr)
        {
            ArgumentNullException.ThrowIfNull(c, nameof(cases));
            if (resultType != JitType.Void && c.Body.Type != resultType)
                throw new ArgumentException($"All switch cases must match default body type {resultType} (case had {c.Body.Type}).");
            foreach (int k in c.TestValues)
            {
                if (!allKeys.Add(k))
                    throw new ArgumentException($"Duplicate switch case value {k}.");
            }
        }

        return new JitSwitchExpression(switchValue, caseArr, defaultBody, resultType);
    }

    /// <summary>Creates an unconditional <c>goto</c> expression targeting <paramref name="target"/>.</summary>
    public static JitGotoExpression Goto(JitLabelTarget target, JitExpression? value = null, JitType type = JitType.Void)
        => MakeGoto(JitGotoKind.Goto, target, value, type);

    /// <summary>Creates a <c>break</c> expression jumping to <paramref name="target"/> (optionally carrying a value).</summary>
    public static JitGotoExpression Break(JitLabelTarget target, JitExpression? value = null, JitType type = JitType.Void)
        => MakeGoto(JitGotoKind.Break, target, value, type);

    /// <summary>Creates a <c>continue</c> expression jumping to <paramref name="target"/>.</summary>
    public static JitGotoExpression Continue(JitLabelTarget target, JitType type = JitType.Void)
        => MakeGoto(JitGotoKind.Continue, target, null, type);

    /// <summary>Creates a <c>return</c> expression jumping to <paramref name="target"/> (with optional value).</summary>
    public static JitGotoExpression Return(JitLabelTarget target, JitExpression? value = null, JitType type = JitType.Void)
        => MakeGoto(JitGotoKind.Return, target, value, type);

    /// <summary>Creates a direct early <c>return</c> from the enclosing lambda (void).</summary>
    public static JitGotoExpression Return(JitType expressionType = JitType.Void)
    {
        if (expressionType.IsNonEscapingType())
            throw new ArgumentException($"Goto expression cannot have {expressionType} type.", nameof(expressionType));
        return new JitGotoExpression(JitGotoKind.Return, null, null, expressionType);
    }

    /// <summary>Creates a direct early <c>return value</c> from the enclosing lambda.</summary>
    public static JitGotoExpression Return(JitExpression value, JitType expressionType = JitType.Void)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!value.Type.IsStorableValue())
            throw new ArgumentException($"Cannot return value of type {value.Type}.", nameof(value));
        if (expressionType.IsNonEscapingType())
            throw new ArgumentException($"Goto expression cannot have {expressionType} type.", nameof(expressionType));
        return new JitGotoExpression(JitGotoKind.Return, null, value, expressionType);
    }

    /// <summary>Places a <see cref="JitLabelExpression"/> for <paramref name="target"/> with an optional fallthrough <paramref name="defaultValue"/>.</summary>
    public static JitLabelExpression Label(JitLabelTarget target, JitExpression? defaultValue = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Type == JitType.Void)
        {
            if (defaultValue is not null)
                throw new ArgumentException("Void label target cannot specify a defaultValue.", nameof(defaultValue));
        }
        else if (defaultValue is not null && defaultValue.Type != target.Type)
        {
            throw new ArgumentException($"Label defaultValue type {defaultValue.Type} does not match label type {target.Type}.", nameof(defaultValue));
        }
        return new JitLabelExpression(target, defaultValue);
    }

    /// <summary>Creates an expression that raises a clean runtime <paramref name="trapKind"/>, typed as <paramref name="type"/> so it can appear inside valued branches.</summary>
    public static JitTrapExpression Trap(TrapKind trapKind = TrapKind.ExplicitTrap, JitType type = JitType.Void)
    {
        if (trapKind == TrapKind.None)
            throw new ArgumentException("TrapKind cannot be None.", nameof(trapKind));
        if (type.IsNonEscapingType())
            throw new ArgumentException($"Trap expression cannot have {type} type.", nameof(type));
        return new JitTrapExpression(trapKind, type);
    }

    /// <summary>Creates an explicit fuel-check expression deducting <paramref name="cost"/> units from the execution fuel budget.</summary>
    public static JitCheckFuelExpression CheckFuel(int cost = 1)
    {
        if (cost <= 0)
            throw new ArgumentOutOfRangeException(nameof(cost), "Fuel cost must be > 0.");
        return new JitCheckFuelExpression(cost);
    }

    // =========================================================================
    // Local Function & Host Helper Calls
    // =========================================================================

    /// <summary>Creates a call to a module function declared via <see cref="JitProgramBuilder.DeclareFunction"/>.</summary>
    public static JitCallExpression Call(JitFunctionSymbol function, params JitExpression[] arguments)
        => Call(function, (IEnumerable<JitExpression>)arguments);

    /// <summary>Creates a call to a module function declared via <see cref="JitProgramBuilder.DeclareFunction"/>.</summary>
    public static JitCallExpression Call(JitFunctionSymbol function, IEnumerable<JitExpression> arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);
        var argArr = ValidateCallArgs(function.ParameterTypes, arguments, function.Name);
        return new JitCallExpression(function, argArr);
    }

    /// <summary>
    /// Creates a guaranteed zero-stack-growth tail call to a module function declared via <see cref="JitProgramBuilder.DeclareFunction"/>
    /// (charging 1 fuel unit by default and returning directly from the enclosing lambda).
    /// </summary>
    public static JitCallExpression TailCall(JitFunctionSymbol function, params JitExpression[] arguments)
        => TailCall(function, fuelCost: 1, (IEnumerable<JitExpression>)arguments);

    /// <summary>
    /// Creates a guaranteed zero-stack-growth tail call to a module function declared via <see cref="JitProgramBuilder.DeclareFunction"/>
    /// (charging 1 fuel unit by default and returning directly from the enclosing lambda).
    /// </summary>
    public static JitCallExpression TailCall(JitFunctionSymbol function, IEnumerable<JitExpression> arguments)
        => TailCall(function, fuelCost: 1, arguments);

    /// <summary>
    /// Creates a guaranteed zero-stack-growth tail call to a module function declared via <see cref="JitProgramBuilder.DeclareFunction"/>
    /// charging <paramref name="fuelCost"/> fuel units (<c>&gt;= 0</c>) and returning directly from the enclosing lambda.
    /// </summary>
    public static JitCallExpression TailCall(JitFunctionSymbol function, int fuelCost, params JitExpression[] arguments)
        => TailCall(function, fuelCost, (IEnumerable<JitExpression>)arguments);

    /// <summary>
    /// Creates a guaranteed zero-stack-growth tail call to a module function declared via <see cref="JitProgramBuilder.DeclareFunction"/>
    /// charging <paramref name="fuelCost"/> fuel units (<c>&gt;= 0</c>) and returning directly from the enclosing lambda.
    /// </summary>
    public static JitCallExpression TailCall(JitFunctionSymbol function, int fuelCost, IEnumerable<JitExpression> arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);
        if (fuelCost < 0)
            throw new ArgumentOutOfRangeException(nameof(fuelCost), "Fuel cost cannot be negative.");
        var argArr = ValidateCallArgs(function.ParameterTypes, arguments, function.Name);
        return new JitCallExpression(function, argArr, isTailCall: true, fuelCost: fuelCost);
    }

    /// <summary>Creates a call to a managed host helper declared via <see cref="JitProgramBuilder"/> or <see cref="Helper(HelperId, JitType, JitType[])"/>.</summary>
    public static JitCallExpression Call(JitHelperSymbol helper, params JitExpression[] arguments)
        => Call(helper, (IEnumerable<JitExpression>)arguments);

    /// <summary>Creates a call to a managed host helper declared via <see cref="JitProgramBuilder"/> or <see cref="Helper(HelperId, JitType, JitType[])"/>.</summary>
    public static JitCallExpression Call(JitHelperSymbol helper, IEnumerable<JitExpression> arguments)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(arguments);
        var argArr = ValidateCallArgs(helper.ParameterTypes, arguments, helper.Name ?? helper.Id.ToString());
        return new JitCallExpression(helper, argArr);
    }

    /// <summary>
    /// Creates a standalone <see cref="JitHelperSymbol"/> referencing a registered slot in a <see cref="Runtime.HostHelperRegistry"/>
    /// for use with <see cref="JitCompileOptions.Helpers"/>.
    /// </summary>
    public static JitHelperSymbol Helper(HelperId id, JitType returnType, params JitType[] parameterTypes)
        => Helper(id, name: null, returnType, parameterTypes);

    /// <summary>
    /// Creates a named standalone <see cref="JitHelperSymbol"/> referencing a registered slot in a <see cref="Runtime.HostHelperRegistry"/>.
    /// </summary>
    public static JitHelperSymbol Helper(HelperId id, string? name, JitType returnType, params JitType[] parameterTypes)
    {
        if (id.Index < 0)
            throw new ArgumentOutOfRangeException(nameof(id), "HelperId index must be non-negative.");
        if (returnType.IsNonEscapingType())
            throw new ArgumentException($"Helper return type cannot be {returnType}.", nameof(returnType));
        if (parameterTypes.Length > IrFunctionSignature.MaxParameters)
            throw new ArgumentException($"Helpers support at most {IrFunctionSignature.MaxParameters} parameters.", nameof(parameterTypes));
        for (int i = 0; i < parameterTypes.Length; i++)
        {
            if (!parameterTypes[i].IsStorableValue())
                throw new ArgumentException($"Helper parameter {i} must be Bool, Int32, Int64, Single, Double, or Object.", nameof(parameterTypes));
        }
        return new JitHelperSymbol(id, name, returnType, [.. parameterTypes]);
    }

    // =========================================================================
    // Memory-Safe Buffers, Hoisted Windows, Constant Data & SIMD Scans
    // =========================================================================

    /// <summary>Queries the byte length of the bound buffer at <paramref name="buffer"/>.</summary>
    public static JitBufferLengthExpression BufferLength(BufferId buffer)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        return new JitBufferLengthExpression(buffer);
    }

    /// <summary>Loads an unsigned 8-bit byte from <paramref name="buffer"/> at <paramref name="byteOffset"/> (zero-extended to <see cref="JitType.Int32"/>).</summary>
    public static JitBufferLoadExpression BufferLoadUInt8(BufferId buffer, JitExpression byteOffset) => MakeBufferLoad(buffer, byteOffset, JitMemoryElementKind.UInt8);

    /// <summary>Loads a little-endian unsigned 16-bit value / UTF-16 code unit from <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferLoadExpression BufferLoadUInt16(BufferId buffer, JitExpression byteOffset) => MakeBufferLoad(buffer, byteOffset, JitMemoryElementKind.UInt16);

    /// <summary>Loads a little-endian 32-bit signed integer from <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferLoadExpression BufferLoadInt32(BufferId buffer, JitExpression byteOffset) => MakeBufferLoad(buffer, byteOffset, JitMemoryElementKind.Int32);

    /// <summary>Loads a little-endian 64-bit signed integer from <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferLoadExpression BufferLoadInt64(BufferId buffer, JitExpression byteOffset) => MakeBufferLoad(buffer, byteOffset, JitMemoryElementKind.Int64);

    /// <summary>Loads a little-endian 32-bit IEEE-754 single from <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferLoadExpression BufferLoadSingle(BufferId buffer, JitExpression byteOffset) => MakeBufferLoad(buffer, byteOffset, JitMemoryElementKind.Single);

    /// <summary>Loads a little-endian 64-bit IEEE-754 double from <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferLoadExpression BufferLoadDouble(BufferId buffer, JitExpression byteOffset) => MakeBufferLoad(buffer, byteOffset, JitMemoryElementKind.Double);

    /// <summary>Stores the low 8 bits of an <see cref="JitType.Int32"/> <paramref name="value"/> into writable <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferStoreExpression BufferStoreUInt8(BufferId buffer, JitExpression byteOffset, JitExpression value) => MakeBufferStore(buffer, byteOffset, value, JitMemoryElementKind.UInt8);

    /// <summary>Stores the low 16 bits of an <see cref="JitType.Int32"/> <paramref name="value"/> into writable <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferStoreExpression BufferStoreUInt16(BufferId buffer, JitExpression byteOffset, JitExpression value) => MakeBufferStore(buffer, byteOffset, value, JitMemoryElementKind.UInt16);

    /// <summary>Stores a 32-bit signed integer into writable <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferStoreExpression BufferStoreInt32(BufferId buffer, JitExpression byteOffset, JitExpression value) => MakeBufferStore(buffer, byteOffset, value, JitMemoryElementKind.Int32);

    /// <summary>Stores a 64-bit signed integer into writable <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferStoreExpression BufferStoreInt64(BufferId buffer, JitExpression byteOffset, JitExpression value) => MakeBufferStore(buffer, byteOffset, value, JitMemoryElementKind.Int64);

    /// <summary>Stores a 32-bit IEEE-754 single into writable <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferStoreExpression BufferStoreSingle(BufferId buffer, JitExpression byteOffset, JitExpression value) => MakeBufferStore(buffer, byteOffset, value, JitMemoryElementKind.Single);

    /// <summary>Stores a 64-bit IEEE-754 double into writable <paramref name="buffer"/> at <paramref name="byteOffset"/>.</summary>
    public static JitBufferStoreExpression BufferStoreDouble(BufferId buffer, JitExpression byteOffset, JitExpression value) => MakeBufferStore(buffer, byteOffset, value, JitMemoryElementKind.Double);

    /// <summary>
    /// Validates a contiguous buffer slice <c>[byteOffset .. byteOffset + byteLength)</c> once and passes a lexically scoped
    /// <see cref="JitType.BufferWindow"/> handle to <paramref name="bodyFactory"/> for zero-bounds-check window loads and stores.
    /// </summary>
    /// <param name="buffer">The target <see cref="BufferId"/>.</param>
    /// <param name="byteOffset">The <see cref="JitType.Int32"/> starting byte offset expression.</param>
    /// <param name="byteLength">The positive compile-time byte length of the validated slice.</param>
    /// <param name="writable"><see langword="true"/> to also verify the buffer is writable.</param>
    /// <param name="bodyFactory">Callback receiving the scoped window parameter and returning the body expression.</param>
    /// <returns>A <see cref="JitWindowScopeExpression"/> whose type matches the body's type.</returns>
    public static JitWindowScopeExpression UsingWindow(
        BufferId buffer,
        JitExpression byteOffset,
        int byteLength,
        bool writable,
        Func<JitParameterExpression, JitExpression> bodyFactory)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        RequireType(byteOffset, JitType.Int32, nameof(byteOffset));
        if (byteLength <= 0) throw new ArgumentOutOfRangeException(nameof(byteLength), "Window byte length must be > 0.");
        ArgumentNullException.ThrowIfNull(bodyFactory);

        var winParam = new JitParameterExpression(JitType.BufferWindow, $"win_buf{buffer.Index}");
        var body = bodyFactory(winParam);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"UsingWindow body cannot return a {body.Type} handle.");
        return new JitWindowScopeExpression(buffer, byteOffset, byteLength, writable, winParam, body);
    }

    /// <summary>Loads an unsigned 8-bit byte from a scoped buffer <paramref name="window"/> at compile-time offset <paramref name="constantByteOffset"/>.</summary>
    public static JitWindowLoadExpression WindowLoadUInt8(JitParameterExpression window, int constantByteOffset) => MakeWindowLoad(window, constantByteOffset, JitMemoryElementKind.UInt8);

    /// <summary>Loads an unsigned 16-bit value / UTF-16 code unit from a scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowLoadExpression WindowLoadUInt16(JitParameterExpression window, int constantByteOffset) => MakeWindowLoad(window, constantByteOffset, JitMemoryElementKind.UInt16);

    /// <summary>Loads a 32-bit signed integer from a scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowLoadExpression WindowLoadInt32(JitParameterExpression window, int constantByteOffset) => MakeWindowLoad(window, constantByteOffset, JitMemoryElementKind.Int32);

    /// <summary>Loads a 64-bit signed integer from a scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowLoadExpression WindowLoadInt64(JitParameterExpression window, int constantByteOffset) => MakeWindowLoad(window, constantByteOffset, JitMemoryElementKind.Int64);

    /// <summary>Loads a 32-bit IEEE-754 single from a scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowLoadExpression WindowLoadSingle(JitParameterExpression window, int constantByteOffset) => MakeWindowLoad(window, constantByteOffset, JitMemoryElementKind.Single);

    /// <summary>Loads a 64-bit IEEE-754 double from a scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowLoadExpression WindowLoadDouble(JitParameterExpression window, int constantByteOffset) => MakeWindowLoad(window, constantByteOffset, JitMemoryElementKind.Double);

    /// <summary>Stores an unsigned 8-bit byte into a writable scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowStoreExpression WindowStoreUInt8(JitParameterExpression window, int constantByteOffset, JitExpression value) => MakeWindowStore(window, constantByteOffset, value, JitMemoryElementKind.UInt8);

    /// <summary>Stores an unsigned 16-bit value into a writable scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowStoreExpression WindowStoreUInt16(JitParameterExpression window, int constantByteOffset, JitExpression value) => MakeWindowStore(window, constantByteOffset, value, JitMemoryElementKind.UInt16);

    /// <summary>Stores a 32-bit signed integer into a writable scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowStoreExpression WindowStoreInt32(JitParameterExpression window, int constantByteOffset, JitExpression value) => MakeWindowStore(window, constantByteOffset, value, JitMemoryElementKind.Int32);

    /// <summary>Stores a 64-bit signed integer into a writable scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowStoreExpression WindowStoreInt64(JitParameterExpression window, int constantByteOffset, JitExpression value) => MakeWindowStore(window, constantByteOffset, value, JitMemoryElementKind.Int64);

    /// <summary>Stores a 32-bit IEEE-754 single into a writable scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowStoreExpression WindowStoreSingle(JitParameterExpression window, int constantByteOffset, JitExpression value) => MakeWindowStore(window, constantByteOffset, value, JitMemoryElementKind.Single);

    /// <summary>Stores a 64-bit IEEE-754 double into a writable scoped buffer <paramref name="window"/>.</summary>
    public static JitWindowStoreExpression WindowStoreDouble(JitParameterExpression window, int constantByteOffset, JitExpression value) => MakeWindowStore(window, constantByteOffset, value, JitMemoryElementKind.Double);

    /// <summary>Queries the byte length of an embedded read-only constant data blob.</summary>
    public static JitDataLengthExpression DataLength(DataId data)
    {
        if (data.Index < 0) throw new ArgumentOutOfRangeException(nameof(data), "DataId index must be non-negative.");
        return new JitDataLengthExpression(data);
    }

    /// <summary>Loads an unsigned 8-bit byte from an embedded constant data blob.</summary>
    public static JitDataLoadExpression DataLoadUInt8(DataId data, JitExpression byteOffset) => MakeDataLoad(data, byteOffset, JitMemoryElementKind.UInt8);

    /// <summary>Loads an unsigned 16-bit value from an embedded constant data blob.</summary>
    public static JitDataLoadExpression DataLoadUInt16(DataId data, JitExpression byteOffset) => MakeDataLoad(data, byteOffset, JitMemoryElementKind.UInt16);

    /// <summary>Loads a 64-bit signed integer from an embedded constant data blob.</summary>
    public static JitDataLoadExpression DataLoadInt64(DataId data, JitExpression byteOffset) => MakeDataLoad(data, byteOffset, JitMemoryElementKind.Int64);

    /// <summary>Loads a 32-bit IEEE-754 single from an embedded constant data blob.</summary>
    public static JitDataLoadExpression DataLoadSingle(DataId data, JitExpression byteOffset) => MakeDataLoad(data, byteOffset, JitMemoryElementKind.Single);

    /// <summary>Compares <paramref name="byteLength"/> bytes in <paramref name="buffer"/> at <paramref name="bufferByteOffset"/> against <paramref name="data"/> at <paramref name="dataByteOffset"/>, returning <see cref="JitType.Bool"/>.</summary>
    public static JitScanExpression MatchBytes(BufferId buffer, JitExpression bufferByteOffset, DataId data, JitExpression dataByteOffset, JitExpression byteLength)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer));
        if (data.Index < 0) throw new ArgumentOutOfRangeException(nameof(data));
        RequireType(bufferByteOffset, JitType.Int32, nameof(bufferByteOffset));
        RequireType(dataByteOffset, JitType.Int32, nameof(dataByteOffset));
        RequireType(byteLength, JitType.Int32, nameof(byteLength));
        return new JitScanExpression(JitExpressionType.MatchBytes, JitType.Bool, buffer, bufferByteOffset, dataByteOffset, byteLength, data);
    }

    /// <summary>
    /// Performs a bounds- and writability-checked SIMD bulk copy of <paramref name="byteLength"/> bytes from embedded
    /// constant data blob <paramref name="srcData"/> at <paramref name="srcByteOffset"/> into writable buffer
    /// <paramref name="dstBuffer"/> at <paramref name="dstByteOffset"/>.
    /// </summary>
    public static JitScanExpression CopyDataToBuf(BufferId dstBuffer, JitExpression dstByteOffset, DataId srcData, JitExpression srcByteOffset, JitExpression byteLength)
    {
        if (dstBuffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(dstBuffer));
        if (srcData.Index < 0) throw new ArgumentOutOfRangeException(nameof(srcData));
        RequireType(dstByteOffset, JitType.Int32, nameof(dstByteOffset));
        RequireType(srcByteOffset, JitType.Int32, nameof(srcByteOffset));
        RequireType(byteLength, JitType.Int32, nameof(byteLength));
        return new JitScanExpression(JitExpressionType.CopyDataToBuf, JitType.Void, dstBuffer, dstByteOffset, srcByteOffset, byteLength, srcData);
    }

    /// <summary>SIMD-accelerated search for UTF-16 code unit <paramref name="targetChar"/> starting at <paramref name="startCharIndex"/>, returning the char index or <c>-1</c>.</summary>
    public static JitScanExpression FindChar(BufferId buffer, JitExpression startCharIndex, JitExpression targetChar)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer));
        RequireType(startCharIndex, JitType.Int32, nameof(startCharIndex));
        RequireType(targetChar, JitType.Int32, nameof(targetChar));
        return new JitScanExpression(JitExpressionType.FindChar, JitType.Int32, buffer, startCharIndex, targetChar, null, null);
    }

    /// <summary>SIMD-accelerated search for any UTF-16 code unit in inclusive range <c>[lowChar .. highChar]</c>, returning the char index or <c>-1</c>.</summary>
    public static JitScanExpression FindCharRange(BufferId buffer, JitExpression startCharIndex, JitExpression lowChar, JitExpression highChar)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer));
        RequireType(startCharIndex, JitType.Int32, nameof(startCharIndex));
        RequireType(lowChar, JitType.Int32, nameof(lowChar));
        RequireType(highChar, JitType.Int32, nameof(highChar));
        return new JitScanExpression(JitExpressionType.FindCharRange, JitType.Int32, buffer, startCharIndex, lowChar, highChar, null);
    }

    /// <summary>SIMD-accelerated search for any ASCII UTF-16 code unit matching the 16-byte <paramref name="bitmapData"/>, returning the char index or <c>-1</c>.</summary>
    public static JitScanExpression FindCharBitmap(BufferId buffer, JitExpression startCharIndex, DataId bitmapData)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer));
        if (bitmapData.Index < 0) throw new ArgumentOutOfRangeException(nameof(bitmapData));
        RequireType(startCharIndex, JitType.Int32, nameof(startCharIndex));
        return new JitScanExpression(JitExpressionType.FindCharBitmap, JitType.Int32, buffer, startCharIndex, null, null, bitmapData);
    }

    /// <summary>SIMD-accelerated skip past consecutive UTF-16 code units in inclusive range <c>[lowChar .. highChar]</c>, returning the first non-matching char index.</summary>
    public static JitScanExpression SkipCharRange(BufferId buffer, JitExpression startCharIndex, JitExpression lowChar, JitExpression highChar)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer));
        RequireType(startCharIndex, JitType.Int32, nameof(startCharIndex));
        RequireType(lowChar, JitType.Int32, nameof(lowChar));
        RequireType(highChar, JitType.Int32, nameof(highChar));
        return new JitScanExpression(JitExpressionType.SkipCharRange, JitType.Int32, buffer, startCharIndex, lowChar, highChar, null);
    }

    /// <summary>SIMD-accelerated skip past consecutive ASCII UTF-16 code units matching <paramref name="bitmapData"/>, returning the first non-matching char index.</summary>
    public static JitScanExpression SkipCharBitmap(BufferId buffer, JitExpression startCharIndex, DataId bitmapData)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer));
        if (bitmapData.Index < 0) throw new ArgumentOutOfRangeException(nameof(bitmapData));
        RequireType(startCharIndex, JitType.Int32, nameof(startCharIndex));
        return new JitScanExpression(JitExpressionType.SkipCharBitmap, JitType.Int32, buffer, startCharIndex, null, null, bitmapData);
    }

    /// <summary>SIMD-accelerated search for byte <paramref name="targetByte"/> starting at <paramref name="startByteIndex"/>, returning the byte index or <c>-1</c>.</summary>
    public static JitScanExpression FindByte(BufferId buffer, JitExpression startByteIndex, JitExpression targetByte)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer));
        RequireType(startByteIndex, JitType.Int32, nameof(startByteIndex));
        RequireType(targetByte, JitType.Int32, nameof(targetByte));
        return new JitScanExpression(JitExpressionType.FindByte, JitType.Int32, buffer, startByteIndex, targetByte, null, null);
    }

    // =========================================================================
    // Lambdas (Untyped + Zero-Reflection Strongly-Typed Func / Action / Lambda<TDelegate>)
    // =========================================================================

    /// <summary>Creates an untyped <see cref="JitLambdaExpression"/> with the specified body and parameters.</summary>
    public static JitLambdaExpression Lambda(JitExpression body, params JitParameterExpression[] parameters)
        => Lambda(name: null, body, (IEnumerable<JitParameterExpression>)parameters);

    /// <summary>Creates a named untyped <see cref="JitLambdaExpression"/> with the specified body and parameters.</summary>
    public static JitLambdaExpression Lambda(string? name, JitExpression body, params JitParameterExpression[] parameters)
        => Lambda(name, body, (IEnumerable<JitParameterExpression>)parameters);

    /// <summary>Creates a named untyped <see cref="JitLambdaExpression"/> with the specified body and parameters.</summary>
    public static JitLambdaExpression Lambda(string? name, JitExpression body, IEnumerable<JitParameterExpression> parameters)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(parameters);
        var paramArr = ValidateLambdaParams(body, parameters);
        return new JitLambdaExpression(name ?? "lambda", body, paramArr);
    }

    /// <summary>
    /// Creates a strongly-typed <see cref="JitLambdaExpression{TDelegate}"/> for common scalar <c>Action</c> and <c>Func</c> delegate types
    /// without reflection (100% NativeAOT-compatible). For arbitrary mixed signatures, use <see cref="Func{T1, T2, TResult}"/> or <see cref="Action{T1, T2}"/>.
    /// </summary>
    public static JitLambdaExpression<TDelegate> Lambda<TDelegate>(JitExpression body, params JitParameterExpression[] parameters)
        where TDelegate : Delegate
        => Lambda<TDelegate>(name: null, body, (IEnumerable<JitParameterExpression>)parameters);

    /// <summary>
    /// Creates a named strongly-typed <see cref="JitLambdaExpression{TDelegate}"/> without reflection.
    /// </summary>
    public static JitLambdaExpression<TDelegate> Lambda<TDelegate>(string? name, JitExpression body, params JitParameterExpression[] parameters)
        where TDelegate : Delegate
        => Lambda<TDelegate>(name, body, (IEnumerable<JitParameterExpression>)parameters);

    /// <summary>
    /// Creates a named strongly-typed <see cref="JitLambdaExpression{TDelegate}"/> without reflection.
    /// </summary>
    public static JitLambdaExpression<TDelegate> Lambda<TDelegate>(string? name, JitExpression body, IEnumerable<JitParameterExpression> parameters)
        where TDelegate : Delegate
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(parameters);
        var paramArr = ValidateLambdaParams(body, parameters);
        var binding = JitDelegateBinder.Resolve<TDelegate>(body.Type, paramArr);
        return new JitLambdaExpression<TDelegate>(name ?? "lambda", body, paramArr, binding);
    }

    /// <summary>Creates a strongly-typed 0-argument function lambda (<see cref="Func{TResult}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Func<TResult>> Func<TResult>(JitExpression body, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<TResult>> factory =
            JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? () => m.ExecuteDirectObject0<TResult>(o)
                    : () =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles(handles, 0, 0, 0, 0, o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : typeof(TResult) == typeof(double)
                    ? static (m, o) => (Func<TResult>)(Delegate)(Func<double>)(() => m.ExecuteF64(0, 0, 0, 0, 0, o))
                    : typeof(TResult) == typeof(float)
                        ? static (m, o) => (Func<TResult>)(Delegate)(Func<float>)(() => m.ExecuteF32(0, 0, 0, 0, 0, o))
                        : static (m, o) => () => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar(0, 0, 0, 0, o));

        return CreateTypedFunc(name, body, [], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory, [], []);
    }

    /// <summary>Creates a strongly-typed 1-argument function lambda (<see cref="Func{T1, TResult}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Func<T1, TResult>> Func<T1, TResult>(JitExpression body, JitParameterExpression p1, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? a0 => m.ExecuteDirectObject<T1, TResult>(a0, o)
                    : a0 =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles(handles, JitTypeHelpers.MarshalOut(handles, a0), 0, 0, 0, o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : typeof(T1) == typeof(double) && typeof(TResult) == typeof(double)
                    ? static (m, o) => (Func<T1, TResult>)(Delegate)(Func<double, double>)(a0 => m.ExecuteF64(0, a0, 0, 0, 0, o))
                    : typeof(T1) == typeof(double) && typeof(TResult) == typeof(bool)
                        ? static (m, o) => (Func<T1, TResult>)(Delegate)(Func<double, bool>)(a0 => m.ExecuteF64Predicate(0, a0, 0, 0, 0, o) != 0)
                        : typeof(T1) == typeof(float) && typeof(TResult) == typeof(float)
                            ? static (m, o) => (Func<T1, TResult>)(Delegate)(Func<float, float>)(a0 => m.ExecuteF32(0, a0, 0, 0, 0, o))
                            : static (m, o) => a0 => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), 0, 0, 0, o));

        return CreateTypedFunc(
            name, body, [p1], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>()], [typeof(T1)]);
    }

    /// <summary>Creates a strongly-typed 2-argument function lambda (<see cref="Func{T1, T2, TResult}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Func<T1, T2, TResult>> Func<T1, T2, TResult>(JitExpression body, JitParameterExpression p1, JitParameterExpression p2, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, T2, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1) => m.ExecuteDirectObject<T1, T2, TResult>(a0, a1, o)
                    : (a0, a1) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0),
                                JitTypeHelpers.MarshalOut(handles, a1),
                                0, 0, o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : typeof(T1) == typeof(double) && typeof(T2) == typeof(double) && typeof(TResult) == typeof(double)
                    ? static (m, o) => (Func<T1, T2, TResult>)(Delegate)(Func<double, double, double>)((a0, a1) => m.ExecuteF64(0, a0, a1, 0, 0, o))
                    : typeof(T1) == typeof(double) && typeof(T2) == typeof(double) && typeof(TResult) == typeof(bool)
                        ? static (m, o) => (Func<T1, T2, TResult>)(Delegate)(Func<double, double, bool>)((a0, a1) => m.ExecuteF64Predicate(0, a0, a1, 0, 0, o) != 0)
                        : typeof(T1) == typeof(float) && typeof(T2) == typeof(float) && typeof(TResult) == typeof(float)
                            ? static (m, o) => (Func<T1, T2, TResult>)(Delegate)(Func<float, float, float>)((a0, a1) => m.ExecuteF32(0, a0, a1, 0, 0, o))
                            : static (m, o) => (a0, a1) => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), 0, 0, o));

        return CreateTypedFunc(
            name, body, [p1, p2], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>()], [typeof(T1), typeof(T2)]);
    }

    /// <summary>Creates a strongly-typed 3-argument function lambda (<see cref="Func{T1, T2, T3, TResult}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Func<T1, T2, T3, TResult>> Func<T1, T2, T3, TResult>(JitExpression body, JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, T2, T3, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>() || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2) => m.ExecuteDirectObject<T1, T2, T3, TResult>(a0, a1, a2, o)
                    : (a0, a1, a2) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0),
                                JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2),
                                0, o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : typeof(T1) == typeof(double) && typeof(T2) == typeof(double) && typeof(T3) == typeof(double) && typeof(TResult) == typeof(double)
                    ? static (m, o) => (Func<T1, T2, T3, TResult>)(Delegate)(Func<double, double, double, double>)((a0, a1, a2) => m.ExecuteF64(0, a0, a1, a2, 0, o))
                    : typeof(T1) == typeof(double) && typeof(T2) == typeof(double) && typeof(T3) == typeof(double) && typeof(TResult) == typeof(bool)
                        ? static (m, o) => (Func<T1, T2, T3, TResult>)(Delegate)(Func<double, double, double, bool>)((a0, a1, a2) => m.ExecuteF64Predicate(0, a0, a1, a2, 0, o) != 0)
                        : typeof(T1) == typeof(float) && typeof(T2) == typeof(float) && typeof(T3) == typeof(float) && typeof(TResult) == typeof(float)
                            ? static (m, o) => (Func<T1, T2, T3, TResult>)(Delegate)(Func<float, float, float, float>)((a0, a1, a2) => m.ExecuteF32(0, a0, a1, a2, 0, o))
                            : static (m, o) => (a0, a1, a2) => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), 0, o));

        return CreateTypedFunc(
            name, body, [p1, p2, p3], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>()],
            [typeof(T1), typeof(T2), typeof(T3)]);
    }

    /// <summary>Creates a strongly-typed 4-argument function lambda (<see cref="Func{T1, T2, T3, T4, TResult}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Func<T1, T2, T3, T4, TResult>> Func<T1, T2, T3, T4, TResult>(JitExpression body, JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, T2, T3, T4, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>() || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3) => m.ExecuteDirectObject<T1, T2, T3, T4, TResult>(a0, a1, a2, a3, o)
                    : (a0, a1, a2, a3) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0),
                                JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2),
                                JitTypeHelpers.MarshalOut(handles, a3), o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : typeof(T1) == typeof(double) && typeof(T2) == typeof(double) && typeof(T3) == typeof(double) && typeof(T4) == typeof(double) && typeof(TResult) == typeof(double)
                    ? static (m, o) => (Func<T1, T2, T3, T4, TResult>)(Delegate)(Func<double, double, double, double, double>)((a0, a1, a2, a3) => m.ExecuteF64(0, a0, a1, a2, a3, o))
                    : typeof(T1) == typeof(double) && typeof(T2) == typeof(double) && typeof(T3) == typeof(double) && typeof(T4) == typeof(double) && typeof(TResult) == typeof(bool)
                        ? static (m, o) => (Func<T1, T2, T3, T4, TResult>)(Delegate)(Func<double, double, double, double, bool>)((a0, a1, a2, a3) => m.ExecuteF64Predicate(0, a0, a1, a2, a3, o) != 0)
                        : typeof(T1) == typeof(float) && typeof(T2) == typeof(float) && typeof(T3) == typeof(float) && typeof(T4) == typeof(float) && typeof(TResult) == typeof(float)
                            ? static (m, o) => (Func<T1, T2, T3, T4, TResult>)(Delegate)(Func<float, float, float, float, float>)((a0, a1, a2, a3) => m.ExecuteF32(0, a0, a1, a2, a3, o))
                            : static (m, o) => (a0, a1, a2, a3) => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3), o));

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4)]);
    }

    /// <summary>Creates a strongly-typed 5-argument function lambda (<see cref="Func{T1, T2, T3, T4, T5, TResult}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Func<T1, T2, T3, T4, T5, TResult>> Func<T1, T2, T3, T4, T5, TResult>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, T2, T3, T4, T5, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>() || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4) => m.ExecuteDirectObject<T1, T2, T3, T4, T5, TResult>(a0, a1, a2, a3, a4, o)
                    : (a0, a1, a2, a3, a4) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), 0, 0, 0, o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4) => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), 0, 0, 0, o));

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5)]);
    }

    /// <summary>Creates a strongly-typed 6-argument function lambda (<see cref="Func{T1, T2, T3, T4, T5, T6, TResult}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Func<T1, T2, T3, T4, T5, T6, TResult>> Func<T1, T2, T3, T4, T5, T6, TResult>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, JitParameterExpression p6, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, T2, T3, T4, T5, T6, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>() || JitTypeHelpers.IsObjectType<T6>()
            || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4, a5) => m.ExecuteDirectObject<T1, T2, T3, T4, T5, T6, TResult>(a0, a1, a2, a3, a4, a5, o)
                    : (a0, a1, a2, a3, a4, a5) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), JitTypeHelpers.MarshalOut(handles, a5), 0, 0, o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4, a5) => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), JitTypeHelpers.ToRaw(a5), 0, 0, o));

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5, p6], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>(), JitTypeHelpers.FromClrType<T6>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6)]);
    }

    /// <summary>Creates a strongly-typed 7-argument function lambda (<see cref="Func{T1, T2, T3, T4, T5, T6, T7, TResult}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Func<T1, T2, T3, T4, T5, T6, T7, TResult>> Func<T1, T2, T3, T4, T5, T6, T7, TResult>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, JitParameterExpression p6, JitParameterExpression p7, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, T2, T3, T4, T5, T6, T7, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>() || JitTypeHelpers.IsObjectType<T6>()
            || JitTypeHelpers.IsObjectType<T7>() || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4, a5, a6) => m.ExecuteDirectObject<T1, T2, T3, T4, T5, T6, T7, TResult>(a0, a1, a2, a3, a4, a5, a6, o)
                    : (a0, a1, a2, a3, a4, a5, a6) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), JitTypeHelpers.MarshalOut(handles, a5),
                                JitTypeHelpers.MarshalOut(handles, a6), 0, o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4, a5, a6) => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), JitTypeHelpers.ToRaw(a5), JitTypeHelpers.ToRaw(a6), 0, o));

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5, p6, p7], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>(), JitTypeHelpers.FromClrType<T6>(), JitTypeHelpers.FromClrType<T7>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(T7)]);
    }

    /// <summary>Creates a strongly-typed 8-argument function lambda (<see cref="Func{T1, T2, T3, T4, T5, T6, T7, T8, TResult}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Func<T1, T2, T3, T4, T5, T6, T7, T8, TResult>> Func<T1, T2, T3, T4, T5, T6, T7, T8, TResult>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, JitParameterExpression p6, JitParameterExpression p7, JitParameterExpression p8, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Func<T1, T2, T3, T4, T5, T6, T7, T8, TResult>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>() || JitTypeHelpers.IsObjectType<T6>()
            || JitTypeHelpers.IsObjectType<T7>() || JitTypeHelpers.IsObjectType<T8>() || JitTypeHelpers.IsObjectType<TResult>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4, a5, a6, a7) => m.ExecuteDirectObject8<T1, T2, T3, T4, T5, T6, T7, T8, TResult>(a0, a1, a2, a3, a4, a5, a6, a7, o)
                    : (a0, a1, a2, a3, a4, a5, a6, a7) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            long raw = m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), JitTypeHelpers.MarshalOut(handles, a5),
                                JitTypeHelpers.MarshalOut(handles, a6), JitTypeHelpers.MarshalOut(handles, a7), o);
                            return JitTypeHelpers.MarshalIn<TResult>(handles, raw);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4, a5, a6, a7) => JitTypeHelpers.FromRaw<TResult>(m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), JitTypeHelpers.ToRaw(a5), JitTypeHelpers.ToRaw(a6), JitTypeHelpers.ToRaw(a7), o));

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5, p6, p7, p8], JitTypeHelpers.FromClrType<TResult>(), typeof(TResult), factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>(), JitTypeHelpers.FromClrType<T6>(), JitTypeHelpers.FromClrType<T7>(), JitTypeHelpers.FromClrType<T8>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(T7), typeof(T8)]);
    }

    /// <summary>Creates a strongly-typed 0-argument void lambda (<see cref="System.Action"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Action> Action(JitExpression body, string? name = null)
        => CreateTypedFunc<Action>(name, body, [], JitType.Void, null, static (m, o) => () => m.ExecuteScalar(0, 0, 0, 0, o), [], []);

    /// <summary>Creates a strongly-typed 1-argument void lambda (<see cref="Action{T1}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Action<T1>> Action<T1>(JitExpression body, JitParameterExpression p1, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1>> factory =
            JitTypeHelpers.IsObjectType<T1>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? a0 => m.ExecuteDirectObjectAction(a0, o)
                    : a0 =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles(handles, JitTypeHelpers.MarshalOut(handles, a0), 0, 0, 0, o);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : static (m, o) => a0 => m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), 0, 0, 0, o);

        return CreateTypedFunc(name, body, [p1], JitType.Void, null, factory, [JitTypeHelpers.FromClrType<T1>()], [typeof(T1)]);
    }

    /// <summary>Creates a strongly-typed 2-argument void lambda (<see cref="Action{T1, T2}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Action<T1, T2>> Action<T1, T2>(JitExpression body, JitParameterExpression p1, JitParameterExpression p2, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1, T2>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1) => m.ExecuteDirectObjectAction(a0, a1, o)
                    : (a0, a1) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0),
                                JitTypeHelpers.MarshalOut(handles, a1),
                                0, 0, o);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : static (m, o) => (a0, a1) => m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), 0, 0, o);

        return CreateTypedFunc(
            name, body, [p1, p2], JitType.Void, null, factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>()], [typeof(T1), typeof(T2)]);
    }

    /// <summary>Creates a strongly-typed 3-argument void lambda (<see cref="Action{T1, T2, T3}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Action<T1, T2, T3>> Action<T1, T2, T3>(JitExpression body, JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1, T2, T3>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2) => m.ExecuteDirectObjectAction(a0, a1, a2, o)
                    : (a0, a1, a2) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0),
                                JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2),
                                0, o);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : static (m, o) => (a0, a1, a2) => m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), 0, o);

        return CreateTypedFunc(
            name, body, [p1, p2, p3], JitType.Void, null, factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>()],
            [typeof(T1), typeof(T2), typeof(T3)]);
    }

    /// <summary>Creates a strongly-typed 4-argument void lambda (<see cref="Action{T1, T2, T3, T4}"/>) with zero reflection, supporting scalars, .NET reference types, and delegates.</summary>
    public static JitLambdaExpression<Action<T1, T2, T3, T4>> Action<T1, T2, T3, T4>(JitExpression body, JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1, T2, T3, T4>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>() || JitTypeHelpers.IsObjectType<T4>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3) => m.ExecuteDirectObjectAction(a0, a1, a2, a3, o)
                    : (a0, a1, a2, a3) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0),
                                JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2),
                                JitTypeHelpers.MarshalOut(handles, a3), o);
                        }
                        finally
                        {
                            JitTypeHelpers.ReturnHandleTable(handles);
                        }
                    }
                : static (m, o) => (a0, a1, a2, a3) => m.ExecuteScalar(JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3), o);

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4], JitType.Void, null, factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4)]);
    }

    /// <summary>Creates a strongly-typed 5-argument void lambda (<see cref="Action{T1, T2, T3, T4, T5}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Action<T1, T2, T3, T4, T5>> Action<T1, T2, T3, T4, T5>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1, T2, T3, T4, T5>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4) => m.ExecuteDirectObjectAction(a0, a1, a2, a3, a4, o)
                    : (a0, a1, a2, a3, a4) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), 0, 0, 0, o);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4) => m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), 0, 0, 0, o);

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5], JitType.Void, null, factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5)]);
    }

    /// <summary>Creates a strongly-typed 6-argument void lambda (<see cref="Action{T1, T2, T3, T4, T5, T6}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Action<T1, T2, T3, T4, T5, T6>> Action<T1, T2, T3, T4, T5, T6>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, JitParameterExpression p6, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1, T2, T3, T4, T5, T6>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>() || JitTypeHelpers.IsObjectType<T6>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4, a5) => m.ExecuteDirectObjectAction(a0, a1, a2, a3, a4, a5, o)
                    : (a0, a1, a2, a3, a4, a5) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), JitTypeHelpers.MarshalOut(handles, a5), 0, 0, o);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4, a5) => m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), JitTypeHelpers.ToRaw(a5), 0, 0, o);

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5, p6], JitType.Void, null, factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>(), JitTypeHelpers.FromClrType<T6>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6)]);
    }

    /// <summary>Creates a strongly-typed 7-argument void lambda (<see cref="Action{T1, T2, T3, T4, T5, T6, T7}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Action<T1, T2, T3, T4, T5, T6, T7>> Action<T1, T2, T3, T4, T5, T6, T7>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, JitParameterExpression p6, JitParameterExpression p7, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1, T2, T3, T4, T5, T6, T7>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>() || JitTypeHelpers.IsObjectType<T6>()
            || JitTypeHelpers.IsObjectType<T7>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4, a5, a6) => m.ExecuteDirectObjectAction(a0, a1, a2, a3, a4, a5, a6, o)
                    : (a0, a1, a2, a3, a4, a5, a6) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), JitTypeHelpers.MarshalOut(handles, a5),
                                JitTypeHelpers.MarshalOut(handles, a6), 0, o);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4, a5, a6) => m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), JitTypeHelpers.ToRaw(a5), JitTypeHelpers.ToRaw(a6), 0, o);

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5, p6, p7], JitType.Void, null, factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>(), JitTypeHelpers.FromClrType<T6>(), JitTypeHelpers.FromClrType<T7>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(T7)]);
    }

    /// <summary>Creates a strongly-typed 8-argument void lambda (<see cref="Action{T1, T2, T3, T4, T5, T6, T7, T8}"/>) with zero reflection.</summary>
    public static JitLambdaExpression<Action<T1, T2, T3, T4, T5, T6, T7, T8>> Action<T1, T2, T3, T4, T5, T6, T7, T8>(
        JitExpression body,
        JitParameterExpression p1, JitParameterExpression p2, JitParameterExpression p3, JitParameterExpression p4,
        JitParameterExpression p5, JitParameterExpression p6, JitParameterExpression p7, JitParameterExpression p8, string? name = null)
    {
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, Action<T1, T2, T3, T4, T5, T6, T7, T8>> factory =
            JitTypeHelpers.IsObjectType<T1>() || JitTypeHelpers.IsObjectType<T2>() || JitTypeHelpers.IsObjectType<T3>()
            || JitTypeHelpers.IsObjectType<T4>() || JitTypeHelpers.IsObjectType<T5>() || JitTypeHelpers.IsObjectType<T6>()
            || JitTypeHelpers.IsObjectType<T7>() || JitTypeHelpers.IsObjectType<T8>()
                ? static (m, o) => m.UsesDirectObjectAbi(0)
                    ? (a0, a1, a2, a3, a4, a5, a6, a7) => m.ExecuteDirectObjectAction(a0, a1, a2, a3, a4, a5, a6, a7, o)
                    : (a0, a1, a2, a3, a4, a5, a6, a7) =>
                    {
                        var handles = JitTypeHelpers.RentHandleTable();
                        try
                        {
                            m.ExecuteWithHandles8(
                                handles,
                                JitTypeHelpers.MarshalOut(handles, a0), JitTypeHelpers.MarshalOut(handles, a1),
                                JitTypeHelpers.MarshalOut(handles, a2), JitTypeHelpers.MarshalOut(handles, a3),
                                JitTypeHelpers.MarshalOut(handles, a4), JitTypeHelpers.MarshalOut(handles, a5),
                                JitTypeHelpers.MarshalOut(handles, a6), JitTypeHelpers.MarshalOut(handles, a7), o);
                        }
                        finally { JitTypeHelpers.ReturnHandleTable(handles); }
                    }
                : static (m, o) => (a0, a1, a2, a3, a4, a5, a6, a7) => m.ExecuteScalar8(
                    JitTypeHelpers.ToRaw(a0), JitTypeHelpers.ToRaw(a1), JitTypeHelpers.ToRaw(a2), JitTypeHelpers.ToRaw(a3),
                    JitTypeHelpers.ToRaw(a4), JitTypeHelpers.ToRaw(a5), JitTypeHelpers.ToRaw(a6), JitTypeHelpers.ToRaw(a7), o);

        return CreateTypedFunc(
            name, body, [p1, p2, p3, p4, p5, p6, p7, p8], JitType.Void, null, factory,
            [JitTypeHelpers.FromClrType<T1>(), JitTypeHelpers.FromClrType<T2>(), JitTypeHelpers.FromClrType<T3>(), JitTypeHelpers.FromClrType<T4>(), JitTypeHelpers.FromClrType<T5>(), JitTypeHelpers.FromClrType<T6>(), JitTypeHelpers.FromClrType<T7>(), JitTypeHelpers.FromClrType<T8>()],
            [typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(T7), typeof(T8)]);
    }

    // =========================================================================
    // Validation Helpers
    // =========================================================================

    private static JitLambdaExpression<TDelegate> CreateTypedFunc<TDelegate>(
        string? name,
        JitExpression body,
        JitParameterExpression[] parameters,
        JitType expectedReturnType,
        Type? expectedClrReturnType,
        Func<Runtime.CompiledModule, Runtime.ExecutionOptions, TDelegate> factory,
        JitType[] expectedParamTypes,
        Type[] expectedClrParamTypes)
        where TDelegate : Delegate
    {
        ArgumentNullException.ThrowIfNull(body);
        var paramArr = ValidateLambdaParams(body, parameters);
        if (body.Type != expectedReturnType)
            throw new ArgumentException($"Lambda body type {body.Type} does not match delegate return type {expectedReturnType}.", nameof(body));
        if (expectedClrReturnType is not null)
            ValidateClrCompatibility(GetExpressionClrType(body), expectedClrReturnType, "Lambda return value");
        if (paramArr.Length != expectedParamTypes.Length)
            throw new ArgumentException($"Expected {expectedParamTypes.Length} parameters, got {paramArr.Length}.", nameof(parameters));
        for (int i = 0; i < expectedParamTypes.Length; i++)
        {
            if (paramArr[i].Type != expectedParamTypes[i])
                throw new ArgumentException($"Parameter {i} has type {paramArr[i].Type}, expected {expectedParamTypes[i]}.", nameof(parameters));
            ValidateClrCompatibility(paramArr[i].ClrType, expectedClrParamTypes[i], $"Parameter {i}");
        }
        return new JitLambdaExpression<TDelegate>(name ?? "lambda", body, paramArr, factory);
    }

    internal static Type? GetExpressionClrType(JitExpression expr) => expr switch
    {
        JitParameterExpression p => p.ClrType,
        JitInvokeExpression inv => inv.ClrReturnType,
        JitNewStructExpression ns => ns.StructType,
        JitFieldAccessExpression fa => fa.Field.FieldType,
        JitCheckNotNullExpression cn => GetExpressionClrType(cn.Target),
        JitCheckExactTypeExpression cet => cet.TypeToken.ClrType,
        JitArrayGetExpression ag => ag.ElementType,
        JitBinaryExpression { NodeType: JitExpressionType.Assign } b => GetExpressionClrType(b.Left) ?? GetExpressionClrType(b.Right),
        JitBlockExpression blk when blk.Type != JitType.Void => GetExpressionClrType(blk.Expressions[^1]),
        JitConditionalExpression cond when cond.Type != JitType.Void => CombineBranchClrTypes(cond.IfTrue, cond.IfFalse),
        JitGuardTypeExpression gt when gt.Type != JitType.Void => CombineBranchClrTypes(gt.FastPath, gt.Fallback),
        JitTypeDispatchExpression td when td.Type != JitType.Void => CombineDispatchClrTypes(td),
        _ => null,
    };

    internal static bool IsNullObjectConstant(JitExpression expr) => expr switch
    {
        JitDefaultExpression { Type: JitType.Object } => true,
        JitBlockExpression { Type: JitType.Object } blk => IsNullObjectConstant(blk.Expressions[^1]),
        _ => false,
    };

    private static Type? CombineBranchClrTypes(JitExpression a, JitExpression b)
    {
        if (IsNullObjectConstant(a)) return GetExpressionClrType(b);
        if (IsNullObjectConstant(b)) return GetExpressionClrType(a);
        return MergeClrTypes(GetExpressionClrType(a), GetExpressionClrType(b));
    }

    private static Type? CombineDispatchClrTypes(JitTypeDispatchExpression td)
    {
        Type? acc = IsNullObjectConstant(td.Fallback) ? null : GetExpressionClrType(td.Fallback);
        bool hasNonNull = !IsNullObjectConstant(td.Fallback);
        for (int i = 0; i < td.Cases.Length; i++)
        {
            var body = td.Cases[i].Body;
            if (IsNullObjectConstant(body))
                continue;
            var t = GetExpressionClrType(body);
            if (!hasNonNull)
            {
                acc = t;
                hasNonNull = true;
            }
            else
            {
                acc = MergeClrTypes(acc, t);
            }
        }
        return acc;
    }

    private static Type? MergeClrTypes(Type? a, Type? b)
    {
        if (a is null || b is null) return null;
        if (a == b) return a;
        if (a.IsAssignableFrom(b)) return a;
        if (b.IsAssignableFrom(a)) return b;
        for (Type? cur = a.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (cur.IsAssignableFrom(b))
                return cur;
        }
        return typeof(object);
    }

    internal static void ValidateClrCompatibility(Type? actualClrType, Type expectedClrType, string description)
    {
        if (actualClrType is null)
            return;
        if (!expectedClrType.IsAssignableFrom(actualClrType) && !actualClrType.IsAssignableFrom(expectedClrType))
            throw new ArgumentException(
                $"{description} has CLR type '{actualClrType.Name}', which is incompatible with expected type '{expectedClrType.Name}'.");
    }

    internal static void ValidateObjectFieldAssignability(JitExpression value, Type targetClrType, string targetDescription, string paramName)
    {
        RequireType(value, JitType.Object, paramName);
        if (IsNullObjectConstant(value) || targetClrType == typeof(object))
            return;

        Type? actual = GetExpressionClrType(value);
        if (actual is null)
            throw new ArgumentException(
                $"Cannot assign untyped Object expression to {targetDescription} of CLR type '{targetClrType.Name}'. " +
                $"Use a strongly-typed Parameter<{targetClrType.Name}> / Variable<{targetClrType.Name}>, CheckExactType<{targetClrType.Name}>, GuardType<{targetClrType.Name}>, or Null().",
                paramName);

        if (!targetClrType.IsAssignableFrom(actual))
            throw new ArgumentException(
                $"Cannot assign expression of CLR type '{actual.Name}' to {targetDescription} of CLR type '{targetClrType.Name}'.",
                paramName);
    }

    internal static void ValidateArrayElementAssignability(JitExpression value, Type elementClrType, string paramName)
    {
        RequireType(value, JitType.Object, paramName);
        if (IsNullObjectConstant(value) || elementClrType == typeof(object))
            return;

        // Runtime WindowStoreObj enforces full CLR array covariance against the live array element MethodTable*
        // (trapping TrapKind.TypeMismatch on incompatible dynamic stores), so reject only statically disjoint types.
        Type? actual = GetExpressionClrType(value);
        if (actual is not null && !elementClrType.IsAssignableFrom(actual) && !actual.IsAssignableFrom(elementClrType))
            throw new ArgumentException(
                $"Cannot store expression of CLR type '{actual.Name}' into '{elementClrType.Name}[]'.",
                paramName);
    }

    internal static ImmutableArray<JitParameterExpression> ValidateLambdaParams(JitExpression body, IEnumerable<JitParameterExpression> parameters)
    {
        if (body.Type.IsNonEscapingType())
            throw new ArgumentException($"Lambda body cannot return a {body.Type}.", nameof(body));
        var arr = parameters.ToImmutableArray();
        if (arr.Length > IrFunctionSignature.MaxParameters)
            throw new ArgumentException($"MicroJit lambdas support at most {IrFunctionSignature.MaxParameters} parameters (got {arr.Length}).", nameof(parameters));
        var seen = new HashSet<JitParameterExpression>(ReferenceEqualityComparer.Instance);
        foreach (var p in arr)
        {
            RequireAssignable(p, nameof(parameters));
            if (!seen.Add(p))
                throw new ArgumentException($"Duplicate lambda parameter '{p}'.", nameof(parameters));
        }
        return arr;
    }

    private static ImmutableArray<JitExpression> ValidateCallArgs(ImmutableArray<JitType> expectedTypes, IEnumerable<JitExpression> arguments, string targetName)
    {
        var arr = arguments.ToImmutableArray();
        if (arr.Length != expectedTypes.Length)
            throw new ArgumentException($"Call to '{targetName}' expected {expectedTypes.Length} argument(s), got {arr.Length}.");
        for (int i = 0; i < arr.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(arr[i], nameof(arguments));
            if (arr[i].Type != expectedTypes[i])
                throw new ArgumentException($"Call to '{targetName}' argument {i} has type {arr[i].Type}, expected {expectedTypes[i]}.");
        }
        return arr;
    }

    private static void RequireType(JitExpression expr, JitType expected, string paramName)
    {
        ArgumentNullException.ThrowIfNull(expr, paramName);
        if (expr.Type != expected)
            throw new ArgumentException($"Expected expression of type {expected}, got {expr.Type}.", paramName);
    }

    private static void RequireAssignable(JitParameterExpression variable, string paramName)
    {
        ArgumentNullException.ThrowIfNull(variable, paramName);
        if (!variable.Type.IsStorableValue())
            throw new ArgumentException($"Variable '{variable}' of type {variable.Type} is not a mutable value variable.", paramName);
    }

    private static void RequireBlockVariable(JitParameterExpression variable, string paramName)
    {
        ArgumentNullException.ThrowIfNull(variable, paramName);
        if (!variable.Type.IsBlockVariableType())
            throw new ArgumentException($"Variable '{variable}' of type {variable.Type} cannot be declared as a block local variable.", paramName);
    }

    private static JitBinaryExpression MakeNumericBinary(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (!left.Type.IsNumeric() || left.Type != right.Type)
            throw new ArgumentException($"{op} requires matching numeric operands (Int32, Int64, Single, or Double); got {left.Type} and {right.Type}.");
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitUnaryExpression MakeIntegerUnary(JitExpressionType op, JitExpression operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        if (!operand.Type.IsInteger())
            throw new ArgumentException($"{op} requires an integer operand (Int32 or Int64); got {operand.Type}.", nameof(operand));
        return new JitUnaryExpression(op, operand, operand.Type);
    }

    private static JitBinaryExpression MakeIntegerBinary(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (!left.Type.IsInteger() || left.Type != right.Type)
            throw new ArgumentException($"{op} requires matching integer operands (Int32 or Int64); got {left.Type} and {right.Type}.");
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeUnsignedComparison(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (!left.Type.IsInteger() || left.Type != right.Type)
            throw new ArgumentException($"{op} requires matching integer operands (Int32 or Int64); got {left.Type} and {right.Type}.");
        return new JitBinaryExpression(op, left, right, JitType.Bool);
    }

    private static JitBinaryExpression MakeIntOrBoolBinary(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if ((left.Type != JitType.Bool && !left.Type.IsInteger()) || left.Type != right.Type)
            throw new ArgumentException($"{op} requires matching Bool, Int32, or Int64 operands; got {left.Type} and {right.Type}.");
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeShiftBinary(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (!left.Type.IsInteger() || right.Type != left.Type)
            throw new ArgumentException($"{op} requires matching integer operands (Int32 or Int64); got {left.Type} and {right.Type}.");
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeEqualityComparison(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (!left.Type.IsStorableValue() || left.Type != right.Type)
            throw new ArgumentException($"{op} requires matching value operands (Bool, Int32, Int64, Single, Double, or Object); got {left.Type} and {right.Type}.");
        return new JitBinaryExpression(op, left, right, JitType.Bool);
    }

    private static JitBinaryExpression MakeOrderedComparison(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (!left.Type.IsNumeric() || left.Type != right.Type)
            throw new ArgumentException($"{op} requires matching numeric operands (Int32, Int64, Single, or Double); got {left.Type} and {right.Type}.");
        return new JitBinaryExpression(op, left, right, JitType.Bool);
    }

    private static JitUnaryExpression MakeFloatingPointUnary(JitExpressionType op, JitExpression operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        if (!operand.Type.IsFloatingPoint())
            throw new ArgumentException($"{op} requires a Single or Double operand (got {operand.Type}).", nameof(operand));
        return new JitUnaryExpression(op, operand, operand.Type);
    }

    private static JitBinaryExpression MakeFloatingPointBinary(JitExpressionType op, JitExpression left, JitExpression right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (!left.Type.IsFloatingPoint() || left.Type != right.Type)
            throw new ArgumentException($"{op} requires matching Single or Double operands (got {left.Type} and {right.Type}).");
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitUnaryExpression MakeDoubleUnary(JitExpressionType op, JitExpression operand)
    {
        RequireType(operand, JitType.Double, nameof(operand));
        return new JitUnaryExpression(op, operand, JitType.Double);
    }

    private static JitBinaryExpression MakeNumericCompoundAssign(JitExpressionType op, JitParameterExpression left, JitExpression right)
    {
        RequireAssignable(left, nameof(left));
        if (!left.Type.IsNumeric())
            throw new ArgumentException($"{op} requires a numeric target variable (got {left.Type}).", nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeIntegerCompoundAssign(JitExpressionType op, JitParameterExpression left, JitExpression right)
    {
        RequireAssignable(left, nameof(left));
        if (!left.Type.IsInteger())
            throw new ArgumentException($"{op} requires an integer target variable (got {left.Type}).", nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeIntOrBoolCompoundAssign(JitExpressionType op, JitParameterExpression left, JitExpression right)
    {
        RequireAssignable(left, nameof(left));
        if (left.Type != JitType.Bool && !left.Type.IsInteger())
            throw new ArgumentException($"{op} requires a Bool, Int32, or Int64 target variable (got {left.Type}).", nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitBinaryExpression MakeShiftCompoundAssign(JitExpressionType op, JitParameterExpression left, JitExpression right)
    {
        RequireAssignable(left, nameof(left));
        if (!left.Type.IsInteger())
            throw new ArgumentException($"{op} requires an integer target variable (got {left.Type}).", nameof(left));
        RequireType(right, left.Type, nameof(right));
        return new JitBinaryExpression(op, left, right, left.Type);
    }

    private static JitUnaryExpression MakeIncDec(JitExpressionType op, JitParameterExpression variable)
    {
        RequireAssignable(variable, nameof(variable));
        if (!variable.Type.IsNumeric())
            throw new ArgumentException($"{op} requires a numeric variable (got {variable.Type}).", nameof(variable));
        return new JitUnaryExpression(op, variable, variable.Type);
    }

    private static JitGotoExpression MakeGoto(JitGotoKind kind, JitLabelTarget target, JitExpression? value, JitType expressionType)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (expressionType.IsNonEscapingType())
            throw new ArgumentException($"Goto expression cannot have {expressionType} type.", nameof(expressionType));
        if (target.Type == JitType.Void)
        {
            if (value is not null)
                throw new ArgumentException($"Label '{target}' is Void and cannot receive a value.", nameof(value));
        }
        else
        {
            if (value is null)
                throw new ArgumentException($"Label '{target}' expects a value of type {target.Type}.", nameof(value));
            if (value.Type != target.Type)
                throw new ArgumentException($"Value type {value.Type} does not match label '{target}' type {target.Type}.", nameof(value));
        }
        return new JitGotoExpression(kind, target, value, expressionType);
    }

    private static JitBufferLoadExpression MakeBufferLoad(BufferId buffer, JitExpression byteOffset, JitMemoryElementKind kind)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        RequireType(byteOffset, JitType.Int32, nameof(byteOffset));
        return new JitBufferLoadExpression(buffer, byteOffset, kind);
    }

    private static JitBufferStoreExpression MakeBufferStore(BufferId buffer, JitExpression byteOffset, JitExpression value, JitMemoryElementKind kind)
    {
        if (buffer.Index < 0) throw new ArgumentOutOfRangeException(nameof(buffer), "BufferId index must be non-negative.");
        RequireType(byteOffset, JitType.Int32, nameof(byteOffset));
        RequireType(value, kind.GetResultType(), nameof(value));
        return new JitBufferStoreExpression(buffer, byteOffset, value, kind);
    }

    private static JitWindowLoadExpression MakeWindowLoad(JitParameterExpression window, int constantByteOffset, JitMemoryElementKind kind)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.Type != JitType.BufferWindow)
            throw new ArgumentException($"Expected BufferWindow parameter, got {window.Type}.", nameof(window));
        if (constantByteOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(constantByteOffset), "Window byte offset must be non-negative.");
        return new JitWindowLoadExpression(window, constantByteOffset, kind);
    }

    private static JitWindowStoreExpression MakeWindowStore(JitParameterExpression window, int constantByteOffset, JitExpression value, JitMemoryElementKind kind)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.Type != JitType.BufferWindow)
            throw new ArgumentException($"Expected BufferWindow parameter, got {window.Type}.", nameof(window));
        if (constantByteOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(constantByteOffset), "Window byte offset must be non-negative.");
        RequireType(value, kind.GetResultType(), nameof(value));
        return new JitWindowStoreExpression(window, constantByteOffset, value, kind);
    }

    private static JitDataLoadExpression MakeDataLoad(DataId data, JitExpression byteOffset, JitMemoryElementKind kind)
    {
        if (data.Index < 0) throw new ArgumentOutOfRangeException(nameof(data), "DataId index must be non-negative.");
        RequireType(byteOffset, JitType.Int32, nameof(byteOffset));
        return new JitDataLoadExpression(data, byteOffset, kind);
    }
}
