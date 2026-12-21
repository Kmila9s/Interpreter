using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// A VHDL aggregate — <c>(lo =&gt; a, hi =&gt; b)</c>, <c>(a, b)</c>,
/// <c>(0 =&gt; a, 6 =&gt; '1', others =&gt; '0')</c>, <c>(others =&gt; (others =&gt; '0'))</c> —
/// evaluated against the shape of what it initialises or is assigned to: a
/// record (choices are field names, positions are fields in order), an array
/// or vector (choices are indices or ranges, positions follow the declared
/// order). The single aggregate evaluator for declarations (evaluated once)
/// and expressions (an <see cref="IDeferredOperand"/> re-evaluated each run).
/// </summary>
public sealed class Aggregate : IDeferredOperand
{
    private abstract record Choice;
    private sealed record OthersChoice : Choice;
    private sealed record NameChoice(string Name) : Choice;
    private sealed record IndexChoice(IndexValue Left, IndexValue? Right) : Choice;

    /// <summary>One association: choices (null = positional) and the value text.</summary>
    private sealed class Element(IReadOnlyList<Choice>? choices, string text)
    {
        public IReadOnlyList<Choice>? Choices { get; } = choices;
        public string Text { get; } = text;
        public string? Literal { get; init; }
        /// <summary>Inner text when the value is itself an aggregate (<c>(others =&gt; '0')</c>), else null.</summary>
        public string? NestedInner { get; init; }
        public Ir.IrExpr? Value { get; set; }
        public Dictionary<Variable, Aggregate> Nested { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private readonly Variable? _shape;
    private readonly IReadOnlyList<Element> _elements;

    /// <summary>The element values evaluated while running (for the objects they read).</summary>
    internal IEnumerable<Ir.IrExpr> ValueExpressions => _elements.Select(e => e.Value).OfType<Ir.IrExpr>();
    private readonly AnalysisScope _scope;

    /// <summary>Element templates of arrays of vectors without one (by width), for nested aggregates.</summary>
    private readonly Dictionary<int, Variable> _unitShapes = [];

    private Aggregate(Variable? shape, IReadOnlyList<Element> elements, AnalysisScope scope)
    {
        _shape = shape;
        _elements = elements;
        _scope = scope;
        // Every element value is compiled once, here (v3.2.2); evaluation re-reads live values.
        foreach (var e in elements)
            if (e.Literal is null && e.NestedInner is null) e.Value = Interpreter.Vhdl.Analysis.ExpressionCompiler.Compile(e.Text, scope);
    }

    /// <summary>True when the text inside a pair of parentheses is an aggregate (a top-level <c>,</c> or <c>=&gt;</c>).</summary>
    public static bool IsAggregate(string inner) =>
        VhdlText.TopLevelSplit(inner, ",").Count > 1 || VhdlText.TopLevelSplit(inner, "=>").Count > 1;

    /// <summary>
    /// Parses the text between the aggregate's parentheses for a target of
    /// <paramref name="shape"/> (null: positional elements are concatenated as
    /// written). Identifiers in values and index choices resolve in <paramref name="scope"/>.
    /// </summary>
    public static Aggregate Parse(string inner, Variable? shape, AnalysisScope scope)
    {
        var elements = new List<Element>();
        foreach (string association in VhdlText.TopLevelSplit(inner, ","))
        {
            var sides = VhdlText.TopLevelSplit(association, "=>");
            string valueText = sides[^1].Trim();
            IReadOnlyList<Choice>? choices = sides.Count > 1
                ? VhdlText.TopLevelSplit(sides[0], "|").Select(c => ParseChoice(c.Trim(), shape, scope)).ToList()
                : null;
            string? nested = valueText.Length >= 2 && valueText[0] == '(' && VhdlText.MatchingParen(valueText, 0) == valueText.Length - 1
                             && IsAggregate(valueText[1..^1]) ? valueText[1..^1] : null;
            elements.Add(new Element(choices, valueText)
            {
                Literal = HdlLiteral.TryBits(valueText, out string bits) ? bits : null,
                NestedInner = nested,
            });
        }
        return new Aggregate(shape, elements, scope);
    }

    /// <summary>The aggregate's width in bits (its record layout or vector size), for the IR description.</summary>
    private int Width => _shape?.Layout?.Width ?? Math.Max(_shape?.Size ?? 0, 0);

    /// <summary>Evaluates every element now and returns the packed bits.</summary>
    public string Bits(Ir.Values.EvalContext ctx)
    {
        // The target's shape in this run (a local sized at each call has its call's).
        var shape = _shape is null ? null : ctx.ShapeOf(_shape);
        if (shape?.Layout is { } layout) return RecordBits(ctx, layout);
        if (shape is null || shape.Size <= 0)
        {
            var bits = new System.Text.StringBuilder();
            foreach (var e in _elements) bits.Append(FieldCodec.LogicBits(ValueOf(ctx, e)));
            return bits.ToString();
        }
        return ArrayBits(ctx, shape);
    }

    /// <inheritdoc/>
    public Variable Evaluate(Ir.Values.EvalContext ctx)
    {
        string bits = Bits(ctx);
        var value = new Variable("Aggregate", bits, Constants.DATATYPES.STD_LOGIC_VECTOR, bits.Length);
        if (_shape is not null) value.CopyShapeFrom(ctx.ShapeOf(_shape));
        return value;
    }

    /// <summary>
    /// This aggregate in the IR (v3.2.4 D): each association's choices and value, values read
    /// through <paramref name="node"/> and run-time indices through <paramref name="index"/>.
    /// A nested aggregate is described on its own shape (compiled now: only when asked, never
    /// while simulating).
    /// </summary>
    internal Ir.Expressions.IrAggregate Describe(Func<Ir.IrExpr, Ir.Expressions.IrNode> node, Func<IndexValue, Ir.Expressions.IrNode> index)
    {
        var elements = _elements.Select(e => new Ir.Expressions.IrAggregateElement(
            e.Choices?.Select(c => ChoiceView(c, index)).ToList(),
            e.Literal is { } bits
                ? new Ir.Expressions.IrConst(e.Text, bits, bits.Length == 1 ? Ir.IrTypeKind.Logic : Ir.IrTypeKind.LogicVector, bits.Length)
                : e.NestedInner is { } inner ? Parse(inner, null, _scope).Describe(node, index)
                : node(e.Value!))).ToList();
        var type = _shape?.Layout is not null ? Ir.IrTypeKind.Record
            : _shape is { ElementSize: > 0 } ? Ir.IrTypeKind.Array
            : Ir.IrTypeKind.LogicVector;
        return new Ir.Expressions.IrAggregate(elements, type, Width);
    }

    private static Ir.Expressions.IrChoice ChoiceView(Choice c, Func<IndexValue, Ir.Expressions.IrNode> index) => c switch
    {
        OthersChoice => Ir.Expressions.IrChoiceOthers.Instance,
        NameChoice n => new Ir.Expressions.IrChoiceObject(null, n.Name),
        IndexChoice { Left.StaticValue: int l, Right: null } => new Ir.Expressions.IrChoiceValue(l.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        IndexChoice { Left.StaticValue: int l, Right.StaticValue: int r } => new Ir.Expressions.IrChoiceRange(Math.Min(l, r), Math.Max(l, r)),
        IndexChoice i => new Ir.Expressions.IrChoiceExpression(index(i.Left)),
        _ => throw new InvalidOperationException($"internal: aggregate choice {c.GetType().Name} has no IR form"),
    };

    private string RecordBits(Ir.Values.EvalContext ctx, RecordLayout layout)
    {
        var parts = new string?[layout.Fields.Count];
        Element? others = null;
        int position = 0;
        foreach (var e in _elements)
        {
            if (e.Choices is null)
            {
                if (position < parts.Length) parts[position] = FieldBits(ctx, e, layout.Fields[position]);
                position++;
                continue;
            }
            foreach (var choice in e.Choices)
            {
                if (choice is OthersChoice) others = e;
                else if (choice is NameChoice n && layout.IndexOf(n.Name) is int i and >= 0)
                    parts[i] = FieldBits(ctx, e, layout.Fields[i]);
            }
        }
        for (int i = 0; i < parts.Length; i++)
            parts[i] ??= others is not null ? FieldBits(ctx, others, layout.Fields[i]) : FieldCodec.DefaultBits(layout.Fields[i], ctx.Design.Packages.NumericIsBit);
        return string.Concat(parts);
    }

    private string ArrayBits(Ir.Values.EvalContext ctx, Variable shape)
    {
        int unit = shape.ElementSize > 1 ? shape.ElementSize : 1;
        // An unconstrained array type takes its length from the positional elements (G99).
        int width = Math.Max(shape.Size, _elements.Count(e => e.Choices is null) * unit);
        var parts = new string?[width / unit];
        Element? others = null;
        int position = 0;
        foreach (var e in _elements)
        {
            if (e.Choices is null)
            {
                if (position < parts.Length) parts[position] = UnitBits(ctx, e, unit, shape.ElementShape);
                position++;
                continue;
            }
            foreach (var choice in e.Choices)
            {
                if (choice is OthersChoice) { others = e; continue; }
                if (choice is not IndexChoice ix) continue;
                if (ix.Left.Evaluate(ctx) is not int left || (ix.Right is null ? left : ix.Right.Evaluate(ctx)) is not int right) continue;
                string bits = UnitBits(ctx, e, unit, shape.ElementShape);
                for (int index = Math.Min(left, right); index <= Math.Max(left, right); index++)
                    if (VectorIndexing.Element(shape, index, width) is { } slot)
                        parts[slot.Start / unit] = bits;
            }
        }
        string fill = others is not null ? UnitBits(ctx, others, unit, shape.ElementShape) : new string('U', unit);
        for (int i = 0; i < parts.Length; i++)
            parts[i] ??= fill;
        return string.Concat(parts);
    }

    private string FieldBits(Ir.Values.EvalContext ctx, Element e, FieldSlot field) =>
        NestedFor(e, field.Shape) is { } nested
            ? VectorIndexing.Fit(nested.Bits(ctx), field.Width)
            : field.Kind == FieldKind.Vector
                ? VectorBits(ValueOf(ctx, e), field.Width)
                : FieldCodec.Encode(field, ValueOf(ctx, e));

    private string UnitBits(Ir.Values.EvalContext ctx, Element e, int width, Variable? elementShape)
    {
        // An integer, enumeration or real element is encoded like a record field (G129).
        if (e.NestedInner is null && FieldCodec.ElementSlot(elementShape, width) is { } slot) return FieldCodec.Encode(slot, ValueOf(ctx, e));
        if (e.NestedInner is null) return VectorBits(ValueOf(ctx, e), width);
        if (elementShape is null && !_unitShapes.TryGetValue(width, out elementShape))
            _unitShapes[width] = elementShape = new Variable { Type = Constants.DATATYPES.STD_LOGIC_VECTOR, Size = width };
        return VectorIndexing.Fit(NestedFor(e, elementShape)!.Bits(ctx), width);
    }

    /// <summary>The element's value as a nested aggregate of <paramref name="shape"/>, when it is one.</summary>
    private Aggregate? NestedFor(Element e, Variable shape)
    {
        if (e.NestedInner is null) return null;
        if (!e.Nested.TryGetValue(shape, out var nested))
            e.Nested[shape] = nested = Parse(e.NestedInner, shape, _scope);
        return nested;
    }

    private object? ValueOf(Ir.Values.EvalContext ctx, Element e)
    {
        if (e.Literal is not null) return e.Literal;
        return e.Value!.Evaluate(ctx) switch
        {
            Variable v => ctx.Read(v),
            var other => other,
        };
    }

    /// <summary>
    /// Bits of a vector element: bit strings as written, decimal integers in
    /// binary (negative values masked), anything else <c>'U'</c>; right-aligned
    /// to <paramref name="width"/>.
    /// </summary>
    private static string VectorBits(object? value, int width)
    {
        string s = FieldCodec.LogicBits(value);
        if (s.Length == 0) return new string('U', width);
        if (!s.All(c => c is '0' or '1' or 'U' or 'X' or 'Z' or '-' or 'u' or 'x' or 'z'))
        {
            if (!long.TryParse(s, out long n)) return new string('U', width);
            s = FieldCodec.IntegerBits(n, Math.Max(width, 1));
        }
        return VectorIndexing.Fit(s, width);
    }

    private static Choice ParseChoice(string text, Variable? shape, AnalysisScope scope)
    {
        if (text.Equals("others", StringComparison.OrdinalIgnoreCase)) return new OthersChoice();
        if (shape?.Layout is not null) return new NameChoice(text);
        // `fr'range => '0'` (C24b): the object's range, its bounds read where the aggregate is evaluated.
        if (RangeAttribute.Match(text) is { } range)
            return new IndexChoice(IndexValue.Parse(range.Left, scope), IndexValue.Parse(range.Right, scope));
        var (left, right, _) = AssignmentTarget.SplitRange(text);
        return new IndexChoice(IndexValue.Parse(left, scope), right is null ? null : IndexValue.Parse(right, scope));
    }

}
