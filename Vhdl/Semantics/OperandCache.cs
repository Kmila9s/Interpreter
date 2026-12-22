using Parser.Models;

using Interpreter.Ir;
using Interpreter.Ir.Values;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// The last read of one <see cref="Variable"/> operand of an expression (plan v325CD A2): an object with a cell (of the
/// run's store, or a slot of a running call) reads its packed value and the shape it was written in (D4, v3.3.2 G1); any
/// other (a constant, an object outside a run) is packed again only when it holds another value object or its form changed.
/// </summary>
/// <param name="arith">The operand's arithmetic fixed when it was compiled (v3.2.5 C7); null: looked up at its first read.</param>
internal sealed class OperandCache(Signedness? arith = null)
{
    private object? _value;
    private IrValue _packed;
    private OperandForm? _form;

    /// <summary>The value and form of <paramref name="v"/> in <paramref name="ctx"/> now.</summary>
    public (IrValue Value, OperandForm Form) Read(EvalContext ctx, Variable v)
    {
        // An object of the run's store: its cell keeps the packed value, shared by every expression
        // that reads it (converted once per change, not once per expression; v3.2.5 D4).
        var (cell, o) = ctx.Locate(v);
        if (cell is not null)
        {
            var shape = FormOf(ctx, v, (BoxedShape)cell.Form);
            // The cell packs with the object's type; the form's kind is the same rule (VhdlTypes.KindOf).
            return (shape.Kind == cell.Kind ? cell.Packed : IrValues.Of(VhdlBoxing.Read(cell), shape.Kind, v.EnumLiterals), shape);
        }
        object value = o.Value;
        bool kept = _form is { } previous && IsFormOf(ctx, previous, v, BoxedShapes.Of(value));
        var form = FormOf(ctx, v, BoxedShapes.Of(value));
        if (kept && ReferenceEquals(value, _value) && value is not System.ValueType)
            return (_packed, form);
        _value = value;
        _packed = IrValues.Of(value, form.Kind, v.EnumLiterals);
        return (_packed, form);
    }

    // The form of v holding value: the cached one while it still applies, else built again (one rule for both paths).
    private OperandForm FormOf(EvalContext ctx, Variable v, BoxedShape boxed) =>
        _form is { } form && IsFormOf(ctx, form, v, boxed) ? form : _form = arith is { } a ? OperandForm.Of(ctx, v, a) : OperandForm.Of(ctx, v);

    private static bool IsFormOf(EvalContext ctx, OperandForm form, Variable v, BoxedShape boxed) =>
        form.Type == v.Type && form.Size == ctx.ShapeOf(v).Size && ReferenceEquals(form.TypeMark, v.TypeMark) && form.IsStub == v.IsStub
        && ReferenceEquals(form.EnumLiterals, v.EnumLiterals) && form.Boxed == boxed && ReferenceEquals(form.Name, v.Name);
}
