namespace Interpreter.Ir.Expressions;

/// <summary>
/// One choice of a <c>case</c>, a selected assignment or an aggregate, in the IR (v3.2.4 D).
/// </summary>
public abstract record IrChoice;

/// <summary>
/// A fixed value: bits (<c>"0101"</c>, <c>'1'</c>), a number (<c>3</c>) or an enumeration literal
/// (<c>idle</c>), as the front-end resolved it (a named constant reads as its value).
/// </summary>
public sealed record IrChoiceValue(string Text) : IrChoice;

/// <summary>A choice that names an object read while simulating, or a record field of an aggregate (<paramref name="Signal"/> null).</summary>
public sealed record IrChoiceObject(IrSignal? Signal, string Name) : IrChoice;

/// <summary>A range of integer values: <c>low to high</c>.</summary>
public sealed record IrChoiceRange(long Low, long High) : IrChoice;

/// <summary>A choice whose value the front-end could only describe as an expression (an aggregate index read while simulating).</summary>
public sealed record IrChoiceExpression(IrNode Value) : IrChoice;

/// <summary><c>others</c>.</summary>
public sealed record IrChoiceOthers : IrChoice
{
    /// <summary>The one instance.</summary>
    public static IrChoiceOthers Instance { get; } = new();
}
