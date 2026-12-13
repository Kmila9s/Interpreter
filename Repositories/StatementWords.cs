namespace Interpreter.Repositories;

/// <summary>
/// The reserved words that end what is being read where a statement starts (rule 26: a missing <c>;</c>, <c>then</c>,
/// <c>loop</c> or <c>begin</c> is read past, as the statement that follows). One list per question, all built here from
/// one core (v3.2.7 S4), so the readers agree on the words they share.
/// </summary>
internal static class StatementWords
{
    // Words that start a sequential statement or close a construct, and never occur inside an expression.
    private static readonly string[] Core =
    [
        "if", "case", "for", "while", "loop", "wait", "report", "assert", "exit", "next", "return",
        "end", "elsif", "begin", "variable", "signal", "constant", "process",
    ];

    /// <summary>Where a statement header (a condition, a bound) ends without its closing word (<see cref="StatementHeader"/>).</summary>
    public static readonly IReadOnlySet<string> HeaderEnd = Of(Core, "null", "else");

    /// <summary>
    /// Where the right-hand side of a simple statement ends without its <c>;</c> (<see cref="SimpleStatement"/>): the core and
    /// the words of the clauses and units around a statement. Not <c>else</c> (a conditional expression) nor <c>null</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> ExpressionEnd = Of(Core,
        "then", "is", "with", "select", "generate", "port", "map", "procedure", "function", "entity", "architecture",
        "component", "block", "until", "severity", "postponed");

    /// <summary>
    /// The reserved words that start a concurrent statement and never a declaration (a declarative region whose
    /// <c>begin</c> is missing ends there). Not <c>for</c>: it also starts a configuration specification.
    /// </summary>
    public static readonly IReadOnlySet<string> ConcurrentStart = Of([],
        "process", "if", "case", "while", "loop", "wait", "assert", "report", "with", "block", "postponed", "null");

    private static HashSet<string> Of(IEnumerable<string> core, params string[] more) =>
        new(core.Concat(more), StringComparer.OrdinalIgnoreCase);
}
