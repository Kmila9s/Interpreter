using System.Globalization;
using Interpreter.Ir.Expressions;
using Parser.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;
using Interpreter.Ir;
using static Parser.Models.Constants;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// Describes a compiled VHDL expression as a tree (v3.2.4 D): the same operands and operators
/// the evaluator reduces (<see cref="IrExpr.EvaluateValue"/>), item by item and with the same arity
/// rule (<see cref="Operator.IsUnary"/>), but building nodes instead of values. Operands resolve
/// to the described objects through the expression's <see cref="IrScope"/>.
/// </summary>
internal static class VhdlExpressionTree
{
    /// <summary>The tree of <paramref name="expr"/>, its operands resolved in <paramref name="scope"/>.</summary>
    public static IrNode Build(IrExpr expr, IrScope scope)
    {
        if (expr.Infix is { Count: 0 }) return new IrOpaque(expr.Text, "empty expression");
        var builder = new Builder(scope);
        var stack = new Stack<IrNode>();
        foreach (var item in expr.Postfix)
        {
            if (item is Operator op)
            {
                // A postfix form the compiler left malformed (an operator without its operands): the
                // evaluator would fail too if it ran. Described as opaque, with the reason, not thrown.
                if (!VhdlOperators.IsKnown(op.OperatorName))
                    return new IrOpaque(expr.Text, $"Kmila's expression compiler left '{op.OperatorName}' as an operator (line {expr.SourceLine})");
                if (stack.Count < (op.IsUnary ? 1 : 2))
                    return new IrOpaque(expr.Text, $"Kmila's expression compiler left operator '{op.OperatorName}' without its operands (line {expr.SourceLine})");
                stack.Push(builder.Apply(op, stack, expr));
            }
            else stack.Push(builder.Operand(item));
        }
        if (stack.Count != 1 || stack.Peek() is SignNode)
            return new IrOpaque(expr.Text, $"Kmila's expression compiler does not reduce this expression to one value ({stack.Count} items, line {expr.SourceLine})");
        return stack.Pop();
    }

    /// <summary>An integer constant.</summary>
    public static IrConst Number(long n) => new(n.ToString(CultureInfo.InvariantCulture), n, IrTypeKind.Integer, 32);

    /// <summary>A read of the object <paramref name="v"/> (a described object, a constant, or an undescribed name).</summary>
    public static IrNode ObjectOf(Variable v, IrScope scope) => new Builder(scope).Operand(v);

    /// <summary>An object with its selectors (<c>r.data(3)</c>, <c>mem(i)</c>, <c>v(3 downto 0)</c>).</summary>
    public static IrNode PathOf(ValuePath path, IrScope scope) => new Builder(scope).Path(path);

    /// <summary>The <c>0</c> inserted before a prefix sign, until its operator turns it into a negation.</summary>
    private sealed record SignNode() : IrNode(IrTypeKind.Integer, 0)
    {
        public override T Accept<T>(IIrNodeVisitor<T> visitor) =>
            throw new InvalidOperationException("internal: a sign marker escaped the expression tree");
    }

    private sealed class Builder(IrScope scope)
    {
        public IrNode Apply(Operator op, Stack<IrNode> stack, IrExpr expr)
        {
            string symbol = op.OperatorName.ToLowerInvariant();
            if (op.IsUnary)
            {
                var operand = Pop(stack, expr, symbol);
                var unaryOp = VhdlOperators.Of(symbol);
                return unaryOp switch
                {
                    IrOp.Condition => new IrUnary(unaryOp, symbol, operand, IrTypeKind.Boolean, 1),
                    IrOp.Not or IrOp.Abs => new IrUnary(unaryOp, symbol, operand, operand.Type, operand.Width),
                    _ => new IrUnary(unaryOp, symbol, operand, IrTypeKind.Logic, 1), // a reduction: one bit
                };
            }
            var right = Pop(stack, expr, symbol);
            var left = Pop(stack, expr, symbol);
            var binary = VhdlOperators.Of(symbol);
            if (left is SignNode)
                return binary switch
                {
                    IrOp.Sub => new IrUnary(IrOp.Negate, "-", right, right.Type, right.Width),
                    IrOp.Add => new IrUnary(IrOp.Identity, "+", right, right.Type, right.Width),
                    _ => throw new InvalidOperationException($"internal: a sign marker before '{symbol}' in \"{expr.Text}\""),
                };
            var type = IrOps.IsComparison(binary) || binary is IrOp.MatchEq or IrOp.MatchNe
                ? (binary is IrOp.MatchEq or IrOp.MatchNe ? IrTypeKind.Logic : IrTypeKind.Boolean)
                : binary == IrOp.Concat
                    ? (left.Type is IrTypeKind.String or IrTypeKind.Character || right.Type is IrTypeKind.String or IrTypeKind.Character
                        ? IrTypeKind.String : IrTypeKind.LogicVector)
                    : left.Type == IrTypeKind.Integer && right.Type != IrTypeKind.Integer && right.Type != IrTypeKind.Unknown ? right.Type
                    : left.Type;
            int width = IrOps.ResultWidth(binary, left.Width, right.Width, left.Type == IrTypeKind.Integer, right.Type == IrTypeKind.Integer);
            return new IrBinary(binary, symbol, left, right, type, width);
        }

        private static IrNode Pop(Stack<IrNode> stack, IrExpr expr, string symbol) =>
            stack.Count > 0 ? stack.Pop()
            : throw new InvalidOperationException($"internal: operator '{symbol}' lacks an operand in \"{expr.Text}\" (line {expr.SourceLine})");

        /// <summary>One operand of the postfix form (or of a function's argument list).</summary>
        public IrNode Operand(object item) => item switch
        {
            SignZero => new SignNode(),
            Variable v => Object(v),
            DeferredFunction f => Standard(f),
            DeferredAttribute a => Attribute(a),
            DeferredUserFunction u => UserCall(u),
            DeferredIndex d => Index(d),
            DynamicIndex { Call: { } call } d => Element(Operand(call), IndexOf(d.Index), null),
            DynamicIndex d => Element(Object(d.Source), IndexOf(d.Index), d.Source),
            FieldRead f => Path(f.Path),
            Aggregate a => a.Describe(e => e.RootIn(scope), IndexOf),
            NowOperand => new IrNow(),
            IrExpr nested => nested.RootIn(scope),
            int i => Number(i),
            long l => new IrConst(l.ToString(CultureInfo.InvariantCulture), l, IrTypeKind.Integer, 32),
            string text => Text(text),
            TypeAttribute { StaticBound: long bound } => new IrConst(bound.ToString(CultureInfo.InvariantCulture), bound, IrTypeKind.Integer, 32),
            IDeferredOperand other => new IrOpaque(other.GetType().Name, "an operand the IR does not describe"),
            _ => new IrOpaque(item.ToString() ?? string.Empty, $"an operand of type {item.GetType().Name} the IR does not describe"),
        };


        /// <summary>An argument kept as text (a name not found in scope, a literal).</summary>
        private static IrNode Text(string text) =>
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? Number(n)
            : HdlLiteral.TryBits(text, out string bits) ? new IrConst(text, bits, bits.Length == 1 ? IrTypeKind.Logic : IrTypeKind.LogicVector, bits.Length)
            : new IrRef(null, text, IrTypeKind.Unknown, 0);

        private IrNode Object(Variable v)
        {
            switch (v)
            {
                case StaticAttributeValue a:
                    return new IrConst($"{a.Prefix}'{a.Attribute}", a.Value, VhdlTypes.KindOf(a.Type), a.Type == DATATYPES.BOOLEAN ? 1 : 32);
                case UnresolvedCallResult u:
                    return new IrFunctionCall(u.FunctionName, false, [], null, IrTypeKind.Unknown, 0);
            }
            if (scope.Resolve(v) is { } signal) return new IrRef(signal, signal.Name, signal.Type, signal.Width);
            if (v.IsConstant) return new IrConst(LiteralText(v), v.Value, VhdlTypes.KindOf(v), v.Size) { EnumLiterals = v.EnumLiterals };
            return new IrRef(null, v.Name, VhdlTypes.KindOf(v), v.Size);
        }

        /// <summary>How a constant operand reads: its name, or for a literal its value as VHDL writes it.</summary>
        private static string LiteralText(Variable v)
        {
            if (!v.Name.StartsWith("Literal", StringComparison.Ordinal) && v.Name.Length > 0) return v.Name;
            string value = v.Value?.ToString() ?? string.Empty;
            return v.Type switch
            {
                DATATYPES.STD_LOGIC or DATATYPES.BIT => $"'{value}'",
                DATATYPES.STD_LOGIC_VECTOR => $"\"{value}\"",
                DATATYPES.BOOLEAN => value.ToLowerInvariant(),
                _ => value,
            };
        }

        private IrNode Standard(DeferredFunction f)
        {
            var args = f.ResolvedArguments.Select(Operand).ToList();
            string name = f.FunctionName.ToLowerInvariant();
            if (name is "rising_edge" or "falling_edge" && args.Count == 1)
                return new IrEdge(args[0], name == "rising_edge");
            return new IrFunctionCall(f.FunctionName, true, args, null, VhdlTypes.KindOf(f.ResultType), 0);
        }

        private IrNode Attribute(DeferredAttribute a)
        {
            if (a.Part is null && a.AttributeName is "length" or "left" or "right" or "high" or "low" or "ascending")
                return RangeAttributeOf(a.Signal, a.AttributeName);
            // `S'delayed(T)` is a read of its implicit signal (driven by its own equivalent process, G145).
            if (a.Implicit is { } implicitSignal) return Object(implicitSignal);
            // Of an element or a slice (`clk_in(i)'event`): of that part.
            var signal = a.Part is { } part ? Index(part) : Object(a.Signal);
            var kind = a.AttributeName switch
            {
                "event" => IrAttributeKind.Event,
                "active" => IrAttributeKind.Active,
                "last_value" => IrAttributeKind.LastValue,
                "stable" => IrAttributeKind.Stable,
                "quiet" => IrAttributeKind.Quiet,
                var other => throw new InvalidOperationException($"internal: attribute '{other}' of '{a.Signal.Name}' has no IR form"),
            };
            return kind == IrAttributeKind.LastValue
                ? new IrAttribute(kind, signal, a.TimeArgFs, signal.Type, signal.Width)
                : new IrAttribute(kind, signal, a.TimeArgFs, IrTypeKind.Boolean, 1);
        }

        /// <summary>
        /// A range attribute of a subprogram local whose range each call elaborates (<c>b'low</c> of <c>variable b :
        /// bit_vector(a'range)</c>): a constant when the range is known in the body described (a body shaped for its
        /// call's actuals, v3.2.6 L8), else opaque with the reason.
        /// </summary>
        private static IrNode RangeAttributeOf(Variable v, string attribute)
        {
            string text = $"{v.Name}'{attribute}";
            if (StaticRange(v, 0) is not var (left, right, downto))
                return new IrOpaque(text, $"the range of '{v.Name}' is elaborated at each call of its subprogram ({v.CallRange ?? "its actual's"})");
            if (attribute == "ascending") return new IrConst(downto ? "false" : "true", !downto, IrTypeKind.Boolean, 1);
            long value = attribute switch
            {
                "length" => Math.Abs(left - right) + 1,
                "left" => left,
                "right" => right,
                "high" => Math.Max(left, right),
                _ => Math.Min(left, right),
            };
            return new IrConst(value.ToString(CultureInfo.InvariantCulture), value, IrTypeKind.Integer, 32);
        }

        // The bounds of v when the body knows them: its declared range, or the range of the object it copies
        // (`a'range`, `a'reverse_range`) when that one's is known; null when a call computes it.
        private static (long Left, long Right, bool Downto)? StaticRange(Variable v, int depth)
        {
            if (v.CallRange is null)
                return !v.FormalRangePerCall && v.HasDeclaredRange ? (v.LeftBound!.Value, v.RightBound!.Value, v.IsDownto) : null;
            if (depth > 8 || RangeAttribute.Source(v.CallRange) is not var (name, reverse)
                || v.SlotOwner is not SubprogramBody body
                || body.SlotArray.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } source
                || StaticRange(source, depth + 1) is not var (l, r, d))
                return null;
            return reverse ? (r, l, !d) : (l, r, d);
        }

        private IrNode UserCall(DeferredUserFunction u)
        {
            var args = u.Actuals.Select(a => a?.RootIn(scope)).ToList();
            var body = u.DescribedBodyFor(args);
            return new IrFunctionCall(u.FunctionName, false, args, body?.View(scope), VhdlTypes.KindOf(u.ReturnType), u.ReturnTypeSize)
            {
                ShapedBy = body is null && u.Definition is not null ? widths => u.BodyShapedBy(widths)?.View(scope) : null,
            };
        }

        private IrNode Index(DeferredIndex d)
        {
            var source = Object(d.Source);
            if (!d.IsSlice) return Element(source, Number(d.High), d.Source);
            return new IrSlice(source, Number(d.High), Number(d.Low), Downto(d.Source, d.High, d.Low),
                source.Type is IrTypeKind.String ? IrTypeKind.String : IrTypeKind.LogicVector, Math.Abs(d.High - d.Low) + 1);
        }

        /// <summary>A slice's direction: from its bounds when they differ, else the object's.</summary>
        private static bool Downto(Variable? shape, long left, long right) =>
            left != right ? left > right : shape is null || !shape.HasDeclaredRange || shape.IsDownto;

        /// <summary><c>source(index)</c>, typed as one element of <paramref name="shape"/>.</summary>
        private static IrIndex Element(IrNode source, IrNode index, Variable? shape)
        {
            var (type, width) = ElementOf(shape);
            return new IrIndex(source, index, type, width);
        }

        /// <summary>The type and width of one element of <paramref name="source"/>.</summary>
        private static (IrTypeKind, int) ElementOf(Variable? source) =>
            source switch
            {
                // An integer element has no size of its own: the array's element width (its range's bits, v3.2.8 L2).
                { ElementShape: { } element } s => (VhdlTypes.KindOf(element), element.Size > 0 ? element.Size : s.ElementSize),
                { ElementSize: > 0 } s => (IrTypeKind.LogicVector, s.ElementSize),
                { Type: DATATYPES.STRING } => (IrTypeKind.Character, 8),
                _ => (IrTypeKind.Logic, 1),
            };

        /// <summary>An index value: fixed, an object, or an expression over objects.</summary>
        public IrNode IndexOf(IndexValue index) =>
            index.StaticValue is int fixedIndex ? Number(fixedIndex)
            : index.Source is { } source ? Object(source)
            : index.Compiled is { } compiled ? compiled.RootIn(scope)
            : new IrOpaque(index.Expression ?? string.Empty, "the index expression did not compile");

        /// <summary>An object with its index, slice and field selectors (<c>r.data(3)</c>).</summary>
        public IrNode Path(ValuePath path)
        {
            IrNode node = Object(path.Base);
            Variable? shape = path.Base;
            foreach (var step in path.Steps)
            {
                switch (step)
                {
                    case ValuePath.IndexStep { Right: null } one:
                        var (type, width) = ElementOf(shape);
                        node = new IrIndex(node, IndexOf(one.Left), type, width);
                        shape = shape?.ElementShape;
                        break;
                    case ValuePath.IndexStep range:
                        bool downto = range.Left.StaticValue is int l && range.Right!.StaticValue is int r
                            ? Downto(shape, l, r) : shape is null || !shape.HasDeclaredRange || shape.IsDownto;
                        int sliceWidth = range.Left.StaticValue is int a && range.Right!.StaticValue is int b ? Math.Abs(a - b) + 1 : 0;
                        node = new IrSlice(node, IndexOf(range.Left), IndexOf(range.Right!), downto,
                            node.Type is IrTypeKind.String ? IrTypeKind.String : IrTypeKind.LogicVector, sliceWidth);
                        break;
                    case ValuePath.FieldStep field:
                        var slot = shape?.Layout?.Field(field.Name);
                        node = new IrField(node, field.Name, slot is null ? IrTypeKind.Unknown : VhdlTypes.KindOf(slot.Shape), slot?.Width ?? 0)
                            { Offset = slot?.Offset ?? -1 };
                        shape = slot?.Shape;
                        break;
                }
            }
            return node;
        }
    }
}
