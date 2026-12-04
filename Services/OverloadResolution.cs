using Interpreter.Models;
using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Services;

/// <summary>
/// G110 (v3.2.5): which of the functions declared with one name a call means — the one whose
/// parameter types match the static types of the actuals, as GHDL resolves an overloaded name
/// (LRM 12.5). A name declared once is that function. No match, or more than one, is what GHDL
/// rejects; by rule 26 Kmila still runs the call with the last declared candidate of the call's
/// arity and says so (an error for the strict validator).
/// </summary>
internal static class OverloadResolution
{
    /// <summary>The function <paramref name="name"/> called with <paramref name="actuals"/> means; null when it is not declared.</summary>
    public static FunctionDefinition? Resolve(string name, IReadOnlyList<string> actuals, HashSet<Variable> scope, int line)
    {
        var candidates = PackageRegistry.Instance.Overloads(name);
        if (candidates.Count <= 1 || actuals.Any(a => a.Contains("=>", StringComparison.Ordinal)))
            return PackageRegistry.Instance.GetFunction(name);
        var kinds = actuals.Select(a => KindOf(ExpressionCompiler.Compile(a, scope, line))).ToList();
        var matches = candidates.Where(c => Accepts(c, kinds)).ToList();
        if (matches.Count == 1) return matches[0];
        string call = $"{name}({string.Join(", ", kinds.Select(k => k.Show))})";
        var pool = matches.Count > 1 ? matches : candidates.Where(c => c.Parameters.Count == kinds.Count).ToList();
        var chosen = (pool.Count > 0 ? pool : candidates)[^1];
        string list = string.Join("; ", (matches.Count > 1 ? matches : candidates).Select(c => c.GetSignature()));
        SkipDiagnosticLog.Instance.AddConformance("GHDL-OVERLOAD", name,
            matches.Count == 0 ? $"no overloaded function found matching \"{name}\" for {call}" : $"can't resolve overload for {call}",
            $"runs {chosen.GetSignature()} (declared: {list})", line);
        return chosen;
    }

    /// <summary>
    /// The user-declared operator <c>"op"</c> (<paramref name="name"/>, quotes included) whose formals are of the
    /// record types of <paramref name="operands"/> (C24b: <c>function "+" (l, r : complex)</c>), or null — then the
    /// predefined operator applies. Only a record operand selects a user operator: the predefined operators of
    /// the scalar and vector types stay the ones Kmila evaluates.
    /// </summary>
    public static FunctionDefinition? ResolveOperator(string name, IReadOnlyList<Ir.IrExpr> operands)
    {
        var candidates = PackageRegistry.Instance.Overloads(name);
        if (candidates.Count == 0) return null;
        var kinds = operands.Select(KindOf).ToList();
        if (!kinds.Any(k => k.Kind == Kind.Record)) return null;
        var matches = candidates.Where(c => c.Parameters.Count == kinds.Count && Accepts(c, kinds)
            && c.Parameters.Select((p, i) => OfParameter(p).Kind != Kind.Record || kinds[i].Kind == Kind.Record).All(ok => ok)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private enum Kind { Unknown, Integer, Real, Vector, Logic, Boolean, Text, Record }

    /// <summary>A static type as far as overloads tell them apart; a record carries its type name.</summary>
    private readonly record struct Static(Kind Kind, string? Record = null)
    {
        public static readonly Static Unknown = new(Kind.Unknown);

        public string Show => Kind switch
        {
            Kind.Vector => "a vector",
            Kind.Logic => "a std_logic",
            Kind.Integer => "an integer",
            Kind.Real => "a real",
            Kind.Boolean => "a boolean",
            Kind.Text => "a string",
            Kind.Record => $"a record {Record}",
            _ => "an expression of unknown type",
        };

        public bool Excludes(Static other) =>
            Kind != Kind.Unknown && other.Kind != Kind.Unknown
            && (Kind != other.Kind || (Kind == Kind.Record && !string.Equals(Record, other.Record, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool Accepts(FunctionDefinition f, IReadOnlyList<Static> kinds)
    {
        if (kinds.Count > f.Parameters.Count || f.Parameters.Skip(kinds.Count).Any(p => p.DefaultValue is null)) return false;
        for (int i = 0; i < kinds.Count; i++)
            if (OfParameter(f.Parameters[i]).Excludes(kinds[i])) return false;
        return true;
    }

    // A parameter of a record type (G135): its record name; otherwise its scalar or vector kind.
    private static Static OfParameter(ParameterDefinition p) =>
        p.CustomTypeName is { } named && PackageRegistry.Instance.LookupType(named) is { Kind: TypeKind.Record }
            ? new Static(Kind.Record, named)
            : new Static(OfType(p.Type, p.TypeMark));

    // An object's static type: a record (it has a field layout) by its type name.
    private static Static OfObject(Variable v) =>
        v.Layout is not null && v.CustomTypeName is { } named ? new Static(Kind.Record, named) : new Static(OfType(v.Type, v.TypeMark));

    private static Kind OfType(DATATYPES type, string? mark) => type switch
    {
        DATATYPES.INTEGER or DATATYPES.NATURAL => PhysicalTime.IsTimeMark(mark) ? Kind.Unknown
            : string.Equals(mark, "real", StringComparison.OrdinalIgnoreCase) ? Kind.Real : Kind.Integer,
        DATATYPES.STD_LOGIC_VECTOR => Kind.Vector,
        DATATYPES.STD_LOGIC or DATATYPES.BIT => Kind.Logic,
        DATATYPES.BOOLEAN => Kind.Boolean,
        DATATYPES.STRING => Kind.Text,
        _ => Kind.Unknown,
    };

    // The static type of a compiled actual: an operand's own type; a comparison is a boolean;
    // another operator gives its first operand's type.
    private static Static KindOf(Ir.IrExpr expr)
    {
        if (expr.Postfix.Length == 0) return Static.Unknown;
        if (expr.Postfix[^1] is Operator { OperatorType: OperatorType.COMPARATION }) return new(Kind.Boolean);
        return expr.Postfix[0] switch
        {
            Variable v => v.Name.StartsWith("Literal", StringComparison.Ordinal) && v.Type is DATATYPES.INTEGER or DATATYPES.NATURAL
                && (v.Value is double || v.Value is string t && Operator.IsRealText(t)) ? new(Kind.Real) : OfObject(v),
            int or long => new(Kind.Integer),
            double => new(Kind.Real),
            // A function returning a record (`twice(b) + a`, C24b): that record type.
            DeferredUserFunction u => u.Definition?.CustomReturnTypeName is { } returned
                && PackageRegistry.Instance.LookupType(returned) is { Kind: TypeKind.Record }
                ? new(Kind.Record, returned) : new(OfType(u.ReturnType, u.Definition?.ReturnTypeMark)),   // `log(x)` returns real
            DeferredFunction f => new(OfType(f.ResultType, null)),
            DeferredIndex d => new(d.IsSlice || d.Source.ElementSize > 1 ? Kind.Vector : Kind.Logic),
            DynamicIndex => new(Kind.Logic),
            FieldRead r when r.Path.StaticFieldKind is FieldKind.Real => new(Kind.Real),   // `ztemp.re` of a complex (C24b)
            FieldRead r when r.Path.StaticShape is { } field => OfObject(field), // `a.re` (G135)
            TypeAttribute t => new(t.ScalarKind switch { "real" => Kind.Real, "integer" => Kind.Integer, _ => Kind.Unknown }), // `REAL'HIGH` (C24b)
            string s when HdlLiteral.TryBits(s, out string bits) => new(bits.Length == 1 && s.StartsWith('\'') ? Kind.Logic : Kind.Vector),
            _ => Static.Unknown,
        };
    }
}
