using System.Text.RegularExpressions;
using Interpreter.Services;
using Parser.Models;

namespace Interpreter.Models;

/// <summary>
/// The left-hand side of a signal (<c>&lt;=</c>) or variable (<c>:=</c>)
/// assignment: a whole object (<c>y</c>), one bit/element (<c>y(3)</c>,
/// <c>mem(to_integer(addr))</c>), a range (<c>v(3 downto 2)</c>,
/// <c>v(0 to 1)</c>) or a record field (<c>p.lo</c>, <c>m(i).hi</c>,
/// <c>r.d(2)</c>). The single target resolver for every assignment form
/// (plain, conditional, selected, procedure out-parameters), and the single
/// place that turns an assignment into a write.
/// </summary>
public sealed partial class AssignmentTarget
{
    /// <summary>The name and selectors written.</summary>
    public ValuePath Path { get; }

    /// <summary>The signal or variable written.</summary>
    public Variable Base => Path.Base;

    /// <summary>Single index, or the left bound of a range, of a plain <c>v(…)</c> target; null otherwise.</summary>
    public IndexValue? Left => Path.Steps is [ValuePath.IndexStep only] ? only.Left : null;

    /// <summary>Right bound of a plain <c>v(l to|downto r)</c> target; null otherwise.</summary>
    public IndexValue? Right => Path.Steps is [ValuePath.IndexStep only] ? only.Right : null;

    private AssignmentTarget(ValuePath path) => Path = path;

    /// <summary>True when only part of <see cref="Base"/> is written.</summary>
    public bool IsPartial => Path.Steps.Count > 0;

    /// <summary>The written part as constant indices of <see cref="Base"/> (see <see cref="ValuePath.StaticIndices"/>).</summary>
    public (int Left, int Right)? StaticIndices => Path.StaticIndices;

    /// <summary>
    /// Resolves <paramref name="lhs"/> against <paramref name="scope"/>; null
    /// when it is not a declared object followed by index/slice/field selectors
    /// (e.g. the left operand of a <c>&lt;=</c> comparison).
    /// </summary>
    public static AssignmentTarget? Resolve(string lhs, HashSet<Variable> scope) =>
        ValuePath.Parse(lhs, scope) is { } path ? new AssignmentTarget(path) : null;

    /// <summary>
    /// Writes <paramref name="value"/>: immediately for variables
    /// (<paramref name="immediate"/>), otherwise as a zero-delay scheduled
    /// update. A partial write whose selectors do not resolve is dropped.
    /// </summary>
    public void Assign(SignalScheduler? scheduler, object value, int sourceLine, bool immediate)
    {
        if (immediate || scheduler is null)
        {
            (int Start, int Width)? span;
            try
            {
                if (!TryEncode(ref value, out span)) return;
            }
            catch (SimulationRuntimeException e) { throw e.At(sourceLine); }
            Write(value, span);
        }
        else Schedule(scheduler, [new WaveformElement(value, 0)], sourceLine, DelayMechanism.Inertial, -1);
    }

    /// <summary>
    /// Schedules the waveform <paramref name="elements"/> on the current
    /// process's driver of <see cref="Base"/> (the part named by the selectors,
    /// resolved now; a dynamic index makes the driver cover the whole object).
    /// </summary>
    public void Schedule(SignalScheduler scheduler, IReadOnlyList<WaveformElement> elements, int sourceLine,
        DelayMechanism mechanism, long rejectFs)
    {
        // A signal formal associated with a part of a signal (C3): an assignment to it drives that part.
        if (PartActuals.TryGetValue(Base.Cell, out var part))
        {
            if (IsPartial)
                throw new SimulationRuntimeException(
                    $"an assignment to a part of signal formal \"{Base.Name}\", whose actual is a part of a signal, is not supported yet; assign the whole formal", sourceLine);
            part.Schedule(scheduler, elements, sourceLine, mechanism, rejectFs);
            return;
        }
        (int Start, int Width)? span = null;
        var encoded = new WaveformElement[elements.Count];
        try
        {
            for (int i = 0; i < elements.Count; i++)
            {
                object value = elements[i].Value;
                if (!TryEncode(ref value, out span)) return;
                encoded[i] = elements[i] with { Value = value };
            }
        }
        catch (SimulationRuntimeException e) { throw e.At(sourceLine); }
        scheduler.ScheduleWaveform(Base.Cell, encoded, sourceLine, span, wholeDriver: IsPartial && !Path.IsStatic, mechanism, rejectFs);
    }

    // The cells of signal formals whose actual is a part of a signal, and that part (C3).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Variable, AssignmentTarget> PartActuals = new();

    /// <summary>Makes <paramref name="formalCell"/> (a signal formal's cell for one call) drive <paramref name="actual"/> (C3).</summary>
    internal static void DrivesPart(Variable formalCell, AssignmentTarget actual) => PartActuals.AddOrUpdate(formalCell, actual);

    /// <summary>Drives <paramref name="value"/> from outside the design (the stimulus of an <c>inout</c> port, see <see cref="SignalScheduler.DriveExternal"/>).</summary>
    public void DriveExternal(SignalScheduler scheduler, object value)
    {
        if (TryEncode(ref value, out var span)) scheduler.DriveExternal(Base.Cell, value, span);
    }

    /// <summary>Writes <paramref name="value"/> now (variables, external stimulus).</summary>
    public void WriteNow(object value)
    {
        if (TryEncode(ref value, out var span)) Write(value, span);
    }

    /// <summary>
    /// For a partial target, resolves the span written and encodes the value
    /// for it (field encoding or logic bits); false when the selectors do not
    /// resolve now (dynamic index out of range) and the write is dropped.
    /// </summary>
    private bool TryEncode(ref object value, out (int Start, int Width)? span)
    {
        span = null;
        if (!IsPartial)
        {
            // G87: a whole vector write stores the bits, never the `(others=>X)` marker.
            if (Base.Layout is null && Base.ElementSize == 0) value = HdlLiteral.ExpandOthers(value, Base.Size);
            value = CheckBounds(value);
            return true;
        }
        if (Path.Resolve() is not { } at) return false;
        span = (at.Start, at.Width);
        value = at.Field is { } field ? FieldCodec.Encode(field, value) : FieldCodec.LogicBits(value, at.Width);
        return true;
    }

    /// <summary>
    /// GHDL's <c>bound check failure</c> for a whole-object write: an integer outside
    /// its subtype's range (<c>natural</c>, <c>range 0 to 9</c>; the base type
    /// <c>integer</c> itself wraps, unchecked), or a logic vector of another length — which a
    /// permissive run (rule 26) aligns to the right instead, like <c>resize</c>, with a notice.
    /// Returns the value to write.
    /// </summary>
    private object CheckBounds(object value)
    {
        var b = Base;
        if (b.ScalarRange is { } range && value switch { int i => i, long l => l, _ => (long?)null } is long n
            && (n < range.Low || n > range.High))
            throw new SimulationRuntimeException(
                $"bound check failure: \"{b.Name}\" takes {range.Low} to {range.High}, assigned {n}");
        if (b.Type == Constants.DATATYPES.STD_LOGIC_VECTOR && b.Size > 0 && b.Layout is null && b.ElementSize == 0
            && value is string bits && bits.Length != b.Size && bits.Length > 0 && StdLogic.IsVector(bits))
        {
            string ghdl = $"bound check failure: \"{b.Name}\" is {b.Size} bits wide, assigned a {bits.Length}-bit value \"{bits}\"";
            if (Ir.Values.EvalContext.StrictRun) throw new SimulationRuntimeException(ghdl);
            string fitted = VectorIndexing.Fit(bits, b.Size);
            WidthNotice(ghdl, fitted);
            return fitted;
        }
        // Rule 26: a vector into a std_logic/bit object keeps its rightmost (least significant) bit.
        if (!Ir.Values.EvalContext.StrictRun && b.Type is Constants.DATATYPES.STD_LOGIC or Constants.DATATYPES.BIT
            && b.Size <= 1 && b.Layout is null && b.ElementSize == 0 && b.ArrayLength == 0
            && value is string several && several.Length > 1 && StdLogic.IsVector(several))
            return several[^1..];
        return value;
    }

    // One notice per target and run: what GHDL stops with, and the aligned value Kmila wrote.
    private bool _widthNoticed;
    private void WidthNotice(string ghdl, string fitted)
    {
        if (_widthNoticed) return;
        _widthNoticed = true;
        Services.ReportBus.Instance.Emit($"{ghdl} (GHDL stops here); Kmila aligns it to the right and writes \"{fitted}\" (further mismatches of \"{Base.Name}\" are aligned the same way)", "warning");
    }

    private void Write(object value, (int Start, int Width)? span) =>
        Base.Value = span is { } part
            ? VectorIndexing.Write(Base, Base.Value?.ToString() ?? string.Empty, part, (string)value)
            : value;

    /// <summary>
    /// Splits an index text at a top-level <c>to</c>/<c>downto</c>:
    /// <c>("3", "2", true)</c> for <c>3 downto 2</c>, <c>("i", null, false)</c> for a single index.
    /// </summary>
    internal static (string Left, string? Right, bool IsDownto) SplitRange(string index)
    {
        var m = RangeKeyword().Match(index);
        while (m.Success)
        {
            string before = index[..m.Index];
            if (before.Count(c => c == '(') == before.Count(c => c == ')'))
                return (before, index[(m.Index + m.Length)..], m.Groups[1].Value.Equals("downto", StringComparison.OrdinalIgnoreCase));
            m = m.NextMatch();
        }
        return (index, null, false);
    }

    [GeneratedRegex(@"\s(downto|to)\s", RegexOptions.IgnoreCase)]
    private static partial Regex RangeKeyword();
}
