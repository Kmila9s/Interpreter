using Interpreter.Ir.Values;

namespace Interpreter.Ir;

/// <summary>
/// A compiled expression (Fase 2, v3.2.2; neutral since v3.3.1 E): its text and line, the tree the engine evaluates
/// (<see cref="Tree"/>), built once when the front-end compiles it, and its description (<see cref="Root"/>), built
/// only when a reader asks for it. Nothing is parsed while simulating. The front-end owns what the expression was
/// compiled from and how a lone operand or a condition is read; the IR and the engine read only these members.
/// </summary>
public abstract class IrExpr
{
    /// <summary>An expression the front-end compiled from <paramref name="text"/> at <paramref name="sourceLine"/>.</summary>
    private protected IrExpr(string text, int sourceLine)
    {
        Text = text;
        SourceLine = sourceLine;
    }

    /// <summary>The expression as written (diagnostics, flow diagrams, resources).</summary>
    public string Text { get; }

    /// <summary>1-based source line (0 = unknown).</summary>
    public int SourceLine { get; }

    /// <summary>The expression as the engine evaluates it (v3.3.1 E): built once, by the front-end, when it is compiled.</summary>
    internal abstract Expressions.IrEval Tree { get; }

    /// <summary>
    /// True when the value can change while simulating: it reads a signal, a variable or a port (not a literal, a
    /// constant or a generic), or a run-time read (a user function, an attribute, an indexed read, <c>now</c>).
    /// </summary>
    internal abstract bool ReadsState { get; }

    /// <summary>The current value in <paramref name="ctx"/>, as the front-end hands it to its readers.</summary>
    public object Evaluate(EvalContext ctx) => Evaluate(ctx, null);

    /// <summary><see cref="Evaluate(EvalContext)"/>; <paramref name="target"/> names the assigned object in a malformed-expression error.</summary>
    internal abstract object Evaluate(EvalContext ctx, string? target);

    /// <summary>The truth of the expression now, as a condition.</summary>
    internal abstract bool Holds(EvalContext ctx);

    /// <summary>
    /// The value now, packed, as an assignment writes it and as a function argument; <paramref name="target"/> names the
    /// assigned object in a malformed-expression error.
    /// </summary>
    internal IrValue Value(EvalContext ctx, string? target) => Value(ctx, target, out _);

    /// <summary><see cref="Value(EvalContext, string?)"/> with the value's form.</summary>
    internal abstract IrValue Value(EvalContext ctx, string? target, out IrForm form);

    // Rule 26 (I4j): GHDL stops the simulation where a logical operation gets vectors of different
    // widths; the permissive run extended the shorter one, and says so once per run, at this expression's line.
    internal void ReportPadding(EvalContext ctx, string ghdl)
    {
        if (!ctx.FirstNotice(this)) return;
        ctx.Simulation.Reports.Emit($"{ghdl} (GHDL stops the simulation here); Kmila extends the shorter operand with '0' on the left", "warning", SourceLine);
    }

    /// <summary>
    /// The scope its operands resolve in (the design or subprogram it belongs to), set when the
    /// design is described; the first binding wins (a subprogram body is shared by its callers).
    /// </summary>
    internal IrScope? Scope { get; private set; }

    private Expressions.IrNode? _root;

    /// <summary>Binds the expression to <paramref name="scope"/> unless it is bound already.</summary>
    internal void BindScope(IrScope scope) => Scope ??= scope;

    /// <summary>
    /// The expression as a tree (v3.2.4 D), built the first time it is asked for: synthesis,
    /// resources and flow diagrams read it; the simulation never builds it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The expression was not reached through a described design or subprogram.</exception>
    public Expressions.IrNode Root => _root ??= Scope is { } scope
        ? Describe(scope)
        : throw new InvalidOperationException(
            $"internal: the expression \"{Text}\" (line {SourceLine}) is not bound to a design scope; only the expressions of an IrDesign or IrSubprogram can be described");

    /// <summary>The expression described in <paramref name="scope"/> (the front-end's description).</summary>
    private protected abstract Expressions.IrNode Describe(IrScope scope);

    /// <summary><see cref="Root"/>, binding the expression to <paramref name="scope"/> first when it is not bound.</summary>
    internal Expressions.IrNode RootIn(IrScope scope)
    {
        BindScope(scope);
        return Root;
    }

    /// <summary>True once <see cref="Root"/> was built (tests check the simulation never builds it).</summary>
    internal bool HasRoot => _root is not null;
}
