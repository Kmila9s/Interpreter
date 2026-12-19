using Interpreter.Ir.Statements;

namespace Interpreter.Ir;

/// <summary>When a process runs.</summary>
public enum IrSensitivityKind
{
    /// <summary>On an event of a signal of its written sensitivity list.</summary>
    Explicit,
    /// <summary>VHDL-2008 <c>process (all)</c>: on an event of any signal its statements read.</summary>
    All,
    /// <summary>The equivalent process of a concurrent statement: on an event of a signal the statement names.</summary>
    Implicit,
    /// <summary>It suspends on its own <c>wait</c> statements (no sensitivity list).</summary>
    Wait,
    /// <summary>
    /// Every delta cycle: its value can change without an event on a signal it names
    /// (<c>'stable</c>, <c>'quiet</c>, <c>'delayed</c>, <c>'transaction</c>, <c>now</c>).
    /// </summary>
    EveryDelta,
}

/// <summary>Where a process comes from.</summary>
public enum IrProcessOrigin
{
    /// <summary>A <c>process</c> the user wrote.</summary>
    Written,
    /// <summary>The equivalent process of a concurrent statement (assignment, assertion, procedure call).</summary>
    Equivalent,
}

/// <summary>
/// One concurrent unit of a design — a written process or the equivalent process of a
/// concurrent statement — in the order the design declares it, with any generate already
/// unrolled, with its statements in the IR (v3.2.3): the engine runs <see cref="Body"/>
/// through its one executor. A process with a sensitivity list — and the equivalent process
/// of a concurrent statement — is its body followed by an implicit <c>wait on</c> its
/// <see cref="Sensitivity"/> (LRM 11.3): the engine runs it whenever an event wakes it.
/// </summary>
public sealed class IrProcess
{
    /// <summary>The label (<c>lbl : process</c>), or null.</summary>
    public string? Label { get; init; }

    /// <summary>1-based source line of the process or statement (0 when unknown).</summary>
    public int SourceLine { get; init; }

    /// <summary>Written process or equivalent process of a concurrent statement.</summary>
    public required IrProcessOrigin Origin { get; init; }

    /// <summary>When it runs.</summary>
    public required IrSensitivityKind SensitivityKind { get; init; }

    /// <summary>
    /// The signals whose events wake it (<see cref="IrSensitivityKind.Explicit"/>,
    /// <see cref="IrSensitivityKind.All"/>, <see cref="IrSensitivityKind.Implicit"/>); empty otherwise.
    /// </summary>
    public IReadOnlyList<IrSignal> Sensitivity { get; init; } = [];

    /// <summary>
    /// The parts of signals its sensitivity list names (<c>process (clk_in(i), r.lo)</c>, C6), compiled once; their
    /// signals are in <see cref="Sensitivity"/>, and an event on one of <see cref="PartSignals"/> wakes it
    /// only when one of these parts changed (LRM 10.2).
    /// </summary>
    internal IReadOnlyList<IrExpr> SensitivityPartReads { get; init; } = [];

    /// <summary>The signals of <see cref="Sensitivity"/> named only through a part.</summary>
    internal IReadOnlyList<IrSignal> PartSignals { get; init; } = [];

    /// <summary>Its local variables (and constants).</summary>
    public IReadOnlyList<IrSignal> Variables { get; init; } = [];

    /// <summary>Its statements.</summary>
    public required IReadOnlyList<IrStatement> Body { get; init; }
}
