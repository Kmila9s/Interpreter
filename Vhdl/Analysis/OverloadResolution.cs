using Parser.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;
using static Parser.Models.Constants;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// G110 (v3.2.5): which of the functions declared with one name a call means — the one whose
/// parameter types match the static types of the actuals, as GHDL resolves an overloaded name
/// (LRM 12.5). A name declared once is that function. No match, or more than one, is what GHDL
/// rejects; by rule 26 Kmila still runs the call with the last declared candidate of the call's
/// arity and says so (an error for the strict validator).
/// </summary>
internal static class OverloadResolution
{
    /// <summary>
    /// The function <paramref name="name"/> called with <paramref name="actuals"/> means, among those the call sees
    /// (v3.2.7 C8: by region and <c>use</c> clause; of <paramref name="package"/> for a selected name <c>pkg.f</c>);
    /// null when it is not declared. When it sees none, among all of them, and says so (rule 26).
    /// </summary>
    /// <param name="expected">The type the call's value goes to (an assignment's target), which picks among overloads that
    /// differ only in their result (<c>saturate</c> of ufixed and of sfixed, C24b); null when unknown.</param>
    public static FunctionDefinition? Resolve(string name, IReadOnlyList<string> actuals, AnalysisScope scope, int line, Variable? expected = null,
        string? package = null)
    {
        var packages = scope.Design.Packages;
        var candidates = Seen(packages.OverloadTable, name, package, scope, line);
        // A selected name takes only its package's: never another package's function of that name.
        return Resolve(name, candidates, Declared(candidates, package is null ? packages.GetFunction(name) : null), actuals, scope, line, expected);
    }

    /// <summary>The procedure <paramref name="name"/> called with <paramref name="actuals"/> means, among the overloads the call sees (float_pkg's break_number, C24b).</summary>
    public static FunctionDefinition? ResolveProcedure(string name, IReadOnlyList<string> actuals, AnalysisScope scope, int line, string? package = null)
    {
        var functions = scope.Design.Functions;
        var candidates = Seen(functions.OverloadTable, name, package, scope, line).Where(f => !f.IsFunction).ToList();
        return Resolve(name, candidates, Declared(candidates, package is null ? functions.Get(name) : null), actuals, scope, line, null);
    }

    // The overloads of `name` a call sees: of `package` for a selected name; else by visibility, reporting when it sees
    // none (rule 26).
    private static IReadOnlyList<FunctionDefinition> Seen(OverloadTable table, string name, string? package, AnalysisScope scope, int line)
    {
        if (package is not null) return table.OverloadsIn(package, name);
        var seen = table.Overloads(name, scope.Visibility, out bool visible);
        if (!visible) scope.ReportNotVisible(name, line);
        return seen;
    }

    // The subprogram a call takes when the actuals do not decide: the last declared, when the call sees it; else the
    // last the call sees.
    private static FunctionDefinition? Declared(IReadOnlyList<FunctionDefinition> candidates, FunctionDefinition? last) =>
        last is not null && candidates.Contains(last) ? last : candidates.Count > 0 ? candidates[^1] : last;

    private static FunctionDefinition? Resolve(string name, IReadOnlyList<FunctionDefinition> candidates, FunctionDefinition? declared,
        IReadOnlyList<string> actuals, AnalysisScope scope, int line, Variable? expected)
    {
        if (candidates.Count <= 1) return declared;
        var packages = scope.Design.Packages;
        // Named association (`resize(x, left_index => 3, right_index => -4)`, C24b): the overloads with those formals.
        if (actuals.Any(a => a.Contains("=>", StringComparison.Ordinal)))
        {
            var formals = actuals.Where(a => a.Contains("=>", StringComparison.Ordinal)).Select(a => a[..a.IndexOf("=>", StringComparison.Ordinal)].Trim()).ToList();
            var named = candidates.Where(c => c.Parameters.Count >= actuals.Count
                && formals.All(f => c.Parameters.Any(p => p.Name.Equals(f, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (named.Count == 1) return named[0];
            if (named.Count > 1)
            {
                var positional = actuals.TakeWhile(a => !a.Contains("=>", StringComparison.Ordinal))
                    .Select(a => KindOf(packages, ExpressionCompiler.Compile(a, scope, line))).ToList();
                var typed = named.Where(c => positional.Select((k, i) => !OfParameter(packages, c.Parameters[i]).Excludes(k)).All(ok => ok)).ToList();
                if (typed.Count >= 1) return typed[0];
            }
            return declared;
        }
        var kinds = actuals.Select(a => KindOf(packages, ExpressionCompiler.Compile(a, scope, line))).ToList();
        var matches = candidates.Where(c => Accepts(packages, c, kinds)).ToList();
        if (matches.Count == 1) return matches[0];
        if (matches.Count > 1 && expected is not null && Family(packages, expected.CustomTypeName ?? expected.TypeMark) is { } wanted
            && matches.Where(c => Family(packages, c.CustomReturnTypeName ?? c.ReturnTypeMark) == wanted).ToList() is [var byResult])
            return byResult;
        string call = $"{name}({string.Join(", ", kinds.Select(k => k.Show))})";
        var pool = matches.Count > 1 ? matches : candidates.Where(c => c.Parameters.Count == kinds.Count).ToList();
        var chosen = (pool.Count > 0 ? pool : candidates)[^1];
        string list = string.Join("; ", (matches.Count > 1 ? matches : candidates).Select(c => c.GetSignature()));
        scope.Diagnostics.AddConformance("GHDL-OVERLOAD", name,
            matches.Count == 0 ? $"no overloaded function found matching \"{name}\" for {call}" : $"can't resolve overload for {call}",
            $"runs {chosen.GetSignature()} (declared: {list})", line);
        return chosen;
    }

    /// <summary>
    /// True when <paramref name="expr"/> is a real by its static type (v3.3.2 D, H7): what <c>to_string</c> and textio
    /// <c>write</c> render as GHDL renders a real, whatever text its value is kept as.
    /// </summary>
    public static bool IsReal(AnalysisScope scope, Ir.IrExpr expr) => KindOf(scope.Design.Packages, expr).Kind == Kind.Real;

    /// <summary>The one decision of <see cref="ImageKind"/> for an object, by its declared type: a time first, then a real.</summary>
    public static ImageKind ImageKindOf(Variable obj) =>
        PhysicalTime.IsTime(obj) ? ImageKind.Time : VhdlTypes.KindOf(obj) == Ir.IrTypeKind.Real ? ImageKind.Real : ImageKind.Other;

    /// <summary>The one decision of <see cref="ImageKind"/> for an expression (v3.3.3 N6): a time first, then a real.</summary>
    public static ImageKind ImageKindOf(AnalysisScope scope, Ir.IrExpr expr) =>
        IsTime(expr) ? ImageKind.Time : IsReal(scope, expr) ? ImageKind.Real : ImageKind.Other;

    /// <summary>
    /// True when <paramref name="expr"/> is a time by its static type (v3.3.2 D, H8): <c>to_string</c> and textio <c>write</c>
    /// write it with its unit (a time is kept as an integer of fs). Its operands' types through its operators: a time plus,
    /// minus, times or divided by a number is a time; a time divided by a time, a comparison or anything else is not.
    /// </summary>
    public static bool IsTime(Ir.IrExpr expr)
    {
        var stack = new Stack<bool>();
        foreach (var item in expr.Postfix)
        {
            if (item is Operator op)
            {
                if (op.IsUnary) { if (stack.Count == 0) return false; continue; }   // abs t: a time still
                if (stack.Count < 2) return false;
                bool right = stack.Pop(), left = stack.Pop();
                stack.Push(PhysicalTime.ResultOf(op.OperatorName, left, right) == PhysicalTime.OperatorResult.Time);
                continue;
            }
            stack.Push(item switch
            {
                SignZero => false,
                Variable v => PhysicalTime.IsTime(v),
                NowOperand => true,
                Ir.IrExpr nested => IsTime(nested),
                DeferredUserFunction u => PhysicalTime.IsTimeMark(u.Definition?.ReturnTypeMark),
                _ => false,
            });
        }
        return stack.Count == 1 && stack.Pop();
    }

    /// <summary>True when <paramref name="mark"/> is <c>real</c>, a subtype of it or a floating type (H7: a real's <c>T'image</c>).</summary>
    public static bool IsRealMark(AnalysisScope scope, string mark) => Family(scope.Design.Packages, mark) == "real";

    /// <summary>
    /// True when a function <paramref name="name"/> with a body accepts the static types of <paramref name="actuals"/>
    /// (positional): false when only a predefined one can (<c>Is_X(v)</c> on a std_ulogic_vector inside fixed_pkg, whose
    /// own Is_X take ufixed and sfixed; C24b).
    /// </summary>
    public static bool AnyAccepts(string name, IReadOnlyList<string> actuals, AnalysisScope scope, int line)
    {
        var packages = scope.Design.Packages;
        var candidates = packages.Overloads(name, scope.Visibility, out _).Where(f => f.HasBody).ToList();
        if (candidates.Count == 0) return false;
        if (actuals.Any(a => a.Contains("=>", StringComparison.Ordinal))) return true;
        var kinds = actuals.Select(a => KindOf(packages, ExpressionCompiler.Compile(a, scope, line))).ToList();
        return candidates.Any(c => Accepts(packages, c, kinds));
    }

    /// <summary>
    /// The user-declared operator <c>"op"</c> (<paramref name="name"/>, quotes included) whose formals are of the
    /// types of <paramref name="operands"/> (C24b: <c>function "+" (l, r : complex)</c>, <c>"abs" (arg : sfixed)</c>), or
    /// null — then the predefined operator applies. <paramref name="packages"/>: the load's packages. Only an operand of a type of the design (a record, an array of
    /// logic) selects a user operator: the predefined operators of the standard types stay the ones Kmila evaluates.
    /// </summary>
    public static FunctionDefinition? ResolveOperator(AnalysisScope scope, string name, IReadOnlyList<Ir.IrExpr> operands, int line)
    {
        var packages = scope.Design.Packages;
        var candidates = packages.Overloads(name, scope.Visibility, out bool visible);
        if (candidates.Count == 0) return null;
        var kinds = operands.Select(e => KindOf(packages, e)).ToList();
        // A record, or a vector of an array type of the design (ufixed, sfixed: fixed_pkg's "abs", "+", C24b).
        static bool OfDesign(Static k) => k.Kind == Kind.Record
            || k.Kind == Kind.Vector && k.Record is { } family && family is not ("std_logic_vector" or "unsigned" or "signed" or "bit_vector");
        if (!kinds.Any(OfDesign)) return null;
        var matches = candidates.Where(c => c.Parameters.Count == kinds.Count && Accepts(packages, c, kinds)
            && c.Parameters.Select((p, i) => !OfDesign(OfParameter(packages, p)) || OfDesign(kinds[i])).All(ok => ok)).ToList();
        if (matches.Count != 1) return null;
        if (!visible) scope.ReportNotVisible(name, line);
        return matches[0];
    }

    private enum Kind { Unknown, Integer, Real, Vector, Logic, Boolean, Text, Record }

    /// <summary>A static type as far as overloads tell them apart; a record carries its type name.</summary>
    /// <summary>A static type: its kind and, for a record or a vector, its type's name (a vector's family: <see cref="Family"/>).</summary>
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

        // Two records of different types, or two vectors of different families (ufixed, sfixed, unsigned…; C24b),
        // never match; a vector of no known family (a literal) matches any.
        public bool Excludes(Static other) =>
            Kind != Kind.Unknown && other.Kind != Kind.Unknown
            && (Kind != other.Kind
                || Kind == Kind.Record && !string.Equals(Record, other.Record, StringComparison.OrdinalIgnoreCase)
                || Kind == Kind.Vector && Record is not null && other.Record is not null && !string.Equals(Record, other.Record, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Accepts(PackageRegistry packages, FunctionDefinition f, IReadOnlyList<Static> kinds)
    {
        if (kinds.Count > f.Parameters.Count || f.Parameters.Skip(kinds.Count).Any(p => p.DefaultValue is null)) return false;
        for (int i = 0; i < kinds.Count; i++)
            if (OfParameter(packages, f.Parameters[i]).Excludes(kinds[i])) return false;
        return true;
    }

    // A parameter of a record type (G135): its record name; otherwise its scalar or vector kind.
    private static Static OfParameter(PackageRegistry packages, ParameterDefinition p) =>
        p.CustomTypeName is { } named && packages.LookupType(named, p.Visibility) is { Kind: TypeKind.Record }
            ? new Static(Kind.Record, named)
            : OfMarked(packages, p.Type, p.CustomTypeName ?? p.TypeMark);

    // An object's static type: a record (it has a field layout) by its type name.
    private static Static OfObject(PackageRegistry packages, Variable v) =>
        v.Layout is not null && v.CustomTypeName is { } named ? new Static(Kind.Record, named) : OfMarked(packages, v.Type, v.CustomTypeName ?? v.TypeMark);

    // A type by its storage and mark: a vector with its family; an array of logic of the design (ufixed) is a vector too.
    private static Static OfMarked(PackageRegistry packages, DATATYPES type, string? mark)
    {
        // An array of logic of the design (sfixed: stored with its element's type) is a vector whatever its storage.
        var kind = mark is not null && packages.LookupType(mark) is { Kind: TypeKind.Array, ElementSize: <= 1 }
            ? Kind.Vector : OfType(type, mark);
        if (kind == Kind.Unknown && Family(packages, mark) is "signed" or "unsigned" or "std_logic_vector" or "bit_vector")
            kind = Kind.Vector;   // numeric_std's UNRESOLVED_SIGNED
        return kind == Kind.Vector ? new Static(Kind.Vector, Family(packages, mark)) : new Static(kind);
    }

    /// <summary>
    /// The family of a vector type: the type a subtype comes from (<c>ufixed</c> → <c>ufixed</c> of <c>UNRESOLVED_ufixed</c>,
    /// <c>u_unsigned</c> → <c>unsigned</c>), std_ulogic_vector and std_logic_vector being one (VHDL-2008); null when unknown.
    /// </summary>
    private static string? Family(PackageRegistry packages, string? mark)
    {
        if (string.IsNullOrEmpty(mark)) return null;
        string m = mark.ToLowerInvariant();
        for (int guard = 0; guard < 8 && packages.LookupType(m) is { } t; guard++)
        {
            string next = (t.Kind == TypeKind.Subtype ? t.BaseTypeName : t.RootName ?? t.Name).ToLowerInvariant();
            if (next == m) break;
            m = next;
        }
        if (m.StartsWith("unresolved_", StringComparison.Ordinal)) m = m["unresolved_".Length..];
        if (m.StartsWith("u_", StringComparison.Ordinal)) m = m[2..];
        return m is "std_ulogic_vector" ? "std_logic_vector" : m;
    }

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
    private static Static KindOf(PackageRegistry packages, Ir.IrExpr expr)
    {
        if (expr.Postfix.Length == 0) return Static.Unknown;
        if (expr.Postfix[^1] is Operator { OperatorType: OperatorType.COMPARATION }) return new(Kind.Boolean);
        // A concatenation (`"0" & SIGNED(x)`, short_divide of float_pkg, C24b): the type of an operand that has one;
        // its first operand may be a literal of no family, which would match any vector overload.
        if (expr.Postfix[^1] is Operator { OperatorName: "&" })
            return expr.Postfix.Where(p => p is not Operator).Select(e => KindOfItem(packages, e))
                .FirstOrDefault(k => k.Kind == Kind.Vector && k.Record is not null, new Static(Kind.Vector));
        // A sign (`-to_s(x)`, WithUnarySigns' zero then the operand): the operand's type.
        return KindOfItem(packages, expr.Postfix is [SignZero, var operand, ..] ? operand : expr.Postfix[0]);
    }

    // The static type of one operand (an expression's first, or a call's argument).
    private static Static KindOfItem(PackageRegistry packages, object item)
    {
        return item switch
        {
            Variable v => v.Name.StartsWith("Literal", StringComparison.Ordinal) && v.Type is DATATYPES.INTEGER or DATATYPES.NATURAL
                && (v.Value is double || v.Value is string t && Operator.IsRealText(t)) ? new(Kind.Real) : OfObject(packages, v),
            int or long => new(Kind.Integer),
            double => new(Kind.Real),
            // A function returning a record (`twice(b) + a`, C24b): that record type.
            DeferredUserFunction u => u.Definition?.CustomReturnTypeName is { } returned
                && packages.LookupType(returned) is { Kind: TypeKind.Record }
                ? new(Kind.Record, returned) : OfMarked(packages, u.ReturnType, u.Definition?.CustomReturnTypeName ?? u.Definition?.ReturnTypeMark),   // `log(x)` returns real
            // A conversion that keeps its argument's type (`To_X01(to_sulv(arg))` in fixed_pkg, C24b): that type.
            DeferredFunction f when f.FunctionName.ToLowerInvariant() is "to_x01" or "to_ux01" or "to_x01z" or "to_01"
                                    && f.Arguments.FirstOrDefault() is { } argument => KindOfItem(packages, argument),
            DeferredFunction f => OfMarked(packages, f.ResultType, StandardFunctions.ResultTypeMark(f.FunctionName, f.Arguments)),
            Ir.IrExpr nested => KindOf(packages, nested),
            DeferredIndex d => d.IsSlice || d.Source.ElementSize > 1 ? new(Kind.Vector, Family(packages, d.Source.CustomTypeName ?? d.Source.TypeMark)) : new(Kind.Logic),
            DynamicIndex => new(Kind.Logic),
            FieldRead r when r.Path.StaticFieldKind is FieldKind.Real => new(Kind.Real),   // `ztemp.re` of a complex (C24b)
            FieldRead r when r.Path.StaticShape is { } field => OfObject(packages, field), // `a.re` (G135)
            TypeAttribute t => new(t.ScalarKind switch { "real" => Kind.Real, "integer" => Kind.Integer, _ => Kind.Unknown }), // `REAL'HIGH` (C24b)
            // `S'delayed(T)`: a value of S's type (its implicit signal).
            DeferredAttribute { Implicit: { } implicitSignal } => OfObject(packages, implicitSignal),
            // `x'high` of a local sized at the call: an integer; `'event`, `'stable`: a boolean.
            DeferredAttribute a => new(a.AttributeName switch
            {
                "length" or "left" or "right" or "high" or "low" => Kind.Integer,
                "event" or "stable" or "quiet" or "active" => Kind.Boolean,
                _ => Kind.Unknown,
            }),
            string s when HdlLiteral.TryBits(s, out string bits) => new(bits.Length == 1 && s.StartsWith('\'') ? Kind.Logic : Kind.Vector),
            _ => Static.Unknown,
        };
    }
}
