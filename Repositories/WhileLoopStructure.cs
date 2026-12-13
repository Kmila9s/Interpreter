using System.Text;
using Interpreter.Interfaces;
using Interpreter.Models;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// Represents and manages the logic for a VHDL 'while' loop statement.
/// Parses and executes while loops with condition-based iteration.
/// </summary>
/// <remarks>
/// <para><strong>Supported VHDL Syntax:</strong></para>
/// <code>
/// -- Simple while loop
/// while count &lt; 10 loop
///     count := count + 1;
/// end loop;
///
/// -- While loop with complex condition
/// while (enable = '1') and (error = '0') loop
///     process_data;
/// end loop;
///
/// -- While loop with exit
/// while true loop
///     statements;
///     exit when done = '1';
/// end loop;
/// </code>
/// <para><strong>Features:</strong></para>
/// <list type="bullet">
/// <item>Condition evaluation before each iteration</item>
/// <item>Support for boolean, std_logic ('1'/'0'), and string conditions</item>
/// <item>Nested control structures (if, case, loops) within body</item>
/// <item>Exit statement support with optional 'when' condition</item>
/// </list>
/// <para><strong>Condition Evaluation:</strong></para>
/// <para>
/// The condition is re-evaluated before each iteration using a fresh Operation instance.
/// This ensures variable changes in the loop body affect the condition.
/// Supported condition result types:
/// </para>
/// <list type="bullet">
/// <item><c>bool</c> - Direct boolean evaluation</item>
/// <item><c>char</c> - '1' is true, anything else is false</item>
/// <item><c>string</c> - "1" or "true" (case-insensitive) is true</item>
/// </list>
/// </remarks>
public class WhileLoopStructure : ISControl
{
    /// <summary>The variables in scope during condition and loop body evaluation.</summary>
    private readonly AnalysisScope _variables;
    /// <summary>1-based source line of the statement (errors in its condition/selector report it).</summary>
    private int _line;

    /// <summary>The token stream used for parsing the while loop structure.</summary>
    private readonly TokenStream _streamer;
    /// <summary>Reader of the loop body (null until <see cref="Syntetize"/> for a stand-alone loop).</summary>
    private SequentialStatementReader? _reader;

    /// <summary>The compiled loop condition.</summary>
    public Ir.IrExpr? Condition { get; private set; }

    /// <summary>
    /// Gets the list of tasks to execute in the loop body.
    /// </summary>
    public List<object> Tasks { get; private set; } = new();

    /// <summary>
    /// Gets or sets the optional loop label for targeted exit/next statements.
    /// </summary>
    public string? LoopLabel { get; set; }

    /// <summary>1-based source line of the statement (0 when unknown).</summary>
    public int SourceLine { get; init; }

    /// <summary>
    /// Initializes a new instance of the <see cref="WhileLoopStructure"/> class.
    /// </summary>
    /// <param name="Variables">The set of variables available in the current scope.</param>
    /// <param name="Tokenizer">The token stream to read the while loop structure from.</param>
    public WhileLoopStructure(AnalysisScope Variables, TokenStream Tokenizer)
    {
        _variables = Variables;
        _streamer = Tokenizer;
    }

    /// <summary>Creates a loop read by <paramref name="reader"/> (stream on its first keyword).</summary>
    public WhileLoopStructure(SequentialStatementReader reader) : this(reader.Scope, reader.Stream)
    {
        _reader = reader;
    }

    /// <summary>
    /// Synthesizes the while loop structure from the token stream.
    /// </summary>
    public void Syntetize()
    {
        Interpreter.Services.ParseTrace.Log($"WhileLoop @{(_streamer.Current?.Line ?? 0) + 1}");
        _line = _streamer.Current?.SourceLine ?? 0;
        _streamer.Expect(KEYWORDS); // consume 'while'

        // Parse condition until 'loop'
        var (condition, closed) = StatementHeader.Read(_streamer, "loop");
        if (!closed)
        {
            if (_streamer.Current is null || condition.Count == 0)
                throw new ParserException("'loop' expected after the while condition", _streamer.Current ?? _streamer.Previous);
            StatementHeader.ReportMissing(_streamer, "loop", "'while' condition", _variables.Diagnostics);
        }

        Condition = ExpressionCompiler.Compile(string.Join(' ', condition.Select(t => t.Value)), _variables, _line);

        // Consume 'loop'
        if (_streamer.Current?.Value.ToLowerInvariant() == "loop")
        {
            _streamer.MoveNext();
        }

        // Parse loop body
        SyntetizeLoopBody();
    }

    /// <summary>
    /// Synthesizes the loop body.
    /// </summary>
    private void SyntetizeLoopBody() =>
        (_reader ?? new SequentialStatementReader(_streamer, _variables))
            .InLoop(LoopLabel).ReadUntil(Tasks, "end");
}
