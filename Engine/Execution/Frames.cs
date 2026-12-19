using Interpreter.Ir.Statements;
using Interpreter.Vhdl.Models;

namespace Interpreter.Engine.Execution;

/// <summary>
/// One level of the executor's stack: the statements being run and where (<see cref="Pc"/>).
/// It lives across a <c>wait</c>, so a process resumes exactly where it suspended.
/// </summary>
internal abstract class Frame
{
    /// <summary>The statements this frame runs.</summary>
    public required IReadOnlyList<IrStatement> Body { get; init; }

    /// <summary>The next statement to run.</summary>
    public int Pc;

    /// <summary>At the end of <see cref="Body"/>: true when the frame starts over (a loop's next iteration), false when it is done.</summary>
    public virtual bool Again(Ir.Values.EvalContext ctx) => false;
}

/// <summary>A process body or the chosen branch of an <c>if</c>/<c>case</c>.</summary>
internal sealed class BlockFrame : Frame;

/// <summary>A running loop: its iteration state.</summary>
internal sealed class LoopFrame : Frame
{
    /// <summary>Iterations a <c>while</c> or plain loop may run without the process suspending.</summary>
    internal const int MaxSpins = 1_000_000;

    public required IrLoop Loop { get; init; }

    /// <summary>A <c>for</c> loop's current value and last value.</summary>
    public long Current, Last;

    /// <summary>A <c>for</c> loop's direction, fixed on entry (a range each call gives has its object's).</summary>
    public bool Ascending = true;

    /// <summary>Iterations since the process last suspended (a runaway loop guard).</summary>
    public int Spins;

    /// <inheritdoc/>
    public override bool Again(Ir.Values.EvalContext ctx)
    {
        Pc = 0;
        return Loop.Continue(ctx, this);
    }
}

/// <summary>A procedure or function call: the activation it runs in.</summary>
internal sealed class CallFrame : Frame
{
    public required Activation Activation { get; init; }

    /// <summary>The call's source line (copy-out errors report it).</summary>
    public required int Line { get; init; }
}
