using Parser.Models;

namespace Interpreter.Ir.Values;

/// <summary>
/// The last read of one <see cref="Variable"/> operand of an expression (temporary, plan v325CD A2,
/// until operands are store slots in D4): the packed value and form are rebuilt only when the
/// operand holds another value object or its form changed, so an operand that did not change since
/// the last evaluation costs no conversion.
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
        object value = v.Value;
        var form = _form;
        if (form is null || form.Type != v.Type || form.Size != v.Size || !ReferenceEquals(form.TypeMark, v.TypeMark)
            || form.IsStub != v.IsStub || !ReferenceEquals(form.EnumLiterals, v.EnumLiterals) || form.Boxed != BoxedShapes.Of(value)
            || !ReferenceEquals(form.Name, v.Name))
            _form = form = arith is { } fixedArith ? OperandForm.Of(v, fixedArith) : OperandForm.Of(v);
        else if (ReferenceEquals(value, _value) && value is not System.ValueType)
            return (_packed, form);
        _value = value;
        _packed = IrValues.Of(value, form.Kind, v.EnumLiterals);
        return (_packed, form);
    }
}
