using Parser.Models;
using Interpreter.Engine;
using Interpreter.Ir;
using Interpreter.Ir.Statements;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Readers;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>The waits of a VHDL design as the IR runs them (v3.3.1 F, out of <see cref="IrWait"/>).</summary>
internal static class VhdlWaits
{
    /// <summary>The wait the front-end read.</summary>
    public static IrWait Of(WaitForStatement w) =>
        new(new VhdlWaitSensitivity([.. w.Sensitivity], [.. w.WholeSignals], [.. w.Parts]), w.Condition, w.Delay, w.DelayFs,
            w.IsTimed, w.IsCondition, w.IsTerminal, PhysicalTime.Readable((ulong)w.DelayFs))
        { SourceLine = w.SourceLine };

    /// <summary>
    /// <c>wait on</c> the whole <paramref name="signals"/> and the signal <paramref name="parts"/> at <paramref name="line"/>
    /// (a bare <c>wait;</c> when there are none): the final wait of a process with a sensitivity list, or of the
    /// equivalent process of a concurrent procedure call (LRM 11.4).
    /// </summary>
    public static IrWait OnSignals(IEnumerable<Variable> signals, IReadOnlyList<SensitivityPart> parts, int line)
    {
        Variable[] whole = [.. signals.Distinct()];
        Variable[] all = [.. whole.Concat(parts.Select(p => p.Signal)).Distinct()];
        return new(new VhdlWaitSensitivity(all, whole, [.. parts]), null, null, 0, false, all.Length > 0, all.Length == 0, null)
        { SourceLine = line };
    }
}

/// <summary>
/// The objects a VHDL wait waits on (v3.3.1 F, <see cref="IIrWaitSensitivity"/>): its sensitivity, the whole signals and
/// the parts of signals it names, compiled once.
/// </summary>
internal sealed class VhdlWaitSensitivity : IIrWaitSensitivity
{
    private readonly Variable[] _sensitivity;
    private readonly Variable[] _whole;
    private readonly SensitivityPart[] _parts;
    private readonly Ir.IrExpr[] _partReads;  // the parts' compiled names, compared at each event
    private readonly bool _readsFormals;      // a subprogram's slot is among its objects: its signals depend on the call

    public VhdlWaitSensitivity(Variable[] sensitivity, Variable[] whole, SensitivityPart[] parts)
    {
        _sensitivity = sensitivity;
        _whole = whole;
        _parts = parts;
        _partReads = [.. parts.Select(p => p.Value)];
        _readsFormals = sensitivity.Any(v => v.SlotOwner is SubprogramBody);
    }

    public IReadOnlyList<IrSignal> On(IrScope scope) => [.. _sensitivity.Select(scope.Resolve).OfType<IrSignal>().Distinct()];

    public string? OnText(bool hasCondition) =>
        !hasCondition && _parts.Length == 0 && _sensitivity.Length > 0 ? string.Join(", ", _sensitivity.Select(v => v.Name))
        : _parts.Length > 0 ? string.Join(", ", _whole.Select(v => v.Name).Concat(_parts.Select(p => p.Text)))
        : null;

    /// <summary>
    /// The signals of this run that resume it, resolved where it suspends (<paramref name="ctx"/> holds the calls it is in,
    /// v3.2.7 C5, G147): a signal formal of a procedure stands for its actual's signal, and one bound to a part of a
    /// signal (<c>wait on c</c> with <c>c => v(0)</c>) for the signals that part reads, compared like a part named in the
    /// <c>on</c> list. Without a formal it is the same in every suspension of a run, so it is resolved once per run.
    /// </summary>
    public WaitKeys Resolve(EvalContext ctx)
    {
        if (ctx.Store is not { } store) return default;
        if (!_readsFormals && _resolved is { } known && ReferenceEquals(known.Store, store)) return known.Keys;
        var all = new List<IrSignal>(_sensitivity.Length);
        var whole = new List<IrSignal>(_sensitivity.Length);
        List<Ir.IrExpr>? parts = null;
        foreach (var v in _sensitivity)
        {
            if (Activation.PartReadOf(ctx.Activation, v) is { } actual)
            {
                foreach (var o in VhdlReads.Objects(actual.Postfix)) Add(all, store.SignalOf(ctx.ObjectOf(o)));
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
