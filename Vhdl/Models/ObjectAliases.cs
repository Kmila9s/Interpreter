using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// G138 (v3.2.5): an alias of an object reads and writes its target. Every reference to an alias of
/// the scope is rewritten to the target before an expression or a target is compiled: <c>hi</c> is
/// <c>a(7 downto 4)</c>; <c>hi(i)</c> is the target's element at the same position, renumbered when
/// the alias's subtype gives the indices another range (<c>alias hi : slv(3 downto 0) is a(7 downto 4)</c>:
/// <c>hi(1)</c> is <c>a(5)</c>); a slice of the alias maps both bounds.
/// </summary>
internal static class ObjectAliases
{
    /// <summary><paramref name="text"/> with every alias of <paramref name="scope"/> written as its target.</summary>
    public static string Rewrite(string text, HashSet<Variable> scope)
    {
        if (!scope.Any(v => v is { AliasOf: not null })) return text;
        var sb = new System.Text.StringBuilder(text.Length + 8);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"')
            {
                int close = text.IndexOf('"', i + 1);
                int end = close < 0 ? text.Length : close + 1;
                sb.Append(text, i, end - i);
                i = end;
                continue;
            }
            bool wordStart = (char.IsLetter(c) || c == '_') && !(i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '\'' or '.'));
            if (!wordStart) { sb.Append(c); i++; continue; }
            int start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
            string name = text[start..i];
            var alias = scope.FirstOrDefault(v => v is { AliasOf: not null } && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (alias is null) { sb.Append(name); continue; }
            int open = i;
            while (open < text.Length && text[open] == ' ') open++;
            int closeAt = open < text.Length && text[open] == '(' ? Matching(text, open) : -1;
            if (closeAt < 0 || alias.AliasRange is null && !IsName(alias.AliasOf!))
            {
                // The whole alias (or a part of a target that is not a plain name: renumbering does not apply).
                sb.Append(alias.AliasOf);
                continue;
            }
            string inner = text[(open + 1)..closeAt];
            sb.Append(TargetBase(alias.AliasOf!)).Append('(').Append(MapIndices(Rewrite(inner, scope), alias)).Append(')');
            i = closeAt + 1;
        }
        return sb.ToString();
    }

    /// <summary>The object an alias of <paramref name="scope"/> names (the base of its target), or <paramref name="v"/> itself.</summary>
    public static Variable Target(Variable v, HashSet<Variable> scope) =>
        v.AliasOf is { } target && scope.FirstOrDefault(o => o.AliasOf is null && o.Name.Equals(TargetBase(target), StringComparison.OrdinalIgnoreCase)) is { } named
            ? named : v;

    // `a` or `a(7 downto 4)`: the target is an object or a slice of it (its indices can be mapped).
    private static bool IsName(string target) => System.Text.RegularExpressions.Regex.IsMatch(target, @"^\s*\w+\s*(\(.*\))?\s*$", System.Text.RegularExpressions.RegexOptions.None, RegexLimits.Timeout);

    private static string TargetBase(string target) => System.Text.RegularExpressions.Regex.Match(target, @"^\s*\w+").Value.Trim();

    // The index list of the alias as indices of the target (`k` → the target index at the same position).
    private static string MapIndices(string inner, Variable alias)
    {
        int dir = DirectionAt(inner, out string word);
        if (dir < 0) return Map(inner, alias);
        return $"{Map(inner[..dir], alias)} {MappedDirection(word, alias)} {Map(inner[(dir + word.Length)..], alias)}";
    }

    private static string Map(string index, Variable alias)
    {
        if (alias.AliasRange is not { } a || alias.AliasTargetRange is not { } t) return index.Trim();
        // The position of k from the alias's left bound, then the target index at that position.
        string position = a.Downto ? $"({a.Left} - ({index.Trim()}))" : $"(({index.Trim()}) - {a.Left})";
        return t.Downto ? $"({t.Left} - {position})" : $"({t.Left} + {position})";
    }

    // A slice keeps its direction when the alias and the target run the same way; otherwise it reverses.
    private static string MappedDirection(string word, Variable alias) =>
        alias.AliasRange is { } a && alias.AliasTargetRange is { } t && a.Downto != t.Downto
            ? (word.Equals("downto", StringComparison.OrdinalIgnoreCase) ? "to" : "downto")
            : word;

    private static int DirectionAt(string inner, out string word)
    {
        word = string.Empty;
        int depth = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(inner, @"\(|\)|\b(downto|to)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (m.Value == "(") depth++;
            else if (m.Value == ")") depth--;
            else if (depth == 0) { word = m.Value; return m.Index; }
        }
        return -1;
    }

    private static int Matching(string text, int open)
    {
        int depth = 0;
        for (int k = open; k < text.Length; k++)
        {
            if (text[k] == '"') { int q = text.IndexOf('"', k + 1); if (q < 0) return -1; k = q; continue; }
            if (text[k] == '(') depth++;
            else if (text[k] == ')' && --depth == 0) return k;
        }
        return -1;
    }
}
