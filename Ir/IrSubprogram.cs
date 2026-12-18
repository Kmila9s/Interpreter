using Interpreter.Ir.Statements;

namespace Interpreter.Ir;

/// <summary>How a formal parameter passes its value (VHDL: <c>constant</c>, <c>variable</c>, <c>signal</c>).</summary>
public enum IrParameterClass
{
    /// <summary>A value read only (the default of an <c>in</c> formal).</summary>
    Constant,
    /// <summary>A copy in and/or out (the default of an <c>out</c>/<c>inout</c> formal).</summary>
    Variable,
    /// <summary>An alias of the actual signal.</summary>
    Signal,
}

/// <summary>One formal of a subprogram: its object, direction and class.</summary>
public sealed record IrParameter(IrSignal Signal, IrPortMode Mode, IrParameterClass Class);

/// <summary>What a call does to one of its locals before the body runs, in declaration order (L3, v3.2.7).</summary>
public abstract record IrLocalStart(IrSignal Local);

/// <summary>A local whose initial value reads objects (<c>variable temp : integer := val;</c>): computed at each call.</summary>
public sealed record IrLocalInitial(IrSignal Local, Expressions.IrNode Value) : IrLocalStart(Local);

/// <summary>
/// A local whose range is given at each call (<c>variable r : bit_vector(width - 1 downto 0)</c>, <c>(a'range)</c>):
/// its bounds, and its direction (<paramref name="Ascending"/> when it is read at the call, as <c>a'range</c>'s).
/// </summary>
public sealed record IrLocalRange(IrSignal Local, Expressions.IrNode Left, Expressions.IrNode Right, bool Downto, Expressions.IrNode? Ascending)
    : IrLocalStart(Local);

/// <summary>
/// A function or procedure body in the IR (v3.2.4 D): its formals, locals and statements, for
/// synthesis (inlining) and analysis (which calls may wait). One per compiled body: the
/// one that runs, and those compiled to describe calls with known shapes (<see cref="Interpreter.Vhdl.Models.SubprogramBody.Shaped"/>).
/// </summary>
public sealed class IrSubprogram
{
    /// <summary>The declared name.</summary>
    public required string Name { get; init; }

    /// <summary>True for a function, false for a procedure.</summary>
    public required bool IsFunction { get; init; }

    /// <summary>The file the body was read from when it is not the design's own text (a package body), else null.</summary>
    public string? SourceFile { get; init; }

    /// <summary>The formals, in declaration order.</summary>
    public required IReadOnlyList<IrParameter> Parameters { get; init; }

    /// <summary>The declared variables and constants.</summary>
    public required IReadOnlyList<IrSignal> Locals { get; init; }

    /// <summary>The locals whose range or initial value is computed at each call, in declaration order (L2/L3, v3.2.7).</summary>
    public IReadOnlyList<IrLocalStart> Starts { get; init; } = [];

    /// <summary>The parameters of the body's <c>for</c> loops.</summary>
    public required IReadOnlyList<IrSignal> LoopParameters { get; init; }

    /// <summary>The statements.</summary>
    public required IReadOnlyList<IrStatement> Body { get; init; }

    /// <summary>A function's result type (<see cref="IrTypeKind.Unknown"/> for a procedure).</summary>
    public IrTypeKind ReturnType { get; init; } = IrTypeKind.Unknown;

    /// <summary>A function's result width in bits (0 when unknown or a procedure).</summary>
    public int ReturnWidth { get; init; }

    /// <summary>Where the body's objects resolve (its parent: the scope of the first caller).</summary>
    internal IrScope Scope { get; init; } = null!;

    /// <inheritdoc />
    public override string ToString() => $"{(IsFunction ? "function" : "procedure")} {Name}";
}
