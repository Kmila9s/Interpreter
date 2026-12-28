using System.Text.RegularExpressions;
using Interpreter.Vhdl.Models;
using Parser.Models;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Which declarations a piece of VHDL sees directly (LRM 12.3–12.4, v3.2.7 C8), nearest first:
/// <list type="number">
/// <item><description>the regions that enclose it: the subprograms it is inside (a nested subprogram is visible only
/// there, G142), then its package (a subprogram body of a package sees its package);</description></item>
/// <item><description>the declarations of the design outside packages (an architecture's or a process's
/// subprograms: region <see cref="Global"/>);</description></item>
/// <item><description>those its context clause makes visible (<c>use lib.pkg.all</c>, <c>use lib.pkg.name</c>) and
/// <c>std.standard</c>.</description></item>
/// </list>
/// A name no region or <c>use</c> makes visible is still resolved when some analysed package declares it (rule 26:
/// running does not limit how VHDL is written), and the reader reports it as <c>GHDL-NOT-VISIBLE</c> when the whole
/// context clause is known (<see cref="KnowsContext"/>).
/// </summary>
public sealed class Visibility
{
    /// <summary>The region of the declarations outside every package (an architecture's, a process's, an entity's).</summary>
    public const string Global = "global";

    private Visibility(IReadOnlyList<string> regions, IReadOnlyList<(string Package, string? Item)> uses, bool knowsContext)
    {
        Regions = regions;
        Uses = uses;
        KnowsContext = knowsContext;
    }

    /// <summary>
    /// A visibility that knows nothing of the context clause (a subprogram of a unit read without one): every package is
    /// seen, after the design's own declarations, and a name is never reported as not visible.
    /// </summary>
    public static Visibility Unknown { get; } = new([], [], knowsContext: false);

    /// <summary>
    /// The regions whose declarations are seen first, innermost first: the subprograms the text is inside
    /// (<see cref="Nested"/>), then its package. Empty for the text of a design unit.
    /// </summary>
    public IReadOnlyList<string> Regions { get; }

    /// <summary>The packages (or single declarations of them) the <c>use</c> clauses name, in the order written.</summary>
    public IReadOnlyList<(string Package, string? Item)> Uses { get; }

    /// <summary>
    /// True when the whole context clause is known (a design unit's), so a name it does not see is a form GHDL rejects;
    /// false in a subprogram body of a package, whose package's own <c>use</c> clauses are not read here, and in a unit
    /// read without its context clause: there every package is seen.
    /// </summary>
    public bool KnowsContext { get; }

    /// <summary>The rank of a declaration made visible by a <c>use</c> clause (<see cref="Sees"/>).</summary>
    public int UseRank => Regions.Count + 1;

    /// <summary>
    /// The visibility a context clause gives (<paramref name="context"/>: the <c>library</c>/<c>use</c> text before a
    /// unit, or a unit's text, whose inner <c>use</c> clauses count too). The library of a <c>use</c> is not compared:
    /// package names are unique among the analysed sources.
    /// </summary>
    public static Visibility OfContext(string? context) => new([], UsesOf(context), knowsContext: true);

    /// <summary>
    /// The visibility inside a subprogram body of <paramref name="package"/>: its package's declarations first (an
    /// instance of a generic package sees its own generics and constants, not another instance's); its package's
    /// <c>use</c> clauses are not read (<see cref="KnowsContext"/> false).
    /// </summary>
    public static Visibility InPackage(string package) => new([package], [], knowsContext: false);

    /// <summary>The region of the subprogram <paramref name="subprogram"/> declared in <paramref name="region"/>: where its own nested subprograms are declared.</summary>
    public static string Nested(string region, string subprogram) => $"{region}.{subprogram}";

    /// <summary>This visibility inside the region <paramref name="region"/> (a subprogram's body), whose declarations come first.</summary>
    public Visibility Inside(string region) => new([region, .. Regions], Uses, KnowsContext);

    /// <summary>This visibility followed by the <c>use</c> clauses of <paramref name="context"/> (an architecture after its entity's clause).</summary>
    public Visibility Then(string? context) => new(Regions, [.. Uses, .. UsesOf(context)], KnowsContext);

    /// <summary>This visibility followed by the <c>use</c> clauses of <paramref name="other"/> (the units an elaborated design inlines).</summary>
    public Visibility Then(Visibility other) => new(Regions, [.. Uses, .. other.Uses], KnowsContext && other.KnowsContext);

    /// <summary>
    /// How directly the declaration of <paramref name="name"/> in <paramref name="region"/> (a package, a subprogram's
    /// region, or <see cref="Global"/>) is visible here: the index of an enclosing region (0 the innermost),
    /// <c>Regions.Count</c> for the design's own declarations, <see cref="UseRank"/> by a <c>use</c> clause (or any
    /// package when the context is not known), -1 not visible (resolved only by rule 26).
    /// </summary>
    public int Sees(string? region, string name)
    {
        for (int i = 0; i < Regions.Count; i++)
            if (string.Equals(Regions[i], region, StringComparison.OrdinalIgnoreCase)) return i;
        if (string.IsNullOrEmpty(region) || region.Equals(Global, StringComparison.OrdinalIgnoreCase)) return Regions.Count;
        // A subprogram's own declarations are visible only inside it (G142).
        if (region.Contains('.')) return -1;
        if (!KnowsContext || region.Equals("standard", StringComparison.OrdinalIgnoreCase)) return UseRank;
        foreach (var (package, item) in Uses)
            if (package.Equals(region, StringComparison.OrdinalIgnoreCase) && (item is null || item.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return UseRank;
        return -1;
    }

    /// <summary>
    /// The subprograms of <paramref name="declared"/> (all named <paramref name="name"/>) this visibility sees, one per
    /// signature: the nearest (an inner declaration hides an outer homograph, LRM 12.3); of two homographs that two
    /// <c>use</c> clauses make visible, neither is directly visible (LRM 12.4). When it sees none, every declaration
    /// (<see cref="LastPerSignature"/>) with <paramref name="visible"/> false: the reader resolves the name all the
    /// same and reports it (rule 26).
    /// </summary>
    public IReadOnlyList<FunctionDefinition> Filter(IReadOnlyList<FunctionDefinition> declared, string name, out bool visible)
    {
        visible = true;
        var result = new List<FunctionDefinition?>(declared.Count);
        var at = new Dictionary<string, (int Index, int Rank, string? Region)>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in declared)
        {
            int rank = Sees(f.Region, name);
            if (rank < 0) continue;
            string signature = f.GetSignature();
            if (!at.TryGetValue(signature, out var known)) { at[signature] = (result.Count, rank, f.Region); result.Add(f); continue; }
            if (rank > known.Rank) continue;
            // Nearer, or the same signature again in the same region (a body after its declaration): it replaces it. In
            // another package a `use` also makes visible, neither is directly visible.
            if (rank == known.Rank && KnowsContext && rank == UseRank && !string.Equals(known.Region, f.Region, StringComparison.OrdinalIgnoreCase))
                ambiguous.Add(signature);
            else if (rank < known.Rank) ambiguous.Remove(signature);
            result[known.Index] = f;
            at[signature] = (known.Index, rank, f.Region);
        }
        foreach (var signature in ambiguous) result[at[signature].Index] = null;
        var seen = result.OfType<FunctionDefinition>().ToList();
        if (seen.Count > 0 || declared.Count == 0) return seen;
        visible = false;
        return LastPerSignature(declared);
    }

    /// <summary>
    /// <paramref name="declared"/> with one subprogram per signature, the last declared, in the place of the signature's
    /// first declaration: the reading without visibility (as a later declaration replaced an earlier one before C8).
    /// </summary>
    public static IReadOnlyList<FunctionDefinition> LastPerSignature(IReadOnlyList<FunctionDefinition> declared)
    {
        if (declared.Count < 2) return declared;
        var result = new List<FunctionDefinition>(declared.Count);
        var at = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in declared)
            if (at.TryGetValue(f.GetSignature(), out int i)) result[i] = f;
            else { at[f.GetSignature()] = result.Count; result.Add(f); }
        return result;
    }

    /// <summary>
    /// The <c>GHDL-NOT-VISIBLE</c> notice of <paramref name="name"/>, which no region or <c>use</c> clause makes visible:
    /// what GHDL says (<c>no declaration for "x"</c>) with where it is declared (<paramref name="declaredIn"/>: regions; a
    /// subprogram's own region and <see cref="Global"/> are not packages), and what Kmila does with the fix.
    /// </summary>
    public static (string Ghdl, string ExecutedAs) NotVisible(string name, IEnumerable<string?> declaredIn)
    {
        var packages = declaredIn.OfType<string>()
            .Where(p => p.Length > 0 && !p.Contains('.') && !p.Equals(Global, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (packages.Count == 0)
            return ($"no declaration for \"{name}\" (it is declared only inside a subprogram this text is not in)",
                "runs that declaration; to fix it, declare it where this text can see it");
        string where = packages.Count == 1 ? $"package \"{packages[0]}\"" : $"packages {string.Join(", ", packages.Select(p => $"\"{p}\""))}";
        return ($"no declaration for \"{name}\" (it is declared in {where}, which no use clause of the unit makes visible)",
            $"resolves it in {where}; to fix it, add 'use work.{packages[0]}.all;' to the unit's context clause, or write '{packages[0]}.{name}'");
    }

    /// <summary>
    /// The context clause of the unit starting at <paramref name="index"/> of <paramref name="text"/>: the text since the
    /// previous unit's closing <c>end …;</c> (a <c>use</c> applies only to the unit right after it).
    /// </summary>
    public static string ContextBefore(string text, int index)
    {
        // Backwards, one statement at a time (the text between two semicolons), to the last one with an "end": each character is
        // read once, however many "end" have no semicolon after them.
        for (int close = LastSemicolon(text, index); close >= 0;)
        {
            int previous = LastSemicolon(text, close);
            if (EndRe.IsMatch(text.AsSpan(previous + 1, close - previous - 1))) return text[(close + 1)..index];
            close = previous;
        }
        return text[..index];
    }

    // The last semicolon of text before end, or -1.
    private static int LastSemicolon(string text, int end) => text.AsSpan(0, end).LastIndexOf(';');

    private static readonly Regex EndRe = new(@"\bend\b", RegexOptions.IgnoreCase);

    private static IReadOnlyList<(string Package, string? Item)> UsesOf(string? context) =>
        [.. UseRe.Matches(global::Parser.Models.VhdlText.StripLineComments(context ?? string.Empty))
            .SelectMany(m => m.Groups["names"].Value.Split(','))
            .Select(n => n.Trim().Split('.', StringSplitOptions.TrimEntries))
            .Where(p => p.Length >= 3)
            .Select(p => (p[1], p[2].Equals("all", StringComparison.OrdinalIgnoreCase) ? null : (string?)p[2]))];

    private static readonly Regex UseRe = new(@"\buse\s+(?<names>[\w.\s,]+?)\s*;", RegexOptions.IgnoreCase, RegexLimits.Timeout);
}
