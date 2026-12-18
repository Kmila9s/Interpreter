using Interpreter.Vhdl.Models;


namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Every declaration of each subprogram name (G110: overloads by parameter types), in declaration order, with the
/// readings by visibility (v3.2.7 C8). One table for <see cref="PackageRegistry"/> and <see cref="FunctionRegistry"/>.
/// </summary>
internal sealed class OverloadTable
{
    private readonly Dictionary<string, List<FunctionDefinition>> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records <paramref name="def"/>: a later declaration of the same signature in the same region (a body after its
    /// declaration) replaces it; in another region it is another subprogram (<c>c4.next_value</c> and <c>c8.next_value</c>).
    /// </summary>
    public void Add(FunctionDefinition def)
    {
        var list = _byName.TryGetValue(def.Name, out var known) ? known : _byName[def.Name] = [];
        int same = list.FindIndex(f => f.GetSignature().Equals(def.GetSignature(), StringComparison.OrdinalIgnoreCase)
                                       && string.Equals(f.Region, def.Region, StringComparison.OrdinalIgnoreCase));
        if (same >= 0) list[same] = def; else list.Add(def);
    }

    /// <summary>Every declaration of <paramref name="name"/>, of every region (for a notice that says where it is declared).</summary>
    public IReadOnlyList<FunctionDefinition> All(string name) => _byName.TryGetValue(name, out var list) ? list : [];

    /// <summary>
    /// The declarations of <paramref name="name"/>, one per signature: of two regions that declare the same signature,
    /// the last registered (the reading without visibility, <see cref="Visibility.LastPerSignature"/>).
    /// </summary>
    public IReadOnlyList<FunctionDefinition> Overloads(string name) => Visibility.LastPerSignature(All(name));

    /// <summary>
    /// The declarations of <paramref name="name"/> that <paramref name="from"/> sees (<see cref="Visibility.Filter"/>);
    /// with <paramref name="visible"/> false it sees none and these are all of them (rule 26). Without
    /// <paramref name="from"/> (a text whose context is not known), <see cref="Overloads(string)"/>.
    /// </summary>
    public IReadOnlyList<FunctionDefinition> Overloads(string name, Visibility? from, out bool visible)
    {
        visible = true;
        if (from is null || !_byName.TryGetValue(name, out var list)) return Overloads(name);
        return from.Filter(list, name, out visible);
    }

    /// <summary>
    /// The declarations of <paramref name="package"/> named <paramref name="name"/>: a selected name (<c>work.pkg.f</c>,
    /// <c>pkg.f</c>) names them whatever the <c>use</c> clauses say.
    /// </summary>
    public IReadOnlyList<FunctionDefinition> OverloadsIn(string package, string name) =>
        _byName.TryGetValue(name, out var list)
            ? Visibility.LastPerSignature([.. list.Where(f => string.Equals(f.Region, package, StringComparison.OrdinalIgnoreCase))])
            : [];
}
