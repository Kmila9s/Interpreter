using System.Text;
using Interpreter.Models;
using Interpreter.Repositories;
using Parser.Models;
using Parser.Repositories;

namespace Interpreter.Synthesis;

/// <summary>
/// The body of a procedure call as hardware: the procedure's statements with each formal
/// renamed to its actual (from the single binder, <see cref="ParameterAssociation"/>), so the
/// synthesizer walks them as if written at the call site and their assignments drive the
/// caller's nets. Cached per call signature on the procedure. Simulation never inlines: it
/// runs the body compiled once in an activation (<see cref="SubprogramBody"/>, v3.2.2); this
/// text inlining stays until synthesis walks the IR (v3.2.4).
/// </summary>
internal static class ProcedureInliner
{
    /// <summary>
    /// The inlined statements of <paramref name="call"/> (empty when the procedure has no body)
    /// and the scope they were read in (the call's objects plus the procedure's locals).
    /// </summary>
    public static List<object> Inline(ProcedureCallStatement call, out HashSet<Variable> boundScope)
    {
        boundScope = new HashSet<Variable>(call.Scope);
        var def = call.Definition;
        if (def == null || string.IsNullOrEmpty(def.BodyRaw)) return [];

        // Formal → actual rename map (multi-token actuals as written) + cache-key signature.
        var renameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var actualSig = new List<string>(def.Parameters.Count);
        for (int i = 0; i < def.Parameters.Count; i++)
        {
            if (call.BoundActuals[i] is not { } argRaw) continue;
            var argTokens = argRaw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var actualVar = argTokens.Length == 1
                ? call.Scope.FirstOrDefault(v => v.Name.Equals(argTokens[0], StringComparison.OrdinalIgnoreCase))
                : null;
            if (actualVar is not null)
            {
                renameMap[def.Parameters[i].Name] = actualVar.Name;
                actualSig.Add(actualVar.Name.ToLowerInvariant());
            }
            else
            {
                renameMap[def.Parameters[i].Name] = string.Join(' ', argTokens);
                actualSig.Add("$lit:" + argRaw.ToLowerInvariant());
            }
        }

        foreach (var local in def.LocalVariables) boundScope.Add(local);

        var key = (def.Name.ToLowerInvariant(), string.Join('|', actualSig));
        def.BoundBodyCache ??= new Dictionary<(string, string), List<object>>();
        if (def.BoundBodyCache.TryGetValue(key, out var cached)) return cached;

        string substituted = SubstituteFormals(def.BodyRaw, renameMap);
        var tasks = SubprogramBody.ParseStatements(TokenStream.FromLines(substituted.Split('\n')), boundScope);
        def.BoundBodyCache[key] = tasks;
        return tasks;
    }

    /// <summary>Renames whole tokens of <paramref name="bodyRaw"/> by <paramref name="renameMap"/>, outside string literals.</summary>
    private static string SubstituteFormals(string bodyRaw, Dictionary<string, string> renameMap)
    {
        if (renameMap.Count == 0) return bodyRaw;
        var sb = new StringBuilder(bodyRaw.Length + 32);
        var lines = bodyRaw.Split('\n');
        for (int li = 0; li < lines.Length; li++)
        {
            var tokens = lines[li].Split(' ');
            bool insideString = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                var t = tokens[i];
                bool wasInside = insideString;
                if (t.Count(c => c == '"') % 2 == 1) insideString = !insideString;
                sb.Append(!wasInside && renameMap.TryGetValue(t, out var repl) ? repl : t);
                if (i < tokens.Length - 1) sb.Append(' ');
            }
            if (li < lines.Length - 1) sb.Append('\n');
        }
        return sb.ToString();
    }
}
