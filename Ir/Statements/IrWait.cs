using Interpreter.Ir.Expressions;
using Parser.Models;
using Interpreter.Engine.Execution;
using Interpreter.Vhdl.Readers;

namespace Interpreter.Ir.Statements;

/// <summary>
/// <c>wait [on …] [until …] [for …]</c>: suspends the process (the engine decides when it resumes). Its clauses are
/// neutral (v3.2.7 C5): the objects whose event resumes it, the parts of signals it names, the <c>until</c> condition
/// and the <c>for</c> timeout, all compiled once; the front-end's statement is only where they come from.
/// </summary>
public sealed class IrWait : IrStatement
{
    private readonly Variable[] _sensitivity;
    private readonly Variable[] _whole;
    private readonly SensitivityPart[] _parts;
    private readonly IrExpr? _condition;
    private readonly Interpreter.Vhdl.Models.TimeExpr? _delay;   // a timeout read each time the wait runs (G112); null when fixed or none
    private readonly long _delayFs;
    private readonly bool _timed;
    private readonly bool _onEvents;
    private readonly bool _forever;
    private readonly IrExpr[] _partReads;     // the parts' compiled names, compared at each event
    private readonly bool _readsFormals;      // a subprogram's slot is among its objects: its signals depend on the call

    private IrWait(Variable[] sensitivity, Variable[] whole, SensitivityPart[] parts, IrExpr? condition,
        Interpreter.Vhdl.Models.TimeExpr? delay, long delayFs, bool timed, bool conditional, bool forever)
    {
        _sensitivity = sensitivity;
        _whole = whole;
        _parts = parts;
        _condition = condition;
        _delay = delay;
        _delayFs = delayFs;
        _timed = timed;
        _onEvents = conditional;
        _forever = forever;
        _partReads = [.. parts.Select(p => p.Value)];
        _readsFormals = sensitivity.Any(v => v.SlotOwner is Interpreter.Vhdl.Models.SubprogramBody);
    }

    /// <summary>The wait the front-end read.</summary>
    internal static IrWait From(WaitForStatement w) =>
        new([.. w.Sensitivity], [.. w.WholeSignals], [.. w.Parts], w.Condition, w.Delay, w.DelayFs, w.IsTimed, w.IsCondition, w.IsTerminal)
        { SourceLine = w.SourceLine };

    /// <summary>
    /// <c>wait on</c> the whole <paramref name="signals"/> and the signal <paramref name="parts"/> at <paramref name="line"/>
    /// (a bare <c>wait;</c> when there are none): the final wait of a process with a sensitivity list, or of the
    /// equivalent process of a concurrent procedure call (LRM 11.4).
    /// </summary>
    internal static IrWait OnSignals(IEnumerable<Variable> signals, IReadOnlyList<SensitivityPart> parts, int line)
    {
        Variable[] whole = [.. signals.Distinct()];
        Variable[] all = [.. whole.Concat(parts.Select(p => p.Signal)).Distinct()];
        return new(all, whole, [.. parts], null, null, 0, false, all.Length > 0, all.Length == 0) { SourceLine = line };
    }

    /// <summary>The objects whose change resumes it (the <c>on</c> list, or those the <c>until</c> condition reads).</summary>
    public IReadOnlyList<IrSignal> On => [.. _sensitivity.Select(v => BoundScope.Resolve(v)).OfType<IrSignal>().Distinct()];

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
            if (_condition is null && _parts.Length == 0 && _sensitivity.Length > 0) parts.Add("on " + string.Join(", ", _sensitivity.Select(v => v.Name)));
            else if (_parts.Length > 0) parts.Add("on " + string.Join(", ", _whole.Select(v => v.Name).Concat(_parts.Select(p => p.Text))));
            if (_condition is { } c) parts.Add("until " + c.Text);
            if (_timed) parts.Add($"for {(TimeoutFs is long fs ? Interpreter.Vhdl.Models.PhysicalTime.Readable((ulong)fs) : "…")}");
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

    /// <summary>
    /// The signals of this run that resume it, resolved where it suspends (<paramref name="ctx"/> holds the calls it is in,
    /// v3.2.7 C5, G147): a signal formal of a procedure stands for its actual's signal, and one bound to a part of a
    /// signal (<c>wait on c</c> with <c>c => v(0)</c>) for the signals that part reads, compared like a part named in the
    /// <c>on</c> list. Without a formal it is the same in every suspension of a run, so it is resolved once per run.
    /// </summary>
    internal WaitKeys Resolve(Values.EvalContext ctx)
    {
        if (ctx.Store is not { } store) return default;
        if (!_readsFormals && _resolved is { } known && ReferenceEquals(known.Store, store)) return known.Keys;
        var all = new List<IrSignal>(_sensitivity.Length);
        var whole = new List<IrSignal>(_sensitivity.Length);
        List<IrExpr>? parts = null;
        foreach (var v in _sensitivity)
        {
            if (Interpreter.Vhdl.Models.Activation.PartReadOf(ctx.Activation, v) is { } actual)
            {
                foreach (var o in IrReads.Objects(actual.Postfix)) Add(all, store.SignalOf(ctx.ObjectOf(o)));
                (parts ??= [.. _partReads]).Add(actual);
                continue;
            }
            var key = store.SignalOf(ctx.ObjectOf(v));
            Add(all, key);
            if (_parts.Length == 0 || _whole.Contains(v)) Add(whole, key);
        }
        var keys = new WaitKeys([.. all], [.. whole], parts is null ? _partReads : [.. parts]);
        if (!_readsFormals) _resolved = new Resolved(store, keys);
        return keys;

        static void Add(List<IrSignal> to, IrSignal? key) { if (key is not null && !to.Contains(key)) to.Add(key); }
    }

    // The keys of the last run that suspended here, when they cannot depend on a call (no subprogram slot in it). Replaced
    // whole, so two runs at once each see a consistent pair (the loser of a race resolves again).
    private sealed record Resolved(SignalStore Store, WaitKeys Keys);
    private Resolved? _resolved;
}

/// <summary>
/// The signals of a run a suspended <see cref="IrWait"/> waits on: <see cref="All"/> resume it; when it names
/// <see cref="Parts"/> of signals, an event resumes it only on a signal in <see cref="Whole"/> or when a part changed.
/// </summary>
internal readonly record struct WaitKeys(IrSignal[] All, IrSignal[] Whole, IrExpr[] Parts);
