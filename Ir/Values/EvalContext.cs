namespace Interpreter.Ir.Values;

/// <summary>
/// What an evaluation reads besides its operands (v3.2.5 D4, plan v325CD): the run's store and
/// scheduler, and its rules — a strict run (the bench, the GHDL oracles) stops where GHDL stops,
/// a permissive one (the App, <c>kmila sim</c>) executes with the natural meaning and says so
/// (rule 26). One per run, made by the engine. While the engine runs a synchronous segment of a
/// time step it is the <see cref="Ambient"/> context (adapter A1 until the evaluator takes it
/// explicitly); outside any run there is none, and evaluation is permissive.
/// </summary>
internal sealed class EvalContext(SignalStore store, Services.SignalScheduler? scheduler, bool strict)
{
    [ThreadStatic] private static EvalContext? t_ambient;

    /// <summary>The context of the run executing on this thread, or null outside a run.</summary>
    public static EvalContext? Ambient => t_ambient;

    /// <summary>True while a strict run executes (and in the code it calls).</summary>
    public static bool StrictRun => t_ambient?.Strict ?? false;

    /// <summary>The run's values.</summary>
    public SignalStore Store { get; } = store;

    /// <summary>The run's drivers and pending transactions (null while a store is only being seeded).</summary>
    public Services.SignalScheduler? Scheduler { get; } = scheduler;

    /// <summary>True for a strict run.</summary>
    public bool Strict { get; } = strict;

    /// <summary>Makes this the ambient context until the returned scope is disposed (on the same thread; nesting restores the previous one).</summary>
    public Scope Enter()
    {
        var previous = t_ambient;
        t_ambient = this;
        return new Scope(previous);
    }

    /// <summary>Restores the previous ambient context.</summary>
    public readonly struct Scope(EvalContext? previous) : IDisposable
    {
        /// <inheritdoc />
        public void Dispose() => t_ambient = previous;
    }
}
