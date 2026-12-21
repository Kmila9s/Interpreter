using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;
using Interpreter.Engine.Models;

namespace Interpreter.Ir.Statements;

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

/// <summary>
/// A <c>for</c> loop's range and parameter (v3.3.1 F): the front-end evaluates the bounds on entry, writes the parameter at
/// each iteration and describes them; the loop itself (iteration, direction, exit) is the IR's.
/// </summary>
internal interface IIrForRange
{
    /// <summary>The first and last values, evaluated now (once, on entry: G113).</summary>
    (int Start, int End) Bounds(Values.EvalContext ctx);
    /// <summary>True when the loop counts up, as the range reads now.</summary>
    bool AscendingNow(Values.EvalContext ctx);
    /// <summary>Gives the parameter the iteration's <paramref name="value"/>.</summary>
    void SetParameter(Values.EvalContext ctx, long value);
    /// <summary>Declares the parameter in <paramref name="scope"/> (the scope the loop's statements are bound to).</summary>
    void Declare(IrScope scope);
    /// <summary>The parameter as an object of <paramref name="scope"/>.</summary>
    IrSignal? Parameter(IrScope scope);
    /// <summary>The first bound, described.</summary>
    IrNode First(IrScope scope);
    /// <summary>The last bound, described.</summary>
    IrNode Last(IrScope scope);
    /// <summary>True when the range as written counts up (<c>to</c>).</summary>
    bool Ascending { get; }
    /// <summary>The range when both bounds are fixed when parsed; null when a bound reads an object.</summary>
    IrRange? StaticRange { get; }
    /// <summary>The loop's head as written (<c>for i in 0 to 7</c>).</summary>
    string Text { get; }
    /// <summary>The compiled bounds (the expressions the loop owns).</summary>
    IEnumerable<IrExpr> Expressions { get; }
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

    /// <summary>A <c>for</c> loop's range and parameter, as the front-end runs and describes them (v3.3.1 F).</summary>
    internal IIrForRange? Range { get; init; }

    /// <summary>A <c>while</c> loop's condition (null: never true, as before v3.2.3).</summary>
    public IrExpr? Condition { get; init; }

    /// <summary>A <c>for</c> loop's parameter (null for while/plain loops).</summary>
    public IrSignal? Parameter => Range?.Parameter(BoundScope);

    /// <summary>A <c>for</c> loop's first bound (null for while/plain loops).</summary>
    public IrNode? First => Range?.First(BoundScope);

    /// <summary>A <c>for</c> loop's last bound (null for while/plain loops).</summary>
    public IrNode? Last => Range?.Last(BoundScope);

    /// <summary>True when a <c>for</c> loop counts up (<c>to</c>).</summary>
    public bool Ascending => Range?.Ascending ?? true;

    /// <summary>
    /// A <c>for</c> loop's range when both bounds were fixed when parsed (as <see cref="IrRange"/>:
    /// first, last, downto); null when a bound reads an object (evaluated on entry) or for while/plain loops.
    /// </summary>
    public IrRange? StaticRange => Range?.StaticRange;

    /// <inheritdoc />
    public override string Text => Kind switch
    {
        IrLoopKind.For => Range!.Text,
        IrLoopKind.While => $"while {Condition?.Text}",
        _ => "loop",
    };

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IReadOnlyList<IrStatement>> Blocks => [Body];

    internal override IEnumerable<IrExpr> OwnExpressions =>
        new[] { Condition }.OfType<IrExpr>().Concat(Range?.Expressions ?? []);

    internal override IEnumerable<IrNode> Nodes() =>
        Kind == IrLoopKind.For ? [First!, Last!] : Condition is { } c ? [c.RootIn(BoundScope)] : [];

    internal override Flow Execute(Executor x)
    {
        var frame = new LoopFrame { Body = Body, Loop = this };
        if (Kind == IrLoopKind.For)
        {
            var (first, last) = Range!.Bounds(x.Context); // evaluated once, on entry (G113)
            (frame.Current, frame.Last, frame.Ascending) = (first, last, Range.AscendingNow(x.Context));
            if (!InRange(frame)) return Flow.Next;
            SetParameter(x.Context, frame);
        }
        else if (Kind == IrLoopKind.While && !Holds(x.Context)) return Flow.Next;
        x.Push(frame);
        return Flow.Next;
    }

    /// <summary>At the end of an iteration: true when the next one runs.</summary>
    internal bool Continue(Values.EvalContext ctx, LoopFrame frame)
    {
        if (Kind == IrLoopKind.For)
        {
            frame.Current += frame.Ascending ? 1 : -1;
            if (!InRange(frame)) return false;
            SetParameter(ctx, frame);
            return true;
        }
        if (++frame.Spins > LoopFrame.MaxSpins)
            throw new SimulationRuntimeException($"loop ran {LoopFrame.MaxSpins} iterations without suspending (runaway loop)", SourceLine);
        return Kind == IrLoopKind.Plain || Holds(ctx);
    }

    private bool Holds(Values.EvalContext ctx) => Condition is { } c && c.Holds(ctx);

    private static bool InRange(LoopFrame f) => f.Ascending ? f.Current <= f.Last : f.Current >= f.Last;

    // The loop parameter takes the iteration's value (the front-end writes it where the body's expressions read it).
    private void SetParameter(Values.EvalContext ctx, LoopFrame f) => Range!.SetParameter(ctx, f.Current);
}
