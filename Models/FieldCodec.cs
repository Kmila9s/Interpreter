using System.Globalization;
using Interpreter.Services;
using Parser.Models;

namespace Interpreter.Models;

/// <summary>
/// The single value↔bits encoding of record fields (<see cref="FieldSlot"/>):
/// logic/vectors as stored, integers in binary (two's complement when signed),
/// enumerations by literal index, booleans as one bit. Used by field reads and
/// writes, record aggregates, default values and the VCD writer.
/// </summary>
public static class FieldCodec
{
    /// <summary>
    /// Default bits of a record: <c>'U'</c> for logic/vector fields and zero
    /// for integer/enum/boolean fields — the same values Kmila gives scalar
    /// objects of those types today (LRM <c>'left</c> values arrive with the
    /// initial-value policy, v3.1.5).
    /// </summary>
    public static string DefaultBits(RecordLayout layout, bool numericIsBit) =>
        string.Concat(layout.Fields.Select(f => DefaultBits(f, numericIsBit)));

    /// <summary>Default bits of one field (see <see cref="DefaultBits(RecordLayout, bool)"/>).</summary>
    public static string DefaultBits(FieldSlot field, bool numericIsBit) => field.Kind switch
    {
        FieldKind.Record => DefaultBits(field.Shape.Layout!, numericIsBit),
        FieldKind.Vector when field.Shape.ElementShape?.Layout is { } element =>
            string.Concat(Enumerable.Repeat(DefaultBits(element, numericIsBit), field.Width / Math.Max(element.Width, 1))),
        FieldKind.Logic or FieldKind.Vector => new string(LogicLeft(field.Shape, numericIsBit), field.Width),
        // An element of an array of integers or reals (G129) starts at its type's 'left, as GHDL;
        // a record's integer field keeps 0 (the value Kmila gives it since v3.1.2).
        FieldKind.Integer when field.Name.Length == 0 => IntegerBits(field.Shape.ScalarRange?.Low ?? int.MinValue, field.Width),
        FieldKind.Real => RealBits(double.MinValue),
        _ => new string('0', field.Width),
    };

    /// <summary>
    /// <c>T'left</c> of each logic element of an object, element or field of <paramref name="shape"/>: its
    /// innermost element's type decides (<c>'0'</c> over <c>bit</c>/<c>boolean</c>, <c>'U'</c> over std_ulogic; G146).
    /// </summary>
    /// <param name="numericIsBit">True when the load reads <c>signed</c>/<c>unsigned</c> from numeric_bit (<see cref="Services.PackageRegistry.NumericIsBit"/>).</param>
    public static char LogicLeft(Variable shape, bool numericIsBit)
    {
        while (shape.ElementShape is { } element && !ReferenceEquals(element, shape)) shape = element;
        return TypeMarks.LogicLeft(shape.TypeMark, shape.Type, numericIsBit);
    }

    /// <summary>Encodes <paramref name="value"/> as the <see cref="FieldSlot.Width"/> characters of <paramref name="field"/>.</summary>
    public static string Encode(FieldSlot field, object? value) => field.Kind switch
    {
        FieldKind.Integer => IntegerBits(IntegerOf(value), field.Width),
        FieldKind.Boolean => Truth.Of(value) ? "1" : "0",
        FieldKind.Enum => IntegerBits(EnumIndex(field.Shape.EnumLiterals, value), field.Width),
        FieldKind.Real => RealBits(value switch
        {
            double d => d,
            null => 0.0,
            _ => double.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
                     System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) ? parsed : 0.0,
        }),
        _ => VectorIndexing.Fit(LogicBits(value, field.Width), field.Width),
    };

    // The 64 bits of a double, most significant first.
    private static string RealBits(double d) => Convert.ToString(BitConverter.DoubleToInt64Bits(d), 2).PadLeft(64, '0');

    /// <summary>
    /// The slot of one element of <paramref name="array"/> when its elements are integers, enumeration
    /// literals, booleans or reals (G129): read and written through this codec, like a record field;
    /// null for arrays of bits, vectors and records (their elements are stored as they are).
    /// </summary>
    public static FieldSlot? ElementSlot(Variable array) => ElementSlot(array.ElementShape, array.ElementSize);

    /// <summary><see cref="ElementSlot(Variable)"/> of an element of shape <paramref name="element"/> and <paramref name="width"/> characters.</summary>
    public static FieldSlot? ElementSlot(Variable? element, int width)
    {
        if (element is not { Layout: null, ElementSize: <= 1, Dimensions: 0 } e || width <= 1) return null;
        if (e.EnumLiterals is not null || e.EnumTypeName is not null) return new FieldSlot(string.Empty, 0, width, FieldKind.Enum, e);
        if (string.Equals(e.TypeMark, "real", StringComparison.OrdinalIgnoreCase)) return new FieldSlot(string.Empty, 0, width, FieldKind.Real, e);
        return e.Type switch
        {
            Constants.DATATYPES.INTEGER or Constants.DATATYPES.NATURAL =>
                new FieldSlot(string.Empty, 0, width, FieldKind.Integer, e, Signed: (e.ScalarRange?.Low ?? -1) < 0),
            _ => null,
        };
    }

    /// <summary>
    /// Reads the field's characters back as a typed value: <c>INTEGER</c>
    /// (number or enum literal), <c>BOOLEAN</c>, or the bits as
    /// <c>STD_LOGIC</c>/<c>STD_LOGIC_VECTOR</c>.
    /// </summary>
    public static Variable Decode(FieldSlot field, string bits, string name)
    {
        var v = Template(field, name);
        v.Value = DecodeValue(field, bits);
        return v;
    }

    /// <summary>The value <see cref="Decode"/> would hold, without building a <see cref="Variable"/> (per-sample views).</summary>
    public static object DecodeValue(FieldSlot field, string bits) => field.Kind switch
    {
        FieldKind.Integer => IntegerFrom(bits, field.Signed),
        FieldKind.Boolean => bits == "1",
        FieldKind.Enum => IntegerFrom(bits, signed: false) is var index
                          && field.Shape.EnumLiterals is { } literals && index >= 0 && index < literals.Count
            ? literals[(int)index]
            : bits,
        FieldKind.Real => bits.Length == 64 && bits.All(c => c is '0' or '1') ? BitConverter.Int64BitsToDouble(Convert.ToInt64(bits, 2)) : 0.0,
        _ => bits,
    };

    /// <summary>
    /// A typed object for <paramref name="field"/> named <paramref name="name"/>
    /// (type, width, enum literals, vector shape) — the template of field views
    /// and stimulus inputs; its value is the field's default.
    /// </summary>
    public static Variable Template(FieldSlot field, string name) => Template(field, name, numericIsBit: false);

    /// <summary>
    /// <see cref="Template(FieldSlot, string)"/> in a load: <paramref name="numericIsBit"/> is its
    /// <see cref="Services.PackageRegistry.NumericIsBit"/> (a <c>signed</c> field of numeric_bit starts at '0').
    /// The two-argument form reads numeric_std's (the field outside any load, as before v3.2.7 C3c2).
    /// </summary>
    public static Variable Template(FieldSlot field, string name, bool numericIsBit)
    {
        var v = field.Kind switch
        {
            FieldKind.Integer => new Variable(name, 0L, Constants.DATATYPES.INTEGER),
            FieldKind.Real => new Variable(name, 0.0, Constants.DATATYPES.INTEGER) { TypeMark = "real" },
            FieldKind.Boolean => new Variable(name, false, Constants.DATATYPES.BOOLEAN),
            FieldKind.Enum => new Variable(name, string.Empty, Constants.DATATYPES.INTEGER),
            FieldKind.Logic => new Variable(name, "U", Constants.DATATYPES.STD_LOGIC),
            _ => new Variable(name, DefaultBits(field, numericIsBit), Constants.DATATYPES.STD_LOGIC_VECTOR, field.Width),
        };
        if (field.Kind is FieldKind.Enum or FieldKind.Vector or FieldKind.Record) v.CopyShapeFrom(field.Shape);
        v.Value = DecodeValue(field, DefaultBits(field, numericIsBit));
        return v;
    }

    /// <summary>The characters of a leaf at <paramref name="offset"/> in a record value, or null when the value is shorter.</summary>
    public static string? Slice(object? recordValue, int offset, int width) =>
        recordValue?.ToString() is { } all && all.Length >= offset + width ? all.Substring(offset, width) : null;

    /// <summary>Integer value of an evaluated operand (decimal text, number or boolean-free object).</summary>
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
    public static long IntegerOf(Ir.IrValue? value) => value switch
    {
        null or { Kind: Ir.IrValueKind.None } => 0,
        { Kind: Ir.IrValueKind.Integer, IsBig: false } or { Kind: Ir.IrValueKind.Time } => value.Value.Int64,
        { Kind: Ir.IrValueKind.Boolean } => value.Value.Bool ? 1 : 0,
        { Kind: Ir.IrValueKind.Real } => Convert.ToInt64(value.Value.Double, CultureInfo.InvariantCulture),
        _ => IntegerOf(value.Value.ToString()),
    };

    /// <summary><paramref name="value"/> as <paramref name="width"/> binary characters (two's complement, truncated).</summary>
    public static string IntegerBits(long value, int width) => LogicVector.FromInteger(value, width);

    /// <summary>The integer of a field's bits (0 for a metavalue).</summary>
    private static long IntegerFrom(string bits, bool signed) =>
        bits.All(c => c is '0' or '1') && LogicVector.TryToInteger(bits, signed ? Signedness.Signed : Signedness.Unsigned, out var v)
            ? (long)v : 0;

    /// <summary>Position of the literal <paramref name="value"/> in <paramref name="literals"/> (a raw number passes through), or 0.</summary>
    public static long EnumIndex(IReadOnlyList<string>? literals, object? value)
    {
        string text = value?.ToString() ?? string.Empty;
        literals ??= [];
        for (int i = 0; i < literals.Count; i++)
            if (literals[i].Equals(text, StringComparison.OrdinalIgnoreCase)) return i;
        return HdlLiteral.TryParseInt(text, out long raw) ? raw : 0;
    }

    /// <summary>
    /// Bits of a logic/vector value: an <c>(others =&gt; c)</c> marker expands to
    /// <paramref name="width"/> characters; literals lose their quotes.
    /// </summary>
    public static string LogicBits(object? value, int width)
    {
        string text = value?.ToString()?.Trim() ?? string.Empty;
        return HdlLiteral.TryOthersFill(text, out char fill)
            ? new string(fill, width)
            : text.Trim('\'').Trim('"');
    }
}
