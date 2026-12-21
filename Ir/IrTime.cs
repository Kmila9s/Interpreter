using System.Globalization;

namespace Interpreter.Ir;

/// <summary>
/// Simulated time as the user reads it (v3.3.1 G1b, out of the VHDL front-end): the time units in femtoseconds and an
/// instant written in the largest unit that holds it exactly. The engine's time is exact fs (<see cref="SimTime"/>).
/// </summary>
public static class IrTime
{
    /// <summary>Femtoseconds in a picosecond.</summary>
    public const long FsPerPs = 1_000;

    /// <summary>Femtoseconds in a nanosecond.</summary>
    public const long FsPerNs = 1_000_000;

    /// <summary>The time units in femtoseconds (fs to hr, as IEEE 1076 and GHDL name them; matched ignoring case).</summary>
    public static readonly IReadOnlyDictionary<string, long> UnitFs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
    {
        ["fs"] = 1, ["ps"] = FsPerPs, ["ns"] = FsPerNs, ["us"] = 1_000_000_000, ["ms"] = 1_000_000_000_000,
        ["sec"] = 1_000_000_000_000_000, ["min"] = 60_000_000_000_000_000, ["hr"] = 3_600_000_000_000_000_000,
    };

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
}
