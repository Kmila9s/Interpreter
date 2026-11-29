using Interpreter.Interfaces;
using Interpreter.Repositories;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using Constants = Parser.Models.Constants;

namespace Interpreter.Models;

/// <summary>
/// A function's or procedure's body, compiled once per shape of its unconstrained formals
/// (v3.2.2) against <i>slots</i>: one object per formal, per local and per <c>for</c>
/// parameter of the body. The compiled statements read and write the slots; each call runs
/// with its own <see cref="Activation"/>, whose cells the slots forward to
/// (<see cref="Variable.BindCell"/>) — so a call never re-parses text, recursion has a frame
/// per level, and two processes inside the same procedure keep their own values.
/// </summary>
public sealed class SubprogramBody
{
    /// <summary>The subprogram.</summary>
    public FunctionDefinition Definition { get; }

    /// <summary>The compiled statements.</summary>
    public List<object> Tasks { get; private set; } = [];

    /// <summary>One slot per formal, in declaration order.</summary>
    public IReadOnlyList<Variable> Formals => _formals;
    private readonly Variable[] _formals;

    /// <summary>One slot per declared local (variables and constants).</summary>
    internal Variable[] Locals { get; }

    /// <summary>One slot per <c>for</c> loop parameter of the body.</summary>
    internal Variable[] Loops { get; private set; } = [];

    private SubprogramBody(FunctionDefinition definition, Variable[] formals, Variable[] locals)
    {
        Definition = definition;
        _formals = formals;
        Locals = locals;
    }

    /// <summary>
    /// The body of <paramref name="definition"/> for the formals <paramref name="formal"/> makes
    /// (index → the formal shaped for this call), compiled on first use with the objects of
    /// <paramref name="outer"/> visible to it.
    /// </summary>
    internal static SubprogramBody For(FunctionDefinition definition, Func<int, Variable> formal, HashSet<Variable> outer)
    {
        var parameters = definition.Parameters;
        var shaped = new Variable?[parameters.Count];
        var key = new System.Text.StringBuilder();
        for (int i = 0; i < parameters.Count; i++)
        {
            if (!parameters[i].IsUnconstrained) continue;
            shaped[i] = formal(i);
            key.Append(i).Append('=').Append(ParameterDefinition.ShapeKey(shaped[i]!)).Append(';');
        }
        string shapeKey = key.ToString();
        if (definition.Bodies.TryGetValue(shapeKey, out var body)) return body;

        Parser.Services.ParseProfile.RecordCompile();
        var formals = new Variable[parameters.Count];
        for (int i = 0; i < formals.Length; i++) formals[i] = shaped[i] ?? formal(i);
        var locals = definition.LocalVariables.Select(Writable).ToArray();
        body = new SubprogramBody(definition, formals, locals);
        // Registered before its statements are read: a recursive call in them finds it.
        definition.Bodies[shapeKey] = body;

        HashSet<Variable> scope = [.. formals, .. locals];
        scope.UnionWith(outer); // the formals and locals hide outer objects of the same name
        var lines = (definition.BodyLines ?? []).Concat(string.IsNullOrEmpty(definition.BodyRaw) ? [] : definition.BodyRaw.Split('\n'));
        try
        {
            body.Tasks = ParseStatements(TokenStream.FromLines(lines), scope);
        }
        catch
        {
            definition.Bodies.Remove(shapeKey); // not a body: the next call reports the error again
            throw;
        }
        body.Loops = [.. LoopParameters(body.Tasks)];
        body.SlotArray = [.. formals, .. locals, .. body.Loops];
        return body;
    }

    /// <summary>
    /// <see cref="For"/>, or null when the body does not compile: the call compiles it again
    /// when it runs and reports the error then, as before v3.2.2.
    /// </summary>
    internal static SubprogramBody? TryFor(FunctionDefinition definition, Func<int, Variable> formal, HashSet<Variable> outer)
    {
        try { return For(definition, formal, outer); }
        catch (Exception e) when (e is not SimulationRuntimeException) { return null; }
    }

    /// <summary>The statements of a subprogram body read from <paramref name="streamer"/> against <paramref name="scope"/>.</summary>
    public static List<object> ParseStatements(TokenStream streamer, HashSet<Variable> scope)
    {
        List<object> tasks = [];
        new SequentialStatementReader(streamer, scope, SequentialBody.Subprogram).ReadToEnd(tasks);
        return tasks;
    }

    /// <summary>The slots, in the order of an activation's cells: formals, locals, loop parameters.</summary>
    internal Variable[] SlotArray { get; private set; } = [];

    /// <summary>
    /// Runs the statements now, writing immediately (a function, or a procedure called from a
    /// function body): the value of the <c>return</c> that ends it, or null.
    /// </summary>
    public object? RunSync()
    {
        try
        {
            foreach (var task in Tasks)
            {
                if (task is Operation operation) operation.Execute();
                else if (task is ISControl control) control.ExecuteAsync().GetAwaiter().GetResult();
            }
            return null;
        }
        catch (ReturnException returned)
        {
            return returned.Value;
        }
    }

    /// <summary>A writable per-call copy of a declared local (its shape and initial value).</summary>
    internal static Variable Writable(Variable declared)
    {
        var copy = declared.CloneShaped();
        copy.PortType = Constants.PortType.OUT;
        return copy;
    }

    private static IEnumerable<Variable> LoopParameters(IEnumerable<object> tasks)
    {
        foreach (var task in tasks)
        {
            var (loop, nested) = task switch
            {
                ForLoopStructure f => (f.LoopVar, f.Tasks),
                WhileLoopStructure w => (null, w.Tasks),
                SimpleLoopStructure s => (null, s.Tasks),
                IfStructure i => (null, i.Branches.SelectMany(b => b.Tasks).ToList()),
                CaseStructure c => (null, c.Branches.SelectMany(b => b.Tasks).ToList()),
                _ => ((Variable?)null, (List<object>?)null),
            };
            if (loop is not null) yield return loop;
            if (nested is not null)
                foreach (var inner in LoopParameters(nested)) yield return inner;
        }
    }
}
