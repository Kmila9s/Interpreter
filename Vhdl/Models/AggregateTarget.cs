using Parser.Models;
using Interpreter.Engine;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// An aggregate assignment target <c>(a, b(3 downto 0), r.lo) &lt;= value;</c>
/// (G55): the value's bits are split left to right over the element targets,
/// each written through its own <see cref="AssignmentTarget"/> in the same
/// update — the right-hand side is evaluated once, with no temporary signal.
/// </summary>
public sealed class AggregateTarget : Ir.IrTarget
{
    /// <summary>The element targets, leftmost first.</summary>
    public override IReadOnlyList<AssignmentTarget> Elements { get; }

    private readonly IReadOnlyList<string> _texts;

    private AggregateTarget(IReadOnlyList<AssignmentTarget> elements, IReadOnlyList<string> texts) =>
        (Elements, _texts) = (elements, texts);

    /// <summary>
    /// Parses <paramref name="lhs"/> as a positional aggregate of at least two
    /// declared targets; null when it is not one (a parenthesised operand of a
    /// <c>&lt;=</c> comparison, a plain name).
    /// </summary>
    /// <exception cref="ValidationException">An element is undeclared, or a named choice is not a static index.</exception>
    public static AggregateTarget? TryParse(string lhs, AnalysisScope scope, int sourceLine)
    {
        lhs = lhs.Trim();
        if (lhs.Length < 2 || lhs[0] != '(' || VhdlText.MatchingParen(lhs, 0) != lhs.Length - 1) return null;
        var parts = VhdlText.TopLevelSplit(lhs[1..^1], ",");
        if (parts.Count < 2) return null;
        parts = InPositionalOrder(parts, scope, sourceLine);

        var elements = new List<AssignmentTarget>(parts.Count);
        var texts = new List<string>(parts.Count);
        foreach (var raw in parts)
        {
            string part = raw.Trim();
            if (part.StartsWith('('))
            {
                // A nested aggregate (G79) stands for its elements in order: a composite
                // value is its elements' bits, so the leaves take consecutive bits.
                var nested = TryParse(part, scope, sourceLine)
                    ?? throw new ValidationException($"no declaration for \"{part}\"", sourceLine, 0, part);
                elements.AddRange(nested.Elements);
                texts.AddRange(nested._texts);
                continue;
            }
            var element = AssignmentTarget.Resolve(part, scope)
                ?? throw new ValidationException($"no declaration for \"{part}\"", sourceLine, 0, part);
            if (element.Path.FieldError is { } fieldError)
                throw new ValidationException(fieldError, sourceLine, 0, part);
            elements.Add(element);
            texts.Add(part);
        }
        return new AggregateTarget(elements, texts);
    }

    /// <summary>
    /// C7 (v3.2.5 I7): the elements of an aggregate with named association (<c>(1 => p, 0 => q)</c>)
    /// in positional order. LRM 9.3.3.3: its index range runs from the smallest to the largest
    /// choice in the direction of the index subtype of the array type — ascending for the
    /// <c>natural</c> index of <c>std_logic_vector</c>/<c>bit_vector</c> — so the leftmost element is
    /// the one of the smallest choice. (GHDL 6.0.0 cannot elaborate such a target: internal error
    /// «cannot handle IIR_KIND_CHOICE_BY_EXPRESSION»; checked against the LRM.) Positional
    /// elements, which come first, keep their places.
    /// </summary>
    private static List<string> InPositionalOrder(IReadOnlyList<string> parts, AnalysisScope scope, int sourceLine)
    {
        var positional = new List<string>();
        var named = new List<(int Choice, string Element)>();
        foreach (var raw in parts)
        {
            var sides = VhdlText.TopLevelSplit(raw, "=>");
            if (sides.Count == 1)
            {
                if (named.Count > 0)
                    throw new ValidationException("a positional element cannot follow a named one in an aggregate", sourceLine, 0, raw.Trim());
                positional.Add(raw.Trim());
                continue;
            }
            string choice = sides[0].Trim();
            if (choice.Equals("others", StringComparison.OrdinalIgnoreCase))
                throw new ValidationException("'others' is not allowed in an aggregate target (it names no object)", sourceLine, 0, choice);
            named.Add((ElaborationValue.Int(choice, scope, sourceLine, $"the choice '{choice}' of an aggregate target"), sides[1].Trim()));
        }
        return [.. positional, .. named.OrderBy(n => n.Choice).Select(n => n.Element)];
    }

    /// <summary>
    /// Total width of the elements when every one is known before simulation; null
    /// otherwise. An aggregate target is as wide as the concatenation of its
    /// elements, so the right-hand side's width oracle answers for it too.
    /// </summary>
    public int? StaticWidth(AnalysisScope scope) =>
        ExpressionWidthInference.TryComputeWidth(string.Join(" & ", _texts), scope);

    /// <summary>Bit widths of the elements now (each at least 1) and their total.</summary>
    private (int[] Widths, int Total) Widths(Ir.Values.EvalContext ctx)
    {
        var widths = new int[Elements.Count];
        int total = 0;
        for (int i = 0; i < widths.Length; i++)
            total += widths[i] = Math.Max(Elements[i].Path.Resolve(ctx)?.Width ?? 1, 1);
        return (widths, total);
    }

    /// <summary>Writes <paramref name="value"/> now over the elements, left to right (see <see cref="AssignmentTarget.Assign"/>).</summary>
    public override void Assign(Ir.Values.EvalContext ctx, Ir.IrValue value, int sourceLine)
    {
        var (widths, total) = Widths(ctx);
        string bits = Bits(value, total);
        for (int i = 0, at = 0; i < widths.Length; at += widths[i], i++)
            Elements[i].Assign(ctx, Ir.IrValue.Text(bits.Substring(at, widths[i])), sourceLine);
    }

    /// <summary>Schedules the waveform <paramref name="elements"/> over the elements, left to right.</summary>
    public override void Schedule(Ir.Values.EvalContext ctx, SignalScheduler scheduler, IReadOnlyList<WaveformElement> elements, int sourceLine,
        DelayMechanism mechanism, long rejectFs)
    {
        var (widths, total) = Widths(ctx);
        var bits = elements.Select(e => Bits(e.Value, total)).ToArray();
        for (int i = 0, at = 0; i < widths.Length; at += widths[i], i++)
        {
            int from = at, width = widths[i];
            Elements[i].Schedule(ctx, scheduler, [.. elements.Select((e, k) => e with { Value = Ir.IrValue.Text(bits[k].Substring(from, width)) })],
                sourceLine, mechanism, rejectFs);
        }
    }

    /// <inheritdoc/>
    internal override Interpreter.Ir.Statements.IrAssignTarget Describe(Ir.IrScope scope) =>
        new Interpreter.Ir.Statements.IrAggregateTarget([.. Elements.Select(e => (Interpreter.Ir.Statements.IrObjectTarget)e.Describe(scope))]);

    // The value's bits over the whole aggregate, aligned to its total width.
    private static string Bits(Ir.IrValue value, int total) =>
        VectorIndexing.Fit(FieldCodec.LogicBits(Operator.BoxObject(value, null)), total);
}
