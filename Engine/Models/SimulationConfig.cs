using Interpreter.Vhdl.Models;

namespace Interpreter.Engine.Models;

/// <summary>
/// Configuration for running a simulation via SimulationRunner.
/// </summary>
public class SimulationConfig
{
    /// <summary>The design to simulate, in its language-neutral form (<see cref="Ir.IrDesign"/>).</summary>
    public required Ir.IrDesign Design { get; init; }

    /// <summary>
    /// The stop time, in femtoseconds: instants 0..DurationFs are simulated, events at
    /// the stop time included, as GHDL's <c>--stop-time</c>. Every time in a run is an
    /// exact number of femtoseconds (v3.2.3: there is no tick to round to).
    /// </summary>
    public ulong DurationFs { get; init; }

    /// <summary>
    /// Clock signal configurations (auto-toggling clocks).
    /// </summary>
    public List<ClockConfig> Clocks { get; init; } = new();

    /// <summary>
    /// Stimulus events (value changes at specific instants).
    /// </summary>
    public List<StimulusEvent> Stimuli { get; init; } = new();

    /// <summary>
    /// Initial values of input ports set before time 0 (the actual's initial value in a
    /// testbench): the port starts there, with no event at t=0.
    /// </summary>
    public List<StimulusEvent> PortInitials { get; init; } = new();

    /// <summary>How objects declared without <c>:=</c> start (LRM by default).</summary>
    public InitialValuePolicy InitialValues { get; init; } = InitialValuePolicy.Lrm;

    /// <summary>
    /// Run with GHDL's run-time checks for forms the standard rejects (rule 26): the bench and the
    /// GHDL oracles set it to compare with GHDL; the App and <c>kmila sim</c> run permissive
    /// (e.g. a vector of another width is aligned to the right, with a notice, instead of
    /// «bound check failure»).
    /// </summary>
    public bool Strict { get; set; }

    /// <summary>
    /// The file the design was read from, as its messages name it (<c>tb.vhdl:20:@5ns:(report note): …</c>);
    /// when null, <c>&lt;design&gt;.vhdl</c>.
    /// </summary>
    public string? SourceName { get; init; }

    /// <summary>The file name the run's messages cite.</summary>
    public string MessageFile => SourceName ?? $"{Design.Name}.vhdl";
}

/// <summary>Initial values of objects declared without an explicit <c>:=</c>.</summary>
public enum InitialValuePolicy
{
    /// <summary>IEEE 1076 (like GHDL): every object starts at its declared value or <c>T'left</c> (<c>'U'</c> for std_logic).</summary>
    Lrm,
    /// <summary>
    /// Teaching aid: objects without <c>:=</c> and undriven ports start at 0 (<c>en</c>/<c>enable</c> at 1),
    /// so a design without reset shows numbers instead of <c>U</c>.
    /// </summary>
    Didactic,
}

/// <summary>
/// Defines an auto-toggling clock signal.
/// </summary>
public class ClockConfig
{
    /// <summary>The clock port.</summary>
    public required Ir.IrSignal Signal { get; init; }

    /// <summary>The half period, in femtoseconds: the clock toggles at every multiple of it.</summary>
    public ulong HalfPeriodFs { get; init; } = PhysicalTime.FsPerNs;

    /// <summary>
    /// Initial state of the clock ('0' or '1').
    /// </summary>
    public bool InitialHigh { get; init; } = false;
}

/// <summary>
/// A stimulus event: set a signal to a value at a specific instant.
/// </summary>
public class StimulusEvent
{
    /// <summary>The instant at which to apply this stimulus, in femtoseconds.</summary>
    public ulong AtFs { get; init; }

    /// <summary>The port to change.</summary>
    public required Ir.IrSignal Signal { get; init; }

    /// <summary>The value to set, read from its text by the design's front-end (<c>IHdlFrontend.ParseValue</c>, v3.2.5 D3).</summary>
    public required Ir.IrValue Value { get; init; }

    /// <summary>The part of <see cref="Signal"/> driven (<c>p.lo</c>, <c>v(3)</c>; see <see cref="Ir.IrDesign.ResolvePort"/>), or null for the whole port.</summary>
    public Ir.IrPath? Part { get; init; }
}
