using Interpreter.Models;
using Interpreter.Services;
using Parser.Models;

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

    internal IrExpr(object[] postfix, string text, int sourceLine)
    {
        Postfix = postfix;
        Text = text;
        SourceLine = sourceLine;
    }

    /// <summary>
    /// An expression over the already-resolved infix items of a function argument
    /// (operands, deferred reads and calls, literals, operators).
    /// </summary>
    internal static IrExpr FromInfix(List<object> items) =>
        new([.. new Repositories.ShuntingYard(ExpressionCompiler.WithUnarySigns(
                [.. items.Select(i => i is Operator ? i : Operand(i))])).Result],
            string.Join(" ", items), 0)
        { Infix = items };

    /// <summary>An operand the evaluator understands: literals and bare tokens become constants.</summary>
    private static object Operand(object item) => item switch
    {
        int or string => ExpressionCompiler.ToArgVariablePublic(item),
        _ => item,
    };

    /// <summary>
    /// True when the value can change while simulating: an operand is a signal, a variable or
    /// a port (not a literal, a constant or a generic), or a run-time read (a user function,
    /// an attribute, an indexed read, <c>now</c>).
    /// </summary>
    internal bool ReadsState => _readsState ??= Postfix.Any(ReadsStateItem);

    private bool? _readsState;

    private static bool ReadsStateItem(object item) => item switch
    {
        Operator => false,
        Variable v => !v.IsConstant,
        IrExpr nested => nested.ReadsState,
        Models.DeferredFunction df => df.Arguments.Any(a => a is not string && ReadsStateItem(a)),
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
        ? Vhdl.VhdlExpressionTree.Build(this, scope)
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

    /// <summary>The current value.</summary>
    public object Evaluate() => EvaluateResult().Value!;

    /// <summary>
    /// The current value with its type, width and type mark; <paramref name="target"/> names the
    /// assigned object in a malformed-expression error.
    /// </summary>
    public Variable EvaluateResult(string? target = null)
    {
        if (Infix is { } infix)
        {
            if (infix.Count == 0) return new Variable("__DExprEmpty", "", Constants.DATATYPES.STD_LOGIC_VECTOR);
            if (infix.Count == 1) return ExpressionCompiler.ToArgVariablePublic(infix[0]);
        }
        try { return EvaluateRpn(Postfix, Text, target); }
        catch (SimulationRuntimeException e) { throw e.At(SourceLine); }
    }

    /// <summary>
    /// Evaluates an expression in postfix order (<see cref="ShuntingYard"/>) against
    /// its operands' current values: the single expression evaluator, shared by
    /// assignments, conditions and function arguments (an <see cref="IrExpr"/> operand).
    /// The result carries its type, width and type mark (signed/unsigned).
    /// </summary>
    internal static Variable EvaluateRpn(object[] items, string expression, string? target = null)
    {
        Stack<Variable> variables = new();

        for (int k = 0; k < items.Length; k++){
            var item = items[k];
            if(item is Variable newVar){
                variables.Push(newVar);
            }
            // v0.17.0: Handle deferred function evaluation at execution time
            // This allows rising_edge/falling_edge to be evaluated with current signal state
            else if(item is Models.DeferredFunction deferredFunc){
                var result = deferredFunc.Evaluate();
                variables.Push(result);
            }
            // Tier 4.1 (2026-07-28): DeferredAttribute — `sig'event`,
            // `'last_value`, `'stable[(T)]` re-evaluate against the live
            // SignalAttributeHandler state each execute, mirroring the
            // DeferredFunction path. Fixes the frozen-at-synth-time bug that
            // made raw `clk'event and clk='1'` inside a wait-until unusable.
            else if(item is Models.DeferredAttribute deferredAttr){
                variables.Push(deferredAttr.Evaluate());
            }
            // A user-defined function: its compiled body runs in a fresh activation with the
            // actuals' current values (never a value frozen when parsed).
            else if(item is Models.DeferredUserFunction deferredUser){
                var result = deferredUser.Evaluate();
                variables.Push(result);
            }
            // Bench bug #5 sub-cause D: indexed vector reads re-read live.
            else if(item is Models.DeferredIndex deferredIdx){
                variables.Push(deferredIdx.Evaluate());
            }
            // Bug #14: runtime-variable index — read the index variable's
            // current value at evaluation time, then extract the source bit.
            else if(item is Models.DynamicIndex dynIdx){
                variables.Push(dynIdx.Evaluate());
            }
            else if(item is Models.IDeferredOperand deferred){
                variables.Push(deferred.Evaluate());
            }
            else if(item is IrExpr nested){
                variables.Push(nested.EvaluateResult());
            }
            else if(item is Operator op){
                if(op.IsUnary){
                    var value = variables.Pop();
                    variables.Push(Shaped(new("Temp", op.Execute(value), value.Type), value.TypeMark));
                } else {
                    var right = variables.Pop();
                    var left = variables.Pop();
                    Variable vari = new("Temp", op.Execute(left, right), left.Type);
                    if (op.OperatorType == Constants.OperatorType.ARITH_OPERATION && vari.Value is string)
                        vari.Type = Constants.DATATYPES.STD_LOGIC_VECTOR;   // integer op vector is a vector
                    if (op.OperatorType == Constants.OperatorType.COMPARATION)
                    {
                        vari.IsPort = false;
                        vari.Type = Constants.DATATYPES.BOOLEAN;
                        // The comparator op already returns a primitive type
                        // here: sometimes a string ("True"/"False" — from the
                        // legacy ToString-based comparator) and sometimes a
                        // raw `bool` (newer dispatch paths). Coerce safely
                        // either way; the InvalidCast at this line was
                        // crashing P2A's `if reset = '1'` evaluation when
                        // the comparator returned a bool directly.
                        vari.Value = vari.Value switch
                        {
                            bool b   => b,
                            string s => bool.TryParse(s, out var pb) && pb,
                            _        => false
                        };
                    }
                    else if (string.Equals(op.OperatorName, "&", StringComparison.Ordinal))
                    {
                        // The Operator's `&` path bypasses the type-check and
                        // always returns a bit string; retag the wrapper so
                        // downstream operators (and the LHS assignment) see a
                        // proper STD_LOGIC_VECTOR with the correct Size.
                        bool text = left.Type is Constants.DATATYPES.STRING or Constants.DATATYPES.CHARACTER
                            || right.Type is Constants.DATATYPES.STRING or Constants.DATATYPES.CHARACTER;
                        vari.Type = text ? Constants.DATATYPES.STRING : Constants.DATATYPES.STD_LOGIC_VECTOR;
                        if (vari.Value is string concat) vari.Size = concat.Length;
                    }
                    variables.Push(Shaped(vari, ResultMark(left, right)));
                }
            }
        }
        if (variables.Count != 1)
            throw new InvalidOperationException(
                $"Malformed expression: stack not reduced to a single result ({variables.Count} items left). RHS=`{expression}` Target=`{target}`");
        return variables.Pop();
    }

    /// <summary>A vector result's width is its length; its type mark is <paramref name="mark"/>.</summary>
    private static Variable Shaped(Variable v, string? mark)
    {
        if (v.Type == Constants.DATATYPES.STD_LOGIC_VECTOR && v.Value is string bits) v.Size = bits.Length;
        v.TypeMark = mark;
        return v;
    }

    /// <summary>
    /// The type mark of a binary result: <c>signed</c> when an operand is signed,
    /// else <c>unsigned</c> when one is unsigned (numeric_std overload resolution),
    /// else the left operand's.
    /// </summary>
    private static string? ResultMark(Variable left, Variable right)
    {
        var l = TypeMarks.SignednessOf(left.TypeMark);
        var r = TypeMarks.SignednessOf(right.TypeMark);
        if (l == Signedness.Signed || r == Signedness.Signed) return "signed";
        if (l == Signedness.Unsigned || r == Signedness.Unsigned) return "unsigned";
        return left.TypeMark ?? right.TypeMark;
    }
}
