using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// A record field read in an expression — <c>p.lo</c>, <c>q.a.hi</c>,
/// <c>r.d(2)</c>, <c>m(i).lo</c> — evaluated through its <see cref="ValuePath"/>
/// and decoded with the field's type.
/// </summary>
public sealed class FieldRead(ValuePath path) : IDeferredOperand
{
    /// <summary>The field path read.</summary>
    public ValuePath Path { get; } = path;

    /// <inheritdoc/>
    public Variable Evaluate(Ir.Values.EvalContext ctx) => Path.Read(ctx);
}
