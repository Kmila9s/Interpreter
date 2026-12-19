using Parser.Models;

namespace Interpreter.Engine.Models;

/// <summary>
/// A run-time error of the simulated design (division by zero, an index outside
/// the declared range, …): the simulation stops with an error, as in GHDL. The
/// evaluator throws it without a position; <see cref="Interpreter.Vhdl.Semantics.Operation"/>
/// re-throws it with the source line of the statement being executed, and the executor
/// locates it in the file of the subprogram body it ran in (v3.2.4).
/// </summary>
public sealed class SimulationRuntimeException : Exception, IRelocatable<SimulationRuntimeException>
{
    /// <inheritdoc/>
    public int Line { get; }

    /// <inheritdoc/>
    public int Column => 0;

    /// <summary>Creates the error with its GHDL-style message and, when known, its 1-based line (and file, G82).</summary>
    public SimulationRuntimeException(string message, int line = 0, string? file = null)
        : base(Format(message, line, file))
    {
        Line = line;
        Reason = message;
        File = file;
    }

    /// <summary>Creates the error caused by <paramref name="inner"/> (Kmila could not compute a value the design needs).</summary>
    public SimulationRuntimeException(string message, Exception inner)
        : base(message, inner)
    {
        Reason = message;
    }

    // The same error at another position; the original stays as the inner exception.
    private SimulationRuntimeException(SimulationRuntimeException original, int line, string? file)
        : base(Format(original.Reason, line, file), original)
    {
        Line = line;
        Reason = original.Reason;
        File = file;
    }

    private static string Format(string message, int line, string? file) =>
        line <= 0 ? message : file is null ? $"{message} at Line {line}" : $"{message} at Line {line} in {Path.GetFileName(file)}";

    /// <summary>The source file of <see cref="Line"/> when it is not the parsed text itself (an elaborated design's child, G82; a package body of another file).</summary>
    public string? File { get; }

    /// <summary>This error located at <paramref name="line"/> of <paramref name="file"/>.</summary>
    public SimulationRuntimeException Relocated(string file, int line) => new(this, line, file);

    /// <summary>The message without the position.</summary>
    public string Reason { get; }

    /// <summary>This error located at <paramref name="line"/> (itself when it already has a line or the line is unknown).</summary>
    public SimulationRuntimeException At(int line) => Line > 0 || line <= 0 ? this : new(this, line, File);

    /// <summary>
    /// True once the executor that ran the failing statement has located it (v3.2.4): its
    /// line is final and its file decided — an executor further out (a procedure that called
    /// the failing function) leaves it as it is.
    /// </summary>
    internal bool Located { get; private set; }

    /// <summary>
    /// This error located by the executor: in <paramref name="bodyFile"/> (the file of the
    /// subprogram body it ran in, null for the parsed text) when it has a line of that body.
    /// </summary>
    internal SimulationRuntimeException LocatedIn(string? bodyFile)
    {
        var located = bodyFile is not null && File is null && Line > 0 ? Relocated(bodyFile, Line) : this;
        located.Located = true;
        return located;
    }
}

/// <summary>
/// The design never settles at one instant (a zero-delay loop): the run stops, as GHDL's
/// <c>--stop-delta</c> does. An error of the design, not of Kmila (v3.2.4 J); it stays an
/// <see cref="InvalidOperationException"/> for the callers that catch that.
/// </summary>
public sealed class DeltaLimitExceededException(string message) : InvalidOperationException(message);
