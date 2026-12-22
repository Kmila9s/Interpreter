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

    /// <summary>
    /// For a record, its leaf fields in declaration order (nested records flattened, v3.3.1 G1b): where each sits in the
    /// record's value and how it is dumped; null for any other type.
    /// </summary>
    public IReadOnlyList<IrRecordLeaf>? RecordLeaves { get; init; }

    /// <summary>
    /// The design unit (a package) that declares the type, as the front-end found it (v3.3.2 F): a harness in the same
    /// language makes the type visible with it. Null for a type of the language's standard libraries, one the unit
    /// declares itself, or one the front-end does not place.
    /// </summary>
    public string? Origin { get; init; }
}

/// <summary>A leaf field of a record (<see cref="IrType.RecordLeaves"/>).</summary>
/// <param name="Path">The field's path from the record (<c>hdr.len</c>); its scopes are the nested records.</param>
/// <param name="Name">The field's own name.</param>
/// <param name="Offset">Where its characters start in the record's value.</param>
/// <param name="Width">How many characters it takes.</param>
/// <param name="IsInteger">True for an integer field (held as binary, dumped as an integer).</param>
/// <param name="Signed">True when an integer field's binary is two's complement.</param>
public sealed record IrRecordLeaf(string Path, string Name, int Offset, int Width, bool IsInteger, bool Signed)
{
    /// <summary>
    /// The field's class (v3.3.2 F, engine queue M14): <see cref="IrTypeKind.Logic"/> or <see cref="IrTypeKind.Bit"/> for one
    /// logic value, <see cref="IrTypeKind.LogicVector"/> for a vector (also of one element), <see cref="IrTypeKind.Integer"/>,
    /// <see cref="IrTypeKind.Boolean"/>, <see cref="IrTypeKind.Enum"/>, <see cref="IrTypeKind.Real"/> or <see cref="IrTypeKind.Array"/>.
    /// </summary>
    public IrTypeKind Kind { get; init; } = IrTypeKind.LogicVector;

    /// <summary>The field's type as its declaration names it (<c>std_logic</c>, <c>unsigned</c>, an enumeration's name…).</summary>
    public IrType Type { get; init; } = IrType.Unknown;

    /// <summary>The literals of an enumerated field, in position order; null for any other.</summary>
    public IReadOnlyList<string>? EnumLiterals { get; init; }

    /// <summary>
    /// The field's characters before anything is written: the same value the record object starts with, by the load's
    /// initial-value rules (a <c>signed</c> of numeric_bit starts at <c>'0'</c>, of numeric_std at <c>'U'</c>; an integer,
    /// enumeration or boolean at 0).
    /// </summary>
    public string InitialBits { get; init; } = string.Empty;

    /// <summary>
    /// What the field's <paramref name="bits"/> mean, as the waveform shows them: a <see cref="long"/> for an integer, a
    /// <see cref="bool"/> for a boolean, the literal for an enumeration (the bits when the index is out of range), a
    /// <see cref="double"/> for a real, and the bits as they are for logic and vectors.
    /// </summary>
    public object Decode(string bits) => IrCodec.DecodeField(Kind, bits, Signed, EnumLiterals);
}
