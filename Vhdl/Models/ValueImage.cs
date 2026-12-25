using System.Globalization;
using System.Numerics;
using System.Text;
using Interpreter.Engine.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The text VHDL gives a real or a time (v3.3.2 D, H7/H8), as GHDL 6 writes it: a real's <c>'image</c> and
/// <c>to_string</c>, <c>to_string(real, digits)</c>, <c>to_string(real, format)</c> (C's <c>printf</c>, LRM 5.7),
/// <c>to_string(time, unit)</c>, and textio <c>write</c>'s <c>justified</c>/<c>field</c> (LRM 16.4). Digits are those of
/// the double's exact value, rounded half to even, as C rounds them.
/// </summary>
/// <summary>How <c>to_string</c> and textio <c>write</c> render a value by its static type (<see cref="ValueImage.Typed"/>).</summary>
internal enum ImageKind { Other, Real, Time }

internal static class ValueImage
{
    /// <summary>
    /// A real as GHDL writes its <c>'image</c>, <c>to_string</c> and textio <c>write</c> (H7; <see cref="Engine.VcdFormat.RealText"/>:
    /// <c>5.0e-1</c>, <c>4.0</c>, <c>1.23e2</c>), for a value kept as a double or as the literal it was written with (<c>0.5</c>).
    /// A text that is not a number is written as it is.
    /// </summary>
    public static string Real(object? value) => TryDouble(value, out double d) ? Engine.VcdFormat.RealText(d) : value?.ToString() ?? string.Empty;

    /// <summary><c>to_string(value, digits)</c> and <c>write(…, digits)</c> of a real: <c>digits</c> decimals (C's <c>%.Nf</c>), or <see cref="Real"/> for 0.</summary>
    public static string RealDigits(double value, int digits) => digits <= 0 ? Engine.VcdFormat.RealText(value) : Fixed(value, digits);

    /// <summary>
    /// <c>to_string(value, format)</c> of a real: <paramref name="format"/> as C's <c>printf</c> writes one real — text around one
    /// conversion <c>%[flags][width][.precision](f|F|e|E|g|G)</c>, flags <c>-</c>, <c>+</c>, space and <c>0</c>, <c>%%</c> a percent sign.
    /// </summary>
    /// <exception cref="SimulationRuntimeException">Another conversion, or none: the message names the format and what Kmila writes.</exception>
    public static string RealFormat(double value, string format, int line)
    {
        var sb = new StringBuilder();
        bool converted = false;
        for (int i = 0; i < format.Length; i++)
        {
            if (format[i] != '%') { sb.Append(format[i]); continue; }
            if (i + 1 < format.Length && format[i + 1] == '%') { sb.Append('%'); i++; continue; }
            int at = i++;
            string flags = Take(format, ref i, c => c is '-' or '+' or ' ' or '0' or '#');
            string width = Take(format, ref i, char.IsAsciiDigit);
            string? precision = null;
            if (i < format.Length && format[i] == '.') { i++; precision = Take(format, ref i, char.IsAsciiDigit); }
            char conversion = i < format.Length ? format[i] : '\0';
            if (converted || conversion is not ('f' or 'F' or 'e' or 'E' or 'g' or 'G'))
                throw new SimulationRuntimeException(
                    $"to_string(real, \"{format}\"): the conversion '{format[at..Math.Min(i + 1, format.Length)]}' is not one Kmila writes; " +
                    "a format holds one conversion of a real: %f, %e or %g (or their capitals), with optional flags, width and precision", line);
            converted = true;
            int p = precision is null ? 6 : precision.Length == 0 ? 0 : int.Parse(precision, CultureInfo.InvariantCulture);
            string body = char.ToLowerInvariant(conversion) switch
            {
                'f' => Fixed(Math.Abs(value), p),
                'e' => Scientific(Math.Abs(value), p, char.IsUpper(conversion)),
                _ => General(Math.Abs(value), p, char.IsUpper(conversion), flags.Contains('#')),
            };
            string sign = double.IsNegative(value) ? "-" : flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : string.Empty;
            int w = width.Length == 0 ? 0 : int.Parse(width, CultureInfo.InvariantCulture);
            int pad = Math.Max(0, w - sign.Length - body.Length);
            sb.Append(flags.Contains('-') ? sign + body + new string(' ', pad)
                : flags.Contains('0') ? sign + new string('0', pad) + body
                : new string(' ', pad) + sign + body);
        }
        if (!converted)
            throw new SimulationRuntimeException($"to_string(real, \"{format}\"): the format has no conversion of the real (%f, %e or %g)", line);
        return sb.ToString();
    }

    /// <summary>
    /// The one rendering of a value by its static type for <c>to_string</c> and textio <c>write</c> (v3.3.3 N6): a time with its
    /// <paramref name="unit"/> (fs when none), a real with its <paramref name="format"/> or <paramref name="digits"/> (asked
    /// for only then). Null when neither applies: the caller writes the value as any other.
    /// </summary>
    public static string? Typed(object? value, ImageKind kind, (long Fs, string Name)? unit, string? format, Func<int>? digits, int line)
    {
        if (kind == ImageKind.Time && PhysicalTime.TryFs(value, out long fs))
            return unit is { } u ? Time(fs, u.Fs, u.Name) : PhysicalTime.Image(fs);
        if (kind == ImageKind.Real && (format is not null || digits is not null) && TryDouble(value, out double real))
            return format is not null ? RealFormat(real, format, line) : RealDigits(real, digits!());
        return null;
    }

    /// <summary><c>to_string(value, unit)</c> and <c>write(…, unit)</c> of a time: its exact value in <paramref name="unit"/>, without trailing zeros (<c>0.0015 us</c>).</summary>
    public static string Time(long fs, long unitFs, string unit)
    {
        BigInteger whole = BigInteger.DivRem(BigInteger.Abs(fs), unitFs, out BigInteger rest);
        var sb = new StringBuilder(fs < 0 ? "-" : string.Empty).Append(whole.ToString(CultureInfo.InvariantCulture));
        if (!rest.IsZero)
        {
            sb.Append('.');
            for (int guard = 0; !rest.IsZero && guard < 40; guard++)
            {
                rest *= 10;
                sb.Append((char)('0' + (int)BigInteger.DivRem(rest, unitFs, out rest)));
            }
        }
        return sb.Append(' ').Append(unit.ToLowerInvariant()).ToString();
    }

    /// <summary>textio's <c>justified</c> and <c>field</c>: <paramref name="text"/> padded with spaces to <paramref name="field"/>, never cut.</summary>
    public static string Justify(string text, bool right, int field) =>
        text.Length >= field ? text : right ? text.PadLeft(field) : text.PadRight(field);

    /// <summary>A natural (0 … int.MaxValue) from an integer or its text: a field width or a number of digits.</summary>
    public static bool TryNatural(object? value, out int n)
    {
        bool ok = Ir.IrCodec.TryInteger(value, out long l) && l is >= 0 and <= int.MaxValue;
        n = ok ? (int)l : 0;
        return ok;
    }

    /// <summary>A real from a double, an integer or a number's text.</summary>
    public static bool TryDouble(object? value, out double d)
    {
        switch (value)
        {
            case double v: d = v; return true;
            case int i: d = i; return true;
            case long l: d = l; return true;
            default: return double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
        }
    }

    private static string Take(string s, ref int i, Func<char, bool> accept)
    {
        int from = i;
        while (i < s.Length && accept(s[i])) i++;
        return s[from..i];
    }

    // C's %.Nf: N decimals of the exact value, half to even; a negative value keeps its sign (-0.00).
    private static string Fixed(double value, int p)
    {
        var (digits, scale) = Exact(value);
        string q = RoundTo(digits, scale, p).ToString(CultureInfo.InvariantCulture).PadLeft(p + 1, '0');
        string text = p == 0 ? q : q[..^p] + "." + q[^p..];
        return double.IsNegative(value) ? "-" + text : text;
    }

    // C's %.Ne: one digit, N decimals, the exponent signed with at least two digits.
    private static string Scientific(double value, int p, bool upper)
    {
        var (q, x) = Significant(value, p + 1);
        string m = q.ToString(CultureInfo.InvariantCulture);
        string mantissa = p == 0 ? m : m[..1] + "." + m[1..];
        return mantissa + (upper ? "E" : "e") + (x < 0 ? "-" : "+") + Math.Abs(x).ToString("00", CultureInfo.InvariantCulture);
    }

    // C's %.Ng: P significant digits, as %e when the exponent is below -4 or at least P, else %f; trailing zeros dropped.
    private static string General(double value, int p, bool upper, bool keepZeros)
    {
        if (p == 0) p = 1;
        int x = value == 0 ? 0 : Significant(value, p).Exponent;
        string text = x < -4 || x >= p ? Scientific(value, p - 1, upper) : Fixed(value, p - 1 - x);
        if (keepZeros || !text.Contains('.')) return text;
        int e = text.IndexOfAny(['e', 'E']);
        string mantissa = (e < 0 ? text : text[..e]).TrimEnd('0').TrimEnd('.');
        return mantissa + (e < 0 ? string.Empty : text[e..]);
    }

    // |value| rounded to n significant digits: the digits as an integer of n digits, and the decimal exponent of the first.
    private static (BigInteger Digits, int Exponent) Significant(double value, int n)
    {
        if (value == 0) return (BigInteger.Zero, 0);
        var (digits, scale) = Exact(value);
        int x = digits.ToString(CultureInfo.InvariantCulture).Length - 1 - scale;
        var q = RoundTo(digits, scale + x, n - 1);
        if (q >= BigInteger.Pow(10, n)) { q /= 10; x++; }   // 9.99… rounded up to 10.0…
        return (q, x);
    }

    // |value| exactly: digits / 10^scale (a double is m·2^e, so its decimal expansion ends).
    private static (BigInteger Digits, int Scale) Exact(double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(Math.Abs(value));
        int exponent = (int)((bits >> 52) & 0x7FF);
        long fraction = bits & 0xFFFFFFFFFFFFFL;
        BigInteger m = exponent == 0 ? fraction : fraction | (1L << 52);
        int e = exponent == 0 ? -1074 : exponent - 1075;
        return e >= 0 ? (m << e, 0) : (m * BigInteger.Pow(5, -e), -e);
    }

    // digits / 10^scale rounded half to even to p decimals, as an integer (the value times 10^p).
    private static BigInteger RoundTo(BigInteger digits, int scale, int p)
    {
        if (scale <= p) return digits * BigInteger.Pow(10, p - scale);
        var divisor = BigInteger.Pow(10, scale - p);
        var q = BigInteger.DivRem(digits, divisor, out var rest);
        int half = (rest * 2).CompareTo(divisor);
        return half > 0 || half == 0 && !q.IsEven ? q + 1 : q;
    }
}
