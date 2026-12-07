using System.Runtime.CompilerServices;
using System.Text;
using Interpreter.Models;
using Parser.Models;

namespace Interpreter.Services;

/// <summary>
/// What one run of a design owns (v3.2.7 C2): <c>now</c> and the signal attributes, the messages the design prints,
/// and the <c>std.textio</c> state (the files open now, the files written, the text of each <c>line</c>). Each run
/// (<see cref="SimulationRunner"/>, the visual run) creates its own, so two runs never share or reset each other's.
/// </summary>
/// <remarks>
/// Like <see cref="DesignContext"/> (plan v3.2.7, «C1, diseño»), read through <see cref="Current"/>, a scope per async
/// flow; outside every scope a flow gets one of its own (a unit test that drives an engine by hand). C3 removes the scope
/// from evaluation.
/// </remarks>
public sealed class SimulationContext
{
    private static readonly AsyncLocal<SimulationContext?> s_current = new();

    /// <summary>The context of the run this code belongs to; outside every scope, one of the calling flow (kept by it).</summary>
    public static SimulationContext Current
    {
        get
        {
            var context = s_current.Value;
            if (context is null) s_current.Value = context = new SimulationContext();
            return context;
        }
    }

    /// <summary><c>now</c>, the events of the current delta and the history `'stable`/`'last_value` read.</summary>
    internal SignalAttributeHandler Signals { get; } = new();

    /// <summary>Where what the design prints goes (<c>report</c>, failed assertions, <c>writeline</c> to the console).</summary>
    internal ReportBus Reports { get; } = new();

    /// <summary>The files of <c>std.textio</c> open now (by their file object).</summary>
    internal ConditionalWeakTable<Variable, TextioFiles.OpenFile> OpenFiles { get; } = new();

    /// <summary>The files this run wrote (by the name the design gave), so a later read finds them.</summary>
    internal Dictionary<string, string> WrittenFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>The text accumulated in each <c>line</c> variable, by what holds its value (a call's cell, a run cell).</summary>
    internal ConditionalWeakTable<object, StringBuilder> LineTexts { get; } = new();

    /// <summary>Makes this context <see cref="Current"/> until the returned scope is disposed (the previous one comes back).</summary>
    public Scope Enter()
    {
        var previous = s_current.Value;
        s_current.Value = this;
        return new Scope(previous);
    }

    /// <summary>Restores the context that was current before <see cref="Enter"/>.</summary>
    public readonly struct Scope(SimulationContext? previous) : IDisposable
    {
        /// <inheritdoc/>
        public void Dispose() => s_current.Value = previous;
    }
}
