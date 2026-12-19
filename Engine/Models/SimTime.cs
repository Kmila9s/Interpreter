namespace Interpreter.Engine.Models;

/// <summary>
/// A moment of a run: an instant in femtoseconds and the delta cycle within it — the
/// one time key of the engine, its history and its signal attributes (v3.2.3). It orders
/// by instant, then by delta, so every delta of an instant comes before the next instant
/// however many deltas the instant takes.
/// </summary>
/// <param name="Fs">The instant, in femtoseconds since the start of the run.</param>
/// <param name="Delta">The delta cycle within the instant (0 = the first update at it).</param>
public readonly record struct SimTime(ulong Fs, int Delta) : IComparable<SimTime>
{
    /// <summary>
    /// The instant <paramref name="fs"/> after all its deltas: the moment a VCD sample or a
    /// waveform probe reads (the value the instant settles at).
    /// </summary>
    public static SimTime Settled(ulong fs) => new(fs, int.MaxValue);

    /// <inheritdoc/>
    public int CompareTo(SimTime other) => Fs != other.Fs ? Fs.CompareTo(other.Fs) : Delta.CompareTo(other.Delta);

    /// <summary>True when <paramref name="a"/> comes before <paramref name="b"/>.</summary>
    public static bool operator <(SimTime a, SimTime b) => a.CompareTo(b) < 0;

    /// <summary>True when <paramref name="a"/> comes after <paramref name="b"/>.</summary>
    public static bool operator >(SimTime a, SimTime b) => a.CompareTo(b) > 0;

    /// <summary>True when <paramref name="a"/> is not after <paramref name="b"/>.</summary>
    public static bool operator <=(SimTime a, SimTime b) => a.CompareTo(b) <= 0;

    /// <summary>True when <paramref name="a"/> is not before <paramref name="b"/>.</summary>
    public static bool operator >=(SimTime a, SimTime b) => a.CompareTo(b) >= 0;

    /// <inheritdoc/>
    public override string ToString() => $"{Fs} fs +{Delta}";
}
