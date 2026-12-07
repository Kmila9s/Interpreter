using Interpreter.Models;

namespace Interpreter.Services;

/// <summary>
/// The event sink of one run (<see cref="SimulationContext"/>, v3.2.7 C2) for what a design prints while it runs: <c>report</c> statements,
/// assertions that fail, the warnings of the IEEE functions and <c>writeline</c> text. Each is a
/// <see cref="RunMessage"/> with its line, instant and severity (v3.2.4 J); the
/// <see cref="SimulationRunner"/> listening for the run writes it as GHDL does.
/// </summary>
public sealed class ReportBus
{
    /// <summary>The sink of the current run.</summary>
    public static ReportBus Instance => SimulationContext.Current.Reports;

    /// <summary>Fired each time the design prints something.</summary>
    public event Action<RunMessage>? OnReport;

    /// <summary>Publishes <paramref name="message"/> to every subscriber.</summary>
    public void Emit(RunMessage message) => OnReport?.Invoke(message);

    /// <summary>
    /// Publishes <paramref name="text"/> with <paramref name="severity"/> (null: plain text) at
    /// <paramref name="line"/>, stamped with the current simulated instant.
    /// </summary>
    public void Emit(string text, string? severity, int line = 0, string? file = null) =>
        Emit(new RunMessage(text, severity, (ulong)Math.Max(0, SignalAttributeHandler.Instance.NowFs), line, 0, file));
}
