using Interpreter.Ir;

namespace Interpreter.Synthesis;

/// <summary>
/// One <c>BLACKBOX_COMPONENT</c> cell per instance (v3.2.4 G), its pins on the parent's nets:
/// each port map actual described in the IR (a part <c>c(4)</c> is the part's net, S13; an
/// expression is synthesized; <c>open</c> has no pin), the direction from the child's interface.
/// </summary>
internal static class ComponentSynthesizer
{
    public static void Synthesize(IrInstance instance, IrDesign? child, SynthesisContext ctx)
    {
        string group = $"component: {instance.Label} : {instance.Unit}";
        var frame = new BodySynthesizer(ctx, group);
        var expressions = frame.Expressions(instance.SourceLine);
        var inputs = new List<Pin>();
        var outputs = new List<Pin>();
        // The port map paired with the unit's ports; a map that names a port the unit does not
        // declare (another entity of that name, a stale component) draws the pins as mapped,
        // with the reason (v3.2.4: synthesis of the rest of the design goes on).
        IReadOnlyList<(IrSignal Formal, IrActual Actual)>? bound = null;
        if (child is not null)
        {
            try { bound = instance.Bind(child); }
            catch (InvalidOperationException e)
            {
                ctx.AddDiagnostic("ComponentPortMismatch", $"{e.Message}; its pins are drawn as mapped", group);
            }
        }
        else
        {
            ctx.AddDiagnostic("UnresolvedComponent",
                $"instance \"{instance.Label}\" (line {instance.SourceLine}): unit \"{instance.Unit}\" was not found; its pins are drawn as inputs, named as mapped",
                group);
        }
        if (bound is not null)
        {
            foreach (var (formal, actual) in bound)
            {
                if (actual.Kind == IrActualKind.Open || actual.Value is null) continue;
                var pin = new Pin(formal.Name, expressions.Of(actual.Value).Id);
                if (formal.PortMode is IrPortMode.Out or IrPortMode.Buffer) outputs.Add(pin);
                else inputs.Add(pin);
            }
        }
        else
        {
            foreach (var association in instance.Ports)
            {
                if (association.Actual.Kind == IrActualKind.Open || association.Actual.Value is null) continue;
                inputs.Add(new Pin(association.FormalName ?? $"p{association.Position}", expressions.Of(association.Actual.Value).Id));
            }
        }
        ctx.AddCell(CellKind.BLACKBOX_COMPONENT, inputs, outputs, group, new Dictionary<string, string>
        {
            ["Op"] = instance.Unit,
            ["Instance"] = instance.Label,
            ["Component"] = instance.Unit,
        });
    }
}
