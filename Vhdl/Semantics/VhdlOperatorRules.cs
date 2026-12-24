using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// VHDL's operator rules as the IR's contract (v3.3.3 N4, out of <c>IrOps</c>): numeric_std's result widths and VHDL's
/// integer arithmetic (<see cref="IntegerArithmetic"/>, <see cref="NumericStd.Apply"/>), which synthesis applies over the IR.
/// The front-end calls them directly; readers outside it take them from the load (<see cref="IrRuntime.Operators"/>).
/// </summary>
internal sealed class VhdlOperatorRules : IIrOperatorRules
{
    /// <summary>The one instance (the rules have no state).</summary>
    public static VhdlOperatorRules Instance { get; } = new();

    private VhdlOperatorRules() { }

    /// <summary>
    /// A comparison or a matching comparison is 1, a concatenation the sum (0 when a side is unknown), the arithmetic of
    /// vectors <see cref="ArithmeticWidth"/> (<c>*</c> the sum, <c>/</c> the left, <c>mod</c>/<c>rem</c> the right; an
    /// integer operand takes the vector's length), anything else the wider operand.
    /// </summary>
    public int ResultWidth(IrOp op, int leftWidth, IrTypeKind leftType, int rightWidth, IrTypeKind rightType)
    {
        bool leftInteger = leftType == IrTypeKind.Integer, rightInteger = rightType == IrTypeKind.Integer;
        return op switch
        {
            _ when IrOps.IsComparison(op) => 1,
            _ when IrOps.IsMatching(op) => 1,
            IrOp.Concat => leftWidth > 0 && rightWidth > 0 ? leftWidth + rightWidth : 0,
            IrOp.Mul or IrOp.Div or IrOp.Mod or IrOp.Rem when leftWidth > 0 && rightWidth > 0 && !(leftInteger && rightInteger)
                => ArithmeticWidth(op, leftInteger ? null : leftWidth, rightInteger ? null : rightWidth),
            _ => Math.Max(leftWidth, rightWidth),
        };
    }

    /// <summary>
    /// Width of the result of vector arithmetic (numeric_std): <c>+ -</c> the longer operand, <c>*</c> the sum (an integer
    /// operand counts as the vector's length), <c>/</c> the left length, <c>mod rem</c> the right length.
    /// </summary>
    /// <param name="op">The operator.</param>
    /// <param name="left">Left length, or null for an integer operand.</param>
    /// <param name="right">Right length, or null for an integer operand.</param>
    public static int ArithmeticWidth(IrOp op, int? left, int? right)
    {
        int l = left ?? right ?? 1, r = right ?? left ?? 1;
        return op switch
        {
            IrOp.Mul => l + r,
            IrOp.Div => l,
            IrOp.Mod or IrOp.Rem => r,
            _ => Math.Max(l, r),
        };
    }

    /// <summary>
    /// VHDL's integer arithmetic (<see cref="IntegerArithmetic.Apply"/>: <c>/</c> toward zero, <c>mod</c> with the divisor's
    /// sign, <c>rem</c> with the dividend's); null for a zero divisor (the run-time error stays the simulator's), an exponent
    /// out of 0..62 or a power beyond 64 bits, and an operator that is not arithmetic.
    /// </summary>
    public long? FoldInteger(IrOp op, long left, long right) => op switch
    {
        // A zero divisor is checked here rather than caught: IntegerArithmetic throws the simulator's run-time error for it.
        IrOp.Div or IrOp.Mod or IrOp.Rem when right == 0 => null,
        IrOp.Pow when right is < 0 or >= 63 => null,
        IrOp.Pow => NumericStd.Apply("**", left, right) is var p && p >= long.MinValue && p <= long.MaxValue ? (long)p : null,
        IrOp.Add => IntegerArithmetic.Apply("+", left, right),
        IrOp.Sub => IntegerArithmetic.Apply("-", left, right),
        IrOp.Mul => IntegerArithmetic.Apply("*", left, right),
        IrOp.Div => IntegerArithmetic.Apply("/", left, right),
        IrOp.Mod => IntegerArithmetic.Apply("mod", left, right),
        IrOp.Rem => IntegerArithmetic.Apply("rem", left, right),
        _ => null,
    };
}
