using Interpreter.Ir;
using Interpreter.Models;
using Interpreter.Repositories;
using Interpreter.Services.Execution;
using Parser.Models;

namespace Interpreter.Services;

/// <summary>
/// Coordinates VHDL delta cycle simulation.
/// Manages the execution of concurrent statements with proper signal scheduling.
/// </summary>
/// <remarks>
/// <para>Delta cycle semantics:</para>
/// <list type="bullet">
/// <item>All signal assignments within a delta cycle are scheduled, not immediate</item>
/// <item>At the end of each delta cycle, all scheduled updates are applied simultaneously</item>
/// <item>If any signal changes, processes sensitive to those signals are re-executed</item>
/// <item>This continues until no more signals change (simulation stabilizes)</item>
/// <item>Only then does simulation time advance</item>
/// </list>
/// <para>
/// Every concurrent unit of the design (<see cref="IrProcess"/>) runs its IR statements
/// through the one <see cref="Executor"/> (v3.2.3), with its run-time state in a
/// <see cref="ProcessState"/>. A unit is either sensitivity-driven — a process with a
/// sensitivity list or the equivalent process of a concurrent statement, run in declaration
/// order on the deltas an event on its sensitivity wakes it (all of them at time 0) — or
/// wait-driven: a process that suspends on its own <c>wait</c> statements and resumes on a
/// timeout, a condition or the next delta.
/// </para>
/// </remarks>
public class DeltaCycleEngine : IDisposable
{
    /// <summary>
    /// Signal update scheduling.
    /// </summary>
    private readonly SignalScheduler _signalScheduler = new();

    /// <summary>
    /// Signal history for waveform recording.
    /// </summary>
    private readonly SignalHistory _signalHistory = new();

    /// <summary>The objects that hold the design's values (its ports and body objects are the run's signals).</summary>
    private SignalStore _store = null!;
    // The run's evaluation context (store, scheduler, rules): ambient while a synchronous segment runs (D4).
    private Ir.Values.EvalContext? _context;

    /// <summary>
    /// True for a strict run (rule 26): the run stops where GHDL stops (a width mismatch is GHDL's
    /// «bound check failure»); false runs permissively. Set before <see cref="Initialize"/>.
    /// </summary>
    public bool Strict { get; set; }

    // The run's context while the engine executes or writes (a segment without awaits; no-op before Initialize).
    private Ir.Values.EvalContext.Scope EnterRun() => _context?.Enter() ?? default;

    /// <summary>The signals written from outside the design at the current instant (<see cref="Deposit"/>) that changed.</summary>
    private readonly HashSet<IrSignal> _deposited = new();

    /// <summary>The sensitivity-driven units, in declaration order (the order they run in a delta).</summary>
    private readonly List<ProcessState> _sensitive = new();

    /// <summary>The sensitivity-driven units an event on each signal wakes.</summary>
    private readonly Dictionary<IrSignal, List<ProcessState>> _wakeBySignal = new();

    /// <summary>Every sensitivity-driven unit runs in the next delta (time 0: initial values propagate).</summary>
    private bool _runAll;

    /// <summary>
    /// F-G-13 MVP (2026-07-18): time-scheduled process wakes, keyed by the instant
    /// (fs). Populated at Initialize (time 0 for every process containing `wait`)
    /// and each time a WaitForStatement yields (now + its delay).
    /// </summary>
    private readonly SortedDictionary<ulong, List<ProcessState>> _pendingProcessWakes = new();

    /// <summary>
    /// Processes that suspended on a <c>wait for</c> of zero (or a negative run-time
    /// delay): they resume in the next delta cycle of this instant (LRM 10.2), so each
    /// waits for a commit after the one counted when it suspended (G116).
    /// </summary>
    private readonly List<(ProcessState Process, long Commit)> _deltaWakes = new();

    /// <summary>The commits made so far: what a <see cref="_deltaWakes"/> entry waits to pass.</summary>
    private long _commits;

    /// <summary>
    /// F-G-13b (Session 23, 2026-07-18): condition-blocked processes. When
    /// a <c>wait until &lt;cond&gt;</c> executes, the process is registered
    /// under each signal in the wait's <see cref="WaitForStatement.Sensitivity"/>
    /// set. After every delta-cycle signal-change burst, the engine walks
    /// the intersection of changed signals × this map's keys and
    /// re-evaluates each blocked process's stored condition; on true the
    /// process is dequeued and rescheduled for the current instant via
    /// <see cref="ScheduleProcessWake"/>.
    /// </summary>
    private readonly Dictionary<IrSignal, List<ProcessState>> _conditionBlocked = new();

    /// <summary>Tells <see cref="OnConditionEvaluated"/> the line of each <c>if</c>/<c>case</c> branch taken.</summary>
    private readonly Action<int> _conditionTaken;

    /// <summary>Creates an engine; <see cref="Initialize"/> gives it a design.</summary>
    public DeltaCycleEngine()
    {
        _conditionTaken = line => OnConditionEvaluated?.Invoke(line);
    }

    /// <summary>
    /// F-G-13 MVP: queue a wait-driven process for execution at the instant
    /// <paramref name="atFs"/>. Called from Initialize (time 0) and when a wait yields.
    /// </summary>
    private void ScheduleProcessWake(ProcessState process, ulong atFs)
    {
        if (!_pendingProcessWakes.TryGetValue(atFs, out var list))
        {
            list = new List<ProcessState>();
            _pendingProcessWakes[atFs] = list;
        }
        list.Add(process);
    }

    /// <summary>The earliest instant (fs) a wait-driven process is queued to wake, or null when none is (read by <see cref="NextEventFs"/>).</summary>
    private ulong? NextProcessWakeFs =>
        _pendingProcessWakes.Count > 0 ? _pendingProcessWakes.Keys.First() : (ulong?)null;

    /// <summary>
    /// The next instant (fs) the design itself has something at — a transaction of a driver or a timed
    /// process wake —, never before the instant after the current one; null when nothing is pending
    /// (v3.2.6 A: the one definition every driver of a run reads).
    /// </summary>
    public ulong? NextEventFs
    {
        get
        {
            ulong? next = _signalScheduler.NextScheduledFs;
            if (NextProcessWakeFs is { } wake && (next is null || wake < next)) next = wake;
            return next is { } n ? Math.Max(n, _nowFs + 1) : null;
        }
    }

    /// <summary>
    /// Runs every instant the design schedules before <paramref name="untilFs"/> (exclusive), each entered and
    /// run to quiescence, in order (v3.2.6 A): a driver that writes from outside the design only at its own
    /// instants (clock edges, frames, stimuli) calls this first, so no delay is rounded to its next instant.
    /// Stops when the design ends the run (<see cref="EndRequest"/>) or <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RunUntilAsync(ulong untilFs, CancellationToken ct = default)
    {
        while (EndRequest is null && !ct.IsCancellationRequested && NextEventFs is { } at && at < untilFs)
        {
            AdvanceTime(at);
            await RunTimeStepAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One instant of a driver that writes from outside the design (a clock edge, a frame, a stimulus):
    /// the design's own instants before <paramref name="atFs"/> first (<see cref="RunUntilAsync"/>), then — unless
    /// the design ended the run — the instant itself entered, <paramref name="writes"/> applied and run to quiescence.
    /// </summary>
    public async Task RunInstantAsync(ulong atFs, Action writes, CancellationToken ct = default)
    {
        await RunUntilAsync(atFs, ct).ConfigureAwait(false);
        if (EndRequest is not null) return;
        AdvanceTime(atFs);
        writes();
        await RunTimeStepAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// F-G-13b: <paramref name="process"/> blocks on <paramref name="wait"/>: it is registered
    /// under each signal of the wait's sensitivity set.
    /// </summary>
    private void RegisterConditionBlocked(ProcessState process, WaitForStatement wait)
    {
        process.ConditionWait = wait;
        if (wait.Parts.Count > 0) process.PartValues = process.Executor.PartValues(wait.Parts);
        // The signals themselves: a subprogram's signal formal forwards to its actual.
        process.ConditionKeys.Clear();
        foreach (var signal in wait.Sensitivity)
            if (_store.SignalOf(signal) is { } key) process.ConditionKeys.Add(key);
        foreach (var sig in process.ConditionKeys)
        {
            if (!_conditionBlocked.TryGetValue(sig, out var list))
                _conditionBlocked[sig] = list = [];
            list.Add(process);
        }
    }

    /// <summary>
    /// F-G-13b: drops <paramref name="process"/>'s condition-blocked entries — called on wake
    /// so a resumed process isn't re-woken by the same signal change on later deltas.
    /// </summary>
    private void UnregisterConditionBlocked(ProcessState process)
    {
        foreach (var sig in process.ConditionKeys)
        {
            if (_conditionBlocked.TryGetValue(sig, out var list))
            {
                list.Remove(process);
                if (list.Count == 0) _conditionBlocked.Remove(sig);
            }
        }
        process.ConditionWait = null;
    }

    /// <summary>
    /// The process resumes: whatever it still waits for is dropped — the condition
    /// of <c>wait until … for</c> when the timeout fired first, the pending timeout
    /// when the condition did (and the condition of a plain <c>wait on/until</c>).
    /// </summary>
    private void CancelPendingWait(ProcessState process)
    {
        if (process.ConditionWait != null) UnregisterConditionBlocked(process);
        if (process.TimeoutFs is { } timeout && timeout > _nowFs && _pendingProcessWakes.TryGetValue(timeout, out var timed))
        {
            timed.Remove(process);
            if (timed.Count == 0) _pendingProcessWakes.Remove(timeout);
        }
        _deltaWakes.RemoveAll(w => ReferenceEquals(w.Process, process));
        process.TimeoutFs = null;
    }

    /// <summary>
    /// F-G-13b: re-evaluate every condition-blocked process whose
    /// sensitivity set intersects <paramref name="changedSignals"/>. Any
    /// process whose condition now holds is dequeued from
    /// <see cref="_conditionBlocked"/> and rescheduled at the current instant
    /// via <see cref="ScheduleProcessWake"/>.
    /// </summary>
    private bool WakeConditionBlockedProcesses(IReadOnlyCollection<IrSignal> changedSignals)
    {
        if (_conditionBlocked.Count == 0 || changedSignals.Count == 0) return false;

        // In order of discovery (the wake order), each once.
        List<ProcessState>? toWake = null;
        HashSet<ProcessState>? seen = null;
        foreach (var sig in changedSignals)
        {
            if (!_conditionBlocked.TryGetValue(sig, out var list)) continue;
            foreach (var process in list)
            {
                if (process.IsTerminated || seen?.Contains(process) == true) continue;
                // `wait on v(0)` (C5/C6): an event on v resumes it only when v(0) changed.
                if (!SensitivityEvent(process, changedSignals))
                {
                    if (EndedBy(process.Executor)) return false;
                    continue;
                }
                if (!process.Executor.ConditionHolds(process.ConditionWait!))
                {
                    if (EndedBy(process.Executor)) return false; // a function in the condition ended the run
                    continue;
                }
                (seen ??= []).Add(process);
                (toWake ??= []).Add(process);
            }
        }
        if (toWake == null) return false;
        foreach (var p in toWake)
        {
            CancelPendingWait(p);
            ScheduleProcessWake(p, _nowFs);
        }
        return true;
    }

    /// <summary>
    /// True when <paramref name="changedSignals"/> is an event on the sensitivity of the wait
    /// <paramref name="process"/> is blocked on: always, unless it names parts of signals — then a
    /// signal it names whole changed, or one of the parts did.
    /// </summary>
    private bool SensitivityEvent(ProcessState process, IReadOnlyCollection<IrSignal> changedSignals)
    {
        var wait = process.ConditionWait!;
        if (wait.Parts.Count == 0) return true;
        bool whole = wait.WholeSignals.Any(s => _store.SignalOf(s) is { } key && changedSignals.Contains(key));
        // The parts are read even when a whole signal changed, so their values stay current.
        return process.Executor.PartsChanged(wait.Parts, process.PartValues) | whole;
    }

    /// <summary>
    /// F-G-08 pass 3 diag (2026-07-16): when true, hitting
    /// <see cref="MAX_DELTA_CYCLES"/> in a time step breaks the delta loop
    /// instead of throwing — so a run past the first cap can be observed
    /// end-to-end for stats. Opt-in via <c>KMILA_SIM_TRUNCATE_DELTA_CAP=1</c>.
    /// Diagnostic only: real combinational loops would silently truncate,
    /// producing outputs that may diverge from a stable simulation.
    /// </summary>
    private bool _truncateOnDeltaCap = false;

    /// <summary>F-G-08 pass 3 diag: total <see cref="RunTimeStepAsync"/> calls (== instants driven).</summary>
    public long TotalTimeSteps { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: cumulative delta cycles across all instants.</summary>
    public long TotalDeltaCycles { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: instants that hit <see cref="MAX_DELTA_CYCLES"/> (truncated or threw).</summary>
    public long CapHitTicks { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: high-water mark of deltas observed in a single instant.</summary>
    public int MaxDeltasInAnyTick { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: the instant (fs) of the first cap hit, plus one (0 = no cap hit yet).</summary>
    public ulong FirstCapHitFs { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: the design's concurrent units.</summary>
    public int InitialConcurrentTaskCount { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: the units that run on every delta.</summary>
    public int InitialAlwaysRunOpsCount { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: signals that wake a sensitivity-driven unit.</summary>
    public int InitialSignalToOpsKeys { get; private set; } = 0;
    /// <summary>F-G-08 pass 3 diag: elaboration-time signal count (the store's objects).</summary>
    public int InitialSignalCount { get; private set; } = 0;

    /// <summary>
    /// F-G-08 pass 3 diag: if &gt; 0, emit an stderr progress line every N
    /// deltas from inside <see cref="RunDeltaCycleAsync"/>. Set via
    /// <c>KMILA_SIM_PROGRESS_EVERY_N_DELTAS</c>. 0 = disabled.
    /// </summary>
    private int _progressEveryNDeltas = 0;
    private System.Diagnostics.Stopwatch _diagStopwatch = new();

    /// <summary>
    /// F-G-08 pass 3 diag (2026-07-16): one-line summary of the engine's
    /// perf-relevant counters. Consumed by the headless-simulate API to
    /// attach a diagnostic to every response.
    /// </summary>
    public string GetDiagnosticSummary()
    {
        double avgDeltas = TotalTimeSteps > 0 ? (double)TotalDeltaCycles / TotalTimeSteps : 0.0;
        return $"ticks={TotalTimeSteps} deltas={TotalDeltaCycles} " +
               $"avgDeltas/tick={avgDeltas:F1} maxDeltas/tick={MaxDeltasInAnyTick} " +
               $"capHitTicks={CapHitTicks} firstCapHit={FirstCapHitFs} " +
               $"initSignals={InitialSignalCount} initTasks={InitialConcurrentTaskCount} " +
               $"initAlwaysRunOps={InitialAlwaysRunOpsCount} initReverseIdxKeys={InitialSignalToOpsKeys} " +
               $"truncateMode={_truncateOnDeltaCap}";
    }

    /// <summary>The current instant, in femtoseconds.</summary>
    private ulong _nowFs = 0;

    /// <summary>
    /// Current delta cycle within the current instant.
    /// </summary>
    private int _currentDelta = 0;

    /// <summary>
    /// Maximum delta cycles before aborting (prevents infinite loops).
    /// </summary>
    private const int MAX_DELTA_CYCLES = 1000;

    /// <summary>
    /// Pause/resume control.
    /// </summary>
    private volatile bool _isRunning = true;

    /// <summary>
    /// Cancellation token source for stopping simulation.
    /// </summary>
    private CancellationTokenSource _cts = new();

    /// <summary>
    /// Cancellation token source for pause handling.
    /// </summary>
    private CancellationTokenSource _pauseCts = new();

    /// <summary>
    /// Whether the engine has been initialized.
    /// </summary>
    private bool _isInitialized = false;

    /// <summary>
    /// Phase B (2026-05-19): live-replay frame event. Fires once per delta
    /// cycle with the instant, delta number, and the set of signals whose value
    /// just settled. Subscribers should treat the collection as immutable and
    /// snapshot what they need immediately.
    /// </summary>
    public event Action<FrameEmittedArgs>? OnFrameEmitted;

    /// <summary>
    /// #5 (2026-05-27): fires when a non-sequential branch is taken at
    /// runtime — an <c>if</c>/<c>elsif</c>/<c>else</c> branch, or a
    /// <c>case</c> <c>when</c> arm that matched — carrying the 1-based source
    /// line of that condition/arm. Lets the live-replay layer pause on a
    /// breakpoint set on a condition line, which the signal-transition path
    /// (<see cref="OnFrameEmitted"/>) can't catch because no signal changes on
    /// the condition itself. Zero line means the parser didn't capture it.
    /// </summary>
    public event Action<int>? OnConditionEvaluated;

    /// <summary>
    /// True while the engine is in cooperative-paused state. Distinct from
    /// <see cref="IsRunning"/>'s legacy semantics — exposed so the UI can
    /// reflect pause state without re-deriving it from the timer.
    /// </summary>
    public bool IsPaused => !_isRunning;

    /// <summary>
    /// True while the simulation loop is alive (engine constructed + not yet
    /// stopped). Mainly useful for UI bindings that want to gray out the
    /// transport when no run is active.
    /// </summary>
    public bool IsRunning => _isRunning && !_cts.IsCancellationRequested;

    /// <summary>
    /// Gets the signal scheduler for external access.
    /// </summary>
    public SignalScheduler SignalScheduler => _signalScheduler;

    /// <summary>
    /// Gets the signal history for waveform analysis.
    /// </summary>
    public SignalHistory History => _signalHistory;

    /// <summary>The current instant, in femtoseconds.</summary>
    public ulong NowFs => _nowFs;

    /// <summary>
    /// Gets the current delta cycle.
    /// </summary>
    public int CurrentDelta => _currentDelta;

    /// <summary>The current value of <paramref name="signal"/>.</summary>
    public IrValue Read(IrSignal signal) => _store.Read(signal);

    /// <summary>
    /// Writes <paramref name="value"/> to <paramref name="signal"/> (or to its <paramref name="part"/>)
    /// from outside the design — a clock edge, a stimulus, a Visual Run input — at the current
    /// instant: an <c>inout</c> port through its external driver, anything else at once. The
    /// write is a sample of the history and, when it changes the value, an event: the
    /// attributes see it and the processes sensitive to it wake (v3.2.3: explicit, no
    /// per-instant scan of every signal).
    /// </summary>
    public void Deposit(IrSignal signal, IrValue value, IrPath? part = null)
    {
        using var run = EnterRun();
        var old = _store.Read(signal);
        _store.Write(signal, value, part, _signalScheduler);
        var at = new SimTime(_nowFs, 0);
        var now = _store.Read(signal);
        _signalHistory.RecordChange(signal, at, now);
        if (old == now) return;
        _deposited.Add(signal);
        SignalAttributeHandler.Instance.OnDeposit(signal, old, at);
    }

    /// <summary>A clock edge from outside the design: <paramref name="clock"/> goes to the other level.</summary>
    public void ToggleClock(IrSignal clock)
    {
        var level = Read(clock);
        bool high = level.Kind == IrValueKind.Logic ? level.LogicChar == '1' : level.ToString() == "1";
        Deposit(clock, IrValue.Logic(high ? '0' : '1'));
    }

    /// <summary>
    /// Initializes the engine with a new run of <paramref name="design"/>: its own store, started
    /// from the declared values under <paramref name="seed"/> (<see cref="RunSeed.Declared"/> when
    /// null), then its objects (ports and body signals) and its concurrent units, in declaration order.
    /// </summary>
    public void Initialize(IrDesign design, RunSeed? seed = null)
    {
        if (!design.HasBody)
            throw new InvalidOperationException(
                $"design '{design.Name}' has no architecture: nothing to simulate (add an architecture, or simulate a unit that has one)");
        _store = InitialValueSeeder.Seed(design, seed ?? RunSeed.Declared);
        _context = new Ir.Values.EvalContext(_store, Strict);
        using var run = EnterRun();   // the objects read their cells while the processes are set up
        SignalAttributeHandler.Instance.Attach(_store);

        // F-G-08 (2026-07-15): opt-out of history recording via env var to
        // dodge lock-per-signal-change overhead on large designs. Behavioural
        // verification via `report` doesn't need waveform history; VCD
        // consumers do. Default = record (backward compat).
        var disableHistory = Environment.GetEnvironmentVariable("KMILA_SIM_NO_HISTORY") == "1";
        _signalHistory.IsRecording = !disableHistory;

        // F-G-08 pass 3 diag (2026-07-16): opt-in truncate-on-cap mode for
        // measuring delta-cap behaviour past the first hit.
        _truncateOnDeltaCap = Environment.GetEnvironmentVariable("KMILA_SIM_TRUNCATE_DELTA_CAP") == "1";

        var progEnv = Environment.GetEnvironmentVariable("KMILA_SIM_PROGRESS_EVERY_N_DELTAS");
        if (int.TryParse(progEnv, out int n) && n > 0)
        {
            _progressEveryNDeltas = n;
            _diagStopwatch.Restart();
        }

        // Register all signals with the history recorder
        foreach (var signal in _store.Objects) _signalHistory.RegisterSignal(signal, _store.Read(signal));

        // A wait-driven process first runs at time 0; a sensitivity-driven unit runs on
        // the events of its sensitivity (all of them at time 0).
        foreach (var unit in design.Processes)
        {
            var state = new ProcessState(unit, _signalScheduler, _conditionTaken);
            if (state.WaitDriven)
            {
                ScheduleProcessWake(state, atFs: 0);
                continue;
            }
            if (unit is { Origin: IrProcessOrigin.Written, SensitivityKind: IrSensitivityKind.Explicit, Sensitivity.Count: 0 })
            {
                // GHDL warns at analysis and then loops for ever at time 0.
                throw new SimulationRuntimeException(
                    "a process without a sensitivity list or a wait statement never suspends (infinite loop at time 0)",
                    unit.SourceLine);
            }
            _sensitive.Add(state);
            foreach (var signal in unit.Sensitivity)
            {
                if (!_wakeBySignal.TryGetValue(signal, out var list))
                    _wakeBySignal[signal] = list = new List<ProcessState>();
                if (!list.Contains(state)) list.Add(state);
            }
        }

        // F-G-08 pass 3 diag: snapshot elaboration-time stats for the response log.
        InitialConcurrentTaskCount = design.Processes.Count;
        InitialAlwaysRunOpsCount   = _sensitive.Count(s => s.EveryDelta);
        InitialSignalToOpsKeys     = _wakeBySignal.Count;
        InitialSignalCount         = _store.Objects.Count;

        _isInitialized = true;
    }

    /// <summary>
    /// The end of the simulation requested by the design during the last time step
    /// (<c>std.env.stop</c>/<c>finish</c>, <c>severity failure</c>); null while it runs on.
    /// The runners stop at this instant when it is set.
    /// </summary>
    public SimulationEnd? EndRequest { get; private set; }

    /// <summary>
    /// The run of <paramref name="x"/> ended the simulation: records it as <see cref="EndRequest"/>
    /// (stamped with the current instant) and answers true. Every caller then returns at once —
    /// no further process runs and the current delta is not committed, as GHDL does.
    /// </summary>
    private bool EndedBy(Executor x)
    {
        if (x.Ended is not { } end) return false;
        EndRequest = end with { AtFs = _nowFs };
        // GHDL dumps an instant once all its delta cycles are done; the run ends before that,
        // so nothing of this instant is ever dumped (G123) — at 0 fs not even the initial
        // values. Its samples leave the history too.
        _signalHistory.DropInstant(_nowFs);
        return true;
    }

    /// <summary>
    /// Runs simulation for one time step (all delta cycles until stable). A request from the
    /// design to end the simulation stops the step there and sets <see cref="EndRequest"/>;
    /// after it, a time step does nothing.
    /// </summary>
    public async Task RunTimeStepAsync()
    {
        if (!_isInitialized)
        {
            throw new InvalidOperationException("DeltaCycleEngine must be initialized before running");
        }
        if (EndRequest is not null) return;

        await PauseGateAsync();
        if (!RunInstantStart()) return;

        // Run delta cycles until stable
        bool hasMoreWork;
        bool capHitThisTick = false;
        do
        {
            hasMoreWork = await RunDeltaCycleAsync();
            if (EndRequest is not null) return;
            _currentDelta++;

            // Safety check for infinite loops
            if (_currentDelta > MAX_DELTA_CYCLES)
            {
                capHitThisTick = true;
                if (_truncateOnDeltaCap)
                {
                    // F-G-08 pass 3 diag: silently break so subsequent instants still run.
                    break;
                }
                // v3.2.4 J: when, and which signals kept changing (where the loop is).
                var looping = _lastDeltaChanges.Take(8).Select(s => s.Name).ToList();
                throw new DeltaLimitExceededException(
                    $"Delta cycle limit ({MAX_DELTA_CYCLES}) exceeded at {PhysicalTime.Readable(_nowFs)}: " +
                    (looping.Count == 0 ? "no signal changed in the last delta (a process keeps waking)" :
                        $"{string.Join(", ", looping)}{(_lastDeltaChanges.Count > looping.Count ? $" and {_lastDeltaChanges.Count - looping.Count} more" : "")} still change every delta") +
                    ". Possible combinational loop in design: break it with a register or a delay (after).");
            }
        }
        while (hasMoreWork && !_cts.IsCancellationRequested);

        // F-G-08 pass 3 diag (2026-07-16): bump counters after the instant settles.
        TotalTimeSteps++;
        TotalDeltaCycles += _currentDelta;
        if (_currentDelta > MaxDeltasInAnyTick) MaxDeltasInAnyTick = _currentDelta;
        if (capHitThisTick)
        {
            CapHitTicks++;
            if (FirstCapHitFs == 0) FirstCapHitFs = _nowFs + 1;
        }

        // `'event` is instant-scoped: the instant boundary clears it, so the next
        // instant's events start from a clean slate.
        SignalAttributeHandler.Instance.ClearEventsAtInstantEnd();
    }

    /// <summary>
    /// The start of an instant, before its delta cycles: matured transactions and deposits, the
    /// wait-driven processes due now, and the units the external changes wake. False when the
    /// design ended the simulation. Runs with the run's context (no awaits inside).
    /// </summary>
    private bool RunInstantStart()
    {
        using var run = EnterRun();
        _currentDelta = 0;
        SignalAttributeHandler.Instance.EnterTime(_nowFs);

        // Transactions maturing at this time update their signals before any
        // process resumes (LRM §14.7.5.3): a process woken now reads them. The
        // changes count as this time's external events below, with the deposits.
        var changedSignals = new HashSet<IrSignal>(_deposited);
        _deposited.Clear();
        if (_nowFs > 0 && _signalScheduler.HasPendingUpdates)
        {
            changedSignals.UnionWith(CommitDelta());
            _currentDelta++;
        }

        // F-G-13 MVP (2026-07-18): run the wait-driven processes due now. Their
        // signal writes enter SignalScheduler and propagate through the delta
        // cycles below just like any other write.
        DrainReadyProcessWakes();
        if (EndRequest is not null) return false;

        if (_nowFs == 0 && _currentDelta == 0)
        {
            // Time 0: every sensitivity-driven unit runs once, so initial values propagate.
            _runAll = true;
        }
        else if (changedSignals.Count > 0)
        {
            // External (clock, stimulus) and matured changes wake the units sensitive to
            // them; a process blocked in `wait on`/`wait until` on an input also wakes.
            Wake(changedSignals);
            if (WakeConditionBlockedProcesses(changedSignals)) DrainReadyProcessWakes();
            if (EndRequest is not null) return false;
        }

        return true;
    }

    /// <summary>Marks the sensitivity-driven units an event on <paramref name="changedSignals"/> wakes.</summary>
    private void Wake(IReadOnlyCollection<IrSignal> changedSignals)
    {
        foreach (var signal in changedSignals)
            if (_wakeBySignal.TryGetValue(signal, out var units))
                foreach (var unit in units)
                    // `process (clk_in(2))` (C6): an event on clk_in wakes it only when clk_in(2) changed.
                    if (!unit.Unit.PartSignals.Contains(signal) || unit.Executor.PartsChanged(unit.Unit.SensitivityParts, unit.PartValues))
                        unit.Triggered = true;
    }

    /// <summary>
    /// Runs a single delta cycle.
    /// </summary>
    /// <returns>True if more delta cycles are needed.</returns>
    private async Task<bool> RunDeltaCycleAsync()
    {
        // F-G-08 pass 3 diag (2026-07-16): emit a live-progress line to stderr
        // every N deltas so a stuck first-instant sim is still observable.
        if (_progressEveryNDeltas > 0 &&
            (TotalDeltaCycles + _currentDelta) % _progressEveryNDeltas == 0)
        {
            Console.Error.WriteLine(
                $"[kmila-diag t={_diagStopwatch.ElapsedMilliseconds}ms] " +
                $"fs={_nowFs} delta={_currentDelta} " +
                $"cumDeltas={TotalDeltaCycles + _currentDelta} " +
                $"maxDeltas/tick={MaxDeltasInAnyTick} capHits={CapHitTicks}");
        }

        // Tier 4.1 close-out: clear per-delta `'event` counters at the top of
        // every delta so `HadEventThisDelta` reads reflect only this delta's
        // transitions. Instant-scoped `_activeFlags` are untouched — end-of-instant
        // clear stays in `ClearEventsAtInstantEnd`.
        SignalAttributeHandler.Instance.BeginDelta();

        // A pause (a breakpoint hit in the previous delta's frame, or the user) holds the
        // run here, between deltas: the instant's remaining deltas run after Resume.
        await PauseGateAsync();
        using var run = EnterRun();

        // The sensitivity-driven units an event woke (every one at time 0, and the
        // ones that read 'stable/now on every delta), in declaration order.
        bool runAll = _runAll;
        _runAll = false;
        foreach (var unit in _sensitive)
        {
            if (!runAll && !unit.Triggered && !unit.EveryDelta) continue;
            if (_cts.IsCancellationRequested)
                break;

            unit.Triggered = false;
            if (RunSensitive(unit)) return false;
        }

        // Commit the delta (drivers, resolution, history, attributes, events).
        var changedSignals = CommitDelta();
        _lastDeltaChanges = changedSignals;

        // Wake the units sensitive to what changed (they run in the next delta).
        if (changedSignals.Count > 0)
        {
            Wake(changedSignals);
        }

        // F-G-13b (Session 23, 2026-07-18): wake any wait-until process
        // whose sensitivity set intersects the changed signals AND whose
        // stored condition now evaluates true. Newly-woken processes are
        // queued at the current instant; drain them now so their signal writes
        // enter SignalScheduler and get applied on the NEXT delta cycle.
        WakeConditionBlockedProcesses(changedSignals);
        if (EndRequest is not null) return false;
        DrainReadyProcessWakes();
        if (EndRequest is not null) return false;

        // More deltas while anything changed, is due, is woken or waits for the next delta.
        return changedSignals.Count > 0
            || _signalScheduler.HasPendingUpdates
            || _deltaWakes.Count > 0
            || _sensitive.Exists(u => u.Triggered);
    }

    /// <summary>
    /// Commits the transactions due now: drivers apply them, signals take their
    /// resolved value, and the changes are recorded (history with source lines,
    /// signal attributes, frame event). Returns the signals that changed.
    /// </summary>
    // The signals the last delta changed (what a delta-limit error names).
    private IReadOnlyCollection<IrSignal> _lastDeltaChanges = [];

    private IReadOnlyCollection<IrSignal> CommitDelta()
    {
        // Apply all scheduled updates, each change with the 1-based source line of the
        // operation that drove it (0 = unknown), and the value it had before (Tier 4.1).
        var (changedWithLines, oldValuesThisDelta) =
            _signalScheduler.ApplyCurrentUpdatesWithLinesAndOldValues();
        _commits++;

        // The run's signals that changed: recorded in the history with the source line that
        // drove each (at (instant, delta)), and their values before for the attributes (Tier 4.1).
        var timeMoment = new SimTime(_nowFs, _currentDelta);
        var oldValues = new Dictionary<IrSignal, IrValue>(oldValuesThisDelta.Count);
        var lines = new Dictionary<IrSignal, int>(changedWithLines.Count);
        // Phase B: the new values, for the per-frame event a live replay subscribes to.
        var values = OnFrameEmitted != null ? new Dictionary<IrSignal, IrValue>(changedWithLines.Count) : null;
        foreach (var (cell, line) in changedWithLines)
        {
            if (_store.SignalOf(cell) is not { } signal) continue;
            var value = _store.Read(signal);
            _signalHistory.RecordChange(signal, timeMoment, value, line);
            lines[signal] = line;
            oldValues[signal] = oldValuesThisDelta.GetValueOrDefault(cell);
            if (values != null) values[signal] = value;
        }
        SignalAttributeHandler.Instance.OnDeltaCommit(oldValues, timeMoment);

        // The changed signals, the source line of each and their new values (a snapshot
        // the subscriber can safely retain: nothing here is reused).
        if (values != null)
            OnFrameEmitted?.Invoke(new FrameEmittedArgs(_nowFs, _currentDelta, [.. lines.Keys], lines, values));

        return lines.Keys;
    }

    /// <summary>
    /// Runs a sensitivity-driven unit's body to its end: a process with a sensitivity
    /// list cannot wait (LRM 11.3), so a <c>wait</c> it reaches — in a procedure it calls —
    /// is an error, as in GHDL. True when it ended the simulation.
    /// </summary>
    private bool RunSensitive(ProcessState unit)
    {
        using var owner = _signalScheduler.OwnedBy(unit);
        // The parts its list names, as they are now: their next change wakes it (C6).
        if (unit.Unit.SensitivityParts.Count > 0) unit.PartValues = unit.Executor.PartValues(unit.Unit.SensitivityParts);
        unit.Executor.Start(unit.Unit.Body);
        var outcome = unit.Executor.Run();
        if (outcome == RunOutcome.Suspended)
            throw new InvalidOperationException(
                $"internal: the process at line {unit.Unit.SourceLine} runs on its sensitivity but suspended at the wait at line {unit.Executor.SuspendedOn!.SourceLine}; " +
                "analysis (VhdlWaitRules, R1) rejects a process with a sensitivity list that reaches a wait, so this one was missed");
        return outcome == RunOutcome.Ended && EndedBy(unit.Executor);
    }

    /// <summary>
    /// Runs a wait-driven process from where it suspended (its body's start the first
    /// time) to its next <c>wait</c>. Reaching the end of the body starts it again when it
    /// suspended since it last started (a process is an endless loop), else it ends there.
    /// </summary>
    private void RunWaitDriven(ProcessState process)
    {
        using var owner = _signalScheduler.OwnedBy(process);
        if (process.Executor.IsIdle) process.Executor.Start(process.Unit.Body);
        while (true)
        {
            var outcome = process.Executor.Run();
            if (outcome == RunOutcome.Ended) { EndedBy(process.Executor); return; }
            if (outcome == RunOutcome.Suspended)
            {
                YieldOnWait(process, process.Executor.SuspendedOn!, process.Executor.SuspendedDelayFs);
                return;
            }
            if (!process.YieldedSinceStart)
            {
                process.IsTerminated = true;
                return;
            }
            process.YieldedSinceStart = false;
            process.Executor.Start(process.Unit.Body);
        }
    }

    /// <summary>
    /// F-G-13c: a process suspended on <paramref name="waitStmt"/>. Registers it
    /// condition-blocked, schedules a timed wake (the next delta for a zero delay),
    /// or marks it terminal, based on the wait's shape.
    /// </summary>
    private void YieldOnWait(ProcessState process, WaitForStatement waitStmt, long delayFs)
    {
        process.YieldedSinceStart = true;
        if (!waitStmt.IsCondition && !waitStmt.IsTimed)
        {
            process.IsTerminated = true;
            return;
        }
        // A condition and a timeout (`wait until c for T`) wait for whichever comes
        // first; the other is cancelled on wake (WakeConditionBlockedProcesses,
        // DrainReadyProcessWakes).
        if (waitStmt.IsCondition)
        {
            RegisterConditionBlocked(process, waitStmt);
        }
        if (waitStmt.IsTimed)
        {
            if (delayFs <= 0)
            {
                // Zero: the next delta cycle of this instant, not a later instant (G116).
                _deltaWakes.Add((process, _commits));
                process.TimeoutFs = _nowFs;
                return;
            }
            ScheduleProcessWake(process, _nowFs + (ulong)delayFs);
            process.TimeoutFs = _nowFs + (ulong)delayFs;
        }
    }

    /// <summary>
    /// F-G-13 MVP (2026-07-18): runs every wait-driven process scheduled to wake at or
    /// before <see cref="_nowFs"/>, and those resuming from a zero wait after a commit
    /// since they suspended (<see cref="_deltaWakes"/>). Called at the top of each time
    /// step and after each delta's commit, so the signal writes of the resumed processes
    /// propagate through the same delta-cycle loop as everything else.
    /// </summary>
    private void DrainReadyProcessWakes()
    {
        while (true)
        {
            ulong? readyFs = null;
            foreach (var kv in _pendingProcessWakes)
            {
                if (kv.Key <= _nowFs) readyFs = kv.Key;
                break; // SortedDictionary — no later key would qualify.
            }
            List<ProcessState> list;
            if (readyFs != null)
            {
                _pendingProcessWakes.Remove(readyFs.Value, out list!);
            }
            else
            {
                if (_deltaWakes.Count == 0) return;
                list = [.. _deltaWakes.Where(w => w.Commit < _commits).Select(w => w.Process)];
                if (list.Count == 0) return;
                _deltaWakes.RemoveAll(w => w.Commit < _commits);
            }
            foreach (var process in list)
            {
                if (process.IsTerminated) continue;
                CancelPendingWait(process);
                RunWaitDriven(process);
                if (EndRequest is not null) return; // the rest of the list stays dequeued, as before
            }
        }
    }

    /// <summary>
    /// The pause gate, at the start of every instant and every delta: while paused, waits
    /// for <see cref="Resume"/> (or <see cref="Stop"/>). Every kind of process runs after
    /// it, so a pause holds a design of wait-driven processes as well.
    /// </summary>
    private async Task PauseGateAsync()
    {
        // The token first: a Resume after this line cancels it, one before it set the flag.
        var resumed = _pauseCts.Token;
        if (_isRunning || _cts.IsCancellationRequested) return;
        try
        {
            await Task.Delay(Timeout.Infinite, resumed);
        }
        catch (TaskCanceledException)
        {
            // Expected when resuming
        }
    }

    /// <summary>
    /// Advances simulation time.
    /// </summary>
    /// <param name="nowFs">The new instant, in femtoseconds.</param>
    public void AdvanceTime(ulong nowFs)
    {
        _nowFs = nowFs;
        _signalScheduler.AdvanceTime(nowFs);
    }

    /// <summary>
    /// Stops the simulation.
    /// </summary>
    public void Stop()
    {
        _cts.Cancel();
        _pauseCts.Cancel();
    }

    /// <summary>
    /// Phase B (2026-05-19): cooperative pause. Blocks the engine at its next
    /// delta (or instant) until <see cref="Resume"/> is called — used by the
    /// Editor's live-replay tab so the user can scrub mid-run.
    /// </summary>
    public void Pause() => _isRunning = false;

    /// <summary>
    /// Phase B (2026-05-19): cooperative resume — cancels the inner pause
    /// gate so any <see cref="PauseGateAsync"/> in flight returns and
    /// the engine continues from the next process step.
    /// </summary>
    public void Resume()
    {
        _isRunning = true;
        _pauseCts.Cancel();
        _pauseCts = new CancellationTokenSource();
    }

    /// <summary>
    /// Phase B (2026-05-19): step-one-delta helper. Briefly resumes the
    /// engine, lets exactly one frame fire (subscribed via
    /// <see cref="OnFrameEmitted"/>), then re-pauses. Intended for use from
    /// a paused state — callers should already have invoked <see cref="Pause"/>.
    /// </summary>
    public void StepOneDelta()
    {
        if (!_isRunning)
        {
            // The on-frame-emitted callback below re-pauses after one delta.
            void OnceHandler(FrameEmittedArgs _)
            {
                OnFrameEmitted -= OnceHandler;
                _isRunning = false;
            }
            OnFrameEmitted += OnceHandler;
            Resume();
        }
    }

    /// <summary>
    /// Resets the engine for a new simulation.
    /// </summary>
    public void Reset()
    {
        Stop();

        _cts = new CancellationTokenSource();
        _pauseCts = new CancellationTokenSource();
        _nowFs = 0;
        _currentDelta = 0;
        _deltaWakes.Clear();
        _deposited.Clear();
        _commits = 0;
        EndRequest = null;
        _isRunning = true;

        _signalScheduler.Clear();
        _signalHistory.Clear();
        _sensitive.Clear();
        _wakeBySignal.Clear();
        _pendingProcessWakes.Clear();
        _conditionBlocked.Clear();
        SignalAttributeHandler.Instance.Reset();

        _isInitialized = false;
    }

    private bool _disposed;

    /// <summary>
    /// Disposes of resources. Safe to call more than once: a Visual Run keeps its
    /// engine readable after the run ends and disposes it again with the coordinator.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();

        _cts.Dispose();
        _pauseCts.Dispose();
    }
}

/// <summary>
/// Phase B (2026-05-19): payload carried by <see cref="DeltaCycleEngine.OnFrameEmitted"/>.
/// Snapshot of one delta cycle for live-replay consumers. The
/// <see cref="ChangedSignals"/> list is a defensive copy — safe to retain
/// across awaits even while the engine pushes more frames.
/// </summary>
public sealed class FrameEmittedArgs
{
    /// <summary>The instant this frame was emitted at, in femtoseconds.</summary>
    public ulong Fs { get; }
    /// <summary>Delta-cycle index within the instant.</summary>
    public int Delta { get; }
    /// <summary>Signals that changed during this delta cycle (defensive copy).</summary>
    public IReadOnlyList<IrSignal> ChangedSignals { get; }

    /// <summary>The value each of <see cref="ChangedSignals"/> took (snapshot).</summary>
    public IReadOnlyDictionary<IrSignal, IrValue> Values { get; }

    /// <summary>
    /// Phase B+ Deep AST (2026-05-19): per-signal 1-based source line of the
    /// operation that produced each change in this delta. Keys are the same
    /// references as <see cref="ChangedSignals"/>; values are 0 when the
    /// driving operation has no captured source line (synthetic ops, legacy
    /// construction paths). Subscribers can use this to highlight only the
    /// firing branch instead of every assignment statement.
    /// </summary>
    public IReadOnlyDictionary<IrSignal, int> SourceLines { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="FrameEmittedArgs"/> class.
    /// </summary>
    /// <param name="fs">The instant this frame was emitted at, in femtoseconds.</param>
    /// <param name="delta">Delta-cycle index within the instant.</param>
    /// <param name="changed">Signals that changed during this delta cycle.</param>
    /// <param name="sourceLines">Per-signal source lines.</param>
    /// <param name="values">The value each changed signal took.</param>
    public FrameEmittedArgs(ulong fs, int delta, IReadOnlyList<IrSignal> changed,
        IReadOnlyDictionary<IrSignal, int> sourceLines, IReadOnlyDictionary<IrSignal, IrValue> values)
    {
        Fs = fs;
        Delta = delta;
        ChangedSignals = changed;
        SourceLines = sourceLines;
        Values = values;
    }
}
