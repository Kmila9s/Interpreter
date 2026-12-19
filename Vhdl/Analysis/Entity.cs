using Parser.Models;
using Parser.Repositories;
using Interpreter.Engine;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Represents a VHDL entity.
/// </summary>
public class Entity {
    /// <summary>
    /// Gets the name of the entity.
    /// </summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the ports of the entity.
    /// </summary>
    public HashSet<Variable> Ports { get; private set; } = new();

    /// <summary>
    /// Gets the generics of the entity.
    /// </summary>
    public HashSet<Variable> Generics { get; private set; } = new();

    /// <summary>The objects of the entity's declarative part (C16), visible to its architectures.</summary>
    public HashSet<Variable> Declarations { get; } = new();

    /// <summary>
    /// The entity's statement part (C16: passive concurrent assertions, processes and procedure
    /// calls after <c>begin</c>), run with every architecture of the entity.
    /// </summary>
    public List<object> Statements { get; } = new();

    /// <summary>
    /// Gets the architecture of the entity.
    /// </summary>
    public Architecture Architecture { get; private set; } = default!;

    private readonly Tokenizer _tokenizer;
    private TokenStream _streamer = default!;

    /// <summary>An entity read in the load <paramref name="design"/>: its registries, its log, its progress.</summary>
    public Entity(DesignContext design)
    {
        Design = design;
        _tokenizer = new(design.Parser);
    }

    /// <summary>The load this entity is read in.</summary>
    public DesignContext Design { get; }

    /// <summary>
    /// The declarations its text sees by its context clause (v3.2.7 C8: <c>use</c> clauses, LRM 12.4); null when the
    /// reader did not know it (every package is seen, as before C8).
    /// </summary>
    public Visibility? Visibility { get; init; }



    /// <summary>
    /// Sets the architecture of the entity (resources are estimated from its synthesis: <c>Synthesis.ResourceEstimator</c>).
    /// </summary>
    /// <param name="architecture">The architecture to set.</param>
    public void SetArchitecture(Architecture architecture)
    {
        Architecture = architecture;
        if (architecture.Name.Length > 0) _architectures[architecture.Name] = architecture;
        foreach (var statement in Statements)
            if (!architecture.Tasks.Contains(statement)) architecture.Tasks.Insert(0, statement);
    }

    // Every architecture of the entity by name; Architecture is the last analysed (the default binding, LRM 7.3.3).
    private readonly Dictionary<string, Architecture> _architectures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Entity> _bound = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The names of the entity's architectures, in no particular order.</summary>
    public IReadOnlyCollection<string> ArchitectureNames => _architectures.Keys;

    /// <summary>
    /// The entity bound to its architecture <paramref name="name"/> (<c>entity work.e(name)</c>, LRM 7.3.3): itself when
    /// that is its default architecture, otherwise the same entity (one view per name, sharing its interface) with that
    /// body; null when the entity has no architecture of that name.
    /// </summary>
    public Entity? WithArchitecture(string name)
    {
        if (!_architectures.TryGetValue(name, out var architecture)) return null;
        if (ReferenceEquals(architecture, Architecture)) return this;
        lock (_bound)
        {
            if (!_bound.TryGetValue(name, out var view))
            {
                view = (Entity)MemberwiseClone();
                view.Architecture = architecture;
                _bound[name] = view;
            }
            return view;
        }
    }

    /// <summary>
    /// Synthesizes the entity from raw data.
    /// </summary>
    /// <param name="RawEntity">The raw data of the entity.</param>
    public void Syntetize(string[] RawEntity) => Syntetize(RawEntity, CancellationToken.None);

    /// <summary>
    /// Synthesizes the entity using lines that carry their original 1-based
    /// source-file line numbers. Diagnostics produced by the parser will
    /// reference those numbers instead of the chronological tokenize-call
    /// counter, which is what the user wanted to see.
    /// </summary>
    /// <param name="RawEntityWithLines">Pairs of (sourceLine, lineText).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public void Syntetize(IReadOnlyList<(int sourceLine, string text)> RawEntityWithLines,
                          CancellationToken cancellationToken = default)
    {
        var progress = Design.Progress;
        progress.ReportPhase(0f, "Tokenizing entity", ProcessingPhase.Tokenizing);
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var (line, text) in RawEntityWithLines)
            _tokenizer.TokenizeLineAt(text, line);
        _tokenizer.Evaluate();
        _streamer = new(_tokenizer.GetDictionaryType());

        cancellationToken.ThrowIfCancellationRequested();
        progress.ReportPhase(0.3f, "Parsing entity declaration", ProcessingPhase.ParsingEntity);
        _streamer.Expect(KEYWORDS);
        Name = _streamer.Current?.Value ?? string.Empty;
        progress.ReportPhase(0.5f, "Found entity", ProcessingPhase.ParsingEntity, Name);
        _streamer.Expect(IDENTIFIERS);
        _streamer.Expect(KEYWORDS);
        SyntetizeBehaviour(cancellationToken);
        progress.ReportPhase(1f, "Entity parsed", ProcessingPhase.ParsingEntity, Name);
    }

    /// <summary>
    /// Synthesizes the entity from raw data.
    /// </summary>
    /// <param name="RawEntity">The raw data of the entity.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public void Syntetize(string[] RawEntity, CancellationToken cancellationToken)
    {
        var progress = Design.Progress;
        progress.ReportPhase(0f, "Tokenizing entity", ProcessingPhase.Tokenizing);

        // Check for cancellation before starting
        cancellationToken.ThrowIfCancellationRequested();

        RawEntity.ToList().ForEach(_tokenizer.TokenizeLine);
        _tokenizer.Evaluate();
        _streamer = new(_tokenizer.GetDictionaryType());

        // Check for cancellation after tokenization
        cancellationToken.ThrowIfCancellationRequested();

        progress.ReportPhase(0.3f, "Parsing entity declaration", ProcessingPhase.ParsingEntity);
        _streamer.Expect(KEYWORDS);
        Name = _streamer.Current?.Value ?? string.Empty;

        progress.ReportPhase(0.5f, "Found entity", ProcessingPhase.ParsingEntity, Name);
        _streamer.Expect(IDENTIFIERS);
        _streamer.Expect(KEYWORDS);

        SyntetizeBehaviour(cancellationToken);
        progress.ReportPhase(1f, "Entity parsed", ProcessingPhase.ParsingEntity, Name);
    }


    /// <summary>
    /// Synthesizes the behavior of the entity.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public void SyntetizeBehaviour(CancellationToken cancellationToken)
    {
        var progress = Design.Progress;

        while (_streamer.Current?.Value.ToLowerInvariant() != "end")
        {
            // Check for cancellation at each iteration
            cancellationToken.ThrowIfCancellationRequested();

            var type = _streamer.Current?.Value.ToLowerInvariant();
            if (type == "begin")
            {
                _streamer.MoveNext();
                ReadStatements(cancellationToken);
                continue;
            }
            if (type is not ("generic" or "port"))
            {
                // C16: the entity's declarative part (constant, type, subtype, attribute, use, alias…).
                var declarations = new VariableSyntetizer(_streamer, new AnalysisScope(Design, [.. Generics, .. Ports, .. Declarations], visibility: Visibility));
                declarations.Syntetize(cancellationToken);
                Declarations.UnionWith(declarations.Variables);
                continue;
            }
            _streamer.Expect(KEYWORDS);
            _streamer.Expect(PARENTHESIS);
            VariableSyntetizer syntetizer;
            switch (type)
            {
                case "generic":
                    progress.ReportPhase(0.2f, "Parsing generics", ProcessingPhase.ParsingGenerics);
                    syntetizer = new(_streamer, new AnalysisScope(Design, Ports, visibility: Visibility), false, true);
                    syntetizer.Syntetize(cancellationToken);
                    Generics = syntetizer.Variables;
                    progress.ReportPhase(1f, $"Parsed {Generics.Count} generic(s)", ProcessingPhase.ParsingGenerics);
                    break;
                case "port":
                    progress.ReportPhase(0.2f, "Parsing ports", ProcessingPhase.ParsingPorts);
                    syntetizer = new(_streamer, new AnalysisScope(Design, Generics, visibility: Visibility), true, false);
                    syntetizer.Syntetize(cancellationToken);
                    Ports = syntetizer.Variables;
                    progress.ReportPhase(1f, $"Parsed {Ports.Count} port(s)", ProcessingPhase.ParsingPorts);
                    break;
                default:
                    // C16 → I7: other parts of an entity (constant, attribute, use, statements).
                    throw new ParserException(
                        $"Kmila cannot read '{type}' in an entity declaration yet (only generic and port clauses)",
                        _streamer.Previous ?? _streamer.Current);
            }
            CloseClause(type ?? "port");
        }
    }

    /// <summary>
    /// The <c>);</c> that closes a <c>generic</c>/<c>port</c> clause. GHDL rejects the clause
    /// without its <c>)</c> or <c>;</c>; when the entity part goes on (<c>port</c>, <c>end</c>,
    /// <c>begin</c>) Kmila closes the clause there with a notice (rule 26).
    /// </summary>
    private void CloseClause(string clause)
    {
        if (_streamer.Current?.Value == ")") _streamer.MoveNext();
        else if (_streamer.Current is { Type: KEYWORDS } following && _streamer.Previous is { } last)
        {
            Design.Diagnostics.AddConformance("GHDL-MISSING-PARENTHESIS", following,
                "';' or ')' expected after interface", $"closes the {clause} clause after '{last.Value}'");
            return;
        }
        else _streamer.Expect(PARENTHESIS);
        if (_streamer.Current?.Value == ";") { _streamer.MoveNext(); return; }
        if (_streamer.Current is { Type: KEYWORDS } && _streamer.Previous is { } close)
            Design.Diagnostics.AddConformance("GHDL-MISSING-SEMICOLON", close,
                $"missing \";\" at end of {clause} clause", $"ends the {clause} clause at its ')'");
        else _streamer.Expect(OPERATORS); // ;

    }

    /// <summary>
    /// The entity's statement part (C16), up to its <c>end</c>: passive concurrent assertions,
    /// processes and procedure calls, read with the entity's ports, generics and declarations.
    /// </summary>
    private void ReadStatements(CancellationToken cancellationToken)
    {
        var scope = new AnalysisScope(Design, [.. Generics, .. Ports, .. Declarations], visibility: Visibility);
        while (_streamer.Current is { } current && !Interpreter.Vhdl.Readers.EndClause.Is(current, "end"))
        {
            string? label = null;
            if (current.Type == IDENTIFIERS && _streamer.Peek()?.Value == ":")
            {
                label = current.Value;
                _streamer.MoveNext();
                _streamer.MoveNext();
            }
            Statements.Add(_streamer.Current is { } word && (Interpreter.Vhdl.Readers.EndClause.Is(word, "assert") || Interpreter.Vhdl.Readers.EndClause.Is(word, "process") || Interpreter.Vhdl.Readers.EndClause.Is(word, "postponed"))
                ? Interpreter.Vhdl.Readers.ConcurrentStatements.ProcessOrAssert(_streamer, scope, label, null, cancellationToken)
                : Interpreter.Vhdl.Readers.ConcurrentStatements.ProcedureCall(_streamer, scope, label));
        }
    }

    /// <summary>
    /// Returns a string that represents the current object.
    /// </summary>
    /// <returns>A string that represents the current object.</returns>
    public override string ToString()
    {
        string info = $"Entity Name: {Name}\n";
        foreach (var variable in Ports)
        {
            info += $"Port: {variable.Name}\nPort Type: {variable.PortType}\nValue: {variable.Value}\nType: {variable.Type}\n";
        }
        foreach (var variable in Generics)
        {
            info += $"Generic: {variable.Name}\nGeneric Type: {variable.PortType}\nValue: {variable.Value}\nType: {variable.Type}\n";
        }
        return info;
    }
}