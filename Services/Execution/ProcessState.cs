using Interpreter.Ir;
using Interpreter.Repositories;
using Parser.Models;

namespace Interpreter.Services.Execution;

/// <summary>
/// The engine's run-time state of one concurrent unit (<see cref="IrProcess"/>), kept apart
/// from the design so the IR and the parsed objects stay unchanged by a run (v3.2.3): its
/// frame stack and executor, what it waits for, and whether an event woke it. It is also
/// the owner of the drivers its assignments create.
/// </summary>
internal sealed class ProcessState
{
    public ProcessState(IrProcess unit, SignalScheduler scheduler, Action<int> conditionTaken)
    {
        Unit = unit;
        Executor = new Executor(Frames, scheduler, conditionTaken);
    }

    /// <summary>The unit it runs.</summary>
    public IrProcess Unit { get; }

    /// <summary>Its frames: where it is, kept while it waits.</summary>
    public Stack<Frame> Frames { get; } = new();

    /// <summary>Runs its frames.</summary>
    public Executor Executor { get; }

    /// <summary>True for a process that suspends on its own <c>wait</c> statements.</summary>
    public bool WaitDriven => Unit.SensitivityKind == IrSensitivityKind.Wait;

    /// <summary>True for a unit that runs on every delta (it reads <c>'stable</c>, <c>now</c>…).</summary>
    public bool EveryDelta => Unit.SensitivityKind == IrSensitivityKind.EveryDelta;

    /// <summary>A sensitivity-driven unit: an event on its sensitivity happened since it last ran.</summary>
    public bool Triggered { get; set; }

    /// <summary>The <c>wait on/until</c> it is blocked on (cancelled when its timeout fires first).</summary>
    public WaitForStatement? ConditionWait { get; set; }

    /// <summary>The signals <see cref="ConditionWait"/> is registered under (a signal formal is its actual signal).</summary>
    public List<Variable> ConditionKeys { get; set; } = [];

    /// <summary>The instant (fs) of the pending timeout of <c>wait … for</c>.</summary>
    public ulong? TimeoutFs { get; set; }

    /// <summary>
    /// It suspended at least once since its body last started: reaching the end of the body
    /// then starts it again (a process is an endless loop), else it ends (no zero-time spin).
    /// </summary>
    public bool YieldedSinceStart { get; set; }

    /// <summary>It will not run again (a bare <c>wait;</c>, or its body ended without waiting).</summary>
    public bool IsTerminated { get; set; }
}
