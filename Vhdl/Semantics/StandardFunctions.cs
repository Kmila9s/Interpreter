using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Engine;
using Interpreter.Vhdl.Analysis;
using static Parser.Models.Constants;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// Provides implementations of standard VHDL functions from IEEE libraries.
/// These include edge detection functions, type conversion functions, and other utilities.
/// </summary>
/// <remarks>
/// <para><strong>Implemented IEEE Functions:</strong></para>
/// <list type="bullet">
/// <item><strong>Edge Detection:</strong> rising_edge(), falling_edge()</item>
/// <item><strong>Type Conversions:</strong> to_integer(), to_unsigned(), to_signed(), std_logic_vector()</item>
/// <item><strong>Vector Operations:</strong> resize(), shift_left(), shift_right(), rotate_left(), rotate_right()</item>
/// <item><strong>Synthesis Functions:</strong> clog2() - ceiling of log base 2</item>
/// </list>
/// <para><strong>v0.13.0 Improvements:</strong></para>
/// <list type="bullet">
/// <item>Enhanced ToInteger() with safety checks for 'U', 'X', 'Z' meta-values</item>
/// <item>Improved error handling with try-catch blocks</item>
/// </list>
/// <para><strong>Usage:</strong></para>
/// <para>
/// These functions are automatically recognized during expression synthesis and executed
/// via the EvaluateFunction() dispatcher method. They integrate seamlessly with the
/// Operation class for use in signal assignments and conditions.
/// </para>
/// </remarks>
public static partial class StandardFunctions
{
    /// <summary>IEEE <c>rising_edge(s)</c> (see <see cref="SignalAttributeHandler.IsRisingEdge"/>).</summary>
    internal static bool RisingEdge(Ir.Values.EvalContext ctx, Variable signal) => ctx.Simulation.Signals.IsRisingEdge(ctx, signal);

    /// <summary>IEEE <c>falling_edge(s)</c> (see <see cref="SignalAttributeHandler.IsFallingEdge"/>).</summary>
    internal static bool FallingEdge(Ir.Values.EvalContext ctx, Variable signal) => ctx.Simulation.Signals.IsFallingEdge(ctx, signal);

    /// <summary>The storage type of a standard function's result (the single table for every call path).</summary>
    public static DATATYPES ResultType(string functionName, IReadOnlyList<object> args) => functionName.ToLowerInvariant() switch
    {
        "rising_edge" or "falling_edge" or "is_x" or "std_match" or "endfile" => DATATYPES.BOOLEAN,
        "to_integer" or "conv_integer" or "clog2" or "integer" or "natural" or "positive" or "real" or "minimum" or "maximum"
            or "find_leftmost" or "find_rightmost" => DATATYPES.INTEGER,
        "to_x01" or "to_x01z" or "to_ux01" when args.Count > 0 && args[0] is Variable { Type: DATATYPES.STD_LOGIC } => DATATYPES.STD_LOGIC,
        "to_stdulogic" => DATATYPES.STD_LOGIC,
        "to_bit" => DATATYPES.BIT,
        _ => DATATYPES.STD_LOGIC_VECTOR,
    };

    /// <summary>
    /// The result of a standard function call as a value with its type: booleans and
    /// integers keep their value (an integer is a number, never text that could be
    /// misread as bits), anything else is its text; a vector carries its width and
    /// type mark.
    /// </summary>
    public static Variable Result(string functionName, object? result, IReadOnlyList<object> args)
    {
        var type = ResultType(functionName, args);
        object value = type == DATATYPES.BOOLEAN ? (result ?? false)
            : type == DATATYPES.INTEGER && result is int or long ? result!
            : (result?.ToString() ?? "false");
        var v = new Variable($"Function-{functionName}", value, type)
        {
            PortType = PortType.OUT,
            TypeMark = ResultTypeMark(functionName, args),
        };
        if (type == DATATYPES.STD_LOGIC_VECTOR && value is string bits && bits.Length > 0) v.Size = bits.Length;
        return v;
    }

    /// <summary>
    /// The type mark of a standard function's result: the numeric_std/std_logic_arith
    /// conversions name it; <c>resize</c>, the shifts and rotations keep their argument's.
    /// </summary>
    public static string? ResultTypeMark(string functionName, IReadOnlyList<object> args) => functionName.ToLowerInvariant() switch
    {
        "to_slv" or "to_suv" => "std_logic_vector",
        "to_bv" => "bit_vector",
        "real" => "real",
        "minimum" or "maximum" when args.Count >= 2 && (IsRealArgument(args[0]) || IsRealArgument(args[1])) => "real",
        "unsigned" or "unresolved_unsigned" or "u_unsigned" or "to_unsigned" or "conv_unsigned" => "unsigned",
        "signed" or "unresolved_signed" or "u_signed" or "to_signed" or "conv_signed" => "signed",
        "std_logic_vector" or "std_ulogic_vector" or "conv_std_logic_vector" or "to_stdlogicvector" or "ext" or "sxt" => "std_logic_vector",
        "resize" or "shift_left" or "shift_right" or "rotate_left" or "rotate_right" or "shl" or "shr"
            when args.Count > 0 && args[0] is Variable v => v.TypeMark,
        _ => null,
    };

    /// <summary>
    /// Computes ceiling of log base 2 (number of bits needed to represent val).
    /// Common VHDL/synthesis function.
    /// </summary>
    public static int Clog2(int val)
    {
        if (val <= 1) return 0;
        int result = 0;
        int temp = val - 1;
        while (temp > 0)
        {
            result++;
            temp >>= 1;
        }
        return result;
    }

    /// <summary>
    /// v3.1.5 IEEE functions evaluated only while simulating (never folded at analysis): the
    /// metavalue conversions/predicates, bit ↔ std_ulogic and the std_logic_arith helpers.
    /// </summary>
    public static readonly HashSet<string> LiveFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "to_x01", "to_x01z", "to_ux01", "to_01", "is_x", "std_match",
        "to_stdulogic", "to_stdlogicvector", "to_stdulogicvector", "to_bit", "to_bitvector",
        "shl", "shr", "ext", "sxt", "conv_unsigned", "conv_signed", "endfile",
        // v3.2.5 E: numeric type conversions and math_real, on the values they read while simulating.
        "integer", "natural", "positive", "real", "floor", "ceil", "round", "sqrt",
        // VHDL-2008 std.standard: the predefined minimum and maximum of two scalars (fixed_pkg's mins, C24b).
        "minimum", "maximum",
        // numeric_std 2008: the index of the leftmost/rightmost element ?= Y (float_pkg's normalize, C24b).
        "find_leftmost", "find_rightmost",
    };

    /// <summary>
    /// numeric_std 2008 <c>find_leftmost</c>/<c>find_rightmost (ARG : UNSIGNED|SIGNED; Y : STD_ULOGIC)</c>: the index of the
    /// first element of <paramref name="bits"/>, from the left or from the right, that <c>?=</c> <paramref name="y"/>; -1 when
    /// none. The indices are those of <paramref name="arg"/>'s range when it has one, else <c>(length-1 downto 0)</c>. The single
    /// implementation both call paths use.
    /// </summary>
    internal static int FindMost(string functionName, string bits, char y, Variable? arg)
    {
        bool declared = arg is { HasDeclaredRange: true };
        int left = declared ? arg!.LeftBound!.Value : bits.Length - 1;
        bool downto = !declared || arg!.IsDownto;
        bool leftmost = functionName.Equals("find_leftmost", StringComparison.OrdinalIgnoreCase);
        for (int k = 0; k < bits.Length; k++)
        {
            int at = leftmost ? k : bits.Length - 1 - k;
            if (StdLogic.MatchEq(bits[at], y) == '1') return downto ? left - at : left + at;
        }
        return -1;
    }

    // The std_ulogic of a literal argument (`'1'`, or its bare character).
    private static char LogicOf(string text) => text.Trim('\'') is { Length: > 0 } c ? c[0] : 'U';

    /// <summary>
    /// <c>minimum</c>/<c>maximum</c> of two numbers (VHDL-2008, LRM 9.2.9 predefined for scalar types): an integer when
    /// both are, a real otherwise. The single implementation both call paths use.
    /// </summary>
    internal static object MinMax(string functionName, double a, bool aReal, double b, bool bReal)
    {
        double r = functionName.Equals("minimum", StringComparison.OrdinalIgnoreCase) ? Math.Min(a, b) : Math.Max(a, b);
        return aReal || bReal ? r : (object)(int)r;
    }

    /// <summary>
    /// The function an IEEE alias computes (C24a): <c>numeric_std_unsigned.to_slv</c>/<c>to_suv</c> and
    /// <c>numeric_bit_unsigned.to_bv</c> are <c>to_unsigned</c> of a natural to a vector of the given
    /// width (their result type mark is the vector's, <see cref="ResultTypeMark"/>). Lower-cased.
    /// </summary>
    public static string Canonical(string functionName) => functionName.ToLowerInvariant() switch
    {
        "to_slv" or "to_suv" or "to_bv" => "to_unsigned",
        // VHDL-2008: std_logic_vector is a subtype of std_ulogic_vector, the same conversion (fixed_pkg, C24b).
        "std_ulogic_vector" => "std_logic_vector",
        // numeric_std 2008: the unresolved names of its types (fixed_pkg's to_ufixed of an UNRESOLVED_UNSIGNED).
        "unresolved_unsigned" or "u_unsigned" => "unsigned",
        "unresolved_signed" or "u_signed" => "signed",
        var name => name,
    };

    /// <summary>
    /// Checks if a function name is a standard function.
    /// </summary>
    public static bool IsStandardFunction(PackageRegistry packages, string name)
    {
        // A function of an IEEE package Kmila reads verbatim (math_real's sqrt, exp, log…; C24b) runs its body, as in
        // GHDL — exactly GHDL's values (its sqrt(2.0) is 1.414213562373095, not the nearest double).
        if (packages.Overloads(name).Any(f => f is { HasBody: true, SourceFile: { } file } && file.StartsWith("ieee/", StringComparison.Ordinal)))
            return false;
        return IsNative(packages, name);
    }

    /// <summary>
    /// True when the design declares a function <paramref name="name"/> with a body (a <c>rotate_right</c> of its own,
    /// v3.2.7 L5): it hides the predefined one of that name (LRM 12.3), so a call resolves among the declared overloads
    /// first and takes the predefined one only when none accepts the arguments
    /// (<c>ExpressionCompiler.ParseUserDefinedFunctionCall</c>).
    /// </summary>
    /// <remarks>
    /// Only a declaration the call sees hides the predefined one (LRM 12.3, v3.2.8 S «L5»): a function in a package no
    /// <c>use</c> clause of the unit makes visible leaves the predefined <c>maximum</c> visible, as GHDL resolves it.
    /// With <paramref name="from"/> null (a text whose context is not known) every declaration counts, as before C8.
    /// </remarks>
    public static bool IsDeclaredByDesign(PackageRegistry packages, string name, Visibility? from)
    {
        var seen = packages.Overloads(name, from, out bool visible);
        return visible && seen.Any(f => f is { HasBody: true } && f.SourceFile?.StartsWith("ieee/", StringComparison.Ordinal) != true);
    }

    /// <summary>True when Kmila implements <paramref name="name"/> itself (whatever the design or a verbatim package declares).</summary>
    public static bool IsNative(PackageRegistry packages, string name)
    {
        return name.ToLowerInvariant() switch
        {
            "rising_edge" => true,
            "falling_edge" => true,
            "to_integer" => true,
            "to_unsigned" => true,
            "to_signed" => true,
            // IEEE aliases, unless the design declares its own function of that name (it hides them).
            // Type conversions between the numeric types (v3.2.5 E: `integer(r)`, `real(n)`).
            "integer" or "natural" or "positive" or "real" => true,
            "to_slv" or "to_suv" or "to_bv" => packages.GetFunction(name) is not { HasBody: true },
            "unsigned" => true,
            "signed" => true,
            "resize" => true,
            "shift_left" => true,
            "shift_right" => true,
            "rotate_left" => true,
            "rotate_right" => true,
            "conv_std_logic_vector" => true,
            "conv_integer" => true,
            "std_logic_vector" or "std_ulogic_vector" => true,
            "unresolved_unsigned" or "u_unsigned" or "unresolved_signed" or "u_signed" => true,
            "clog2" => true,
            var other => LiveFunctions.Contains(other)
        };
    }

    /// <summary>
    /// Checks if a token could be a function call (for user-defined functions).
    /// Returns true if the name looks like an identifier and is followed by parentheses.
    /// </summary>
    public static bool CouldBeFunction(string name)
    {
        // Check if name matches identifier pattern (starts with letter/underscore, alphanumeric)
        if (string.IsNullOrEmpty(name))
            return false;
        char first = name[0];
        if (!char.IsLetter(first) && first != '_')
            return false;
        return name.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    /// <summary>
    /// Evaluates a standard function call.
    /// </summary>
    public static object EvaluateFunction(Ir.Values.EvalContext ctx, string functionName, object[] arguments, AnalysisScope variables)
    {
        switch (Canonical(functionName))
        {
            case "rising_edge":
                if (arguments.Length >= 1)
                {
                    var signal = GetVariableFromArg(arguments[0], variables);
                    if (!ReferenceEquals(signal, null))
                        return RisingEdge(ctx, signal);
                }
                return false;

            case "falling_edge":
                if (arguments.Length >= 1)
                {
                    var signal = GetVariableFromArg(arguments[0], variables);
                    if (!ReferenceEquals(signal, null))
                        return FallingEdge(ctx, signal);
                }
                return false;

            case "endfile":
                return arguments.Length >= 1 && ArgVariable(ctx, arguments[0], variables) is { } file && TextioFiles.EndOfFile(ctx, file);

            // Every other function is computed over packed values, by the same path as a call at run time
            // (StandardFunctions.Apply through DeferredFunction's arguments; v3.2.6 R1): one implementation.
            // An argument that is not an object, an integer or text (a read or call evaluated now) is its value
            // as ToArgVariable gives it, as the folding before R1 read it.
            default:
                var values = new object[arguments.Length];
                for (int i = 0; i < values.Length; i++)
                    values[i] = arguments[i] is Variable or int or string ? arguments[i] : ExpressionCompiler.ToArgVariable(ctx, arguments[i]);
                var call = new Interpreter.Vhdl.Models.DeferredFunction(functionName, values, ResultType(functionName, values), variables);
                var value = call.EvaluateValue(ctx, out var form);
                return Operator.Box(value, form) ?? "0";
        }
    }

    /// <summary>
    /// Gets a Variable from an argument.
    /// </summary>
    private static Variable? GetVariableFromArg(object arg, HashSet<Variable> variables)
    {
        if (arg is Variable v)
            return v;

        if (arg is string name)
        {
            return variables.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    /// <summary>
    /// <c>integer(x)</c> of a real (LRM 9.3.6): the nearest integer, a half rounded away from zero
    /// (<c>integer(2.5) = 3</c>, <c>integer(-2.5) = -3</c>), as GHDL; outside the integer range it is GHDL's
    /// «overflow» run-time error.
    /// </summary>
    internal static int ToIntegerConversion(double x)
    {
        double r = Math.Round(x, MidpointRounding.AwayFromZero);
        return r is >= int.MinValue and <= int.MaxValue ? (int)r
            : throw new SimulationRuntimeException($"integer({x.ToString(System.Globalization.CultureInfo.InvariantCulture)}) is outside the integer range {int.MinValue} to {int.MaxValue} (overflow)");
    }

    // A real argument, for minimum/maximum's result type: an object declared real, or a value that is one (a real
    // literal, a result just computed). An object of a run or a call is judged by its declaration, never by its value
    // (v3.2.7 C3b: its value is the run's).
    private static bool IsRealArgument(object arg) =>
        arg is double || arg is Variable { TypeMark: "real" }
        || arg is Variable computed && computed.SlotOwner is null
            && (computed.Value is double || computed.Value is string t && Operator.IsRealText(t));

    /// <summary>
    /// An argument as a value with its type: a variable, a deferred read or call
    /// (evaluated now), a name in scope, an integer literal, or other literal text.
    /// </summary>
    private static Variable ArgVariable(Ir.Values.EvalContext ctx, object arg, HashSet<Variable> variables)
    {
        switch (arg)
        {
            case Variable v: return v;
            case int i: return new Variable("__ArgInt", i, DATATYPES.INTEGER);
            case string s:
                if (variables.TryGetValue(new Variable { Name = s }, out var named)) return named;
                return long.TryParse(s, out long n)
                    ? new Variable("__ArgInt", n, DATATYPES.INTEGER)
                    : new Variable("__ArgRaw", s.Replace("\"", ""), DATATYPES.STD_LOGIC_VECTOR);
            default:
                return ExpressionCompiler.ToArgVariable(ctx, arg);
        }
    }

}
