using System.Numerics;
using System.Text;
using Interpreter.Ir;

namespace Interpreter.Engine.Models;

/// <summary>
/// The single numeric core of logic vectors: bits ↔ integer of any width as
/// <see cref="BigInteger"/>, signed (two's complement) or unsigned. <c>H</c>/<c>L</c> read as
/// <c>1</c>/<c>0</c>; any other metavalue makes the value unknown. A language's operators over
/// these numbers (VHDL's numeric_std: resize, shifts, integer arithmetic) live in its front-end
/// (<c>Interpreter.Vhdl.Semantics.NumericStd</c>, v3.3.1 C).
/// </summary>
public sealed partial class LogicVector
{
    /// <summary>
    /// The integer <paramref name="bits"/> (MSB first) stands for; false when it
    /// holds a metavalue (<c>U X Z W -</c>) or is empty.
    /// </summary>
    public static bool TryToInteger(string bits, bool signed, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (bits.Length == 0) return false;
        if (bits.Length <= 62)
        {
            // Common widths: accumulate in a long (no BigInteger arithmetic per bit).
            long acc = 0;
            foreach (char c in bits)
            {
                char b = IrLogic.Level(c);
                if (b == 'X') return false;
                acc = (acc << 1) | (b == '1' ? 1L : 0L);
            }
            if (signed && IrLogic.Level(bits[0]) == '1') acc -= 1L << bits.Length;
            value = acc;
            return true;
        }
        foreach (char c in bits)
        {
            char b = IrLogic.Level(c);
            if (b == 'X') return false;
            value = (value << 1) + (b == '1' ? 1 : 0);
        }
        if (signed && IrLogic.Level(bits[0]) == '1')
            value -= BigInteger.One << bits.Length;
        return true;
    }

    /// <summary><paramref name="value"/> as <paramref name="width"/> bits, two's complement, wrapped modulo 2^width.</summary>
    public static string FromInteger(BigInteger value, int width)
    {
        if (width <= 0) return string.Empty;
        if (width <= 64 && value >= long.MinValue && value <= long.MaxValue) return FromInteger((long)value, width);
        var modulus = BigInteger.One << width;
        var v = BigInteger.Remainder(value, modulus);
        if (v.Sign < 0) v += modulus;
        var sb = new StringBuilder(width);
        for (int i = width - 1; i >= 0; i--)
            sb.Append(((v >> i) & BigInteger.One).IsZero ? '0' : '1');
        return sb.ToString();
    }

    /// <summary><paramref name="value"/> as <paramref name="width"/> bits (two's complement, wrapped): the common, allocation-light case.</summary>
    public static string FromInteger(long value, int width) =>
        width <= 0 ? string.Empty
        : string.Create(width, value, static (chars, v) =>
        {
            for (int i = chars.Length - 1; i >= 0; i--, v >>= 1) chars[i] = (v & 1) == 1 ? '1' : '0';
        });
}
