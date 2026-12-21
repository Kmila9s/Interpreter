using Interpreter.Engine.Models;


namespace Interpreter.Vhdl.Readers;

/// <summary>
/// A sequential statement that runs to completion in one step and leaves the flow of
/// control alone (<c>null</c>, <c>report</c>, <c>assert</c>, a textio call, <c>std.env.stop</c>):
/// the IR wraps it as one action (v3.2.3).
/// </summary>
public interface ISimpleStatement : Interpreter.Ir.Statements.IIrAction
{
    /// <summary>Runs the statement; returns the end of the simulation it asks for (<c>std.env.stop</c>, <c>severity failure</c>), else null.</summary>
    SimulationEnd? Run(Ir.Values.EvalContext ctx);

    /// <summary>1-based source line of the statement (0 when unknown).</summary>
    int SourceLine { get; }
}
