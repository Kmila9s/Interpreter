using System.Globalization;
using Interpreter.Ir;

namespace Interpreter.Synthesis;

/// <summary>A design's estimated FPGA resources.</summary>
/// <param name="FlipFlops">Register bits (memories are block RAM, not flip-flops).</param>
/// <param name="LUTs">Look-up tables, weighted per cell.</param>
/// <param name="DSPSlices">DSP blocks (multipliers, dividers, wide adders).</param>
/// <param name="BRAMBlocks">Block RAMs of the fabric the memories take (those as big as its smallest block RAM).</param>
/// <param name="IOPins">Bits of the ports.</param>
/// <param name="ClockSignals">The distinct clocks of the registers.</param>
public sealed record ResourceUsage(int FlipFlops, int LUTs, int DSPSlices, double BRAMBlocks, int IOPins, IReadOnlyList<string> ClockSignals)
{
    /// <summary>How many distinct clocks drive registers.</summary>
    public int ClockDomains => ClockSignals.Count;

    /// <summary>No resources.</summary>
    public static ResourceUsage None { get; } = new(0, 0, 0, 0, 0, []);
}

/// <summary>
/// Estimates resources from the synthesized netlist (v3.2.4 H): one register inference, the
/// synthesis's, so the estimate and the schematic never disagree. Flip-flops are the bits of the
/// DFF cells that are not memories; clocks the distinct nets on their CLK pins; LUTs the logic
/// packed into k-input LUTs (<see cref="LutMapper"/>, v3.2.5); DSPs a weight per cell on a fabric with hard multipliers; block RAM
/// the distinct memories the RAM/ROM cells use; I/O the ports' bits.
/// </summary>
public static class ResourceEstimator
{
    /// <summary>
    /// The resources of <paramref name="netlist"/>, the netlist of <paramref name="design"/>, on the fabric
    /// <paramref name="fabric"/> (<see cref="FabricProfile.Default"/> when the device is not known).
    /// </summary>
    public static ResourceUsage Estimate(Netlist netlist, IrDesign design, FabricProfile? fabric = null)
    {
        fabric ??= FabricProfile.Default;
        using var load = design.Context.Enter(); // the registries of the design's load (v3.2.7 C1)
        var widthOf = netlist.Nets.ToDictionary(n => n.Id, n => n.Width);
        var nameOf = netlist.Nets.ToDictionary(n => n.Id, n => n.Name);
        int flipFlops = 0, luts, dsps = 0;
        var clocks = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var memories = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        // A RAM is a memory register (Memory=true: written by a computed index alone); a memory
        // also written at fixed indexes is registers (as ghdl synth), and its reads are not a RAM.
        var rams = netlist.Cells.Where(c => c.Kind == CellKind.DFF && c.Attrs?.GetValueOrDefault("Memory") == "true")
            .Select(c => c.Attrs!.GetValueOrDefault("Source")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A register loaded straight from a RAM read is the memory's registered read port (block
        // RAM has its output register inside, and ghdl synth folds it into the memory): not flip-flops.
        var ramReadNets = netlist.Cells
            .Where(c => c.Kind == CellKind.RAM_READ && c.Attrs?.GetValueOrDefault("Source") is { } src && rams.Contains(src))
            .SelectMany(c => c.Outputs).Select(p => p.NetId).ToHashSet(StringComparer.Ordinal);
        foreach (var cell in netlist.Cells)
        {
            int width = cell.Outputs.Count > 0 ? widthOf.GetValueOrDefault(cell.Outputs[0].NetId, 1) : 1;
            switch (cell.Kind)
            {
                case CellKind.DFF:
                    if (cell.Inputs.FirstOrDefault(p => p.Name == "CLK") is { } clk) clocks.Add(nameOf.GetValueOrDefault(clk.NetId, clk.NetId));
                    if (cell.Attrs?.GetValueOrDefault("Memory") != "true"
                        && !(cell.Inputs.FirstOrDefault(p => p.Name == "D") is { } d && ramReadNets.Contains(d.NetId)))
                        flipFlops += width;
                    break;
                // Adders ride the carry chain (LUTs), never a DSP block; without hard multipliers, multipliers
                // and dividers are LUTs too (LutMapper).
                case CellKind.MUL or CellKind.POW when fabric.DspWidth > 0:
                    dsps += Math.Max(1, (width + fabric.DspWidth - 1) / fabric.DspWidth);
                    break;
                case CellKind.DIV or CellKind.MOD when fabric.DspWidth > 0:
                    dsps += 1;
                    break;
                case CellKind.RAM_READ or CellKind.RAM_WRITE or CellKind.ROM_LOOKUP:
                    if (cell.Attrs is { } a && a.TryGetValue("Source", out var source)
                        && (cell.Kind == CellKind.ROM_LOOKUP || rams.Contains(source))
                        && int.TryParse(a.GetValueOrDefault("N"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
                        && int.TryParse(a.GetValueOrDefault("Element"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int element))
                        memories[source] = Math.Max(memories.GetValueOrDefault(source), (long)n * element);
                    break;
            }
        }
        // LUTs: the logic packed into the fabric's LUTs (LutMapper), not a weight per cell.
        luts = LutMapper.Count(netlist, fabric);
        double bram = fabric.BramBits <= 0 ? 0
            : memories.Values.Where(bits => bits >= fabric.MinBramBits).Sum(bits => Math.Ceiling(bits / (double)fabric.BramBits));
        int io = design.Ports.Sum(SynthWidth.Of);
        return new ResourceUsage(flipFlops, luts, dsps, bram, io, [.. clocks]);
    }

    /// <summary>The LUTs of <paramref name="netlist"/> on <paramref name="fabric"/>, by where they come from (<c>lutcheck --why</c>).</summary>
    public static LutEstimate LutsOf(Netlist netlist, FabricProfile? fabric = null) => LutMapper.Estimate(netlist, fabric);

    /// <summary>
    /// The resources of <paramref name="root"/> with everything it instantiates: its own
    /// (<paramref name="self"/>) plus one copy of each instance's subtree (<paramref name="resolve"/>
    /// gives the unit, specialized by its generic map); the I/O is the root's; a unit already on
    /// the path (a cycle) is not counted again.
    /// </summary>
    public static ResourceUsage Hierarchical(IrDesign root, Func<IrDesign, ResourceUsage> self, Func<IrInstance, IrDesign?> resolve)
    {
        var whole = Sum(root, self, resolve, new HashSet<IrDesign>(ReferenceEqualityComparer.Instance));
        return whole with { IOPins = self(root).IOPins };
    }

    private static ResourceUsage Sum(IrDesign design, Func<IrDesign, ResourceUsage> self, Func<IrInstance, IrDesign?> resolve, HashSet<IrDesign> path)
    {
        var total = self(design);
        if (!path.Add(design)) return ResourceUsage.None;
        try
        {
            foreach (var instance in design.Instances)
            {
                if (resolve(instance) is not { } child) continue;
                var sub = Sum(child, self, resolve, path);
                total = new ResourceUsage(total.FlipFlops + sub.FlipFlops, total.LUTs + sub.LUTs, total.DSPSlices + sub.DSPSlices,
                    total.BRAMBlocks + sub.BRAMBlocks, total.IOPins, [.. total.ClockSignals.Union(sub.ClockSignals, StringComparer.OrdinalIgnoreCase)]);
            }
            return total;
        }
        finally { path.Remove(design); }
    }
}
