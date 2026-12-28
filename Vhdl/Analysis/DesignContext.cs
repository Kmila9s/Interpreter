using Interpreter.Engine;
using Interpreter.Vhdl.Semantics;
namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// What one load of a design knows (v3.2.7 C1): the registries that the scan and the parse fill and
/// that lowering, elaboration and the run read. Each load creates its own (the front-end's
/// <c>LoadDesign</c>/<c>AnalyzeEach</c>) and passes it explicitly to everything that reads it (v3.2.7 C3:
/// <see cref="AnalysisScope"/> in the analysis, <see cref="Ir.IrDesign.Runtime"/> afterwards, the run's
/// <see cref="Ir.Values.EvalContext"/>) — so two loads never share or clear each other's state.
/// </summary>
public sealed class DesignContext : Interpreter.Ir.IrRuntime
{
    /// <summary>A new, empty context; its parser's notices go to its own <see cref="Diagnostics"/>.</summary>
    public DesignContext()
    {
        Parser = new Parser.Services.ParserContext(Diagnostics.OnParserNotice);
        Entities = new(this);
    }

    /// <summary>Where the load reports its progress and is cancelled: its host's (a build's) or one nobody listens to.</summary>
    public ProgressReporter Progress { get; init; } = new();

    /// <summary>The caller's cut for this load (a host's wall clock): the elaboration and the scan stop on it, as the run does.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>
    /// Throws <see cref="OperationCanceledException"/> once the caller's cut (<see cref="Cancellation"/>) or the host's reporter
    /// (<see cref="Progress"/>, a build the user stopped) asks this load to stop. Called once per instance the elaboration inlines and per file
    /// the scan reads, so a design that grows past any size stops at its host's limit instead of loading for ever.
    /// </summary>
    public void ThrowIfCancellationRequested()
    {
        Cancellation.ThrowIfCancellationRequested();
        Progress.ThrowIfCancellationRequested();
    }

    /// <summary>What the analysis logged: skipped text, forms GHDL rejects, warnings (rule 25/26).</summary>
    public SkipDiagnosticLog Diagnostics { get; } = new();

    /// <summary>The parser's side of this load: where its notices go, its imported type names and its parse counters.</summary>
    public Parser.Services.ParserContext Parser { get; }

    /// <summary>The enumeration types of the architecture being parsed and their literals.</summary>
    public EnumTypeRegistry Enums { get; } = new();

    /// <summary>The reserved words the design uses as names (rule 26).</summary>
    public ReservedNames ReservedNames { get; } = new();

    /// <summary>The subprograms the libraries, the scan and the parse declared (signatures and bodies).</summary>
    public FunctionRegistry Functions { get; } = new();

    /// <summary>The packages the scan and the parse found: their constants, types, subprograms and context clauses.</summary>
    public PackageRegistry Packages { get; } = new();

    /// <summary>The instances the elaboration inlined, to place each flat object back in its scope (v3.3.2 B).</summary>
    public ElaborationScopes Scopes { get; } = new();

    /// <summary>The entities the scan found, by name.</summary>
    public EntityRegistry Entities { get; }

    /// <summary>
    /// The forms GHDL rejects that the declaration scan read in each file (a package's record field named
    /// <c>buffer</c>), by the file's text: the analysis of that text reports them with its own (rule 26), since
    /// the parse of the text does not read those declarations again. The load's own (v3.2.7 C7a), not the front-end's.
    /// </summary>
    public Dictionary<string, List<SkipDiagnostic>> ScanNotices { get; } = new(StringComparer.Ordinal);

    private int _literals;

    /// <summary>
    /// The name of the next literal the load compiles (<c>Literal-N</c>, counted per load so a design gets the same names
    /// whatever else is loading, v3.2.7 C7b). Readers only test the <c>Literal-</c> prefix.
    /// </summary>
    internal string NextLiteralName() => $"Literal-{Interlocked.Increment(ref _literals)}";

    /// <summary>The generic packages the sources declare (<c>package p is generic (…)</c>), by name.</summary>
    internal Dictionary<string, GenericPackages.Generic> GenericPackages { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The <c>std.textio</c> files the design declares open (<c>file f : text open read_mode is "data.txt"</c>), by their file object.</summary>
    internal System.Runtime.CompilerServices.ConditionalWeakTable<Parser.Models.Variable, Interpreter.Vhdl.Models.TextioFiles.DeclaredOpen> TextioDeclared { get; } = new();

    /// <summary>
    /// What evaluating during the load owns (v3.2.7 C3a): the messages of an initializer or a constant folded while the
    /// design is read, and the readers of the files the design declares open (an initializer may read one), shared by
    /// the load's evaluations as GHDL's elaboration does. A run has its own (<see cref="SimulationContext"/>).
    /// </summary>
    internal override SimulationContext Elaboration => LazyInitializer.EnsureInitialized(ref _elaboration);
    private SimulationContext? _elaboration;

    /// <summary>
    /// True when <paramref name="name"/> names a predefined/IEEE function, a registered subprogram, a package
    /// function/procedure/constant, or anything declared in the analysed source — the single "is it declared?" rule
    /// behind <c>no declaration for "x"</c> (expressions and procedure calls).
    /// </summary>
    public bool IsKnownName(string name) =>
        StandardFunctions.IsStandardFunction(Packages, name)
        || Functions.IsKnown(name)
        || Packages.ContainsFunction(name)
        || Packages.ContainsConstant(name)
        || Packages.IsDeclaredName(name);

    /// <summary>The folder the design's relative <c>std.textio</c> file names open from (its project, as GHDL's working directory); null: the current directory.</summary>
    public string? TextioDirectory { get; set; }

    /// <summary>
    /// Which files of a project the design library reads (v3.3.0 C, R1): set by the front-end that made the load (its
    /// language's extensions, never a file Kmila generated); null reads every file it is given.
    /// </summary>
    public Func<string, bool>? ReadsSource { get; set; }

    /// <summary>
    /// The text of the source file <paramref name="path"/>. While <see cref="ReadEachSourceOnce"/> is on, a file is read the first
    /// time and its text kept: the scan, the elaboration and the parse of one load ask for it many times (M20).
    /// </summary>
    /// <exception cref="IOException">The file cannot be read (nothing is kept: the next call tries again).</exception>
    public string SourceText(string path)
    {
        if (_sourceTexts?.TryGetValue(path, out var known) == true) return known;
        SourceReads++;
        string text = File.ReadAllText(path);
        _sourceTexts?.TryAdd(path, text);
        return text;
    }

    /// <summary>
    /// Until the result is disposed, <see cref="SourceText"/> reads each file once: the sources do not change under one load. Afterwards
    /// the texts are let go, and a later read of the same load (a parse of an edited file) sees the file as it is then.
    /// </summary>
    public IDisposable ReadEachSourceOnce() => new SourceTexts(this);

    /// <summary>How many times this load read a source file from disk.</summary>
    internal int SourceReads { get; private set; }

    private Dictionary<string, string>? _sourceTexts;

    private sealed class SourceTexts : IDisposable
    {
        private readonly DesignContext _load;

        public SourceTexts(DesignContext load)
        {
            _load = load;
            load._sourceTexts = new(StringComparer.Ordinal);
        }

        public void Dispose() => _load._sourceTexts = null;
    }

    /// <summary>The load's last analysis of its sources, by their names, sizes and write times (<see cref="DesignLibrary.Scan"/>).</summary>
    internal (string Key, DesignLibrary Library)? LastScan { get; set; }

    /// <inheritdoc />
    public override long CompileCount => Parser.Profile.CompileCount;

    /// <inheritdoc />
    internal override Interpreter.Ir.IrDesign? UnitInterface(string unit) =>
        Entities.GetEntity(unit) is { } entity
            ? Interpreter.Vhdl.Lowering.VhdlDesignAdapter.Interface(this, entity.Name, entity.Ports, entity.Generics)
            : null;

    /// <summary>VHDL identifiers ignore case (LRM 15.4).</summary>
    public override Interpreter.Ir.IrNames Names => Interpreter.Ir.IrNames.CaseInsensitive;

    /// <summary>VHDL's operator rules: numeric_std's result widths and VHDL's integer arithmetic (v3.3.3 N4).</summary>
    public override Interpreter.Ir.Expressions.IIrOperatorRules Operators => Interpreter.Vhdl.Semantics.VhdlOperatorRules.Instance;

    /// <inheritdoc />
    internal override Interpreter.Ir.Values.EvalContext StartRun(Interpreter.Ir.IrDesign design, Interpreter.Engine.RunSeed seed,
        SimulationContext simulation, bool strict) => Interpreter.Vhdl.Lowering.InitialValueSeeder.Start(design, seed, simulation, strict);

    /// <inheritdoc />
    internal override void DeclareDrivers(object owner, IReadOnlyList<Interpreter.Ir.Statements.IrStatement> body,
        Interpreter.Ir.Values.EvalContext ctx, Interpreter.Engine.SignalScheduler scheduler) =>
        Interpreter.Vhdl.Lowering.ProcessDrivers.Declare(owner, body, ctx, scheduler);
}
