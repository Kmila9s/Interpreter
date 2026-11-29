using Interpreter.Repositories;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>A procedure call: its body runs in a fresh activation (formals, locals, copy-out).</summary>
public sealed class IrCall(ProcedureCallStatement call) : IrStatement
{
    /// <summary>The compiled call (association list and binder).</summary>
    internal ProcedureCallStatement Call { get; } = call;

    internal override Flow Execute(Executor x)
    {
        // A procedure without a body (known only by its signature) does nothing.
        if (Call.Activate() is { } activation) x.PushCall(activation, Call.SourceLine);
        return Flow.Next;
    }
}
