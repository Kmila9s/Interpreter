using Interpreter.Ir;
using Interpreter.Ir.Statements;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// A VHDL function's <c>return expression</c> (v3.3.1 F, <see cref="IIrReturnResult"/>): the value, and what fixes its index
/// range when the return type is unconstrained (G125c): a concatenation (fixed when lowered), or the range an object or a
/// call result declares.
/// </summary>
internal sealed class VhdlReturnResult(IrExpr value) : IIrReturnResult
{
    // `return a & b`: the result takes the index subtype's left bound and direction (LRM 9.2.5).
    private readonly bool _concatenation = value.Postfix.Length > 1 && value.Postfix[^1] is Operator { OperatorName: "&" };

    // `return x` or `return f(…)`: the object's or the call result's declared range (C24b).
    private readonly bool _ownRange = value.Postfix is [Parser.Models.Variable or DeferredUserFunction];

    public object Evaluate(EvalContext ctx)
    {
        var result = value.EvaluateResult(ctx);
        object v = ctx.Read(result);
        var shape = ctx.ShapeOf(result);
        (int, int, bool)? objectRange = _ownRange && shape.HasDeclaredRange
            ? (shape.LeftBound!.Value, shape.RightBound!.Value, shape.IsDownto)
            : null;
        return _concatenation || objectRange is not null ? new ReturnedValue(v, _concatenation, objectRange) : v;
    }
}

/// <summary>
/// A function's returned value with what fixes its index range when the return type is
/// unconstrained (G125c, LRM 5.3.2.2 and 9.2.5): a concatenation takes the index subtype's left
/// bound and direction (ascending from 0 for <c>std_logic_vector</c>), an object its declared range.
/// </summary>
internal sealed record ReturnedValue(object Value, bool Concatenation, (int Left, int Right, bool Downto)? ObjectRange);
