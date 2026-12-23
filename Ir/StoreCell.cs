
namespace Interpreter.Ir;

/// <summary>
/// One object's value in a run's store (v3.2.5 D1, D9): while the run executes, the object reads
/// and writes it here, so the next run starts again from the declared value (the object's own).
/// Holds the value packed (<see cref="Packed"/>), and <see cref="Form"/>: how the front-end's readers took the value
/// last written, a mark only the front-end reads (v3.3.2 G1: the cell no longer keeps the object form a parsed writer
/// gave; the front-end boxes the packed value for its readers with this mark).
/// </summary>
/// <param name="value">The declared value, packed.</param>
/// <param name="kind">The type the value packs with.</param>
/// <param name="enumLiterals">The literals of an enumeration (what its values pack with); null for any other type.</param>
/// <param name="form">The front-end's mark for the declared value (0: the default form).</param>
internal sealed class StoreCell(IrValue value, IrTypeKind kind, IReadOnlyList<string>? enumLiterals, byte form)
{
    /// <summary>The value, packed.</summary>
    public IrValue Packed { get; private set; } = value;

    /// <summary>
    /// How the front-end's readers take the value (its mark, opaque here): given with each write of the front-end; a
    /// packed write without one (the scheduler's resolved values, v3.2.6 R2) resets it to 0, the default form.
    /// </summary>
    public byte Form { get; private set; } = form;

    /// <summary>The type the value packs with.</summary>
    public IrTypeKind Kind => kind;

    /// <summary>The literals of an enumeration, which its values pack with; null for any other type.</summary>
    public IReadOnlyList<string>? EnumLiterals => enumLiterals;

    /// <summary>Writes <paramref name="packed"/>, read in the default form (the scheduler's resolved values).</summary>
    public void Write(IrValue packed) => Write(packed, 0);

    /// <summary>
    /// The front-end's reading of the value last written (opaque here; v3.3.2 Z): what its readers box from
    /// <see cref="Packed"/> and <see cref="Form"/>, kept until the next write so a value read many times between writes
    /// is boxed once (the cell kept the object form until G1). Null until a reader sets it; every write clears it.
    /// </summary>
    public object? ReadMemo { get; set; }

    /// <summary>Writes <paramref name="packed"/>, read in the front-end's form <paramref name="form"/>.</summary>
    public void Write(IrValue packed, byte form)
    {
        Packed = packed;
        Form = form;
        ReadMemo = null;
    }
}
