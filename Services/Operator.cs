using System.Collections;
using System.Text.RegularExpressions;
using Interpreter.Interfaces;
using Interpreter.Models;
using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Services;

/// <summary>
/// Represents an operator.
/// </summary>
public partial class Operator {
    /// <summary>
    /// Gets the type of the operator.
    /// </summary>
    public OperatorType OperatorType { get; private set; }

    /// <summary>
    /// Gets the precedence of the operator.
    /// </summary>
    public object Precedence { get; private set; } = new();
    // The operator classes, shared by every operator: built once, not per instance (v3.2.2).
    private static readonly Regex AssignationRegex = new(ASSIGNATION_OPERATORS, RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ArithRegex = new(ARITH_OPERATORS, RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ComparationRegex = new(COMPARATION_OPERATORS, RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LogicRegex = new(LOGIC_OPERATORS, RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Gets the name of the operator.
    /// </summary>
    public string OperatorName { get; private set; } = string.Empty;

    // The name in lower case, resolved once: evaluation dispatches on it (v3.2.2).
    private readonly string _op;

    private Func<char, char, char>? _logicFunction;
    private bool _logicResolved;

    /// <summary>The IEEE 1164 function of this logical operator (resolved once; the name never changes).</summary>
    private Func<char, char, char>? LogicFunction
    {
        get
        {
            if (!_logicResolved) (_logicFunction, _logicResolved) = (StdLogic.Binary(OperatorName), true);
            return _logicFunction;
        }
    }

    /// <summary>
    /// True when the operator takes one operand: <c>not</c>, <c>abs</c>, <c>??</c> and the
    /// VHDL-2008 reductions (<c>and v</c>). The one arity rule, shared by the evaluator
    /// (<see cref="Ir.IrExpr"/>) and the descriptive expression tree (v3.2.4 D).
    /// </summary>
    public bool IsUnary =>
        OperatorType == OperatorType.LOGIC_OPERATION &&
        Precedence is PrecedencesLogicOperators p && p == PrecedencesLogicOperators.NOT;

    /// <summary>True for a logical operator used as a VHDL-2008 unary reduction (<c>and v</c>).</summary>
    public bool IsReduction { get; private set; }

    /// <summary>This logical operator as a unary reduction: one operand, highest precedence.</summary>
    public Operator AsReduction()
    {
        IsReduction = true;
        Precedence = PrecedencesLogicOperators.NOT;
        return this;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Operator"/> class.
    /// </summary>
    /// <param name="Operator">The name of the operator.</param>
    public Operator(string Operator){
        this.OperatorName = Operator;
        _op = Operator.ToLower();
        this.OperatorType = DefineOperatorType(Operator);
        DefinePrecedence(Operator);
    }

    /// <summary>
    /// Defines the precedence of the operator.
    /// </summary>
    /// <param name="Operator">The name of the operator.</param>
    private void DefinePrecedence(string Operator){
        switch(this.OperatorType){
            case OperatorType.LOGIC_OPERATION:
                Operator = Operator.ToLower();
                switch(Operator){
                    case "and":
                        Precedence = PrecedencesLogicOperators.AND;
                    break;
                    case "nand":
                        Precedence = PrecedencesLogicOperators.NAND;
                    break;
                    case "xor":
                        Precedence = PrecedencesLogicOperators.XOR;
                    break;
                    case "xnor":
                        Precedence = PrecedencesLogicOperators.XNOR;
                    break;
                    case "or":
                        Precedence = PrecedencesLogicOperators.OR;
                    break;
                    case "nor":
                        Precedence = PrecedencesLogicOperators.NOR;
                    break;
                    case "abs":
                        Precedence = PrecedencesLogicOperators.ABS;
                    break;
                    case "not":
                        Precedence = PrecedencesLogicOperators.NOT;
                    break;
                    case "sll":
                        Precedence = PrecedencesLogicOperators.SLL;
                    break;
                    case "srl":
                        Precedence = PrecedencesLogicOperators.SRL;
                    break;
                    case "sla":
                        Precedence = PrecedencesLogicOperators.SLA;
                    break;
                    case "sra":
                        Precedence = PrecedencesLogicOperators.SRA;
                    break;
                    case "rol":
                        Precedence = PrecedencesLogicOperators.ROL;
                    break;
                    case "ror":
                        Precedence = PrecedencesLogicOperators.ROR;
                    break;
                    case "?=":
                    case "?/=":
                        Precedence = PrecedencesLogicOperators.COMPARATION;
                    break;
                    case "??":
                        Precedence = PrecedencesLogicOperators.NOT;
                    break;
                }
            break;
            case OperatorType.ARITH_OPERATION:
                Operator = Operator.ToLower();
                switch(Operator){
                    case "+":
                        Precedence = PrecedencesArithOperators.ADD;
                    break;
                    case "-":
                        Precedence = PrecedencesArithOperators.SUBSTRACTION;
                    break;
                    case "*":
                        Precedence = PrecedencesArithOperators.MULTIPLICATION;
                    break;
                    case "**":
                        Precedence = PrecedencesArithOperators.UNARY; // Power has high precedence
                    break;
                    case "/":
                        Precedence = PrecedencesArithOperators.DIVISION;
                    break;
                    case "mod":
                    case "rem":
                        Precedence = PrecedencesArithOperators.MULTIPLICATION;
                    break;
                }
            break;
            case OperatorType.COMPARATION:
                Precedence = PrecedencesLogicOperators.COMPARATION;
            break;
            case OperatorType.UNKNOWN:
                // `&` (concatenation) and the parens land here — they don't
                // match any of the four operator regexes. `&` needs a
                // precedence at adder-level so a chain like
                // `'0' & x + y` orders correctly; `(` and `)` get a low
                // precedence value but ShuntingYard skips `(` regardless,
                // so the value doesn't matter for them.
                Precedence = Operator == "&"
                    ? PrecedencesLogicOperators.CONCAT
                    : PrecedencesLogicOperators.PARENTHESIS;
            break;
            case OperatorType.ASSIGNATION:
                Precedence = PrecedencesLogicOperators.ASSIGNATION;
            break;
            default:
                throw new InvalidOperationException($"internal: the operator '{Operator}' has no precedence (type {OperatorType})");
        }
    }

    /// <summary>
    /// Defines the type of the operator.
    /// </summary>
    /// <param name="Operator">The name of the operator.</param>
    /// <returns>The type of the operator.</returns>
    private static OperatorType DefineOperatorType(string Operator) =>
        ComparationRegex.IsMatch(Operator) ?
            OperatorType.COMPARATION :
        AssignationRegex.IsMatch(Operator) ?
            OperatorType.ASSIGNATION :
        ArithRegex.IsMatch(Operator) ?
            OperatorType.ARITH_OPERATION :
        LogicRegex.IsMatch(Operator) ?
            OperatorType.LOGIC_OPERATION :
        
            OperatorType.UNKNOWN;

    /// <summary>
    /// How a vector operand reads as a number: its own type when signed/unsigned,
    /// else the package the design uses for std_logic_vector (<see cref="PackageRegistry.VectorArithmetic"/>).
    /// </summary>
    internal static Signedness SignednessOf(Variable v) =>
        TypeMarks.SignednessOf(v.TypeMark) is var s and not Signedness.None ? s : PackageRegistry.Instance.ArithmeticFor(v.Name);

    /// <summary>The integer value of an integer operand (a number, not bits); false when it is not one (an enum literal).</summary>
    internal static bool TryInteger(Variable v, out System.Numerics.BigInteger value)
    {
        switch (v.Value)
        {
            case int i: value = i; return true;
            case long l: value = l; return true;
            case System.Numerics.BigInteger b: value = b; return true;
            case bool: value = 0; return false;
        }
        return System.Numerics.BigInteger.TryParse(v.Value?.ToString()?.Trim(), out value);
    }

    /// <summary>The relational operator applied to a comparison result (<paramref name="c"/> &lt; 0, 0 or &gt; 0).</summary>
    private bool Relational(int c) => _op switch
    {
        "=" => c == 0,
        "!=" or "/=" => c != 0,
        "<" => c < 0,
        "<=" => c <= 0,
        ">" => c > 0,
        ">=" => c >= 0,
        _ => throw new InvalidOperationException($"internal: '{OperatorName}' is not a relational operator (comparison result {c})"),
    };

    /// <summary>The number an operand object stands for: a vector by its signedness, an integer by its value (index reads, until D).</summary>
    internal static bool TryNumber(Variable v, out System.Numerics.BigInteger value) =>
        v.Type == DATATYPES.STD_LOGIC_VECTOR
            ? LogicVector.TryToInteger(StripLiteralQuotes(v.Value), SignednessOf(v), out value)
            : TryInteger(v, out value);

    /// <summary>Publishes a numeric_std assertion warning (<c>NUMERIC_STD.&lt;what&gt;</c>), as GHDL prints it.</summary>
    internal static void NumericStdWarning(string what) =>
        ReportBus.Instance.Emit($"NUMERIC_STD.{what}", "assertion warning", file: "numeric_std-body.vhdl");

    internal static string StripLiteralQuotes(object? value)
    {
        var s = value?.ToString() ?? string.Empty;
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s.Substring(1, s.Length - 2);
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'') return s.Substring(1, s.Length - 2);
        return s;
    }

}