using System.Numerics;
using Parser.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Engine.Models;

/// <summary>
/// A packed, immutable vector of IEEE 1164 values (v3.2.5): two bit planes in the Verilog
/// <c>aval/bval</c> form for the four common states (<c>0</c> = 00, <c>1</c> = 10, <c>Z</c> = 01,
/// <c>X</c> = 11), and a table with one value per element only while some element is <c>U</c>,
/// <c>W</c>, <c>L</c>, <c>H</c> or <c>-</c> (it is dropped as soon as none is). Element 0 is the
/// rightmost value (the least significant bit); the text form is the values left to right, as
/// VHDL writes them. Equality is by value (the engine detects events with it) and nothing changes
/// a vector once built, so history, drivers and frames can share it.
/// </summary>
public sealed partial class LogicVector : IEquatable<LogicVector>
{
    // Index of each value in StdLogic.Values ("UX01ZWLH-").
    private const byte U = 0, X = 1, Zero = 2, One = 3, Z = 4, W = 5, L = 6, H = 7, DontCare = 8;

    private readonly ulong[] _aval;
    private readonly ulong[] _bval;
    private readonly byte[]? _table;   // one StdLogic index per element (element 0 first), or null

    /// <summary>The number of elements.</summary>
    public int Width { get; }

    private LogicVector(int width, ulong[] aval, ulong[] bval, byte[]? table)
    {
        Width = width; _aval = aval; _bval = bval; _table = table;
    }

    /// <summary>True when every element is <c>0</c> or <c>1</c> (no metavalue, no weak value).</summary>
    public bool IsBinary
    {
        get
        {
            if (_table is not null) return false;
            foreach (ulong b in _bval) if (b != 0) return false;
            return true;
        }
    }

    /// <summary>The StdLogic index (<c>UX01ZWLH-</c>) of element <paramref name="k"/> (0 = rightmost).</summary>
    public byte IndexAt(int k)
    {
        if ((uint)k >= (uint)Width) throw new ArgumentOutOfRangeException(nameof(k), $"element {k} of a {Width}-element vector");
        if (_table is not null) return _table[k];
        int word = k >> 6, bit = k & 63;
        int a = (int)((_aval[word] >> bit) & 1), b = (int)((_bval[word] >> bit) & 1);
        return (a, b) switch { (0, 0) => Zero, (1, 0) => One, (0, 1) => Z, _ => X };
    }

    /// <summary>The value of element <paramref name="k"/> as its character (0 = rightmost).</summary>
    public char At(int k) => StdLogic.Values[IndexAt(k)];

    /// <summary>
    /// The vector written <paramref name="text"/> (left to right, upper-case <c>UX01ZWLH-</c>);
    /// false for an empty text or any other character (a lower-case value is not normalized here:
    /// the text form must read back exactly).
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> text, out LogicVector vector)
    {
        vector = null!;
        int n = text.Length;
        if (n == 0) return false;
        var indices = new byte[n];
        for (int k = 0; k < n; k++)
        {
            int i = StdLogic.Values.IndexOf(text[n - 1 - k]);
            if (i < 0) return false;
            indices[k] = (byte)i;
        }
        vector = FromIndices(indices);
        return true;
    }

    /// <summary>The vector written <paramref name="text"/>; see <see cref="TryParse"/>.</summary>
    /// <exception cref="FormatException">A character is not one of the nine upper-case values.</exception>
    public static LogicVector Parse(string text) =>
        TryParse(text, out var v) ? v
        : throw new FormatException($"'{text}' is not a std_logic vector: each character must be one of {StdLogic.Values}");

    /// <summary>A vector of the given StdLogic indices (element 0 first); the array is not kept.</summary>
    public static LogicVector FromIndices(ReadOnlySpan<byte> indices)
    {
        int n = indices.Length, words = Math.Max(1, (n + 63) >> 6);
        var aval = new ulong[words];
        var bval = new ulong[words];
        bool weak = false;
        for (int k = 0; k < n; k++)
        {
            byte i = indices[k];
            if (i > DontCare) throw new ArgumentOutOfRangeException(nameof(indices), $"element {k}: {i} is not a StdLogic index (0..8)");
            ulong mask = 1UL << (k & 63);
            switch (i)
            {
                case One: aval[k >> 6] |= mask; break;
                case Z: bval[k >> 6] |= mask; break;
                case X: aval[k >> 6] |= mask; bval[k >> 6] |= mask; break;
                case Zero: break;
                default: weak = true; aval[k >> 6] |= mask; bval[k >> 6] |= mask; break; // planes read as X
            }
        }
        return new LogicVector(n, aval, bval, weak ? indices.ToArray() : null);
    }

    /// <summary>
    /// <paramref name="value"/> as <paramref name="width"/> bits (two's complement, wrapped modulo
    /// 2^width), as numeric_std <c>to_unsigned</c>/<c>to_signed</c> lay it out.
    /// </summary>
    public static LogicVector OfInteger(BigInteger value, int width)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), $"a vector needs at least one element (asked {width})");
        int words = (width + 63) >> 6;
        var aval = new ulong[words];
        var modulus = BigInteger.One << width;
        var v = BigInteger.Remainder(value, modulus);
        if (v.Sign < 0) v += modulus;
        for (int w = 0; w < words; w++)
        {
            aval[w] = (ulong)(v & ulong.MaxValue);
            v >>= 64;
        }
        if ((width & 63) != 0) aval[^1] &= (1UL << (width & 63)) - 1;
        return new LogicVector(width, aval, new ulong[words], null);
    }

    /// <summary>
    /// The integer the vector stands for, signed (two's complement) or unsigned; <c>H</c>/<c>L</c>
    /// read as <c>1</c>/<c>0</c>; false when an element is a metavalue (<c>U X Z W -</c>).
    /// </summary>
    public bool TryToInteger(Signedness signedness, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (_table is null)
        {
            foreach (ulong b in _bval) if (b != 0) return false;
            for (int w = _aval.Length - 1; w >= 0; w--) value = (value << 64) | _aval[w];
        }
        else
        {
            for (int k = Width - 1; k >= 0; k--)
            {
                char b = StdLogic.ToX01(StdLogic.Values[_table[k]]);
                if (b == 'X') return false;
                value = (value << 1) | (b == '1' ? BigInteger.One : BigInteger.Zero);
            }
        }
        if (signedness == Signedness.Signed && Width > 0 && StdLogic.ToX01(At(Width - 1)) == '1')
            value -= BigInteger.One << Width;
        return true;
    }

    /// <summary>The element-wise <paramref name="op"/> (an IEEE 1164 table) of two vectors of the same width.</summary>
    /// <exception cref="ArgumentException">The widths differ.</exception>
    public static LogicVector Zip(LogicVector a, LogicVector b, Func<char, char, char> op)
    {
        if (a.Width != b.Width)
            throw new ArgumentException($"element-wise operation on vectors of different widths ({a.Width} and {b.Width})");
        var r = new byte[a.Width];
        for (int k = 0; k < r.Length; k++) r[k] = (byte)StdLogic.Values.IndexOf(op(a.At(k), b.At(k)));
        return FromIndices(r);
    }

    /// <summary>The element-wise <paramref name="op"/> (an IEEE 1164 table) of one vector.</summary>
    public LogicVector Map(Func<char, char> op)
    {
        var r = new byte[Width];
        for (int k = 0; k < r.Length; k++) r[k] = (byte)StdLogic.Values.IndexOf(op(At(k)));
        return FromIndices(r);
    }

    /// <summary>The values left to right (<c>"01UX"</c>), the form VHDL and the VCD write.</summary>
    public override string ToString() =>
        string.Create(Width, this, static (chars, v) =>
        {
            for (int i = 0; i < chars.Length; i++) chars[i] = v.At(chars.Length - 1 - i);
        });

    /// <inheritdoc />
    public bool Equals(LogicVector? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other.Width != Width) return false;
        if ((_table is null) != (other._table is null)) return false;
        if (_table is not null) return _table.AsSpan().SequenceEqual(other._table);
        return _aval.AsSpan().SequenceEqual(other._aval) && _bval.AsSpan().SequenceEqual(other._bval);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is LogicVector v && Equals(v);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Width);
        if (_table is not null) h.AddBytes(_table);
        else
        {
            foreach (ulong a in _aval) h.Add(a);
            foreach (ulong b in _bval) h.Add(b);
        }
        return h.ToHashCode();
    }
}
