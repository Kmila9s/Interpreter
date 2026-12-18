using Interpreter.Engine;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Ir.Statements;

/// <summary>
/// What one branch of an assignment runs, compiled once from the front-end's assignment (v3.2.7 C5): its destination,
/// its value and the rest of its waveform, and whether it writes a variable. The engine runs this, never the parsed
/// assignment.
/// </summary>
internal sealed class IrWrite
{
    private readonly IrTarget _target;
    private readonly IrExpr _value;
    private readonly string? _name;                 // the object written, for the errors of the value
    private readonly Waveform? _waveform;           // null for a variable assignment
    private readonly IrExpr[] _later;               // the waveform's elements after the first
    private readonly bool _variable;
    private readonly string? _notWritable;          // why the target cannot be assigned (an input port), raised when it runs
    private readonly int _line;

    private IrWrite(IrTarget target, IrExpr value, string? name, Waveform? waveform, IrExpr[] later, bool variable, string? notWritable, int line)
    {
        _target = target;
        _value = value;
        _name = name;
        _waveform = waveform;
        _later = later;
        _variable = variable;
        _notWritable = notWritable;
        _line = line;
    }

    /// <summary>The write of <paramref name="op"/>, an assignment the front-end read.</summary>
    internal static IrWrite From(Operation op) => new(op.Destination, op.Expr, op.Result?.Name, op.Waveform, [.. op.LaterElements],
        op.IsVariableAssignment,
        op.Result is { IsPort: true, PortType: Parser.Models.Constants.PortType.IN } port
            ? $"input port \"{port.Name}\" cannot be assigned (line {op.SourceLine}): a port of mode in is read-only (LRM 6.5.2); declare it out or inout, or assign a signal instead"
            : null,
        op.SourceLine);

    /// <summary>
    /// Evaluates the value and writes it — the one write path of an assignment: whole or part target, a waveform with
    /// its delay mechanism through <paramref name="scheduler"/>'s drivers, or a variable (<c>:=</c>) at once; without a
    /// scheduler (a function body), at once, with the same fit and bound check as in a process (C4c).
    /// </summary>
    internal void Run(Values.EvalContext ctx, SignalScheduler? scheduler)
    {
        if (_notWritable is not null) throw new SimulationRuntimeException(_notWritable, _line);
        var value = _value.EvaluateArgument(ctx, out _, _name);
        if (scheduler is null || _variable)
        {
            _target.Assign(ctx, value, _line);
            return;
        }
        _target.Schedule(ctx, scheduler, Waveform(ctx, value), _line, _waveform?.Mechanism ?? DelayMechanism.Inertial,
            _waveform?.RejectFs(ctx, _line) ?? -1);
    }

    // Every element of the waveform, packed, with its delay evaluated now; first is the first element's value.
    private IReadOnlyList<WaveformElement> Waveform(Values.EvalContext ctx, IrValue first)
    {
        if (_waveform is not { IsPlain: false } w) return [new WaveformElement(first, 0)];
        var result = new WaveformElement[w.Elements.Count];
        result[0] = new(first, w.ElementDelayFs(ctx, 0, _line));
        for (int i = 1; i < result.Length; i++)
            result[i] = new(_later[i - 1].EvaluateArgument(ctx, out _, _name), w.ElementDelayFs(ctx, i, _line));
        return result;
    }
}
