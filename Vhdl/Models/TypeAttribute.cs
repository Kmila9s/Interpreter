using System.Globalization;
using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Engine.Models;
using static Parser.Models.Constants;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// An attribute of a scalar type, not of an object (C18, v3.2.5 I7; LRM 16.2.2): <c>T'pos(x)</c>,
/// <c>T'val(n)</c>, <c>T'succ(x)</c>, <c>T'pred(x)</c>, <c>T'leftof(x)</c>, <c>T'rightof(x)</c>,
/// <c>T'image(x)</c>, <c>T'value(s)</c>, <c>T'high</c>, <c>T'low</c>, <c>T'left</c>, <c>T'right</c> — for an
/// enumeration (of the design or a package), <c>bit</c>, <c>boolean</c>, <c>character</c>,
/// <c>std_logic</c>/<c>std_ulogic</c>, <c>integer</c>, <c>natural</c> and <c>positive</c>.
/// </summary>
public sealed class TypeAttribute : IDeferredOperand
{
    private readonly Scale _scale;
    private readonly string _attribute;
    private readonly Ir.IrExpr? _argument;
    private readonly int _line;

    /// <summary>The argument expression (<c>T'image(x)</c>), or null.</summary>
    internal Ir.IrExpr? Argument => _argument;

    private TypeAttribute(Scale scale, string attribute, Ir.IrExpr? argument, int line) =>
        (_scale, _attribute, _argument, _line) = (scale, attribute, argument, line);

    /// <summary>For an overload: <c>real</c> or <c>integer</c> when the attribute gives a value of that type (<c>real'high</c>, <c>t'pos(x)</c>), else null.</summary>
    internal string? ScalarKind =>
        _scale.Name.Equals("real", StringComparison.OrdinalIgnoreCase) && _attribute is "high" or "low" or "left" or "right" ? "real"
        : _attribute == "pos" || _scale is { Literals: null, Type: DATATYPES.INTEGER } && _attribute is "high" or "low" or "left" or "right" or "val" ? "integer"
        : null;

    /// <summary>
    /// The value of a bound of an integer type (<c>integer'high</c>, <c>natural'low</c>, <c>positive'left</c>), known
    /// when the design is read; null for any other attribute (L2, v3.2.7: the IR describes it as a constant).
    /// </summary>
    internal long? StaticBound =>
        _argument is null && _scale is { Literals: null, Type: DATATYPES.INTEGER } && !_scale.Name.Equals("real", StringComparison.OrdinalIgnoreCase)
            ? _attribute switch { "low" => _scale.Low, "high" => _scale.High, "left" => _scale.Left, "right" => _scale.Right, _ => null }
            : null;

    /// <summary>The attributes that take one argument.</summary>
    public static bool TakesArgument(string attribute) =>
        attribute is "pos" or "val" or "succ" or "pred" or "leftof" or "rightof" or "image" or "value";

    /// <summary>The attributes this class evaluates.</summary>
    public static bool IsTypeAttribute(string attribute) =>
        TakesArgument(attribute) || attribute is "high" or "low" or "left" or "right";

    /// <summary>
    /// <c>type'attribute[(argument)]</c> when <paramref name="type"/> names a scalar type, else null.
    /// </summary>
    public static TypeAttribute? Of(string type, string attribute, Ir.IrExpr? argument, int line, PackageRegistry packages) =>
        Scale.Of(type, packages) is { } scale && IsTypeAttribute(attribute) ? new TypeAttribute(scale, attribute, argument, line) : null;

    /// <inheritdoc />
    public Variable Evaluate(Ir.Values.EvalContext ctx)
    {
        if (TakesArgument(_attribute) && _argument is null)
            throw new SimulationRuntimeException($"{_scale.Name}'{_attribute} needs an argument", _line);
        if (_scale.Name.Equals("real", StringComparison.OrdinalIgnoreCase)) return RealBound();
        // The argument's text (an integer's digits, an enumeration literal, a character): what the scale reads.
        object? arg = _argument?.EvaluateArgument(ctx, out _).ToString();
        return _attribute switch
        {
            "pos" => Integer(_scale.PositionOf(arg, _line)),
            "val" => _scale.At(ToLong(arg), _line),
            "succ" or "rightof" => _scale.At(_scale.PositionOf(arg, _line) + 1, _line),
            "pred" or "leftof" => _scale.At(_scale.PositionOf(arg, _line) - 1, _line),
            "image" => new Variable("TypeAttribute", _scale.Image(arg, _line), DATATYPES.STRING),
            "value" => _scale.At(_scale.PositionOf(arg?.ToString()?.Trim(), _line), _line),
            "low" => _scale.At(_scale.Low, _line),
            "left" => _scale.At(_scale.Left, _line),
            "right" => _scale.At(_scale.Right, _line),
            _ => _scale.At(_scale.High, _line),   // high
        };
    }

    // real'high/'low/'left/'right (C24b: math_real's `LOG(REAL'HIGH)`): the largest finite double, as GHDL's real.
    private Variable RealBound() => _attribute switch
    {
        "high" or "right" => new Variable("TypeAttribute", double.MaxValue, DATATYPES.INTEGER) { TypeMark = "real" },
        "low" or "left" => new Variable("TypeAttribute", -double.MaxValue, DATATYPES.INTEGER) { TypeMark = "real" },
        _ => throw new SimulationRuntimeException(
            $"real'{_attribute} is not evaluated by Kmila yet (real'high, 'low, 'left and 'right are); write the value another way", _line),
    };

    private static Variable Integer(long value) =>
        new("TypeAttribute", (int)value, DATATYPES.INTEGER);

    private long ToLong(object? value) =>
        value is int i ? i : value is long l ? l
        : long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ? parsed
        : throw new SimulationRuntimeException($"{_scale.Name}'{_attribute} needs an integer, got '{value}'", _line);

    /// <summary>The values of a scalar type: listed literals, or an integer range.</summary>
    private sealed record Scale(string Name, IReadOnlyList<string>? Literals, DATATYPES Type, long Low, long High, bool Descending = false)
    {
        /// <summary>The type's <c>'left</c>: its low bound, or its high one for a <c>downto</c> range.</summary>
        public long Left => Descending ? High : Low;

        /// <summary>The type's <c>'right</c>.</summary>
        public long Right => Descending ? Low : High;

        private static readonly string[] Logic9 = [.. StdLogic.Values.Select(c => c.ToString())];

        public static Scale? Of(string type, PackageRegistry packages) => type.ToLowerInvariant() switch
        {
            "bit" => new(type, ["0", "1"], DATATYPES.BIT, 0, 1),
            "boolean" => new(type, ["false", "true"], DATATYPES.BOOLEAN, 0, 1),
            "std_logic" or "std_ulogic" => new(type, Logic9, DATATYPES.STD_LOGIC, 0, 8),
            "character" => new(type, null, DATATYPES.CHARACTER, 0, 255),
            "integer" => new(type, null, DATATYPES.INTEGER, int.MinValue, int.MaxValue),
            "natural" => new(type, null, DATATYPES.INTEGER, 0, int.MaxValue),
            "positive" => new(type, null, DATATYPES.INTEGER, 1, int.MaxValue),
            "real" => new(type, null, DATATYPES.INTEGER, long.MinValue, long.MaxValue),
            _ => packages.LookupType(type) switch
            {
                { Kind: TypeKind.Enumeration, EnumValues: { Count: > 0 } values } => new(type, values, DATATYPES.INTEGER, 0, values.Count - 1),
                // A named integer subtype (v3.3.2 G5): its range.
                { Kind: TypeKind.Subtype, BaseType: DATATYPES.INTEGER or DATATYPES.NATURAL } t
                    when !t.BaseTypeName.Equals("real", StringComparison.OrdinalIgnoreCase) && t.CallRange is null
                    => new(type, null, DATATYPES.INTEGER, t.SubtypeRange.Low, t.SubtypeRange.High, t.IsDownto),
                _ => null,
            },
        };

        /// <summary>The position of <paramref name="value"/> in this type.</summary>
        public long PositionOf(object? value, int line)
        {
            if (Literals is null)
            {
                if (Type == DATATYPES.CHARACTER) return Unquote(value?.ToString()) is [var c] ? c : Fail(value, line);
                return value is int i ? i : value is long l ? l
                    : long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : Fail(value, line);
            }
            string text = Unquote(value is bool b ? (b ? "true" : "false") : value?.ToString());
            for (int i = 0; i < Literals.Count; i++)
                if (Literals[i].Equals(text, StringComparison.OrdinalIgnoreCase)) return i;
            return Fail(value, line);
        }

        /// <summary>The value at position <paramref name="position"/>, as the engine holds such a value.</summary>
        public Variable At(long position, int line)
        {
            if (position < Low || position > High)
                throw new SimulationRuntimeException(
                    $"position {position} is outside {Name} ({Low} to {High}) (GHDL: bound check failure)", line);
            if (Literals is null)
                return Type == DATATYPES.CHARACTER
                    ? new Variable("TypeAttribute", ((char)position).ToString(), DATATYPES.CHARACTER)
                    : new Variable("TypeAttribute", (int)position, DATATYPES.INTEGER);
            string literal = Literals[(int)position];
            return Type switch
            {
                DATATYPES.BOOLEAN => new Variable("TypeAttribute", literal == "true", DATATYPES.BOOLEAN),
                DATATYPES.BIT or DATATYPES.STD_LOGIC => new Variable("TypeAttribute", literal, Type),
                _ => new Variable("TypeAttribute", literal, DATATYPES.INTEGER) { EnumTypeName = Name, EnumLiterals = Literals },
            };
        }

        /// <summary><c>T'image(x)</c> as GHDL writes it (enumeration literals in lower case, characters quoted).</summary>
        public string Image(object? value, int line)
        {
            long position = PositionOf(value, line);
            if (Literals is null)
                return Type == DATATYPES.CHARACTER ? $"'{(char)position}'" : position.ToString(CultureInfo.InvariantCulture);
            string literal = Literals[(int)position];
            return Type is DATATYPES.BIT or DATATYPES.STD_LOGIC ? $"'{literal}'" : literal.ToLowerInvariant();
        }

        private long Fail(object? value, int line) =>
            throw new SimulationRuntimeException($"'{value}' is not a value of {Name}", line);

        private static string Unquote(string? text) =>
            text is { Length: >= 3 } t && t[0] == '\'' && t[^1] == '\'' ? t[1..^1] : text ?? string.Empty;
    }
}
