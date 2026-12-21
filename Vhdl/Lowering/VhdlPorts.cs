using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;
using Interpreter.Ir;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// A port path written in VHDL — a port name, optionally followed by index, slice or field selectors
/// (<c>v(3)</c>, <c>v(5 downto 2)</c>, <c>p.lo</c>) — resolved against a design's ports (v3.2.6 A: the
/// syntax lives in the VHDL front-end, never in <see cref="IrDesign"/>; the UI, the CLI and the API reach it
/// through <c>IHdlFrontend.ResolvePort</c>).
/// </summary>
public static class VhdlPorts
{
    // The port cells of each run's store, built once (a stimulus resolves one path per port, clock and initial).
    // Safe across threads (v3.2.7 C7b): the table publishes one scope per store, and a scope built by a thread that
    // lost the race is equal to it (the same ports, read-only) and dropped.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DesignCells, AnalysisScope> PortScopes = new();

    /// <summary>
    /// The port of <paramref name="design"/> that <paramref name="path"/> names (case-insensitive, as VHDL)
    /// and the part its selectors select; null when no port has that name or the selectors do not apply.
    /// </summary>
    public static IrPortRef? Resolve(IrDesign design, string path)
    {
        var cells = DesignCells.Of(design.Cells);
        var ports = PortScopes.GetValue(cells, _ => new AnalysisScope(design.Context, design.Ports.Select(cells.Cell)));
        return AssignmentTarget.Resolve(path, ports) is { } target && cells.SignalOf(target.Base) is { } port
            ? new IrPortRef(port, target.IsPartial ? new IrPath(path, target) : null)
            : null;
    }
}
