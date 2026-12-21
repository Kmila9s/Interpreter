using Interpreter.Engine;


namespace Interpreter.Ir.Values;

/// <summary>
/// The state of one run's evaluation (v3.2.7 C3a), always passed as a parameter: the run's values
/// (<see cref="Store"/>) and its rules — a strict run (the bench, the GHDL oracles) stops where GHDL stops,
/// a permissive one (the App, <c>kmila sim</c>) executes with the natural meaning and says so (rule 26) —,
/// the load it reads its registries from (<see cref="Runtime"/>) and what the run owns
/// (<see cref="Simulation"/>: <c>now</c>, attributes, messages, textio); the evaluator's value stacks,
/// the chain of subprogram calls running now and their depth. One per run, made by the engine
/// (<see cref="DeltaCycleEngine.Initialize"/>); elaboration and constant folding evaluate in one of
/// their own (<see cref="Elaboration"/>), without a store. Nothing here is ambient: two runs on two
/// threads never see each other's state.
/// </summary>
public sealed class EvalContext
{
    /// <summary>A run's context.</summary>
    internal EvalContext(IrRuntime runtime, SimulationContext simulation, SignalStore? store, bool strict)
    {
        Runtime = runtime;
        Simulation = simulation;
        Store = store;
        Strict = strict;
    }

    /// <summary>
    /// The context of an evaluation outside any run — elaboration, constant folding, a value read
    /// to describe a design —: the runtime of <paramref name="runtime"/>, no store (every object
    /// reads its declared value), permissive, and the load's own simulation state
    /// (<see cref="IrRuntime.Elaboration"/>: <c>now</c> = 0, its messages, the declared readers).
    /// </summary>
    public static EvalContext Elaboration(IrRuntime runtime) => new(runtime, runtime.Elaboration, null, strict: false);

    /// <summary>The front-end's runtime of the load the design comes from (its registries are the front-end's).</summary>
    public IrRuntime Runtime { get; }

    /// <summary>What the run owns: <c>now</c> and the signal attributes, its messages, its textio files (an elaboration: its load's).</summary>
    public SimulationContext Simulation { get; }

    /// <summary>The run's values; null outside a run (elaboration).</summary>
    internal SignalStore? Store { get; }

    /// <summary>True for a strict run.</summary>
    public bool Strict { get; }

    /// <summary>The innermost subprogram call running now (its outer ones are chained from it by the front-end); null outside any.</summary>
    internal Interpreter.Engine.Execution.IIrFrame? Frame { get; set; }

    /// <summary>Subprogram calls nested now: procedures (frames) and functions (nested executors) alike.</summary>
    internal int Depth { get; set; }

    /// <summary>
    /// What GHDL says about the last operation that had to extend an operand (vectors of different
    /// widths, rule 26), set by the operator and taken by the expression that applied it.
    /// </summary>
    internal string? Padding { get; set; }

    /// <summary>The last padding note, cleared by reading it; null when no operation extended an operand.</summary>
    internal string? TakePadding()
    {
        var padded = Padding;
        Padding = null;
        return padded;
    }

    private HashSet<object>? _noticed;

    /// <summary>
    /// True the first time <paramref name="site"/> (an expression that pads an operand, a target that aligns a value)
    /// gives its notice in this run: each says so once per run.
    /// </summary>
    internal bool FirstNotice(object site) => (_noticed ??= new(ReferenceEqualityComparer.Instance)).Add(site);
}
