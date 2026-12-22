using System.Diagnostics;
using System.Runtime.CompilerServices;
using Parser.Models;
using Parser.Repositories;

namespace Interpreter.Vhdl.Analysis;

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
                ? $"{tok.Describe()} at Line {line}"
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
    /// Shared by <c>report</c> and the textio <c>write</c>/<c>hwrite</c>. A real (<paramref name="real"/>: the value's
    /// static type; or a double) as GHDL writes it (<see cref="RealImage"/>).
    /// </summary>
    internal static string FormatValue(object? value, string? wholeBitstring, string caller, bool real = false)
    {
        if (wholeBitstring is null && (real || value is double)) return RealImage(value);
        // If we have an explicit bit-string (from a slice), format that
        // as bits or hex depending on caller; else look at Value's type.
        string? bits = wholeBitstring;
        if (bits == null && value is string s && LooksLikeBitString(s))
            bits = s;

        if (bits != null)
        {
            return caller switch
            {
                "to_hstring" => BitsToRadix(bits, 4),
                "to_ostring" => BitsToRadix(bits, 3),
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
            return caller is "to_hstring" or "to_ostring"
                ? Convert.ToString(i, caller == "to_hstring" ? 16 : 8).ToUpperInvariant()
                : i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (val is long l)
        {
            return caller is "to_hstring" or "to_ostring"
                ? Convert.ToString(l, caller == "to_hstring" ? 16 : 8).ToUpperInvariant()
                : l.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        // Fallback: string-ify whatever it is.
        return val?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// A real's text as GHDL writes its <c>'image</c>, <c>to_string</c> and textio <c>write</c> (v3.3.2 D, H7;
    /// <see cref="Interpreter.Engine.VcdFormat.RealText"/>: <c>5.0e-1</c>, <c>4.0</c>, <c>1.23e2</c>): one text for a value
    /// kept as a double or as the literal it was written with (<c>0.5</c>). A text that is not a number is written as it is.
    /// </summary>
    internal static string RealImage(object? value) => value switch
    {
        double d => Interpreter.Engine.VcdFormat.RealText(d),
        _ when double.TryParse(value?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed)
            => Interpreter.Engine.VcdFormat.RealText(parsed),
        _ => value?.ToString() ?? string.Empty,
    };

    private static bool LooksLikeBitString(string s)
    {
        if (s.Length == 0) return false;
        foreach (var c in s)
            if (c != '0' && c != '1' && c != 'U' && c != 'X' && c != 'Z' && c != 'W' && c != 'L' && c != 'H' && c != '-')
                return false;
        return true;
    }

    /// <summary>
    /// <paramref name="bits"/> as hex (<paramref name="bitsPerDigit"/> 4) or octal (3) digits,
    /// padded on the left to a whole digit so the first digit carries every real bit
    /// (<c>10101</c> → hex <c>15</c>, octal <c>25</c>).
    /// </summary>
    private static string BitsToRadix(string bits, int bitsPerDigit)
    {
        int padded = (bits.Length + bitsPerDigit - 1) / bitsPerDigit * bitsPerDigit;
        string s = bits.PadLeft(padded, '0');
        var digits = new System.Text.StringBuilder(s.Length / bitsPerDigit);
        for (int i = 0; i < s.Length; i += bitsPerDigit)
        {
            int digit = 0;
            for (int j = 0; j < bitsPerDigit; j++)
            {
                char c = s[i + j];
                digit <<= 1;
                // Treat any metavalue char as 0 for the render — an
                // arguable choice, but a printable one. Real VHDL would
                // emit an `X` or `?` here; keep it simple for now.
                if (c == '1' || c == 'H') digit |= 1;
            }
            digits.Append("0123456789ABCDEF"[digit]);
        }
        return digits.ToString();
    }
}
