using Parser.Models;
using static Parser.Models.Constants;

using Interpreter.Ir;
using Interpreter.Ir.Values;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// What the evaluator knows about an operand besides its value (v3.2.5 C): the data type, type
/// mark, width, whether it is a stub of an undeclared name, its name (the arithmetic package of a
/// plain vector is chosen by it until C7) and its enumeration literals. It is what a
/// <see cref="Variable"/> carried while simulating, without the value; an operand's form is fixed
/// once it is compiled, a result's form follows the operator's rules.
/// </summary>
/// <param name="Boxed">The CLR shape the engine's boxed value has where the value alone does not tell (temporary, plan v325CD A4).</param>
public sealed record OperandForm(DATATYPES Type, string? TypeMark, int Size, bool IsStub, string Name, IReadOnlyList<string>? EnumLiterals, BoxedShape Boxed = BoxedShape.Default) : IrForm
{
    /// <summary>
    /// How a vector of this form without a numeric type mark reads as a number — the package
    /// (<c>std_logic_signed</c>/<c>_unsigned</c>) of the unit it belongs to — fixed when the operand
    /// is compiled (v3.2.5 C7), not looked up by name while simulating.
    /// </summary>
    public Signedness Arith { get; init; } = Signedness.Unsigned;

    /// <summary>The form of <paramref name="v"/> (its value aside), its arithmetic looked up now.</summary>
    public static OperandForm Of(EvalContext ctx, Variable v) => Of(ctx, v, ctx.Design.Packages.ArithmeticFor(v.Name));

    /// <summary>The form of <paramref name="v"/> with the arithmetic <paramref name="arith"/> fixed at compile time.</summary>
    public static OperandForm Of(EvalContext ctx, Variable v, Signedness arith) =>
        new(v.Type, v.TypeMark, ctx.ShapeOf(v).Size, v.IsStub, v.Name, v.EnumLiterals, BoxedShapes.Of(ctx.Read(v))) { Arith = arith };

    /// <summary>The language-neutral kind of a value of this form (how its boxed value converts to an <see cref="IrValue"/>).</summary>
    public override IrTypeKind Kind => EnumLiterals is not null ? IrTypeKind.Enum
        : string.Equals(TypeMark, "real", StringComparison.OrdinalIgnoreCase) ? IrTypeKind.Real
        : Interpreter.Vhdl.Lowering.VhdlTypes.KindOf(Type);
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
