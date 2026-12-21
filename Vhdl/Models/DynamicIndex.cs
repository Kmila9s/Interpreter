using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Runtime-variable-indexed access. Used when a vector / array signal is
/// indexed by a name or expression that resolves to a value at execution
/// time rather than at parse time — for example <c>diff(i)</c> inside a
/// for-loop (Bug #14) or <c>rom_init(to_integer(unsigned(addr)))</c>
/// against a constant array of vectors (Bench bug #19).
/// </summary>
/// <remarks>
/// Two modes:
/// <list type="bullet">
///   <item><b>Identifier mode</b>: <see cref="IndexValue.Source"/> is a Variable
///         (typically an INTEGER iterator); Evaluate reads its current value
///         each delta.</item>
///   <item><b>Expression mode</b>: <see cref="IndexValue.Expression"/> is the raw
///         token-joined text of the index expression (e.g.
///         <c>"to_integer ( unsigned ( addr ) )"</c>), parsed once and
///         re-evaluated against the live signals each delta.</item>
/// </list>
/// Kept as a distinct type from <see cref="DeferredIndex"/> so the existing
/// literal-int path (which the entire combinational corpus depends on) is
/// not touched.
/// </remarks>
public class DynamicIndex : IDeferredOperand
{
    /// <summary>The vector/array signal being indexed (null when <see cref="Call"/> is).</summary>
    public Variable Source { get; }

    /// <summary>
    /// G125b (v3.2.5): a function call whose result is indexed (<c>rev(a)(3)</c>), evaluated on
    /// every read; null when the source is an object.
    /// </summary>
    public object? Call { get; }
    /// <summary>
    /// The index, evaluated at run time: a variable (identifier mode) or an
    /// expression over live signals (expression mode, parsed once).
    /// </summary>
    public IndexValue Index { get; }

    /// <summary>Creates an identifier-mode dynamic index over <paramref name="source"/> using <paramref name="indexSource"/>.</summary>
    /// <param name="source">The vector/array signal being indexed.</param>
    /// <param name="indexSource">The variable whose current value is the index.</param>
    /// <param name="arith">The read's arithmetic, fixed when it is compiled (<see cref="DeferredIndex.ArithmeticOf"/>).</param>
    public DynamicIndex(Variable source, Variable indexSource, Signedness arith)
    {
        Source = source;
        Index = IndexValue.Of(indexSource);
        _arith = arith;
    }

    /// <summary>Creates an expression-mode dynamic index over <paramref name="source"/> evaluated against <paramref name="scope"/>.</summary>
    /// <param name="source">The vector/array signal being indexed.</param>
    /// <param name="indexExpression">The raw token-joined text of the index expression.</param>
    /// <param name="scope">The variables the index expression may reference.</param>
    public DynamicIndex(Variable source, string indexExpression, AnalysisScope scope)
    {
        Source = source;
        Index = IndexValue.Of(indexExpression, scope);
        _arith = DeferredIndex.ArithmeticOf(scope.Design.Packages, source);
    }

    /// <summary>
    /// An index into the result of <paramref name="call"/> (a user or standard function call),
    /// <paramref name="indexExpression"/> evaluated against <paramref name="scope"/> (G125b). A
    /// result is indexed with its range (C12); one Kmila has no range for is indexed <c>(length-1 downto 0)</c>
    /// (a literal passed to a formal takes <c>(0 to length-1)</c> instead, G141).
    /// </summary>
    public DynamicIndex(object call, string indexExpression, AnalysisScope scope)
    {
        Source = null!;
        Call = call;
        Index = IndexValue.Of(indexExpression, scope);
        _arith = scope.Design.Packages.ArithmeticFor(CallName);
    }

    /// <summary>
    /// C12: the right bound of a slice of a call's result (<c>rev(a)(3 downto 1)</c>), evaluated
    /// like <see cref="Index"/> (the left bound); null for one element.
    /// </summary>
    public IndexValue? SliceRight { get; }

    // The slice's direction (true for downto).
    private readonly bool _sliceDownto;

    /// <summary>A slice <c>(left to|downto right)</c> of the result of <paramref name="call"/> (C12).</summary>
    public DynamicIndex(object call, string left, string right, bool downto, AnalysisScope scope) : this(call, left, scope)
    {
        SliceRight = IndexValue.Of(right, scope);
        _sliceDownto = downto;
    }

    private string CallName => Call switch
    {
        DeferredUserFunction u => u.FunctionName,
        DeferredFunction f => f.FunctionName,
        _ => Call?.GetType().Name ?? "unknown",
    };

    // The object read now: the source, or the call's current result.
    private Variable? CurrentSource(Ir.Values.EvalContext ctx) => Call switch
    {
        null => Source,
        DeferredUserFunction u => u.Evaluate(ctx),
        DeferredFunction f => f.Evaluate(ctx),
        Variable v => v,
        _ => null,
    };

    /// <summary>Resolves the index at runtime and returns the selected element as a Variable.</summary>
    /// <returns>The indexed element, or an unresolved ('U') value when the index cannot be resolved.</returns>
    public Variable Evaluate(Ir.Values.EvalContext ctx)
    {
        var (name, value, type, slice) = Read(ctx);
        var result = new Variable(name, value, type);
        // A slice keeps the indices it names (LRM 8.5): `f(a)(3 downto 1)` is indexed 3 downto 1.
        if (slice is { } bounds && value is string { Length: > 0 }) result.SetDeclaredRange(bounds.Left, bounds.Right, _sliceDownto);
        return result;
    }

    /// <summary>The current value packed, and its form (what <see cref="Evaluate"/> returns, without the object; v3.2.5 C4).</summary>
    internal Ir.IrValue EvaluateValue(Ir.Values.EvalContext ctx, out Interpreter.Vhdl.Semantics.OperandForm form)
    {
        var (name, value, type, _) = Read(ctx);
        return Interpreter.Vhdl.Semantics.ValueSetter.Packed(name, value, type, _arith, out form);
    }

    // The read's arithmetic: its source's unit (a part shares the source's name prefix), fixed when
    // the read is compiled (v3.2.5 C7).
    private readonly Signedness _arith;
    // The names of the elements read so far (by index; int.MinValue for an index that does not resolve); runs on
    // several threads may share a compiled design.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _names = new();

    // The element read now: its name, text and type (and a slice's bounds).
    private (string Name, object Value, Constants.DATATYPES Type, (int Left, int Right)? Slice) Read(Ir.Values.EvalContext ctx)
    {
        // Source can be null when the parser captured a function call as the
        // indexed name; return 'U' instead of aborting the whole run.
        var read = CurrentSource(ctx);
        string vec = read is null ? "" : ctx.Read(read)?.ToString() ?? "";
        // A slot whose range each call gives indexes with its call's range.
        var source = read is null ? null : ctx.ShapeOf(read);
        if (SliceRight is not null) return ReadSlice(ctx, source, vec);
        int? index = Index.Evaluate(ctx);
        bool element = (source?.ElementSize ?? 0) > 1;
        int width = element ? source!.ElementSize : 1;
        // An unresolvable index still reads 'U'; a resolved one outside the range is a run-time error.
        var span = source is null || vec.Length == 0 || index is not int at ? ((int, int)?)null
            : VectorIndexing.ElementAtRunTime(source, at, Math.Max(vec.Length, source.Size));
        if (span is { } sp && sp.Item1 + sp.Item2 > vec.Length) span = null;
        string value = span is { } s ? vec.Substring(s.Item1, s.Item2) : new string('U', width);
        string name = _names.GetOrAdd(index ?? int.MinValue, key =>
        {
            var srcName = Call is null ? Source?.Name ?? "unknown" : CallName;
            return key == int.MinValue ? $"{srcName}_dyn" : $"{srcName}_dyn_{key}";
        });
        // An integer, enumeration or real element is decoded (G129).
        if (span is not null && source is not null && FieldCodec.ElementSlot(source) is { } slot)
            return (name, FieldCodec.DecodeValue(slot, value), Constants.DATATYPES.INTEGER, null);
        return (name, value,
            source?.Type == Constants.DATATYPES.STRING ? Constants.DATATYPES.CHARACTER
            : element ? Constants.DATATYPES.STD_LOGIC_VECTOR : Constants.DATATYPES.STD_LOGIC, null);
    }

    // The slice read now (C12): the elements between its bounds, in the result's index range; a
    // null slice (`3 downto 4`) is empty; a bound outside the range is a run-time error, as in GHDL.
    private (string Name, object Value, Constants.DATATYPES Type, (int Left, int Right)? Slice) ReadSlice(Ir.Values.EvalContext ctx, Variable? source, string vec)
    {
        string name = $"{CallName}_slice";
        var type = source?.Type == Constants.DATATYPES.STRING ? Constants.DATATYPES.STRING : Constants.DATATYPES.STD_LOGIC_VECTOR;
        if (Index.Evaluate(ctx) is not int left || SliceRight!.Evaluate(ctx) is not int right) return (name, string.Empty, type, null);
        if (source is null || vec.Length == 0) return (name, string.Empty, type, (left, right));
        if (_sliceDownto ? left < right : left > right) return (name, string.Empty, type, (left, right));
        var span = VectorIndexing.Range(source, left, right, vec.Length)
            ?? throw new SimulationRuntimeException(
                $"slice ({left} {(_sliceDownto ? "downto" : "to")} {right}) out of bounds " +
                (source.HasDeclaredRange
                    ? $"({source.LeftBound} {(source.IsDownto ? "downto" : "to")} {source.RightBound})"
                    : $"({vec.Length / Math.Max(source.ElementSize, 1) - 1} downto 0)") +
                $" of the result of \"{CallName}\"");
        return (name, vec.Substring(span.Start, span.Width), type, (left, right));
    }
}
