using System.Text;
using Interpreter.Interfaces;
using Interpreter.Ir;
using Interpreter.Models;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// A VHDL procedure call statement:
/// <code>
/// procedure_name;                     -- no actuals
/// procedure_name(a1, a2);             -- positional association
/// procedure_name(f2 => a2, f1 => a1); -- named association, any order (G109)
/// </code>
/// Its association list is bound once, when it is read (<see cref="ParameterAssociation"/>,
/// defaults included), and its actuals compiled. Each execution runs the procedure's
/// <see cref="SubprogramBody"/> — compiled once per shape — with a fresh
/// <see cref="Activation"/> (v3.2.2): no text is substituted or re-parsed, a signal formal is
/// its actual signal, a variable formal a copy (copied back for <c>out</c>/<c>inout</c>).
/// The engine runs the body (resumable after a <c>wait</c>, or scheduled in a process with a
/// sensitivity list); <see cref="ExecuteAsync"/> runs it immediately (from a function body).
/// </summary>
public class ProcedureCallStatement : ISControl
{
    private readonly HashSet<Variable> _variables;
    private readonly TokenStream _streamer;
    private int _line;

    /// <summary>The association elements as written (<c>a</c> or <c>f =&gt; a</c>).</summary>
    private readonly List<string> _associations = [];

    // The procedure and, per formal, what a call binds to it (null when the procedure has no body).
    private FunctionDefinition? _definition;
    private Variable?[] _signalActuals = [];
    private IrExpr?[] _valueActuals = [];
    private Variable?[] _actualObjects = [];
    private AssignmentTarget?[] _copyOut = [];
    // `in` signal formals whose actual is a part of a signal (re-read on resume).
    private readonly List<int> _refreshed = [];
    private SubprogramBody? _body;

    /// <summary>Gets the procedure name.</summary>
    public string ProcedureName { get; private set; } = string.Empty;

    /// <summary>The actuals as written, without any <c>formal =&gt;</c> part (what the call reads).</summary>
    public List<string> Arguments { get; private set; } = new();

    /// <summary>True when the procedure is declared.</summary>
    public bool IsValid { get; private set; } = false;

    /// <summary>The procedure's parameters bound to this call's actuals (formal order; null = none).</summary>
    internal string?[] BoundActuals { get; private set; } = [];

    /// <summary>The objects visible to the call.</summary>
    internal HashSet<Variable> Scope => _variables;

    /// <summary>The called procedure, when it has a body.</summary>
    internal FunctionDefinition? Definition => _definition;

    /// <summary>Creates a procedure call read from <paramref name="streamer"/> (positioned on its name).</summary>
    /// <param name="variables">The objects visible to the call.</param>
    /// <param name="streamer">The token stream.</param>
    public ProcedureCallStatement(HashSet<Variable> variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer = streamer;
    }

    /// <summary>
    /// Runs the procedure now, writing immediately (a call in a function body). A procedure
    /// without a body does nothing.
    /// </summary>
    public Task ExecuteAsync()
    {
        if (Activate() is { } call) call.Run(call.Body.RunSync, _line);
        return Task.CompletedTask;
    }

    /// <summary>1-based source line of the call (0 = unknown).</summary>
    public int SourceLine => _line;

    /// <summary>
    /// A new call of the procedure, its actuals evaluated now (copy-in), not yet entered;
    /// null when the procedure has no body.
    /// </summary>
    public Activation? Activate()
    {
        if (_bindError is not null) throw _bindError;
        if (_definition is null) return null;
        var values = new object?[_valueActuals.Length];
        for (int i = 0; i < values.Length; i++) values[i] = _valueActuals[i]?.EvaluateResult().Value;
        // A formal shaped by its actual's value (not an object) takes the body compiled for that shape.
        var body = _body ?? SubprogramBody.For(_definition, i => FormalFor(i, values[i]), _variables);
        return new Activation(body,
            i => _signalActuals[i] is { } signal ? signal.Cell : Activation.CopyIn(body, i, values[i]),
            CopyOut(), _refreshed.Select(i => (i, _valueActuals[i]!)));
    }

    private IEnumerable<(int, AssignmentTarget)> CopyOut()
    {
        for (int i = 0; i < _copyOut.Length; i++)
            if (_copyOut[i] is { } target) yield return (i, target);
    }

    /// <summary>The formal <paramref name="index"/> shaped for this call (an unconstrained formal takes its actual's shape).</summary>
    private Variable FormalFor(int index, object? value)
    {
        var parameter = _definition!.Parameters[index];
        var actual = _signalActuals[index] ?? _actualObjects[index];
        return parameter.CreateVariable(actual?.Value ?? value, actual);
    }

    /// <summary>True when an unconstrained formal's shape comes from an actual that is not an object (known only from its value).</summary>
    private bool NeedsRuntimeShape()
    {
        for (int i = 0; i < _definition!.Parameters.Count; i++)
            if (_definition.Parameters[i].IsUnconstrained && _signalActuals[i] is null && _actualObjects[i] is null && _valueActuals[i] is not null)
                return true;
        return false;
    }

    /// <summary>Reads <c>name [( association_list )] ;</c> and binds it to the procedure.</summary>
    public void Syntetize()
    {
        _line = _streamer.Current?.SourceLine ?? 0;
        if (_streamer.Current?.Type == IDENTIFIERS)
        {
            ProcedureName = _streamer.Current.Value;
            _streamer.MoveNext();
        }
        else
        {
            IsValid = false;
            return;
        }

        if (_streamer.Current?.Value == "(")
        {
            _streamer.MoveNext(); // consume '('
            var currentArg = new StringBuilder();
            int parenDepth = 1;
            while (_streamer.Current != null && parenDepth > 0)
            {
                string token = _streamer.Current.Value;
                if (token == "(")
                {
                    parenDepth++;
                    currentArg.Append(token);
                }
                else if (token == ")")
                {
                    parenDepth--;
                    if (parenDepth > 0) currentArg.Append(token);
                }
                else if (token == "," && parenDepth == 1)
                {
                    AddAssociation(currentArg);
                }
                else
                {
                    currentArg.Append(token + " ");
                }
                _streamer.MoveNext();
            }
            AddAssociation(currentArg);
        }

        if (_streamer.Current?.Value == ";") _streamer.MoveNext();

        Arguments = [.. ParameterAssociation.ActualTexts(_associations)];
        var definition = FunctionRegistry.Instance.Get(ProcedureName);
        IsValid = definition is { IsPure: false };
        if (definition is { IsPure: false } && !string.IsNullOrEmpty(definition.BodyRaw))
        {
            // An association that does not compile reports its error when the call runs, as before v3.2.2.
            try { Bind(definition); }
            catch (Exception e) when (e is not SimulationRuntimeException) { _bindError = e; }
        }
    }

    // Why the association list could not be bound (thrown when the call runs).
    private Exception? _bindError;

    private void AddAssociation(StringBuilder text)
    {
        string association = text.ToString().Trim();
        if (association.Length > 0) _associations.Add(association);
        text.Clear();
    }

    /// <summary>
    /// Binds the association list to <paramref name="definition"/>'s formals once: each signal
    /// formal to its actual signal, each variable/constant formal to its compiled actual (and
    /// the copy-out target of an <c>out</c>/<c>inout</c> one).
    /// </summary>
    private void Bind(FunctionDefinition definition)
    {
        _definition = definition;
        var formals = definition.Parameters;
        BoundActuals = ParameterAssociation.Bind(formals, _associations, ProcedureName, _line);
        _signalActuals = new Variable?[formals.Count];
        _valueActuals = new IrExpr?[formals.Count];
        _actualObjects = new Variable?[formals.Count];
        _copyOut = new AssignmentTarget?[formals.Count];
        for (int i = 0; i < formals.Count; i++)
        {
            if (BoundActuals[i] is not { } actual) continue;
            var obj = _variables.FirstOrDefault(v => v.Name.Equals(actual, StringComparison.OrdinalIgnoreCase));
            if (formals[i].IsSignal && obj is not null)
            {
                _signalActuals[i] = obj;
                continue;
            }
            if (formals[i].IsSignal)
            {
                // A part of a signal (`n(1)`) for an `in` signal formal: a copy read when the call
                // starts and again each time it resumes (signals change only while it waits).
                if (formals[i].Mode != ParameterMode.In)
                    throw new ParserException(
                        $"the actual of {formals[i].Mode.ToString().ToLowerInvariant()} signal formal \"{formals[i].Name}\" of \"{ProcedureName}\" must be a whole signal (\"{actual}\")", _line, 0, actual);
                _valueActuals[i] = ExpressionCompiler.Compile(actual, _variables, _line);
                _refreshed.Add(i);
                continue;
            }
            _actualObjects[i] = obj;
            _valueActuals[i] = ExpressionCompiler.Compile(actual, _variables, _line);
            if (formals[i].Mode is ParameterMode.Out or ParameterMode.InOut)
                _copyOut[i] = AssignmentTarget.Resolve(actual, _variables);
        }
        // Compiled now when the shapes are known; a body that does not compile reports its
        // error when the procedure is called, as before v3.2.2.
        if (!NeedsRuntimeShape())
        {
            try { _body = SubprogramBody.For(definition, i => FormalFor(i, null), _variables); }
            catch (Exception e) when (e is not SimulationRuntimeException) { _body = null; }
        }
    }

    /// <summary>True when the statement at <paramref name="streamer"/> calls a declared procedure.</summary>
    /// <param name="streamer">The token stream, on the statement's first token.</param>
    /// <param name="variables">The objects in scope.</param>
    public static bool IsProcedureCall(TokenStream streamer, HashSet<Variable> variables)
    {
        if (streamer.Current?.Type != IDENTIFIERS) return false;
        string name = streamer.Current.Value;
        return FunctionRegistry.Instance.Get(name) is { IsPure: false };
    }
}
