namespace Interpreter.Services;

/// <summary>
/// Severity of a skip-time diagnostic.
/// </summary>
public enum SkipSeverity
{
    /// <summary>Construct was registered as a placeholder; no synth effect.</summary>
    Info,
    /// <summary>Construct was dropped entirely; logic may be missing from netlist.</summary>
    Warning,
    /// <summary>GHDL rejects the construct; Kmila executes it with its natural meaning (rule 26, v3.2.5 I).</summary>
    NonConforming,
    /// <summary>Text with no possible meaning; the rest runs and this part reads 'U' (rule 26, v3.2.5 I).</summary>
    Broken
}

/// <summary>
/// One entry in the <see cref="SkipDiagnosticLog"/> describing a single
/// silent-skip event the parser performed. Captured at parse time and
/// surfaced to the user (test runner output, editor markers, future synth
/// netlist's Diagnostics list).
/// </summary>
/// <param name="Severity">How alarming the skip is.</param>
/// <param name="Code">Short stable identifier (e.g. <c>VHD-ALIAS-PLACEHOLDER</c>).</param>
/// <param name="Subject">The construct's source identifier when meaningful (function name, alias name, etc.) — empty string when none.</param>
/// <param name="Message">Human-readable explanation of what was dropped or stubbed.</param>
/// <param name="Line">1-based source line of the construct, or 0 when unknown.</param>
/// <param name="File">The file it is in when it is not the analysed text itself (an unreadable library file), else null.</param>
public sealed record SkipDiagnostic(SkipSeverity Severity, string Code, string Subject, string Message, int Line = 0, string? File = null)
{
    /// <summary>
    /// This notice as an editor/CLI diagnostic (v3.2.5 H): a warning when logic is lost, an info
    /// when the construct is only stubbed; placed at <see cref="Line"/> (unknown: no position).
    /// </summary>
    public Parser.Models.Diagnostic ToDiagnostic() => new()
    {
        Severity = Severity switch
        {
            SkipSeverity.Broken => Parser.Models.DiagnosticSeverity.Error,
            SkipSeverity.Warning or SkipSeverity.NonConforming => Parser.Models.DiagnosticSeverity.Warning,
            _ => Parser.Models.DiagnosticSeverity.Info,
        },
        GhdlRejects = Severity is SkipSeverity.NonConforming or SkipSeverity.Broken,
        Code = Code,
        Line = Math.Max(1, Line),
        StartColumn = 1,
        EndColumn = 2,
        PositionKnown = Line > 0,
        File = File,
        Message = Message,
    };
}

/// <summary>
/// Process-wide collector of "we silently skipped this VHDL construct"
/// notices. The parser/synthesizer used to drop function bodies, alias
/// declarations, attribute specs, and so on without telling anyone — leaving
/// users wondering why their netlist was wrong. This log gives them an
/// auditable trail.
/// </summary>
/// <remarks>
/// Cleared between fixtures by the same code that clears
/// <see cref="EntityRegistry"/> / <see cref="PackageRegistry"/> /
/// <see cref="FunctionRegistry"/>. Test runners drain and print after each
/// file; the eventual editor integration consumes the same channel and
/// converts each entry into a Monaco marker.
/// </remarks>
public sealed class SkipDiagnosticLog
{
    /// <summary>The log of the current load (<see cref="DesignContext"/>, v3.2.7 C1).</summary>
    public static SkipDiagnosticLog Instance => DesignContext.Current.Diagnostics;

    private readonly List<SkipDiagnostic> _entries = new();

    internal SkipDiagnosticLog() { }

    /// <summary>The forms GHDL rejects that the parser reads anyway join this log (<see cref="DesignContext"/> hands it to the parser).</summary>
    internal void OnParserNotice(string code, string subject, string ghdl, string executedAs, int line) =>
        AddConformance(code, subject, ghdl, executedAs, line);

    /// <summary>Records a single diagnostic.</summary>
    public void Add(SkipSeverity severity, string code, string subject, string message, int line = 0, string? file = null)
        => _entries.Add(new SkipDiagnostic(severity, code, subject, message, line, file ?? t_file));

    // The file of the text being read when it is not the design's (a subprogram body of a package in another file).
    [ThreadStatic] private static string? t_file;

    /// <summary>
    /// While the returned scope lasts, a notice without a file is placed in <paramref name="file"/>: the body of a
    /// subprogram of another file (an IEEE package read verbatim, C24b) reports its own lines in its own file.
    /// </summary>
    public static IDisposable InFile(string? file)
    {
        string? previous = t_file;
        t_file = file ?? previous;
        return new FileScope(previous);
    }

    private sealed class FileScope(string? previous) : IDisposable
    {
        public void Dispose() => t_file = previous;
    }

    /// <summary>Convenience for the very common Info severity.</summary>
    public void AddInfo(string code, string subject, string message, int line = 0, string? file = null)
        => Add(SkipSeverity.Info, code, subject, message, line, file);

    /// <summary>
    /// Records a form GHDL rejects that Kmila executes anyway (rule 26): <paramref name="ghdl"/> is
    /// what GHDL says, <paramref name="executedAs"/> how Kmila runs it. With <paramref name="broken"/>
    /// the text could not be read at all (that part reads 'U' or does nothing) and
    /// <paramref name="ghdl"/> is why — Kmila's reading, which may be a limitation of Kmila
    /// rather than something GHDL rejects, so the message does not claim GHDL rejects it.
    /// </summary>
    public void AddConformance(string code, string subject, string ghdl, string executedAs, int line, bool broken = false, string? file = null) =>
        Add(broken ? SkipSeverity.Broken : SkipSeverity.NonConforming, code, subject,
            broken ? $"{ghdl}; Kmila could not read it, so it {executedAs}" : $"{ghdl} (GHDL rejects this); Kmila {executedAs}", line, file);

    /// <summary>
    /// <see cref="AddConformance(string, string, string, string, int, bool, string?)"/> placed on a
    /// token: its 1-based line, and its text as the subject the column is found from.
    /// </summary>
    public void AddConformance(string code, Parser.Models.Token at, string ghdl, string executedAs, bool broken = false, string? file = null) =>
        AddConformance(code, at.Value, ghdl, executedAs, at.SourceLine, broken, file);

    /// <summary>Convenience for Warning severity (logic actually lost).</summary>
    public void AddWarning(string code, string subject, string message, int line = 0, string? file = null)
        => Add(SkipSeverity.Warning, code, subject, message, line, file);

    /// <summary>Read-only view of accumulated entries.</summary>
    public IReadOnlyList<SkipDiagnostic> Entries => _entries;

    /// <summary>Drops every entry. Called between fixtures.</summary>
    public void Clear() => _entries.Clear();

    /// <summary>
    /// Snapshots the current entries and clears the internal store. Useful
    /// from per-fixture loops that want to print and reset in one shot.
    /// </summary>
    public IReadOnlyList<SkipDiagnostic> Drain()
    {
        var snapshot = _entries.ToArray();
        _entries.Clear();
        return snapshot;
    }
}
