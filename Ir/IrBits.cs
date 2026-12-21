namespace Interpreter.Ir;

/// <summary>
/// Bit strings as the run keeps a vector's value (characters left to right): fitting a value to a width and writing a
/// part (v3.3.1 D, out of <c>VectorIndexing</c>, so the engine's scheduler drives parts without the front-end's objects).
/// </summary>
public static class IrBits
{
    /// <summary>Right-aligns <paramref name="bits"/> to <paramref name="width"/> (truncates on the left, zero-extends).</summary>
    public static string Fit(string bits, int width) =>
        bits.Length >= width ? bits[^width..] : bits.PadLeft(width, '0');

    /// <summary>
    /// <paramref name="current"/> (zero-extended to <paramref name="width"/> when shorter) with the characters of
    /// <paramref name="span"/> replaced by <paramref name="bits"/>, fitted to the span (<see cref="Fit"/>).
    /// </summary>
    public static string Splice(string current, int width, (int Start, int Width) span, string bits)
    {
        int length = Math.Max(current.Length, width);
        // Zero-extended like the engine's seeded values (LRM 'U' initial values: v3.1.5).
        if (current.Length < length) current = current.PadLeft(length, '0');
        bits = Fit(bits, span.Width);
        return string.Concat(current.AsSpan(0, span.Start), bits, current.AsSpan(span.Start + span.Width));
    }
}
