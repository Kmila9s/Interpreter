using Interpreter.Engine;
using Interpreter.Engine.Models;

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
    private readonly IIrWaveform? _waveform;        // null for a variable assignment
    private readonly IrExpr[] _later;               // the waveform's elements after the first
    private readonly bool _variable;
    private readonly string? _notWritable;          // why the target cannot be assigned (an input port), raised when it runs
    private readonly int _line;

    internal IrWrite(IrTarget target, IrExpr value, string? name, IIrWaveform? waveform, IrExpr[] later, bool variable, string? notWritable, int line)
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

    /// <summary>
    /// Evaluates the value and writes it — the one write path of an assignment: whole or part target, a waveform with
    /// its delay mechanism through <paramref name="scheduler"/>'s drivers, or a variable (<c>:=</c>) at once; without a
    /// scheduler (a function body), at once, with the same fit and bound check as in a process (C4c).
    /// </summary>
    internal void Run(Values.EvalContext ctx, SignalScheduler? scheduler)
    {
        if (_notWritable is not null) throw new SimulationRuntimeException(_notWritable, _line);
        var value = _value.Value(ctx, _name);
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
        var result = new WaveformElement[w.Count];
        result[0] = new(first, w.ElementDelayFs(ctx, 0, _line));
        for (int i = 1; i < result.Length; i++)
            result[i] = new(_later[i - 1].Value(ctx, _name), w.ElementDelayFs(ctx, i, _line));
        return result;
    }
}

/// <summary>
/// A signal assignment's waveform as the engine schedules it (v3.3.1 F): its delay mechanism, its elements' delays and the
/// pulse-rejection limit, evaluated by the front-end when the assignment runs.
/// </summary>
internal interface IIrWaveform
{
    /// <summary>Inertial or transport.</summary>
    DelayMechanism Mechanism { get; }
    /// <summary>True for one element without a delay, inertial and without a reject limit (the value is the whole waveform).</summary>
    bool IsPlain { get; }
    /// <summary>The number of elements.</summary>
    int Count { get; }
    /// <summary>The delay of element <paramref name="index"/> in fs, evaluated now.</summary>
    long ElementDelayFs(Values.EvalContext ctx, int index, int line);
    /// <summary>The pulse-rejection limit in fs, evaluated now; -1 when none is written.</summary>
    long RejectFs(Values.EvalContext ctx, int line);
}
