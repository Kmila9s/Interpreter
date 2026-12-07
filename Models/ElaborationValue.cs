using Interpreter.Services;
using Parser.Models;

namespace Interpreter.Models;

/// <summary>
/// A value fixed while the design is elaborated (v3.2.4 I): a generate's range or condition, a
/// loop bound known when parsed. Compiled by the one expression compiler and evaluated once; a
/// text that does not compile, does not give a number, or reads a signal, a variable or a port
/// where VHDL needs a static value is an analysis error with its line, never a silent 0.
/// </summary>
internal static class ElaborationValue
{
    /// <summary>The value of <paramref name="text"/> over <paramref name="scope"/>.</summary>
    /// <param name="what">What the value is, for the error (<c>the condition of generate "g"</c>).</param>
    /// <param name="requireStatic">True where VHDL needs a static value (generates): reading an object that changes is an error.</param>
    /// <exception cref="ParserException">The text does not compile, or (with <paramref name="requireStatic"/>) reads an object that changes.</exception>
    public static Variable Of(string text, AnalysisScope scope, int line, string what, bool requireStatic = true) =>
        Of(ExpressionCompiler.Compile(text, scope, line), scope, text, line, what, requireStatic);

    /// <summary><see cref="Of(string, AnalysisScope, int, string, bool)"/> of an expression already compiled from <paramref name="text"/> in <paramref name="scope"/>.</summary>
    public static Variable Of(Ir.IrExpr expression, AnalysisScope scope, string text, int line, string what, bool requireStatic = true) =>
        Checked(expression, scope, text, line, what, requireStatic).EvaluateResult(Ir.Values.EvalContext.Elaboration(scope.Design));

    /// <summary>
    /// <paramref name="expression"/>, after reporting (as GHDL rejects it) a read of an object that changes where
    /// VHDL needs a static value; Kmila elaborates with the value the object has then (rule 26).
    /// </summary>
    private static Ir.IrExpr Checked(Ir.IrExpr expression, AnalysisScope scope, string text, int line, string what, bool requireStatic)
    {
        if (requireStatic && ChangingObject(expression.Postfix) is { } read)
            scope.Diagnostics.AddConformance("GHDL-NOT-STATIC", read.Name,
                $"{what} must be a static expression: '{text}' reads {(read.IsPort ? "port" : "the signal or variable")} \"{read.Name}\" " +
                "(only literals, constants, generics and generate parameters, LRM 11.8)",
                $"elaborates it with the value \"{read.Name}\" has before the simulation starts (its initial value)", line);
        return expression;
    }

    /// <summary>The integer value of <paramref name="text"/> (see <see cref="Of"/>).</summary>
    /// <exception cref="ParserException">Also when the value is not an integer in the 32-bit range.</exception>
    public static int Int(string text, AnalysisScope scope, int line, string what, bool requireStatic = true) =>
        Int(ExpressionCompiler.Compile(text, scope, line), scope, text, line, what, requireStatic);

    /// <summary><see cref="Int(string, AnalysisScope, int, string, bool)"/> of an expression already compiled from <paramref name="text"/> in <paramref name="scope"/>.</summary>
    public static int Int(Ir.IrExpr expression, AnalysisScope scope, string text, int line, string what, bool requireStatic = true)
    {
        var value = Of(expression, scope, text, line, what, requireStatic).Value;
        long? number = HdlLiteral.TryInteger(value, out long parsed) ? parsed : null;
        if (number is not { } n)
            throw new ParserException($"{what}: '{text}' is not an integer (its value is '{value}')", line, 0, text);
        if (n is < int.MinValue or > int.MaxValue)
            throw new ParserException($"{what}: '{text}' is {n}, outside the integer range {int.MinValue} to {int.MaxValue}", line, 0, text);
        return (int)n;
    }

    /// <summary>The truth of <paramref name="text"/> (see <see cref="Of"/>).</summary>
    public static bool Bool(string text, AnalysisScope scope, int line, string what) =>
        Checked(ExpressionCompiler.Compile(text, scope, line), scope, text, line, what, requireStatic: true).Holds(Ir.Values.EvalContext.Elaboration(scope.Design));

    /// <summary>The first object of <paramref name="postfix"/> whose value changes while simulating (a signal, a variable, a port).</summary>
    private static Variable? ChangingObject(IEnumerable<object> postfix)
    {
        foreach (var item in postfix)
        {
            var found = item switch
            {
                Variable { IsConstant: false, IsStub: false } v when v is not (UnresolvedCallResult or StaticAttributeValue) => v,
                Ir.IrExpr nested => ChangingObject(nested.Postfix),
                DeferredFunction call => ChangingObject(call.Arguments.Where(a => a is not string)),
                _ => null,
            };
            if (found is not null) return found;
        }
        return null;
    }
}
