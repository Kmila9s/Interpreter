using Parser.Models;

namespace Interpreter.Services;

/// <summary>
/// The analysis of a piece of VHDL (v3.2.7 C3c2): the objects visible to it — the set every reader passed before,
/// which this grows (rule 2) — and what it reads and writes besides them, always passed with it, never read from
/// the thread or the flow: the load it belongs to (<see cref="Design"/>: its registries), the local types of the
/// subprogram being compiled (<c>t(x)</c> conversions) and the file its text comes from when it is not the design's
/// (a subprogram body of a package in another file reports its own lines in its own file).
/// </summary>
/// <remarks>
/// A copy with other objects (<see cref="With"/>) keeps the rest: a nested region sees the same load, types and file.
/// </remarks>
public sealed class AnalysisScope : HashSet<Variable>
{
    /// <summary>The analysis, in the load <paramref name="design"/>, of a text (of <paramref name="file"/>, when not the design's) that sees <paramref name="objects"/>.</summary>
    public AnalysisScope(DesignContext design, IEnumerable<Variable>? objects = null, string? file = null) : this(design, objects, null, file) { }

    private AnalysisScope(DesignContext design, IEnumerable<Variable>? objects, TypeRegistry? localTypes, string? file)
        : base(objects ?? [])
    {
        Design = design;
        LocalTypes = localTypes;
        File = file;
        Diagnostics = design.Diagnostics.InFile(file);
        Parser = file is null ? design.Parser : design.Parser.WithNotices(Diagnostics.OnParserNotice);
    }

    /// <summary>The load this text is analysed in: its registries.</summary>
    public DesignContext Design { get; }

    /// <summary>The local types of the subprogram whose body is being compiled (<c>t(x)</c> conversions), or null.</summary>
    public TypeRegistry? LocalTypes { get; }

    /// <summary>The file the text comes from when it is not the design's; null: the design's.</summary>
    public string? File { get; }

    /// <summary>Where this analysis reports: the load's log, placing a notice without a file in <see cref="File"/>.</summary>
    public SkipDiagnosticLog Diagnostics { get; }

    /// <summary>The parser's side of this analysis: the load's, its notices placed in <see cref="File"/>.</summary>
    public Parser.Services.ParserContext Parser { get; }

    /// <summary>The same analysis seeing <paramref name="objects"/> instead.</summary>
    public AnalysisScope With(IEnumerable<Variable> objects) => new(Design, objects, LocalTypes, File);

    /// <summary>
    /// The analysis of a subprogram body seeing <paramref name="objects"/>, with its own local types and file when it has
    /// them (otherwise this analysis' ones).
    /// </summary>
    public AnalysisScope ForBody(IEnumerable<Variable> objects, TypeRegistry? localTypes, string? file) =>
        new(Design, objects, localTypes ?? LocalTypes, file ?? File);
}
