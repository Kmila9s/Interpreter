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
        // The part's own subtype (an element of `array … of integer range 0 to 9`, a field `d : natural range 0 to 7`, v3.3.3 N6).
        if (at.Shape is { } part && OutOfRange(part, value) is { } outside) throw outside.For(PartText(ctx));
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
        if (OutOfRange(b, value) is { } outside) throw outside.For(b.Name);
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

    /// <summary>
    /// GHDL's <c>bound check failure</c>: <paramref name="value"/> outside the range of <paramref name="shape"/>'s scalar subtype;
    /// null when it fits (or the subtype has no range). The target's text is built only for the error.
    /// </summary>
    private static BoundFailure? OutOfRange(Variable shape, object value)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (shape.RealRange is { } real)
            return ValueImage.TryDouble(value, out double d) && (d < real.Low || d > real.High)
                ? new BoundFailure($"{RealText(real.Low)} to {RealText(real.High)}", RealText(d))
                : null;
        if (shape.ScalarRange is not { } range) return null;
        // An enumeration's value is its literal (or its position); the message names literals, as the design writes them.
        var literals = shape.EnumLiterals;
        long? position = value switch
        {
            int i => i,
            long l => l,
            string literal when literals is not null && FindLiteral(literals, literal) is int at and >= 0 => at,
            _ => null,
        };
        if (position is not long n || (n >= range.Low && n <= range.High)) return null;
        bool time = PhysicalTime.IsTime(shape);   // written with its unit, as GHDL's time'image writes one (fs)
        string Image(long p) => literals is not null && p >= 0 && p < literals.Count ? literals[(int)p] : time ? PhysicalTime.Image(p) : p.ToString(invariant);
        return new BoundFailure($"{Image(range.Low)} to {Image(range.High)}", Image(n));
    }

    // A real as the design writes one: always with its point (1.0, not 1).
    private static string RealText(double value) => value.ToString("0.0###############", System.Globalization.CultureInfo.InvariantCulture);

    // A literal's position by VHDL's rule (an identifier ignores case, a character literal does not; FieldCodec's), or -1.
    private static int FindLiteral(IReadOnlyList<string> literals, string literal)
    {
        for (int i = 0; i < literals.Count; i++)
            if (Ir.IrNames.CaseInsensitive.SameLiteral(literals[i], literal)) return i;
        return -1;
    }

    private sealed record BoundFailure(string Range, string Value)
    {
        public SimulationRuntimeException For(string target) =>
            new($"bound check failure: \"{target}\" takes {Range}, assigned {Value}");
    }

    /// <summary>The part written, as the design names it with the indices of this write: <c>s(1)</c>, <c>v.d</c>, <c>m(i = 2).hi</c>.</summary>
    private string PartText(EvalContext ctx)
    {
        var text = new System.Text.StringBuilder(Base.Name);
        foreach (var step in Path.Steps)
            text.Append(step switch
            {
                ValuePath.FieldStep field => "." + field.Name,
                ValuePath.IndexStep index => $"({IndexText(ctx, index.Left)})",
                _ => "",
            });
        return text.ToString();
    }

    private static string IndexText(EvalContext ctx, IndexValue index) =>
        index.StaticValue is int fixedIndex ? fixedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : $"{index.Source?.Name ?? index.Expression} = {index.Evaluate(ctx)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}";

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
