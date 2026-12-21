namespace Interpreter.Ir;

/// <summary>
/// An object's type as its declaration names it (v3.3.1 B): what the front-end knows of the type beyond the shape the
/// rest of <see cref="IrSignal"/> describes (kind, width, range, signedness, literals). A harness declares a port with
/// <see cref="Name"/>, and the engine resolves several drivers only for a <see cref="Resolved"/> type.
/// </summary>
/// <param name="Name">The type mark as declared (<c>std_logic_vector</c>, <c>unsigned</c>, <c>integer</c>, an enumeration's
/// name…), as the front-end spells it; null when the front-end does not know it.</param>
/// <param name="Resolved">True when several drivers of one element are resolved into one value (VHDL <c>std_logic</c> and
/// its subtypes); false when two drivers are an error (<c>bit</c>, <c>std_ulogic</c>, an enumeration). The front-end
/// decides; a type it does not know counts as resolved (no false «several sources» error).</param>
public sealed record IrType(string? Name, bool Resolved)
{
    /// <summary>A type the front-end does not name: resolved, as an unknown type is.</summary>
    public static IrType Unknown { get; } = new(null, true);
}
