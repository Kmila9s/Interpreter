using Interpreter.Ir;
using Interpreter.Engine.Models;

namespace Interpreter.Engine;

/// <summary>
/// How a run's values start (v3.2.5 D1): the <see cref="InitialValuePolicy"/> for objects declared
/// without <c>:=</c>, the objects left to their driver (clocks, stimulated ports) and the values set
/// before time 0 (port initials). The engine starts each run from it
/// (<see cref="DeltaCycleEngine.Initialize(IrDesign, RunSeed?)"/>).
/// </summary>
/// <param name="Policy">The policy for objects declared without <c>:=</c>.</param>
public sealed record RunSeed(InitialValuePolicy Policy)
{
    /// <summary>Every object at its declared value (<see cref="InitialValuePolicy.Lrm"/>), nothing set before time 0.</summary>
    public static RunSeed Declared { get; } = new(InitialValuePolicy.Lrm);

    /// <summary>The objects the policy leaves to their driver.</summary>
    public IReadOnlyCollection<IrSignal> Driven { get; init; } = [];

    /// <summary>Values set before time 0 (so no event): the object, its value and, for a part, the path.</summary>
    public IReadOnlyList<(IrSignal Signal, IrValue Value, IrPath? Part)> Initials { get; init; } = [];

    /// <summary>The seed of a timed run: its policy, its clocks and stimulated ports as driven, its port initials.</summary>
    public static RunSeed Of(SimulationConfig config) => new(config.InitialValues)
    {
        Driven = [.. config.Clocks.Select(c => c.Signal).Concat(config.Stimuli.Select(s => s.Signal))],
        Initials = [.. config.PortInitials.Select(i => (i.Signal, i.Value, i.Part))],
    };
}
