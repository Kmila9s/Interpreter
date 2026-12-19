using Interpreter.Vhdl.Models;


namespace Interpreter.Engine;

/// <summary>
/// The choices a VCD writer makes that every writer must make alike (M4 from the UI, v3.2.7): the time unit
/// (<c>$timescale</c>, G103) and the identifier of each column. <see cref="SignalHistory.ExportToVcd"/> uses them; a
/// writer of the App (the waveform viewer's) uses them too, so both write the same file for the same values.
/// </summary>
public static class VcdFormat
{
    /// <summary>
    /// The unit of a dump whose instants are <paramref name="instantsFs"/> (femtoseconds): <c>1ps</c> when every instant
    /// is a whole picosecond, as GHDL writes it, else <c>1fs</c> (G103). <c>FsPerUnit</c> divides an instant into the unit.
    /// </summary>
    public static (string Unit, ulong FsPerUnit) Timescale(IEnumerable<ulong> instantsFs) =>
        instantsFs.All(t => t % (ulong)PhysicalTime.FsPerPs == 0) ? ("1ps", (ulong)PhysicalTime.FsPerPs) : ("1fs", 1UL);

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
