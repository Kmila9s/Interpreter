using System.Runtime.CompilerServices;
using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// Where an object's value is while a run executes (v3.2.5 D9): a subprogram slot in its body's
/// current activation, a design object in the store of the run executing on this thread. The one
/// resolver of <see cref="Variable.SlotResolver"/>, installed when the engine's assembly loads.
/// </summary>
internal static class Slots
{
    [ModuleInitializer]
    internal static void Install() => Variable.SlotResolver = Resolve;

    private static IValueCell? Resolve(Variable v) => v.SlotOwner switch
    {
        Models.SubprogramBody => Models.Activation.ResolveSlot(v),
        DesignCells cells => Values.EvalContext.Ambient?.Store.CellOf(cells, v.SlotIndex),
        _ => null,
    };
}
