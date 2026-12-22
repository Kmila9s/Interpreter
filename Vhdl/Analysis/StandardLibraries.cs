namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// The units of VHDL's standard libraries as GHDL 6.0.0 has them (<c>--std=08</c>, the Synopsys packages included): what a
/// <c>use ieee.x</c> may name, and the packages whose types are the language's own (never placed in a design's package).
/// </summary>
public static class StandardLibraries
{
    /// <summary>The units of the <c>ieee</c> library: a <c>use ieee.x</c> of any other name is GHDL's «unit "x" not found in library "ieee"».</summary>
    public static IReadOnlySet<string> IeeeUnits { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "std_logic_1164", "std_logic_textio", "numeric_std", "numeric_bit", "numeric_std_unsigned", "numeric_bit_unsigned",
        "math_real", "math_complex", "fixed_float_types", "fixed_generic_pkg", "fixed_pkg", "float_generic_pkg", "float_pkg",
        "ieee_bit_context", "ieee_std_context", "vital_timing", "vital_primitives", "vital_memory", "upf",
        "std_logic_arith", "std_logic_unsigned", "std_logic_signed", "std_logic_misc",
    };

    /// <summary>The units of the <c>std</c> library.</summary>
    public static IReadOnlySet<string> StdUnits { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "standard", "textio", "env" };

    /// <summary>True when <paramref name="package"/> is a unit of <c>std</c> or <c>ieee</c>.</summary>
    public static bool IsStandard(string package) => IeeeUnits.Contains(package) || StdUnits.Contains(package);
}
