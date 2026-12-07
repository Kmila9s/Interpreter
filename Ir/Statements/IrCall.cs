using Interpreter.Ir.Expressions;
using Interpreter.Ir.Vhdl;
using Interpreter.Models;
using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>A procedure call: its body runs in a fresh activation (formals, locals, copy-out).</summary>
public sealed class IrCall(ProcedureCallStatement call) : IrStatement
{
    /// <summary>The compiled call (association list and binder).</summary>
    internal ProcedureCallStatement Call { get; } = call;

    /// <summary>The called procedure's name, as written.</summary>
    public string Name => Call.ProcedureName;

    /// <summary>
    /// The procedure's body as described for this call (with its actuals' shapes), or null when it
    /// has none (declared only, a library procedure) or an actual's shape is known only while running.
    /// </summary>
    public IrSubprogram? Callee => Call.DescribedBody?.View(BoundScope);

    /// <summary>The arguments: one per formal in declaration order when the procedure is known, else the actuals as written.</summary>
    public IReadOnlyList<IrArgument> Arguments
    {
        get
        {
            var scope = BoundScope;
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
    }

    /// <summary>True when the procedure waits, directly or through the procedures it calls (LRM wait rules, v3.2.4 E).</summary>
    public bool MayWait => VhdlWaitRules.FirstWait([this]) is not null;

    /// <inheritdoc />
    public override string Text => Call.Arguments.Count == 0 ? Name : $"{Name}({string.Join(", ", Call.Arguments)})";

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrNode> Nodes() => Arguments.Select(a => a.Actual.Value).OfType<IrNode>();

    /// <summary>What the call reads: the actuals of its <c>in</c> and <c>inout</c> formals (LRM 11.4; v3.2.5 D6).</summary>
    internal override IEnumerable<object> ReadItems => Call.InputReads ?? [];

    internal override Flow Execute(Executor x)
    {
        // A procedure without a body (known only by its signature) does nothing.
        if (Call.Activate(x.Context) is { } activation) x.PushCall(activation, Call.SourceLine);
        return Flow.Next;
    }
}
