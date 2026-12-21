using System.Globalization;
using Parser.Models;
using Parser.Repositories;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Readers;
using Constants = Parser.Models.Constants;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// A function's or procedure's body, compiled once (v3.2.5 D7) against <i>slots</i>: one object
/// per formal, per local and per <c>for</c> parameter of the body. The compiled statements read and
/// write the slots; each call runs with its own <see cref="Activation"/>, where each slot finds its
/// cell (<see cref="Variable.SlotOwner"/>) — so a call never re-parses text, recursion has a frame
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

    /// <summary>
    /// The locals whose index range is written with the parameters (<see cref="Variable.CallRange"/>):
    /// the local's index and its bounds, compiled once against the body's slots and evaluated when
    /// each call starts (<see cref="Activation.Enter"/>).
    /// </summary>
    /// <summary>
    /// The locals whose range is written with the parameters (<see cref="Variable.CallRange"/>), compiled once: its
    /// bounds, and its direction — fixed, or read at the call (<c>Ascending</c>) for a range copied from another
    /// object (<c>variable r : t (arg'range)</c>, C24b).
    /// </summary>
    internal (int Local, Ir.IrExpr Left, Ir.IrExpr Right, bool Downto, Ir.IrExpr? Ascending)[] LocalRanges { get; private set; } = [];

    /// <summary>The locals whose initial value reads objects (<see cref="Variable.CallInitial"/>), in declaration order, compiled once.</summary>
    internal (int Local, Ir.IrExpr Value)[] LocalInitials { get; private set; } = [];

    /// <summary>The formals whose range each call gives (their actual's, v3.2.5 D7): the activation applies it to their slots.</summary>
    internal int[] PerCallFormals { get; private set; } = [];

    /// <summary>
    /// By slot: true when each call gives the slot its range (a formal whose range is the actual's, a local whose range
    /// reads the parameters), so its shape while a call runs is its cell's (<see cref="Ir.Values.EvalContext.ShapeOf"/>).
    /// </summary>
    internal bool[] ShapedPerCall { get; private set; } = [];

    private SubprogramBody(FunctionDefinition definition, Variable[] formals, Variable[] locals)
    {
        Definition = definition;
        _formals = formals;
        Locals = locals;
    }

    /// <summary>
    /// The body of <paramref name="definition"/>, compiled once (v3.2.5 D7) with its formals as
    /// declared and the objects of <paramref name="outer"/> visible to it: a formal whose range each
    /// call gives (<see cref="ParameterDefinition.RangePerCallIn"/>) is read with the range the call's
    /// activation applies. Its compile errors and its wait rules are the design's errors, as in GHDL,
    /// whether the subprogram is called or not (v3.2.4 E).
    /// </summary>
    internal static SubprogramBody For(FunctionDefinition definition, AnalysisScope outer)
    {
        if (definition.CompiledBody is { } compiled) return compiled;
        var formals = definition.Parameters.Select(p =>
        {
            var formal = p.CreateVariable(outer.Design.Packages);
            formal.FormalRangePerCall = p.RangePerCallIn(outer.Design.Packages);
            return formal;
        }).ToArray();
        return Compile(definition, formals, outer, b => definition.CompiledBody = b, () => definition.CompiledBody = null);
    }

    /// <summary>The first wait this body reaches (searched once by <see cref="Interpreter.Vhdl.Lowering.VhdlWaitRules"/>); null until searched.</summary>
    internal FirstWaitResult? FirstWaitSearch { get; set; }

    /// <summary>A finished wait search: <see cref="Site"/> is null when the body never waits.</summary>
    internal sealed record FirstWaitResult(Interpreter.Vhdl.Lowering.WaitSite? Site);

    /// <summary>
    /// A body of <paramref name="definition"/> for the IR to describe a call (synthesis, flow; never run):
    /// compiled for the shapes <paramref name="formal"/> gives its unconstrained formals, once per shape,
    /// outside the simulation. The simulation runs the single body (<see cref="For"/>).
    /// </summary>
    internal static SubprogramBody Shaped(FunctionDefinition definition, Func<int, Variable> formal, AnalysisScope outer)
    {
        var parameters = definition.Parameters;
        var key = new System.Text.StringBuilder();
        var formals = new Variable[parameters.Count];
        for (int i = 0; i < parameters.Count; i++)
        {
            formals[i] = formal(i);
            if (parameters[i].IsUnconstrained)
                key.Append(i).Append('=').Append(CultureInfo.InvariantCulture, $"{formals[i].Size}:{formals[i].LeftBound}:{formals[i].RightBound}:{formals[i].IsDownto}").Append(';');
        }
        string shape = key.ToString();
        if (definition.ShapedBodies.TryGetValue(shape, out var body)) return body;
        return Compile(definition, formals, outer, b => definition.ShapedBodies[shape] = b, () => definition.ShapedBodies.Remove(shape));
    }

    private static SubprogramBody Compile(FunctionDefinition definition, Variable[] formals, AnalysisScope outer,
        Action<SubprogramBody> register, Action unregister)
    {
        outer.Parser.Profile.RecordCompile();
        var locals = definition.LocalVariables.Select(Writable).ToArray();
        var body = new SubprogramBody(definition, formals, locals);
        register(body);

        // Its notices cite its own file; `t(x)` sees its own subtypes.
        // What it sees is its own region's (v3.2.7 C8): its package, its nested subprograms; not its caller's `use` clauses.
        var scope = outer.With([.. formals, .. locals], definition.Visibility, definition.LocalTypes, definition.SourceFile);
        // The formals and locals hide outer objects of the same name; a package's subprogram sees no caller's objects.
        if (!definition.IsPackageMember) scope.UnionWith(outer);
        try
        {
            // The tokens as read, with their lines: the statements cite the lines the user wrote.
            body.Tasks = ParseStatements(new TokenStream([.. definition.Body]), scope, ReturnShapeOf(definition, scope.Design.Packages));
            body.Statements = Interpreter.Vhdl.Lowering.VhdlStatementLowering.Lower(body.Tasks);
            // R2 (LRM 4.2): a function must not wait, directly or through a procedure it calls. Rule 26:
            // it runs, the wait doing nothing (a function evaluates in one instant), and says so.
            if (definition.IsFunction && Interpreter.Vhdl.Lowering.VhdlWaitRules.FirstWait(body.Statements) is { } site)
                scope.Diagnostics.AddConformance("GHDL-WAIT-IN-FUNCTION", "wait",
                    Interpreter.Vhdl.Lowering.VhdlWaitRules.FunctionWaits(definition.Name, site).Reason,
                    "evaluates the function in one instant: the wait does nothing", site.At.SourceLine, file: definition.SourceFile);
        }
        catch (ParserException e) when (definition.SourceFile is { } file && e.File is null)
        {
            unregister(); // not a body: the next call reports the error again
            throw e.Relocated(file, e.Line); // a body of another file: its lines are that file's
        }
        catch (Parser.Repositories.TokenStream.StreamerException e) when (definition.SourceFile is { } file && e.File is null)
        {
            unregister(); // as above, for a token the grammar did not expect
            throw e.Relocated(file, e.Line);
        }
        catch
        {
            unregister(); // not a body: the next call reports the error again
            throw;
        }
        body.Loops = [.. Ir.IrWalk.Descendants(body.Statements).OfType<Interpreter.Ir.Statements.IrLoop>().Select(Interpreter.Vhdl.Lowering.VhdlForRange.ParameterOf).OfType<Variable>()];
        body.LocalRanges = [.. locals.Select((local, i) => (local, i)).Where(l => l.local.CallRange is not null)
            .Select(l => CompileRange(l.i, l.local.CallRange!, scope, definition))
            .OfType<(int, Ir.IrExpr, Ir.IrExpr, bool, Ir.IrExpr?)>()];
        body.LocalInitials = [.. locals.Select((local, i) => (local, i)).Where(l => l.local.CallInitial is not null)
            .Select(l => (l.i, Interpreter.Vhdl.Analysis.ExpressionCompiler.Compile(l.local.CallInitial!, scope, definition.Body.FirstOrDefault()?.SourceLine ?? 0, l.local)))];
        body.SlotArray = [.. formals, .. locals, .. body.Loops];
        // Each slot reads its value in the current activation of this body (v3.2.5 D7).
        for (int i = 0; i < body.SlotArray.Length; i++) (body.SlotArray[i].SlotOwner, body.SlotArray[i].SlotIndex) = (body, i);
        body.PerCallFormals = [.. formals.Select((f, i) => (f, i)).Where(x => x.f.FormalRangePerCall).Select(x => x.i)];
        body.ShapedPerCall = new bool[body.SlotArray.Length];
        foreach (int f in body.PerCallFormals) body.ShapedPerCall[f] = true;
        foreach (var range in body.LocalRanges) body.ShapedPerCall[formals.Length + range.Local] = true;
        return body;
    }

    /// <summary>The statements of a subprogram body read from <paramref name="streamer"/> against <paramref name="scope"/>.</summary>
    public static List<object> ParseStatements(TokenStream streamer, AnalysisScope scope, Variable? returnShape = null)
    {
        List<object> tasks = [];
        new SequentialStatementReader(streamer, scope, SequentialBody.Subprogram) { ReturnShape = returnShape }.ReadToEnd(tasks);
        return tasks;
    }

    // A function's return type and width as an object (an untyped aggregate returned takes it); null for a procedure.
    // A record return type gives its layout, so `return (a => x, b => '1')` packs by field (C11).
    private static Variable? ReturnShapeOf(FunctionDefinition definition, Interpreter.Vhdl.Analysis.PackageRegistry packages)
    {
        if (!definition.IsFunction) return null;
        if (definition.CustomReturnTypeName is { } named && packages.LookupType(named, definition.Visibility) is { Kind: TypeKind.Record, Layout: { } layout })
            return new Variable("return", string.Empty, Constants.DATATYPES.STD_LOGIC_VECTOR) { Size = layout.Width, Layout = layout, CustomTypeName = named };
        // A constrained array of reals, integers… (`return (x, 0.0, z)`, C24b): its element slots.
        if (definition.CustomReturnTypeName is { } array && packages.LookupType(array, definition.Visibility) is { Kind: TypeKind.Array, IsUnconstrained: false, ElementSize: > 1 } type)
            return type.ShapeArray(new Variable("return", string.Empty, Constants.DATATYPES.STD_LOGIC_VECTOR) { Size = type.TotalSize });
        // An array of logic of the design (ufixed): its type, for the overloads that differ in their result (`return saturate(…)`).
        if (definition.CustomReturnTypeName is { } logic && packages.LookupType(logic, definition.Visibility) is { Kind: TypeKind.Array, ElementSize: <= 1 })
            return new Variable("return", string.Empty, Constants.DATATYPES.STD_LOGIC_VECTOR) { TypeMark = logic.ToLowerInvariant() };
        return definition.ReturnTypeSize > 0
            ? new Variable("return", string.Empty, definition.ReturnType == Constants.DATATYPES.UNKNOWN ? Constants.DATATYPES.STD_LOGIC_VECTOR : definition.ReturnType)
              { Size = definition.ReturnTypeSize }
            : null;
    }

    /// <summary>The body in the IR, run by the executor (v3.2.3).</summary>
    internal IReadOnlyList<Interpreter.Ir.Statements.IrStatement> Statements { get; private set; } = [];

    /// <summary>The slots, in the order of an activation's cells: formals, locals, loop parameters.</summary>
    internal Variable[] SlotArray { get; private set; } = [];

    /// <summary>A writable per-call copy of a declared local (its shape and initial value).</summary>
    // `0 to n - 1` → its bounds compiled against the body's slots; null when it has no direction (kept as declared).
    private static (int, Ir.IrExpr, Ir.IrExpr, bool, Ir.IrExpr?)? CompileRange(int local, string range, AnalysisScope scope, FunctionDefinition definition)
    {
        int line = definition.Body.FirstOrDefault()?.SourceLine ?? 0;
        // The range of another object (`arg'range`, `arg'reverse_range`): its bounds and direction at the call.
        if (Interpreter.Vhdl.Models.RangeAttribute.Match(range) is { } copied)
            return (local, ExpressionCompiler.Compile(copied.Left, scope, line), ExpressionCompiler.Compile(copied.Right, scope, line), true,
                ExpressionCompiler.Compile(copied.Ascending, scope, line));
        var tokens = range.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int depth = 0, dir = -1;
        for (int i = 0; i < tokens.Length && dir < 0; i++)
        {
            if (tokens[i] == "(") depth++;
            else if (tokens[i] == ")") depth--;
            else if (depth == 0 && tokens[i].ToLowerInvariant() is "to" or "downto") dir = i;
        }
        if (dir <= 0 || dir == tokens.Length - 1) return null;
        return (local, ExpressionCompiler.Compile(string.Join(' ', tokens[..dir]), scope, line),
            ExpressionCompiler.Compile(string.Join(' ', tokens[(dir + 1)..]), scope, line),
            tokens[dir].Equals("downto", StringComparison.OrdinalIgnoreCase), null);
    }

    internal static Variable Writable(Variable declared)
    {
        var copy = declared.CloneShaped();
        copy.PortType = Constants.PortType.OUT;
        return copy;
    }

    private Ir.IrSubprogram? _view;

    /// <summary>
    /// This body in the IR (v3.2.4 D): its formals, locals and loop parameters described in a
    /// scope of its own whose parent is <paramref name="caller"/> (the first caller's: a body is
    /// shared by its callers). Built once, on demand; binds the statements, builds no trees.
    /// </summary>
    internal Ir.IrSubprogram View(Ir.IrScope caller)
    {
        if (_view is not null) return _view;
        var scope = new Interpreter.Vhdl.Lowering.VhdlScope(caller);
        var parameters = Definition.Parameters;
        var formals = _formals.Select((f, i) =>
        {
            var mode = Interpreter.Vhdl.Lowering.VhdlTypes.ModeOf(parameters[i].Mode);
            return new Ir.IrParameter(scope.Declare(f, v => Interpreter.Vhdl.Lowering.VhdlTypes.SignalOf(v, Ir.IrObjectKind.Parameter, mode)),
                mode, Interpreter.Vhdl.Lowering.VhdlTypes.ClassOf(parameters[i]));
        }).ToList();
        var locals = Locals.Select(l => scope.Declare(l, v => Interpreter.Vhdl.Lowering.VhdlTypes.SignalOf(v, v.IsConstant ? Ir.IrObjectKind.Constant : Ir.IrObjectKind.Variable))).ToList();
        var loops = Loops.Select(l => scope.Declare(l, v => Interpreter.Vhdl.Lowering.VhdlTypes.SignalOf(v, Ir.IrObjectKind.LoopParameter))).ToList();
        Ir.IrBind.Body(Statements, scope);
        return _view = new Ir.IrSubprogram
        {
            Name = Definition.Name,
            IsFunction = Definition.IsFunction,
            SourceFile = Definition.SourceFile,
            Parameters = formals,
            Locals = locals,
            // As an activation starts them: by local, a range before the initial value it shapes.
            Starts = [.. LocalRanges.Select(r => (r.Local, Order: 0, Start: (Ir.IrLocalStart)new Ir.IrLocalRange(locals[r.Local],
                        r.Left.RootIn(scope), r.Right.RootIn(scope), r.Downto, r.Ascending?.RootIn(scope))))
                .Concat(LocalInitials.Select(i => (i.Local, Order: 1, Start: (Ir.IrLocalStart)new Ir.IrLocalInitial(locals[i.Local], i.Value.RootIn(scope)))))
                .OrderBy(s => s.Local).ThenBy(s => s.Order).Select(s => s.Start)],
            LoopParameters = loops,
            Body = Statements,
            ReturnType = Definition.IsFunction ? Interpreter.Vhdl.Lowering.VhdlTypes.KindOf(Definition.ReturnType) : Ir.IrTypeKind.Unknown,
            ReturnWidth = Definition.IsFunction ? Definition.ReturnTypeSize : 0,
            Scope = scope,
        };
    }

}
