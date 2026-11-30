using Parser.Models;

namespace Interpreter.Models;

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

    /// <summary>The declared return type mark (lower case), as <see cref="Variable.TypeMark"/>.</summary>
    public string? ReturnTypeMark { get; set; }

    /// <summary>
    /// Gets or sets the return type size (for vectors).
    /// </summary>
    public int ReturnTypeSize { get; set; } = 0;

    /// <summary>
    /// The statements of the body as read (v3.2.4): the tokens between <c>begin</c> and the
    /// subprogram's <c>end</c>, each with the line it sits on — in the parsed text, or in
    /// <see cref="SourceFile"/> when the subprogram comes from another file. Compiled once per
    /// shape (<see cref="Bodies"/>) without re-tokenizing, so its statements keep their lines.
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
    /// The body as one line of text (its tokens joined by spaces), for the synthesis inliner
    /// that renames formals in the text. Temporary: synthesis reads the IR from v3.2.4 G on.
    /// </summary>
    public string BodyText => string.Join(" ", Body.Select(t => t.Value));


    /// <summary>
    /// Gets or sets the local variable declarations for the function.
    /// </summary>
    public List<Variable> LocalVariables { get; set; } = new();

    /// <summary>
    /// The body compiled for each shape of the unconstrained formals (v3.2.2): key = the
    /// formals' shapes (empty when none is unconstrained). Every call runs one of these with
    /// its own <see cref="Activation"/>.
    /// </summary>
    public Dictionary<string, SubprogramBody> Bodies { get; } = new();

    /// <summary>
    /// Synthesis only: the procedure's body inlined for a call signature — key (procedure
    /// name, joined actuals) — by <c>Synthesis.ProcedureInliner</c> (formals renamed to the
    /// actuals). Simulation never inlines; it runs <see cref="Bodies"/>. Null until first used.
    /// </summary>
    public Dictionary<(string, string), List<object>>? BoundBodyCache { get; set; }

    /// <summary>
    /// Gets or sets the package this function belongs to.
    /// </summary>
    public string? PackageName { get; set; }

    /// <summary>True for a function, false for a procedure (v3.2.4: was <c>IsPure</c>, which meant the same).</summary>
    public bool IsFunction { get; set; } = true;

    /// <summary>
    /// The body compiled with the declared formals to check it at analysis (v3.2.4 E): wait rules
    /// and compile errors of a body whose formals take their shape from each call, or that is
    /// never called. Never run (a run uses <see cref="Bodies"/>).
    /// </summary>
    internal SubprogramBody? AnalysisBody { get; set; }


    /// <summary>
    /// Creates a unique signature for the function (for overload resolution).
    /// </summary>
    public string GetSignature()
    {
        var paramTypes = string.Join(", ", Parameters.Select(p => p.Type.ToString()));
        return $"{Name}({paramTypes}) : {ReturnType}";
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
        return $"function {Name}({paramStr}) return {CustomReturnTypeName ?? ReturnType.ToString().ToLower()}";
    }
}
