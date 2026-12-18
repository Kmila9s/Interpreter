using System.Globalization;
using Interpreter.Engine.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Reads the literal shapes values take at run time: integers written in
/// decimal, as a bit string or in hex. The single reader for index values and
/// <c>case</c>/<c>with … select</c> choices.
/// </summary>
public static class HdlLiteral
{
    /// <summary>
    /// The integer an evaluated value holds: a boxed <c>int</c>/<c>long</c> or its text
    /// (<see cref="TryParseInt"/>); false for anything else.
    /// </summary>
    public static bool TryInteger(object? value, out long n)
    {
        switch (value)
        {
            case int i: n = i; return true;
            case long l: n = l; return true;
            case string s: return TryParseInt(s.Trim(), out n);
            default: n = 0; return false;
        }
    }

    /// <summary>
    /// Parses an integer written as text: decimal, or a hex literal (<c>0x…</c>,
    /// <c>x…</c>); false when the text is not numeric. Decimal comes first (G65:
    /// <c>"10"</c> is ten, not the bits <c>1 0</c>); a vector's bits are read by
    /// <see cref="LogicVector.TryToInteger"/>, which knows the value is a vector.
    /// </summary>
    public static bool TryParseInt(string? s, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(s)) return false;
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        ReadOnlySpan<char> h = s;
        if (h.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) h = h[2..];
        else if (h.StartsWith("x", StringComparison.OrdinalIgnoreCase)) h = h[1..];
        else return false;
        return long.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Bits written by a literal: <c>x"0F"</c> → <c>00001111</c>, <c>o"7"</c> →
    /// <c>111</c>, <c>b"01"</c> / <c>"0101"</c> → the digits, <c>'1'</c> → <c>1</c>.
    /// False for anything else.
    /// </summary>
    public static bool TryBits(string text, out string bits)
    {
        bits = string.Empty;
        if (text.Length >= 3 && text[1] == '"' && text[^1] == '"' && text[0] is 'x' or 'X' or 'o' or 'O' or 'b' or 'B')
        {
            int radix = char.ToLowerInvariant(text[0]) switch { 'x' => 16, 'o' => 8, _ => 2 };
            return TryRadixBits(text[2..^1], radix, out bits);
        }
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') { bits = text[1..^1]; return true; }
        if (text.Length == 3 && text[0] == '\'' && text[2] == '\'') { bits = text[1].ToString(); return true; }
        return false;
    }

    /// <summary>Binary text of hex digits (<c>"0F"</c> → <c>"00001111"</c>); underscores are ignored.</summary>
    public static string HexBits(string hexDigits) =>
        TryRadixBits(hexDigits, 16, out string bits) ? bits : throw new FormatException($"not hex digits: {hexDigits}");

    /// <summary>The bits of <paramref name="digits"/> in base 2, 8 or 16 (each digit 1, 3 or 4 bits; <c>_</c> ignored).</summary>
    private static bool TryRadixBits(string digits, int radix, out string bits)
    {
        bits = string.Empty;
        int width = radix switch { 16 => 4, 8 => 3, _ => 1 };
        var sb = new System.Text.StringBuilder(digits.Length * width);
        foreach (char c in digits)
        {
            if (c == '_') continue;
            int d = Uri.IsHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : -1;
            if (d < 0 || d >= radix) return false;
            sb.Append(Convert.ToString(d, 2).PadLeft(width, '0'));
        }
        bits = sb.ToString();
        return true;
    }
}
