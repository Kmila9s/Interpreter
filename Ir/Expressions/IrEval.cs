using Interpreter.Ir.Values;

namespace Interpreter.Ir.Expressions;

/// <summary>
/// An expression as the engine evaluates it (v3.3.1 E): a tree of operands and operators over packed values, built once
/// when the expression is compiled; evaluating it walks it in post-order (operands left to right, then the operator), the
/// order the language evaluates in. What each operand reads and what each operator computes is the front-end's
/// (<see cref="IIrOperand"/>, <see cref="IIrUnaryKernel"/>, <see cref="IIrBinaryKernel"/>); the tree holds no parser object.
/// </summary>
public abstract class IrEval
{
    /// <summary>The value now, packed, and its form.</summary>
    public abstract IrValue Eval(EvalContext ctx, out IrForm form);
}

/// <summary>A leaf: what an operand reads now (an object, a literal, an indexed read, a call, an attribute).</summary>
public interface IIrOperand
{
    /// <summary>The operand's value now and its form.</summary>
    IrValue Read(EvalContext ctx, out IrForm form);
}

/// <summary>What a unary operator computes over a value of a form.</summary>
public interface IIrUnaryKernel
{
    /// <summary>The result of the operator over <paramref name="v"/> (of form <paramref name="vf"/>) and its form.</summary>
    IrValue Apply(EvalContext ctx, IrValue v, IrForm vf, out IrForm form);
}

/// <summary>What a binary operator computes over two values of their forms.</summary>
public interface IIrBinaryKernel
{
    /// <summary>The result of the operator over <paramref name="l"/> and <paramref name="r"/> and its form.</summary>
    IrValue Apply(EvalContext ctx, IrValue l, IrForm lf, IrValue r, IrForm rf, out IrForm form);
}

/// <summary>A leaf of the tree: an operand.</summary>
public sealed class IrEvalOperand(IIrOperand operand) : IrEval
{
    /// <summary>What the leaf reads.</summary>
    public IIrOperand Operand { get; } = operand;

    /// <inheritdoc />
    public override IrValue Eval(EvalContext ctx, out IrForm form) => Operand.Read(ctx, out form);
}

/// <summary>A unary operator over one sub-expression.</summary>
public sealed class IrEvalUnary(IIrUnaryKernel kernel, IrEval operand) : IrEval
{
    /// <summary>What the operator computes.</summary>
    public IIrUnaryKernel Kernel { get; } = kernel;
    /// <summary>The operand.</summary>
    public IrEval Operand { get; } = operand;

    /// <inheritdoc />
    public override IrValue Eval(EvalContext ctx, out IrForm form)
    {
        var v = Operand.Eval(ctx, out var vf);
        return Kernel.Apply(ctx, v, vf, out form);
    }
}

/// <summary>
/// A binary operator over two sub-expressions. When the operator had to extend an operand (vectors of different widths,
/// rule 26), the expression it belongs to (<see cref="Site"/>) says so once per run.
/// </summary>
public sealed class IrEvalBinary(IIrBinaryKernel kernel, IrEval left, IrEval right, IrExpr site) : IrEval
{
    /// <summary>What the operator computes.</summary>
    public IIrBinaryKernel Kernel { get; } = kernel;
    /// <summary>The left operand (evaluated first).</summary>
    public IrEval Left { get; } = left;
    /// <summary>The right operand.</summary>
    public IrEval Right { get; } = right;
    /// <summary>The expression the operator belongs to: where a padding notice is given.</summary>
    internal IrExpr Site { get; } = site;

    /// <inheritdoc />
    public override IrValue Eval(EvalContext ctx, out IrForm form)
    {
        var l = Left.Eval(ctx, out var lf);
        var r = Right.Eval(ctx, out var rf);
        var value = Kernel.Apply(ctx, l, lf, r, rf, out form);
        if (ctx.TakePadding() is { } padded) Site.ReportPadding(ctx, padded);
        return value;
    }
}

/// <summary>
/// An expression whose operators and operands do not reduce to one value (a compiler's malformed output): evaluating it
/// evaluates the complete sub-expressions before the fault, in order, then fails as the evaluator did
/// (<see cref="IrMalformedExpression"/>).
/// </summary>
public sealed class IrEvalMalformed(IReadOnlyList<IrEval> before, int? itemsLeft) : IrEval
{
    /// <summary>The complete sub-expressions before the fault, in evaluation order.</summary>
    public IReadOnlyList<IrEval> Before { get; } = before;

    /// <summary>The items left unreduced at the end; null when an operator lacked its operands.</summary>
    public int? ItemsLeft { get; } = itemsLeft;

    /// <inheritdoc />
    public override IrValue Eval(EvalContext ctx, out IrForm form)
    {
        foreach (var e in Before) e.Eval(ctx, out _);
        throw new IrMalformedExpression(ItemsLeft);
    }
}

/// <summary>
/// The failure of a malformed expression (<see cref="IrEvalMalformed"/>): «Stack empty.» for an operator without its
/// operands, or the items left unreduced; the expression it belongs to words the second with its text and target.
/// </summary>
public sealed class IrMalformedExpression(int? itemsLeft)
    : InvalidOperationException(itemsLeft is null ? "Stack empty." : $"Malformed expression: stack not reduced to a single result ({itemsLeft} items left).")
{
    /// <summary>The items left unreduced; null when an operator lacked its operands.</summary>
    public int? ItemsLeft { get; } = itemsLeft;
}
