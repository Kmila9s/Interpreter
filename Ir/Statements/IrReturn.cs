using Interpreter.Services.Execution;

namespace Interpreter.Ir;

/// <summary><c>return [expression]</c>: ends the innermost subprogram call.</summary>
public sealed class IrReturn : IrStatement
{
    /// <summary>A function's result expression; null in a procedure.</summary>
    public IrExpr? Value { get; init; }

    internal override Flow Execute(Executor x) => Flow.Return(Value?.Evaluate());
}
