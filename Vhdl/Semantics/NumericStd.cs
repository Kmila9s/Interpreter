using System.Numerics;
using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// VHDL's operators over bit vectors as numbers (numeric_std, std_logic_arith, std_logic_signed/unsigned) and over
/// integers: resize, shifts and rotations by name, integer arithmetic with VHDL's rounding and signs, and the wrap to
/// <c>integer</c> (moved from <c>LogicVector</c> in v3.3.1 C: the engine's numeric core keeps only bits ↔ integer).
/// </summary>
internal static class NumericStd
{
    /// <summary>
    /// <paramref name="bits"/> resized to <paramref name="width"/> as numeric_std
    /// <c>resize</c>: unsigned zero-extends or keeps the rightmost bits; signed
    /// extends the sign, and when shrinking keeps the sign bit and the rightmost
    /// <c>width − 1</c> bits.
    /// </summary>
    public static string Resize(string bits, int width, Signedness signedness)
    {
        if (width <= 0) return string.Empty;
        if (bits.Length == 0) return new string('0', width);
        if (signedness == Signedness.Signed)
        {
            if (width >= bits.Length) return new string(bits[0], width - bits.Length) + bits;
            return bits[0] + bits[(bits.Length - width + 1)..];
        }
        return width >= bits.Length ? new string('0', width - bits.Length) + bits : bits[(bits.Length - width)..];
    }

    /// <summary>
    /// Shift (<c>sll srl sla sra</c>, <c>shift_left/right</c>) or rotate
    /// (<c>rol ror</c>, <c>rotate_left/right</c>) of <paramref name="bits"/> by
    /// <paramref name="count"/> positions. A shift by the length or more empties the
    /// vector (fill only); <c>shift_right</c> of a signed value and <c>sra</c> fill
    /// with the sign bit, <c>sla</c> with the rightmost bit; rotations wrap.
    /// A negative count shifts the other way.
    /// </summary>
    public static string Shift(string bits, string op, long count, Signedness signedness)
    {
        int n = bits.Length;
        if (n == 0) return bits;
        string o = op.ToLowerInvariant();
        if (count < 0)
        {
            count = -count;
            o = o switch
            {
                "sll" => "srl", "srl" => "sll", "sla" => "sra", "sra" => "sla",
                "rol" => "ror", "ror" => "rol",
                "shift_left" => "shift_right", "shift_right" => "shift_left",
                "rotate_left" => "rotate_right", "rotate_right" => "rotate_left",
                _ => o,
            };
        }
        bool left = o is "sll" or "sla" or "rol" or "shift_left" or "rotate_left";
        if (o is "rol" or "ror" or "rotate_left" or "rotate_right")
        {
            int k = (int)(count % n);
            return left ? bits[k..] + bits[..k] : bits[(n - k)..] + bits[..(n - k)];
        }
        char fill = o switch
        {
            "sra" => bits[0],
            "sla" => bits[^1],
            "shift_right" when signedness == Signedness.Signed => bits[0],
            _ => '0',
        };
        int s = (int)Math.Min(count, n);
        return left ? bits[s..] + new string(fill, s) : new string(fill, s) + bits[..(n - s)];
    }

    /// <summary>
    /// <paramref name="a"/> <paramref name="op"/> <paramref name="b"/> on integers:
    /// <c>+ - * / mod rem **</c> with VHDL's rounding and signs (division by zero
    /// is the run-time error of <see cref="IntegerArithmetic"/>).
    /// </summary>
    public static BigInteger Apply(string op, BigInteger a, BigInteger b) => op.ToLowerInvariant() switch
    {
        "+" => a + b,
        "-" => a - b,
        "*" => a * b,
        "/" => b.IsZero ? throw new SimulationRuntimeException(IntegerArithmetic.DivisionByZero) : BigInteger.Divide(a, b),
        "rem" => b.IsZero ? throw new SimulationRuntimeException(IntegerArithmetic.DivisionByZero) : BigInteger.Remainder(a, b),
        "mod" => b.IsZero ? throw new SimulationRuntimeException(IntegerArithmetic.DivisionByZero) : Mod(a, b),
        "**" => b.Sign < 0 ? BigInteger.Zero : BigInteger.Pow(a, (int)b),
        _ => BigInteger.Zero,
    };

    private static BigInteger Mod(BigInteger a, BigInteger b)
    {
        var r = BigInteger.Remainder(a, b);
        return !r.IsZero && (r.Sign < 0) != (b.Sign < 0) ? r + b : r;
    }

    /// <summary>
    /// <paramref name="value"/> as a VHDL <c>integer</c>: GHDL does not check the
    /// base type, so a result outside 32 bits wraps (<c>integer'high + 1</c> =
    /// <c>integer'low</c>).
    /// </summary>
    public static int ToInt32(BigInteger value) => (int)(uint)(value & uint.MaxValue);
}
