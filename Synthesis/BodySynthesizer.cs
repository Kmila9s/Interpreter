using System.Globalization;
using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;

namespace Interpreter.Synthesis;

/// <summary>
/// What an assignment writes: an object whole, or one of its record fields (<c>".lo"</c>);
/// elements and slices with constant bounds are inserted into the whole value.
/// </summary>
internal sealed record DriveKey(IrSignal Signal, string Part)
{
    public static DriveKey Whole(IrSignal s) => new(s, "");
}

/// <summary>
/// Synthesizes the statements of a body (v3.2.4 G): the value each object holds after them, as
/// nets (<see cref="Running"/>), with one merge rule for <c>if</c> and <c>case</c> (multiplexers),
/// loops unrolled over constant bounds, and calls inlined (<see cref="SubprogramInliner"/>). What it
/// cannot draw throws <see cref="SynthesisUnsupported"/>; the caller turns the process into a black box.
/// </summary>
internal class BodySynthesizer : IIrStatementVisitor<bool>, ISynthFrame
{
    protected readonly SynthesisContext Ctx;
    protected readonly string? Group;
    private readonly Dictionary<IrSignal, long> _env = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IrSubprogram> _inlining;

    /// <summary>The value of each object written so far (absent: its own net).</summary>
    public Dictionary<DriveKey, Net> Running { get; private set; } = [];

    /// <summary>
    /// Each call of <paramref name="callee"/> starts its variables at their initial values (a constant known
    /// when the call is described): reads before an assignment, and loops that accumulate (<c>power := power * 2</c>),
    /// fold as in the hardware.
    /// </summary>
    public void StartLocals(IrSubprogram callee)
    {
        foreach (var local in callee.Locals)
            if (local.Kind == IrObjectKind.Variable && local.InitialValue is { Length: > 0 } initial)
                Running[DriveKey.Whole(local)] = Ctx.ObjectConstant(local, initial);
    }

    /// <summary>
    /// The locals of <paramref name="callee"/> shaped or valued at each call, once its formals are bound, as an activation
    /// starts them (L2/L3, v3.2.7): a range (<c>r : bit_vector(width - 1 downto 0)</c>) gives the local a value of the
    /// call's width, its declared value repeated; an initial value that reads objects (<c>temp := val</c>) is written.
    /// </summary>
    public void StartCall(IrSubprogram callee, int line)
    {
        foreach (var start in callee.Starts)
        {
            var local = start.Local;
            switch (start)
            {
                case IrLocalRange range:
                    Running[DriveKey.Whole(local)] = CallShaped(callee, range, line);
                    break;
                case IrLocalInitial initial:
                    Write(new IrObjectTarget(local, local.Name, new IrRef(local, local.Name, local.Type, SynthWidth.Of(local))),
                        Expressions(line).Of(initial.Value), line);
                    break;
            }
        }
    }

    // The value a local with a per-call range starts with: its declared value (each element's 'left) at this call's width.
    private Net CallShaped(IrSubprogram callee, IrLocalRange range, int line)
    {
        var expressions = Expressions(line);
        var local = range.Local;
        if (expressions.Fold(range.Left) is not long left || expressions.Fold(range.Right) is not long right)
            throw new SynthesisUnsupported(line, $"call of \"{callee.Name}\"",
                $"the range of its local \"{local.Name}\" ({range.Left} to/downto {range.Right}) depends on a value known only while running");
        bool downto = range.Ascending is null ? range.Downto : expressions.Fold(range.Ascending) is long ascending ? ascending == 0 : range.Downto;
        long count = Math.Max(0, downto ? left - right + 1 : right - left + 1);
        int unit = Math.Max(1, local.ElementWidth);
        int width = (int)Math.Max(1, count * unit);
        // The declared value at its declared width: one element's bits, repeated (a bit_vector's '0', a std_logic_vector's 'U').
        string element = local.InitialValue is { Length: > 0 } declared && declared.Length >= unit ? declared[..unit] : new string('0', unit);
        return Ctx.Constant(string.Concat(Enumerable.Repeat(element, (int)Math.Max(1, count))), width);
    }

    /// <summary>The objects whose own (previous) value was read before being written: a clocked variable that needs a register.</summary>
    public HashSet<DriveKey> ReadBeforeWrite { get; } = [];

    /// <summary>The constant parts each object had written (selector → width), for objects never written whole.</summary>
    public Dictionary<DriveKey, Dictionary<string, int>> Parts { get; } = [];

    /// <summary>The objects written whole somewhere in the body (their register is the whole object).</summary>
    public HashSet<DriveKey> WrittenWhole { get; } = [];

    /// <summary>The objects last written by a memory write (their register is a memory).</summary>
    public HashSet<DriveKey> Memories { get; } = [];

    /// <summary>
    /// The objects also written whole or at a constant index (a reset or an initialisation loop):
    /// <c>ghdl synth</c> keeps such a memory in registers, it infers a RAM only for one written by a
    /// computed index alone (v3.2.4 H).
    /// </summary>
    public HashSet<DriveKey> StaticWrites { get; } = [];

    public BodySynthesizer(SynthesisContext ctx, string? group, HashSet<IrSubprogram>? inlining = null)
    {
        Ctx = ctx;
        Group = group;
        _inlining = inlining ?? new HashSet<IrSubprogram>(ReferenceEqualityComparer.Instance);
    }

    /// <summary>Synthesizes <paramref name="body"/> in order.</summary>
    public void Run(IReadOnlyList<IrStatement> body)
    {
        foreach (var statement in body)
        {
            if (Halted() is not { } halted)
            {
                statement.Accept(this);
                continue;
            }
            // After an exit/next that may have run: what the statement writes holds only while no loop stopped.
            var before = new Dictionary<DriveKey, Net>(Running);
            statement.Accept(this);
            foreach (var (key, value) in Running.ToList())
            {
                if (_loopFlags.Contains(key) || before.TryGetValue(key, out var old) && ReferenceEquals(old, value)) continue;
                if (old is null)
                {
                    // First written here: when a loop stopped, the object keeps the value it had (a variable's previous value).
                    Running.Remove(key);
                    old = Current(key);
                    ReadBeforeWrite.Add(key);
                }
                Running[key] = Ctx.Mux(halted, old, value, Group);
            }
        }
    }

    /// <summary>The loops being unrolled, innermost last: their label and their <c>exit</c> and <c>next</c> flags.</summary>
    private readonly List<(string? Label, DriveKey Exit, DriveKey Next)> _loops = [];

    private readonly HashSet<DriveKey> _loopFlags = [];

    /// <summary>
    /// 1 when an <c>exit</c> or <c>next</c> of an enclosing loop has run (the rest of the iteration does not), null when
    /// none can have: the flags travel in <see cref="Running"/>, so <c>if</c> and <c>case</c> merge them like any variable.
    /// </summary>
    private Net? Halted()
    {
        Net? halted = null;
        foreach (var (_, exit, next) in _loops)
            foreach (var flag in (Net[])[Running[exit], Running[next]])
                if (flag.Origin != NetOrigin.Constant || flag.ConstValue != "0")
                    halted = halted is null ? flag : Ctx.Mux(halted, Ctx.Constant("1", 1), flag, Group);
        return halted;
    }

    /// <summary>The expressions of a statement at <paramref name="line"/>, read in this body.</summary>
    public ExprSynthesizer Expressions(int line) => new(Ctx, this, Group, line);

    // ── ISynthFrame ──────────────────────────────────────────────────────────────────────

    public virtual long? ConstantOf(IrSignal s) => _env.TryGetValue(s, out long v) ? v : null;

    public virtual Net? Read(IrSignal s)
    {
        if (s.Kind is not (IrObjectKind.Variable or IrObjectKind.Parameter)) return null;
        var key = DriveKey.Whole(s);
        if (Running.TryGetValue(key, out var value)) return value;
        ReadBeforeWrite.Add(key);
        return null;
    }

    public virtual (IrNode Node, ExprSynthesizer Caller)? Actual(IrSignal s) => null;

    public virtual Net? Call(IrFunctionCall call, ExprSynthesizer expressions)
    {
        if (call.Callee is { } callee) return SubprogramInliner.Function(callee, call, expressions, Ctx, Group, _inlining);
        if (call.ShapedBy is not { } shapedBy) return null;
        // A formal shaped by an actual whose width only its drawing gives (a call): the actuals once, then the body for
        // their widths, reading those same nets (v3.2.7 L9).
        var drawn = call.Arguments.Select(a => a is null ? null : expressions.Of(a)).ToList();
        if (shapedBy([.. drawn.Select(n => n?.Width ?? 0)]) is not { } body)
        {
            Ctx.AddDiagnostic("UserFunctionBlackBox", $"function \"{call.Name}\" at line {expressions.Line} is drawn as an opaque constant: "
                + "a formal takes its range from an actual whose width synthesis does not know", Group, DiagnosticSeverity.Info);
            return null;
        }
        return SubprogramInliner.Function(body, call, expressions, Ctx, Group, _inlining, drawn);
    }

    // ── writes ───────────────────────────────────────────────────────────────────────────

    /// <summary>The net an object (or part) is named by: what its register drives, what a read of it before any write gives.</summary>
    public Net KeyNet(DriveKey key) =>
        key.Part.Length == 0 ? Ctx.NetOf(key.Signal) : Ctx.UniqueNetFor($"{Ctx.NetOf(key.Signal).Name}{key.Part}", PartWidth(key));

    // A field of a record object (`.target`) is as wide as the field (v3.2.8 L2; before, 1 bit: its register kept one bit
    // of a vector field); any other part named here is a bit. The field is one of the record's own (a nested record counts
    // whole): the IR's leaves of that field, packed, add up to its width (v3.3.3 N1; it read the VHDL record layout).
    private int PartWidth(DriveKey key)
    {
        if (!key.Part.StartsWith('.') || key.Signal.DeclaredType.RecordLeaves is not { } leaves) return 1;
        string field = key.Part[1..];
        int width = leaves.Where(l => Ctx.Names.Same(TopField(l.Path), field)).Sum(l => l.Width);
        return width > 0 ? width : 1;
    }

    // The record's own field a leaf belongs to: `a` of `a.lo`.
    private static string TopField(string path) => path.IndexOf('.') is int dot and >= 0 ? path[..dot] : path;

    /// <summary>The current value of <paramref name="key"/> (its own net when not written yet).</summary>
    public virtual Net Current(DriveKey key) => Running.TryGetValue(key, out var v) ? v : KeyNet(key);

    /// <summary>Writes <paramref name="value"/> to <paramref name="target"/> (whole, constant part, field or memory word).</summary>
    public virtual void Write(IrObjectTarget target, Net value, int line)
    {
        var signal = target.Signal ?? Ctx.Undescribed(target.Name, value.Width);
        var expressions = Expressions(line);
        switch (target.Path)
        {
            case IrOpaque:
            case IrRef:
                // An integer object keeps its range's width: `cnt := 0; … cnt := cnt + 1` counts on all of it (L2, v3.2.7).
                if (signal.Type == IrTypeKind.Integer)
                    value = Ctx.Widen(value, SynthWidth.Of(signal), Group);
                WrittenWhole.Add(DriveKey.Whole(signal));
                StaticWrites.Add(DriveKey.Whole(signal));
                Running[DriveKey.Whole(signal)] = value;
                Memories.Remove(DriveKey.Whole(signal));
                return;
            case IrField field when field.Source is IrRef:
                Running[new DriveKey(signal, "." + field.Field)] = value;
                return;
            case IrIndex or IrSlice or IrField when StaticPath(target.Path, expressions) is { } selectors:
                Insert(signal, selectors, value, WordFieldBits(target.Path, signal, expressions));
                return;
            case IrIndex { Source: IrIndex { Source: IrRef } outer } word when NestedWord(signal, outer, word, expressions) is { } at:
                // A word of an array of arrays (`banks(b)(a) <= d`): one memory of every word, at {outer, inner}, as
                // GHDL elaborates it (before, the outer element was taken as the word, v3.2.7 L6).
                MemoryWrite(target, signal, at.Sel, value, word.Width, at.Words);
                return;
            case IrIndex or IrSlice or IrField when FirstRuntimeIndex(target.Path, expressions) is { } index:
                // A word (or bit, or a field of a word) chosen while running: a memory write over the whole object.
                MemoryWrite(target, signal, expressions.Of(index), value, Math.Max(1, signal.ElementWidth), signal.Length);
                return;
            default:
                throw new SynthesisUnsupported(line, $"assignment to '{target.Name}'", "a target whose selectors synthesis does not draw");
        }
    }

    /// <summary>
    /// A write of a constant part (an element, a slice: <paramref name="selectors"/>, or the flat
    /// <paramref name="bits"/> of a field of a constant word) puts those bits into the object's whole value:
    /// one register per object, not one per part.
    /// </summary>
    private void Insert(IrSignal signal, string selectors, Net part, (long High, long Low)? bits)
    {
        var whole = DriveKey.Whole(signal);
        var before = Current(whole);
        var after = Ctx.NewInternal(before.Width, Group);
        Ctx.AddCell(CellKind.BUF, [new Pin("A", before.Id), new Pin("B", part.Id)], [new Pin("Y", after.Id)], Group,
            SynthWidth.PartAttributes("insert", selectors, signal, part.Width, bits));
        Running[whole] = after;
        StaticWrites.Add(whole);
        if (!Parts.TryGetValue(whole, out var parts)) Parts[whole] = parts = [];
        // An element of an array is as wide as its type, whatever the value written (`x(i) <= 0`); a register
        // holds the widest part written.
        int width = SynthWidth.ElementOf(signal, selectors) ?? part.Width;
        parts[selectors] = Math.Max(parts.GetValueOrDefault(selectors), width);
    }

    /// <summary>
    /// What a register (or a combinational driver) of <paramref name="key"/> drives: the whole
    /// object, or — when the body only wrote some of its constant parts — each of those parts
    /// (several processes may drive different parts of one signal), with its value cut from
    /// <paramref name="value"/>.
    /// </summary>
    public IEnumerable<(Net Q, Net D)> Drivers(DriveKey key, Net value)
    {
        if (WrittenWhole.Contains(key) || !Parts.TryGetValue(key, out var parts))
        {
            yield return (KeyNet(key), value);
            yield break;
        }
        foreach (var (selectors, width) in parts)
        {
            string name = selectors.Contains('(') || selectors.Contains('.') || selectors.Contains(':')
                ? $"{Ctx.NetOf(key.Signal).Name}({selectors})"
                : Interpreter.Vhdl.Models.VectorIndexing.PartName(Ctx.NetOf(key.Signal).Name, int.Parse(selectors, CultureInfo.InvariantCulture));
            var q = Ctx.UniqueNetFor(name, width);
            var d = Ctx.NewInternal(width, Group);
            Ctx.AddCell(CellKind.BUF, [new Pin("A", value.Id)], [new Pin("Y", d.Id)], Group,
                SynthWidth.PartAttributes("slice", selectors, key.Signal, width));
            yield return (q, d);
        }
    }

    /// <summary>A memory write of <paramref name="value"/> into the word <paramref name="sel"/> of the whole object.</summary>
    private void MemoryWrite(IrObjectTarget target, IrSignal signal, Net sel, Net value, int element, int words)
    {
        var whole = DriveKey.Whole(signal);
        var memIn = Current(whole);
        var memOut = Ctx.NewInternal(memIn.Width, Group);
        var attrs = new Dictionary<string, string>
        {
            ["Element"] = element.ToString(CultureInfo.InvariantCulture),
            ["Source"] = signal.Name,
        };
        if (words > 0) attrs["N"] = words.ToString(CultureInfo.InvariantCulture);
        if (signal.Kind == IrObjectKind.Variable) attrs["IsVariable"] = "true";
        if (target.Path is not IrIndex { Source: IrRef }) attrs["Path"] = target.Name + " " + Describe(target.Path);
        if (FieldBits(target.Path, element) is var (high, low))
            attrs["FieldBits"] = string.Create(CultureInfo.InvariantCulture, $"{high}:{low}");
        Ctx.AddCell(CellKind.RAM_WRITE, [new Pin("MemIn", memIn.Id), new Pin("Sel", sel.Id), new Pin("Din", value.Id)],
            [new Pin("MemOut", memOut.Id)], Group, attrs);
        Running[whole] = memOut;
        WrittenWhole.Add(whole);
        if (signal.ElementWidth > 0) Memories.Add(whole);
    }

    /// <summary>
    /// The word <paramref name="word"/> of an array of arrays as one index into all its words: the outer index above
    /// the inner one's bits (a power of two of words per element; null otherwise, or when the widths do not say it).
    /// </summary>
    private (Net Sel, int Words)? NestedWord(IrSignal signal, IrIndex outer, IrIndex word, ExprSynthesizer expressions)
    {
        if (signal.ElementWidth <= 0 || signal.Length <= 0 || outer.Width != signal.ElementWidth || word.Width <= 0
            || outer.Width % word.Width != 0) return null;
        int inner = outer.Width / word.Width;
        if ((inner & (inner - 1)) != 0) return null;
        int innerBits = System.Numerics.BitOperations.Log2((uint)inner), outerBits = Math.Max(1, (int)Math.Ceiling(Math.Log2(signal.Length)));
        var high = expressions.Fold(outer.Index) is long k
            ? Ctx.Constant(Interpreter.Engine.Models.LogicVector.FromInteger(k, outerBits), outerBits)
            : Low(expressions.Of(outer.Index), outerBits);
        if (innerBits == 0) return (high, signal.Length);
        var sel = Ctx.NewInternal(outerBits + innerBits, Group);
        Ctx.AddCell(CellKind.CONCAT, [new Pin("A", high.Id), new Pin("B", Low(expressions.Of(word.Index), innerBits).Id)], [new Pin("Y", sel.Id)], Group);
        return (sel, signal.Length * inner);
    }

    // The low `bits` bits of an index (widened when it is narrower).
    private Net Low(Net index, int bits)
    {
        if (index.Width < bits) return Ctx.Widen(index, bits, Group);
        if (index.Width == bits) return index;
        var y = Ctx.NewInternal(bits, Group);
        Ctx.AddCell(CellKind.BUF, [new Pin("A", index.Id)], [new Pin("Y", y.Id)], Group,
            new Dictionary<string, string> { ["Op"] = "slice", ["Range"] = $"{bits - 1}:0" });
        return y;
    }

    /// <summary>The first index of a target path (from the object outwards) that is read while running, or null.</summary>
    private static IrNode? FirstRuntimeIndex(IrNode path, ExprSynthesizer expressions)
    {
        IrNode? first = null;
        for (var node = path; node is not IrRef; )
        {
            switch (node)
            {
                case IrIndex i: if (expressions.Fold(i.Index) is null) first = i.Index; node = i.Source; break;
                case IrSlice sl: node = sl.Source; break;
                case IrField f: node = f.Source; break;
                default: return null;
            }
        }
        return first;
    }

    /// <summary>
    /// The bits of a word a field write (<c>t(i).tag &lt;= …</c>, <c>t(i).a.b &lt;= …</c>) covers, counted from the word's
    /// least significant bit (<c>high:low</c>): the other bits of the word keep their value (v3.2.8 L2). Null when the path is
    /// not fields of the word or a field's place in its record is not known.
    /// </summary>
    private static (int High, int Low)? FieldBits(IrNode path, int element)
    {
        if (path is not IrField { Width: > 0 } field) return null;
        int offset = 0;
        var node = path;
        for (; node is IrField f; node = f.Source)
        {
            if (f.Offset < 0) return null;
            offset += f.Offset;
        }
        int high = element - 1 - offset, low = high - field.Width + 1;
        return node is IrIndex { Source: IrRef } && low >= 0 ? (high, low) : null;
    }

    /// <summary>
    /// The flat bits of a field of a word named by a constant (<c>t(3).valid</c>) in the whole array: the word's group of
    /// bits, then the field's place in it (v3.2.8 L2: a reset loop over the fields of a table of records, which the LUT
    /// mapping could not see through). Null for any other path.
    /// </summary>
    private static (long High, long Low)? WordFieldBits(IrNode path, IrSignal signal, ExprSynthesizer expressions)
    {
        int element = signal.ElementWidth, words = signal.Length;
        if (element <= 0 || words <= 0 || FieldBits(path, element) is not var (high, low)) return null;
        if (path is not IrField { Root: IrIndex word } || expressions.Fold(word.Index) is not long k) return null;
        long at = (k % words + words) % words;
        return (at * element + high, at * element + low);
    }

    /// <summary>A target path's selectors as text, for the memory write's <c>Path</c> attribute.</summary>
    private static string Describe(IrNode path) => path switch
    {
        IrIndex i => $"{Describe(i.Source)}({(i.Index is IrRef r ? r.Name : i.Index is IrConst c ? c.Text : "…")})",
        IrSlice sl => $"{Describe(sl.Source)}(…)",
        IrField f => $"{Describe(f.Source)}.{f.Field}",
        _ => "",
    };

    /// <summary>
    /// The selectors of a target path whose indices are all constant here, as text (<c>3</c>,
    /// <c>7:4</c>, <c>(2)(1)</c>, <c>(2).lo</c>); null when one is read while running.
    /// </summary>
    private static string? StaticPath(IrNode path, ExprSynthesizer expressions)
    {
        var parts = new List<string>();
        for (var node = path; node is not IrRef; )
        {
            switch (node)
            {
                case IrIndex i when expressions.Fold(i.Index) is long k: parts.Add($"{k}"); node = i.Source; break;
                case IrSlice sl when expressions.Fold(sl.Left) is long l && expressions.Fold(sl.Right) is long r: parts.Add($"{Math.Max(l, r)}:{Math.Min(l, r)}"); node = sl.Source; break;
                case IrField f: parts.Add("." + f.Field); node = f.Source; break;
                default: return null;
            }
        }
        parts.Reverse();
        return parts.Count == 1 && parts[0][0] != '.' ? parts[0] : string.Concat(parts.Select(p => p[0] == '.' ? p : $"({p})"));
    }

    // ── statements ───────────────────────────────────────────────────────────────────────

    public bool Visit(IrAssign statement)
    {
        if (statement.Target is not IrObjectTarget target)
        {
            Ctx.AddDiagnostic("Unsupported", $"{Synthesizer.AggregateTargetNote} (line {statement.SourceLine})", Group);
            return true;
        }
        var value = AssignSynthesizer.Value(statement, Expressions(statement.SourceLine), Current(KeyOf(target, statement.SourceLine)));
        Write(target, value, statement.SourceLine);
        return true;
    }

    /// <summary>The key a target writes (its whole object for a memory word chosen while running).</summary>
    internal DriveKey KeyOf(IrObjectTarget target, int line)
    {
        var signal = target.Signal ?? Ctx.Undescribed(target.Name, 1);
        var expressions = Expressions(line);
        return target.Path switch
        {
            IrField f when f.Source is IrRef => new DriveKey(signal, "." + f.Field),
            _ => DriveKey.Whole(signal),
        };
    }

    public bool Visit(IrIf statement)
    {
        var conditions = new List<Net>();
        var branches = new List<Dictionary<DriveKey, Net>>();
        Dictionary<DriveKey, Net>? otherwise = null;
        foreach (var branch in statement.Branches)
        {
            if (!branch.IsElse)
                conditions.Add(Expressions(branch.ConditionLine).Of(branch.Condition!.Root));
            var walked = Walk(branch.Body);
            if (branch.IsElse) otherwise = walked;
            else branches.Add(walked);
        }
        Merge(conditions, branches, otherwise);
        return true;
    }

    public bool Visit(IrCase statement)
    {
        var expressions = Expressions(statement.SourceLine);
        var selector = expressions.Of(statement.Selector);
        var conditions = new List<Net>();
        var branches = new List<Dictionary<DriveKey, Net>>();
        Dictionary<DriveKey, Net>? otherwise = null;
        foreach (var alternative in statement.Alternatives)
        {
            var walked = Walk(alternative.Body);
            if (alternative.IsOthers) { otherwise = walked; continue; }
            conditions.Add(ChoiceMatcher.Match(selector, alternative.Choices, statement.Matching, expressions));
            branches.Add(walked);
        }
        // A case that names every literal of its enumeration and has no `others`: no value is left, so what an object
        // takes when no choice holds is a don't-care, as GHDL synthesizes it (its default is 'X'; yosys's fsm_detect
        // then finds such a state register self-resetting, v3.2.7 L4).
        if (otherwise is null && NamesEveryLiteral(statement))
            otherwise = branches.SelectMany(b => b).Where(kv => !Running.TryGetValue(kv.Key, out var before) || !ReferenceEquals(before, kv.Value))
                .Select(kv => kv.Key).Distinct().ToDictionary(k => k, k => Ctx.Constant(new string('-', CurrentWidth(k, branches)), CurrentWidth(k, branches)));
        Merge(conditions, branches, otherwise, (statement.Selector as IrRef)?.Signal);
        return true;
    }

    private bool OfStateType(IrSignal signal, IrSignal? selector) =>
        selector is { EnumLiterals: { } literals } && (signal == selector || signal.EnumLiterals is { } own && own.SequenceEqual(literals, Ctx.Names.Comparer));

    private bool NamesEveryLiteral(IrCase statement) =>
        statement.Selector is IrRef { Signal.EnumLiterals: { Count: > 0 } literals }
        && statement.Alternatives.SelectMany(a => a.Choices).All(c => c is IrChoiceValue)
        && statement.Alternatives.SelectMany(a => a.Choices).Cast<IrChoiceValue>().Select(c => c.Text.Trim())
            .ToHashSet(Ctx.Names.Comparer) is var named
        && literals.All(named.Contains);

    // The width an object has in the branches of a case (the first branch that writes it).
    private static int CurrentWidth(DriveKey key, IReadOnlyList<Dictionary<DriveKey, Net>> branches) =>
        branches.Select(b => b.GetValueOrDefault(key)).First(n => n is not null)!.Width;

    /// <summary>Runs <paramref name="body"/> on a copy of the current values and returns the values after it.</summary>
    public Dictionary<DriveKey, Net> Walk(IReadOnlyList<IrStatement> body)
    {
        var saved = Running;
        Running = new Dictionary<DriveKey, Net>(saved);
        try
        {
            Run(body);
            return Running;
        }
        finally { Running = saved; }
    }

    /// <summary>
    /// The one merge rule of <c>if</c> and <c>case</c>: each object a branch changes takes
    /// <c>cond1 ? v1 : cond2 ? v2 : … : otherwise</c> (otherwise: the else branch, or the value
    /// before the statement).
    /// </summary>
    /// <remarks>
    /// <paramref name="selector"/>: the object a <c>case</c> selects on. The undefined default of an object of its enumerated
    /// type (the state, or its next value in a two-process machine) stays drawn (see <see cref="SynthesisContext.Mux"/>).
    /// </remarks>
    public void Merge(IReadOnlyList<Net> conditions, IReadOnlyList<Dictionary<DriveKey, Net>> branches, Dictionary<DriveKey, Net>? otherwise,
        IrSignal? selector = null)
    {
        var touched = new List<DriveKey>();   // in first-change order: the order the multiplexers are built
        var seen = new HashSet<DriveKey>();
        void Touch(Dictionary<DriveKey, Net> walked)
        {
            foreach (var (k, v) in walked)
                if ((!Running.TryGetValue(k, out var before) || !ReferenceEquals(before, v)) && seen.Add(k)) touched.Add(k);
        }
        foreach (var b in branches) Touch(b);
        if (otherwise is not null) Touch(otherwise);

        foreach (var key in touched)
        {
            var before = Current(key);
            var chain = otherwise?.GetValueOrDefault(key) ?? before;
            for (int i = branches.Count - 1; i >= 0; i--)
                chain = Ctx.Mux(conditions[i], branches[i].GetValueOrDefault(key) ?? before, chain, Group, keepUndefined: OfStateType(key.Signal, selector));
            Running[key] = chain;
        }
    }

    public bool Visit(IrLoop statement)
    {
        if (statement.Kind != IrLoopKind.For || statement.Parameter is not { } parameter)
            throw new SynthesisUnsupported(statement.SourceLine, statement.Kind == IrLoopKind.While ? "while loop" : "loop",
                "only for loops with constant bounds are unrolled");
        var expressions = Expressions(statement.SourceLine);
        if (expressions.Fold(statement.First!) is not long first || expressions.Fold(statement.Last!) is not long last)
            throw new SynthesisUnsupported(statement.SourceLine, $"loop '{statement.Text}'",
                $"its bounds are not constant (they read objects while running); unrolling needs constant bounds");
        long count = statement.Ascending ? last - first + 1 : first - last + 1;
        if (count > SynthesisContext.MaxLoopIterations)
            throw new SynthesisBudgetExceeded($"the loop at line {statement.SourceLine} would unroll {count} iterations (more than {SynthesisContext.MaxLoopIterations})");
        bool had = _env.TryGetValue(parameter, out long saved);
        var zero = Ctx.Constant("0", 1);
        var loop = (statement.Label, Flag(statement, "exit"), Flag(statement, "next"));
        _loops.Add(loop);
        Running[loop.Item2] = zero;
        try
        {
            for (long i = first; statement.Ascending ? i <= last : i >= last; i += statement.Ascending ? 1 : -1)
            {
                _env[parameter] = i;
                Running[loop.Item3] = zero;
                Run(statement.Body);
            }
        }
        finally
        {
            if (had) _env[parameter] = saved;
            else _env.Remove(parameter);
            _loops.RemoveAt(_loops.Count - 1);
            Running.Remove(loop.Item2);
            Running.Remove(loop.Item3);
        }
        return true;
    }

    /// <summary>A one-bit variable of the synthesis that records an <c>exit</c> or <c>next</c> of <paramref name="loop"/>.</summary>
    private DriveKey Flag(IrLoop loop, string kind)
    {
        var key = DriveKey.Whole(new IrSignal { Name = $"@loop{loop.SourceLine}.{kind}", Kind = IrObjectKind.Variable, Type = IrTypeKind.Logic, Width = 1 });
        _loopFlags.Add(key);
        return key;
    }

    public virtual bool Visit(IrWait statement) =>
        throw new SynthesisUnsupported(statement.SourceLine, $"'{statement.Text}'",
            "a wait inside the body; only one clock-edge wait at the start or end of a process is a register");

    public bool Visit(IrCall statement)
    {
        if (statement.Callee is not { } callee)
            throw new SynthesisUnsupported(statement.SourceLine, $"call of '{statement.Name}'", "the procedure's body is not available");
        SubprogramInliner.Procedure(callee, statement, this, Ctx, Group, _inlining);
        return true;
    }

    public bool Visit(IrAction statement) => statement.Kind switch
    {
        IrActionKind.Null or IrActionKind.Report or IrActionKind.Assert => true, // no hardware
        _ => throw new SynthesisUnsupported(statement.SourceLine, $"'{statement.Text}'", "simulation-only statement (textio, end of simulation)"),
    };

    public virtual bool Visit(IrReturn statement) =>
        throw new SynthesisUnsupported(statement.SourceLine, "return", "a return outside a function being inlined");

    /// <summary>
    /// <c>exit</c>/<c>next</c> of an unrolled loop: sets its flag when the condition holds and no loop stopped before;
    /// the statements after it, and for <c>exit</c> the later iterations, write only while the flags are 0 (<see cref="Run"/>).
    /// </summary>
    public bool Visit(IrLoopControl statement)
    {
        int target = statement.Label is null ? _loops.Count - 1
            : _loops.FindLastIndex(l => Ctx.Names.Same(l.Label, statement.Label));
        if (target < 0)
            throw new SynthesisUnsupported(statement.SourceLine, $"'{statement.Text}'",
                statement.Label is null ? "exit/next outside an unrolled for loop" : $"no enclosing unrolled loop is labelled '{statement.Label}'");
        var flag = statement.IsExit ? _loops[target].Exit : _loops[target].Next;
        var one = Ctx.Constant("1", 1);
        var set = statement.Condition is null ? one : Ctx.Mux(Expressions(statement.SourceLine).Of(statement.Condition.Root), one, Running[flag], Group);
        Running[flag] = Halted() is { } halted ? Ctx.Mux(halted, Running[flag], set, Group) : set;
        return true;
    }
}
