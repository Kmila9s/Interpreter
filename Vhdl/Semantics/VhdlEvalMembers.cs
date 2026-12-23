using Interpreter.Ir;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// Where a VHDL object lives in a run (v3.3.1 G1, out of <see cref="EvalContext"/>): its cell in the innermost call of its
/// body (a subprogram's formal, local or loop parameter) or in the run's store, read and written through the
/// <see cref="EvalContext"/> of the evaluation. The calls running now are the front-end's activations.
/// </summary>
public static class VhdlEvalMembers
{
    extension(EvalContext ctx)
    {
        /// <summary>The registries of the load the design comes from (the VHDL front-end's runtime).</summary>
        public Interpreter.Vhdl.Analysis.DesignContext Design => VhdlDesignMembers.Load(ctx.Runtime);

        /// <summary>The innermost subprogram call running now (its outer ones are chained from it); null outside any.</summary>
        internal Activation? Activation
        {
            get => ctx.Frame as Activation;
            set => ctx.Frame = value;
        }

        /// <summary>
        /// The object that stands for <paramref name="v"/> in this run now: <paramref name="v"/> itself, or — for a
        /// subprogram's formal, local or loop parameter — its cell in the innermost call of its body (for a signal
        /// formal, the actual signal), followed while that is a slot of an outer call (v3.2.7 C3b).
        /// </summary>
        public Parser.Models.Variable ObjectOf(Parser.Models.Variable v) => ctx.Locate(v).Object;

        /// <summary>
        /// The design signal <paramref name="v"/> stands for in this run (its <see cref="ObjectOf"/>, as the run's scheduler
        /// keys it, v3.3.1 D).
        /// </summary>
        /// <exception cref="InvalidOperationException">The object is not a signal of the running design (an assignment to a signal outside a run).</exception>
        internal IrSignal RunSignalOf(Parser.Models.Variable v)
        {
            var o = ctx.ObjectOf(v);
            return ctx.Store?.SignalOf(o) ?? throw new InvalidOperationException(
                $"internal: \"{o.Name}\" is driven as a signal but is not an object of the running design" +
                (ctx.Store is null ? " (no run: a signal is scheduled only while a design runs)" : ""));
        }

        /// <summary>
        /// The object whose shape (range, direction, width) <paramref name="v"/> has in this run now: for a slot whose range
        /// each call gives (<see cref="Interpreter.Vhdl.Models.SubprogramBody.ShapedPerCall"/>), its cell in the innermost call of its body
        /// (followed while that is such a slot too); for any other object, the object itself — its declared shape
        /// (a constrained signal formal keeps its own range, whatever its actual's).
        /// </summary>
        internal Parser.Models.Variable ShapeOf(Parser.Models.Variable v)
        {
            while (ObjectSlots.Of(v) is { Owner: SubprogramBody body } slot && (uint)slot.Index < (uint)body.ShapedPerCall.Length
                && body.ShapedPerCall[slot.Index] && Activation.CellOf(ctx.Activation, slot) is { } cell) v = cell;
            return v;
        }

        /// <summary>
        /// The cell that holds <paramref name="v"/>'s value now: for a subprogram's slot, the cell of the innermost call of
        /// its body that owns it (v3.2.7 C4d; a signal formal is followed to its actual); for an object of the design, its
        /// cell in this run's store. Null when the value is the object's own: a constant, an evaluation outside a run.
        /// </summary>
        internal StoreCell? StoreCellOf(Parser.Models.Variable v) => ctx.Locate(v).Cell;

        /// <summary>
        /// <see cref="StoreCellOf"/> and <see cref="ObjectOf"/> of <paramref name="v"/> in one walk of the calls running now
        /// (v3.2.8 S4): the cell is the first one a call owns along the chain, the object the end of the chain.
        /// </summary>
        internal (StoreCell? Cell, Parser.Models.Variable Object) Locate(Parser.Models.Variable v)
        {
            StoreCell? cell = null;
            var slot = ObjectSlots.Of(v);
            while (slot is { Owner: SubprogramBody } && Activation.Step(ctx.Activation, slot, out var own) is { } next)
            {
                cell ??= own;
                v = next;
                slot = ObjectSlots.Of(v);
            }
            // A slot that is not running reads its declared value; an object of the design, its cell in this run's store.
            return (cell ?? (slot is { Owner: DesignCells cells } ? ctx.Store?.CellOf(cells, slot.Index) : null), v);
        }

        /// <summary>The value of <paramref name="v"/> in this run now.</summary>
        public object Read(Parser.Models.Variable v)
        {
            var (cell, o) = ctx.Locate(v);
            return cell is not null ? VhdlBoxing.Read(cell) : o.Value;
        }

        /// <summary>The packed value of <paramref name="v"/> in this run now (its store cell's, or the object's value read with its type).</summary>
        internal IrValue ReadPacked(Parser.Models.Variable v)
        {
            var (cell, o) = ctx.Locate(v);
            return cell is not null ? cell.Packed : Interpreter.Vhdl.Lowering.VhdlValues.Of(o.Value, o);
        }

        /// <summary>
        /// Writes <paramref name="value"/> to <paramref name="v"/> in this run now: its cell (<see cref="StoreCellOf"/>, as the
        /// object would hold it, <see cref="Parser.Models.Variable.Transform"/>), or the object itself — an object outside a run.
        /// </summary>
        public void Write(Parser.Models.Variable v, object value)
        {
            var (cell, o) = ctx.Locate(v);
            if (cell is not null) VhdlBoxing.Write(cell, o.Transform(value));
            else o.Value = value;
        }
    }
}

/// <summary>The VHDL load an IR design of this front-end comes from (v3.3.1 G3: <see cref="IrDesign.Runtime"/>).</summary>
internal static class VhdlDesignMembers
{
    extension(IrDesign design)
    {
        /// <summary>The load the design comes from: its registries.</summary>
        public Interpreter.Vhdl.Analysis.DesignContext Context => Load(design.Runtime);
    }

    /// <summary><paramref name="runtime"/> as this front-end's load (every design it lowers runs on its <c>DesignContext</c>).</summary>
    /// <exception cref="InvalidOperationException"><paramref name="runtime"/> comes from another front-end.</exception>
    internal static Interpreter.Vhdl.Analysis.DesignContext Load(IrRuntime runtime) => runtime as Interpreter.Vhdl.Analysis.DesignContext
        ?? throw new InvalidOperationException($"internal: a design lowered by another front-end ({runtime.GetType().Name}) has no VHDL load");
}
