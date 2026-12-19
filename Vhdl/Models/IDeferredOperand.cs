using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// An expression operand evaluated when the expression runs (not when it is
/// parsed). The evaluator, the shunting-yard and the delta engine treat every
/// implementation the same way, so a new operand kind is a new class, not a
/// new branch at each of those sites.
/// </summary>
public interface IDeferredOperand
{
    /// <summary>The operand's value now, in <paramref name="ctx"/>.</summary>
    Variable Evaluate(Ir.Values.EvalContext ctx);
}
