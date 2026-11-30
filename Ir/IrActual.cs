using Interpreter.Ir.Expressions;

namespace Interpreter.Ir;

/// <summary>What an actual of an association is.</summary>
public enum IrActualKind
{
    /// <summary>No actual (<c>open</c>, or omitted: the default applies).</summary>
    Open,
    /// <summary>An object or a part of one (<c>s</c>, <c>s(3)</c>, <c>r.f</c>): it can be read and written.</summary>
    Object,
    /// <summary>An expression read as a value (<c>a and b</c>, <c>x + 1</c>).</summary>
    Expression,
}

/// <summary>
/// The actual of a port map, generic map or subprogram association. <paramref name="Signal"/>
/// is the object an <see cref="IrActualKind.Object"/> actual names (null when it is not a
/// described object); <paramref name="Value"/> its tree (the object with its selectors, or the
/// expression), null for <see cref="IrActualKind.Open"/>.
/// </summary>
public sealed record IrActual(IrActualKind Kind, string Text, IrSignal? Signal = null, IrNode? Value = null)
{
    /// <summary>An open actual.</summary>
    public static IrActual Open(string text = "open") => new(IrActualKind.Open, text);
}

/// <summary>One argument of a procedure call: the formal, its direction and class, and the actual.</summary>
public sealed record IrArgument(string Formal, IrPortMode Mode, IrParameterClass Class, IrActual Actual);
