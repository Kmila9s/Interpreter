using System.Text.RegularExpressions;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// A range written as another object's range attribute (<c>arg'range</c>, <c>arg'reverse_range</c>; C24b): the texts of
/// its bounds and of its direction, for a slice (<c>x(y'range)</c>) and a local constrained by it (<c>variable r : t (arg'range)</c>).
/// </summary>
public static partial class RangeAttribute
{
    /// <summary>The bounds (<c>'left</c>, <c>'right</c>, swapped for <c>'reverse_range</c>) and <c>'ascending</c> of the object, or null for another text.</summary>
    public static (string Left, string Right, string Ascending)? Match(string range)
    {
        if (Source(range) is not var (name, reverse)) return null;
        return reverse
            ? ($"{name}'right", $"{name}'left", $"not {name}'ascending")
            : ($"{name}'left", $"{name}'right", $"{name}'ascending");
    }

    /// <summary>The object whose range is copied and whether reversed (<c>'reverse_range</c>), or null for another text.</summary>
    public static (string Name, bool Reverse)? Source(string range)
    {
        var m = RangeRe().Match(range);
        return m.Success ? (m.Groups["name"].Value, m.Groups["attr"].Value.Equals("reverse_range", StringComparison.OrdinalIgnoreCase)) : null;
    }

    [GeneratedRegex(@"^\s*(?<name>[A-Za-z_]\w*)\s*'\s*(?<attr>range|reverse_range)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex RangeRe();
}
