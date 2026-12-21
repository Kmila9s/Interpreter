using Interpreter.Ir;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Synthesis;

/// <summary>
/// Turns a design described in the IR into a netlist (v3.2.4 G): its ports and signals, a black
/// box per component instance, and the cells of every process and concurrent statement
/// (generates already unrolled). Reads only the public IR.
/// </summary>
public static class Synthesizer
{
    internal const string AggregateTargetNote = "Aggregate assignment target (a, b) <= … not yet synthesised.";

    /// <summary>
    /// The netlist of <paramref name="design"/>; <paramref name="resolve"/> gives the unit an
    /// instance elaborates (a design hierarchy's, specialized by the generic map); an instance it
    /// does not resolve takes the interface of the entity the registry knows by that name.
    /// </summary>
    public static Netlist Synthesize(IrDesign design, Func<IrInstance, IrDesign?>? resolve = null)
    {
        ArgumentNullException.ThrowIfNull(design);
        var ctx = new SynthesisContext(design.Name, design.Names);
        foreach (var port in design.Ports) ctx.AddPort(port);
        foreach (var signal in design.Signals.Where(s => s.Kind != IrObjectKind.Constant)) ctx.NetOf(signal);
        foreach (var instance in design.Instances) ComponentSynthesizer.Synthesize(instance, resolve?.Invoke(instance) ?? ByName(design.Context, instance), ctx);
        foreach (var process in design.Processes) ProcessSynthesizer.Synthesize(process, ctx);
        return ctx.Build();
    }

    // A unit outside the hierarchy (another file the build scanned): its interface, by name.
    private static IrDesign? ByName(DesignContext load, IrInstance instance) =>
        load.Entities.GetEntity(instance.Unit) is { } entity
            ? Interpreter.Vhdl.Lowering.VhdlDesignAdapter.Interface(load, entity.Name, entity.Ports, entity.Generics)
            : null;
}
