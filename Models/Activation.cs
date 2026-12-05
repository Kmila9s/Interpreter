using Parser.Models;

namespace Interpreter.Models;

/// <summary>
/// One call of a subprogram (v3.2.2): a cell per slot of its <see cref="SubprogramBody"/> —
/// a copy of the actual's value for a variable or constant formal (LRM copy-in), the actual
/// signal itself for a signal formal, each local re-initialised from its declaration, each
/// <c>for</c> parameter — and the copy-out of <c>out</c>/<c>inout</c> variable formals to their
/// actuals when it ends. Entering points the slots at its cells; leaving points them back at
/// the cells they had (the caller's, in a recursion), so every level has its own values.
/// </summary>
public sealed class Activation
{
    /// <summary>Nesting limit of calls (a runaway recursion is an error, not a crash).</summary>
    internal const int MaxDepth = 1000;

    private readonly Variable[] _slots;
    private readonly Variable[] _cells;
    private readonly (int Formal, AssignmentTarget Target)[] _copyOut;
    private readonly (int Formal, Ir.IrExpr Actual)[] _refreshed;
    // The activation that was current when this one entered (its caller's, or an outer call of the same body).
    private Activation? _outer;

    // The activation whose cells this thread's slots resolve to now (v3.2.5 D7: replaces binding every slot).
    [ThreadStatic] private static Activation? t_current;

    /// <summary>The activation current on this thread (the executor saves and restores it around a run).</summary>
    internal static Activation? Current { get => t_current; set => t_current = value; }

    static Activation() => Variable.SlotResolver = Resolve;

    // A slot's cell: in the innermost activation of its body, from the current one outward.
    private static IValueCell? Resolve(Variable slot)
    {
        for (var a = t_current; a is not null; a = a._outer)
            if (ReferenceEquals(a.Body, slot.SlotOwner)) return a._cells[slot.SlotIndex];
        return null;
    }

    /// <summary>The body this call runs.</summary>
    public SubprogramBody Body { get; }

    /// <summary>
    /// A call of <paramref name="body"/>: <paramref name="formalCells"/> holds the cell of each formal
    /// (made before the call starts); <paramref name="copyOut"/> the actual each <c>out</c>/<c>inout</c>
    /// variable formal is copied to when the call ends; <paramref name="refreshed"/> the <c>in</c>
    /// signal formals associated with a part of a signal, re-read each time the call resumes.
    /// </summary>
    internal Activation(SubprogramBody body, Variable[] formalCells,
        (int Formal, AssignmentTarget Target)[] copyOut, (int Formal, Ir.IrExpr Actual)[] refreshed)
    {
        Body = body;
        _slots = body.SlotArray;
        _cells = new Variable[_slots.Length];
        int at = 0;
        foreach (var cell in formalCells) _cells[at++] = cell;
        foreach (var local in body.Definition.LocalVariables) _cells[at++] = SubprogramBody.Writable(local);
        foreach (var loop in body.Loops) _cells[at++] = new Variable(loop.Name, "0", loop.Type);
        _copyOut = copyOut;
        _refreshed = refreshed;
    }

    /// <summary>A fresh cell for formal <paramref name="index"/> of <paramref name="body"/> holding <paramref name="value"/> (copy-in).</summary>
    internal static Variable CopyIn(SubprogramBody body, int index, object? value, Variable? shaped = null)
    {
        // A formal whose range each call gives takes it from the formal shaped by this call's actual (v3.2.5 D7).
        var cell = SubprogramBody.Writable(shaped is not null && body.Formals[index].FormalRangePerCall ? shaped : body.Formals[index]);
        if (value is not null) cell.Value = value;
        return cell;
    }

    /// <summary>
    /// Starts the call: the slots forward to this call's cells, and each local whose range is
    /// written with the parameters takes its range now (LRM 14.4.2: elaborated at each call).
    /// </summary>
    public void Enter()
    {
        _outer = t_current;
        t_current = this;
        // The formals whose range each call gives: their slots take their cells' (the actual's) while the call runs.
        _formalShapes ??= new (int?, int?, bool, int, int)[Body.PerCallFormals.Length];
        for (int k = 0; k < Body.PerCallFormals.Length; k++)
        {
            int f = Body.PerCallFormals[k];
            _formalShapes[k] = Shape(_slots[f]);
            Apply(_slots[f], Shape(_cells[f]));
        }
        _shapes ??= new (int?, int?, bool, int, int)[Body.LocalRanges.Length];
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
                Elaborate(_cells[at], Bound(left), Bound(right), ascending is null ? downto : !Truth.Of(ascending.Evaluate()));
                _slotShapes[range] = Shape(_slots[at]);
                Apply(_slots[at], Shape(_cells[at]));
                range++;
            }
            else
            {
                var (local, value) = Body.LocalInitials[initial++];
                var cell = _cells[Body.Formals.Count + local];
                // `(others => '0')` of a local sized at this call: filled to its width now.
                cell.Value = HdlLiteral.ExpandOthers(value.Evaluate(), cell.Size);
            }
        }
    }

    // The range a local has in this call (also its slot's while the call runs, since the body's
    // reads index the slot), and the slot's range before the call, given back when it ends.
    private (int? Left, int? Right, bool Downto, int Size, int Length)[]? _shapes;
    // The same for the formals whose range each call gives (v3.2.5 D7).
    private (int? Left, int? Right, bool Downto, int Size, int Length)[]? _formalShapes;
    private (int? Left, int? Right, bool Downto, int Size, int Length)[] _slotShapes => _shapes!;

    private static (int?, int?, bool, int, int) Shape(Variable v) =>
        (v.LeftBound, v.RightBound, v.IsDownto, v.Size, v.ArrayLength);

    private static void Apply(Variable v, (int? Left, int? Right, bool Downto, int Size, int Length) shape)
    {
        if (shape is { Left: int left, Right: int right }) v.SetDeclaredRange(left, right, shape.Downto);
        else v.ClearDeclaredRange();
        v.Size = shape.Size;
        if (v.ElementSize > 1) v.ArrayLength = shape.Length;
    }

    private int Bound(Ir.IrExpr bound) =>
        HdlLiteral.TryInteger(bound.Evaluate(), out long n) && n is >= int.MinValue and <= int.MaxValue ? (int)n
        : throw new SimulationRuntimeException($"the range of a local of \"{Body.Definition.Name}\" is not an integer: '{bound.Text}' is '{bound.Evaluate()}'");

    // A local given its range at the call: its width, and its declared value (each element's 'left).
    private static void Elaborate(Variable cell, int left, int right, bool downto)
    {
        int count = Math.Max(0, downto ? left - right + 1 : right - left + 1);
        int unit = Math.Max(cell.ElementSize, 1);
        cell.SetDeclaredRange(left, right, downto);
        if (cell.ElementSize > 1) cell.ArrayLength = count;
        string value = FieldCodec.ElementSlot(cell) is { } slot ? string.Concat(Enumerable.Repeat(FieldCodec.DefaultBits(slot), count))
            : new string(cell.TypeMark is "bit_vector" or "boolean_vector" ? '0' : 'U', count * unit);
        // The value first: the size setter shrinks an object whose value is still the one-character "U" to 1.
        cell.Value = value;
        cell.Size = count * unit;
    }

    /// <summary>Resumes the call after a <c>wait</c>: the slots forward to its cells again.</summary>
    public void Reinstate()
    {
        // The parts of signals first, read in the caller's scope (outer calls are already reinstated).
        foreach (var (formal, actual) in _refreshed) _cells[formal].Value = actual.Evaluate();
        t_current = this;
        foreach (int f in Body.PerCallFormals) Apply(_slots[f], Shape(_cells[f]));
        for (int i = 0; i < Body.LocalRanges.Length; i++)
        {
            int at = Body.Formals.Count + Body.LocalRanges[i].Local;
            Apply(_slots[at], Shape(_cells[at]));
        }
    }

    /// <summary>
    /// Ends the call: the slots forward to the cells they had when it started, then each
    /// <c>out</c>/<c>inout</c> variable formal is copied to its actual (resolved in the caller).
    /// </summary>
    public void Leave(int line)
    {
        Unbind();
        foreach (var (formal, target) in _copyOut)
            target.Assign(null, _cells[formal].Value, line, immediate: true);
    }

    /// <summary>
    /// The call ends because of an error: the slots point at the caller's cells again,
    /// with no copy-out (the error ends the statement that made the call).
    /// </summary>
    public void Unbind()
    {
        t_current = _outer;
        if (_shapes is not null)
            for (int i = 0; i < Body.LocalRanges.Length; i++)
                Apply(_slots[Body.Formals.Count + Body.LocalRanges[i].Local], _shapes[i]);
        if (_formalShapes is not null)
            for (int k = 0; k < Body.PerCallFormals.Length; k++)
                Apply(_slots[Body.PerCallFormals[k]], _formalShapes[k]);
    }
}
