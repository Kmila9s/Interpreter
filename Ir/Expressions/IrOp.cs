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
    /// <summary>Matching <c>?&lt;</c> (VHDL-2008; described, not evaluated, v3.3.1 C).</summary>
    MatchLt,
    /// <summary>Matching <c>?&lt;=</c> (VHDL-2008; described, not evaluated).</summary>
    MatchLe,
    /// <summary>Matching <c>?&gt;</c> (VHDL-2008; described, not evaluated).</summary>
    MatchGt,
    /// <summary>Matching <c>?&gt;=</c> (VHDL-2008; described, not evaluated).</summary>
    MatchGe,
}

/// <summary>What the IR knows of its operators: which compare, and the result widths (their spelling is the front-end's: <c>Interpreter.Vhdl.Lowering.VhdlOperators</c>, v3.3.1 C).</summary>
public static class IrOps
{
    /// <summary>True for the relational operators: their result is one boolean.</summary>
    public static bool IsComparison(IrOp op) => op is IrOp.Eq or IrOp.Ne or IrOp.Lt or IrOp.Le or IrOp.Gt or IrOp.Ge;

    /// <summary>
    /// The width of <paramref name="op"/>'s result over operands <paramref name="left"/> and
    /// <paramref name="right"/> bits wide (0 = unknown): a comparison or a matching comparison is 1,
    /// a concatenation the sum, the arithmetic of vectors the simulator's rule
    /// (<see cref="ArithmeticWidth"/>: <c>*</c> the sum, <c>/</c> the left,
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
        IrOp.MatchEq or IrOp.MatchNe or IrOp.MatchLt or IrOp.MatchLe or IrOp.MatchGt or IrOp.MatchGe => 1,
        IrOp.Concat => left > 0 && right > 0 ? left + right : 0,
        IrOp.Mul or IrOp.Div or IrOp.Mod or IrOp.Rem when left > 0 && right > 0 && !(leftInteger && rightInteger)
            => ArithmeticWidth(op, leftInteger ? null : left, rightInteger ? null : right),
        _ => Math.Max(left, right),
    };

    /// <summary>
    /// Width of the result of vector arithmetic: <c>+ -</c> the longer operand, <c>*</c> the sum (an integer operand
    /// counts as the vector's length), <c>/</c> the left length, <c>mod rem</c> the right length (the simulator's rule;
    /// numeric_std's, until v3.3.3 moves it behind the front-end).
    /// </summary>
    /// <param name="op">The operator.</param>
    /// <param name="left">Left length, or null for an integer operand.</param>
    /// <param name="right">Right length, or null for an integer operand.</param>
    public static int ArithmeticWidth(IrOp op, int? left, int? right)
    {
        int l = left ?? right ?? 1, r = right ?? left ?? 1;
        return op switch
        {
            IrOp.Mul => l + r,
            IrOp.Div => l,
            IrOp.Mod or IrOp.Rem => r,
            _ => Math.Max(l, r),
        };
    }
}
