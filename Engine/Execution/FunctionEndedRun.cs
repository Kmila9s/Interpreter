using Interpreter.Engine.Models;


namespace Interpreter.Engine.Execution;

/// <summary>
/// A function called while an expression was being evaluated ended the simulation (a
/// <c>severity failure</c> or <c>std.env.stop</c> in its body). An expression has no way to
/// hand a <see cref="Flow"/> up, so <see cref="Executor.RunFunction"/> raises this and the
/// executor running the statement that evaluated the expression turns it into
/// <see cref="FlowKind.End"/> (v3.2.4): the statement stops at the call, as it did before.
/// Only the executor raises and catches it.
/// </summary>
internal sealed class FunctionEndedRun(SimulationEnd end) : Exception(end.Message)
{
    /// <summary>The end the function's body asked for.</summary>
    public SimulationEnd End { get; } = end;
}
