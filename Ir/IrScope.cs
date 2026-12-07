using System.Diagnostics;
using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// Which <see cref="IrSignal"/> a parsed object stands for, inside one design or one subprogram
/// body (v3.2.4 D). The expression tree and the statement views resolve their operands here.
/// Keyed by the object itself (reference), never by name (<see cref="Variable"/> compares by
/// name) and never by what stands for it in a run (<see cref="Values.EvalContext.ObjectOf"/> follows a
/// subprogram slot to its call's cell).
/// </summary>
internal sealed class IrScope(IrScope? parent = null)
{
    private readonly Dictionary<Variable, IrSignal> _objects = new(ReferenceEqualityComparer.Instance);

    /// <summary>The enclosing scope (a subprogram's: the design of its first caller), or null.</summary>
    public IrScope? Parent { get; } = parent;

    /// <summary>Records that <paramref name="v"/> is <paramref name="signal"/>; the first binding of an object wins.</summary>
    public void Bind(Variable v, IrSignal signal)
    {
        if (_objects.TryGetValue(v, out var bound))
        {
            Debug.Assert(ReferenceEquals(bound, signal), $"internal: '{v.Name}' is already bound to another IR object");
            return;
        }
        _objects[v] = signal;
    }

    /// <summary>The IR object <paramref name="v"/> stands for here or in an enclosing scope; null when it is not a declared object.</summary>
    public IrSignal? Resolve(Variable v) =>
        _objects.TryGetValue(v, out var signal) ? signal : Parent?.Resolve(v);

    /// <summary>The IR object of <paramref name="v"/>, declared here with <paramref name="describe"/> when it is not yet.</summary>
    public IrSignal Declare(Variable v, Func<Variable, IrSignal> describe)
    {
        if (_objects.TryGetValue(v, out var signal)) return signal;
        signal = describe(v);
        _objects[v] = signal;
        return signal;
    }
}
