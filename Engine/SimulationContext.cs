using System.Runtime.CompilerServices;
using System.Text;
using Parser.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Analysis;

namespace Interpreter.Engine;

/// <summary>
/// What one run of a design owns (v3.2.7 C2): <c>now</c> and the signal attributes, the messages the design prints,
/// and the <c>std.textio</c> state (the files open now, the files written, the text of each <c>line</c>). Each run
/// (<see cref="SimulationRunner"/>, the visual run) creates its own, so two runs never share or reset each other's.
/// </summary>
/// <remarks>
/// Passed explicitly (v3.2.7 C3a): a run's <see cref="Ir.Values.EvalContext"/> carries it; an elaboration uses its
/// load's (<see cref="DesignContext.Elaboration"/>). Nothing reads it from the thread or the flow.
/// </remarks>
public sealed class SimulationContext
{
    /// <summary><c>now</c>, the events of the current delta and the history `'stable`/`'last_value` read.</summary>
    internal SignalAttributeHandler Signals { get; } = new();

    /// <summary>The run's <c>now</c>, in fs (where a run-time error happened, for its message).</summary>
    public long NowFs => Signals.NowFs;

    /// <summary>A run's own state.</summary>
    public SimulationContext() => Reports = new ReportBus(Signals);

    /// <summary>Where what the design prints goes (<c>report</c>, failed assertions, <c>writeline</c> to the console).</summary>
    public ReportBus Reports { get; }

    /// <summary>The files of <c>std.textio</c> open now (by their file object).</summary>
    internal ConditionalWeakTable<Variable, TextioFiles.OpenFile> OpenFiles { get; } = new();

    /// <summary>The files this run wrote (by the name the design gave), so a later read finds them.</summary>
    internal Dictionary<string, string> WrittenFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>The text accumulated in each <c>line</c> variable, by what holds its value (a call's cell, a run cell).</summary>
    internal ConditionalWeakTable<object, StringBuilder> LineTexts { get; } = new();
}
