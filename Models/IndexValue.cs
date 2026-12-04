using Parser.Models;

namespace Interpreter.Models;

/// <summary>
/// One index of a vector/array access whose value may only be known at run
/// time: an integer literal, a variable (e.g. a loop iterator) or an
/// expression over live signals (e.g. <c>to_integer(unsigned(addr))</c>).
/// Shared by indexed reads (<see cref="DynamicIndex"/>) and indexed writes
/// (<see cref="AssignmentTarget"/>), so both evaluate an index the same way.
/// </summary>
public sealed class IndexValue
{
    private readonly int? _literal;
    // The index expression, compiled once (v3.2.2); null when it does not compile (the index is then unresolved).
    private readonly Ir.IrExpr? _expression;

    /// <summary>The variable holding the index, in variable mode.</summary>
    public Variable? Source { get; }

    /// <summary>The index expression text, in expression mode.</summary>
    public string? Expression { get; }

    /// <summary>Variables the expression may reference, in expression mode.</summary>
    public HashSet<Variable>? Scope { get; }

    private IndexValue(int? literal, Variable? source, string? expression, HashSet<Variable>? scope)
    {
        _literal = literal;
        Source = source;
        Expression = expression;
        Scope = scope;
        // An index expression that does not compile is an analysis error, as in GHDL (v3.2.4 E).
        if (expression is not null && scope is not null) _expression = Services.ExpressionCompiler.Compile(expression, scope);
    }

    /// <summary>A fixed index.</summary>
    public static IndexValue Literal(int value) => new(value, null, null, null);

    /// <summary>The current value of <paramref name="source"/>.</summary>
    public static IndexValue Of(Variable source) => new(null, source, null, null);

    /// <summary>The value of <paramref name="expression"/> evaluated against <paramref name="scope"/>.</summary>
    public static IndexValue Of(string expression, HashSet<Variable> scope) => new(null, null, expression, scope);

    /// <summary>
    /// Reads index text: an integer literal, a name declared in
    /// <paramref name="scope"/>, or any other expression over it.
    /// </summary>
    public static IndexValue Parse(string text, HashSet<Variable> scope)
    {
        text = text.Trim();
        if (int.TryParse(text, out int literal)) return Literal(literal);
        // A static expression (`4-1` after generic substitution, a constant `C`, `W-2`) is a
        // fixed index (G98: it was run-time, so its driver covered the whole signal).
        if (StaticExpression.TryEvaluate(text, StaticExpression.ConstantsIn(scope), out long folded))
            return Literal((int)folded);
        var named = scope.FirstOrDefault(v => v is not null && string.Equals(v.Name, text, StringComparison.OrdinalIgnoreCase));
        return named is not null ? Of(named) : Of(text, scope);
    }

    /// <summary>The compiled index expression, in expression mode (null when it did not compile).</summary>
    internal Ir.IrExpr? Compiled => _expression;

    /// <summary>The literal value, when the index is fixed.</summary>
    public int? StaticValue => _literal;

    /// <summary>
    /// The index value now, or null when it cannot be resolved (e.g. an uninitialised signal); any integer
    /// is an index — a range may be negative (<c>sfixed(3 downto -4)</c>, C24b).
    /// </summary>
    public int? Evaluate()
    {
        if (_literal is int fixedIndex) return fixedIndex;
        if (Source is not null)
        {
            // A variable index (loop iterator, integer signal) is decimal.
            return Source.Value switch
            {
                int i => i,
                long l => (int)l,
                var other => int.TryParse(other?.ToString(), out int parsed) ? parsed : null,
            };
        }
        if (_expression is null) return null;
        try
        {
            return ToInt(_expression.EvaluateResult());
        }
        catch (Exception e) when (e is not (SimulationRuntimeException or Services.Execution.FunctionEndedRun))
        {
            throw new SimulationRuntimeException($"the index '{_expression.Text}' could not be evaluated: {e.Message}", e);
        }
    }

    /// <summary>Integer value of an expression result (a number; a vector read unsigned), or null.</summary>
    private static int? ToInt(Variable result) =>
        result.Value is not null && Services.Operator.TryNumber(result, out var n) ? (int)n : null;
}
