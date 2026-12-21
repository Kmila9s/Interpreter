using Parser.Models;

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
            store._values[signal.Index] ??= new StoreCell(v.Value, Interpreter.Vhdl.Lowering.VhdlTypes.KindOf(v), v.EnumLiterals);
        }
        return store;
    }

    /// <summary>The cell of object <paramref name="index"/> of <paramref name="owner"/>, when this store is that design's run; else null.</summary>
    public StoreCell? CellOf(DesignCells owner, int index) =>
        ReferenceEquals(owner, _cells) && (uint)index < (uint)_values.Length ? _values[index] : null;

    /// <summary>The cell of <paramref name="signal"/> in this run, or null when it is not one of the design's objects (v3.3.1 D).</summary>
    public StoreCell? CellOf(IrSignal signal) =>
        (uint)signal.Index < (uint)_values.Length && ReferenceEquals(_cells.SignalAt(signal.Index), signal) ? _values[signal.Index] : null;

    /// <inheritdoc cref="DesignCells.Objects"/>
    public IReadOnlyList<IrSignal> Objects => _cells.Objects;

    /// <inheritdoc cref="DesignCells.Cell"/>
    public Variable Cell(IrSignal signal) => _cells.Cell(signal);

    /// <summary>The value <paramref name="signal"/> holds now (read by index: any thread).</summary>
    public IrValue Read(IrSignal signal)
    {
        if (_values[signal.Index] is { } cell) return cell.Packed;
        var declared = Cell(signal);
        return IrValues.Of(declared.Value, declared);
    }

    /// <inheritdoc cref="DesignCells.SignalOf"/>
    public IrSignal? SignalOf(Variable cell) => _cells.SignalOf(cell);

    /// <summary>
    /// Writes <paramref name="packed"/> to <paramref name="signal"/> (or to its <paramref name="part"/>)
    /// from outside the design: an <c>inout</c> port through <paramref name="scheduler"/>'s external
    /// driver (its value is the resolution with the design's own drivers), anything else at once.
    /// <paramref name="ctx"/> is the run's context (it writes the run's cells).
    /// </summary>
    public void Write(Values.EvalContext ctx, IrSignal signal, IrValue packed, IrPath? part, Interpreter.Engine.SignalScheduler? scheduler)
    {
        // A part is written through its target (C4c: the same encoding and checks as an assignment); the whole
        // signal takes the value as its object holds it (Variable.Transform fits it to its shape).
        if (scheduler is not null && signal.PortMode == IrPortMode.InOut)
        {
            if (part is not null) part.Target.DriveExternal(ctx, scheduler, packed);
            else scheduler.DriveExternal(signal, Interpreter.Vhdl.Semantics.Operator.BoxObject(packed, null));
        }
        else if (part is not null) part.Target.Assign(ctx, packed, 0);
        else
        {
            // The whole signal's cell in the run's store, as its object holds the value (Variable.Transform).
            var o = Cell(signal);
            object value = Interpreter.Vhdl.Semantics.Operator.BoxObject(packed, null);
            if ((o.SlotOwner is DesignCells cells ? ctx.Store?.CellOf(cells, o.SlotIndex) : null) is { } cell) cell.Value = o.Transform(value);
            else o.Value = value;
        }
    }
}
