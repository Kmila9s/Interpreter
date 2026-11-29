using Parser.Models;

namespace Interpreter.Models;

/// <summary>
/// The association list of a subprogram call (LRM §6.5.7), resolved once against the
/// subprogram's formals: positional actuals in order, named ones (<c>f =&gt; a</c>) by formal
/// name in any order (G109), and the default value of every formal left out or associated
/// with <c>open</c>. The single binder of function calls, procedure calls and the
/// synthesizer's procedure inlining (v3.2.2).
/// </summary>
public static class ParameterAssociation
{
    /// <summary>
    /// The actual of each formal of <paramref name="formals"/>, as written (or its default
    /// value); null for a formal with neither (an <c>out</c> formal left open).
    /// </summary>
    /// <param name="formals">The subprogram's formals, in declaration order.</param>
    /// <param name="actuals">The association elements as written (<c>a</c> or <c>f =&gt; a</c>).</param>
    /// <param name="subprogram">The subprogram's name, for diagnostics.</param>
    /// <param name="line">1-based source line of the call (0 = unknown).</param>
    public static string?[] Bind(IReadOnlyList<ParameterDefinition> formals, IReadOnlyList<string> actuals, string subprogram, int line)
    {
        var bound = new string?[formals.Count];
        var given = new bool[formals.Count];
        int position = 0;
        foreach (string element in actuals)
        {
            int arrow = TopLevelArrow(element);
            int index;
            string actual;
            if (arrow < 0)
            {
                index = position++;
                if (index >= formals.Count)
                    throw new ParserException($"too many actuals in the call to \"{subprogram}\"", line, 0, subprogram);
                actual = element.Trim();
            }
            else
            {
                string formal = element[..arrow].Trim();
                index = IndexOf(formals, formal);
                if (index < 0)
                    throw new ParserException($"no formal \"{formal}\" in \"{subprogram}\"", line, 0, formal);
                actual = element[(arrow + 2)..].Trim();
            }
            if (given[index])
                throw new ParserException($"formal \"{formals[index].Name}\" of \"{subprogram}\" is associated twice", line, 0, formals[index].Name);
            given[index] = true;
            bound[index] = actual.Equals("open", StringComparison.OrdinalIgnoreCase) ? null : actual;
        }
        for (int i = 0; i < formals.Count; i++)
            bound[i] ??= formals[i].DefaultValue?.ToString();
        return bound;
    }

    /// <summary>The actuals of <paramref name="actuals"/> without any <c>formal =&gt;</c> part, in the order written.</summary>
    public static IEnumerable<string> ActualTexts(IEnumerable<string> actuals) =>
        actuals.Select(a => TopLevelArrow(a) is int arrow and >= 0 ? a[(arrow + 2)..].Trim() : a.Trim());

    private static int IndexOf(IReadOnlyList<ParameterDefinition> formals, string name)
    {
        for (int i = 0; i < formals.Count; i++)
            if (formals[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Index of a <c>=&gt;</c> outside parentheses and literals, or -1.</summary>
    private static int TopLevelArrow(string text)
    {
        int depth = 0;
        for (int i = 0; i + 1 < text.Length; i++)
        {
            char c = text[i];
            if (c == '"') { int close = text.IndexOf('"', i + 1); if (close > 0) i = close; continue; }
            if (c == '\'' && i + 2 < text.Length && text[i + 2] == '\'') { i += 2; continue; }
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0 && c == '=' && text[i + 1] == '>') return i;
        }
        return -1;
    }
}
