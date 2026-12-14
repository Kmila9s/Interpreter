namespace Interpreter.Ir.Expressions;

/// <summary>
/// One node of an expression as written, in the language-neutral IR (v3.2.4 D): what synthesis,
/// resources and flow diagrams read. Built on demand from the compiled expression
/// (<see cref="IrExpr.Root"/>); the simulation never builds it.
/// </summary>
/// <param name="Type">The node's type (<see cref="IrTypeKind.Unknown"/> when the front-end does not know it).</param>
/// <param name="Width">Width in bits (1 for a scalar; 0 when unknown).</param>
public abstract record IrNode(IrTypeKind Type, int Width)
{
    /// <summary>The direct sub-expressions, left to right.</summary>
    public virtual IReadOnlyList<IrNode> Children => [];

    /// <summary>Dispatches to <paramref name="visitor"/>'s method for this node type.</summary>
    public abstract T Accept<T>(IIrNodeVisitor<T> visitor);
}

/// <summary>A literal or folded constant (<c>'1'</c>, <c>"0101"</c>, <c>3</c>, <c>x'length</c>, a package constant).</summary>
/// <param name="Text">How it reads: the literal as written or the folded name (<c>x'length</c>).</param>
/// <param name="Value">Its value (bits as text, a number, true/false).</param>
public sealed record IrConst(string Text, object? Value, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <summary>The literals of its type when it is an enumeration literal (<see cref="IrTypeKind.Enum"/>): its encoding; null otherwise.</summary>
    public IReadOnlyList<string>? EnumLiterals { get; init; }

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>A read of a declared object; <paramref name="Signal"/> is null when it is not one of the described objects.</summary>
public sealed record IrRef(IrSignal? Signal, string Name, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>One element of an array or vector: <c>source(index)</c>.</summary>
public sealed record IrIndex(IrNode Source, IrNode Index, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [Source, Index];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>A slice: <c>source(left downto right)</c> or <c>source(left to right)</c>.</summary>
public sealed record IrSlice(IrNode Source, IrNode Left, IrNode Right, bool Downto, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [Source, Left, Right];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>A record field: <c>source.field</c>.</summary>
public sealed record IrField(IrNode Source, string Field, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <summary>
    /// Where the field's bits start in the record's value, counted from its leftmost (most significant) bit — the record's
    /// fields packed in declaration order, the first one leftmost —; -1 when the record's layout is not known (v3.2.8 L2).
    /// </summary>
    public int Offset { get; init; } = -1;

    /// <summary>What the chain of fields reads from: <c>r</c> in <c>r.a.b</c>, <c>t(i)</c> in <c>t(i).a</c>.</summary>
    internal IrNode Root => Source is IrField inner ? inner.Root : Source;

    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [Source];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>A one-operand operation: <c>not a</c>, <c>-a</c>, <c>abs a</c>, <c>?? a</c>, a reduction <c>and v</c>.</summary>
/// <param name="Symbol">The operator as written, in lower case (<c>not</c>, <c>-</c>, <c>and</c>).</param>
public sealed record IrUnary(IrOp Op, string Symbol, IrNode Operand, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [Operand];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>A two-operand operation: <c>a + b</c>, <c>a and b</c>, <c>a = b</c>, <c>a &amp; b</c>.</summary>
/// <param name="Symbol">The operator as written, in lower case (<c>and</c>, <c>/=</c>, <c>&amp;</c>).</param>
public sealed record IrBinary(IrOp Op, string Symbol, IrNode Left, IrNode Right, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [Left, Right];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>
/// A function call. <paramref name="IsStandard"/>: a library function the engine implements
/// (<c>to_unsigned</c>, <c>resize</c>…). A user function has its <paramref name="Callee"/> when
/// its body is known (null: declared only, or unresolved). <paramref name="Arguments"/> are in
/// formal order for a user function with a known declaration (null: no actual, the default
/// applies), and as written otherwise.
/// </summary>
public sealed record IrFunctionCall(string Name, bool IsStandard, IReadOnlyList<IrNode?> Arguments, IrSubprogram? Callee,
    IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <summary>
    /// When <see cref="Callee"/> is null because a formal takes its range from an actual whose width is known only where
    /// the call is drawn (<c>add_bv(pc, to_bv(4, W))</c>): the body for the actuals' widths in formal order (0 = unknown),
    /// or null when it still has no shape. Null when the call has no declaration with a body.
    /// </summary>
    public Func<IReadOnlyList<int>, IrSubprogram?>? ShapedBy { get; init; }

    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [.. Arguments.OfType<IrNode>()];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>A clock edge: <c>rising_edge(clk)</c> (<paramref name="Rising"/>) or <c>falling_edge(clk)</c>.</summary>
public sealed record IrEdge(IrNode Clock, bool Rising) : IrNode(IrTypeKind.Boolean, 1)
{
    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [Clock];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>The signal attributes read while simulating.</summary>
public enum IrAttributeKind
{
    /// <summary><c>s'event</c>: the signal changed in this delta.</summary>
    Event,
    /// <summary><c>s'active</c>: the signal had a transaction in this delta.</summary>
    Active,
    /// <summary><c>s'last_value</c>: the value before the last change.</summary>
    LastValue,
    /// <summary><c>s'stable</c> or <c>s'stable(t)</c>: no change in the last <c>t</c>.</summary>
    Stable,
    /// <summary><c>s'quiet</c> or <c>s'quiet(t)</c>: no transaction in the last <c>t</c> (Kmila reads it as <see cref="Stable"/>: no transaction model yet).</summary>
    Quiet,
}

/// <summary>A signal attribute read while simulating; <paramref name="TimeFs"/> is the time of <c>'stable(t)</c>.</summary>
public sealed record IrAttribute(IrAttributeKind Kind, IrNode Signal, long? TimeFs, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [Signal];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>One association of an aggregate; <paramref name="Choices"/> is null for a positional one.</summary>
public sealed record IrAggregateElement(IReadOnlyList<IrChoice>? Choices, IrNode Value);

/// <summary>An aggregate: <c>(others =&gt; '0')</c>, <c>(a, b)</c>, <c>(lo =&gt; x, hi =&gt; y)</c>.</summary>
public sealed record IrAggregate(IReadOnlyList<IrAggregateElement> Elements, IrTypeKind Type, int Width) : IrNode(Type, Width)
{
    /// <inheritdoc />
    public override IReadOnlyList<IrNode> Children => [.. Elements.Select(e => e.Value)];

    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>The current simulation time (<c>now</c>).</summary>
public sealed record IrNow() : IrNode(IrTypeKind.Time, 64)
{
    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>
/// A part of an expression the IR cannot describe further (for example an index expression the
/// front-end left uncompiled): its text and why. Readers treat it as unsupported and say so.
/// </summary>
public sealed record IrOpaque(string Text, string Reason) : IrNode(IrTypeKind.Unknown, 0)
{
    /// <inheritdoc />
    public override T Accept<T>(IIrNodeVisitor<T> visitor) => visitor.Visit(this);
}

/// <summary>A reader of expression trees: one method per node type.</summary>
public interface IIrNodeVisitor<out T>
{
    /// <summary>A constant.</summary>
    T Visit(IrConst node);
    /// <summary>An object read.</summary>
    T Visit(IrRef node);
    /// <summary>An element.</summary>
    T Visit(IrIndex node);
    /// <summary>A slice.</summary>
    T Visit(IrSlice node);
    /// <summary>A record field.</summary>
    T Visit(IrField node);
    /// <summary>A one-operand operation.</summary>
    T Visit(IrUnary node);
    /// <summary>A two-operand operation.</summary>
    T Visit(IrBinary node);
    /// <summary>A function call.</summary>
    T Visit(IrFunctionCall node);
    /// <summary>A clock edge.</summary>
    T Visit(IrEdge node);
    /// <summary>A signal attribute.</summary>
    T Visit(IrAttribute node);
    /// <summary>An aggregate.</summary>
    T Visit(IrAggregate node);
    /// <summary><c>now</c>.</summary>
    T Visit(IrNow node);
    /// <summary>A part the IR cannot describe.</summary>
    T Visit(IrOpaque node);
}
