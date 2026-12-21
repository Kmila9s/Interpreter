
namespace Interpreter.Engine;

/// <summary>
/// What one run of a design owns (v3.2.7 C2): <c>now</c> and the signal attributes, the messages the design prints,
/// and what the front-end keeps per run (<see cref="FrontEnd{T}"/>: VHDL's <c>std.textio</c> files and lines). Each run
/// (<see cref="SimulationRunner"/>, the visual run) creates its own, so two runs never share or reset each other's.
/// </summary>
/// <remarks>
/// Passed explicitly (v3.2.7 C3a): a run's <see cref="Ir.Values.EvalContext"/> carries it; an elaboration uses its
/// load's (<see cref="Ir.IrRuntime.Elaboration"/>). Nothing reads it from the thread or the flow.
/// </remarks>
public sealed class SimulationContext
{
    /// <summary><c>now</c>, the events of the current delta and the history `'stable`/`'last_value` read.</summary>
    internal SignalAttributeHandler Signals { get; } = new();

    /// <summary>The run's <c>now</c>, in fs (where a run-time error happened, for its message).</summary>
    public long NowFs => Signals.NowFs;

    /// <summary>A run's own state.</summary>
    public SimulationContext() => Reports = new ReportBus(Signals);

    /// <summary>Where what the design prints goes (<c>report</c>, failed assertions, <c>writeline</c> to the console).</summary>
    public ReportBus Reports { get; }

    // What the front-end keeps per run (v3.3.1 G1b): one object per type, made the first time it is asked for.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, object> _frontEnd = new();

    /// <summary>
    /// The front-end's own state of this run of type <typeparamref name="T"/> (a language's files, its line buffers):
    /// one per run, made on first use, so two runs never share it.
    /// </summary>
    internal T FrontEnd<T>() where T : class, new() => (T)_frontEnd.GetOrAdd(typeof(T), static _ => new T());
}
