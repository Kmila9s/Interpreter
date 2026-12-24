using Interpreter.Ir;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// IEEE 1164 as the IR's logic system (v3.3.1 C): the resolution table of <c>resolved</c> and the edges of
/// <c>rising_edge</c>/<c>falling_edge</c> (<c>To_X01</c> of the old and the new value), over <see cref="StdLogic"/>'s tables.
/// </summary>
internal sealed class Std1164 : IrLogicSystem
{
    /// <summary>The one instance (the system has no state).</summary>
    public static Std1164 Instance { get; } = new();

    private Std1164() { }

    /// <inheritdoc />
    public override string Name => "IEEE 1164";

    /// <inheritdoc />
    /// <remarks>All nine canonical states, in std_ulogic's order (<see cref="StdLogic.Values"/>); a VCD writes them as they are,
    /// as GHDL does, so <see cref="IrLogicSystem.VcdChar"/> keeps its canonical form.</remarks>
    public override string States => StdLogic.Values;

    /// <inheritdoc />
    public override char Resolve(char a, char b) => StdLogic.Resolve(a, b);

    /// <inheritdoc />
    public override bool IsRising(char from, char to) => StdLogic.ToX01(from) == '0' && StdLogic.ToX01(to) == '1';

    /// <inheritdoc />
    public override bool IsFalling(char from, char to) => StdLogic.ToX01(from) == '1' && StdLogic.ToX01(to) == '0';
}
