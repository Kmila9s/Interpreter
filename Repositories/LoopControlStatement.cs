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
/// When it runs and its condition holds (or it has none) it throws the statement's
/// <see cref="LoopControlException"/>, caught by the enclosing (or labelled) loop. The
/// condition is compiled once, when the statement is read (v3.2.2).
/// </summary>
public abstract class LoopControlStatement : ISControl
{
    private readonly HashSet<Variable> _variables;
    private readonly TokenStream _streamer;

    /// <summary>The label of the loop it targets, or null for the innermost loop.</summary>
    public string? Label { get; private set; }

    /// <summary>The compiled <c>when</c> condition; null for an unconditional statement.</summary>
    public IrExpr? Condition { get; private set; }

    /// <summary>The statement's keyword (<c>exit</c>/<c>next</c>).</summary>
    protected abstract string Keyword { get; }

    /// <summary>The exception that leaves (<c>exit</c>) or restarts (<c>next</c>) the loop.</summary>
    protected abstract LoopControlException Jump(string? label);

    /// <summary>Creates the statement over <paramref name="streamer"/>, positioned at its keyword.</summary>
    /// <param name="variables">The objects visible to the condition.</param>
    /// <param name="streamer">The token stream.</param>
    protected LoopControlStatement(HashSet<Variable> variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer = streamer;
    }

    /// <summary>Throws the jump when the condition holds or there is none.</summary>
    /// <returns>A completed task when the condition does not hold.</returns>
    public Task ExecuteAsync()
    {
        if (Condition is null || Truth.Of(Condition.Evaluate())) throw Jump(Label);
        return Task.CompletedTask;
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
            if (_streamer.Current?.Value.ToLower() == "when" || _streamer.Current?.Value == ";")
                Label = potentialLabel;
        }

        if (_streamer.Current?.Value.ToLower() == "when")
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
public sealed class ExitStatement(HashSet<Variable> variables, TokenStream streamer) : LoopControlStatement(variables, streamer)
{
    /// <inheritdoc/>
    protected override string Keyword => "exit";

    /// <inheritdoc/>
    protected override LoopControlException Jump(string? label) => new ExitException(label);
}

/// <summary>The VHDL <c>next</c> statement: skips to the next iteration of the innermost (or labelled) loop.</summary>
public sealed class NextStatement(HashSet<Variable> variables, TokenStream streamer) : LoopControlStatement(variables, streamer)
{
    /// <inheritdoc/>
    protected override string Keyword => "next";

    /// <inheritdoc/>
    protected override LoopControlException Jump(string? label) => new NextException(label);
}
