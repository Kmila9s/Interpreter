
namespace Interpreter.Ir;

/// <summary>
/// One object's value in a run's store (v3.2.5 D1, D9): while the run executes, the object reads
/// and writes it here, so the next run starts again from the declared value (the object's own).
/// Holds the value in the form it was last written — packed (<see cref="Write"/>, the scheduler's
/// resolved values, v3.2.6 R2) or as the object a parsed writer gave (<see cref="Value"/>) — and gives
/// the other form on demand, once per write. The object form goes when every reader takes packed
/// values (residue of D9).
/// </summary>
internal sealed class StoreCell(object value, IrTypeKind kind, IReadOnlyList<string>? enumLiterals)
{
    private object? _value = value;
    private IrValue _packed;
    private bool _packedValid;

    /// <inheritdoc />
    /// <remarks>Read after a packed <see cref="Write"/>, the value is boxed as the evaluator boxes a result (<see cref="Interpreter.Vhdl.Semantics.Operator.Box"/>).</remarks>
    public object Value
    {
        get => _value ??= Interpreter.Vhdl.Semantics.Operator.BoxObject(_packed, null);
        set { _value = value; _packedValid = false; }
    }

    /// <summary>The type the value packs with.</summary>
    public IrTypeKind Kind => kind;

    /// <summary>The value as an <see cref="IrValue"/> (the same text as <see cref="Value"/>).</summary>
    public IrValue Packed
    {
        get
        {
            if (!_packedValid) { _packed = IrValues.Of(_value, kind, enumLiterals); _packedValid = true; }
            return _packed;
        }
    }

    /// <summary>Writes the packed <paramref name="packed"/> (the object form is boxed when a parsed reader asks for it).</summary>
    public void Write(IrValue packed)
    {
        _packed = packed;
        _packedValid = true;
        _value = null;
    }
}
