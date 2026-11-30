using Interpreter.Ir;
using Interpreter.Ir.Expressions;

namespace Interpreter.Synthesis;

/// <summary>
/// The value an assignment writes (v3.2.4 G): one cascade for plain, conditional and selected
/// assignments, concurrent or sequential. <c>v1 when c1 else v2</c> is <c>c1 ? v1 : v2</c>; a
/// conditional without a final <c>else</c> keeps the current value; a selected one compares its
/// selector at its own width (S6) through <see cref="ChoiceMatcher"/>. No temporaries (S7).
/// </summary>
internal static class AssignSynthesizer
{
    /// <summary>The net of what <paramref name="assign"/> writes, given the target's <paramref name="current"/> value.</summary>
    public static Net Value(IrAssign assign, ExprSynthesizer expressions, Net current)
    {
        var alternatives = assign.Alternatives;
        if (assign.Kind == IrAssignKind.Simple) return expressions.Of(alternatives[0].Value);

        var ctx = expressions.Context;
        var selector = assign.Selector is { } s ? expressions.Of(s) : null;
        var chain = alternatives.LastOrDefault(a => a.IsDefault) is { } fallback ? expressions.Of(fallback.Value) : current;
        for (int i = alternatives.Count - 1; i >= 0; i--)
        {
            var alternative = alternatives[i];
            if (alternative.IsDefault) continue;
            var condition = selector is not null
                ? ChoiceMatcher.Match(selector, alternative.Choices, assign.Matching, expressions)
                : expressions.Of(alternative.Condition!);
            chain = ctx.Mux(condition, expressions.Of(alternative.Value), chain, expressions.SourceLine);
        }
        return chain;
    }
}

/// <summary>
/// The one comparison of a selector with choices (v3.2.4 G), for <c>case</c> and selected
/// assignments: a value is <c>EQ</c> against a constant of the selector's width, a range is
/// <c>AND(GTE, LTE)</c>, a matching choice with <c>-</c> masks the don't-care bits; several
/// choices are OR-ed.
/// </summary>
internal static class ChoiceMatcher
{
    /// <summary>A one-bit net that is true when <paramref name="selector"/> matches one of <paramref name="choices"/>.</summary>
    public static Net Match(Net selector, IReadOnlyList<IrChoice> choices, bool matching, ExprSynthesizer expressions)
    {
        var ctx = expressions.Context;
        Net? any = null;
        foreach (var choice in choices)
        {
            var one = One(selector, choice, matching, expressions);
            if (any is null) { any = one; continue; }
            var y = ctx.NewInternal(1, expressions.SourceLine);
            ctx.AddCell(CellKind.OR, [new Pin("A", any.Id), new Pin("B", one.Id)], [new Pin("Y", y.Id)], expressions.SourceLine,
                new Dictionary<string, string> { ["Op"] = "|" });
            any = y;
        }
        return any ?? ctx.Constant("0", 1);
    }

    private static Net One(Net selector, IrChoice choice, bool matching, ExprSynthesizer expressions)
    {
        var ctx = expressions.Context;
        string? line = expressions.SourceLine;
        switch (choice)
        {
            case IrChoiceOthers:
                return ctx.Constant("1", 1);
            case IrChoiceRange range:
            {
                var ge = Compare(CellKind.GTE, ">=", selector, ctx.Constant(range.Low.ToString(System.Globalization.CultureInfo.InvariantCulture), selector.Width), ctx, line);
                var le = Compare(CellKind.LTE, "<=", selector, ctx.Constant(range.High.ToString(System.Globalization.CultureInfo.InvariantCulture), selector.Width), ctx, line);
                var both = ctx.NewInternal(1, line);
                ctx.AddCell(CellKind.AND, [new Pin("A", ge.Id), new Pin("B", le.Id)], [new Pin("Y", both.Id)], line,
                    new Dictionary<string, string> { ["Op"] = "and" });
                return both;
            }
            case IrChoiceObject obj when obj.Signal is not null:
                return Compare(CellKind.EQ, "=", selector, ctx.NetOf(obj.Signal), ctx, line);
            case IrChoiceValue value:
            {
                string text = value.Text.Trim().Trim('"', '\'');
                if (matching && text.Contains('-'))
                {
                    // case?: compare only the bits that are not '-'.
                    string mask = new(text.Select(c => c == '-' ? '0' : '1').ToArray());
                    string bits = text.Replace('-', '0');
                    var masked = ctx.NewInternal(selector.Width, line);
                    ctx.AddCell(CellKind.AND, [new Pin("A", selector.Id), new Pin("B", ctx.Constant(mask, selector.Width).Id)], [new Pin("Y", masked.Id)], line,
                        new Dictionary<string, string> { ["Op"] = "and" });
                    return Compare(CellKind.EQ, "?=", masked, ctx.Constant(bits, selector.Width), ctx, line);
                }
                return Compare(CellKind.EQ, "=", selector, ctx.Constant(text, selector.Width), ctx, line);
            }
            case IrChoiceExpression e:
                return Compare(CellKind.EQ, "=", selector, expressions.Of(e.Value), ctx, line);
            default:
                throw new SynthesisUnsupported(expressions.Line, $"choice {choice}", "a choice synthesis does not compare");
        }
    }

    private static Net Compare(CellKind kind, string op, Net a, Net b, SynthesisContext ctx, string? line)
    {
        var y = ctx.NewInternal(1, line);
        ctx.AddCell(kind, [new Pin("A", a.Id), new Pin("B", b.Id)], [new Pin("Y", y.Id)], line, new Dictionary<string, string> { ["Op"] = op });
        return y;
    }
}
