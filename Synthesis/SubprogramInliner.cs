using Interpreter.Ir;
using Interpreter.Ir.Expressions;
using Interpreter.Ir.Statements;

namespace Interpreter.Synthesis;

/// <summary>
/// Inlines subprogram calls into the netlist (v3.2.4 G), from their IR bodies (no reparse, S9):
/// formals read their actuals, locals and loops are the body's own, a function's result is the
/// first <c>return</c> taken (<c>@done ? @ret : value</c>, folded where the path is fixed), a
/// procedure's <c>out</c>/<c>inout</c> writes reach the caller's objects. Recursion, and bodies
/// with constructs synthesis does not draw, are reported and drawn opaque.
/// </summary>
internal static class SubprogramInliner
{
    /// <summary>The net of <paramref name="call"/>'s result, or null (diagnostic added) when it cannot be inlined.</summary>
    /// <param name="drawn">The actuals already drawn, in formal order (null: draw it when read).</param>
    public static Net? Function(IrSubprogram callee, IrFunctionCall call, ExprSynthesizer caller, SynthesisContext ctx, string? group,
        HashSet<IrSubprogram> inlining, IReadOnlyList<Net?>? drawn = null)
    {
        if (!inlining.Add(callee))
        {
            ctx.AddDiagnostic("UserFunctionBlackBox", $"recursive call of function \"{callee.Name}\" at line {caller.Line}: drawn as an opaque constant", group, DiagnosticSeverity.Info);
            return null;
        }
        var mark = ctx.Checkpoint();
        try
        {
            var frame = new FunctionFrame(ctx, group, inlining, callee);
            frame.StartLocals(callee);
            for (int i = 0; i < callee.Parameters.Count; i++)
            {
                var actual = i < call.Arguments.Count ? call.Arguments[i] : null;
                frame.Bind(callee.Parameters[i].Signal, actual
                    ?? throw new SynthesisUnsupported(caller.Line, $"call of \"{callee.Name}\"", $"formal \"{callee.Parameters[i].Signal.Name}\" takes its default value, which synthesis does not read yet"),
                    caller, drawn is not null && i < drawn.Count ? drawn[i] : null);
            }
            frame.StartCall(callee, caller.Line);
            frame.Run(callee.Body);
            return frame.Result;
        }
        catch (SynthesisUnsupported e)
        {
            ctx.Rollback(mark);
            ctx.AddDiagnostic("UserFunctionBlackBox", $"function \"{callee.Name}\" (called at line {caller.Line}) is drawn as an opaque constant: {e.Message}", group, DiagnosticSeverity.Info);
            return null;
        }
        finally { inlining.Remove(callee); }
    }

    /// <summary>Inlines the procedure call <paramref name="call"/> into <paramref name="caller"/>'s body.</summary>
    public static void Procedure(IrSubprogram callee, IrCall call, BodySynthesizer caller, SynthesisContext ctx, string? group,
        HashSet<IrSubprogram> inlining)
    {
        if (!inlining.Add(callee))
            throw new SynthesisUnsupported(call.SourceLine, $"call of procedure \"{callee.Name}\"", "a recursive procedure is not unrolled");
        try
        {
            if (call.Arguments.Count != callee.Parameters.Count)
                throw new SynthesisUnsupported(call.SourceLine, $"call of procedure \"{callee.Name}\"", "its formals and actuals do not pair up");
            var frame = new ProcedureFrame(ctx, group, inlining, callee, caller);
            frame.StartLocals(callee);
            for (int i = 0; i < callee.Parameters.Count; i++) frame.Bind(callee.Parameters[i], call.Arguments[i].Actual, call.SourceLine);
            frame.StartCall(callee, call.SourceLine);
            frame.Run(callee.Body);
            frame.Return();
        }
        finally { inlining.Remove(callee); }
    }

    private static HashSet<IrSignal> Own(IrSubprogram s) =>
        new([.. s.Parameters.Select(p => p.Signal), .. s.Locals, .. s.LoopParameters], ReferenceEqualityComparer.Instance);

    private sealed class FunctionFrame : BodySynthesizer
    {
        private readonly Dictionary<IrSignal, (IrNode Node, ExprSynthesizer Caller)> _formals = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<IrSignal, Net> _read = new(ReferenceEqualityComparer.Instance);
        private readonly DriveKey _ret, _done;

        public FunctionFrame(SynthesisContext ctx, string? group, HashSet<IrSubprogram> inlining, IrSubprogram callee) : base(ctx, group, inlining)
        {
            _ret = DriveKey.Whole(new IrSignal { Name = $"@{callee.Name}.ret", Kind = IrObjectKind.Variable, Type = callee.ReturnType, Width = Math.Max(1, callee.ReturnWidth) });
            _done = DriveKey.Whole(new IrSignal { Name = $"@{callee.Name}.done", Kind = IrObjectKind.Variable, Type = IrTypeKind.Logic, Width = 1 });
            Running[_ret] = ctx.Constant("0", Math.Max(1, callee.ReturnWidth));
            Running[_done] = ctx.Constant("0", 1);
        }

        public Net Result => Running[_ret];

        public void Bind(IrSignal formal, IrNode actual, ExprSynthesizer caller, Net? drawn = null)
        {
            _formals[formal] = (actual, caller);
            if (drawn is not null) _read[formal] = drawn;
        }

        public override (IrNode Node, ExprSynthesizer Caller)? Actual(IrSignal s) => _formals.TryGetValue(s, out var a) ? a : null;

        // A formal whose actual is a constant where the call is (`width` ← `DATA_WIDTH`) is that constant here.
        public override long? ConstantOf(IrSignal s) =>
            base.ConstantOf(s) ?? (_formals.TryGetValue(s, out var a) && !Running.ContainsKey(DriveKey.Whole(s)) ? a.Caller.Fold(a.Node) : null);

        public override Net? Read(IrSignal s)
        {
            if (Running.ContainsKey(DriveKey.Whole(s)) || !_formals.TryGetValue(s, out var actual)) return base.Read(s);
            if (!_read.TryGetValue(s, out var net)) _read[s] = net = actual.Caller.Of(actual.Node);
            return net;
        }

        public override bool Visit(IrReturn statement)
        {
            var value = Expressions(statement.SourceLine).Of(statement.Value!.Root);
            Running[_ret] = Ctx.Mux(Current(_done), Current(_ret), value, Group);
            Running[_done] = Ctx.Constant("1", 1);
            return true;
        }
    }

    private sealed class ProcedureFrame(SynthesisContext ctx, string? group, HashSet<IrSubprogram> inlining, IrSubprogram callee, BodySynthesizer caller)
        : BodySynthesizer(ctx, group, inlining)
    {
        private readonly HashSet<IrSignal> _own = Own(callee);
        private readonly Dictionary<IrSignal, Net> _inputs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<IrSignal, (IrNode Node, ExprSynthesizer Caller)> _actuals = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<IrSignal, IrActual> _outputs = new(ReferenceEqualityComparer.Instance);

        public void Bind(IrParameter formal, IrActual actual, int line)
        {
            if (formal.Mode == IrPortMode.In)
            {
                var callerExpressions = caller.Expressions(line);
                var node = actual.Value ?? throw new SynthesisUnsupported(line, $"call of procedure \"{callee.Name}\"", $"formal \"{formal.Signal.Name}\" is open");
                _inputs[formal.Signal] = callerExpressions.Of(node);
                _actuals[formal.Signal] = (node, callerExpressions);
                return;
            }
            if (actual.Kind != IrActualKind.Object || actual.Signal is null)
                throw new SynthesisUnsupported(line, $"call of procedure \"{callee.Name}\"", $"the actual of {formal.Mode} formal \"{formal.Signal.Name}\" is not an object");
            _outputs[formal.Signal] = actual;
        }

        public override (IrNode Node, ExprSynthesizer Caller)? Actual(IrSignal s) => _actuals.TryGetValue(s, out var a) ? a : null;

        public override long? ConstantOf(IrSignal s) =>
            base.ConstantOf(s) ?? (_actuals.TryGetValue(s, out var a) ? a.Caller.Fold(a.Node) : null);

        public override Net? Read(IrSignal s)
        {
            if (_inputs.TryGetValue(s, out var input)) return input;
            if (_outputs.TryGetValue(s, out var output)) return Current(caller.KeyOf(Target(output), 0));
            if (_own.Contains(s)) return base.Read(s);
            return Running.TryGetValue(DriveKey.Whole(s), out var written) ? written : caller.Read(s);
        }

        public override Net Current(DriveKey key) =>
            Running.TryGetValue(key, out var v) ? v : _own.Contains(key.Signal) ? KeyNet(key) : caller.Current(key);

        public override void Write(IrObjectTarget target, Net value, int line)
        {
            if (target.Signal is { } s && _outputs.TryGetValue(s, out var actual))
            {
                if (target.Path is not IrRef)
                    throw new SynthesisUnsupported(line, $"assignment to a part of formal \"{s.Name}\"", "inlined procedures write their out formals whole");
                base.Write(Target(actual), value, line);
                return;
            }
            base.Write(target, value, line);
        }

        private static IrObjectTarget Target(IrActual actual) => new(actual.Signal, actual.Signal!.Name, actual.Value!);

        /// <summary>Hands the writes to the caller's objects back to the caller.</summary>
        public void Return()
        {
            foreach (var (key, value) in Running)
                if (!_own.Contains(key.Signal)) caller.Running[key] = value;
            foreach (var memory in Memories) caller.Memories.Add(memory);
        }
    }
}
