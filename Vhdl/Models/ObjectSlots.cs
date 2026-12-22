using System.Runtime.CompilerServices;
using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// What holds a parsed object's value while a run executes, and its index there (v3.3.2 G2): a subprogram body (its
/// activations), for its formals, locals and loop parameters (v3.2.5 D7), or a design's objects (the run's store), for its
/// ports, signals, process variables and process loop parameters (D9, v3.2.7 C3b); none for any other object. The run
/// resolves it through its evaluation context: the object itself only declares — its value is the declared one.
/// </summary>
/// <remarks>
/// The binding is attached to the object by the front-end (a <see cref="ConditionalWeakTable{TKey, TValue}"/>, as
/// <c>VhdlDesignAdapter</c> attaches a unit's IR): it lives and dies with the object, as the fields
/// <c>Variable.SlotOwner</c>/<c>SlotIndex</c> it replaces did, so the parse's model carries no run binding. Bound once,
/// when the body is compiled or the design lowered; read by any run (thread-safe).
/// </remarks>
internal static class ObjectSlots
{
    private static readonly ConditionalWeakTable<Variable, Slot> Bound = new();

    /// <summary>The holder of an object's value and its index there.</summary>
    internal sealed class Slot(object owner, int index)
    {
        /// <summary>A <see cref="SubprogramBody"/> or the design's cells (<c>DesignCells</c>).</summary>
        public object Owner { get; } = owner;

        /// <summary>The object's index in its owner's activations or store.</summary>
        public int Index { get; } = index;
    }

    /// <summary>Binds <paramref name="v"/> to slot <paramref name="index"/> of <paramref name="owner"/> (a later binding replaces it).</summary>
    public static void Bind(Variable v, object owner, int index) => Bound.AddOrUpdate(v, new Slot(owner, index));

    /// <summary>The slot <paramref name="v"/> is bound to; null for an object no body or design holds.</summary>
    public static Slot? Of(Variable v) => Bound.TryGetValue(v, out var slot) ? slot : null;

    extension(Variable v)
    {
        /// <summary>What holds the object's value while a run executes (<see cref="Slot.Owner"/>); null for any other object.</summary>
        public object? SlotOwner => Of(v)?.Owner;

        /// <summary>The object's index in its owner (<see cref="Slot.Index"/>); -1 without an owner.</summary>
        public int SlotIndex => Of(v)?.Index ?? -1;
    }
}
