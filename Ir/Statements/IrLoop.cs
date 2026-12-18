using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Lowering;
using Interpreter.Vhdl.Readers;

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

    /// <summary>A <c>for</c> loop's parameter (null for while/plain loops).</summary>
    public IrSignal? Parameter => Range?.LoopVar is { } v ? BoundScope.Resolve(v) : null;

    /// <summary>A <c>for</c> loop's first bound (null for while/plain loops).</summary>
    public IrNode? First => Range is null ? null : Range.StartExpression?.RootIn(BoundScope) ?? VhdlExpressionTree.Number(Range.RangeStart);

    /// <summary>A <c>for</c> loop's last bound (null for while/plain loops).</summary>
    public IrNode? Last => Range is null ? null : Range.EndExpression?.RootIn(BoundScope) ?? VhdlExpressionTree.Number(Range.RangeEnd);

    /// <summary>True when a <c>for</c> loop counts up (<c>to</c>).</summary>
    public bool Ascending => Range?.IsAscending ?? true;

    /// <summary>
    /// A <c>for</c> loop's range when both bounds were fixed when parsed (as <see cref="IrRange"/>:
    /// first, last, downto); null when a bound reads an object (evaluated on entry) or for while/plain loops.
    /// </summary>
    public IrRange? StaticRange => Range is { StartExpression: null, EndExpression: null } r
        ? new IrRange(r.RangeStart, r.RangeEnd, !r.IsAscending) : null;

    /// <inheritdoc />
    public override string Text => Kind switch
    {
        IrLoopKind.For => $"for {Range!.LoopVariableName} in {Range.StartExpression?.Text ?? Range.RangeStart.ToString(System.Globalization.CultureInfo.InvariantCulture)} {(Range.IsAscending ? "to" : "downto")} {Range.EndExpression?.Text ?? Range.RangeEnd.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        IrLoopKind.While => $"while {Condition?.Text}",
        _ => "loop",
    };

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IReadOnlyList<IrStatement>> Blocks => [Body];

    internal override IEnumerable<IrExpr> OwnExpressions =>
        new[] { Condition, Range?.StartExpression, Range?.EndExpression }.OfType<IrExpr>();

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

    // The loop parameter is the parsed loop's object (a subprogram's slot), read by the body's expressions.
    private void SetParameter(Values.EvalContext ctx, LoopFrame f)
    {
        if (Range!.LoopVar is { } parameter) ctx.Write(parameter, f.Current.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
