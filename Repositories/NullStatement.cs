using Interpreter.Interfaces;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// Represents and executes a VHDL 'null' statement.
/// </summary>
/// <remarks>
/// <para><strong>Supported VHDL Syntax:</strong></para>
/// <code>
/// null;  -- No operation, placeholder statement
/// </code>
/// <para><strong>Common Uses:</strong></para>
/// <list type="bullet">
/// <item>Placeholder in empty branches: <c>else null;</c></item>
/// <item>Placeholder in case 'others' clause: <c>when others => null;</c></item>
/// <item>Explicit no-op in sequential regions</item>
/// </list>
/// <para><strong>Execution:</strong></para>
/// <para>
/// Does nothing. Returns immediately with no side effects.
/// </para>
/// </remarks>
public class NullStatement : ISControl, ISimpleStatement
{
    /// <summary>The token stream used for parsing the null statement, or null if constructed without one.</summary>
    private readonly TokenStream? _streamer;

    /// <summary>
    /// Initializes a new instance of the <see cref="NullStatement"/> class.
    /// </summary>
    public NullStatement()
    {
        _streamer = null;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NullStatement"/> class.
    /// </summary>
    /// <param name="streamer">The token stream for parsing.</param>
    public NullStatement(TokenStream streamer)
    {
        _streamer = streamer;
    }

    /// <summary>Does nothing (the statement exists to fill a branch).</summary>
    public Models.SimulationEnd? Run(Ir.Values.EvalContext ctx) => null;

    /// <inheritdoc/>
    public int SourceLine { get; init; }

    /// <summary>
    /// Synthesizes the null statement from the token stream.
    /// </summary>
    public void Syntetize()
    {
        if (_streamer == null) return;

        _streamer.Expect(KEYWORDS); // consume 'null'

        // Consume ';'
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext();
        }
    }

}
