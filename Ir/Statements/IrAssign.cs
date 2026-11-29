using Interpreter.Interfaces;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>A signal or variable assignment: plain, conditional or selected.</summary>
public sealed class IrAssign(IAssignment assignment) : IrStatement
{
    /// <summary>The compiled assignment.</summary>
    internal IAssignment Assignment { get; } = assignment;

    internal override Flow Execute(Executor x)
    {
        Assignment.Assign(x.Scheduler);
        return Flow.Next;
    }
}
