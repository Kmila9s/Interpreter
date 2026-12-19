using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;

namespace Interpreter.Synthesis;

/// <summary>A clock edge in a condition: the clock, its edge, and the enable it is AND-ed with (S3), if any.</summary>
internal sealed record ClockEdge(IrNode Clock, bool Rising, IrNode? Enable);

/// <summary>
/// The shape of a clocked process (v3.2.4 G): <paramref name="Edge"/>, the branches before the
/// edge's (asynchronous controls, in order), the edge's body, and the statements a clock-edge
/// <c>wait</c> guards (R4). <paramref name="Before"/> and <paramref name="After"/> are the
/// process's statements around its clocked <c>if</c> (v3.2.4 H): combinational, as in
/// <c>ghdl synth</c> (<c>if rising_edge(clk) then … end if; q &lt;= r;</c>).
/// </summary>
internal sealed record ClockShape(ClockEdge Edge, IReadOnlyList<IrBranch> Asynchronous, IReadOnlyList<IrStatement> Body)
{
    /// <summary>The statements before the clocked <c>if</c>.</summary>
    public IReadOnlyList<IrStatement> Before { get; init; } = [];

    /// <summary>The statements after the clocked <c>if</c>.</summary>
    public IReadOnlyList<IrStatement> After { get; init; } = [];
}

/// <summary>
/// Finds the register shape of a process (v3.2.4 G): <c>if</c> whose branch tests a clock edge in
/// any position (S1: the branches before it are asynchronous controls), the edge AND-ed with an
/// enable (S3), the <c>clk'event and clk = '1'</c> idiom (S2) and <c>not clk'stable</c>, and a
/// process whose only wait is a clock-edge <c>wait until</c> at its start or end (R4).
/// </summary>
internal static class ClockDetector
{
    /// <summary>The register shape of <paramref name="process"/>, or null when it is combinational.</summary>
    /// <exception cref="SynthesisUnsupported">A branch after the clock edge's (no register has it).</exception>
    public static ClockShape? Detect(IrProcess process)
    {
        var body = process.Body;
        if (process.SensitivityKind == IrSensitivityKind.Wait)
        {
            if (body is [IrWait { Until: { } first } w, ..] && EdgeOf(first) is { } atStart && !body.Skip(1).Any(s => s is IrWait))
                return new ClockShape(atStart, [], [.. body.Skip(1)]);
            if (body is [.., IrWait { Until: { } last }] && EdgeOf(last) is { } atEnd && !body.Take(body.Count - 1).Any(s => s is IrWait))
                return new ClockShape(atEnd, [], [.. body.Take(body.Count - 1)]);
            return null;
        }
        // The one `if` that tests a clock edge; the statements around it are combinational.
        var clocked = body.Select((s, i) => (s, i)).Where(x => x.s is IrIf candidate && TestsEdge(candidate)).ToList();
        if (clocked.Count != 1) return null;
        int at = clocked[0].i;
        if (IrWalk.Descendants([.. body.Take(at), .. body.Skip(at + 1)]).OfType<IrIf>().Any(TestsEdge)) return null;
        return Register((IrIf)body[at]) is { } shape ? shape with { Before = [.. body.Take(at)], After = [.. body.Skip(at + 1)] } : null;
    }

    private static bool TestsEdge(IrIf ifs) => ifs.Branches.Any(b => b.Condition is { } c && EdgeOf(c.Root) is not null);

    private static ClockShape? Register(IrIf ifs)
    {
        for (int k = 0; k < ifs.Branches.Count; k++)
        {
            if (ifs.Branches[k].Condition is not { } condition || EdgeOf(condition.Root) is not { } edge) continue;
            // `else null;` after the edge (or an else that only reports) changes nothing: still a register.
            if (k + 1 < ifs.Branches.Count && ifs.Branches.Skip(k + 1).All(b => b.IsElse && !Writes(b.Body)))
                return new ClockShape(edge, [.. ifs.Branches.Take(k)], ifs.Branches[k].Body);
            if (k + 1 < ifs.Branches.Count)
                throw new SynthesisUnsupported(ifs.Branches[k + 1].ConditionLine, "a branch after the clock edge",
                    $"the clock edge of line {ifs.Branches[k].ConditionLine} must be the last branch: no register has an else after its clock");
            return new ClockShape(edge, [.. ifs.Branches.Take(k)], ifs.Branches[k].Body);
        }
        return null;
    }

    private static bool Writes(IReadOnlyList<IrStatement> body) =>
        IrWalk.Descendants(body).Any(s => s is IrAssign or IrCall);

    /// <summary>The clock edge <paramref name="node"/> tests, or null.</summary>
    public static ClockEdge? EdgeOf(IrNode node)
    {
        switch (node)
        {
            case IrEdge e:
                return new ClockEdge(e.Clock, e.Rising, null);
            case IrBinary { Op: IrOp.And } and:
                if (Idiom(and.Left, and.Right) is { } idiom) return idiom;
                if (EdgeOf(and.Left) is { Enable: null } left) return left with { Enable = and.Right };
                if (EdgeOf(and.Right) is { Enable: null } right) return right with { Enable = and.Left };
                return null;
            default:
                return null;
        }
    }

    /// <summary><c>clk'event and clk = '1'</c> (either order; <c>not clk'stable</c> too): the clock and its edge.</summary>
    private static ClockEdge? Idiom(IrNode a, IrNode b)
    {
        static IrNode? Changed(IrNode n) => n switch
        {
            IrAttribute { Kind: IrAttributeKind.Event } e => e.Signal,
            IrUnary { Op: IrOp.Not, Operand: IrAttribute { Kind: IrAttributeKind.Stable } s } => s.Signal,
            _ => null,
        };
        static (IrNode Clock, bool Rising)? Level(IrNode n) => n is IrBinary { Op: IrOp.Eq } eq && eq.Right is IrConst c
            && (c.Value?.ToString() ?? c.Text).Trim('\'', '"') is "1" or "0" ? (eq.Left, (c.Value?.ToString() ?? c.Text).Trim('\'', '"') == "1") : null;
        foreach (var (changed, level) in new[] { (a, b), (b, a) })
            if (Changed(changed) is { } clock && Level(level) is { } l && SameSignal(clock, l.Clock))
                return new ClockEdge(clock, l.Rising, null);
        return null;
    }

    /// <summary>The same signal, or the same element of one (<c>clk_in(2)'event and clk_in(2) = '0'</c>).</summary>
    private static bool SameSignal(IrNode a, IrNode b) => (a, b) switch
    {
        (IrRef x, IrRef y) => x.Signal is not null && ReferenceEquals(x.Signal, y.Signal),
        (IrIndex x, IrIndex y) => SameSignal(x.Source, y.Source) && StaticIndex(x.Index) is { } i && i == StaticIndex(y.Index),
        _ => false,
    };

    /// <summary>The value of a fixed index: a number, or a constant (a generate parameter: <c>clk_in(i)</c>).</summary>
    private static string? StaticIndex(IrNode index) => index switch
    {
        IrConst c => c.Value?.ToString(),
        IrRef { Signal: { Kind: IrObjectKind.Constant or IrObjectKind.Generic, StaticValue: { } v } } => v,
        _ => null,
    };
}
