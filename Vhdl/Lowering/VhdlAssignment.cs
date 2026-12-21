using Interpreter.Engine.Models;
using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Readers;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>Lowers a VHDL assignment to the IR (v3.3.1 F): the public entry for callers outside the front-end.</summary>
public static class VhdlAssignments
{
    /// <summary>The IR statement of <paramref name="assignment"/> (plain, conditional or selected).</summary>
    public static IrAssign Lower(IAssignment assignment) => new(new VhdlAssignment(assignment)) { SourceLine = assignment.SourceLine };

    /// <summary>The parsed assignment behind a lowered VHDL <paramref name="statement"/>, or null.</summary>
    internal static IAssignment? Of(IrAssign statement) => (statement.View as VhdlAssignment)?.Assignment;
}

/// <summary>
/// A VHDL assignment as the IR runs and describes it (v3.3.1 F, <see cref="IIrAssignView"/>): the assignment of each
/// branch compiled now (v3.2.5 D5) — never while running —, its condition or the selector's choices.
/// </summary>
internal sealed class VhdlAssignment : IIrAssignView
{
    public VhdlAssignment(IAssignment assignment)
    {
        Assignment = assignment;
        Branches = assignment switch
        {
            Operation op => [new IrAssignBranch(VhdlWrites.Of(op), null, null, true, op.ReadItems)],
            ConditionalAssignment c => [.. c.Branches.Select(b => Prepare(() => c.Prepared(b), b.Condition, b.IsDefault))],
            SelectedAssignment s => [.. s.CompiledChoices().Select(ch => Prepare(() => s.Prepared(ch), null, ch.IsOthers))],
            _ => throw new InvalidOperationException($"internal: assignment {assignment.GetType().Name} has no IR execution"),
        };
    }

    /// <summary>The parsed assignment (its data and description).</summary>
    public IAssignment Assignment { get; }

    public IReadOnlyList<IrAssignBranch> Branches { get; }

    // A branch whose assignment does not compile keeps the failure: the run stops with it when the branch runs, as before.
    private static IrAssignBranch Prepare(Func<Operation> prepared, IrExpr? condition, bool isDefault)
    {
        try
        {
            var op = prepared();
            return new IrAssignBranch(VhdlWrites.Of(op), null, condition, isDefault, op.ReadItems);
        }
        catch (Exception e) { return new IrAssignBranch(null, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e), condition, isDefault, []); }
    }

    public IrAssignKind Kind => Assignment switch
    {
        ConditionalAssignment => IrAssignKind.Conditional,
        SelectedAssignment => IrAssignKind.Selected,
        _ => IrAssignKind.Simple,
    };

    public bool IsVariable => Assignment switch
    {
        Operation op => op.IsVariableAssignment,
        ConditionalAssignment c => c.IsVariableAssignment,
        SelectedAssignment s => s.IsVariableAssignment,
        _ => false,
    };

    // A target the parser could not resolve here (an object declared in a generate's own region):
    // described by its text; readers that need the object say so.
    public IrAssignTarget Target(IrScope scope) =>
        Destination?.Describe(scope)
        ?? new IrObjectTarget(null, TargetText, new IrOpaque(TargetText,
            $"the target of \"{(Assignment is Operation op ? op.RawData : TargetText)}\" (line {Assignment.SourceLine}) is not resolved to a declared object"));

    public IrTarget? Destination => Assignment switch
    {
        Operation op => op.Destination,
        ConditionalAssignment c => c.Destination,
        SelectedAssignment s => s.Destination,
        _ => throw new InvalidOperationException($"internal: assignment {Assignment.GetType().Name} has no IR target"),
    };

    public string TargetText => Assignment switch
    {
        Operation op => op.TargetText,
        ConditionalAssignment c => c.TargetName,
        SelectedAssignment s => s.TargetName,
        _ => string.Empty,
    };

    public string? SelectorText => (Assignment as SelectedAssignment)?.SelectorExpression;

    public IrNode? Selector(IrScope scope) => Assignment is SelectedAssignment s
        ? s.CompiledSelector?.RootIn(scope) ?? new IrOpaque(s.SelectorExpression, "the selector expression did not compile")
        : null;

    public IReadOnlyList<IrAssignAlternative> Alternatives(IrScope scope)
    {
        IrNode ValueOf(Operation? op, string text) =>
            op?.Expr.RootIn(scope) ?? new IrOpaque(text, "the value did not compile (it is compiled again when the assignment runs)");
        return Assignment switch
        {
            Operation op => [new IrAssignAlternative(op.Expr.RootIn(scope), null, [], true)],
            ConditionalAssignment c => [.. c.Branches.Select(b => new IrAssignAlternative(
                ValueOf(c.AssignmentOf(b), b.ValueExpression),
                b.IsDefault ? null : b.Condition?.RootIn(scope) ?? new IrOpaque(b.ConditionExpression ?? string.Empty, "the condition did not compile"),
                [], b.IsDefault))],
            SelectedAssignment s => [.. s.CompiledChoices().Select(ch => new IrAssignAlternative(
                ValueOf(s.AssignmentOf(ch), ch.ValueExpression), null,
                ch.IsOthers ? [IrChoiceOthers.Instance] : [.. ch.Compiled.Select(cc => cc.View(scope))],
                ch.IsOthers))],
            _ => throw new InvalidOperationException($"internal: assignment {Assignment.GetType().Name} has no IR alternatives"),
        };
    }

    public string Text => Assignment switch
    {
        Operation op => op.RawData.Trim(),
        ConditionalAssignment c => $"{c.TargetName} {(c.IsVariableAssignment ? ":=" : "<=")} " + string.Join(" else ",
            c.Branches.Select(b => b.IsDefault || b.ConditionExpression is null ? b.ValueExpression : $"{b.ValueExpression} when {b.ConditionExpression}")),
        SelectedAssignment s => $"with {s.SelectorExpression} select {s.TargetName} {(s.IsVariableAssignment ? ":=" : "<=")} " + string.Join(", ",
            s.Choices.Select(ch => $"{ch.ValueExpression} when {(ch.IsOthers ? "others" : string.Join(" | ", ch.Choices))}")),
        _ => Assignment.GetType().Name,
    };

    public IEnumerable<object> ReadItems
    {
        get
        {
            var items = new List<object>();
            if (Assignment is SelectedAssignment { CompiledSelector: { } selector }) items.Add(selector);
            foreach (var branch in Branches)
            {
                if (branch.Condition is { } condition) items.Add(condition);
                items.AddRange(branch.Reads);
            }
            // A branch target is the statement's own (one target for every branch).
            items.AddRange(VhdlReads.TargetIndexes(Assignment switch
            {
                ConditionalAssignment c => c.Destination as AssignmentTarget,
                SelectedAssignment s => s.Destination as AssignmentTarget,
                _ => null,
            }));
            return items;
        }
    }

    public int Pick(EvalContext ctx)
    {
        switch (Assignment)
        {
            case Operation:
                return 0;
            case ConditionalAssignment c:
                if (!c.TargetDeclared) return -1;
                for (int i = 0; i < Branches.Count; i++)
                    if (Branches[i].IsDefault || Branches[i].Condition is { } condition && condition.Holds(ctx))
                        return i;
                return -1;
            case SelectedAssignment s:
                if (!s.TargetDeclared || string.IsNullOrEmpty(s.SelectorExpression) || Branches.Count == 0) return -1;
                var selector = s.CompiledSelector
                    ?? throw new SimulationRuntimeException($"the selector \"{s.SelectorExpression}\" of the selected assignment to \"{s.TargetName}\" did not compile", Assignment.SourceLine);
                string value = selector.EvaluateArgument(ctx, out _).ToString();   // packed (C4b); the same text as the boxed value
                // Numeric selectors compare by value ("0001" matches 1), else by text (CompiledChoice.Select).
                return CompiledChoice.Select(ctx, s.CompiledChoices(), c => c.IsOthers, c => c.Compiled, value, matching: false, numeric: true);
            default:
                return -1;
        }
    }
}
