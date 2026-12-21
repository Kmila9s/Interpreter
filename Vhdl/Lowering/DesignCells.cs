using Parser.Models;
using Interpreter.Ir;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// The parsed object behind each <see cref="IrSignal"/> of a design (v3.2.5 D1): the owner of a
/// runnable design's objects (each finds its cell in the run's <see cref="SignalStore"/> by its
/// index, D9). Static: it never holds a run's values. Each signal is numbered here
/// (<see cref="IrSignal.Index"/>), in the order the front-end lowered it.
/// </summary>
internal sealed class DesignCells : IrCells
{
    private readonly Variable[] _cells;
    private readonly IrSignal[] _signals;
    private Dictionary<Variable, IrSignal>? _byCell;

    internal DesignCells(IReadOnlyDictionary<IrSignal, Variable> cells, IEnumerable<IrSignal> objects, bool runnable = true)
    {
        _signals = [.. cells.Keys];
        _cells = [.. _signals.Select(s => cells[s])];
        for (int i = 0; i < _signals.Length; i++) _signals[i].Index = i;
        // A design that runs owns its objects: while a run executes, their values are in its store (v3.2.5 D9).
        if (runnable)
            for (int i = 0; i < _cells.Length; i++) (_cells[i].SlotOwner, _cells[i].SlotIndex) = (this, i);
        Objects = [.. objects];
    }

    /// <summary>The signal numbered <paramref name="index"/> (<see cref="IrSignal.Index"/>).</summary>
    public override IrSignal SignalAt(int index) => _signals[index];

    /// <summary>The number of objects (the store's size).</summary>
    public override int Count => _cells.Length;

    /// <summary>The ports and body objects (<see cref="IrDesign.Objects"/>), in order: what a run registers, settles and traces.</summary>
    public override IReadOnlyList<IrSignal> Objects { get; }

    /// <summary>The object that holds <paramref name="signal"/>'s value.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="signal"/> is not an object of this design.</exception>
    public Variable Cell(IrSignal signal) =>
        signal.Index >= 0 && signal.Index < _signals.Length && ReferenceEquals(_signals[signal.Index], signal)
            ? _cells[signal.Index]
            : throw new InvalidOperationException($"\"{signal.Name}\" ({signal.Kind}) is not an object of this design: its value is held by the design that declared it");

    /// <summary>
    /// The signal of <paramref name="cell"/>, an object of the design (a subprogram's signal formal is first followed to
    /// its actual by the run, <see cref="Values.EvalContext.ObjectOf"/>), or null.
    /// </summary>
    public IrSignal? SignalOf(Variable cell)
    {
        if (_byCell is null)
        {
            var byCell = new Dictionary<Variable, IrSignal>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < _cells.Length; i++) byCell.TryAdd(_cells[i], _signals[i]);
            _byCell = byCell;
        }
        return _byCell.GetValueOrDefault(cell);
    }

    /// <inheritdoc />
    public override IrValue Declared(IrSignal signal) => VhdlValues.Of(Cell(signal).Value, Cell(signal));

    /// <inheritdoc />
    public override StoreCell NewCell(IrSignal signal)
    {
        var v = Cell(signal);
        return new StoreCell(v.Value, VhdlTypes.KindOf(v), v.EnumLiterals, this);
    }

    /// <inheritdoc />
    public override object Box(IrValue packed) => Interpreter.Vhdl.Semantics.VhdlBoxing.Instance.Box(packed);

    /// <inheritdoc />
    /// <remarks>The whole signal's cell in the run's store, as its object holds the value (<see cref="Variable.Transform"/>).</remarks>
    public override void WriteWhole(Ir.Values.EvalContext ctx, IrSignal signal, IrValue packed)
    {
        var o = Cell(signal);
        object value = Box(packed);
        if ((o.SlotOwner is DesignCells cells ? ctx.Store?.CellOf(cells, o.SlotIndex) : null) is { } cell) cell.Value = o.Transform(value);
        else o.Value = value;
    }
}

/// <summary>The VHDL objects behind a run's store and a design's cells (v3.3.1 G2: the store and the IR hold <see cref="IrCells"/>).</summary>
internal static class VhdlCellMembers
{
    extension(IrCells cells)
    {
        /// <summary>The object that holds <paramref name="signal"/>'s value.</summary>
        public Variable Cell(IrSignal signal) => ((DesignCells)cells).Cell(signal);

        /// <summary>The signal of <paramref name="cell"/>, an object of the design, or null.</summary>
        public IrSignal? SignalOf(Variable cell) => ((DesignCells)cells).SignalOf(cell);
    }

    extension(SignalStore store)
    {
        /// <summary>The object that holds <paramref name="signal"/>'s value.</summary>
        public Variable Cell(IrSignal signal) => store.Layout.Cell(signal);

        /// <summary>The signal of <paramref name="cell"/>, an object of the design, or null.</summary>
        public IrSignal? SignalOf(Variable cell) => store.Layout.SignalOf(cell);
    }
}
