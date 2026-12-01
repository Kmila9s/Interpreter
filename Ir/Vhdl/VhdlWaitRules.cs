using Interpreter.Models;
using Parser.Models;

namespace Interpreter.Ir.Vhdl;

/// <summary>
/// Where a body waits: <paramref name="At"/> is the statement of the examined body that leads to
/// the wait (the <c>wait</c> itself, or the call through which it is reached), <paramref name="Wait"/>
/// the wait statement, and <paramref name="Through"/> the chain of calls from <paramref name="At"/>
/// down to the body that holds <paramref name="Wait"/> (empty for a direct wait).
/// </summary>
internal sealed record WaitSite(IrStatement At, IrWait Wait, IReadOnlyList<IrCall> Through, string? WaitFile);

/// <summary>
/// The LRM rules about <c>wait</c> that VHDL checks at analysis (v3.2.4 E), over the IR: one
/// transitive search for the first wait a body reaches, directly or through procedure calls
/// (recursion stops at a subprogram already being searched). Used to classify processes
/// (wait-driven), and for three rules where GHDL applies them: a process with a sensitivity
/// list must not wait (R1), a function must not wait (R2), a process without either never
/// suspends (R3, a warning).
/// </summary>
public static class VhdlWaitRules
{
    /// <summary>The first wait <paramref name="body"/> reaches, in source order, or null.</summary>
    internal static WaitSite? FirstWait(IReadOnlyList<IrStatement> body)
    {
        bool cut = false;
        return Find(body, new HashSet<FunctionDefinition>(ReferenceEqualityComparer.Instance), ref cut);
    }

    /// <summary>
    /// The search; <paramref name="cut"/> turns true when a recursive call was skipped below, so
    /// the result depends on where the search started. A callee's own result is kept on its body
    /// (<see cref="SubprogramBody.FirstWaitSearch"/>) only when no recursion was cut under it:
    /// each subprogram is then searched once however many processes and calls reach it.
    /// </summary>
    private static WaitSite? Find(IReadOnlyList<IrStatement> body, HashSet<FunctionDefinition> searching, ref bool cut)
    {
        foreach (var statement in IrWalk.Descendants(body))
        {
            if (statement is IrWait wait) return new WaitSite(wait, wait, [], null);
            if (statement is not IrCall call || CalleeBody(call) is not { } callee) continue;
            WaitSite? inner;
            if (callee.FirstWaitSearch is { } known) inner = known.Site;
            else
            {
                if (!searching.Add(callee.Definition)) { cut = true; continue; } // recursion: already being searched
                bool innerCut = false;
                inner = Find(callee.Statements, searching, ref innerCut);
                searching.Remove(callee.Definition);
                if (innerCut) cut = true;
                else callee.FirstWaitSearch = new(inner);
            }
            if (inner is not null)
                return new WaitSite(call, inner.Wait, [call, .. inner.Through], inner.WaitFile ?? callee.Definition.SourceFile);
        }
        return null;
    }

    /// <summary>
    /// The body a call runs: the one compiled for it, else one compiled for another shape, else
    /// one compiled for analysis with the declared formals (never used to run).
    /// </summary>
    private static SubprogramBody? CalleeBody(IrCall call) =>
        SubprogramBody.Of(call.Call.Body, call.Call.Definition)
        ?? (call.Call.Definition is { HasBody: true } definition ? SubprogramBody.ForAnalysis(definition, call.Call.Scope) : null);

    /// <summary>Where a wait reached through calls is, for messages: <c>line N</c>, with the file when it is another.</summary>
    internal static string WaitLocation(WaitSite site) =>
        $"wait at line {site.Wait.SourceLine}{(site.WaitFile is { } file ? $" in {Path.GetFileName(file)}" : "")}";

    /// <summary>R1: a process with a sensitivity list that reaches a wait (LRM 11.3), with GHDL's location.</summary>
    internal static WaitRuleException SensitizedProcessWaits(WaitSite site) =>
        site.Through.Count == 0
            ? new WaitRuleException(
                "wait statement not allowed in a process with a sensitivity list (LRM 11.3): remove the sensitivity list or the wait",
                site.At.SourceLine, 0)
            : new WaitRuleException(
                $"a process with a sensitivity list cannot contain a wait statement, but calls \"{site.Through[0].Name}\", which has (indirectly) a wait statement ({WaitLocation(site)}); remove the sensitivity list or move the wait out of the procedure",
                site.At.SourceLine, 0);

    /// <summary>R2: a function body that reaches a wait (LRM 4.2), at GHDL's location.</summary>
    internal static WaitRuleException FunctionWaits(string function, WaitSite site) =>
        site.Through.Count == 0
            ? new WaitRuleException(
                $"wait statement not allowed in a function subprogram (\"{function}\"): a function cannot wait; move the wait to a procedure or to the calling process",
                site.At.SourceLine, 0)
            : new WaitRuleException(
                $"a function cannot wait: function \"{function}\" calls \"{site.Through[0].Name}\", which has (indirectly) a wait statement ({WaitLocation(site)})",
                site.At.SourceLine, 0);

    /// <summary>
    /// A wait where the LRM forbids it (R1, R2): a rule with a clear intent, kept apart from text
    /// that cannot be read so rule 26 can decide how to run it (v3.2.5 I).
    /// </summary>
    internal sealed class WaitRuleException(string message, int line, int column) : ParserException(message, line, column);

    /// <summary>
    /// R3 (v3.2.4 E): each written process of <paramref name="entities"/> with neither a
    /// sensitivity list nor a wait never suspends. GHDL accepts it with a warning at analysis
    /// (simulating it is the error): one warning per such process, at its <c>process</c> line.
    /// </summary>
    public static IEnumerable<Diagnostic> NeverSuspending(IEnumerable<Services.Entity> entities) =>
        entities.Where(e => e.Architecture is not null)
            .SelectMany(e => Repositories.GenerateBlock.Flatten(e.Architecture.Tasks).OfType<Services.Process>())
            .Where(p => p.NeverSuspends)
            .Select(p => new Diagnostic
            {
                Severity = DiagnosticSeverity.Warning,
                Code = "PROCESS-NO-WAIT",
                Line = Math.Max(1, p.SourceLine),
                Message = $"process{(p.Label is null ? "" : $" \"{p.Label}\"")} has neither a sensitivity list nor a wait statement: " +
                          "it never suspends (infinite loop at time 0); add a sensitivity list or a wait (LRM 11.3)",
            });
}
