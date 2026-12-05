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
/// <see cref="Activate"/> binds a call; the executor runs the body (<see cref="Ir.IrCall"/>),
/// resumable after a <c>wait</c>.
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
    // The part of a signal an out/inout signal formal drives (C3), by formal; null for the others.
    private AssignmentTarget?[] _partTargets = [];
    private IrExpr?[] _valueActuals = [];
    private Variable?[] _actualObjects = [];
    // The out/inout variable formals and the actual each is copied to; the `in` signal formals
    // whose actual is a part of a signal (re-read on resume).
    private (int Formal, AssignmentTarget Target)[] _copyOut = [];
    private (int Formal, IrExpr Actual)[] _refreshed = [];
    private SubprogramBody? _body;

    /// <summary>Gets the procedure name.</summary>
    public string ProcedureName { get; private set; } = string.Empty;

    /// <summary>The actuals as written, without any <c>formal =&gt;</c> part (what the call reads).</summary>
    public List<string> Arguments { get; private set; } = new();

    /// <summary>The procedure's parameters bound to this call's actuals (formal order; null = none).</summary>
    internal string?[] BoundActuals { get; private set; } = [];

    /// <summary>
    /// The actuals the call reads (LRM 11.4): those of its <c>in</c> and <c>inout</c> formals when
    /// the procedure is known, else every actual as written. A concurrent call is sensitive to
    /// the signals in them, never to the target of an <c>out</c> (G120-out).
    /// </summary>
    internal IEnumerable<string> InputActuals =>
        _definition is { } definition
            ? definition.Parameters.Select((formal, i) => (formal, i))
                .Where(f => f.formal.Mode != Models.ParameterMode.Out && f.i < BoundActuals.Length && BoundActuals[f.i] is not null)
                .Select(f => BoundActuals[f.i]!)
            : Arguments;

    /// <summary>
    /// The objects the actuals of the <c>in</c>/<c>inout</c> formals read, from their compiled form
    /// (v3.2.5 E): a signal actual itself, a value actual's reads (<see cref="Ir.IrReads"/>); null
    /// when the procedure has no body here (the actuals are then only text).
    /// </summary>
    internal IEnumerable<Variable>? InputReads =>
        _definition is { } definition && _valueActuals.Length > 0
            ? definition.Parameters.Select((formal, i) => (formal, i))
                .Where(f => f.formal.Mode != Models.ParameterMode.Out && f.i < _valueActuals.Length)
                .SelectMany(f => _signalActuals[f.i] is { } signal ? [signal]
                    : _valueActuals[f.i] is { } value ? Ir.IrReads.Objects(value.Postfix) : [])
            : null;

    /// <summary>The objects visible to the call.</summary>
    internal HashSet<Variable> Scope => _variables;

    /// <summary>The called procedure, when it has a body.</summary>
    internal FunctionDefinition? Definition => _definition;

    /// <summary>The body compiled for this call's formals, or null (compiled per shape when called, or no body).</summary>
    internal SubprogramBody? Body => _body;

    /// <summary>The actual object of formal <paramref name="i"/> (a whole signal for a signal formal, else an object actual), or null.</summary>
    internal Variable? ActualObject(int i) => i < _signalActuals.Length ? _signalActuals[i] ?? _actualObjects[i] : null;

    /// <summary>The compiled actual of formal <paramref name="i"/> when it is read as a value, or null.</summary>
    internal IrExpr? ActualValue(int i) => i < _valueActuals.Length ? _valueActuals[i] : null;

    /// <summary>Creates a procedure call read from <paramref name="streamer"/> (positioned on its name).</summary>
    /// <param name="variables">The objects visible to the call.</param>
    /// <param name="streamer">The token stream.</param>
    public ProcedureCallStatement(HashSet<Variable> variables, TokenStream streamer)
    {
        _variables = variables;
        _streamer = streamer;
    }

    /// <summary>1-based source line of the call (0 = unknown).</summary>
    public int SourceLine => _line;

    /// <summary>
    /// A new call of the procedure, its actuals evaluated now (copy-in), not yet entered;
    /// null when the procedure has no body.
    /// </summary>
    public Activation? Activate()
    {
        if (_definition is null) return null;
        var values = new object?[_valueActuals.Length];
        for (int i = 0; i < values.Length; i++) values[i] = _valueActuals[i]?.EvaluateResult().Value;
        var body = _body ?? BodyFor(values);
        var cells = new Variable[values.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i] = _signalActuals[i] is { } signal ? signal.Cell : Activation.CopyIn(body, i, values[i]);
            if (_partTargets[i] is { } part) AssignmentTarget.DrivesPart(cells[i], part);
        }
        return new Activation(body, cells, _copyOut, _refreshed);
    }

    /// <summary>The body for a formal shaped by its actual's value (not an object), compiled per shape.</summary>
    private SubprogramBody BodyFor(object?[] values) =>
        SubprogramBody.For(_definition!, i => FormalFor(i, values[i]), _variables);

    /// <summary>The formal <paramref name="index"/> shaped for this call (an unconstrained formal takes its actual's shape).</summary>
    private Variable FormalFor(int index, object? value)
    {
        var parameter = _definition!.Parameters[index];
        var actual = _signalActuals[index] ?? _actualObjects[index];
        return parameter.CreateVariable(actual?.Value ?? value, actual);
    }

    /// <summary>
    /// True when an unconstrained formal's shape is known only while running: from an actual that is not an object
    /// (only its value), or from a local whose range each call computes (<c>lresize</c> of float_pkg's add, C24b).
    /// </summary>
    private bool NeedsRuntimeShape()
    {
        for (int i = 0; i < _definition!.Parameters.Count; i++)
            if (_definition.Parameters[i].IsUnconstrained && _signalActuals[i] is null
                && (_actualObjects[i] is null ? _valueActuals[i] is not null : _actualObjects[i]!.CallRange is not null))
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
        else return;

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
        // Among its overloads, by its actuals (float_pkg's break_number, C24b).
        var definition = Services.OverloadResolution.ResolveProcedure(ProcedureName, _associations, _variables, _line);
        // An association that does not compile is an analysis error, as in GHDL (v3.2.4 E).
        if (definition is { IsFunction: false, HasBody: true }) Bind(definition);
    }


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
        _partTargets = new AssignmentTarget?[formals.Count];
        _actualObjects = new Variable?[formals.Count];
        var copyOut = new List<(int, AssignmentTarget)>();
        var refreshed = new List<(int, IrExpr)>();
        for (int i = 0; i < formals.Count; i++)
        {
            if (BoundActuals[i] is not { } actual) continue;
            var obj = _variables.Find(actual);
            if (formals[i].IsSignal && obj is not null)
            {
                _signalActuals[i] = obj;
                continue;
            }
            if (formals[i].IsSignal)
            {
                // A part of a signal (`n(1)`, `s(3 downto 2)`, `r.f`): a copy read when the call starts and
                // again each time it resumes (signals change only while it waits); for an out/inout formal
                // an assignment to it drives that part of the actual (C3).
                if (formals[i].Mode != ParameterMode.In)
                    _partTargets[i] = AssignmentTarget.Resolve(actual, _variables)
                        ?? throw new ParserException(
                            $"the actual of {formals[i].Mode.ToString().ToLowerInvariant()} signal formal \"{formals[i].Name}\" of \"{ProcedureName}\" must be a signal or a part of one (\"{actual}\" is neither)", _line, 0, actual);
                _valueActuals[i] = ExpressionCompiler.Compile(actual, _variables, _line, formals[i].AggregateShape);
                refreshed.Add((i, _valueActuals[i]!));
                continue;
            }
            _actualObjects[i] = obj;
            _valueActuals[i] = ExpressionCompiler.Compile(actual, _variables, _line, formals[i].AggregateShape);
            if (formals[i].Mode is ParameterMode.Out or ParameterMode.InOut && AssignmentTarget.Resolve(actual, _variables) is { } target)
                copyOut.Add((i, target));
        }
        _copyOut = [.. copyOut];
        _refreshed = [.. refreshed];
        // Compiled now when the shapes are known (else per call shape, and checked now with the declared
        // formals): a body that does not compile is an analysis error (v3.2.4 E).
        if (!NeedsRuntimeShape()) _body = SubprogramBody.For(definition, i => FormalFor(i, null), _variables);
        else SubprogramBody.ForAnalysis(definition, _variables);
    }

    /// <summary>True when the statement at <paramref name="streamer"/> calls a declared procedure.</summary>
    /// <param name="streamer">The token stream, on the statement's first token.</param>
    /// <param name="variables">The objects in scope.</param>
    public static bool IsProcedureCall(TokenStream streamer, HashSet<Variable> variables)
    {
        if (streamer.Current?.Type != IDENTIFIERS) return false;
        string name = streamer.Current.Value;
        return FunctionRegistry.Instance.Get(name) is { IsFunction: false };
    }
}
