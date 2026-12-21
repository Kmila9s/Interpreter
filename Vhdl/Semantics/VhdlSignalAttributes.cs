using Parser.Models;
using Interpreter.Engine;
using Interpreter.Ir;
using Interpreter.Ir.Values;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Semantics;

/// <summary>
/// The signal attributes of a VHDL object (v3.3.1 G, over <see cref="SignalAttributeHandler"/>): the object is the
/// signal it stands for in the run now (its own, or a formal's actual), then the run's attribute state answers.
/// </summary>
internal static class VhdlSignalAttributes
{
    extension(SignalAttributeHandler h)
    {
        /// <summary>The signal <paramref name="signal"/> refers to in <paramref name="ctx"/> (its own, or a formal's actual), or null when it is not one of the run's.</summary>
        private IrSignal? SignalOf(EvalContext ctx, Variable signal) => h.Store?.SignalOf(ctx.ObjectOf(signal));

        /// <summary>True iff <paramref name="signal"/> transitioned in the delta just committed.</summary>
        public bool HadEventThisDelta(EvalContext ctx, Variable signal) => h.EventThisDelta(h.SignalOf(ctx, signal));

        /// <summary>signal'event — true iff signal changed value in the current instant.</summary>
        public bool GetEvent(EvalContext ctx, Variable signal) => h.Event(h.SignalOf(ctx, signal));

        /// <summary>
        /// signal'last_value — the value the signal held immediately before its most recent
        /// transition. Falls back to the current value if it has never transitioned.
        /// </summary>
        public object GetLastValue(EvalContext ctx, Variable signal) => Operator.BoxObject(h.LastValue(ctx, signal), null);

        /// <summary><see cref="GetLastValue"/>, packed (v3.2.6 R2).</summary>
        public IrValue LastValue(EvalContext ctx, Variable signal) =>
            h.TryLastValue(h.SignalOf(ctx, signal), out var v) ? v : ctx.ReadPacked(signal);

        /// <summary>signal'stable — no-arg form: true iff no `'event` right now.</summary>
        public bool GetStable(EvalContext ctx, Variable signal) => !h.GetEvent(ctx, signal);

        /// <summary>signal'stable(T): no change for at least <paramref name="elapsedFs"/> fs.</summary>
        public bool GetStable(EvalContext ctx, Variable signal, long elapsedFs) => h.Stable(h.SignalOf(ctx, signal), elapsedFs);

        /// <summary>signal'active — treated as an alias for 'event today (no driver-transaction model yet).</summary>
        public bool GetActive(EvalContext ctx, Variable signal) => h.GetEvent(ctx, signal);

        /// <summary>
        /// <c>rising_edge</c>: an event with <c>To_X01(last_value) = '0'</c> and <c>To_X01(value) = '1'</c>
        /// (IEEE 1164), so <c>U→1</c> and <c>X→1</c> are not rising edges and <c>0→H</c> is.
        /// </summary>
        public bool IsRisingEdge(EvalContext ctx, Variable signal) =>
            h.GetEvent(ctx, signal) && h.IsEdge(h.LastValue(ctx, signal), ctx.ReadPacked(signal), rising: true, signal.Name);

        /// <summary><c>falling_edge</c>: an event with <c>To_X01(last_value) = '1'</c> and <c>To_X01(value) = '0'</c>.</summary>
        public bool IsFallingEdge(EvalContext ctx, Variable signal) =>
            h.GetEvent(ctx, signal) && h.IsEdge(h.LastValue(ctx, signal), ctx.ReadPacked(signal), rising: false, signal.Name);
    }
}
