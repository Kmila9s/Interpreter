namespace Interpreter.Services;

/// <summary>
/// How the current run treats forms GHDL rejects while simulating (rule 26, v3.2.5 I). A
/// permissive run (the App, <c>kmila sim</c>) executes them with their natural meaning and says
/// so; a strict run (the bench, the GHDL oracles: <see cref="Models.SimulationConfig.Strict"/>)
/// stops as GHDL does, so their results compare with GHDL's. Scoped to the run's async flow.
/// </summary>
public static class RunRules
{
    private static readonly AsyncLocal<bool> _strict = new();

    /// <summary>True while a strict run executes (and in the code it calls).</summary>
    public static bool Strict
    {
        get => _strict.Value;
        internal set => _strict.Value = value;
    }
}
