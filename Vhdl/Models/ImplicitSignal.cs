using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The implicit signal <c>S'delayed(T)</c> (LRM 16.2.3, v3.2.7 G145): a signal of <c>S</c>'s type and
/// initial value whose value is <c>S</c>'s delayed by <c>T</c> (by one simulation cycle for <c>T = 0</c>).
/// It is driven by its equivalent process <c>R &lt;= transport S after T</c> (<see cref="Driver"/>); the
/// design adapter makes both part of the design (a signal and a concurrent unit), so the scheduler
/// delays it like any other transport assignment. GHDL does not dump implicit signals, nor does Kmila.
/// </summary>
public sealed class ImplicitSignal : Variable
{
    private Process? _driver;
    private readonly DesignContext _design;

    /// <summary>The implicit signal of <paramref name="source"/>'s <c>'delayed(T)</c>, read at <paramref name="line"/>.</summary>
    /// <param name="design">The load it is declared in (its equivalent process is compiled there).</param>
    /// <param name="source">The signal <c>S</c>.</param>
    /// <param name="delayFs">The static time <c>T</c> in femtoseconds (0 when omitted).</param>
    /// <param name="line">The 1-based line of the expression that reads it.</param>
    public ImplicitSignal(DesignContext design, Variable source, long delayFs, int line)
        // A name no VHDL identifier can take (two underscores) that the equivalent assignment can still name.
        : base($"{source.Name}__delayed_{delayFs}fs", source.Value?.ToString() ?? string.Empty, source.Type)
    {
        _design = design;
        Source = source;
        DelayFs = delayFs;
        Line = line;
        Size = source.Size;
        ScalarRange = source.ScalarRange;
        RealRange = source.RealRange;
        HasInitializer = source.HasInitializer; // its initial value is S's, under either policy
        CopyShapeFrom(source);
    }

    /// <summary>The signal <c>S</c> it delays.</summary>
    public Variable Source { get; }

    /// <summary>The delay <c>T</c>, in femtoseconds.</summary>
    public long DelayFs { get; }

    /// <summary>The line of the expression that reads it (where its equivalent process reports).</summary>
    public int Line { get; }

    /// <summary>Its equivalent process: <c>R &lt;= transport S after T</c>, sensitive to <c>S</c> (built once).</summary>
    public Process Driver => _driver ??= BuildDriver();

    private Process BuildDriver()
    {
        var scope = new AnalysisScope(_design, [Source, this]);
        var assignment = new Operation($"{Name} <= transport {Source.Name} after {DelayFs} fs", scope, sourceLine: Line, validate: true);
        return Process.Implicit(scope, assignment, [Source], label: null);
    }
}
