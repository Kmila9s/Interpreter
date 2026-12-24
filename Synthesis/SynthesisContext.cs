using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using static Parser.Models.Constants;

namespace Interpreter.Synthesis;

/// <summary>
/// The netlist being built for one design (v3.2.4 G): its nets (by described object, by name
/// for constants and internal nets), cells, ports and diagnostics, with the folding multiplexer,
/// checkpoints to roll a process back, and the size budget.
/// </summary>
internal sealed class SynthesisContext
{
    private readonly Dictionary<string, Net> _netsByName;
    private readonly List<Net> _nets = new();
    private readonly List<Cell> _cells = new();
    private readonly List<PortPin> _ports = new();
    private readonly List<Diagnostic> _diagnostics = new();
    private int _internalCounter;
    private int _cellCounter;

    /// <summary>
    /// Name of the entity being synthesized. Stamped onto the final
    /// <see cref="Netlist"/> so consumers (export, schematic viewer) can
    /// label the diagram.
    /// </summary>
    public string EntityName { get; }

    // ── v3.2.4 G: the netlist of an IrDesign ─────────────────────────────────────────────
    // Nets by described object (reference, never by name: two processes' variables `v` are two
    // objects, S14), and the variables' names qualified by process.
    private readonly Dictionary<IrSignal, Net> _byObject = new(ReferenceEqualityComparer.Instance);
    // _byObject's keys in the order they were added (a rollback drops the ones added after its mark).
    private readonly List<IrSignal> _byObjectOrder = [];
    private readonly Dictionary<IrSignal, string> _qualified = new(ReferenceEqualityComparer.Instance);

    /// <summary>At most this many cells per design: past it synthesis stops with <see cref="SynthesisBudgetExceeded"/> (S16).</summary>
    public const int MaxCells = 200_000;

    /// <summary>At most this many iterations of one unrolled loop (S16).</summary>
    public const int MaxLoopIterations = 65_536;

    /// <summary>The net of <paramref name="s"/>: its name (ports and signals keep the names the waveform viewer maps), its width.</summary>
    public Net NetOf(IrSignal s)
    {
        if (_byObject.TryGetValue(s, out var net)) return net;
        var origin = s.Kind == IrObjectKind.Port
            ? s.PortMode switch
            {
                IrPortMode.Out or IrPortMode.Buffer => NetOrigin.PortOut,
                IrPortMode.InOut => NetOrigin.PortInOut,
                _ => NetOrigin.PortIn,
            }
            : NetOrigin.Signal;
        net = UniqueNet(_qualified.GetValueOrDefault(s, s.Name), SynthWidth.Of(s), origin);
        if (s.Type == IrTypeKind.Integer ? SynthWidth.IsSigned(s) : s.Signed) _signed.Add(net);
        _byObject[s] = net;
        _byObjectOrder.Add(s);
        return net;
    }

    private readonly Dictionary<string, IrSignal> _undescribed;

    /// <summary>
    /// An object the IR does not describe (declared where the front-end did not reach, such as a
    /// generate's own region), known by its name: one shared net, named as written.
    /// </summary>
    public IrSignal Undescribed(string name, int width)
    {
        if (_undescribed.TryGetValue(name, out var s)) return s;
        s = new IrSignal { Name = name, Kind = IrObjectKind.Signal, Type = width > 1 ? IrTypeKind.LogicVector : IrTypeKind.Logic, Width = Math.Max(1, width) };
        _undescribed[name] = s;
        _byObject[s] = UniqueNetFor(name, Math.Max(1, width));
        _byObjectOrder.Add(s);
        return s;
    }

    /// <summary>Names a process variable's net <c>process.name</c> (S14: homonymous variables of two processes are two nets).</summary>
    public void QualifyVariable(IrSignal variable, string process) => _qualified.TryAdd(variable, $"{process}.{variable.Name}");

    /// <summary>A port of the design (its net, and the pin on the netlist's I/O strip).</summary>
    public void AddPort(IrSignal port)
    {
        var net = NetOf(port);
        _ports.Add(new PortPin(port.Name, port.PortMode switch
        {
            IrPortMode.Out or IrPortMode.Buffer => PortDir.Out,
            IrPortMode.InOut => PortDir.InOut,
            _ => PortDir.In,
        }, net.Width, net.Id));
    }

    /// <summary>The shared net named <paramref name="name"/> (a record field, an object the IR does not describe), created when first asked.</summary>
    public Net UniqueNetFor(string name, int width) =>
        GetOrCreateNet(name, width > 1 ? NetKind.Bus : NetKind.Wire, width, NetOrigin.Internal);

    /// <summary>A net named <paramref name="name"/>, or <c>name#k</c> when the name is taken.</summary>
    public Net UniqueNet(string name, int width, NetOrigin origin, string? sourceLine = null)
    {
        string unique = name;
        for (int k = 2; _netsByName.ContainsKey(unique); k++) unique = $"{name}#{k}";
        return GetOrCreateNet(unique, width > 1 ? NetKind.Bus : NetKind.Wire, width, origin, sourceLine);
    }

    /// <summary>
    /// <c>sel ? d1 : d0</c>, folded: the same value on both inputs, or a constant selector, needs no cell.
    /// </summary>
    public Net Mux(Net sel, Net d1, Net d0, string? sourceLine, bool keepUndefined = false)
    {
        if (ReferenceEquals(d1, d0) || d1.Id == d0.Id) return d0;
        // yosys's opt_expr -mux_undef (v3.2.7 L4): an input that is wholly undefined (the 'X' default GHDL gives a case
        // that names every value, or a '-' / 'U' written by the design) leaves the other one. keepUndefined draws the
        // multiplexer anyway, for what yosys reads before that pass (fsm_detect, FsmRecode); LutMapper counts it as wiring.
        if (!keepUndefined && IsUndefined(d0)) return d1;
        if (!keepUndefined && IsUndefined(d1)) return d0;
        if (sel.Origin == NetOrigin.Constant && sel.ConstValue is { } v)
        {
            string bit = v.Trim('\'', '"').ToLowerInvariant();
            if (bit is "1" or "true") return d1;
            if (bit is "0" or "false") return d0;
        }
        var y = NewInternal(Math.Max(d1.Width, d0.Width), sourceLine);
        AddCell(CellKind.MUX, [new Pin("S", sel.Id), new Pin("D1", d1.Id), new Pin("D0", d0.Id)], [new Pin("Y", y.Id)], sourceLine);
        return y;
    }

    /// <summary>A constant every bit of which is a don't-care for synthesis: 'U', 'X', 'W' or '-' (what ghdl synth emits as x).</summary>
    public static bool IsUndefined(Net net) =>
        net.Origin == NetOrigin.Constant && net.ConstValue?.Trim('\'', '"') is { Length: > 0 } bits && bits.All(c => c is '-' or 'x' or 'X' or 'u' or 'U' or 'w' or 'W');

    /// <summary>A two-input cell <paramref name="kind"/> (attribute <c>Op</c> = <paramref name="op"/>) whose output is a new internal net <paramref name="width"/> bits wide.</summary>
    public Net Gate(CellKind kind, string op, Net a, Net b, int width, string? sourceLine, bool signedDividend = false)
    {
        var y = NewInternal(width, sourceLine);
        var attrs = new Dictionary<string, string> { ["Op"] = op };
        // A divider of a signed dividend rounds toward zero: not a shift (LutMapper.DivisorShift).
        if (kind is CellKind.DIV or CellKind.MOD && (signedDividend || IsSigned(a))) attrs["Signed"] = "true";
        AddCell(kind, [new Pin("A", a.Id), new Pin("B", b.Id)], [new Pin("Y", y.Id)], sourceLine, attrs);
        if (IsSigned(a) || IsSigned(b)) _signed.Add(y);
        return y;
    }

    // The nets whose values are signed (two's complement): objects that take negative values, negative integer
    // constants and what is computed from them. A narrower one widens with its sign bit (Widen).
    private readonly HashSet<Net> _signed = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether <paramref name="net"/> holds a signed (two's complement) value.</summary>
    public bool IsSigned(Net net) => _signed.Contains(net);

    /// <summary>Marks <paramref name="net"/> as a signed value (a negation of an integer).</summary>
    public void MarkSigned(Net net) => _signed.Add(net);

    /// <summary>A point to return to when a process cannot be synthesized (it becomes a black box).</summary>
    public readonly record struct Mark(int Cells, int Nets, int Diagnostics, int Objects);

    /// <summary>The netlist's size now.</summary>
    public Mark Checkpoint() => new(_cells.Count, _nets.Count, _diagnostics.Count, _byObjectOrder.Count);

    /// <summary>Drops every cell, net and diagnostic added after <paramref name="mark"/>.</summary>
    public void Rollback(Mark mark)
    {
        for (int i = mark.Nets; i < _nets.Count; i++) _netsByName.Remove(_nets[i].Name);
        // A net added after the mark belongs only to objects first seen after it.
        for (int i = mark.Objects; i < _byObjectOrder.Count; i++) _byObject.Remove(_byObjectOrder[i]);
        _byObjectOrder.RemoveRange(mark.Objects, _byObjectOrder.Count - mark.Objects);
        _nets.RemoveRange(mark.Nets, _nets.Count - mark.Nets);
        _cells.RemoveRange(mark.Cells, _cells.Count - mark.Cells);
        _diagnostics.RemoveRange(mark.Diagnostics, _diagnostics.Count - mark.Diagnostics);
    }

    /// <summary>
    /// Initializes a new builder bound to a specific entity name.
    /// </summary>
    /// <param name="entityName">VHDL entity name; used as the netlist label.</param>
    public SynthesisContext(string entityName, IrNames names)
    {
        EntityName = entityName;
        Names = names;
        _netsByName = new(names.Comparer);
        _undescribed = new(names.Comparer);
    }

    /// <summary>How the design's language compares its identifiers (G45).</summary>
    public IrNames Names { get; }

    private readonly IIrOperatorRules? _operators;

    /// <summary>
    /// The design's language's operator rules (v3.3.3 N4): result widths and the integer arithmetic constants fold with.
    /// Set by <see cref="Synthesizer"/> from the design's runtime; a context that only lowers primitives never reads them.
    /// </summary>
    /// <exception cref="InvalidOperationException">The context was built without them.</exception>
    public IIrOperatorRules Operators
    {
        get => _operators ?? throw new InvalidOperationException(
            $"the synthesis context of \"{EntityName}\" was built without its language's operator rules: {nameof(Synthesizer)} sets them from design.Runtime.Operators");
        init => _operators = value;
    }

    private readonly IrLogicSystem? _logic;

    /// <summary>
    /// The design's logic system (v3.3.3 N5): which characters of a constant are logic states. Set by <see cref="Synthesizer"/>
    /// from <see cref="IrDesign.Logic"/>; a context that only lowers primitives never reads it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The context was built without it.</exception>
    public IrLogicSystem Logic
    {
        get => _logic ?? throw new InvalidOperationException(
            $"the synthesis context of \"{EntityName}\" was built without its language's logic system: {nameof(Synthesizer)} sets it from design.Logic");
        init => _logic = value;
    }

    /// <summary>
    /// Returns the existing net for a signal name, creating it lazily as
    /// an internal net if it isn't a port or declared signal yet. Lookup
    /// is case-insensitive to match VHDL identifier rules.
    /// </summary>
    public Net GetOrCreateNet(string name, NetKind kind, int width, NetOrigin origin, string? sourceLine = null)
    {
        if (_netsByName.TryGetValue(name, out var existing))
            return existing;

        var net = new Net(
            Id: $"net_{_nets.Count}",
            Name: name,
            Kind: kind,
            Width: Math.Max(1, width),
            Origin: origin,
            SourceLine: sourceLine);
        _netsByName[name] = net;
        _nets.Add(net);
        return net;
    }

    /// <summary>
    /// A new internal net, named <c>_nK</c> (with <c>_L&lt;line&gt;</c> when it belongs to a
    /// group), so the schematic view can group cells by origin.
    /// </summary>
    public Net NewInternal(int width = 1, string? sourceLine = null)
    {
        string name = sourceLine != null
            ? $"_n{_internalCounter}_L{sourceLine}"
            : $"_n{_internalCounter}";
        _internalCounter++;
        return GetOrCreateNet(name, width > 1 ? NetKind.Bus : NetKind.Wire, width, NetOrigin.Internal, sourceLine);
    }

    /// <summary>
    /// The integer <paramref name="value"/> as a constant of <paramref name="width"/> bits, written as its bits
    /// (two's complement): the text "10" of a decimal ten would read as the bits 1 0 (L2, v3.2.7).
    /// </summary>
    public Net Integer(long value, int width)
    {
        width = Math.Max(1, width);
        string bits = Interpreter.Engine.Models.LogicVector.FromInteger(value, width);
        if (value >= 0) return Constant(bits, width);
        // Its own net: the same bits of a non-negative value widen with 0s.
        var net = ConstantNamed($"const_{bits}_signed", bits, width, null);
        _signed.Add(net);
        return net;
    }

    /// <summary>
    /// The constant value <paramref name="text"/> of <paramref name="s"/> at the object's width: an integer
    /// as its bits (<see cref="Integer"/>), anything else as written.
    /// </summary>
    public Net ObjectConstant(IrSignal s, string text)
    {
        text = text.Trim('"', '\'');
        return s.Type == IrTypeKind.Integer && long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out long n)
            ? Integer(n, SynthWidth.Of(s))
            : Constant(text, SynthWidth.Of(s));
    }

    /// <summary>
    /// <paramref name="value"/> at <paramref name="width"/> bits when it is narrower: a constant of bits padded
    /// (with its sign bit when the value is signed), any other net through a RESIZE cell.
    /// </summary>
    public Net Widen(Net value, int width, string? sourceLine = null)
    {
        if (value.Width >= width) return value;
        bool signed = IsSigned(value);
        if (value.Origin == NetOrigin.Constant && value.ConstValue is { } bits && bits.Length == value.Width && bits.All(c => c is '0' or '1'))
            return Constant(new string(signed ? bits[0] : '0', width - bits.Length) + bits, width);
        var y = NewInternal(width, sourceLine);
        AddCell(CellKind.RESIZE, [new Pin("A", value.Id)], [new Pin("Y", y.Id)], sourceLine,
            new Dictionary<string, string> { ["FromWidth"] = value.Width.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                             ["ToWidth"] = width.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                             ["Signed"] = signed ? "true" : "false" });
        if (signed) _signed.Add(y);
        return y;
    }

    /// <summary>
    /// Records a constant net (e.g. literal '0', "0101"). Reuses an
    /// existing constant of the same value to keep the diagram tidy.
    /// </summary>
    public Net Constant(string value, int width = 1, string? sourceLine = null) =>
        ConstantNamed($"const_{value.Replace("'", "").Replace("\"", "")}", value, width, sourceLine);

    private Net ConstantNamed(string name, string value, int width, string? sourceLine)
    {
        // One net per (value, width): the same text at another width is another constant.
        if (_netsByName.TryGetValue(name, out var existing) && existing.Width != Math.Max(1, width))
        {
            name = $"{name}_w{Math.Max(1, width)}";
            existing = _netsByName.GetValueOrDefault(name);
        }
        if (existing is not null)
            return existing;
        var net = new Net(
            Id: $"net_{_nets.Count}",
            Name: name,
            Kind: width > 1 ? NetKind.Bus : NetKind.Wire,
            Width: Math.Max(1, width),
            Origin: NetOrigin.Constant,
            SourceLine: sourceLine,
            ConstValue: value);
        _netsByName[name] = net;
        _nets.Add(net);
        return net;
    }

    /// <summary>
    /// Appends a logic cell (gate/MUX/DFF/etc.) to the netlist with a fresh
    /// monotonic id. Inputs and outputs are passed by reference and stored as
    /// supplied — the caller is responsible for wiring them to existing nets.
    /// </summary>
    /// <param name="kind">Cell kind from <see cref="CellKind"/>.</param>
    /// <param name="inputs">Input pins of the cell, in declaration order.</param>
    /// <param name="outputs">Output pins of the cell, in declaration order.</param>
    /// <param name="sourceLine">Optional VHDL source line that produced the cell; used by Naive grouping.</param>
    /// <param name="attrs">Optional cell-specific attribute dictionary (e.g. equality comparand).</param>
    /// <returns>The newly added <see cref="Cell"/>.</returns>
    public Cell AddCell(CellKind kind, IReadOnlyList<Pin> inputs, IReadOnlyList<Pin> outputs,
        string? sourceLine = null, IReadOnlyDictionary<string, string>? attrs = null)
    {
        if (_cells.Count >= MaxCells)
            throw new SynthesisBudgetExceeded($"more than {MaxCells} cells");
        var cell = new Cell(
            Id: $"c{_cellCounter++}",
            Kind: kind,
            Inputs: inputs,
            Outputs: outputs,
            SourceLine: sourceLine,
            Attrs: attrs);
        _cells.Add(cell);
        return cell;
    }

    /// <summary>
    /// Adds a diagnostic message (e.g. unsynthesizable construct, blackbox).
    /// Bubbled up to the final <see cref="Netlist"/> so the schematic viewer
    /// can show banners and the user can act on them. Severity defaults to
    /// <see cref="DiagnosticSeverity.Warning"/> so existing call sites keep
    /// their prior behaviour; covered-path fall-backs pass
    /// <see cref="DiagnosticSeverity.Info"/> explicitly.
    /// </summary>
    /// <param name="kind">Diagnostic kind label, e.g. <c>"BlackboxProcess"</c>.</param>
    /// <param name="message">Human-readable explanation.</param>
    /// <param name="sourceLine">Optional source line associated with the diagnostic.</param>
    /// <param name="severity">Info / Warning / Error; see <see cref="DiagnosticSeverity"/>.</param>
    public void AddDiagnostic(string kind, string message, string? sourceLine = null,
        DiagnosticSeverity severity = DiagnosticSeverity.Warning)
    {
        // Once per site: a construct drawn again (a condition read by two branches) says the same thing once (rule 25, v3.2.7 L8).
        var diagnostic = new Diagnostic(kind, message, sourceLine, severity);
        if (!_diagnostics.Contains(diagnostic)) _diagnostics.Add(diagnostic);
    }

    /// <summary>
    /// Freezes the accumulated state into an immutable <see cref="Netlist"/>
    /// suitable for layout, rendering, and export. After this call the
    /// context should be discarded — callers wanting to mutate further must
    /// build a new context.
    /// </summary>
    /// <returns>A fully populated, immutable netlist.</returns>
    public Netlist Build()
        => new(EntityName, _ports, _nets, _cells, _diagnostics) { Names = Names };
}
