using System.Text;
using Interpreter.Interfaces;
using Interpreter.Models;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// Represents a branch in a conditional assignment (when...else).
/// </summary>
public class ConditionalBranch
{
    /// <summary>
    /// Gets or sets the value expression for this branch.
    /// </summary>
    public string ValueExpression { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the condition expression for this branch (null for 'else' branch).
    /// </summary>
    public string? ConditionExpression { get; set; }

    /// <summary>
    /// Gets or sets whether this is the default (else) branch.
    /// </summary>
    public bool IsDefault { get; set; } = false;

    /// <summary>The compiled condition, re-evaluated against live values.</summary>
    internal Ir.IrExpr? Condition;
}

/// <summary>
/// Represents and executes a VHDL conditional signal assignment (when...else).
/// </summary>
/// <remarks>
/// <para><strong>Supported VHDL Syntax:</strong></para>
/// <code>
/// target &lt;= value1 when cond1 else
///           value2 when cond2 else
///           default_value;
/// </code>
/// <para><strong>Execution:</strong></para>
/// <para>
/// Conditions are evaluated in order. The first condition that evaluates to true
/// determines the assigned value. If no condition is true, the default value is used.
/// </para>
/// </remarks>
public class ConditionalAssignment : ISControl, IConcurrentStatement
{
    /// <summary>The variables in scope during condition and value evaluation.</summary>
    private readonly HashSet<Variable> _variables;
    /// <summary>The objects in scope (what its delays may read: generics and constants among them).</summary>
    internal HashSet<Variable> Scope => _variables;

    /// <summary>Each branch's compiled assignment (what <see cref="StaticDelays"/> reads its delays from).</summary>
    internal IEnumerable<Operation> Assignments => _target.Assignments;

    /// <summary>The target and each branch's assignment.</summary>
    private readonly BranchTarget<ConditionalBranch> _target;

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
    /// Gets the list of conditional branches.
    /// </summary>
    public List<ConditionalBranch> Branches { get; private set; } = new();

    /// <inheritdoc/>
    public IEnumerable<string> ReadTexts =>
        [Operation.TargetSelectors(_target.Text), .. Branches.Select(b => b.ValueExpression), .. Branches.Select(b => b.ConditionExpression ?? string.Empty)];

    /// <summary>
    /// Initializes a new instance with an explicit target, whole (<c>y</c>) or
    /// part (<c>y(0)</c>, <c>v(3 downto 2)</c>).
    /// </summary>
    /// <param name="variables">The variables in scope.</param>
    /// <param name="target">The target as written.</param>
    public ConditionalAssignment(HashSet<Variable> variables, string target)
    {
        _variables = variables;
        _target = new BranchTarget<ConditionalBranch>(variables);
        _target.Set(target);
    }

    /// <summary>
    /// Executes the conditional assignment asynchronously.
    /// </summary>
    public Task ExecuteAsync() => ExecuteAsync(scheduler: null);

    /// <summary>
    /// Scheduler-aware execution. Mirrors the bug #4 fix for
    /// <see cref="SelectedAssignment"/>: routes the target update through
    /// the supplied scheduler so signal-history sees the change and delta-
    /// cycle semantics apply. Bench Phase E bug #10 fix.
    /// </summary>
    public Task ExecuteAsync(Services.SignalScheduler? scheduler)
    {
        if (!_target.IsDeclared || Branches.Count == 0)
            return Task.CompletedTask;

        foreach (var branch in Branches)
        {
            if (branch.IsDefault)
            {
                _target.Assign(branch, branch.ValueExpression, scheduler);
                return Task.CompletedTask;
            }

            if (branch.Condition is { } condition && Truth.Of(condition.Evaluate()))
            {
                _target.Assign(branch, branch.ValueExpression, scheduler);
                return Task.CompletedTask;
            }
        }

        return Task.CompletedTask;
    }


    /// <summary>Nothing to read: <see cref="TryParse"/> builds the statement from its text.</summary>
    public void Syntetize() { }

    /// <summary>
    /// Parses a conditional assignment from raw operation string.
    /// </summary>
    /// <param name="operation">The raw operation string like "target &lt;= val1 when cond1 else val2".</param>
    /// <param name="variables">The variables in scope.</param>
    /// <returns>A new ConditionalAssignment instance, or null if not a conditional assignment.</returns>
    public static ConditionalAssignment? TryParse(string operation, HashSet<Variable> variables, int sourceLine = 0)
    {
        // Check if this contains 'when' keyword (indicating conditional assignment)
        if (!operation.Contains("when", StringComparison.OrdinalIgnoreCase))
            return null;

        // Find the assignment operator: `<=` (signal) or `:=` (VHDL-2008 variable),
        // whichever comes first (a `<=` after `:=` is a comparison in a condition).
        int signalAt = operation.IndexOf("<=", StringComparison.Ordinal), variableAt = operation.IndexOf(":=", StringComparison.Ordinal);
        bool isVariable = variableAt >= 0 && (signalAt < 0 || variableAt < signalAt);
        int assignIndex = isVariable ? variableAt : signalAt;
        if (assignIndex < 0)
            return null;

        string targetPart = operation[..assignIndex].Trim();
        string valuePart = operation[(assignIndex + 2)..].Trim();

        var assignment = new ConditionalAssignment(variables, targetPart);
        assignment._target.Operator = isVariable ? ":=" : "<=";

        // Parse branches from value part; every condition is compiled once, here (v3.2.2).
        ParseBranchesFromString(assignment, valuePart);
        foreach (var branch in assignment.Branches)
            if (!branch.IsDefault && !string.IsNullOrEmpty(branch.ConditionExpression))
                branch.Condition = ExpressionCompiler.Compile(branch.ConditionExpression, variables, sourceLine);

        // v1.22.0 (item 3): extend the input-port (C8) and type/width (C4/C5)
        // checks to this conditional (when…else) form. Only branch values are
        // validated, never a `when` condition (it may use `<=` as a comparison).
        foreach (var branch in assignment.Branches)
            assignment._target.Validate(branch, branch.ValueExpression, sourceLine);

        return assignment;
    }

    /// <summary>
    /// Parses branches from a string like "val1 when cond1 else val2 when cond2 else default".
    /// </summary>
    /// <param name="assignment">The conditional assignment to populate with branches.</param>
    /// <param name="valuePart">The string containing value-when-condition-else branches.</param>
    private static void ParseBranchesFromString(ConditionalAssignment assignment, string valuePart)
    {
        // Split by 'else' first
        var parts = SplitByKeyword(valuePart, "else");

        foreach (var part in parts)
        {
            var branch = new ConditionalBranch();
            string trimmedPart = part.Trim();

            // Check for 'when' in this part
            int whenIndex = FindKeywordIndex(trimmedPart, "when");
            if (whenIndex > 0)
            {
                branch.ValueExpression = trimmedPart[..whenIndex].Trim();
                branch.ConditionExpression = trimmedPart[(whenIndex + 4)..].Trim();
            }
            else
            {
                // No 'when' - this is either a value or default
                branch.ValueExpression = trimmedPart;
                branch.IsDefault = true;
            }

            if (!string.IsNullOrEmpty(branch.ValueExpression))
            {
                assignment.Branches.Add(branch);
            }
        }
    }

    /// <summary>
    /// Splits a string by a keyword, respecting parentheses.
    /// </summary>
    /// <param name="text">The text to split.</param>
    /// <param name="keyword">The keyword to split by (e.g., "else").</param>
    /// <returns>A list of string segments separated by the keyword.</returns>
    private static List<string> SplitByKeyword(string text, string keyword)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        int parenDepth = 0;
        string lowerText = text.ToLower();
        int i = 0;

        while (i < text.Length)
        {
            if (text[i] == '(')
                parenDepth++;
            else if (text[i] == ')')
                parenDepth--;

            // Check for keyword at current position (if not in parens)
            if (parenDepth == 0 && i + keyword.Length <= text.Length)
            {
                bool isKeyword = lowerText.Substring(i, keyword.Length) == keyword;
                // Make sure it's a word boundary
                bool startBoundary = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
                bool endBoundary = i + keyword.Length >= text.Length || !char.IsLetterOrDigit(text[i + keyword.Length]);

                if (isKeyword && startBoundary && endBoundary)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    i += keyword.Length;
                    continue;
                }
            }

            current.Append(text[i]);
            i++;
        }

        parts.Add(current.ToString());
        return parts;
    }

    /// <summary>
    /// Finds keyword index respecting parentheses.
    /// </summary>
    /// <param name="text">The text to search in.</param>
    /// <param name="keyword">The keyword to search for (e.g., "when").</param>
    /// <returns>The index of the keyword in the text, or -1 if not found.</returns>
    private static int FindKeywordIndex(string text, string keyword)
    {
        string lowerText = text.ToLower();
        int parenDepth = 0;

        for (int i = 0; i <= text.Length - keyword.Length; i++)
        {
            if (text[i] == '(')
                parenDepth++;
            else if (text[i] == ')')
                parenDepth--;

            if (parenDepth == 0 && lowerText.Substring(i, keyword.Length) == keyword)
            {
                bool startBoundary = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
                bool endBoundary = i + keyword.Length >= text.Length || !char.IsLetterOrDigit(text[i + keyword.Length]);

                if (startBoundary && endBoundary)
                    return i;
            }
        }

        return -1;
    }

}
