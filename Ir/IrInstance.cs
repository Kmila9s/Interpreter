using Interpreter.Ir.Expressions;

namespace Interpreter.Ir;

/// <summary>One association of a port map or generic map: the formal as written (null when positional), its position and its actual.</summary>
public sealed record IrAssociation(string? Formal, int Position, IrActual Actual)
{
    /// <summary>The formal's name without selectors (<c>d</c> for <c>d(3)</c>), or null when positional.</summary>
    public string? FormalName => Formal is null ? null : Formal.Split('(', '.')[0].Trim();
}

/// <summary>
/// A component or entity instantiated in a design body (v3.2.4 D): its label, the unit it
/// names, and its generic and port maps as written, each actual described in the parent's
/// objects. The child unit is resolved by the reader (<see cref="Bind"/> pairs the maps with a
/// child design's formals).
/// </summary>
public sealed class IrInstance
{
    private readonly Func<IReadOnlyList<IrAssociation>> _readGenerics, _readPorts;
    private IReadOnlyList<IrAssociation>? _generics, _ports;

    internal IrInstance(string label, string unit, string library, string? architecture, int sourceLine,
        Func<IReadOnlyList<IrAssociation>> generics, Func<IReadOnlyList<IrAssociation>> ports)
    {
        Label = label;
        Unit = unit;
        Library = library;
        Architecture = architecture;
        SourceLine = sourceLine;
        _readGenerics = generics;
        _readPorts = ports;
    }

    /// <summary>The instance label.</summary>
    public string Label { get; }

    /// <summary>The instantiated unit's name (entity or component), without its library.</summary>
    public string Unit { get; }

    /// <summary>The library named in the instantiation (<c>work</c> by default).</summary>
    public string Library { get; }

    /// <summary>The architecture named in <c>entity lib.e(arch)</c>, or null.</summary>
    public string? Architecture { get; }

    /// <summary>1-based line of the instantiation (0 when unknown).</summary>
    public int SourceLine { get; }

    /// <summary>The generic map, in the order written.</summary>
    public IReadOnlyList<IrAssociation> Generics => _generics ??= _readGenerics();

    /// <summary>The port map, in the order written.</summary>
    public IReadOnlyList<IrAssociation> Ports => _ports ??= _readPorts();

    /// <summary>
    /// The port map paired with <paramref name="child"/>'s ports: each port and its actual, by
    /// name or by position (a port the map does not name is open). A formal the child does
    /// not declare is an error that names the instance and the formal.
    /// </summary>
    public IReadOnlyList<(IrSignal Formal, IrActual Actual)> Bind(IrDesign child) => Pair(Ports, child.Ports, child.Names, "port");

    /// <summary>The generic map paired with <paramref name="child"/>'s generics (unmapped generics keep their default: open).</summary>
    public IReadOnlyList<(IrSignal Formal, IrActual Actual)> BindGenerics(IrDesign child) => Pair(Generics, child.Generics, child.Names, "generic");

    private IReadOnlyList<(IrSignal, IrActual)> Pair(IReadOnlyList<IrAssociation> map, IReadOnlyList<IrSignal> formals, IrNames names, string what)
    {
        var actuals = new IrActual?[formals.Count];
        foreach (var association in map)
        {
            int index = association.FormalName is { } name
                ? IndexOf(formals, name, names)
                : association.Position;
            if (index < 0 || index >= formals.Count)
                throw new InvalidOperationException(association.FormalName is { } formal
                    ? $"instance \"{Label}\" (line {SourceLine}) maps {what} \"{formal}\", which \"{Unit}\" does not declare (it declares: {string.Join(", ", formals.Select(f => f.Name))})"
                    : $"instance \"{Label}\" (line {SourceLine}) has {map.Count} positional {what} actuals but \"{Unit}\" declares {formals.Count} {what}s");
            actuals[index] = association.Actual;
        }
        return [.. formals.Select((f, i) => (f, actuals[i] ?? IrActual.Open(string.Empty)))];
    }

    private static int IndexOf(IReadOnlyList<IrSignal> formals, string name, IrNames names)
    {
        for (int i = 0; i < formals.Count; i++)
            if (names.Same(formals[i].Name, name)) return i;
        return -1;
    }
}
