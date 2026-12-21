namespace Interpreter.Ir;

/// <summary>
/// How a language compares its identifiers (G45, v3.3.2): the one rule every language-neutral reader uses for the names
/// of a design — ports, signals, units, labels, formals, enumeration literals —, chosen by the front-end
/// (<see cref="IrRuntime.Names"/>; VHDL's ignores case, SystemVerilog's will not). Nothing outside a front-end compares
/// an HDL name with a fixed <see cref="StringComparison"/>.
/// </summary>
public sealed class IrNames
{
    /// <summary>Identifiers that differ only in case are the same (VHDL).</summary>
    public static readonly IrNames CaseInsensitive = new(StringComparer.OrdinalIgnoreCase, StringComparison.OrdinalIgnoreCase, "case-insensitive");

    /// <summary>Identifiers that differ only in case are different (Verilog, SystemVerilog).</summary>
    public static readonly IrNames CaseSensitive = new(StringComparer.Ordinal, StringComparison.Ordinal, "case-sensitive");

    private readonly string _what;

    private IrNames(StringComparer comparer, StringComparison comparison, string what)
    {
        Comparer = comparer;
        Comparison = comparison;
        _what = what;
    }

    /// <summary>The rule of a language whose identifiers are <paramref name="caseSensitive"/>.</summary>
    public static IrNames For(bool caseSensitive) => caseSensitive ? CaseSensitive : CaseInsensitive;

    /// <summary>The comparer for sets and dictionaries keyed by name.</summary>
    public StringComparer Comparer { get; }

    /// <summary>The comparison for <see cref="string.Equals(string, string, StringComparison)"/> and the like.</summary>
    public StringComparison Comparison { get; }

    /// <summary>True when <paramref name="a"/> and <paramref name="b"/> name the same thing.</summary>
    public bool Same(string? a, string? b) => string.Equals(a, b, Comparison);

    /// <summary>
    /// The text that keys <paramref name="name"/> where only text can (a cache key, a file of names): equal for names that
    /// are <see cref="Same"/> (the lower-case form when case is ignored, the name itself when it is not).
    /// </summary>
    public string Key(string name) => Comparison == StringComparison.OrdinalIgnoreCase ? name.ToLowerInvariant() : name;

    /// <summary>
    /// True when the enumeration literals <paramref name="a"/> and <paramref name="b"/> are the same: an identifier by
    /// <see cref="Same"/>, a quoted literal (a character, <c>'a'</c>) exactly, since it is a value and not a name.
    /// </summary>
    public bool SameLiteral(string a, string b) =>
        a.StartsWith('\'') || b.StartsWith('\'') ? string.Equals(a, b, StringComparison.Ordinal) : Same(a, b);

    /// <inheritdoc />
    public override string ToString() => _what;
}
