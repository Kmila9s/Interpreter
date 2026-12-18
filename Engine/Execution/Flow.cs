
namespace Interpreter.Engine.Execution;

/// <summary>What a statement asks of the executor once it has run.</summary>
internal enum FlowKind : byte
{
    /// <summary>Go on with the next statement (frames it pushed run first).</summary>
    Next,
    /// <summary>Suspend the process on a <c>wait</c>.</summary>
    Suspend,
    /// <summary><c>exit</c>: leave the targeted loop.</summary>
    Exit,
    /// <summary><c>next</c>: start the next iteration of the targeted loop.</summary>
    NextIteration,
    /// <summary><c>return</c>: end the innermost subprogram call.</summary>
    Return,
    /// <summary>End the simulation (<c>std.env.stop</c>, <c>severity failure</c>): the value is the <see cref="Interpreter.Engine.Models.SimulationEnd"/>.</summary>
    End,
}

/// <summary>
/// The outcome of running one statement (v3.2.3): control flow is a value the executor
/// acts on, not an exception — <c>exit</c>, <c>next</c> and <c>return</c> unwind the frame
/// stack, so they work the same before and after a process resumes from a <c>wait</c>.
/// </summary>
internal readonly record struct Flow(FlowKind Kind, string? Label = null, object? Value = null, Interpreter.Ir.Statements.IrWait? Wait = null)
{
    /// <summary>Go on.</summary>
    public static readonly Flow Next = default;

    /// <summary>Suspend on <paramref name="wait"/>.</summary>
    public static Flow Suspend(Interpreter.Ir.Statements.IrWait wait) => new(FlowKind.Suspend, Wait: wait);

    /// <summary>Leave the loop <paramref name="label"/> names (the innermost one when null).</summary>
    public static Flow Exit(string? label) => new(FlowKind.Exit, label);

    /// <summary>Next iteration of the loop <paramref name="label"/> names (the innermost one when null).</summary>
    public static Flow NextIteration(string? label) => new(FlowKind.NextIteration, label);

    /// <summary>End the call, with a function's result.</summary>
    public static Flow Return(object? value) => new(FlowKind.Return, Value: value);

    /// <summary>End the simulation.</summary>
    public static Flow End(Interpreter.Engine.Models.SimulationEnd end) => new(FlowKind.End, Value: end);
}
