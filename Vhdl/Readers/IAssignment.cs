namespace Interpreter.Vhdl.Readers;

/// <summary>
/// A signal or variable assignment in its compiled form — plain, conditional
/// (<c>when … else</c>) or selected (<c>with … select</c>): the IR runs all three as one
/// statement kind (v3.2.3). Data of the parser: <see cref="Interpreter.Ir.Statements.IrAssign"/> runs it (v3.2.5 D5).
/// </summary>
public interface IAssignment
{
    /// <summary>1-based source line of the statement (0 when unknown).</summary>
    int SourceLine { get; }
}
