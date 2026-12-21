using Interpreter.Ir;
using Interpreter.Ir.Values;
using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Ir.Statements;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;
using Interpreter.Engine;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// The drivers a process has from elaboration (v3.2.7 G150, LRM 14.7.2): one for each signal — or static part of
/// one — that it assigns, directly or through the <c>out</c>/<c>inout</c> signal formals of the procedures it calls.
/// A driver that has not assigned yet takes part in the resolution with the signal's initial value (GHDL: a
/// <c>std_logic_vector</c> driven <c>"00"</c> by one process and not yet by another is <c>"UU"</c>), and two drivers
/// of one element of an unresolved signal are an error before the run starts («several sources»), as in GHDL.
/// </summary>
internal static class ProcessDrivers
{
    /// <summary>Declares <paramref name="owner"/>'s drivers on <paramref name="scheduler"/>: the signals <paramref name="body"/> assigns.</summary>
    /// <exception cref="SimulationRuntimeException">An unresolved signal gets a second driver (several sources).</exception>
    public static void Declare(object owner, IReadOnlyList<IrStatement> body, EvalContext ctx, SignalScheduler scheduler) =>
        new Walker(owner, ctx, scheduler).Walk(body, new Dictionary<Variable, AssignmentTarget>(ReferenceEqualityComparer.Instance));

    private sealed class Walker(object owner, EvalContext ctx, SignalScheduler scheduler)
    {
        // The procedures whose bodies are being walked: a recursion is walked once.
        private readonly HashSet<FunctionDefinition> _walking = new(ReferenceEqualityComparer.Instance);

        // formals: each out/inout signal formal of the procedures being walked, and the actual (signal or part) it drives.
        public void Walk(IReadOnlyList<IrStatement> body, Dictionary<Variable, AssignmentTarget> formals)
        {
            foreach (var statement in IrWalk.Descendants(body))
            {
                if (statement is IrAssign { IsVariable: false, Destination: { } destination } assign)
                    foreach (var element in AssignmentTarget.ElementsOf(destination)) Drive(element, formals, assign.SourceLine);
                else if (statement is IrCall call && Interpreter.Vhdl.Readers.ProcedureCallStatement.Of(call) is { Definition: { HasBody: true } definition })
                    Call(call, definition, formals);
            }
        }

        private void Call(IrCall statement, FunctionDefinition definition, Dictionary<Variable, AssignmentTarget> formals)
        {
            var call = Interpreter.Vhdl.Readers.ProcedureCallStatement.Of(statement)!;
            var body = SubprogramBody.For(definition, call.Scope);
            var inner = new Dictionary<Variable, AssignmentTarget>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < definition.Parameters.Count && i < body.Formals.Count; i++)
            {
                var formal = definition.Parameters[i];
                if (!formal.IsSignal || formal.Mode == ParameterMode.In) continue;
                // The actual: a whole signal, or a part of one (`p(q(3))`); a formal of the caller stands for its own actual.
                AssignmentTarget? actual = call.PartTarget(i)
                    ?? (call.ActualObject(i) is { } signal ? AssignmentTarget.Whole(signal) : null);
                if (actual is null) continue;
                if (formals.TryGetValue(actual.Base, out var outer)) actual = outer;
                Drive(actual, formals, call.SourceLine);
                inner[body.Formals[i]] = actual;
            }
            if (!_walking.Add(definition)) return;
            Walk(body.Statements, inner);
            _walking.Remove(definition);
        }

        // The driver of the signal target writes: its static part, or the whole signal when an index is known only when it runs.
        private void Drive(AssignmentTarget target, Dictionary<Variable, AssignmentTarget> formals, int line)
        {
            if (target.Base.SlotOwner is SubprogramBody)
            {
                // A signal formal: its actual's driver (a part of the formal drives the actual's part or the whole actual).
                if (formals.TryGetValue(target.Base, out var actual)) Drive(actual, formals, line);
                return;
            }
            var signal = ctx.RunSignalOf(target.Base);
            (int Start, int Width)? span = target.IsPartial && target.Path.IsStatic && target.Path.Resolve(ctx) is { } at ? (at.Start, at.Width) : null;
            scheduler.DeclareDriver(signal, owner, span, wholeDriver: target.IsPartial && span is null, line);
        }
    }
}
