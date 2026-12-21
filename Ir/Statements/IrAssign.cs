using Interpreter.Ir.Expressions;
using Interpreter.Engine;
using Interpreter.Engine.Execution;

namespace Interpreter.Ir.Statements;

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

/// <summary>
/// One branch of an assignment: what it writes (or why it does not compile, raised when it runs), its condition, whether
/// it is the default, and what it reads (for the read set).
/// </summary>
internal sealed record IrAssignBranch(IrWrite? Write, System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure, IrExpr? Condition,
    bool IsDefault, IEnumerable<object> Reads);

/// <summary>
/// An assignment as the front-end reads, chooses and describes it (v3.3.1 F): its branches, compiled once, the branch
/// that applies now, and what the descriptive IR shows. The IR runs the branch it picks.
/// </summary>
internal interface IIrAssignView
{
    /// <summary>The branches, in order (one for a simple assignment).</summary>
    IReadOnlyList<IrAssignBranch> Branches { get; }
    /// <summary>The branch that applies now (the first whose condition holds, the selector's choice, the only one), or -1.</summary>
    int Pick(Values.EvalContext ctx);
    /// <summary>Plain, conditional or selected.</summary>
    IrAssignKind Kind { get; }
    /// <summary>True for a variable assignment.</summary>
    bool IsVariable { get; }
    /// <summary>The target as written.</summary>
    string TargetText { get; }
    /// <summary>The resolved target every branch writes; null when it could not be resolved.</summary>
    IrTarget? Destination { get; }
    /// <summary>What is written, described in <paramref name="scope"/>.</summary>
    IrAssignTarget Target(IrScope scope);
    /// <summary>The selector as written, or null.</summary>
    string? SelectorText { get; }
    /// <summary>The selector, described, or null.</summary>
    IrNode? Selector(IrScope scope);
    /// <summary>The alternatives, described.</summary>
    IReadOnlyList<IrAssignAlternative> Alternatives(IrScope scope);
    /// <summary>The statement as written.</summary>
    string Text { get; }
    /// <summary>What it reads: the selector, conditions, values, waveforms and target indexes (LRM 11.6).</summary>
    IEnumerable<object> ReadItems { get; }
}

/// <summary>A signal or variable assignment: plain, conditional or selected.</summary>
public sealed class IrAssign : IrStatement
{
    /// <summary>An assignment read by the front-end (<see cref="IIrAssignView"/>).</summary>
    internal IrAssign(IIrAssignView view) => View = view;

    /// <summary>The front-end's reading of the assignment.</summary>
    internal IIrAssignView View { get; }

    /// <summary>Plain, conditional or selected.</summary>
    public IrAssignKind Kind => View.Kind;

    /// <summary>True for a variable assignment (<c>:=</c>), false for a signal assignment (<c>&lt;=</c>).</summary>
    public bool IsVariable => View.IsVariable;

    /// <summary>What is written.</summary>
    public IrAssignTarget Target => View.Target(BoundScope);

    /// <summary>The resolved target every branch writes; null when the parser could not resolve it.</summary>
    internal IrTarget? Destination => View.Destination;

    /// <summary>The target as written (<c>y</c>, <c>q(3)</c>, <c>(a, b)</c>).</summary>
    public string TargetText => View.TargetText;

    /// <summary>The selector of a selected assignment as written, or null.</summary>
    public string? SelectorText => View.SelectorText;

    /// <summary>The selector of a selected assignment, or null.</summary>
    public IrNode? Selector => View.Selector(BoundScope);

    /// <summary>True for a matching selected assignment (<c>select?</c>); Kmila reads none yet.</summary>
    public bool Matching => false;

    /// <summary>The alternatives in order: one for a simple assignment.</summary>
    public IReadOnlyList<IrAssignAlternative> Alternatives => View.Alternatives(BoundScope);

    /// <inheritdoc />
    public override string Text => View.Text;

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
        int picked = View.Pick(ctx);
        if (picked < 0) return;
        var branch = View.Branches[picked];
        branch.Failure?.Throw();
        branch.Write!.Run(ctx, scheduler);
    }

    /// <summary>
    /// What the assignment reads, compiled (v3.2.5 D5): the selector and conditions, and each branch's
    /// value, waveform and target indexes — the read set of a concurrent assignment (LRM 11.6).
    /// </summary>
    internal override IEnumerable<object> ReadItems => View.ReadItems;
}
