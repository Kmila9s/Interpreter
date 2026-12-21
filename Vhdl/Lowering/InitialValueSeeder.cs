using Parser.Models;
using Interpreter.Engine.Models;
using static Parser.Models.Constants;
using Interpreter.Vhdl.Semantics;
using Interpreter.Engine;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// Applies an <see cref="InitialValuePolicy"/> before a run: the single place that decides how
/// objects declared without <c>:=</c> start. <see cref="InitialValuePolicy.Lrm"/> leaves every
/// object at the value its declaration gave it (the explicit one or <c>T'left</c>);
/// <see cref="InitialValuePolicy.Didactic"/> seeds them, and every undriven port, at 0.
/// </summary>
internal static class InitialValueSeeder
{
    /// <summary>
    /// Seeds <paramref name="objects"/> under <paramref name="policy"/>; objects in
    /// <paramref name="driven"/> (clocks, stimulated ports) are left to their driver.
    /// </summary>
    private static void Apply(Ir.Values.EvalContext ctx, InitialValuePolicy policy, IEnumerable<Variable> objects, IReadOnlySet<Variable> driven)
    {
        if (policy == InitialValuePolicy.Lrm) return;
        foreach (var v in objects)
        {
            if (driven.Contains(v) || v.IsConstant || (v.HasInitializer && !v.IsPort)) continue;
            if (DidacticValue(v) is { } value) ctx.Write(v, value);
        }
    }

    /// <summary>
    /// Starts a run of <paramref name="design"/> that owns <paramref name="simulation"/>: a new store (every object at
    /// its declared value) and the run's evaluation context over it (<paramref name="strict"/>: rule 26), the files the
    /// design declares open, then <paramref name="seed"/>'s policy (driven objects are left to their driver) and its
    /// initial values — values from before time 0, so no event. Returns the run's context (its store holds the values).
    /// </summary>
    internal static Ir.Values.EvalContext Start(Ir.IrDesign design, RunSeed seed, SimulationContext simulation, bool strict)
    {
        var objects = design.Objects.Concat(design.Processes.SelectMany(p => p.Variables)).ToList();
        // The processes' loop parameters have cells too (v3.2.7 C3b), never seeded: a loop writes them before reading.
        var store = Ir.SignalStore.Start(design.Cells, objects.Concat(design.LoopParameters));
        var ctx = new Ir.Values.EvalContext(design.Runtime, simulation, store, strict);
        Interpreter.Vhdl.Models.TextioFiles.StartRun(ctx);
        Apply(ctx, seed.Policy, objects.Select(store.Cell), new HashSet<Variable>(seed.Driven.Select(store.Cell)));
        foreach (var (signal, value, part) in seed.Initials) store.Write(ctx, signal, value, part, scheduler: null);
        return ctx;
    }

    /// <summary>
    /// The didactic start value of <paramref name="v"/>, or null to keep its declared one. It depends only
    /// on the object's type, never on its name: an enable starts at 0 like everything else (v3.2.7, user
    /// decision A); a run that wants it at 1 says so (<c>--initial en=1</c>, <c>portInitials</c>, a switch).
    /// </summary>
    private static object? DidacticValue(Variable v)
    {
        if (v.EnumLiterals is { Count: > 0 } || v.Type is DATATYPES.STRING or DATATYPES.CHARACTER)
            return null;
        if (v.Layout is not null || v.ElementShape?.Layout is not null)
            return v.IsPort ? new string('0', v.Size) : null;
        return v.Type switch
        {
            DATATYPES.INTEGER or DATATYPES.NATURAL => v.ScalarRange is { } r ? (int)Math.Clamp(0, r.Low, r.High) : 0,
            DATATYPES.BOOLEAN => false,
            _ => v.Size > 1 ? new string('0', v.Size) : "0",
        };
    }
}
