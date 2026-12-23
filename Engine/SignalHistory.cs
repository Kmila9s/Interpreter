using System.Globalization;
using Interpreter.Ir;
using Interpreter.Engine.Models;

namespace Interpreter.Engine;

/// <summary>
/// Records signal/variable values over simulation time for waveform analysis.
/// Stores a history of (time, value) pairs for each tracked signal.
/// </summary>
public class SignalHistory
{
    /// <summary>
    /// The raw signal history: per signal, its (moment, value) samples in time order,
    /// delta cycles included (<see cref="SimTime"/>).
    /// </summary>
    private readonly Dictionary<IrSignal, List<(SimTime Time, IrValue Value)>> _history = new();

    /// <summary>
    /// Phase B+ Deep AST (2026-05-19): parallel list of 1-based source
    /// lines for each transition in <see cref="_history"/>. Indexed
    /// identically: <c>_sourceLines[signal][i]</c> is the line of the
    /// operation that produced <c>_history[signal][i]</c>. Zero means
    /// unknown (synthetic / legacy paths). Kept separate from
    /// <see cref="_history"/> so the existing consumers
    /// (<see cref="GetSignalHistory"/>, <see cref="ReadSince"/>, …) keep
    /// their tuple shape and only the new <see cref="GetSignalHistoryDetailed"/>
    /// reaches in.
    /// </summary>
    private readonly Dictionary<IrSignal, List<int>> _sourceLines = new();

    /// <summary>
    /// Per-signal count of entries FIFO-evicted by the <see cref="MaxSamplesPerSignal"/>
    /// cap. The "absolute" index of the i-th retained entry is
    /// <c>_evicted[signal] + i</c>. <see cref="ReadSince"/> uses this so the
    /// live-waveform watermark stays valid after eviction. Empty / zero on short
    /// runs (nothing evicted).
    /// </summary>
    private readonly Dictionary<IrSignal, long> _evicted = new();

    /// <summary>
    /// Lock for thread safety.
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// Whether recording is enabled.
    /// </summary>
    public bool IsRecording { get; set; } = true;

    /// <summary>
    /// How the recorded design's language compares its identifiers (G45): the name filter of <see cref="ExportToVcd"/> and
    /// the enumeration literals use it. The engine sets it from the design it runs; a history filled by hand compares exactly.
    /// </summary>
    public IrNames Names { get; set; } = IrNames.CaseSensitive;

    /// <summary>
    /// Maximum (time, value) samples retained per signal while recording. Once a
    /// signal exceeds this, the oldest samples are FIFO-evicted in amortized-O(1)
    /// batches so a long / free-running simulation keeps BOUNDED memory — the
    /// root-cause fix for the long-running freeze + crash (unbounded history was
    /// the primary heap-growth source). Set to 0 or negative to opt into
    /// UNBOUNDED retention (full-fidelity VCD export over an entire run).
    ///
    /// Default 5000 ≫ what any teaching waveform needs to scrub; a short run
    /// never reaches it, so eviction never fires and every exported value and
    /// timestamp stays byte-identical to before this cap existed. Eviction
    /// advances <see cref="_evicted"/> so <see cref="ReadSince"/>'s watermark
    /// arithmetic stays correct.
    /// </summary>
    public int MaxSamplesPerSignal { get; set; } = 5000;

    /// <summary>
    /// Optional spill sink for the <see cref="MaxSamplesPerSignal"/> cap (long-run
    /// Phase 2, 2026-11-08). When set, every batch of samples about to be FIFO-evicted
    /// is handed to this callback FIRST — in time order, per signal, as
    /// (moment, value, sourceLine) — so a host can persist it (e.g. a per-run
    /// on-disk trace store) instead of losing it. Invoked on the recording thread
    /// while the history lock is held: the sink must be fast and non-blocking
    /// (enqueue and return) and must not call back into this instance. Null (the
    /// default) = eviction simply drops, exactly as before.
    /// </summary>
    public Action<IrSignal, IReadOnlyList<(SimTime Time, IrValue Value, int SourceLine)>>? OnEvicting { get; set; }

    /// <summary>
    /// Read-only view of the raw history dictionary. Returns the live
    /// dictionary as <see cref="IReadOnlyDictionary{TKey,TValue}"/> so
    /// callers can iterate without forcing a copy on every access — the
    /// previous version cloned the entire map (multi-MB on long sims) on
    /// every property read.
    /// </summary>
    public IReadOnlyDictionary<IrSignal, List<(SimTime Time, IrValue Value)>> RawHistory
    {
        get
        {
            lock (_lock)
            {
                return _history;
            }
        }
    }

    /// <summary>Registers <paramref name="signal"/> for tracking, with its initial <paramref name="value"/> at time 0.</summary>
    public void RegisterSignal(IrSignal signal, IrValue value)
    {
        if (signal.IsImplicit) return; // an implicit signal (S'delayed) is not the user's: not recorded, as GHDL does not dump it
        lock (_lock)
        {
            if (_history.ContainsKey(signal)) return;
            _history[signal] = [(default, value)];
            _sourceLines[signal] = [0]; // the initial value has no source line
        }
    }

    /// <summary>
    /// Records a value change for a signal at the specified time.
    /// </summary>
    /// <param name="signal">The signal that changed.</param>
    /// <param name="time">The moment of the change.</param>
    /// <param name="value">The new value.</param>
    public void RecordChange(IrSignal signal, SimTime time, IrValue value)
    {
        RecordChange(signal, time, value, sourceLine: 0);
    }

    /// <summary>
    /// Phase B+ Deep AST (2026-05-19): records a value change with the
    /// 1-based source line of the operation that produced it. <c>sourceLine
    /// = 0</c> means unknown; the back-compat overload above forwards 0.
    /// </summary>
    public void RecordChange(IrSignal signal, SimTime time, IrValue value, int sourceLine)
    {
        if (!IsRecording || signal.IsImplicit) return;

        lock (_lock)
        {
            if (!_history.ContainsKey(signal))
            {
                _history[signal] = [];
                _sourceLines[signal] = new List<int>();
            }

            _history[signal].Add((time, value));
            _sourceLines[signal].Add(sourceLine);

            // Long-run safety cap (2026-11-06): bound per-signal retention so a
            // free-running / very long sim cannot grow the heap without limit —
            // the primary driver of the long-running freeze + crash. Evict the
            // oldest in amortized-O(1) batches (RemoveRange of a chunk, not one
            // per add) and track the dropped count so ReadSince's watermark stays
            // valid. MaxSamplesPerSignal <= 0 means unbounded (opt-in full VCD).
            if (MaxSamplesPerSignal > 0)
            {
                var list = _history[signal];
                if (list.Count > MaxSamplesPerSignal)
                {
                    int remove = Math.Max(1, MaxSamplesPerSignal / 8);
                    if (remove > list.Count) remove = list.Count;
                    _sourceLines.TryGetValue(signal, out var sl);
                    var spill = OnEvicting;
                    if (spill != null)
                    {
                        // Hand the batch to the spill sink before it is dropped.
                        var batch = new (SimTime, IrValue, int)[remove];
                        for (int i = 0; i < remove; i++)
                            batch[i] = (list[i].Time, list[i].Value,
                                        sl != null && i < sl.Count ? sl[i] : 0);
                        spill(signal, batch);
                    }
                    list.RemoveRange(0, remove);
                    if (sl != null)
                    {
                        int slRemove = Math.Min(remove, sl.Count);
                        if (slRemove > 0) sl.RemoveRange(0, slRemove);
                    }
                    _evicted[signal] = (_evicted.TryGetValue(signal, out var ev) ? ev : 0L) + remove;
                }
            }
        }
    }

    /// <summary>
    /// Phase B+ Deep AST: returns (time, value, sourceLine) triples for the
    /// signal. Tuples share the same indexing as <see cref="GetSignalHistory"/>,
    /// extended with the source-line column. Returns an empty list when the
    /// signal isn't tracked.
    /// </summary>
    public List<(SimTime Time, IrValue Value, int SourceLine)> GetSignalHistoryDetailed(IrSignal signal)
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(signal, out var hist)) return new();
            _sourceLines.TryGetValue(signal, out var lines);
            var result = new List<(SimTime, IrValue, int)>(hist.Count);
            for (int i = 0; i < hist.Count; i++)
            {
                int line = (lines != null && i < lines.Count) ? lines[i] : 0;
                result.Add((hist[i].Time, hist[i].Value, line));
            }
            return result;
        }
    }

    /// <summary>The last value recorded for <paramref name="signal"/>, or null when it is not tracked or has no sample.</summary>
    public IrValue? LastValue(IrSignal signal)
    {
        lock (_lock)
        {
            return _history.TryGetValue(signal, out var h) && h.Count > 0 ? h[^1].Value : null;
        }
    }

    /// <summary>
    /// Removes every sample recorded at the instant <paramref name="fs"/> (each signal's last
    /// ones, any delta): the instant the simulation ended in, which GHDL never dumps (G123).
    /// Samples already handed to <see cref="OnEvicting"/> are not recalled.
    /// </summary>
    internal void DropInstant(ulong fs)
    {
        lock (_lock)
        {
            foreach (var (signal, h) in _history)
            {
                _sourceLines.TryGetValue(signal, out var lines);
                while (h.Count > 0 && h[^1].Time.Fs == fs)
                {
                    h.RemoveAt(h.Count - 1);
                    if (lines is { Count: > 0 } && lines.Count > h.Count) lines.RemoveAt(lines.Count - 1);
                }
            }
        }
    }

    /// <summary>
    /// Gets the history for a specific signal.
    /// </summary>
    /// <param name="signal">The signal to query.</param>
    /// <returns>List of (time, value) tuples, or empty list if not tracked.</returns>
    public List<(SimTime Time, IrValue Value)> GetSignalHistory(IrSignal signal)
    {
        lock (_lock)
        {
            return _history.TryGetValue(signal, out var history) ? [.. history] : [];
        }
    }

    /// <summary>
    /// Reads new entries appended to a signal's history since the caller's
    /// last watermark, under the internal lock — used by the live-waveform
    /// path so that progress refreshes never copy the whole history list.
    /// Returns the new high-water index (i.e. the current Count) so the
    /// caller can pass it back next time.
    /// </summary>
    public int ReadSince(IrSignal signal, int fromIndex, Action<SimTime, IrValue> onEntry)
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(signal, out var h)) return fromIndex;
            long baseOff = _evicted.TryGetValue(signal, out var ev) ? ev : 0L;
            // fromIndex is an ABSOLUTE entry index (count of entries the caller has
            // already consumed). Translate to a local index into the retained
            // window. A watermark that fell into the evicted region clamps to the
            // window start — those entries are gone from the bounded live view.
            long localStart = fromIndex - baseOff;
            if (localStart < 0) localStart = 0;
            if (localStart > h.Count) localStart = h.Count;
            for (int i = (int)localStart; i < h.Count; i++)
            {
                var e = h[i];
                onEntry(e.Time, e.Value);
            }
            return (int)(baseOff + h.Count);
        }
    }

    /// <summary>
    /// Gets the value of a signal at a specific time.
    /// Returns the most recent value at or before the specified time.
    /// </summary>
    /// <param name="signal">The signal to query.</param>
    /// <param name="time">The moment.</param>
    /// <returns>The value at that time, or null if not found.</returns>
    public IrValue? GetValueAtTime(IrSignal signal, SimTime time)
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(signal, out var history))
                return null;

            // The most recent value at or before the moment (the history is in time order).
            IrValue? result = null;
            foreach (var entry in history)
            {
                if (entry.Time > time) break;
                result = entry.Value;
            }
            return result;
        }
    }

    /// <summary>
    /// Gets all tracked signals.
    /// </summary>
    /// <returns>List of tracked signals.</returns>
    public List<IrSignal> GetTrackedSignals()
    {
        lock (_lock)
        {
            return _history.Keys.ToList();
        }
    }

    /// <summary>
    /// Gets the time range of recorded data.
    /// </summary>
    /// <returns>The first and last recorded moments, or (0, 0) if no data.</returns>
    public (SimTime MinTime, SimTime MaxTime) GetTimeRange()
    {
        lock (_lock)
        {
            // Each signal's samples are in time order: its first and last bound the range.
            SimTime? min = null, max = null;
            foreach (var h in _history.Values)
            {
                if (h.Count == 0) continue;
                if (min is not { } lo || h[0].Time < lo) min = h[0].Time;
                if (max is not { } hi || h[^1].Time > hi) max = h[^1].Time;
            }
            return min is { } first ? (first, max!.Value) : default;
        }
    }

    /// <summary>
    /// Gets the total number of recorded samples across all signals.
    /// </summary>
    public int TotalSamples
    {
        get
        {
            lock (_lock)
            {
                return _history.Values.Sum(h => h.Count);
            }
        }
    }

    /// <summary>
    /// Gets the number of tracked signals.
    /// </summary>
    public int SignalCount
    {
        get
        {
            lock (_lock)
            {
                return _history.Count;
            }
        }
    }

    /// <summary>
    /// Clears all recorded history.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _history.Clear();
            _sourceLines.Clear();
            _evicted.Clear();
        }
    }

    /// <summary>
    /// Exports the history to a simple text format for debugging.
    /// </summary>
    /// <returns>String representation of the history.</returns>
    public string ExportToText()
    {
        lock (_lock)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== Signal History ===");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Signals: {_history.Count}, Total Samples: {TotalSamples}");
            sb.AppendLine();

            foreach (var kvp in _history.OrderBy(k => k.Key.Name, StringComparer.Ordinal))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"Signal: {kvp.Key.Name} ({kvp.Key.Type})");
                foreach (var entry in kvp.Value)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"  t={entry.Time}: {entry.Value}");
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// Exports history to CSV format for external analysis.
    /// </summary>
    /// <returns>CSV string with the instant (fs) and delta in the first columns, signals in subsequent columns.</returns>
    public string ExportToCsv()
    {
        lock (_lock)
        {
            var sb = new System.Text.StringBuilder();

            // Get all unique moments
            var allTimes = _history.Values
                .SelectMany(h => h.Select(e => e.Time))
                .Distinct()
                .Order()
                .ToList();

            // Header
            var signals = _history.Keys.OrderBy(k => k.Name, StringComparer.Ordinal).ToList();
            sb.Append("TimeFs,Delta");
            foreach (var signal in signals)
            {
                sb.Append(CultureInfo.InvariantCulture, $",{signal.Name}");
            }
            sb.AppendLine();

            // Data rows
            foreach (var time in allTimes)
            {
                sb.Append(time.Fs).Append(',').Append(time.Delta);
                foreach (var signal in signals)
                {
                    var value = GetValueAtTime(signal, time);
                    sb.Append(',').Append(value?.ToString());
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// The scope tree of the recorded design (v3.3.2 C, <see cref="IrDesign.ScopeTree"/>): the scopes a VCD writes, also the
    /// empty ones, and the <c>inout</c> formals each holds. The engine sets it from the design it runs; a history filled by
    /// hand has none, and its signals go in the scopes their places name.
    /// </summary>
    public IrScopeNode? Scopes { get; set; }

    /// <summary>
    /// Exports the history as VCD, the way GHDL dumps the design (v3.3.2 C, <see cref="VcdWriter"/>): one scope per
    /// instance, generate copy and block inside <paramref name="moduleName"/>, objects in declaration order.
    /// </summary>
    /// <param name="moduleName">The name of the outermost scope (the design unit).</param>
    /// <param name="signalNames">
    /// Only these signals, by flat name (<c>a0__s</c>) or path (<c>a0.s</c>), compared by <see cref="Names"/> (a record's fields
    /// go with their signal), or null for all of them (M4 from the UI). The time unit and the instants are those of the whole
    /// run, so a signal kept has the same changes.
    /// </param>
    /// <returns>VCD formatted string.</returns>
    public string ExportToVcd(string moduleName, IReadOnlyCollection<string>? signalNames = null)
    {
        lock (_lock)
        {
            return VcdWriter.Write(_history, moduleName, signalNames, Names, Scopes);
        }
    }

    /// <summary>
    /// Saves the VCD output to a file.
    /// </summary>
    /// <param name="filePath">The path to save the VCD file.</param>
    /// <param name="moduleName">The name of the module/entity.</param>
    public void SaveToVcd(string filePath, string moduleName)
    {
        string vcdContent = ExportToVcd(moduleName);
        System.IO.File.WriteAllText(filePath, vcdContent);
    }
}
