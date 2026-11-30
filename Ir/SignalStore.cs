using Interpreter.Models;
using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// The objects that hold a design's values during a run, by <see cref="IrSignal"/> (v3.2.3):
/// until the packed storage of v3.2.5 they are the parsed objects. The engine and the run
/// read and write through it — the App only sees <see cref="IrSignal"/>s and the engine's
/// <c>Read</c>/<c>Deposit</c>.
/// </summary>
internal sealed class SignalStore
{
    private readonly Dictionary<IrSignal, Variable> _cells;
    private readonly Dictionary<Variable, IrSignal> _signals = new(ReferenceEqualityComparer.Instance);
    // The port cells, as the scope a port path resolves in (VHDL: by name, case-insensitive).
    private readonly HashSet<Variable> _portScope;

    internal SignalStore(Dictionary<IrSignal, Variable> cells, IEnumerable<IrSignal> ports, IEnumerable<IrSignal> objects)
    {
        _cells = cells;
        _portScope = [.. ports.Select(p => cells[p])];
        Objects = [.. objects];
    }

    /// <summary>The ports and body objects (<see cref="IrDesign.Objects"/>), in order: what a run registers, settles and traces.</summary>
    public IReadOnlyList<IrSignal> Objects { get; }

    /// <summary>The object that holds <paramref name="signal"/>'s value.</summary>
    public Variable Cell(IrSignal signal) => _cells[signal];

    /// <summary>The signal whose value <paramref name="cell"/> holds (a subprogram slot: its actual's), or null.</summary>
    public IrSignal? SignalOf(Variable cell)
    {
        if (_signals.Count == 0)
            foreach (var (signal, held) in _cells) _signals.TryAdd(held, signal);
        return _signals.GetValueOrDefault(cell.Cell);
    }

    // The values the objects were declared with, taken before the first run (v3.2.5 D1a).
    private (Variable Cell, object Value)[]? _declared;

    /// <summary>
    /// Puts <paramref name="objects"/> back to the values they were declared with, so every run
    /// starts from them (Run again without recompiling started from the last run's final values):
    /// the first call keeps those values, every later call restores them. Until the engine owns a
    /// store per run (plan v325CD, D1) the parsed objects hold the values, so they are reset here.
    /// A value never written (a bare object, no text of its own) is left as it is.
    /// </summary>
    public void StartFromDeclared(IEnumerable<IrSignal> objects)
    {
        if (_declared is null)
        {
            var seen = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
            _declared = [.. objects.Select(Cell).Where(seen.Add)
                .Select(c => (c, c.Value)).Where(d => d.Value.GetType() != typeof(object))];
            return;
        }
        foreach (var (cell, value) in _declared) cell.Value = value;
    }

    /// <summary>
    /// Writes <paramref name="value"/> to <paramref name="signal"/> (or to its <paramref name="part"/>)
    /// from outside the design: an <c>inout</c> port through <paramref name="scheduler"/>'s external
    /// driver (its value is the resolution with the design's own drivers), anything else at once.
    /// </summary>
    public void Write(IrSignal signal, string value, IrPath? part, Services.SignalScheduler? scheduler)
    {
        if (scheduler is not null && signal.PortMode == IrPortMode.InOut)
        {
            if (part is not null) part.Target.DriveExternal(scheduler, value);
            else scheduler.DriveExternal(Cell(signal), value);
        }
        else if (part is not null) part.Target.WriteNow(value);
        else Cell(signal).Value = value;
    }

    /// <summary>
    /// The part of a port that <paramref name="path"/> names (index, slice or field
    /// selectors, VHDL syntax) and the port; null when no port has that name or the
    /// selectors do not apply.
    /// </summary>
    internal (IrSignal Port, AssignmentTarget Target)? ResolvePort(string path) =>
        AssignmentTarget.Resolve(path, _portScope) is { } target && SignalOf(target.Base) is { } port ? (port, target) : null;
}
