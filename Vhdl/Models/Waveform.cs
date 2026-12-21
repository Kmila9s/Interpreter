using System.Text.RegularExpressions;
using Parser.Models;
using Interpreter.Engine;
using Interpreter.Vhdl.Analysis;
using Interpreter.Engine.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The right-hand side of a signal assignment as the LRM reads it (§10.5.2):
/// an optional delay mechanism (<c>transport</c>, <c>inertial</c>,
/// <c>reject t inertial</c>) and a waveform of one or more elements
/// <c>value [after t]</c> separated by commas. Delays are time expressions compiled
/// once (<see cref="TimeExpr"/>, v3.2.2): over literals and constants they are folded
/// when parsed; over signals or variables they are evaluated each time the assignment runs.
/// </summary>
public sealed partial class Waveform : Interpreter.Ir.Statements.IIrWaveform
{
    /// <summary>The delay mechanism (inertial unless <c>transport</c> is written).</summary>
    public DelayMechanism Mechanism { get; private init; } = DelayMechanism.Inertial;

    /// <summary>The pulse-rejection limit expression of <c>reject t inertial</c>; null = the first delay.</summary>
    public string? Reject { get; private init; }

    /// <summary>Each element's value expression and delay expression (null = no <c>after</c>).</summary>
    public IReadOnlyList<(string Value, string? After)> Elements { get; private init; } = [];

    /// <summary>Each element's delay in fs when it is known before the run (over literals and constants); null when it reads a signal or a variable.</summary>
    private long?[] _folded = [];

    // Each element's compiled delay (null: no `after`, or it does not compile), and the reject limit's.
    private TimeExpr?[] _delays = [];
    private TimeExpr? _reject;

    /// <summary>The value expression of the first element (what the assignment's operation evaluates).</summary>
    public string FirstValue => Elements[0].Value;

    /// <summary>True when the assignment is a plain <c>target &lt;= value</c> (no delay, one element).</summary>
    public bool IsPlain => Mechanism == DelayMechanism.Inertial && Reject is null && Elements is [(_, null)];

    /// <summary>The number of elements.</summary>
    public int Count => Elements.Count;

    /// <summary>
    /// Parses the right-hand side <paramref name="rhs"/> of a signal assignment, compiling its
    /// delays against <paramref name="scope"/> (the objects visible to the assignment).
    /// </summary>
    public static Waveform Parse(string rhs, AnalysisScope scope, int line)
    {
        string text = rhs.Trim().TrimEnd(';').Trim();
        var mechanism = DelayMechanism.Inertial;
        string? reject = null;
        var head = Mechanism_().Match(text);
        if (head.Success)
        {
            if (head.Groups["transport"].Success) mechanism = DelayMechanism.Transport;
            else if (head.Groups["reject"].Success) reject = head.Groups["reject"].Value.Trim();
            text = text[head.Length..];
        }
        var elements = new List<(string Value, string? After)>();
        foreach (string part in VhdlText.TopLevelSplit(text, ","))
        {
            int after = TopLevelAfter(part);
            elements.Add(after < 0 ? (part.Trim(), null) : (part[..after].Trim(), part[(after + 5)..].Trim()));
        }
        TimeExpr?[] delays = [.. elements.Select(e => e.After is null ? null : TimeExpr.Compile(e.After, scope, line))];
        long?[] folded = [.. elements.Select((e, i) => e.After is null ? 0L
            : delays[i] is { IsStatic: true } d && d.TryEvaluateFs(Ir.Values.EvalContext.Elaboration(scope.Design), out long fs) ? (long?)fs : null)];
        return new Waveform
        {
            Mechanism = mechanism, Reject = reject, Elements = elements, _folded = folded, _delays = delays,
            _reject = reject is null ? null : TimeExpr.Compile(reject, scope, line),
        };
    }

    /// <summary>
    /// The delay mechanism written at the start of <paramref name="rhs"/>
    /// (<c>transport </c>, <c>reject 2 ns inertial </c>…), or empty. In a
    /// conditional or selected assignment it applies to every branch.
    /// </summary>
    public static string MechanismPrefix(string rhs) => Mechanism_().Match(rhs) is { Success: true } m ? m.Value.Trim() + " " : string.Empty;

    /// <summary>Index of the keyword <c>after</c> outside parentheses and literals, or -1.</summary>
    private static int TopLevelAfter(string text)
    {
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"') { int close = text.IndexOf('"', i + 1); if (close > 0) i = close; continue; }
            if (c == '\'' && i + 2 < text.Length && text[i + 2] == '\'') { i += 2; continue; }
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0 && i + 5 <= text.Length && string.Compare(text, i, "after", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
                && (i == 0 || !IsWordChar(text[i - 1])) && (i + 5 == text.Length || !IsWordChar(text[i + 5])))
                return i;
        }
        return -1;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>The compiled delays of the elements and the rejection limit (what a read set walks).</summary>
    internal IEnumerable<Ir.IrExpr> DelayExpressions => _delays.Append(_reject).OfType<TimeExpr>().Select(d => d.Expression);

    /// <summary>The delay in fs of element <paramref name="index"/>: folded, else evaluated now.</summary>
    public long ElementDelayFs(Ir.Values.EvalContext ctx, int index, int line) =>
        _folded[index] ?? Evaluate(ctx, _delays[index], Elements[index].After!, line);

    /// <summary>The pulse-rejection limit in fs, evaluated now (negative = none written: the first delay).</summary>
    public long RejectFs(Ir.Values.EvalContext ctx, int line) => Reject is null ? -1 : Evaluate(ctx, _reject, Reject, line);

    private static long Evaluate(Ir.Values.EvalContext ctx, TimeExpr? delay, string text, int line) =>
        delay is not null && delay.TryEvaluateFs(ctx, out long fs) ? fs
        : throw new SimulationRuntimeException($"the delay \"{text}\" is not a time now: it needs a time unit or a time object (e.g. 'after 10 ns')", line);

    [GeneratedRegex(@"^\s*(?:(?<transport>transport)\b|reject\b(?<reject>.+?)\binertial\b|inertial\b)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Mechanism_();
}
