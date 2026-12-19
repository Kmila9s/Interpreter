using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;

namespace Interpreter.Ir;

/// <summary>
/// The one walk over IR bodies and expression trees (v3.2.4 D): every reader that needs all the
/// statements, expressions or writes of a body goes through it, instead of each keeping its own
/// recursion over the parse tree.
/// </summary>
public static class IrWalk
{
    /// <summary>Every statement of <paramref name="body"/> and of its nested blocks, in source order (a statement before its nested ones).</summary>
    public static IEnumerable<IrStatement> Descendants(IEnumerable<IrStatement> body)
    {
        foreach (var statement in body)
        {
            yield return statement;
            foreach (var block in statement.Blocks)
                foreach (var nested in Descendants(block))
                    yield return nested;
        }
    }

    /// <summary>The statement's own expression trees (conditions, values, selectors, bounds, actuals), not its nested statements'.</summary>
    public static IEnumerable<IrNode> Expressions(IrStatement statement) => statement.Nodes();

    /// <summary>Every node of <paramref name="root"/>, the node before its children.</summary>
    public static IEnumerable<IrNode> Nodes(IrNode root)
    {
        yield return root;
        foreach (var child in root.Children)
            foreach (var node in Nodes(child))
                yield return node;
    }

    /// <summary>Every assignment of <paramref name="body"/> and its nested blocks.</summary>
    public static IEnumerable<IrAssign> Writes(IEnumerable<IrStatement> body) => Descendants(body).OfType<IrAssign>();
}

/// <summary>
/// Binds the statements of a described body to their scope (v3.2.4 D): each statement and its
/// public expressions learn where their objects resolve, and <c>for</c> loop parameters are
/// declared. O(statements); builds no expression trees.
/// </summary>
internal static class IrBind
{
    /// <summary>Binds <paramref name="body"/> (and its nested blocks) to <paramref name="scope"/>.</summary>
    public static void Body(IEnumerable<IrStatement> body, IrScope scope)
    {
        foreach (var statement in IrWalk.Descendants(body))
        {
            statement.Scope ??= scope;
            if (statement is IrLoop { Range.LoopVar: { } parameter })
                scope.Declare(parameter, v => Interpreter.Vhdl.Lowering.VhdlTypes.SignalOf(v, IrObjectKind.LoopParameter));
            foreach (var expression in statement.OwnExpressions) expression.BindScope(scope);
        }
    }
}
