using Interpreter.Ir;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Where the objects of an elaborated (flattened) design come from (v3.3.2 B): the elaborator registers each instance it
/// inlines — the prefix its objects take (<c>a0__f2__</c>), its label, its unit and its objects' names in order (ports as the
/// entity declares them, then the architecture's signals) — and the IR lowering places every flat name back in its scope
/// (<see cref="IrPlace"/>). A copy of a generate is read from its name (<c>g__0__</c>, <c>g__m1__</c> for -1, <c>g__</c> for
/// the chosen branch): a VHDL identifier never holds two underscores in a row, so the split is not ambiguous, but for a
/// negative index against an instance labelled <c>m1</c>, where the registered instance wins.
/// </summary>
public sealed class ElaborationScopes
{
    private sealed record Entry(string Label, string Unit, IReadOnlyList<string> Names, string Parent, IReadOnlyList<InoutFormal> Aliases);

    /// <summary>
    /// An <c>inout</c> formal of an instance, which is its actual (written as the parent writes it: <c>bus</c>,
    /// <c>data(7 downto 4)</c>); <paramref name="Range"/> is the formal's own declared range, null for a scalar or unknown.
    /// </summary>
    public sealed record InoutFormal(string Formal, string Actual, IrRange? Range);

    private const string Separator = "__";
    private readonly Dictionary<string, Entry> _byPrefix = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];
    private readonly Dictionary<string, (bool Block, IReadOnlyList<string> Names)> _copies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records a copy of a generate, or a block (<paramref name="block"/>), whose objects are named <paramref name="prefix"/><c>name</c>
    /// (a scope even when empty); <paramref name="names"/> are its declarations in order, where its objects sit.
    /// </summary>
    public void RegisterCopy(string prefix, bool block = false, IReadOnlyList<string>? names = null)
    {
        if (_copies.TryAdd(prefix, (block, names ?? []))) _order.Add(prefix);
    }

    /// <summary>
    /// Records the instance <paramref name="label"/> of <paramref name="unit"/> whose objects are named <paramref name="prefix"/><c>name</c>,
    /// inside the scope of prefix <paramref name="parent"/>; each of <paramref name="aliases"/> is a formal that is its actual.
    /// </summary>
    public void Register(string prefix, string parent, string label, string unit, IReadOnlyList<string> names,
        IReadOnlyList<InoutFormal> aliases)
    {
        // A label inside a generate copy arrives renamed (`g__0__u`): the scope is named by the author's label, its last part.
        int cut = label.LastIndexOf(Separator, StringComparison.Ordinal);
        string own = cut < 0 ? label : label[(cut + Separator.Length)..];
        if (_byPrefix.TryAdd(prefix, new Entry(own, unit, names, parent, aliases))) _order.Add(prefix);
    }

    /// <summary>
    /// The place of the flat name <paramref name="flat"/>; an object of the top takes its position in
    /// <paramref name="topNames"/> (the top's ports, then its signals, in order).
    /// </summary>
    public IrPlace Place(string flat, IReadOnlyList<string> topNames)
    {
        var (path, prefix, leaf) = Walk(flat);
        IReadOnlyList<string>? names = path.Count == 0 ? topNames
            : path[^1].Kind == IrScopeKind.Instance && _byPrefix.TryGetValue(prefix, out var entry) ? entry.Names
            : _copies.TryGetValue(prefix, out var copy) ? copy.Names : null;
        int order = names is null ? -1 : IndexOf(names, leaf);
        return new IrPlace(path, leaf, order < 0 ? int.MaxValue : order);
    }

    /// <summary>
    /// The scope tree of the design: every registered instance and every scope of <paramref name="places"/>, children in the
    /// order they were first met (instances as the elaborator inlined them).
    /// </summary>
    /// <param name="places">The places of the design's objects.</param>
    /// <param name="exists">True for a flat name that is a signal of the design (an alias's target).</param>
    public IrScopeNode Tree(IEnumerable<IrPlace> places, Func<string, bool> exists)
    {
        var paths = _order.Select(p => Walk(p + "x").Path).Concat(places.Select(p => p.Path)).ToList();
        // The aliases of each instance, by its path.
        var aliases = new Dictionary<string, IReadOnlyList<IrAlias>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (prefix, entry) in _byPrefix.Where(e => e.Value.Aliases.Count > 0))
            aliases[PathText(Walk(prefix + "x").Path)] = [.. entry.Aliases.Select(a =>
                new IrAlias(a.Formal, IndexOf(entry.Names, a.Formal) is int i and >= 0 ? i : int.MaxValue, Target(entry.Parent, a.Actual, exists, 0, out var part), part)
                { Range = a.Range })];
        return Node(null, paths, 0, "");

        IrScopeNode Node(IrScopeSegment? segment, List<IReadOnlyList<IrScopeSegment>> group, int depth, string path)
        {
            var children = group.Where(p => p.Count > depth)
                .GroupBy(p => p[depth].Display, StringComparer.OrdinalIgnoreCase)
                .Select(g => Node(g.First()[depth], g.ToList(), depth + 1, path.Length == 0 ? g.Key : $"{path}.{g.Key}")).ToList();
            return new IrScopeNode(segment, children) { Aliases = aliases.GetValueOrDefault(path, []) };
        }
    }

    private static string PathText(IReadOnlyList<IrScopeSegment> path) => string.Join('.', path.Select(s => s.Display));

    private static readonly System.Text.RegularExpressions.Regex ActualRe = new(
        // Matched on the trimmed actual: no \s* at either end, so a long run of spaces inside the actual stays linear.
        @"^(?<base>[A-Za-z]\w*)\s*(?:\(\s*(?<l>-?\d+)\s*(?:(?<dir>to|downto)\s*(?<r>-?\d+)\s*)?\))?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The flat name of the signal an actual written in the scope of prefix <paramref name="parent"/> is, following the
    /// parent's own aliases (an inout formal associated with the parent's inout formal); null when it is no plain name or part.
    /// </summary>
    private string? Target(string parent, string actual, Func<string, bool> exists, int depth, out IrRange? part)
    {
        part = null;
        var m = ActualRe.Match(actual.Trim());
        if (!m.Success || depth > 64) return null;
        if (m.Groups["l"].Success)
        {
            int left = int.Parse(m.Groups["l"].Value, System.Globalization.CultureInfo.InvariantCulture);
            int right = m.Groups["r"].Success ? int.Parse(m.Groups["r"].Value, System.Globalization.CultureInfo.InvariantCulture) : left;
            part = new IrRange(left, right, !m.Groups["dir"].Success || m.Groups["dir"].Value.Equals("downto", StringComparison.OrdinalIgnoreCase));
        }
        string name = m.Groups["base"].Value, flat = parent + name;
        if (exists(flat)) return flat;
        // The parent's own inout formal: its actual, one scope up (a part of a part is not followed).
        if (part is null && _byPrefix.TryGetValue(parent, out var up)
            && up.Aliases.FirstOrDefault(a => string.Equals(a.Formal, name, StringComparison.OrdinalIgnoreCase)) is { Actual: { } further })
            return Target(up.Parent, further, exists, depth + 1, out part);
        return null;
    }

    /// <summary>The scopes of <paramref name="flat"/>, the prefix of its innermost one and its leaf.</summary>
    /// <summary>
    /// True when <paramref name="name"/> is a flattened name (<c>a0__s</c>): an object of a scope inside the unit, not of the
    /// unit itself. Underscores that end a name are Kmila's mark (a homograph's own name, <c>h_active__</c>), never a split.
    /// </summary>
    public static bool IsFlattened(string name) => name.TrimEnd('_').Contains(Separator, StringComparison.Ordinal);

    private (List<IrScopeSegment> Path, string Prefix, string Leaf) Walk(string flat)
    {
        // A VHDL identifier never ends with an underscore: trailing ones are Kmila's own mark (GHDL-HOMOGRAPH gives the later
        // homograph `h_active__`) and belong to the leaf.
        string core = flat.TrimEnd('_'), mark = flat[core.Length..];
        var tokens = core.Split(Separator);
        var path = new List<IrScopeSegment>();
        string prefix = string.Empty;
        int i = 0;
        while (i < tokens.Length - 1)
        {
            string token = tokens[i], candidate = prefix + token + Separator;
            if (_byPrefix.TryGetValue(candidate, out var entry))
            {
                path.Add(new IrScopeSegment(entry.Label, IrScopeKind.Instance, Unit: entry.Unit));
                prefix = candidate;
                i++;
            }
            else if (i + 1 < tokens.Length - 1 && IndexOfCopy(tokens[i + 1]) is int index)
            {
                path.Add(new IrScopeSegment(token, IrScopeKind.Generate, index));
                prefix = candidate + tokens[i + 1] + Separator;
                i += 2;
            }
            else
            {
                path.Add(new IrScopeSegment(token, _copies.TryGetValue(candidate, out var copy) && copy.Block ? IrScopeKind.Block : IrScopeKind.Generate));
                prefix = candidate;
                i++;
            }
        }
        return (path, prefix, tokens[^1] + mark);
    }

    /// <summary>
    /// The index a generate copy's token spells, or null: <c>3</c>; <c>m3</c> = -3 (unrolled text, where a name cannot hold a
    /// minus) or <c>-3</c> (a copy the parser elaborates, whose prefix is never source text).
    /// </summary>
    private static int? IndexOfCopy(string token)
    {
        bool negative = token.Length > 1 && token[0] is 'm' or 'M' or '-';
        var digits = negative ? token.AsSpan(1) : token.AsSpan();
        return digits.Length > 0 && int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n)
            ? (negative ? -n : n) : null;
    }

    private static int IndexOf(IReadOnlyList<string> names, string leaf)
    {
        for (int i = 0; i < names.Count; i++)
            if (string.Equals(names[i], leaf, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
