using Parser.Models;

namespace Interpreter.Ir.Values;

/// <summary>
/// The last read of one <see cref="Variable"/> operand of an expression (plan v325CD A2): an object of
/// the run's store reads its cell's packed value (D4); any other (a subprogram slot, an object
/// outside a run) is packed again only when it holds another value object or its form changed. Goes
/// when the slots hold packed values too (residue of D9).
/// </summary>
/// <param name="arith">The operand's arithmetic fixed when it was compiled (v3.2.5 C7); null: looked up at its first read.</param>
internal sealed class OperandCache(Signedness? arith = null)
{
    private object? _value;
    private IrValue _packed;
    private OperandForm? _form;

    /// <summary>The value and form of <paramref name="v"/> now.</summary>
    public (IrValue Value, OperandForm Form) Read(Variable v)
    {
        // An object of the run's store: its cell keeps the packed value, shared by every expression
        // that reads it (converted once per change, not once per expression; v3.2.5 D4).
        if (StoreCell.Of(v) is { } cell)
        {
            object held = cell.Value;
            var shape = FormOf(v, held);
            // The cell packs with the object's type; the form's kind is the same rule (VhdlTypes.KindOf).
            return (shape.Kind == cell.Kind ? cell.Packed : IrValues.Of(held, shape.Kind, v.EnumLiterals), shape);
        }
        object value = v.Value;
        bool kept = _form is { } previous && IsFormOf(previous, v, value);
        var form = FormOf(v, value);
        if (kept && ReferenceEquals(value, _value) && value is not System.ValueType)
            return (_packed, form);
        _value = value;
        _packed = IrValues.Of(value, form.Kind, v.EnumLiterals);
        return (_packed, form);
    }

    // The form of v holding value: the cached one while it still applies, else built again (one rule for both paths).
    private OperandForm FormOf(Variable v, object value) =>
        _form is { } form && IsFormOf(form, v, value) ? form : _form = arith is { } a ? OperandForm.Of(v, a) : OperandForm.Of(v);

    private static bool IsFormOf(OperandForm form, Variable v, object value) =>
        form.Type == v.Type && form.Size == v.Size && ReferenceEquals(form.TypeMark, v.TypeMark) && form.IsStub == v.IsStub
        && ReferenceEquals(form.EnumLiterals, v.EnumLiterals) && form.Boxed == BoxedShapes.Of(value) && ReferenceEquals(form.Name, v.Name);
}
