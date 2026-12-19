namespace Interpreter.Vhdl.Models;

/// <summary>
/// The single comparison of a <c>case</c>/<c>case?</c>/<c>with … select</c> choice against the
/// selector value. Quotes are stripped from both sides. Matching case (<c>case?</c>) treats a
/// <c>-</c> in the choice as "any value" and compares the rest element by element; an
/// expression selector (or <c>with … select</c>) compares numerically when both sides are
/// integers (decimal, bit string or hex); otherwise the comparison is textual and
/// case-insensitive (enumeration literals and identifiers).
/// </summary>
public static class CaseChoice
{
    /// <summary>True when <paramref name="choice"/> selects <paramref name="selector"/>.</summary>
    public static bool Matches(string choice, string selector, bool matching = false, bool numeric = false) =>
        Matches(Prepared.Of(choice), Prepared.Of(selector), matching, numeric);

    /// <summary>
    /// The rule on values already prepared (v3.2.8 S1): a compiled choice prepares its value once and a
    /// selection prepares the selector once, so nothing is cleaned or parsed again per choice tried.
    /// </summary>
    internal static bool Matches(in Prepared choice, in Prepared selector, bool matching, bool numeric)
    {
        if (matching) return Wildcard(choice.Text, selector.Text);
        if (numeric && choice.Number is long a && selector.Number is long b) return a == b;
        return choice.Text.Equals(selector.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A choice or selector value as it compares: its text without quotes and, when that text reads as an integer, the integer.</summary>
    internal readonly record struct Prepared(string Text, long? Number)
    {
        internal static Prepared Of(string value)
        {
            string text = Clean(value);
            return new(text, HdlLiteral.TryParseInt(text, out long n) ? n : null);
        }
    }

    /// <summary>The value without quotes, trimmed (how choices and selectors compare).</summary>
    internal static string Clean(string value) => value.Replace("\"", "").Replace("'", "").Trim();

    private static bool Wildcard(string choice, string selector)
    {
        if (choice.Length != selector.Length) return false;
        for (int i = 0; i < choice.Length; i++)
            if (choice[i] != '-' && char.ToUpperInvariant(choice[i]) != char.ToUpperInvariant(selector[i])) return false;
        return true;
    }
}
