using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary><c>wait [on …] [until …] [for …]</c>: suspends the process (the engine decides when it resumes).</summary>
public sealed class IrWait(WaitForStatement wait) : IrStatement
{
    /// <summary>The compiled clauses.</summary>
    internal WaitForStatement Wait { get; } = wait;

    internal override Flow Execute(Executor x) => Flow.Suspend(Wait);
}
