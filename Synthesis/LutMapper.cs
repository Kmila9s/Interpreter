using System.Globalization;

namespace Interpreter.Synthesis;

/// <summary>
/// Look-up tables a netlist takes once its logic is packed into k-input LUTs (v3.2.5 G): the
/// estimate of resources, not a placement. The netlist is read bit by bit: each output bit of a
/// logic cell is a function of some input bits (bitwise gates bit i of each input, a multiplexer
/// its selector and bit i of each data input, a comparator every bit of both inputs); wiring
/// (concatenation, slices, inserts, renames, conversions) only reroutes bits. Each logic bit takes
/// the deepest cut of at most k inputs it can reach by replacing logic inputs with their own cuts
/// (shared logic is duplicated, as a technology mapper does); the LUTs are the logic bits that
/// registers, ports, memories or other kept cuts still read. A function of more than k inputs
/// takes a tree of ⌈(n−1)/(k−1)⌉ LUTs. Adders and subtractors use the carry chain: one LUT per bit.
/// Registers, ports, memories, DSP cells and black boxes are where cones start and end.
/// </summary>
/// <remarks>Every device Kmila ships (Cyclone IV E and iCE40) has 4-input LUTs.</remarks>
internal sealed class LutMapper
{
    /// <summary>The LUT size of the devices Kmila ships.</summary>
    public const int DefaultInputs = 4;

    // A logic cell or a net wider than this (a register file or a memory kept as registers,
    // multiplexed whole) counts one LUT per output bit — what the mapping gives for a bitwise cell —
    // and its bits are not traced one by one, which would be millions of nodes for one design.
    private const int WideCell = 1024;

    // A bit of a net: (net number, bit index, 0 = least significant).
    private readonly record struct Bit(int Net, int Index);

    // A wiring cell read once: its operation, inputs A and B, and its range when it is plain.
    private sealed record Wiring(CellKind Kind, string? Op, int A, int B, (int High, int Low)? Range, int First, int Inputs);

    private readonly int _k;
    private readonly Dictionary<string, int> _number = new(StringComparer.Ordinal);
    private readonly List<int> _width = [];
    private readonly List<bool> _constant = [];   // constant nets: their bits take no LUT input
    private readonly List<long?> _constantValue = []; // the integer a constant net holds, when it is one
    private readonly List<Cell?> _driver = [];
    private readonly Dictionary<Bit, Bit[]> _logicFanin = [];   // logic bit → its input bits (aliases resolved)
    private readonly Dictionary<Bit, Bit> _alias = [];          // memo of wiring resolution
    private readonly Dictionary<Cell, Wiring> _wiring = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Bit> _sinks = [];                  // bits read whole by a register, memory, DSP cell, black box, port
    private readonly Dictionary<Bit, HashSet<Bit>> _cuts = [];
    private readonly HashSet<Bit> _inProgress = [];
    private int _directLuts;   // carry chains and very wide cells, counted per bit without bit nodes

    private LutMapper(Netlist netlist, int k)
    {
        if (k < 2) throw new ArgumentOutOfRangeException(nameof(k), $"a LUT needs at least 2 inputs (asked {k})");
        _k = k;
        foreach (var n in netlist.Nets)
        {
            int id = Number(n.Id, n.Width, n.Origin == NetOrigin.Constant);
            if (n.Origin == NetOrigin.Constant && long.TryParse(n.ConstValue?.Trim('"', '\''), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                _constantValue[id] = v;
        }
        foreach (var cell in netlist.Cells)
            foreach (var o in cell.Outputs) _driver[N(o.NetId)] = cell;
    }

    /// <summary>The LUTs of <paramref name="netlist"/> packed into <paramref name="k"/>-input LUTs.</summary>
    public static int Count(Netlist netlist, int k = DefaultInputs)
    {
        // A netlist does not change once built: the self and hierarchical estimates of a design
        // (and the flip-flop oracle) share one mapping.
        if (k == DefaultInputs && Counted.TryGetValue(netlist, out var known)) return known.Luts;
        var mapper = new LutMapper(netlist, k);
        mapper.Build(netlist);
        int luts = mapper.Pack();
        if (k == DefaultInputs) Counted.AddOrUpdate(netlist, new CountedLuts(luts));
        return luts;
    }

    private sealed record CountedLuts(int Luts);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Netlist, CountedLuts> Counted = new();

    private int Number(string id, int width, bool constant)
    {
        if (_number.TryGetValue(id, out int n)) return n;
        n = _width.Count;
        _number[id] = n;
        _width.Add(Math.Max(1, width));
        _constant.Add(constant);
        _constantValue.Add(null);
        _driver.Add(null);
        return n;
    }

    // A pin may name a net the netlist does not list: it counts as a one-bit net with no driver.
    private int N(string id) => _number.TryGetValue(id, out int n) ? n : Number(id, 1, false);

    private int W(int net) => _width[net];

    private void Build(Netlist netlist)
    {
        foreach (var cell in netlist.Cells)
        {
            if (cell.Outputs.Count == 0) continue;
            int y = N(cell.Outputs[0].NetId);
            switch (cell.Kind)
            {
                case CellKind.ADD or CellKind.SUB:
                    _directLuts += W(y);                      // carry chain: one LUT per bit
                    ReadInputs(cell);
                    break;
                case var _ when IsWiring(cell) && (cell.Kind == CellKind.CONST || MapThrough(cell, new Bit(y, 0)) is not null):
                    break;                                     // resolved through by Resolve
                case var kind when IsLogic(kind) && W(y) > WideCell:
                    _directLuts += W(y);
                    ReadInputs(cell);
                    break;
                case var kind when IsLogic(kind):
                    for (int i = 0; i < W(y); i++) _logicFanin[new Bit(y, i)] = Fanin(cell, i);
                    break;
                case CellKind.ROM_LOOKUP when RomInLuts(cell):
                    var sel = cell.Inputs.FirstOrDefault(p => p.Name == "Sel");
                    var selBits = sel is null ? [] : AllBits(N(sel.NetId)).Where(b => !_constant[b.Net]).ToArray();
                    for (int i = 0; i < W(y); i++) _logicFanin[new Bit(y, i)] = selBits;
                    break;
                default:
                    // A register, memory, DSP cell, black box or wiring with an unknown bit mapping
                    // (an opaque source) reads its inputs whole: each is a sink.
                    ReadInputs(cell);
                    break;
            }
        }
        // An output port is read whole. A net no cell reads is what the design delivers too: a part
        // of a port or of a signal driven on its own net (`y(0) <= …` drives "y_idx_0") is read by
        // the port or by the readers of the whole signal, not by a cell of the netlist.
        foreach (var port in netlist.Ports.Where(p => p.Direction != PortDir.In)) Read(N(port.NetId));
        var read = netlist.Cells.SelectMany(c => c.Inputs).Select(p => p.NetId).ToHashSet(StringComparer.Ordinal);
        foreach (var net in netlist.Nets)
            if (!read.Contains(net.Id)) Read(N(net.Id));
    }

    private void ReadInputs(Cell cell)
    {
        foreach (var p in cell.Inputs) Read(N(p.NetId));
    }

    private void Read(int net)
    {
        // Only a bit that is (or is wired from) a logic bit can be a LUT output: skip the nets a
        // register, a memory, a DSP cell, a black box or a very wide cell drives, the inputs, and a
        // net wider than WideCell (a whole register file: its bits are not traced one by one).
        if (W(net) > WideCell || _driver[net] is not { } cell) return;
        if (!IsWiring(cell) && !IsLogic(cell.Kind) && !(cell.Kind == CellKind.ROM_LOOKUP && RomInLuts(cell))) return;
        foreach (var b in AllBits(net)) _sinks.Add(b);
    }

    private int Pack()
    {
        int luts = _directLuts;
        // The LUTs are the logic bits some sink or some kept cut still needs as an input, each
        // computing its own cut; a bit that every reader absorbed into its cut costs nothing.
        var needed = new HashSet<Bit>();
        var work = new Stack<Bit>(_sinks.Where(_logicFanin.ContainsKey)
            .OrderByDescending(b => b.Net).ThenByDescending(b => b.Index));
        while (work.Count > 0)
        {
            var bit = work.Pop();
            if (!needed.Add(bit)) continue;
            var cut = Cut(bit);
            // A function of one logic bit (a buffer, an inversion, `'1' when c else '0'`) folds into
            // the LUT of that bit; any other cut is one LUT, or a tree of them above k inputs.
            if (!(cut.Count == 1 && _logicFanin.ContainsKey(cut.First())))
                luts += cut.Count <= _k ? 1 : (cut.Count - 2) / (_k - 1) + 1;
            foreach (var leaf in cut) if (_logicFanin.ContainsKey(leaf)) work.Push(leaf);
        }
        return luts;
    }

    /// <summary>
    /// The inputs of the LUT that computes <paramref name="bit"/>: its fanin, with logic inputs
    /// replaced by their own cuts (duplicating shared logic) while the set still has at most k
    /// inputs. A combinational loop is cut where it closes.
    /// </summary>
    private HashSet<Bit> Cut(Bit bit)
    {
        if (_cuts.TryGetValue(bit, out var known)) return known;
        var leaves = new HashSet<Bit>(_logicFanin[bit]);
        if (!_inProgress.Add(bit)) return leaves;
        // A function of more than k inputs is a tree of LUTs over its own fanin: expanding a wider
        // set almost never shrinks it, and the search would be quadratic in its width.
        bool changed = leaves.Count <= _k;
        // Each replacement moves one leaf deeper; a bound keeps any pathological netlist finite.
        for (int steps = 0; changed && steps < 64 * _k; steps++)
        {
            changed = false;
            foreach (var leaf in leaves.Where(l => _logicFanin.ContainsKey(l) && !_inProgress.Contains(l))
                         .OrderBy(l => l.Net).ThenBy(l => l.Index).ToList())
            {
                // The size after replacing `leaf` by its cut, counted without building the set:
                // only a replacement that still fits in k inputs is taken.
                var inner = Cut(leaf);
                if (inner.Contains(leaf)) continue;   // a loop back to the leaf itself: no progress
                int added = 0;
                foreach (var x in inner) if (!leaves.Contains(x)) added++;
                if (leaves.Count - 1 + added > _k) continue;
                leaves.Remove(leaf);
                leaves.UnionWith(inner);
                changed = true;
                break;
            }
        }
        _inProgress.Remove(bit);
        _cuts[bit] = leaves;
        return leaves;
    }

    private static bool IsLogic(CellKind kind) => kind is CellKind.AND or CellKind.NAND or CellKind.OR or CellKind.NOR
        or CellKind.XOR or CellKind.XNOR or CellKind.NOT or CellKind.MUX
        or CellKind.EQ or CellKind.NEQ or CellKind.LT or CellKind.LTE or CellKind.GT or CellKind.GTE
        or CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR;

    private static bool IsWiring(CellKind kind) => kind is CellKind.BUF or CellKind.CONCAT or CellKind.CONST
        or CellKind.TO_INTEGER or CellKind.TO_VECTOR or CellKind.RESIZE;

    // A shift or rotation by a constant only reroutes bits.
    private bool IsWiring(Cell cell) => IsWiring(cell.Kind) || ShiftAmount(cell) is not null;

    private long? ShiftAmount(Cell cell) =>
        cell.Kind is CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR
        && cell.Inputs.FirstOrDefault(p => p.Name == "N") is { } n ? _constantValue[N(n.NetId)] : null;

    // A ROM of fewer than 1024 bits is logic (a function of its selector); a bigger one is block RAM.
    private static bool RomInLuts(Cell cell) =>
        cell.Attrs is { } a
        && int.TryParse(a.GetValueOrDefault("N"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
        && int.TryParse(a.GetValueOrDefault("Element"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int e)
        && (long)n * e < 1024;

    /// <summary>The input bits output bit <paramref name="i"/> of the logic cell <paramref name="cell"/> is a function of.</summary>
    private Bit[] Fanin(Cell cell, int i)
    {
        int yw = W(N(cell.Outputs[0].NetId));
        var bits = new List<Bit>();
        switch (cell.Kind)
        {
            case CellKind.MUX:
                foreach (var p in cell.Inputs)
                    if (p.Name == "S") bits.AddRange(AllBits(N(p.NetId)));
                    else bits.Add(BitOf(N(p.NetId), i));
                break;
            case CellKind.EQ or CellKind.NEQ or CellKind.LT or CellKind.LTE or CellKind.GT or CellKind.GTE
                or CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR:
                foreach (var p in cell.Inputs) bits.AddRange(AllBits(N(p.NetId)));
                break;
            default:
                // Bitwise: bit i of each input; a one-bit result of wider inputs reduces them all.
                foreach (var p in cell.Inputs)
                {
                    int net = N(p.NetId);
                    if (yw == 1 && W(net) > 1) bits.AddRange(AllBits(net));
                    else bits.Add(BitOf(net, i));
                }
                break;
        }
        return [.. bits.Where(b => !_constant[b.Net]).Distinct()];
    }

    private Bit BitOf(int net, int i) => Resolve(new Bit(net, W(net) == 1 ? 0 : Math.Min(i, W(net) - 1)));

    private IEnumerable<Bit> AllBits(int net)
    {
        if (W(net) > WideCell)
        {
            for (int i = 0; i < W(net); i++) yield return new Bit(net, i);   // opaque: see WideCell
            yield break;
        }
        var seen = new HashSet<Bit>();
        for (int i = 0; i < W(net); i++)
        {
            var b = Resolve(new Bit(net, i));
            if (seen.Add(b)) yield return b;
        }
    }

    /// <summary>The bit that really drives <paramref name="bit"/>, looking through wiring with a known bit mapping.</summary>
    private Bit Resolve(Bit bit)
    {
        if (_alias.TryGetValue(bit, out var known)) return known;
        if (_driver[bit.Net] is not { } first || !IsWiring(first)) return bit;   // driven by logic or by nothing
        var path = new List<Bit>();
        var onPath = new HashSet<Bit>();
        var current = bit;
        // A wiring loop (a value inserted into itself) stops where it closes.
        while (onPath.Add(current) && _driver[current.Net] is { } cell && IsWiring(cell))
        {
            if (current != bit && _alias.TryGetValue(current, out var shortcut)) { current = shortcut; break; }
            if (MapThrough(cell, current) is not { } next) break;
            path.Add(current);
            current = next;
        }
        // Path compression: every bit on the way resolves to the same driver.
        foreach (var b in path) _alias[b] = current;
        _alias[bit] = current;
        return current;
    }

    private Wiring WiringOf(Cell cell)
    {
        if (!_wiring.TryGetValue(cell, out var w))
        {
            var a = cell.Inputs.FirstOrDefault(p => p.Name == "A");
            var b = cell.Inputs.FirstOrDefault(p => p.Name == "B");
            _wiring[cell] = w = new Wiring(cell.Kind, cell.Attrs?.GetValueOrDefault("Op"),
                a is null ? -1 : N(a.NetId), b is null ? -1 : N(b.NetId), Range(cell),
                cell.Inputs.Count > 0 ? N(cell.Inputs[0].NetId) : -1, cell.Inputs.Count);
        }
        return w;
    }

    /// <summary>The input bit the wiring cell <paramref name="cell"/> puts on output bit <paramref name="bit"/>; null when unknown.</summary>
    private Bit? MapThrough(Cell cell, Bit bit)
    {
        var w = WiringOf(cell);
        switch (w.Kind)
        {
            case CellKind.CONCAT when w.A >= 0 && w.B >= 0:
                int wb = W(w.B);
                return bit.Index < wb ? new Bit(w.B, bit.Index) : new Bit(w.A, Math.Min(bit.Index - wb, W(w.A) - 1));
            case CellKind.BUF when w.Op == "slice" && w.A >= 0 && w.Range is var (_, low):
                return new Bit(w.A, Math.Min(low + bit.Index, W(w.A) - 1));
            case CellKind.BUF when w.Op == "insert" && w.A >= 0 && w.B >= 0 && w.Range is var (high, low):
                return bit.Index >= low && bit.Index <= high ? new Bit(w.B, Math.Min(bit.Index - low, W(w.B) - 1)) : new Bit(w.A, bit.Index);
            case CellKind.BUF when w.Op is null or "&" && w.Inputs == 1 && w.A >= 0:
                return new Bit(w.A, Math.Min(bit.Index, W(w.A) - 1));
            case CellKind.TO_INTEGER or CellKind.TO_VECTOR or CellKind.RESIZE when w.First >= 0:
                return new Bit(w.First, Math.Min(bit.Index, W(w.First) - 1));
            case CellKind.SHL or CellKind.SHR or CellKind.ROL or CellKind.ROR when w.A >= 0 && ShiftAmount(cell) is long n:
            {
                // A fill bit is a constant: it maps to the (constant) amount net, which takes no LUT input.
                int width = W(w.A), amount = (int)Math.Clamp(n, 0, width);
                int from = w.Kind switch
                {
                    CellKind.SHL => bit.Index - amount,
                    CellKind.SHR => bit.Index + amount,
                    CellKind.ROL => ((bit.Index - amount) % width + width) % width,
                    _ => (bit.Index + amount) % width,
                };
                var amountNet = N(cell.Inputs.First(p => p.Name == "N").NetId);
                return from >= 0 && from < width ? new Bit(w.A, from) : new Bit(amountNet, 0);
            }
            default:
                return null;
        }
    }

    // `Range` = "high:low" or one index; other selector forms (fields, nested indexes) are unknown.
    private static (int High, int Low)? Range(Cell cell)
    {
        string? r = cell.Attrs?.GetValueOrDefault("Range");
        if (r is null) return null;
        var parts = r.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int l)) return (Math.Max(h, l), Math.Min(h, l));
        if (int.TryParse(r, out int i)) return (i, i);
        return null;
    }
}
