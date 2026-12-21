namespace Interpreter.Ir;

/// <summary>
/// How a language's logic behaves over the <see cref="IrLogic"/> states (v3.3.1 C): the front-end declares it in
/// <see cref="IrDesign.Logic"/> and the engine resolves drivers and detects edges with it, never with one language's
/// tables. VHDL's is IEEE 1164 (<c>Interpreter.Vhdl.Semantics.Std1164</c>).
/// </summary>
public abstract class IrLogicSystem
{
    /// <summary>The system's name, for messages (<c>IEEE 1164</c>).</summary>
    public abstract string Name { get; }

    /// <summary>The value of one element driven by <paramref name="a"/> and <paramref name="b"/>; folding it over every driver resolves N of them.</summary>
    public abstract char Resolve(char a, char b);

    /// <summary>True when an element going from <paramref name="from"/> to <paramref name="to"/> is a rising edge.</summary>
    public abstract bool IsRising(char from, char to);

    /// <summary>True when an element going from <paramref name="from"/> to <paramref name="to"/> is a falling edge.</summary>
    public abstract bool IsFalling(char from, char to);
}
