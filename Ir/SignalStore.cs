namespace Interpreter.Ir;

/// <summary>
/// The values of one run of a design (v3.2.5 D1, D9): every run starts its own store
/// (<see cref="Start"/>), so «Run again» starts from the declared values. Each object of the design
/// has a cell here by its index (<see cref="IrSignal.Index"/>); the run's evaluation reads and writes
/// them through its context (<see cref="Values.EvalContext"/>: the parsed objects hold no run's values). The App only sees <see cref="IrSignal"/>s and the engine's
/// <c>Read</c>/<c>Deposit</c>.
/// </summary>
internal sealed class SignalStore
{
    private readonly IrCells _cells;
    private readonly StoreCell?[] _values;

    private SignalStore(IrCells cells)
    {
        _cells = cells;
        _values = new StoreCell?[cells.Count];
    }

    /// <summary>
    /// Starts a run of <paramref name="cells"/>: each of <paramref name="objects"/> gets a cell holding
    /// its declared value (the object's own).
    /// </summary>
    public static SignalStore Start(IrCells cells, IEnumerable<IrSignal> objects)
    {
        var store = new SignalStore(cells);
        foreach (var signal in objects) store._values[signal.Index] ??= cells.NewCell(signal);
        return store;
    }

    /// <summary>The cell of object <paramref name="index"/> of <paramref name="owner"/>, when this store is that design's run; else null.</summary>
    public StoreCell? CellOf(IrCells owner, int index) =>
        ReferenceEquals(owner, _cells) && (uint)index < (uint)_values.Length ? _values[index] : null;

    /// <summary>The cell of <paramref name="signal"/> in this run, or null when it is not one of the design's objects (v3.3.1 D).</summary>
    public StoreCell? CellOf(IrSignal signal) =>
        (uint)signal.Index < (uint)_values.Length && ReferenceEquals(_cells.SignalAt(signal.Index), signal) ? _values[signal.Index] : null;

    /// <summary>The design's objects as its front-end numbers them.</summary>
    internal IrCells Layout => _cells;

    /// <inheritdoc cref="IrCells.Objects"/>
    public IReadOnlyList<IrSignal> Objects => _cells.Objects;

    /// <summary>The value <paramref name="signal"/> holds now (read by index: any thread).</summary>
    public IrValue Read(IrSignal signal)
    {
        if (_values[signal.Index] is { } cell) return cell.Packed;
        return _cells.Declared(signal);
    }

    /// <summary>
    /// Writes <paramref name="packed"/> to <paramref name="signal"/> (or to its <paramref name="part"/>)
    /// from outside the design: an <c>inout</c> port through <paramref name="scheduler"/>'s external
    /// driver (its value is the resolution with the design's own drivers), anything else at once.
    /// <paramref name="ctx"/> is the run's context (it writes the run's cells).
    /// </summary>
    public void Write(Values.EvalContext ctx, IrSignal signal, IrValue packed, IrPath? part, Interpreter.Engine.SignalScheduler? scheduler)
    {
        // A part is written through its target (C4c: the same encoding and checks as an assignment); the whole
        // signal as the front-end fits a value to its shape (IrCells.WriteWhole).
        if (scheduler is not null && signal.PortMode == IrPortMode.InOut)
        {
            if (part is not null) part.Target.DriveExternal(ctx, scheduler, packed);
            else scheduler.DriveExternal(signal, _cells.Box(packed));
        }
        else if (part is not null) part.Target.Assign(ctx, packed, 0);
        else _cells.WriteWhole(ctx, signal, packed);
    }
}
