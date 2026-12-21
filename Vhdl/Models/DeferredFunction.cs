using Parser.Models;
using Interpreter.Vhdl.Analysis;
using static Parser.Models.Constants;
using Interpreter.Vhdl.Lowering;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Represents a function call that should be evaluated at execution time, not parse time.
/// This is essential for functions like rising_edge and falling_edge that depend on
/// the current simulation state.
/// </summary>
/// <remarks>
/// <para><strong>v0.17.0:</strong></para>
/// <para>
/// Functions like rising_edge(clk) were previously evaluated during parsing, which meant
/// they always returned false because the clock hadn't changed yet. This class defers
/// evaluation until Execute() time when the signal state is correct.
/// </para>
/// </remarks>
public class DeferredFunction : IDeferredOperand
{
    /// <summary>
    /// Gets the name of the function to call.
    /// </summary>
    public string FunctionName { get; }

    /// <summary>
    /// Gets the arguments to pass to the function.
    /// </summary>
    public object[] Arguments { get; }

    /// <summary>
    /// Gets the expected result data type.
    /// </summary>
    public DATATYPES ResultType { get; }

    /// <summary>
    /// Gets the variables available for argument resolution.
    /// </summary>
    public AnalysisScope Variables { get; }

    /// <summary>
    /// Creates a new deferred function call.
    /// </summary>
    /// <param name="functionName">The name of the function.</param>
    /// <param name="arguments">The arguments (can be Variable objects or strings).</param>
    /// <param name="resultType">The expected result type.</param>
    /// <param name="variables">Available variables for argument resolution.</param>
    public DeferredFunction(string functionName, object[] arguments, DATATYPES resultType, AnalysisScope variables)
    {
        FunctionName = functionName;
        Arguments = arguments;
        ResultType = resultType;
        Variables = variables;
        // A name argument is looked up once, here, not on every evaluation (v3.2.2).
        // The arithmetic of each value-object argument and of the result, fixed now (v3.2.5 C7). Loops, not
        // capturing lambdas: a folding at run time builds one call per evaluation (v3.2.7 S5).
        _arguments = new object[arguments.Length];
        _argReads = new Interpreter.Vhdl.Semantics.OperandCache?[arguments.Length];
        for (int i = 0; i < arguments.Length; i++)
        {
            object arg = arguments[i];
            if (arg is string s && variables.Find(s) is { } named) arg = named;
            _arguments[i] = arg;
            if (arg is Variable v) _argReads[i] = new Interpreter.Vhdl.Semantics.OperandCache(variables.Design.Packages.ArithmeticFor(v.Name));
        }
        _resultArith = variables.Design.Packages.ArithmeticFor("Function-" + functionName);
    }

    private readonly Signedness _resultArith;

    // The arguments with every name already resolved to its object (else kept as text).
    private readonly object[] _arguments;

    /// <summary>The arguments with every name resolved to its object (else kept as text): what the IR describes.</summary>
    internal IReadOnlyList<object> ResolvedArguments => _arguments;

    // The last read of each value-object argument, by position (plan v325CD A2).
    private readonly Interpreter.Vhdl.Semantics.OperandCache?[] _argReads;

    /// <summary>
    /// The current result packed, and its form — what <see cref="Evaluate"/> returns, without an
    /// object per argument or for the result (v3.2.5 C5). The edge functions and <c>endfile</c>
    /// read the signal or file object itself and keep <see cref="Evaluate"/>.
    /// </summary>
    internal Ir.IrValue EvaluateValue(Ir.Values.EvalContext ctx, out Interpreter.Vhdl.Semantics.OperandForm form)
    {
        if (Interpreter.Vhdl.Semantics.StandardFunctions.ReadsObject(FunctionName))
            return Packed(ctx, Evaluate(ctx), out form);
        // The argument array is reused unless this call is already being evaluated (a recursive
        // user function evaluating the same expression).
        var args = _args is { } free && !_argsInUse ? free : new Interpreter.Vhdl.Semantics.StandardFunctions.Arg[_arguments.Length];
        bool owned = ReferenceEquals(args, _args) || _args is null;
        _args ??= args;
        if (owned) _argsInUse = true;
        try
        {
            for (int i = 0; i < args.Length; i++) args[i] = ArgumentAt(ctx, i);
            return Interpreter.Vhdl.Semantics.StandardFunctions.Apply(ctx, FunctionName, args, _resultArith, ref _lastForm, out form);
        }
        finally
        {
            if (owned) { _argsInUse = false; Array.Clear(args); }
        }
    }

    private Interpreter.Vhdl.Semantics.StandardFunctions.Arg[]? _args;
    private bool _argsInUse;
    private Interpreter.Vhdl.Semantics.OperandForm? _lastForm;

    private static Ir.IrValue Packed(Ir.Values.EvalContext ctx, Variable result, out Interpreter.Vhdl.Semantics.OperandForm form)
    {
        form = Interpreter.Vhdl.Semantics.OperandForm.Of(ctx, result);
        return Ir.IrValues.Of(ctx.Read(result), form.Kind, result.EnumLiterals);
    }

    // An argument as Evaluate resolves it and EvaluateFunction reads it: value objects, nested calls
    // and expressions are values; an indexed read is evaluated (a vector of no width gets the width
    // of its text, as ToArgVariable gives it); literals stay literals; anything else is read by
    // ToArgVariable for its value and by its own text where the function reads text.
    private Interpreter.Vhdl.Semantics.StandardFunctions.Arg ArgumentAt(Ir.Values.EvalContext ctx, int i)
    {
        switch (_arguments[i])
        {
            case Variable v:
            {
                var (value, f) = _argReads[i]!.Read(ctx, v);
                return new(value, f, v, null, true);
            }
            case DeferredFunction nested:
            {
                var value = nested.EvaluateValue(ctx, out var f);
                return new(value, f, null, null, true);
            }
            case Ir.IrExpr sub:
            {
                var value = sub.EvaluateArgument(ctx, out var f);
                return new(value, f, null, null, true);
            }
            case DeferredUserFunction call:
            {
                var value = call.EvaluateValue(ctx, out var f);
                return new(value, f, null, null, true);
            }
            case DeferredIndex index:
            {
                var value = index.EvaluateValue(ctx, out var f);
                if (f.Type == DATATYPES.STD_LOGIC_VECTOR && f.Size <= 0 && value.ToString() is { Length: > 0 } text)
                    f = f with { Size = text.Length };
                return new(value, f, null, null, false);
            }
            case int n:
                return Interpreter.Vhdl.Semantics.StandardFunctions.IntLiteral(n);
            // A name not in scope when the call was built may be declared by now (the set is the
            // scope's): it is looked up until found, then kept (v3.2.5 D4: no lookup per call).
            case string s when s.Length > 0 && char.IsLetter(s[0]) && Variables.TryGetValue(new Variable { Name = s }, out var named):
            {
                _arguments[i] = named;
                var (value, f) = (_argReads[i] ??= new Interpreter.Vhdl.Semantics.OperandCache()).Read(ctx, named);
                return new(value, f, named, null, false);
            }
            case string s:
                return Interpreter.Vhdl.Semantics.StandardFunctions.TextLiteral(s);
            case var other:
            {
                var value = Packed(ctx, Interpreter.Vhdl.Analysis.ExpressionCompiler.ToArgVariable(ctx, other), out var f);
                return new(value, f, null, other.ToString(), false);
            }
        }
    }

    /// <summary>
    /// Evaluates the function and returns the result as a Variable.
    /// </summary>
    /// <returns>A Variable containing the function result.</returns>
    public Variable Evaluate(Ir.Values.EvalContext ctx)
    {
        // Resolve arguments to runtime values:
        //   • Variable     → use as-is
        //   • DeferredFunction (nested IEEE call, e.g. unsigned(addr) inside
        //                       to_integer(unsigned(addr))) → recursively
        //                       evaluate to its Variable result, hand the
        //                       resulting Variable to StandardFunctions
        //   • a name (resolved when built) → its object; other text and
        //     everything else (int literals, etc.) → pass through
        var resolvedArgs = _arguments.Select(arg =>
        {
            if (arg is Variable v)
                return (object)v;
            if (arg is DeferredFunction nested)
                return (object)nested.Evaluate(ctx);
            if (arg is Ir.IrExpr subExpr)
                return (object)subExpr.EvaluateResult(ctx);
            if (arg is DeferredUserFunction userCall)
                return (object)userCall.Evaluate(ctx);
            return arg;
        }).ToArray();

        return Interpreter.Vhdl.Semantics.StandardFunctions.Result(FunctionName,
            Interpreter.Vhdl.Semantics.StandardFunctions.EvaluateFunction(ctx, FunctionName, resolvedArgs, Variables), resolvedArgs);
    }

    /// <summary>
    /// Checks if a function should be deferred (evaluated at execution time).
    /// Returning <c>true</c> means the parser builds a
    /// <see cref="DeferredFunction"/> instead of inline-evaluating the call,
    /// which keeps the structured call alive for the synth pass to lower
    /// through <c>IEEEPrimitives.TryLower</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// History: v0.17 deferred only edge-detection functions because their
    /// values depend on simulation state. v3.1 (#28) extends the list to
    /// every IEEE function the synthesizer has a primitive emitter for —
    /// otherwise <c>to_integer</c> / <c>resize</c> / <c>shift_*</c> /
    /// <c>rotate_*</c> still get inline-evaluated and the synth never sees
    /// a call to lower.
    /// </para>
    /// <para>
    /// Type-name overloads (<c>unsigned(stdvec)</c>, <c>signed(stdvec)</c>,
    /// <c>std_logic_vector(unsigned)</c>) are <b>not</b> deferred today.
    /// Their argument shapes are too entangled with VHDL's type-coercion
    /// rules; deferring them risks breaking the inline-evaluator's runtime
    /// semantics that the 54-fixture sweep relies on. They keep going
    /// through <c>StandardFunctions.EvaluateFunction</c> for now; #28's
    /// follow-up captures them as a separate task.
    /// </para>
    /// </remarks>
    /// <param name="functionName">The function name to check.</param>
    /// <returns>True if the function should be deferred.</returns>
    public static bool ShouldDefer(string functionName)
    {
        // Aliases defer as their function (std_ulogic_vector as std_logic_vector, C24b: a local converted in a body).
        return Interpreter.Vhdl.Semantics.StandardFunctions.Canonical(functionName) switch
        {
            "rising_edge"   => true,
            "falling_edge"  => true,
            "to_integer"    => true,
            "conv_integer"  => true,
            "to_unsigned"   => true,
            "to_signed"     => true,
            "resize"        => true,
            "shift_left"    => true,
            "shift_right"   => true,
            "rotate_left"   => true,
            "rotate_right"  => true,
            // v3.2 (#29): with the parser-side nested-call recursion in
            // place, deferring the type-name overloads is finally safe —
            // the inline evaluator now receives proper Variable args and
            // returns correct values, while the synth gets to see the
            // call as a DeferredFunction it can lower to a BUF cell with
            // the right Cast attribute.
            "unsigned"             => true,
            "signed"               => true,
            "std_logic_vector"     => true,
            "conv_std_logic_vector"=> true,
            var other => Interpreter.Vhdl.Semantics.StandardFunctions.LiveFunctions.Contains(other)
        };
    }
}
