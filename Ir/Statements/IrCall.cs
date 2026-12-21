using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;

namespace Interpreter.Ir.Statements;

/// <summary>
/// A procedure call as the front-end binds, enters and describes it (v3.3.1 F): the association of actuals to formals and
/// the activation it pushes are the front-end's; the IR's statement only runs it.
/// </summary>
internal interface IIrProcedureCall
{
    /// <summary>The called procedure's name, as written.</summary>
    string Name { get; }
    /// <summary>The procedure's body as described for this call, or null.</summary>
    IrSubprogram? Callee(IrScope scope);
    /// <summary>The arguments, described in <paramref name="scope"/>.</summary>
    IReadOnlyList<IrArgument> Arguments(IrScope scope);
    /// <summary>True when the procedure waits, directly or through the procedures it calls.</summary>
    bool MayWait(IrCall statement);
    /// <summary>The call as written.</summary>
    string Text { get; }
    /// <summary>What the call reads: the actuals of its <c>in</c> and <c>inout</c> formals.</summary>
    IEnumerable<object> ReadItems { get; }
    /// <summary>Binds the actuals and enters the body (nothing when the procedure has none).</summary>
    void Enter(Executor x, int line);
}

/// <summary>A procedure call: its body runs in a fresh activation (formals, locals, copy-out).</summary>
public sealed class IrCall : IrStatement
{
    /// <summary>A call the front-end binds and enters (<see cref="IIrProcedureCall"/>).</summary>
    internal IrCall(IIrProcedureCall procedure) => Procedure = procedure;

    /// <summary>The front-end's call.</summary>
    internal IIrProcedureCall Procedure { get; }

    /// <summary>The called procedure's name, as written.</summary>
    public string Name => Procedure.Name;

    /// <summary>
    /// The procedure's body as described for this call (with its actuals' shapes), or null when it
    /// has none (declared only, a library procedure) or an actual's shape is known only while running.
    /// </summary>
    public IrSubprogram? Callee => Procedure.Callee(BoundScope);

    /// <summary>The arguments: one per formal in declaration order when the procedure is known, else the actuals as written.</summary>
    public IReadOnlyList<IrArgument> Arguments => Procedure.Arguments(BoundScope);

    /// <summary>True when the procedure waits, directly or through the procedures it calls (LRM wait rules, v3.2.4 E).</summary>
    public bool MayWait => Procedure.MayWait(this);

    /// <inheritdoc />
    public override string Text => Procedure.Text;

    /// <inheritdoc />
    public override T Accept<T>(IIrStatementVisitor<T> visitor) => visitor.Visit(this);

    internal override IEnumerable<IrNode> Nodes() => Arguments.Select(a => a.Actual.Value).OfType<IrNode>();

    /// <summary>What the call reads: the actuals of its <c>in</c> and <c>inout</c> formals (LRM 11.4; v3.2.5 D6).</summary>
    internal override IEnumerable<object> ReadItems => Procedure.ReadItems;

    internal override Flow Execute(Executor x)
    {
        Procedure.Enter(x, SourceLine);
        return Flow.Next;
    }
}
