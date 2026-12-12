namespace Interpreter.Synthesis;

/// <summary>
/// yosys's <c>flatten</c> (which <c>synth_ice40</c> runs before <c>fsm</c> and <c>abc</c>): each instance cell
/// (<c>BLACKBOX_COMPONENT</c>) is replaced by the netlist of the unit it instantiates, so the LUT mapping packs
/// cones across instance boundaries as yosys does (a full adder of two half adders is two LUTs, not five)
/// (v3.2.7 L5). The child's ports become internal nets, tied to the parent's nets by wiring (<c>BUF</c>).
/// </summary>
public static class NetlistFlattener
{
    /// <summary>The flat netlist and the instance cells it kept: no child, or a port that does not pair with a pin.</summary>
    public sealed record Result(Netlist Netlist, IReadOnlyList<Cell> Kept);

    /// <summary>
    /// <paramref name="netlist"/> with every instance cell for which <paramref name="childOf"/> gives a netlist
    /// (already flat) replaced by a copy of it. A cell whose pins do not pair, by name and width, with the
    /// child's ports is kept, with the cell in <see cref="Result.Kept"/>; so is one whose input pin is a port the
    /// child also drives (an <c>inout</c>: the wiring would give the net two drivers).
    /// </summary>
    public static Result Flatten(Netlist netlist, Func<Cell, Netlist?> childOf)
    {
        if (!netlist.Cells.Any(c => c.Kind == CellKind.BLACKBOX_COMPONENT)) return new Result(netlist, []);
        var width = netlist.Nets.ToDictionary(n => n.Id, n => n.Width, StringComparer.Ordinal);
        var nets = new List<Net>(netlist.Nets);
        var cells = new List<Cell>();
        var kept = new List<Cell>();
        foreach (var cell in netlist.Cells)
        {
            if (cell.Kind != CellKind.BLACKBOX_COMPONENT) { cells.Add(cell); continue; }
            var child = childOf(cell);
            var ports = child?.Ports.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            var driven = child?.Cells.SelectMany(c => c.Outputs).Select(p => p.NetId).ToHashSet(StringComparer.Ordinal);
            if (child is null || !cell.Inputs.Concat(cell.Outputs).All(p => ports!.TryGetValue(p.Name, out var port)
                    && width.GetValueOrDefault(p.NetId) == port.Width)
                || cell.Inputs.Any(p => driven!.Contains(ports![p.Name].NetId)))
            {
                cells.Add(cell);
                kept.Add(cell);
                continue;
            }
            Inline(cell, child, ports!, nets, cells);
        }
        return new Result(netlist with { Nets = nets, Cells = cells }, kept);
    }

    // The child's nets and cells, renamed under the instance cell's id; each pin wired to its port's net.
    private static void Inline(Cell instance, Netlist child, Dictionary<string, PortPin> ports, List<Net> nets, List<Cell> cells)
    {
        string prefix = instance.Id + "/";
        string Id(string net) => prefix + net;
        foreach (var net in child.Nets)
            nets.Add(net with
            {
                Id = Id(net.Id),
                Name = prefix + net.Name,
                Origin = net.Origin is NetOrigin.PortIn or NetOrigin.PortOut or NetOrigin.PortInOut ? NetOrigin.Internal : net.Origin,
            });
        foreach (var cell in child.Cells)
            cells.Add(cell with
            {
                Id = Id(cell.Id),
                Inputs = [.. cell.Inputs.Select(p => p with { NetId = Id(p.NetId) })],
                Outputs = [.. cell.Outputs.Select(p => p with { NetId = Id(p.NetId) })],
            });
        // An input pin drives the child's port net; an output pin is driven by it.
        foreach (var pin in instance.Inputs)
            cells.Add(new Cell($"{prefix}{pin.Name}_in", CellKind.BUF, [new Pin("A", pin.NetId)], [new Pin("Y", Id(ports[pin.Name].NetId))], instance.SourceLine));
        foreach (var pin in instance.Outputs)
            cells.Add(new Cell($"{prefix}{pin.Name}_out", CellKind.BUF, [new Pin("A", Id(ports[pin.Name].NetId))], [new Pin("Y", pin.NetId)], instance.SourceLine));
    }
}
