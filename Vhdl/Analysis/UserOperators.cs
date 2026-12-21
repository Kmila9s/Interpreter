using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// User-declared operators (C24b): in a compiled expression, an operator whose operands are of a record
/// type with a <c>function "op"</c> declared for it (<c>a + b</c> on <c>complex</c>) becomes a call of that
/// function with the operands (<see cref="OverloadResolution.ResolveOperator"/>). Before, the predefined
/// operator ran on the records' stored bits, a wrong value without a word.
/// </summary>
internal static class UserOperators
{
    /// <summary><paramref name="postfix"/> with each operator that has a user declaration for its operands replaced by its call.</summary>
    public static object[] Apply(object[] postfix, AnalysisScope scope, int line)
    {
        var packages = scope.Design.Packages;
        if (!postfix.Any(p => p is Operator op && packages.Overloads(Name(op)).Count > 0)) return postfix;
        var output = new List<object>(postfix.Length);
        var starts = new Stack<int>();   // where each operand on the evaluation stack starts in output
        foreach (var item in postfix)
        {
            if (item is not Operator op)
            {
                starts.Push(output.Count);
                output.Add(item);
                continue;
            }
            int arity = op.IsUnary ? 1 : 2;
            if (starts.Count < arity) return postfix;   // malformed: the evaluator reports it
            var bounds = new int[arity];
            for (int i = arity - 1; i >= 0; i--) bounds[i] = starts.Pop();
            var operands = new Ir.IrExpr[arity];
            for (int i = 0; i < arity; i++)
            {
                int end = i + 1 < arity ? bounds[i + 1] : output.Count;
                var items = output.GetRange(bounds[i], end - bounds[i]);
                operands[i] = new VhdlExpr([.. items], string.Join(" ", items), line, packages);
            }
            starts.Push(bounds[0]);
            // A sign is the binary operator over a zero (ExpressionCompiler.WithUnarySigns): `-a` is the unary "-" of a.
            if (arity == 2 && operands[0].Postfix is [SignZero])
                operands = [operands[1]];
            if (OverloadResolution.ResolveOperator(scope, Name(op), operands, line) is { } function)
            {
                output.RemoveRange(bounds[0], output.Count - bounds[0]);
                output.Add(new DeferredUserFunction(function, operands, scope, line));
            }
            else output.Add(op);
        }
        return [.. output];
    }

    // The name a user operator is declared with: the operator symbol in quotes (`"+"`, `"and"`).
    private static string Name(Operator op) => $"\"{op.OperatorName}\"";
}
