using Parser.Models;
using Interpreter.Vhdl.Semantics;

using Interpreter.Ir;
using Interpreter.Ir.Values;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// The <see cref="Variable"/> an evaluation hands to callers that still read one (plan v325CD A4;
/// goes when every caller takes packed values, residue of D9): the temporary the evaluator over variables returned — named
/// <c>Temp</c>, with the result's type, its value boxed in the same CLR shape, its width and type mark.
/// </summary>
internal static class ResultObject
{
    /// <summary>The result <paramref name="value"/> of form <paramref name="form"/> as that temporary.</summary>
    public static Variable Of(IrValue value, OperandForm form)
    {
        var v = new Variable("Temp", Operator.BoxObject(value, form), form.Type);
        if (form.Size != 0) v.Size = form.Size;
        v.TypeMark = form.TypeMark;
        return v;
    }
}
