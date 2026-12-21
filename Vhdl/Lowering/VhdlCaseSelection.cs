using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Readers;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>A VHDL <c>case</c>'s selector and choices as the IR picks and describes them (v3.3.1 F, <see cref="IIrCaseSelection"/>).</summary>
internal sealed class VhdlCaseSelection(CaseStructure selection) : IIrCaseSelection
{
    public IrNode Selector(IrScope scope)
    {
        if (selection.Selector is { } obj)
        {
            var whole = VhdlExpressionTree.ObjectOf(obj, scope);
            return selection.HasSelectorSlice
                ? new IrSlice(whole, VhdlExpressionTree.Number(selection.SelectorSliceHigh), VhdlExpressionTree.Number(selection.SelectorSliceLow),
                    selection.SelectorSliceHigh >= selection.SelectorSliceLow, IrTypeKind.LogicVector,
                    Math.Abs(selection.SelectorSliceHigh - selection.SelectorSliceLow) + 1)
                : whole;
        }
        return selection.CompiledSelectorExpression?.RootIn(scope)
            ?? new IrOpaque(selection.SelectorExpression, "the selector expression did not compile");
    }

    public string? SelectorText =>
        !string.IsNullOrWhiteSpace(selection.SelectorName ?? selection.Selector?.Name)
            ? (selection.SelectorName is { Length: > 0 } name ? name : selection.Selector!.Name).Trim()
              + (selection.HasSelectorSlice ? $"({selection.SelectorSliceHigh} downto {selection.SelectorSliceLow})" : "")
            : string.IsNullOrWhiteSpace(selection.SelectorExpression) ? null : selection.SelectorExpression.Trim();

    public bool Matching => selection.IsMatching;

    public IReadOnlyList<(IReadOnlyList<IrChoice> Choices, bool IsOthers, int Line, string Text)> Alternatives(IrScope scope) =>
        [.. selection.Branches.Select(b => (
            (IReadOnlyList<IrChoice>)(b.IsOthers ? [IrChoiceOthers.Instance] : [.. b.Compiled.Select(c => c.View(scope))]),
            b.IsOthers, b.ConditionLine,
            b.IsOthers ? "others" : string.Join(" | ", b.Choices.Select(c => c.Trim()).Where(c => c.Length > 0))))];

    public string Text => $"case {(selection.Selector is { } s ? s.Name : selection.SelectorExpression)}{(Matching ? "?" : "")}";

    public IEnumerable<object> ReadItems =>
        selection.CompiledSelectorExpression is { } selector ? [selector] : selection.Selector is { } named ? [named] : [];

    public int BranchLine(int index) => selection.Branches[index].ConditionLine;

    // The last selector value and the branch it picked (v3.2.5 D6): the choices are matched as text only
    // when the selector changes value. Immutable, swapped whole (two runs may share a compiled design).
    private sealed record Memo(IrValue Selector, int Picked);

    private Memo? _memo;
    private bool? _static;

    public int Pick(EvalContext ctx)
    {
        // A choice naming an object that changes, or a slice of the selector: matched every time, as text.
        _static ??= selection.Branches.All(b => b.Compiled.All(c => c.IsStatic)) && !selection.HasSelectorSlice;
        if (_static != true || !TrySelectorValue(ctx, out var selector))
            return selection.SelectorValue(ctx) is { } text ? selection.SelectBranch(ctx, text) : -1;
        if (_memo is { } memo && memo.Selector == selector) return memo.Picked;
        // The selector's text, from the value just read (an expression is evaluated once).
        int picked = selection.SelectBranch(ctx, CaseChoice.Clean(selector.ToString()));
        _memo = new Memo(selector, picked);
        return picked;
    }

    // The selector's value now, packed: its expression's, or its object's.
    private bool TrySelectorValue(EvalContext ctx, out IrValue value)
    {
        if (selection.HasExpressionSelector && selection.CompiledSelectorExpression is { } expression)
        {
            value = expression.EvaluateArgument(ctx, out _);
            return true;
        }
        if (selection.Selector is { } selector)
        {
            value = ctx.ReadPacked(selector);
            return true;
        }
        value = default;
        return false;
    }
}
