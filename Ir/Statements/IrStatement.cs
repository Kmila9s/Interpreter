using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>
/// One statement of a process or subprogram body in the language-neutral IR (v3.2.3). A
/// front-end lowers its parse tree to these; the engine runs them through one executor,
/// each statement running itself (no dispatch by type in the engine).
/// </summary>
public abstract class IrStatement
{
    /// <summary>1-based source line (0 when unknown).</summary>
    public int SourceLine { get; init; }

    /// <summary>Runs the statement: it may push frames on <paramref name="x"/> and says how control goes on.</summary>
    internal abstract Flow Execute(Executor x);
}
