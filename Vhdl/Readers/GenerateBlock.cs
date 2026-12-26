using System.Globalization;
using System.Text;
using Parser.Models;
using Parser.Repositories;
using Interpreter.Vhdl.Analysis;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Vhdl.Readers;

/// <summary>
/// Specifies the type of generate statement.
/// </summary>
public enum GenerateType
{
    /// <summary>For-generate: Iterative replication.</summary>
    ForGenerate,
    /// <summary>If-generate: Conditional inclusion.</summary>
    IfGenerate
}

/// <summary>
/// Represents and executes a VHDL generate statement.
/// </summary>
/// <remarks>
/// <para><strong>Supported VHDL Syntax:</strong></para>
/// <code>
/// -- For-generate (iterative)
/// label : for i in 0 to 7 generate
///     signal_name(i) &lt;= some_expression;
/// end generate [label];
///
/// -- If-generate (conditional)
/// label : if CONDITION generate
///     -- statements
/// end generate [label];
/// </code>
/// <para><strong>Execution:</strong></para>
/// <para>
/// For-generate: The body is executed multiple times with the loop variable
/// taking each value in the specified range.
/// </para>
/// <para>
/// If-generate: The body is executed only if the condition is true at synthesis time.
/// </para>
/// </remarks>
public class GenerateBlock : ISControl
{
    /// <summary>The variables in scope during generate block evaluation.</summary>
    private readonly AnalysisScope _variables;
    /// <summary>The token stream used for parsing the generate block.</summary>
    private readonly TokenStream? _streamer;

    /// <summary>
    /// Gets the label of the generate block.
    /// </summary>
    public string Label { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the type of generate statement.
    /// </summary>
    public GenerateType Type { get; private set; } = GenerateType.ForGenerate;

    /// <summary>
    /// Gets the loop variable name (for for-generate).
    /// </summary>
    public string LoopVariableName { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the range start (for for-generate).
    /// </summary>
    public int RangeStart { get; private set; } = 0;

    /// <summary>
    /// Gets the range end (for for-generate).
    /// </summary>
    public int RangeEnd { get; private set; } = 0;

    /// <summary>
    /// Gets whether the range is ascending (for for-generate).
    /// </summary>
    public bool IsAscending { get; private set; } = true;

    /// <summary>
    /// Gets the condition expression (for if-generate).
    /// </summary>
    public string ConditionExpression { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the list of generated tasks (unrolled).
    /// </summary>
    public List<object> Tasks { get; private set; } = new();

    /// <summary>
    /// The component instances of the generate (its nested generates' included): one copy per iteration,
    /// labelled <c>{generate}__{i}__{label}</c> as <see cref="Interpreter.Vhdl.Analysis.GenerateUnroller"/> names them, with
    /// each generate parameter replaced by its value in the actuals (v3.2.7 L5).
    /// </summary>
    public List<Interpreter.Vhdl.Analysis.ComponentInstance> Instances { get; } = [];

    /// <summary>
    /// The signals and variables declared in the body (and its blocks), one object per copy: each iteration has its own
    /// (v3.2.8 L2: so that a description of the design tells the copies apart; before, they met by name).
    /// </summary>
    public List<Variable> Locals { get; } = [];

    /// <summary>
    /// The name prefix of each copy of the body that elaboration keeps (<c>g__0__</c>, <c>small__</c>), in order: a scope of
    /// the design even when it declares nothing (v3.3.2 B).
    /// </summary>
    public List<string> Copies { get; } = [];

    /// <summary>The <see cref="Copies"/> of every (nested) generate of <paramref name="tasks"/>, outer ones first.</summary>
    public static IEnumerable<string> CopiesOf(IEnumerable<object> tasks) =>
        tasks.OfType<GenerateBlock>().SelectMany(g => g.Copies.Concat(CopiesOf(g.Tasks)));

    /// <summary>The <see cref="Locals"/> of every (nested) generate of <paramref name="tasks"/>.</summary>
    public static IEnumerable<Variable> LocalsOf(IEnumerable<object> tasks) =>
        tasks.OfType<GenerateBlock>().SelectMany(g => g.Locals.Concat(LocalsOf(g.Tasks)));

    /// <summary>The generate parameters of the enclosing generates, with their value in the current iteration.</summary>
    private IReadOnlyDictionary<string, string> _outer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // The parameters in scope while a body is read (the enclosing ones and this generate's own), and the label prefix of its copies.
    private IReadOnlyDictionary<string, string> _parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private string _copy = string.Empty;

    /// <summary>
    /// <paramref name="tasks"/> with every (nested) generate replaced by its statements: a
    /// generate is elaboration-time structure, its unrolled statements are ordinary
    /// concurrent statements. Returns <paramref name="tasks"/> itself when it has none.
    /// </summary>
    public static List<object> Flatten(List<object> tasks)
    {
        if (!tasks.Any(t => t is GenerateBlock)) return tasks;
        var flat = new List<object>();
        foreach (var task in tasks)
        {
            if (task is GenerateBlock generate) flat.AddRange(Flatten(generate.Tasks));
            else flat.Add(task);
        }
        return flat;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GenerateBlock"/> class.
    /// </summary>
    /// <param name="variables">The variables in scope.</param>
    /// <param name="streamer">The token stream for parsing.</param>
    public GenerateBlock(AnalysisScope variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer = streamer;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GenerateBlock"/> class.
    /// </summary>
    /// <param name="variables">The variables in scope.</param>
    /// <param name="streamer">The token stream for parsing.</param>
    /// <param name="label">The generate block label.</param>
    public GenerateBlock(AnalysisScope variables, TokenStream streamer, string label)
    {
        _variables = variables;
        _streamer = streamer;
        Label = label;
    }

    /// <summary>
    /// Synthesizes the generate block from the token stream.
    /// </summary>
    public void Syntetize()
    {
        if (_streamer == null) return;

        // Check the generate type (for or if)
        if (_streamer.Current?.Value.ToLowerInvariant() == "for")
        {
            Type = GenerateType.ForGenerate;
            SyntetizeForGenerate();
        }
        else if (_streamer.Current?.Value.ToLowerInvariant() == "if")
        {
            Type = GenerateType.IfGenerate;
            SyntetizeIfGenerate();
        }
    }

    /// <summary>
    /// Synthesizes a for-generate statement.
    /// </summary>
    private void SyntetizeForGenerate()
    {
        _streamer!.MoveNext(); // consume 'for'

        // Get loop variable name
        LoopVariableName = _streamer.Current?.Value ?? "";
        _streamer.MoveNext();

        // Expect 'in'
        if (_streamer.Current?.Value.ToLowerInvariant() == "in")
        {
            _streamer.MoveNext();
        }

        // Parse range start
        RangeStart = ParseRangeValue();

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
        RangeEnd = ParseRangeValue();

        // Expect 'generate'
        if (_streamer.Current?.Value.ToLowerInvariant() == "generate")
        {
            _streamer.MoveNext();
        }

        // Parse and unroll the body for each iteration
        UnrollForGenerate();

        // Consume 'end generate [label] ;'
        ConsumeEndGenerate();
    }

    /// <summary>One bound of the for-generate range: a static integer (v3.2.4 I: <see cref="Interpreter.Vhdl.Models.ElaborationValue"/>).</summary>
    /// <exception cref="Parser.Models.ParserException">The bound is missing, is not an integer or is not static.</exception>
    private int ParseRangeValue()
    {
        int line = _streamer!.Current?.SourceLine ?? 0;
        string expr = ForLoopStructure.ReadBound(_streamer);
        if (expr.Length == 0)
            throw new Parser.Models.ParserException($"generate \"{Label}\": a bound of its range is missing", line, 0, Label);
        return Interpreter.Vhdl.Models.ElaborationValue.Int(expr, _variables, line, $"the range of generate \"{Label}\"");
    }

    /// <summary>
    /// Unrolls the for-generate body for each iteration.
    /// </summary>
    private void UnrollForGenerate()
    {
        // Store the body tokens
        List<Token> bodyTokens = CollectBodyTokens();

        // Create tasks for each iteration
        if (IsAscending)
        {
            for (int i = RangeStart; i <= RangeEnd; i++)
            {
                UnrollIteration(bodyTokens, i);
            }
        }
        else
        {
            for (int i = RangeStart; i >= RangeEnd; i--)
            {
                UnrollIteration(bodyTokens, i);
            }
        }
    }

    /// <summary>
    /// Collects tokens until 'end generate'.
    /// </summary>
    /// <returns>A list of tokens representing the generate body (excluding the closing 'end generate').</returns>
    private List<Token> CollectBodyTokens()
    {
        var tokens = new List<Token>();
        int depth = 1;

        while (_streamer!.Current != null && depth > 0)
        {
            string val = _streamer.Current.Value.ToLowerInvariant();

            if (val == "for" || val == "if")
            {
                // Check if followed by 'generate'
                _streamer.SetRollBack();
                _streamer.MoveNext();
                // Skip to check for generate
                while (_streamer.Current != null && _streamer.Current.Value.ToLowerInvariant() != "generate" && _streamer.Current.Value != ";")
                {
                    _streamer.MoveNext();
                }
                if (_streamer.Current?.Value.ToLowerInvariant() == "generate")
                {
                    depth++;
                }
                _streamer.RollBack();
            }
            else if (val == "end")
            {
                // Peek at next token
                var currentToken = _streamer.Current;
                _streamer.MoveNext();
                if (_streamer.Current?.Value.ToLowerInvariant() == "generate")
                {
                    depth--;
                    if (depth == 0)
                    {
                        // Don't include 'end generate' in body
                        break;
                    }
                }
                // Add 'end' token to body
                tokens.Add(currentToken);
            }

            if (depth > 0)
            {
                tokens.Add(_streamer.Current!);
            }
            _streamer.MoveNext();
        }

        return tokens;
    }

    /// <summary>
    /// Unrolls a single iteration of the for-generate.
    /// </summary>
    /// <param name="bodyTokens">The tokens comprising the generate body.</param>
    /// <param name="iterationValue">The loop variable value for this iteration.</param>
    /// <summary>Cancels the load (a host's time limit): a generate of millions of copies stops between copies.</summary>
    public CancellationToken Cancellation { get; init; }

    private void UnrollIteration(List<Token> bodyTokens, int iterationValue)
    {
        Cancellation.ThrowIfCancellationRequested();
        // Create loop variable
        // The generate parameter is a constant in each copy (LRM 11.8): readers may fold it.
        Variable loopVar = new(LoopVariableName, iterationValue.ToString(CultureInfo.InvariantCulture), Constants.DATATYPES.INTEGER) { IsConstant = true };
        _parameters = new Dictionary<string, string>(_outer, StringComparer.OrdinalIgnoreCase) { [LoopVariableName] = iterationValue.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        _copy = $"{_outerCopy}{Label}__{iterationValue}__";
        Copies.Add(_copy);
        var iterationVariables = _variables.Nested([loopVar]);

        // Create a new token stream from body tokens
        if (bodyTokens.Count == 0)
            return;

        TokenStream bodyStream = new(bodyTokens);

        // Parse the body
        int iterations = 0;
        const int maxIterations = 10000;

        while (bodyStream.Current != null && iterations < maxIterations)
        {
            iterations++;
            DispatchBodyStatement(bodyStream, iterationVariables);
        }
    }

    /// <summary>
    /// Checks if current position looks like an if-generate.
    /// </summary>
    /// <param name="stream">The token stream to inspect.</param>
    /// <returns>True if the tokens ahead indicate an if-generate rather than a regular if statement.</returns>
    private static bool LooksLikeIfGenerate(TokenStream stream)
    {
        // Scan ahead to see if we find 'generate' before 'then'
        stream.SetRollBack();
        stream.MoveNext(); // skip 'if'

        while (stream.Current != null)
        {
            string val = stream.Current.Value.ToLowerInvariant();
            if (val == "generate")
            {
                stream.RollBack();
                return true;
            }
            if (val == "then" || val == ";")
            {
                stream.RollBack();
                return false;
            }
            stream.MoveNext();
        }

        stream.RollBack();
        return false;
    }

    /// <summary>
    /// Detects a labeled statement (<c>identifier : …</c>) at the current position
    /// without consuming it, returning the (lower-cased) keyword that follows the
    /// colon — e.g. <c>process</c>, <c>if</c>, <c>for</c> — or "" for a labeled
    /// assignment/instantiation.
    /// </summary>
    private static bool IsLabeledStatement(TokenStream stream, out string keyword)
    {
        keyword = string.Empty;
        if (stream.Current?.Type != IDENTIFIERS) return false;

        stream.SetRollBack();
        stream.MoveNext(); // past the label
        bool isLabel = stream.Current?.Value == ":";
        if (isLabel)
        {
            stream.MoveNext(); // past ':'
            keyword = stream.Current?.Value.ToLowerInvariant() ?? string.Empty;
        }
        stream.RollBack();
        return isLabel;
    }

    /// <summary>
    /// After a label: <c>entity …</c>, <c>component …</c>, <c>configuration …</c> or
    /// <c>name generic|port map …</c> — a component instantiation.
    /// </summary>
    private static bool IsInstantiation(TokenStream stream) =>
        EndClause.Is(stream.Current, "entity") || EndClause.Is(stream.Current, "component")
        || EndClause.Is(stream.Current, "configuration")
        || (stream.Current?.Type == IDENTIFIERS && (EndClause.Is(stream.Peek(), "port") || EndClause.Is(stream.Peek(), "generic")));

    /// <summary>
    /// A concurrent signal assignment or procedure call of a generate body, with an
    /// optional label — read by the same <see cref="SimpleStatement"/> as the
    /// architecture body.
    /// </summary>
    private void ParseConcurrentStatement(TokenStream stream, AnalysisScope variables)
    {
        string? label = null;
        if (stream.Current is { Type: IDENTIFIERS } head && stream.Peek()?.Value == ":")
        {
            label = head.Value;
            stream.MoveNext();
            stream.MoveNext();
        }
        if (label is not null && IsInstantiation(stream))
        {
            // One copy per iteration (synthesis and the hierarchy count it; the simulator runs the
            // copies SourceElaborator flattens, G57).
            Instances.Add(InstantiationReader.Read(stream, _copy + label, _parameters));
            return;
        }
        if (ConcurrentStatements.IsProcedureCall(stream))
        {
            Tasks.Add(ConcurrentStatements.ProcedureCall(stream, variables, label));
            return;
        }
        var st = SimpleStatement.Read(stream, StatementRegion.Concurrent, variables.Diagnostics);
        Tasks.Add(ConcurrentStatements.AssignmentTask(st.Text, variables, st.First.SourceLine));
    }

    /// <summary>
    /// Synthesizes an if-generate statement.
    /// </summary>
    private void SyntetizeIfGenerate()
    {
        int line = _streamer!.Current?.SourceLine ?? 0;
        _streamer.MoveNext(); // consume 'if'

        // Parse condition until 'generate'
        var conditionBuilder = new StringBuilder();
        while (_streamer.Current != null && _streamer.Current.Value.ToLowerInvariant() != "generate")
        {
            conditionBuilder.Append(_streamer.Current.Value + " ");
            _streamer.MoveNext();
        }
        ConditionExpression = conditionBuilder.ToString().Trim();

        // Expect 'generate'
        if (_streamer.Current?.Value.ToLowerInvariant() == "generate")
        {
            _streamer.MoveNext();
        }

        // Evaluate condition at synthesis time
        bool conditionTrue = EvaluateCondition(line);

        if (conditionTrue)
        {
            Copies.Add($"{_outerCopy}{Label}__");
            // Parse body as we would for for-generate
            List<Token> bodyTokens = CollectBodyTokens();
            if (bodyTokens.Count > 0)
            {
                TokenStream bodyStream = new(bodyTokens);
                _parameters = _outer;
                _copy = _outerCopy;
                ParseGenerateBody(bodyStream, _variables.With(_variables));
            }
        }
        else
        {
            // Skip body
            CollectBodyTokens();
        }

        // Consume 'end generate [label] ;'
        ConsumeEndGenerate();
    }

    /// <summary>The if-generate condition, static (v3.2.4 I, G122: <c>if N &lt;= 4 generate</c> is a comparison).</summary>
    /// <exception cref="Parser.Models.ParserException">The condition is missing, does not compile or is not static.</exception>
    private bool EvaluateCondition(int line)
    {
        if (string.IsNullOrEmpty(ConditionExpression))
            throw new Parser.Models.ParserException($"generate \"{Label}\": its condition is missing", line, 0, Label);
        return Interpreter.Vhdl.Models.ElaborationValue.Bool(ConditionExpression, _variables, line, $"the condition of generate \"{Label}\"");
    }

    /// <summary>
    /// The declarative region of a generate or of a block inside it, up to its <c>begin</c> (v3.2.4 I
    /// and C2, G57): every declaration an architecture may have (objects, types, subtypes, subprograms,
    /// aliases, attributes, components), read by the one declaration reader and visible in this copy
    /// of the body only (each iteration has its own).
    /// </summary>
    private void DeclareRegion(TokenStream stream, AnalysisScope variables)
    {
        var parser = new Interpreter.Vhdl.Analysis.VariableSyntetizer(stream, variables, IsSignal: true);
        parser.Syntetize();
        foreach (var local in parser.Variables)
        {
            variables.RemoveWhere(v => v.Name.Equals(local.Name, StringComparison.OrdinalIgnoreCase));
            variables.Add(local);
            if (!local.IsConstant && local.AliasOf is null) Locals.Add(local);
        }
    }

    /// <summary>
    /// <c>label : block [(guard)] [is] declarations begin statements end block [label];</c> inside a
    /// generate (C2): its declarations are local to this copy, its statements part of the body. Its
    /// <paramref name="label"/> is the one <c>end block</c> may repeat (v3.3.2 Z: it was not passed, so
    /// <c>end block b;</c> was reported as the end label of an unlabeled block, which GHDL accepts).
    /// </summary>
    private void ParseBlock(TokenStream stream, AnalysisScope variables, string? label)
    {
        stream.MoveNext(); // block
        // A guard expression: the block's statements here are not guarded (no guarded assignment in a generate copy).
        for (int depth = 0; stream.Current?.Value == "(" || depth > 0; stream.MoveNext())
            depth += stream.Current?.Value switch { "(" => 1, ")" => -1, null => -depth, _ => 0 };
        if (EndClause.Is(stream.Current, "is")) stream.MoveNext();
        var scope = variables.With(variables);
        if (!EndClause.Is(stream.Current, "begin")) DeclareRegion(stream, scope);
        stream.MoveNext(); // begin
        while (stream.Current is not null && !(EndClause.Is(stream.Current, "end") && EndClause.Is(stream.Peek(), "block")))
        {
            int start = stream.Position;
            try { DispatchBodyStatement(stream, scope); }
            catch (Exception e) when (e is ParserException or TokenStream.StreamerException)
            {
                BrokenStatement.Skip(stream, start, e, variables.Diagnostics);
            }
        }
        EndClause.Consume(stream, variables.Diagnostics, "block", label);
    }

    /// <summary>
    /// Parses generate body.
    /// </summary>
    /// <param name="stream">The token stream to parse from.</param>
    /// <param name="variables">The variables in scope for this generate body.</param>
    private void ParseGenerateBody(TokenStream stream, AnalysisScope variables)
    {
        int iterations = 0;
        const int maxIterations = 10000;

        while (stream.Current != null && iterations < maxIterations)
        {
            iterations++;
            int start = stream.Position;
            try { DispatchBodyStatement(stream, variables); }
            catch (Exception e) when (e is ParserException or TokenStream.StreamerException)
            {
                // Rule 26 (I5): a statement with no possible meaning does nothing; the rest is read.
                BrokenStatement.Skip(stream, start, e, variables.Diagnostics);
            }
        }
    }

    /// <summary>
    /// Dispatches one statement of a generate body (shared by the for-generate
    /// unroller and the if-generate body parser). Routes nested processes, nested
    /// generates and if-statements — including the common LABELED forms
    /// (<c>label : process</c>, <c>label : if…generate</c>, <c>label : for…generate</c>)
    /// — to their proper handlers, so they are not mis-read as concurrent
    /// assignments. Everything else is parsed as a concurrent (possibly labeled)
    /// assignment, where the C11/C8/C4/C5 validation runs.
    /// </summary>
    private void DispatchBodyStatement(TokenStream stream, AnalysisScope variables)
    {
        if (stream.Current == null) return;
        // A nested generate or block reads its body by recursion: a nesting deeper than the stack stops here, with its line.
        Interpreter.Engine.Models.NestingTooDeepException.ThrowIfTooDeep(stream.Current.Line + 1);

        if (stream.Current.Type == KEYWORDS)
        {
            switch (stream.Current.Value.ToLowerInvariant())
            {
                case "process":
                {
                    Process process = new(variables, stream);
                    process.Syntetize();
                    Tasks.Add(process);
                    break;
                }
                case "if":
                    DispatchIfOrIfGenerate(stream, variables);
                    break;
                case "for":
                {
                    Nested(variables, stream, string.Empty);
                    break;
                }
                case "with":
                {
                    SelectedAssignment selAssign = new(variables, stream);
                    selAssign.Syntetize();
                    Tasks.Add(selAssign);
                    break;
                }
                case "assert" or "postponed":
                    if (ConcurrentStatements.SkipPostponedOfAssignment(stream)) { ParseConcurrentStatement(stream, variables); break; }
                    Tasks.Add(ConcurrentStatements.ProcessOrAssert(stream, variables, null));
                    break;
                case "begin":
                    stream.MoveNext(); // end of the generate's declarative part
                    break;
                case "signal" or "constant" or "variable" or "shared" or "file" or "type" or "subtype" or "attribute"
                    or "alias" or "component" or "function" or "procedure" or "pure" or "impure" or "use" or "disconnect":
                    DeclareRegion(stream, variables);
                    break;
                default:
                    throw new ParserException(
                        $"unexpected token '{stream.Current.Value}' in a concurrent statement list", stream.Current);
            }
        }
        else if (stream.Current.Type == IDENTIFIERS)
        {
            // A LABELED nested statement (`label : process | if…generate |
            // for…generate`) starts with an identifier; route it to the proper
            // handler so it is not mis-read as a concurrent assignment. VHDL requires
            // labels on generate statements, so nested generates always land here.
            // Note: `name : type [:= init]` declarations and `label : y <= …`
            // assignments are NOT special-cased — they fall through to
            // ParseConcurrentStatement, whose leading-':' guard handles them.
            if (IsLabeledStatement(stream, out string stmtKeyword)
                && (stmtKeyword is "process" or "if" or "for" or "with" or "assert" or "postponed" or "block"))
            {
                string stmtLabel = stream.Current!.Value;
                stream.MoveNext(); // consume label
                stream.MoveNext(); // consume ':'
                switch (stmtKeyword)
                {
                    case "process":
                    {
                        Process labeledProc = new(variables, stream) { Label = stmtLabel };
                        labeledProc.Syntetize();
                        Tasks.Add(labeledProc);
                        break;
                    }
                    case "for":
                    {
                        Nested(variables, stream, stmtLabel);
                        break;
                    }
                    case "if":
                        DispatchIfOrIfGenerate(stream, variables, stmtLabel);
                        break;
                    case "with":
                    {
                        SelectedAssignment labeledSel = new(variables, stream);
                        labeledSel.Syntetize();
                        Tasks.Add(labeledSel);
                        break;
                    }
                    case "assert" or "postponed":
                        if (ConcurrentStatements.SkipPostponedOfAssignment(stream)) { ParseConcurrentStatement(stream, variables); break; }
                        Tasks.Add(ConcurrentStatements.ProcessOrAssert(stream, variables, stmtLabel));
                        break;
                    case "block":
                        ParseBlock(stream, variables, stmtLabel);
                        break;
                }
            }
            else
            {
                ParseConcurrentStatement(stream, variables);
            }
        }
        else
        {
            ParseConcurrentStatement(stream, variables);
        }
    }

    /// <summary>
    /// Dispatches an <c>if</c> at the current position as either a nested
    /// if-generate or a regular if-statement.
    /// </summary>
    private void DispatchIfOrIfGenerate(TokenStream stream, AnalysisScope variables, string label = "")
    {
        if (LooksLikeIfGenerate(stream))
        {
            Nested(variables, stream, label);
        }
        else
        {
            IfStructure ifStruct = new(variables, stream);
            ifStruct.Syntetize();
            Tasks.Add(ifStruct);
            EndClause.Consume(stream, variables.Diagnostics, "if");
        }
    }

    /// <summary>A generate nested in this one's body: it sees the parameters in scope, and its instances are this one's.</summary>
    private void Nested(AnalysisScope variables, TokenStream stream, string label)
    {
        GenerateBlock nested = new(variables, stream, label) { _outer = _parameters, _outerCopy = _copy, Cancellation = Cancellation };
        nested.Syntetize();
        Tasks.Add(nested);
        Instances.AddRange(nested.Instances);
    }

    // The label prefix of the enclosing generates' copy.
    private string _outerCopy = string.Empty;

    /// <summary>
    /// Consumes 'end generate [label] ;'.
    /// </summary>
    private void ConsumeEndGenerate()
    {
        // Already past 'end', now consume 'generate'
        if (_streamer?.Current?.Value.ToLowerInvariant() == "generate")
        {
            _streamer.MoveNext();
        }
        // Optional label
        if (_streamer?.Current?.Type == IDENTIFIERS)
        {
            _streamer.MoveNext();
        }
        // Semicolon
        if (_streamer?.Current?.Value == ";")
        {
            _streamer.MoveNext();
        }
    }

}
