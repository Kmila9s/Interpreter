using Interpreter.Ir.Values;

namespace Interpreter.Vhdl.Semantics;

/// <summary>The VHDL form (<see cref="OperandForm"/>) of a value an IR evaluation hands to a VHDL operator or function (v3.3.1 E).</summary>
internal static class VhdlForms
{
    /// <summary><paramref name="form"/> as a VHDL form.</summary>
    /// <exception cref="InvalidOperationException">The value comes from another language's evaluation (a front-end mixed its kernels).</exception>
    public static OperandForm Of(IrForm form, string user) => form as OperandForm ?? throw new InvalidOperationException(
        $"internal: VHDL's '{user}' got a value whose form is not VHDL's ({form.GetType().Name}, kind {form.Kind}): an expression mixes the kernels of two languages");
}
