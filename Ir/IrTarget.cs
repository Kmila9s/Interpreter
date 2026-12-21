using Interpreter.Ir.Values;
using Interpreter.Engine;
using Interpreter.Ir.Statements;

namespace Interpreter.Ir;

/// <summary>
/// What an assignment writes, resolved by the front-end when it is analysed (v3.2.7 C4a; neutral since v3.3.1 F): an
/// object or a part of it, or an aggregate of them (G55). The single
/// owner of the write — every assignment form (plain, conditional, selected, a procedure's <c>out</c>
/// parameter, <c>textio</c>) writes through it, immediately or through its process's drivers.
/// </summary>
public abstract class IrTarget
{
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

    /// <summary>
    /// Drives <paramref name="value"/> on this part of a port from outside the design (a stimulus): the part of the port's
    /// external driver; only an object's part can be driven so.
    /// </summary>
    internal virtual void DriveExternal(EvalContext ctx, SignalScheduler scheduler, IrValue value) =>
        throw new InvalidOperationException($"internal: a {GetType().Name} cannot be driven from outside the design (only a part of a port can)");

    /// <summary>The target as the descriptive IR shows it (<see cref="IrAssign.Target"/>).</summary>
    internal abstract IrAssignTarget Describe(IrScope scope);
}
