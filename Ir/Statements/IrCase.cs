using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary><c>case</c>: runs the branch whose choices hold the selector's value.</summary>
public sealed class IrCase : IrStatement
{
    /// <summary>The compiled selector and choices (one selection rule, <c>CompiledChoice.Select</c>).</summary>
    internal CaseStructure Selection { get; init; } = null!;

    /// <summary>Each branch's statements, aligned with the selection's branches.</summary>
    public required IReadOnlyList<IReadOnlyList<IrStatement>> Bodies { get; init; }

    internal override Flow Execute(Executor x)
    {
        if (Selection.SelectorValue() is not { } value) return Flow.Next;
        int picked = Selection.SelectBranch(value);
        if (picked < 0) return Flow.Next;
        x.ConditionTaken(Selection.Branches[picked].ConditionLine);
        x.PushBlock(Bodies[picked]);
        return Flow.Next;
    }
}
