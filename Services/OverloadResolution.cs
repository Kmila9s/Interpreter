using Interpreter.Models;
using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Services;

/// <summary>
/// G110 (v3.2.5): which of the functions declared with one name a call means — the one whose
/// parameter types match the static types of the actuals, as GHDL resolves an overloaded name
/// (LRM 12.5). A name declared once is that function; no match or more than one is an analysis
/// error that lists the candidates.
/// </summary>
internal static class OverloadResolution
{
    /// <summary>The function <paramref name="name"/> called with <paramref name="actuals"/> means; null when it is not declared.</summary>
    /// <exception cref="ParserException">No overload takes the actuals, or more than one does.</exception>
    public static FunctionDefinition? Resolve(string name, IReadOnlyList<string> actuals, HashSet<Variable> scope, int line)
    {
        var candidates = PackageRegistry.Instance.Overloads(name);
        if (candidates.Count <= 1 || actuals.Any(a => a.Contains("=>", StringComparison.Ordinal)))
            return PackageRegistry.Instance.GetFunction(name);
        var kinds = actuals.Select(a => KindOf(ExpressionCompiler.Compile(a, scope, line))).ToList();
        var matches = candidates.Where(c => Accepts(c, kinds)).ToList();
        if (matches.Count == 1) return matches[0];
        string call = $"{name}({string.Join(", ", kinds.Select(Show))})";
        string list = string.Join("; ", candidates.Select(c => c.GetSignature()));
        throw new OverloadException(matches.Count == 0
            ? $"no function \"{name}\" takes the actuals of {call}; declared: {list}"
            : $"the call {call} is ambiguous: {string.Join("; ", matches.Select(c => c.GetSignature()))}", line, 0, name);
    }

    /// <summary>An overloaded name no declaration (or more than one) matches: the design's analysis error.</summary>
    internal sealed class OverloadException(string message, int line, int column, string context)
        : ParserException(message, line, column, context);

    private enum Kind { Unknown, Integer, Real, Vector, Logic, Boolean, Text }

    private static string Show(Kind k) => k switch
    {
        Kind.Vector => "a vector",
        Kind.Logic => "a std_logic",
        Kind.Integer => "an integer",
        Kind.Real => "a real",
        Kind.Boolean => "a boolean",
        Kind.Text => "a string",
        _ => "an expression of unknown type",
    };

    private static bool Accepts(FunctionDefinition f, IReadOnlyList<Kind> kinds)
    {
        if (kinds.Count > f.Parameters.Count || f.Parameters.Skip(kinds.Count).Any(p => p.DefaultValue is null)) return false;
        for (int i = 0; i < kinds.Count; i++)
            if (kinds[i] != Kind.Unknown && OfType(f.Parameters[i].Type, f.Parameters[i].TypeMark) is var k && k != Kind.Unknown && k != kinds[i])
                return false;
        return true;
    }

    private static Kind OfType(DATATYPES type, string? mark) => type switch
    {
        DATATYPES.INTEGER or DATATYPES.NATURAL => PhysicalTime.IsTimeMark(mark) ? Kind.Unknown : Kind.Integer,
        DATATYPES.STD_LOGIC_VECTOR => Kind.Vector,
        DATATYPES.STD_LOGIC or DATATYPES.BIT => Kind.Logic,
        DATATYPES.BOOLEAN => Kind.Boolean,
        DATATYPES.STRING => Kind.Text,
        _ => Kind.Unknown,
    };

    // The static type of a compiled actual: an operand's own type; a comparison is a boolean;
    // another operator gives its first operand's type.
    private static Kind KindOf(Ir.IrExpr expr)
    {
        if (expr.Postfix.Length == 0) return Kind.Unknown;
        if (expr.Postfix[^1] is Operator { OperatorType: OperatorType.COMPARATION }) return Kind.Boolean;
        return expr.Postfix[0] switch
        {
            Variable v => v.Name.StartsWith("Literal", StringComparison.Ordinal) && v.Type == DATATYPES.INTEGER && v.Value is double ? Kind.Real : OfType(v.Type, v.TypeMark),
            int or long => Kind.Integer,
            double => Kind.Real,
            DeferredUserFunction u => OfType(u.ReturnType, null),
            DeferredFunction f => OfType(f.ResultType, null),
            DeferredIndex d => d.IsSlice || d.Source.ElementSize > 1 ? Kind.Vector : Kind.Logic,
            DynamicIndex => Kind.Logic,
            string s when HdlLiteral.TryBits(s, out string bits) => bits.Length == 1 && s.StartsWith('\'') ? Kind.Logic : Kind.Vector,
            _ => Kind.Unknown,
        };
    }
}
