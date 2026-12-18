using Interpreter.Engine.Models;
using Interpreter.Ir.Statements;
using Interpreter.Vhdl.Models;

namespace Interpreter.Engine.Execution;

/// <summary>How a run of the executor ended.</summary>
internal enum RunOutcome
{
    /// <summary>The frames ran to the end (a process body, or a function that returned).</summary>
    Completed,
    /// <summary>A <c>wait</c> suspended it (<see cref="Executor.SuspendedOn"/>); its frames stay for the resume.</summary>
    Suspended,
    /// <summary>A statement ended the simulation (<see cref="Executor.Ended"/>); its frames were unwound.</summary>
    Ended,
}

/// <summary>
/// The one executor of IR statements (v3.2.3): processes with a sensitivity list, the
/// equivalent processes of concurrent statements, processes that wait and subprogram bodies
/// all run here. It walks an explicit stack of frames — a body, the chosen branch of an
/// <c>if</c>/<c>case</c>, a loop, a call — so a process suspends and resumes anywhere, and
/// <c>exit</c>/<c>next</c>/<c>return</c> are values (<see cref="Flow"/>) that unwind the stack.
/// Synchronous: the engine only pauses between processes.
/// </summary>
internal sealed class Executor
{
    // Its frames: where it is, kept while a process waits.
    private readonly Stack<Frame> _frames = new();
    private readonly Action<int>? _conditionTaken;

    // The outermost call on the stack into a subprogram body of another file (a package
    // body read from its own file), or null: while it runs, the lines this run reports
    // (branches taken, transactions) are its line — the parsed text's — not the body's.
    private CallFrame? _callSite;

    // The process this executor runs (`process "stim"`), named in Kmila's own failures; null in a function body.
    private readonly string? _owner;

    /// <summary>Creates an executor with an empty frame stack.</summary>
    /// <param name="context">The run it executes in (its values, rules and call chain).</param>
    /// <param name="scheduler">Where signal assignments go; null in a function body (every write immediate).</param>
    /// <param name="conditionTaken">Told the source line of each <c>if</c>/<c>case</c> branch taken (breakpoints).</param>
    /// <param name="owner">The process it runs, as the user knows it; null in a function body.</param>
    public Executor(Ir.Values.EvalContext context, SignalScheduler? scheduler, Action<int>? conditionTaken, string? owner = null)
    {
        Context = context;
        Scheduler = scheduler;
        _conditionTaken = conditionTaken;
        _owner = owner;
    }

    /// <summary>The run this executor executes in: what its statements evaluate with.</summary>
    public Ir.Values.EvalContext Context { get; }

    /// <summary>Where signal assignments go; null in a function body.</summary>
    public SignalScheduler? Scheduler { get; }

    /// <summary>True when no frame is left: a process body ended (or never started).</summary>
    public bool IsIdle => _frames.Count == 0;

    /// <summary>
    /// The timeout of the <c>wait</c> the last <see cref="Run"/> suspended on, in fs (0 when it
    /// has none): evaluated when the <c>wait</c> runs (LRM 10.2), inside the run, so a function
    /// in it that ends the simulation ends the run like any other statement.
    /// </summary>
    public long SuspendedDelayFs { get; private set; }

    /// <summary>The end of the simulation a statement asked for (the last run's outcome was <see cref="RunOutcome.Ended"/>).</summary>
    public SimulationEnd? Ended { get; private set; }

    /// <summary>The <c>wait</c> the last <see cref="Run"/> suspended on.</summary>
    public Interpreter.Ir.Statements.IrWait? SuspendedOn { get; private set; }

    /// <summary>
    /// The signals the <c>wait</c> the last <see cref="Run"/> suspended on waits for, resolved where it suspended (with
    /// the calls it is in present: a signal formal is its actual's signal, v3.2.7 C5).
    /// </summary>
    internal Interpreter.Ir.Statements.WaitKeys SuspendedKeys { get; private set; }

    /// <summary>The result of the function the last run returned from.</summary>
    private object? _returned;

    /// <summary>Starts <paramref name="body"/> (a process body) on an empty stack.</summary>
    public void Start(IReadOnlyList<IrStatement> body) => _frames.Push(new BlockFrame { Body = body });

    /// <summary>Runs <paramref name="body"/> next, when it has statements (a taken branch).</summary>
    public void PushBlock(IReadOnlyList<IrStatement> body)
    {
        if (body.Count > 0) _frames.Push(new BlockFrame { Body = body });
    }

    /// <summary>Runs <paramref name="frame"/> next (a loop).</summary>
    public void Push(Frame frame) => _frames.Push(frame);

    /// <summary>Enters <paramref name="activation"/> and runs its body next (a procedure call).</summary>
    public void PushCall(Activation activation, int line)
    {
        if (Context.Depth >= Activation.MaxDepth)
            throw new SimulationRuntimeException(
                $"subprogram calls nested deeper than {Activation.MaxDepth} (\"{activation.Body.Definition.Name}\")", line);
        Context.Depth++;
        activation.Enter(Context);
        var call = new CallFrame { Body = activation.Body.Statements, Activation = activation, Line = line };
        _frames.Push(call);
        if (_callSite is null && activation.Body.Definition.SourceFile is not null) SetCallSite(call);
    }

    /// <summary>
    /// A branch of an <c>if</c>/<c>case</c> at <paramref name="line"/> was taken. Inside a body
    /// of another file the line of the call to it is reported instead (breakpoints and the
    /// active line are lines of the parsed text).
    /// </summary>
    public void ConditionTaken(int line) => _conditionTaken?.Invoke(_callSite?.Line ?? line);

    /// <summary>Makes <paramref name="call"/> (or none) the call whose line this run reports, for the scheduler too.</summary>
    private void SetCallSite(CallFrame? call)
    {
        _callSite = call;
        if (Scheduler is not null) Scheduler.CallSiteLine = call?.Line;
    }

    /// <summary>
    /// Points every suspended call on the stack at its activation's cells again, outermost
    /// first: another process may have run the same subprograms while this one waited.
    /// </summary>
    public void Reinstate()
    {
        bool anyCall = false;
        foreach (var frame in _frames) anyCall |= frame is CallFrame;
        if (!anyCall) return;
        var frames = _frames.ToArray(); // top first
        for (int i = frames.Length - 1; i >= 0; i--)
            if (frames[i] is CallFrame call) call.Activation.Reinstate(Context);
    }

    /// <summary>
    /// Runs a process from where it is — the top of its stack — until a <c>wait</c> suspends
    /// it or its body ends. On a resume the suspended calls take their cells back first.
    /// </summary>
    public RunOutcome Run()
    {
        int saved = Context.Depth;
        var current = Context.Activation;   // the activations this run enters are this process's; the caller's come back after
        foreach (var frame in _frames)
        {
            if (frame is CallFrame) Context.Depth++;
            else if (frame is LoopFrame loop) loop.Spins = 0; // it suspended: not a runaway
        }
        if (Context.Depth > saved) Reinstate();
        if (Scheduler is not null) Scheduler.CallSiteLine = _callSite?.Line; // a resume inside such a call
        try { return Loop(); }
        catch (FunctionEndedRun e) { Unwind(); Ended = e.End; return RunOutcome.Ended; }
        catch { Unwind(); throw; }
        finally
        {
            Context.Depth = saved;
            Context.Activation = current;
            if (Scheduler is not null) Scheduler.CallSiteLine = null; // the next process reports its own lines
        }
    }

    /// <summary>
    /// Whether the condition of <paramref name="wait"/> (the one this process is blocked on)
    /// holds now, with the suspended calls' cells in place. A function in it that ends the
    /// simulation leaves <see cref="Ended"/> set and answers false.
    /// </summary>
    public bool ConditionHolds(Interpreter.Ir.Statements.IrWait wait) => InWait(wait, static (x, w) => w.Holds(x.Context), false);

    /// <summary>The current values of the signal <paramref name="parts"/> a wait or a sensitivity list names (C5/C6).</summary>
    public Ir.IrValue[] PartValues(IReadOnlyList<Ir.IrExpr> parts) => InWait(parts, static (x, ps) =>
    {
        var values = new Ir.IrValue[ps.Count];
        for (int i = 0; i < values.Length; i++) values[i] = ps[i].EvaluateArgument(x.Context, out _);
        return values;
    }, []);

    /// <summary>
    /// True when one of <paramref name="parts"/> differs from <paramref name="values"/> (an event on it,
    /// LRM 10.2); <paramref name="values"/> then takes the new values, so the next event is against them.
    /// </summary>
    public bool PartsChanged(IReadOnlyList<Ir.IrExpr> parts, Ir.IrValue[] values) => InWait((parts, values), static (x, s) =>
    {
        var (parts, values) = s;
        bool changed = false;
        for (int i = 0; i < values.Length; i++)
        {
            var now = parts[i].EvaluateArgument(x.Context, out _);
            if (now == values[i]) continue;
            values[i] = now;
            changed = true;
        }
        return changed;
    }, false);

    /// <summary>
    /// Reads <paramref name="read"/> of <paramref name="state"/> where the process waits (<paramref name="ended"/> when a
    /// function in it ended the run). The reader is static and takes its state: a wait is read at every event (v3.2.7 S5).
    /// </summary>
    private T InWait<TState, T>(TState state, Func<Executor, TState, T> read, T ended)
    {
        var current = Context.Activation;
        try
        {
            Reinstate(); // a wait inside a procedure reads its formals: its calls' cells first
            return read(this, state);
        }
        catch (FunctionEndedRun e) { Ended = e.End; return ended; }
        catch (SimulationRuntimeException e) when (!e.Located) { throw Locate(e); } // the wait may be in a body of another file
        catch (Exception e) when (IsKmilaFailure(e)) { throw Internal(e); }
        finally { Context.Activation = current; }
    }

    /// <summary>
    /// Runs a function call in <paramref name="activation"/> to its <c>return</c>, on its own
    /// stack, and returns the value (null when the body ends without one). A <c>wait</c> in it
    /// (or in a procedure it calls) is an error, as in VHDL.
    /// </summary>
    public static object? RunFunction(Ir.Values.EvalContext ctx, Activation activation, int line)
    {
        var x = new Executor(ctx, scheduler: null, conditionTaken: null);
        int saved = ctx.Depth;
        var current = ctx.Activation;
        try
        {
            x.PushCall(activation, line);
            var outcome = x.Loop();
            if (outcome == RunOutcome.Ended) throw new FunctionEndedRun(x.Ended!);
            if (outcome == RunOutcome.Suspended)
                throw new InvalidOperationException(
                    $"internal: function \"{activation.Body.Definition.Name}\" suspended at the wait at line {x.SuspendedOn!.SourceLine}; " +
                    "analysis (VhdlWaitRules, R2) rejects a function that reaches a wait, so this one was missed");
            return x._returned;
        }
        catch { x.Unwind(); throw; }
        finally { ctx.Depth = saved; ctx.Activation = current; }
    }

    /// <summary>
    /// Runs the frames (<see cref="Steps"/>). A run-time error leaves located where it
    /// happened, while the stack still shows where that was (<see cref="Locate"/>).
    /// </summary>
    private RunOutcome Loop()
    {
        try { return Steps(); }
        catch (SimulationRuntimeException e) when (!e.Located) { throw Locate(e); }
        catch (Exception e) when (IsKmilaFailure(e)) { throw Internal(e); }
    }

    /// <summary>
    /// True for a failure of Kmila itself while a statement ran (not an error of the design, the end of the
    /// run or a cancellation): it must say where (G145, rule 25). One an inner executor located (a function's)
    /// is one too: it learns this executor's process.
    /// </summary>
    private static bool IsKmilaFailure(Exception e) => e is not (SimulationRuntimeException or Parser.Models.ParserException
        or DeltaLimitExceededException or FunctionEndedRun or OperationCanceledException);

    /// <summary>
    /// <paramref name="failure"/> located at the statement that was running when it was thrown (the stack is
    /// still intact: the top frame's last one), in the file of the subprogram body it ran in and in this
    /// executor's process; an inner executor's located failure (a function's) only learns the process.
    /// </summary>
    private InternalRunException Internal(Exception failure)
    {
        if (failure is InternalRunException located) return located.In(_owner);
        int line = 0;
        string text = "(no statement)";
        string? file = null;
        if (_frames.Count > 0)
        {
            var top = _frames.Peek();
            if (top.Pc > 0 && top.Pc <= top.Body.Count) { line = top.Body[top.Pc - 1].SourceLine; text = top.Body[top.Pc - 1].Text; }
            foreach (var frame in _frames) // top first: the innermost call holds the failing statement
                if (frame is CallFrame call) { file = call.Activation.Body.Definition.SourceFile; break; }
        }
        return new InternalRunException(failure, line, text, file, _owner);
    }

    /// <summary>
    /// <paramref name="error"/> located by the stack at the moment it was thrown (still intact):
    /// without a line it takes the line of the statement that was running (the top frame's last
    /// one), and a line of a subprogram body of another file is moved to that file. Located
    /// once: the executor of a procedure that called the failing function leaves it as it is.
    /// Returns the moved copy to throw (the original is its inner exception); when nothing
    /// moved, throws the same exception here, with its own stack trace.
    /// </summary>
    private SimulationRuntimeException Locate(SimulationRuntimeException error)
    {
        var located = error;
        if (_frames.Count > 0)
        {
            var top = _frames.Peek();
            if (top.Pc > 0 && top.Pc <= top.Body.Count) located = located.At(top.Body[top.Pc - 1].SourceLine);
            CallFrame? call = null;
            foreach (var frame in _frames) // top first: the innermost call holds the failing statement
                if (frame is CallFrame c) { call = c; break; }
            located = located.LocatedIn(call?.Activation.Body.Definition.SourceFile);
        }
        if (ReferenceEquals(located, error)) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return located;
    }

    private RunOutcome Steps()
    {
        _returned = null;
        while (_frames.Count > 0)
        {
            var frame = _frames.Peek();
            if (frame.Pc >= frame.Body.Count)
            {
                if (!frame.Again(Context)) Pop();
                continue;
            }
            var flow = frame.Body[frame.Pc++].Execute(this);
            switch (flow.Kind)
            {
                case FlowKind.Suspend:
                    SuspendedOn = flow.Wait!;
                    SuspendedDelayFs = flow.Wait.CurrentDelayFs(Context);
                    SuspendedKeys = flow.Wait.OnEvents ? flow.Wait.Resolve(Context) : default;
                    return RunOutcome.Suspended;
                case FlowKind.End:
                    Ended = (SimulationEnd)flow.Value!;
                    Unwind();
                    return RunOutcome.Ended;
                case FlowKind.Exit:
                    Targeted(flow.Label);
                    _frames.Pop(); // the loop itself
                    break;
                case FlowKind.NextIteration:
                    var loop = Targeted(flow.Label);
                    loop.Pc = loop.Body.Count; // its end: the next iteration
                    break;
                case FlowKind.Return:
                    if (ReturnFromCall()) { _returned = flow.Value; return RunOutcome.Completed; }
                    break;
            }
        }
        return RunOutcome.Completed;
    }

    /// <summary>Pops the frames above the loop <paramref name="label"/> names (the innermost one when null) and returns it.</summary>
    private LoopFrame Targeted(string? label)
    {
        while (_frames.Count > 0 && _frames.Peek() is not CallFrame)
        {
            if (_frames.Peek() is LoopFrame loop && (string.IsNullOrEmpty(label) || string.Equals(label, loop.Loop.Label, StringComparison.OrdinalIgnoreCase)))
                return loop;
            _frames.Pop();
        }
        throw new InvalidOperationException($"exit/next outside its loop \"{label}\""); // the parser checks the enclosing loop
    }

    /// <summary>Ends the innermost call (popping what is above it); true when it was the run's first frame (a function's result).</summary>
    private bool ReturnFromCall()
    {
        while (_frames.Count > 0)
            if (Pop() is CallFrame) return _frames.Count == 0;
        return true;
    }

    private Frame Pop()
    {
        var frame = _frames.Pop();
        if (frame is CallFrame call)
        {
            Context.Depth--;
            if (ReferenceEquals(call, _callSite)) SetCallSite(null);
            call.Activation.Leave(Context, call.Line); // back to the caller's cells, copy-out
        }
        return frame;
    }

    /// <summary>An error left the run: every call on the stack goes back to its caller's cells.</summary>
    private void Unwind()
    {
        while (_frames.Count > 0)
            if (_frames.Pop() is CallFrame call)
                call.Activation.Unbind(Context);
        SetCallSite(null);
    }
}
