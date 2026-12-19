using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// A literal of an enumeration type (<c>S_RED</c> of <c>type state_t is (S_RED, …)</c>) as the analysis sees it: a
/// named constant so expressions, choices and assignments resolve it, but a value, not an object of the design —
/// never driven, never dumped, never a signal of the run's history or of the design's description (GHDL's VCD has
/// none; UI queue M3). <see cref="TypeDefinition.LiteralConstants"/> makes them; the IR lowering skips them.
/// </summary>
public sealed class EnumLiteral : Variable;
