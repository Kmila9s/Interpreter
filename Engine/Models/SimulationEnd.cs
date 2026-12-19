namespace Interpreter.Engine.Models;

/// <summary>
/// The design asked the simulation to end (<c>std.env.stop</c>/<c>finish</c>, or a
/// <c>severity failure</c> assertion/report) — a value the statement returns and the executor
/// carries as <see cref="Interpreter.Engine.Execution.Flow"/> (v3.2.4), not an exception. The run ends at
/// the current time without applying the updates of the current delta, as GHDL does.
/// </summary>
/// <param name="Failed">True for a <c>severity failure</c>: the run fails with <paramref name="Message"/>.</param>
/// <param name="Message">Why the simulation ended (the rendered report, or «simulation stopped/finished»).</param>
/// <param name="Line">1-based source line of the statement that ended it (0 when unknown).</param>
/// <param name="Label">GHDL's label of a failure: <c>report failure</c> or <c>assertion failure</c>.</param>
public sealed record SimulationEnd(bool Failed, string Message, int Line = 0, string Label = "failure")
{
    /// <summary>The instant (fs) the run ended at, stamped by the engine.</summary>
    public ulong AtFs { get; init; }

    /// <summary><c>std.env.stop</c> or <c>std.env.finish</c>.</summary>
    public static SimulationEnd Stop(string procedure) =>
        new(false, procedure == "stop" ? "simulation stopped" : "simulation finished");

    /// <summary>A <c>severity failure</c> with its message.</summary>
    public static SimulationEnd Failure(string message, int line, string label) => new(true, message, line, label);

    /// <summary>
    /// The run's error when it failed — what, when and where, written as GHDL does with
    /// <see cref="RunMessage.Format"/> (<c>file:line:@4ns:(assertion failure): message</c>) — or
    /// null when it ended normally.
    /// </summary>
    public RunMessage? FailureMessage => Failed ? new RunMessage(Message, Label, AtFs, Line) : null;
}
