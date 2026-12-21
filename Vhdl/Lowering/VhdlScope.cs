using System.Diagnostics;
using Parser.Models;

using Interpreter.Ir;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// Which <see cref="IrSignal"/> a parsed object stands for, inside one design or one subprogram
/// body (v3.2.4 D). The expression tree and the statement views resolve their operands here.
/// Keyed by the object itself (reference), never by name (<see cref="Variable"/> compares by
/// name) and never by what stands for it in a run (<c>EvalContext.ObjectOf</c> follows a
/// subprogram slot to its call's cell).
/// </summary>
internal sealed class VhdlScope(IrScope? parent = null) : IrScope
{
    private readonly Dictionary<Variable, IrSignal> _objects = new(ReferenceEqualityComparer.Instance);

    /// <summary>The enclosing scope (a subprogram's: the design of its first caller), or null.</summary>
    public VhdlScope? Parent { get; } = (VhdlScope?)parent;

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

/// <summary>The VHDL resolution of an <see cref="IrScope"/> (v3.3.1 G2: the IR holds scopes opaquely; every scope of this front-end is a <see cref="VhdlScope"/>).</summary>
internal static class VhdlScopeMembers
{
    extension(IrScope scope)
    {
        private VhdlScope Own => scope as VhdlScope
            ?? throw new InvalidOperationException($"internal: a {scope.GetType().Name} is not a scope of the VHDL front-end");

        /// <summary>Records that <paramref name="v"/> is <paramref name="signal"/>; the first binding of an object wins.</summary>
        public void Bind(Variable v, IrSignal signal) => scope.Own.Bind(v, signal);

        /// <summary>The IR object <paramref name="v"/> stands for here or in an enclosing scope; null when it is not a declared object.</summary>
        public IrSignal? Resolve(Variable v) => scope.Own.Resolve(v);

        /// <summary>The IR object of <paramref name="v"/>, declared here with <paramref name="describe"/> when it is not yet.</summary>
        public IrSignal Declare(Variable v, Func<Variable, IrSignal> describe) => scope.Own.Declare(v, describe);
    }
}
