using Interpreter.Ir.Expressions;
using Interpreter.Models;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>One branch of an <see cref="IrIf"/>: its condition (none for <c>else</c>) and statements.</summary>
/// <param name="Condition">The condition; null for <c>else</c>.</param>
/// <param name="IsElse">True for the <c>else</c> branch.</param>
/// <param name="ConditionLine">1-based line of the condition (breakpoints on it fire when it is taken).</param>
/// <param name="Body">The branch's statements.</param>
public sealed record IrBranch(IrExpr? Condition, bool IsElse, int ConditionLine, IReadOnlyList<IrStatement> Body);

/// <summary><c>if … elsif … else</c>: runs the first branch whose condition holds.</summary>
public sealed class IrIf : IrStatement
{
    /// <summary>The branches, in order.</summary>
    public required IReadOnlyList<IrBranch> Branches { get; init; }

    /// <inheritdoc />
    public override string Text => $"if {Branches.FirstOrDefault()?.Condition?.Text}";

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IReadOnlyList<IrStatement>> Blocks => Branches.Select(b => b.Body);

    internal override IEnumerable<IrExpr> OwnExpressions => Branches.Select(b => b.Condition).OfType<IrExpr>();

    internal override IEnumerable<IrNode> Nodes() => OwnExpressions.Select(e => e.RootIn(BoundScope));

    internal override Flow Execute(Executor x)
    {
        foreach (var branch in Branches)
        {
            if (!branch.IsElse && (branch.Condition is null || !Truth.Of(branch.Condition.Evaluate()))) continue;
            x.ConditionTaken(branch.ConditionLine);
            x.PushBlock(branch.Body);
            break;
        }
        return Flow.Next;
    }
}
