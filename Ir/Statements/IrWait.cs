using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;

namespace Interpreter.Ir.Statements;

/// <summary>
/// <c>wait [on …] [until …] [for …]</c>: suspends the process (the engine decides when it resumes). Its clauses are
/// neutral (v3.2.7 C5): the objects whose event resumes it, the parts of signals it names, the <c>until</c> condition
/// and the <c>for</c> timeout, all compiled once; the front-end's statement is only where they come from.
/// </summary>
public sealed class IrWait : IrStatement
{
    private readonly IIrWaitSensitivity _sensitivity;
    private readonly IrExpr? _condition;
    private readonly IIrTimeout? _delay;     // a timeout read each time the wait runs (G112); null when fixed or none
    private readonly long _delayFs;
    private readonly bool _timed;
    private readonly bool _onEvents;
    private readonly bool _forever;
    private readonly string? _timeoutText;   // a fixed timeout as the front-end writes it

    /// <summary>A wait whose objects the front-end resolves (<paramref name="sensitivity"/>) and whose clauses are compiled.</summary>
    internal IrWait(IIrWaitSensitivity sensitivity, IrExpr? condition, IIrTimeout? delay, long delayFs, bool timed, bool conditional, bool forever,
        string? timeoutText)
    {
        _sensitivity = sensitivity;
        _condition = condition;
        _delay = delay;
        _delayFs = delayFs;
        _timed = timed;
        _onEvents = conditional;
        _forever = forever;
        _timeoutText = timeoutText;
    }

    /// <summary>The objects whose change resumes it (the <c>on</c> list, or those the <c>until</c> condition reads).</summary>
    public IReadOnlyList<IrSignal> On => _sensitivity.On(BoundScope);

    /// <summary>The <c>until</c> condition, or null.</summary>
    public IrNode? Until => _condition?.RootIn(BoundScope);

    /// <summary>The <c>for</c> timeout in fs when it is fixed; null when there is none or it reads objects (<see cref="HasTimeout"/>).</summary>
    public long? TimeoutFs => !_timed ? null : _delay is null ? _delayFs : null;

    /// <summary>True when there is a <c>for</c> clause.</summary>
    public bool HasTimeout => _timed;

    /// <summary>True for <c>wait;</c>: the process never resumes.</summary>
    public bool Forever => _forever;

    /// <summary>True when an event resumes it (<c>wait on</c> / <c>wait until</c>), whether or not it also has a timeout.</summary>
    internal bool OnEvents => _onEvents;

    /// <inheritdoc />
    public override string Text
    {
        get
        {
            if (_forever) return "wait";
            var parts = new List<string> { "wait" };
            if (_sensitivity.OnText(_condition is not null) is { } on) parts.Add("on " + on);
            if (_condition is { } c) parts.Add("until " + c.Text);
            if (_timed) parts.Add($"for {(TimeoutFs is not null ? _timeoutText : "…")}");
            return string.Join(" ", parts);
        }
    }

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrNode> Nodes() => Until is { } until ? [until] : [];

    // A function evaluates in one instant (no scheduler): a wait reached in it does nothing (rule 26, R2);
    // analysis reports it as what GHDL rejects.
    internal override Flow Execute(Executor x) => x.Scheduler is null ? Flow.Next : Flow.Suspend(this);

    /// <summary>The timeout of this execution in <paramref name="ctx"/>, in femtoseconds (0 without a <c>for</c> clause).</summary>
    internal long CurrentDelayFs(Values.EvalContext ctx) =>
        !_timed ? 0
        : _delay is null ? _delayFs
        : _delay.TryEvaluateFs(ctx, out long fs) ? fs
        : throw new Interpreter.Engine.Models.SimulationRuntimeException("the delay of this 'wait for' is not a time now (its expression read a value without a time unit)", SourceLine);

    /// <summary>
    /// True when the process may resume: the <c>until</c> condition holds, or — for <c>wait on</c> without a
    /// condition — any event on the sensitivity set.
    /// </summary>
    internal bool Holds(Values.EvalContext ctx) => _condition is null ? _onEvents : _condition.Holds(ctx);

    /// <summary>The signals of this run that resume it, resolved where it suspends (<see cref="IIrWaitSensitivity.Resolve"/>).</summary>
    internal WaitKeys Resolve(Values.EvalContext ctx) => _sensitivity.Resolve(ctx);
}

/// <summary>
/// The objects a <see cref="IrWait"/> waits on, as the front-end resolves them (v3.3.1 F): described, written, and the
/// signals of a run, where a formal of a subprogram stands for its actual.
/// </summary>
internal interface IIrWaitSensitivity
{
    /// <summary>The objects whose change resumes it, in <paramref name="scope"/>.</summary>
    IReadOnlyList<IrSignal> On(IrScope scope);
    /// <summary>The <c>on</c> list as written (without <c>on</c>), or null when it is not shown (an <c>until</c> condition reads its objects).</summary>
    string? OnText(bool hasCondition);
    /// <summary>The signals of the run in <paramref name="ctx"/> that resume it, where it suspends.</summary>
    WaitKeys Resolve(Values.EvalContext ctx);
}

/// <summary>A <c>for</c> timeout that reads objects, evaluated when the wait runs (G112).</summary>
internal interface IIrTimeout
{
    /// <summary>The timeout in fs now; false when the value read has no time unit.</summary>
    bool TryEvaluateFs(Values.EvalContext ctx, out long fs);
}

/// <summary>
/// The signals of a run a suspended <see cref="IrWait"/> waits on: <see cref="All"/> resume it; when it names
/// <see cref="Parts"/> of signals, an event resumes it only on a signal in <see cref="Whole"/> or when a part changed.
/// </summary>
internal readonly record struct WaitKeys(IrSignal[] All, IrSignal[] Whole, IrExpr[] Parts);
