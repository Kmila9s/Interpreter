using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// The one reader of a statement header that ends in a closing word — the condition of
/// <c>if</c>/<c>elsif</c> up to <c>then</c>, of <c>while</c> up to <c>loop</c>, a bound of a
/// <c>for</c> range up to <c>to</c>/<c>downto</c>/<c>loop</c>. When the closing word is missing
/// (GHDL rejects it) the header ends where a statement starts, so the statement is read as
/// the first one of the body (rule 26, v3.2.5 I4h): a statement word at the top level, or a
/// name followed by <c>&lt;=</c>/<c>:=</c> right after a complete operand (two operands side
/// by side, the same rule as a missing <c>;</c>).
/// </summary>
internal static class StatementHeader
{
    /// <summary>Reserved words that start a sequential statement and never occur inside an expression.</summary>
    private static readonly HashSet<string> StatementWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "case", "for", "while", "loop", "wait", "report", "assert", "null", "exit", "next",
        "return", "end", "elsif", "else", "begin", "variable", "signal", "constant", "process",
    };

    /// <summary>
    /// Reads the header tokens up to one of <paramref name="closers"/> at the top level (left
    /// unconsumed). Returns the tokens and whether the closer was found; when it was not, the
    /// stream is on the first token of the statement that starts there, or at the end of input
    /// (the caller reports that).
    /// </summary>
    public static (List<Token> Tokens, bool Closed) Read(TokenStream stream, params string[] closers)
    {
        var tokens = new List<Token>();
        int depth = 0;
        while (stream.Current is { } cur)
        {
            if (depth == 0 && closers.Any(c => cur.Value.Equals(c, StringComparison.OrdinalIgnoreCase)))
                return (tokens, true);
            if (depth == 0 && tokens.Count > 0)
            {
                if (cur.Type == KEYWORDS && StatementWords.Contains(cur.Value)) return (tokens, false);
                if (cur.Value is "<=" or ":=")
                {
                    int next = ConcurrentAssignmentTermination.StrayTargetStart(cur, depth, tokens);
                    if (next > 0 && next < tokens.Count)
                    {
                        stream.Seek(stream.Position - (tokens.Count - next));
                        tokens.RemoveRange(next, tokens.Count - next);
                        return (tokens, false);
                    }
                }
            }
            if (cur.Value == "(") depth++;
            else if (cur.Value == ")") depth--;
            tokens.Add(cur);
            stream.MoveNext();
        }
        return (tokens, false);
    }

    /// <summary>
    /// Reports the missing <paramref name="closer"/> before the statement at the stream (rule 26),
    /// in GHDL's words, placed on that statement's first token as GHDL places it.
    /// </summary>
    public static void ReportMissing(TokenStream stream, string closer, string header)
    {
        var at = stream.Current!;
        SkipDiagnosticLog.Instance.AddConformance("GHDL-MISSING-" + closer.ToUpperInvariant(), at,
            $"'{closer}' is expected here",
            $"ends the {header} before '{at.Value}' and reads it as the first statement of the body");
    }
}
