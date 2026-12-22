using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// One call of a subprogram (v3.2.2): a cell per slot of its <see cref="SubprogramBody"/> —
/// a copy of the actual's value for a variable or constant formal (LRM copy-in), the actual
/// signal itself for a signal formal, each local re-initialised from its declaration, each
/// <c>for</c> parameter — and the copy-out of <c>out</c>/<c>inout</c> variable formals to their
/// actuals when it ends. While it is the innermost activation of its body in the run's chain
/// (<see cref="Ir.Values.EvalContext.Activation"/>) its body's slots find their cells in it
/// (<see cref="CellOf"/>); leaving makes the previous one innermost again (the caller's, in a
/// recursion), so every level has its own values.
/// </summary>
public sealed class Activation : Interpreter.Engine.Execution.IIrFrame
{
    private readonly Variable[] _cells;
    // The value of each cell the call owns (v3.2.7 C4d): packed, like the run's objects (null for a signal formal's actual
    // or a slot of an outer call, whose value is theirs). The cell itself keeps the shape this call gives it.
    private readonly Ir.StoreCell?[] _values;
    private readonly (int Formal, AssignmentTarget Target)[] _copyOut;
    // The part of a signal each out/inout signal formal drives, when its actual is a part (C3, v3.2.7 C4e); null otherwise.
    private readonly AssignmentTarget?[]? _partActuals;
    private readonly (int Formal, Ir.IrExpr Actual)[] _refreshed;
    // The activation that was innermost when this one entered (its caller's, or an outer call of the same body).
    private Activation? _outer;

    /// <summary>
    /// A slot's cell: in the innermost activation of its body, from <paramref name="innermost"/> outward
    /// (null outside any: the slot is not running).
    /// </summary>
    internal static Variable? CellOf(Activation? innermost, ObjectSlots.Slot slot) => Of(innermost, slot.Owner)?._cells[slot.Index];

    /// <summary>
    /// One step along a slot's chain: the cell the innermost activation of its body gives <paramref name="slot"/> (null when
    /// the slot is not running), and in <paramref name="own"/> the store cell that activation owns for it — null when the cell
    /// stands for an object outside the call (a signal formal's actual, a slot passed on to an outer call), to follow.
    /// </summary>
    internal static Variable? Step(Activation? innermost, ObjectSlots.Slot slot, out Ir.StoreCell? own)
    {
        own = null;
        if (Of(innermost, slot.Owner) is not { } a) return null;
        own = a._values[slot.Index];
        return a._cells[slot.Index];
    }

    /// <summary>
    /// The part of a signal that an assignment to <paramref name="slot"/> drives now: the actual of the signal formal it
    /// is (or stands for, through the formals of outer calls), when that actual is a part of a signal; null otherwise.
    /// </summary>
    internal static AssignmentTarget? PartActualOf(Activation? innermost, Variable slot)
    {
        for (var s = ObjectSlots.Of(slot); s is { Owner: SubprogramBody } && Of(innermost, s.Owner) is { } a; s = ObjectSlots.Of(a._cells[s.Index]))
            if (a._partActuals is { } parts && (uint)s.Index < (uint)parts.Length && parts[s.Index] is { } part) return part;
        return null;
    }

    /// <summary>
    /// The actual that <paramref name="slot"/> reads now when it is a signal formal bound to a part of a signal (or stands
    /// for one, through the formals of outer calls): the expression its copy is refreshed from; null otherwise. A wait on
    /// such a formal waits on the signals that expression reads, and resumes only when its value changed (v3.2.7 C5).
    /// </summary>
    internal static Ir.IrExpr? PartReadOf(Activation? innermost, Variable slot)
    {
        for (var s = ObjectSlots.Of(slot); s is { Owner: SubprogramBody } && Of(innermost, s.Owner) is { } a; s = ObjectSlots.Of(a._cells[s.Index]))
            foreach (var (formal, actual) in a._refreshed)
                if (formal == s.Index) return actual;
        return null;
    }

    // The innermost activation of body, from innermost outward (null outside any: its slots are not running).
    private static Activation? Of(Activation? innermost, object body)
    {
        for (var a = innermost; a is not null; a = a._outer)
            if (ReferenceEquals(a.Body, body)) return a;
        return null;
    }

    // A cell this call owns, packed with its type from the value it holds now.
    private static Ir.StoreCell Own(Variable cell) =>
        VhdlBoxing.NewCell(cell.Value, Interpreter.Vhdl.Lowering.VhdlTypes.KindOf(cell), cell.EnumLiterals);

    // Writes value to cell at (the cell's rule: its type's form, Variable.Transform).
    private void Set(int at, object value) => VhdlBoxing.Write(_values[at]!, _cells[at].Transform(value));

    /// <summary>The body this call runs.</summary>
    public SubprogramBody Body { get; }

    IReadOnlyList<Ir.Statements.IrStatement> Interpreter.Engine.Execution.IIrFrame.Statements => Body.Statements;

    string Interpreter.Engine.Execution.IIrFrame.Name => Body.Definition.Name;

    string? Interpreter.Engine.Execution.IIrFrame.SourceFile => Body.Definition.SourceFile;

    /// <summary>
    /// A call of <paramref name="body"/>: <paramref name="formalCells"/> holds the cell of each formal
    /// (made before the call starts); <paramref name="copyOut"/> the actual each <c>out</c>/<c>inout</c>
    /// variable formal is copied to when the call ends; <paramref name="refreshed"/> the <c>in</c>
    /// signal formals associated with a part of a signal, re-read each time the call resumes;
    /// <paramref name="actualObjects"/> marks the formal cells that are the actual object itself (a signal formal
    /// associated with a whole signal), whose value is the actual's — every other cell belongs to the call;
    /// <paramref name="partActuals"/> the part of a signal each <c>out</c>/<c>inout</c> signal formal drives when its
    /// actual is one (<c>p(q(3))</c>).
    /// </summary>
    internal Activation(SubprogramBody body, Variable[] formalCells,
        (int Formal, AssignmentTarget Target)[] copyOut, (int Formal, Ir.IrExpr Actual)[] refreshed,
        bool[]? actualObjects = null, AssignmentTarget?[]? partActuals = null)
    {
        _partActuals = partActuals;
        Body = body;
        _cells = new Variable[body.SlotArray.Length];
        int at = 0;
        foreach (var cell in formalCells) _cells[at++] = cell;
        foreach (var local in body.Definition.LocalVariables) _cells[at++] = SubprogramBody.Writable(local);
        foreach (var loop in body.Loops) _cells[at++] = new Variable(loop.Name, "0", loop.Type);
        _values = new Ir.StoreCell?[_cells.Length];
        for (int i = 0; i < _cells.Length; i++)
        {
            // A local whose range each call gives gets its cell in Enter, at this call's width (past the formals, ShapedPerCall marks only those).
            if (i >= body.Formals.Count && body.ShapedPerCall[i]) continue;
            if (actualObjects is null || i >= actualObjects.Length || !actualObjects[i]) _values[i] = Own(_cells[i]);
        }
        _copyOut = copyOut;
        _refreshed = refreshed;
    }

    /// <summary>A fresh cell for formal <paramref name="index"/> of <paramref name="body"/> holding <paramref name="value"/> (copy-in).</summary>
    internal static Variable CopyIn(SubprogramBody body, int index, object? value, Variable? shaped = null)
    {
        // A formal whose range each call gives takes it from the formal shaped by this call's actual (v3.2.5 D7).
        var cell = SubprogramBody.Writable(shaped ?? body.Formals[index]);
        if (value is not null) cell.Value = value;
        return cell;
    }

    /// <summary>
    /// Starts the call: it becomes the innermost activation of <paramref name="ctx"/> (the slots find its cells), and
    /// each local whose range is written with the parameters takes its range now (LRM 14.4.2: elaborated at each call).
    /// </summary>
    public void Enter(Ir.Values.EvalContext ctx)
    {
        _outer = ctx.Activation;
        ctx.Activation = this;
        // In declaration order (LRM 14.4.2): a local's range may read a constant declared before it
        // (`constant left_index : integer := arg'high;` then `variable r : ufixed(left_index downto …)`).
        int range = 0, initial = 0;
        while (range < Body.LocalRanges.Length || initial < Body.LocalInitials.Length)
        {
            bool rangeNext = initial >= Body.LocalInitials.Length
                || range < Body.LocalRanges.Length && Body.LocalRanges[range].Local <= Body.LocalInitials[initial].Local;
            if (rangeNext)
            {
                var (local, left, right, downto, ascending) = Body.LocalRanges[range];
                int at = Body.Formals.Count + local;
                Elaborate(_cells[at], Bound(ctx, left), Bound(ctx, right), ascending is null ? downto : !ascending.Holds(ctx), ctx.Design.Packages.NumericIsBit);
                _values[at] = Own(_cells[at]);   // its value at this call's width
                range++;
            }
            else
            {
                var (local, value) = Body.LocalInitials[initial++];
                int at = Body.Formals.Count + local;
                // Compiled with the local's shape at this call (an aggregate takes it from the cell).
                Set(at, value.Evaluate(ctx));
            }
        }
    }

    private int Bound(Ir.Values.EvalContext ctx, Ir.IrExpr bound) =>
        HdlLiteral.TryInteger(bound.Evaluate(ctx), out long n) && n is >= int.MinValue and <= int.MaxValue ? (int)n
        : throw new SimulationRuntimeException($"the range of a local of \"{Body.Definition.Name}\" is not an integer: '{bound.Text}' is '{bound.Evaluate(ctx)}'");

    // A local given its range at the call: its width, and its declared value (each element's 'left).
    private static void Elaborate(Variable cell, int left, int right, bool downto, bool numericIsBit)
    {
        int count = Math.Max(0, downto ? left - right + 1 : right - left + 1);
        int unit = Math.Max(cell.ElementSize, 1);
        cell.SetDeclaredRange(left, right, downto);
        if (cell.ElementSize > 1) cell.ArrayLength = count;
        string value = FieldCodec.ElementSlot(cell) is { } slot ? string.Concat(Enumerable.Repeat(FieldCodec.DefaultBits(slot, numericIsBit), count))
            : new string(FieldCodec.LogicLeft(cell, numericIsBit), count * unit);
        // The value first: the size setter shrinks an object whose value is still the one-character "U" to 1.
        cell.Value = value;
        cell.Size = count * unit;
    }

    /// <summary>Resumes the call after a <c>wait</c>: it is the innermost activation of <paramref name="ctx"/> again.</summary>
    public void Reinstate(Ir.Values.EvalContext ctx)
    {
        // The parts of signals first, read in the caller's scope (outer calls are already reinstated).
        foreach (var (formal, actual) in _refreshed) Set(formal, actual.Evaluate(ctx));
        ctx.Activation = this;
    }

    /// <summary>
    /// Ends the call: the activation innermost when it started is innermost again, then each
    /// <c>out</c>/<c>inout</c> variable formal is copied to its actual (resolved in the caller).
    /// </summary>
    public void Leave(Ir.Values.EvalContext ctx, int line)
    {
        Unbind(ctx);
        foreach (var (formal, target) in _copyOut)
            target.Assign(ctx, _values[formal]!.Packed, line);
    }

    /// <summary>
    /// The call ends because of an error: the caller's activation is innermost again,
    /// with no copy-out (the error ends the statement that made the call).
    /// </summary>
    public void Unbind(Ir.Values.EvalContext ctx)
    {
        ctx.Activation = _outer;
    }
}
