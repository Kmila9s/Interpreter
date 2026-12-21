using System.Text.RegularExpressions;
using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// A VHDL time expression (<c>after</c>, <c>reject</c>, <c>wait for</c>) compiled once by the one
/// expression compiler (v3.2.5 E: <see cref="Ir.IrExpr"/>, which knows physical literals, time
/// objects, <c>now</c> and <c>real</c>), evaluated to femtoseconds (G103). Over literals and
/// constants it is folded before the run; over a signal or a variable it is read when evaluated
/// (G112). Time arithmetic is VHDL's: integers in femtoseconds, so <c>T / 3</c> truncates as in GHDL
/// (the separate evaluator of v3.2.2 computed in doubles and rounded), and <c>time × real</c> rounds
/// to the femtosecond (G131).
/// </summary>
public sealed partial class TimeExpr : Interpreter.Ir.Statements.IIrTimeout
{
    private readonly Ir.IrExpr _expr;

    private TimeExpr(Ir.IrExpr expr) => _expr = expr;

    /// <summary>The compiled expression (what a read set walks).</summary>
    internal Ir.IrExpr Expression => _expr;

    /// <summary>True when the value cannot change while simulating (no object read, no <c>now</c>).</summary>
    public bool IsStatic => !_expr.ReadsState;

    /// <summary>
    /// Compiles <paramref name="text"/> against <paramref name="scope"/>; null when it does not compile.
    /// </summary>
    public static TimeExpr? Compile(string text, AnalysisScope scope, int line = 0)
    {
        // `10ns` (no space) reads as `10 ns`: GHDL rejects the glued form, the meaning is clear (rule 26).
        string spaced = GluedUnit().Replace(text, "$1 $2");
        try { return new TimeExpr(ExpressionCompiler.Compile(spaced, scope, line)); }
        // Not a compilable expression: null is the contract; every caller reports it with the delay text and line (WaitForStatement, Waveform).
        catch (ParserException) { return null; }
    }

    /// <summary>
    /// Evaluates <paramref name="text"/> against <paramref name="scope"/> once (constant declarations,
    /// literal delays): false when it is not a time or cannot be evaluated.
    /// </summary>
    public static bool TryEvaluateFs(string text, AnalysisScope scope, out long fs)
    {
        fs = 0;
        return Compile(text, scope) is { } expr && expr.TryEvaluateFs(Ir.Values.EvalContext.Elaboration(scope.Design), out fs);
    }

    /// <summary>The value in femtoseconds, in <paramref name="ctx"/>.</summary>
    /// <returns>False when the expression is not a time (no unit) or cannot be evaluated now.</returns>
    public bool TryEvaluateFs(Ir.Values.EvalContext ctx, out long fs)
    {
        fs = 0;
        Ir.IrValue value;
        Interpreter.Vhdl.Semantics.OperandForm form;
        try { value = _expr.EvaluateArgument(ctx, out form); }
        // Cannot be evaluated now (e.g. an object without a value yet): false is the contract; the callers raise the error with the delay text and line.
        catch (SimulationRuntimeException) { return false; }
        if (!PhysicalTime.IsTimeMark(form.TypeMark)) return false;
        switch (value.Kind)
        {
            case Ir.IrValueKind.Integer or Ir.IrValueKind.Time when !value.IsBig: fs = value.Int64; return true;
            case Ir.IrValueKind.Real: fs = (long)Math.Round(value.Double, MidpointRounding.AwayFromZero); return true;
            default: return long.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out fs);
        }
    }

    [GeneratedRegex(@"(?<![\w.])(\d+(?:\.\d+)?)(fs|ps|ns|us|ms|sec|min|hr)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GluedUnit();
}
