using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Services;

/// <summary>
/// Names declared with a word the tokenizer reads as a keyword (v3.2.5 I4i, rule 26): a VHDL
/// reserved word (<c>signal range</c>, port <c>units</c>, field <c>buffer</c> — GHDL rejects it;
/// Kmila takes it as a name and says so) or a predefined name Kmila's tokenizer treats as a
/// keyword but VHDL does not reserve (<c>variable rising_edge</c>, <c>variable time</c> — C17,
/// GHDL accepts it, no notice). The declaration is read as a name and, for the rest of the
/// design, the word is read as that name where a name stands in a statement.
/// </summary>
public sealed class ReservedNames
{
    /// <summary>The reserved words of VHDL-2008 (LRM 15.10).</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "abs", "access", "after", "alias", "all", "and", "architecture", "array", "assert", "assume",
        "assume_guarantee", "attribute", "begin", "block", "body", "buffer", "bus", "case", "component",
        "configuration", "constant", "context", "cover", "default", "disconnect", "downto", "else",
        "elsif", "end", "entity", "exit", "fairness", "file", "for", "force", "function", "generate",
        "generic", "group", "guarded", "if", "impure", "in", "inertial", "inout", "is", "label", "library",
        "linkage", "literal", "loop", "map", "mod", "nand", "new", "next", "nor", "not", "null", "of", "on",
        "open", "or", "others", "out", "package", "parameter", "port", "postponed", "procedure", "process",
        "property", "protected", "pure", "range", "record", "register", "reject", "release", "rem",
        "report", "restrict", "restrict_guarantee", "return", "rol", "ror", "select", "sequence",
        "severity", "signal", "shared", "sla", "sll", "sra", "srl", "strong", "subtype", "then", "to",
        "transport", "type", "unaffected", "units", "until", "use", "variable", "vmode", "vprop", "vunit",
        "wait", "when", "while", "with", "xnor", "xor",
    };

    /// <summary>True when <paramref name="word"/> is a VHDL-2008 reserved word.</summary>
    public static bool IsReserved(string word) => Reserved.Contains(word);

    /// <summary>Reserved words that are operators: as a name they cannot be read inside an expression yet (G136).</summary>
    /// <summary>The reserved words that are operators (<c>and</c>, <c>mod</c>, <c>sll</c>…).</summary>
    internal static readonly HashSet<string> OperatorWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "abs", "and", "mod", "nand", "nor", "not", "or", "rem", "rol", "ror", "sla", "sll", "sra", "srl", "xnor", "xor",
    };

    /// <summary>
    /// A declared name spelled as an operator word that <paramref name="expression"/> uses, or null:
    /// the expression compiler reads that word as the operator (G136, a limitation of Kmila).
    /// </summary>
    public string? OperatorNameIn(string expression)
    {
        if (_names.Count == 0) return null;
        foreach (var name in _names)
            if (OperatorWords.Contains(name)
                && System.Text.RegularExpressions.Regex.IsMatch(expression, $@"(?<![\w.]){System.Text.RegularExpressions.Regex.Escape(name)}(?![\w])", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return name;
        return null;
    }

    /// <summary>Tokens after which a word is a name in a statement (it is assigned, ends, or is listed).</summary>
    private static readonly HashSet<string> NameFollowers = new() { "<=", ":=", ";", ",", ")" };

    private static readonly ReservedNames _instance = new();
    /// <summary>Process-wide instance, cleared with the other per-design registries.</summary>
    public static ReservedNames Instance => _instance;

    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    private ReservedNames() { }

    /// <summary>Forgets every name (a new design).</summary>
    public void Clear() => _names.Clear();

    /// <summary>
    /// When <paramref name="token"/> is a keyword in a declaration's name position (followed by
    /// <c>:</c> or <c>,</c>), reads it as a name — with a notice when VHDL reserves the word —
    /// and returns true.
    /// </summary>
    public bool TryDeclare(TokenStream stream)
    {
        if (stream.Current is not { Type: KEYWORDS } token || stream.Peek()?.Value is not (":" or ",")) return false;
        if (Reserved.Contains(token.Value))
            SkipDiagnosticLog.Instance.AddConformance("GHDL-RESERVED-NAME", token,
                $"an identifier is expected instead of '{token.Value.ToLowerInvariant()}'",
                $"reads the reserved word '{token.Value}' as the name it declares");
        token.Type = IDENTIFIERS;
        _names.Add(token.Value);
        return true;
    }

    /// <summary>
    /// Reads as a name every keyword token from the stream's position on that is a declared
    /// name and stands where a name does in a statement: followed by <c>&lt;=</c>, <c>:=</c>,
    /// <c>;</c>, <c>,</c> or <c>)</c>, and not right after <c>:</c> or <c>end</c> (a port mode
    /// <c>buffer</c>, <c>end units</c>).
    /// </summary>
    public void RetypeUses(TokenStream stream)
    {
        if (_names.Count == 0) return;
        var tokens = stream.Slice(stream.Position, int.MaxValue);
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Type != KEYWORDS || !_names.Contains(token.Value)) continue;
            if (i + 1 >= tokens.Count || !NameFollowers.Contains(tokens[i + 1].Value)) continue;
            if (i > 0 && (tokens[i - 1].Value == ":" || tokens[i - 1].Value.Equals("end", StringComparison.OrdinalIgnoreCase))) continue;
            token.Type = IDENTIFIERS;
        }
    }
}
