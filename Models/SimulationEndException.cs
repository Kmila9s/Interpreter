namespace Interpreter.Models;

/// <summary>
/// The design asked the simulation to end (<c>std.env.stop</c>/<c>finish</c>, or a
/// <c>severity failure</c> assertion/report). Raised by the statement, caught by the
/// engine (<see cref="Interpreter.Services.DeltaCycleEngine.EndRequest"/>): the run
/// ends at the current time, without applying the updates of the current delta, as GHDL does.
/// </summary>
/// <param name="failed">True for a <c>severity failure</c> (the run fails with <paramref name="message"/>).</param>
/// <param name="message">Why the simulation ended.</param>
public sealed class SimulationEndException(bool failed, string message) : Exception(message)
{
    /// <summary>True when the run ends as a failure.</summary>
    public bool Failed { get; } = failed;
}
