using Interpreter.Services;
using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Models;

/// <summary>
/// 2026-07-20 — User-defined function call whose evaluation MUST happen at
/// runtime, on every re-fire of the enclosing <see cref="Operation"/>,
/// rather than being baked into a frozen <see cref="Variable"/> at parse
/// time.
/// </summary>
/// <remarks>
/// <para>
/// Sibling of <see cref="DeferredFunction"/>. The latter defers IEEE
/// stdlib primitives (<c>rising_edge</c>, <c>to_unsigned</c>, …); this
/// one defers <b>user-declared</b> functions registered in
/// <see cref="PackageRegistry"/> with a non-empty <c>BodyRaw</c>.
/// </para>
/// <para>
/// Before this class existed, <c>ParseUserDefinedFunctionCall</c> in
/// <c>Operation.cs</c> would evaluate each argument expression to its
/// parse-time value and invoke <c>FunctionExecutor.ExecuteFunction</c>
/// eagerly, baking the returned value into a <see cref="Variable"/>
/// pushed onto the operation's <c>Items</c> stack. On subsequent
/// re-fires of that <c>Operation</c> (typical inside a clocked process),
/// the frozen <see cref="Variable"/> would just re-push its stale value.
/// Symptom: an LFSR routed through a user <c>function</c> would
/// transition once (init → first step) then freeze forever; the same
/// LFSR written inline cycled continuously because the inline path used
/// live-signal <see cref="Variable"/> reads.
/// </para>
/// <para>
/// Fix: at parse time, wrap the call as a <see cref="DeferredUserFunction"/>
/// carrying the argument <b>expressions</b>, compiled once (v3.2.2), plus a
/// reference to the caller's live <c>Variables</c> scope. On each
/// <see cref="Evaluate"/> call the wrapper evaluates each
/// argument expression against the current values, then invokes
/// <see cref="FunctionExecutor.ExecuteFunction"/> with the freshly
/// resolved values. The result is a brand-new <see cref="Variable"/>
/// per fire — no stale caching.
/// </para>
/// </remarks>
public class DeferredUserFunction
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

    /// <summary>Return type declared by the function signature. Copied
    /// into the produced <see cref="Variable"/> so downstream operators
    /// see the correct <c>DATATYPES</c>.</summary>
    public DATATYPES ReturnType { get; }

    /// <summary>Declared return-type size (bit-width) for vector return
    /// types. Zero when the function returns a scalar or the size is
    /// unspecified.</summary>
    public int ReturnTypeSize { get; }

    /// <summary>Live scope the argument expressions resolve against.
    /// This is the enclosing <see cref="Operation.Variables"/> hashset,
    /// whose <c>Variable.Value</c> fields are mutated in-place by the
    /// <c>DeltaCycleEngine</c> between re-fires.</summary>
    public HashSet<Variable> Variables { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DeferredUserFunction"/> class.
    /// </summary>
    /// <param name="functionName">The name of the user-declared VHDL function.</param>
    /// <param name="argExpressions">The raw argument expressions, re-parsed against the live scope on each evaluation.</param>
    /// <param name="returnType">The function's declared return data type.</param>
    /// <param name="returnTypeSize">The return-type bit width for vector returns; zero for scalars.</param>
    /// <param name="variables">The live scope the argument expressions resolve against.</param>
    public DeferredUserFunction(
        string functionName,
        IReadOnlyList<string> argExpressions,
        DATATYPES returnType,
        int returnTypeSize,
        HashSet<Variable> variables)
    {
        FunctionName = functionName;
        ArgExpressions = argExpressions;
        ReturnType = returnType;
        ReturnTypeSize = returnTypeSize;
        Variables = variables;
        _definition = PackageRegistry.Instance.GetFunction(functionName);
        if (_definition is null)
        {
            _args = [.. argExpressions.Select(a => ExpressionCompiler.Compile(a, variables))];
            return;
        }
        _args = [.. ParameterAssociation.Bind(_definition.Parameters, argExpressions, functionName, 0)
            .Select(a => a is null ? null : ExpressionCompiler.Compile(a, variables))];
        // Compiled now when the formals' shapes are fixed; a body that does not compile fails when called.
        if (!_definition.Parameters.Any(p => p.IsUnconstrained))
        {
            try { _body = SubprogramBody.For(_definition, i => _definition.Parameters[i].CreateVariable(), variables); }
            catch (Exception e) when (e is not SimulationRuntimeException) { _body = null; }
        }
    }

    /// <summary>
    /// Evaluates each actual now (copy-in), runs the function's compiled body in a fresh
    /// <see cref="Activation"/> and returns its result as a new <see cref="Variable"/>.
    /// Runs on every evaluation of the enclosing expression.
    /// </summary>
    public Variable Evaluate()
    {
        object? rv = "0";
        if (_definition is not null)
        {
            var values = new object?[_args.Length];
            var actuals = new Variable?[_args.Length];
            for (int i = 0; i < _args.Length; i++)
            {
                if (_args[i] is not { } arg) continue;
                // A fresh result per call, as a stand-alone expression yields it: an unconstrained
                // formal takes its shape from it (G101).
                actuals[i] = new Variable("ConditionResult", "false", DATATYPES.BOOLEAN) { PortType = PortType.OUT, Value = arg.Evaluate() };
                values[i] = actuals[i]!.Value;
            }
            var definition = _definition;
            var body = _body ?? SubprogramBody.For(definition, i => definition.Parameters[i].CreateVariable(values[i], actuals[i]), Variables);
            var call = new Activation(body, i => Activation.CopyIn(body, i, values[i]), []);
            rv = call.Run(body.RunSync, 0);
        }

        var resultType = ReturnType == DATATYPES.UNKNOWN
            ? DATATYPES.STD_LOGIC_VECTOR
            : ReturnType;
        var resultVar = new Variable(
            $"UserFunction-{FunctionName}",
            rv ?? "0",
            resultType);
        if (ReturnTypeSize > 0) resultVar.Size = ReturnTypeSize;
        resultVar.PortType = PortType.OUT;
        resultVar.TypeMark = _returnTypeMark ??= (Services.FunctionRegistry.Instance.Get(FunctionName)
            ?? Services.PackageRegistry.Instance.GetFunction(FunctionName))?.ReturnTypeMark ?? string.Empty;
        if (resultVar.TypeMark.Length == 0) resultVar.TypeMark = null;
        return resultVar;
    }
}
