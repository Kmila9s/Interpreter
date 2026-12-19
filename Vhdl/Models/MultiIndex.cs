using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// G127 (v3.2.5): a two-dimensional array (<c>array (0 to 1, 0 to 2) of integer</c>) is stored as an
/// array of rows, so <c>m(i, j)</c> is <c>m(i)(j)</c>: element <c>j</c> of row <c>i</c>. Rewrites the
/// index list of every two-dimensional object of the scope in an expression or a target, so reads,
/// writes, aggregates and synthesis use the paths of arrays of arrays.
/// </summary>
internal static class MultiIndex
{
    /// <summary><paramref name="text"/> with each <c>m(a, b)</c> of a two-dimensional object of <paramref name="scope"/> as <c>m(a)(b)</c>.</summary>
    public static string Rewrite(string text, HashSet<Variable> scope)
    {
        if (text.IndexOf(',') < 0 || !scope.Any(v => v is { Dimensions: 2 })) return text;
        var sb = new System.Text.StringBuilder(text.Length + 4);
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
            if (!(char.IsLetter(c) || c == '_') || i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '\'' or '.'))
            {
                sb.Append(c);
                i++;
                continue;
            }
            int start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
            string name = text[start..i];
            sb.Append(name);
            int open = i;
            while (open < text.Length && text[open] == ' ') open++;
            if (open >= text.Length || text[open] != '(' || !scope.Any(v => v is { Dimensions: 2 } && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                continue;
            int depth = 0, comma = -1, closeAt = -1;
            for (int k = open; k < text.Length && closeAt < 0; k++)
            {
                if (text[k] == '"') { int q = text.IndexOf('"', k + 1); k = q < 0 ? text.Length : q; continue; }
                if (text[k] == '(') depth++;
                else if (text[k] == ')' && --depth == 0) closeAt = k;
                else if (text[k] == ',' && depth == 1 && comma < 0) comma = k;
            }
            if (comma < 0 || closeAt < 0) continue;
            sb.Append(text, i, open - i).Append('(').Append(text, open + 1, comma - open - 1).Append(") (")
              .Append(Rewrite(text[(comma + 1)..closeAt], scope)).Append(')');
            i = closeAt + 1;
        }
        return sb.ToString();
    }
}
