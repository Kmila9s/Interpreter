using System.Globalization;
using Interpreter.Engine.Models;

namespace Interpreter.Ir;

/// <summary>
/// Reading values as numbers (v3.3.1 G1b, out of the VHDL front-end's <c>FieldCodec</c>/<c>HdlLiteral</c>): the integer of
/// a value, of a field's bits, an enumeration literal's position and an integer written as text. The single implementation
/// (the front-end calls it directly).
/// </summary>
public static class IrCodec
{
    /// <summary>Integer value of an evaluated operand: a number, a boolean (0/1) or decimal text (0 when none).</summary>
    public static long IntegerOf(object? value) => value switch
    {
        null => 0,
        int i => i,
        long l => l,
        bool b => b ? 1 : 0,
        IConvertible c when value is not string => Convert.ToInt64(c, CultureInfo.InvariantCulture),
        _ => long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : 0,
    };

    /// <summary>
    /// The integer of a packed value (v3.2.6 R3): its own for an integer or a time (fs), 0/1 for a boolean, a
    /// real rounded, anything else its text read as <see cref="IntegerOf(object?)"/> does (0 when none).
    /// </summary>
    public static long IntegerOf(IrValue? value) => value switch
    {
        null or { Kind: IrValueKind.None } => 0,
        { Kind: IrValueKind.Integer, IsBig: false } or { Kind: IrValueKind.Time } => value.Value.Int64,
        { Kind: IrValueKind.Boolean } => value.Value.Bool ? 1 : 0,
        { Kind: IrValueKind.Real } => Convert.ToInt64(value.Value.Double, CultureInfo.InvariantCulture),
        _ => IntegerOf(value.Value.ToString()),
    };

    /// <summary>The integer of a field's bits, two's complement when <paramref name="signed"/> (0 for a metavalue).</summary>
    public static long IntegerOfBits(string bits, bool signed) =>
        !bits.AsSpan().ContainsAnyExcept('0', '1') && LogicVector.TryToInteger(bits, signed, out var v) ? (long)v : 0;

    /// <summary>
    /// The value a field or element of class <paramref name="kind"/> holds in <paramref name="bits"/> (the one decoding of
    /// packed fields, v3.3.2 F): an integer (two's complement when <paramref name="signed"/>), a boolean (<c>"1"</c>), the
    /// enumeration literal at the bits' index (the bits when there is none), a real (its 64 IEEE 754 bits; 0 for a
    /// metavalue), or the bits as they are for any other class.
    /// </summary>
    public static object DecodeField(IrTypeKind kind, string bits, bool signed, IReadOnlyList<string>? literals) => kind switch
    {
        IrTypeKind.Integer => IntegerOfBits(bits, signed),
        IrTypeKind.Boolean => bits == "1",
        IrTypeKind.Enum => IntegerOfBits(bits, signed: false) is var index && literals is not null && index >= 0 && index < literals.Count
            ? literals[(int)index]
            : bits,
        IrTypeKind.Real => bits.Length == 64 && bits.All(c => c is '0' or '1') ? BitConverter.Int64BitsToDouble(Convert.ToInt64(bits, 2)) : 0.0,
        _ => bits,
    };

    /// <summary>
    /// Position of the literal <paramref name="value"/> in <paramref name="literals"/> by the language's rule
    /// (<see cref="IrNames.SameLiteral"/>; a raw number passes through), or 0.
    /// </summary>
    public static long EnumIndex(IReadOnlyList<string>? literals, object? value, IrNames names)
    {
        string text = value?.ToString() ?? string.Empty;
        literals ??= [];
        for (int i = 0; i < literals.Count; i++)
            if (names.SameLiteral(literals[i], text)) return i;
        return TryParseInt(text, out long raw) ? raw : 0;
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
}
