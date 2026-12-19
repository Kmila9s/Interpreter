using Parser.Models;
using Parser.Repositories;
using Interpreter.Vhdl.Analysis;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Vhdl.Readers;

/// <summary>
/// The single reader of a closing clause <c>end [postponed] &lt;keyword&gt; [?] [label] ;</c>
/// (VHDL LRM §10/§11: <c>end if</c>, <c>end case</c>, <c>end loop</c>, <c>end process</c>,
/// <c>end generate</c>, <c>end block</c>). GHDL requires the keyword and the <c>;</c>, and a
/// closing label must repeat the statement's own label (an unlabeled statement cannot have
/// one). Since v3.2.5 I (rule 26) each of those forms runs with its natural meaning and a
/// conformance notice: a missing <c>end &lt;keyword&gt;</c> closes the statement where the
/// enclosing one closes, a wrong or extra label is ignored, a missing <c>;</c> is implied.
/// </summary>
public static class EndClause
{
    /// <summary>
    /// Consumes <c>end &lt;keyword&gt; [?] [label] ;</c> at the current position.
    /// </summary>
    /// <param name="stream">Stream positioned on <c>end</c>.</param>
    /// <param name="log">Where the analysis reports a form GHDL rejects (rule 26).</param>
    /// <param name="keyword">Construct keyword expected after <c>end</c> (<c>if</c>, <c>loop</c>, …).</param>
    /// <param name="label">The statement's label, or null when it has none.</param>
    /// <param name="allowPostponed">Accept <c>end postponed process</c>.</param>
    /// <exception cref="ParserException">The clause is malformed or the label does not match.</exception>
    public static void Consume(TokenStream stream, SkipDiagnosticLog log, string keyword, string? label = null, bool allowPostponed = false)
    {
        if (!Is(stream.Current, "end"))
            throw new ParserException($"'end {keyword};' expected", stream.Current ?? stream.Previous);
        if (ClosesImplicitly(stream, log, keyword, allowPostponed)) return;
        stream.MoveNext();
        if (allowPostponed && Is(stream.Current, "postponed")) stream.MoveNext();
        if (!Is(stream.Current, keyword))
            throw new ParserException($"'{keyword}' expected after 'end'", stream.Current ?? stream.Previous);
        stream.MoveNext();
        // VHDL-2008 matching case closes with `end case?;`.
        if (stream.Current?.Value == "?") stream.MoveNext();
        // An identifier not followed by ';' is the next statement (the ';' is missing), not a label.
        if (stream.Current is { Type: IDENTIFIERS } closing && stream.Peek()?.Value == ";")
        {
            if (label is null)
                log.AddConformance("GHDL-END-LABEL", closing,
                    "end label for an unlabeled declaration or statement", $"ignores the label of 'end {keyword}'");
            else if (!closing.Value.Equals(label, StringComparison.OrdinalIgnoreCase))
                log.AddConformance("GHDL-END-LABEL", closing,
                    $"misspelling, \"{label}\" expected", $"ignores the label and closes \"{label}\"");
            stream.MoveNext();
        }
        if (stream.Current?.Value != ";")
        {
            var last = stream.Previous ?? throw new ParserException($"';' expected after 'end {keyword}'", stream.Current);
            if (stream.Current is null)
                throw new ParserException($"';' expected after 'end {keyword}'", last);
            log.AddConformance("GHDL-MISSING-SEMICOLON", last,
                $"';' expected at end of {keyword}",
                $"ends 'end {keyword}' here and reads '{stream.Current.Value}' as what follows it");
            return;
        }
        stream.MoveNext();
    }

    /// <summary>
    /// <c>end</c> that does not name <paramref name="keyword"/> (the statement's own
    /// <c>end &lt;keyword&gt;</c> is missing): <c>end;</c> closes it, and <c>end
    /// &lt;other keyword&gt;</c> closes it implicitly and is left to the enclosing
    /// statement, with a notice (rule 26). Anything else is not handled here.
    /// </summary>
    private static bool ClosesImplicitly(TokenStream stream, SkipDiagnosticLog log, string keyword, bool allowPostponed)
    {
        var after = stream.Peek();
        if (after is null || Is(after, keyword) || (allowPostponed && Is(after, "postponed"))) return false;
        if (after.Value == ";")
        {
            log.AddConformance("GHDL-END", after,
                $"'{keyword}' is expected instead of ';'", $"reads 'end;' as 'end {keyword};'");
            stream.MoveNext(); // end
            stream.MoveNext(); // ;
            return true;
        }
        if (after.Type != KEYWORDS) return false;
        log.AddConformance("GHDL-END", after,
            $"'{keyword}' is expected instead of '{after.Value}'",
            $"closes the '{keyword}' here and leaves 'end {after.Value}' to the statement around it");
        return true;
    }

    /// <summary>True when <paramref name="token"/> is the (case-insensitive) word <paramref name="word"/>.</summary>
    internal static bool Is(Token? token, string word) =>
        token is not null && token.Value.Equals(word, StringComparison.OrdinalIgnoreCase);
}
