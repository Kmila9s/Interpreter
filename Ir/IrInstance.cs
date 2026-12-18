using Interpreter.Ir.Expressions;
using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Lowering;
using Interpreter.Vhdl.Models;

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
    private readonly ComponentInstance _parsed;
    private readonly IrScope _scope;
    private readonly AnalysisScope _objects;
    private IReadOnlyList<IrAssociation>? _generics, _ports;

    internal IrInstance(ComponentInstance parsed, IrScope scope, AnalysisScope objects)
    {
        _parsed = parsed;
        _scope = scope;
        _objects = objects;
    }

    /// <summary>The instance label.</summary>
    public string Label => _parsed.InstanceName;

    /// <summary>The instantiated unit's name (entity or component), without its library.</summary>
    public string Unit => _parsed.EntityName.LastIndexOf('.') is int dot and >= 0 ? _parsed.EntityName[(dot + 1)..] : _parsed.EntityName;

    /// <summary>The library named in the instantiation (<c>work</c> by default).</summary>
    public string Library => _parsed.EntityName.LastIndexOf('.') is int dot and > 0 ? _parsed.EntityName[..dot] : _parsed.LibraryName;

    /// <summary>The architecture named in <c>entity lib.e(arch)</c>, or null.</summary>
    public string? Architecture => _parsed.ArchitectureName;

    /// <summary>1-based line of the instantiation (0 when unknown).</summary>
    public int SourceLine => _parsed.SourceLine;

    /// <summary>The generic map, in the order written.</summary>
    public IReadOnlyList<IrAssociation> Generics => _generics ??= Associations(_parsed.GenericAssociations);

    /// <summary>The port map, in the order written.</summary>
    public IReadOnlyList<IrAssociation> Ports => _ports ??= Associations(_parsed.PortAssociations);

    /// <summary>
    /// The port map paired with <paramref name="child"/>'s ports: each port and its actual, by
    /// name or by position (a port the map does not name is open). A formal the child does
    /// not declare is an error that names the instance and the formal.
    /// </summary>
    public IReadOnlyList<(IrSignal Formal, IrActual Actual)> Bind(IrDesign child) => Pair(Ports, child.Ports, "port");

    /// <summary>The generic map paired with <paramref name="child"/>'s generics (unmapped generics keep their default: open).</summary>
    public IReadOnlyList<(IrSignal Formal, IrActual Actual)> BindGenerics(IrDesign child) => Pair(Generics, child.Generics, "generic");

    private IReadOnlyList<(IrSignal, IrActual)> Pair(IReadOnlyList<IrAssociation> map, IReadOnlyList<IrSignal> formals, string what)
    {
        var actuals = new IrActual?[formals.Count];
        foreach (var association in map)
        {
            int index = association.FormalName is { } name
                ? IndexOf(formals, name)
                : association.Position;
            if (index < 0 || index >= formals.Count)
                throw new InvalidOperationException(association.FormalName is { } formal
                    ? $"instance \"{Label}\" (line {SourceLine}) maps {what} \"{formal}\", which \"{Unit}\" does not declare (it declares: {string.Join(", ", formals.Select(f => f.Name))})"
                    : $"instance \"{Label}\" (line {SourceLine}) has {map.Count} positional {what} actuals but \"{Unit}\" declares {formals.Count} {what}s");
            actuals[index] = association.Actual;
        }
        return [.. formals.Select((f, i) => (f, actuals[i] ?? IrActual.Open(string.Empty)))];
    }

    private static int IndexOf(IReadOnlyList<IrSignal> formals, string name)
    {
        for (int i = 0; i < formals.Count; i++)
            if (formals[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private IReadOnlyList<IrAssociation> Associations(IReadOnlyList<string> written) =>
        [.. written.Select((text, i) =>
        {
            var sides = VhdlText.TopLevelSplit(text, "=>");
            string? formal = sides.Count > 1 ? sides[0].Trim() : null;
            return new IrAssociation(formal, i, Actual(sides[^1].Trim()));
        })];

    /// <summary>What an actual is: <c>open</c>, an object (whole or a part), or an expression read as a value.</summary>
    private IrActual Actual(string text)
    {
        if (text.Length == 0 || text.Equals("open", StringComparison.OrdinalIgnoreCase)) return IrActual.Open(text);
        if (AssignmentTarget.Resolve(text, _objects) is { } target)
            return new IrActual(IrActualKind.Object, text, _scope.Resolve(target.Base), VhdlExpressionTree.PathOf(target.Path, _scope));
        try
        {
            var expression = ExpressionCompiler.Compile(text, _objects, SourceLine);
            return new IrActual(IrActualKind.Expression, text, Value: expression.RootIn(_scope));
        }
        catch (ParserException e)
        {
            // Kept, not thrown: the parent design is valid VHDL as analysed; the reader that needs
            // the actual (synthesis, hierarchy) reports this reason with the instance.
            return new IrActual(IrActualKind.Expression, text, Value: new IrOpaque(text, $"the actual of instance \"{Label}\" does not compile: {e.Message}"));
        }
    }
}
