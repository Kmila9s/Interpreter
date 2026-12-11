using Interpreter.Ir;

namespace Interpreter.Synthesis;

/// <summary>
/// How many bits an object takes in the netlist (v3.2.4 G): the one width rule of synthesis and
/// resources. A logic value, bit or boolean is 1; a vector its width; an integer the bits of its
/// declared range (32 when it has none, as GHDL); an enumeration ceil(log2 n); anything else its
/// declared width (1 when unknown).
/// </summary>
internal static class SynthWidth
{
    /// <summary>The bits of <paramref name="s"/>.</summary>
    public static int Of(IrSignal s) => s.Type switch
    {
        IrTypeKind.Logic or IrTypeKind.Bit or IrTypeKind.Boolean => 1,
        IrTypeKind.Integer => s.ValueRange is { } v ? RangeBits(v.Low, v.High)
            : s.Range is { } r ? RangeBits(Math.Min(r.Left, r.Right), Math.Max(r.Left, r.Right)) : 32,
        IrTypeKind.Enum => Enum(s.EnumLiterals),
        _ => Math.Max(1, s.Width),
    };

    /// <summary>Whether the integer <paramref name="s"/> takes negative values (two's complement); true without a range, as GHDL's integer.</summary>
    public static bool IsSigned(IrSignal s) =>
        s.ValueRange is { } v ? v.Low < 0 : s.Range is { } r ? Math.Min(r.Left, r.Right) < 0 : true;

    /// <summary>Bits to hold every integer of <c>low to high</c> (two's complement when <paramref name="low"/> is negative).</summary>
    public static int RangeBits(long low, long high) =>
        low >= 0 ? Bits(high) : Math.Max(Bits(Math.Max(high, 0)), Bits(-low - 1)) + 1;

    /// <summary>
    /// The width of the element <paramref name="selectors"/> names when it is one element of the array
    /// <paramref name="s"/> wider than a bit (<c>3</c> or <c>3:3</c>); null for a bit, a slice or a field.
    /// </summary>
    public static int? ElementOf(IrSignal s, string selectors)
    {
        if (s.ElementWidth <= 1) return null;
        var bounds = selectors.Split(':');
        return bounds.Length <= 2 && bounds.All(b => long.TryParse(b, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
            && bounds[0] == bounds[^1] ? s.ElementWidth : null;
    }

    /// <summary>
    /// The attributes of a slice or an insert (<paramref name="op"/>) of <paramref name="selectors"/> of <paramref name="s"/>:
    /// <c>Range</c> as the source writes it and, for one element of an array, <c>Element</c> (its width): the element's
    /// bits in the whole value are the index-th group of that many.
    /// </summary>
    public static Dictionary<string, string> PartAttributes(string op, string selectors, IrSignal s)
    {
        var attrs = new Dictionary<string, string> { ["Op"] = op, ["Range"] = selectors };
        if (ElementOf(s, selectors) is int width) attrs["Element"] = width.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return attrs;
    }

    /// <summary>The bits of a value of the enumeration whose literals are <paramref name="literals"/>: ceil(log2 n), 1 when unknown.</summary>
    public static int Enum(IReadOnlyList<string>? literals) => literals is { Count: > 1 } ? Bits(literals.Count - 1) : 1;

    /// <summary>Bits of the unsigned value <paramref name="max"/> (1 for 0).</summary>
    public static int Bits(long max)
    {
        int bits = 1;
        while (bits < 63 && (1L << bits) <= max) bits++;
        return bits;
    }
}

/// <summary>A construct synthesis does not turn into cells: the process becomes a black box with this reason.</summary>
internal sealed class SynthesisUnsupported(int line, string construct, string reason)
    : Exception($"{construct} at line {line}: {reason}");

/// <summary>A design whose netlist would exceed the synthesis budget (cells or loop iterations).</summary>
internal sealed class SynthesisBudgetExceeded(string message) : Exception(message);
