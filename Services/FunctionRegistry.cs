using Interpreter.Models;

namespace Interpreter.Services;

/// <summary>
/// Process-wide catalogue of function and procedure declarations the parser
/// has seen. Populated by <see cref="VariableSyntetizer"/>'s skip-pass when
/// it consumes a <c>function ... end;</c> or <c>procedure ... end;</c> block,
/// and consulted by:
///   • <see cref="VariableSyntetizer.ParseInitializationOperand"/> /
///     assignment parsing — to recognise calls cleanly instead of falling
///     into the "Unexpected end of input" path.
///   • The synthesis layer (in a later pass) — to emit black-box cells for
///     calls until the bodies themselves are synthesised.
/// </summary>
/// <remarks>
/// Singleton-style by convention to mirror <c>EntityRegistry</c> and
/// <c>PackageRegistry</c>. Bodies are never stored — only signatures.
/// </remarks>
public sealed class FunctionRegistry
{

    private readonly Dictionary<string, FunctionDefinition> _byName = new(StringComparer.OrdinalIgnoreCase);

    internal FunctionRegistry() { }

    /// <summary>
    /// Records a signature. Last writer wins, since the parser reaches a
    /// declaration before any subsequent body redeclaration can occur in
    /// well-formed VHDL.
    /// </summary>
    public void Register(FunctionDefinition def)
    {
        if (string.IsNullOrEmpty(def.Name)) return;
        _byName[def.Name] = def;
        // Every subprogram of the name with a body (a body after its declaration replaces it in its region; in another
        // region it is another subprogram, v3.2.7 C8): a call picks among them (break_number of float_pkg has two, C24b).
        if (!def.HasBody) return;
        var list = _overloads.TryGetValue(def.Name, out var known) ? known : _overloads[def.Name] = [];
        int same = list.FindIndex(f => f.GetSignature().Equals(def.GetSignature(), StringComparison.OrdinalIgnoreCase)
                                       && string.Equals(f.Region, def.Region, StringComparison.OrdinalIgnoreCase));
        if (same >= 0) list[same] = def; else list.Add(def);
    }

    private readonly Dictionary<string, List<FunctionDefinition>> _overloads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The subprograms with a body registered under <paramref name="name"/> (its overloads) that <paramref name="from"/>
    /// sees (<see cref="Visibility.Filter"/>); with <paramref name="visible"/> false it sees none and these are all of
    /// them (rule 26). Without <paramref name="from"/>, one per signature, the last registered.
    /// </summary>
    public IReadOnlyList<FunctionDefinition> Overloads(string name, Visibility? from, out bool visible)
    {
        visible = true;
        if (!_overloads.TryGetValue(name, out var list)) return [];
        return from is null ? Visibility.LastPerSignature(list) : from.Filter(list, name, out visible);
    }

    /// <summary>The subprograms with a body of <paramref name="package"/> named <paramref name="name"/> (a selected name <c>work.pkg.p</c>).</summary>
    public IReadOnlyList<FunctionDefinition> OverloadsIn(string package, string name) =>
        _overloads.TryGetValue(name, out var list)
            ? Visibility.LastPerSignature([.. list.Where(f => string.Equals(f.Region, package, StringComparison.OrdinalIgnoreCase))])
            : [];

    /// <summary>Look up a previously-registered signature, or null.</summary>
    public FunctionDefinition? Get(string name)
        => _byName.TryGetValue(name, out var def) ? def : null;

    /// <summary>True iff <paramref name="name"/> is a known function or procedure.</summary>
    public bool IsKnown(string name) => _byName.ContainsKey(name);

    /// <summary>All registered signatures, in insertion order is not guaranteed.</summary>
    public IEnumerable<FunctionDefinition> All => _byName.Values;
}
