using System.Text;
using Parser.Models;
using Parser.Repositories;
using Interpreter.Engine;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Readers;

/// <summary>
/// F-G-16 (2026-07-18): represents and executes a VHDL <c>assert</c>
/// statement. Prior to F-G-16 every <c>assert</c> was silently skipped via
/// <c>SkipToSemicolonInclusive</c>, so testbench self-checks that expected
/// to fail loudly on wrong outputs stayed invisible.
///
/// Supported forms:
/// <code>
/// assert &lt;condition&gt;;
/// assert &lt;condition&gt; report &lt;message&gt;;
/// assert &lt;condition&gt; severity &lt;level&gt;;
/// assert &lt;condition&gt; report &lt;message&gt; severity &lt;level&gt;;
/// </code>
///
/// Fires (emits via <see cref="ReportBus"/>) when <c>condition</c>
/// evaluates to FALSE. Default message is <c>"Assertion violation"</c>,
/// default severity is <c>error</c>. If condition evaluation throws or
/// returns an unrecognised shape, treat as failure (emit) — students
/// diagnosing a broken design need the noise more than the silence.
///
/// The condition is compiled once when the statement is read (v3.2.2); a condition
/// that does not compile keeps the old run-time behaviour: the assertion fires.
/// Its message is a <see cref="ReportMessage"/>, compiled once like a
/// <c>report</c>'s (<c>to_string(sig(slice))</c>, <c>'image</c>, identifiers).
/// </summary>
public sealed class AssertStatement : ISControl, ISimpleStatement
{
    private readonly AnalysisScope _variables;
    /// <summary>1-based source line of the statement (errors in its condition report it).</summary>
    private int _line;

    /// <inheritdoc/>
    public int SourceLine => _line;

    private readonly TokenStream? _streamer;

    /// <summary>Raw source text of the condition expression (its implicit sensitivity reads it).</summary>
    public string ConditionString { get; private set; } = string.Empty;

    /// <summary>The compiled condition; null when it is empty or does not compile.</summary>
    private Ir.IrExpr? _condition;

    /// <summary>The compiled condition (null when it did not compile).</summary>
    internal Ir.IrExpr? Condition => _condition;

    /// <summary>Tokens of the optional <c>report</c> expression (empty when absent).</summary>
    private readonly List<string> _reportTokens = new();

    // The report message, compiled once (null when absent).
    private ReportMessage? _message;

    /// <summary>What the statement reads: its condition and its message (v3.2.5 D6).</summary>
    internal IEnumerable<object> ReadItems => [.. _condition is { } c ? [c] : Array.Empty<object>(), .. _message?.ReadItems ?? []];

    /// <summary>VHDL severity level (default <c>error</c> per LRM).</summary>
    public string Severity { get; private set; } = "error";

    /// <summary>Creates an assert statement bound to the given variable scope and token stream.</summary>
    /// <param name="variables">The variable scope used to evaluate the condition.</param>
    /// <param name="streamer">The token stream positioned at the assert statement.</param>
    public AssertStatement(AnalysisScope variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer  = streamer;
    }

    /// <summary>Parses the assert statement (condition, optional report message and severity) from the token stream.</summary>
    public void Syntetize()
    {
        if (_streamer == null) return;

        _line = _streamer.Current?.SourceLine ?? 0;
        _streamer.Expect(Constants.TYPE.KEYWORDS); // consume 'assert'

        // Condition: everything up to `report`, `severity`, or `;` (a string
        // literal is one token, so a `;` inside one never truncates it).
        var cond = new StringBuilder();
        while (_streamer.Current != null)
        {
            var val = _streamer.Current.Value ?? string.Empty;
            var low = val.ToLowerInvariant();
            if (val == ";" || low == "report" || low == "severity") break;
            cond.Append(val).Append(' ');
            _streamer.MoveNext();
        }
        ConditionString = cond.ToString().Trim();
        // A condition that does not compile is an analysis error, as in GHDL (v3.2.4 E).
        if (ConditionString.Length > 0) _condition = ExpressionCompiler.Compile(ConditionString, _variables, _line);

        // Optional `report <expr>`.
        if (_streamer.Current?.Value?.ToLowerInvariant() == "report")
        {
            _streamer.MoveNext(); // consume 'report'
            while (_streamer.Current != null)
            {
                var val = _streamer.Current.Value ?? string.Empty;
                if (val == ";" || val.Equals("severity", StringComparison.OrdinalIgnoreCase)) break;
                _reportTokens.Add(val);
                _streamer.MoveNext();
            }
        }

        // Optional `severity <level>`.
        if (_streamer.Current?.Value?.ToLowerInvariant() == "severity")
        {
            _streamer.MoveNext(); // consume 'severity'
            if (_streamer.Current != null && _streamer.Current.Value != ";")
            {
                Severity = _streamer.Current.Value.ToLowerInvariant();
                _streamer.MoveNext();
            }
        }

        if (_streamer.Current?.Value == ";") _streamer.MoveNext();
        if (_reportTokens.Count > 0) _message = ReportMessage.Compile(_reportTokens, _variables, _line);
    }

    /// <summary>Evaluates the condition and emits an assertion violation report when it does not hold.</summary>
    public SimulationEnd? Run(Ir.Values.EvalContext ctx)
    {
        bool conditionHolds;
        string? unevaluated = null;
        try
        {
            // Empty condition (`assert;`) treated as false so it fires — an
            // unconditional testbench signal. Uncommon but defined by LRM. A
            // condition that did not compile fires too.
            conditionHolds = _condition is { } condition && condition.Holds(ctx);
        }
        catch (Exception e) when (e is not (SimulationRuntimeException or Interpreter.Engine.Execution.FunctionEndedRun))
        {
            // A design error ends the run (SimulationRuntimeException, as in GHDL). Anything else
            // is Kmila failing to evaluate the condition: the assertion fires — loud on unknown —
            // and its message says why, so the failure is never mistaken for the design's.
            conditionHolds = false;
            unevaluated = $"{e.GetType().Name}: {e.Message}";
        }

        if (conditionHolds) return null;

        var msg = _message?.Render(ctx) ?? "Assertion violation";
        if (unevaluated is not null)
            msg += $" (Kmila could not evaluate the condition{(_line > 0 ? $" at line {_line}" : "")}: {unevaluated})";
        ctx.Simulation.Reports.Emit(msg, $"assertion {Severity}", _line);
        // `severity failure` ends the simulation with an error (GHDL: "simulation failed").
        return Severity == "failure" ? SimulationEnd.Failure(msg, _line, "assertion failure") : null;
    }
}
