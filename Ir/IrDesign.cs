


namespace Interpreter.Ir;

/// <summary>A port, or a part of one (<c>v(3)</c>, <c>p.lo</c>), that a run drives from outside.</summary>
/// <param name="Port">The port.</param>
/// <param name="Part">The selected part, or null for the whole port.</param>
public sealed record IrPortRef(IrSignal Port, IrPath? Part);

/// <summary>
/// A design ready to simulate, in the language-neutral form every front-end produces: its
/// objects (<see cref="IrSignal"/>) and its concurrent units (<see cref="IrProcess"/>). The
/// engine, the stimulus builder and the test harness read this instead of a language's
/// parse tree, so a new HDL only has to lower its parse tree to it (Fase 2, v3.2.1).
/// </summary>
public sealed class IrDesign
{
    /// <summary>The design unit's name (VHDL entity, Verilog module).</summary>
    public required string Name { get; init; }

    /// <summary>The ports, in declaration order.</summary>
    public required IReadOnlyList<IrSignal> Ports { get; init; }

    /// <summary>The generics/parameters.</summary>
    public IReadOnlyList<IrSignal> Generics { get; init; } = [];

    /// <summary>The objects declared in the body: signals and constants.</summary>
    public IReadOnlyList<IrSignal> Signals { get; init; } = [];

    /// <summary>
    /// The id of the HDL the design is written in (<c>vhdl</c>, the front-end's language id): the
    /// front-end that reads values for it (stimuli, initial values; v3.2.5 D3).
    /// </summary>
    public required string Language { get; init; }
    /// <summary>The language's logic system: how drivers resolve and what an edge is (v3.3.1 C; VHDL's is IEEE 1164).</summary>
    public required IrLogicSystem Logic { get; init; }

    /// <summary>How the design's language compares its identifiers (G45): its runtime's rule.</summary>
    public IrNames Names => Runtime.Names;

    /// <summary>The body's name (the VHDL architecture); null for a design described by its interface only.</summary>
    public string? BodyName { get; init; }

    /// <summary>False for a design described by its interface only (an entity without an architecture): no processes, signals or instances.</summary>
    public bool HasBody { get; init; } = true;

    /// <summary>The components and entities the body instantiates, in source order (v3.2.4 D).</summary>
    public IReadOnlyList<IrInstance> Instances { get; init; } = [];

    /// <summary>
    /// The scopes of the flattened design (v3.3.2 B): every inlined instance, generate copy and block, in order, also an
    /// empty one. Only the top node when nothing was inlined. Each object's own place is its <see cref="IrSignal.Place"/>.
    /// </summary>
    public IrScopeNode ScopeTree { get; init; } = new(null, []);

    /// <summary>The concurrent units, in declaration order, generates unrolled.</summary>
    public IReadOnlyList<IrProcess> Processes { get; init; } = [];

    /// <summary>Where the lines of an elaborated design come from (G82); null for a design as written.</summary>
    public IIrLineMap? LineMap { get; init; }

    /// <summary>The parsed object behind each of its signals, numbered: each run's <see cref="SignalStore"/> holds their values by that number.</summary>
    internal IrCells Cells { get; init; } = null!;

    /// <summary>
    /// The <c>for</c> parameters of the processes (v3.2.7 C3b): objects of the run like the process variables (each run
    /// holds their values), not described as the process's objects.
    /// </summary>
    internal IReadOnlyList<IrSignal> LoopParameters { get; init; } = [];

    /// <summary>Where the design's objects resolve when its statements are described (v3.2.4 D).</summary>
    internal IrScope Scope { get; init; } = null!;

    private readonly IrRuntime? _runtime;

    /// <summary>
    /// The front-end's runtime for the load this design comes from (v3.2.7 C1; neutral since v3.3.1 G3): how a run of it
    /// starts, which drivers its processes declare, its elaboration state. Set when the design is lowered.
    /// </summary>
    /// <exception cref="InvalidOperationException">The design was built without its load (a lowering that did not set it).</exception>
    public IrRuntime Runtime
    {
        get => _runtime ?? throw new InvalidOperationException(
            $"the IR design \"{Name}\" was built without the load it comes from: its lowering must set {nameof(Runtime)}");
        init => _runtime = value;
    }

    /// <summary>
    /// How many texts the load this design comes from has compiled so far (declarations, statements, expressions):
    /// a run that compiles nothing keeps it unchanged (the compile-once guard, v3.2.2).
    /// </summary>
    public long CompileCount => Runtime.CompileCount;

    /// <summary>The ports and the body objects: what a run registers, settles and traces.</summary>
    public IEnumerable<IrSignal> Objects => Ports.Concat(Signals);
}
