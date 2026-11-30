using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Ir.Values;

/// <summary>
/// What the evaluator knows about an operand besides its value (v3.2.5 C): the data type, type
/// mark, width, whether it is a stub of an undeclared name, its name (the arithmetic package of a
/// plain vector is chosen by it until C7) and its enumeration literals. It is what a
/// <see cref="Variable"/> carried while simulating, without the value; an operand's form is fixed
/// once it is compiled, a result's form follows the operator's rules.
/// </summary>
/// <param name="Boxed">The CLR shape the engine's boxed value has where the value alone does not tell (temporary, plan v325CD A4).</param>
public sealed record OperandForm(DATATYPES Type, string? TypeMark, int Size, bool IsStub, string Name, IReadOnlyList<string>? EnumLiterals, BoxedShape Boxed = BoxedShape.Default)
{
    /// <summary>The form of <paramref name="v"/> (its value aside).</summary>
    public static OperandForm Of(Variable v) =>
        new(v.Type, v.TypeMark, v.Size, v.IsStub, v.Name, v.EnumLiterals, BoxedShapes.Of(v.Value));

    /// <summary>The language-neutral kind of a value of this form (how its boxed value converts to an <see cref="IrValue"/>).</summary>
    public IrTypeKind Kind => EnumLiterals is not null ? IrTypeKind.Enum : Vhdl.VhdlTypes.KindOf(Type);
}

/// <summary>How the engine's boxed value of an operand is shaped where its value does not say it.</summary>
public enum BoxedShape : byte
{
    /// <summary>As the value's kind (text as a string, an integer as <c>int</c> when it fits).</summary>
    Default,
    /// <summary>A <c>char</c> (an IEEE 1164 result kept in a non-logic temporary).</summary>
    Char,
    /// <summary>A <c>long</c> (a time, or a 64-bit integer).</summary>
    Long,
}

/// <summary>The <see cref="BoxedShape"/> of a boxed value.</summary>
public static class BoxedShapes
{
    /// <summary>The shape of <paramref name="value"/>.</summary>
    public static BoxedShape Of(object? value) => value switch { char => BoxedShape.Char, long => BoxedShape.Long, _ => BoxedShape.Default };
}
