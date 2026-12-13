using Interpreter.Interfaces;
using Interpreter.Ir.Expressions;
using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>What an <see cref="IrAction"/> does.</summary>
public enum IrActionKind
{
    /// <summary><c>null</c>.</summary>
    Null,
    /// <summary><c>report</c>.</summary>
    Report,
    /// <summary><c>assert</c>.</summary>
    Assert,
    /// <summary>A textio procedure (<c>write</c>, <c>writeline</c>, <c>read</c>…).</summary>
    Textio,
    /// <summary><c>std.env.stop</c>/<c>finish</c>: the simulation ends.</summary>
    Stop,
}

/// <summary>A statement that runs in one step: <c>null</c>, <c>report</c>, <c>assert</c>, textio, <c>std.env.stop</c>.</summary>
public sealed class IrAction(ISimpleStatement statement) : IrStatement
{
    /// <summary>The compiled statement.</summary>
    internal ISimpleStatement Statement { get; } = statement;

    /// <summary>What it does.</summary>
    public IrActionKind Kind => Statement switch
    {
        NullStatement => IrActionKind.Null,
        ReportStatement => IrActionKind.Report,
        AssertStatement => IrActionKind.Assert,
        TextioCall => IrActionKind.Textio,
        EndSimulationStatement => IrActionKind.Stop,
        _ => throw new InvalidOperationException($"internal: the action {Statement.GetType().Name} (line {SourceLine}) has no IR kind"),
    };

    /// <summary>An <c>assert</c>'s condition, or null.</summary>
    public IrNode? Condition => (Statement as AssertStatement)?.Condition?.RootIn(BoundScope);

    /// <inheritdoc />
    public override string Text => Statement switch
    {
        NullStatement => "null",
        ReportStatement r => $"report {r.RawExpression}",
        AssertStatement a => $"assert {a.ConditionString}",
        TextioCall t => t.Procedure,
        EndSimulationStatement e => $"std.env.{e.Procedure}",
        _ => Statement.GetType().Name,
    };

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrNode> Nodes() => Condition is { } c ? [c] : [];

    /// <summary>What the statement reads: an assertion's condition and message, a report's message, the value a textio call writes (v3.2.5 D6).</summary>
    internal override IEnumerable<object> ReadItems => Statement switch
    {
        AssertStatement a => a.ReadItems,
        ReportStatement r => r.ReadItems,
        TextioCall t => t.ReadItems,
        _ => [],
    };

    internal override Flow Execute(Executor x) =>
        Statement.Run(x.Context) is { } end ? Flow.End(end.Line > 0 ? end : end with { Line = SourceLine }) : Flow.Next;
}
