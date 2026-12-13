using System.Text;
using Interpreter.Interfaces;
using Interpreter.Ir;
using Interpreter.Models;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// A loop control statement, <c>exit</c> or <c>next</c>:
/// <code>
/// exit;  exit lbl;  exit when cond;  exit lbl when cond;
/// next;  next lbl;  next when cond;  next lbl when cond;
/// </code>
/// Its IR form (<see cref="Ir.IrLoopControl"/>) leaves or restarts the enclosing (or
/// labelled) loop when its condition holds (or it has none). The condition is compiled
/// once, when the statement is read (v3.2.2).
/// </summary>
public abstract class LoopControlStatement : ISControl
{
    private readonly AnalysisScope _variables;
    private readonly TokenStream _streamer;

    /// <summary>The label of the loop it targets, or null for the innermost loop.</summary>
    public string? Label { get; private set; }

    /// <summary>
    /// Makes the statement target the innermost loop: its label names no enclosing loop,
    /// which GHDL rejects and Kmila runs this way (rule 26).
    /// </summary>
    internal void TargetInnermostLoop() => Label = null;

    /// <summary>1-based source line of the statement (0 when unknown).</summary>
    public int SourceLine { get; init; }

    /// <summary>The compiled <c>when</c> condition; null for an unconditional statement.</summary>
    public IrExpr? Condition { get; private set; }

    /// <summary>The statement's keyword (<c>exit</c>/<c>next</c>).</summary>
    protected abstract string Keyword { get; }

    /// <summary>Creates the statement over <paramref name="streamer"/>, positioned at its keyword.</summary>
    /// <param name="variables">The objects visible to the condition.</param>
    /// <param name="streamer">The token stream.</param>
    protected LoopControlStatement(AnalysisScope variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer = streamer;
    }

    /// <summary>Reads <c>keyword [label] [when condition] ;</c>.</summary>
    public void Syntetize()
    {
        int line = _streamer.Current?.SourceLine ?? 0;
        _streamer.Expect(KEYWORDS); // consume the keyword

        if (_streamer.Current?.Type == IDENTIFIERS)
        {
            string potentialLabel = _streamer.Current.Value;
            _streamer.MoveNext();
            if (_streamer.Current?.Value.ToLowerInvariant() == "when" || _streamer.Current?.Value == ";")
                Label = potentialLabel;
        }

        if (_streamer.Current?.Value.ToLowerInvariant() == "when")
        {
            _streamer.MoveNext(); // consume 'when'
            var condition = new StringBuilder();
            while (_streamer.Current?.Value != ";")
            {
                if (_streamer.Current is null)
                    throw new ParserException($"';' expected after the {Keyword} condition", _streamer.Previous);
                condition.Append(_streamer.Current.Value + " ");
                _streamer.MoveNext();
            }
            Condition = ExpressionCompiler.Compile(condition.ToString().Trim(), _variables, line);
        }

        if (_streamer.Current?.Value == ";") _streamer.MoveNext();
    }
}

/// <summary>The VHDL <c>exit</c> statement: leaves the innermost (or labelled) loop.</summary>
public sealed class ExitStatement(AnalysisScope variables, TokenStream streamer) : LoopControlStatement(variables, streamer)
{
    /// <inheritdoc/>
    protected override string Keyword => "exit";

    /// <inheritdoc/>
}

/// <summary>The VHDL <c>next</c> statement: skips to the next iteration of the innermost (or labelled) loop.</summary>
public sealed class NextStatement(AnalysisScope variables, TokenStream streamer) : LoopControlStatement(variables, streamer)
{
    /// <inheritdoc/>
    protected override string Keyword => "next";

    /// <inheritdoc/>
}
