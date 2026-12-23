using Interpreter.Engine;
using Interpreter.Ir.Statements;
using Interpreter.Ir.Values;

namespace Interpreter.Ir;

/// <summary>
/// What a front-end gives the engine for the designs of one load (v3.3.1 G3): how a run starts (its store, its files,
/// its initial values), which drivers a process declares, its elaboration state and how much it has compiled. One per
/// load; every <see cref="IrDesign"/> of the load holds it (<see cref="IrDesign.Runtime"/>).
/// </summary>
public abstract class IrRuntime
{
    /// <summary>How many texts the load has compiled so far (declarations, statements, expressions).</summary>
    public abstract long CompileCount { get; }

    /// <summary>How the language of the load compares its identifiers (G45, v3.3.2).</summary>
    public abstract IrNames Names { get; }

    /// <summary>The load's own simulation state, for evaluations outside a run (<c>now</c> = 0, its messages, its readers).</summary>
    internal abstract SimulationContext Elaboration { get; }

    /// <summary>
    /// Starts a run of <paramref name="design"/> that owns <paramref name="simulation"/>: a new store, the run's
    /// evaluation context over it (<paramref name="strict"/>: rule 26), the files the design opens, then
    /// <paramref name="seed"/>'s policy and initial values (from before time 0, so no event).
    /// </summary>
    internal abstract EvalContext StartRun(IrDesign design, RunSeed seed, SimulationContext simulation, bool strict);

    /// <summary>
    /// Declares on <paramref name="scheduler"/> the drivers <paramref name="body"/> (a process's statements, with the
    /// procedures it calls) has from elaboration (G150), owned by <paramref name="owner"/>.
    /// </summary>
    internal abstract void DeclareDrivers(object owner, IReadOnlyList<IrStatement> body, EvalContext ctx, SignalScheduler scheduler);

    /// <summary>
    /// The interface (ports and generics, no body) of the unit named <paramref name="unit"/> among the sources the load
    /// scanned, or null when it knows none by that name (v3.3.2 G3: what an instance outside a design hierarchy elaborates).
    /// </summary>
    internal abstract IrDesign? UnitInterface(string unit);
}
