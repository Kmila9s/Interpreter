namespace Interpreter.Synthesis;

/// <summary>
/// yosys's <c>fsm_detect</c> / <c>fsm_recode</c> for the LUT estimate (v3.2.7 L4): a state register is recoded one-hot,
/// as <c>synth_ice40</c> does with its <c>auto</c> encoding for fewer than 32 states. The netlist the design reports
/// (its flip-flops, compared with <c>ghdl synth</c>, which keeps the declared encoding) does not change: this gives the
/// copy <see cref="LutMapper"/> maps.
/// <para>
/// A register is a state register when its next value is a tree of multiplexers whose leaves are constants or its own
/// value, and its value is read only by that tree and by comparisons with a constant (<c>state = S2</c>). Its states are
/// the constants of the tree. Each comparison <c>state = s</c> becomes the bit of s (<c>/=</c> its inverse, a constant
/// that is no state 0); the next value of the bit of s is the same tree whose leaves are 1 where they are s (the
/// register itself: the bit of s).
/// </para>
/// <para>
/// As <c>fsm_detect</c> (yosys 0.33), a register is left as declared when it is a port, when it has an explicit initial
/// value and no asynchronous control (GHDL hands yosys an init attribute), or when it is self-resetting: with every
/// comparison of the state false its next value is a constant — the 'X' default of a case that names every state.
/// </para>
/// </summary>
internal static class FsmRecode
{
    /// <summary>yosys's <c>fsm_recode</c> picks one-hot for an FSM of fewer states than this, binary from there on.</summary>
    private const int OneHotBelow = 32;

    /// <summary><paramref name="netlist"/> with each of its state registers one-hot; the same netlist when it has none.</summary>
    public static Netlist OneHot(Netlist netlist)
    {
        var nets = netlist.Nets.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var driver = new Dictionary<string, Cell>(StringComparer.Ordinal);
        var readers = new Dictionary<string, List<Cell>>(StringComparer.Ordinal);
        foreach (var cell in netlist.Cells)
        {
            foreach (var o in cell.Outputs) driver[o.NetId] = cell;
            foreach (var i in cell.Inputs)
            {
                if (!readers.TryGetValue(i.NetId, out var list)) readers[i.NetId] = list = [];
                list.Add(cell);
            }
        }
        var ports = netlist.Ports.Select(p => p.NetId).ToHashSet(StringComparer.Ordinal);

        var machines = new List<Machine>();
        foreach (var dff in netlist.Cells.Where(c => c.Kind == CellKind.DFF))
            if (Detect(dff, nets, driver, readers, ports) is { } machine) machines.Add(machine);
        if (machines.Count == 0) return netlist;

        var builder = new Builder(netlist);
        foreach (var machine in machines) builder.Recode(machine, nets, driver);
        return builder.Build();
    }

    private sealed record Machine(Cell Register, string Q, string D, HashSet<Cell> Tree, List<string> States, List<Cell> Comparisons);

    private static Machine? Detect(Cell dff, Dictionary<string, Net> nets, Dictionary<string, Cell> driver,
        Dictionary<string, List<Cell>> readers, HashSet<string> ports)
    {
        string? q = dff.Outputs.FirstOrDefault()?.NetId, d = dff.Inputs.FirstOrDefault(p => p.Name == "D")?.NetId;
        if (q is null || d is null || ports.Contains(q) || nets[q].Width < 2) return null;
        // "Register has an initialization value" (yosys skips it).
        if (dff.Attrs?.GetValueOrDefault("Init") == "true") return null;
        var tree = new HashSet<Cell>(ReferenceEqualityComparer.Instance);
        var states = new List<string>();
        if (!Leaves(d, q, nets, driver, tree, states) || states.Count < 2 || states.Count >= OneHotBelow) return null;
        var comparisons = new List<Cell>();
        foreach (var reader in readers.GetValueOrDefault(q) ?? [])
        {
            if (tree.Contains(reader)) continue;
            if (reader.Kind is not (CellKind.EQ or CellKind.NEQ) || Other(reader, q) is not { } other || nets[other].ConstValue is null) return null;
            comparisons.Add(reader);
        }
        // Read by nothing but its own next-state logic: yosys's opt_clean removes it before fsm runs.
        if (comparisons.Count == 0) return null;
        // "Circuit seems to be self-resetting": with every comparison of the state false, the next state is a constant
        // (a case that names every state: GHDL's default branch is a constant). The asynchronous controls are not part of it.
        string next = d;
        for (int i = int.TryParse(dff.Attrs?.GetValueOrDefault("AsyncControls"), out int n) ? n : 0; i > 0; i--)
            next = driver.TryGetValue(next, out var control) && control.Kind == CellKind.MUX ? control.Inputs.First(p => p.Name == "D0").NetId : next;
        var outcome = comparisons.ToDictionary(c => c.Outputs[0].NetId, c => c.Kind == CellKind.NEQ, StringComparer.Ordinal);
        if (ConstantWhenNoStateMatches(next, q, nets, driver, outcome) is not null) return null;
        return new Machine(dff, q, d, tree, states, comparisons);
    }

    // yosys's ConstEval of the next state with every comparison set: the constant it gives, or null when it reads the
    // register or a select that is not a comparison of the state.
    private static string? ConstantWhenNoStateMatches(string net, string q, Dictionary<string, Net> nets, Dictionary<string, Cell> driver,
        Dictionary<string, bool> outcome)
    {
        if (net == q) return null;
        if (nets[net].ConstValue is { } value) return Code(value);
        if (driver.TryGetValue(net, out var wire) && wire.Kind == CellKind.BUF)
            return ConstantWhenNoStateMatches(wire.Inputs[0].NetId, q, nets, driver, outcome);
        if (!driver.TryGetValue(net, out var mux) || mux.Kind != CellKind.MUX) return null;
        string select = mux.Inputs.First(p => p.Name == "S").NetId;
        if (!outcome.TryGetValue(select, out bool taken)) return null;
        return ConstantWhenNoStateMatches(mux.Inputs.First(p => p.Name == (taken ? "D1" : "D0")).NetId, q, nets, driver, outcome);
    }

    // The tree of multiplexers under `net`: true when its leaves are constants (collected) or the register's own value.
    private static bool Leaves(string net, string q, Dictionary<string, Net> nets, Dictionary<string, Cell> driver,
        HashSet<Cell> tree, List<string> states, HashSet<Cell>? path = null)
    {
        if (net == q) return true;
        if (nets[net].ConstValue is { } value)
        {
            string code = Code(value);
            if (!IsDontCare(code) && !states.Contains(code)) states.Add(code);
            return true;
        }
        if (!driver.TryGetValue(net, out var cell) || cell.Kind is not (CellKind.MUX or CellKind.BUF)) return false;
        // A loop back into the tree (a next value that keeps itself: a latch) is no multiplexer tree.
        path ??= new HashSet<Cell>(ReferenceEqualityComparer.Instance);
        if (path.Contains(cell)) return false;
        if (!tree.Add(cell)) return true;
        path.Add(cell);
        bool all = cell.Inputs.Where(p => p.Name != "S").All(p => Leaves(p.NetId, q, nets, driver, tree, states, path));
        path.Remove(cell);
        return all;
    }

    private static string? Other(Cell comparison, string q) =>
        comparison.Inputs.Select(p => p.NetId).Where(id => id != q).ToList() is [var only] ? only : null;

    private static string Code(string value) => value.Trim().Trim('"', '\'').ToLowerInvariant();

    // The default of a case that names every state (GHDL's 'X', Kmila's '-'): no state.
    private static bool IsDontCare(string code) => code.Length > 0 && code.All(c => c is '-' or 'x');

    /// <summary>The recoded copy: cells of the old encoding left out, one-hot ones added.</summary>
    private sealed class Builder(Netlist netlist)
    {
        private readonly HashSet<Cell> _dropped = new(ReferenceEqualityComparer.Instance);
        private readonly List<Net> _nets = [.. netlist.Nets];
        private readonly List<Cell> _cells = [];
        private int _next;

        public void Recode(Machine m, Dictionary<string, Net> nets, Dictionary<string, Cell> driver)
        {
            // The old register and its tree stay: once the comparisons read the one-hot bits, nothing the estimate
            // counts reaches them, unless a net of the tree is read elsewhere (a next-state signal), which keeps its value.
            var bits = m.States.ToDictionary(s => s, s => NewNet($"{nets[m.Q].Name}_onehot_{s}", NetOrigin.Internal));
            var memo = new Dictionary<(string, string), string>();
            foreach (var state in m.States)
            {
                string next = Next(m.D, state, m, bits, nets, driver, memo);
                _cells.Add(new Cell(NewId(), CellKind.DFF, [.. m.Register.Inputs.Select(p => p.Name == "D" ? p with { NetId = next } : p)],
                    [new Pin("Q", bits[state])], m.Register.SourceLine, m.Register.Attrs));
            }
            foreach (var comparison in m.Comparisons)
            {
                _dropped.Add(comparison);
                string code = Code(nets[Other(comparison, m.Q)!].ConstValue!);
                string bit = bits.TryGetValue(code, out var b) ? b : Constant(false);
                _cells.Add(new Cell(NewId(), comparison.Kind == CellKind.EQ ? CellKind.BUF : CellKind.NOT,
                    [new Pin("A", bit)], comparison.Outputs, comparison.SourceLine));
            }
        }

        // The next value of the bit of `state` where the old tree gives `net`.
        private string Next(string net, string state, Machine m, Dictionary<string, string> bits, Dictionary<string, Net> nets,
            Dictionary<string, Cell> driver, Dictionary<(string, string), string> memo)
        {
            if (net == m.Q) return bits[state];
            if (nets[net].ConstValue is { } value) return Constant(Code(value) == state);
            if (memo.TryGetValue((net, state), out var known)) return known;
            var mux = driver[net];
            if (mux.Kind == CellKind.BUF) return memo[(net, state)] = Next(mux.Inputs[0].NetId, state, m, bits, nets, driver, memo);
            string y = NewNet($"{nets[m.Q].Name}_next_{state}", NetOrigin.Internal);
            _cells.Add(new Cell(NewId(), CellKind.MUX,
                [.. mux.Inputs.Select(p => p.Name == "S" ? p : p with { NetId = Next(p.NetId, state, m, bits, nets, driver, memo) })],
                [new Pin("Y", y)], mux.SourceLine));
            return memo[(net, state)] = y;
        }

        private string Constant(bool one)
        {
            string id = one ? "fsm_onehot_const_1" : "fsm_onehot_const_0";
            if (!_nets.Any(n => n.Id == id)) _nets.Add(new Net(id, id, NetKind.Wire, 1, NetOrigin.Constant, null, one ? "1" : "0"));
            return id;
        }

        private string NewNet(string name, NetOrigin origin)
        {
            string id = $"fsm_onehot_{_next++}";
            _nets.Add(new Net(id, name, NetKind.Wire, 1, origin));
            return id;
        }

        private string NewId() => $"fsm_onehot_cell_{_next++}";

        public Netlist Build() =>
            netlist with { Nets = _nets, Cells = [.. netlist.Cells.Where(c => !_dropped.Contains(c)), .. _cells] };
    }
}
