using Interpreter.Ir;
using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Engine;

/// <summary>Delay mechanism of a signal assignment (<c>transport</c> or <c>[reject t] inertial</c>, the default).</summary>
public enum DelayMechanism { Inertial, Transport }

/// <summary>One element of a waveform: <c>value after t</c>, packed, the delay in femtoseconds (<paramref name="AfterFs"/> = 0: the next delta).</summary>
public readonly record struct WaveformElement(IrValue Value, long AfterFs);

/// <summary>
/// One element of a waveform as a target writes it (<see cref="SignalScheduler.ScheduleWaveform"/>): the value encoded for the
/// signal or part written, not yet packed as a driving value, and its delay in femtoseconds.
/// </summary>
public readonly record struct AssignedElement(object? Value, long AfterFs);

/// <summary>
/// The signal update machinery of the delta-cycle engine, with VHDL's driver
/// model (IEEE 1076 §14.7): every process — and every concurrent statement,
/// which is a process — that assigns a signal owns a <em>driver</em> of it. A
/// driver holds its current value and its projected waveform (pending
/// transactions); assignments edit the waveform (transport, inertial with
/// pulse rejection), the transactions mature at their time, and the signal
/// takes the resolution of all its drivers: the IEEE 1164 table for
/// std_logic-based types (<see cref="StdLogic.Resolve"/>), and an error for
/// an unresolved type with more than one driver («several sources»).
/// </summary>
/// <remarks>
/// The writing process is the <see cref="CurrentOwner"/> the engine sets while
/// it runs a process or a concurrent statement (procedures write with their
/// caller's driver). A driver covers the scalar subelements its assignments
/// name statically (<c>v(3 downto 2)</c>, <c>p.lo</c>) and the whole signal
/// when an index is dynamic (<c>w(i)</c>). A signal with one driver covering
/// it whole takes that driver's value as is (no resolution).
/// </remarks>
public class SignalScheduler
{
    /// <summary>A pending transaction of one driver.</summary>
    private sealed class Transaction
    {
        /// <summary>The instant it matures at, in femtoseconds.</summary>
        public ulong AtFs;
        /// <summary>True when due in the next delta (zero delay, or matured).</summary>
        public bool Now;
        public (int Start, int Width)? Span;
        /// <summary>The value (for a part, its characters), packed (v3.2.5 D2; the only form since v3.2.6 R2).</summary>
        public IrValue Value;
        public int Line;
        public long Seq;
    }

    /// <summary>One driver: its owner, current driving value, coverage and projected waveform.</summary>
    private sealed class Driver
    {
        public required object Owner;
        /// <summary>The driving value, packed (v3.2.5 D2; the only form since v3.2.6 R2).</summary>
        public IrValue Value;
        /// <summary>The positions (characters of the value) this driver drives; null = the whole signal.</summary>
        public bool[]? Covers;
        /// <summary>Pending transactions in time order (the ones due now first, in statement order).</summary>
        public readonly List<Transaction> Waveform = [];
    }

    /// <summary>The drivers of one signal.</summary>
    private sealed class SignalDrivers
    {
        public required Variable Signal;
        /// <summary>The cell that holds the signal's value in the attached run (<see cref="Attach"/>); null for an object outside a run's store.</summary>
        public StoreCell? Cell;
        public readonly List<Driver> Drivers = [];
        /// <summary>True for a resolved type (std_logic…): its IR object's declared type (v3.3.1 B).</summary>
        public required bool Resolved;
        /// <summary>The signal's value before any driver existed: a new driver's initial driving value.</summary>
        public IrValue Initial;
        /// <summary>The signal's type: how a driving value packs.</summary>
        public IrTypeKind Kind;

        /// <summary><paramref name="value"/> packed as a value of this signal.</summary>
        public IrValue Pack(object? value) => IrValues.Of(value, Kind, Signal.EnumLiterals);

        /// <summary>The value the signal holds now: its run cell's, or its own.</summary>
        public IrValue Current => Cell?.Packed ?? Pack(Signal.Value);

        /// <summary>An assigned <paramref name="value"/> (the whole signal's, or a part's characters) packed as a driving value.</summary>
        public IrValue PackAssigned(object? value) => Pack(value);
    }

    /// <summary>Owner of writes made outside any process (tests, legacy callers).</summary>
    public static readonly object AnonymousOwner = new();

    /// <summary>Owner of the stimulus driving an <c>inout</c> port of the top from outside the design.</summary>
    public static readonly object ExternalOwner = new();

    // By the object that holds the value (one per signal of the run), never by name.
    private readonly Dictionary<Variable, SignalDrivers> _signals = new(ReferenceEqualityComparer.Instance);
    private readonly List<SignalDrivers> _active = [];
    private readonly HashSet<SignalDrivers> _activeSet = new(ReferenceEqualityComparer.Instance);
    private readonly TimeQueue<SignalDrivers> _future = new();
    private readonly object _lock = new();
    private long _seq;
    private int _pendingNow;
    private ulong _nowFs;

    /// <summary>
    /// The process or concurrent statement whose assignments are being executed:
    /// the owner of the drivers they write. Set by the engine around each run
    /// (<see cref="OwnedBy"/>); null means <see cref="AnonymousOwner"/>.
    /// </summary>
    public object? CurrentOwner { get; set; }

    /// <summary>Makes <paramref name="owner"/> the <see cref="CurrentOwner"/> until the returned scope is disposed (nesting restores the previous one).</summary>
    public OwnerScope OwnedBy(object owner)
    {
        var previous = CurrentOwner;
        CurrentOwner = owner;
        return new OwnerScope(this, previous);
    }

    /// <summary>Restores the previous <see cref="CurrentOwner"/> on dispose.</summary>
    public readonly struct OwnerScope(SignalScheduler scheduler, object? previous) : IDisposable
    {
        /// <inheritdoc/>
        public void Dispose() => scheduler.CurrentOwner = previous;
    }

    /// <summary>
    /// The line every transaction records instead of its statement's own while a subprogram
    /// body of another file runs (v3.2.4): the line of the outermost call to it in the parsed
    /// text, set by the executor. The lines a run reports (breakpoints, the active line)
    /// are lines of the parsed text; a body of another file has its own. Null otherwise.
    /// Errors keep the statement's line (the executor locates them in that file).
    /// </summary>
    internal int? CallSiteLine { get; set; }

    private readonly Dictionary<Variable, int> _changedScratch = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Variable, IrValue> _oldValuesScratch = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Schedules <paramref name="newValue"/> for the next delta (a zero-delay,
    /// inertial assignment by the <see cref="CurrentOwner"/>).
    /// </summary>
    /// <param name="target">The signal written.</param>
    /// <param name="newValue">The value (for a part, its characters).</param>
    /// <param name="sourceLine">1-based source line of the statement (0 = unknown).</param>
    /// <param name="span">The part written (start and width in the value string), or null for the whole signal.</param>
    public void Schedule(Variable target, object newValue, int sourceLine = 0, (int Start, int Width)? span = null) =>
        ScheduleWaveform(target, [new AssignedElement(newValue, 0)], sourceLine, span, wholeDriver: false, DelayMechanism.Inertial, -1);

    /// <summary>
    /// Schedules a waveform (<c>v1 after t1, v2 after t2, …</c>) on the
    /// <see cref="CurrentOwner"/>'s driver of <paramref name="target"/>, editing
    /// its projected waveform as the LRM does: transactions at or after the
    /// first new one are deleted; with <see cref="DelayMechanism.Inertial"/>,
    /// the older ones inside the pulse-rejection window
    /// (<paramref name="rejectFs"/>, or the first delay when negative) are
    /// deleted too unless they lead, with the new value, up to it.
    /// </summary>
    /// <param name="elements">The values as written (the whole signal's, or a part's characters), packed here as driving values of its type, and their delays.</param>
    public void ScheduleWaveform(Variable target, IReadOnlyList<AssignedElement> elements, int sourceLine,
        (int Start, int Width)? span, bool wholeDriver, DelayMechanism mechanism, long rejectFs)
    {
        if (elements.Count == 0) return;
        lock (_lock)
        {
            var signal = SignalOf(target);
            var driver = DriverOf(signal, CurrentOwner ?? AnonymousOwner, span, wholeDriver, sourceLine);
            for (int i = 0; i < elements.Count; i++)
            {
                var e = elements[i];
                var t = new Transaction
                {
                    Now = e.AfterFs <= 0,
                    AtFs = e.AfterFs <= 0 ? _nowFs : _nowFs + (ulong)e.AfterFs,
                    Span = span,
                    Value = signal.PackAssigned(e.Value),
                    Line = CallSiteLine ?? sourceLine,
                    Seq = ++_seq,
                };
                if (i == 0) Preempt(driver, t, mechanism, rejectFs < 0 ? e.AfterFs : rejectFs);
                Insert(driver, t);
                if (t.Now)
                {
                    _pendingNow++;
                    Activate(signal);
                }
                else
                {
                    _future.Add(t.AtFs, signal);
                }
            }
        }
    }

    /// <summary>
    /// Creates <paramref name="owner"/>'s driver of <paramref name="target"/> (its <paramref name="span"/>, or the whole
    /// signal) before it assigns (v3.2.7 G150, LRM 14.7.2): it drives the signal's initial value until then.
    /// </summary>
    /// <exception cref="SimulationRuntimeException">An unresolved signal gets a second driver (several sources, at <paramref name="line"/>).</exception>
    internal void DeclareDriver(Variable target, object owner, (int Start, int Width)? span, bool wholeDriver, int line)
    {
        lock (_lock) DriverOf(SignalOf(target), owner, span, wholeDriver, line);
    }

    /// <summary>
    /// Sets the value the outside world drives on <paramref name="target"/> (the
    /// stimulus of an <c>inout</c> port of the top, or of a part of it) and
    /// resolves the signal now against the design's drivers: an external
    /// change, like a stimulus on an input, seen as an event of this time.
    /// </summary>
    public void DriveExternal(Variable target, object value, (int Start, int Width)? span = null)
    {
        lock (_lock)
        {
            var signal = SignalOf(target);
            var driver = DriverOf(signal, ExternalOwner, span, wholeDriver: false, line: 0);
            Drive(signal, driver, span, signal.PackAssigned(value));
            Write(signal, Resolved(signal));
        }
    }

    // The run whose cells the signals' resolved values go to (v3.2.7 C3b); null: the objects' own values (a test's scheduler).
    private SignalStore? _store;

    /// <summary>Makes this scheduler write the resolved values of the design's signals to <paramref name="store"/>'s cells (a run's).</summary>
    internal void Attach(SignalStore store, IrLogicSystem logic)
    {
        lock (_lock) { _store = store; _logic = logic; }
    }

    // The run's logic system (IrDesign.Logic): how the drivers of a resolved signal resolve (v3.3.1 C).
    private IrLogicSystem? _logic;

    private SignalDrivers SignalOf(Variable target)
    {
        if (!_signals.TryGetValue(target, out var signal))
        {
            _signals[target] = signal = new SignalDrivers
            {
                Signal = target,
                Cell = target.SlotOwner is DesignCells cells ? _store?.CellOf(cells, target.SlotIndex) : null,
                // The IR object's declared type; an object outside the run's store (a generate copy's signal, until v3.3.1 D
                // gives it a cell) still asks its parsed type.
                Resolved = target.SlotOwner is DesignCells owner && owner.SignalOf(target) is { } ir
                    ? ir.DeclaredType.Resolved : TypeMarks.IsResolved(target),
                Kind = Interpreter.Vhdl.Lowering.VhdlTypes.KindOf(target),
            };
            signal.Initial = signal.Current;
        }
        return signal;
    }

    /// <summary>
    /// Sets <paramref name="driver"/>'s driving value from a write of <paramref name="value"/> to
    /// <paramref name="span"/> (null: the whole signal).
    /// </summary>
    private static void Drive(SignalDrivers signal, Driver driver, (int Start, int Width)? span, IrValue value) =>
        driver.Value = span is { } part
            ? signal.Pack(VectorIndexing.Write(signal.Signal, driver.Value.ToString(), part, value.ToString()))
            : value;

    /// <summary>
    /// Writes the resolved value to the signal's run cell (v3.2.6 R2: packed, the object readers box it when
    /// they read) and returns it as held.
    /// </summary>
    private static IrValue Write(SignalDrivers signal, IrValue packed)
    {
        if (signal.Cell is { } cell)
        {
            cell.Write(packed);
            return packed;
        }
        // An object outside a run's store (a test's own scheduler): its setter fits the value to its shape.
        signal.Signal.Value = Operator.Box(packed, null)!;
        return signal.Current;
    }

    /// <summary>
    /// The driver of <paramref name="owner"/> on <paramref name="signal"/>, created
    /// on its first assignment (driving the signal's initial value) and widened
    /// to cover the part written. A second driver of an unresolved type is the
    /// «several sources for unresolved signal» error of GHDL's elaboration.
    /// </summary>
    // GHDL's «several sources» (it rejects the design when it elaborates), with the drivers: the ones the signal
    // has and the one that is added now (owner), and what to do.
    private static SimulationRuntimeException SeveralSources(SignalDrivers signal, int line, object owner)
    {
        var others = signal.Drivers.Where(d => !ReferenceEquals(d.Owner, owner)).Select(d => Who(d.Owner)).Distinct();
        return new($"several sources for unresolved signal \"{signal.Signal.Name}\": driven by {string.Join(", ", others)} and by {Who(owner)} " +
                   "(LRM 14.7.2: a signal of an unresolved type has one driver per element); drive it from one process, or declare it of a resolved type (std_logic, std_logic_vector)", line);
    }

    // A driver's owner as the user knows it: a process or concurrent statement (its own text), the outside stimulus, or a write outside any process.
    private static string Who(object owner) =>
        ReferenceEquals(owner, ExternalOwner) ? "the outside stimulus"
        : ReferenceEquals(owner, AnonymousOwner) ? "a write outside any process"
        : owner.ToString() ?? "a process";

    // True when another driver of the signal already drives an element of span.
    private static bool OverlapsAnother(SignalDrivers signal, Driver driver, (int Start, int Width) span)
    {
        foreach (var d in signal.Drivers)
        {
            if (ReferenceEquals(d, driver)) continue;
            if (d.Covers is not { } c) return true;
            for (int i = span.Start; i < span.Start + span.Width && i < c.Length; i++)
                if (c[i]) return true;
        }
        return false;
    }

    private static Driver DriverOf(SignalDrivers signal, object owner, (int Start, int Width)? span, bool wholeDriver, int line)
    {
        Driver? driver = null;
        foreach (var d in signal.Drivers)
            if (ReferenceEquals(d.Owner, owner)) { driver = d; break; }
        // Drivers are per scalar subelement (LRM 14.7.2): processes may drive disjoint elements of an
        // unresolved signal (`y(i)` in each copy of a for-generate, G130); two drivers of one element are the error.
        bool resolved = signal.Resolved;
        if (driver is null)
        {
            bool partial = span is not null && !wholeDriver;
            if (!resolved && signal.Drivers.Count > 0 && (!partial || signal.Drivers.Exists(d => d.Covers is null)))
                throw SeveralSources(signal, line, owner);
            driver = new Driver { Owner = owner, Value = signal.Initial };
            if (partial) driver.Covers = new bool[signal.Current.ToString().Length];
            signal.Drivers.Add(driver);
        }
        if (driver.Covers is { } covers)
        {
            if (span is { } s && !wholeDriver)
            {
                if (!resolved && signal.Drivers.Count > 1 && OverlapsAnother(signal, driver, s)) throw SeveralSources(signal, line, owner);
                for (int i = s.Start; i < s.Start + s.Width && i < covers.Length; i++) covers[i] = true;
                if (Array.TrueForAll(covers, c => c)) driver.Covers = null;   // every element: the fast path
            }
            else
            {
                if (!resolved && signal.Drivers.Count > 1) throw SeveralSources(signal, line, owner);
                driver.Covers = null;
            }
        }
        return driver;
    }

    /// <summary>
    /// Deletes the transactions <paramref name="t"/> preempts on its driver:
    /// those at or after its time (on the same or a smaller part), and with
    /// inertial delay the ones inside the rejection window
    /// [<c>t − reject</c>, <c>t</c>) unless a run of them with <paramref name="t"/>'s
    /// value immediately precedes it.
    /// </summary>
    private void Preempt(Driver driver, Transaction t, DelayMechanism mechanism, long rejectFs)
    {
        var w = driver.Waveform;
        if (w.Count == 0) return;
        for (int i = w.Count - 1; i >= 0; i--)
        {
            var o = w[i];
            if (Before(o, t) || !Within(o.Span, t.Span)) continue;
            if (o.Now) _pendingNow--;   // a due transaction replaced in the same delta
            w.RemoveAt(i);
        }
        if (mechanism != DelayMechanism.Inertial || t.Now) return;
        ulong windowStart = rejectFs <= 0 ? t.AtFs : t.AtFs - Math.Min(t.AtFs, (ulong)rejectFs);
        bool keep = true;
        for (int i = w.Count - 1; i >= 0; i--)
        {
            var o = w[i];
            if (o.Now || o.AtFs < windowStart || !Within(o.Span, t.Span)) continue;
            if (keep && o.Value == t.Value) continue;
            keep = false;
            w.RemoveAt(i);
        }
    }

    /// <summary>True when <paramref name="o"/> happens strictly before <paramref name="t"/>.</summary>
    private static bool Before(Transaction o, Transaction t) =>
        !t.Now && (o.Now || o.AtFs < t.AtFs);

    /// <summary>True when part <paramref name="inner"/> lies inside part <paramref name="outer"/> (null = whole).</summary>
    private static bool Within((int Start, int Width)? inner, (int Start, int Width)? outer) =>
        outer is not { } o || inner is { } i && i.Start >= o.Start && i.Start + i.Width <= o.Start + o.Width;

    /// <summary>Inserts <paramref name="t"/> keeping time order (due-now first; equal times in statement order).</summary>
    private static void Insert(Driver driver, Transaction t)
    {
        var w = driver.Waveform;
        int at = w.Count;
        while (at > 0 && Before(t, w[at - 1])) at--;
        w.Insert(at, t);
    }

    private void Activate(SignalDrivers signal)
    {
        if (_activeSet.Add(signal)) _active.Add(signal);
    }

    /// <summary>Applies all pending updates for the current delta cycle.</summary>
    /// <returns>Set of signals that actually changed value.</returns>
    public HashSet<Variable> ApplyCurrentUpdates() => new(ApplyCurrentUpdatesWithLines().Keys);

    /// <summary>
    /// Commits the delta: the signals whose value changed, each with the 1-based
    /// source line of the last transaction that drove it (0 when unknown).
    /// </summary>
    public Dictionary<Variable, int> ApplyCurrentUpdatesWithLines() => ApplyCurrentUpdatesWithLinesAndOldValues().ChangedLines;

    /// <summary>
    /// Commits the delta: every driver applies its due transactions in statement
    /// order, then each active signal takes the resolution of its drivers. Returns
    /// the signals whose value changed (with the line of the last transaction)
    /// and their value before the delta (<c>'last_value</c>, <c>'event</c>). A
    /// signal assigned and restored within one delta does not change.
    /// </summary>
    public (Dictionary<Variable, int> ChangedLines, Dictionary<Variable, IrValue> OldValues)
        ApplyCurrentUpdatesWithLinesAndOldValues()
    {
        var changed = _changedScratch;
        var oldValues = _oldValuesScratch;
        changed.Clear();
        oldValues.Clear();
        lock (_lock)
        {
            foreach (var signal in _active)
            {
                int line = 0;
                foreach (var driver in signal.Drivers)
                {
                    var w = driver.Waveform;
                    int n = 0;
                    while (n < w.Count && w[n].Now)
                    {
                        var t = w[n++];
                        Drive(signal, driver, t.Span, t.Value);
                        if (t.Line > 0) line = t.Line;
                    }
                    if (n > 0) w.RemoveRange(0, n);
                }
                var before = signal.Current;
                var after = Resolved(signal);
                if (before != after && before != Write(signal, after))
                {
                    changed[signal.Signal] = line;
                    oldValues[signal.Signal] = before;
                }
            }
            _active.Clear();
            _activeSet.Clear();
            _pendingNow = 0;
        }
        return (changed, oldValues);
    }

    private IrLogicSystem Logic(SignalDrivers signal) => _logic ?? throw new InvalidOperationException(
        $"internal: the drivers of {signal.Signal.Name} were resolved before the run attached its logic system (DeltaCycleEngine.Initialize attaches it)");

    /// <summary>
    /// The effective value of <paramref name="signal"/>: its only driver's value
    /// when that driver covers it whole, else per position the resolution of the
    /// drivers covering it (positions no driver covers keep their value).
    /// </summary>
    private IrValue Resolved(SignalDrivers signal)
    {
        var drivers = signal.Drivers;
        if (drivers.Count == 1 && drivers[0].Covers is null) return drivers[0].Value;
        string current = signal.Current.ToString();
        var result = current.ToCharArray();
        var driven = new bool[result.Length];
        foreach (var d in drivers)
        {
            string value = d.Value.ToString();
            int n = Math.Min(value.Length, result.Length);
            for (int i = 0; i < n; i++)
            {
                if (d.Covers is { } c && (i >= c.Length || !c[i])) continue;
                result[i] = driven[i] ? Logic(signal).Resolve(result[i], value[i]) : value[i];
                driven[i] = true;
            }
        }
        return signal.Pack(new string(result));
    }

    /// <summary>
    /// Enters the instant <paramref name="nowFs"/>: the transactions due at or before
    /// it mature and are committed by the next <see cref="ApplyCurrentUpdatesWithLinesAndOldValues"/>
    /// — before any process resumes at this time, so a process woken now reads them.
    /// </summary>
    public void AdvanceTime(ulong nowFs)
    {
        lock (_lock)
        {
            _nowFs = nowFs;
            while (_future.TryTakeDue(nowFs, out var due))
            {
                foreach (var signal in due)
                {
                    bool any = false;
                    foreach (var driver in signal.Drivers)
                        foreach (var t in driver.Waveform)
                            if (!t.Now && t.AtFs <= nowFs) { t.Now = true; _pendingNow++; any = true; }
                    if (any) Activate(signal);
                }
            }
        }
    }

    /// <summary>True when transactions are due in the next delta.</summary>
    public bool HasPendingUpdates
    {
        get { lock (_lock) return _pendingNow > 0; }
    }

    /// <summary>True when transactions are pending at a future time.</summary>
    public bool HasFutureUpdates
    {
        get { lock (_lock) return _future.Count > 0; }
    }

    /// <summary>Number of transactions due in the next delta.</summary>
    public int PendingCount
    {
        get { lock (_lock) return _pendingNow; }
    }

    /// <summary>The next instant (fs) at which a transaction is scheduled, or null.</summary>
    public ulong? NextScheduledFs
    {
        get { lock (_lock) return _future.Earliest; }
    }
}
