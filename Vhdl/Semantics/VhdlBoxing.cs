using Interpreter.Ir;

namespace Interpreter.Vhdl.Semantics;

/// <summary>A packed value boxed as VHDL's evaluator boxes a result (<see cref="Operator.BoxObject"/>): the readers' form (v3.3.1 G2).</summary>
internal sealed class VhdlBoxing : IIrBoxing
{
    /// <summary>The one instance (stateless).</summary>
    public static VhdlBoxing Instance { get; } = new();

    public object Box(IrValue packed) => Operator.BoxObject(packed, null);
}
