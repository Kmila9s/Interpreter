using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;

namespace Interpreter.Ir.Statements;

/// <summary><c>return [expression]</c>: ends the innermost subprogram call.</summary>
public sealed class IrReturn : IrStatement
{
    /// <summary>A function's result expression; null in a procedure.</summary>
    public IrExpr? Value { get; init; }

    /// <inheritdoc />
    public override string Text => Value is null ? "return" : $"return {Value.Text}";

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrExpr> OwnExpressions => Value is null ? [] : [Value];

    internal override IEnumerable<IrNode> Nodes() => OwnExpressions.Select(e => e.RootIn(BoundScope));

    internal override Flow Execute(Executor x)
    {
        if (Value is null) return Flow.Return(null);
        var postfix = Value.Postfix;
        bool concatenation = postfix.Length > 1 && postfix[^1] is Interpreter.Vhdl.Semantics.Operator { OperatorName: "&" };
        // An object, or a call whose result has its range (`return to_fixed(…)`, C24b): that range.
        var ctx = x.Context;
        var result = Value.EvaluateResult(ctx);
        object value = ctx.Read(result);
        var shape = ctx.ShapeOf(result);
        (int, int, bool)? objectRange = postfix is [global::Parser.Models.Variable or Interpreter.Vhdl.Models.DeferredUserFunction] && shape.HasDeclaredRange
            ? (shape.LeftBound!.Value, shape.RightBound!.Value, shape.IsDownto)
            : null;
        return Flow.Return(concatenation || objectRange is not null ? new ReturnedValue(value, concatenation, objectRange) : value);
    }
}

/// <summary>
/// A function's returned value with what fixes its index range when the return type is
/// unconstrained (G125c, LRM 5.3.2.2 and 9.2.5): a concatenation takes the index subtype's left
/// bound and direction (ascending from 0 for <c>std_logic_vector</c>), an object its declared range.
/// </summary>
internal sealed record ReturnedValue(object Value, bool Concatenation, (int Left, int Right, bool Downto)? ObjectRange);
