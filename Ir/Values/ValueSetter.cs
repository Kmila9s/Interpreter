using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Ir.Values;

/// <summary>
/// The value a new <see cref="Variable"/> of type <paramref name="type"/> holds once built with
/// <c>new Variable(name, value, type)</c> (temporary, plan v325CD A4): the value setter strips the
/// literal quotes of logic values and unquotes text; a vector's zero size turns an unexpanded
/// aggregate marker into an empty value. The packed evaluator applies it where the evaluator over
/// variables built one, so both give the same value.
/// </summary>
internal static class ValueSetter
{
    /// <summary>The stored form of <paramref name="value"/> in a new object of type <paramref name="type"/>.</summary>
    public static object? As(object? value, DATATYPES type)
    {
        switch (type)
        {
            case DATATYPES.STD_LOGIC:
            case DATATYPES.STD_LOGIC_VECTOR:
                string s = value is null ? "U" : value as string ?? value.ToString() ?? string.Empty;
                if (s.IndexOf('"') >= 0 || s.IndexOf('\'') >= 0) s = s.Replace("\"", "").Replace("'", "");
                if (type == DATATYPES.STD_LOGIC_VECTOR && (s.StartsWith("(others=>", StringComparison.Ordinal) || s.StartsWith("(concat:", StringComparison.Ordinal)))
                    return string.Empty;
                return s;
            case DATATYPES.STRING:
            case DATATYPES.CHARACTER:
                return value is string text ? Variable.UnquoteText(text) : value;
            default:
                return value;
        }
    }

    /// <summary>
    /// The packed value and form of a new <c>Variable(name, value, type)</c> with no width and no
    /// type mark (what an indexed read builds).
    /// </summary>
    public static IrValue Packed(string name, object? value, DATATYPES type, out OperandForm form)
    {
        object? stored = As(value, type);
        form = new OperandForm(type, null, 0, false, name, null, BoxedShapes.Of(stored));
        return IrValues.Of(stored ?? new object(), form.Kind);
    }
}
