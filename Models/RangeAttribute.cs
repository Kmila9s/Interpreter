using System.Text.RegularExpressions;

namespace Interpreter.Models;

/// <summary>
/// A range written as another object's range attribute (<c>arg'range</c>, <c>arg'reverse_range</c>; C24b): the texts of
/// its bounds and of its direction, for a slice (<c>x(y'range)</c>) and a local constrained by it (<c>variable r : t (arg'range)</c>).
/// </summary>
public static partial class RangeAttribute
{
    /// <summary>The bounds (<c>'left</c>, <c>'right</c>, swapped for <c>'reverse_range</c>) and <c>'ascending</c> of the object, or null for another text.</summary>
    public static (string Left, string Right, string Ascending)? Match(string range)
    {
        var m = RangeRe().Match(range);
        if (!m.Success) return null;
        string name = m.Groups["name"].Value;
        bool reverse = m.Groups["attr"].Value.Equals("reverse_range", StringComparison.OrdinalIgnoreCase);
        return reverse
            ? ($"{name}'right", $"{name}'left", $"not {name}'ascending")
            : ($"{name}'left", $"{name}'right", $"{name}'ascending");
    }

    [GeneratedRegex(@"^\s*(?<name>[A-Za-z_]\w*)\s*'\s*(?<attr>range|reverse_range)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex RangeRe();
}
