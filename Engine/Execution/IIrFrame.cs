using Interpreter.Ir.Statements;
using Interpreter.Ir.Values;

namespace Interpreter.Engine.Execution;

/// <summary>
/// One subprogram call's frame, as the front-end binds it (v3.3.1 G1): the body it runs and how it takes, gives back and
/// releases its cells. The executor pushes and pops frames, counts their depth and reports their file; the formals,
/// locals and copy-out are the front-end's.
/// </summary>
internal interface IIrFrame
{
    /// <summary>The called subprogram's statements.</summary>
    IReadOnlyList<IrStatement> Statements { get; }

    /// <summary>The called subprogram's name (for messages).</summary>
    string Name { get; }

    /// <summary>The file the body was read from; null for the design's own text.</summary>
    string? SourceFile { get; }

    /// <summary>Enters the call: binds the formals, initializes the locals and makes this the innermost frame of <paramref name="ctx"/>.</summary>
    void Enter(EvalContext ctx);

    /// <summary>Points the body's slots at this call's cells again (another process may have run the same body meanwhile).</summary>
    void Reinstate(EvalContext ctx);

    /// <summary>Leaves the call at its end: copies out, and gives the caller's frame back.</summary>
    void Leave(EvalContext ctx, int line);

    /// <summary>Releases the call without copying out (the run was unwound).</summary>
    void Unbind(EvalContext ctx);
}
