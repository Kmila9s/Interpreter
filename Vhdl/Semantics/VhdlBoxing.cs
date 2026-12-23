using Interpreter.Ir;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// A run's store cells as VHDL's readers take them (v3.3.1 G2, v3.3.2 G1): a cell holds its value packed with the CLR
/// shape the last writer gave it (<see cref="BoxedShape"/>, its <see cref="StoreCell.Form"/>), and a reader gets the
/// packed value boxed in that shape as VHDL's evaluator boxes a result (<see cref="Operator.Box(IrValue, BoxedShape)"/>).
/// </summary>
internal static class VhdlBoxing
{
    /// <summary>A run's cell holding <paramref name="value"/> (an object's declared value), packed with its type.</summary>
    public static StoreCell NewCell(object value, IrTypeKind kind, IReadOnlyList<string>? enumLiterals) =>
        new(IrValues.Of(value, kind, enumLiterals), kind, enumLiterals, (byte)BoxedShapes.Of(value));

    /// <summary>
    /// The value <paramref name="cell"/> holds, boxed in the shape it was written in: once per write (the cell's
    /// <see cref="StoreCell.ReadMemo"/>), not once per read (a vector is a new string each time it is boxed).
    /// </summary>
    public static object Read(StoreCell cell) => cell.ReadMemo ??= Operator.BoxObject(cell.Packed, (BoxedShape)cell.Form);

    /// <summary>Writes <paramref name="value"/> (already in the object's form, <c>Variable.Transform</c>) to <paramref name="cell"/>.</summary>
    public static void Write(StoreCell cell, object value) =>
        cell.Write(IrValues.Of(value, cell.Kind, cell.EnumLiterals), (byte)BoxedShapes.Of(value));

    /// <summary>A packed value in the default form (a value from outside the design: a stimulus, a resolved value).</summary>
    public static object Box(IrValue packed) => Operator.BoxObject(packed, null);
}
