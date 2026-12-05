using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// One object's value in a run's store (v3.2.5 D1, D9): while the run executes, the object reads
/// and writes it here, so the next run starts again from the declared value (the object's own).
/// Holds the value the engine wrote as the object the parsed readers expect, and its packed form
/// (<see cref="Packed"/>, v3.2.5 D2): computed once from the object, or given by the scheduler that
/// already has it. The object form goes when every reader takes packed values (residue of D9).
/// </summary>
internal sealed class StoreCell(object value, IrTypeKind kind, IReadOnlyList<string>? enumLiterals) : IValueCell
{
    private object _value = value;
    private IrValue _packed;
    private bool _packedValid;

    /// <inheritdoc />
    public object Value
    {
        get => _value;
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

    /// <summary>Records <paramref name="packed"/> as the packed form of the value just written, <paramref name="written"/>, when it is still the one held.</summary>
    public void Packs(object written, IrValue packed)
    {
        if (!ReferenceEquals(_value, written)) return;
        _packed = packed;
        _packedValid = true;
    }

    /// <summary>
    /// The run's store cell that holds <paramref name="v"/>'s value now — following a signal formal to its
    /// actual —, resolved once; null when the value is not in a store (a subprogram's own cell, or none).
    /// </summary>
    public static StoreCell? Of(Variable v)
    {
        var cell = v.ValueCell;
        while (cell is Variable alias) cell = alias.ValueCell;
        return cell as StoreCell;
    }

    /// <summary>The packed value of <paramref name="v"/>: its run cell's, or its value read with its type.</summary>
    public static IrValue PackedOf(Variable v)
    {
        if (Of(v) is { } cell) return cell.Packed;
        var held = v.Cell;
        return IrValues.Of(held.Value, Vhdl.VhdlTypes.KindOf(held), held.EnumLiterals);
    }
}
