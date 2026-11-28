using System.Globalization;
using System.Text.RegularExpressions;
using Interpreter.Services;
using Parser.Models;

namespace Interpreter.Models;

/// <summary>
/// A VHDL time expression compiled once (v3.2.2): physical literals (<c>10 ns</c>,
/// <c>10ns</c>), numbers, time constants (also ones initialised by an expression,
/// <c>constant T2 : time := (3*PERIOD/4)</c>), objects, <c>now</c>, parentheses and
/// <c>+ - * /</c>, evaluated to femtoseconds (the resolution of VHDL time and of the engine,
/// G103). Constants (scope constants, generics, package constants) are folded when compiled;
/// a signal or a variable is read when evaluated (<c>wait for d</c>, G112). The one evaluator of
/// <c>after</c>, <c>reject</c> and <c>wait for</c>; it stays apart from <see cref="Ir.IrExpr"/>
/// because the expression evaluator has no physical units yet (v3.2.5).
/// </summary>
public sealed partial class TimeExpr
{
    [GeneratedRegex(@"\d[\d_]*(?:\.[\d_]+)?(?:[eE][+-]?\d+)?|[A-Za-z_]\w*|[()*/+-]")]
    private static partial Regex Lexeme();

    private const int MaxDepth = 8;

    private readonly Node _root;

    private TimeExpr(Node root) => _root = root;

    /// <summary>True when the value cannot change while simulating (no object read, no <c>now</c>).</summary>
    public bool IsStatic => _root.IsStatic;

    /// <summary>
    /// Compiles <paramref name="text"/> against <paramref name="scope"/> (null: literals and package
    /// constants only); null when it is not a well-formed time expression or names something unknown.
    /// </summary>
    public static TimeExpr? Compile(string text, HashSet<Variable>? scope) =>
        Compile(text, scope, depth: 0) is { } root ? new TimeExpr(root) : null;

    /// <summary>
    /// Evaluates <paramref name="text"/> against <paramref name="scope"/> once (constant declarations,
    /// literal delays): false when it is not a time or cannot be evaluated.
    /// </summary>
    public static bool TryEvaluateFs(string text, HashSet<Variable>? scope, out long fs)
    {
        fs = 0;
        return Compile(text, scope) is { } expr && expr.TryEvaluateFs(out fs);
    }

    /// <summary>The value in femtoseconds, rounded to the nearest one (as GHDL converts a real time).</summary>
    /// <returns>False when the expression is not a time (no unit) or cannot be evaluated now.</returns>
    public bool TryEvaluateFs(out long fs)
    {
        bool ok = _root.TryEvaluate(out double value, out bool isTime) & isTime;
        fs = ok ? (long)Math.Round(value, MidpointRounding.AwayFromZero) : 0;
        return ok;
    }

    private static Node? Compile(string text, HashSet<Variable>? scope, int depth)
    {
        Parser.Services.ParseProfile.RecordCompile();
        var tokens = Lexeme().Matches(text).Select(m => m.Value).ToList();
        int pos = 0;
        var node = new Reader(tokens, scope, depth).Sum(ref pos);
        return node is not null && pos == tokens.Count ? node : null;
    }

    /// <summary>Recursive-descent reader over the lexemes, building the tree once.</summary>
    private sealed class Reader(List<string> tokens, HashSet<Variable>? scope, int depth)
    {
        public Node? Sum(ref int pos)
        {
            var node = Product(ref pos);
            while (node is not null && pos < tokens.Count && tokens[pos] is "+" or "-")
            {
                char op = tokens[pos++][0];
                var rhs = Product(ref pos);
                node = rhs is null ? null : Node.Binary(op, node, rhs);
            }
            return node;
        }

        private Node? Product(ref int pos)
        {
            var node = Factor(ref pos);
            while (node is not null && pos < tokens.Count && tokens[pos] is "*" or "/")
            {
                char op = tokens[pos++][0];
                var rhs = Factor(ref pos);
                node = rhs is null ? null : Node.Binary(op, node, rhs);
            }
            return node;
        }

        private Node? Factor(ref int pos)
        {
            if (pos >= tokens.Count) return null;
            string t = tokens[pos++];
            if (t == "(")
            {
                var inner = Sum(ref pos);
                if (inner is null || pos >= tokens.Count || tokens[pos] != ")") return null;
                pos++;
                return inner;
            }
            if (t == "-") return Factor(ref pos) is { } negated ? Node.Negate(negated) : null;
            if (char.IsDigit(t[0]))
            {
                double value = double.Parse(t.Replace("_", ""), CultureInfo.InvariantCulture);
                if (pos < tokens.Count && PhysicalTime.UnitFs.TryGetValue(tokens[pos], out long unitFs))
                {
                    pos++;
                    return Node.Constant(value * unitFs, isTime: true);
                }
                return Node.Constant(value, isTime: false);
            }
            return Name(t);
        }

        /// <summary>
        /// <c>now</c>; an object in scope or a package constant. A constant is folded here (from its
        /// value text, compiled in turn); a signal or a variable is read when evaluated.
        /// </summary>
        private Node? Name(string name)
        {
            if (depth > MaxDepth) return null;
            if (name.Equals("now", StringComparison.OrdinalIgnoreCase)) return Node.Now;
            var inScope = scope is not null && scope.TryGetValue(new Variable { Name = name }, out var found) ? found : null;
            var obj = inScope ?? PackageRegistry.Instance.GetConstant(name);
            if (obj is null) return null;
            if (inScope is { IsConstant: false }) return Node.Read(obj, scope, depth);
            return Node.Fold(obj, scope, depth);
        }
    }

    /// <summary>A node of the compiled tree.</summary>
    private abstract class Node
    {
        public abstract bool IsStatic { get; }

        public abstract bool TryEvaluate(out double value, out bool isTime);

        public static Node Constant(double value, bool isTime) => new ConstantNode(value, isTime);

        public static Node Negate(Node operand) => new NegateNode(operand);

        public static Node Binary(char op, Node left, Node right) => new BinaryNode(op, left, right);

        public static readonly Node Now = new NowNode();

        public static Node Read(Variable obj, HashSet<Variable>? scope, int depth) => new ReadNode(obj, scope, depth);

        /// <summary>A constant's value, folded now; null-safe: an unreadable constant fails to compile.</summary>
        public static Node? Fold(Variable obj, HashSet<Variable>? scope, int depth) =>
            ValueOf(obj, scope, depth) is var (value, isTime) ? Constant(value, isTime) : null;

        /// <summary>
        /// A time object holds femtoseconds; anything else is read from its value: a number
        /// directly, other text as a time expression in turn.
        /// </summary>
        public static (double Value, bool IsTime)? ValueOf(Variable obj, HashSet<Variable>? scope, int depth)
        {
            if (PhysicalTime.IsTime(obj) && PhysicalTime.TryFs(obj.Value, out long fs)) return (fs, true);
            object? raw = obj.Value;
            string text = raw?.ToString() ?? string.Empty;
            if (raw is int or long || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return (double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture), false);
            return Compile(text, scope, depth + 1) is { } node && node.TryEvaluate(out double v, out bool t) ? (v, t) : null;
        }
    }

    private sealed class ConstantNode(double value, bool isTime) : Node
    {
        public override bool IsStatic => true;

        public override bool TryEvaluate(out double v, out bool t) { v = value; t = isTime; return true; }
    }

    private sealed class NegateNode(Node operand) : Node
    {
        public override bool IsStatic => operand.IsStatic;

        public override bool TryEvaluate(out double v, out bool t)
        {
            bool ok = operand.TryEvaluate(out v, out t);
            v = -v;
            return ok;
        }
    }

    private sealed class BinaryNode(char op, Node left, Node right) : Node
    {
        public override bool IsStatic => left.IsStatic && right.IsStatic;

        public override bool TryEvaluate(out double v, out bool t)
        {
            if (!left.TryEvaluate(out v, out t) || !right.TryEvaluate(out double r, out bool rt)) return false;
            switch (op)
            {
                case '+': v += r; t |= rt; break;
                case '-': v -= r; t |= rt; break;
                case '*': v *= r; t = t || rt; break;
                default:
                    if (r == 0) return false;
                    v /= r; t = t && !rt; break;
            }
            return true;
        }
    }

    private sealed class NowNode : Node
    {
        public override bool IsStatic => false;

        public override bool TryEvaluate(out double v, out bool t)
        {
            v = SignalAttributeHandler.Instance.NowFs; t = true; return true;
        }
    }

    /// <summary>A signal or a variable, read when evaluated.</summary>
    private sealed class ReadNode(Variable obj, HashSet<Variable>? scope, int depth) : Node
    {
        public override bool IsStatic => false;

        public override bool TryEvaluate(out double v, out bool t)
        {
            var read = ValueOf(obj, scope, depth);
            (v, t) = read ?? (0, false);
            return read is not null;
        }
    }
}
