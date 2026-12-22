using Interpreter.Ir;


namespace Interpreter.Engine;

/// <summary>
/// The choices a VCD writer makes that every writer must make alike (M4 from the UI, v3.2.7): the time unit
/// (<c>$timescale</c>, G103), the identifier of each column and, since v3.3.2 C, how a value and a range are written.
/// <see cref="SignalHistory.ExportToVcd"/> uses them; a writer of the App (the waveform viewer's) uses them too, so both
/// write the same file for the same values.
/// </summary>
public static class VcdFormat
{
    /// <summary>
    /// The unit of a dump whose instants are <paramref name="instantsFs"/> (femtoseconds): <c>1ps</c> when every instant
    /// is a whole picosecond, as GHDL writes it, else <c>1fs</c> (G103). <c>FsPerUnit</c> divides an instant into the unit.
    /// </summary>
    public static (string Unit, ulong FsPerUnit) Timescale(IEnumerable<ulong> instantsFs) =>
        instantsFs.All(t => t % (ulong)IrTime.FsPerPs == 0) ? ("1ps", (ulong)IrTime.FsPerPs) : ("1fs", 1UL);

    /// <summary>A declared range as it follows a vector's name, GHDL's way (v3.3.2 C): <c>[7:0]</c>, <c>[0:3]</c>, <c>[8:-23]</c>.</summary>
    public static string Range(IrRange range) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[{range.Left}:{range.Right}]");

    /// <summary>An integer as GHDL dumps it: <c>b</c>, the shortest binary (32-bit two's complement when negative) and a space.</summary>
    public static string Integer(long n)
    {
        string bits = n < 0 ? Models.LogicVector.FromInteger(n, 32) : Convert.ToString(n, 2);
        return $"b{bits} ";
    }

    /// <summary>A real as GHDL dumps it: <c>r</c>, <see cref="RealText"/> and a space.</summary>
    public static string Real(double d) => $"r{RealText(d)} ";

    /// <summary>
    /// A real's digits as GHDL writes them (v3.2.5 E): the shortest digits that read back to the same double, in
    /// scientific form <c>d.ddd</c> with the exponent written only when it is not 0
    /// (<c>2.75</c>, <c>1.23456789e5</c>, <c>1.0e-1</c>, <c>-1.7976931348623157e308</c>, <c>0.0</c>, <c>-0.0</c>). The same text
    /// GHDL gives a real's <c>'image</c>, <c>to_string</c> and textio <c>write</c> (v3.3.2 D, H7).
    /// </summary>
    public static string RealText(double d)
    {
        if (d == 0) return double.IsNegative(d) ? "-0.0" : "0.0";
        string r = Math.Abs(d).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        int exponent = 0, e = r.IndexOfAny(['E', 'e']);
        if (e >= 0) { exponent = int.Parse(r[(e + 1)..], System.Globalization.CultureInfo.InvariantCulture); r = r[..e]; }
        int dot = r.IndexOf('.');
        string whole = dot < 0 ? r : r[..dot], all = whole + (dot < 0 ? string.Empty : r[(dot + 1)..]);
        int lead = all.Length - all.TrimStart('0').Length;
        string digits = all.Trim('0');
        int exp10 = exponent + whole.Length - 1 - lead;
        string mantissa = digits[0] + "." + (digits.Length > 1 ? digits[1..] : "0");
        return (d < 0 ? "-" : string.Empty) + mantissa + (exp10 != 0 ? "e" + exp10.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
    }

    /// <summary>A logic value of <paramref name="width"/> bits as VCD writes it (a boolean as one bit); none is all <c>x</c>.</summary>
    public static string Bits(IrValue? value, int width) => value switch
    {
        null or { Kind: IrValueKind.None } => Bits((string?)null, width),
        { Kind: IrValueKind.Boolean } => value.Value.Bool ? "1" : "0",
        _ => Bits(value.Value.ToString(), width),
    };

    /// <summary>
    /// A logic value's text (null: none) as VCD bits: one character for one bit, else <c>b</c>, the bits and a space. The nine
    /// states are written as they are (upper case, like GHDL); anything else is unknown (<c>X</c>).
    /// </summary>
    public static string Bits(string? valueStr, int width)
    {
        if (valueStr == null)
            return width == 1 ? "x" : $"b{new string('x', width)} ";
        static char Bit(char c) => IrLogic.IsState(c) ? IrLogic.Norm(c) : 'X';
        if (width == 1)
            return valueStr.Length == 1 ? Bit(valueStr[0]).ToString()
                // A boolean is dumped as one bit, like GHDL (false → 0, true → 1).
                : bool.TryParse(valueStr, out bool flag) ? (flag ? "1" : "0")
                : "X";
        return string.Create(valueStr.Length + 2, valueStr, static (r, src) =>
        {
            r[0] = 'b';
            for (int i = 0; i < src.Length; i++) r[i + 1] = Bit(src[i]);
            r[^1] = ' ';
        });
    }

    /// <summary>
    /// The identifier of column <paramref name="index"/> (0, 1, …): printable ASCII from <c>!</c> to <c>~</c>, a base-94
    /// numeral of as many characters as it takes.
    /// </summary>
    public static string Id(int index)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index), index, "a VCD column index is 0 or more");
        const int first = 33, digits = 94;   // '!' … '~'
        var result = new System.Text.StringBuilder();
        while (true)
        {
            result.Insert(0, (char)(first + index % digits));
            index = index / digits - 1;
            if (index < 0) return result.ToString();
        }
    }
}
