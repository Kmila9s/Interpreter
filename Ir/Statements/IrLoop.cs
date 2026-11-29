using Interpreter.Models;
using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>The kind of an <see cref="IrLoop"/>.</summary>
public enum IrLoopKind
{
    /// <summary><c>for i in a to b loop</c>: the range is read once, on entry.</summary>
    For,
    /// <summary><c>while c loop</c>: the condition is read before each iteration.</summary>
    While,
    /// <summary><c>loop … end loop</c>: until an <c>exit</c>.</summary>
    Plain,
}

/// <summary>A loop; its iteration state lives in the executor's frame, so it survives a <c>wait</c>.</summary>
public sealed class IrLoop : IrStatement
{
    /// <summary>For, while or plain.</summary>
    public required IrLoopKind Kind { get; init; }

    /// <summary>The loop's label, or null.</summary>
    public string? Label { get; init; }

    /// <summary>The loop's statements.</summary>
    public required IReadOnlyList<IrStatement> Body { get; init; }

    /// <summary>A <c>for</c> loop's range and parameter.</summary>
    internal ForLoopStructure? Range { get; init; }

    /// <summary>A <c>while</c> loop's condition (null: never true, as before v3.2.3).</summary>
    public IrExpr? Condition { get; init; }

    internal override Flow Execute(Executor x)
    {
        var frame = new LoopFrame { Body = Body, Loop = this };
        if (Kind == IrLoopKind.For)
        {
            var (first, last) = Range!.Bounds(); // evaluated once, on entry (G113)
            (frame.Current, frame.Last) = (first, last);
            if (!InRange(frame)) return Flow.Next;
            SetParameter(frame);
        }
        else if (Kind == IrLoopKind.While && !Holds()) return Flow.Next;
        x.Push(frame);
        return Flow.Next;
    }

    /// <summary>At the end of an iteration: true when the next one runs.</summary>
    internal bool Continue(LoopFrame frame)
    {
        if (Kind == IrLoopKind.For)
        {
            frame.Current += Range!.IsAscending ? 1 : -1;
            if (!InRange(frame)) return false;
            SetParameter(frame);
            return true;
        }
        if (++frame.Spins > LoopFrame.MaxSpins)
            throw new SimulationRuntimeException($"loop ran {LoopFrame.MaxSpins} iterations without suspending (runaway loop)", SourceLine);
        return Kind == IrLoopKind.Plain || Holds();
    }

    private bool Holds() => Condition is { } c && Truth.Of(c.Evaluate());

    private bool InRange(LoopFrame f) => Range!.IsAscending ? f.Current <= f.Last : f.Current >= f.Last;

    // The loop parameter is the parsed loop's object (a subprogram's slot), read by the body's expressions.
    private void SetParameter(LoopFrame f)
    {
        if (Range!.LoopVar is { } parameter) parameter.Value = f.Current.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
