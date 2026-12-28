using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Parser.Models;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// VHDL-2008 generic packages (C24b): <c>package G is generic (…); … end package;</c> with its body,
/// and its instances <c>package X is new [lib.]G generic map (…);</c>. Every reader of VHDL text
/// (<see cref="Read"/>, <see cref="Expand"/>) sees each instance as an ordinary package X — a copy of
/// G's declaration and body, with G's context clause and each generic as a constant of its actual
/// (or default) value — appended after the last line of the file that instantiates it; the generic
/// package and the instantiation become blanks. Every line of the file keeps its number.
/// </summary>
public static partial class GenericPackages
{
    /// <summary>A generic package: its generics, the text of its declarative part and body, and its context clause.</summary>
    internal sealed record Generic(string Name, IReadOnlyList<GenericConstant> Generics, string Declarations, string? Body,
        string Context, string BodyContext, int Line);

    /// <summary>One generic constant: <c>WIDTH : natural [:= 8]</c>; or a generic package (<see cref="IsPackage"/>).</summary>
    internal sealed record GenericConstant(string Name, string Type, string? Default, bool IsPackage = false);

    /// <summary>Learns the generic packages declared in <paramref name="texts"/> (every file of the design).</summary>
    public static void Collect(DesignContext design, IEnumerable<string> texts)
    {
        var catalog = design.GenericPackages;
        var candidates = texts.Where(MayHold).ToList();
        foreach (var text in candidates)
            foreach (var g in Find(catalog, text).Generics) catalog[g.Name] = g;
        // A body in another file than its declaration (`fixed_generic_pkg-body.vhdl`).
        foreach (var text in candidates)
            foreach (var (name, body) in Find(catalog, text).Bodies)
                if (catalog.TryGetValue(name, out var g) && g.Body is null) catalog[name] = g with { Body = body.Text, BodyContext = body.Context };
    }

    /// <summary>The text of <paramref name="path"/> as every reader of the design sees it (<see cref="Expand"/>).</summary>
    public static string Read(DesignContext design, string path) => Expand(design, design.SourceText(path));

    /// <summary>
    /// <paramref name="text"/> with its generic packages blanked and each instance appended as an
    /// ordinary package (the text unchanged when it has neither).
    /// </summary>
    /// <exception cref="ParserException">An instance of a generic package the design does not declare, or a generic map that does not fit it.</exception>
    public static string Expand(DesignContext design, string text)
    {
        if (!MayHold(text)) return text;
        var catalog = design.GenericPackages;
        var found = Find(catalog, text);
        if (found.Blanks.Count == 0) return text;
        foreach (var g in found.Generics) catalog.TryAdd(g.Name, g);
        foreach (var (name, body) in found.Bodies)
            if (catalog.TryGetValue(name, out var g) && g.Body is null) catalog[name] = g with { Body = body.Text, BodyContext = body.Context };
        var chars = text.ToCharArray();
        foreach (var (start, end) in found.Blanks)
            for (int i = start; i < end; i++)
                if (chars[i] is not ('\n' or '\r')) chars[i] = ' ';
        var expanded = new StringBuilder(new string(chars));
        foreach (var instance in found.Instances) expanded.Append('\n').Append(Instantiate(catalog, instance));
        return expanded.ToString();
    }

    // Cheap test before any regex: both forms need the word `package` and `generic` or `new`.
    private static bool MayHold(string text) =>
        text.Contains("package", StringComparison.OrdinalIgnoreCase)
        && (text.Contains("generic", StringComparison.OrdinalIgnoreCase) || text.Contains(" new", StringComparison.OrdinalIgnoreCase));

    /// <summary>An instantiation: <c>package Name is new Of generic map (Map);</c> at <paramref name="Line"/>.</summary>
    private sealed record Instance(string Name, string Of, string? Map, int Line);

    private sealed record Found(List<Generic> Generics, List<Instance> Instances, List<(int Start, int End)> Blanks,
        Dictionary<string, (string Text, string Context)> Bodies);

    private static Found Find(Dictionary<string, Generic> catalog, string text)
    {
        // Offsets of the scan view are the text's own: comments blanked, string contents masked.
        string scan = VhdlText.MaskStringLiterals(VhdlText.BlankLineComments(text));
        string code = VhdlText.BlankLineComments(text);
        var found = new Found([], [], [], new(StringComparer.OrdinalIgnoreCase));
        // The generic clauses: a generic package there (`package fixed_pkg is new … generic map (<>)`) is a formal, not an instance.
        var clauses = new List<(int Open, int Close)>();
        foreach (Match m in GenericHeadRe().Matches(scan))
        {
            string name = m.Groups["name"].Value;
            int open = m.Index + m.Length - 1;
            int close = MatchingClose(scan, open);
            if (close > 0) clauses.Add((open, close));
            int semi = close < 0 ? -1 : scan.IndexOf(';', close);
            var end = semi < 0 ? null : PackageEndRe(name).Match(scan, semi + 1);
            if (end is not { Success: true })
                throw new ParserException($"the generic package \"{name}\" has no 'end package;': its declaration could not be read",
                    LineOf(text, m.Index), 0, name);
            int unitStart = ContextStart(scan, m.Index);
            found.Generics.Add(new Generic(name,
                ParseGenerics(code[(open + 1)..close], name, LineOf(text, open)),
                code[(semi + 1)..end.Index], null, code[unitStart..m.Index], string.Empty, LineOf(text, m.Index)));
            found.Blanks.Add((unitStart, end.Index + end.Length));
        }
        // The bodies of generic packages (declared here or in another file of the design).
        foreach (Match m in PackageBodyHeadRe().Matches(scan))
        {
            string name = m.Groups["name"].Value;
            if (!found.Generics.Any(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                && !(catalog.TryGetValue(name, out var known) && known.Line > 0)) continue;
            var bodyEnd = BodyEndRe(name).Match(scan, m.Index + m.Length);
            if (!bodyEnd.Success)
                throw new ParserException($"the body of the generic package \"{name}\" has no 'end package body;': it could not be read",
                    LineOf(text, m.Index), 0, name);
            int bodyStart = ContextStart(scan, m.Index);
            found.Bodies[name] = (code[(m.Index + m.Length)..bodyEnd.Index], code[bodyStart..m.Index]);
            found.Blanks.Add((bodyStart, bodyEnd.Index + bodyEnd.Length));
        }
        foreach (Match m in InstanceRe().Matches(scan))
        {
            if (clauses.Any(c => m.Index > c.Open && m.Index < c.Close)) continue;
            int at = m.Index + m.Length;
            string? map = null;
            var generic = GenericMapRe().Match(scan, at);
            if (generic.Success && generic.Index == at)
            {
                int open = generic.Index + generic.Length - 1, close = MatchingClose(scan, open);
                if (close < 0)
                    throw new ParserException($"the generic map of the package instance \"{m.Groups["name"].Value}\" has no closing ')'",
                        LineOf(text, open), 0, m.Groups["name"].Value);
                map = code[(open + 1)..close];
                at = close + 1;
            }
            int semi = scan.IndexOf(';', at);
            if (semi < 0 || scan[at..semi].Trim().Length > 0)
                throw new ParserException($"';' expected after the package instance \"{m.Groups["name"].Value}\"",
                    LineOf(text, at), 0, m.Groups["name"].Value);
            found.Instances.Add(new Instance(m.Groups["name"].Value, m.Groups["of"].Value, map, LineOf(text, m.Index)));
            found.Blanks.Add((ContextStart(scan, m.Index), semi + 1));
        }
        return found;
    }

    /// <summary>The ordinary package an instance stands for.</summary>
    private static string Instantiate(Dictionary<string, Generic> catalog, Instance instance)
    {
        if (!catalog.TryGetValue(instance.Of, out var g))
            throw new ParserException(
                $"package \"{instance.Name}\" instantiates \"{instance.Of}\", which is not a generic package of this design " +
                "(declare it with 'package " + instance.Of + " is generic (…);', or check its name and library)", instance.Line, 0, instance.Of);
        var values = Bind(instance, g);
        var text = new StringBuilder();
        text.Append(g.Context.Trim()).Append('\n');
        text.Append(CultureInfo.InvariantCulture, $"package {instance.Name} is\n");
        foreach (var c in g.Generics.Where(c => !c.IsPackage)) text.Append(CultureInfo.InvariantCulture, $"  constant {c.Name} : {c.Type} := {values[c.Name]};\n");
        text.Append(g.Declarations.Trim()).Append(CultureInfo.InvariantCulture, $"\nend package {instance.Name};\n");
        if (g.Body is { } body)
        {
            text.Append(g.BodyContext.Trim()).Append('\n');
            text.Append(CultureInfo.InvariantCulture, $"package body {instance.Name} is\n").Append(body.Trim()).Append(CultureInfo.InvariantCulture, $"\nend package body {instance.Name};\n");
        }
        return text.ToString();
    }

    /// <summary>The value of each generic of <paramref name="g"/>: its actual in the map (named or positional), else its default.</summary>
    private static Dictionary<string, string> Bind(Instance instance, Generic g)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var actuals = instance.Map is { } map ? TopLevelSplit(map) : [];
        for (int i = 0; i < actuals.Count; i++)
        {
            int arrow = actuals[i].IndexOf("=>", StringComparison.Ordinal);
            string formal = arrow >= 0 ? actuals[i][..arrow].Trim() : i < g.Generics.Count ? g.Generics[i].Name : string.Empty;
            string actual = (arrow >= 0 ? actuals[i][(arrow + 2)..] : actuals[i]).Trim();
            if (!g.Generics.Any(c => c.Name.Equals(formal, StringComparison.OrdinalIgnoreCase)))
                throw new ParserException(arrow >= 0
                    ? $"\"{formal}\" is not a generic of package \"{g.Name}\" (its generics: {string.Join(", ", g.Generics.Select(c => c.Name))})"
                    : $"the generic map of \"{instance.Name}\" has {actuals.Count} actuals; package \"{g.Name}\" has {g.Generics.Count} generics",
                    instance.Line, 0, instance.Name);
            // A selected name (`IEEE.fixed_float_types.fixed_round`): its simple name, which the generic package's own
            // use clause makes visible where the constant is declared (fixed_pkg's generic map).
            if (SelectedNameRe().Match(actual) is { Success: true } selected) actual = selected.Groups["name"].Value;
            values[formal] = actual.Equals("open", StringComparison.OrdinalIgnoreCase) ? g.Generics.First(c => c.Name.Equals(formal, StringComparison.OrdinalIgnoreCase)).Default ?? actual : actual;
        }
        foreach (var c in g.Generics.Where(c => !c.IsPackage))
            if (!values.ContainsKey(c.Name))
                values[c.Name] = c.Default ?? throw new ParserException(
                    $"the generic \"{c.Name}\" of package \"{g.Name}\" has no value in the instance \"{instance.Name}\" and no default",
                    instance.Line, 0, instance.Name);
        return values;
    }

    /// <summary>The generic clause's constants (<c>W : natural; S : integer := 1</c>); a generic type, subprogram or package is an error.</summary>
    private static List<GenericConstant> ParseGenerics(string clause, string package, int line)
    {
        var generics = new List<GenericConstant>();
        foreach (var item in TopLevelSplit(clause, ';'))
        {
            string decl = Regex.Replace(item.Trim(), @"^constant\s+", "", RegexOptions.IgnoreCase);
            if (decl.Length == 0) continue;
            // A generic package (`package fixed_pkg is new IEEE.fixed_generic_pkg generic map (<>)`, float_pkg's): its actual
            // is a package of the design, used by its own name inside (`use fixed_pkg.all`); it declares no constant.
            if (Regex.Match(decl, @"^package\s+(?<name>\w+)\s+is\s+new\b", RegexOptions.IgnoreCase) is { Success: true } formal)
            {
                generics.Add(new GenericConstant(formal.Groups["name"].Value, "package", null, IsPackage: true));
                continue;
            }
            int colon = decl.IndexOf(':');
            if (colon < 0 || Regex.IsMatch(decl, @"^(type|function|procedure|impure|pure|package)\b", RegexOptions.IgnoreCase))
                throw new ParserException(
                    $"the generic \"{decl.Split(' ', 2)[0]}\" of package \"{package}\" is not a constant; Kmila instantiates generic packages whose generics are constants",
                    line, 0, package);
            int assign = decl.IndexOf(":=", colon, StringComparison.Ordinal);
            string type = (assign < 0 ? decl[(colon + 1)..] : decl[(colon + 1)..assign]).Trim();
            string? fallback = assign < 0 ? null : decl[(assign + 2)..].Trim();
            foreach (var name in decl[..colon].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                generics.Add(new GenericConstant(name, type, fallback));
        }
        return generics;
    }

    // Where the context clause right before a unit starts (its `library`/`use` clauses go with it).
    private static int ContextStart(string scan, int unitStart)
    {
        int start = unitStart;
        while (true)
        {
            int semi = start - 1;
            while (semi >= 0 && char.IsWhiteSpace(scan[semi])) semi--;
            if (semi < 0 || scan[semi] != ';') return start;
            int clauseStart = semi == 0 ? 0 : scan.LastIndexOf(';', semi - 1) + 1;
            if (!ContextClauseRe().IsMatch(scan[clauseStart..(semi + 1)])) return start;
            start = clauseStart;
            while (char.IsWhiteSpace(scan[start])) start++;
        }
    }

    private static int MatchingClose(string text, int open)
    {
        for (int i = open, depth = 0; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private static List<string> TopLevelSplit(string text, char separator = ',')
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')') depth--;
            else if (text[i] == separator && depth == 0) { parts.Add(text[start..i]); start = i + 1; }
        }
        parts.Add(text[start..]);
        return parts.Where(p => p.Trim().Length > 0).ToList();
    }

    private static int LineOf(string text, int offset) => 1 + text.AsSpan(0, Math.Min(offset, text.Length)).Count('\n');

    [GeneratedRegex(@"\bpackage\s+(?<name>\w+)\s+is\s+generic\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex GenericHeadRe();

    [GeneratedRegex(@"\bpackage\s+(?<name>\w+)\s+is\s+new\s+(?:\w+\s*\.\s*)?(?<of>\w+)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex InstanceRe();

    [GeneratedRegex(@"^\s*\w+\s*\.\s*\w+\s*\.\s*(?<name>\w+)\s*$")]
    private static partial Regex SelectedNameRe();

    [GeneratedRegex(@"generic\s+map\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex GenericMapRe();

    [GeneratedRegex(@"^\s*(library|use|context)\b[^;]*;\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ContextClauseRe();

    private static Regex PackageEndRe(string name) =>
        new($@"\bend\s*(?:package\s*)?(?:{Regex.Escape(name)}\s*)?;", RegexOptions.IgnoreCase);

    [GeneratedRegex(@"\bpackage\s+body\s+(?<name>\w+)\s+is\b", RegexOptions.IgnoreCase)]
    private static partial Regex PackageBodyHeadRe();

    private static Regex BodyEndRe(string name) =>
        new($@"\bend\s+(?:package\s+body(?:\s+{Regex.Escape(name)})?|{Regex.Escape(name)})\s*;", RegexOptions.IgnoreCase);
}
