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
    /// <summary>
    /// Calls nested now in this flow of execution (functions, and procedures run from a function
    /// or a process with a sensitivity list): per run, not shared by simulations side by side.
    /// </summary>
    private static readonly AsyncLocal<int> s_depth = new();

    /// <summary>Nesting limit of calls (a runaway recursion is an error, not a crash).</summary>
    internal const int MaxDepth = 1000;

    private readonly Variable[] _slots;
    private readonly Variable[] _cells;
    private readonly (int Formal, AssignmentTarget Target)[] _copyOut;
    private readonly (int Formal, Ir.IrExpr Actual)[] _refreshed;
    private readonly Variable?[] _previous;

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
        _previous = new Variable?[_slots.Length];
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
        for (int i = 0; i < _slots.Length; i++) _slots[i].BindCell(_previous[i]);
        foreach (var (formal, target) in _copyOut)
            target.Assign(null, _cells[formal].Value, line, immediate: true);
    }

    /// <summary>
    /// Runs the asynchronous <paramref name="body"/> inside this call (a procedure scheduled by
    /// the engine in a process with a sensitivity list); a <c>return</c> ends it.
    /// </summary>
    internal async Task RunAsync(Func<Task> body, int line)
    {
        EnterNested(line);
        try { await body(); }
        catch (ReturnException) { /* `return;` ends the procedure */ }
        finally { LeaveNested(line); }
    }

    private void EnterNested(int line)
    {
        if (++s_depth.Value > MaxDepth)
        {
            s_depth.Value--;
            throw new SimulationRuntimeException($"subprogram calls nested deeper than {MaxDepth} (\"{Body.Definition.Name}\")", line);
        }
        Enter();
    }

    private void LeaveNested(int line)
    {
        Leave(line);
        s_depth.Value--;
    }

    /// <summary>
    /// Runs <paramref name="body"/> inside this call (entered, then left even when it throws),
    /// counting the synchronous nesting depth.
    /// </summary>
    internal T Run<T>(Func<T> body, int line)
    {
        EnterNested(line);
        try { return body(); }
        finally { LeaveNested(line); }
    }
}
