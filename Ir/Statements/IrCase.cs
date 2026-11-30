using Interpreter.Ir.Expressions;
using Interpreter.Ir.Vhdl;
using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>One alternative of an <see cref="IrCase"/>: its choices (empty for <c>others</c>), its line and statements.</summary>
public sealed record IrCaseAlternative(IReadOnlyList<IrChoice> Choices, bool IsOthers, int Line, IReadOnlyList<IrStatement> Body);

/// <summary><c>case</c>: runs the branch whose choices hold the selector's value.</summary>
public sealed class IrCase : IrStatement
{
    /// <summary>The compiled selector and choices (one selection rule, <c>CompiledChoice.Select</c>).</summary>
    internal CaseStructure Selection { get; init; } = null!;

    /// <summary>Each branch's statements, aligned with the selection's branches.</summary>
    internal IReadOnlyList<IReadOnlyList<IrStatement>> BranchBodies { get; init; } = [];

    /// <summary>The selector: an object, its slice, or an expression.</summary>
    public IrNode Selector
    {
        get
        {
            var scope = BoundScope;
            if (Selection.Selector is { } obj)
            {
                var whole = VhdlExpressionTree.ObjectOf(obj, scope);
                return Selection.HasSelectorSlice
                    ? new IrSlice(whole, VhdlExpressionTree.Number(Selection.SelectorSliceHigh), VhdlExpressionTree.Number(Selection.SelectorSliceLow),
                        Selection.SelectorSliceHigh >= Selection.SelectorSliceLow, IrTypeKind.LogicVector,
                        Math.Abs(Selection.SelectorSliceHigh - Selection.SelectorSliceLow) + 1)
                    : whole;
            }
            return Selection.CompiledSelectorExpression?.RootIn(scope)
                ?? new IrOpaque(Selection.SelectorExpression, "the selector expression did not compile");
        }
    }

    /// <summary>True for <c>case?</c> (matching: <c>-</c> in a choice matches anything).</summary>
    public bool Matching => Selection.IsMatching;

    /// <summary>The alternatives, in order.</summary>
    public IReadOnlyList<IrCaseAlternative> Alternatives
    {
        get
        {
            var scope = BoundScope;
            return [.. Selection.Branches.Select((b, i) => new IrCaseAlternative(
                b.IsOthers ? [IrChoiceOthers.Instance] : [.. b.Compiled.Select(c => c.View(scope))],
                b.IsOthers, b.ConditionLine, BranchBodies[i]))];
        }
    }

    /// <inheritdoc />
    public override string Text => $"case {(Selection.Selector is { } s ? s.Name : Selection.SelectorExpression)}{(Matching ? "?" : "")}";

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IReadOnlyList<IrStatement>> Blocks => BranchBodies;

    internal override IEnumerable<IrNode> Nodes() => [Selector];

    internal override Flow Execute(Executor x)
    {
        if (Selection.SelectorValue() is not { } value) return Flow.Next;
        int picked = Selection.SelectBranch(value);
        if (picked < 0) return Flow.Next;
        x.ConditionTaken(Selection.Branches[picked].ConditionLine);
        x.PushBlock(BranchBodies[picked]);
        return Flow.Next;
    }
}
