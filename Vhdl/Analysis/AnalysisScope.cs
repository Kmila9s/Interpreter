using Parser.Models;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// The analysis of a piece of VHDL (v3.2.7 C3c2): the objects visible to it — the set every reader passed before,
/// which this grows (rule 2) — and what it reads and writes besides them, always passed with it, never read from
/// the thread or the flow: the load it belongs to (<see cref="Design"/>: its registries), the local types of the
/// subprogram being compiled (<c>t(x)</c> conversions), the file its text comes from when it is not the design's
/// (a subprogram body of a package in another file reports its own lines in its own file) and the declarations its
/// text sees by region and <c>use</c> clause (<see cref="Visibility"/>, v3.2.7 C8).
/// </summary>
/// <remarks>
/// A copy with other objects (<see cref="With"/>) keeps the rest: a nested region sees the same
/// load, types, file and visibility.
/// </remarks>
public sealed class AnalysisScope : HashSet<Variable>
{
    /// <summary>
    /// The analysis, in the load <paramref name="design"/>, of a text (of <paramref name="file"/>, when not the design's)
    /// that sees <paramref name="objects"/> and the declarations <paramref name="visibility"/> makes visible (null: its
    /// context is not known, every declaration is seen as before C8).
    /// </summary>
    public AnalysisScope(DesignContext design, IEnumerable<Variable>? objects = null, string? file = null, Visibility? visibility = null)
        : this(design, objects, null, file, visibility) { }

    private AnalysisScope(DesignContext design, IEnumerable<Variable>? objects, TypeRegistry? localTypes, string? file, Visibility? visibility)
        : base(objects ?? [])
    {
        Design = design;
        LocalTypes = localTypes;
        File = file;
        Visibility = visibility;
        Diagnostics = design.Diagnostics.InFile(file);
        Parser = file is null ? design.Parser : design.Parser.WithNotices(Diagnostics.OnParserNotice);
    }

    /// <summary>The load this text is analysed in: its registries.</summary>
    public DesignContext Design { get; }

    /// <summary>The local types of the subprogram whose body is being compiled (<c>t(x)</c> conversions), or null.</summary>
    public TypeRegistry? LocalTypes { get; }

    /// <summary>The file the text comes from when it is not the design's; null: the design's.</summary>
    public string? File { get; }

    /// <summary>The declarations the text sees by region and <c>use</c> clause (v3.2.7 C8); null when its context is not known.</summary>
    public Visibility? Visibility { get; }

    /// <summary>Where this analysis reports: the load's log, placing a notice without a file in <see cref="File"/>.</summary>
    public SkipDiagnosticLog Diagnostics { get; }

    /// <summary>The parser's side of this analysis: the load's, its notices placed in <see cref="File"/>.</summary>
    public Parser.Services.ParserContext Parser { get; }

    /// <summary>
    /// The same analysis seeing <paramref name="objects"/> instead; with what <paramref name="visibility"/> makes visible
    /// (a subprogram's region), and a subprogram body's own <paramref name="localTypes"/> and <paramref name="file"/>,
    /// when given (otherwise this analysis' ones).
    /// </summary>
    public AnalysisScope With(IEnumerable<Variable> objects, Visibility? visibility = null, TypeRegistry? localTypes = null, string? file = null) =>
        new(Design, objects, localTypes ?? LocalTypes, file ?? File, visibility ?? Visibility);

    /// <summary>
    /// The region nested in this one that declares <paramref name="inner"/> (a process, a subprogram, a loop or generate
    /// parameter): its declarations hide the outer ones of the same name (LRM 12.3: a process variable <c>sent</c> hides a
    /// signal <c>sent</c>, as GHDL resolves it with <c>-Whide</c>); every other outer object stays visible. Objects are
    /// equal by name, so the inner one is added first and kept (v3.3.2 D, H2).
    /// </summary>
    public AnalysisScope Nested(IEnumerable<Variable> inner) => With([.. inner, .. this]);

    /// <summary>
    /// Reports that <paramref name="name"/>, at <paramref name="line"/>, is resolved although no region or <c>use</c>
    /// clause of the text makes it visible (rule 26: it runs; GHDL rejects it), when the text's context is known.
    /// </summary>
    public void ReportNotVisible(string name, int line)
    {
        if (Visibility is not { KnowsContext: true }) return;
        var (ghdl, executedAs) = Interpreter.Vhdl.Analysis.Visibility.NotVisible(name, Design.Packages.RegionsDeclaring(name));
        Diagnostics.AddConformance("GHDL-NOT-VISIBLE", name, ghdl, executedAs, line);
    }
}
