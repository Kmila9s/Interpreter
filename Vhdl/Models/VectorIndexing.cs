using Parser.Models;
using Interpreter.Engine.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The single mapping from a VHDL index (or index range) to the characters
/// of a vector/array value string, used by every indexed read
/// (<see cref="DeferredIndex"/>, <see cref="DynamicIndex"/>) and every
/// indexed write (<see cref="AssignmentTarget"/>, the signal scheduler).
/// </summary>
/// <remarks>
/// Values are stored MSB-first: the character at offset 0 is the leftmost
/// element of the declared range. For a vector, one index is one bit; for an
/// array of vectors (<see cref="Variable.ElementSize"/> &gt; 1) one index is
/// one element slot of <c>ElementSize</c> characters. The declared range
/// (<see cref="Variable.IndexToOffset"/>) gives both <c>to</c> and
/// <c>downto</c> directions and non-zero bounds (<c>array (1 to N)</c>).
/// </remarks>
public static class VectorIndexing
{
    /// <summary>
    /// The engine-wide name of bit/element <paramref name="high"/> (<c>c_idx_4</c>)
    /// or of the range <paramref name="high"/>..<paramref name="low"/> (<c>c_idx_3_0</c>)
    /// of <paramref name="parent"/>: the value read by an indexed access and the
    /// net a bit-select read, a part-target write or a component actual meets on.
    /// </summary>
    public static string PartName(string parent, int high, int? low = null) =>
        low is int l ? $"{parent}_idx_{high}_{l}" : $"{parent}_idx_{high}";

    /// <summary>Storage span of element/bit <paramref name="index"/>, or null when it falls outside a value of <paramref name="length"/> characters.</summary>
    public static (int Start, int Width)? Element(Variable v, int index, int length)
    {
        int width = v.ElementSize > 1 ? v.ElementSize : 1;
        int units = width > 1 ? length / width : length;
        // An array without a recorded range keeps the legacy ascending slot
        // order (element k at slot k); vectors without one are downto-0.
        int slot = width > 1 && !v.HasDeclaredRange ? index : v.IndexToOffset(index, units);
        if (slot < 0 || slot >= units) return null;
        return (slot * width, width);
    }

    /// <summary>
    /// The span of element/bit <paramref name="index"/> computed at run time; an index outside the
    /// range is the run-time error GHDL reports (<c>index (6) out of bounds (3 downto 0)</c>).
    /// </summary>
    public static (int Start, int Width) ElementAtRunTime(Variable v, int index, int length) =>
        Element(v, index, length) ?? throw new SimulationRuntimeException(OutOfBounds(v, index, length));

    /// <summary>
    /// GHDL's text, then the object (v3.2.4 J): <c>index (6) out of bounds (3 downto 0) of "mem"</c>;
    /// when the declared range was not recorded, the range assumed says so.
    /// </summary>
    private static string OutOfBounds(Variable v, int index, int length)
    {
        string name = string.IsNullOrEmpty(v.Name) ? "the object" : $"\"{v.Name}\"";
        if (v.HasDeclaredRange) return $"index ({index}) out of bounds ({v.LeftBound} {(v.IsDownto ? "downto" : "to")} {v.RightBound}) of {name}";
        int units = v.ElementSize > 1 ? length / v.ElementSize : length;
        return $"index ({index}) out of bounds ({units - 1} downto 0) of {name} (its declared range was not recorded: {units} elements assumed)";
    }

    /// <summary>Storage span covering indices <paramref name="left"/>..<paramref name="right"/> (either direction), or null when either end is out of range.</summary>
    public static (int Start, int Width)? Range(Variable v, int left, int right, int length)
    {
        if (Element(v, left, length) is not { } a || Element(v, right, length) is not { } b) return null;
        int start = Math.Min(a.Start, b.Start);
        return (start, Math.Max(a.Start + a.Width, b.Start + b.Width) - start);
    }

    /// <summary>Number of characters a range of <paramref name="left"/>..<paramref name="right"/> occupies.</summary>
    public static int RangeWidth(Variable v, int left, int right) =>
        (Math.Abs(left - right) + 1) * (v.ElementSize > 1 ? v.ElementSize : 1);

    /// <summary>
    /// <paramref name="current"/> with the characters of <paramref name="span"/>
    /// (resolved by <see cref="ValuePath"/>) replaced by <paramref name="bits"/>
    /// (right-aligned: shorter values are zero-extended, longer ones keep their
    /// rightmost characters).
    /// </summary>
    public static string Write(Variable target, string current, (int Start, int Width) span, string bits)
    {
        int length = Math.Max(current.Length, target.Size);
        // Zero-extended like the engine's seeded values (LRM 'U' initial values: v3.1.5).
        if (current.Length < length) current = current.PadLeft(length, '0');
        bits = Fit(bits, span.Width);
        return string.Concat(current.AsSpan(0, span.Start), bits, current.AsSpan(span.Start + span.Width));
    }

    /// <summary>What a run does with a vector of another width (rule 26), as a diagnostic says it: <see cref="Fit"/>.</summary>
    public const string FitRule = "aligns the value to the right (truncated on the left or extended with '0')";

    /// <summary>What a run does with a vector written to one bit (rule 26), as a diagnostic says it.</summary>
    public const string RightmostBitRule = "keeps the value's rightmost (least significant) bit";

    /// <summary>Right-aligns <paramref name="bits"/> to <paramref name="width"/> (truncates on the left, zero-extends).</summary>
    public static string Fit(string bits, int width) =>
        bits.Length >= width ? bits[^width..] : bits.PadLeft(width, '0');
}
