using System.Text;
using Interpreter.Interfaces;
using Interpreter.Models;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// Represents a choice in a selected assignment (with...select).
/// </summary>
public class SelectionChoice
{
    /// <summary>
    /// Gets or sets the value expression for this choice.
    /// </summary>
    public string ValueExpression { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the choice values that select this branch.
    /// </summary>
    public List<string> Choices { get; set; } = new();

    /// <summary>
    /// Gets or sets whether this is the 'others' (default) branch.
    /// </summary>
    public bool IsOthers { get; set; } = false;

    /// <summary>The choices resolved once (v3.2.2): what matching reads.</summary>
    internal IReadOnlyList<CompiledChoice> Compiled { get; set; } = [];
}

/// <summary>
/// Represents and executes a VHDL selected signal assignment (with...select).
/// </summary>
/// <remarks>
/// <para><strong>Supported VHDL Syntax:</strong></para>
/// <code>
/// with selector select
///     target &lt;= value1 when "00",
///               value2 when "01" | "10",
///               default when others;
/// </code>
/// <para><strong>Execution:</strong></para>
/// <para>
/// The selector expression is evaluated and compared against each choice.
/// When a match is found, the corresponding value is assigned to the target.
/// The 'others' clause provides a default value.
/// </para>
/// </remarks>
public class SelectedAssignment : ISControl, IConcurrentStatement, IAssignment
{
    /// <summary>The variables in scope during selector and value evaluation.</summary>
    private readonly HashSet<Variable> _variables;

    /// <summary>Each choice's compiled assignment.</summary>
    internal IEnumerable<Operation> Assignments => _target.Assignments;
    /// <summary>1-based source line of the statement (errors in its condition/selector report it).</summary>
    private int _line;

    /// <inheritdoc/>
    public int SourceLine => _line;

    /// <summary>The token stream used for parsing the selected assignment, or null if constructed explicitly.</summary>
    private readonly TokenStream? _streamer;
    /// <summary>The target and each choice's assignment.</summary>
    private readonly BranchTarget<SelectionChoice> _target;
    /// <summary>The selector, compiled once (v3.2.2) and re-evaluated against live values.</summary>
    private Ir.IrExpr? _selector;

    /// <summary>
    /// Gets the selector expression.
    /// </summary>
    public string SelectorExpression { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the target signal name.
    /// </summary>
    public string TargetName => Target?.Name ?? _target.Text;

    /// <summary>
    /// Gets the target variable.
    /// </summary>
    public Variable? Target => _target.Destination?.Base;

    /// <summary>The written target resolved (whole, or the bit/range written); null when undeclared.</summary>
    public AssignmentTarget? Destination => _target.Destination;

    /// <summary>True for an aggregate target <c>(a, b) &lt;= …</c> (G55).</summary>
    public bool HasAggregateTarget => _target.IsAggregate;

    /// <summary>
    /// Gets the list of selection choices.
    /// </summary>
    public List<SelectionChoice> Choices { get; private set; } = new();

    /// <inheritdoc/>
    public IEnumerable<string> ReadTexts =>
        [Operation.TargetSelectors(_target.Text), SelectorExpression, .. Choices.Select(c => c.ValueExpression)];

    /// <summary>
    /// Initializes a new instance of the <see cref="SelectedAssignment"/> class.
    /// </summary>
    /// <param name="variables">The variables in scope.</param>
    /// <param name="streamer">The token stream for parsing.</param>
    public SelectedAssignment(HashSet<Variable> variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer = streamer;
        _target = new BranchTarget<SelectionChoice>(variables);
    }

    /// <summary>
    /// Initializes a new instance with explicit values.
    /// </summary>
    /// <param name="variables">The variables in scope.</param>
    /// <param name="selectorExpression">The selector expression.</param>
    /// <param name="targetName">The target signal name.</param>
    public SelectedAssignment(HashSet<Variable> variables, string selectorExpression, string targetName)
    {
        _variables = variables;
        _streamer = null;
        SelectorExpression = selectorExpression;
        _target = new BranchTarget<SelectionChoice>(variables);
        _target.Set(targetName);
        CompileSelector();
    }

    /// <summary>
    /// Assigns the value of the choice the selector's value picks, through
    /// <paramref name="scheduler"/> like a plain assignment (immediate without one).
    /// </summary>
    public void Assign(Services.SignalScheduler? scheduler)
    {
        if (!_target.IsDeclared || string.IsNullOrEmpty(SelectorExpression) || Choices.Count == 0)
            return;

        string selectorValue = ExtractValue(_selector!.Evaluate());

        // 2026-07-05 (STATUS §1): compare via numeric-value normalisation
        // when both sides parse as integers. Previously a vector selector
        // ("0001") never matched a decimal alternative ("1") because the
        // clean-value string compare hit "0001" != "1". Now the check
        // first normalises both sides to integers via BinaryOrDecimalToInt
        // and falls back to string equality only when either side isn't
        // numeric. Also handles bit-string chars ('0', '1').
        if (!_choicesCompiled) CompileChoices(); // choices added after construction (tests)
        int picked = CompiledChoice.Select(Choices, c => c.IsOthers, c => c.Compiled, selectorValue, matching: false, numeric: true);
        if (picked >= 0) _target.Assign(Choices[picked], Choices[picked].ValueExpression, scheduler);
    }

    /// <summary>
    /// Extracts value from result.
    /// </summary>
    /// <param name="result">The result object, which may be a Variable or a raw value.</param>
    /// <returns>The string representation of the extracted value.</returns>
    private static string ExtractValue(object? result)
    {
        if (result is Variable varResult)
            return varResult.Value?.ToString() ?? "";
        return result?.ToString() ?? "";
    }

    /// <summary>
    /// Synthesizes the selected assignment from the token stream.
    /// </summary>
    public void Syntetize()
    {
        if (_streamer == null) return;

        // Capture the statement's source line up-front (before tokens are
        // consumed) for the gated validation pass at the end of this method.
        int sourceLine = _streamer.Current?.SourceLine ?? 0;
        _line = sourceLine;

        // Expect 'with'
        if (_streamer.Current?.Value.ToLower() == "with")
        {
            _streamer.MoveNext();
        }

        // Parse selector expression until 'select'
        var selectorBuilder = new StringBuilder();
        while (_streamer.Current != null && _streamer.Current.Value.ToLower() != "select")
        {
            selectorBuilder.Append(_streamer.Current.Value + " ");
            _streamer.MoveNext();
        }
        SelectorExpression = selectorBuilder.ToString().Trim();
        CompileSelector();

        // Expect 'select'
        if (_streamer.Current?.Value.ToLower() == "select")
        {
            _streamer.MoveNext();
        }

        _target.Read(_streamer);

        // Expect '<=' (signal) or ':=' (VHDL-2008 selected variable assignment, G77)
        if (_streamer.Current?.Value is "<=" or ":=")
        {
            _target.Operator = _streamer.Current.Value;
            _streamer.MoveNext();
        }

        // Parse choices
        ParseChoices();

        // v1.22.0 (item 3): extend the input-port (C8) and type/width (C4/C5)
        // checks — which until now only reached plain concurrent + process
        // assignments — to this selected (with…select) form.
        foreach (var choice in Choices) _target.Validate(choice, choice.ValueExpression, sourceLine);
        CompileChoices();
    }

    private bool _choicesCompiled;

    /// <summary>The compiled selector (null when there is none).</summary>
    internal Ir.IrExpr? CompiledSelector => _selector;

    /// <summary>The choices with their compiled values (compiled now if added after construction).</summary>
    internal IReadOnlyList<SelectionChoice> CompiledChoices()
    {
        if (!_choicesCompiled) CompileChoices();
        return Choices;
    }

    /// <summary>The compiled assignment of <paramref name="choice"/>, or null when it did not compile.</summary>
    internal Operation? AssignmentOf(SelectionChoice choice) => _target.CompiledFor(choice);

    /// <summary>An aggregate target <c>(a, b) &lt;= …</c>, or null.</summary>
    internal AggregateTarget? AggregateDestination => _target.Aggregate;

    /// <summary>True for a VHDL-2008 selected variable assignment (<c>:=</c>).</summary>
    internal bool IsVariableAssignment => _target.Operator == ":=";

    /// <summary>Resolves every choice once (literals, constants, enumeration literals, ranges).</summary>
    private void CompileChoices()
    {
        foreach (var choice in Choices)
            choice.Compiled = [.. choice.Choices.Select(c => CompiledChoice.Resolve(c, _variables))];
        _choicesCompiled = true;
    }

    private void CompileSelector() =>
        _selector = string.IsNullOrEmpty(SelectorExpression) ? null : ExpressionCompiler.Compile(SelectorExpression, _variables, _line);

    /// <summary>
    /// Parses the selection choices.
    /// </summary>
    private void ParseChoices()
    {
        while (_streamer != null && _streamer.Current != null && _streamer.Current.Value != ";")
        {
            var choice = new SelectionChoice();

            // Parse value expression until 'when'
            var valueBuilder = new StringBuilder();
            int parenDepth = 0;

            while (_streamer.Current != null && _streamer.Current.Value != ";")
            {
                if (_streamer.Current.Value == "(")
                    parenDepth++;
                else if (_streamer.Current.Value == ")")
                    parenDepth--;

                // Stop at 'when' (but not inside parentheses)
                if (_streamer.Current.Value.ToLower() == "when" && parenDepth == 0)
                    break;

                valueBuilder.Append(_streamer.Current.Value + " ");
                _streamer.MoveNext();
            }

            choice.ValueExpression = valueBuilder.ToString().Trim();

            // Expect 'when'
            if (_streamer.Current?.Value.ToLower() == "when")
            {
                _streamer.MoveNext();
            }

            // Parse choices until ',' or ';' — one choice per `|` (a range `1 to 3` is one choice).
            bool sawOthers = false;
            var choiceTokens = new List<string>();
            var listTokens = new List<Token>(); // the choice list read so far, to find a next statement in it
            void EndChoice()
            {
                if (choiceTokens.Count > 0) choice.Choices.Add(string.Join(" ", choiceTokens));
                choiceTokens.Clear();
            }
            while (_streamer.Current != null && _streamer.Current.Value != "," && _streamer.Current.Value != ";")
            {
                string val = _streamer.Current.Value;

                // C11 (v1.23.0): a choice list is locally static — it never contains
                // an assignment operator. A '<=' / ':=' here means the previous
                // choices ran past a missing ';' into the next statement.
                if (val == "<=" || val == ":=")
                {
                    int next = ConcurrentAssignmentTermination.StrayTargetStart(_streamer.Current, 0, listTokens);
                    int back = listTokens.Count - next;
                    if (next <= 0 || back > choiceTokens.Count)
                        throw new ValidationException(
                            $"';' expected to terminate the selected assignment to '{TargetName}' (found '{val}' — missing ';'?)",
                            _streamer.Current);
                    choiceTokens.RemoveRange(choiceTokens.Count - back, back);
                    _streamer.Seek(_streamer.Position - back);
                    EndChoice();
                    Choices.Add(choice);
                    MissingSemicolon(listTokens[next - 1], listTokens[next]);
                    return;
                }

                if (val.ToLower() == "others")
                {
                    choice.IsOthers = true;
                    sawOthers = true;
                }
                else if (val != "|")
                {
                    // C11 (v1.23.0): nothing may follow an `others` choice except ';';
                    // more content here means a missing ';'.
                    if (sawOthers)
                    {
                        EndChoice();
                        Choices.Add(choice);
                        MissingSemicolon(_streamer.Previous!, _streamer.Current);
                        return;
                    }

                    // Add as a choice value
                    choiceTokens.Add(val);
                }
                else EndChoice();

                listTokens.Add(_streamer.Current);
                _streamer.MoveNext();
            }
            EndChoice();

            Choices.Add(choice);

            // Check for ','
            if (_streamer.Current?.Value == ",")
            {
                _streamer.MoveNext();
            }
        }

        // Consume ';'
        if (_streamer?.Current?.Value == ";")
        {
            _streamer.MoveNext();
        }
    }

    /// <summary>
    /// The selected assignment ends after <paramref name="last"/> without its ';' and the
    /// stream is on <paramref name="next"/>, the first token of the next statement (rule 26).
    /// </summary>
    private void MissingSemicolon(Token last, Token next) =>
        SkipDiagnosticLog.Instance.AddConformance("GHDL-MISSING-SEMICOLON", last,
            "';' expected at end of signal assignment",
            $"ends the selected assignment to '{TargetName}' after '{last.Value}' and reads '{next.Value}' as the next statement");

}
