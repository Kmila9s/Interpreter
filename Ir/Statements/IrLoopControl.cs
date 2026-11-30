using Interpreter.Ir.Expressions;
using Interpreter.Models;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary><c>exit</c> or <c>next</c> [label] [<c>when</c> condition].</summary>
public sealed class IrLoopControl : IrStatement
{
    /// <summary>True for <c>exit</c>, false for <c>next</c>.</summary>
    public required bool IsExit { get; init; }

    /// <summary>The targeted loop's label; null for the innermost loop.</summary>
    public string? Label { get; init; }

    /// <summary>The <c>when</c> condition, or null.</summary>
    public IrExpr? Condition { get; init; }

    /// <inheritdoc />
    public override string Text =>
        (IsExit ? "exit" : "next") + (Label is null ? "" : " " + Label) + (Condition is null ? "" : " when " + Condition.Text);

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrExpr> OwnExpressions => Condition is null ? [] : [Condition];

    internal override IEnumerable<IrNode> Nodes() => OwnExpressions.Select(e => e.RootIn(BoundScope));

    internal override Flow Execute(Executor x)
    {
        if (Condition is { } c && !Truth.Of(c.Evaluate())) return Flow.Next;
        return IsExit ? Flow.Exit(Label) : Flow.NextIteration(Label);
    }
}
