using Parser.Models;
using Parser.Repositories;
using Interpreter.Vhdl.Readers;
using Interpreter.Engine;
using static Parser.Models.Constants.TYPE;
namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Represents a VHDL process.
/// </summary>
public partial class Process : ISControl
{
    /// <summary>
    /// Gets the sensitive list of the process.
    /// </summary>
    public HashSet<Variable> SensitiveList { get; private set; } = new();

    /// <summary>The parts of signals its sensitivity list names (<c>process (v(1), r.lo)</c>, C6): it then waits for them at its end.</summary>
    public List<Interpreter.Vhdl.Readers.SensitivityPart> SensitiveParts { get; } = [];

    /// <summary>
    /// Gets the signals and ports of the process.
    /// </summary>
    public AnalysisScope SignalsPorts { get; }

    /// <summary>
    /// Gets the tasks of the process.
    /// </summary>
    public List<object> Tasks { get; private set; } = new();
    private HashSet<Variable> _variables = new();

    /// <summary>
    /// Pass 19 (2026-07-30) — process-local variable declarations (from
    /// the <c>process</c>'s <c>begin</c>-preceding decl part). The runtime
    /// consumes these via <c>allVariables = SignalsPorts ∪ _variables</c>;
    /// the synth path also needs to see them so signal-typed array
    /// locals (<c>variable mem : mem_t</c>) can be lowered into RAM
    /// cells the same way architecture-level signals are.
    /// </summary>
    public HashSet<Variable> Variables => _variables;
    private readonly TokenStream _streamer;

    /// <summary>
    /// The process label (<c>lbl : process</c>), or null. A closing
    /// <c>end process lbl;</c> must repeat it.
    /// </summary>
    public string? Label { get; init; }

    /// <summary>The statements in the IR, lowered once when the process is read (v3.2.4 E).</summary>
    internal IReadOnlyList<Interpreter.Ir.Statements.IrStatement> Statements { get; private set; } = [];

    /// <summary>The first wait the body reaches, directly or through calls (LRM rules, v3.2.4 E); null when it never waits.</summary>
    internal Interpreter.Vhdl.Lowering.WaitSite? FirstWait { get; private set; }

    /// <summary>
    /// R3: a written process with neither a sensitivity list nor a wait never suspends (GHDL warns
    /// at analysis: «infinite loop for this process without a wait statement»; the run fails).
    /// </summary>
    public bool NeverSuspends => !IsEquivalent && !_hasSensitivityList && FirstWait is null;

    /// <summary>1-based source line of the <c>process</c> keyword (0 for an equivalent process).</summary>
    public int SourceLine { get; private set; }

    /// <summary>Written with a sensitivity list (<c>process (…)</c>, also <c>process (all)</c>).</summary>
    private bool _hasSensitivityList;

    /// <summary>True when the process was written with a sensitivity list (<c>process (a, b)</c>, <c>process (all)</c>).</summary>
    internal bool HasSensitivityList => _hasSensitivityList;

    /// <summary>True for the equivalent process of a concurrent statement (assertion, procedure call).</summary>
    public bool IsEquivalent { get; private set; }

    /// <summary>True for VHDL-2008 <c>process (all)</c>: sensitive to every signal its statement part reads (<see cref="SensitiveList"/> is filled from it).</summary>
    internal bool SensitiveToAll { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="Process"/> class.
    /// </summary>
    /// <param name="SignalsPorts">The signals and ports of the process.</param>
    /// <param name="Streamer">The token stream.</param>
    /// <param name="Types">User types visible to the process declarative part (the architecture's).</param>
    public Process(AnalysisScope SignalsPorts, TokenStream Streamer, TypeRegistry? Types = null)
    {
        _streamer = Streamer;
        this.SignalsPorts = SignalsPorts;
        _types = Types;
    }

    /// <summary>User types visible to the declarative part (record/array/enum variables).</summary>
    private readonly TypeRegistry? _types;

    /// <summary>
    /// The equivalent process of a concurrent statement (LRM §11.4/§11.5: concurrent
    /// assertion and procedure call): runs <paramref name="statement"/> at
    /// initialisation and on every event of the signals the statement reads.
    /// </summary>
    /// <param name="scope">Objects visible to the statement.</param>
    /// <param name="statement">The sequential form of the concurrent statement.</param>
    /// <param name="reads">What the statement reads (compiled condition, actuals): every signal they read is in the sensitivity list.</param>
    /// <param name="label">The statement label, or null.</param>
    public static Process Implicit(AnalysisScope scope, object statement, IEnumerable<object> reads, string? label)
    {
        var process = new Process(scope, null!) { Label = label };
        process.Tasks.Add(statement);
        process.SensitiveList.UnionWith(Interpreter.Vhdl.Lowering.VhdlReads.Signals(reads, scope));
        process.IsEquivalent = true;
        process.Describe();
        process.SourceLine = process.Statements.FirstOrDefault()?.SourceLine ?? 0;
        return process;
    }

    /// <summary>
    /// Synthesizes the process.
    /// </summary>
    public void Syntetize() => Syntetize(CancellationToken.None);

    /// <summary>
    /// Synthesizes the process.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public void Syntetize(CancellationToken cancellationToken)
    {
        var progress = SignalsPorts.Design.Progress;
        progress.ReportPhase(0.1f, "Parsing process", ProcessingPhase.ParsingProcess);

        // Check for cancellation before starting
        cancellationToken.ThrowIfCancellationRequested();

        VariableSyntetizer syntetizer = new(_streamer, SignalsPorts, TypeRegistry: _types);
        SourceLine = _streamer.Current?.SourceLine ?? 0;
        SyntentizeSensitiveList();

        progress.ReportPhase(0.3f, $"Sensitivity list: {SensitiveList.Count} signal(s)", ProcessingPhase.ParsingProcess);

        // Check for cancellation after sensitivity list
        cancellationToken.ThrowIfCancellationRequested();

        if (_streamer.Current?.Value != "begin")
        {
            progress.ReportPhase(0.4f, "Parsing process variables", ProcessingPhase.ParsingProcess);
            syntetizer.Syntetize(cancellationToken);
            _variables = syntetizer.Variables;
            progress.ReportPhase(0.6f, $"Parsed {_variables.Count} variable(s)", ProcessingPhase.ParsingProcess);
        }
        syntetizer.ConsumeBegin("process");

        progress.ReportPhase(0.7f, "Synthesizing process behavior", ProcessingPhase.ParsingProcess);
        SyntetizeBehaviour(cancellationToken);
        Describe();
        // process (all): the signals its statements read (LRM 11.3; GHDL: not those read only inside
        // the subprograms it calls), from the compiled statements (v3.2.5 D6).
        if (SensitiveToAll)
            SensitiveList.UnionWith(Interpreter.Vhdl.Lowering.VhdlReads.Signals(Ir.IrWalk.Descendants(Statements).SelectMany(s => s.ReadItems), SignalsPorts));
        // R1 (LRM 11.3, G118): a process with a sensitivity list cannot wait, nor call a procedure that does.
        // Rule 26: it runs — suspending at its wait, and at its end waiting for its list — and says so.
        if (_hasSensitivityList && FirstWait is { } site)
            SignalsPorts.Diagnostics.AddConformance("GHDL-WAIT-SENSITIVITY", "wait",
                Interpreter.Vhdl.Lowering.VhdlWaitRules.SensitizedProcessWaits(site).Reason,
                "suspends the process at that wait and, at the end of the process, waits for its sensitivity list", site.At.SourceLine);
        progress.ReportPhase(1f, $"Process complete ({Tasks.Count} tasks)", ProcessingPhase.ParsingProcess);
    }

    /// <summary>Lowers the body to the IR once and finds its first wait (<see cref="Statements"/>, <see cref="FirstWait"/>).</summary>
    private void Describe()
    {
        Statements = Interpreter.Vhdl.Lowering.VhdlStatementLowering.Lower(Tasks);
        FirstWait = Interpreter.Vhdl.Lowering.VhdlWaitRules.FirstWait(Statements);
    }

    /// <summary>Reads the optional sensitivity list after <c>process</c> (<c>(a, b)</c> or <c>(all)</c>).</summary>
    private void SyntentizeSensitiveList()
    {
        _streamer.Expect(KEYWORDS);
        if (_streamer.Current?.Value == "(")
        {
            _streamer.Expect(PARENTHESIS);
            _hasSensitivityList = true;
            if (string.Equals(_streamer.Current?.Value, "all", StringComparison.OrdinalIgnoreCase))
            {
                SensitiveToAll = true;   // VHDL-2008: filled from the statement part
                _streamer.MoveNext();
            }
            while (_streamer.Current?.Value != ")")
            {
                if (_streamer.Current is { Type: KEYWORDS } word && word.Value.ToLowerInvariant() is "is" or "begin" or "variable"
                    or "constant" or "signal" or "type" or "subtype" or "file" or "alias")
                {
                    // `process (a begin`: GHDL rejects the list without its ')'; it ends here (rule 26).
                    SignalsPorts.Diagnostics.AddConformance("GHDL-MISSING-PARENTHESIS", word,
                        $"')' is expected instead of '{word.Value}'", "ends the sensitivity list there");
                    goto listEnded;
                }
                var nameToken = _streamer.Current;
                string varName = Interpreter.Vhdl.Readers.SensitivityPart.BaseName(nameToken?.Value ?? string.Empty);
                if (nameToken?.Type != QUALIFIED_IDENTIFIERS) _streamer.Expect(IDENTIFIERS);
                else _streamer.MoveNext();
                // `v(1)`, `r.lo`: a part of the signal (C6).
                var name = new List<Token> { nameToken! };
                for (int depth = 0; _streamer.Current is { } t && (depth > 0 || t.Value is "(" or "." || name[^1].Value is "."); _streamer.MoveNext())
                {
                    if (t.Value == "(") depth++;
                    else if (t.Value == ")") depth--;
                    name.Add(t);
                }
                var variable = SignalsPorts.FirstOrDefault(p => p.Name.Equals(varName, StringComparison.OrdinalIgnoreCase));
                if (variable is null)
                    // Rule 26 (I5): a name declared nowhere is left out of the list; the process runs.
                    SignalsPorts.Diagnostics.AddConformance("BROKEN-NAME", _streamer.Previous!, $"no declaration for \"{varName}\"",
                        "leaves it out of the sensitivity list", broken: true);
                else if (name.Count > 1 || nameToken!.Type == QUALIFIED_IDENTIFIERS)
                    SensitiveParts.Add(Interpreter.Vhdl.Readers.SensitivityPart.Compile(variable, name, SignalsPorts));
                else
                {
                    SensitiveList.Add(Interpreter.Vhdl.Models.ObjectAliases.Target(variable, SignalsPorts));   // an alias: its target (G138)
                }
                if (_streamer.Current?.Value == ",")
                    _streamer.MoveNext();
                else if (_streamer.Current is { Type: IDENTIFIERS } missingComma)
                    // `process (a b)`: GHDL wants ')' there; Kmila reads the names as a list (rule 26).
                    SignalsPorts.Diagnostics.AddConformance("GHDL-MISSING-COMMA", missingComma,
                        $"')' is expected instead of \"{missingComma.Value}\"", $"reads '{missingComma.Value}' as one more name of the list");
            }
            _streamer.Expect(PARENTHESIS);
        }
        listEnded:
        // The optional `is` of `process [(…)] is` (VHDL-93).
        if (string.Equals(_streamer.Current?.Value, "is", StringComparison.OrdinalIgnoreCase))
            _streamer.MoveNext();
    }


    /// <summary>
    /// Synthesizes the statement part of the process and its closing
    /// <c>end [postponed] process [label];</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public void SyntetizeBehaviour(CancellationToken cancellationToken)
    {
        // Signals/ports plus the process-local variables, which hide a signal of the same name.
        var allVariables = SignalsPorts.Nested(_variables);
        new SequentialStatementReader(_streamer, allVariables, SequentialBody.Process, cancellationToken)
            .ReadUntil(Tasks, "end");
        // A variable declared among the statements (rule 26) is a process variable too.
        foreach (var declared in allVariables)
            if (!SignalsPorts.Contains(declared)) _variables.Add(declared);
        EndClause.Consume(_streamer, SignalsPorts.Diagnostics, "process", Label, allowPostponed: true);
    }
}