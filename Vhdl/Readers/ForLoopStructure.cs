using System.Globalization;
using Parser.Models;
using Parser.Repositories;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;
using static Parser.Models.Constants.TYPE;
using Constants = Parser.Models.Constants;

namespace Interpreter.Vhdl.Readers;

/// <summary>
/// Represents and manages the logic for a VHDL 'for' loop statement.
/// Parses and executes for loops with ascending (to) or descending (downto) iteration.
/// </summary>
/// <remarks>
/// <para><strong>Supported VHDL Syntax:</strong></para>
/// <code>
/// -- Ascending loop
/// for i in 0 to 7 loop
///     statements;
/// end loop;
///
/// -- Descending loop
/// for i in 7 downto 0 loop
///     statements;
/// end loop;
///
/// -- Loop with expression ranges
/// for i in 0 to ARRAY_SIZE - 1 loop
///     statements;
/// end loop;
/// </code>
/// <para><strong>Features:</strong></para>
/// <list type="bullet">
/// <item>Ascending ranges with 'to' keyword</item>
/// <item>Descending ranges with 'downto' keyword</item>
/// <item>Expression-based range bounds (e.g., TREE_DEPTH - 1)</item>
/// <item>Automatic loop variable creation and scoping</item>
/// <item>Nested control structures (if, case, loops) within body</item>
/// <item>Exit statement support with optional 'when' condition</item>
/// </list>
/// <para><strong>v0.13.0 Improvements:</strong></para>
/// <list type="bullet">
/// <item>Added expression evaluation for range bounds via ParseRangeValue()</item>
/// <item>Added iteration guards to prevent infinite loops during synthesis</item>
/// <item>Support for undeclared identifiers in range expressions (returns 0)</item>
/// </list>
/// <para><strong>Execution:</strong></para>
/// <para>
/// During execution, a loop variable is created with the specified name and added
/// to a temporary scope. The loop iterates from RangeStart to RangeEnd (inclusive),
/// updating the loop variable each iteration before executing the body tasks.
/// </para>
/// </remarks>
public class ForLoopStructure : ISControl
{
    /// <summary>The variables in scope during range evaluation and loop body execution.</summary>
    private readonly AnalysisScope _variables;

    /// <summary>
    /// The single Variable instance representing the loop iterator. Created
    /// at <see cref="Syntetize()"/> time and set by the executor (<see cref="Interpreter.Ir.Statements.IrLoop"/>)
    /// so DeferredIndex/expression-stack references stay live across
    /// iterations. Bench Phase F bug #14 fix (2026-06-06).
    /// </summary>
    private Variable? _loopVar;

    /// <summary>
    /// Read-only accessor so the engine's scheduled-execution path can
    /// reuse the synth-time iterator instance — body operations (notably
    /// <c>DynamicIndex</c> for `signal(i)` reads) captured a reference to
    /// it and a parallel runtime copy would leave them stale.
    /// </summary>
    public Variable? LoopVar => _loopVar;
    /// <summary>The token stream used for parsing the for loop structure.</summary>
    private readonly TokenStream _streamer;
    /// <summary>Reader of the loop body (null until <see cref="Syntetize"/> for a stand-alone loop).</summary>
    private SequentialStatementReader? _reader;

    /// <summary>
    /// Gets the loop variable name.
    /// </summary>
    public string LoopVariableName { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the start value of the range.
    /// </summary>
    public int RangeStart { get; private set; } = 0;

    /// <summary>
    /// Gets the end value of the range.
    /// </summary>
    public int RangeEnd { get; private set; } = 0;

    /// <summary>
    /// Gets whether the loop is ascending (to) or descending (downto).
    /// </summary>
    public bool IsAscending { get; private set; } = true;

    /// <summary>
    /// Gets the list of tasks to execute in the loop body.
    /// </summary>
    public List<object> Tasks { get; private set; } = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ForLoopStructure"/> class.
    /// </summary>
    /// <param name="Variables">The set of variables available in the current scope.</param>
    /// <param name="Tokenizer">The token stream to read the for loop structure from.</param>
    public ForLoopStructure(AnalysisScope Variables, TokenStream Tokenizer)
    {
        _variables = Variables;
        _streamer = Tokenizer;
    }

    /// <summary>Creates a loop read by <paramref name="reader"/> (stream on its first keyword).</summary>
    public ForLoopStructure(SequentialStatementReader reader) : this(reader.Scope, reader.Stream)
    {
        _reader = reader;
    }

    /// <summary>
    /// Gets or sets the optional loop label for targeted exit/next statements.
    /// </summary>
    public string? LoopLabel { get; set; }

    /// <summary>1-based source line of the statement (0 when unknown).</summary>
    public int SourceLine { get; init; }

    /// <summary>
    /// Synthesizes the for loop structure from the token stream.
    /// </summary>
    public void Syntetize()
    {
        Interpreter.Vhdl.Analysis.ParseTrace.Log($"ForLoop @{(_streamer.Current?.Line ?? 0) + 1}");
        _streamer.Expect(KEYWORDS); // consume 'for'

        // Get loop variable name
        LoopVariableName = _streamer.Current?.Value ?? "";
        _streamer.MoveNext(); // consume variable name

        if (_streamer.Current?.Value is "=" or ":=" && _streamer.Current is { } eq)
            // `for i = 0 to 7`: GHDL rejects it; Kmila reads it as `in` (rule 26).
            _variables.Diagnostics.AddConformance("GHDL-FOR-IN", eq, $"'in' is expected instead of '{eq.Value}'", "reads it as 'in'");
        else if (_streamer.Current?.Value.ToLowerInvariant() != "in")
            throw new ParserException("'in' expected after the loop parameter", _streamer.Current ?? _streamer.Previous);
        _streamer.MoveNext(); // consume 'in'

        // Special case: <signal>'range / <signal>'reverse_range — the
        // tokenizer emits these as a single VECTORS_ATTRIBUTES token, and
        // they expand to the signal's whole declared bit range with no
        // separate `to` / `downto` keyword. Detect and resolve here so the
        // loop body sees consistent RangeStart / RangeEnd / IsAscending.
        if (_streamer.Current?.Type == VECTORS_ATTRIBUTES &&
            (_streamer.Current.Value.EndsWith("'range",         StringComparison.OrdinalIgnoreCase) ||
             _streamer.Current.Value.EndsWith("'reverse_range", StringComparison.OrdinalIgnoreCase)))
        {
            string attrToken = _streamer.Current.Value;
            string sigName   = attrToken.Substring(0, attrToken.IndexOf('\''));
            bool reverse     = attrToken.EndsWith("'reverse_range", StringComparison.OrdinalIgnoreCase);
            _streamer.MoveNext();

            var sig = _variables.FirstOrDefault(v => v.Name.Equals(sigName, StringComparison.OrdinalIgnoreCase));
            int width = sig?.Size ?? 0;
            if (width <= 0) width = 1;

            // An object whose range each call gives (a local written with the parameters, an unconstrained
            // formal): its bounds and direction are read when the loop starts (v3.2.5 D7).
            if (sig is { RangePerCall: true })
            {
                int line = _streamer.Previous?.SourceLine ?? 0;
                _startExpr = ExpressionCompiler.Compile($"{sigName}'{(reverse ? "right" : "left")}", _variables, line);
                _endExpr = ExpressionCompiler.Compile($"{sigName}'{(reverse ? "left" : "right")}", _variables, line);
                _ascendingExpr = ExpressionCompiler.Compile($"{sigName}'ascending", _variables, line);
                _reverse = reverse;
                // The direction as written (a local) or at compile time (a formal): what the IR describes.
                bool downto = sig.CallRange is { } callRange ? DowntoOf(callRange) : !sig.HasDeclaredRange || sig.IsDownto;
                IsAscending = reverse ? downto : !downto;
                ExpectLoopKeyword();
                Variable dynamicLoopVar = new(LoopVariableName, "0", Constants.DATATYPES.INTEGER);
                _loopVar = dynamicLoopVar;
                SyntetizeLoopBody(_variables.With([.. _variables, dynamicLoopVar]));
                return;
            }

            // Range-aware: honour the signal's declared range (to/downto +
            // bounds). Falls back to the conventional (size-1 downto 0) form
            // when no range was recorded — identical to the legacy behaviour.
            int effLeft, effRight; bool effDownto;
            if (sig is not null && sig.HasDeclaredRange)
            {
                effLeft = sig.LeftBound!.Value; effRight = sig.RightBound!.Value; effDownto = sig.IsDownto;
            }
            else if (sig is null && _variables.Design.Packages.LookupType(sigName) is { Kind: TypeKind.Array, IsUnconstrained: false } type)
            {
                // `T'range` of a constrained array type (`for i in mem_t'range`).
                (effLeft, effRight) = type.DeclaredRange;
                effDownto = type.IsDownto;
            }
            else
            {
                effLeft = width - 1; effRight = 0; effDownto = true;
            }
            // 'range walks left→right in the declared direction; 'reverse_range
            // walks right→left with the flipped direction.
            if (reverse) { RangeStart = effRight; RangeEnd = effLeft; IsAscending = effDownto; }
            else         { RangeStart = effLeft;  RangeEnd = effRight; IsAscending = !effDownto; }

            ExpectLoopKeyword();

            Variable loopVar2 = new(LoopVariableName, RangeStart.ToString(CultureInfo.InvariantCulture), Constants.DATATYPES.INTEGER);
            _loopVar = loopVar2;
            var loopVariables2 = _variables.With([.. _variables, loopVar2]);
            SyntetizeLoopBody(loopVariables2);
            return;
        }

        // Parse range start
        (RangeStart, _startExpr) = ParseRangeValue();

        // Parse direction (to or downto)
        if (_streamer.Current?.Value.ToLowerInvariant() == "to")
        {
            IsAscending = true;
            _streamer.MoveNext();
        }
        else if (_streamer.Current?.Value.ToLowerInvariant() == "downto")
        {
            IsAscending = false;
            _streamer.MoveNext();
        }

        // Parse range end
        (RangeEnd, _endExpr) = ParseRangeValue();

        ExpectLoopKeyword();

        // Create loop variable for inner scope. Stash it on the structure
        // so the executor sets the same instance instead of forking
        // a parallel copy that body Operations don't see. Bench bug #14.
        Variable loopVar = new(LoopVariableName, RangeStart.ToString(CultureInfo.InvariantCulture), Constants.DATATYPES.INTEGER);
        _loopVar = loopVar;
        var loopVariables = _variables.With([.. _variables, loopVar]);

        // Parse loop body
        SyntetizeLoopBody(loopVariables);
    }

    /// <summary>
    /// Parses a range value (integer literal, variable reference, or expression).
    /// v0.13.0: Added support for expressions like "TREE_DEPTH - 1".
    /// </summary>
    /// <returns>The parsed integer value, or 0 if parsing fails.</returns>
    // A bound that reads a signal or a variable, compiled once and evaluated each time the
    // loop is entered (G113); null for a bound fixed when parsed (RangeStart/RangeEnd).
    private Ir.IrExpr? _startExpr, _endExpr;

    /// <summary>The first bound when it reads a signal or a variable (evaluated on entry), else null: <see cref="RangeStart"/>.</summary>
    internal Ir.IrExpr? StartExpression => _startExpr;

    /// <summary>The last bound when it reads a signal or a variable (evaluated on entry), else null: <see cref="RangeEnd"/>.</summary>
    internal Ir.IrExpr? EndExpression => _endExpr;

    /// <summary>
    /// The range for one execution of the loop, evaluated when it is entered (LRM: once per
    /// loop entry): a bound over a signal or a variable takes its current value.
    /// </summary>
    internal (int Start, int End) Bounds(Ir.Values.EvalContext ctx) => (Current(ctx, _startExpr, RangeStart), Current(ctx, _endExpr, RangeEnd));

    // The direction of a range each call gives ('ascending of its object, flipped for 'reverse_range); null: static.
    private Ir.IrExpr? _ascendingExpr;
    private bool _reverse;

    /// <summary>The direction now: <see cref="IsAscending"/>, or — for a range each call gives — its object's, read on entry.</summary>
    internal bool AscendingNow(Ir.Values.EvalContext ctx) => _ascendingExpr is null ? IsAscending : _ascendingExpr.Holds(ctx) != _reverse;

    private static int Current(Ir.Values.EvalContext ctx, Ir.IrExpr? bound, int parsed) =>
        bound is null ? parsed
        : bound.Evaluate(ctx) switch
        {
            int i => i,
            long l => (int)l,
            var other => int.TryParse(other?.ToString(), out int v) ? v : parsed,
        };

    /// <summary>
    /// The text of one bound of a <c>for</c> range (a loop's or a generate's): the tokens up to <c>to</c>, <c>downto</c>,
    /// <c>loop</c> or <c>generate</c> (or, without <c>loop</c>, up to the body's first statement), without the subtype
    /// and <c>range</c> that may precede the first bound (<c>for j in std_logic range '0' to '1'</c>).
    /// </summary>
    internal static string ReadBound(TokenStream stream)
    {
        string expr = string.Join(' ', StatementHeader.Read(stream, "to", "downto", "loop", "generate").Tokens.Select(t => t.Value));
        var prefix = System.Text.RegularExpressions.Regex.Match(expr, @"^[A-Za-z_][\w.]*\s+range\s+(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return prefix.Success ? prefix.Groups[1].Value.Trim() : expr;
    }

    private (int Value, Ir.IrExpr? Dynamic) ParseRangeValue()
    {
        string expr = ReadBound(_streamer);
        if (string.IsNullOrEmpty(expr))
            return (0, null);

        // Try simple integer first
        if (int.TryParse(expr, out int simpleResult))
            return (simpleResult, null);

        // A bound over a signal or a variable is evaluated when the loop is entered (G113): its
        // value is read there, not now. A static bound is fixed here (v3.2.4 I).
        int line = _streamer.Current?.SourceLine ?? 0;
        var compiled = ExpressionCompiler.Compile(expr, _variables, line);
        if (compiled.ReadsState) return (0, compiled);
        return (Interpreter.Vhdl.Models.ElaborationValue.Int(compiled, _variables, expr, line, $"a bound of loop '{LoopVariableName}'", requireStatic: false), null);
    }

    /// <summary>Consumes the <c>loop</c> that ends the iteration scheme (required).</summary>
    private void ExpectLoopKeyword()
    {
        if (_streamer.Current?.Value.ToLowerInvariant() == "loop") { _streamer.MoveNext(); return; }
        if (_streamer.Current is null || EndClause.Is(_streamer.Current, "to") || EndClause.Is(_streamer.Current, "downto") || EndClause.Is(_streamer.Current, "generate"))
            throw new ParserException("'loop' expected after the for range", _streamer.Current ?? _streamer.Previous);
        StatementHeader.ReportMissing(_streamer, "loop", "'for' range", _variables.Diagnostics);
    }

    /// <summary>
    /// Synthesizes the loop body.
    /// </summary>
    /// <param name="loopVariables">The variables in scope including the loop variable.</param>
    private void SyntetizeLoopBody(AnalysisScope loopVariables)
    {
        // The loop parameter hides an object of the same name (a signal `i` of the design, C24b: fixed_pkg's
        // `for i in arg_int'range` read it instead): the scope compares by name, so it replaces it.
        if (_loopVar is { } parameter && loopVariables.Remove(parameter)) loopVariables.Add(parameter);
        (_reader ?? new SequentialStatementReader(_streamer, _variables))
            .WithScope(loopVariables).InLoop(LoopLabel).ReadUntil(Tasks, "end");
    }

    /// <summary>
    /// The direction of a per-call range as written: <c>downto</c>, or — for a range copied from another object
    /// (<c>copy : uf (arg'range)</c>, C24b) — that object's (a formal has its actual's when the body is compiled).
    /// </summary>
    private bool DowntoOf(string callRange, int depth = 0)
    {
        if (Interpreter.Vhdl.Models.RangeAttribute.Match(callRange) is { } copied && depth < 8)
        {
            string name = copied.Left[..copied.Left.IndexOf('\'')];
            bool reverse = copied.Ascending.StartsWith("not ", StringComparison.Ordinal);
            var source = _variables.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            bool downto = source is { CallRange: { } inner } ? DowntoOf(inner, depth + 1) : source is not { HasDeclaredRange: true } || source.IsDownto;
            return reverse ? !downto : downto;
        }
        return System.Text.RegularExpressions.Regex.IsMatch(callRange, @"\bdownto\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}
