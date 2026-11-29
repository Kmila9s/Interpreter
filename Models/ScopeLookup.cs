using Parser.Models;

namespace Interpreter.Models;

/// <summary>Looking an object up by name in a scope (VHDL: case-insensitive).</summary>
public static class ScopeLookup
{
    /// <summary>The object of <paramref name="scope"/> named <paramref name="name"/>, or null.</summary>
    public static Variable? Find(this IEnumerable<Variable>? scope, string name) =>
        scope?.FirstOrDefault(x => x is not null && !string.IsNullOrEmpty(x.Name) && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
