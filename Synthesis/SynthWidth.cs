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
        IrTypeKind.Enum => s.EnumLiterals is { Count: > 1 } literals ? Bits(literals.Count - 1) : 1,
        _ => Math.Max(1, s.Width),
    };

    /// <summary>Bits to hold every integer of <c>low to high</c> (two's complement when <paramref name="low"/> is negative).</summary>
    public static int RangeBits(long low, long high) =>
        low >= 0 ? Bits(high) : Math.Max(Bits(Math.Max(high, 0)), Bits(-low - 1)) + 1;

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
    : Exception($"{construct} at line {line}: {reason}")
{
    public int Line { get; } = line;
    public string Construct { get; } = construct;
    public string Reason { get; } = reason;
}

/// <summary>A design whose netlist would exceed the synthesis budget (cells or loop iterations).</summary>
internal sealed class SynthesisBudgetExceeded(string message) : Exception(message);
