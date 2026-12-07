using Interpreter.Services;
using Parser.Models;
using static Parser.Models.Constants;

namespace Interpreter.Models;

/// <summary>
/// Tier 4.1 (2026-07-28): Signal-attribute call that defers evaluation until
/// <c>Operation.Execute</c> time, mirroring <see cref="DeferredFunction"/>.
///
/// Before this class existed, <c>Operation.TryParseSignalAttribute</c> read the
/// attribute value ONCE during <c>Syntetize()</c> and baked a plain
/// <c>Variable</c> literal into <c>Items[]</c>. Subsequent Execute() calls
/// reused the frozen value — so raw `clk'event and clk='1'` inside a
/// `wait until` never refreshed, whereas `rising_edge(clk)` worked because
/// it was already wrapped in a <see cref="DeferredFunction"/>. This class
/// closes that gap for the dynamic attributes.
///
/// Scope: `'event`, `'last_value`, `'stable` and `'quiet` (both no-arg and `(T)` forms) and `'delayed(T)`,
/// which reads its implicit signal (<see cref="Implicit"/>, v3.2.7 G145).
/// Static integer-class attributes (`'length`, `'high`, `'low`, `'left`,
/// `'right`) stay inline-evaluated since their value is fixed at declaration.
/// </summary>
public class DeferredAttribute
{
    /// <summary>The signal the attribute is bound to.</summary>
    public Variable Signal { get; }
    /// <summary>Lower-case attribute name — "event" | "last_value" | "stable" | "quiet" | "delayed" | "active" | a range attribute.</summary>
    public string AttributeName { get; }
    /// <summary>Result data type. BOOLEAN for event/stable; signal.Type for last_value.</summary>
    public DATATYPES ResultType { get; }
    /// <summary>
    /// Time argument for `'stable(T)`/`'quiet(T)`, in femtoseconds, compared with the time since
    /// the signal's last change by <see cref="SignalAttributeHandler.GetStable(Variable, long)"/>;
    /// the delay of `'delayed(T)`. Null for no-arg forms.
    /// </summary>
    public long? TimeArgFs { get; }

    /// <summary>The implicit signal `'delayed(T)` reads (LRM 16.2.3); null for every other attribute.</summary>
    public ImplicitSignal? Implicit { get; }

    /// <summary>
    /// The element or slice of <see cref="Signal"/> the attribute is of (<c>clk_in(i)'event</c>), or null
    /// for the whole signal: its event is an event of the signal that changed that part (LRM 16.2).
    /// </summary>
    public DeferredIndex? Part { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DeferredAttribute"/> class.
    /// </summary>
    /// <param name="signal">The signal the attribute is evaluated against.</param>
    /// <param name="attributeName">The attribute name (e.g. event, last_value, stable).</param>
    /// <param name="resultType">The data type of the attribute result.</param>
    /// <param name="timeArgFs">Optional time argument for 'stable(T), in fs; null for no-arg forms.</param>
    /// <param name="part">The element or slice the attribute is of; null for the whole signal.</param>
    /// <param name="line">The 1-based line of the expression (where the implicit signal of `'delayed` reports).</param>
    public DeferredAttribute(Variable signal, string attributeName, DATATYPES resultType, long? timeArgFs = null, DeferredIndex? part = null, int line = 0)
    {
        Signal = signal;
        Part = part;
        AttributeName = attributeName.ToLower();
        ResultType = resultType;
        TimeArgFs = timeArgFs;
        if (AttributeName == "delayed") Implicit = new ImplicitSignal(signal, timeArgFs ?? 0, line);
    }

    /// <summary>
    /// Evaluates the attribute against the live <see cref="SignalAttributeHandler"/>
    /// state at Execute time.
    /// </summary>
    public Variable Evaluate(Ir.Values.EvalContext ctx)
    {
        // `S'delayed(T)` is its implicit signal's value, with S's shape (its store cell, read now).
        if (Implicit is not null) return Implicit.CloneShaped(ctx.Read(Implicit));
        var h = ctx.Simulation.Signals;
        // The range of a local or formal each call gives (Variable.CallRange): its cell's, read now.
        var shape = ctx.ShapeOf(Signal);
        object value = Part is { } part ? OfPart(ctx, h, part) : AttributeName switch
        {
            "event"      => h.GetEvent(ctx, Signal),
            "last_value" => h.GetLastValue(ctx, Signal),
            "stable"     => TimeArgFs is long fs ? h.GetStable(ctx, Signal, fs) : h.GetStable(ctx, Signal),
            // No transaction model yet (as `'active`, which reads `'event`): quiet as long as stable (LRM 16.2.3 asks
            // for no transaction; a transaction that keeps the value is not seen).
            "quiet"      => TimeArgFs is long qfs ? h.GetStable(ctx, Signal, qfs) : h.GetStable(ctx, Signal),
            "active"     => h.GetActive(ctx, Signal),
            "length"     => shape.HasDeclaredRange ? Math.Abs(shape.LeftBound!.Value - shape.RightBound!.Value) + 1 : shape.ElementSize > 1 ? shape.ArrayLength : shape.Size,
            "left"       => shape.LeftBound ?? Math.Max(0, shape.Size - 1),
            "right"      => shape.RightBound ?? 0,
            "high"       => Math.Max(shape.LeftBound ?? Math.Max(0, shape.Size - 1), shape.RightBound ?? 0),
            "low"        => Math.Min(shape.LeftBound ?? Math.Max(0, shape.Size - 1), shape.RightBound ?? 0),
            "ascending"  => shape.HasDeclaredRange && !shape.IsDownto,
            _            => false
        };

        // Mirror DeferredFunction's bench-fix (bug #12): keep bool as bool
        // for BOOLEAN results so downstream comparators / IfStructure's
        // `Result.Value is bool` type check picks it up, but stringify for
        // vector results so Variable.Value's std_logic_vector normalizer
        // gets a familiar shape. Null fallback (unwritten history) uses a
        // width-aware "U" string so downstream std_logic_vector assignments
        // don't receive the "false" literal we used to hand out — that would
        // survive Variable.Value's trim and write garbage into a vector.
        object resultValue = ResultType switch
        {
            DATATYPES.BOOLEAN          => value ?? false,
            DATATYPES.STD_LOGIC_VECTOR => value?.ToString() ?? new string('U', Math.Max(1, shape.Size)),
            _                          => value?.ToString() ?? "U"
        };

        var resultVar = new Variable(
            $"DeferredAttr-{Signal.Name}'{AttributeName}",
            resultValue,
            ResultType);
        resultVar.PortType = PortType.OUT;

        // For last_value on a vector, propagate the width so downstream ops
        // don't collapse it to a scalar (parallel to the DeferredFunction
        // width fix at Interpreter/Models/DeferredFunction.cs bench bug #12).
        // Use the source signal's declared Size — the raw "U" placeholder
        // is 1 char and would otherwise mis-declare the width to callers.
        if (ResultType == DATATYPES.STD_LOGIC_VECTOR)
            resultVar.Size = Part is null ? shape.Size : resultValue.ToString()!.Length;

        return resultVar;
    }

    /// <summary>
    /// The attribute of <paramref name="part"/>: an event is an event of the signal whose value of the
    /// part differs from the one before (<c>'last_value</c> of the signal); <c>'stable(T)</c> reads the
    /// whole signal's last change (Kmila keeps one per signal).
    /// </summary>
    private object OfPart(Ir.Values.EvalContext ctx, SignalAttributeHandler h, DeferredIndex part)
    {
        string last = part.Of(ctx, h.LastValue(ctx, Signal).ToString());
        bool partEvent = h.GetEvent(ctx, Signal) && part.Of(ctx, ctx.Read(Signal)?.ToString() ?? "") != last;
        return AttributeName switch
        {
            "event" or "active" => partEvent,
            "last_value" => last,
            "stable" => TimeArgFs is long fs ? h.GetStable(ctx, Signal, fs) : !partEvent,
            _ => false,
        };
    }
}
