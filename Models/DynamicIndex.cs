using Parser.Models;

namespace Interpreter.Models;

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
public class DynamicIndex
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
    public DynamicIndex(Variable source, Variable indexSource)
    {
        Source = source;
        Index = IndexValue.Of(indexSource);
        _arith = ArithmeticOf(source);
    }

    /// <summary>Creates an expression-mode dynamic index over <paramref name="source"/> evaluated against <paramref name="scope"/>.</summary>
    /// <param name="source">The vector/array signal being indexed.</param>
    /// <param name="indexExpression">The raw token-joined text of the index expression.</param>
    /// <param name="scope">The variables the index expression may reference.</param>
    public DynamicIndex(Variable source, string indexExpression, HashSet<Variable> scope)
    {
        Source = source;
        Index = IndexValue.Of(indexExpression, scope);
        _arith = ArithmeticOf(source);
    }

    /// <summary>
    /// An index into the result of <paramref name="call"/> (a user or standard function call),
    /// <paramref name="indexExpression"/> evaluated against <paramref name="scope"/> (G125b). A
    /// result without a declared range is indexed <c>(length-1 downto 0)</c>, as GHDL reads it.
    /// </summary>
    public DynamicIndex(object call, string indexExpression, HashSet<Variable> scope)
    {
        Source = null!;
        Call = call;
        Index = IndexValue.Of(indexExpression, scope);
        _arith = Services.PackageRegistry.Instance.ArithmeticFor(CallName);
    }

    private string CallName => Call switch
    {
        DeferredUserFunction u => u.FunctionName,
        DeferredFunction f => f.FunctionName,
        _ => Call?.GetType().Name ?? "unknown",
    };

    // The object read now: the source, or the call's current result.
    private Variable? CurrentSource() => Call switch
    {
        null => Source,
        DeferredUserFunction u => u.Evaluate(),
        DeferredFunction f => f.Evaluate(),
        Variable v => v,
        _ => null,
    };

    /// <summary>Resolves the index at runtime and returns the selected element as a Variable.</summary>
    /// <returns>The indexed element, or an unresolved ('U') value when the index cannot be resolved.</returns>
    public Variable Evaluate()
    {
        var (name, value, type) = Read();
        return new Variable(name, value, type);
    }

    /// <summary>The current value packed, and its form (what <see cref="Evaluate"/> returns, without the object; v3.2.5 C4).</summary>
    internal Ir.IrValue EvaluateValue(out Ir.Values.OperandForm form)
    {
        var (name, value, type) = Read();
        return Ir.Values.ValueSetter.Packed(name, value, type, _arith, out form);
    }

    // The read's arithmetic: its source's unit (a part shares the source's name prefix), fixed when
    // the read is compiled (v3.2.5 C7).
    private readonly Signedness _arith;
    private static Signedness ArithmeticOf(Variable source) => Services.PackageRegistry.Instance.ArithmeticFor(source.Name);
    // The names of the elements read so far (by index; -1 for an index that does not resolve).
    private Dictionary<int, string>? _names;

    // The element read now: its name, text and type.
    private (string Name, string Value, Constants.DATATYPES Type) Read()
    {
        // Source can be null when the parser captured a function call as the
        // indexed name; return 'U' instead of aborting the whole run.
        var source = CurrentSource();
        string vec = source?.Value?.ToString() ?? "";
        int index = Index.Evaluate();
        bool element = (source?.ElementSize ?? 0) > 1;
        int width = element ? source!.ElementSize : 1;
        // An unresolvable index (-1) still reads 'U'; a resolved one outside the range is a run-time error.
        var span = source is null || vec.Length == 0 || index < 0 ? ((int, int)?)null
            : VectorIndexing.ElementAtRunTime(source, index, Math.Max(vec.Length, source.Size));
        if (span is { } sp && sp.Item1 + sp.Item2 > vec.Length) span = null;
        string value = span is { } s ? vec.Substring(s.Item1, s.Item2) : new string('U', width);
        var names = _names ??= [];
        int key = index < 0 ? -1 : index;
        if (!names.TryGetValue(key, out var name))
        {
            var srcName = Call is null ? Source?.Name ?? "unknown" : CallName;
            names[key] = name = index < 0 ? $"{srcName}_dyn" : $"{srcName}_dyn_{index}";
        }
        return (name, value,
            source?.Type == Constants.DATATYPES.STRING ? Constants.DATATYPES.CHARACTER
            : element ? Constants.DATATYPES.STD_LOGIC_VECTOR : Constants.DATATYPES.STD_LOGIC);
    }
}
