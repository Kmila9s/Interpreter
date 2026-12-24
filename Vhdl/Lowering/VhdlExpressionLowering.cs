using Parser.Models;
using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// The one translator from a compiled VHDL expression (its operands and operators in postfix order) to the tree the
/// engine evaluates (<see cref="IrEval"/>, v3.3.1 E): each operator becomes its node over the sub-expressions it takes,
/// each operand a leaf that reads it the way the evaluator did (the same read caches, kernels and order of effects).
/// </summary>
internal static class VhdlExpressionLowering
{
    /// <summary>The tree of <paramref name="site"/>'s <paramref name="postfix"/>; <paramref name="arith"/> is each object operand's arithmetic.</summary>
    public static IrEval Lower(IrExpr site, object[] postfix, Signedness[]? arith)
    {
        var stack = new List<IrEval>();
        IrEval? sign = null;   // the leaf of the last unary sign (`-x` compiles as `0 - x`)
        for (int k = 0; k < postfix.Length; k++)
        {
            var item = postfix[k];
            if (item is Operator op)
            {
                int needs = op.IsUnary ? 1 : 2;
                if (stack.Count < needs) return new IrEvalMalformed([.. stack], itemsLeft: null);
                if (op.IsUnary) stack[^1] = new IrEvalUnary(op, stack[^1]);
                else
                {
                    var right = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                    IIrBinaryKernel kernel = ReferenceEquals(stack[^1], sign) && op.OperatorName is "-" or "+" ? new SignKernel(op) : op;
                    stack[^1] = new IrEvalBinary(kernel, stack[^1], right, site);
                }
                continue;
            }
            stack.Add(new IrEvalOperand(OperandOf(site, item, item is Variable ? arith![k] : null)));
            if (item is SignZero) sign = stack[^1];
        }
        return stack.Count == 1 ? stack[0] : new IrEvalMalformed([.. stack], stack.Count);
    }

    /// <summary>
    /// A unary sign (<c>-x</c>, <c>+x</c>, compiled as <c>0 - x</c>): a real is negated (or kept) itself, so <c>-0.0</c> is
    /// <c>-0.0</c> as GHDL gives it (v3.3.3 N6; <c>0.0 - 0.0</c> is <c>0.0</c>); every other value as the binary operator.
    /// </summary>
    private sealed class SignKernel(Operator op) : IIrBinaryKernel
    {
        public IrValue Apply(EvalContext ctx, IrValue l, IrForm lf, IrValue r, IrForm rf, out IrForm form)
        {
            var result = ((IIrBinaryKernel)op).Apply(ctx, l, lf, r, rf, out form);
            if (result.Kind != IrValueKind.Real || !TryReal(r, out double x)) return result;
            return IrValue.Real(op.OperatorName == "-" ? -x : x);
        }

        // A real operand: a double, or a real held as its text.
        private static bool TryReal(IrValue v, out double x)
        {
            if (v.Kind == IrValueKind.Real) { x = v.Double; return true; }
            x = 0;
            return v.Kind == IrValueKind.Text
                   && double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x);
        }
    }

    // What one postfix item reads, in the order the evaluator tried them.
    private static IIrOperand OperandOf(IrExpr site, object item, Signedness? arith) => item switch
    {
        Variable v => new ObjectRead(v, arith!.Value),
        DeferredIndex di => new OwnRead((ctx, out f) => di.EvaluateValue(ctx, out f)),
        DynamicIndex dy => new OwnRead((ctx, out f) => dy.EvaluateValue(ctx, out f)),
        IrExpr nested => new OwnRead((ctx, out f) => nested.EvaluateValue(ctx, null, out f)),
        DeferredFunction call => new OwnRead((ctx, out f) => call.EvaluateValue(ctx, out f)),
        DeferredUserFunction userCall => new OwnRead((ctx, out f) => userCall.EvaluateValue(ctx, out f)),
        IDeferredOperand deferred => new DeferredRead(deferred),
        _ => new Unreadable(site, item),
    };

    private delegate IrValue Reader(EvalContext ctx, out OperandForm form);

    // An operand whose own evaluator gives its value and form.
    private sealed class OwnRead(Reader read) : IIrOperand
    {
        public IrValue Read(EvalContext ctx, out IrForm form)
        {
            var value = read(ctx, out var f);
            form = f;
            return value;
        }
    }

    // An object (signal, variable, constant, port, literal): its last read is kept per position (OperandCache).
    private sealed class ObjectRead(Variable v, Signedness arith) : IIrOperand
    {
        private readonly OperandCache _cache = new(arith);

        public IrValue Read(EvalContext ctx, out IrForm form)
        {
            var (value, f) = _cache.Read(ctx, v);
            form = f;
            return value;
        }
    }

    // A deferred read that yields an object (an attribute, a record field…): the object read through its own cache.
    private sealed class DeferredRead(IDeferredOperand deferred) : IIrOperand
    {
        private readonly OperandCache _cache = new();

        public IrValue Read(EvalContext ctx, out IrForm form)
        {
            var result = deferred.Evaluate(ctx);
            var (value, f) = _cache.Read(ctx, result);
            form = f;
            return value;
        }
    }

    // An item no evaluator reads: the internal error the evaluator raised when it reached it.
    private sealed class Unreadable(IrExpr site, object? item) : IIrOperand
    {
        public IrValue Read(EvalContext ctx, out IrForm form) => throw new InvalidOperationException(
            $"internal: the expression \"{site.Text}\" (line {site.SourceLine}) holds an item the evaluator does not read ({item?.GetType().Name ?? "null"})");
    }
}
