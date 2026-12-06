using Interpreter.Ir;
using Interpreter.Models;
using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Services;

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
        if (!IsRecording) return;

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
            sb.AppendLine($"Signals: {_history.Count}, Total Samples: {TotalSamples}");
            sb.AppendLine();

            foreach (var kvp in _history.OrderBy(k => k.Key.Name))
            {
                sb.AppendLine($"Signal: {kvp.Key.Name} ({kvp.Key.Type})");
                foreach (var entry in kvp.Value)
                {
                    sb.AppendLine($"  t={entry.Time}: {entry.Value}");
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
            var signals = _history.Keys.OrderBy(k => k.Name).ToList();
            sb.Append("TimeFs,Delta");
            foreach (var signal in signals)
            {
                sb.Append($",{signal.Name}");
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
    /// Exports history to VCD (Value Change Dump) format for GTKWave visualization.
    /// </summary>
    /// <param name="moduleName">The name of the module/entity.</param>
    /// <returns>VCD formatted string.</returns>
    public string ExportToVcd(string moduleName)
    {
        lock (_lock)
        {
            // One sample per real instant: the value settled after its last delta, like GHDL's dump.
            var allTimes = _history.Values
                .SelectMany(h => h.Select(e => SimTime.Settled(e.Time.Fs)))
                .Distinct()
                .Order()
                .ToList();
            // 1ps when every instant lands on a whole picosecond, else 1fs (G103).
            bool wholePs = allTimes.All(t => t.Fs % PhysicalTime.FsPerPs == 0);
            var (unit, fsPerUnit) = wholePs ? ("1ps", (ulong)PhysicalTime.FsPerPs) : ("1fs", 1UL);

            var sb = new System.Text.StringBuilder();

            // VCD Header
            sb.AppendLine("$date");
            sb.AppendLine($"   {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine("$end");
            sb.AppendLine("$version");
            sb.AppendLine("   VHDL Interpreter v0.17.0");
            sb.AppendLine("$end");
            sb.AppendLine("$timescale");
            sb.AppendLine($"   {unit}");
            sb.AppendLine("$end");

            // Variable definitions. Constants (`constant X : integer := ...;`)
            // never change over sim-time so VCD viewers shouldn't carry them
            // as $var entries — they'd render as flat straight lines and
            // clutter the pane. Audit F-G-03 (2026-07-09).
            var signals = _history.Keys
                .Where(k => k.Kind != IrObjectKind.Constant)
                .OrderBy(k => k.Name)
                .ToList();
            sb.AppendLine($"$scope module {moduleName} $end");

            // One column per dumped value: a signal, or each field of a record
            // signal (inside a `$scope` named after it).
            var columns = new List<VcdColumn>();
            foreach (var signal in signals)
                AppendColumns(sb, columns, signal, _history[signal] is { Count: > 0 } h ? h[^1].Value : null); // none: the run ended at 0 fs (G123)

            sb.AppendLine("$upscope $end");
            sb.AppendLine("$enddefinitions $end");

            if (allTimes.Count == 0)
            {
                return sb.ToString();
            }

            // A record's columns are consecutive: read each signal's history once per instant.
            IrSignal? lastSignal = null;
            SimTime? lastTime = null;
            IrValue? lastRaw = null;
            IrValue? ValueOnce(IrSignal signal, SimTime time)
            {
                if (!ReferenceEquals(signal, lastSignal) || time != lastTime)
                    (lastSignal, lastTime, lastRaw) = (signal, time, GetValueAtTime(signal, time));
                return lastRaw;
            }

            // Initial values ($dumpvars)
            sb.AppendLine("$dumpvars");
            var lastValues = new object?[columns.Count];
            for (int c = 0; c < columns.Count; c++)
            {
                var column = columns[c];
                lastValues[c] = column.Project(ValueOnce(column.Signal, allTimes[0]));
                sb.AppendLine($"{column.Format(lastValues[c])}{column.Id}");
            }
            sb.AppendLine("$end");

            // Value changes at each timestamp
            foreach (var time in allTimes)
            {
                bool hasChanges = false;
                var changes = new System.Text.StringBuilder();

                for (int c = 0; c < columns.Count; c++)
                {
                    var column = columns[c];
                    var currentValue = column.Project(ValueOnce(column.Signal, time));
                    var lastValue = lastValues[c];

                    // Only output if value changed
                    if (!Equals(currentValue, lastValue))
                    {
                        if (!hasChanges)
                        {
                            ulong vcdTime = time.Fs / fsPerUnit;
                            sb.AppendLine($"#{vcdTime}");
                            hasChanges = true;
                        }

                        changes.AppendLine($"{column.Format(currentValue)}{column.Id}");
                        lastValues[c] = currentValue;
                    }
                }

                if (hasChanges)
                {
                    sb.Append(changes);
                }
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// One dumped value: which signal it reads, how its part of the signal's
    /// value is taken (<see cref="Project"/>) and written (<see cref="Format"/>).
    /// </summary>
    /// <remarks>
    /// <see cref="Project"/> takes the signal's packed value (null: none recorded) and gives what the column
    /// compares and writes: the value itself for a whole signal (v3.2.6 R3: read by its kind), the text of
    /// its bits for a field of a record.
    /// </remarks>
    private sealed record VcdColumn(IrSignal Signal, string Id, Func<IrValue?, object?> Project, Func<object?, string> Format);

    private static object? Whole(IrValue? value) => value;

    /// <summary>The text of a value (empty for none): what a field of a record and an enumeration are read from.</summary>
    private static string TextOf(IrValue? value) => value?.ToString() ?? string.Empty;

    /// <summary>
    /// Declares the column(s) of <paramref name="signal"/>: a record becomes a
    /// <c>$scope</c> with one column per field (nested records as nested
    /// scopes), integers are <c>integer 32</c> like GHDL, enumerations the
    /// literal index, anything else keeps its width.
    /// </summary>
    private static void AppendColumns(System.Text.StringBuilder sb, List<VcdColumn> columns, IrSignal signal, IrValue? lastValue)
    {
        if (signal.Layout is { } layout)
        {
            var open = new List<string>();
            sb.AppendLine($"$scope module {signal.Name} $end");
            foreach (var (path, offset, field) in layout.Leaves())
            {
                var scopes = path.Split('.')[..^1];
                int keep = 0;
                while (keep < open.Count && keep < scopes.Length && open[keep] == scopes[keep]) keep++;
                for (int c = open.Count; c > keep; c--) sb.AppendLine("$upscope $end");
                open.RemoveRange(keep, open.Count - keep);
                for (int c = keep; c < scopes.Length; c++)
                {
                    sb.AppendLine($"$scope module {scopes[c]} $end");
                    open.Add(scopes[c]);
                }
                var f = field;
                int at = offset;
                object? Bits(IrValue? v) => FieldCodec.Slice(v?.ToString(), at, f.Width);
                if (f.Kind == FieldKind.Integer)
                    AddColumn(sb, columns, signal, "integer", 32, f.Name, Bits,
                        v => IntegerVcdValue(FieldCodec.IntegerOf(v is string bits ? FieldCodec.DecodeValue(f, bits) : null)));
                else
                    AddColumn(sb, columns, signal, f.Width == 1 ? "wire" : "reg", f.Width, f.Name, Bits,
                        v => FormatVcdValue((string?)v, f.Width));
            }
            for (int c = open.Count; c >= 0; c--) sb.AppendLine("$upscope $end");
            return;
        }
        if (signal.Type == IrTypeKind.Real)
        {
            AddColumn(sb, columns, signal, "real", 64, signal.Name, Whole, v => $"r{RealVcdText(RealOf((IrValue?)v))} ");
            return;
        }
        if (signal.Type == IrTypeKind.Integer)
        {
            AddColumn(sb, columns, signal, "integer", 32, signal.Name, Whole, v => IntegerVcdValue(IntegerOf((IrValue?)v)));
            return;
        }
        if (signal.EnumLiterals is { } literals)
        {
            // Enumeration: the literal's index in binary (GHDL does not dump enums).
            int bits = Math.Max(signal.Width, 1);
            AddColumn(sb, columns, signal, bits == 1 ? "wire" : "reg", bits, signal.Name, Whole,
                v => FormatVcdValue(FieldCodec.IntegerBits(FieldCodec.EnumIndex(literals, TextOf((IrValue?)v)), bits), bits));
            return;
        }
        int width = GetSignalWidth(signal, TextOf(lastValue));
        AddColumn(sb, columns, signal, width == 1 ? "wire" : "reg", width, signal.Name, Whole, v => FormatVcdValue((IrValue?)v, width));
    }

    private static void AddColumn(System.Text.StringBuilder sb, List<VcdColumn> columns, IrSignal signal,
        string kind, int width, string name, Func<IrValue?, object?> project, Func<object?, string> format)
    {
        string id = GenerateVcdId(columns.Count);
        sb.AppendLine($"$var {kind} {width} {id} {name} $end");
        columns.Add(new VcdColumn(signal, id, project, format));
    }

    /// <summary>The integer an integer column dumps: the value's own (a time's fs, a boolean's 0/1, a real rounded), else its text read as one (0 when none).</summary>
    private static long IntegerOf(IrValue? value) => value switch
    {
        null or { Kind: IrValueKind.None } => 0,
        { Kind: IrValueKind.Integer, IsBig: false } or { Kind: IrValueKind.Time } => value.Value.Int64,
        { Kind: IrValueKind.Boolean } => value.Value.Bool ? 1 : 0,
        { Kind: IrValueKind.Real } => Convert.ToInt64(value.Value.Double, System.Globalization.CultureInfo.InvariantCulture),
        _ => FieldCodec.IntegerOf(value.Value.ToString()),
    };

    /// <summary>The real a real column dumps: the value's own, else its text read as one (0.0 when none or not a number).</summary>
    private static double RealOf(IrValue? value) => value switch
    {
        null or { Kind: IrValueKind.None } => 0.0,
        { Kind: IrValueKind.Real } => value.Value.Double,
        _ => double.TryParse(value.Value.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 0.0,
    };

    /// <summary>An integer value as GHDL dumps it: shortest binary, 32-bit two's complement when negative.</summary>
    private static string IntegerVcdValue(long n)
    {
        string bits = n < 0 ? FieldCodec.IntegerBits(n, 32) : Convert.ToString(n, 2);
        return $"b{bits} ";
    }

    /// <summary>
    /// A real as GHDL dumps it (v3.2.5 E): the shortest digits that read back to the same double, in
    /// scientific form <c>d.ddd</c> with the exponent written only when it is not 0
    /// (<c>2.75</c>, <c>1.23456789e5</c>, <c>1.0e-1</c>, <c>-1.7976931348623157e308</c>, <c>0.0</c>).
    /// </summary>
    internal static string RealVcdText(double d)
    {
        if (d == 0) return "0.0";
        string r = Math.Abs(d).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        int exponent = 0, e = r.IndexOfAny(['E', 'e']);
        if (e >= 0) { exponent = int.Parse(r[(e + 1)..], System.Globalization.CultureInfo.InvariantCulture); r = r[..e]; }
        int dot = r.IndexOf('.');
        string whole = dot < 0 ? r : r[..dot], all = whole + (dot < 0 ? string.Empty : r[(dot + 1)..]);
        int lead = all.Length - all.TrimStart('0').Length;
        string digits = all.Trim('0');
        int exp10 = exponent + whole.Length - 1 - lead;
        string mantissa = digits[0] + "." + (digits.Length > 1 ? digits[1..] : "0");
        return (d < 0 ? "-" : string.Empty) + mantissa + (exp10 != 0 ? "e" + exp10.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
    }

    /// <summary>
    /// Generates a VCD identifier from an index.
    /// VCD uses printable ASCII characters (33-126) as identifiers.
    /// </summary>
    private static string GenerateVcdId(int index)
    {
        // Use characters ! through ~ (ASCII 33-126)
        const int baseChar = 33;
        const int range = 94; // 126 - 33 + 1

        if (index < range)
        {
            return ((char)(baseChar + index)).ToString();
        }

        // For larger indices, use multiple characters
        var result = new System.Text.StringBuilder();
        while (index >= 0)
        {
            result.Insert(0, (char)(baseChar + (index % range)));
            index = index / range - 1;
            if (index < 0) break;
        }
        return result.ToString();
    }

    /// <summary>The width of a signal in bits: the declared one, else the length of its (bit-string) value.</summary>
    private static int GetSignalWidth(IrSignal signal, string valueStr)
    {
        if (signal.Width > 0)
            return signal.Width;

        // Infer from value
        if (string.IsNullOrEmpty(valueStr))
            return 1;

        // Check if it's a binary string
        if (valueStr.All(c => c == '0' || c == '1' || c == 'X' || c == 'Z' || c == 'U'))
            return valueStr.Length;

        return 1;
    }

    /// <summary>Formats a value for VCD output.</summary>
    private static string FormatVcdValue(IrValue? value, int width) => value switch
    {
        null or { Kind: IrValueKind.None } => FormatVcdValue((string?)null, width),
        { Kind: IrValueKind.Boolean } => value.Value.Bool ? "1" : "0",
        _ => FormatVcdValue(value.Value.ToString(), width),
    };

    /// <summary>A logic column's text (null: no value) as VCD bits.</summary>
    private static string FormatVcdValue(string? valueStr, int width)
    {
        if (valueStr == null)
            return width == 1 ? "x" : $"b{new string('x', width)} ";

        // The nine std_logic values are written as they are (upper case, like GHDL);
        // anything else is unknown.
        static char Bit(char c) => StdLogic.IsValue(c) ? StdLogic.Norm(c) : 'X';
        if (width == 1)
            return valueStr.Length == 1 ? Bit(valueStr[0]).ToString()
                // A boolean is dumped as one bit, like GHDL (false → 0, true → 1).
                : bool.TryParse(valueStr, out bool flag) ? (flag ? "1" : "0")
                : "X";
        // VCD format: bVALUE IDENTIFIER (note the space before identifier)
        return string.Create(valueStr.Length + 2, valueStr, static (r, src) =>
        {
            r[0] = 'b';
            for (int i = 0; i < src.Length; i++) r[i + 1] = Bit(src[i]);
            r[^1] = ' ';
        });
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
