using System.Globalization;
using System.Numerics;

namespace Interpreter.Synthesis;

/// <summary>The LUTs of a netlist by where they come from (v3.2.6 L0: <c>SimulatorBench lutcheck --why</c>).</summary>
/// <param name="Logic">Combinational logic packed into k-input LUTs.</param>
/// <param name="Inverters">Inverted inputs of a register or a port that no LUT absorbs (one LUT per distinct bit).</param>
/// <param name="Carry">Adders and subtractors on the carry chain: one LUT per bit some reader needs.</param>
/// <param name="Arithmetic">Multipliers, dividers and powers built from LUTs (a fabric without hard multipliers).</param>
/// <param name="Memory">Word decoding of memories kept in registers (the words themselves load through clock enables).</param>
public sealed record LutEstimate(int Logic, int Inverters, int Carry, int Arithmetic, int Memory)
{
    /// <summary>All the LUTs.</summary>
    public int Total => Logic + Inverters + Carry + Arithmetic + Memory;

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"logic={Logic} inv={Inverters} carry={Carry} arith={Arithmetic} memory={Memory}");
}

/// <summary>
/// Look-up tables a netlist takes once its logic is packed into the LUTs of a fabric (v3.2.5 G, remade in
/// v3.2.6 L against yosys <c>synth_ice40</c>): the estimate of resources, not a placement. It follows what a
/// technology mapper does, step by step:
/// <list type="number">
/// <item><b>Simplify</b> each output bit of a logic cell (bitwise gates, multiplexers, comparisons, variable
/// shifts, small ROMs, reads of an element chosen while running): constants fold, a gate left with one input is
/// a wire or an inverter, a multiplexer of two constants is its selector.</item>
/// <item><b>Keep only what is observed</b> (as <c>opt_clean</c>): from the output ports back through logic,
/// registers and memories; logic nobody reads takes no LUT.</item>
/// <item><b>Registers</b> absorb their clock enable (<c>q &lt;= d when en else q</c>) and one reset or set to a
/// constant, when the fabric's flip-flops have those inputs.</item>
/// <item><b>Adders</b> ride the carry chain: one LUT per result bit up to the highest bit something reads (as
/// <c>wreduce</c>), and only those bits of their operands are needed. A sum bit read by a single LUT is a
/// three-input XOR that LUT can absorb (at most one carry input per LUT).</item>
/// <item><b>Comparisons and decoders</b>: an equality of equal widths is a balanced tree of per-bit literals; a
/// chain of constants chosen by comparisons of one selector with distinct constants (a decoder, an encoder) is the
/// OR of the comparisons its outputs share; a selector reads only the ⌈log2 entries⌉ bits that choose.</item>
/// <item><b>Logic</b> is covered with k-feasible cuts: each bit enumerates the cuts of at most k inputs that merge
/// the cuts of its inputs (priority cuts), the one with the least area flow is chosen, and the LUTs are the bits
/// a register, a port, a memory or another chosen cut still reads. A function of more inputs than k is a tree:
/// ⌈(n−1)/(k−1)⌉ LUTs for a gate, the multiplexer and ROM sizes below for those.</item>
/// <item><b>Multipliers</b> without hard multipliers are arrays of partial products and carry adders; with
/// them, DSP blocks (no LUT).</item>
/// <item><b>Memories</b> with registered reads go to block RAM (no LUT for the array); others are registers
/// loaded through clock enables, with one decoder per word and a multiplexer per read bit.</item>
/// </list>
/// The fabric (<see cref="FabricProfile"/>) gives k and what the flip-flops, the carry chain, block RAM and DSP
/// blocks absorb.
/// </summary>
internal sealed class LutMapper
{
    // Priority cuts kept per bit: enough for the area flow to find shared supports (a selector reused by a
    // chain of multiplexers), small enough to keep the enumeration linear.
    private const int CutsPerBit = 8;

    // A net wider than this is not traced bit by bit (a register file of millions of bits): a logic cell that
    // wide counts one LUT per output bit.
    private const int WideNet = 1 << 16;

    private readonly record struct Bit(int Net, int Index)
    {
        public bool IsConstant => Net == -1;   // logic nodes take keys below -1
    }

    private static readonly Bit Zero = new(-1, 0), One = new(-1, 1), Unknown = new(-1, 2);

    // A bit as some reader sees it: a constant, or a bit (a leaf or a logic node) maybe inverted.
    private readonly record struct Lit(Bit Bit, bool Inverted)
    {
        public bool IsConstant => Bit.IsConstant;
        public Lit Not() => Bit == Zero ? new(One, false) : Bit == One ? new(Zero, false) : Bit == Unknown ? this : new(Bit, !Inverted);
    }

    private enum NodeKind { Gate, Mux, Rom }

    // A logic bit after simplification: its distinct non-constant inputs and how a wide one decomposes.
    private sealed class Node(Bit[] fanin, NodeKind kind, int data)
    {
        public Bit[] Fanin { get; } = fanin;
        public NodeKind Kind { get; } = kind;
        public int Data { get; } = data;   // Mux: data inputs; Rom: selector bits
        public int Refs;                   // readers (other nodes and roots): the area flow's divisor
        public List<Cut>? Cuts;
        public double Flow;
        public bool? IsWide;               // more inputs than a LUT, and more leaves too (null: not yet known)
        public Bit[]? Leaves;              // a node of more inputs than a LUT whose leaves fit one
    }

    private sealed record Cut(Bit[] Leaves, double Flow);

    private readonly FabricProfile _fabric;
    private readonly int _k;
    private readonly Dictionary<string, int> _number = new(StringComparer.Ordinal);
    private readonly List<int> _width = [];
    private readonly List<string> _name = [];
    private readonly List<sbyte[]?> _constant = [];   // per bit: 0, 1, or -1 (not a 0/1 constant); null: not constant
    private readonly List<Cell?> _driver = [];
    private readonly HashSet<int> _undefined = [];   // constants wholly undefined (SynthesisContext.IsUndefined)
    private readonly Dictionary<string, List<int>> _parts;
    private readonly Dictionary<(int Whole, int Index), Bit> _partOf = [];   // bit i of a signal driven on its own net
    private readonly HashSet<string> _bram;
    private readonly Interpreter.Ir.IrNames _names;   // the language's rule for net names and memory sources (G45)
    private readonly HashSet<int> _chained = [];   // nets a multiplexer reads as its D0 (the rest of a chain)
    private readonly Dictionary<Bit, Bit> _alias = [];
    private readonly Dictionary<Bit, Lit> _lit = [];
    private readonly Dictionary<Bit, Node> _nodes = [];
    private readonly Dictionary<string, Bit> _shapes = new(StringComparer.Ordinal);
    private readonly HashSet<Bit> _building = [];

    // Discovery (what is observed): the bits that must be produced, the cells reached and their state.
    private readonly List<Lit> _roots = [];
    private readonly HashSet<Bit> _seen = [];
    private readonly Stack<Bit> _visit = new();
    private readonly HashSet<Cell> _active = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Cell, int> _need = new(ReferenceEqualityComparer.Instance);   // highest result bit read
    private readonly Dictionary<Cell, HashSet<int>> _read = new(ReferenceEqualityComparer.Instance);   // result bits read
    private readonly HashSet<int> _partsDone = [];
    private int _wideLogic;   // LUTs of logic cells too wide to trace (one per output bit)

    // The logic a black-box process leaves drawn but unconnected (its body as far as synthesis got): its estimate.
    private readonly List<int> _blackBoxBody = [];

    private LutMapper(Netlist netlist, FabricProfile fabric)
    {
        if (fabric.LutInputs < 2)
            throw new ArgumentOutOfRangeException(nameof(fabric), $"a LUT needs at least 2 inputs (the profile of {fabric.Family} says {fabric.LutInputs})");
        _fabric = fabric;
        _k = fabric.LutInputs;
        _names = netlist.Names;
        _parts = new(_names.Comparer);
        _bram = new(_names.Comparer);
        // An enumeration literal (a name as constant) is encoded by its order among the names of its width: the
        // netlist does not keep the type, and distinct codes are what the logic needs (GHDL uses the position).
        var symbols = new Dictionary<(int, string), int>();
        foreach (var n in netlist.Nets)
        {
            int id = Number(n.Id, n.Width, n.Name);
            if (n.Origin != NetOrigin.Constant) continue;
            _constant[id] = ConstantBits(n.ConstValue, _width[id]);
            if (SynthesisContext.IsUndefined(n)) _undefined.Add(id);
            if (IsSymbol(n.ConstValue))
            {
                var key = (_width[id], n.ConstValue!.Trim().ToLowerInvariant());
                if (!symbols.TryGetValue(key, out int code)) symbols[key] = code = symbols.Count(s => s.Key.Item1 == _width[id]);
                _constant[id] = ConstantBits(code.ToString(CultureInfo.InvariantCulture), _width[id]);
            }
        }
        var merged = MergeIdentical(netlist);
        foreach (var cell in netlist.Cells)
            if (!merged.Contains(cell))
                foreach (var o in cell.Outputs) _driver[N(o.NetId)] = cell;
        // An internal net nothing drives (a selected assignment with no choice left: no `others`) has no value: a don't-care.
        foreach (var n in netlist.Nets)
            if (n.Origin == NetOrigin.Internal && N(n.Id) is int id && _driver[id] is null && _constant[id] is null)
                _constant[id] = Enumerable.Repeat((sbyte)-1, _width[id]).ToArray();
        var read = netlist.Cells.SelectMany(c => c.Inputs).Select(p => p.NetId).ToHashSet(StringComparer.Ordinal);
        // A part of a signal driven on its own net (`y(0) <= …` drives "y_idx_0") is read through the signal.
        var byName = new Dictionary<string, int>(_names.Comparer);
        foreach (var n in netlist.Nets)
            if (_driver[N(n.Id)] is null) byName.TryAdd(n.Name, N(n.Id));
        foreach (var n in netlist.Nets)
        {
            if (BaseName(n.Name) is not { } whole) continue;
            if (!read.Contains(n.Id))
            {
                if (!_parts.TryGetValue(whole, out var list)) _parts[whole] = list = [];
                list.Add(N(n.Id));
            }
            if (PartIndex(n.Name) is int index && byName.TryGetValue(whole, out int wholeNet))
            {
                // A bit of a vector, or an element of an array (the index-th group of the part's bits).
                int part = N(n.Id), w = W(part), elements = Math.Max(1, W(wholeNet) / w), at = w == 1 ? index : (index % elements + elements) % elements;
                for (int j = 0; j < w && at * w + j < W(wholeNet); j++) _partOf.TryAdd((wholeNet, at * w + j), new Bit(part, j));
            }
        }
        FindBlockRams(netlist);
        foreach (var c in netlist.Cells)
            if (c.Kind == CellKind.MUX && c.Inputs.FirstOrDefault(p => p.Name == "D0") is { } d0) _chained.Add(Plain(N(d0.NetId)));
        if (netlist.Cells.Any(c => c.Kind == CellKind.BLACKBOX_PROCESS))
            foreach (var n in netlist.Nets)
                if (!read.Contains(n.Id) && _driver[N(n.Id)] is { } d && d.Kind is not (CellKind.BLACKBOX_PROCESS or CellKind.BLACKBOX_COMPONENT or CellKind.DFF))
                    _blackBoxBody.Add(N(n.Id));
    }

    /// <summary>The LUTs of <paramref name="netlist"/> on <paramref name="fabric"/> (default <see cref="FabricProfile.Default"/>).</summary>
    public static int Count(Netlist netlist, FabricProfile? fabric = null) => Estimate(netlist, fabric).Total;

    /// <summary>The LUTs of <paramref name="netlist"/> on <paramref name="fabric"/>, by where they come from.</summary>
    public static LutEstimate Estimate(Netlist netlist, FabricProfile? fabric = null)
    {
        fabric ??= FabricProfile.Default;
        // A netlist does not change once built: the self and hierarchical estimates of a design (and the
        // flip-flop oracle) share one mapping per fabric.
        var known = Counted.GetOrCreateValue(netlist);
        lock (known)
            if (known.TryGetValue(fabric, out var estimate)) return estimate;
        LutEstimate result = default!;
        // Long chains of logic (a case of hundreds of choices) recurse deep: map on a thread with room for it.
        // State registers one-hot, as synth_ice40 recodes them (the netlist itself keeps its encoding: FsmRecode).
        var thread = new Thread(() => { var mapped = FsmRecode.OneHot(netlist); result = new LutMapper(mapped, fabric).Map(mapped); }, 256 * 1024 * 1024);
        thread.Start();
        thread.Join();
        lock (known) known[fabric] = result;
        return result;
    }

    // One estimate per netlist and fabric. Safe across threads (v3.2.7 C7b): the dictionary is read and written under
    // its own lock, and the mapping is deterministic, so two threads that both map a netlist store the same estimate.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Netlist, Dictionary<FabricProfile, LutEstimate>> Counted = new();

    private LutEstimate Map(Netlist netlist)
    {
        foreach (var port in netlist.Ports.Where(p => p.Direction != PortDir.In)) RequireNet(N(port.NetId));
        foreach (var net in _blackBoxBody) RequireNet(net);
        Drain();
        int carry = 0, arithmetic = 0, memory = 0;
        foreach (var cell in _active)
            switch (cell.Kind)
            {
                case CellKind.ADD or CellKind.SUB:
                    carry += CarryLuts(cell);
                    break;
                case CellKind.MUL or CellKind.POW or CellKind.DIV or CellKind.MOD when _fabric.DspWidth == 0:
                    arithmetic += ArrayLuts(cell);
                    break;
                case CellKind.RAM_WRITE when !IsBram(cell):
                    memory += WordDecoders(cell);
                    break;
            }
        var (logic, sums, inverters) = Cover();
        logic += _wideLogic;
        carry += sums;
        return new LutEstimate(logic, inverters, carry, arithmetic, memory);
    }

    // ---- nets and wiring ------------------------------------------------------------------------------

    private int Number(string id, int width, string name)
    {
        if (_number.TryGetValue(id, out int n)) return n;
        n = _width.Count;
        _number[id] = n;
        _width.Add(Math.Max(1, width));
        _name.Add(name);
        _constant.Add(null);
        _driver.Add(null);
        return n;
    }

    // A pin may name a net the netlist does not list: it counts as a one-bit net with no driver.
    private int N(string id) => _number.TryGetValue(_same.GetValueOrDefault(id, id), out int n) ? n : Number(id, 1, id);

    // A net whose driver repeats another cell (same kind, attributes and inputs) → that cell's output net.
    private readonly Dictionary<string, string> _same = new(StringComparer.Ordinal);

    /// <summary>
    /// yosys's <c>opt_merge</c>: a combinational cell with the kind, attributes and inputs of one before it gives the same
    /// value, so its outputs are that cell's (three calls of a function with the same argument are one circuit). Only
    /// cells whose outputs are internal nets; registers, memories and black boxes keep their own. The cells merged away.
    /// </summary>
    private HashSet<Cell> MergeIdentical(Netlist netlist)
    {
        var internalNets = netlist.Nets.Where(n => n.Origin == NetOrigin.Internal).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var driver = netlist.DriverByNet(cell => cell.Outputs.Count > 0 && Mergeable(cell.Kind) && cell.Outputs.All(o => internalNets.Contains(o.NetId)));
        var merged = new HashSet<Cell>(ReferenceEqualityComparer.Instance);
        var seen = new Dictionary<string, Cell>(StringComparer.Ordinal);
        var done = new HashSet<Cell>(ReferenceEqualityComparer.Instance);   // keyed (or on the way: a loop keeps its nets)

        // The net that stands for id once its driver's inputs are merged (inputs first: one pass, whatever the cell order).
        string Canonical(string id)
        {
            if (_same.TryGetValue(id, out var to)) return to;
            if (driver.TryGetValue(id, out var cell) && done.Add(cell))
            {
                string key = KeyOf(cell, cell.Inputs.Select(p => Canonical(p.NetId)));
                if (seen.TryGetValue(key, out var first))
                {
                    for (int i = 0; i < cell.Outputs.Count; i++) _same[cell.Outputs[i].NetId] = first.Outputs[i].NetId;
                    merged.Add(cell);
                }
                else seen[key] = cell;
            }
            return _same.GetValueOrDefault(id, id);
        }

        foreach (var cell in netlist.Cells)
            foreach (var o in cell.Outputs) Canonical(o.NetId);
        return merged;
    }

    private string KeyOf(Cell cell, IEnumerable<string> inputs) =>
        $"{cell.Kind}|{(cell.Attrs is { } a ? string.Join(';', a.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}")) : "")}|"
        + string.Join(',', cell.Inputs.Zip(inputs, (p, id) => $"{p.Name}={id}"))
        + "|" + string.Join(',', cell.Outputs.Select(o => W(_number[o.NetId])));

    private static bool Mergeable(CellKind kind) =>
        kind is not (CellKind.DFF or CellKind.RAM_READ or CellKind.RAM_WRITE or CellKind.BLACKBOX_PROCESS or CellKind.BLACKBOX_COMPONENT
            or CellKind.EDGE_DETECT or CellKind.LAST_VALUE or CellKind.STABLE or CellKind.CONST);

    private int W(int net) => _width[net];

    private Bit In(Cell cell, string pin, int index) =>
        cell.Inputs.FirstOrDefault(p => p.Name == pin) is { } p ? new Bit(N(p.NetId), index) : Unknown;

    private int WidthOf(Cell cell, string pin) => cell.Inputs.FirstOrDefault(p => p.Name == pin) is { } p ? W(N(p.NetId)) : 0;

    // The bit a part net names: "y_idx_3" or "y(3)" (a bit counted from 0); null for a slice or a field.
    private static int? PartIndex(string name)
    {
        int idx = name.IndexOf("_idx_", StringComparison.Ordinal);
        string? digits = idx > 0 ? name[(idx + 5)..] : name.EndsWith(')') && name.IndexOf('(', StringComparison.Ordinal) is int p and > 0 ? name[(p + 1)..^1] : null;
        return digits is not null && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int i) ? i : null;
    }

    private static string? BaseName(string name)
    {
        int idx = name.IndexOf("_idx_", StringComparison.Ordinal);
        if (idx > 0) return name[..idx];
        int paren = name.IndexOf('(', StringComparison.Ordinal);
        return paren > 0 && name.EndsWith(')') ? name[..paren] : null;
    }

    // A name (an enumeration literal), not a number, a bit string, a boolean or a placeholder ("@…", "UserFunction-…").
    private static bool IsSymbol(string? text) =>
        text is { Length: > 0 } t && char.IsLetter(t.Trim()[0]) && t.Trim().All(c => char.IsLetterOrDigit(c) || c == '_')
        && !t.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) && !t.Trim().Equals("false", StringComparison.OrdinalIgnoreCase)
        && !t.StartsWith("UserFunction", StringComparison.Ordinal);

    /// <summary>The bits of a constant as written (a bit string or an integer), least significant first.</summary>
    private static sbyte[] ConstantBits(string? text, int width)
    {
        var bits = new sbyte[width];
        string v = (text ?? "").Trim().Trim('"', '\'');
        if (v.Length > 0 && v.All(c => c is '0' or '1') && (v.Length == width || v.Length > 1 || width == 1))
        {
            for (int i = 0; i < width; i++) bits[i] = (sbyte)(i < v.Length ? v[v.Length - 1 - i] - '0' : 0);
            return bits;
        }
        if (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            bits[0] = (sbyte)(v.Length == 4 ? 1 : 0);
            return bits;
        }
        if (BigInteger.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            for (int i = 0; i < width; i++) bits[i] = (sbyte)((number >> i) & 1);
            return bits;
        }
        Array.Fill(bits, (sbyte)-1);   // 'U', 'X', 'Z', '-', a name: no 0/1 value
        return bits;
    }

    private bool IsWiring(Cell cell) =>
        cell.Kind is CellKind.BUF or CellKind.CONCAT or CellKind.CONST or CellKind.TO_INTEGER or CellKind.TO_VECTOR or CellKind.RESIZE
        || ShiftAmount(cell) is not null || DivisorShift(cell) is not null || DefinedInput(cell) is not null;

    /// <summary>
    /// The input a multiplexer passes when its other one is wholly undefined (yosys's <c>opt_expr -mux_undef</c>, v3.2.7 L4: the
    /// default the case on a state register keeps drawn, <see cref="SynthesisContext.Mux"/>), or null for any other cell.
    /// </summary>
    private Pin? DefinedInput(Cell cell)
    {
        if (cell.Kind != CellKind.MUX) return null;
        Pin? d0 = cell.Inputs.FirstOrDefault(p => p.Name == "D0"), d1 = cell.Inputs.FirstOrDefault(p => p.Name == "D1");
        return d0 is null || d1 is null ? null : _undefined.Contains(N(d0.NetId)) ? d1 : _undefined.Contains(N(d1.NetId)) ? d0 : null;
    }

    /// <summary>
    /// k when <paramref name="cell"/> divides by the constant 2^k and is wiring (L2/L3, v3.2.7), as <c>ghdl synth</c>
    /// hands it to yosys: <c>x mod 2^k</c> is always x's low k bits (VHDL's <c>mod</c> takes the divisor's sign, so in
    /// two's complement it is the low bits whatever x's sign: GHDL emits an extract). <c>x / 2^k</c> is x's bits from k
    /// up, and <c>x rem 2^k</c> its low k bits, when x is unsigned or its sign bit is a constant 0 — through wiring
    /// (GHDL's <c>uext</c>) or above the carry out of a sum of zero-extended operands (yosys's <c>wreduce</c> gives an
    /// <c>$add</c> max(a, b) + 1 bits). Otherwise GHDL emits a signed divider (<c>sdiv</c>, rounding toward zero) and yosys keeps it.
    /// </summary>
    private static bool IsZero(Lit l) => l.Bit == Zero && !l.Inverted || l.Bit == One && l.Inverted;

    private int? DivisorShift(Cell cell)
    {
        if (cell.Kind is not (CellKind.DIV or CellKind.MOD)) return null;
        if (cell.Inputs.FirstOrDefault(p => p.Name == "A") is not { } a || cell.Inputs.FirstOrDefault(p => p.Name == "B") is not { } b) return null;
        if (ConstantValue(N(b.NetId)) is not { } d || d <= 0 || !d.IsPowerOfTwo) return null;
        int an = N(a.NetId);
        bool floorMod = cell.Kind == CellKind.MOD && cell.Attrs?.GetValueOrDefault("Op") == "mod";
        if (!floorMod && cell.Attrs?.GetValueOrDefault("Signed") == "true" && !IsZero(Literal(new Bit(an, W(an) - 1)))) return null;
        return (int)(d.GetBitLength() - 1);
    }

    private long? ShiftAmount(Cell cell)
    {
        if (cell.Kind is not (CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR)) return null;
        if (cell.Inputs.FirstOrDefault(p => p.Name == "N") is not { } n || _constant[N(n.NetId)] is not { } bits || bits.Any(b => b < 0)) return null;
        long v = 0;
        for (int i = Math.Min(bits.Length, 62) - 1; i >= 0; i--) v = (v << 1) | (long)bits[i];
        return v;
    }

    /// <summary>The bit that really drives <paramref name="bit"/>, through wiring; a constant bit is <see cref="Zero"/>, <see cref="One"/> or <see cref="Unknown"/>.</summary>
    private Bit Resolve(Bit bit)
    {
        if (bit.IsConstant) return bit;
        if (_alias.TryGetValue(bit, out var known)) return known;
        var path = new List<Bit>();
        var onPath = new HashSet<Bit>();
        var current = bit;
        while (!current.IsConstant && onPath.Add(current))
        {
            if (_constant[current.Net] is { } bits)
            {
                current = current.Index >= bits.Length ? Zero : bits[current.Index] switch { 0 => Zero, 1 => One, _ => Unknown };
                break;
            }
            if (current != bit && _alias.TryGetValue(current, out var shortcut)) { current = shortcut; break; }
            if (_driver[current.Net] is null && _partOf.TryGetValue((current.Net, current.Index), out var part))
            {
                path.Add(current);
                current = part;
                continue;
            }
            if (_driver[current.Net] is { Kind: CellKind.BUF } insert && insert.Attrs?.GetValueOrDefault("Op") == "insert"
                && InsertTable(current.Net) is { } table && current.Index < table.Length)
            {
                path.Add(current);
                current = table[current.Index];
                continue;
            }
            if (_driver[current.Net] is not { } cell || !IsWiring(cell) || MapThrough(cell, current) is not { } next) break;
            path.Add(current);
            current = next;
        }
        foreach (var b in path) _alias[b] = current;
        _alias[bit] = current;
        return current;
    }

    private readonly Dictionary<int, Bit[]?> _inserts = [];

    /// <summary>
    /// Where each bit of a chain of element writes comes from (<c>d(i) &lt;= …</c> drawn as one insert per element,
    /// thousands deep in a delay line): the first insert down the chain that covers the bit, else the chain's
    /// bottom. Built once per chain, so a bit is not found by walking the chain; null when a range is unknown.
    /// </summary>
    private Bit[]? InsertTable(int net)
    {
        if (_inserts.TryGetValue(net, out var known)) return known;
        int width = W(net);
        var table = new Bit[width];
        var set = new bool[width];
        int current = net;
        for (int guard = 0; guard < 1 << 20; guard++)
        {
            if (_driver[current] is not { Kind: CellKind.BUF } cell || cell.Attrs?.GetValueOrDefault("Op") != "insert") break;
            var a = cell.Inputs.FirstOrDefault(p => p.Name == "A");
            var b = cell.Inputs.FirstOrDefault(p => p.Name == "B");
            if (a is null || b is null) return _inserts[net] = null;
            int bn = N(b.NetId);
            if (Range(cell, width) is not var (high, low)) return _inserts[net] = null;
            for (int k = low; k <= high && k < width; k++)
                if (!set[k]) { table[k] = new Bit(bn, Math.Min(k - low, W(bn) - 1)); set[k] = true; }
            current = N(a.NetId);
        }
        for (int k = 0; k < width; k++)
            if (!set[k]) table[k] = k < W(current) ? new Bit(current, k) : Zero;
        return _inserts[net] = table;
    }

    /// <summary>The input bit the wiring cell <paramref name="cell"/> puts on output bit <paramref name="bit"/>; null when unknown.</summary>
    private Bit? MapThrough(Cell cell, Bit bit)
    {
        var a = cell.Inputs.FirstOrDefault(p => p.Name == "A");
        var b = cell.Inputs.FirstOrDefault(p => p.Name == "B");
        int an = a is null ? -1 : N(a.NetId), bn = b is null ? -1 : N(b.NetId);
        string? op = cell.Attrs?.GetValueOrDefault("Op");
        switch (cell.Kind)
        {
            case CellKind.CONST:
                return Unknown;
            case CellKind.MUX when DefinedInput(cell) is { } defined:
                return bit.Index < W(N(defined.NetId)) ? new Bit(N(defined.NetId), bit.Index) : Zero;
            case CellKind.MOD when an >= 0 && DivisorShift(cell) is int k:
                return bit.Index < k && bit.Index < W(an) ? new Bit(an, bit.Index) : Zero;
            case CellKind.DIV when an >= 0 && DivisorShift(cell) is int k:
                return bit.Index + k < W(an) ? new Bit(an, bit.Index + k) : Zero;
            case CellKind.CONCAT when an >= 0 && bn >= 0:
                int wb = W(bn);
                return bit.Index < wb ? new Bit(bn, bit.Index) : bit.Index - wb < W(an) ? new Bit(an, bit.Index - wb) : Zero;
            case CellKind.BUF when op == "slice" && an >= 0 && Range(cell, W(an)) is var (_, low):
                return low + bit.Index < W(an) ? new Bit(an, low + bit.Index) : Zero;
            case CellKind.BUF when op == "insert" && an >= 0 && bn >= 0 && Range(cell, W(an)) is var (high, low):
                return bit.Index >= low && bit.Index <= high ? new Bit(bn, Math.Min(bit.Index - low, W(bn) - 1)) : new Bit(an, bit.Index);
            case CellKind.BUF when op is null or "&" && cell.Inputs.Count == 1 && an >= 0:
                return bit.Index < W(an) ? new Bit(an, bit.Index) : Zero;
            case CellKind.TO_INTEGER or CellKind.TO_VECTOR or CellKind.RESIZE when cell.Inputs.Count > 0:
            {
                int first = N(cell.Inputs[0].NetId);
                if (bit.Index < W(first)) return new Bit(first, bit.Index);
                // Beyond the source: the sign bit of a signed value, else 0.
                return cell.Attrs?.GetValueOrDefault("Signed") == "true" ? new Bit(first, W(first) - 1) : Zero;
            }
            case CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR when an >= 0 && ShiftAmount(cell) is long n:
            {
                int width = W(an), amount = (int)Math.Clamp(n, 0, width);
                int from = cell.Kind switch
                {
                    CellKind.SHL => bit.Index - amount,
                    CellKind.SHR => bit.Index + amount,
                    CellKind.ROL => ((bit.Index - amount) % width + width) % width,
                    _ => (bit.Index + amount) % width,
                };
                if (from >= 0 && from < width) return new Bit(an, from);
                // An arithmetic right shift fills with the sign bit; any other fill is 0.
                return cell.Kind == CellKind.SHR && cell.Attrs?.GetValueOrDefault("Signed") == "true" ? new Bit(an, width - 1) : Zero;
            }
            default:
                return null;
        }
    }

    // `Range` = "high:low" or one index; other selector forms (fields, nested indexes) are unknown.
    /// <summary>
    /// The bits of a <paramref name="whole"/>-bit value a slice or an insert covers. Its <c>Range</c> is written as the
    /// source does: bits of a vector (<c>7:4</c>, <c>3</c>); with <c>Element</c>, one element of an array, the index-th
    /// group of that many bits (the index taken modulo the elements, so an array that does not start at 0 keeps its
    /// elements apart).
    /// </summary>
    private static (int High, int Low)? Range(Cell cell, int whole)
    {
        string? r = cell.Attrs?.GetValueOrDefault("Bits") ?? cell.Attrs?.GetValueOrDefault("Range");   // Bits: a nested word, flat
        if (ParseBits(r) is not var (h, l)) return null;
        if (!int.TryParse(cell.Attrs!.GetValueOrDefault("Element"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int element)
            || element <= 1 || whole < element)
            return (Math.Max(h, l), Math.Min(h, l));
        int elements = whole / element, at = (h % elements + elements) % elements;
        return (at * element + element - 1, at * element);
    }

    /// <summary>A net seen through plain buffers (same bits): to recognise a register's own output.</summary>
    private int Plain(int net)
    {
        for (int guard = 0; guard < 64 && _driver[net] is { Kind: CellKind.BUF } cell && cell.Inputs.Count == 1
             && cell.Attrs?.GetValueOrDefault("Op") is null && W(N(cell.Inputs[0].NetId)) == W(net); guard++)
            net = N(cell.Inputs[0].NetId);
        return net;
    }

    private bool IsConstantNet(string netId) => _constant[Plain(N(netId))] is not null;

    /// <summary>
    /// A flip-flop's input once its reset or set to a constant is the flip-flop's own pin (<c>if rst then q &lt;= c
    /// else …</c> at the top, for this bit — a reset loop that clears each word of an array is one per bit too): the
    /// other branch; the input itself when the fabric has no reset pin or there is none.
    /// </summary>
    private Bit Unreset(Bit raw)
    {
        var b = Resolve(raw);
        if (!_fabric.FfReset || b.IsConstant || _driver[b.Net] is not { Kind: CellKind.MUX } mux || WidthOf(mux, "S") != 1) return raw;
        int w1 = WidthOf(mux, "D1"), w0 = WidthOf(mux, "D0");
        var d1 = In(mux, "D1", w1 == 1 ? 0 : Math.Min(b.Index, w1 - 1));
        var d0 = In(mux, "D0", w0 == 1 ? 0 : Math.Min(b.Index, w0 - 1));
        bool c1 = Literal(d1).IsConstant, c0 = Literal(d0).IsConstant;
        if (c1 == c0) return raw;
        Require(In(mux, "S", 0));
        return c1 ? d0 : d1;
    }

    // ---- memories -------------------------------------------------------------------------------------

    /// <summary>
    /// The memories that go to block RAM: a memory register (written by a computed index alone) at least as big as
    /// the fabric's smallest block RAM, whose every read is loaded into a register (block RAM reads are registered).
    /// </summary>
    private void FindBlockRams(Netlist netlist)
    {
        if (_fabric.BramBits <= 0) return;
        var readers = netlist.ReadersByNet();
        foreach (var dff in netlist.Cells.Where(c => c.Kind == CellKind.DFF && c.Attrs?.GetValueOrDefault("Memory") == "true"))
        {
            if (dff.Attrs!.GetValueOrDefault("Source") is not { } source || dff.Outputs.Count == 0) continue;
            if (W(N(dff.Outputs[0].NetId)) < _fabric.MinBramBits) continue;
            var reads = netlist.Cells.Where(c => c.Kind == CellKind.RAM_READ
                && _names.Same(c.Attrs?.GetValueOrDefault("Source"), source)).ToList();
            bool registered = reads.All(r => r.Outputs.Count > 0
                && readers.GetValueOrDefault(r.Outputs[0].NetId) is { Count: > 0 } rs
                && rs.All(x => x.Kind == CellKind.DFF && x.Inputs.Any(p => p.Name == "D" && p.NetId == r.Outputs[0].NetId)));
            if (registered || !_fabric.BramSyncReadOnly) _bram.Add(source);
        }
    }

    private bool IsBram(Cell cell) => cell.Attrs?.GetValueOrDefault("Source") is { } s && _bram.Contains(s);

    private int Words(Cell cell)
    {
        if (int.TryParse(cell.Attrs?.GetValueOrDefault("N"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0) return n;
        int element = int.TryParse(cell.Attrs?.GetValueOrDefault("Element"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int e) && e > 0 ? e : 1;
        int whole = WidthOf(cell, cell.Kind == CellKind.RAM_WRITE ? "MemIn" : "Src");
        return Math.Max(1, whole / element);
    }

    // A memory in registers: each word loads through its flip-flops' clock enable, from one decoder of the
    // address and the write enable per word.
    private int WordDecoders(Cell cell) => Decoder(Words(cell), SelectorBits(cell));

    /// <summary>
    /// A decoder of <paramref name="bits"/> address bits and an enable into <paramref name="words"/> outputs: one LUT
    /// per output reads the low k−1 bits and one predecoded signal of the high bits and the enable, which a smaller
    /// decoder makes (shared by the outputs; as ABC factors a word-enable decoder).
    /// </summary>
    private int Decoder(int words, int bits)
    {
        if (bits + 1 <= _k) return words;
        int high = bits - (_k - 1);
        return words + Decoder(Math.Min(words, high >= 30 ? int.MaxValue : 1 << high), high);
    }

    private int SelectorBits(Cell cell)
    {
        var sel = cell.Inputs.FirstOrDefault(p => p.Name == "Sel");
        return sel is null ? 0 : SelectorLeaves(N(sel.NetId), Words(cell)).Count;
    }

    /// <summary>
    /// The bits an index of <paramref name="entries"/> entries really depends on: only its low ⌈log2 entries⌉ bits
    /// (an index beyond the entries reads nothing: a don't-care, as yosys's <c>$shiftx</c>); an integer index computed
    /// from a vector (<c>to_int(addr)</c>) folds to the vector's bits; a bit that is logic counts as itself when its
    /// support is wide.
    /// </summary>
    private List<Bit> SelectorLeaves(int net, int entries)
    {
        var leaves = new HashSet<Bit>();
        foreach (var b in AllBits(net).Take(SelectorWidth(entries)))
        {
            var lit = Literal(b);
            if (lit.IsConstant) continue;
            if (Support(lit) is { } support) leaves.UnionWith(support);
            else leaves.Add(lit.Bit);
        }
        return [.. leaves];
    }

    // ---- simplification -------------------------------------------------------------------------------

    private bool IsLogic(Cell cell) => cell.Kind switch
    {
        CellKind.AND or CellKind.NAND or CellKind.OR or CellKind.NOR or CellKind.XOR or CellKind.XNOR or CellKind.NOT or CellKind.MUX
            or CellKind.EQ or CellKind.NEQ or CellKind.LT or CellKind.LTE or CellKind.GT or CellKind.GTE => true,
        CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR => ShiftAmount(cell) is null,
        CellKind.RAM_READ => !IsBram(cell),
        CellKind.ROM_LOOKUP => !RomInBram(cell),
        _ => false,
    };

    // A ROM as big as a block RAM, read into a register, is block RAM; a smaller one is logic.
    private bool RomInBram(Cell cell) =>
        _fabric.BramBits > 0 && cell.Attrs is { } a
        && int.TryParse(a.GetValueOrDefault("N"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
        && int.TryParse(a.GetValueOrDefault("Element"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int e)
        && (long)n * e >= _fabric.MinBramBits;

    /// <summary>What a reader sees of <paramref name="raw"/>: a constant, a leaf, or a logic node (built here, once).</summary>
    private Lit Literal(Bit raw)
    {
        var b = Resolve(raw);
        if (b.IsConstant) return new Lit(b, false);
        if (_lit.TryGetValue(b, out var known)) return known;
        if (_driver[b.Net] is { Kind: CellKind.ADD or CellKind.SUB or CellKind.MUL } arith && W(b.Net) <= WideNet)
        {
            if (!_building.Add(b)) return new Lit(b, false);
            var folded = Folded(arith);
            var bit = b.Index < folded.Bits.Length && folded.Bits[b.Index] is { } f ? f
                : folded.CarryOnly.ElementAtOrDefault(b.Index) || !SumIsLogic(arith) ? new Lit(b, false)
                : SumBit(arith, b);
            _building.Remove(b);
            _lit[b] = bit;
            return bit;
        }
        // A signed divider by 2^k (not wiring) gives a value no wider than its dividend: the bits above copy its sign (wreduce).
        if (_driver[b.Net] is { Kind: CellKind.DIV or CellKind.MOD } divider && b.Index > 0 && DividendWidth(divider) is int dw && b.Index >= dw)
        {
            if (!_building.Add(b)) return new Lit(b, false);
            var sign = Literal(new Bit(b.Net, dw - 1));
            _building.Remove(b);
            return _lit[b] = sign;
        }
        if (_driver[b.Net] is not { } cell || !IsLogic(cell) || W(b.Net) > WideNet) return new Lit(b, false);
        if (!_building.Add(b)) return new Lit(b, false);   // a combinational loop is cut where it closes
        var lit = Build(cell, b);
        _building.Remove(b);
        _lit[b] = lit;
        return lit;
    }

    private Lit Build(Cell cell, Bit y)
    {
        int i = y.Index, yw = W(y.Net);
        switch (cell.Kind)
        {
            case CellKind.NOT:
                return Literal(Operand(cell, "A", i, yw)).Not();
            case CellKind.AND or CellKind.NAND:
                return Fold(Inputs(cell, i, yw), absorbing: Zero, invert: cell.Kind == CellKind.NAND);
            case CellKind.OR or CellKind.NOR:
                return Fold(Inputs(cell, i, yw), absorbing: One, invert: cell.Kind == CellKind.NOR);
            case CellKind.XOR or CellKind.XNOR:
                return Parity(Inputs(cell, i, yw), cell.Kind == CellKind.XNOR);
            case CellKind.MUX:
                return Mux(cell, i);
            case CellKind.EQ or CellKind.NEQ when WidthOf(cell, "A") == 1 && WidthOf(cell, "B") == 1:
            {
                var a = Literal(In(cell, "A", 0));
                var b = Literal(In(cell, "B", 0));
                bool eq = cell.Kind == CellKind.EQ;
                if (b.Bit == One || b.Bit == Zero) (a, b) = (b, a);
                if (a.Bit == One) return eq ? b : b.Not();
                if (a.Bit == Zero) return eq ? b.Not() : b;
                return Gate([a, b], eq ? "eq" : "neq", commutative: true);
            }
            case CellKind.EQ or CellKind.NEQ when WidthOf(cell, "A") == WidthOf(cell, "B"):
                return Equality(cell, cell.Kind == CellKind.NEQ);
            case CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR:
                return Shift(cell, i);
            case CellKind.RAM_READ:
                return Read(cell, i);
            case CellKind.ROM_LOOKUP:
                return Rom(cell, i);
            default:
                // Comparisons: a function of every bit of both operands.
                return Gate(cell.Inputs.SelectMany(p => AllBits(N(p.NetId))).Select(Literal), cell.Kind.ToString());
        }
    }

    // Bit i of input `pin` of a bitwise cell (a narrower input repeats its last bit, as before).
    private Bit Operand(Cell cell, string pin, int i, int yw)
    {
        var p = cell.Inputs.FirstOrDefault(x => x.Name == pin);
        if (p is null) return Unknown;
        int net = N(p.NetId);
        return new Bit(net, W(net) == 1 ? 0 : Math.Min(i, W(net) - 1));
    }

    // The inputs of output bit i of a bitwise gate; a one-bit result of wider inputs reduces them all.
    private IEnumerable<Lit> Inputs(Cell cell, int i, int yw)
    {
        foreach (var p in cell.Inputs)
        {
            int net = N(p.NetId);
            if (yw == 1 && W(net) > 1)
                foreach (var b in AllBits(net)) yield return Literal(b);
            else yield return Literal(new Bit(net, W(net) == 1 ? 0 : Math.Min(i, W(net) - 1)));
        }
    }

    private IEnumerable<Bit> AllBits(int net)
    {
        for (int i = 0; i < W(net); i++) yield return new Bit(net, i);
    }

    private Lit Fold(IEnumerable<Lit> inputs, Bit absorbing, bool invert)
    {
        var rest = new List<Lit>();
        foreach (var x in inputs)
        {
            if (x.Bit == absorbing) return invert ? new Lit(absorbing, false).Not() : new Lit(absorbing, false);
            if (x.IsConstant) continue;   // the neutral constant, or a value with no 0/1 (it takes no LUT input)
            rest.Add(x);
        }
        var neutral = absorbing == Zero ? One : Zero;
        var result = rest.Count switch
        {
            0 => new Lit(neutral, false),
            1 => rest[0],
            _ => Gate(rest, absorbing == Zero ? "and" : "or", commutative: true),
        };
        return invert ? result.Not() : result;
    }

    /// <summary>
    /// <c>A = B</c> of two vectors as the AND of one equality per bit (a constant bit is the other bit or its
    /// inverse), in a balanced tree of two-input ANDs over the bits in order — the AIG ABC maps: comparisons
    /// of one selector with several constants share the halves where the constants agree.
    /// </summary>
    private Lit Equality(Cell cell, bool invert)
    {
        var bits = new List<Lit>();
        for (int i = 0; i < WidthOf(cell, "A"); i++)
        {
            var a = Literal(In(cell, "A", i));
            var b = Literal(In(cell, "B", i));
            if (b.Bit == One || b.Bit == Zero) (a, b) = (b, a);
            if (a.Bit == Unknown || b.Bit == Unknown) continue;   // a bit with no 0/1 decides nothing
            if (a.IsConstant && b.IsConstant)
            {
                if (a != b) return new Lit(invert ? One : Zero, false);
                continue;
            }
            bits.Add(a.Bit == One ? b : a.Bit == Zero ? b.Not() : Gate([a, b], "eq", commutative: true));
        }
        while (bits.Count > 1)
        {
            var paired = new List<Lit>();
            for (int i = 0; i + 1 < bits.Count; i += 2) paired.Add(Gate([bits[i], bits[i + 1]], "and", commutative: true));
            if (bits.Count % 2 == 1) paired.Add(bits[^1]);
            bits = paired;
        }
        var result = bits.Count == 0 ? new Lit(One, false) : bits[0];
        return invert ? result.Not() : result;
    }

    private Lit Parity(IEnumerable<Lit> inputs, bool invert)
    {
        var rest = new List<Lit>();
        foreach (var x in inputs)
        {
            if (x.Bit == One) invert = !invert;
            else if (!x.IsConstant) rest.Add(x);
        }
        var result = rest.Count switch
        {
            0 => new Lit(Zero, false),
            1 => rest[0],
            _ => Gate(rest, "xor", commutative: true),
        };
        return invert ? result.Not() : result;
    }

    private Lit Mux(Cell cell, int i)
    {
        var s = Literal(In(cell, "S", 0));
        var d1 = Data(In(cell, "D1", WidthOf(cell, "D1") == 1 ? 0 : Math.Min(i, WidthOf(cell, "D1") - 1)));
        var d0 = Data(In(cell, "D0", WidthOf(cell, "D0") == 1 ? 0 : Math.Min(i, WidthOf(cell, "D0") - 1)));
        if (s.Bit == One) return s.Inverted ? d0 : d1;
        if (s.Bit == Zero) return s.Inverted ? d1 : d0;
        if (d1 == d0) return d1;
        if (d1.Bit == One && d0.Bit == Zero) return s;
        if (d1.Bit == Zero && d0.Bit == One) return s.Not();
        if (d1.Bit == Unknown) return d0;   // a don't-care branch: the other one
        if (d0.Bit == Unknown) return d1;
        return CaseChain(cell, i, s) ?? Gate([s, d1, d0], "mux");
    }

    /// <summary>
    /// A multiplexer's data input. One that comes back to the multiplexer itself (a selected assignment whose
    /// choices cover every value and has no <c>others</c>: the chain ends on the target's own value) is never
    /// selected: a don't-care. GHDL rejects the latch when a value can reach it, so yosys maps only these.
    /// </summary>
    private Lit Data(Bit raw)
    {
        var b = Resolve(raw);
        return !b.IsConstant && _building.Contains(b) ? new Lit(Unknown, false) : Literal(b);
    }

    // A chain longer than this many multiplexers on the same selector bits is read as one case (pmux).
    private const int CaseSteps = 3;

    // Selector bits a case may decode (wider ones are compared one by one, not decoded).
    private const int CaseSelectBits = 10;

    /// <summary>
    /// A chain of multiplexers whose selects all depend on the same few bits — a <c>case</c> or a selected
    /// assignment (<c>with sel select</c>), which synthesis draws as a priority chain — is, as yosys's
    /// <c>pmux</c>, one multiplexer of its distinct data on those bits; a chain of constants is a function of the
    /// selector alone (a decoder, a ROM). Null when <paramref name="top"/> does not start such a chain.
    /// </summary>
    private Lit? CaseChain(Cell top, int i, Lit s)
    {
        if (_chained.Contains(N(top.Outputs[0].NetId))) return null;   // inside a chain: its head reads it whole
        if (Support(s) is not { Count: > 0 and <= CaseSelectBits } select) return null;
        var data = new List<Lit>();
        var selects = new List<Lit>();
        var cell = top;
        int index = i, steps = 0;
        var visited = new HashSet<(Cell, int)>();   // a combinational loop ends the chain where it closes
        while (visited.Add((cell, index)))
        {
            int w1 = WidthOf(cell, "D1"), w0 = WidthOf(cell, "D0");
            data.Add(Literal(In(cell, "D1", w1 == 1 ? 0 : Math.Min(index, w1 - 1))));
            selects.Add(Literal(In(cell, "S", 0)));
            steps++;
            var below = In(cell, "D0", w0 == 1 ? 0 : Math.Min(index, w0 - 1));
            var next = Resolve(below);
            if (!next.IsConstant && _driver[next.Net] is { Kind: CellKind.MUX } mux && WidthOf(mux, "S") == 1
                && Literal(In(mux, "S", 0)) is { IsConstant: false } ns && Support(ns) is { } sub && sub.IsSubsetOf(select))
            {
                cell = mux;
                index = next.Index;
                continue;
            }
            data.Add(Literal(below));
            break;
        }
        if (steps < CaseSteps) return null;
        if (Decoded(top, data, selects, select.Count) is { } decoded) return decoded;
        // A case decodes its selector when its choices cover it (a multiplexer: 2^bits choices, give or take
        // half); a few choices of a wide selector stay compared one by one, as the chain draws them.
        if (steps + 1 < 1 << (select.Count - 1)) return null;
        var bits = data.Where(d => !d.IsConstant).Select(d => d.Bit).Distinct().ToList();
        if (bits.Count == 0 && select.Count > _k + 1) return null;
        return bits.Count == 0 ? NodeOf(select, NodeKind.Rom, select.Count) : NodeOf(select.Concat(bits), NodeKind.Mux, bits.Count);
    }

    /// <summary>
    /// A decoder or an encoder output: a chain of constants whose selects compare one selector with distinct constants
    /// (at most one holds) is the OR of the comparisons whose choice gives the value the default does not (inverted
    /// when the default is 1) — the equality trees, which the outputs share (<see cref="Equality"/>). Only when that
    /// is the cheaper form: a single comparison, or a selector of more bits than one LUT reads (a function of
    /// <paramref name="selectBits"/> ≤ k bits is one LUT as it is). Null otherwise.
    /// </summary>
    private Lit? Decoded(Cell top, List<Lit> data, List<Lit> selects, int selectBits)
    {
        if (data.Count != selects.Count + 1 || data.Any(d => d.Bit != One && d.Bit != Zero)) return null;
        if (selectBits <= _k && data.Count(d => d.Bit != data[^1].Bit) != 1) return null;
        int? subject = null;
        var constants = new HashSet<BigInteger>();
        var cell = top;
        for (int step = 0; step < selects.Count; step++)
        {
            var sel = Resolve(In(cell, "S", 0));
            if (sel.IsConstant || _driver[sel.Net] is not { Kind: CellKind.EQ } eq
                || eq.Inputs.FirstOrDefault(p => p.Name == "A") is not { } a || eq.Inputs.FirstOrDefault(p => p.Name == "B") is not { } b)
                return null;
            int an = Plain(N(a.NetId)), bn = Plain(N(b.NetId));
            var (value, other) = ConstantValue(bn) is { } vb ? (vb, an) : ConstantValue(an) is { } va ? (va, bn) : ((BigInteger?)null, -1);
            if (value is null || (subject ??= other) != other || !constants.Add(value.Value)) return null;
            if (step + 1 < selects.Count) cell = _driver[Resolve(In(cell, "D0", 0)).Net]!;
        }
        var fallback = data[^1].Bit;
        var chosen = selects.Where((_, step) => data[step].Bit != fallback).ToList();
        var any = Fold(chosen, absorbing: One, invert: false);
        return fallback == One ? any.Not() : any;
    }

    private readonly Dictionary<Bit, HashSet<Bit>?> _support = [];

    /// <summary>The leaves a literal depends on (at most <see cref="CaseSelectBits"/> + 2; null beyond).</summary>
    private HashSet<Bit>? Support(Lit lit) => lit.IsConstant ? [] : SupportOf(lit.Bit);

    private HashSet<Bit>? SupportOf(Bit b)
    {
        // A multiplexer or a table is a value the case decodes (a selector picked among registers), not part of the decoding.
        if (!_nodes.TryGetValue(b, out var node) || node.Kind != NodeKind.Gate || _sums.Contains(b)) return [b];
        if (_support.TryGetValue(b, out var known)) return known;
        _support[b] = null;   // a loop back here is not a small support
        var set = new HashSet<Bit>();
        foreach (var f in node.Fanin)
        {
            if (SupportOf(f) is not { } inner) return null;
            set.UnionWith(inner);
            if (set.Count > CaseSelectBits + 2) return null;
        }
        return _support[b] = set;
    }

    /// <summary>
    /// A logic node of <paramref name="inputs"/> combined by <paramref name="op"/>. The same operation of the same
    /// literals (constants and inversions included) is one node (structural hashing, as an AIG's): a function
    /// drawn twice by two paths of the netlist — a case drawn per branch — is one LUT.
    /// </summary>
    private Lit Gate(IEnumerable<Lit> inputs, string op, bool commutative = false)
    {
        var lits = inputs.ToList();
        var written = lits.Select(KeyOf);
        if (commutative) written = written.Order(StringComparer.Ordinal);
        return NodeOf(lits.Where(x => !x.IsConstant).Select(x => x.Bit), NodeKind.Gate, 0, $"{op}|{string.Join(',', written)}");
    }

    private Lit NodeOf(IEnumerable<Bit> fanin, NodeKind kind, int data, string? shape = null)
    {
        var bits = fanin.Distinct().OrderBy(b => b.Net).ThenBy(b => b.Index).ToArray();
        if (bits.Length == 0) return new Lit(Unknown, false);
        if (shape is not null && _shapes.TryGetValue(shape, out var same)) return new Lit(same, false);
        var key = new Bit(-1000 - _nodes.Count, 0);   // logic nodes take keys below -1
        _nodes[key] = new Node(bits, kind, data);
        if (shape is not null) _shapes[shape] = key;
        return new Lit(key, false);
    }

    // A shift by an amount known only while running, as yosys's techmap draws $shl/$shr/$sshr and rotations: a
    // logarithmic shifter, one stage of 2:1 multiplexers per amount bit (stage s moves by 2^s), shared by every bit of
    // the result. A position a stage fills with a constant 0 is an AND with the inverted amount bit; amount bits above
    // ⌈log2 width⌉ clear (or, for a signed shift right, fill with the sign) every bit at once.
    private Lit Shift(Cell cell, int i)
    {
        var a = cell.Inputs.FirstOrDefault(p => p.Name == "A");
        var n = cell.Inputs.FirstOrDefault(p => p.Name == "N");
        if (a is null || n is null) return Gate(cell.Inputs.SelectMany(p => AllBits(N(p.NetId))).Select(Literal), cell.Kind.ToString());
        int an = N(a.NetId), width = W(an);
        bool rotate = cell.Kind is CellKind.ROL or CellKind.ROR;
        var amountBits = AllBits(N(n.NetId)).Select(Literal).ToList();
        int stages = Math.Min(amountBits.Count, (int)Math.Ceiling(Math.Log2(Math.Max(2, width))));
        // A rotation of 2^m bits reads only its low m amount bits (the rest wrap around to the same place).
        var high = rotate && (width & (width - 1)) == 0 ? [] : amountBits.Skip(stages).Where(x => !x.IsConstant || x.Bit == One).ToList();
        var fill = cell.Kind == CellKind.SHR && cell.Attrs?.GetValueOrDefault("Signed") == "true" ? Literal(new Bit(an, width - 1)) : new Lit(Zero, false);
        var shifted = Stage(cell, an, width, amountBits, stages - 1, i, fill);
        if (high.Count == 0) return shifted;
        var any = Fold(high, absorbing: One, invert: false);   // shifted out entirely: the fill
        return Choose(any, fill, shifted);
    }

    private readonly Dictionary<(Cell, int, int), Lit> _stages = [];

    // Bit i after stages 0..s of a logarithmic shifter.
    private Lit Stage(Cell cell, int an, int width, List<Lit> amount, int s, int i, Lit fill)
    {
        if (s < 0) return i >= 0 && i < width ? Literal(new Bit(an, i)) : fill;
        if (_stages.TryGetValue((cell, s, i), out var known)) return known;
        long step = 1L << s;
        long from = cell.Kind switch
        {
            CellKind.SHL => i - step,
            CellKind.SHR => i + step,
            CellKind.ROL => ((i - step) % width + width) % width,
            _ => (i + step) % width,
        };
        var stay = Stage(cell, an, width, amount, s - 1, i, fill);
        var moved = from >= 0 && from < width ? Stage(cell, an, width, amount, s - 1, (int)from, fill) : fill;
        return _stages[(cell, s, i)] = Choose(amount[s], moved, stay);
    }

    // sel ? one : zero, simplified as yosys's opt does: a constant select, equal inputs, a constant input (an AND or OR).
    private Lit Choose(Lit sel, Lit one, Lit zero)
    {
        if (sel.Bit == One) return sel.Inverted ? zero : one;
        if (sel.Bit == Zero) return sel.Inverted ? one : zero;
        if (sel.IsConstant || one == zero) return zero;
        if (one.Bit == Zero) return Gate([sel.Not(), zero], "and", commutative: true);
        if (zero.Bit == Zero) return Gate([sel, one], "and", commutative: true);
        if (one.Bit == One) return Gate([sel, zero], "or", commutative: true);
        if (zero.Bit == One) return Gate([sel.Not(), one], "or", commutative: true);
        if (one.IsConstant || zero.IsConstant) return one.IsConstant ? zero : one;
        return NodeOf([sel.Bit, one.Bit, zero.Bit], NodeKind.Mux, 2,
            $"mux|{KeyOf(sel)}|{KeyOf(one)}|{KeyOf(zero)}");
    }

    // A read of an element chosen while running (a memory kept in registers, a bit of a vector): a multiplexer.
    private Lit Read(Cell cell, int i)
    {
        var src = cell.Inputs.FirstOrDefault(p => p.Name == "Src");
        var sel = cell.Inputs.FirstOrDefault(p => p.Name == "Sel");
        if (src is null || sel is null) return Gate(cell.Inputs.SelectMany(p => AllBits(N(p.NetId))).Select(Literal), cell.Kind.ToString());
        int sn = N(src.NetId), element = Math.Max(1, W(N(cell.Outputs[0].NetId)));
        int words = Math.Max(1, W(sn) / element);
        // An index known when the design is described (a loop's index, unrolled): that word, wired.
        if (ConstantValue(N(sel.NetId)) is { } at)
            return at >= 0 && at < words ? Literal(new Bit(sn, (int)at * element + i)) : new Lit(Unknown, false);
        var data = new List<Lit>();
        foreach (int j in Reachable(N(sel.NetId), words)) data.Add(Literal(new Bit(sn, j * element + i)));
        if (data.Count == 0) return new Lit(Unknown, false);
        if (data.All(d => d == data[0])) return data[0];
        var select = SelectorLeaves(N(sel.NetId), words);
        var bits = data.Where(d => !d.IsConstant).Select(d => d.Bit).Distinct().ToList();
        // The same bit of the same memory at the same index (its literals, so the same function of them) is one multiplexer,
        // however many processes read it (yosys's opt_merge; v3.2.8 L2: a table read by a clocked and a combinational process).
        string shape = $"read {sn}/{element}/{i} @{SelectorKey(N(sel.NetId), words)}";
        return bits.Count == 0 ? NodeOf(select, NodeKind.Rom, select.Count, shape) : NodeOf(select.Concat(bits), NodeKind.Mux, bits.Count, shape);
    }

    // The literals of a read's index bits as text, once per index net (every bit of the read shares them).
    private string SelectorKey(int sel, int words)
    {
        if (_selectorKeys.TryGetValue((sel, words), out var key)) return key;
        return _selectorKeys[(sel, words)] = string.Join(",", AllBits(sel).Take(SelectorWidth(words)).Select(Literal).Select(KeyOf));
    }

    // A literal in a node's structural key (Gate, Mux and memory reads write it the same way).
    private static string KeyOf(Lit l) => $"{l.Bit.Net}:{l.Bit.Index}{(l.Inverted ? "~" : "")}";

    private readonly Dictionary<(int Sel, int Words), string> _selectorKeys = [];

    // The index bits a memory of `words` words reads: ⌈log2 words⌉.
    private static int SelectorWidth(int words) => words <= 1 ? 0 : SynthWidth.Bits(words - 1);

    /// <summary>
    /// The words of <paramref name="words"/> an index can reach: those whose bits agree with the index bits constants
    /// decide (<c>v(k * 32 + i)</c> with <c>i</c> from an unrolled loop reaches one word in 32: yosys's <c>opt_expr</c> and
    /// <c>peepopt shiftmul</c> leave a multiplexer of those, v3.2.7 L8).
    /// </summary>
    private IEnumerable<int> Reachable(int sel, int words)
    {
        int used = SelectorWidth(words);
        int mask = 0, value = 0;
        for (int k = 0; k < Math.Min(used, W(sel)); k++)
            if (Literal(new Bit(sel, k)) is { IsConstant: true } c && c.Bit != Unknown)
            {
                mask |= 1 << k;
                if (c.Bit == One) value |= 1 << k;
            }
        for (int j = 0; j < words; j++)
            if ((j & mask) == value) yield return j;
    }

    // Bit i of a ROM in logic: a function of its selector (its data are constants).
    private Lit Rom(Cell cell, int i)
    {
        var data = cell.Inputs.Where(p => p.Name != "Sel").Select(p => Literal(new Bit(N(p.NetId), i))).ToList();
        if (data.Count > 0 && data.All(d => d == data[0])) return data[0];
        var sel = cell.Inputs.FirstOrDefault(p => p.Name == "Sel");
        var select = sel is null ? [] : SelectorLeaves(N(sel.NetId), data.Count);
        return NodeOf(select, NodeKind.Rom, select.Count);
    }

    // ---- arithmetic with constants -------------------------------------------------------------------

    /// <summary>
    /// The bits of an adder, subtractor or multiplier that constants decide (as yosys's <c>opt_expr</c>/ABC fold
    /// them): <see cref="Folded.Bits"/>[i] is the literal bit i reduces to (a constant, or an operand bit maybe
    /// inverted), null when the carry chain or the multiplier computes it; <see cref="Folded.CarryOnly"/>[i] is a
    /// computed bit that is only the chain's carry out (both operand bits constant: no LUT).
    /// </summary>
    private sealed record FoldedBits(Lit?[] Bits, bool[] CarryOnly);

    private readonly Dictionary<Cell, FoldedBits> _folded = new(ReferenceEqualityComparer.Instance);

    private FoldedBits Folded(Cell cell)
    {
        if (_folded.TryGetValue(cell, out var known)) return known;
        int w = cell.Outputs.Count > 0 ? W(N(cell.Outputs[0].NetId)) : 0;
        var bits = new Lit?[w];
        var carryOnly = new bool[w];
        var result = new FoldedBits(bits, carryOnly);
        _folded[cell] = result;   // a loop back through this cell sees nothing folded
        var a = cell.Inputs.FirstOrDefault(p => p.Name == "A");
        var b = cell.Inputs.FirstOrDefault(p => p.Name == "B");
        if (a is null || b is null || w == 0) return result;
        int an = N(a.NetId), bn = N(b.NetId);
        Lit Operand(int net, int i) => i < W(net) ? Literal(new Bit(net, i)) : new Lit(Zero, false);
        if (cell.Kind == CellKind.MUL)
        {
            var ca = ConstantValue(an);
            var cb = ConstantValue(bn);
            if (ca is { } x && cb is { } y)
            {
                var product = x * y;
                for (int i = 0; i < w; i++) bits[i] = new Lit(((product >> i) & 1) == 1 ? One : Zero, false);
            }
            else if ((ca ?? cb) is { } c && (c.IsZero || (c & (c - 1)) == 0) && c >= 0)
            {
                // A power of two: the other operand shifted (zero: all zero).
                int other = ca is null ? an : bn;
                int shift = c.IsZero ? w : (int)c.GetBitLength() - 1;
                for (int i = 0; i < w; i++) bits[i] = i - shift >= 0 ? Operand(other, i - shift) : new Lit(Zero, false);
            }
            return result;
        }
        bool sub = cell.Kind == CellKind.SUB;
        // The carry into bit i: a constant, a literal, or computed by the chain (live).
        Lit? carry = new Lit(sub ? One : Zero, false);
        for (int i = 0; i < w; i++)
        {
            var x = Operand(an, i);
            var y = Operand(bn, i);
            if (sub) y = y.Not();
            bool xc = x.IsConstant && x.Bit != Unknown, yc = y.IsConstant && y.Bit != Unknown;
            if (carry is { IsConstant: true } c && c.Bit != Unknown)
            {
                int cv = c.Bit == One ? 1 : 0;
                if (xc && yc)
                {
                    int xv = x.Bit == One ? 1 : 0, yv = y.Bit == One ? 1 : 0;
                    bits[i] = new Lit(((xv + yv + cv) & 1) == 1 ? One : Zero, false);
                    carry = new Lit(xv + yv + cv >= 2 ? One : Zero, false);
                    continue;
                }
                if (xc || yc)
                {
                    var (k, v) = xc ? (x, y) : (y, x);
                    int kv = k.Bit == One ? 1 : 0;
                    if (kv == cv) { bits[i] = v; carry = c; }
                    else { bits[i] = v.Not(); carry = v; }
                    continue;
                }
                carry = null;
                continue;
            }
            if (carry is { } lit && !lit.IsConstant && xc && yc)
            {
                if (x.Bit == y.Bit) { bits[i] = lit; carry = x; }
                else { bits[i] = lit.Not(); carry = lit; }
                continue;
            }
            if (carry is null && xc && yc)
            {
                carryOnly[i] = x.Bit == y.Bit;   // the carry out itself (inverted when the bits differ: one LUT)
                if (x.Bit == y.Bit) carry = x;
                continue;
            }
            carry = null;
        }
        return result;
    }

    // ---- what is observed -----------------------------------------------------------------------------

    private void RequireNet(int net)
    {
        for (int i = 0; i < W(net); i++) Require(new Bit(net, i));
    }

    private void Require(Bit raw) => RequireLit(Literal(raw));

    private void Drain()
    {
        while (_visit.Count > 0)
        {
            var b = _visit.Pop();
            if (!_seen.Add(b)) continue;
            if (_nodes.TryGetValue(b, out var node))
            {
                foreach (var f in node.Fanin)
                {
                    if (_nodes.TryGetValue(f, out var inner)) inner.Refs++;
                    _visit.Push(f);
                }
                continue;
            }
            if (_driver[b.Net] is { } cell) Activate(cell, b.Index);
            else if (_partsDone.Add(b.Net) && _parts.TryGetValue(_name[b.Net], out var parts))
                foreach (var part in parts) RequireNet(part);
        }
    }

    /// <summary>A cell some observed logic reads (its output bit <paramref name="index"/>): what it needs is observed too.</summary>
    private void Activate(Cell cell, int index)
    {
        switch (cell.Kind)
        {
            case CellKind.ADD or CellKind.SUB or CellKind.MUL or CellKind.POW or CellKind.DIV or CellKind.MOD:
            {
                // The carry runs upward: result bit i needs operand bits 0..i (and nothing above the highest read).
                _active.Add(cell);
                if (!_read.TryGetValue(cell, out var read)) _read[cell] = read = [];
                read.Add(index);
                int before = _need.GetValueOrDefault(cell, -1);
                if (index <= before) return;
                _need[cell] = index;
                bool upward = cell.Kind is CellKind.ADD or CellKind.SUB or CellKind.MUL;
                foreach (var p in cell.Inputs)
                {
                    int net = N(p.NetId);
                    int from = upward ? before + 1 : before < 0 ? 0 : W(net);
                    int to = upward ? Math.Min(index, W(net) - 1) : W(net) - 1;
                    for (int j = from; j <= to; j++) Require(new Bit(net, j));
                }
                return;
            }
        }
        if (cell.Kind == CellKind.DFF && cell.Attrs?.GetValueOrDefault("Memory") != "true"
            && cell.Outputs.Count > 0 && W(N(cell.Outputs[0].NetId)) <= WideNet)
        {
            // yosys's opt_clean: a flip-flop no observed logic reads is gone, so each bit read brings its own input
            // alone (one word of a register file read, not the whole file; v3.2.7 L6).
            if (_active.Add(cell)) RequireBits(cell, "CLK");
            if (_registerBits.Add((cell, index))) RegisterBit(cell, index);
            return;
        }
        if (!_active.Add(cell)) return;
        switch (cell.Kind)
        {
            case CellKind.DFF when cell.Attrs?.GetValueOrDefault("Memory") == "true":
                RequireBits(cell, "CLK");
                MemoryInputs(cell);
                return;
            case CellKind.DFF:
                RequireBits(cell, "CLK");
                RegisterInputs(cell);
                return;
            case CellKind.RAM_WRITE:
                RequireBits(cell, "Sel");
                RequireBits(cell, "Din");
                return;
            case CellKind.RAM_READ or CellKind.ROM_LOOKUP:   // block RAM: the address
                RequireBits(cell, "Sel");
                return;
            case CellKind.EDGE_DETECT or CellKind.CONST:
                return;
            case var _ when IsLogic(cell) && cell.Outputs.Count > 0 && W(N(cell.Outputs[0].NetId)) > WideNet:
                // Logic too wide to trace (a multiplexer of a delay line of thousands of words): a LUT per bit.
                _wideLogic += W(N(cell.Outputs[0].NetId));
                foreach (var p in cell.Inputs) RequireNet(N(p.NetId));
                return;
            default:
                // A black box, a process or component synthesis could not draw, an attribute: all it reads.
                foreach (var p in cell.Inputs) RequireNet(N(p.NetId));
                return;
        }
    }

    private void RequireBits(Cell cell, string pin)
    {
        if (cell.Inputs.FirstOrDefault(p => p.Name == pin) is { } p) RequireNet(N(p.NetId));
    }

    /// <summary>
    /// A register's inputs once its flip-flops absorb what the fabric lets them: a clock enable
    /// (<c>d when en else q</c>) and one reset or set to a constant (<c>c when rst else d</c>).
    /// </summary>
    private void RegisterInputs(Cell dff)
    {
        var d = dff.Inputs.FirstOrDefault(p => p.Name == "D");
        if (d is null || dff.Outputs.Count == 0) return;
        int qNet = N(dff.Outputs[0].NetId);
        if (W(qNet) > WideNet)
        {
            // Too wide to trace bit by bit (a delay line of thousands of words): its input as it is.
            RequireNet(N(d.NetId));
            return;
        }
        for (int i = 0; i < W(qNet); i++) RegisterBit(dff, i);
    }

    private readonly HashSet<(Cell, int)> _registerBits = [];

    /// <summary>The input of bit <paramref name="i"/> of a register (see <see cref="RegisterInputs"/>).</summary>
    private void RegisterBit(Cell dff, int i)
    {
        if (dff.Inputs.FirstOrDefault(p => p.Name == "D") is not { } d || dff.Outputs.Count == 0) return;
        int qNet = N(dff.Outputs[0].NetId), dn = N(d.NetId);
        if (i >= W(qNet)) return;
        var raw = Unreset(new Bit(dn, Math.Min(i, W(dn) - 1)));
        if (!_fabric.FfClockEnable) { Require(raw); return; }
        var selects = new List<Lit>();
        var loaded = Loaded(raw, Resolve(new Bit(qNet, i)), selects, 0);
        if (loaded is null) return;   // the register only keeps its value: no input to compute
        RequireLit(loaded.Value);
        // The clock enable: when the register loads, a function of the selects that lead away from Q
        // (one LUT shared by the bits with the same selects; a single select is the pin itself).
        if (selects.Count == 1) RequireLit(selects[0] with { Inverted = false });
        else if (selects.Count > 1) RequireLit(Gate(selects.Select(x => x with { Inverted = false }).Distinct(), "ce", commutative: true));
    }

    /// <summary>
    /// What a register loads into bit <paramref name="q"/> when its clock enable is on: the multiplexers of its
    /// input with the register's own value as don't-care (a branch that keeps it is the enable off); null when
    /// every path keeps it. The selects of the multiplexers that chose between keeping and loading go to
    /// <paramref name="selects"/>.
    /// </summary>
    private Lit? Loaded(Bit raw, Bit q, List<Lit> selects, int depth)
    {
        var b = Resolve(raw);
        if (b == q) return null;
        // Shared branches (a DAG of multiplexers) are rewritten once: their selects join each reader's.
        if (_loaded.TryGetValue((b, q), out var known))
        {
            foreach (var x in known.Selects) if (!selects.Contains(x)) selects.Add(x);
            return known.Lit;
        }
        var own = new List<Lit>();
        var lit = LoadedOnce(b, q, own, depth);
        _loaded[(b, q)] = (lit, own);
        foreach (var x in own) if (!selects.Contains(x)) selects.Add(x);
        return lit;
    }

    private readonly Dictionary<(Bit, Bit), (Lit? Lit, List<Lit> Selects)> _loaded = [];

    private Lit? LoadedOnce(Bit b, Bit q, List<Lit> selects, int depth)
    {
        if (depth < 16 && Choice(b) is var (s, b1, b0))
        {
            if (s.Bit == One) return Loaded(s.Inverted ? b0 : b1, q, selects, depth + 1);
            if (s.Bit == Zero) return Loaded(s.Inverted ? b1 : b0, q, selects, depth + 1);
            bool keeps1 = Keeps(b1, q, depth + 1), keeps0 = Keeps(b0, q, depth + 1);
            if (!keeps1 && !keeps0) return Literal(b);   // Q is not below: the multiplexer as it is
            var l1 = Loaded(b1, q, selects, depth + 1);
            var l0 = Loaded(b0, q, selects, depth + 1);
            if (l1 is null && l0 is null) return null;
            if (l1 is null || l0 is null)
            {
                if (!s.IsConstant && !selects.Contains(s)) selects.Add(s);
                return l1 ?? l0;
            }
            if (l1 == l0) return l1;
            if (l1.Value.Bit == One && l0.Value.Bit == Zero) return s;
            if (l1.Value.Bit == Zero && l0.Value.Bit == One) return s.Not();
            return Gate([s, l1.Value, l0.Value], "mux");
        }
        return Literal(b);
    }

    /// <summary>True when a path of multiplexers from <paramref name="raw"/> keeps the register's value <paramref name="q"/>.</summary>
    private bool Keeps(Bit raw, Bit q, int depth)
    {
        var b = Resolve(raw);
        if (b == q) return true;
        if (depth >= 16 || b.IsConstant || _driver[b.Net] is not { Kind: CellKind.MUX or CellKind.RAM_WRITE }) return false;
        if (_keeps.TryGetValue((b, q), out bool known)) return known;
        _keeps[(b, q)] = false;   // a loop back here keeps nothing new
        if (Choice(b) is not var (_, b1, b0)) return false;
        bool keeps = Keeps(b1, q, depth + 1) || Keeps(b0, q, depth + 1);
        return _keeps[(b, q)] = keeps;
    }

    /// <summary>
    /// The bit <paramref name="b"/> as a choice <c>select ? one : zero</c>: a multiplexer's bit, or a bit of a memory write
    /// into registers (its word's decoder of the address chooses the data over the word kept, v3.2.7 L6: the register
    /// loads it through its clock enable, as yosys's <c>memory_dff</c> and DFFE give); null for anything else.
    /// </summary>
    private (Lit Select, Bit One, Bit Zero)? Choice(Bit b)
    {
        if (b.IsConstant) return null;
        switch (_driver[b.Net])
        {
            case { Kind: CellKind.MUX } mux when WidthOf(mux, "S") == 1:
            {
                int w1 = WidthOf(mux, "D1"), w0 = WidthOf(mux, "D0");
                return (Literal(In(mux, "S", 0)), In(mux, "D1", w1 == 1 ? 0 : Math.Min(b.Index, w1 - 1)),
                    In(mux, "D0", w0 == 1 ? 0 : Math.Min(b.Index, w0 - 1)));
            }
            case { Kind: CellKind.RAM_WRITE } write when !IsBram(write)
                && int.TryParse(write.Attrs?.GetValueOrDefault("Element"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int element)
                && element > 0 && WidthOf(write, "Din") > 0 && WidthOf(write, "Sel") is > 0 and <= 30:
            {
                int word = b.Index / element, within = b.Index % element, bits = WidthOf(write, "Sel");
                // A field write (`t(i).tag <= …`) loads only the field's bits; the word's other bits keep theirs (v3.2.8 L2).
                if (FieldBits(write) is var (high, low))
                {
                    if (within < low || within > high) return (new Lit(Zero, false), In(write, "MemIn", b.Index), In(write, "MemIn", b.Index));
                    within -= low;
                }
                var decoder = word >= 1 << bits ? new Lit(Zero, false)
                    : Fold(Enumerable.Range(0, bits).Select(k => Literal(In(write, "Sel", k)) is var l && (word >> k & 1) != 0 ? l : l.Not()),
                        absorbing: Zero, invert: false);
                return (decoder, In(write, "Din", Math.Min(within, WidthOf(write, "Din") - 1)), In(write, "MemIn", b.Index));
            }
            default:
                return null;
        }
    }

    // The `FieldBits` (high:low) of a memory write of one field of its word, parsed once per cell (it is asked per bit).
    private (int High, int Low)? FieldBits(Cell write)
    {
        if (_fieldBits.TryGetValue(write, out var known)) return known;
        return _fieldBits[write] = ParseBits(write.Attrs?.GetValueOrDefault("FieldBits"));
    }

    // A bit range attribute as SynthWidth.PartAttributes writes it: "high:low", or one bit "n".
    private static (int High, int Low)? ParseBits(string? text) =>
        text?.Split(':') is { Length: 1 or 2 } parts && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
            && int.TryParse(parts[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) ? (h, l) : null;

    private readonly Dictionary<Cell, (int High, int Low)?> _fieldBits = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<(Bit, Bit), bool> _keeps = [];

    private void RequireLit(Lit lit)
    {
        if (lit.IsConstant) return;
        _roots.Add(lit);
        if (_nodes.TryGetValue(lit.Bit, out var node)) node.Refs++;
        _visit.Push(lit.Bit);
    }

    /// <summary>
    /// A memory register: its writes (selectors of their enables, addresses and data) are what it reads; each word
    /// loads through its clock enable, so the multiplexers that keep the other words take no LUT.
    /// </summary>
    private void MemoryInputs(Cell dff)
    {
        if (dff.Inputs.FirstOrDefault(p => p.Name == "D") is not { } d || dff.Outputs.Count == 0) return;
        int q = Plain(N(dff.Outputs[0].NetId));
        var pending = new Stack<string>([d.NetId]);
        var done = new HashSet<int>();
        while (pending.Count > 0)
        {
            int net = Plain(N(pending.Pop()));
            if (net == q || !done.Add(net)) continue;
            switch (_driver[net])
            {
                case { Kind: CellKind.MUX } mux:
                    foreach (var p in mux.Inputs)
                        if (p.Name == "S") RequireNet(N(p.NetId));
                        else pending.Push(p.NetId);
                    break;
                case { Kind: CellKind.RAM_WRITE } write:
                    if (_active.Add(write))
                    {
                        RequireBits(write, "Sel");
                        RequireBits(write, "Din");
                    }
                    if (write.Inputs.FirstOrDefault(p => p.Name == "MemIn") is { } memIn) pending.Push(memIn.NetId);
                    break;
                default:
                    if (_constant[net] is null) RequireNet(net);
                    break;
            }
        }
    }

    // ---- covering -------------------------------------------------------------------------------------

    private (int Logic, int Carry, int Inverters) Cover()
    {
        int logic = 0, carry = 0;
        var inverted = new HashSet<Bit>();
        var covered = new HashSet<Bit>();
        var work = new Stack<Bit>();
        foreach (var root in _roots)
        {
            if (_nodes.ContainsKey(root.Bit)) work.Push(root.Bit);
            else if (root.Inverted) inverted.Add(root.Bit);   // a register or port reading an inverted input
        }
        while (work.Count > 0)
        {
            var b = work.Pop();
            if (!covered.Add(b)) continue;
            var node = _nodes[b];
            if (Wide(node))
            {
                logic += WideLuts(node);
                foreach (var f in node.Fanin) if (_nodes.ContainsKey(f)) work.Push(f);
                continue;
            }
            var cut = CutsOf(node)[0];
            if (_sums.Contains(b)) carry++;
            else logic++;
            foreach (var leaf in cut.Leaves) if (_nodes.ContainsKey(leaf)) work.Push(leaf);
        }
        return (logic, carry, inverted.Count);
    }

    /// <summary>The k-feasible cuts of <paramref name="node"/>, best area flow first (enumerated once).</summary>
    private List<Cut> CutsOf(Node node)
    {
        if (node.Cuts is not null) return node.Cuts;
        node.Cuts = [];   // in progress: a loop back here sees no cut and uses the bit itself
        if (Wide(node))
        {
            node.Flow = WideLuts(node) + node.Fanin.Sum(LeafFlow);
            return node.Cuts;
        }
        if (node.Leaves is { } leaves)
        {
            node.Cuts.Add(new Cut(leaves, 1 + Flow(leaves)));
            node.Flow = node.Cuts[0].Flow;
            return node.Cuts;
        }
        var partial = new List<Bit[]> { Array.Empty<Bit>() };
        foreach (var f in node.Fanin)
        {
            var options = new List<Bit[]> { new[] { f } };
            // A sum read by more than one LUT stays one: the carry reaches only the LUT beside it.
            if (_nodes.TryGetValue(f, out var inner) && !Wide(inner) && !(_sums.Contains(f) && inner.Refs > 1))
                foreach (var c in CutsOf(inner)) options.Add(c.Leaves);
            var next = new Dictionary<string, Bit[]>(StringComparer.Ordinal);
            foreach (var s in partial)
                foreach (var o in options)
                {
                    var u = Union(s, o);
                    if (u is not null) next.TryAdd(Key(u), u);
                }
            partial = next.Values.OrderBy(Flow).ThenBy(c => c.Length).Take(CutsPerBit * 2).ToList();
        }
        node.Cuts = partial.Select(c => new Cut(c, 1 + Flow(c))).OrderBy(c => c.Flow).ThenBy(c => c.Leaves.Length).Take(CutsPerBit).ToList();
        if (node.Cuts.Count == 0) node.Cuts.Add(new Cut(node.Fanin, 1 + Flow(node.Fanin)));
        node.Flow = node.Cuts[0].Flow;
        return node.Cuts;
    }

    private double Flow(Bit[] leaves) => leaves.Sum(LeafFlow);

    /// <summary>
    /// True when <paramref name="node"/> takes more than one LUT however it is cut: more inputs than a LUT, and its
    /// leaves too (a case of logic data that all depend on the selector and one bit is one LUT).
    /// </summary>
    private bool Wide(Node node)
    {
        if (node.IsWide is { } known) return known;
        if (node.Fanin.Length <= _k) return (bool)(node.IsWide = false);
        var leaves = new HashSet<Bit>();
        foreach (var f in node.Fanin)
        {
            if (SupportOf(f) is not { } inner) return (bool)(node.IsWide = true);
            leaves.UnionWith(inner);
            if (leaves.Count > _k) return (bool)(node.IsWide = true);
        }
        node.Leaves = [.. leaves.OrderBy(b => b.Net).ThenBy(b => b.Index)];
        return (bool)(node.IsWide = false);
    }

    private double LeafFlow(Bit leaf)
    {
        if (!_nodes.TryGetValue(leaf, out var node)) return 0;
        CutsOf(node);
        return node.Flow / Math.Max(1, node.Refs);
    }

    private Bit[]? Union(Bit[] a, Bit[] b)
    {
        if (a.Length == 0) return b;
        var set = new HashSet<Bit>(a);
        foreach (var x in b) if (set.Add(x) && set.Count > _k) return null;
        // One LUT takes the carry of one chain, and its two operand pins (SB_CARRY reads them) even when one is a constant.
        int carries = 0;
        foreach (var x in set)
            if (_carries.TryGetValue(x, out int tied) && (++carries > 1 || set.Count + tied > _k)) return null;
        return [.. set.OrderBy(x => x.Net).ThenBy(x => x.Index)];
    }

    private static string Key(Bit[] cut) => string.Join(',', cut.Select(b => $"{b.Net}:{b.Index}"));

    /// <summary>
    /// An adder or subtractor on the carry chain: one LUT per result bit read, up to the widest operand (the
    /// bit above it is the chain's carry out, no LUT). A one-bit operand added to another adder's sum is that
    /// adder's carry in (<c>a + b + cin</c> is one chain, as yosys's <c>alumacc</c>).
    /// </summary>
    private int CarryLuts(Cell cell)
    {
        int need = _need.GetValueOrDefault(cell, -1);
        var a = cell.Inputs.FirstOrDefault(p => p.Name == "A");
        var b = cell.Inputs.FirstOrDefault(p => p.Name == "B");
        if (a is null || b is null) return need + 1;
        if (FreeIncrement(cell) || SumIsLogic(cell)) return 0;   // sum bits that are logic are counted by the covering
        // One LUT per sum bit something reads (its XOR); the carry of the bits below rides the carry chain (SB_CARRY),
        // so a sum bit nobody reads costs nothing even when a higher one is read.
        var folded = Folded(cell);
        var read = _read.GetValueOrDefault(cell) ?? [];
        int luts = 0;
        for (int i = 0; i <= need && i < folded.Bits.Length; i++)
            if (folded.Bits[i] is null && !folded.CarryOnly[i] && (!_fabric.CarryChain || read.Contains(i))) luts++;
        return luts;
    }

    /// <summary>
    /// On a fabric with a carry chain the sum bits of an adder are logic: bit i is the XOR of its operand bits and
    /// the carry the chain brings (a leaf: the chain costs no LUT), one LUT input left free, so a multiplexer or a
    /// gate after the sum shares its LUT (yosys's SB_LUT4 beside SB_CARRY). An increment by one bit of another
    /// sum rides that sum's chain (<see cref="FreeIncrement"/>): its bits stay leaves.
    /// </summary>
    private bool SumIsLogic(Cell cell) => _fabric.CarryChain && cell.Kind is CellKind.ADD or CellKind.SUB && !FreeIncrement(cell);

    private Lit SumBit(Cell cell, Bit b)
    {
        int an = N(cell.Inputs.First(p => p.Name == "A").NetId), bn = N(cell.Inputs.First(p => p.Name == "B").NetId);
        Lit Operand(int net) => b.Index < W(net) ? Literal(new Bit(net, b.Index)) : new Lit(Zero, false);
        var x = Operand(an);
        var y = Operand(bn);
        var sum = Parity([x, cell.Kind == CellKind.SUB ? y.Not() : y, new Lit(b, false)], invert: false);
        if (!sum.IsConstant) _sums.Add(sum.Bit);
        _carries[b] = (x.IsConstant ? 1 : 0) + (y.IsConstant ? 1 : 0);
        return sum;
    }

    private readonly HashSet<Bit> _sums = [];     // the XOR nodes of sum bits
    private readonly Dictionary<Bit, int> _carries = [];  // the carry leaves of those sums → operand pins tied to a constant

    // An increment by a one-bit operand of a sum: it rides the carry chain of the sum it adds to.
    private bool FreeIncrement(Cell cell)
    {
        if (cell.Kind != CellKind.ADD || cell.Inputs.FirstOrDefault(p => p.Name == "A") is not { } a || cell.Inputs.FirstOrDefault(p => p.Name == "B") is not { } b)
            return false;
        int an = N(a.NetId), bn = N(b.NetId);
        return Significant(an) <= 1 && IsSum(bn) || Significant(bn) <= 1 && IsSum(an);
    }

    private bool IsSum(int net)
    {
        for (int guard = 0; guard < 64; guard++)
        {
            if (_driver[net] is not { } d) return false;
            if (d.Kind is CellKind.ADD or CellKind.SUB) return true;
            if (!IsWiring(d) || d.Inputs.Count == 0) return false;
            net = N(d.Inputs[0].NetId);
        }
        return false;
    }

    // ---- sizes of what does not fit one LUT -----------------------------------------------------------

    private int Tree(int inputs) => inputs <= 1 ? 0 : inputs <= _k ? 1 : (inputs - 2) / (_k - 1) + 1;

    private int WideLuts(Node node) => node.Kind switch
    {
        NodeKind.Mux => MuxLuts(node.Data, node.Fanin.Length - node.Data),
        NodeKind.Rom => RomLuts(node.Data),
        _ => Tree(node.Fanin.Length),
    };

    /// <summary>
    /// A multiplexer of <paramref name="data"/> inputs and <paramref name="select"/> selector bits: a LUT4 takes a
    /// 2:1 multiplexer and pairs of them share a level (yosys maps 8:1 to 5 SB_LUT4); a LUT6 takes a 4:1 multiplexer.
    /// </summary>
    private int MuxLuts(int data, int select)
    {
        if (data + select <= _k) return 1;
        // A LUT4 takes a 2:1; a 4:1 fits in two (A = s1 ? s0 : (s0 ? d1 : d0), B = s1 ? (A ? d3 : d2) : A, as abc maps it;
        // v3.2.7 L8); wider trees as yosys maps them (8:1 in 5).
        int luts = _k >= 6 ? (data - 1 + 2) / 3 : data <= 4 ? Math.Min(2, data - 1) : (int)Math.Ceiling((data - 1) * 5 / 7.0);
        return Math.Max(luts, Tree(data + select));
    }


    /// <summary>A function of <paramref name="inputs"/> bits with no structure (a ROM bit): Shannon expansion into k-input LUTs.</summary>
    private int RomLuts(int inputs)
    {
        if (inputs <= _k) return 1;
        int rest = inputs - _k;
        if (rest >= 20) return int.MaxValue / 4;
        int leaves = 1 << rest;
        return leaves + MuxLuts(leaves, rest);
    }

    /// <summary>
    /// A multiplier, divider or power built from LUTs: an n×m multiplication is n·m partial products added by
    /// carry adders (about 2·n·m − 5 SB_LUT4 in yosys, e.g. 27 for 4×4), cut to the result bits read; a constant
    /// operand is shifts and one adder per further 1 bit; a division is an array of n subtractors of m bits.
    /// </summary>
    private int ArrayLuts(Cell cell)
    {
        var a = cell.Inputs.FirstOrDefault(p => p.Name == "A");
        var b = cell.Inputs.FirstOrDefault(p => p.Name == "B");
        if (a is null || b is null) return 0;
        int an = N(a.NetId), bn = N(b.NetId);
        int need = _need.GetValueOrDefault(cell, -1) + 1;
        int n = Significant(an), m = Significant(bn);
        if (n == 0 || m == 0) return 0;
        switch (cell.Kind)
        {
            case CellKind.MUL:
            {
                if (ConstantValue(an) is { } ca) return ConstantProduct(ca, need);
                if (ConstantValue(bn) is { } cb) return ConstantProduct(cb, need);
                long products = 0;
                for (int j = 0; j < n; j++) products += Math.Max(0, Math.Min(m, need - j));
                return (int)Math.Max(products, 2 * products - 5);
            }
            case CellKind.DIV or CellKind.MOD:
                if (ConstantValue(bn) is { } d && d > 0 && (d & (d - 1)) == 0)
                    // A power of two: wiring (DivisorShift), or a signed divider rounding toward zero, which yosys reduces
                    // to x plus its sign, shifted: one LUT beside an SB_CARRY per result bit read.
                    return DivisorShift(cell) is not null ? 0 : Math.Min(SignificantSigned(an), need);
                return n * m;
            default:   // POW
                return n * m;
        }
    }

    // The widest operand read as a number (a 64-bit integer and then some).
    private const int MaxConstantBits = 256;

    private int ConstantProduct(BigInteger value, int need)
    {
        value = BigInteger.Abs(value);
        int ones = 0;
        for (var v = value; v > 0; v >>= 1) if (!v.IsEven) ones++;
        return Math.Max(0, ones - 1) * Math.Max(1, need);
    }

    private int Significant(int net)
    {
        int count = 0;
        for (int i = 0; i < W(net); i++)
        {
            var r = Resolve(new Bit(net, i));
            if (r != Zero) count = i + 1;
        }
        return count;
    }

    // The signed width of the result of a signed divider by 2^k that is not wiring (its dividend's, k bits fewer for a
    // quotient); null for any other cell.
    // Once per cell: a chain of halvings (`temp := temp / 2` in a loop) reads each dividend's width again at every step.
    private int? DividendWidth(Cell cell)
    {
        if (_dividendWidth.TryGetValue(cell, out var known)) return known;
        _dividendWidth[cell] = null;   // a loop back through this cell sees no width
        int? width = cell.Attrs?.GetValueOrDefault("Signed") == "true" && cell.Inputs.FirstOrDefault(p => p.Name == "A") is { } a
            && cell.Inputs.FirstOrDefault(p => p.Name == "B") is { } d && ConstantValue(N(d.NetId)) is { } v && v > 0 && v.IsPowerOfTwo
            && DivisorShift(cell) is null ? Math.Max(1, SignificantSigned(N(a.NetId)) - (cell.Kind == CellKind.DIV ? (int)(v.GetBitLength() - 1) : 0)) : null;
        return _dividendWidth[cell] = width;
    }

    private readonly Dictionary<Cell, int?> _dividendWidth = new(ReferenceEqualityComparer.Instance);

    // The bits of a two's complement value below the copies of its sign bit (wreduce's width of a signed operand).
    private int SignificantSigned(int net)
    {
        int w = W(net);
        var sign = Literal(new Bit(net, w - 1));
        int top = w - 1;
        while (top > 0 && Literal(new Bit(net, top - 1)) == sign) top--;
        return top + 1;
    }

    private BigInteger? ConstantValue(int net)
    {
        if (W(net) > MaxConstantBits) return null;   // a constant that wide is no multiplier's operand
        BigInteger v = 0;
        for (int i = W(net) - 1; i >= 0; i--)
        {
            var r = Resolve(new Bit(net, i));
            if (r == One) v = (v << 1) | 1;
            else if (r == Zero) v <<= 1;
            else return null;
        }
        return v;
    }
}
