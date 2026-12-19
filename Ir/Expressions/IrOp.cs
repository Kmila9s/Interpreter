using Interpreter.Vhdl.Semantics;


namespace Interpreter.Ir.Expressions;

/// <summary>The operators of an expression, language-neutral (v3.2.4 D).</summary>
public enum IrOp
{
    /// <summary><c>and</c> (on an <see cref="IrUnary"/>: the reduction).</summary>
    And,
    /// <summary><c>or</c> (on an <see cref="IrUnary"/>: the reduction).</summary>
    Or,
    /// <summary><c>nand</c> (on an <see cref="IrUnary"/>: the reduction).</summary>
    Nand,
    /// <summary><c>nor</c> (on an <see cref="IrUnary"/>: the reduction).</summary>
    Nor,
    /// <summary><c>xor</c> (on an <see cref="IrUnary"/>: the reduction).</summary>
    Xor,
    /// <summary><c>xnor</c> (on an <see cref="IrUnary"/>: the reduction).</summary>
    Xnor,
    /// <summary><c>not</c>.</summary>
    Not,
    /// <summary><c>abs</c>.</summary>
    Abs,
    /// <summary><c>??</c> (condition operator).</summary>
    Condition,
    /// <summary>Unary minus (<c>-x</c>).</summary>
    Negate,
    /// <summary>Unary plus (<c>+x</c>).</summary>
    Identity,
    /// <summary><c>+</c>.</summary>
    Add,
    /// <summary><c>-</c>.</summary>
    Sub,
    /// <summary><c>*</c>.</summary>
    Mul,
    /// <summary><c>/</c>.</summary>
    Div,
    /// <summary><c>mod</c>.</summary>
    Mod,
    /// <summary><c>rem</c>.</summary>
    Rem,
    /// <summary><c>**</c>.</summary>
    Pow,
    /// <summary><c>=</c>.</summary>
    Eq,
    /// <summary><c>/=</c>.</summary>
    Ne,
    /// <summary><c>&lt;</c>.</summary>
    Lt,
    /// <summary><c>&lt;=</c> (relational).</summary>
    Le,
    /// <summary><c>&gt;</c>.</summary>
    Gt,
    /// <summary><c>&gt;=</c>.</summary>
    Ge,
    /// <summary><c>?=</c>.</summary>
    MatchEq,
    /// <summary><c>?/=</c>.</summary>
    MatchNe,
    /// <summary><c>sll</c>.</summary>
    Sll,
    /// <summary><c>srl</c>.</summary>
    Srl,
    /// <summary><c>sla</c>.</summary>
    Sla,
    /// <summary><c>sra</c>.</summary>
    Sra,
    /// <summary><c>rol</c>.</summary>
    Rol,
    /// <summary><c>ror</c>.</summary>
    Ror,
    /// <summary><c>&amp;</c> (concatenation).</summary>
    Concat,
}

/// <summary>The one table between the engine's operators and <see cref="IrOp"/>, and the result widths.</summary>
public static class IrOps
{
    private static readonly Dictionary<string, IrOp> BySymbol = new(StringComparer.OrdinalIgnoreCase)
    {
        ["and"] = IrOp.And, ["or"] = IrOp.Or, ["nand"] = IrOp.Nand, ["nor"] = IrOp.Nor,
        ["xor"] = IrOp.Xor, ["xnor"] = IrOp.Xnor, ["not"] = IrOp.Not, ["abs"] = IrOp.Abs, ["??"] = IrOp.Condition,
        ["+"] = IrOp.Add, ["-"] = IrOp.Sub, ["*"] = IrOp.Mul, ["/"] = IrOp.Div,
        ["mod"] = IrOp.Mod, ["rem"] = IrOp.Rem, ["**"] = IrOp.Pow,
        ["="] = IrOp.Eq, ["/="] = IrOp.Ne, ["!="] = IrOp.Ne, ["<"] = IrOp.Lt, ["<="] = IrOp.Le, [">"] = IrOp.Gt, [">="] = IrOp.Ge,
        ["?="] = IrOp.MatchEq, ["?/="] = IrOp.MatchNe,
        ["sll"] = IrOp.Sll, ["srl"] = IrOp.Srl, ["sla"] = IrOp.Sla, ["sra"] = IrOp.Sra, ["rol"] = IrOp.Rol, ["ror"] = IrOp.Ror,
        ["&"] = IrOp.Concat,
    };

    /// <summary>The IR operator of the engine operator <paramref name="op"/>.</summary>
    /// <exception cref="InvalidOperationException">The operator has no IR form (an engine invariant).</exception>
    public static IrOp Of(Operator op) => Of(op.OperatorName);

    /// <summary>The IR operator written <paramref name="symbol"/>.</summary>
    /// <exception cref="InvalidOperationException">The operator has no IR form (an engine invariant).</exception>
    public static IrOp Of(string symbol) =>
        BySymbol.TryGetValue(symbol.Trim(), out var op) ? op
        : throw new InvalidOperationException(
            $"internal: the operator '{symbol}' has no IR form (IrOps covers every operator of Constants.OPERATORS and LOGIC_OPERATORS)");

    /// <summary>True when <paramref name="symbol"/> is an operator the IR describes.</summary>
    public static bool IsKnown(string symbol) => BySymbol.ContainsKey(symbol.Trim());

    /// <summary>True for the relational operators: their result is one boolean.</summary>
    public static bool IsComparison(IrOp op) => op is IrOp.Eq or IrOp.Ne or IrOp.Lt or IrOp.Le or IrOp.Gt or IrOp.Ge;

    /// <summary>
    /// The width of <paramref name="op"/>'s result over operands <paramref name="left"/> and
    /// <paramref name="right"/> bits wide (0 = unknown): a comparison or a matching comparison is 1,
    /// a concatenation the sum, the arithmetic of vectors the simulator's rule
    /// (<see cref="Interpreter.Engine.Models.LogicVector.ResultWidth"/>: <c>*</c> the sum, <c>/</c> the left,
    /// <c>mod</c>/<c>rem</c> the right), anything else the wider operand.
    /// </summary>
    /// <param name="op">The operator.</param>
    /// <param name="left">The left operand's width (0 = unknown).</param>
    /// <param name="right">The right operand's width (0 = unknown).</param>
    /// <param name="leftInteger">The left operand is an integer (it takes the other operand's width in vector arithmetic).</param>
    /// <param name="rightInteger">The right operand is an integer.</param>
    public static int ResultWidth(IrOp op, int left, int right, bool leftInteger = false, bool rightInteger = false) => op switch
    {
        _ when IsComparison(op) => 1,
        IrOp.MatchEq or IrOp.MatchNe => 1,
        IrOp.Concat => left > 0 && right > 0 ? left + right : 0,
        IrOp.Mul or IrOp.Div or IrOp.Mod or IrOp.Rem when left > 0 && right > 0 && !(leftInteger && rightInteger)
            => Interpreter.Engine.Models.LogicVector.ResultWidth(op switch { IrOp.Mul => "*", IrOp.Div => "/", IrOp.Mod => "mod", _ => "rem" },
                leftInteger ? null : left, rightInteger ? null : right),
        _ => Math.Max(left, right),
    };
}
