using Interpreter.Ir.Expressions;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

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

    internal override Flow Execute(Executor x) => Flow.Return(Value?.Evaluate());
}
