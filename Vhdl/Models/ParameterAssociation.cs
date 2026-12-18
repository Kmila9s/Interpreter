using Parser.Models;

namespace Interpreter.Vhdl.Models;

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
    /// <param name="scope">The analysis of the call: where a form GHDL rejects is reported.</param>
    public static string?[] Bind(IReadOnlyList<ParameterDefinition> formals, IReadOnlyList<string> actuals, string subprogram, int line,
        Interpreter.Vhdl.Analysis.AnalysisScope scope)
    {
        var bound = new string?[formals.Count];
        var given = new bool[formals.Count];
        int position = 0;
        foreach (string element in actuals)
        {
            var sides = VhdlText.TopLevelSplit(element, "=>");
            int index;
            string actual;
            if (sides.Count == 1)
            {
                index = position++;
                if (index >= formals.Count)
                    throw new ParserException($"too many actuals in the call to \"{subprogram}\"", line, 0, subprogram);
                actual = element.Trim();
            }
            else
            {
                string formal = sides[0].Trim();
                index = IndexOf(formals, formal);
                if (index < 0)
                    throw new ParserException($"no formal \"{formal}\" in \"{subprogram}\"", line, 0, formal);
                actual = sides[1].Trim();
            }
            if (given[index])
                // GHDL rejects it; the last association is the one that holds (rule 26).
                scope.Diagnostics.AddConformance("GHDL-ASSOCIATED-TWICE", formals[index].Name,
                    $"cannot match \"{subprogram}\" with actuals: formal \"{formals[index].Name}\" is associated twice",
                    $"uses the last actual of \"{formals[index].Name}\" ({actual})", line);
            given[index] = true;
            bound[index] = actual.Equals("open", StringComparison.OrdinalIgnoreCase) ? null : actual;
        }
        for (int i = 0; i < formals.Count; i++)
            bound[i] ??= formals[i].DefaultValue?.ToString();
        return bound;
    }

    /// <summary>The actuals of <paramref name="actuals"/> without any <c>formal =&gt;</c> part, in the order written.</summary>
    public static IEnumerable<string> ActualTexts(IEnumerable<string> actuals) =>
        actuals.Select(a => VhdlText.TopLevelSplit(a, "=>")[^1].Trim());

    private static int IndexOf(IReadOnlyList<ParameterDefinition> formals, string name)
    {
        for (int i = 0; i < formals.Count; i++)
            if (formals[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
