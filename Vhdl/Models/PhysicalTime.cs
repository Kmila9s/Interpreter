using System.Globalization;
using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// VHDL's physical type <c>time</c>: values are integers of femtoseconds (the
/// primary unit, as in GHDL), held in a <c>long</c> with type mark <c>time</c>.
/// The single table of time units and the single place time values are made.
/// </summary>
public static class PhysicalTime
{
    /// <summary>The type mark of time values.</summary>
    public const string TypeMark = "time";

    /// <summary>Femtoseconds in a nanosecond.</summary>
    public const long FsPerNs = 1_000_000;

    /// <summary>Femtoseconds in a picosecond.</summary>
    public const long FsPerPs = 1_000;

    /// <summary>Time units in femtoseconds.</summary>
    public static readonly IReadOnlyDictionary<string, long> UnitFs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
    {
        ["fs"] = 1, ["ps"] = FsPerPs, ["ns"] = FsPerNs, ["us"] = 1_000_000_000, ["ms"] = 1_000_000_000_000,
        ["sec"] = 1_000_000_000_000_000, ["min"] = 60_000_000_000_000_000, ["hr"] = 3_600_000_000_000_000_000,
    };

    /// <summary>True when <paramref name="token"/> is a time unit.</summary>
    public static bool IsUnit(string token) => UnitFs.ContainsKey(token);

    /// <summary>True for a value of type <c>time</c>.</summary>
    public static bool IsTime(Variable v) => IsTimeMark(v.TypeMark);

    /// <summary>True for the type mark of <c>time</c>.</summary>
    public static bool IsTimeMark(string? typeMark) => string.Equals(typeMark, TypeMark, StringComparison.OrdinalIgnoreCase);

    /// <summary>A time value of <paramref name="fs"/> femtoseconds.</summary>
    public static Variable Value(long fs, string name = "Time") =>
        new(name, fs, Constants.DATATYPES.INTEGER) { TypeMark = TypeMark, IsConstant = true };

    /// <summary>The physical literal <c>quantity unit</c> (<c>10 ns</c>, <c>2.5 us</c>) in femtoseconds; false when it is not one.</summary>
    public static bool TryLiteral(string quantity, string unit, out long fs)
    {
        fs = 0;
        if (!UnitFs.TryGetValue(unit, out long scale)) return false;
        if (long.TryParse(quantity.Replace("_", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out long q)) { fs = q * scale; return true; }
        if (double.TryParse(quantity.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) { fs = (long)Math.Round(d * scale); return true; }
        return false;
    }

    /// <summary>
    /// <paramref name="fs"/> in the largest unit that holds it exactly (<c>4 ns</c>,
    /// <c>500 ps</c>, <c>3 fs</c>; <c>0 fs</c>): the instant in a message for the user.
    /// </summary>
    public static string Readable(ulong fs) => fs == 0 ? "0 fs" : InLargestUnit(fs, UnitFs["hr"], " ");

    /// <summary>
    /// An instant as GHDL prints it in its messages (<c>@20ns</c>, <c>@1500ps</c>, <c>@0ms</c>):
    /// the largest unit up to seconds that divides it exactly, without a space.
    /// </summary>
    public static string Ghdl(ulong fs) => fs == 0 ? "0ms" : InLargestUnit(fs, UnitFs["sec"], "");

    private static readonly (string Unit, long Scale)[] UnitsDescending =
        [.. UnitFs.OrderByDescending(u => u.Value).Select(u => (u.Key, u.Value))];

    /// <summary>A non-zero <paramref name="fs"/> in the largest unit up to <paramref name="maxScale"/> that divides it exactly.</summary>
    private static string InLargestUnit(ulong fs, long maxScale, string separator)
    {
        foreach (var (unit, scale) in UnitsDescending)
            if (scale <= maxScale && fs % (ulong)scale == 0)
                return $"{(fs / (ulong)scale).ToString(CultureInfo.InvariantCulture)}{separator}{unit}";
        return $"{fs.ToString(CultureInfo.InvariantCulture)}{separator}fs";
    }

    /// <summary><c>time'image</c>: GHDL prints the value in its primary unit (<c>15000000 fs</c>).</summary>
    public static string Image(long fs) => $"{fs.ToString(CultureInfo.InvariantCulture)} fs";

    /// <summary>Femtoseconds of a time value (a number, or an integer object); false when it is not one.</summary>
    public static bool TryFs(object? value, out long fs)
    {
        switch (value)
        {
            case long l: fs = l; return true;
            case int i: fs = i; return true;
        }
        return long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out fs);
    }
}
