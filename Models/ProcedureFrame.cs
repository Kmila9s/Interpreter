using Interpreter.Repositories;

namespace Interpreter.Models;

/// <summary>
/// A procedure call running inside a wait-driven process. Pushed on <c>Process.Frames</c>
/// when the engine's process-aware runner enters a procedure call; popped when the
/// procedure returns. A <c>wait</c> anywhere inside the procedure body (top level, an
/// if/case branch, a for/while/simple loop, or a nested procedure call) captures the resume
/// position here and keeps the frame on the stack until the wake fires — complementing
/// <see cref="LoopFrame"/> (loops) and <see cref="BranchFrame"/> (if/case).
/// </summary>
/// <remarks>
/// The call runs the procedure's body compiled once (<see cref="SubprogramBody"/>) in its own
/// <see cref="Activation"/> (v3.2.2): two processes inside the same procedure, or the levels
/// of a recursion, keep their own formals and locals; on resume the engine reinstates the
/// activation before the body continues.
/// </remarks>
public sealed class ProcedureFrame : IProcessFrame
{
    /// <summary>This call: its cells and the body it runs.</summary>
    public required Activation Activation { get; init; }

    /// <summary>Index into the body's statements where execution resumes.</summary>
    public int InnerPc { get; set; }

    /// <summary>The call statement (its line reports errors and the copy-out).</summary>
    public required ProcedureCallStatement CallRef { get; init; }
}
