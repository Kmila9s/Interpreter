using Interpreter.Ir;

namespace Interpreter.Vhdl.Lowering;

/// <summary>VHDL objects' values packed (v3.3.1 G2, out of <see cref="IrValues"/>): the type is the object's.</summary>
public static class VhdlValues
{
    /// <summary><paramref name="value"/> held by an object of <paramref name="shape"/>'s type.</summary>
    public static IrValue Of(object? value, Parser.Models.Variable shape) =>
        IrValues.Of(value, VhdlTypes.KindOf(shape), shape.EnumLiterals);
}
