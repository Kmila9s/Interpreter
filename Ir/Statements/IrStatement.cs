using Interpreter.Ir.Expressions;
using Interpreter.Engine.Execution;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Ir.Statements;

/// <summary>
/// One statement of a process or subprogram body in the language-neutral IR (v3.2.3). A
/// front-end lowers its parse tree to these; the engine runs them through one executor,
/// each statement running itself (no dispatch by type in the engine). Since v3.2.4 each one
/// also describes itself for readers (synthesis, resources, flow diagrams): its text, its parts
/// as expression trees and a visitor; the descriptions are built on demand, never while simulating.
/// </summary>
public abstract class IrStatement
{
    /// <summary>1-based source line (0 when unknown).</summary>
    public int SourceLine { get; init; }

    /// <summary>The statement as written, in one line (labels, diagrams, diagnostics).</summary>
    public abstract string Text { get; }

    /// <summary>Dispatches to <paramref name="visitor"/>'s method for this statement type.</summary>
    public abstract T Accept<T>(IIrStatementVisitor<T> visitor);

    /// <summary>
    /// Where the statement's objects resolve (its design or subprogram), set when that is
    /// described (<see cref="IrBind"/>); null for a statement outside a described body.
    /// </summary>
    internal IrScope? Scope { get; set; }

    /// <summary>The scope, or an error naming the statement when it was not described.</summary>
    private protected IrScope BoundScope => Scope
        ?? throw new InvalidOperationException(
            $"internal: the statement \"{Text}\" (line {SourceLine}) is not part of a described design or subprogram");

    /// <summary>The nested statement lists (branches, loop bodies), in source order.</summary>
    internal virtual IEnumerable<IReadOnlyList<IrStatement>> Blocks => [];

    /// <summary>The public compiled expressions of the statement (bound to its scope when it is described).</summary>
    internal virtual IEnumerable<IrExpr> OwnExpressions => [];

    /// <summary>
    /// What the statement itself reads (not its nested statements): objects and compiled expressions,
    /// walked by the front-end (VhdlReads) for an implicit sensitivity (v3.2.5 D6). Its own expressions by default.
    /// </summary>
    internal virtual IEnumerable<object> ReadItems => OwnExpressions;

    /// <summary>The statement's own expression trees (not those of nested statements), in source order.</summary>
    internal abstract IEnumerable<IrNode> Nodes();

    /// <summary>Runs the statement: it may push frames on <paramref name="x"/> and says how control goes on.</summary>
    internal abstract Flow Execute(Executor x);
}

/// <summary>A reader of IR statements: one method per statement type.</summary>
public interface IIrStatementVisitor<out T>
{
    /// <summary>An assignment.</summary>
    T Visit(IrAssign statement);
    /// <summary><c>if</c>.</summary>
    T Visit(IrIf statement);
    /// <summary><c>case</c>.</summary>
    T Visit(IrCase statement);
    /// <summary>A loop.</summary>
    T Visit(IrLoop statement);
    /// <summary><c>exit</c>/<c>next</c>.</summary>
    T Visit(IrLoopControl statement);
    /// <summary><c>wait</c>.</summary>
    T Visit(IrWait statement);
    /// <summary>A procedure call.</summary>
    T Visit(IrCall statement);
    /// <summary>A one-step action (<c>null</c>, <c>report</c>, <c>assert</c>, textio, <c>std.env.stop</c>).</summary>
    T Visit(IrAction statement);
    /// <summary><c>return</c>.</summary>
    T Visit(IrReturn statement);
}
