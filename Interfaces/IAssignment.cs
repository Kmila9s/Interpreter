using Interpreter.Services;

namespace Interpreter.Interfaces;

/// <summary>
/// A signal or variable assignment in its compiled form — plain, conditional
/// (<c>when … else</c>) or selected (<c>with … select</c>): the IR runs all three as one
/// statement kind (v3.2.3).
/// </summary>
public interface IAssignment
{
    /// <summary>
    /// Evaluates and writes the value: a signal through <paramref name="scheduler"/>'s
    /// drivers (with its waveform and delay mechanism), a variable at once. Without a
    /// scheduler (a function body) every write is immediate.
    /// </summary>
    void Assign(SignalScheduler? scheduler);

    /// <summary>1-based source line of the statement (0 when unknown).</summary>
    int SourceLine { get; }
}
