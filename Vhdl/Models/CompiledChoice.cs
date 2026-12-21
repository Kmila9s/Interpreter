using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Semantics;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// One choice of a <c>case</c> alternative, resolved once when the statement is read
/// (v3.2.2): a literal's bits, a constant's or an enumeration literal's value, a range
/// (<c>1 to 5</c>, <c>8 downto 6</c>, G106), or — a name that is not constant, which VHDL
/// does not allow but Kmila keeps accepting — an object read each time the case runs.
/// The single matcher of every case path (process, wait-resumable, subprogram body, G107).
/// </summary>
public abstract class CompiledChoice
{
    /// <summary>True when the selector's current value <paramref name="selector"/> is this choice in the run of <paramref name="ctx"/>.</summary>
    /// <param name="ctx">The run's evaluation (a choice naming an object reads it there).</param>
    /// <param name="selector">The selector's value, prepared once per selection.</param>
    /// <param name="matching">VHDL-2008 matching case (<c>case?</c>): <c>-</c> is a don't-care.</param>
    /// <param name="numeric">Compare as integers when both sides are numbers (expression selector).</param>
    internal abstract bool Matches(Ir.Values.EvalContext ctx, in CaseChoice.Prepared selector, bool matching, bool numeric);

    /// <summary>True when whether it matches depends only on the selector's value (not on an object that changes).</summary>
    internal virtual bool IsStatic => true;

    /// <summary>This choice in the IR (v3.2.4 D): a value, an object read while simulating, or a range.</summary>
    internal abstract Ir.Expressions.IrChoice View(Ir.IrScope scope);

    /// <summary>The choices of one alternative (of a <c>case</c> or a <c>with … select</c>), each resolved once.</summary>
    public static IReadOnlyList<CompiledChoice> ResolveAll(IEnumerable<string> choices, AnalysisScope scope) =>
        [.. choices.Select(c => Resolve(c, scope))];

    /// <summary>
    /// Resolves <paramref name="text"/>, one choice as written, against <paramref name="scope"/>:
    /// literal bits first, then an object in scope, then a package constant, else the text.
    /// </summary>
    public static CompiledChoice Resolve(string text, AnalysisScope scope)
    {
        string clean = text.Trim();
        if (RangeParts(clean) is var (left, right) && Bound(left, scope) is long l && Bound(right, scope) is long r)
            return new RangeChoice(Math.Min(l, r), Math.Max(l, r));
        if (HdlLiteral.TryBits(clean, out string bits)) return new FixedChoice(bits);
        var obj = scope.Find(clean);
        if (obj is { IsConstant: false }) return new LiveChoice(obj);
        if (obj is not null) return new FixedChoice(ValueText(obj));
        if (scope.Design.Packages.GetConstant(clean) is { Value: not null } pkg) return new FixedChoice(ValueText(pkg));
        return new FixedChoice(clean);
    }

    /// <summary>True when <paramref name="text"/>, one choice as written, is a range (<c>a to b</c>, <c>a downto b</c>).</summary>
    public static bool IsRange(string text) => RangeParts(text.Trim()) is not null;

    /// <summary>
    /// The alternative <paramref name="selector"/> selects among <paramref name="alternatives"/>: the
    /// first whose choices match, else the <c>others</c> one; -1 when none. The single selection
    /// rule of <c>case</c> and <c>with … select</c>.
    /// </summary>
    internal static int Select<T>(Ir.Values.EvalContext ctx, IReadOnlyList<T> alternatives, Func<T, bool> isOthers, Func<T, IReadOnlyList<CompiledChoice>> choices,
        string selector, bool matching, bool numeric)
    {
        var value = CaseChoice.Prepared.Of(selector);
        int others = -1;
        for (int i = 0; i < alternatives.Count; i++)
        {
            if (isOthers(alternatives[i])) { if (others < 0) others = i; continue; }
            foreach (var choice in choices(alternatives[i]))
                if (choice.Matches(ctx, value, matching, numeric)) return i;
        }
        return others;
    }

    /// <summary>The two bounds of <c>a to b</c> / <c>a downto b</c> (top level), or null.</summary>
    private static (string Left, string Right)? RangeParts(string text)
    {
        foreach (string direction in new[] { " downto ", " to " })
        {
            int at = text.IndexOf(direction, StringComparison.OrdinalIgnoreCase);
            if (at > 0) return (text[..at].Trim(), text[(at + direction.Length)..].Trim());
        }
        return null;
    }

    /// <summary>A range bound: an integer, a constant, or an expression over constants.</summary>
    private static long? Bound(string text, AnalysisScope scope)
    {
        if (HdlLiteral.TryParseInt(text, out long n)) return n;
        return StaticExpression.TryEvaluate(text, StaticExpression.ConstantsIn(scope.Design.Packages, scope), out long folded) ? folded : null;
    }

    private static string ValueText(Variable v) => CaseChoice.Clean(v.Value?.ToString() ?? string.Empty);

    private sealed class FixedChoice(string value) : CompiledChoice
    {
        private readonly CaseChoice.Prepared _prepared = CaseChoice.Prepared.Of(value);

        internal override bool Matches(Ir.Values.EvalContext ctx, in CaseChoice.Prepared selector, bool matching, bool numeric) =>
            CaseChoice.Matches(_prepared, selector, matching, numeric);

        internal override Ir.Expressions.IrChoice View(Ir.IrScope scope) => new Ir.Expressions.IrChoiceValue(value);
    }

    private sealed class LiveChoice(Variable obj) : CompiledChoice
    {
        internal override bool IsStatic => false;

        internal override bool Matches(Ir.Values.EvalContext ctx, in CaseChoice.Prepared selector, bool matching, bool numeric) =>
            CaseChoice.Matches(CaseChoice.Prepared.Of(ctx.Read(obj)?.ToString() ?? string.Empty), selector, matching, numeric);

        internal override Ir.Expressions.IrChoice View(Ir.IrScope scope) => new Ir.Expressions.IrChoiceObject(scope.Resolve(obj), obj.Name);
    }

    private sealed class RangeChoice(long low, long high) : CompiledChoice
    {
        internal override bool Matches(Ir.Values.EvalContext ctx, in CaseChoice.Prepared selector, bool matching, bool numeric) =>
            selector.Number is long v && v >= low && v <= high;

        internal override Ir.Expressions.IrChoice View(Ir.IrScope scope) => new Ir.Expressions.IrChoiceRange(low, high);
    }
}
