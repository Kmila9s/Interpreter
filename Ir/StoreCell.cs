using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// One object's value in a run's store (v3.2.5 D1, plan v325CD A6): the parsed object forwards
/// its value here while the run lasts, so the next run starts again from the declared value
/// (the object's own, never written while bound). Holds the boxed value the engine writes; the
/// packed form follows in D2, when the scheduler and the history read the store directly.
/// </summary>
internal sealed class StoreCell(object value) : IValueCell
{
    /// <inheritdoc />
    public object Value { get; set; } = value;
}
