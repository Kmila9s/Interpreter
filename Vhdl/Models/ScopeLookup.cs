using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>Looking an object up by name in a scope (VHDL: case-insensitive).</summary>
public static class ScopeLookup
{
    /// <summary>The object of <paramref name="scope"/> named <paramref name="name"/>, or null.</summary>
    /// <remarks>A loop, not a capturing lambda: it runs for every name an analysis or a run-time folding looks up (v3.2.7 S5).</remarks>
    public static Variable? Find(this IEnumerable<Variable>? scope, string name)
    {
        if (scope is null) return null;
        foreach (var x in scope)
            if (x is not null && !string.IsNullOrEmpty(x.Name) && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return x;
        return null;
    }
}
