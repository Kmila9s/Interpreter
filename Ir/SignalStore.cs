using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// The values of one run of a design (v3.2.5 D1): every run starts its own store
/// (<see cref="Start"/>), so «Run again» starts from the declared values. Until D9 each parsed
/// object forwards its value to a cell of this run (<see cref="StoreCell"/>, adapter A6); the
/// engine and the run read and write through the store — the App only sees
/// <see cref="IrSignal"/>s and the engine's <c>Read</c>/<c>Deposit</c>.
/// </summary>
internal sealed class SignalStore
{
    private readonly DesignCells _cells;

    private SignalStore(DesignCells cells) => _cells = cells;

    /// <summary>
    /// Starts a run of <paramref name="cells"/>: each of <paramref name="objects"/> forwards its value
    /// to a new cell holding its declared value — the object's own, which nothing writes while it is
    /// bound.
    /// </summary>
    public static SignalStore Start(DesignCells cells, IEnumerable<IrSignal> objects)
    {
        var store = new SignalStore(cells);
        var seen = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
        foreach (var cell in objects.Select(cells.Cell).Where(seen.Add))
        {
            cell.BindCell(null);
            cell.BindCell(new StoreCell(cell.Value, Vhdl.VhdlTypes.KindOf(cell), cell.EnumLiterals));
        }
        return store;
    }

    /// <inheritdoc cref="DesignCells.Objects"/>
    public IReadOnlyList<IrSignal> Objects => _cells.Objects;

    /// <inheritdoc cref="DesignCells.Cell"/>
    public Variable Cell(IrSignal signal) => _cells.Cell(signal);

    /// <summary>The value <paramref name="signal"/> holds now.</summary>
    public IrValue Read(IrSignal signal) => StoreCell.PackedOf(Cell(signal));

    /// <inheritdoc cref="DesignCells.SignalOf"/>
    public IrSignal? SignalOf(Variable cell) => _cells.SignalOf(cell);

    /// <summary>
    /// Writes <paramref name="value"/> to <paramref name="signal"/> (or to its <paramref name="part"/>)
    /// from outside the design: an <c>inout</c> port through <paramref name="scheduler"/>'s external
    /// driver (its value is the resolution with the design's own drivers), anything else at once.
    /// </summary>
    public void Write(IrSignal signal, IrValue packed, IrPath? part, Services.SignalScheduler? scheduler)
    {
        // The parsed objects take the value's text until D9 (what a stimulus always wrote).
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
