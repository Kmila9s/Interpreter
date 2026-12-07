using Interpreter.Services;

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

    /// <summary>The body's name (the VHDL architecture); null for a design described by its interface only.</summary>
    public string? BodyName { get; init; }

    /// <summary>False for a design described by its interface only (an entity without an architecture): no processes, signals or instances.</summary>
    public bool HasBody { get; init; } = true;

    /// <summary>The components and entities the body instantiates, in source order (v3.2.4 D).</summary>
    public IReadOnlyList<IrInstance> Instances { get; init; } = [];

    /// <summary>The concurrent units, in declaration order, generates unrolled.</summary>
    public IReadOnlyList<IrProcess> Processes { get; init; } = [];

    /// <summary>Where the lines of an elaborated design come from (G82); null for a design as written.</summary>
    public ElaborationLineMap? LineMap { get; init; }

    /// <summary>The parsed object behind each of its signals, numbered: each run's <see cref="SignalStore"/> holds their values by that number.</summary>
    internal DesignCells Cells { get; init; } = null!;

    /// <summary>
    /// The <c>for</c> parameters of the processes (v3.2.7 C3b): objects of the run like the process variables (each run
    /// holds their values), not described as the process's objects.
    /// </summary>
    internal IReadOnlyList<IrSignal> LoopParameters { get; init; } = [];

    /// <summary>Where the design's objects resolve when its statements are described (v3.2.4 D).</summary>
    internal IrScope Scope { get; init; } = new();

    /// <summary>
    /// The load this design comes from (v3.2.7 C1): its registries. A run, synthesis or the flow of this
    /// design enters it (<see cref="DesignContext.Enter"/>); set when the design is lowered, inside its load.
    /// </summary>
    public DesignContext Context { get; init; } = DesignContext.Current;

    /// <summary>The ports and the body objects: what a run registers, settles and traces.</summary>
    public IEnumerable<IrSignal> Objects => Ports.Concat(Signals);
}
