namespace Interpreter.Ir.Values;

/// <summary>
/// What an evaluation knows of a value besides the value itself (v3.3.1 E): its language-neutral kind, and whatever its
/// front-end's operators need (VHDL's type, mark, width and arithmetic: <c>Interpreter.Vhdl.Semantics.OperandForm</c>). An operand's form is
/// fixed when it is compiled; a result's form follows its operator's rules.
/// </summary>
public abstract record IrForm
{
    /// <summary>The language-neutral kind of a value of this form.</summary>
    public abstract IrTypeKind Kind { get; }
}
