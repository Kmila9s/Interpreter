using System.Globalization;
using System.Numerics;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Ir;

/// <summary>The kind of an <see cref="IrValue"/>.</summary>
public enum IrValueKind : byte
{
    /// <summary>No value (an object never written and without a default).</summary>
    None,
    /// <summary>One IEEE 1164 value (<c>std_logic</c>).</summary>
    Logic,
    /// <summary>A vector of IEEE 1164 values (<see cref="LogicVector"/>): logic vectors, signed/unsigned, records and arrays of bits packed.</summary>
    Vector,
    /// <summary>An integer (64 bits; wider in <see cref="IrValue.Big"/>).</summary>
    Integer,
    /// <summary><c>boolean</c>.</summary>
    Boolean,
    /// <summary><c>real</c>.</summary>
    Real,
    /// <summary><c>time</c>, in femtoseconds.</summary>
    Time,
    /// <summary>An enumeration literal: its position and the type's literals.</summary>
    Enum,
    /// <summary>Any other value, kept as the exact text it is written as (strings, characters, forms not packed yet).</summary>
    Text,
}

/// <summary>
/// The value of a signal, variable or constant while simulating (v3.2.5): one immutable,
/// language-neutral value with equality by value (events are detected with it) and no boxing for
/// the scalar kinds. Its <see cref="ToString"/> is the text the value has always been written as
/// (VCD, traces, messages, the UI): <c>"1"</c>, <c>"0101"</c>, <c>"42"</c>, <c>"True"</c>, an
/// enumeration literal's name.
/// </summary>
public readonly struct IrValue : IEquatable<IrValue>
{
    private readonly long _scalar;     // Logic: StdLogic index; Integer/Time: value; Boolean: 0/1; Enum: position
    private readonly double _real;
    private readonly object? _ref;     // Vector: LogicVector; Integer beyond 64 bits: BigInteger; Enum: IReadOnlyList<string>; Text: string

    /// <summary>The kind of value.</summary>
    public IrValueKind Kind { get; }

    private IrValue(IrValueKind kind, long scalar = 0, double real = 0, object? reference = null)
    {
        Kind = kind; _scalar = scalar; _real = real; _ref = reference;
    }

    /// <summary>No value.</summary>
    public static IrValue None => default;

    /// <summary>One IEEE 1164 value; <paramref name="c"/> must be one of <c>UX01ZWLH-</c> (upper case).</summary>
    /// <exception cref="ArgumentException">The character is not a std_logic value.</exception>
    public static IrValue Logic(char c)
    {
        int i = StdLogic.Values.IndexOf(c);
        if (i < 0) throw new ArgumentException($"'{c}' is not a std_logic value (one of {StdLogic.Values})", nameof(c));
        return new(IrValueKind.Logic, i);
    }

    /// <summary>A vector.</summary>
    public static IrValue Vector(LogicVector v) => new(IrValueKind.Vector, reference: v ?? throw new ArgumentNullException(nameof(v)));

    /// <summary>An integer.</summary>
    public static IrValue Integer(long n) => new(IrValueKind.Integer, n);

    /// <summary>An integer of any width (kept in 64 bits when it fits).</summary>
    public static IrValue Integer(BigInteger n) =>
        n >= long.MinValue && n <= long.MaxValue ? Integer((long)n) : new(IrValueKind.Integer, reference: n);

    /// <summary>A boolean.</summary>
    public static IrValue Boolean(bool b) => new(IrValueKind.Boolean, b ? 1 : 0);

    /// <summary>A real.</summary>
    public static IrValue Real(double d) => new(IrValueKind.Real, real: d);

    /// <summary>A time, in femtoseconds.</summary>
    public static IrValue Time(long fs) => new(IrValueKind.Time, fs);

    /// <summary>The literal at <paramref name="position"/> of an enumeration type with <paramref name="literals"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The position is not one of the literals.</exception>
    public static IrValue Enum(int position, IReadOnlyList<string> literals)
    {
        ArgumentNullException.ThrowIfNull(literals);
        if ((uint)position >= (uint)literals.Count)
            throw new ArgumentOutOfRangeException(nameof(position), $"position {position} of an enumeration with {literals.Count} literals ({string.Join(", ", literals)})");
        return new(IrValueKind.Enum, position, reference: literals);
    }

    /// <summary>A value kept as its exact text.</summary>
    public static IrValue Text(string text) => new(IrValueKind.Text, reference: text ?? throw new ArgumentNullException(nameof(text)));

    /// <summary>The StdLogic index of a <see cref="IrValueKind.Logic"/> value.</summary>
    public byte LogicIndex => Kind == IrValueKind.Logic ? (byte)_scalar : throw Wrong(IrValueKind.Logic);

    /// <summary>The character of a <see cref="IrValueKind.Logic"/> value.</summary>
    public char LogicChar => StdLogic.Values[LogicIndex];

    /// <summary>The vector of a <see cref="IrValueKind.Vector"/> value.</summary>
    public LogicVector Bits => Kind == IrValueKind.Vector ? (LogicVector)_ref! : throw Wrong(IrValueKind.Vector);

    /// <summary>True for an <see cref="IrValueKind.Integer"/> value wider than 64 bits.</summary>
    public bool IsBig => Kind == IrValueKind.Integer && _ref is BigInteger;

    /// <summary>The value of an <see cref="IrValueKind.Integer"/> (in 64 bits) or <see cref="IrValueKind.Time"/> value.</summary>
    public long Int64 => Kind is IrValueKind.Integer or IrValueKind.Time && _ref is null ? _scalar
        : throw new InvalidOperationException($"internal: {Describe()} is not a 64-bit integer or time");

    /// <summary>The value of an <see cref="IrValueKind.Integer"/> value of any width.</summary>
    public BigInteger Big => Kind == IrValueKind.Integer ? _ref is BigInteger b ? b : _scalar : throw Wrong(IrValueKind.Integer);

    /// <summary>The value of a <see cref="IrValueKind.Boolean"/>.</summary>
    public bool Bool => Kind == IrValueKind.Boolean ? _scalar != 0 : throw Wrong(IrValueKind.Boolean);

    /// <summary>The value of a <see cref="IrValueKind.Real"/>.</summary>
    public double Double => Kind == IrValueKind.Real ? _real : throw Wrong(IrValueKind.Real);

    /// <summary>The position of an <see cref="IrValueKind.Enum"/> literal.</summary>
    public int EnumPosition => Kind == IrValueKind.Enum ? (int)_scalar : throw Wrong(IrValueKind.Enum);

    /// <summary>The literals of an <see cref="IrValueKind.Enum"/> value's type.</summary>
    public IReadOnlyList<string> EnumLiterals => Kind == IrValueKind.Enum ? (IReadOnlyList<string>)_ref! : throw Wrong(IrValueKind.Enum);

    private InvalidOperationException Wrong(IrValueKind expected) =>
        new($"internal: a {expected} value was expected, the value is {Describe()}");

    private string Describe() => $"{Kind} '{this}'";

    /// <summary>
    /// The text the value is written as: the value character(s) of logic values, the decimal form
    /// of integers and times (in fs), <c>True</c>/<c>False</c>, the literal's name, or the kept text.
    /// The forms are those of the engine's earlier boxed values written with the invariant culture
    /// (as the traces write them), so the VCD and traces do not change.
    /// </summary>
    public override string ToString() => Kind switch
    {
        IrValueKind.None => string.Empty,
        IrValueKind.Logic => StdLogic.Values[(int)_scalar].ToString(),
        IrValueKind.Vector => _ref!.ToString()!,
        IrValueKind.Integer => _ref is BigInteger b ? b.ToString(CultureInfo.InvariantCulture) : _scalar.ToString(CultureInfo.InvariantCulture),
        IrValueKind.Boolean => (_scalar != 0).ToString(),
        IrValueKind.Real => _real.ToString(CultureInfo.InvariantCulture),
        IrValueKind.Time => _scalar.ToString(CultureInfo.InvariantCulture),
        IrValueKind.Enum => ((IReadOnlyList<string>)_ref!)[(int)_scalar],
        _ => (string)_ref!,
    };

    /// <inheritdoc />
    public bool Equals(IrValue other) =>
        Kind == other.Kind && _scalar == other._scalar && _real.Equals(other._real) && Equals(_ref, other._ref);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is IrValue v && Equals(v);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Kind, _scalar, _real, _ref);

    /// <summary>Equality by value.</summary>
    public static bool operator ==(IrValue a, IrValue b) => a.Equals(b);

    /// <summary>Inequality by value.</summary>
    public static bool operator !=(IrValue a, IrValue b) => !a.Equals(b);
}
