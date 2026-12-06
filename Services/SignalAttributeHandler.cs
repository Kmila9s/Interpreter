using Interpreter.Ir;
using Interpreter.Models;
using Parser.Models;

namespace Interpreter.Services;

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

    private static SignalAttributeHandler? _instance;
    /// <summary>Lazily-created process-wide singleton instance.</summary>
    public static SignalAttributeHandler Instance => _instance ??= new SignalAttributeHandler();

    /// <summary>
    /// Starts tracking the objects of <paramref name="store"/> (a fresh run: Bug #18 — no state
    /// of a previous run survives): each starts with its current value and no event.
    /// </summary>
    internal void Attach(SignalStore store)
    {
        Reset();
        _store = store;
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
    public bool HadEventThisDelta(Variable signal) =>
        SignalOf(signal) is { } s && _deltaTransitionCount.TryGetValue(s, out int c) && c > 0;

    /// <summary>
    /// Instant boundary: clears `'event` so the next instant's wake-ups see it settle at
    /// false before the next event fires.
    /// </summary>
    public void ClearEventsAtInstantEnd() => _active.Clear();

    /// <summary>The signal <paramref name="signal"/> refers to (its own, or a formal's actual), or null when it is not one of the run's.</summary>
    private IrSignal? SignalOf(Variable signal) => _store?.SignalOf(signal);

    /// <summary>signal'event — true iff signal changed value in the current instant.</summary>
    public bool GetEvent(Variable signal) => SignalOf(signal) is { } s && _active.Contains(s);

    /// <summary>
    /// signal'last_value — the value the signal held immediately before its most recent
    /// transition. Falls back to the current value if it has never transitioned.
    /// </summary>
    public object GetLastValue(Variable signal) => Operator.Box(LastValue(signal), null) ?? new object();

    /// <summary><see cref="GetLastValue"/>, packed (v3.2.6 R2).</summary>
    internal IrValue LastValue(Variable signal) =>
        SignalOf(signal) is { } s && _previousValues.TryGetValue(s, out var v) ? v : StoreCell.PackedOf(signal);

    /// <summary>signal'stable — no-arg form: true iff no `'event` right now.</summary>
    public bool GetStable(Variable signal) => !GetEvent(signal);

    /// <summary>
    /// Tier 4.1: signal'stable(T) — true iff the signal has NOT changed for
    /// at least <paramref name="elapsedFs"/> femtoseconds: the time since its last
    /// change is more than T, or exactly T and the current delta is not before the
    /// change's (the moments compare as instant, then delta).
    /// </summary>
    public bool GetStable(Variable signal, long elapsedFs)
    {
        var last = SignalOf(signal) is { } s ? _lastChangeMoments.GetValueOrDefault(s) : default;
        if (_now.Fs < last.Fs) return false;
        ulong since = _now.Fs - last.Fs;
        ulong t = (ulong)Math.Max(0, elapsedFs);
        return since > t || (since == t && _now.Delta >= last.Delta);
    }

    /// <summary>signal'active — treated as an alias for 'event today (no driver-transaction model yet).</summary>
    public bool GetActive(Variable signal) => GetEvent(signal);

    /// <summary>
    /// <c>rising_edge</c>: an event with <c>To_X01(last_value) = '0'</c> and <c>To_X01(value) = '1'</c>
    /// (IEEE 1164), so <c>U→1</c> and <c>X→1</c> are not rising edges and <c>0→H</c> is.
    /// </summary>
    public bool IsRisingEdge(Variable signal) => IsEdge(signal, '0', '1');

    /// <summary><c>falling_edge</c>: an event with <c>To_X01(last_value) = '1'</c> and <c>To_X01(value) = '0'</c>.</summary>
    public bool IsFallingEdge(Variable signal) => IsEdge(signal, '1', '0');

    private bool IsEdge(Variable signal, char from, char to) =>
        GetEvent(signal) && Level(StoreCell.PackedOf(signal)) == to && Level(LastValue(signal)) == from;

    // The current value, packed: a std_logic reads its level without text (v3.2.5 D2).
    private static char Level(IrValue value) =>
        value.Kind == IrValueKind.Logic ? StdLogic.ToX01(value.LogicChar) : Level((object)value.ToString());

    private static char Level(object? value)
    {
        string v = value?.ToString()?.Replace("'", "").Replace("\"", "") ?? "";
        return v.Length == 1 ? StdLogic.ToX01(v[0]) : 'X';
    }

    /// <summary>Clears per-simulation state. Called from <c>DeltaCycleEngine.Reset</c> and <see cref="Attach"/>.</summary>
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
