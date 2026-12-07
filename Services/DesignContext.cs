namespace Interpreter.Services;

/// <summary>
/// What one load of a design knows (v3.2.7 C1): the registries that the scan and the parse fill and
/// that lowering, elaboration and the run read. Each load creates its own (the front-end's
/// <c>LoadDesign</c>/<c>AnalyzeEach</c>), its design carries it, and whatever runs on that design later
/// (a simulation, synthesis, the flow) enters it — so two loads never share or clear each other's state.
/// </summary>
/// <remarks>
/// Declared intermediate step of v3.2.7 (plan, «C1, diseño»): the registries are read through
/// <see cref="Current"/>, a scope per async flow (never a shared static). Code that runs outside any
/// scope — a unit test that builds objects by hand, the legacy runner — gets a new context of its own
/// flow. C3 removes the scope from evaluation (compiled objects keep their context).
/// </remarks>
public sealed class DesignContext
{
    private static readonly AsyncLocal<DesignContext?> s_current = new();

    /// <summary>A new, empty context; its parser's notices go to its own <see cref="Diagnostics"/>.</summary>
    public DesignContext() => Parser = new Parser.Services.ParserContext(Diagnostics.OnParserNotice);

    /// <summary>Where the load reports its progress and is cancelled: its host's (a build's) or one nobody listens to.</summary>
    public ProgressReporter Progress { get; init; } = new();

    /// <summary>What the analysis logged: skipped text, forms GHDL rejects, warnings (rule 25/26).</summary>
    internal SkipDiagnosticLog Diagnostics { get; } = new();

    /// <summary>The parser's side of this load: where its notices go.</summary>
    internal Parser.Services.ParserContext Parser { get; }

    /// <summary>The enumeration types of the architecture being parsed and their literals.</summary>
    internal EnumTypeRegistry Enums { get; } = new();

    /// <summary>The reserved words the design uses as names (rule 26).</summary>
    internal ReservedNames ReservedNames { get; } = new();

    /// <summary>The subprograms the libraries, the scan and the parse declared (signatures and bodies).</summary>
    internal FunctionRegistry Functions { get; } = new();

    /// <summary>The packages the scan and the parse found: their constants, types, subprograms and context clauses.</summary>
    internal PackageRegistry Packages { get; } = new();

    /// <summary>The entities the scan found, by name.</summary>
    internal EntityRegistry Entities { get; } = new();

    /// <summary>The generic packages the sources declare (<c>package p is generic (…)</c>), by name.</summary>
    internal Dictionary<string, GenericPackages.Generic> GenericPackages { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The <c>std.textio</c> files the design declares open (<c>file f : text open read_mode is "data.txt"</c>), by their file object.</summary>
    internal System.Runtime.CompilerServices.ConditionalWeakTable<Parser.Models.Variable, Models.TextioFiles.DeclaredOpen> TextioDeclared { get; } = new();

    /// <summary>
    /// What evaluating during the load owns (v3.2.7 C3a): the messages of an initializer or a constant folded while the
    /// design is read, and the readers of the files the design declares open (an initializer may read one), shared by
    /// the load's evaluations as GHDL's elaboration does. A run has its own (<see cref="SimulationContext"/>).
    /// </summary>
    internal SimulationContext Elaboration => LazyInitializer.EnsureInitialized(ref _elaboration);
    private SimulationContext? _elaboration;

    /// <summary>The folder the design's relative <c>std.textio</c> file names open from (its project, as GHDL's working directory); null: the current directory.</summary>
    public string? TextioDirectory { get; set; }

    /// <summary>The load's last analysis of its sources, by their names, sizes and write times (<see cref="DesignLibrary.Scan"/>).</summary>
    internal (string Key, DesignLibrary Library)? LastScan { get; set; }

    /// <summary>
    /// The context of the load or run this code belongs to; outside every scope, a new one owned by the
    /// calling flow (created at the first read and kept by it, so that flow's later reads see the same).
    /// </summary>
    public static DesignContext Current
    {
        get
        {
            var context = s_current.Value;
            if (context is null)
            {
                s_current.Value = context = new DesignContext();
                context.Parser.Enter(); // the flow's parser reports to it too (kept by the flow, like the context)
            }
            return context;
        }
    }

    /// <summary>Makes this context <see cref="Current"/> until the returned scope is disposed (the previous one comes back).</summary>
    public Scope Enter()
    {
        var previous = s_current.Value;
        s_current.Value = this;
        return new Scope(previous, Parser.Enter());
    }

    /// <summary>Restores the context (and the parser's) that was current before <see cref="Enter"/>.</summary>
    public readonly struct Scope(DesignContext? previous, Parser.Services.ParserContext.Scope parser) : IDisposable
    {
        /// <inheritdoc/>
        public void Dispose()
        {
            parser.Dispose();
            s_current.Value = previous;
        }
    }
}
