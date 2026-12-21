using Interpreter.Vhdl.Readers;
using Interpreter.Ir.Statements;


namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// Lowers the statements of a VHDL body — as the parser compiled them (expressions, choices,
/// targets, waveforms, calls) — to IR statements (v3.2.3). Nothing is compiled again: each IR
/// statement holds the compiled parts, and its descriptive view is what synthesis reads (v3.2.4).
/// </summary>
internal static class VhdlStatementLowering
{
    /// <summary>The IR form of <paramref name="tasks"/>, in order.</summary>
    public static IReadOnlyList<IrStatement> Lower(IEnumerable<object> tasks) => [.. tasks.Select(One)];

    private static IrStatement One(object task) => task switch
    {
        IAssignment assignment => VhdlAssignments.Lower(assignment),
        IfStructure ifs => new IrIf
        {
            SourceLine = ifs.Branches.FirstOrDefault()?.ConditionLine ?? 0,
            Branches = [.. ifs.Branches.Select(b => new IrBranch(b.Condition, b.IsElse, b.ConditionLine, Lower(b.Tasks)))],
        },
        CaseStructure cs => new IrCase
        {
            SourceLine = cs.Branches.FirstOrDefault()?.ConditionLine ?? 0,
            Selection = new VhdlCaseSelection(cs),
            BranchBodies = [.. cs.Branches.Select(b => Lower(b.Tasks))],
        },
        ForLoopStructure f => new IrLoop { SourceLine = f.SourceLine, Kind = IrLoopKind.For, Label = f.LoopLabel, Range = new VhdlForRange(f), Body = Lower(f.Tasks) },
        WhileLoopStructure w => new IrLoop { SourceLine = w.SourceLine, Kind = IrLoopKind.While, Label = w.LoopLabel, Condition = w.Condition, Body = Lower(w.Tasks) },
        SimpleLoopStructure s => new IrLoop { SourceLine = s.SourceLine, Kind = IrLoopKind.Plain, Label = s.LoopLabel, Body = Lower(s.Tasks) },
        LoopControlStatement c => new IrLoopControl { SourceLine = c.SourceLine, IsExit = c is ExitStatement, Label = c.Label, Condition = c.Condition },
        WaitForStatement w => VhdlWaits.Of(w),
        ReturnStatement r => new IrReturn { SourceLine = r.SourceLine, Value = r.Expression, Result = r.Expression is { } e ? new VhdlReturnResult(e) : null },
        ProcedureCallStatement call => new IrCall(new VhdlProcedureCall(call)) { SourceLine = call.SourceLine },
        ISimpleStatement simple => ActionOf(simple),
        _ => throw new InvalidOperationException($"no IR form for the statement {task.GetType().Name}"),
    };

    // A statement that runs in one step: what it is, its text, condition and reads, and the statement itself as the step.
    private static IrAction ActionOf(ISimpleStatement s) => new(
        s switch
        {
            NullStatement => IrActionKind.Null,
            ReportStatement => IrActionKind.Report,
            AssertStatement => IrActionKind.Assert,
            TextioCall => IrActionKind.Textio,
            EndSimulationStatement => IrActionKind.Stop,
            _ => throw new InvalidOperationException($"internal: the action {s.GetType().Name} (line {s.SourceLine}) has no IR kind"),
        },
        s switch
        {
            NullStatement => "null",
            ReportStatement r => $"report {r.RawExpression}",
            AssertStatement a => $"assert {a.ConditionString}",
            TextioCall t => t.Procedure,
            EndSimulationStatement e => $"std.env.{e.Procedure}",
            _ => s.GetType().Name,
        },
        s,
        () => (s as AssertStatement)?.Condition,
        () => s switch
        {
            AssertStatement a => a.ReadItems,
            ReportStatement r => r.ReadItems,
            TextioCall t => t.ReadItems,
            _ => [],
        })
    { SourceLine = s.SourceLine };
}
