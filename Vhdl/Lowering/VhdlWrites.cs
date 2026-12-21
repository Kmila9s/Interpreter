using Interpreter.Ir.Statements;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Lowering;

/// <summary>The write of a VHDL assignment, as the IR runs it (v3.3.1 F, out of <see cref="IrWrite"/>).</summary>
internal static class VhdlWrites
{
    /// <summary>The write of <paramref name="op"/>, an assignment the front-end read.</summary>
    public static IrWrite Of(Operation op) => new(op.Destination, op.Expr, op.Result?.Name, op.Waveform, [.. op.LaterElements],
        op.IsVariableAssignment,
        op.Result is { IsPort: true, PortType: Parser.Models.Constants.PortType.IN } port
            ? $"input port \"{port.Name}\" cannot be assigned (line {op.SourceLine}): a port of mode in is read-only (LRM 6.5.2); declare it out or inout, or assign a signal instead"
            : null,
        op.SourceLine);
}
