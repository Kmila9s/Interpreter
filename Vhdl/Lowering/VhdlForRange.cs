using System.Globalization;
using Parser.Models;
using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Readers;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>A VHDL <c>for</c> loop's range and parameter as the IR runs and describes them (v3.3.1 F, <see cref="IIrForRange"/>).</summary>
internal sealed class VhdlForRange(ForLoopStructure loop) : IIrForRange
{
    /// <summary>The parsed loop.</summary>
    public ForLoopStructure Loop { get; } = loop;

    /// <summary>The loop parameter's object (a subprogram's slot), or null.</summary>
    public Variable? Parameter => Loop.LoopVar;

    public (int Start, int End) Bounds(EvalContext ctx) => Loop.Bounds(ctx);

    public bool AscendingNow(EvalContext ctx) => Loop.AscendingNow(ctx);

    // The loop parameter is the parsed loop's object (a subprogram's slot), read by the body's expressions.
    public void SetParameter(EvalContext ctx, long value)
    {
        if (Loop.LoopVar is { } parameter) ctx.Write(parameter, value.ToString(CultureInfo.InvariantCulture));
    }

    public void Declare(IrScope scope)
    {
        if (Loop.LoopVar is { } parameter) scope.Declare(parameter, v => VhdlTypes.SignalOf(v, IrObjectKind.LoopParameter));
    }

    IrSignal? IIrForRange.Parameter(IrScope scope) => Loop.LoopVar is { } v ? scope.Resolve(v) : null;

    public IrNode First(IrScope scope) => Loop.StartExpression?.RootIn(scope) ?? VhdlExpressionTree.Number(Loop.RangeStart);

    public IrNode Last(IrScope scope) => Loop.EndExpression?.RootIn(scope) ?? VhdlExpressionTree.Number(Loop.RangeEnd);

    public bool Ascending => Loop.IsAscending;

    public IrRange? StaticRange => Loop is { StartExpression: null, EndExpression: null }
        ? new IrRange(Loop.RangeStart, Loop.RangeEnd, !Loop.IsAscending) : null;

    public string Text =>
        $"for {Loop.LoopVariableName} in {Loop.StartExpression?.Text ?? Loop.RangeStart.ToString(CultureInfo.InvariantCulture)} " +
        $"{(Loop.IsAscending ? "to" : "downto")} {Loop.EndExpression?.Text ?? Loop.RangeEnd.ToString(CultureInfo.InvariantCulture)}";

    public IEnumerable<IrExpr> Expressions => new[] { Loop.StartExpression, Loop.EndExpression }.OfType<IrExpr>();

    /// <summary>The parameter object of a lowered VHDL <c>for</c> loop, or null.</summary>
    public static Variable? ParameterOf(IrLoop loop) => (loop.Range as VhdlForRange)?.Parameter;
}
