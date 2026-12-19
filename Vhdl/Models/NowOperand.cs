using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// VHDL's predefined function <c>now</c>: the current simulation time, read
/// when the expression is evaluated (never folded at analysis).
/// </summary>
public sealed class NowOperand : IDeferredOperand
{
    /// <inheritdoc/>
    public Variable Evaluate(Ir.Values.EvalContext ctx) => PhysicalTime.Value(ctx.Simulation.Signals.NowFs, "now");
}
