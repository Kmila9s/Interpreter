using Parser.Models;
using Parser.Repositories;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Semantics;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Vhdl.Readers;

/// <summary>Kind of body a <see cref="SequentialStatementReader"/> reads.</summary>
public enum SequentialBody
{
    /// <summary>Process statement part (no <c>return</c>).</summary>
    Process,
    /// <summary>Function or procedure body.</summary>
    Subprogram,
}

/// <summary>
/// The single reader of sequential statements (VHDL LRM §10), shared by process
/// bodies, subprogram bodies and the bodies nested in <c>if</c>, <c>case</c> and loops.
/// It owns the dispatch (if/case/for/while/loop/wait/exit/next/return/null/report/
/// assert/selected assignment/procedure call/assignment), statement labels and the
/// closing <c>end … [label];</c> of nested statements. A statement that is not valid
/// VHDL is a <see cref="ParserException"/> at the offending token; nothing is skipped.
/// </summary>
public sealed class SequentialStatementReader
{
    /// <summary>Enclosing loop labels, innermost first (null entries are unlabeled loops).</summary>
    private readonly IReadOnlyList<string?> _loops;
    private readonly SequentialBody _body;
    private readonly CancellationToken _cancellation;

    /// <summary>Token stream being read.</summary>
    public TokenStream Stream { get; }

    /// <summary>Objects visible to the statements (signals, ports, locals, loop parameters).</summary>
    public AnalysisScope Scope { get; }

    /// <summary>Creates a reader for a process or subprogram body.</summary>
    public SequentialStatementReader(TokenStream stream, AnalysisScope scope,
        SequentialBody body = SequentialBody.Process, CancellationToken cancellation = default)
        : this(stream, scope, body, cancellation, Array.Empty<string?>()) { }

    private SequentialStatementReader(TokenStream stream, AnalysisScope scope, SequentialBody body,
        CancellationToken cancellation, IReadOnlyList<string?> loops)
    {
        Stream = stream;
        Scope = scope;
        _body = body;
        _cancellation = cancellation;
        _loops = loops;
    }

    /// <summary>
    /// The type a function's return value has (its declared return type and width), so an
    /// untyped aggregate in <c>return (others => '0')</c> takes it (v3.2.5 C6); null in a
    /// process or a procedure.
    /// </summary>
    public Variable? ReturnShape { get; init; }

    /// <summary>The same reader over another scope (a loop body sees its loop parameter).</summary>
    public SequentialStatementReader WithScope(AnalysisScope scope) =>
        new(Stream, scope, _body, _cancellation, _loops) { ReturnShape = ReturnShape };

    /// <summary>The same reader inside a loop with the given label (null when unlabeled).</summary>
    public SequentialStatementReader InLoop(string? label) =>
        new(Stream, Scope, _body, _cancellation, [label, .. _loops]) { ReturnShape = ReturnShape };

    /// <summary>
    /// Reads statements into <paramref name="sink"/> until a statement starts with one
    /// of <paramref name="stopWords"/> (left unconsumed).
    /// </summary>
    /// <exception cref="ParserException">A statement is malformed or the input ends first.</exception>
    public void ReadUntil(List<object> sink, params string[] stopWords) => Read(sink, false, stopWords);

    /// <summary>
    /// Reads a subprogram body (captured text) into <paramref name="sink"/>: up to its
    /// closing <c>end</c> or the end of the captured text.
    /// </summary>
    public void ReadToEnd(List<object> sink) => Read(sink, true, ["end"]);

    private void Read(List<object> sink, bool endOfInputStops, string[] stopWords)
    {
        while (true)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (Stream.Current is null && endOfInputStops) return;
            var cur = Stream.Current
                ?? throw new ParserException($"Unexpected end of input — '{stopWords[^1]}' expected", Stream.Previous);
            if (cur.Type == KEYWORDS && IsStopWord(cur.Value, stopWords)) return;
            if (cur.Type == IDENTIFIERS && cur.Value.Equals("elseif", StringComparison.OrdinalIgnoreCase) && IsStopWord("elsif", stopWords))
            {
                // `elseif`: GHDL reads it as a name; Kmila reads it as `elsif` (rule 26).
                Scope.Diagnostics.AddConformance("GHDL-ELSEIF", cur,
                    "\"<=\" or \":=\" expected instead of an identifier", "reads 'elseif' as 'elsif'");
                cur.Value = "elsif";
                cur.Type = KEYWORDS;
                return;
            }
            if (ParseTrace.Enabled)
                ParseTrace.Log($"Sequential tok='{cur.Value}' @{cur.Line + 1}");
            int start = Stream.Position;
            try { sink.Add(ReadStatement()); }
            catch (Exception e) when (_body == SequentialBody.Process && e is ParserException or TokenStream.StreamerException)
            {
                // Rule 26 (I5): a statement of a process with no possible meaning does nothing and
                // the rest runs; a subprogram body is reported whole instead (BrokenCall).
                sink.Add(new NullStatement { SourceLine = BrokenStatement.Skip(Stream, start, e, Scope.Diagnostics) });
            }
        }
    }

    private static bool IsStopWord(string value, string[] stopWords)
    {
        foreach (var w in stopWords)
            if (value.Equals(w, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Reads one sequential statement (with its optional label).</summary>
    private object ReadStatement()
    {
        string? label = null;
        if (Stream.Current is { Type: IDENTIFIERS } head && Stream.Peek()?.Value == ":")
        {
            label = head.Value;
            Stream.MoveNext();
            Stream.MoveNext();
        }
        var cur = Stream.Current
            ?? throw new ParserException("Unexpected end of input after a statement label", Stream.Previous);
        // A compound statement reads its body by recursion: a nesting deeper than the stack stops here, with its line.
        Interpreter.Engine.Models.NestingTooDeepException.ThrowIfTooDeep(cur.Line + 1);
        if (cur.Type != KEYWORDS) return ReadSimple(cur);

        switch (cur.Value.ToLowerInvariant())
        {
            case "if":
                var ifs = new IfStructure(this);
                ifs.Syntetize();
                EndClause.Consume(Stream, Scope.Diagnostics, "if", label);
                return ifs;
            case "case":
                var cs = new CaseStructure(this);
                cs.Syntetize();
                EndClause.Consume(Stream, Scope.Diagnostics, "case", label);
                return cs;
            case "for":
                var fl = new ForLoopStructure(this) { LoopLabel = label, SourceLine = cur.SourceLine };
                fl.Syntetize();
                EndClause.Consume(Stream, Scope.Diagnostics, "loop", label);
                return fl;
            case "while":
                var wl = new WhileLoopStructure(this) { LoopLabel = label, SourceLine = cur.SourceLine };
                wl.Syntetize();
                EndClause.Consume(Stream, Scope.Diagnostics, "loop", label);
                return wl;
            case "loop":
                var sl = new SimpleLoopStructure(this) { LoopLabel = label, SourceLine = cur.SourceLine };
                sl.Syntetize();
                EndClause.Consume(Stream, Scope.Diagnostics, "loop", label);
                return sl;
            case "exit":
                var exit = new ExitStatement(Scope, Stream) { SourceLine = cur.SourceLine };
                exit.Syntetize();
                CheckLoopTarget(cur, exit);
                return exit;
            case "next":
                var next = new NextStatement(Scope, Stream) { SourceLine = cur.SourceLine };
                next.Syntetize();
                CheckLoopTarget(cur, next);
                return next;
            case "variable" or "constant":
                return DeclareAmongStatements(cur);
            case "null":
                var nul = new NullStatement(Stream) { SourceLine = cur.SourceLine };
                nul.Syntetize();
                return nul;
            case "return":
                if (_body != SequentialBody.Subprogram)
                    // GHDL rejects it; the process activation ends there and it waits again (rule 26).
                    Scope.Diagnostics.AddConformance("GHDL-RETURN-IN-PROCESS", cur,
                        "return statement not allowed in a process", "ends this activation of the process there");
                var ret = new ReturnStatement(Scope, Stream, ReturnShape) { SourceLine = cur.SourceLine };
                ret.Syntetize();
                return ret;
            case "wait":
                var wait = new WaitForStatement(Stream, Scope);
                wait.Syntetize();
                return wait;
            case "report":
                var rpt = new ReportStatement(Scope, Stream);
                rpt.Syntetize();
                return rpt;
            case "assert":
                var ast = new AssertStatement(Scope, Stream);
                ast.Syntetize();
                return ast;
            case "with":
                // VHDL-2008 selected signal assignment inside a process.
                var sel = new SelectedAssignment(Scope, Stream);
                sel.Syntetize();
                return sel;
            default:
                return ReadSimple(cur); // reports the misplaced reserved word
        }
    }

    /// <summary>
    /// <c>variable v : t := e;</c> after the <c>begin</c> of a process or subprogram: GHDL rejects a
    /// declaration among statements; Kmila declares it for the whole body, as if it were written
    /// before <c>begin</c> (rule 26). Leaves a statement that does nothing in its place.
    /// </summary>
    private NullStatement DeclareAmongStatements(Token word)
    {
        int from = Stream.Position;
        Stream.SkipPastSemicolon();
        var declaration = new VariableSyntetizer(new TokenStream([.. Stream.Slice(from, Stream.Position)]), Scope);
        declaration.Syntetize(_cancellation);
        foreach (var declared in declaration.Variables) { Scope.Remove(declared); Scope.Add(declared); }
        Scope.Diagnostics.AddConformance("GHDL-LATE-DECLARATION", word,
            "declaration not allowed within statements",
            $"declares {string.Join(", ", declaration.Variables.Select(v => $"\"{v.Name}\""))} for the whole body, as if before 'begin'");
        return new NullStatement { SourceLine = word.SourceLine };
    }

    /// <summary>Reads an assignment or a procedure call.</summary>
    private object ReadSimple(Token first)
    {
        if (ProcedureCallStatement.IsProcedureCall(Stream, Scope))
        {
            var call = new ProcedureCallStatement(Scope, Stream);
            call.Syntetize();
            return call;
        }

        int line = first.SourceLine;
        var st = SimpleStatement.Read(Stream, StatementRegion.Sequential, Scope.Diagnostics, Scope);
        if (st.IsCall) return StandardProcedures.Resolve(st, Scope);

        if (st.Operator is "<=" or ":=" && st.HasTopLevelWhen)
        {
            // VHDL-2008 conditional signal or variable assignment inside a process.
            return ConditionalAssignment.TryParse(st.Text, Scope, line)
                ?? throw new ParserException("malformed conditional assignment", first);
        }
        return new Operation(st.Text, Scope, sourceLine: line, validate: true);
    }

    /// <summary>
    /// <c>exit</c>/<c>next</c> must sit inside a loop (GHDL: <c>exit/next must be inside a
    /// loop</c>). A label that names no enclosing loop is rejected by GHDL; Kmila targets the
    /// innermost loop with a notice (rule 26).
    /// </summary>
    private void CheckLoopTarget(Token keyword, LoopControlStatement statement)
    {
        if (_loops.Count == 0)
            throw new ParserException($"{keyword.Value.ToLowerInvariant()} must be inside a loop", keyword);
        if (statement.Label is { } label && !_loops.Any(l => label.Equals(l, StringComparison.OrdinalIgnoreCase)))
        {
            Scope.Diagnostics.AddConformance("GHDL-LOOP-LABEL", label, $"no declaration for \"{label}\"",
                $"applies '{keyword.Value.ToLowerInvariant()}' to the innermost loop", keyword.SourceLine);
            statement.TargetInnermostLoop();
        }
    }
}
