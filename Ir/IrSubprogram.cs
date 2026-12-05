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

/// <summary>
/// A function or procedure body in the IR (v3.2.4 D): its formals, locals and statements, for
/// synthesis (inlining) and analysis (which calls may wait). One per compiled body: the
/// one that runs, and those compiled to describe calls with known shapes (<see cref="Models.SubprogramBody.Shaped"/>).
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
