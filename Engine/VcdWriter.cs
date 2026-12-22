using System.Globalization;
using System.Text;
using Interpreter.Engine.Models;
using Interpreter.Ir;

namespace Interpreter.Engine;

/// <summary>
/// Writes a recorded history as VCD the way GHDL dumps a design (v3.3.2 C): one <c>$scope module</c> per instance, copy of a
/// generate and block (<see cref="IrSignal.Place"/>, <see cref="IrDesign.ScopeTree"/>, also an empty one); in each, its ports
/// in the entity's order, then its signals in declaration order, then its scopes. Every logic value (bit, boolean, std_logic
/// and their vectors) is a <c>reg</c>, a vector with its declared range in the name (<c>s[3:0]</c>, <c>v[0:7]</c>); an integer
/// is <c>integer 32</c>, a real <c>real 64</c> (<see cref="VcdFormat"/>). An <c>inout</c> formal is its actual: the actual's
/// identifier, or a column of its own for a part of it. What GHDL does not dump (enumerations, records, arrays of composites)
/// Kmila still dumps: an enumeration as its literal's index, a record as a scope of its fields.
/// </summary>
internal sealed class VcdWriter
{
    /// <summary>
    /// One dumped value: which signal it reads, which part of it (<see cref="Field"/>, the offset and width of its bits in the
    /// signal's text: a field of a record, a part of a vector), how it is written (<see cref="Format"/>) and declared.
    /// </summary>
    private sealed record Column(IrSignal Signal, string Id, (int Offset, int Width)? Field, Func<object?, string> Format, string Type, int Width);

    /// <summary>A scope of the dump: its objects (a signal, or an alias of one) and its scopes, in the order they are written.</summary>
    private sealed class Scope(string name, IEqualityComparer<string> comparer)
    {
        private readonly Dictionary<string, Scope> _byName = new(comparer);
        public string Name { get; } = name;
        public List<(int Order, string Leaf, IrSignal? Signal, IrAlias? Alias)> Items { get; } = [];
        public List<Scope> Children { get; } = [];

        public Scope Child(string name)
        {
            if (_byName.TryGetValue(name, out var child)) return child;
            child = new Scope(name, _byName.Comparer);
            _byName[name] = child;
            Children.Add(child);
            return child;
        }

        /// <summary>True when the scope or one inside it dumps something.</summary>
        public bool HasItems => Items.Count > 0 || Children.Any(c => c.HasItems);
    }

    private readonly IReadOnlyDictionary<IrSignal, List<(SimTime Time, IrValue Value)>> _history;
    private readonly IrNames _names;
    private readonly StringBuilder _sb = new();
    private readonly List<Column> _columns = [];
    /// <summary>The one column of a signal dumped whole (not a record): what an alias of it reuses.</summary>
    private readonly Dictionary<IrSignal, Column> _whole = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, IrSignal> _byName;
    private readonly Dictionary<IrSignal, int> _cursor = new(ReferenceEqualityComparer.Instance);

    private VcdWriter(IReadOnlyDictionary<IrSignal, List<(SimTime Time, IrValue Value)>> history, IrNames names)
    {
        _history = history;
        _names = names;
        _byName = new Dictionary<string, IrSignal>(names.Comparer);
        foreach (var signal in history.Keys) _byName.TryAdd(signal.Name, signal);
    }

    /// <summary>
    /// The VCD of <paramref name="history"/>: the module <paramref name="moduleName"/> and the scopes inside it
    /// (<paramref name="scopes"/>, else the scopes the signals' places name); with <paramref name="only"/>, just those signals
    /// (a flat name, <c>a0__s</c>, or a path, <c>a0.s</c>; compared by <paramref name="names"/>) and the scopes that hold them.
    /// The time unit and the instants are those of the whole run, so a signal kept has the same changes.
    /// </summary>
    public static string Write(IReadOnlyDictionary<IrSignal, List<(SimTime Time, IrValue Value)>> history, string moduleName,
        IReadOnlyCollection<string>? only, IrNames names, IrScopeNode? scopes)
    {
        var writer = new VcdWriter(history, names);
        return writer.Write(moduleName, only is null ? null : new HashSet<string>(only, names.Comparer), scopes);
    }

    private string Write(string moduleName, HashSet<string>? only, IrScopeNode? scopes)
    {
        // One sample per real instant: the value settled after its last delta, like GHDL's dump.
        var allTimes = _history.Values
            .SelectMany(h => h.Select(e => SimTime.Settled(e.Time.Fs)))
            .Distinct()
            .Order()
            .ToList();
        var (unit, fsPerUnit) = VcdFormat.Timescale(allTimes.Select(t => t.Fs));

        _sb.AppendLine("$date");
        _sb.AppendLine(CultureInfo.InvariantCulture, $"   {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        _sb.AppendLine("$end");
        _sb.AppendLine("$version");
        _sb.AppendLine("   Kmila");
        _sb.AppendLine("$end");
        _sb.AppendLine("$timescale");
        _sb.AppendLine(CultureInfo.InvariantCulture, $"   {unit}");
        _sb.AppendLine("$end");

        var root = Layout(moduleName, only, scopes);
        WriteScope(root, prune: only is not null);
        _sb.AppendLine("$enddefinitions $end");
        if (allTimes.Count == 0) return _sb.ToString();

        // A record's columns are consecutive: read each signal's value, and its text, once per instant (S6).
        IrSignal? lastSignal = null;
        SimTime? lastTime = null;
        IrValue? lastRaw = null;
        string? lastText = null;
        object? ValueOnce(Column column, SimTime time)
        {
            if (!ReferenceEquals(column.Signal, lastSignal) || time != lastTime)
                (lastSignal, lastTime, lastRaw, lastText) = (column.Signal, time, ValueAt(column.Signal, time), null);
            if (column.Field is not { } field) return lastRaw;
            lastText ??= lastRaw?.ToString() ?? string.Empty;
            return lastText.Length >= field.Offset + field.Width ? lastText.Substring(field.Offset, field.Width) : null;
        }

        _sb.AppendLine("$dumpvars");
        var lastValues = new object?[_columns.Count];
        for (int c = 0; c < _columns.Count; c++)
        {
            lastValues[c] = ValueOnce(_columns[c], allTimes[0]);
            _sb.AppendLine(CultureInfo.InvariantCulture, $"{_columns[c].Format(lastValues[c])}{_columns[c].Id}");
        }
        _sb.AppendLine("$end");

        var changes = new StringBuilder();
        foreach (var time in allTimes)
        {
            changes.Clear();
            for (int c = 0; c < _columns.Count; c++)
            {
                var current = ValueOnce(_columns[c], time);
                if (Equals(current, lastValues[c])) continue;
                changes.AppendLine(CultureInfo.InvariantCulture, $"{_columns[c].Format(current)}{_columns[c].Id}");
                lastValues[c] = current;
            }
            if (changes.Length == 0) continue;
            _sb.AppendLine(CultureInfo.InvariantCulture, $"#{time.Fs / fsPerUnit}");
            _sb.Append(changes);
        }
        return _sb.ToString();
    }

    /// <summary>
    /// The most recent value of <paramref name="signal"/> at or before <paramref name="time"/> (null: none yet). The instants
    /// are read in ascending order, so each signal keeps a cursor instead of searching its history from the start.
    /// </summary>
    private IrValue? ValueAt(IrSignal signal, SimTime time)
    {
        var history = _history[signal];
        int i = _cursor.TryGetValue(signal, out int at) ? at : -1;
        while (i + 1 < history.Count && history[i + 1].Time <= time) i++;
        _cursor[signal] = i;
        return i < 0 ? null : history[i].Value;
    }

    /// <summary>The scopes of the dump and what each holds.</summary>
    private Scope Layout(string moduleName, HashSet<string>? only, IrScopeNode? scopes)
    {
        var root = new Scope(moduleName, _names.Comparer);
        if (scopes is not null) Mirror(scopes, root, "");

        // Constants never change: a viewer would only draw flat lines (audit F-G-03); GHDL does not dump them either.
        foreach (var signal in _history.Keys.Where(k => k.Kind != IrObjectKind.Constant))
        {
            var place = signal.Place;
            if (only is not null && !only.Contains(signal.Name) && (place is null || !only.Contains(PathOf(place.PathText, place.Leaf))))
                continue;
            var scope = root;
            foreach (var segment in place?.Path ?? []) scope = scope.Child(segment.Display);
            scope.Items.Add((place?.Order ?? int.MaxValue, place?.Leaf ?? signal.Name, signal, null));
        }
        return root;

        void Mirror(IrScopeNode node, Scope scope, string path)
        {
            foreach (var alias in node.Aliases)
                if (only is null || only.Contains(PathOf(path, alias.Leaf)))
                    scope.Items.Add((alias.Order, alias.Leaf, null, alias));
            foreach (var child in node.Children)
            {
                string display = child.Segment!.Display;
                Mirror(child, scope.Child(display), path.Length == 0 ? display : $"{path}.{display}");
            }
        }
    }

    private static string PathOf(string scope, string leaf) => scope.Length == 0 ? leaf : $"{scope}.{leaf}";

    private void WriteScope(Scope scope, bool prune)
    {
        _sb.AppendLine(CultureInfo.InvariantCulture, $"$scope module {scope.Name} $end");
        foreach (var item in scope.Items.OrderBy(i => i.Order).ThenBy(i => i.Leaf, StringComparer.Ordinal))
        {
            if (item.Signal is { } signal) Declare(signal, item.Leaf);
            else DeclareAlias(item.Alias!);
        }
        foreach (var child in scope.Children)
            if (!prune || child.HasItems) WriteScope(child, prune);
        _sb.AppendLine("$upscope $end");
    }

    /// <summary>
    /// Declares the column(s) of <paramref name="signal"/> under <paramref name="leaf"/>: a record becomes a scope with one
    /// column per field (nested records as nested scopes); an integer is <c>integer 32</c>, a real <c>real 64</c>, an
    /// enumeration its literal's index; any other value a <c>reg</c> of its width, a vector named with its declared range.
    /// </summary>
    private void Declare(IrSignal signal, string leaf)
    {
        if (signal.DeclaredType.RecordLeaves is { } leaves)
        {
            DeclareRecord(signal, leaf, leaves);
            return;
        }
        if (signal.Type == IrTypeKind.Real)
            _whole[signal] = Add(signal, "real", 64, leaf, null, v => VcdFormat.Real(RealOf((IrValue?)v)));
        else if (signal.Type == IrTypeKind.Integer)
            _whole[signal] = Add(signal, "integer", 32, leaf, null, v => VcdFormat.Integer(IrCodec.IntegerOf((IrValue?)v)));
        else if (signal.EnumLiterals is { } literals)
        {
            // Enumeration: the literal's index in binary (GHDL does not dump enums).
            int bits = Math.Max(signal.Width, 1);
            _whole[signal] = Add(signal, "reg", bits, leaf, null,
                v => VcdFormat.Bits(LogicVector.FromInteger(IrCodec.EnumIndex(literals, TextOf((IrValue?)v), _names), bits), bits));
        }
        else
        {
            int width = WidthOf(signal);
            string name = signal is { Type: IrTypeKind.LogicVector, Range: { } range } ? leaf + VcdFormat.Range(range) : leaf;
            _whole[signal] = Add(signal, "reg", width, name, null, v => VcdFormat.Bits((IrValue?)v, width));
        }
    }

    private void DeclareRecord(IrSignal signal, string leaf, IReadOnlyList<IrRecordLeaf> leaves)
    {
        var open = new List<string>();
        _sb.AppendLine(CultureInfo.InvariantCulture, $"$scope module {leaf} $end");
        foreach (var f in leaves)
        {
            var scopes = f.Path.Split('.')[..^1];
            int keep = 0;
            while (keep < open.Count && keep < scopes.Length && open[keep] == scopes[keep]) keep++;
            for (int c = open.Count; c > keep; c--) _sb.AppendLine("$upscope $end");
            open.RemoveRange(keep, open.Count - keep);
            for (int c = keep; c < scopes.Length; c++)
            {
                _sb.AppendLine(CultureInfo.InvariantCulture, $"$scope module {scopes[c]} $end");
                open.Add(scopes[c]);
            }
            var bits = (f.Offset, f.Width);
            if (f.IsInteger)
                Add(signal, "integer", 32, f.Name, bits, v => VcdFormat.Integer(v is string text ? IrCodec.IntegerOfBits(text, f.Signed) : 0));
            else
                Add(signal, "reg", f.Width, f.Name, bits, v => VcdFormat.Bits((string?)v, f.Width));
        }
        for (int c = open.Count; c >= 0; c--) _sb.AppendLine("$upscope $end");
    }

    /// <summary>
    /// Declares an <c>inout</c> formal, which is its actual (LRM 6.5.6.3): the actual's own column again under the formal's
    /// name and range, or, for a part of the actual (<c>bus4 => data(7 downto 4)</c>), a column with those bits. An alias whose
    /// actual the front-end could not tell, or a record, is not dumped (there is no column it could be).
    /// </summary>
    private void DeclareAlias(IrAlias alias)
    {
        if (alias.Target is null || !_byName.TryGetValue(alias.Target, out var target) || target.DeclaredType.RecordLeaves is not null) return;
        if (alias.Part is not { } part)
        {
            var range = alias.Range ?? target.Range;
            string name = range is not null && target.Type == IrTypeKind.LogicVector ? alias.Leaf + VcdFormat.Range(range) : alias.Leaf;
            if (_whole.TryGetValue(target, out var column))
                _sb.AppendLine(CultureInfo.InvariantCulture, $"$var {column.Type} {column.Width} {column.Id} {name} $end");
            else
                Declare(target, alias.Leaf);   // its actual is not in this dump (a filtered one): the formal gets the column
            return;
        }
        if (target.Range is not { } whole) return;
        int offset = whole.Downto ? whole.Left - part.Left : part.Left - whole.Left;
        int width = Math.Abs(part.Left - part.Right) + 1;
        if (offset < 0 || offset + width > WidthOf(target)) return;
        Add(target, "reg", width, alias.Leaf + VcdFormat.Range(alias.Range ?? part), (offset, width), v => VcdFormat.Bits((string?)v, width));
    }

    private Column Add(IrSignal signal, string type, int width, string name, (int Offset, int Width)? field, Func<object?, string> format)
    {
        var column = new Column(signal, VcdFormat.Id(_columns.Count), field, format, type, width);
        _sb.AppendLine(CultureInfo.InvariantCulture, $"$var {type} {width} {column.Id} {name} $end");
        _columns.Add(column);
        return column;
    }

    /// <summary>The text of a value (empty for none): what an enumeration is read from.</summary>
    private static string TextOf(IrValue? value) => value?.ToString() ?? string.Empty;

    /// <summary>The real a real column dumps: the value's own, else its text read as one (0.0 when none or not a number).</summary>
    private static double RealOf(IrValue? value) => value switch
    {
        null or { Kind: IrValueKind.None } => 0.0,
        { Kind: IrValueKind.Real } => value.Value.Double,
        _ => double.TryParse(value.Value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0,
    };

    /// <summary>The width of a signal in bits: the declared one, else the length of its last (bit-string) value, else 1.</summary>
    private int WidthOf(IrSignal signal)
    {
        if (signal.Width > 0) return signal.Width;
        string last = _history.TryGetValue(signal, out var h) && h.Count > 0 ? TextOf(h[^1].Value) : string.Empty;
        return last.Length > 0 && last.All(c => c is '0' or '1' or 'X' or 'Z' or 'U') ? last.Length : 1;
    }
}
