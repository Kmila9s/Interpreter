namespace Interpreter.Vhdl.Readers;

/// <summary>
/// A statement the parser reads from the token stream (<see cref="Syntetize"/>). It runs
/// through its IR form (v3.2.3); synthesis, resources and flow read the IR's descriptive views (v3.2.4).
/// </summary>
public interface ISControl {
    /// <summary>
    /// Analyzes and prepares the control structure's behavior, typically using internally available state.
    /// </summary>
    void Syntetize();

}
