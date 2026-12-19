using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Ir;

/// <summary>
/// A compiled expression: its operands, already bound to the objects they read, and its
/// operators, in postfix order. Built once from the text (<see cref="ExpressionCompiler"/>, or
/// from the items of a function argument), evaluated any number of times against the
/// operands' current values — nothing is parsed while simulating (Fase 2, v3.2.2). Until the
/// engine owns signal storage (v3.2.3) the operands are the parsed objects that hold the values.
/// </summary>
public sealed class IrExpr
{
    /// <summary>The operands and operators in postfix order (what the evaluator and synthesis walk).</summary>
    internal object[] Postfix { get; }

    /// <summary>
    /// The operands and operators in infix order, kept only for an expression built from a
    /// function argument's items (the synthesizer emits one cell per operator); null otherwise.
    /// </summary>
    internal IReadOnlyList<object>? Infix { get; private init; }

    /// <summary>The expression as written (diagnostics, flow diagrams, resources).</summary>
    public string Text { get; }

    /// <summary>1-based source line (0 = unknown).</summary>
    public int SourceLine { get; }

    /// <param name="packages">The load's packages: each operand's arithmetic (numeric_std or std_logic_arith) is fixed from them.</param>
    internal IrExpr(object[] postfix, string text, int sourceLine, Interpreter.Vhdl.Analysis.PackageRegistry packages)
    {
        Postfix = postfix;
        Text = text;
        SourceLine = sourceLine;
        // Each value-object operand's arithmetic is fixed now, when the expression is compiled (v3.2.5 C7);
        // its read cache is built at its first evaluation.
        for (int k = 0; k < postfix.Length; k++)
            if (postfix[k] is Variable v)
                (_arith ??= new Signedness[postfix.Length])[k] = packages.ArithmeticFor(v.Name);
    }

    /// <summary>
    /// An expression over the already-resolved infix items of a function argument
    /// (operands, deferred reads and calls, literals, operators).
    /// </summary>
    internal static IrExpr FromInfix(List<object> items, Interpreter.Vhdl.Analysis.DesignContext design) =>
        new([.. new Interpreter.Vhdl.Readers.ShuntingYard(ExpressionCompiler.WithUnarySigns(
                [.. items.Select(i => i is Operator ? i : Operand(i))], design)).Result],
            string.Join(" ", items), 0, design.Packages)
        { Infix = items };

    /// <summary>An operand the evaluator understands: literals and bare tokens become constants.</summary>
    private static object Operand(object item) => item switch
    {
        int or string => ExpressionCompiler.LiteralOperand(item),
        _ => item,
    };

    /// <summary>
    /// True when the value can change while simulating: an operand is a signal, a variable or
    /// a port (not a literal, a constant or a generic), or a run-time read (a user function,
    /// an attribute, an indexed read, <c>now</c>).
    /// </summary>
    internal bool ReadsState => _readsState ??= Postfix.Any(ReadsStateItem);

    private bool? _readsState;

    // Rule 26 (I4j): GHDL stops the simulation where a logical operation gets vectors of different
    // widths; the permissive run extended the shorter one, and says so once per run, at this expression's line.
    private void ReportPadding(Values.EvalContext ctx, string ghdl)
    {
        if (!ctx.FirstNotice(this)) return;
        ctx.Simulation.Reports.Emit($"{ghdl} (GHDL stops the simulation here); Kmila extends the shorter operand with '0' on the left", "warning", SourceLine);
    }

    private static bool ReadsStateItem(object item) => item switch
    {
        Operator => false,
        Variable v => !v.IsConstant,
        IrExpr nested => nested.ReadsState,
        Interpreter.Vhdl.Models.DeferredFunction df => df.Arguments.Any(a => a is not string && ReadsStateItem(a)),
        int => false,
        _ => true,
    };

    /// <summary>
    /// The scope its operands resolve in (the design or subprogram it belongs to), set when the
    /// design is described; the first binding wins (a subprogram body is shared by its callers).
    /// </summary>
    internal IrScope? Scope { get; private set; }

    private Expressions.IrNode? _root;

    /// <summary>Binds the expression to <paramref name="scope"/> unless it is bound already.</summary>
    internal void BindScope(IrScope scope) => Scope ??= scope;

    /// <summary>
    /// The expression as a tree (v3.2.4 D), built the first time it is asked for: synthesis,
    /// resources and flow diagrams read it; the simulation never builds it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The expression was not reached through a described design or subprogram.</exception>
    public Expressions.IrNode Root => _root ??= Scope is { } scope
        ? Interpreter.Vhdl.Lowering.VhdlExpressionTree.Build(this, scope)
        : throw new InvalidOperationException(
            $"internal: the expression \"{Text}\" (line {SourceLine}) is not bound to a design scope; only the expressions of an IrDesign or IrSubprogram can be described");

    /// <summary><see cref="Root"/>, binding the expression to <paramref name="scope"/> first when it is not bound.</summary>
    internal Expressions.IrNode RootIn(IrScope scope)
    {
        BindScope(scope);
        return Root;
    }

    /// <summary>True once <see cref="Root"/> was built (tests check the simulation never builds it).</summary>
    internal bool HasRoot => _root is not null;

    /// <summary>The current value in <paramref name="ctx"/> (an expression with an operator boxed from its packed value, without a temporary object: v3.2.6 R2).</summary>
    public object Evaluate(Values.EvalContext ctx) => Evaluate(ctx, null);

    /// <summary><see cref="Evaluate(Values.EvalContext)"/>; <paramref name="target"/> names the assigned object in a malformed-expression error.</summary>
    internal object Evaluate(Values.EvalContext ctx, string? target) =>
        ReadsAsObject ? ctx.Read(EvaluateResult(ctx, target)) : Operator.BoxObject(Packed(ctx, target, out var form), form);

    /// <summary>
    /// The truth of the expression now, as a condition (<see cref="Truth"/>): an expression with an operator
    /// is read packed, without the temporary <see cref="EvaluateResult"/> builds (v3.2.6 R1).
    /// </summary>
    internal bool Holds(Values.EvalContext ctx) => ReadsAsObject ? Truth.Of(ctx.Read(EvaluateResult(ctx))) : Truth.Of(Packed(ctx, null, out _));

    /// <summary>
    /// True when the expression is read through <see cref="EvaluateResult"/> (a lone operand, whose identity
    /// callers may read, or an expression kept in infix form); anything else is read packed (<see cref="Packed"/>).
    /// </summary>
    private bool ReadsAsObject => Infix is not null || Postfix.Length == 1;

    /// <summary><see cref="EvaluateValue"/> with a run-time error located at the expression's line.</summary>
    private IrValue Packed(Values.EvalContext ctx, string? target, out Values.OperandForm form)
    {
        try { return EvaluateValue(ctx, target, out form); }
        catch (SimulationRuntimeException e) { throw e.At(SourceLine); }
    }

    /// <summary>
    /// The current value with its type, width and type mark; <paramref name="target"/> names the
    /// assigned object in a malformed-expression error.
    /// </summary>
    public Variable EvaluateResult(Values.EvalContext ctx, string? target = null)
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
            return Values.ResultObject.Of(value, form);
        }
        catch (SimulationRuntimeException e) { throw e.At(SourceLine); }
    }

    // The last read of each Variable operand (by position): a value object read again reuses its packed value.
    private Values.OperandCache?[]? _operands;
    private readonly Signedness[]? _arith;

    /// <summary>
    /// The value of this expression packed, as a function argument (v3.2.5 C5) and as the value an
    /// assignment writes (v3.2.7 C4b): what <see cref="EvaluateResult"/> gives — a lone operand or an
    /// expression kept in infix form through it, anything else by <see cref="EvaluateValue"/> with the same
    /// error line. <paramref name="target"/> names the assigned object in a malformed-expression error.
    /// </summary>
    internal IrValue EvaluateArgument(Values.EvalContext ctx, out Values.OperandForm form, string? target = null)
    {
        if (!ReadsAsObject) return Packed(ctx, target, out form);
        // A lone value object (q <= d;): its packed value and form from this position's read cache, by the same
        // rule (VhdlTypes.KindOf) as a packed operand, without a new form per execution.
        if (Infix is null && Postfix[0] is Variable lone)
        {
            (var value, form) = ((_operands ??= new Values.OperandCache?[Postfix.Length])[0] ??= new Values.OperandCache(_arith![0])).Read(ctx, lone);
            return value;
        }
        var result = EvaluateResult(ctx, target);
        form = Values.OperandForm.Of(ctx, result);
        return IrValues.Of(ctx.Read(result), form.Kind, result.EnumLiterals);
    }

    /// <summary>
    /// The current value, packed, and its form (v3.2.5 C3): the operator kernels
    /// (<see cref="Operator.Apply(Values.EvalContext, IrValue, Values.OperandForm, IrValue, Values.OperandForm, out Values.OperandForm)"/>)
    /// over the operands' values, in postfix order, on the stacks of <paramref name="ctx"/> (from its top).
    /// </summary>
    internal IrValue EvaluateValue(Values.EvalContext ctx, string? target, out Values.OperandForm form)
    {
        var values = ctx.Values;
        var forms = ctx.Forms;
        _operands ??= new Values.OperandCache?[Postfix.Length];
        int bottom = ctx.Top, sp = bottom;
        try
        {
            for (int k = 0; k < Postfix.Length; k++)
            {
                var item = Postfix[k];
                if (item is Operator op)
                {
                    if (op.IsUnary)
                    {
                        if (sp - bottom < 1) throw StackEmpty();
                        values[sp - 1] = op.Apply(ctx, values[sp - 1], forms[sp - 1], out forms[sp - 1]);
                    }
                    else
                    {
                        if (sp - bottom < 2) throw StackEmpty();
                        values[sp - 2] = op.Apply(ctx, values[sp - 2], forms[sp - 2], values[sp - 1], forms[sp - 1], out forms[sp - 2]);
                        sp--;
                        if (ctx.TakePadding() is { } padded) ReportPadding(ctx, padded);
                    }
                    continue;
                }
                if (sp == values.Length) { ctx.GrowStacks(); values = ctx.Values; forms = ctx.Forms; }
                IrValue value;
                Values.OperandForm f;
                if (item is Variable v)
                    (value, f) = (_operands[k] ??= new Values.OperandCache(_arith![k])).Read(ctx, v);
                else if (item is Interpreter.Vhdl.Models.DeferredIndex di)
                {
                    ctx.Top = sp;
                    value = di.EvaluateValue(ctx, out f);
                }
                else if (item is Interpreter.Vhdl.Models.DynamicIndex dy)
                {
                    ctx.Top = sp;
                    value = dy.EvaluateValue(ctx, out f);
                    values = ctx.Values; forms = ctx.Forms;   // the index is an expression evaluated on this stack
                }
                else if (item is IrExpr nested)
                {
                    ctx.Top = sp;
                    value = nested.EvaluateValue(ctx, null, out f);
                    values = ctx.Values; forms = ctx.Forms;   // a nested evaluation may have grown the stack
                }
                else if (item is Interpreter.Vhdl.Models.DeferredFunction call)
                {
                    ctx.Top = sp;
                    value = call.EvaluateValue(ctx, out f);
                    values = ctx.Values; forms = ctx.Forms;   // its expression arguments are evaluated on this stack
                }
                else if (item is Interpreter.Vhdl.Models.DeferredUserFunction userCall)
                {
                    ctx.Top = sp;
                    value = userCall.EvaluateValue(ctx, out f);
                    values = ctx.Values; forms = ctx.Forms;   // its body evaluates expressions on this stack
                }
                else
                {
                    ctx.Top = sp;
                    var result = item switch
                    {
                        Interpreter.Vhdl.Models.IDeferredOperand deferred => deferred.Evaluate(ctx),
                        _ => throw new InvalidOperationException(
                            $"internal: the expression \"{Text}\" (line {SourceLine}) holds an item the evaluator does not read ({item?.GetType().Name ?? "null"})"),
                    };
                    values = ctx.Values; forms = ctx.Forms;
                    // The form is reused while the result keeps it (the cache of this position).
                    (value, f) = (_operands[k] ??= new Values.OperandCache()).Read(ctx, result);
                }
                values[sp] = value;
                forms[sp] = f;
                sp++;
            }
            if (sp - bottom != 1) throw Malformed(sp - bottom, target);
            form = forms[bottom];
            return values[bottom];
        }
        finally { ctx.Top = bottom; }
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
    private Variable LoneOperand(Values.EvalContext ctx) => Postfix[0] switch
    {
        Variable v => v,
        Interpreter.Vhdl.Models.IDeferredOperand o => o.Evaluate(ctx),
        IrExpr nested => nested.EvaluateResult(ctx),
        Operator => throw StackEmpty(),
        var other => throw new InvalidOperationException(
            $"internal: the expression \"{Text}\" (line {SourceLine}) holds an item the evaluator does not read ({other?.GetType().Name ?? "null"})"),
    };
}
