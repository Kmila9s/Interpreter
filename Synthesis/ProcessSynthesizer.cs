using Interpreter.Ir;
using Interpreter.Ir.Statements;

namespace Interpreter.Synthesis;

/// <summary>
/// Synthesizes one process (v3.2.4 G): combinational (each written signal driven through a BUF
/// from its value), or clocked (<see cref="ClockDetector"/>: a DFF per written signal, and per
/// variable read before it is written). The only <c>catch</c> of synthesis is here: a process
/// whose body has a construct synthesis does not draw, or that exceeds the budget, is rolled back
/// and drawn as a black box with the reason (construct and line).
/// </summary>
internal static class ProcessSynthesizer
{
    public static void Synthesize(IrProcess process, SynthesisContext ctx)
    {
        string name = process.Label ?? $"p{process.SourceLine}";
        foreach (var variable in process.Variables) ctx.QualifyVariable(variable, name);
        string combinational = process.Origin == IrProcessOrigin.Equivalent
            ? process.Body.FirstOrDefault(s => s is not IrWait)?.Text ?? $"process({Sensitivity(process)})"
            : $"process({Sensitivity(process)})";
        var mark = ctx.Checkpoint();
        string group = combinational;
        try
        {
            var clock = ClockDetector.Detect(process);
            if (clock is not null) group = $"process: {(clock.Edge.Rising ? "rising_edge" : "falling_edge")}({ClockName(clock)})";
            var body = new BodySynthesizer(ctx, group);
            if (clock is null)
            {
                body.Run(process.Body);
                DriveSignals(body, ctx, group);
                return;
            }
            Clocked(process, clock, body, ctx, group);
        }
        catch (SynthesisUnsupported e)
        {
            ctx.Rollback(mark);
            Blackbox(process, ctx, group, "BlackboxProcess",
                $"process {name} (line {process.SourceLine}) is drawn as a black box: {e.Message}");
        }
        catch (SynthesisBudgetExceeded e)
        {
            ctx.Rollback(mark);
            Blackbox(process, ctx, group, "SynthesisBudget",
                $"process {name} (line {process.SourceLine}) produced {e.Message}; it is drawn as a black box");
        }
    }

    private static string Sensitivity(IrProcess p) => string.Join(",", p.Sensitivity.Select(s => s.Name));

    private static string ClockName(ClockShape clock) => clock.Edge.Clock is Ir.Expressions.IrRef r ? r.Name : "clk";

    private static bool IsVariable(DriveKey key) => key.Signal.Kind is IrObjectKind.Variable or IrObjectKind.Parameter or IrObjectKind.LoopParameter;

    /// <summary>Drives each signal <paramref name="body"/> wrote from its value (a BUF; combinational), and forgets it.</summary>
    internal static List<DriveKey> DriveSignals(BodySynthesizer body, SynthesisContext ctx, string group)
    {
        var driven = new List<DriveKey>();
        foreach (var (key, value) in body.Running.ToList())
        {
            if (IsVariable(key)) continue;
            body.Running.Remove(key);
            if (body.KeyNet(key).Id == value.Id) continue;
            driven.Add(key);
            foreach (var (named, net) in body.Drivers(key, value))
                ctx.AddCell(CellKind.BUF, [new Pin("A", net.Id)], [new Pin("Y", named.Id)], group);
        }
        return driven;
    }

    private static void Clocked(IrProcess process, ClockShape clock, BodySynthesizer body, SynthesisContext ctx, string group)
    {
        // Before the clocked `if`: combinational; its variables are what the clocked part reads.
        body.Run(clock.Before);
        var combinational = DriveSignals(body, ctx, group);

        // After it: combinational over the registers' outputs (a variable read there keeps its
        // value between edges: it is a register too).
        var after = new BodySynthesizer(ctx, group);
        after.Run(clock.After);
        combinational.AddRange(DriveSignals(after, ctx, group));

        var conditions = new List<Net>();
        var branches = new List<Dictionary<DriveKey, Net>>();
        foreach (var branch in clock.Asynchronous)
        {
            conditions.Add(body.Expressions(branch.ConditionLine).Of(branch.Condition!.Root));
            branches.Add(body.Walk(branch.Body));
        }
        var clocked = body.Walk(clock.Body);
        if (clock.Edge.Enable is { } enable)
        {
            var en = body.Expressions(process.SourceLine).Of(enable);
            foreach (var key in clocked.Keys.ToList())
                clocked[key] = ctx.Mux(en, clocked[key], body.Current(key), group);
        }
        body.Merge(conditions, branches, clocked);

        var clk = body.Expressions(process.SourceLine).Of(clock.Edge.Clock);
        foreach (var (key, value) in body.Running.ToList())
        {
            if (IsVariable(key) && !body.ReadBeforeWrite.Contains(key) && !after.ReadBeforeWrite.Contains(key)) continue; // assigned before every read: no register (GHDL)
            if (body.KeyNet(key).Id == value.Id) continue;
            if (combinational.Contains(key))
                throw new SynthesisUnsupported(process.SourceLine, $"signal {key.Signal.Name}{key.Part} written inside and outside the clock edge",
                    "one signal cannot be both a register and combinational logic: write it only inside the clocked if, or only outside it");
            foreach (var (q, d) in body.Drivers(key, value))
            {
                var attrs = new Dictionary<string, string> { ["Edge"] = clock.Edge.Rising ? "rising" : "falling" };
                // What yosys's fsm_detect reads of a register (v3.2.7 L4): the asynchronous controls at the root of its D
                // (outside the next-state logic), and an explicit initial value of a register without them (GHDL's init).
                if (clock.Asynchronous.Count > 0) attrs["AsyncControls"] = clock.Asynchronous.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                else if (key.Signal.HasInitializer && key.Signal.Kind != IrObjectKind.Variable) attrs["Init"] = "true";
                if (body.Memories.Contains(key) && !body.StaticWrites.Contains(key))
                {
                    attrs["Memory"] = "true";
                    attrs["Source"] = key.Signal.Name;
                }
                ctx.AddCell(CellKind.DFF, [new Pin("D", d.Id), new Pin("CLK", clk.Id)], [new Pin("Q", q.Id)], group, attrs);
            }
        }
    }

    /// <summary>The process as one opaque cell: its sensitivity in, the signals it writes out.</summary>
    private static void Blackbox(IrProcess process, SynthesisContext ctx, string group, string kind, string reason)
    {
        var inputs = process.Sensitivity.DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new Pin(s.Name, ctx.NetOf(s).Id)).ToList();
        var outputs = IrWalk.Writes(process.Body).Select(w => w.Target).OfType<IrObjectTarget>()
            .Where(t => t.Signal is { Kind: IrObjectKind.Port or IrObjectKind.Signal })
            .Select(t => t.Signal!).DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new Pin(s.Name, ctx.NetOf(s).Id)).ToList();
        ctx.AddCell(CellKind.BLACKBOX_PROCESS, inputs, outputs, group, new Dictionary<string, string> { ["Reason"] = reason });
        ctx.AddDiagnostic(kind, reason, group);
    }
}
