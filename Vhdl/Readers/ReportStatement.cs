using System.Text;
using Parser.Models;
using Parser.Repositories;
using Interpreter.Engine;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Readers;

/// <summary>
/// F-G-11 (2026-07-18): represents and executes a VHDL <c>report</c>
/// statement. Prior to F-G-11 every report was silently skipped via
/// a skip-to-<c>;</c> helper,
/// which meant testbench self-checking sweeps produced no observable output.
///
/// Supported forms:
/// <code>
/// report "message";
/// report "part" &amp; other &amp; " and more";
/// report "message" severity note;      -- severity clause is captured but ignored
/// </code>
///
/// Best-effort evaluation: for each token in the expression, string literals
/// pass through with their quotes stripped, bare identifiers that resolve to
/// a string in the process's variable scope are substituted (used by the
/// Ring 5 25-case markers where <c>name</c> is a procedure parameter), and
/// anything else falls back to the raw source text. This is imperfect —
/// full VHDL string handling (<c>image</c> attributes,
/// <c>to_string(vector)</c>, etc.) is future work — but covers the
/// straight <c>report "…";</c> case that testbenches use for progress
/// markers.
/// </summary>
public sealed class ReportStatement : ISControl, ISimpleStatement
{
    private readonly AnalysisScope _variables;
    private readonly TokenStream? _streamer;

    /// <summary>Raw expression text captured between <c>report</c> and the terminating <c>;</c> (severity clause included when present).</summary>
    public string RawExpression { get; private set; } = string.Empty;

    /// <summary>Severity level (<c>note</c> when omitted, per the LRM).</summary>
    public string Severity { get; private set; } = "note";

    /// <summary>Individual tokens of the expression, for best-effort evaluation at <see cref="Run"/> time.</summary>
    private readonly List<string> _tokens = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ReportStatement"/> class.
    /// </summary>
    /// <param name="variables">The variables in scope for the report expression.</param>
    /// <param name="streamer">The token stream positioned at the report statement.</param>
    public ReportStatement(AnalysisScope variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer = streamer;
    }

    /// <summary>
    /// Parses <c>report &lt;expression&gt; [severity &lt;level&gt;];</c>.
    /// Consumes the terminating <c>;</c>. The expression text is captured
    /// verbatim; individual tokens are also kept so <see cref="Run"/>
    /// can do the small amount of runtime substitution we support today.
    /// </summary>
    public void Syntetize()
    {
        if (_streamer == null) return;

        _line = _streamer.Current?.SourceLine ?? 0;
        _streamer.Expect(Constants.TYPE.KEYWORDS); // consume 'report'

        // String literals are single tokens (G56), so a `;` or `severity`
        // inside one never ends the walk.
        var raw = new StringBuilder();
        while (_streamer.Current != null)
        {
            var val = _streamer.Current.Value;
            if (val == ";") break;

            // Stop capturing at 'severity' but still consume its token +
            // level identifier so the ';' termination stays intact.
            if (val.Equals("severity", StringComparison.OrdinalIgnoreCase))
            {
                _streamer.MoveNext(); // 'severity'
                if (_streamer.Current != null && _streamer.Current.Value != ";")
                {
                    Severity = _streamer.Current.Value.ToLowerInvariant();
                    _streamer.MoveNext(); // level (note / warning / error / failure)
                }
                continue;
            }

            _tokens.Add(val);
            raw.Append(val).Append(' ');
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value == ";") _streamer.MoveNext(); // consume ';'

        RawExpression = raw.ToString().TrimEnd();
        _message = ReportMessage.Compile(_tokens, _variables, _line);
    }

    // The message, compiled once when the statement is read (v3.2.2).
    private ReportMessage? _message;

    /// <summary>What the statement reads: its message (v3.2.5 D6).</summary>
    internal IEnumerable<object> ReadItems => _message?.ReadItems ?? [];

    // 1-based line of the `report` keyword (the end of a `severity failure` cites it).
    private int _line;

    /// <inheritdoc/>
    public int SourceLine => _line;

    /// <summary>
    /// Fires the report to the run's <see cref="ReportBus"/>. Best-effort renders the
    /// captured tokens: string literals lose their quotes, bare identifiers
    /// that resolve to a variable with a printable value get substituted,
    /// everything else round-trips as source text.
    /// </summary>
    public SimulationEnd? Run(Ir.Values.EvalContext ctx)
    {
        var rendered = _message?.Render(ctx) ?? string.Empty;
        if (string.IsNullOrEmpty(rendered)) rendered = RawExpression;
        ctx.Simulation.Reports.Emit(rendered, $"report {Severity}", _line);
        // `severity failure` ends the simulation with an error, as in GHDL.
        return Severity == "failure" ? SimulationEnd.Failure(rendered, _line, "report failure") : null;
    }

}
