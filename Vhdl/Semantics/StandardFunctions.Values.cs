using System.Globalization;
using Interpreter.Ir;
using Interpreter.Ir.Values;
using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;
using static Parser.Models.Constants;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// v3.2.5 C5: the standard functions over packed values — the same results as
/// <see cref="EvaluateFunction"/> followed by <see cref="Result"/>, without a <see cref="Variable"/>
/// per argument or per result. The edge functions and <c>endfile</c> read the signal or file
/// object itself and keep that path.
/// </summary>
public static partial class StandardFunctions
{
    /// <summary>
    /// One argument of a standard function as the evaluator holds it: its value and form, the
    /// object it is (a signal or variable, for the functions that read the object itself), the raw
    /// text of a literal the call kept as text, and whether the old path saw it as a value object
    /// (the result type and mark of some functions follow such a first argument).
    /// </summary>
    internal readonly record struct Arg(IrValue Value, OperandForm? Form, Variable? Object, string? Literal, bool IsVariable);

    private static readonly OperandForm ArgIntForm = new(DATATYPES.INTEGER, null, 0, false, "__ArgInt", null);
    private static readonly OperandForm ArgLongForm = new(DATATYPES.INTEGER, null, 0, false, "__ArgInt", null, BoxedShape.Long);

    /// <summary>True for the functions that read the argument object itself (its event history, its file).</summary>
    internal static bool ReadsObject(string functionName) =>
        functionName.Equals("rising_edge", StringComparison.OrdinalIgnoreCase)
        || functionName.Equals("falling_edge", StringComparison.OrdinalIgnoreCase)
        || functionName.Equals("endfile", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="functionName"/> applied to <paramref name="args"/>; <paramref name="form"/>
    /// is the result's form as <see cref="Result"/> gives it (not for <see cref="ReadsObject"/> functions).
    /// </summary>
    internal static IrValue Apply(Ir.Values.EvalContext ctx, string functionName, ReadOnlySpan<Arg> args, out OperandForm form)
    {
        OperandForm? last = null;
        return Apply(ctx, functionName, args, ctx.Design.Packages.ArithmeticFor("Function-" + functionName), ref last, out form);
    }

    /// <summary>
    /// As <see cref="Apply(string, ReadOnlySpan{Arg}, out OperandForm)"/>, reusing
    /// <paramref name="last"/> (the caller's previous result form) when the new one is the same,
    /// so a call evaluated again builds no form.
    /// </summary>
    /// <param name="resultArith">The result's arithmetic, fixed when the call was compiled (v3.2.5 C7).</param>
    internal static IrValue Apply(Ir.Values.EvalContext ctx, string functionName, ReadOnlySpan<Arg> args, Signedness resultArith, ref OperandForm? last, out OperandForm form)
    {
        object? result = Compute(ctx, functionName, args);
        var type = ResultTypeOf(functionName, args);
        object value = type == DATATYPES.BOOLEAN ? (result ?? false)
            : type == DATATYPES.INTEGER && result is int or long ? result!
            : (result?.ToString() ?? "false");
        // As Result's object stores it: the value setter, then a vector's width from the result text.
        object stored = ValueSetter.As(value, type) ?? new object();
        int size = 0;
        if (type == DATATYPES.STD_LOGIC_VECTOR && value is string { Length: > 0 } bits)
            (stored, size) = ValueSetter.Sized((string)stored, bits.Length);
        string? mark = ResultTypeMarkOf(functionName, args);
        var boxed = BoxedShapes.Of(stored);
        form = last is { } l && l.Type == type && l.Size == size && l.Boxed == boxed && string.Equals(l.TypeMark, mark, StringComparison.Ordinal)
               && l.Name.Length == functionName.Length + 9 && l.Name.EndsWith(functionName, StringComparison.Ordinal)
            ? l
            : (last = new OperandForm(type, mark, size, false, "Function-" + functionName, null, boxed) { Arith = resultArith });
        return IrValues.Of(stored, form.Kind);
    }

    private static DATATYPES ResultTypeOf(string functionName, ReadOnlySpan<Arg> args) => functionName.ToLowerInvariant() switch
    {
        "rising_edge" or "falling_edge" or "is_x" or "std_match" or "endfile" => DATATYPES.BOOLEAN,
        "to_integer" or "conv_integer" or "clog2" or "integer" or "natural" or "positive" or "real" or "minimum" or "maximum"
            or "find_leftmost" or "find_rightmost" => DATATYPES.INTEGER,
        "to_x01" or "to_x01z" or "to_ux01" when args.Length > 0 && args[0].IsVariable && args[0].Form!.Type == DATATYPES.STD_LOGIC => DATATYPES.STD_LOGIC,
        "to_stdulogic" => DATATYPES.STD_LOGIC,
        "to_bit" => DATATYPES.BIT,
        _ => DATATYPES.STD_LOGIC_VECTOR,
    };

    private static string? ResultTypeMarkOf(string functionName, ReadOnlySpan<Arg> args) => functionName.ToLowerInvariant() switch
    {
        "to_slv" or "to_suv" => "std_logic_vector",
        "to_bv" => "bit_vector",
        "real" => "real",
        "minimum" or "maximum" when args.Length >= 2 && (IsRealArg(args[0]) || IsRealArg(args[1])) => "real",
        "unsigned" or "unresolved_unsigned" or "u_unsigned" or "to_unsigned" or "conv_unsigned" => "unsigned",
        "signed" or "unresolved_signed" or "u_signed" or "to_signed" or "conv_signed" => "signed",
        "std_logic_vector" or "std_ulogic_vector" or "conv_std_logic_vector" or "to_stdlogicvector" or "ext" or "sxt" => "std_logic_vector",
        "resize" or "shift_left" or "shift_right" or "rotate_left" or "rotate_right" or "shl" or "shr"
            when args.Length > 0 && args[0].IsVariable => args[0].Form!.TypeMark,
        _ => null,
    };

    private static object? Compute(Ir.Values.EvalContext ctx, string functionName, ReadOnlySpan<Arg> args)
    {
        switch (Canonical(functionName))
        {
            case "to_integer":
            case "conv_integer":
                return args.Length >= 1 ? ToInteger(ctx, ValueOf(ctx, args[0]), functionName.Equals("conv_integer", StringComparison.OrdinalIgnoreCase)) : 0;

            case "resize":
                if (args.Length >= 2)
                {
                    var (v, f) = ValueOf(ctx, args[0]);
                    return LogicVector.Resize(Bits(v), IntOf(ctx, args[1]), Operator.SignednessOf(f));
                }
                return "";

            case "shift_left":
            case "shift_right":
            case "rotate_left":
            case "rotate_right":
                if (args.Length >= 2)
                {
                    var (v, f) = ValueOf(ctx, args[0]);
                    return LogicVector.Shift(Bits(v), functionName, IntOf(ctx, args[1]), Operator.SignednessOf(f));
                }
                return "";

            case "to_unsigned":
            case "to_signed":
            case "conv_unsigned":
            case "conv_signed":
            case "unsigned":
            case "signed":
            case "conv_std_logic_vector":
            case "std_logic_vector":
                if (args.Length >= 2)
                {
                    var (v, f) = ValueOf(ctx, args[0]);
                    int width = IntOf(ctx, args[1]);
                    return f.Type == DATATYPES.STD_LOGIC_VECTOR
                        ? LogicVector.Resize(Bits(v), width, Operator.SignednessOf(f))
                        : LogicVector.FromInteger(Operator.TryInteger(v, out var n) ? n : 0, width);
                }
                return args.Length >= 1 ? Str(args[0]) : "";

            case "clog2":
                return args.Length >= 1 ? Clog2(IntOf(ctx, args[0])) : 0;

            case "shl":
            case "shr":
                if (args.Length >= 2)
                {
                    var (v, f) = ValueOf(ctx, args[0]);
                    return LogicVector.Shift(Bits(v), functionName.Equals("shl", StringComparison.OrdinalIgnoreCase) ? "shift_left" : "shift_right",
                        IntOf(ctx, args[1]), Operator.SignednessOf(f));
                }
                return "";

            case "ext":
            case "sxt":
                return args.Length >= 2
                    ? LogicVector.Resize(Bits(ValueOf(ctx, args[0]).Value), IntOf(ctx, args[1]),
                        functionName.Equals("sxt", StringComparison.OrdinalIgnoreCase) ? Signedness.Signed : Signedness.Unsigned)
                    : "";

            case "minimum":
            case "maximum":
                return args.Length >= 2 ? MinMax(functionName, DoubleOf(ctx, args[0]), IsRealArg(args[0]), DoubleOf(ctx, args[1]), IsRealArg(args[1])) : 0;
            case "floor":
                return args.Length >= 1 ? ((long)Math.Floor(DoubleOf(ctx, args[0]))).ToString(CultureInfo.InvariantCulture) : "0";
            case "ceil":
                return args.Length >= 1 ? ((long)Math.Ceiling(DoubleOf(ctx, args[0]))).ToString(CultureInfo.InvariantCulture) : "0";
            case "round":
                return args.Length >= 1 ? ((long)Math.Round(DoubleOf(ctx, args[0]))).ToString(CultureInfo.InvariantCulture) : "0";
            case "integer":
            case "natural":
            case "positive":
                return args.Length >= 1 ? ToIntegerConversion(DoubleOf(ctx, args[0])) : 0;
            case "real":
                return args.Length >= 1 ? DoubleOf(ctx, args[0]) : 0.0;

            case "sqrt":
                if (args.Length >= 1)
                {
                    double x = DoubleOf(ctx, args[0]);
                    return x < 0 ? "0" : Math.Sqrt(x).ToString(CultureInfo.InvariantCulture);
                }
                return "0";

            case "to_x01":
            case "to_x01z":
            case "to_ux01":
                if (args.Length >= 1)
                {
                    string name = functionName.ToLowerInvariant();
                    return new string(Str(args[0]).Select(c => StdLogic.Norm(c) switch
                    {
                        'Z' when name == "to_x01z" => 'Z',
                        'U' when name == "to_ux01" => 'U',
                        _ => StdLogic.ToX01(c),
                    }).ToArray());
                }
                return "";

            case "to_stdulogic":
            case "to_stdlogicvector":
            case "to_stdulogicvector":
                return args.Length >= 1 ? Str(args[0]) : "";
            case "to_bit":
            case "to_bitvector":
                return args.Length >= 1 ? new string(Str(args[0]).Select(c => StdLogic.ToX01(c) == '1' ? '1' : '0').ToArray()) : "";

            case "to_01":
                return args.Length >= 1 ? StdLogic.To01(Str(args[0])) : "";

            case "find_leftmost":
            case "find_rightmost":
                return args.Length >= 2 ? FindMost(functionName, Bits(ValueOf(ctx, args[0]).Value), LogicOf(Str(args[1])), args[0].Object) : -1;

            case "is_x":
                return args.Length >= 1 && StdLogic.IsX(Str(args[0]));

            case "std_match":
                if (args.Length >= 2)
                {
                    string a = Str(args[0]), b = Str(args[1]);
                    return a.Length == b.Length && a.Zip(b).All(p => StdLogic.Match(p.First, p.Second));
                }
                return false;

            default:
                ctx.Design.Diagnostics.AddWarning(
                    "IEEE-STUB",
                    functionName,
                    $"Function '{functionName}' is name-registered but not implemented — " +
                    "returning \"0\" placeholder. Add a case in " +
                    "StandardFunctions.Apply (StandardFunctions.Values.cs) to implement.");
                return "0";
        }
    }

    /// <summary><c>to_integer</c>/<c>conv_integer</c> of a packed operand (numeric_std <c>to_integer</c>, std_logic_arith <c>conv_integer</c>).</summary>
    private static int ToInteger(Ir.Values.EvalContext ctx, (IrValue Value, OperandForm Form) arg, bool synopsys)
    {
        var (v, f) = arg;
        if (f.Type != DATATYPES.STD_LOGIC_VECTOR)
            return Operator.TryInteger(v, out var n) ? LogicVector.ToInt32(n) : 0;
        string bits = Bits(v);
        if (bits.Length == 0) return 0;
        if (LogicVector.TryToInteger(bits, Operator.SignednessOf(f), out var value)) return LogicVector.ToInt32(value);
        if (synopsys)
            ctx.Simulation.Reports.Emit("CONV_INTEGER: There is an 'U'|'X'|'W'|'Z'|'-' in an arithmetic operand, and it has been converted to 0.", "assertion warning", file: "std_logic_arith-body.vhdl");
        else
            Operator.NumericStdWarning(ctx, "TO_INTEGER: metavalue detected, returning 0");
        return 0;
    }

    private static string Bits(IrValue v) => Operator.StripLiteralQuotes(v.ToString());

    // GetStringValue: a literal kept as text reads as itself; anything else by its value.
    private static string Str(Arg a) => a.Literal ?? a.Value.ToString();

    // ArgVariable: a literal kept as text is a 64-bit integer when it reads as one, else bits.
    private static (IrValue Value, OperandForm Form) ValueOf(Ir.Values.EvalContext ctx, Arg a)
    {
        if (a.Form is { } form) return (a.Value, form);
        string s = a.Literal ?? string.Empty;
        if (long.TryParse(s, out long n)) return (IrValue.Integer(n), ArgLongForm);
        var raw = ValueSetter.Packed("__ArgRaw", s.Replace("\"", ""), DATATYPES.STD_LOGIC_VECTOR, ctx.Design.Packages.ArithmeticFor("__ArgRaw"), out var rawForm);
        return (raw, rawForm);
    }

    // GetIntValue: an integer argument (a width, a count); a vector reads unsigned.
    private static int IntOf(Ir.Values.EvalContext ctx, Arg a)
    {
        var (v, f) = ValueOf(ctx, a);
        if (v.Kind == IrValueKind.Integer && !v.IsBig && f.Boxed == BoxedShape.Default && v.Int64 is >= int.MinValue and <= int.MaxValue)
            return (int)v.Int64;
        if (f.Type == DATATYPES.STD_LOGIC_VECTOR && LogicVector.TryToInteger(Bits(v), Signedness.Unsigned, out var bits))
            return LogicVector.ToInt32(bits);
        return Operator.TryInteger(v, out var n) ? LogicVector.ToInt32(n) : 0;
    }

    // A real argument (its form's mark, or real text), for minimum/maximum's result type.
    private static bool IsRealArg(Arg a) => a.Form?.TypeMark == "real" || Operator.IsRealText(Str(a));

    // GetDoubleValue: the text as a real number, else the integer reading.
    private static double DoubleOf(Ir.Values.EvalContext ctx, Arg a) =>
        double.TryParse(Str(a), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : IntOf(ctx, a);

    /// <summary>An integer literal argument.</summary>
    internal static Arg IntLiteral(int i) => new(IrValue.Integer(i), ArgIntForm, null, null, false);

    /// <summary>A literal the call kept as text (or a name not in scope).</summary>
    internal static Arg TextLiteral(string s) => new(IrValue.None, null, null, s, false);
}
