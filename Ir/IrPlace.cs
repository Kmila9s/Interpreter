namespace Interpreter.Ir;

/// <summary>What kind of scope a segment of an object's place is (v3.3.2 B).</summary>
public enum IrScopeKind
{
    /// <summary>An instance of a design unit (<c>u0 : entity work.adder</c>).</summary>
    Instance,
    /// <summary>One copy of a generate statement: an iteration (<see cref="IrScopeSegment.Index"/>) or the chosen branch.</summary>
    Generate,
    /// <summary>A block statement.</summary>
    Block,
}

/// <summary>One scope on the way from the top to an object (<see cref="IrPlace"/>).</summary>
/// <param name="Name">The label as written (the instance's, the generate's or the block's).</param>
/// <param name="Kind">What the label names.</param>
/// <param name="Index">For an iteration of a for-generate, its index; null otherwise.</param>
/// <param name="Unit">For an instance, the design unit it instantiates; null otherwise or when unknown.</param>
public sealed record IrScopeSegment(string Name, IrScopeKind Kind, int? Index = null, string? Unit = null)
{
    /// <summary>The scope's name as a hierarchy shows it: the label, with an iteration's index (<c>g(0)</c>, <c>g(-1)</c>).</summary>
    public string Display => Index is int i ? FormattableString.Invariant($"{Name}({i})") : Name;
}

/// <summary>
/// Where an object of a flattened design comes from (v3.3.2 B): the scopes from the top down to it, its own name there, and
/// its position among that scope's objects (ports in the unit's order, then signals in declaration order). The object's
/// <see cref="IrSignal.Name"/> stays the flat name the engine, the traces and the UI use.
/// </summary>
/// <param name="Path">The scopes from the top (empty for an object of the top itself).</param>
/// <param name="Leaf">The object's name inside its scope.</param>
/// <param name="Order">Its position among the objects of its scope; <see cref="int.MaxValue"/> when the front-end does not know it.</param>
public sealed record IrPlace(IReadOnlyList<IrScopeSegment> Path, string Leaf, int Order)
{
    /// <summary>The place of an object of the top, at <paramref name="order"/>.</summary>
    public static IrPlace Top(string leaf, int order) => new([], leaf, order);

    /// <summary>The path as text, <c>a0.f2.h0</c> (empty for the top).</summary>
    public string PathText => string.Join('.', Path.Select(s => s.Display));
}

/// <summary>
/// A scope of a flattened design and the scopes inside it, in instance order (v3.3.2 B, <see cref="IrDesign.ScopeTree"/>):
/// every instance, generate copy and block, also one that holds no object.
/// </summary>
/// <param name="Segment">The scope (null for the top).</param>
/// <param name="Children">The scopes inside it, in the order they appear.</param>
public sealed record IrScopeNode(IrScopeSegment? Segment, IReadOnlyList<IrScopeNode> Children)
{
    /// <summary>
    /// The objects of the scope that are another scope's object under a name of their own (an <c>inout</c> formal is its
    /// actual, LRM 6.5.6.3): no signal of the design, so no <see cref="IrSignal.Place"/>; a dump shows them here.
    /// </summary>
    public IReadOnlyList<IrAlias> Aliases { get; init; } = [];
}

/// <summary>An object of a scope that is another object, or a part of one (<see cref="IrScopeNode.Aliases"/>).</summary>
/// <param name="Leaf">Its name in the scope.</param>
/// <param name="Order">Its position among the scope's objects (as <see cref="IrPlace.Order"/>).</param>
/// <param name="Target">The flat name of the signal it is (<see cref="IrSignal.Name"/>); null when the front-end could not tell.</param>
/// <param name="Part">The part of the target it is (indices as the target declares them); null for the whole target.</param>
public sealed record IrAlias(string Leaf, int Order, string? Target, IrRange? Part)
{
    /// <summary>Its own declared range (the formal's, which a dump writes: <c>bus4[3:0]</c>); null for a scalar or when unknown.</summary>
    public IrRange? Range { get; init; }
}
