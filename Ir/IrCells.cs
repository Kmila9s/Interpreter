using Interpreter.Ir.Values;

namespace Interpreter.Ir;

/// <summary>
/// The objects of a runnable design as its front-end holds them (v3.3.1 G2): numbered (<see cref="IrSignal.Index"/>), each
/// with its declared value, and how a value the store holds packed is handed to the front-end's readers. Static: it never
/// holds a run's values (each run's <see cref="SignalStore"/> does).
/// </summary>
internal abstract class IrCells : IIrBoxing
{
    /// <summary>The number of objects (the store's size).</summary>
    public abstract int Count { get; }

    /// <summary>The ports and body objects (<see cref="IrDesign.Objects"/>), in order: what a run registers, settles and traces.</summary>
    public abstract IReadOnlyList<IrSignal> Objects { get; }

    /// <summary>The signal numbered <paramref name="index"/> (<see cref="IrSignal.Index"/>).</summary>
    public abstract IrSignal SignalAt(int index);

    /// <summary>The declared value of <paramref name="signal"/>, packed (what it holds outside any run).</summary>
    public abstract IrValue Declared(IrSignal signal);

    /// <summary>A packed value in the form the front-end's readers take it (its evaluator's boxed form).</summary>
    public abstract object Box(IrValue packed);

    /// <summary>A run's cell for <paramref name="signal"/>, holding its declared value.</summary>
    public abstract StoreCell NewCell(IrSignal signal);

    /// <summary>
    /// Writes <paramref name="packed"/> to the whole of <paramref name="signal"/> in the run of <paramref name="ctx"/>, from
    /// outside the design (a stimulus), as the front-end fits a value to the object's shape.
    /// </summary>
    public abstract void WriteWhole(EvalContext ctx, IrSignal signal, IrValue packed);
}

/// <summary>How a value a cell holds packed is handed to the front-end's readers (its evaluator's boxed form, v3.3.1 G2).</summary>
internal interface IIrBoxing
{
    /// <summary>A packed value in the form the front-end's readers take it.</summary>
    object Box(IrValue packed);
}
