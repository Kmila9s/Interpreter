using Interpreter.Ir.Expressions;
using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary><c>wait [on …] [until …] [for …]</c>: suspends the process (the engine decides when it resumes).</summary>
public sealed class IrWait(WaitForStatement wait) : IrStatement
{
    /// <summary>The compiled clauses.</summary>
    internal WaitForStatement Wait { get; } = wait;

    /// <summary>The objects whose change resumes it (the <c>on</c> list, or those the <c>until</c> condition reads).</summary>
    public IReadOnlyList<IrSignal> On => [.. Wait.Sensitivity.Select(v => BoundScope.Resolve(v)).OfType<IrSignal>().Distinct()];

    /// <summary>The <c>until</c> condition, or null.</summary>
    public IrNode? Until => Wait.Condition?.RootIn(BoundScope);

    /// <summary>The <c>for</c> timeout in fs when it is fixed; null when there is none or it reads objects (<see cref="HasTimeout"/>).</summary>
    public long? TimeoutFs => Wait.StaticTimeoutFs;

    /// <summary>True when there is a <c>for</c> clause.</summary>
    public bool HasTimeout => Wait.IsTimed;

    /// <summary>True for <c>wait;</c>: the process never resumes.</summary>
    public bool Forever => Wait.IsTerminal;

    /// <inheritdoc />
    public override string Text
    {
        get
        {
            if (Wait.IsTerminal) return "wait";
            var parts = new List<string> { "wait" };
            if (!Wait.IsCondition && Wait.Sensitivity.Count > 0) parts.Add("on " + string.Join(", ", Wait.Sensitivity.Select(v => v.Name)));
            else if (Wait.Parts.Count > 0) parts.Add("on " + string.Join(", ", Wait.WholeSignals.Select(v => v.Name).Concat(Wait.Parts.Select(p => p.Text))));
            if (Wait.Condition is { } c) parts.Add("until " + c.Text);
            if (Wait.IsTimed) parts.Add($"for {(TimeoutFs is long fs ? Models.PhysicalTime.Readable((ulong)fs) : "…")}");
            return string.Join(" ", parts);
        }
    }

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrNode> Nodes() => Until is { } until ? [until] : [];

    // A function evaluates in one instant (no scheduler): a wait reached in it does nothing (rule 26, R2);
    // analysis reports it as what GHDL rejects.
    internal override Flow Execute(Executor x) => x.Scheduler is null ? Flow.Next : Flow.Suspend(Wait);
}
