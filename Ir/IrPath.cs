using Interpreter.Vhdl.Models;


namespace Interpreter.Ir;

/// <summary>
/// A part of a port a run drives — an element, a slice, a record field (<c>v(3)</c>,
/// <c>p.lo</c>) — resolved once by the front-end: its text as written and the compiled
/// write target the engine applies it with (v3.2.3; the stimulus no longer carries text).
/// </summary>
public sealed class IrPath
{
    internal IrPath(string text, AssignmentTarget target)
    {
        Text = text;
        Target = target;
    }

    /// <summary>The part as written (<c>p.lo</c>), for messages.</summary>
    public string Text { get; }

    /// <summary>The write target on the port's value.</summary>
    internal AssignmentTarget Target { get; }

    /// <inheritdoc/>
    public override string ToString() => Text;
}
