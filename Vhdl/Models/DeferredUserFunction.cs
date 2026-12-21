using Parser.Models;
using Interpreter.Vhdl.Analysis;
using static Parser.Models.Constants;
using Interpreter.Vhdl.Lowering;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// A call of a user-declared function inside an expression, evaluated on every evaluation of
/// that expression (never frozen into a value when parsed). Its association list is bound
/// once (<see cref="ParameterAssociation"/>: positional, named, defaults) and each actual
/// compiled once; each evaluation reads the actuals' current values (copy-in) and runs the
/// function's <see cref="SubprogramBody"/> — compiled once — in a fresh <see cref="Activation"/> (v3.2.2), so recursion and nested calls keep
/// their own formals and locals.
/// </summary>
public class DeferredUserFunction : IDeferredOperand
{
    /// <summary>The declared return type mark, looked up on first evaluation (empty when unknown).</summary>
    private string? _returnTypeMark;

    /// <summary>Registered VHDL function name (case-normalised at
    /// registration; consumers match by ordinal case-insensitive).</summary>
    public string FunctionName { get; }

    /// <summary>Raw argument expression strings, in caller order.</summary>
    public IReadOnlyList<string> ArgExpressions { get; }

    // The function and, per formal, its actual compiled once (v3.2.2): positional, named
    // or default (ParameterAssociation); null for a formal without one.
    private readonly FunctionDefinition? _definition;
    private readonly Ir.IrExpr?[] _args;
    // The body, compiled when the call is read unless a formal takes its shape from the actual.
    private readonly SubprogramBody? _body;
    private readonly string _resultName;
    // The 1-based line of the expression with the call (0 = unknown): a call nested too deep reports it.
    private readonly int _line;

    /// <summary>The function's declaration, or null when no body is registered under its name.</summary>
    internal FunctionDefinition? Definition => _definition;

    /// <summary>The compiled actuals: in formal order (null = no actual) with a declaration, as written without one.</summary>
    internal IReadOnlyList<Ir.IrExpr?> Actuals => _args;

    /// <summary>
    /// The body the IR describes for this call (synthesis, flow): the subprogram's when no formal takes its
    /// range from the call; else one compiled for the shapes of its actuals (as a procedure call's, v3.2.6 L8):
    /// an object's own, or the width <paramref name="described"/> gives an actual that is not one (an element
    /// <c>d(i)</c>, a slice); null when a shape is known only while running (an object whose range each call
    /// computes, or an actual of no known width).
    /// </summary>
    internal SubprogramBody? DescribedBodyFor(IReadOnlyList<Ir.Expressions.IrNode?> described)
    {
        if (_definition is not { } d) return null;
        if (!d.Parameters.Any(p => p.IsUnconstrained)) return _body;
        if (_described is not null || _bound is null) return _described;
        return _described = BodyShapedBy([.. described.Select(n => n?.Width ?? 0)]);
    }

    /// <summary>
    /// The body compiled for actuals <paramref name="widths"/> bits wide (in formal order; 0 = unknown, an object's own
    /// range wins): null when a formal's shape is still unknown. Synthesis asks for it with the widths of the actuals it
    /// drew (an actual that is itself a call, v3.2.7 L9); one body per set of widths.
    /// </summary>
    internal SubprogramBody? BodyShapedBy(IReadOnlyList<int> widths)
    {
        if (_definition is not { } d || _bound is null) return null;
        if (!d.Parameters.Any(p => p.IsUnconstrained)) return _body;
        string key = string.Join(",", widths);
        lock (_shaped)
        {
            if (_shaped.TryGetValue(key, out var known)) return known;
            var actuals = new Variable?[d.Parameters.Count];
            bool shaped = true;
            for (int i = 0; i < actuals.Length && shaped; i++)
            {
                actuals[i] = _bound[i] is { } text ? Variables.Find(text) : null;
                if (!d.Parameters[i].IsUnconstrained) continue;
                if (actuals[i] is null && i < widths.Count && widths[i] is > 0 and < 1 << 20 and var width)
                {
                    actuals[i] = new Variable($"actual {i + 1} of {FunctionName}", "", DATATYPES.STD_LOGIC_VECTOR) { Size = width };
                    actuals[i]!.SetDeclaredRange(width - 1, 0, true);
                }
                shaped = actuals[i] is { CallRange: null };
            }
            return _shaped[key] = shaped
                ? SubprogramBody.Shaped(d, i => d.Parameters[i].CreateVariable(Variables.Design.Packages, actuals[i]?.Value, actuals[i]), Variables)
                : null;
        }
    }

    private readonly Dictionary<string, SubprogramBody?> _shaped = new(StringComparer.Ordinal);

    // The actuals as written, in formal order (null = none): their objects shape a described body.
    private readonly IReadOnlyList<string?>? _bound;
    private SubprogramBody? _described;

    /// <summary>Return type declared by the function signature. Copied
    /// into the produced <see cref="Variable"/> so downstream operators
    /// see the correct <c>DATATYPES</c>.</summary>
    public DATATYPES ReturnType { get; private set; }

    /// <summary>Declared return-type size (bit-width) for vector return
    /// types. Zero when the function returns a scalar or the size is
    /// unspecified.</summary>
    public int ReturnTypeSize { get; private set; }

    /// <summary>The objects visible at the call (what its actuals, and the body compiled for it, resolve against).</summary>
    public AnalysisScope Variables { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DeferredUserFunction"/> class.
    /// </summary>
    /// <param name="functionName">The name of the user-declared VHDL function.</param>
    /// <param name="argExpressions">The association elements as written (<c>a</c> or <c>f =&gt; a</c>), compiled once.</param>
    /// <param name="returnType">The function's declared return data type.</param>
    /// <param name="returnTypeSize">The return-type bit width for vector returns; zero for scalars.</param>
    /// <param name="variables">The live scope the argument expressions resolve against.</param>
    /// <param name="line">The 1-based source line of the expression with the call (0 = unknown).</param>
    /// <param name="expected">The type the call's value goes to, for overloads that differ only in their result; null when unknown.</param>
    /// <param name="package">The package a selected name (<c>work.pkg.f</c>) names: the function is one of its; null for a simple name.</param>
    public DeferredUserFunction(
        string functionName,
        IReadOnlyList<string> argExpressions,
        DATATYPES returnType,
        int returnTypeSize,
        AnalysisScope variables,
        int line = 0,
        Variable? expected = null,
        string? package = null)
    {
        FunctionName = functionName;
        _line = line;
        ArgExpressions = argExpressions;
        ReturnType = returnType;
        ReturnTypeSize = returnTypeSize;
        Variables = variables;
        _resultName = $"UserFunction-{functionName}";
        _resultArith = variables.Design.Packages.ArithmeticFor(_resultName);
        _definition = Interpreter.Vhdl.Analysis.OverloadResolution.Resolve(functionName, argExpressions, variables, line, expected, package);
        if (_definition is not null && !ReferenceEquals(_definition, variables.Design.Packages.GetFunction(functionName)))
        {
            // Another overload than the last declared (G110): its own return type and width.
            ReturnType = _definition.ReturnType;
            ReturnTypeSize = _definition.ReturnTypeSize;
            _returnTypeMark = _definition.ReturnTypeMark ?? string.Empty;
        }
        if (_definition is null)
        {
            _args = [.. argExpressions.Select(a => ExpressionCompiler.Compile(a, variables))];
            return;
        }
        _bound = ParameterAssociation.Bind(_definition.Parameters, argExpressions, functionName, line, variables);
        _args = [.. _bound.Select((a, i) => a is null ? null : ExpressionCompiler.Compile(a, variables, line, _definition.Parameters[i].AggregateShapeIn(variables.Design.Packages)))];
        // Compiled now, once (v3.2.5 D7): a body that does not compile, or a function that waits, is an
        // analysis error (v3.2.4 E).
        _body = SubprogramBody.For(_definition, variables);
    }

    /// <summary>
    /// A call of <paramref name="definition"/> — a user-declared operator (<c>function "+" (l, r : complex)</c>)
    /// — with its operands, compiled already (<see cref="Interpreter.Vhdl.Analysis.UserOperators"/>, C24b).
    /// </summary>
    internal DeferredUserFunction(FunctionDefinition definition, IReadOnlyList<Ir.IrExpr> operands, AnalysisScope variables, int line)
    {
        FunctionName = definition.Name;
        _line = line;
        ArgExpressions = [.. operands.Select(o => o.Text)];
        _definition = definition;
        ReturnType = definition.ReturnType;
        ReturnTypeSize = definition.ReturnTypeSize;
        _returnTypeMark = definition.ReturnTypeMark ?? string.Empty;
        Variables = variables;
        _resultName = $"UserFunction-{definition.Name}";
        _resultArith = variables.Design.Packages.ArithmeticFor(_resultName);
        _args = [.. operands];
        _body = SubprogramBody.For(definition, variables);
    }

    /// <summary>
    /// Evaluates each actual now (copy-in), runs the function's compiled body in a fresh
    /// <see cref="Activation"/> and returns its result as a new <see cref="Variable"/>.
    /// Runs on every evaluation of the enclosing expression.
    /// </summary>
    public Variable Evaluate(Ir.Values.EvalContext ctx)
    {
        var returned = Run(ctx);
        var resultVar = new Variable(_resultName, Value(returned) ?? "0", ResultType);
        if (ReturnTypeSize > 0) resultVar.Size = ReturnTypeSize;
        resultVar.PortType = PortType.OUT;
        resultVar.TypeMark = ResultTypeMarkIn(ctx);
        if (ResultRange(ctx, returned, resultVar.Value?.ToString()?.Length ?? 0) is { } range)
            resultVar.SetDeclaredRange(range.Left, range.Right, range.Downto);
        // An array of reals, integers… (`h(4.0)(0)`, C24b): its element slots, so an element of it decodes.
        if (!_arrayTypeResolved)
        {
            _arrayType = _definition?.CustomReturnTypeName is { } named && ctx.Design.Packages.LookupType(named, _definition.Visibility) is { Kind: TypeKind.Array, ElementSize: > 1 } t ? t : null;
            _arrayTypeResolved = true;   // looked up once, also when it is not such an array (ufixed, sfixed)
        }
        _arrayType?.ShapeArray(resultVar);
        return resultVar;
    }

    /// <summary>
    /// The current result packed, and its form — what <see cref="Evaluate"/> returns, without the
    /// result object (v3.2.5 C5; the actuals still go through objects until activations bind slots, D9).
    /// </summary>
    internal Ir.IrValue EvaluateValue(Ir.Values.EvalContext ctx, out Interpreter.Vhdl.Semantics.OperandForm form)
    {
        var (stored, size) = FitReturn(Value(Run(ctx)) ?? "0");
        var boxed = Interpreter.Vhdl.Semantics.BoxedShapes.Of(stored);
        form = _lastForm is { } l && l.Size == size && l.Boxed == boxed
            ? l
            : (_lastForm = new Interpreter.Vhdl.Semantics.OperandForm(ResultType, ResultTypeMarkIn(ctx), size, false, _resultName, null, boxed) { Arith = _resultArith });
        return Ir.IrValues.Of(stored, form.Kind);
    }

    // The result's arithmetic, fixed when the call is compiled (v3.2.5 C7).
    private readonly Signedness _resultArith;
    // The array type of the result, when it is one with element slots (looked up at the first call).
    private TypeDefinition? _arrayType;
    private bool _arrayTypeResolved;

    private Interpreter.Vhdl.Semantics.OperandForm? _lastForm;

    /// <summary>
    /// The returned value as the result object stores it: the value setter of the return type,
    /// then — for a declared return width — Variable's Size rule (a vector of another length is
    /// truncated keeping the right or padded with 'U'; plan v325CD point 11, to «Pendientes»: GHDL
    /// rejects a return of the wrong length instead).
    /// </summary>
    private (object Value, int Size) FitReturn(object rv)
    {
        object stored = Interpreter.Vhdl.Semantics.ValueSetter.As(rv, ResultType) ?? new object();
        if (ReturnTypeSize <= 0) return (stored, 0);
        return ResultType == DATATYPES.STD_LOGIC_VECTOR && stored is string bits
            ? Interpreter.Vhdl.Semantics.ValueSetter.Sized(bits, ReturnTypeSize)
            : (stored, ReturnTypeSize);
    }

    private DATATYPES ResultType => ReturnType == DATATYPES.UNKNOWN ? DATATYPES.STD_LOGIC_VECTOR : ReturnType;

    // The returned value without what fixes its range (Interpreter.Vhdl.Lowering.ReturnedValue).
    private static object? Value(object? returned) => returned is Interpreter.Vhdl.Lowering.ReturnedValue r ? r.Value : returned;

    /// <summary>
    /// The index range of the result when the return type is unconstrained (G125c): the returned
    /// object's declared range, or — for a concatenation of a one-dimensional array of bits or
    /// characters — the index subtype's left bound, ascending (0 for <c>natural</c>, 1 for
    /// <c>string</c>'s <c>positive</c>; LRM 9.2.5). Null keeps <c>(length-1 downto 0)</c>.
    /// </summary>
    private (int Left, int Right, bool Downto)? ResultRange(Ir.Values.EvalContext ctx, object? returned, int length)
    {
        if (returned is not Interpreter.Vhdl.Lowering.ReturnedValue r || ReturnTypeSize > 0) return null;
        if (r.ObjectRange is { } range) return range;
        if (!r.Concatenation || length == 0 || ResultTypeMarkIn(ctx) is not { } mark || !BitArrayIndexLeft.TryGetValue(mark, out int left)) return null;
        return (left, left + length - 1, false);
    }

    // The one-dimensional arrays of one-character elements and the left bound of their index subtype.
    private static readonly Dictionary<string, int> BitArrayIndexLeft = new(StringComparer.OrdinalIgnoreCase)
    {
        ["std_logic_vector"] = 0, ["std_ulogic_vector"] = 0, ["bit_vector"] = 0, ["unsigned"] = 0, ["signed"] = 0, ["string"] = 1,
    };

    // The result's type mark: the declaration's, looked up once in the registries of the call's design (the
    // definition may be completed after the call was compiled: a body read later than its declaration).
    private string? ResultTypeMarkIn(Ir.Values.EvalContext ctx)
    {
        _returnTypeMark ??= (ctx.Design.Functions.Get(FunctionName)
            ?? ctx.Design.Packages.GetFunction(FunctionName))?.ReturnTypeMark ?? string.Empty;
        return _returnTypeMark.Length == 0 ? null : _returnTypeMark;
    }

    // Copy-in of the actuals, the body in a fresh activation, and its return value ("0" without a definition).
    private object? Run(Ir.Values.EvalContext ctx)
    {
        object? rv = "0";
        if (_definition is not null)
        {
            var values = new object?[_args.Length];
            var actuals = new Variable?[_args.Length];
            for (int i = 0; i < _args.Length; i++)
            {
                if (_args[i] is not { } arg) continue;
                // The result as a stand-alone expression yields it, with its range: an unconstrained formal takes
                // its shape from it (G101; `arg'low` of a ufixed actual (3 downto -4) is -4, C24b). Only its shape
                // and value are read: the formal is a fresh cell (Activation.CopyIn).
                actuals[i] = arg.EvaluateResult(ctx);
                values[i] = ctx.Read(actuals[i]!);
            }
            var body = _body!;
            var cells = new Variable[values.Length];
            // A formal whose range each call gives takes this actual's (v3.2.5 D7; G141: a literal ascends from 0).
            for (int i = 0; i < cells.Length; i++)
                cells[i] = Activation.CopyIn(body, i, values[i],
                    body.Formals[i].FormalRangePerCall ? _definition.Parameters[i].CreateVariable(ctx.Design.Packages, values[i], actuals[i] is { } a ? ctx.ShapeOf(a) : null) : null);
            rv = Interpreter.Engine.Execution.Executor.RunFunction(ctx, new Activation(body, cells, [], []), _line);
        }
        return rv;
    }
}
