using System.Globalization;
using System.Numerics;
using Interpreter.Ir;
using Interpreter.Ir.Values;
using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;
using static Parser.Models.Constants;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// The operator over packed values (v3.2.5 C): each operator and the evaluator's retagging of a
/// result (type, width, type mark), applied to an <see cref="IrValue"/> and its <see cref="OperandForm"/>,
/// so the evaluator allocates no temporaries. The only implementation of the operators (C8 removed the
/// one over <see cref="Variable"/> objects).
/// </summary>
public partial class Operator
{
    /// <inheritdoc cref="Interpreter.Ir.Expressions.IIrBinaryKernel.Apply"/>
    IrValue Interpreter.Ir.Expressions.IIrBinaryKernel.Apply(Ir.Values.EvalContext ctx, IrValue l, Ir.Values.IrForm lf, IrValue r, Ir.Values.IrForm rf, out Ir.Values.IrForm form)
    {
        var value = Apply(ctx, l, VhdlForms.Of(lf, OperatorName), r, VhdlForms.Of(rf, OperatorName), out var f);
        form = f;
        return value;
    }

    /// <inheritdoc cref="Interpreter.Ir.Expressions.IIrUnaryKernel.Apply"/>
    IrValue Interpreter.Ir.Expressions.IIrUnaryKernel.Apply(Ir.Values.EvalContext ctx, IrValue v, Ir.Values.IrForm vf, out Ir.Values.IrForm form)
    {
        var value = Apply(ctx, v, VhdlForms.Of(vf, OperatorName), out var f);
        form = f;
        return value;
    }

    /// <summary>
    /// <paramref name="l"/> op <paramref name="r"/>, and the form of the result (the evaluator's
    /// rules: the left type, a vector for an arithmetic result in bits, a boolean for a comparison,
    /// a string or vector for <c>&amp;</c>; the numeric_std type mark of the operands).
    /// </summary>
    /// <param name="ctx">The run: its rules (a strict one stops where GHDL stops) and where its warnings go.</param>
    public IrValue Apply(Ir.Values.EvalContext ctx, IrValue l, OperandForm lf, IrValue r, OperandForm rf, out OperandForm form)
    {
        if (lf.Type != rf.Type) (l, lf, r, rf) = (Natural(l, lf, rf), NaturalForm(lf, rf), Natural(r, rf, lf), NaturalForm(rf, lf));
        object? result = Solve(ctx, l, lf, r, rf);
        var type = lf.Type;
        object? value = ValueSetter.As(result, type);
        int size = 0;
        if (OperatorType == OperatorType.ARITH_OPERATION && value is string) type = DATATYPES.STD_LOGIC_VECTOR;
        if (OperatorType == OperatorType.COMPARATION)
        {
            type = DATATYPES.BOOLEAN;
            value = value switch { bool b => b, string s => bool.TryParse(s, out var pb) && pb, _ => false };
        }
        else if (string.Equals(OperatorName, "&", StringComparison.Ordinal))
        {
            bool text = lf.Type is DATATYPES.STRING or DATATYPES.CHARACTER || rf.Type is DATATYPES.STRING or DATATYPES.CHARACTER;
            type = text ? DATATYPES.STRING : DATATYPES.STD_LOGIC_VECTOR;
            if (text && value is string unquote) value = Variable.UnquoteText(unquote);   // the STRING setter
            if (value is string concat) size = concat.Length;
        }
        if (type == DATATYPES.STD_LOGIC_VECTOR && value is string bits) size = bits.Length;
        form = new OperandForm(type, (type == DATATYPES.STD_LOGIC_VECTOR ? null : TimeResultMark(lf.TypeMark, rf.TypeMark)) ?? ResultMark(lf.TypeMark, rf.TypeMark), size, false, "Temp", null, BoxedShapes.Of(value)) { Arith = _resultArith };
        return IrValues.Of(value ?? new object(), form.Kind);
    }

    /// <summary>
    /// The mark of a physical result (LRM 9.2.7, v3.2.5 E): <c>time × n</c>, <c>n × time</c>, <c>time / n</c>
    /// and <c>time ± time</c> are times; <c>time / time</c> is a universal integer; null when no
    /// operand is a time or the result is a vector (the other rules apply).
    /// </summary>
    private string? TimeResultMark(string? left, string? right)
    {
        bool l = PhysicalTime.IsTimeMark(left), r = PhysicalTime.IsTimeMark(right);
        if (!l && !r) return null;
        return OperatorName switch
        {
            "*" => PhysicalTime.TypeMark,
            "/" when l && r => "integer",
            "/" when l => PhysicalTime.TypeMark,
            "+" or "-" when l && r => PhysicalTime.TypeMark,
            _ => null,
        };
    }

    /// <summary>The unary operator (<c>not</c>, <c>abs</c>, <c>??</c>, reductions) on <paramref name="v"/>, and the form of the result.</summary>
    public IrValue Apply(Ir.Values.EvalContext ctx, IrValue v, OperandForm vf, out OperandForm form)
    {
        // A reduction (`or v`, VHDL-2008) gives one std_logic, not a vector of its operand's type (C24b: `or (v) = '1'`).
        var type = !IsReduction ? vf.Type
            : vf.Type == DATATYPES.BIT || string.Equals(vf.TypeMark, "bit_vector", StringComparison.OrdinalIgnoreCase) ? DATATYPES.BIT
            : DATATYPES.STD_LOGIC;   // the element type: bit of a bit_vector
        object? value = ValueSetter.As(SolveUnary(v, vf), type);
        int size = type == DATATYPES.STD_LOGIC_VECTOR && value is string bits ? bits.Length : 0;
        form = new OperandForm(type, IsReduction ? null : vf.TypeMark, size, false, "Temp", null, BoxedShapes.Of(value)) { Arith = _resultArith };
        return IrValues.Of(value ?? new object(), form.Kind);
    }

    private static int Position(IReadOnlyList<string> literals, string literal)
    {
        for (int i = 0; i < literals.Count; i++)
            if (literals[i].Equals(literal, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>An operand as an error names it: its name (unless a temporary), type and value.</summary>
    private static string Shown(OperandForm f, IrValue v)
    {
        string type = f.Type.ToString().ToLowerInvariant();
        string value = Text(v);
        return f.Name is "Temp" or "" || f.Name.StartsWith("Literal", StringComparison.Ordinal)
            ? $"the {type} '{value}'" : $"\"{f.Name}\" ({type} '{value}')";
    }

    // Rule 26 (v3.2.5 I4j): operand types GHDL has no operator for, given their natural meaning —
    // a std_logic in a boolean operation is "= '1'", a std_logic in integer arithmetic is 0 or 1.
    // The analysis already said so (ExpressionCompiler.CheckOperandTypes); here only the value.
    // The one rule, shared with the analysis (ExpressionCompiler.StaticResult, v3.2.7 S4).
    private bool LogicAsBoolean(OperandForm own, OperandForm other) => LogicAsBoolean(_op, own.Type, other.Type);

    private bool LogicAsInteger(OperandForm own, OperandForm other) => LogicAsInteger(OperatorType, own.Type, other.Type);

    /// <summary>A one-bit logic operand (<c>std_logic</c>, <c>bit</c>).</summary>
    internal static bool IsLogic(DATATYPES? type) => type is DATATYPES.STD_LOGIC or DATATYPES.BIT;

    /// <summary>
    /// Rule 26: <paramref name="own"/>, a logic bit, in the boolean operation <paramref name="op"/> (lower case) with a
    /// boolean reads as <c>= '1'</c>.
    /// </summary>
    internal static bool LogicAsBoolean(string op, DATATYPES? own, DATATYPES? other) =>
        op is "and" or "or" or "xor" or "nand" or "nor" or "xnor" && IsLogic(own) && other == DATATYPES.BOOLEAN;

    /// <summary>Rule 26: <paramref name="own"/>, a logic bit, in integer arithmetic reads as 0 or 1.</summary>
    internal static bool LogicAsInteger(OperatorType kind, DATATYPES? own, DATATYPES? other) =>
        kind == OperatorType.ARITH_OPERATION && IsLogic(own) && other is DATATYPES.INTEGER or DATATYPES.NATURAL;

    private IrValue Natural(IrValue v, OperandForm own, OperandForm other) =>
        LogicAsBoolean(own, other) ? IrValues.Of(Truth.Of(v), IrTypeKind.Boolean)
        : LogicAsInteger(own, other) ? IrValues.Of(Truth.Of(v) ? 1 : 0, IrTypeKind.Integer)
        : v;

    private OperandForm NaturalForm(OperandForm own, OperandForm other) =>
        LogicAsBoolean(own, other) ? own with { Type = DATATYPES.BOOLEAN, Size = 0 }
        : LogicAsInteger(own, other) ? own with { Type = DATATYPES.INTEGER, Size = 0 }
        : own;

    private static string? ResultMark(string? left, string? right)
    {
        var l = TypeMarks.SignednessOf(left);
        var r = TypeMarks.SignednessOf(right);
        if (l == Signedness.Signed || r == Signedness.Signed) return "signed";
        if (l == Signedness.Unsigned || r == Signedness.Unsigned) return "unsigned";
        return left ?? right;
    }

    // ── The binary operator ─────────────────────────────────────────────────────────────────

    private object? Solve(Ir.Values.EvalContext ctx, IrValue l, OperandForm lf, IrValue r, OperandForm rf)
    {
        if (string.Equals(OperatorName, "&", StringComparison.Ordinal))
            return IsText(lf) || IsText(rf) ? Text(l) + Text(r) : ConcatBits(l, lf) + ConcatBits(r, rf);
        if (lf.Type != rf.Type && !lf.IsStub && !rf.IsStub && !Coercible(lf, rf))
            throw new SimulationRuntimeException(
                $"the operator \"{OperatorName}\" is not defined between {Shown(lf, l)} and {Shown(rf, r)} (GHDL: no function declarations for operator \"{OperatorName}\")");
        switch (OperatorType)
        {
            case OperatorType.ASSIGNATION:
                return Box(r, rf);
            case OperatorType.COMPARATION:
                return Compare(ctx, l, lf, r, rf);
            case OperatorType.LOGIC_OPERATION:
                return lf.Type switch
                {
                    DATATYPES.STD_LOGIC or DATATYPES.BIT => ScalarLogic(l, r),
                    DATATYPES.STD_LOGIC_VECTOR => VectorLogic(ctx, l, lf, r, rf),
                    DATATYPES.BOOLEAN => BooleanLogic(l, r),
                    _ => new object(),
                };
            case OperatorType.ARITH_OPERATION:
                return Arith(ctx, l, lf, r, rf);
            default:
                throw new InvalidOperationException(
                    $"internal: the operator '{OperatorName}' ({OperatorType}) has no evaluation rule for {lf.Type} '{Text(l)}' and {rf.Type} '{Text(r)}'");
        }
    }

    // Both operands are read first (a malformed one throws even when the operator has no table).
    private object ScalarLogic(IrValue l, IrValue r)
    {
        char a = ScalarChar(l), b = ScalarChar(r);
        return LogicFunction is { } op ? op(a, b) : 'U';
    }

    private object Compare(Ir.Values.EvalContext ctx, IrValue l, OperandForm lf, IrValue r, OperandForm rf)
    {
        if (IsText(lf) || IsText(rf)) return Relational(string.CompareOrdinal(Text(l), Text(r)));
        if (lf.Type == DATATYPES.STD_LOGIC_VECTOR || rf.Type == DATATYPES.STD_LOGIC_VECTOR) return VectorCompare(ctx, l, lf, r, rf);
        switch (lf.Type)
        {
            case DATATYPES.BOOLEAN:
                bool ok1 = bool.TryParse(Text(l), out bool b1), ok2 = bool.TryParse(Text(r), out bool b2);
                return _op switch
                {
                    "=" => ok1 && ok2 && b1 == b2,
                    "!=" or "/=" => !ok1 || !ok2 || b1 != b2,
                    // G134: boolean is an enumeration (false, true): the relational operators order it.
                    _ when ok1 && ok2 => Relational(b1.CompareTo(b2)),
                    _ => throw new SimulationRuntimeException(
                        $"the operator \"{OperatorName}\" needs two booleans, got {Shown(lf, l)} and {Shown(rf, r)}"),
                };
            case DATATYPES.STD_LOGIC:
            case DATATYPES.BIT:
            {
                string s1 = StripLiteralQuotes(Text(l)), s2 = StripLiteralQuotes(Text(r));
                if (s1.Length != 1 || s2.Length != 1)
                    return OperatorName is "=" ? s1 == s2 : OperatorName is "/=" or "!=" && s1 != s2;
                return Relational(StdLogic.Values.IndexOf(StdLogic.Norm(s1[0])).CompareTo(StdLogic.Values.IndexOf(StdLogic.Norm(s2[0]))));
            }
            case DATATYPES.INTEGER:
            case DATATYPES.NATURAL:
            {
                // Reals (v3.2.5 E): ordered and compared by value, also against an integral-looking real (1.0 vs 1.5).
                if ((lf.Kind == IrTypeKind.Real || rf.Kind == IrTypeKind.Real || l.Kind == IrValueKind.Real || r.Kind == IrValueKind.Real)
                    && IsNumber(l) && IsNumber(r))
                    return Relational(Double(l).CompareTo(Double(r)));
                bool i1ok = TryInteger(l, out var i1), i2ok = TryInteger(r, out var i2);
                if (!i1ok && !i2ok)
                {
                    string s1 = Text(l), s2 = Text(r);
                    if (_op == "=") return s1.Equals(s2, StringComparison.Ordinal);
                    if (_op is "!=" or "/=") return !s1.Equals(s2, StringComparison.Ordinal);
                    // Reals (held as text or double): ordered by value.
                    if (double.TryParse(s1, NumberStyles.Float, CultureInfo.InvariantCulture, out double d1)
                        && double.TryParse(s2, NumberStyles.Float, CultureInfo.InvariantCulture, out double d2))
                        return Relational(d1.CompareTo(d2));
                    // C21: an enumeration is ordered by the position of its literals (LRM 9.2.3).
                    if ((lf.EnumLiterals ?? rf.EnumLiterals) is { } literals
                        && Position(literals, s1) is >= 0 and var p1 && Position(literals, s2) is >= 0 and var p2)
                        return Relational(p1.CompareTo(p2));
                    throw new SimulationRuntimeException(
                        $"the operator \"{OperatorName}\" cannot order {Shown(lf, l)} and {Shown(rf, r)}: they are not literals of one enumeration");
                }
                return Relational(i1.CompareTo(i2));
            }
            default:
                throw new SimulationRuntimeException(
                    $"the operator \"{OperatorName}\" cannot compare {Shown(lf, l)} with {Shown(rf, r)}: no comparison is defined for {lf.Type.ToString().ToLowerInvariant()}");
        }
    }

    private object VectorCompare(Ir.Values.EvalContext ctx, IrValue l, OperandForm lf, IrValue r, OperandForm rf)
    {
        bool relational = OperatorName is not ("=" or "/=" or "!=");
        bool numeric = lf.Type != rf.Type || relational || IsNumericStd(lf) || IsNumericStd(rf);
        if (!numeric)
            return Relational(string.Equals(StripLiteralQuotes(Text(l)), StripLiteralQuotes(Text(r)), StringComparison.Ordinal) ? 0 : 1);
        if (HasMeta(l, lf) || HasMeta(r, rf))
        {
            bool ne = OperatorName is "/=" or "!=";
            NumericStdWarning(ctx, $"\"{(ne ? "/=" : OperatorName)}\": metavalue detected, returning {(ne ? "TRUE" : "FALSE")}");
            return ne;
        }
        if (!TryNumber(l, lf, out var a) || !TryNumber(r, rf, out var b)) return OperatorName is "/=" or "!=";
        return Relational(a.CompareTo(b));
    }

    private object VectorLogic(Ir.Values.EvalContext ctx, IrValue l, OperandForm lf, IrValue r, OperandForm rf)
    {
        if (_op is "sll" or "srl" or "sla" or "sra" or "rol" or "ror")
        {
            TryInteger(r, out var n);
            return NumericStd.Shift(StripLiteralQuotes(Text(l)), OperatorName, (long)n, SignednessOf(lf));
        }
        string clean1 = StripLiteralQuotes(Text(l)), clean2 = StripLiteralQuotes(Text(r));
        int size1 = lf.Size > 0 ? lf.Size : clean1.Length, size2 = rf.Size > 0 ? rf.Size : clean2.Length;
        if (size1 != size2)
        {
            // GHDL stops the simulation (an assertion of STD_LOGIC_1164); the strict run does too.
            // Otherwise the shorter operand is extended with '0' on the left (rule 26, I4j).
            if (ctx.Strict)
                throw new SimulationRuntimeException(
                    $"arguments of overloaded '{OperatorName}' operator are not of the same length: '{lf.Name}' has {size1} bits, '{rf.Name}' has {size2} bits");
            int width = Math.Max(size1, size2);
            ctx.Padding = $"arguments of overloaded '{OperatorName}' operator are not of the same length ('{lf.Name}' has {size1} bits, '{rf.Name}' {size2})";
            (clean1, clean2, size1, size2) = (clean1.PadLeft(width, '0'), clean2.PadLeft(width, '0'), width, width);
        }
        if (clean1.Length < size1) clean1 = clean1.PadLeft(size1, '0');
        if (clean2.Length < size2) clean2 = clean2.PadLeft(size2, '0');
        if (OperatorName is "?=" or "?/=")
        {
            char eq = StdLogic.MatchEq(clean1, clean2);
            return OperatorName == "?=" ? eq : StdLogic.Not(eq);
        }
        return LogicFunction is { } op ? StdLogic.Vector(op, clean1, clean2) : new string('U', size1);
    }

    private object BooleanLogic(IrValue l, IrValue r)
    {
        bool b1 = Truth.Of(l), b2 = Truth.Of(r);
        return _op switch
        {
            "and" => b1 && b2,
            "or" => b1 || b2,
            "nand" => !(b1 && b2),
            "nor" => !(b1 || b2),
            "xor" => b1 != b2,
            "xnor" => b1 == b2,
            _ => false,
        };
    }

    private object Arith(Ir.Values.EvalContext ctx, IrValue l, OperandForm lf, IrValue r, OperandForm rf)
    {
        string op = _op;
        bool leftVec = lf.Type == DATATYPES.STD_LOGIC_VECTOR, rightVec = rf.Type == DATATYPES.STD_LOGIC_VECTOR;
        if (leftVec || rightVec)
        {
            if (lf.IsStub || rf.IsStub) return 0;
            string lb = StripLiteralQuotes(Text(l)), rb = StripLiteralQuotes(Text(r));
            int width = Interpreter.Ir.Expressions.IrOps.ArithmeticWidth(Interpreter.Vhdl.Lowering.VhdlOperators.Of(op), leftVec ? Math.Max(1, lb.Length) : null, rightVec ? Math.Max(1, rb.Length) : null);
            if (HasMeta(l, lf) || HasMeta(r, rf))
            {
                if (!IsNumericStd(lf) && !IsNumericStd(rf))
                    ctx.Simulation.Reports.Emit("There is an 'U'|'X'|'W'|'Z'|'-' in an arithmetic operand, the result will be 'X'(es).", "assertion warning", file: "std_logic_arith-body.vhdl");
                return new string('X', width);
            }
            if (!TryNumber(l, lf, out var a) || !TryNumber(r, rf, out var b)) return new string('X', width);
            return LogicVector.FromInteger(NumericStd.Apply(op, a, b), width);
        }
        if (lf.IsStub || rf.IsStub) return 0;
        if (lf.Type is not (DATATYPES.INTEGER or DATATYPES.NATURAL) || rf.Type is not (DATATYPES.INTEGER or DATATYPES.NATURAL))
            throw new SimulationRuntimeException(
                $"the operator \"{OperatorName}\" is arithmetic on integers; it got {Shown(lf, l)} and {Shown(rf, r)} (GHDL: no function declarations for operator \"{OperatorName}\")");
        bool time = PhysicalTime.IsTimeMark(lf.TypeMark) || PhysicalTime.IsTimeMark(rf.TypeMark);
        if (!IsIntegral(l) || !IsIntegral(r))
        {
            double real = IntegerArithmetic.ApplyReal(OperatorName, Double(l), Double(r));
            // time × real, real × time, time / real (G131): a time, rounded to the femtosecond as GHDL does.
            bool timeResult = OperatorName == "*" && time || OperatorName == "/" && PhysicalTime.IsTimeMark(lf.TypeMark);
            return timeResult ? (object)(long)Math.Round(real, MidpointRounding.AwayFromZero) : real;
        }
        TryInteger(l, out var x);
        TryInteger(r, out var y);
        var result = NumericStd.Apply(op, x, y);
        return time ? (object)(long)result : NumericStd.ToInt32(result);
    }

    // ── The unary operator ─────────────────────────────────

    private object SolveUnary(IrValue v, OperandForm vf)
    {
        if (v.Kind == IrValueKind.Boolean) return !v.Bool;
        string s = StripLiteralQuotes(Text(v));
        if (string.Equals(s, "True", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(s, "False", StringComparison.OrdinalIgnoreCase)) return true;
        if (IsReduction)
        {
            var (baseOp, invert) = _op switch
            {
                "nand" => ("and", true), "nor" => ("or", true), "xnor" => ("xor", true), var n => (n, false),
            };
            char reduced = StdLogic.Reduce(StdLogic.Binary(baseOp)!, s, baseOp == "and" ? '1' : '0');
            return invert ? StdLogic.Not(reduced) : reduced;
        }
        if (OperatorName == "??") return s.Length == 1 && StdLogic.Condition(s[0]);
        if (OperatorName.Equals("abs", StringComparison.OrdinalIgnoreCase))
        {
            if (vf.Type == DATATYPES.STD_LOGIC_VECTOR)
                return StdLogic.IsX(s) ? new string('X', s.Length)
                    : LogicVector.TryToInteger(s, SignednessOf(vf) == Signedness.Signed, out var n) ? LogicVector.FromInteger(BigInteger.Abs(n), s.Length) : s;
            if (vf.Kind == IrTypeKind.Real || !IsIntegral(v)) return Math.Abs(Double(v));   // abs of a real (C20)
            return TryInteger(v, out var m) ? NumericStd.ToInt32(BigInteger.Abs(m))
                : throw new SimulationRuntimeException($"abs is not defined for {Shown(vf, v)}");
        }
        if (s.Length == 0) return '1';
        if (!OperatorName.Equals("not", StringComparison.OrdinalIgnoreCase)) return '0';
        bool isVector = vf.Type == DATATYPES.STD_LOGIC_VECTOR || (s.Length > 1 && StdLogic.IsVector(s));
        return isVector ? StdLogic.Not(s) : StdLogic.Not(s[0]);
    }

    // ── Reads of a packed value, as the Variable branches read Value ──────────────────────

    /// <summary>The value's text, as <c>Value?.ToString()</c> gave it (the value reads back to it, plan v325 B).</summary>
    private static string Text(IrValue v) => v.ToString();

    private static bool IsText(OperandForm f) => f.Type is DATATYPES.STRING or DATATYPES.CHARACTER;

    private static bool IsNumericStd(OperandForm f) => TypeMarks.SignednessOf(f.TypeMark) != Signedness.None;

    internal static Signedness SignednessOf(OperandForm f) =>
        TypeMarks.SignednessOf(f.TypeMark) is var s and not Signedness.None ? s : f.Arith;

    // The arithmetic of this operator's result (a "Temp" of no type mark), fixed when the
    // expression is compiled (v3.2.5 C7).
    private readonly Signedness _resultArith;

    private static bool HasMeta(IrValue v, OperandForm f) =>
        f.Type == DATATYPES.STD_LOGIC_VECTOR && StdLogic.IsX(StripLiteralQuotes(Text(v)));

    internal static bool TryInteger(IrValue v, out BigInteger value)
    {
        switch (v.Kind)
        {
            case IrValueKind.Integer: value = v.Big; return true;
            case IrValueKind.Time: value = v.Int64; return true;
            case IrValueKind.Boolean: value = 0; return false;
        }
        return BigInteger.TryParse(Text(v).Trim(), out value);
    }

    /// <summary>The number a packed operand stands for: a vector by its signedness, an integer by its value.</summary>
    internal static bool TryNumber(IrValue v, OperandForm f, out BigInteger value) =>
        f.Type == DATATYPES.STD_LOGIC_VECTOR
            ? LogicVector.TryToInteger(StripLiteralQuotes(Text(v)), SignednessOf(f) == Signedness.Signed, out value)
            : TryInteger(v, out value);

    private static bool IsIntegral(IrValue v) => v.Kind is IrValueKind.Integer or IrValueKind.Time
        || v.Kind != IrValueKind.Real && !IsRealText(Text(v));

    // A real written as text: a number with a point or an exponent (`2.5`, `1.0e-3`), never a name (`IDLE`).
    internal static bool IsRealText(string s) =>
        (s.Contains('.') || s.Contains('e', StringComparison.OrdinalIgnoreCase))
        && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    // True when the value is a number (an integer, a time or a real), so it orders with a real by value.
    private static bool IsNumber(IrValue v) => v.Kind is IrValueKind.Integer or IrValueKind.Time or IrValueKind.Real
        || double.TryParse(Text(v), NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static double Double(IrValue v) => v.Kind switch
    {
        IrValueKind.Real => v.Double,
        IrValueKind.Integer or IrValueKind.Time => v.Int64,
        _ => double.TryParse(Text(v), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0,
    };

    private static char ScalarChar(IrValue v)
    {
        string s = StripLiteralQuotes(Text(v));
        return s.Length == 1 ? s[0] : Convert.ToChar(s);
    }

    private static string ConcatBits(IrValue v, OperandForm f)
    {
        if (v.Kind == IrValueKind.None) return "0";
        string s = Text(v).Replace("\"", string.Empty).Replace("'", string.Empty);
        if (f.Type is DATATYPES.INTEGER or DATATYPES.NATURAL && int.TryParse(s, out int iv))
        {
            int width = f.Size > 0 ? f.Size : Math.Max(1, (int)Math.Ceiling(Math.Log2(iv + 1)));
            return Convert.ToString(iv, 2).PadLeft(width, '0');
        }
        return s.Length == 0 ? "0" : s;
    }

    private static bool Coercible(OperandForm left, OperandForm right) =>
        (left.Type is DATATYPES.INTEGER or DATATYPES.NATURAL && right.Type == DATATYPES.STD_LOGIC_VECTOR)
        || (left.Type == DATATYPES.STD_LOGIC_VECTOR && right.Type is DATATYPES.INTEGER or DATATYPES.NATURAL)
        || (left.Type == DATATYPES.INTEGER && right.Type == DATATYPES.NATURAL)
        || (left.Type == DATATYPES.NATURAL && right.Type == DATATYPES.INTEGER)
        || (left.Type == DATATYPES.STD_LOGIC && right.Type == DATATYPES.BIT)
        || (left.Type == DATATYPES.BIT && right.Type == DATATYPES.STD_LOGIC)
        || IsText(left) || IsText(right)
        || left.Type == DATATYPES.UNKNOWN || right.Type == DATATYPES.UNKNOWN;

    /// <summary>
    /// The value as the engine's boxed values held it (temporary, plan v325CD A4): logic values and
    /// text as strings, an integer as <c>int</c> (a time, or one beyond 32 bits, as <c>long</c>),
    /// booleans and reals as themselves.
    /// </summary>
    internal static object? Box(IrValue v, OperandForm? form) => Box(v, form?.Boxed ?? BoxedShape.Default);

    /// <summary><see cref="Box(IrValue, OperandForm?)"/> in the CLR shape <paramref name="shape"/> (a store cell's, v3.3.2 G1).</summary>
    internal static object? Box(IrValue v, BoxedShape shape) => v.Kind switch
    {
        IrValueKind.None => null,
        IrValueKind.Boolean => v.Bool,
        IrValueKind.Real => v.Double,
        IrValueKind.Time => v.Int64,
        IrValueKind.Integer when v.IsBig => v.Big,
        IrValueKind.Integer when shape == BoxedShape.Long => v.Int64,
        IrValueKind.Integer => v.Int64 is >= int.MinValue and <= int.MaxValue ? (object)(int)v.Int64 : v.Int64,
        _ when shape == BoxedShape.Char && v.ToString() is { Length: 1 } c => c[0],
        _ => v.ToString(),
    };

    /// <summary><see cref="Box"/>, with an empty object for no value (what a boxed reader that never takes null holds).</summary>
    internal static object BoxObject(IrValue v, OperandForm? form) => Box(v, form) ?? new object();

    /// <summary><see cref="Box(IrValue, BoxedShape)"/>, with an empty object for no value.</summary>
    internal static object BoxObject(IrValue v, BoxedShape shape) => Box(v, shape) ?? new object();
}
