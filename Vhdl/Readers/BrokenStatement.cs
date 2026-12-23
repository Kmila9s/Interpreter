using Parser.Models;
using Interpreter.Engine.Models;
using Parser.Repositories;
using Interpreter.Vhdl.Analysis;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Vhdl.Readers;

/// <summary>
/// Text with no possible meaning in a statement (rule 26, v3.2.5 I5): the statement does nothing,
/// the rest of the design runs, and an error-severity diagnostic says where and why (an error for
/// <c>kmila check</c> as well). The one place every statement reader recovers from a statement it
/// cannot read: it goes back to the statement's first token and skips the whole statement — a
/// compound one (<c>if</c>, <c>case</c>, loops, <c>process</c>, <c>block</c>, <c>generate</c>) up to
/// its matching <c>end … ;</c>, a simple one up to its <c>;</c>.
/// </summary>
internal static class BrokenStatement
{
    /// <summary>Words that open a construct closed by <c>end &lt;word&gt;</c>.</summary>
    private static readonly HashSet<string> Openers = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "case", "loop", "process", "block", "generate",
    };

    /// <summary>
    /// Reports <paramref name="error"/> for the statement that starts at <paramref name="start"/>
    /// and leaves the stream after that statement. Returns the 1-based line of the statement.
    /// </summary>
    public static int Skip(TokenStream stream, int start, Exception error, SkipDiagnosticLog log)
    {
        stream.Seek(start);
        var first = stream.Current;
        int line = error is ISourcePosition { Line: > 0 } at ? at.Line : first?.SourceLine ?? 0;
        string subject = error is ParserException { Context: { } context } ? context
            : error is TokenStream.StreamerException { Context: { } found } ? found : first?.Value ?? string.Empty;
        log.AddConformance("BROKEN-STATEMENT", subject, Reason(error),
            "runs the rest of the design: this statement does nothing", line, broken: true);
        SkipFrom(stream);
        return first?.SourceLine ?? line;
    }

    private static string Reason(Exception error) => error is ParserException { Reason.Length: > 0 } p ? p.Reason : error.Message;

    // Skips the statement at the stream: past its matching `end …;` when it opens a construct
    // (after an optional label), else past its `;`.
    private static void SkipFrom(TokenStream stream)
    {
        int depth = 0;
        Token? previous = null;
        while (stream.Current is { } token)
        {
            bool afterEnd = previous is not null && previous.Value.Equals("end", StringComparison.OrdinalIgnoreCase);
            if (token.Type == KEYWORDS && !afterEnd && Openers.Contains(token.Value)) depth++;
            if (token.Type == KEYWORDS && afterEnd && Openers.Contains(token.Value)) depth--;
            if (token.Value == ";" && depth <= 0) { stream.MoveNext(); return; }
            previous = token;
            stream.MoveNext();
        }
    }
}
