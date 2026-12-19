using Parser.Models;

namespace Interpreter.Engine.Models;

/// <summary>
/// Kmila's own failure while running a statement of the design (v3.2.7 G145, rule 25): where it
/// happened — the statement's line and text, its file when it is not the parsed text, the process —
/// with the original exception as <see cref="Exception.InnerException"/>. The user reads
/// <see cref="Reason"/>; the inner exception's stack goes to the diagnostic log, never to the message.
/// </summary>
public sealed class InternalRunException : Exception, IRelocatable<InternalRunException>
{
    /// <summary>Kmila failed with <paramref name="inner"/> running <paramref name="statement"/> (at <paramref name="line"/> of <paramref name="file"/>, in <paramref name="process"/>).</summary>
    public InternalRunException(Exception inner, int line, string statement, string? file, string? process)
        : base($"{inner.GetType().Name}: {inner.Message}", inner)
    {
        Line = line;
        Statement = statement;
        File = file;
        Process = process;
    }

    /// <inheritdoc/>
    public int Line { get; }

    /// <inheritdoc/>
    public int Column => 0;

    /// <inheritdoc/>
    public string? File { get; }

    /// <summary>The statement that was running, as written (in one line).</summary>
    public string Statement { get; }

    /// <summary>The process it ran in (<c>process "stim"</c>, <c>the concurrent statement at line 13</c>); null when unknown.</summary>
    public string? Process { get; }

    /// <summary>What failed, in which statement and process, and what to do: the message without the position.</summary>
    public string Reason =>
        $"{InnerException!.GetType().Name}: {InnerException.Message} — while running '{Statement}'"
        + (Process is null ? "" : $" in {Process}")
        + "; this is a Kmila failure, not an error of the design: please report it with the design";

    /// <inheritdoc/>
    public InternalRunException Relocated(string file, int line) => new(InnerException!, line, Statement, file, Process);

    /// <summary>This failure named in <paramref name="process"/> (itself when it already names one).</summary>
    public InternalRunException In(string? process) =>
        Process is not null || process is null ? this : new(InnerException!, Line, Statement, File, process);
}
