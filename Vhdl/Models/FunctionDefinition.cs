using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Represents a user-defined VHDL function.
/// </summary>
/// <remarks>
/// <para><strong>VHDL Syntax:</strong></para>
/// <code>
/// function func_name(param1 : type1; param2 : type2) return return_type is
///     -- local declarations
/// begin
///     -- statements
///     return expression;
/// end func_name;
/// </code>
/// <para><strong>Features:</strong></para>
/// <list type="bullet">
/// <item>Multiple parameters with optional modes</item>
/// <item>Local variable declarations</item>
/// <item>Return type specification</item>
/// <item>Lazy body synthesis on first call</item>
/// <item>Recursion support via execution stack</item>
/// </list>
/// </remarks>
public class FunctionDefinition
{
    /// <summary>
    /// Gets or sets the function name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets the list of parameters.
    /// </summary>
    public List<ParameterDefinition> Parameters { get; set; } = new();

    /// <summary>
    /// Gets or sets the return type.
    /// </summary>
    public Constants.DATATYPES ReturnType { get; set; } = Constants.DATATYPES.UNKNOWN;

    /// <summary>
    /// Gets or sets the custom return type name (for user-defined types).
    /// </summary>
    public string? CustomReturnTypeName { get; set; }

    /// <summary>The types its declarative part declares (a subtype sized at each call, C24b): its body's conversions see them.</summary>
    public Interpreter.Vhdl.Analysis.TypeRegistry? LocalTypes { get; set; }

    /// <summary>
    /// Declared in a package body: its body sees the package's declarations (through the registry), never the objects of
    /// the design that calls it (C24b: fixed_pkg's `for i in …` read a signal `i` of the caller).
    /// </summary>
    public bool IsPackageMember { get; set; }

    /// <summary>The declared return type mark (lower case), as <see cref="Variable.TypeMark"/>.</summary>
    public string? ReturnTypeMark { get; set; }

    /// <summary>
    /// Why the body could not be read, once it was found broken (rule 26, v3.2.5 I): the design
    /// still runs and every call reads its type's unknown value (<see cref="Interpreter.Vhdl.Models.BrokenCall"/>).
    /// </summary>
    internal Parser.Models.ParserException? Broken { get; set; }

    /// <summary>
    /// Gets or sets the return type size (for vectors).
    /// </summary>
    public int ReturnTypeSize { get; set; } = 0;

    /// <summary>
    /// The statements of the body as read (v3.2.4): the tokens between <c>begin</c> and the
    /// subprogram's <c>end</c>, each with the line it sits on — in the parsed text, or in
    /// <see cref="SourceFile"/> when the subprogram comes from another file. Compiled once per
    /// (<see cref="CompiledBody"/>) without re-tokenizing, so its statements keep their lines.
    /// </summary>
    public IReadOnlyList<Token> Body { get; set; } = [];

    /// <summary>
    /// The file the body was read from when it is not the parsed text (a package body
    /// registered by <c>PackageSubtypeScanner</c>); null for the parsed text. An error in the
    /// body is located in this file.
    /// </summary>
    public string? SourceFile { get; set; }

    /// <summary>True when the subprogram has statements (a declaration known only by its signature has none).</summary>
    public bool HasBody => Body.Count > 0;

    /// <summary>
    /// Gets or sets the local variable declarations for the function.
    /// </summary>
    public List<Variable> LocalVariables { get; set; } = new();

    /// <summary>
    /// The body, compiled once with the formals as declared (v3.2.5 D7: one body per subprogram;
    /// before, one per shape of the unconstrained formals). Every call runs it with its own
    /// <see cref="Activation"/>, which gives each formal its actual's range; null until compiled.
    /// </summary>
    internal SubprogramBody? CompiledBody { get; set; }

    /// <summary>The bodies the IR describes for calls with known shapes (synthesis, flow), by shape; never run (<see cref="SubprogramBody.Shaped"/>).</summary>
    internal Dictionary<string, SubprogramBody> ShapedBodies { get; } = new();

    /// <summary>
    /// Gets or sets the package this function belongs to (<see cref="Interpreter.Vhdl.Analysis.Visibility.Global"/> outside packages).
    /// </summary>
    public string? PackageName { get; set; }

    /// <summary>
    /// The declarative region it is declared in (v3.2.7 C8): its package, <see cref="Interpreter.Vhdl.Analysis.Visibility.Global"/> for a
    /// subprogram of a design unit, or the region of the subprogram it is nested in (<see cref="Interpreter.Vhdl.Analysis.Visibility.Nested"/>:
    /// visible only there, G142). Set by the reader; <see cref="Interpreter.Vhdl.Analysis.PackageRegistry.RegisterFunction"/> keys its
    /// overloads by it.
    /// </summary>
    public string? Region { get; set; }

    /// <summary>
    /// What its signature and body see (v3.2.7 C8): the region of its own nested subprograms, then the regions around it
    /// and the <c>use</c> clauses of its unit; null when the reader did not know it (the reading without visibility).
    /// </summary>
    public Interpreter.Vhdl.Analysis.Visibility? Visibility { get; set; }

    /// <summary>True for a function, false for a procedure (v3.2.4: was <c>IsPure</c>, which meant the same).</summary>
    public bool IsFunction { get; set; } = true;


    /// <summary>
    /// Creates a unique signature for the function (for overload resolution).
    /// </summary>
    public string GetSignature()
    {
        // A type of the design by its name (`COMPLEX`, `COMPLEX_POLAR`: C24b) — two overloads on two records are two
        // functions, not one declared twice.
        // numeric_std's unsigned and signed are two types (to_fixed of each, in fixed_pkg).
        var paramTypes = string.Join(", ", Parameters.Select(p => p.CustomTypeName
            ?? (p.TypeMark is "unsigned" or "signed" ? p.TypeMark.ToUpperInvariant() : p.Type.ToString())));
        return $"{Name}({paramTypes}) : {CustomReturnTypeName ?? ReturnType.ToString()}";
    }

    /// <summary>
    /// Checks if the given arguments match this function's parameter list.
    /// </summary>
    /// <param name="argCount">The number of arguments provided.</param>
    /// <returns>True if the argument count matches.</returns>
    public bool MatchesArgCount(int argCount)
    {
        int requiredParams = Parameters.Count(p => p.DefaultValue == null);
        int optionalParams = Parameters.Count(p => p.DefaultValue != null);
        return argCount >= requiredParams && argCount <= Parameters.Count;
    }

    /// <summary>
    /// Returns a string representation of the function.
    /// </summary>
    public override string ToString()
    {
        var paramStr = string.Join("; ", Parameters);
        return $"function {Name}({paramStr}) return {CustomReturnTypeName ?? ReturnType.ToString().ToLowerInvariant()}";
    }
}
