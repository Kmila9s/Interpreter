using Parser.Models;

namespace Interpreter.Ir;

/// <summary>The direction of a port.</summary>
public enum IrPortMode
{
    /// <summary>Driven from outside, read inside.</summary>
    In,
    /// <summary>Driven inside.</summary>
    Out,
    /// <summary>Driven from both sides (resolved).</summary>
    InOut,
    /// <summary>Driven inside and readable inside (VHDL <c>buffer</c>).</summary>
    Buffer,
}

/// <summary>What a design object is: where it is declared and whether it can change.</summary>
public enum IrObjectKind
{
    /// <summary>A port of the design unit (<see cref="IrSignal.PortMode"/> says its direction).</summary>
    Port,
    /// <summary>A generic (constant for the run).</summary>
    Generic,
    /// <summary>A signal declared in the body (architecture, block).</summary>
    Signal,
    /// <summary>A constant declared in the body or in a process.</summary>
    Constant,
    /// <summary>A process-local variable.</summary>
    Variable,
    /// <summary>A formal parameter of a subprogram (v3.2.4: the subprogram views).</summary>
    Parameter,
    /// <summary>The parameter of a <c>for</c> loop (constant inside each iteration).</summary>
    LoopParameter,
}

/// <summary>The language-neutral logic type of an object.</summary>
public enum IrTypeKind
{
    /// <summary>One resolved/unresolved logic value (9 values: U X 0 1 Z W L H -).</summary>
    Logic,
    /// <summary>A vector of logic values (also signed/unsigned: see <see cref="IrSignal.Signed"/>).</summary>
    LogicVector,
    /// <summary>One two-valued bit.</summary>
    Bit,
    /// <summary>true/false.</summary>
    Boolean,
    /// <summary>An integer (or an integer subtype).</summary>
    Integer,
    /// <summary>An enumeration (<see cref="IrSignal.EnumLiterals"/>).</summary>
    Enum,
    /// <summary>A record (<see cref="IrSignal.Layout"/>).</summary>
    Record,
    /// <summary>An array of elements that are not plain logic values (memories, arrays of records).</summary>
    Array,
    /// <summary>One character.</summary>
    Character,
    /// <summary>A character string.</summary>
    String,
    /// <summary>A type the front-end could not classify.</summary>
    Unknown,
    /// <summary>A physical time value (<c>now</c>, delays); only expressions have it.</summary>
    Time,
    /// <summary>A floating-point number (<c>real</c>, IEEE 754 double, v3.2.5 E).</summary>
    Real,
}

/// <summary>A declared index range: <c>Left</c> to/downto <c>Right</c>.</summary>
public sealed record IrRange(int Left, int Right, bool Downto);

/// <summary>
/// One object of a design (port, generic, signal, constant or process variable) as plain,
/// language-neutral data: what it is and its shape, never its value. A front-end produces it
/// (<see cref="Interpreter.Vhdl.Lowering.VhdlDesignAdapter"/>); the run holds the value elsewhere (the engine's
/// store; until v3.2.5, the parsed object). Compared by reference: two
/// objects with the same shape are different objects.
/// </summary>
public sealed class IrSignal
{
    /// <summary>The declared name.</summary>
    public required string Name { get; init; }

    /// <summary>Where it is declared.</summary>
    public required IrObjectKind Kind { get; init; }

    /// <summary>The direction of a port; null for any other kind.</summary>
    public IrPortMode? PortMode { get; init; }

    /// <summary>Its logic type.</summary>
    public required IrTypeKind Type { get; init; }

    /// <summary>Declared width in bits (1 for a scalar); 0 when the front-end does not know it (the value's length then tells).</summary>
    public required int Width { get; init; }

    /// <summary>The declared index range, or null when it has none (scalars, unconstrained).</summary>
    public IrRange? Range { get; init; }

    /// <summary>The type as its declaration names it, and whether several drivers resolve (v3.3.1 B).</summary>
    public IrType DeclaredType { get; init; } = IrType.Unknown;

    /// <summary>
    /// Where the object comes from in the design's hierarchy (v3.3.2 B): its scopes, its own name and its position there.
    /// Null for an object that is not part of a design's hierarchy (a subprogram's, a loop parameter).
    /// </summary>
    public IrPlace? Place { get; init; }
    /// <summary>True for a vector read as a signed number (VHDL <c>signed</c>).</summary>
    public bool Signed { get; init; }

    /// <summary>The fields of a record (<see cref="IrTypeKind.Record"/>), or null.</summary>
    public RecordLayout? Layout { get; init; }

    /// <summary>The literals of an enumeration (<see cref="IrTypeKind.Enum"/>), or null.</summary>
    public IReadOnlyList<string>? EnumLiterals { get; init; }

    /// <summary>The values an integer subtype allows (<c>natural</c>, <c>range 0 to 15</c>): low and high; null for anything else.</summary>
    public (long Low, long High)? ValueRange { get; init; }

    /// <summary>Width of one element of an array (<see cref="IrTypeKind.Array"/>): a memory word; 0 otherwise.</summary>
    public int ElementWidth { get; init; }

    /// <summary>
    /// True when one element of an array reads as a signed number: an array of <c>signed</c>, or of integers whose
    /// range has negatives (v3.2.8 L2).
    /// </summary>
    public bool ElementSigned { get; init; }

    /// <summary>Number of elements of an array (<see cref="IrTypeKind.Array"/>); 0 otherwise.</summary>
    public int Length { get; init; }

    /// <summary>
    /// The value of a constant or generic as declared (its text: bits, a number, a literal), for
    /// folding when a design is described (synthesis, resources); null for anything else or
    /// when the front-end does not know it.
    /// </summary>
    public string? StaticValue { get; init; }

    /// <summary>
    /// The value a variable starts with (its declaration's initial value as text; for a subprogram's variable,
    /// what each call starts from), for describing a call (synthesis folds it); null for anything else or
    /// when the front-end does not know it (v3.2.6 L).
    /// </summary>
    public string? InitialValue { get; init; }

    /// <summary>
    /// True when the declaration gives an explicit initial value (<c>signal state : state_t := C0;</c>): GHDL hands it to
    /// yosys as an init attribute, which keeps a register from being recoded as an FSM (v3.2.7 L4).
    /// </summary>
    public bool HasInitializer { get; init; }

    /// <summary>
    /// True for an implicit signal a front-end creates for an attribute (<c>S'delayed(T)</c>, LRM 16.2.3, v3.2.7 G145):
    /// a signal of the design in every respect, but not one the user declared, so runs do not record it (GHDL does not dump it).
    /// </summary>
    public bool IsImplicit { get; init; }

    /// <summary>
    /// Its number among the objects of its design (dense, from 0, in the order the front-end lowered
    /// them): where a run keeps its value. -1 for a signal no design holds (a hand-built one).
    /// </summary>
    public int Index { get; internal set; } = -1;

    /// <inheritdoc />
    public override string ToString() => $"{Kind} {Name} : {Type}[{Width}]";
}
