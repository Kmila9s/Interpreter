using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Ir;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// A compiled VHDL expression (v3.3.1 E, out of <see cref="IrExpr"/>): its operands, already bound to the objects
/// they read, and its operators, in postfix order. Built once from the text (<see cref="ExpressionCompiler"/>, or
/// from the items of a function argument); its tree (<see cref="IrExpr.Tree"/>) is lowered from the postfix form.
/// </summary>
internal sealed class VhdlExpr : IrExpr
{
    /// <summary>The operands and operators in postfix order (what the lowering and synthesis walk).</summary>
    public object[] Postfix { get; }

    /// <summary>
    /// The operands and operators in infix order, kept only for an expression built from a
    /// function argument's items (the synthesizer emits one cell per operator); null otherwise.
    /// </summary>
    public IReadOnlyList<object>? Infix { get; private init; }

    /// <param name="packages">The load's packages: each operand's arithmetic (numeric_std or std_logic_arith) is fixed from them.</param>
    public VhdlExpr(object[] postfix, string text, int sourceLine, PackageRegistry packages) : base(text, sourceLine)
    {
        Postfix = postfix;
        // Each value-object operand's arithmetic is fixed now, when the expression is compiled (v3.2.5 C7);
        // its read cache is built at its first evaluation.
        Signedness[]? arith = null;
        for (int k = 0; k < postfix.Length; k++)
            if (postfix[k] is Variable v)
                (arith ??= new Signedness[postfix.Length])[k] = packages.ArithmeticFor(v.Name);
        _tree = VhdlExpressionLowering.Lower(this, postfix, arith);
    }

    private readonly Ir.Expressions.IrEval _tree;

    internal override Ir.Expressions.IrEval Tree => _tree;

    /// <summary>The VHDL expression behind <paramref name="expression"/> (every expression this front-end compiles is one).</summary>
    public static VhdlExpr Of(IrExpr expression) => expression as VhdlExpr
        ?? throw new InvalidOperationException($"internal: the expression \"{expression.Text}\" (line {expression.SourceLine}) was not compiled by the VHDL front-end");

    /// <summary>
    /// An expression over the already-resolved infix items of a function argument
    /// (operands, deferred reads and calls, literals, operators).
    /// </summary>
    public static VhdlExpr FromInfix(List<object> items, DesignContext design) =>
        new([.. new Readers.ShuntingYard(ExpressionCompiler.WithUnarySigns(
                [.. items.Select(i => i is Operator ? i : Operand(i))], design)).Result],
            string.Join(" ", items), 0, design.Packages)
        { Infix = items };

    /// <summary>An operand the evaluator understands: literals and bare tokens become constants.</summary>
    private static object Operand(object item) => item switch
    {
        int or string => ExpressionCompiler.LiteralOperand(item),
        _ => item,
    };

    internal override bool ReadsState => _readsState ??= Postfix.Any(ReadsStateItem);

    private bool? _readsState;

    private static bool ReadsStateItem(object item) => item switch
    {
        Operator => false,
        Variable v => !v.IsConstant,
        IrExpr nested => nested.ReadsState,
        DeferredFunction df => df.Arguments.Any(a => a is not string && ReadsStateItem(a)),
        int => false,
        _ => true,
    };

    private protected override Ir.Expressions.IrNode Describe(IrScope scope) => VhdlExpressionTree.Build(this, scope);

    internal override IrValue Value(EvalContext ctx, string? target, out IrForm form)
    {
        var value = EvaluateArgument(ctx, out var f, target);
        form = f;
        return value;
    }

    /// <summary>The current value (an expression with an operator boxed from its packed value, without a temporary object: v3.2.6 R2).</summary>
    internal override object Evaluate(EvalContext ctx, string? target) =>
        ReadsAsObject ? ctx.Read(EvaluateResult(ctx, target)) : Operator.BoxObject(Packed(ctx, target, out var form), form);

    /// <summary>
    /// The truth of the expression now, as a condition (<see cref="Truth"/>): an expression with an operator
    /// is read packed, without the temporary <see cref="EvaluateResult"/> builds (v3.2.6 R1).
    /// </summary>
    internal override bool Holds(EvalContext ctx) => ReadsAsObject ? Truth.Of(ctx.Read(EvaluateResult(ctx))) : Truth.Of(Packed(ctx, null, out _));

    /// <summary>
    /// True when the expression is read through <see cref="EvaluateResult"/> (a lone operand, whose identity
    /// callers may read, or an expression kept in infix form); anything else is read packed (<see cref="Packed"/>).
    /// </summary>
    private bool ReadsAsObject => Infix is not null || Postfix.Length == 1;

    /// <summary><see cref="EvaluateValue"/> with a run-time error located at the expression's line.</summary>
    private IrValue Packed(EvalContext ctx, string? target, out OperandForm form)
    {
        try { return EvaluateValue(ctx, target, out form); }
        // Only when At locates it (an error with no line yet): a recursion's outer levels then do not re-throw, and
        // re-throwing at every level of a deep one uses up the stack while the exception is dispatched.
        catch (SimulationRuntimeException e) when (e.At(SourceLine) is var located && !ReferenceEquals(located, e)) { throw located; }
    }

    /// <summary>
    /// The current value with its type, width and type mark; <paramref name="target"/> names the
    /// assigned object in a malformed-expression error.
    /// </summary>
    public Variable EvaluateResult(EvalContext ctx, string? target = null)
    {
        if (Infix is { } infix)
        {
            if (infix.Count == 0) return new Variable("__DExprEmpty", "", Constants.DATATYPES.STD_LOGIC_VECTOR);
            if (infix.Count == 1) return ExpressionCompiler.ToArgVariable(ctx, infix[0]);
        }
        try
        {
            // A lone operand is itself (callers may read its name and identity); anything with an
            // operator is evaluated over packed values, without temporary objects (v3.2.5 C3).
            if (Postfix.Length == 1) return LoneOperand(ctx);
            var value = EvaluateValue(ctx, target, out var form);
            return ResultObject.Of(value, form);
        }
        // Only when At locates it (an error with no line yet): a recursion's outer levels then do not re-throw, and
        // re-throwing at every level of a deep one uses up the stack while the exception is dispatched.
        catch (SimulationRuntimeException e) when (e.At(SourceLine) is var located && !ReferenceEquals(located, e)) { throw located; }
    }


    /// <summary>
    /// The value of this expression packed, as a function argument (v3.2.5 C5) and as the value an
    /// assignment writes (v3.2.7 C4b): what <see cref="EvaluateResult"/> gives — a lone operand or an
    /// expression kept in infix form through it, anything else by <see cref="EvaluateValue"/> with the same
    /// error line. <paramref name="target"/> names the assigned object in a malformed-expression error.
    /// </summary>
    public IrValue EvaluateArgument(EvalContext ctx, out OperandForm form, string? target = null)
    {
        if (!ReadsAsObject) return Packed(ctx, target, out form);
        // A lone value object (q <= d;): its packed value and form from this position's read cache, by the same
        // rule (VhdlTypes.KindOf) as a packed operand, without a new form per execution.
        if (Infix is null && Postfix[0] is Variable)
        {
            var value = Tree.Eval(ctx, out var f);
            form = (OperandForm)f;
            return value;
        }
        var result = EvaluateResult(ctx, target);
        form = OperandForm.Of(ctx, result);
        return IrValues.Of(ctx.Read(result), form.Kind, result.EnumLiterals);
    }

    /// <summary>
    /// The current value, packed, and its form: the expression's tree (<see cref="Tree"/>, v3.3.1 E) evaluated now;
    /// <paramref name="target"/> names the assigned object in a malformed-expression error.
    /// </summary>
    public IrValue EvaluateValue(EvalContext ctx, string? target, out OperandForm form)
    {
        try
        {
            var value = Tree.Eval(ctx, out var f);
            form = (OperandForm)f;
            return value;
        }
        catch (Ir.Expressions.IrMalformedExpression m) when (m.ItemsLeft is int left) { throw Malformed(left, target); }
    }

    // What the evaluator over a Stack<Variable> raised for an operator without its operands.
    private static InvalidOperationException StackEmpty() => new("Stack empty.");

    private InvalidOperationException Malformed(int left, string? target) =>
        new($"Malformed expression: stack not reduced to a single result ({left} items left). RHS=`{Text}` Target=`{target}`");

    /// <summary>
    /// The value object of an expression that is a single operand (no operator): the operand
    /// itself, or what its deferred read or call evaluates to now — callers may read its name and
    /// identity (v3.2.5 C8: the only path that still hands out an operand object).
    /// </summary>
    private Variable LoneOperand(EvalContext ctx) => Postfix[0] switch
    {
        Variable v => v,
        IDeferredOperand o => o.Evaluate(ctx),
        IrExpr nested => Of(nested).EvaluateResult(ctx),
        Operator => throw StackEmpty(),
        var other => throw new InvalidOperationException(
            $"internal: the expression \"{Text}\" (line {SourceLine}) holds an item the evaluator does not read ({other?.GetType().Name ?? "null"})"),
    };
}

/// <summary>
/// The VHDL members of a compiled expression, read through <see cref="IrExpr"/> where the front-end holds one
/// (v3.3.1 E): every expression this front-end compiles is a <see cref="VhdlExpr"/>.
/// </summary>
internal static class VhdlExprMembers
{
    extension(IrExpr expression)
    {
        /// <summary>The operands and operators in postfix order.</summary>
        public object[] Postfix => VhdlExpr.Of(expression).Postfix;

        /// <summary>The infix items of an expression built from a function argument; null otherwise.</summary>
        public IReadOnlyList<object>? Infix => VhdlExpr.Of(expression).Infix;

        /// <summary>The current value with its type, width and type mark (<see cref="VhdlExpr.EvaluateResult"/>).</summary>
        public Variable EvaluateResult(EvalContext ctx, string? target = null) => VhdlExpr.Of(expression).EvaluateResult(ctx, target);

        /// <summary>The value packed with its VHDL form (<see cref="VhdlExpr.EvaluateArgument"/>).</summary>
        public IrValue EvaluateArgument(EvalContext ctx, out OperandForm form, string? target = null) =>
            VhdlExpr.Of(expression).EvaluateArgument(ctx, out form, target);

        /// <summary>The tree's value packed with its VHDL form (<see cref="VhdlExpr.EvaluateValue"/>).</summary>
        public IrValue EvaluateValue(EvalContext ctx, string? target, out OperandForm form) =>
            VhdlExpr.Of(expression).EvaluateValue(ctx, target, out form);
    }
}
