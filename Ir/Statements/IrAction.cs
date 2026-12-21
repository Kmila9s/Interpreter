using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;

namespace Interpreter.Ir.Statements;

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

/// <summary>What an <see cref="IrAction"/> runs: the front-end's own step (VHDL's report, assert, textio…).</summary>
public interface IIrAction
{
    /// <summary>Runs the step; returns the end of the simulation it asks for (a stop, a failure), else null.</summary>
    Interpreter.Engine.Models.SimulationEnd? Run(Values.EvalContext ctx);
}

/// <summary>
/// A statement that runs in one step: <c>null</c>, <c>report</c>, <c>assert</c>, textio, <c>std.env.stop</c> (v3.3.1 F: what it
/// is, its text, condition and reads come from the front-end when it lowers the statement; its step is an <see cref="IIrAction"/>).
/// </summary>
public sealed class IrAction(IrActionKind kind, string text, IIrAction step, Func<IrExpr?>? condition = null, Func<IEnumerable<object>>? reads = null) : IrStatement
{
    /// <summary>What it runs.</summary>
    internal IIrAction Step { get; } = step;

    /// <summary>What it does.</summary>
    public IrActionKind Kind { get; } = kind;

    /// <summary>An <c>assert</c>'s condition, or null.</summary>
    public IrNode? Condition => condition?.Invoke()?.RootIn(BoundScope);

    /// <inheritdoc />
    public override string Text { get; } = text;

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrNode> Nodes() => Condition is { } c ? [c] : [];

    /// <summary>What the statement reads: an assertion's condition and message, a report's message, the value a textio call writes (v3.2.5 D6).</summary>
    internal override IEnumerable<object> ReadItems => reads?.Invoke() ?? [];

    internal override Flow Execute(Executor x) =>
        Step.Run(x.Context) is { } end ? Flow.End(end.Line > 0 ? end : end with { Line = SourceLine }) : Flow.Next;
}
