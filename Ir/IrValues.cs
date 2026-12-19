using System.Globalization;
using System.Numerics;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Ir;

/// <summary>
/// The one bridge from the engine's earlier boxed values to <see cref="IrValue"/> (v3.2.5): a
/// value as the parser and the evaluator produce it (a string of logic values, a character, a
/// boxed integer, boolean or real, an enumeration literal's name) read with the type of the
/// object that holds it. Every value reads back to the same text
/// (<c>IrValues.Of(v, …).ToString() == Convert.ToString(v)</c>); a form that is not packed is
/// kept as <see cref="IrValueKind.Text"/>.
/// </summary>
public static class IrValues
{
    /// <summary><paramref name="value"/> held by an object of <paramref name="shape"/>'s type.</summary>
    public static IrValue Of(object? value, Parser.Models.Variable shape) =>
        Of(value, Interpreter.Vhdl.Lowering.VhdlTypes.KindOf(shape), shape.EnumLiterals);

    /// <summary><paramref name="value"/> held by an object of type <paramref name="type"/> (enumerations: <paramref name="enumLiterals"/>).</summary>
    public static IrValue Of(object? value, IrTypeKind type, IReadOnlyList<string>? enumLiterals = null) => value switch
    {
        null => IrValue.None,
        IrValue v => v,
        bool b => IrValue.Boolean(b),
        int i => type == IrTypeKind.Time ? IrValue.Time(i) : type == IrTypeKind.Real ? IrValue.Real(i) : IrValue.Integer(i),
        long l => type == IrTypeKind.Time ? IrValue.Time(l) : type == IrTypeKind.Real ? IrValue.Real(l) : IrValue.Integer(l),
        BigInteger n => IrValue.Integer(n),
        double d => IrValue.Real(d),
        char c when type is IrTypeKind.Logic or IrTypeKind.Bit && StdLogic.Values.IndexOf(c) >= 0 => IrValue.Logic(c),
        string s => OfText(s, type, enumLiterals),
        _ => IrValue.Text(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty),
    };

    private static IrValue OfText(string s, IrTypeKind type, IReadOnlyList<string>? enumLiterals)
    {
        switch (type)
        {
            case IrTypeKind.Logic or IrTypeKind.Bit when s.Length == 1 && StdLogic.Values.IndexOf(s[0]) >= 0:
                return IrValue.Logic(s[0]);
            // A vector, a record or an array of bits packed as text; a "logic" object the front-end
            // could not classify may hold a whole vector too (kept as one).
            case IrTypeKind.LogicVector or IrTypeKind.Record or IrTypeKind.Array or IrTypeKind.Logic when LogicVector.TryParse(s, out var bits):
                return IrValue.Vector(bits);
            case IrTypeKind.Integer when long.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out long n)
                                         && n.ToString(System.Globalization.CultureInfo.InvariantCulture) == s:
                return IrValue.Integer(n);
            // A real packs when its text is the double's own (`2.5`); one written otherwise (`1.0`, `3e2`) keeps its text,
            // so every value reads back to what it was (evaluation and the VCD read either form by value).
            case IrTypeKind.Real when double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)
                                      && d.ToString(System.Globalization.CultureInfo.InvariantCulture) == s:
                return IrValue.Real(d);
            case IrTypeKind.Enum when enumLiterals is not null:
                for (int i = 0; i < enumLiterals.Count; i++)
                    if (string.Equals(enumLiterals[i], s, StringComparison.Ordinal)) return IrValue.Enum(i, enumLiterals);
                break;
        }
        return IrValue.Text(s);
    }
}
