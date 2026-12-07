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
public sealed class IrAssign : IrStatement
{
    /// <summary>
    /// An assignment of the parser, with what it runs compiled now (v3.2.5 D5): the assignment of each
    /// branch — never compiled while running —, its condition or the selector's choices.
    /// </summary>
    public IrAssign(IAssignment assignment)
    {
        Assignment = assignment;
        _branches = assignment switch
        {
            Operation op => [new Branch(op, null, null, true)],
            ConditionalAssignment c => [.. c.Branches.Select(b => Prepare(() => c.Prepared(b), b.Condition, b.IsDefault))],
            SelectedAssignment s => [.. s.CompiledChoices().Select(ch => Prepare(() => s.Prepared(ch), null, ch.IsOthers))],
            _ => throw new InvalidOperationException($"internal: assignment {assignment.GetType().Name} has no IR execution"),
        };
    }

    /// <summary>The parsed assignment (its data and description).</summary>
    internal IAssignment Assignment { get; }

    /// <summary>One branch: its assignment (or why it does not compile, raised when it runs), its condition, and whether it is the default.</summary>
    private sealed record Branch(Operation? Op, System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure, IrExpr? Condition, bool IsDefault);

    private readonly Branch[] _branches;

    // A branch whose assignment does not compile keeps the failure: the run stops with it when the branch runs, as before.
    private static Branch Prepare(Func<Operation> prepared, IrExpr? condition, bool isDefault)
    {
        try { return new Branch(prepared(), null, condition, isDefault); }
        catch (Exception e) { return new Branch(null, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e), condition, isDefault); }
    }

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
        Operation op => op.TargetText,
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
        Run(x.Context, x.Scheduler);
        return Flow.Next;
    }

    /// <summary>
    /// Runs the assignment: the branch that applies (the first whose condition holds, the selector's
    /// choice, or the only one) evaluates its value and writes it — a signal through
    /// <paramref name="scheduler"/>'s drivers, with its waveform and delay mechanism; a variable, or
    /// anything without a scheduler (a function body), at once.
    /// </summary>
    public void Run(Values.EvalContext ctx, SignalScheduler? scheduler)
    {
        if (Choose(ctx) is not { } branch) return;
        branch.Failure?.Throw();
        Write(ctx, branch.Op!, scheduler);
    }

    /// <summary>
    /// What the assignment reads, compiled (v3.2.5 D5): the selector and conditions, and each branch's
    /// value, waveform and target indexes — the read set of a concurrent assignment (LRM 11.6).
    /// </summary>
    internal override IEnumerable<object> ReadItems
    {
        get
        {
            var items = new List<object>();
            if (Assignment is SelectedAssignment { CompiledSelector: { } selector }) items.Add(selector);
            foreach (var branch in _branches)
            {
                if (branch.Condition is { } condition) items.Add(condition);
                if (branch.Op is { } op) items.AddRange(op.ReadItems);
            }
            // A branch target is the statement's own (one target for every branch).
            items.AddRange(IrReads.TargetIndexes(Assignment switch
            {
                ConditionalAssignment c => c.Destination,
                SelectedAssignment s => s.Destination,
                _ => null,
            }));
            return items;
        }
    }

    // The branch that runs now, or null when none applies.
    private Branch? Choose(Values.EvalContext ctx)
    {
        switch (Assignment)
        {
            case Operation:
                return _branches[0];
            case ConditionalAssignment c:
                if (!c.TargetDeclared) return null;
                foreach (var branch in _branches)
                    if (branch.IsDefault || branch.Condition is { } condition && condition.Holds(ctx))
                        return branch;
                return null;
            case SelectedAssignment s:
                if (!s.TargetDeclared || string.IsNullOrEmpty(s.SelectorExpression) || _branches.Length == 0) return null;
                var selector = s.CompiledSelector
                    ?? throw new SimulationRuntimeException($"the selector \"{s.SelectorExpression}\" of the selected assignment to \"{s.TargetName}\" did not compile", SourceLine);
                object? result = selector.Evaluate(ctx);
                string value = result is Parser.Models.Variable v ? ctx.Read(v)?.ToString() ?? "" : result?.ToString() ?? "";
                // Numeric selectors compare by value ("0001" matches 1), else by text (CompiledChoice.Select).
                int picked = CompiledChoice.Select(ctx, s.CompiledChoices(), c => c.IsOthers, c => c.Compiled, value, matching: false, numeric: true);
                return picked >= 0 ? _branches[picked] : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Evaluates <paramref name="op"/>'s value and writes it — the one write path of an assignment:
    /// whole or part target, waveform with its delay mechanism through <paramref name="scheduler"/>'s
    /// drivers, or immediate variable (<c>:=</c>) semantics; without a scheduler, immediate.
    /// </summary>
    private static void Write(Values.EvalContext ctx, Operation op, SignalScheduler? scheduler)
    {
        if (scheduler is null) { op.Execute(ctx); return; }
        op.EnsureWritable();
        object computedValue = op.Evaluate(ctx);
        if (op.IsVariableAssignment)
        {
            if (op.AggregateTarget is { } va) va.Assign(ctx, scheduler, computedValue, op.SourceLine, immediate: true);
            else if (op.Target is { } vt) vt.Assign(ctx, scheduler, computedValue, op.SourceLine, immediate: true);
            else throw new InvalidOperationException($"internal: variable assignment without a target at Line {op.SourceLine}");
            return;
        }
        var waveform = op.WaveformValues(ctx, computedValue);
        var mechanism = op.Waveform?.Mechanism ?? DelayMechanism.Inertial;
        long rejectFs = op.RejectFs(ctx);
        if (op.AggregateTarget is { } aggregate)
            aggregate.Schedule(ctx, scheduler, waveform, op.SourceLine, mechanism, rejectFs);
        else if (op.Target is { } target)
            target.Schedule(ctx, scheduler, waveform, op.SourceLine, mechanism, rejectFs);
        else
            throw new InvalidOperationException($"signal assignment without a target at Line {op.SourceLine}");
    }
}
