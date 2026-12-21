using Interpreter.Engine;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;


namespace Interpreter.Ir.Values;

/// <summary>
/// The state of one run's evaluation (v3.2.7 C3a), always passed as a parameter: the run's values
/// (<see cref="Store"/>) and its rules — a strict run (the bench, the GHDL oracles) stops where GHDL stops,
/// a permissive one (the App, <c>kmila sim</c>) executes with the natural meaning and says so (rule 26) —,
/// the load it reads its registries from (<see cref="Design"/>) and what the run owns
/// (<see cref="Simulation"/>: <c>now</c>, attributes, messages, textio); the evaluator's value stacks,
/// the chain of subprogram calls running now and their depth. One per run, made by the engine
/// (<see cref="DeltaCycleEngine.Initialize"/>); elaboration and constant folding evaluate in one of
/// their own (<see cref="Elaboration"/>), without a store. Nothing here is ambient: two runs on two
/// threads never see each other's state.
/// </summary>
public sealed class EvalContext
{
    /// <summary>A run's context.</summary>
    internal EvalContext(DesignContext design, SimulationContext simulation, SignalStore? store, bool strict)
    {
        Design = design;
        Simulation = simulation;
        Store = store;
        Strict = strict;
    }

    /// <summary>
    /// The context of an evaluation outside any run — elaboration, constant folding, a value read
    /// to describe a design —: the registries of <paramref name="design"/>, no store (every object
    /// reads its declared value), permissive, and the load's own simulation state
    /// (<see cref="DesignContext.Elaboration"/>: <c>now</c> = 0, its messages, the declared readers).
    /// </summary>
    public static EvalContext Elaboration(DesignContext design) => new(design, design.Elaboration, null, strict: false);

    /// <summary>The registries of the load the design comes from.</summary>
    public DesignContext Design { get; }

    /// <summary>What the run owns: <c>now</c> and the signal attributes, its messages, its textio files (an elaboration: its load's).</summary>
    public SimulationContext Simulation { get; }

    /// <summary>The run's values; null outside a run (elaboration).</summary>
    internal SignalStore? Store { get; }

    /// <summary>True for a strict run.</summary>
    public bool Strict { get; }

    // The evaluator's stacks (IrExpr.EvaluateValue): an evaluation uses [base, Top) of them, so a
    // function evaluated inside an expression (recursion included) shares them.
    // Empty until the first evaluation (an elaboration context often folds one constant).
    internal IrValue[] Values = [];
    internal OperandForm[] Forms = [];
    internal int Top;

    /// <summary>Grows the evaluator's stacks (an operand is pushed at the top of a full one).</summary>
    internal void GrowStacks()
    {
        int length = Math.Max(16, Values.Length * 2);
        Array.Resize(ref Values, length);
        Array.Resize(ref Forms, length);
    }

    /// <summary>The innermost subprogram call running now (its outer ones are chained from it); null outside any.</summary>
    internal Activation? Activation { get; set; }

    /// <summary>
    /// The object that stands for <paramref name="v"/> in this run now: <paramref name="v"/> itself, or — for a
    /// subprogram's formal, local or loop parameter — its cell in the innermost call of its body (for a signal
    /// formal, the actual signal), followed while that is a slot of an outer call (v3.2.7 C3b).
    /// </summary>
    public Parser.Models.Variable ObjectOf(Parser.Models.Variable v) => Locate(v).Object;

    /// <summary>
    /// The design signal <paramref name="v"/> stands for in this run (its <see cref="ObjectOf"/>, as the run's scheduler
    /// keys it, v3.3.1 D).
    /// </summary>
    /// <exception cref="InvalidOperationException">The object is not a signal of the running design (an assignment to a signal outside a run).</exception>
    internal IrSignal RunSignalOf(Parser.Models.Variable v)
    {
        var o = ObjectOf(v);
        return Store?.SignalOf(o) ?? throw new InvalidOperationException(
            $"internal: \"{o.Name}\" is driven as a signal but is not an object of the running design" +
            (Store is null ? " (no run: a signal is scheduled only while a design runs)" : ""));
    }

    /// <summary>
    /// The object whose shape (range, direction, width) <paramref name="v"/> has in this run now: for a slot whose range
    /// each call gives (<see cref="Interpreter.Vhdl.Models.SubprogramBody.ShapedPerCall"/>), its cell in the innermost call of its body
    /// (followed while that is such a slot too); for any other object, the object itself — its declared shape
    /// (a constrained signal formal keeps its own range, whatever its actual's).
    /// </summary>
    internal Parser.Models.Variable ShapeOf(Parser.Models.Variable v)
    {
        while (v.SlotOwner is Interpreter.Vhdl.Models.SubprogramBody body && (uint)v.SlotIndex < (uint)body.ShapedPerCall.Length
            && body.ShapedPerCall[v.SlotIndex] && Interpreter.Vhdl.Models.Activation.CellOf(Activation, v) is { } cell) v = cell;
        return v;
    }

    /// <summary>
    /// The cell that holds <paramref name="v"/>'s value now: for a subprogram's slot, the cell of the innermost call of
    /// its body that owns it (v3.2.7 C4d; a signal formal is followed to its actual); for an object of the design, its
    /// cell in this run's store. Null when the value is the object's own: a constant, an evaluation outside a run.
    /// </summary>
    internal StoreCell? StoreCellOf(Parser.Models.Variable v) => Locate(v).Cell;

    /// <summary>
    /// <see cref="StoreCellOf"/> and <see cref="ObjectOf"/> of <paramref name="v"/> in one walk of the calls running now
    /// (v3.2.8 S4): the cell is the first one a call owns along the chain, the object the end of the chain.
    /// </summary>
    internal (StoreCell? Cell, Parser.Models.Variable Object) Locate(Parser.Models.Variable v)
    {
        StoreCell? cell = null;
        while (v.SlotOwner is Interpreter.Vhdl.Models.SubprogramBody && Interpreter.Vhdl.Models.Activation.Step(Activation, v, out var own) is { } next)
        {
            cell ??= own;
            v = next;
        }
        // A slot that is not running reads its declared value; an object of the design, its cell in this run's store.
        return (cell ?? (v.SlotOwner is DesignCells cells ? Store?.CellOf(cells, v.SlotIndex) : null), v);
    }

    /// <summary>The value of <paramref name="v"/> in this run now.</summary>
    public object Read(Parser.Models.Variable v)
    {
        var (cell, o) = Locate(v);
        return cell is not null ? cell.Value : o.Value;
    }

    /// <summary>The packed value of <paramref name="v"/> in this run now (its store cell's, or the object's value read with its type).</summary>
    internal IrValue ReadPacked(Parser.Models.Variable v)
    {
        var (cell, o) = Locate(v);
        return cell is not null ? cell.Packed : IrValues.Of(o.Value, o);
    }

    /// <summary>
    /// Writes <paramref name="value"/> to <paramref name="v"/> in this run now: its cell (<see cref="StoreCellOf"/>, as the
    /// object would hold it, <see cref="Parser.Models.Variable.Transform"/>), or the object itself — an object outside a run.
    /// </summary>
    public void Write(Parser.Models.Variable v, object value)
    {
        var (cell, o) = Locate(v);
        if (cell is not null) cell.Value = o.Transform(value);
        else o.Value = value;
    }

    /// <summary>Subprogram calls nested now: procedures (frames) and functions (nested executors) alike.</summary>
    internal int Depth { get; set; }

    /// <summary>
    /// What GHDL says about the last operation that had to extend an operand (vectors of different
    /// widths, rule 26), set by the operator and taken by the expression that applied it.
    /// </summary>
    internal string? Padding { get; set; }

    /// <summary>The last padding note, cleared by reading it; null when no operation extended an operand.</summary>
    internal string? TakePadding()
    {
        var padded = Padding;
        Padding = null;
        return padded;
    }

    private HashSet<object>? _noticed;

    /// <summary>
    /// True the first time <paramref name="site"/> (an expression that pads an operand, a target that aligns a value)
    /// gives its notice in this run: each says so once per run.
    /// </summary>
    internal bool FirstNotice(object site) => (_noticed ??= new(ReferenceEqualityComparer.Instance)).Add(site);
}
