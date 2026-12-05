using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// The values of one run of a design (v3.2.5 D1, D9): every run starts its own store
/// (<see cref="Start"/>), so «Run again» starts from the declared values. Each object of the design
/// has a cell here by its index (<see cref="IrSignal.Index"/>); while the run executes on a thread
/// (<see cref="Values.EvalContext"/>), the design's objects read and write their cells (the parsed
/// objects hold no run's values). The App only sees <see cref="IrSignal"/>s and the engine's
/// <c>Read</c>/<c>Deposit</c>.
/// </summary>
internal sealed class SignalStore
{
    private readonly DesignCells _cells;
    private readonly StoreCell?[] _values;

    private SignalStore(DesignCells cells)
    {
        _cells = cells;
        _values = new StoreCell?[cells.Count];
    }

    /// <summary>
    /// Starts a run of <paramref name="cells"/>: each of <paramref name="objects"/> gets a cell holding
    /// its declared value (the object's own).
    /// </summary>
    public static SignalStore Start(DesignCells cells, IEnumerable<IrSignal> objects)
    {
        var store = new SignalStore(cells);
        foreach (var signal in objects)
        {
            var v = cells.Cell(signal);
            store._values[signal.Index] ??= new StoreCell(v.OwnValue, Vhdl.VhdlTypes.KindOf(v), v.EnumLiterals);
        }
        return store;
    }

    /// <summary>The cell of object <paramref name="index"/> of <paramref name="owner"/>, when this store is that design's run; else null.</summary>
    public StoreCell? CellOf(DesignCells owner, int index) =>
        ReferenceEquals(owner, _cells) && (uint)index < (uint)_values.Length ? _values[index] : null;

    /// <inheritdoc cref="DesignCells.Objects"/>
    public IReadOnlyList<IrSignal> Objects => _cells.Objects;

    /// <inheritdoc cref="DesignCells.Cell"/>
    public Variable Cell(IrSignal signal) => _cells.Cell(signal);

    /// <summary>The value <paramref name="signal"/> holds now (read by index: any thread).</summary>
    public IrValue Read(IrSignal signal) =>
        _values[signal.Index] is { } cell ? cell.Packed : StoreCell.PackedOf(Cell(signal));

    /// <inheritdoc cref="DesignCells.SignalOf"/>
    public IrSignal? SignalOf(Variable cell) => _cells.SignalOf(cell);

    /// <summary>
    /// Writes <paramref name="packed"/> to <paramref name="signal"/> (or to its <paramref name="part"/>)
    /// from outside the design: an <c>inout</c> port through <paramref name="scheduler"/>'s external
    /// driver (its value is the resolution with the design's own drivers), anything else at once.
    /// Runs with the run's context (the objects write their cells).
    /// </summary>
    public void Write(IrSignal signal, IrValue packed, IrPath? part, Services.SignalScheduler? scheduler)
    {
        // The parsed objects take the value's text (what a stimulus always wrote).
        string value = packed.ToString();
        if (scheduler is not null && signal.PortMode == IrPortMode.InOut)
        {
            if (part is not null) part.Target.DriveExternal(scheduler, value);
            else scheduler.DriveExternal(Cell(signal), value);
        }
        else if (part is not null) part.Target.WriteNow(value);
        else Cell(signal).Value = value;
    }
}
