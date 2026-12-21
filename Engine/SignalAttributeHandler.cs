using Interpreter.Ir;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Engine;

/// <summary>
/// Handles VHDL signal attributes like 'event, 'last_value, 'stable, 'active, etc.
///
/// Keyed by <see cref="IrSignal"/> (v3.2.3): the engine attaches the run's
/// <see cref="SignalStore"/>, and an expression's reference to a signal — its object, or a
/// subprogram's signal formal forwarding to it — resolves to the signal through it. The
/// engine reports every change explicitly: a delta's commit (<see cref="OnDeltaCommit"/>)
/// and a write from outside the design (<see cref="OnDeposit"/>: clocks, stimuli, Visual Run).
/// `'event` stays instant-scoped (cleared at the end of each instant): a strict per-delta
/// rewrite regressed clocked processes whose wake-up depends on the instant-persistent flag.
/// </summary>
public class SignalAttributeHandler
{
    /// <summary>The run's store: resolves an expression's object to its signal.</summary>
    private SignalStore? _store;
    /// <summary>Value the signal held immediately BEFORE its most recent transition.</summary>
    private readonly Dictionary<IrSignal, IrValue> _previousValues = new();
    /// <summary>Signals that changed in the current instant (instant-scoped `'event`).</summary>
    private readonly HashSet<IrSignal> _active = new();
    /// <summary>The moment of each signal's most recent transition, for `'stable(T)`.</summary>
    private readonly Dictionary<IrSignal, SimTime> _lastChangeMoments = new();
    /// <summary>
    /// Tier 4.1 close-out: transitions in the current delta only (cleared by
    /// <see cref="BeginDelta"/>), for the opt-in <see cref="HadEventThisDelta"/>.
    /// </summary>
    private readonly Dictionary<IrSignal, int> _deltaTransitionCount = new();
    /// <summary>
    /// The current moment: the instant entered (<see cref="EnterTime"/>, delta 0) or the
    /// last commit in it (<see cref="OnDeltaCommit"/>). Used by GetStable(T).
    /// </summary>
    private SimTime _now;

    /// <summary>The current simulation time in femtoseconds (VHDL <c>now</c>), set by the engine at each time step.</summary>
    public long NowFs => (long)_now.Fs;

    /// <summary>Enters the instant <paramref name="fs"/> (its delta 0): <c>now</c> and the moment `'stable(T)` measures from (G117).</summary>
    public void EnterTime(ulong fs) => _now = new SimTime(fs, 0);

    // The run's logic system (IrDesign.Logic): what an edge is (v3.3.1 C).
    private IrLogicSystem? _logic;

    /// <summary>
    /// Starts tracking the objects of <paramref name="store"/> (a fresh run: Bug #18 — no state
    /// of a previous run survives): each starts with its current value and no event.
    /// </summary>
    internal void Attach(SignalStore store, IrLogicSystem logic)
    {
        Reset();
        _store = store;
        _logic = logic;
        foreach (var signal in store.Objects) _previousValues[signal] = store.Read(signal);
    }

    /// <summary>
    /// Tier 4.1: the signals a delta's commit changed, each with the value it had before.
    /// Their `'event`, `'last_value` and last-change moment follow.
    /// </summary>
    /// <param name="oldValues">signal → value immediately before this commit.</param>
    /// <param name="time">The moment of the commit (as recorded in the history).</param>
    internal void OnDeltaCommit(IReadOnlyDictionary<IrSignal, IrValue> oldValues, SimTime time)
    {
        _now = time;
        foreach (var (sig, oldVal) in oldValues)
        {
            OnDeposit(sig, oldVal, time);
            _deltaTransitionCount.TryGetValue(sig, out int c);
            _deltaTransitionCount[sig] = c + 1;
        }
    }

    /// <summary>
    /// <paramref name="signal"/> changed from <paramref name="oldValue"/> at <paramref name="time"/>:
    /// a write from outside the design (a clock edge, a stimulus, a Visual Run input), or one
    /// change of a delta's commit.
    /// </summary>
    internal void OnDeposit(IrSignal signal, IrValue oldValue, SimTime time)
    {
        _previousValues[signal] = oldValue;
        _lastChangeMoments[signal] = time;
        _active.Add(signal);
    }

    /// <summary>
    /// Tier 4.1 close-out: clears the per-delta transition counters at the top of every delta
    /// so <see cref="HadEventThisDelta"/> reads reflect only the current delta.
    /// </summary>
    public void BeginDelta() => _deltaTransitionCount.Clear();

    /// <summary>
    /// Opt-in per-delta `'event` predicate for the pathological 0→1→0-within-an-instant case:
    /// true iff <paramref name="signal"/> transitioned in the delta just committed.
    /// </summary>
    internal bool EventThisDelta(IrSignal? signal) => signal is not null && _deltaTransitionCount.TryGetValue(signal, out int c) && c > 0;

    /// <summary>
    /// Instant boundary: clears `'event` so the next instant's wake-ups see it settle at
    /// false before the next event fires.
    /// </summary>
    public void ClearEventsAtInstantEnd() => _active.Clear();

    /// <summary>The run's signals (null before a run attaches its store).</summary>
    internal SignalStore? Store => _store;

    /// <summary>signal'event — true iff <paramref name="signal"/> changed value in the current instant (false for none).</summary>
    internal bool Event(IrSignal? signal) => signal is not null && _active.Contains(signal);

    /// <summary>The value <paramref name="signal"/> held immediately before its most recent transition; false when it never changed.</summary>
    internal bool TryLastValue(IrSignal? signal, out IrValue value)
    {
        if (signal is not null && _previousValues.TryGetValue(signal, out value)) return true;
        value = default;
        return false;
    }

    /// <summary>
    /// Tier 4.1: signal'stable(T) — true iff <paramref name="signal"/> has NOT changed for
    /// at least <paramref name="elapsedFs"/> femtoseconds: the time since its last
    /// change is more than T, or exactly T and the current delta is not before the
    /// change's (the moments compare as instant, then delta).
    /// </summary>
    internal bool Stable(IrSignal? signal, long elapsedFs)
    {
        var last = signal is not null ? _lastChangeMoments.GetValueOrDefault(signal) : default;
        if (_now.Fs < last.Fs) return false;
        ulong since = _now.Fs - last.Fs;
        ulong t = (ulong)Math.Max(0, elapsedFs);
        return since > t || (since == t && _now.Delta >= last.Delta);
    }

    /// <summary>
    /// True when the change from <paramref name="before"/> to <paramref name="now"/> is a rising (or, with
    /// <paramref name="rising"/> false, a falling) edge by the run's logic system (IEEE 1164: <c>To_X01</c> of both).
    /// </summary>
    internal bool IsEdge(IrValue before, IrValue now, bool rising, string signalName)
    {
        var logic = _logic ?? throw new InvalidOperationException(
            $"internal: the edge of {signalName} was asked before the run attached its logic system (DeltaCycleEngine.Initialize attaches it)");
        char b = State(before), n = State(now);
        return rising ? logic.IsRising(b, n) : logic.IsFalling(b, n);
    }

    // The current value, packed: a one-element logic value reads its state without text (v3.2.5 D2).
    private static char State(IrValue value) =>
        value.Kind == IrValueKind.Logic ? value.LogicChar : State((object)value.ToString());

    // A value held as text ('1', "1"): its one character, or X (no level) for anything longer.
    private static char State(object? value)
    {
        string v = value?.ToString()?.Replace("'", "").Replace("\"", "") ?? "";
        return v.Length == 1 ? v[0] : 'X';
    }

    /// <summary>Clears per-simulation state. Called from <see cref="Attach"/>.</summary>
    public void Reset()
    {
        _store = null;
        _previousValues.Clear();
        _active.Clear();
        _lastChangeMoments.Clear();
        _deltaTransitionCount.Clear();
        _now = default;
    }
}
