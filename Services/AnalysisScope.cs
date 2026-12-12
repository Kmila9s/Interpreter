using Parser.Models;

namespace Interpreter.Services;

/// <summary>
/// The analysis of a piece of VHDL (v3.2.7 C3c2): the objects visible to it — the set every reader passed before,
/// which this grows (rule 2) — and what it reads and writes besides them, always passed with it, never read from
/// the thread or the flow: the load it belongs to (<see cref="Design"/>: its registries), the local types of the
/// subprogram being compiled (<c>t(x)</c> conversions), the file its text comes from when it is not the design's
/// (a subprogram body of a package in another file reports its own lines in its own file) and the declarations its
/// text sees by region and <c>use</c> clause (<see cref="Visibility"/>, v3.2.7 C8).
/// </summary>
/// <remarks>
/// A copy with other objects (<see cref="With(IEnumerable{Variable})"/>) keeps the rest: a nested region sees the same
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

    /// <summary>The same analysis seeing <paramref name="objects"/> instead.</summary>
    public AnalysisScope With(IEnumerable<Variable> objects) => new(Design, objects, LocalTypes, File, Visibility);

    /// <summary>The same analysis seeing <paramref name="objects"/> and what <paramref name="visibility"/> makes visible (a subprogram's region).</summary>
    public AnalysisScope With(IEnumerable<Variable> objects, Visibility? visibility) => new(Design, objects, LocalTypes, File, visibility);

    /// <summary>
    /// The analysis of a subprogram body seeing <paramref name="objects"/>, with its own local types, file and visibility
    /// when it has them (otherwise this analysis' ones).
    /// </summary>
    public AnalysisScope ForBody(IEnumerable<Variable> objects, TypeRegistry? localTypes, string? file, Visibility? visibility) =>
        new(Design, objects, localTypes ?? LocalTypes, file ?? File, visibility ?? Visibility);

    /// <summary>The visible object named <paramref name="name"/> (case ignored), or null.</summary>
    public Variable? Named(string name)
    {
        foreach (var v in this)
            if (v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>
    /// Reports that <paramref name="name"/>, at <paramref name="line"/>, is resolved although no region or <c>use</c>
    /// clause of the text makes it visible (rule 26: it runs; GHDL rejects it), when the text's context is known.
    /// </summary>
    public void ReportNotVisible(string name, int line)
    {
        if (Visibility is not { KnowsContext: true }) return;
        var (ghdl, executedAs) = Services.Visibility.NotVisible(name, Design.Packages.RegionsDeclaring(name));
        Diagnostics.AddConformance("GHDL-NOT-VISIBLE", name, ghdl, executedAs, line);
    }
}
