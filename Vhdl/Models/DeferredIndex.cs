using Parser.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Indexed-access placeholder evaluated at expression-execution time, not
/// at parse time. Previously, `signal(N)` on the RHS of an assignment was
/// resolved at synthesis (the bit was read from <c>signal.Value</c> at
/// parse and frozen into the `Items` array). That meant the indexed value
/// never refreshed on later signal changes, so expressions like
/// `output(0) &lt;= (not input(2)) and (not input(1)) and (not input(0))`
/// re-evaluated with stale bit values every delta cycle.
///
/// `DeferredIndex` keeps a live reference to the source <see cref="Variable"/>
/// and an integer bit index (or downto-range bounds); its <see cref="Evaluate"/>
/// reads the current <see cref="Variable.Value"/> each time it fires.
///
/// Bench Phase F bug #5 sub-cause D fix (2026-06-05).
/// </summary>
public class DeferredIndex : IDeferredOperand
{
    /// <summary>The vector signal whose value is indexed at evaluation time.</summary>
    public Variable Source { get; }

    /// <summary>Single-bit index, or the high bound of a downto/to slice.</summary>
    public int High { get; }

    /// <summary>Low bound of a slice, or equal to <see cref="High"/> for a single-bit read.</summary>
    public int Low { get; }

    /// <summary>True for `(H downto L)`; otherwise single-bit when High == Low.</summary>
    public bool IsSlice { get; }

    /// <summary>Creates a deferred index/slice over <paramref name="source"/>.</summary>
    /// <param name="source">The vector signal to index at evaluation time.</param>
    /// <param name="high">The single-bit index, or the high bound of the slice.</param>
    /// <param name="low">The low bound of the slice, or equal to <paramref name="high"/> for a single bit.</param>
    /// <param name="isSlice">True when this represents a slice; false for a single-bit read.</param>
    /// <param name="arith">The read's arithmetic, fixed when it is compiled (<see cref="ArithmeticOf"/>).</param>
    public DeferredIndex(Variable source, int high, int low, bool isSlice, Signedness arith)
    {
        Source = source;
        High = high;
        Low = low;
        IsSlice = isSlice;
        _arith = arith;
    }

    /// <summary>
    /// Reads the current value of <see cref="Source"/> and extracts the
    /// indexed bit (or slice). Returns a fresh <see cref="Variable"/>
    /// wrapping the result so it slots into the existing expression-stack
    /// evaluator unchanged.
    /// </summary>
    public Variable Evaluate(Ir.Values.EvalContext ctx)
    {
        var (name, value, type) = Read(ctx);
        return new Variable(name, value, type);
    }

    /// <summary>The current value packed, and its form (what <see cref="Evaluate"/> returns, without the object; v3.2.5 C4).</summary>
    internal Ir.IrValue EvaluateValue(Ir.Values.EvalContext ctx, out Interpreter.Vhdl.Semantics.OperandForm form)
    {
        var (name, value, type) = Read(ctx);
        return Interpreter.Vhdl.Semantics.ValueSetter.Packed(name, value, type, _arith, out form);
    }

    // The read's arithmetic: its source's unit (a part shares the source's name prefix), fixed when
    // the read is compiled (v3.2.5 C7).
    private readonly Signedness _arith;
    /// <summary>The arithmetic of a read of <paramref name="source"/>: its unit's (a part shares the source's name prefix; v3.2.5 C7).</summary>
    internal static Signedness ArithmeticOf(Interpreter.Vhdl.Analysis.PackageRegistry packages, Variable source) => packages.ArithmeticFor(source.Name);
    private string? _name;

    /// <summary>
    /// The characters of this element or slice in <paramref name="vec"/>, a value of <see cref="Source"/> (now, or its
    /// <c>'last_value</c>), with the range <see cref="Source"/> has in <paramref name="ctx"/>.
    /// </summary>
    internal string Of(Ir.Values.EvalContext ctx, string vec) => Of(ctx.ShapeOf(Source), vec);

    private string Of(Variable shape, string vec)
    {
        int width = IsSlice ? VectorIndexing.RangeWidth(shape, High, Low) : (shape.ElementSize > 1 ? shape.ElementSize : 1);
        var span = vec.Length == 0 ? null
            : IsSlice ? VectorIndexing.Range(shape, High, Low, vec.Length)
            : VectorIndexing.Element(shape, High, vec.Length);
        return span is { } s ? vec.Substring(s.Start, s.Width) : new string('U', width);
    }

    // The element or slice read now: its name, text and type.
    private (string Name, object Value, Constants.DATATYPES Type) Read(Ir.Values.EvalContext ctx)
    {
        var shape = ctx.ShapeOf(Source);
        string value = Of(shape, ctx.Read(Source)?.ToString() ?? "");
        _name ??= VectorIndexing.PartName(Source.Name, High, IsSlice ? Low : null);
        // An integer, enumeration or real element is decoded (G129).
        if (!IsSlice && FieldCodec.ElementSlot(shape) is { } slot)
            return (_name, FieldCodec.DecodeValue(slot, value), Constants.DATATYPES.INTEGER);
        return (_name, value, TypeIn(shape));
    }

    /// <summary>The type of the part as <see cref="Source"/> is declared (its shape before any call gives it another).</summary>
    internal Constants.DATATYPES DeclaredType =>
        !IsSlice && FieldCodec.ElementSlot(Source) is not null ? Constants.DATATYPES.INTEGER : TypeIn(Source);

    // The type of the part of an object of shape `shape` that is not a decoded element: a string's slice or character,
    // else a vector (a slice, or an element of an array of vectors) or one bit.
    private Constants.DATATYPES TypeIn(Variable shape) =>
        Source.Type == Constants.DATATYPES.STRING
            ? (IsSlice ? Constants.DATATYPES.STRING : Constants.DATATYPES.CHARACTER)
            : IsSlice || shape.ElementSize > 1 ? Constants.DATATYPES.STD_LOGIC_VECTOR : Constants.DATATYPES.STD_LOGIC;
}
