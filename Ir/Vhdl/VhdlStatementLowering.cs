using Interpreter.Interfaces;
using Interpreter.Repositories;

namespace Interpreter.Ir.Vhdl;

/// <summary>
/// Lowers the statements of a VHDL body — as the parser compiled them (expressions, choices,
/// targets, waveforms, calls) — to IR statements (v3.2.3). Nothing is compiled again: each IR
/// statement holds the compiled parts. The parse tree stays for synthesis until v3.2.4.
/// </summary>
internal static class VhdlStatementLowering
{
    /// <summary>The IR form of <paramref name="tasks"/>, in order.</summary>
    public static IReadOnlyList<IrStatement> Lower(IEnumerable<object> tasks) => [.. tasks.Select(One)];

    private static IrStatement One(object task) => task switch
    {
        Services.Operation op => new IrAssign(op) { SourceLine = op.SourceLine },
        IAssignment assignment => new IrAssign(assignment),
        IfStructure ifs => new IrIf
        {
            SourceLine = ifs.Branches.FirstOrDefault()?.ConditionLine ?? 0,
            Branches = [.. ifs.Branches.Select(b => new IrBranch(b.Condition, b.IsElse, b.ConditionLine, Lower(b.Tasks)))],
        },
        CaseStructure cs => new IrCase
        {
            SourceLine = cs.Branches.FirstOrDefault()?.ConditionLine ?? 0,
            Selection = cs,
            Bodies = [.. cs.Branches.Select(b => Lower(b.Tasks))],
        },
        ForLoopStructure f => new IrLoop { Kind = IrLoopKind.For, Label = f.LoopLabel, Range = f, Body = Lower(f.Tasks) },
        WhileLoopStructure w => new IrLoop { Kind = IrLoopKind.While, Label = w.LoopLabel, Condition = w.Condition, Body = Lower(w.Tasks) },
        SimpleLoopStructure s => new IrLoop { Kind = IrLoopKind.Plain, Label = s.LoopLabel, Body = Lower(s.Tasks) },
        LoopControlStatement c => new IrLoopControl { IsExit = c is ExitStatement, Label = c.Label, Condition = c.Condition },
        WaitForStatement w => new IrWait(w) { SourceLine = w.SourceLine },
        ReturnStatement r => new IrReturn { Value = r.Expression },
        ProcedureCallStatement call => new IrCall(call) { SourceLine = call.SourceLine },
        ISimpleStatement simple => new IrAction(simple),
        _ => throw new InvalidOperationException($"no IR form for the statement {task.GetType().Name}"),
    };
}
