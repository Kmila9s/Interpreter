using System.Diagnostics;
using System.Runtime.CompilerServices;
using Interpreter.Models;
using Parser.Models;
using Parser.Repositories;

namespace Interpreter.Services;

/// <summary>
/// F-G-08 pass 4 (2026-07-17): env-var-gated parse-time diagnostic sink,
/// plus the shared iteration-guard used by every <c>Skip*</c> / <c>Parse*</c>
/// while-loop in the synthesis descent to convert an indefinite hang into a
/// bounded <see cref="ParserSkipOverflowException"/>.
///
/// The sink is silent unless <c>KMILA_PARSER_STEP_TRACE=1</c>. The iteration
/// guard is always active and throws when the cap is exceeded (regardless of
/// env-var state) so a pathological input can never wedge the parser
/// indefinitely.
/// </summary>
public static class ParseTrace
{
    /// <summary>Shared iteration ceiling for every capped Skip/Parse loop.</summary>
    public const int MAX_SKIP_ITER = 100_000;

    private static readonly Stopwatch _sw = Stopwatch.StartNew();
    private static readonly bool _enabled =
        Environment.GetEnvironmentVariable("KMILA_PARSER_STEP_TRACE") == "1";

    /// <summary>True when the parse trace should emit stderr lines.</summary>
    public static bool Enabled => _enabled;

    /// <summary>Milliseconds elapsed since process start (Stopwatch-based).</summary>
    public static long ElapsedMs => _sw.ElapsedMilliseconds;

    /// <summary>
    /// Emit a stderr progress line. Cheap when disabled — callers should
    /// still guard with <see cref="Enabled"/> to avoid the format-string
    /// allocation on the hot path.
    /// </summary>
    public static void Log(string tag, int sourceLine = 0,
                           [CallerMemberName] string caller = "")
    {
        if (!_enabled) return;
        Console.Error.WriteLine(
            $"[kmila-parse t={_sw.ElapsedMilliseconds}ms line={sourceLine}] {caller}: {tag}");
    }

    /// <summary>
    /// Increment <paramref name="iter"/> and, if it exceeds
    /// <see cref="MAX_SKIP_ITER"/>, throw a
    /// <see cref="ParserSkipOverflowException"/> tagged with the caller's
    /// method name plus the current token's position + value for post-mortem
    /// analysis. Also honours <paramref name="ct"/> so a stuck loop can be
    /// interrupted end-to-end from <c>KMILA_SIM_WALL_TIMEOUT_MS</c>.
    /// </summary>
    /// <param name="iter">Loop's iteration counter (passed by ref).</param>
    /// <param name="streamer">Current token stream, for the diagnostic snapshot.</param>
    /// <param name="ct">Cancellation token to honour every iteration.</param>
    /// <param name="cap">Override the shared cap for a specific loop.</param>
    /// <param name="caller">Auto-filled by <see cref="CallerMemberNameAttribute"/>.</param>
    public static void Step(ref int iter, TokenStream? streamer, CancellationToken ct,
                            int cap = MAX_SKIP_ITER,
                            [CallerMemberName] string caller = "")
    {
        ct.ThrowIfCancellationRequested();
        if (++iter > cap)
        {
            var tok = streamer?.Current;
            int line = tok != null ? tok.Line + 1 : 0;
            string ctx = tok != null
                ? $"'{tok.Value}' ({tok.Type}) at Line {line}:{tok.Col + 1}"
                : "<end of stream>";
            throw new ParserSkipOverflowException(caller, cap, line, ctx);
        }
    }

    /// <summary>
    /// Consumes a parenthesised group (the stream is on its <c>(</c>) and
    /// returns the text between the parentheses, tokens space-separated so a
    /// range such as <c>3 downto 2</c> keeps its keyword. Used for the indexed
    /// target of selected and conditional assignments (<c>y(0)</c>, <c>v(3 downto 2)</c>).
    /// </summary>
    public static string ReadParenthesized(TokenStream streamer)
    {
        var inner = new System.Text.StringBuilder();
        int depth = 0, iter = 0;
        while (streamer.Current != null)
        {
            string v = streamer.Current.Value;
            Step(ref iter, streamer, CancellationToken.None);
            streamer.MoveNext();
            if (v == "(" && depth++ == 0) continue;
            if (v == ")" && --depth == 0) break;
            inner.Append(v).Append(' ');
        }
        return inner.ToString().Trim();
    }

    /// <summary>
    /// Renders report tokens once, now (a <see cref="Models.ReportMessage"/> compiled and
    /// rendered on the spot): for messages read a single time, such as a textio literal.
    /// </summary>
    public static string RenderReportTokens(List<string> tokens, HashSet<Variable> variables) =>
        Models.ReportMessage.Compile(tokens, variables).Render();

    /// <summary>
    /// F-G-15+ (2026-07-18): renders a value according to the caller (<c>to_string</c>, <c>to_hstring</c>,
    /// <c>to_bstring</c>) and VHDL type conventions.
    ///
    /// <para>When <paramref name="wholeBitstring"/> is non-null, treat the
    /// input as already-extracted bit-vector text (from a slice) — for
    /// scalar Variable types the caller should pass null and this method
    /// stringifies <c>v.Value</c> directly.</para>
    ///
    /// Conventions:
    /// <list type="bullet">
    /// <item><description><c>to_string</c> on a bit vector → binary string
    /// as-is. On an integer / natural / positive → decimal. On a boolean →
    /// lowercase <c>"true"</c> / <c>"false"</c> per LRM.</description></item>
    /// <item><description><c>to_hstring</c> on a bit vector → hex digits
    /// (pad to a multiple of 4 with leading zeros so the MSB nibble
    /// includes all real bits). On integer → hex.</description></item>
    /// <item><description><c>to_bstring</c> — explicit binary; same as
    /// <c>to_string</c> for vectors, forces binary for integers.</description></item>
    /// </list>
    /// Shared by <c>report</c> and the textio <c>write</c>/<c>hwrite</c>.
    /// </summary>
    internal static string FormatValue(object? value, string? wholeBitstring, string caller)
    {
        // If we have an explicit bit-string (from a slice), format that
        // as bits or hex depending on caller; else look at Value's type.
        string? bits = wholeBitstring;
        if (bits == null && value is string s && LooksLikeBitString(s))
            bits = s;

        if (bits != null)
        {
            return caller switch
            {
                "to_hstring" => BitsToHex(bits),
                _            => bits,   // to_string / to_bstring — binary
            };
        }

        // Scalar / non-vector value.
        object? val = value;
        if (val is bool b)
        {
            return b ? "true" : "false";   // VHDL LRM lowercase truth
        }
        if (val is int i)
        {
            return caller == "to_hstring"
                ? Convert.ToString(i, 16).ToUpperInvariant()
                : i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (val is long l)
        {
            return caller == "to_hstring"
                ? Convert.ToString(l, 16).ToUpperInvariant()
                : l.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        // Fallback: string-ify whatever it is.
        return val?.ToString() ?? string.Empty;
    }

    private static bool LooksLikeBitString(string s)
    {
        if (s.Length == 0) return false;
        foreach (var c in s)
            if (c != '0' && c != '1' && c != 'U' && c != 'X' && c != 'Z' && c != 'W' && c != 'L' && c != 'H' && c != '-')
                return false;
        return true;
    }

    private static string BitsToHex(string bits)
    {
        // Pad-left to nibble boundary so the MSB nibble carries all
        // meaningful bits (e.g. 5 bits `10101` → `10101` becomes `00010101`
        // → hex `15`).
        int padded = (bits.Length + 3) / 4 * 4;
        string s = bits.PadLeft(padded, '0');
        var hex = new System.Text.StringBuilder(s.Length / 4);
        for (int i = 0; i < s.Length; i += 4)
        {
            int nibble = 0;
            for (int j = 0; j < 4; j++)
            {
                char c = s[i + j];
                nibble <<= 1;
                // Treat any metavalue char as 0 for the hex render — an
                // arguable choice, but a printable one. Real VHDL would
                // emit an `X` or `?` here; keep it simple for now.
                if (c == '1' || c == 'H') nibble |= 1;
            }
            hex.Append("0123456789ABCDEF"[nibble]);
        }
        return hex.ToString();
    }
}
