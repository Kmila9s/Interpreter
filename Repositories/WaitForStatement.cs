using Interpreter.Models;
using Interpreter.Interfaces;
using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;

namespace Interpreter.Repositories;

/// <summary>
/// Represents a VHDL <c>wait</c> statement in a process body. Captured at
/// parse time; consumed at runtime by the process-execution driver in
/// <see cref="Interpreter.Services.DeltaCycleEngine"/>.
///
/// Supported forms:
/// <list type="bullet">
/// <item><description><c>wait for X fs|ps|ns|us|ms|sec;</c> — F-G-13. Set
/// <see cref="DelayFs"/> from the source, <see cref="IsTimed"/> = true,
/// <see cref="IsTerminal"/> = false. Engine reschedules the process at
/// <c>now + delay</c> (a zero delay: the next delta cycle).</description></item>
/// <item><description>bare <c>wait;</c> — <see cref="IsTerminal"/> = true,
/// process yields and never resumes (used by testbench-end idiom).</description></item>
/// <item><description><c>wait until &lt;cond&gt;;</c> — F-G-13b (Session 23,
/// 2026-07-18). <see cref="IsCondition"/> = true, <see cref="Condition"/>
/// holds the compiled expression, <see cref="Sensitivity"/> holds the
/// signals referenced. The engine registers the process under each signal
/// in the sensitivity set; on each delta-cycle signal change, the engine
/// re-evaluates the stored condition and wakes the process when it becomes
/// true.</description></item>
/// <item><description><c>wait on &lt;sig&gt;, …;</c> — <see cref="IsCondition"/> with the
/// listed signals as <see cref="Sensitivity"/> and no condition: any event wakes it.</description></item>
/// </list>
///
/// In the IR it is an <see cref="Ir.IrWait"/>: the executor suspends the process on it
/// and the engine decides when it resumes.
/// </summary>
public sealed class WaitForStatement : ISControl
{
    private readonly TokenStream? _streamer;
    private readonly AnalysisScope _variables;
    /// <summary>1-based source line of the statement (errors in its condition/selector report it).</summary>
    private int _line;

    /// <summary>1-based source line of the statement.</summary>
    public int SourceLine => _line;


    /// <summary>
    /// Delay in femtoseconds when it is known before the run (over literals and constants);
    /// 0 for a bare wait or a delay read when the wait runs.
    /// </summary>
    public long DelayFs { get; private set; } = 0;

    // The compiled delay of `wait for`, read each time the wait runs when it reads a
    // signal or a variable (G112); null otherwise.
    private Interpreter.Models.TimeExpr? _delay;

    /// <summary>The timeout in fs when it is fixed when parsed; null when it reads objects (evaluated when the wait starts) or there is none.</summary>
    internal long? StaticTimeoutFs => !IsTimed ? null : _delay is null ? DelayFs : null;

    /// <summary>The delay of this execution in <paramref name="ctx"/>, in femtoseconds.</summary>
    internal long CurrentDelayFs(Ir.Values.EvalContext ctx) =>
        _delay is null ? DelayFs
        : _delay.TryEvaluateFs(ctx, out long fs) ? fs
        : throw new SimulationRuntimeException($"the delay of this 'wait for' is not a time now (its expression read a value without a time unit)", _line);

    /// <summary>True when this is <c>wait for X unit;</c> — schedule a resume.</summary>
    public bool IsTimed { get; private set; } = false;

    /// <summary>
    /// True when this wait never resumes (bare <c>wait;</c>, or the
    /// unsupported <c>wait on</c> form). The engine should treat the
    /// process as done after seeing this.
    /// </summary>
    public bool IsTerminal { get; private set; } = false;

    /// <summary>
    /// F-G-13b (2026-07-18): true when this is <c>wait until &lt;cond&gt;;</c>.
    /// The engine registers the process under each signal in
    /// <see cref="Sensitivity"/> and re-evaluates <see cref="Condition"/>
    /// on each delta's signal-change burst.
    /// </summary>
    public bool IsCondition { get; private set; } = false;

    /// <summary>
    /// F-G-13b: the compiled <c>until</c> condition (compiled once, like every condition).
    /// </summary>
    public Ir.IrExpr? Condition { get; private set; }

    /// <summary>
    /// F-G-13b: signals referenced by <see cref="Condition"/>, extracted at
    /// synth time by scanning the raw condition tokens against the caller's
    /// variable set. The engine indexes the process into
    /// <c>_conditionBlocked</c> under each of these signals so a signal
    /// change triggers a condition re-evaluation.
    /// </summary>
    public HashSet<Variable> Sensitivity { get; } = new();

    /// <summary>
    /// The parts of signals named in the <c>on</c> list (<c>wait on v(0), r.lo</c>, C5/C6): each base
    /// signal is in <see cref="Sensitivity"/>, and its event resumes the wait only when the part changed
    /// (LRM 10.2: the sensitivity set holds the named element, not the whole signal).
    /// </summary>
    public List<SensitivityPart> Parts { get; } = [];

    /// <summary>The signals the <c>on</c> list names whole: with <see cref="Parts"/>, an event on one of them resumes the wait.</summary>
    public HashSet<Variable> WholeSignals { get; } = new();

    /// <summary>Creates a wait statement bound to the given token stream and its analysis.</summary>
    /// <param name="streamer">The token stream positioned at the wait statement.</param>
    /// <param name="variables">The analysis the statement is read in: the objects its condition and delay see.</param>
    public WaitForStatement(TokenStream streamer, AnalysisScope variables)
    {
        _streamer = streamer;
        _variables = variables;
    }

    // A wait made from a sensitivity list, read from no text (On).
    private WaitForStatement()
    {
        _streamer = null;
        _variables = null!;   // never read: a wait made from a list is not read from text
    }

    /// <summary>
    /// <c>wait on <paramref name="signals"/>;</c> at <paramref name="line"/> (a bare <c>wait;</c> when
    /// there are none): the wait that ends the equivalent process of a concurrent procedure call (LRM 11.4).
    /// </summary>
    internal static WaitForStatement On(IEnumerable<Variable> signals, int line) => On(signals, [], line);

    /// <summary>
    /// <c>wait on</c> the whole <paramref name="signals"/> and the signal <paramref name="parts"/> at
    /// <paramref name="line"/>: the final wait of a process whose sensitivity list names parts (C6).
    /// </summary>
    internal static WaitForStatement On(IEnumerable<Variable> signals, IReadOnlyList<SensitivityPart> parts, int line)
    {
        var wait = new WaitForStatement() { _line = line };
        wait.Sensitivity.UnionWith(signals);
        wait.WholeSignals.UnionWith(signals);
        wait.Parts.AddRange(parts);
        wait.Sensitivity.UnionWith(parts.Select(p => p.Signal));
        if (wait.Sensitivity.Count == 0) wait.IsTerminal = true;
        else wait.IsCondition = true;
        return wait;
    }

    /// <summary>
    /// Parses <c>wait [on s1, s2] [until cond] [for time];</c> (LRM §10.2), consuming
    /// the terminating <c>;</c>. Clause order is the LRM one; anything else is a
    /// <see cref="ParserException"/>.
    /// </summary>
    public void Syntetize()
    {
        if (_streamer == null) return;
        var waitToken = _streamer.Current;
        _line = waitToken?.SourceLine ?? 0;
        _streamer.MoveNext(); // consume 'wait'

        var on = new List<List<Token>>();
        int depth = 0;
        var until = new List<string>();
        var forTokens = new List<Token>();
        string clause = string.Empty;
        while (_streamer.Current is { } cur && cur.Value != ";")
        {
            string low = cur.Value.ToLowerInvariant();
            bool next = low switch
            {
                "on" => clause == string.Empty,
                "until" => clause is "" or "on",
                "for" => clause is "" or "on" or "until",
                _ => false,
            };
            if (next) { clause = low; _streamer.MoveNext(); continue; }
            switch (clause)
            {
                case "on":
                    // One name per top-level comma: `v(0)`, `a(1, 2)` and `r.lo` are names too (C5).
                    if (cur.Value == "(") depth++;
                    else if (cur.Value == ")") depth--;
                    if (cur.Value == "," && depth == 0) on.Add([]);
                    else { if (on.Count == 0) on.Add([]); on[^1].Add(cur); }
                    break;
                case "until": until.Add(cur.Value); break;
                case "for": forTokens.Add(cur); break;
                default:
                    // `wait 10 ns;`: GHDL rejects the missing clause word; Kmila reads `for` when the
                    // rest is a time (it has a unit), else `until` (rule 26).
                    clause = RestHasTimeUnit() ? "for" : "until";
                    _variables.Diagnostics.AddConformance("GHDL-WAIT-CLAUSE", cur,
                        "'on', 'until', 'for' or ';' expected", $"reads it as 'wait {clause} …'");
                    continue;
            }
            _streamer.MoveNext();
        }
        if (_streamer.Current is null)
            throw new ParserException("';' expected at the end of the wait statement", _streamer.Previous);

        bool RestHasTimeUnit()
        {
            for (int i = _streamer.Position; i < _streamer.Position + 64 && _streamer.Slice(i, i + 1) is [var t]; i++)
            {
                if (t.Value == ";") return false;
                if (PhysicalTime.IsUnit(t.Value)) return true;
            }
            return false;
        }
        _streamer.MoveNext(); // consume ';'

        if (on.Count == 0 && until.Count == 0)
        {
            if (forTokens.Count > 0) SetDelay(forTokens);
            else IsTerminal = true;   // bare `wait;`
            return;
        }
        // `wait on … until … [for T]`: the condition, with an optional timeout (G78).
        SetCondition(on, until);
        if (forTokens.Count > 0)
        {
            SetDelay(forTokens);
            IsTerminal = !IsCondition && !IsTimed;
        }
    }

    /// <summary><c>wait for &lt;time expression&gt;;</c>.</summary>
    private void SetDelay(List<Token> tokens)
    {
        string text = string.Join(' ', tokens.Select(t => t.Value));
        var delay = Interpreter.Models.TimeExpr.Compile(text, _variables, tokens[0].SourceLine);
        if (delay is { IsStatic: false })
        {
            // Over a signal or a variable: read each time the wait runs (G112).
            _delay = delay;
            IsTimed = true;
            IsTerminal = false;
            return;
        }
        if (delay is null || !delay.TryEvaluateFs(Ir.Values.EvalContext.Elaboration(_variables.Design), out long fs))
            throw new ParserException($"the delay of 'wait for {text}' is not a time: it needs a time unit or a time object (e.g. 'wait for 10 ns;')", tokens[0]);
        DelayFs = fs;
        // `wait for 0 ns` resumes in the next delta cycle (G116): timed, never terminal.
        IsTimed = true;
        IsTerminal = false;
    }

    /// <summary><c>wait on … [until …];</c> / <c>wait until …;</c>.</summary>
    private void SetCondition(List<List<Token>> on, List<string> until)
    {
        if (until.Count > 0) Condition = ExpressionCompiler.Compile(string.Join(" ", until), _variables, _line);

        if (on.Count > 0)
        {
            foreach (var name in on.Where(n => n.Count > 0))
            {
                string baseName = SensitivityPart.BaseName(name[0].Value);
                var sig = _variables.FirstOrDefault(v => v is not null && v.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                    ?? throw ParserException.UndeclaredVariable(baseName, name[0]);
                Sensitivity.Add(sig);
                if (name.Count == 1 && baseName.Length == name[0].Value.Length) WholeSignals.Add(sig);
                else Parts.Add(SensitivityPart.Compile(sig, name, _variables));
            }
        }
        else
        {
            // Implicit sensitivity of `wait until`: every signal the compiled condition reads (LRM 10.2).
            if (Condition is { } condition) Sensitivity.UnionWith(Ir.IrReads.SignalsIn(condition, _variables));
        }

        // Nothing can wake the process: it halts, like a bare wait.
        if (Sensitivity.Count == 0) { IsTerminal = true; return; }
        IsCondition = true;
    }

    /// <summary>
    /// True when the process may resume: the <c>until</c> condition holds, or —
    /// for <c>wait on</c> without a condition — any event on the sensitivity set.
    /// </summary>
    internal bool EvaluateCondition(Ir.Values.EvalContext ctx)
    {
        if (Condition == null) return IsCondition;
        return Condition.Holds(ctx);
    }

}

/// <summary>
/// A part of a signal in a sensitivity set — <c>v(0)</c>, <c>v(3 downto 1)</c>, <c>r.lo</c> (C5/C6):
/// an event on <see cref="Signal"/> is an event on the part only when <see cref="Value"/> changed.
/// </summary>
/// <param name="Signal">The signal the name selects from.</param>
/// <param name="Value">The part, compiled once (read when the process suspends and when the signal changes).</param>
/// <param name="Text">The name as written (descriptions).</param>
public sealed record SensitivityPart(Variable Signal, Ir.IrExpr Value, string Text)
{
    /// <summary>The signal a name starts with: <c>r</c> of the qualified token <c>r.lo</c>.</summary>
    internal static string BaseName(string first) => first.Split('.')[0];

    /// <summary>Compiles the name <paramref name="name"/> (its first token is <paramref name="signal"/>) in <paramref name="scope"/>.</summary>
    internal static SensitivityPart Compile(Variable signal, IReadOnlyList<Token> name, AnalysisScope scope)
    {
        string text = string.Join(' ', name.Select(t => t.Value));
        return new SensitivityPart(signal, ExpressionCompiler.Compile(text, scope, name[0].SourceLine), text);
    }
}
