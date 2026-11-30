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
        if (child is not null)
        {
            foreach (var (formal, actual) in instance.Bind(child))
            {
                if (actual.Kind == IrActualKind.Open || actual.Value is null) continue;
                var pin = new Pin(formal.Name, expressions.Of(actual.Value).Id);
                if (formal.PortMode is IrPortMode.Out or IrPortMode.Buffer) outputs.Add(pin);
                else inputs.Add(pin);
            }
        }
        else
        {
            ctx.AddDiagnostic("UnresolvedComponent",
                $"instance \"{instance.Label}\" (line {instance.SourceLine}): unit \"{instance.Unit}\" was not found; its pins are drawn as inputs, named as mapped",
                group);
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
