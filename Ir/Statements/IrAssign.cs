using Interpreter.Interfaces;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Vhdl;
using Interpreter.Models;
using Interpreter.Repositories;
using Interpreter.Services;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>The form of an <see cref="IrAssign"/>.</summary>
public enum IrAssignKind
{
    /// <summary><c>target &lt;= value</c> / <c>target := value</c>.</summary>
    Simple,
    /// <summary><c>target &lt;= v1 when c1 else v2</c>.</summary>
    Conditional,
    /// <summary><c>with sel select target &lt;= v1 when c1, v2 when others</c>.</summary>
    Selected,
}

/// <summary>The target of an assignment.</summary>
public abstract record IrAssignTarget;

/// <summary>
/// An object, whole or a part of it: <paramref name="Path"/> is the object with its selectors
/// (<c>q</c>, <c>q(3)</c>, <c>mem(i)</c>, <c>r.f</c>); <paramref name="Signal"/> is null when the
/// object is not one of the described objects.
/// </summary>
public sealed record IrObjectTarget(IrSignal? Signal, string Name, IrNode Path) : IrAssignTarget
{
    /// <summary>True when only a part is written (an element, a slice or a field).</summary>
    public bool IsPartial => Path is not IrRef;
}

/// <summary>An aggregate target <c>(a, b) &lt;= …</c>: its elements in order.</summary>
public sealed record IrAggregateTarget(IReadOnlyList<IrObjectTarget> Elements) : IrAssignTarget;

/// <summary>
/// One alternative of an assignment: its value, and when it applies (a condition for a
/// conditional assignment, choices for a selected one; neither for a simple one).
/// </summary>
public sealed record IrAssignAlternative(IrNode Value, IrNode? Condition, IReadOnlyList<IrChoice> Choices, bool IsDefault);

/// <summary>A signal or variable assignment: plain, conditional or selected.</summary>
public sealed class IrAssign(IAssignment assignment) : IrStatement
{
    /// <summary>The compiled assignment.</summary>
    internal IAssignment Assignment { get; } = assignment;

    /// <summary>Plain, conditional or selected.</summary>
    public IrAssignKind Kind => Assignment switch
    {
        ConditionalAssignment => IrAssignKind.Conditional,
        SelectedAssignment => IrAssignKind.Selected,
        _ => IrAssignKind.Simple,
    };

    /// <summary>True for a variable assignment (<c>:=</c>), false for a signal assignment (<c>&lt;=</c>).</summary>
    public bool IsVariable => Assignment switch
    {
        Operation op => op.IsVariableAssignment,
        ConditionalAssignment c => c.IsVariableAssignment,
        SelectedAssignment s => s.IsVariableAssignment,
        _ => false,
    };

    /// <summary>What is written.</summary>
    public IrAssignTarget Target
    {
        get
        {
            var scope = BoundScope;
            var (destination, aggregate, text) = Assignment switch
            {
                Operation op => (op.Target, op.AggregateTarget, op.RawData),
                ConditionalAssignment c => (c.Destination, c.AggregateDestination, c.TargetName),
                SelectedAssignment s => (s.Destination, s.AggregateDestination, s.TargetName),
                _ => throw new InvalidOperationException($"internal: assignment {Assignment.GetType().Name} has no IR target"),
            };
            if (destination is not null) return ObjectTarget(destination, scope);
            if (aggregate is not null) return new IrAggregateTarget([.. aggregate.Elements.Select(e => ObjectTarget(e, scope))]);
            // A target the parser could not resolve here (an object declared in a generate's own region):
            // described by its text; readers that need the object say so.
            return new IrObjectTarget(null, TargetText, new IrOpaque(TargetText, $"the target of \"{text}\" (line {SourceLine}) is not resolved to a declared object"));
        }
    }

    private static IrObjectTarget ObjectTarget(AssignmentTarget target, IrScope scope) =>
        new(scope.Resolve(target.Base), target.Base.Name, VhdlExpressionTree.PathOf(target.Path, scope));

    /// <summary>The target as written (<c>y</c>, <c>q(3)</c>, <c>(a, b)</c>).</summary>
    public string TargetText => Assignment switch
    {
        Operation op => Operation.AssignmentSides(op.RawData).Lhs.Trim(),
        ConditionalAssignment c => c.TargetName,
        SelectedAssignment s => s.TargetName,
        _ => string.Empty,
    };

    /// <summary>The selector of a selected assignment as written, or null.</summary>
    public string? SelectorText => (Assignment as SelectedAssignment)?.SelectorExpression;

    /// <summary>The selector of a selected assignment, or null.</summary>
    public IrNode? Selector => Assignment is SelectedAssignment s
        ? s.CompiledSelector?.RootIn(BoundScope) ?? new IrOpaque(s.SelectorExpression, "the selector expression did not compile")
        : null;

    /// <summary>True for a matching selected assignment (<c>select?</c>); Kmila reads none yet.</summary>
    public bool Matching => false;

    /// <summary>The alternatives in order: one for a simple assignment.</summary>
    public IReadOnlyList<IrAssignAlternative> Alternatives
    {
        get
        {
            var scope = BoundScope;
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
    }

    /// <inheritdoc />
    public override string Text => Assignment switch
    {
        Operation op => op.RawData.Trim(),
        ConditionalAssignment c => $"{c.TargetName} {(c.IsVariableAssignment ? ":=" : "<=")} " + string.Join(" else ",
            c.Branches.Select(b => b.IsDefault || b.ConditionExpression is null ? b.ValueExpression : $"{b.ValueExpression} when {b.ConditionExpression}")),
        SelectedAssignment s => $"with {s.SelectorExpression} select {s.TargetName} {(s.IsVariableAssignment ? ":=" : "<=")} " + string.Join(", ",
            s.Choices.Select(ch => $"{ch.ValueExpression} when {(ch.IsOthers ? "others" : string.Join(" | ", ch.Choices))}")),
        _ => Assignment.GetType().Name,
    };

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrNode> Nodes()
    {
        if (Selector is { } selector) yield return selector;
        foreach (var alternative in Alternatives)
        {
            if (alternative.Condition is { } condition) yield return condition;
            yield return alternative.Value;
        }
    }

    internal override Flow Execute(Executor x)
    {
        Assignment.Assign(x.Scheduler);
        return Flow.Next;
    }
}
