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
    private readonly IValueCell?[] _previous;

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
        _previous = new IValueCell?[_slots.Length];
        int at = 0;
        foreach (var cell in formalCells) _cells[at++] = cell;
        foreach (var local in body.Definition.LocalVariables) _cells[at++] = SubprogramBody.Writable(local);
        foreach (var loop in body.Loops) _cells[at++] = new Variable(loop.Name, "0", loop.Type);
        _copyOut = copyOut;
        _refreshed = refreshed;
    }

    /// <summary>A fresh cell for formal <paramref name="index"/> of <paramref name="body"/> holding <paramref name="value"/> (copy-in).</summary>
    internal static Variable CopyIn(SubprogramBody body, int index, object? value)
    {
        var cell = SubprogramBody.Writable(body.Formals[index]);
        if (value is not null) cell.Value = value;
        return cell;
    }

    /// <summary>Starts the call: the slots forward to this call's cells.</summary>
    public void Enter()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            _previous[i] = _slots[i].BoundCell;
            _slots[i].BindCell(_cells[i]);
        }
    }

    /// <summary>Resumes the call after a <c>wait</c>: the slots forward to its cells again.</summary>
    public void Reinstate()
    {
        // The parts of signals first, read in the caller's scope (outer calls are already reinstated).
        foreach (var (formal, actual) in _refreshed) _cells[formal].Value = actual.Evaluate();
        for (int i = 0; i < _slots.Length; i++) _slots[i].BindCell(_cells[i]);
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
        for (int i = 0; i < _slots.Length; i++) _slots[i].BindCell(_previous[i]);
    }
}
