using Interpreter.Ir.Expressions;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// How VHDL spells the IR's operators (v3.3.1 C, out of <see cref="IrOps"/>): the one table from a VHDL operator's
/// symbol to its <see cref="IrOp"/>, used when a VHDL expression is lowered and by the VHDL operators' semantics.
/// </summary>
internal static class VhdlOperators
{
    private static readonly Dictionary<string, IrOp> BySymbol = new(StringComparer.OrdinalIgnoreCase)
    {
        ["and"] = IrOp.And, ["or"] = IrOp.Or, ["nand"] = IrOp.Nand, ["nor"] = IrOp.Nor,
        ["xor"] = IrOp.Xor, ["xnor"] = IrOp.Xnor, ["not"] = IrOp.Not, ["abs"] = IrOp.Abs, ["??"] = IrOp.Condition,
        ["+"] = IrOp.Add, ["-"] = IrOp.Sub, ["*"] = IrOp.Mul, ["/"] = IrOp.Div,
        ["mod"] = IrOp.Mod, ["rem"] = IrOp.Rem, ["**"] = IrOp.Pow,
        ["="] = IrOp.Eq, ["/="] = IrOp.Ne, ["!="] = IrOp.Ne, ["<"] = IrOp.Lt, ["<="] = IrOp.Le, [">"] = IrOp.Gt, [">="] = IrOp.Ge,
        ["?="] = IrOp.MatchEq, ["?/="] = IrOp.MatchNe,
        ["?<"] = IrOp.MatchLt, ["?<="] = IrOp.MatchLe, ["?>"] = IrOp.MatchGt, ["?>="] = IrOp.MatchGe,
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
            $"internal: the operator '{symbol}' has no IR form (VhdlOperators covers every operator of Constants.OPERATORS and LOGIC_OPERATORS)");

    /// <summary>True when <paramref name="symbol"/> is an operator the IR describes.</summary>
    public static bool IsKnown(string symbol) => BySymbol.ContainsKey(symbol.Trim());
}
