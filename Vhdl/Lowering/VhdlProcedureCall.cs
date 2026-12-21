using Interpreter.Engine.Execution;
using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;
using Interpreter.Vhdl.Readers;

namespace Interpreter.Vhdl.Lowering;

/// <summary>A VHDL procedure call as the IR runs and describes it (v3.3.1 F, <see cref="IIrProcedureCall"/>).</summary>
internal sealed class VhdlProcedureCall(ProcedureCallStatement call) : IIrProcedureCall
{
    /// <summary>The compiled call (association list and binder).</summary>
    public ProcedureCallStatement Call { get; } = call;

    public string Name => Call.ProcedureName;

    public IrSubprogram? Callee(IrScope scope) => Call.DescribedBody?.View(scope);

    public IReadOnlyList<IrArgument> Arguments(IrScope scope)
    {
        if (Call.Definition is not { } definition)
            return [.. Call.Arguments.Select(a => new IrArgument(string.Empty, IrPortMode.In, IrParameterClass.Constant,
                new IrActual(IrActualKind.Expression, a, Value: new IrOpaque(a, $"the procedure \"{Name}\" has no known declaration"))))];
        var arguments = new List<IrArgument>(definition.Parameters.Count);
        for (int i = 0; i < definition.Parameters.Count; i++)
        {
            var formal = definition.Parameters[i];
            string? text = i < Call.BoundActuals.Length ? Call.BoundActuals[i] : null;
            IrActual actual = text is null ? IrActual.Open(string.Empty)
                : Call.ActualObject(i) is { } obj
                    ? new IrActual(IrActualKind.Object, text, scope.Resolve(obj), Call.ActualValue(i)?.RootIn(scope) ?? VhdlExpressionTree.ObjectOf(obj, scope))
                : Call.ActualValue(i) is { } value ? new IrActual(IrActualKind.Expression, text, Value: value.RootIn(scope))
                : new IrActual(IrActualKind.Expression, text, Value: new IrOpaque(text, "the actual did not compile"));
            arguments.Add(new IrArgument(formal.Name, VhdlTypes.ModeOf(formal.Mode), VhdlTypes.ClassOf(formal), actual));
        }
        return arguments;
    }

    public bool MayWait(IrCall statement) => VhdlWaitRules.FirstWait([statement]) is not null;

    public string Text => Call.Arguments.Count == 0 ? Name : $"{Name}({string.Join(", ", Call.Arguments)})";

    public IEnumerable<object> ReadItems => Call.InputReads ?? [];

    // A procedure without a body (known only by its signature) does nothing.
    public void Enter(Executor x, int line)
    {
        if (Call.Activate(x.Context) is { } activation) x.PushCall(activation, line);
    }
}
