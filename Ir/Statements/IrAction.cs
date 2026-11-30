using Interpreter.Interfaces;
using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary>A statement that runs in one step: <c>null</c>, <c>report</c>, <c>assert</c>, textio, <c>std.env.stop</c>.</summary>
public sealed class IrAction(ISimpleStatement statement) : IrStatement
{
    /// <summary>The compiled statement.</summary>
    internal ISimpleStatement Statement { get; } = statement;

    internal override Flow Execute(Executor x) =>
        Statement.Run() is { } end ? Flow.End(end.Line > 0 ? end : end with { Line = SourceLine }) : Flow.Next;
}
