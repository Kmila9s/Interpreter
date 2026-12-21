using System.Text.RegularExpressions;
using Interpreter.Ir.Values;
using Parser.Models;
using Interpreter.Engine;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Semantics;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The left-hand side of a signal (<c>&lt;=</c>) or variable (<c>:=</c>)
/// assignment: a whole object (<c>y</c>), one bit/element (<c>y(3)</c>,
/// <c>mem(to_integer(addr))</c>), a range (<c>v(3 downto 2)</c>,
/// <c>v(0 to 1)</c>) or a record field (<c>p.lo</c>, <c>m(i).hi</c>,
/// <c>r.d(2)</c>). The single target resolver for every assignment form
/// (plain, conditional, selected, procedure out-parameters), and the single
/// place that turns an assignment into a write.
/// </summary>
public sealed partial class AssignmentTarget : Ir.IrTarget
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

    /// <inheritdoc/>
    public IReadOnlyList<AssignmentTarget> Elements => [this];

    /// <summary>The object targets <paramref name="target"/> writes, leftmost first: itself, or each element of an aggregate.</summary>
    public static IReadOnlyList<AssignmentTarget> ElementsOf(Ir.IrTarget target) => target switch
    {
        AssignmentTarget single => single.Elements,
        AggregateTarget aggregate => aggregate.Elements,
        _ => throw new InvalidOperationException($"internal: the target {target.GetType().Name} is not a VHDL target"),
    };

    /// <summary>
    /// Resolves <paramref name="lhs"/> against <paramref name="scope"/>: an aggregate of declared targets, or a
    /// declared object with its selectors; null when it is neither.
    /// </summary>
    /// <exception cref="ValidationException">An element of an aggregate is undeclared, or a named choice is not a static index.</exception>
    public static Ir.IrTarget? ResolveAny(string lhs, Interpreter.Vhdl.Analysis.AnalysisScope scope, int sourceLine) =>
        (Ir.IrTarget?)AggregateTarget.TryParse(lhs, scope, sourceLine) ?? Resolve(lhs, scope);

    /// <inheritdoc/>
    internal override Interpreter.Ir.Statements.IrAssignTarget Describe(Ir.IrScope scope) =>
        new Interpreter.Ir.Statements.IrObjectTarget(scope.Resolve(Base), Base.Name, Interpreter.Vhdl.Lowering.VhdlExpressionTree.PathOf(Path, scope));

    /// <summary>True when only part of <see cref="Base"/> is written.</summary>
    public bool IsPartial => Path.Steps.Count > 0;

    /// <summary>The written part as constant indices of <see cref="Base"/> (see <see cref="ValuePath.StaticIndices"/>).</summary>
    public (int Left, int Right)? StaticIndices(Ir.Values.EvalContext ctx) => Path.StaticIndices(ctx);

    /// <summary>The whole of <paramref name="obj"/> as a target (the actual of a signal formal, v3.2.7 G150).</summary>
    public static AssignmentTarget Whole(Variable obj) => new(ValuePath.Whole(obj));

    /// <summary>
    /// Resolves <paramref name="lhs"/> against <paramref name="scope"/>; null
    /// when it is not a declared object followed by index/slice/field selectors
    /// (e.g. the left operand of a <c>&lt;=</c> comparison).
    /// </summary>
    public static AssignmentTarget? Resolve(string lhs, AnalysisScope scope) =>
        ValuePath.Parse(lhs, scope) is { } path ? new AssignmentTarget(path) : null;

    /// <summary>
    /// Writes <paramref name="assigned"/> now. A partial write whose selectors do not resolve is dropped.
    /// </summary>
    public override void Assign(EvalContext ctx, Ir.IrValue assigned, int sourceLine)
    {
        object value = Operator.BoxObject(assigned, null);
        (int Start, int Width)? span;
        try
        {
            if (!TryEncode(ctx, ref value, out span)) return;
        }
        catch (SimulationRuntimeException e) { throw e.At(sourceLine); }
        Write(ctx, value, span);
    }

    /// <summary>
    /// Schedules the waveform <paramref name="elements"/> on the current
    /// process's driver of <see cref="Base"/> (the part named by the selectors,
    /// resolved now; a dynamic index makes the driver cover the whole object).
    /// </summary>
    public override void Schedule(EvalContext ctx, SignalScheduler scheduler, IReadOnlyList<WaveformElement> elements, int sourceLine,
        DelayMechanism mechanism, long rejectFs)
    {
        // A signal formal associated with a part of a signal (C3): an assignment to it drives that part.
        if (Activation.PartActualOf(ctx.Activation, Base) is { } part)
        {
            if (IsPartial)
                throw new SimulationRuntimeException(
                    $"an assignment to a part of signal formal \"{Base.Name}\", whose actual is a part of a signal, is not supported yet; assign the whole formal", sourceLine);
            part.Schedule(ctx, scheduler, elements, sourceLine, mechanism, rejectFs);
            return;
        }
        var signal = ctx.RunSignalOf(Base);
        (int Start, int Width)? span = null;
        var encoded = new AssignedElement[elements.Count];
        try
        {
            for (int i = 0; i < elements.Count; i++)
            {
                object value = Operator.BoxObject(elements[i].Value, null);
                if (!TryEncode(ctx, ref value, out span)) return;
                encoded[i] = new AssignedElement(value, elements[i].AfterFs);
            }
        }
        catch (SimulationRuntimeException e) { throw e.At(sourceLine); }
        // The driver covers the longest static prefix (LRM 14.7.2): the part itself when every index is static.
        var covers = IsPartial && !Path.IsStatic ? Path.StaticPrefixSpan(ctx) : span;
        scheduler.ScheduleWaveform(signal, encoded, sourceLine, span, covers, mechanism, rejectFs);
    }


    /// <summary>Drives <paramref name="driven"/> from outside the design (the stimulus of an <c>inout</c> port, see <see cref="SignalScheduler.DriveExternal"/>).</summary>
    internal override void DriveExternal(EvalContext ctx, SignalScheduler scheduler, Ir.IrValue driven)
    {
        object value = Operator.BoxObject(driven, null);
        if (TryEncode(ctx, ref value, out var span)) scheduler.DriveExternal(ctx.RunSignalOf(Base), value, span);
    }

    /// <summary>
    /// For a partial target, resolves the span written and encodes the value
    /// for it (field encoding or logic bits); false when the selectors do not
    /// resolve now (dynamic index out of range) and the write is dropped.
    /// </summary>
    private bool TryEncode(EvalContext ctx, ref object value, out (int Start, int Width)? span)
    {
        span = null;
        if (!IsPartial)
        {
            var shape = ctx.ShapeOf(Base);
            value = CheckBounds(ctx, shape, value);
            return true;
        }
        if (Path.Resolve(ctx) is not { } at) return false;
        span = (at.Start, at.Width);
        value = at.Field is { } field ? FieldCodec.Encode(field, value) : FieldCodec.LogicBits(value);
        return true;
    }

    /// <summary>
    /// GHDL's <c>bound check failure</c> for a whole-object write: an integer outside
    /// its subtype's range (<c>natural</c>, <c>range 0 to 9</c>; the base type
    /// <c>integer</c> itself wraps, unchecked), or a logic vector of another length — which a
    /// permissive run (rule 26) aligns to the right instead, like <c>resize</c>, with a notice.
    /// Returns the value to write. <paramref name="b"/> is the object's shape in this run.
    /// </summary>
    private object CheckBounds(EvalContext ctx, Variable b, object value)
    {
        if (b.ScalarRange is { } range && value switch { int i => i, long l => l, _ => (long?)null } is long n
            && (n < range.Low || n > range.High))
            throw new SimulationRuntimeException(
                $"bound check failure: \"{b.Name}\" takes {range.Low} to {range.High}, assigned {n}");
        if (b.Type == Constants.DATATYPES.STD_LOGIC_VECTOR && b.Size > 0 && b.Layout is null && b.ElementSize == 0
            && value is string bits && bits.Length != b.Size && bits.Length > 0 && StdLogic.IsVector(bits))
        {
            string ghdl = $"bound check failure: \"{b.Name}\" is {b.Size} bits wide, assigned a {bits.Length}-bit value \"{bits}\"";
            if (ctx.Strict) throw new SimulationRuntimeException(ghdl);
            string fitted = VectorIndexing.Fit(bits, b.Size);
            if (ctx.FirstNotice(this))
                ctx.Simulation.Reports.Emit($"{ghdl} (GHDL stops here); Kmila aligns it to the right and writes \"{fitted}\" (further mismatches of \"{b.Name}\" are aligned the same way)", "warning");
            return fitted;
        }
        // Rule 26: a vector into a std_logic/bit object keeps its rightmost (least significant) bit.
        if (!ctx.Strict && b.Type is Constants.DATATYPES.STD_LOGIC or Constants.DATATYPES.BIT
            && b.Size <= 1 && b.Layout is null && b.ElementSize == 0 && b.ArrayLength == 0
            && value is string several && several.Length > 1 && StdLogic.IsVector(several))
            return several[^1..];
        return value;
    }

    private void Write(EvalContext ctx, object value, (int Start, int Width)? span) =>
        ctx.Write(Base, span is { } part
            ? VectorIndexing.Write(ctx.ShapeOf(Base), ctx.Read(Base)?.ToString() ?? string.Empty, part, (string)value)
            : value);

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
