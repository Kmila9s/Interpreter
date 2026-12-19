using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;
using Interpreter.Vhdl.Lowering;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Readers;

namespace Interpreter.Ir.Statements;

/// <summary>One alternative of an <see cref="IrCase"/>: its choices (empty for <c>others</c>), its line and statements.</summary>
/// <param name="Text">The choices as written, joined by <c> | </c> (<c>others</c> for the catch-all).</param>
public sealed record IrCaseAlternative(IReadOnlyList<IrChoice> Choices, bool IsOthers, int Line, IReadOnlyList<IrStatement> Body, string Text);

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

    /// <summary>The selector as written: an object with its slice (<c>op(3 downto 0)</c>) or an expression; null when it cannot be read back.</summary>
    public string? SelectorText =>
        !string.IsNullOrWhiteSpace(Selection.SelectorName ?? Selection.Selector?.Name)
            ? (Selection.SelectorName is { Length: > 0 } name ? name : Selection.Selector!.Name).Trim()
              + (Selection.HasSelectorSlice ? $"({Selection.SelectorSliceHigh} downto {Selection.SelectorSliceLow})" : "")
            : string.IsNullOrWhiteSpace(Selection.SelectorExpression) ? null : Selection.SelectorExpression.Trim();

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
                b.IsOthers, b.ConditionLine, BranchBodies[i],
                b.IsOthers ? "others" : string.Join(" | ", b.Choices.Select(c => c.Trim()).Where(c => c.Length > 0))))];
        }
    }

    /// <inheritdoc />
    public override string Text => $"case {(Selection.Selector is { } s ? s.Name : Selection.SelectorExpression)}{(Matching ? "?" : "")}";

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IReadOnlyList<IrStatement>> Blocks => BranchBodies;

    internal override IEnumerable<IrNode> Nodes() => [Selector];

    // The last selector value and the branch it picked (v3.2.5 D6): the choices are matched as text only
    // when the selector changes value. Immutable, swapped whole (two runs may share a compiled design).
    private sealed record Memo(IrValue Selector, int Picked);
    private Memo? _memo;
    private bool? _static;

    // The branch the selector picks now (-1: none, or no selector).
    private int Picked(Values.EvalContext ctx)
    {
        // A choice naming an object that changes, or a slice of the selector: matched every time, as text.
        _static ??= Selection.Branches.All(b => b.Compiled.All(c => c.IsStatic)) && !Selection.HasSelectorSlice;
        if (_static != true || !TrySelectorValue(ctx, out var selector))
            return Selection.SelectorValue(ctx) is { } text ? Selection.SelectBranch(ctx, text) : -1;
        if (_memo is { } memo && memo.Selector == selector) return memo.Picked;
        // The selector's text, from the value just read (an expression is evaluated once).
        int picked = Selection.SelectBranch(ctx, CaseChoice.Clean(selector.ToString()));
        _memo = new Memo(selector, picked);
        return picked;
    }

    // The selector's value now, packed: its expression's, or its object's.
    private bool TrySelectorValue(Values.EvalContext ctx, out IrValue value)
    {
        if (Selection.HasExpressionSelector && Selection.CompiledSelectorExpression is { } expression)
        {
            value = expression.EvaluateArgument(ctx, out _);
            return true;
        }
        if (Selection.Selector is { } selector)
        {
            value = ctx.ReadPacked(selector);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>What the statement reads: its selector (v3.2.5 D6).</summary>
    internal override IEnumerable<object> ReadItems =>
        Selection.CompiledSelectorExpression is { } selector ? [selector] : Selection.Selector is { } named ? [named] : [];

    internal override Flow Execute(Executor x)
    {
        int picked = Picked(x.Context);
        if (picked < 0) return Flow.Next;
        x.ConditionTaken(Selection.Branches[picked].ConditionLine);
        x.PushBlock(BranchBodies[picked]);
        return Flow.Next;
    }
}
