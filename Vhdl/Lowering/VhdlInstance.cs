using Parser.Models;
using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// A VHDL component instance lowered to an <see cref="IrInstance"/> (v3.3.1 F): its names and line, and its association
/// lists read when a reader asks for them, each actual resolved in the parent's objects.
/// </summary>
internal sealed class VhdlInstance(ComponentInstance parsed, IrScope scope, AnalysisScope objects)
{
    private readonly IrScope _scope = scope;
    private readonly AnalysisScope _objects = objects;

    /// <summary>The IR instance of <paramref name="parsed"/>, its actuals resolved in <paramref name="objects"/>.</summary>
    public static IrInstance Lower(ComponentInstance parsed, IrScope scope, AnalysisScope objects)
    {
        var reader = new VhdlInstance(parsed, scope, objects);
        string name = parsed.EntityName;
        int dot = name.LastIndexOf('.');
        return new IrInstance(parsed.InstanceName, dot >= 0 ? name[(dot + 1)..] : name, dot > 0 ? name[..dot] : parsed.LibraryName,
            parsed.ArchitectureName, parsed.SourceLine,
            () => reader.Associations(parsed.GenericAssociations), () => reader.Associations(parsed.PortAssociations));
    }

    private string Label => parsed.InstanceName;

    private int SourceLine => parsed.SourceLine;

    public IReadOnlyList<IrAssociation> Associations(IReadOnlyList<string> written) =>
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
