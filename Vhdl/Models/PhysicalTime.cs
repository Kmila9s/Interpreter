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
    public const long FsPerNs = Ir.IrTime.FsPerNs;

    /// <summary>Femtoseconds in a picosecond.</summary>
    public const long FsPerPs = Ir.IrTime.FsPerPs;

    /// <summary>Time units in femtoseconds (the single table: <see cref="Ir.IrTime.UnitFs"/>).</summary>
    public static IReadOnlyDictionary<string, long> UnitFs => Ir.IrTime.UnitFs;

    /// <summary>True when <paramref name="token"/> is a time unit.</summary>
    public static bool IsUnit(string token) => UnitFs.ContainsKey(token);

    /// <summary>True for a value of type <c>time</c>.</summary>
    public static bool IsTime(Variable v) => IsTimeMark(v.TypeMark);

    /// <summary>True for the type mark of <c>time</c>.</summary>
    public static bool IsTimeMark(string? typeMark) => string.Equals(typeMark, TypeMark, StringComparison.OrdinalIgnoreCase);

    /// <summary>What a binary operator over times gives (<see cref="ResultOf"/>).</summary>
    public enum OperatorResult { NotTime, Time, Integer }

    /// <summary>
    /// The one table of operators over times (LRM 9.2, v3.3.3 N6): <c>t ± t</c>, <c>t × n</c>, <c>n × t</c>, <c>t / n</c>,
    /// <c>t mod t</c> and <c>t rem t</c> are times and <c>t / t</c> a universal integer. A sign (<c>-t</c>, compiled
    /// <c>0 - t</c>) is a time too, which is why <c>±</c> asks for either operand. <paramref name="left"/> and
    /// <paramref name="right"/> say which operands are times.
    /// </summary>
    public static OperatorResult ResultOf(string op, bool left, bool right) => op switch
    {
        "+" or "-" or "*" when left || right => OperatorResult.Time,
        "/" when left && right => OperatorResult.Integer,
        "/" when left => OperatorResult.Time,
        "mod" or "rem" when left => OperatorResult.Time,
        _ => OperatorResult.NotTime,
    };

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
    public static string Readable(ulong fs) => Ir.IrTime.Readable(fs);

    /// <summary>An instant as GHDL prints it in its messages (<see cref="Ir.IrTime.Ghdl"/>).</summary>
    public static string Ghdl(ulong fs) => Ir.IrTime.Ghdl(fs);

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
