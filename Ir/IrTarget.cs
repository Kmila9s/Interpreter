using Interpreter.Ir.Values;
using Interpreter.Engine;
using Interpreter.Ir.Statements;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;

namespace Interpreter.Ir;

/// <summary>
/// What an assignment writes, resolved when it is analysed (v3.2.7 C4a): an object or a part of it
/// (<see cref="AssignmentTarget"/>), or an aggregate of them (<see cref="AggregateTarget"/>, G55). The single
/// owner of the write — every assignment form (plain, conditional, selected, a procedure's <c>out</c>
/// parameter, <c>textio</c>) writes through it, immediately or through its process's drivers.
/// </summary>
public abstract class IrTarget
{
    /// <summary>The object targets written, leftmost first: the target itself, or each element of an aggregate.</summary>
    public abstract IReadOnlyList<AssignmentTarget> Elements { get; }

    /// <summary>
    /// Writes <paramref name="value"/> (packed, of the assigned expression's type) now: a variable, a write
    /// without a scheduler (a function body, <c>textio</c>, a copy-out); a signal's driver goes through <see cref="Schedule"/>.
    /// </summary>
    public abstract void Assign(EvalContext ctx, IrValue value, int sourceLine);

    /// <summary>
    /// Schedules the waveform <paramref name="elements"/> (the assigned values, packed, and their delays) on the
    /// current process's drivers, each value fitted to the part it writes.
    /// </summary>
    public abstract void Schedule(EvalContext ctx, SignalScheduler scheduler, IReadOnlyList<WaveformElement> elements, int sourceLine,
        DelayMechanism mechanism, long rejectFs);

    /// <summary>The target as the descriptive IR shows it (<see cref="IrAssign.Target"/>).</summary>
    internal abstract IrAssignTarget Describe(IrScope scope);

    /// <summary>
    /// Resolves <paramref name="lhs"/> against <paramref name="scope"/>: an aggregate of declared targets, or a
    /// declared object with its selectors; null when it is neither.
    /// </summary>
    /// <exception cref="ValidationException">An element of an aggregate is undeclared, or a named choice is not a static index.</exception>
    public static IrTarget? Resolve(string lhs, AnalysisScope scope, int sourceLine) =>
        (IrTarget?)AggregateTarget.TryParse(lhs, scope, sourceLine) ?? AssignmentTarget.Resolve(lhs, scope);
}
