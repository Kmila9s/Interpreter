using Interpreter.Models;
using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// The parsed object behind each <see cref="IrSignal"/> of a design (v3.2.5 D1): the owner of a
/// runnable design's objects (each finds its cell in the run's <see cref="SignalStore"/> by its
/// index, D9), and where a port path resolves. Static: it never holds a run's values. Each signal is numbered here
/// (<see cref="IrSignal.Index"/>), in the order the front-end lowered it.
/// </summary>
internal sealed class DesignCells
{
    private readonly Variable[] _cells;
    private readonly IrSignal[] _signals;
    private Dictionary<Variable, IrSignal>? _byCell;
    // The port cells, as the scope a port path resolves in (VHDL: by name, case-insensitive).
    private readonly HashSet<Variable> _portScope;

    internal DesignCells(IReadOnlyDictionary<IrSignal, Variable> cells, IEnumerable<IrSignal> ports, IEnumerable<IrSignal> objects, bool runnable = true)
    {
        _signals = [.. cells.Keys];
        _cells = [.. _signals.Select(s => cells[s])];
        for (int i = 0; i < _signals.Length; i++) _signals[i].Index = i;
        // A design that runs owns its objects: while a run executes, their values are in its store (v3.2.5 D9).
        if (runnable)
            for (int i = 0; i < _cells.Length; i++) (_cells[i].SlotOwner, _cells[i].SlotIndex) = (this, i);
        _portScope = [.. ports.Select(Cell)];
        Objects = [.. objects];
    }

    /// <summary>The number of objects (the store's size).</summary>
    public int Count => _cells.Length;

    /// <summary>The ports and body objects (<see cref="IrDesign.Objects"/>), in order: what a run registers, settles and traces.</summary>
    public IReadOnlyList<IrSignal> Objects { get; }

    /// <summary>The object that holds <paramref name="signal"/>'s value.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="signal"/> is not an object of this design.</exception>
    public Variable Cell(IrSignal signal) =>
        signal.Index >= 0 && signal.Index < _signals.Length && ReferenceEquals(_signals[signal.Index], signal)
            ? _cells[signal.Index]
            : throw new InvalidOperationException($"\"{signal.Name}\" ({signal.Kind}) is not an object of this design: its value is held by the design that declared it");

    /// <summary>The signal whose value <paramref name="cell"/> holds (a subprogram slot: its actual's), or null.</summary>
    public IrSignal? SignalOf(Variable cell)
    {
        if (_byCell is null)
        {
            var byCell = new Dictionary<Variable, IrSignal>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < _cells.Length; i++) byCell.TryAdd(_cells[i], _signals[i]);
            _byCell = byCell;
        }
        return _byCell.GetValueOrDefault(cell.Cell);
    }

    /// <summary>
    /// The part of a port that <paramref name="path"/> names (index, slice or field
    /// selectors, VHDL syntax) and the port; null when no port has that name or the
    /// selectors do not apply.
    /// </summary>
    internal (IrSignal Port, AssignmentTarget Target)? ResolvePort(string path) =>
        AssignmentTarget.Resolve(path, _portScope) is { } target && SignalOf(target.Base) is { } port ? (port, target) : null;
}
