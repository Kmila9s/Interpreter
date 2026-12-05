using System.Text;
using Interpreter.Interfaces;
using Interpreter.Models;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// Represents and executes a VHDL 'return' statement.
/// </summary>
/// <remarks>
/// <para><strong>Supported VHDL Syntax:</strong></para>
/// <code>
/// return;              -- Return from procedure (no value)
/// return expression;   -- Return from function with value
/// return a + b;        -- Return computed value from function
/// </code>
/// <para><strong>Execution:</strong></para>
/// <para>
/// Its IR form (<see cref="Ir.IrReturn"/>) evaluates the expression and ends the innermost
/// call; the executor unwinds its frames (v3.2.3: no exception).
/// </para>
/// </remarks>
public class ReturnStatement : ISControl
{
    /// <summary>The variables in scope during return expression evaluation.</summary>
    private readonly HashSet<Variable> _variables;
    /// <summary>The token stream used for parsing the return statement, or null if constructed explicitly.</summary>
    private readonly TokenStream? _streamer;

    /// <summary>
    /// Gets whether this return statement has an expression (for functions).
    /// </summary>
    public bool HasExpression { get; private set; } = false;

    /// <summary>1-based source line of the statement (0 when unknown).</summary>
    public int SourceLine { get; init; }

    /// <summary>
    /// Gets the return expression string.
    /// </summary>
    public string ExpressionString { get; private set; } = string.Empty;

    /// <summary>The return value expression, compiled once when the statement is read; null for <c>return;</c>.</summary>
    internal Ir.IrExpr? Expression => _expression;
    private Ir.IrExpr? _expression;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReturnStatement"/> class.
    /// </summary>
    /// <param name="variables">The variables in scope.</param>
    /// <param name="streamer">The token stream for parsing.</param>
    /// <param name="returnShape">The function's return type and width (an untyped aggregate takes it), or null.</param>
    public ReturnStatement(HashSet<Variable> variables, TokenStream streamer, Variable? returnShape = null)
    {
        _variables = variables;
        _streamer = streamer;
        _returnShape = returnShape;
    }

    private readonly Variable? _returnShape;

    /// <summary>
    /// Synthesizes the return statement from the token stream.
    /// </summary>
    public void Syntetize()
    {
        if (_streamer == null) return;

        _streamer.Expect(KEYWORDS); // consume 'return'

        // Check if there's an expression (not immediately followed by ';')
        if (_streamer.Current?.Value != ";")
        {
            HasExpression = true;

            var expressionBuilder = new StringBuilder();
            while (_streamer.Current?.Value != ";")
            {
                expressionBuilder.Append(_streamer.Current?.Value + " ");
                _streamer.MoveNext();
            }
            ExpressionString = expressionBuilder.ToString().Trim();
            if (ExpressionString.Length > 0) _expression = ExpressionCompiler.Compile(ExpressionString, _variables, SourceLine, _returnShape);
        }

        // Consume ';'
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext();
        }
    }

}
