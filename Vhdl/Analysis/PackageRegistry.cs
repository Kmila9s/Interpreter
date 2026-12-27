using Parser.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Registry for VHDL package constants and types.
/// Provides storage and lookup for constants defined in packages.
/// v0.15.0: Added to support package constant resolution.
/// </summary>
/// <remarks>
/// <para>This registry supports:</para>
/// <list type="bullet">
/// <item>Package constants (integer, std_logic_vector, etc.)</item>
/// <item>Generic constants with default values</item>
/// <item>Package-level type definitions</item>
/// </list>
/// <para>Common IEEE packages like ieee.numeric_std have pre-defined constants.</para>
/// </remarks>
public class PackageRegistry
{

    private readonly Dictionary<string, PackageDefinition> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Variable> _globalConstants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FunctionDefinition> _globalFunctions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every declaration of each function name (G110: overloads by parameter types), in declaration order.</summary>
    internal OverloadTable OverloadTable { get; } = new();

    /// <summary>
    /// The functions declared with <paramref name="name"/> (more than one when it is overloaded, G110), one per
    /// signature: of two regions that declare the same signature, the last registered (the reading without
    /// visibility, <see cref="Visibility.LastPerSignature"/>; <see cref="Overloads(string, Visibility?, out bool)"/>
    /// reads by visibility).
    /// </summary>
    public IReadOnlyList<FunctionDefinition> Overloads(string name) => OverloadTable.Overloads(name);

    /// <summary>
    /// The functions named <paramref name="name"/> that <paramref name="from"/> sees (<see cref="Visibility.Filter"/>,
    /// v3.2.7 C8); with <paramref name="visible"/> false, it sees none and these are all of them (rule 26). Without
    /// <paramref name="from"/> (a text whose context is not known), <see cref="Overloads(string)"/>.
    /// </summary>
    public IReadOnlyList<FunctionDefinition> Overloads(string name, Visibility? from, out bool visible) =>
        OverloadTable.Overloads(name, from, out visible);

    /// <summary>The function <paramref name="name"/> as <paramref name="from"/> sees it: the last of <see cref="Overloads(string, Visibility?, out bool)"/>.</summary>
    public FunctionDefinition? GetFunction(string name, Visibility? from)
    {
        if (from is null) return GetFunction(name);
        var seen = Overloads(name, from, out bool visible);
        return !visible ? GetFunction(name) : seen.Count == 0 ? null : seen[^1];
    }

    /// <summary>
    /// The functions of <paramref name="package"/> named <paramref name="name"/>: a selected name (<c>work.pkg.f</c>,
    /// <c>pkg.f</c>) names them whatever the <c>use</c> clauses say.
    /// </summary>
    public IReadOnlyList<FunctionDefinition> OverloadsIn(string package, string name) => OverloadTable.OverloadsIn(package, name);

    /// <summary>
    /// The declaration of <paramref name="name"/> that <paramref name="from"/> sees among the packages that declare it
    /// (<paramref name="declares"/>: package → its declaration or null): the nearest, and of two packages <c>use</c>
    /// clauses make visible, the one named last. Null when no package it sees declares it (<paramref name="visible"/>
    /// false when one it does not see does), and when its context is not known and only packages declare it: then the
    /// reading without visibility decides, as before C8.
    /// </summary>
    private T? Visible<T>(string name, Visibility from, Func<PackageDefinition, T?> declares, out bool visible) where T : class
    {
        T? best = null;
        int bestRank = int.MaxValue, bestUse = -1;
        bool any = false;
        foreach (var pkg in _packages.Values)
        {
            if (declares(pkg) is not { } found) continue;
            any = true;
            int rank = from.Sees(pkg.Name, name);
            if (rank < 0) continue;
            int use = rank == from.UseRank ? LastUse(from, pkg.Name) : -1;
            if (rank < bestRank || rank == bestRank && use > bestUse) { best = found; bestRank = rank; bestUse = use; }
        }
        visible = best is not null || !any;
        return !from.KnowsContext && bestRank >= from.UseRank ? null : best;
    }

    private static int LastUse(Visibility from, string package)
    {
        for (int i = from.Uses.Count - 1; i >= 0; i--)
            if (from.Uses[i].Package.Equals(package, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>
    /// The constant <paramref name="name"/> as <paramref name="from"/> sees it (<see cref="Visible"/>); when no package it
    /// sees declares it, <see cref="GetConstant(string)"/>, with <paramref name="visible"/> false when a package declares
    /// it (rule 26).
    /// </summary>
    public Variable? GetConstant(string name, Visibility? from, out bool visible)
    {
        visible = true;
        if (from is null) return GetConstant(name);
        return Visible(name, from, p => p.Constants.Find(name), out visible)
            ?? GetConstant(name);
    }

    /// <summary>
    /// The type <paramref name="name"/> of a package as <paramref name="from"/> sees it (<see cref="Visible"/>); when no
    /// package it sees declares it, <see cref="PackageType(string)"/>, with <paramref name="visible"/> false when a
    /// package declares it (rule 26).
    /// </summary>
    public TypeDefinition? PackageType(string name, Visibility? from, out bool visible)
    {
        visible = true;
        if (from is null || string.IsNullOrWhiteSpace(name)) return PackageType(name);
        return Visible(name, from, p => p.Types.TryGet(name, out var t) ? t : null, out visible) ?? PackageType(name);
    }

    /// <summary>
    /// True when a package declares the scalar subtype <paramref name="name"/> (<see cref="PackageDefinition.ScalarSubtypes"/>)
    /// but none that <paramref name="from"/> sees does (v3.3.1 H, C8: GHDL says «no declaration for»; rule 26: it runs).
    /// </summary>
    public bool ScalarSubtypeNotVisible(string name, Visibility? from)
    {
        if (from is null || string.IsNullOrWhiteSpace(name)) return false;
        Visible(name, from, p => p.ScalarSubtypes.Contains(name) ? p.Name : null, out bool visible);
        return !visible;
    }

    /// <summary>A type of the design, else of a package as <paramref name="from"/> sees it (<see cref="PackageType(string, Visibility?, out bool)"/>).</summary>
    public TypeDefinition? LookupType(string name, Visibility? from) =>
        _designTypes.TryGetValue(name, out var t) ? t : PackageType(name, from, out _);

    /// <summary>The type <paramref name="name"/> of <paramref name="package"/> (a selected name <c>work.pkg.t</c>), or null.</summary>
    public TypeDefinition? TypeIn(string package, string name) =>
        GetPackage(package) is { } p && p.Types.TryGet(name, out var t) ? t : null;

    /// <summary>The regions that declare <paramref name="name"/> (packages; for a subprogram, also a subprogram's own region), for a notice.</summary>
    public IEnumerable<string?> RegionsDeclaring(string name) =>
        _packages.Values.Where(p => p.Types.TryGet(name, out _) || p.ScalarSubtypes.Contains(name) || p.Constants.Find(name) is not null)
            .Select(p => (string?)p.Name)
            .Concat(OverloadTable.All(name).Select(f => f.Region));

    /// <summary>
    /// v1.17.0 (P3): every identifier that appears in a declaration position in
    /// the source under analysis (signals, constants, variables, ports, generics,
    /// subprogram names and their parameters, types/subtypes, aliases, components,
    /// loop variables, record fields, enum literals). Populated up-front by
    /// <see cref="RegisterDeclaredNamesFromSource"/>. The undeclared-identifier
    /// check consults this so it rejects only names that are declared NOWHERE in
    /// the source (matching GHDL's "no declaration for X"), not names that Kmila's
    /// scope-builder merely failed to evaluate into the live Variable set (e.g. a
    /// local constant whose initializer references a generic).
    /// </summary>
    private readonly HashSet<string> _declaredNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How <c>std_logic_vector</c> operands read as numbers in arithmetic and
    /// relational operators: the package the design's <c>use</c> clauses make
    /// visible — <c>std_logic_signed</c> (signed), <c>std_logic_unsigned</c> /
    /// <c>numeric_std_unsigned</c> (unsigned, also the default). <c>signed</c> and
    /// <c>unsigned</c> operands always follow their own type.
    /// </summary>
    public Signedness VectorArithmetic { get; private set; } = Signedness.Unsigned;

    /// <summary>Types declared in the design's architectures and subprograms (by name), for <c>T'range</c> in any body.</summary>
    private readonly Dictionary<string, TypeDefinition> _designTypes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Records a type declared in the design (an architecture's or a subprogram's declarative part).</summary>
    public void RegisterDesignType(TypeDefinition type) => _designTypes.TryAdd(type.Name, type);

    /// <summary>A type of the design or of a package by name, or null.</summary>
    public TypeDefinition? LookupType(string name) =>
        _designTypes.TryGetValue(name, out var t) ? t : PackageType(name);

    /// <summary>A type (or subtype) declared in any registered package, by name (case ignored); null when none declares it.</summary>
    public TypeDefinition? PackageType(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        foreach (var pkg in Packages.Values)
            if (pkg.Types.TryGet(name, out var def) && def != null)
                return def;
        return null;
    }

    /// <summary>Instance prefix (<c>u1__</c>; empty for the top) → vector arithmetic of the unit inlined there.</summary>
    private readonly Dictionary<string, Signedness> _unitArithmetic = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The numeric package the <c>use</c> clauses of <paramref name="context"/> make
    /// visible for std_logic_vector — the last one written, as a context clause
    /// applies to the unit right after it — or null when there is none.
    /// </summary>
    public static Signedness? ArithmeticOf(string context)
    {
        var matches = System.Text.RegularExpressions.Regex.Matches(VhdlText.StripLineComments(context ?? string.Empty),
            @"\buse\s+ieee\s*\.\s*(std_logic_signed|std_logic_unsigned|numeric_std_unsigned|numeric_bit_unsigned)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (matches.Count == 0) return null;
        return matches[^1].Groups[1].Value.Equals("std_logic_signed", StringComparison.OrdinalIgnoreCase)
            ? Signedness.Signed : Signedness.Unsigned;
    }

    /// <summary>Records the numeric package of a design source's <c>use</c> clauses as the default (<see cref="VectorArithmetic"/>).</summary>
    public void RegisterContextClauses(string source)
    {
        if (ArithmeticOf(source) is { } s) VectorArithmetic = s;
        if (System.Text.RegularExpressions.Regex.IsMatch(VhdlText.StripLineComments(source ?? string.Empty),
                @"\buse\s+ieee\s*\.\s*numeric_bit\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            NumericIsBit = true;
    }

    /// <summary>
    /// True when the design uses <c>ieee.numeric_bit</c> (C24a): its <c>unsigned</c> and <c>signed</c> are
    /// arrays of <c>bit</c>, so an object of those types without an initial value starts at <c>'0'</c>.
    /// </summary>
    public bool NumericIsBit { get; private set; }

    /// <summary>
    /// Records the context clause <paramref name="context"/> of the unit an elaboration inlines under
    /// <paramref name="prefix"/> (empty for the top): its vector arithmetic and the packages it makes visible
    /// (<see cref="InlinedUses"/>).
    /// </summary>
    public void RegisterUnitContext(string prefix, string context)
    {
        _unitArithmetic[prefix] = ArithmeticOf(context) ?? Signedness.Unsigned;
        var distinct = _unitArithmetic.Values.Distinct().ToList();
        _uniformArithmetic = distinct.Count == 1 ? distinct[0] : null;
        InlinedUses = (InlinedUses ?? Visibility.OfContext(null)).Then(context);
    }

    /// <summary>
    /// The <c>use</c> clauses of every unit an elaboration inlined (v3.2.7 C8): the flattened text keeps only its top's
    /// context clause, and an inlined unit's text sees its own; null when nothing was inlined.
    /// </summary>
    public Visibility? InlinedUses { get; private set; }

    /// <summary>The vector arithmetic of every registered unit when they all agree (the usual case), else null.</summary>
    private Signedness? _uniformArithmetic;

    /// <summary>
    /// How a std_logic_vector object named <paramref name="name"/> reads as a number:
    /// the package of the unit it belongs to (longest instance prefix), else the default.
    /// </summary>
    public Signedness ArithmeticFor(string? name)
    {
        // Usual designs use one package everywhere: no prefix walk.
        if (_unitArithmetic.Count == 0) return VectorArithmetic;
        if (_uniformArithmetic is { } uniform) return uniform;
        string best = string.Empty;
        Signedness? found = null;
        foreach (var (prefix, s) in _unitArithmetic)
            if ((name ?? string.Empty).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && prefix.Length >= best.Length)
            {
                best = prefix;
                found = s;
            }
        return found ?? VectorArithmetic;
    }

    /// <summary>
    /// Gets all registered packages.
    /// </summary>
    public IReadOnlyDictionary<string, PackageDefinition> Packages => _packages;

    /// <summary>
    /// Gets all global constants from all packages.
    /// </summary>
    public IReadOnlyDictionary<string, Variable> GlobalConstants => _globalConstants;

    /// <summary>
    /// Gets all global functions from all packages.
    /// </summary>
    public IReadOnlyDictionary<string, FunctionDefinition> GlobalFunctions => _globalFunctions;

    /// <summary>
    /// Registers a new package.
    /// </summary>
    /// <param name="package">The package definition to register.</param>
    public void RegisterPackage(PackageDefinition package)
    {
        _packages[package.Name] = package;

        // Add all constants to global constants
        foreach (var constant in package.Constants)
        {
            _globalConstants[constant.Name] = constant;
        }

#if DEBUG
        Console.WriteLine($"[PackageRegistry] Registered package: {package.Name} with {package.Constants.Count} constants");
#endif
    }

    /// <summary>
    /// Attempts to register a package without throwing on duplicates.
    /// </summary>
    /// <param name="package">The package definition to register.</param>
    /// <returns>True if registered successfully.</returns>
    public bool TryRegisterPackage(PackageDefinition package)
    {
        if (_packages.ContainsKey(package.Name))
            return false;

        RegisterPackage(package);
        return true;
    }

    /// <summary>
    /// Registers a single constant (useful for test constants or ad-hoc definitions).
    /// </summary>
    /// <param name="constant">The constant variable to register.</param>
    /// <param name="packageName">Optional package name to associate with.</param>
    public void RegisterConstant(Variable constant, string packageName = "global")
    {
        _globalConstants[constant.Name] = constant;

        if (!_packages.ContainsKey(packageName))
        {
            _packages[packageName] = new PackageDefinition { Name = packageName };
        }
        _packages[packageName].Constants.Add(constant);

#if DEBUG
        Console.WriteLine($"[PackageRegistry] Registered constant: {constant.Name} = {constant.Value} in package {packageName}");
#endif
    }

    /// <summary>Registers a function in its region (<see cref="FunctionDefinition.Region"/>) and by name.</summary>
    /// <param name="function">The function definition to register.</param>
    public void RegisterFunction(FunctionDefinition function)
    {
        _globalFunctions[function.Name] = function;
        // Its region (v3.2.7 C8): its package, a subprogram's region inside a package (`pkg.f`: visible only in `f`), or
        // the design's declarations outside packages. A later declaration of the same signature in the same region (a
        // body after its declaration) replaces it; in another region it is another function (`c4.next_value` and
        // `c8.next_value`, a `">"` nested in float_pkg's Nextafter and float_pkg's own).
        function.Region ??= Visibility.Global;
        string packageName = function.Region.Split('.')[0];
        OverloadTable.Add(function);

        if (!_packages.ContainsKey(packageName))
        {
            _packages[packageName] = new PackageDefinition { Name = packageName };
        }
        _packages[packageName].RegisterFunction(function);

#if DEBUG
        Console.WriteLine($"[PackageRegistry] Registered function: {function.Name} in package {packageName}");
#endif
    }

    /// <summary>
    /// Checks if a function exists.
    /// </summary>
    /// <param name="functionName">The function name to check.</param>
    /// <returns>True if the function is registered.</returns>
    public bool ContainsFunction(string functionName) => _globalFunctions.ContainsKey(functionName);

    /// <summary>
    /// Gets a function by name.
    /// </summary>
    /// <param name="functionName">The function name to look up.</param>
    /// <returns>The function definition, or null if not found.</returns>
    public FunctionDefinition? GetFunction(string functionName)
    {
        return _globalFunctions.TryGetValue(functionName, out var func) ? func : null;
    }

    /// <summary>
    /// Attempts to get a function by name.
    /// </summary>
    /// <param name="functionName">The function name to look up.</param>
    /// <param name="function">The function definition if found.</param>
    /// <returns>True if the function was found.</returns>
    public bool TryGetFunction(string functionName, out FunctionDefinition? function)
    {
        return _globalFunctions.TryGetValue(functionName, out function);
    }

    /// <summary>
    /// Checks if a constant exists.
    /// </summary>
    /// <param name="constantName">The constant name to check.</param>
    /// <returns>True if the constant is registered.</returns>
    public bool ContainsConstant(string constantName) => _globalConstants.ContainsKey(constantName);

    /// <summary>
    /// Gets a constant by name.
    /// </summary>
    /// <param name="constantName">The constant name to look up.</param>
    /// <returns>The constant variable, or null if not found.</returns>
    public Variable? GetConstant(string constantName)
    {
        return _globalConstants.TryGetValue(constantName, out var constant) ? constant : null;
    }

    /// <summary>
    /// The constant named by a selected name (<c>work.pkg.c</c>, <c>pkg.c</c>):
    /// <paramref name="constantName"/> declared in package <paramref name="packageName"/>, or null.
    /// </summary>
    public Variable? GetConstant(string packageName, string constantName) =>
        GetPackage(packageName)?.Constants.Find(constantName);

    /// <summary>
    /// Attempts to get a constant by name.
    /// </summary>
    /// <param name="constantName">The constant name to look up.</param>
    /// <param name="constant">The constant variable if found.</param>
    /// <returns>True if the constant was found.</returns>
    public bool TryGetConstant(string constantName, out Variable? constant)
    {
        return _globalConstants.TryGetValue(constantName, out constant);
    }

    /// <summary>
    /// Gets the value of a constant.
    /// </summary>
    /// <param name="constantName">The constant name.</param>
    /// <returns>The constant value, or null if not found.</returns>
    public object? GetConstantValue(string constantName)
    {
        return _globalConstants.TryGetValue(constantName, out var constant) ? constant.Value : null;
    }

    /// <summary>
    /// Checks if a package exists.
    /// </summary>
    /// <param name="packageName">The package name to check.</param>
    /// <returns>True if the package is registered.</returns>
    public bool ContainsPackage(string packageName) => _packages.ContainsKey(packageName);

    /// <summary>
    /// Gets a package by name.
    /// </summary>
    /// <param name="packageName">The package name to look up.</param>
    /// <returns>The package definition, or null if not found.</returns>
    public PackageDefinition? GetPackage(string packageName)
    {
        return _packages.TryGetValue(packageName, out var package) ? package : null;
    }

    /// <summary>
    /// v1.17.0 (P3): true when <paramref name="name"/> was seen in a declaration
    /// position in the analysed source. See <see cref="_declaredNames"/>.
    /// </summary>
    public bool IsDeclaredName(string name) =>
        !string.IsNullOrEmpty(name) && _declaredNames.Contains(name);

    /// <summary>
    /// v1.17.0 (P3): scan one source file's text for declaration positions and
    /// record every declared identifier in <see cref="_declaredNames"/>. The scan
    /// is deliberately generous — it collects any identifier that follows a
    /// declaration keyword (<c>signal/constant/variable/type/subtype/function/
    /// procedure/component/entity/architecture/alias/file/for</c>) or sits
    /// immediately before a <c>:</c> (ports, generics, parameters, record fields,
    /// labels) or inside an enum <c>type … is ( … )</c> list. Over-collecting is
    /// safe here: it can only suppress a rejection, never create one, so a
    /// genuinely-undeclared identifier (which appears in no declaration position)
    /// is still caught.
    /// </summary>
    // Identifier(s) before a ':' that is not ':='. It reads whole sources (the IEEE packages too), so it is compiled; it backtracks
    // quadratically inside a long run of word characters, so it runs under RegexLimits.
    private static readonly System.Text.RegularExpressions.Regex DeclaredNamesRe = new(
        @"([A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*:(?!=)",
        System.Text.RegularExpressions.RegexOptions.Compiled, RegexLimits.Timeout);

    public void RegisterDeclaredNamesFromSource(string source)
    {
        if (string.IsNullOrEmpty(source)) return;

        void Add(string n)
        {
            if (!string.IsNullOrWhiteSpace(n)) _declaredNames.Add(n.Trim());
        }

        // identifier(s) before a ':' that is NOT ':=' — ports, generics,
        // parameters, signals/constants/variables, record fields, labels.
        foreach (System.Text.RegularExpressions.Match m in DeclaredNamesRe.Matches(source))
        {
            foreach (var part in m.Groups[1].Value.Split(','))
                Add(part);
        }

        // identifier directly following a declaration keyword.
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(
                     source,
                     @"\b(?:signal|constant|variable|file|alias|type|subtype|component|entity|architecture|function|procedure|package|for)\s+([A-Za-z_]\w*)",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            Add(m.Groups[1].Value);
        }

        // enum literals: `type NAME is ( a, b, c )`.
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(
                     source,
                     @"\btype\s+[A-Za-z_]\w*\s+is\s*\(([^)]*)\)",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            foreach (var part in m.Groups[1].Value.Split(','))
                Add(part);
        }
    }

    /// <summary>
    /// Gets a summary of all registered packages and constants.
    /// </summary>
    public string GetSummary()
    {
        if (_packages.Count == 0)
            return "No packages registered.";

        var lines = new List<string> { $"Packages ({_packages.Count}):" };
        foreach (var pkg in _packages.Values)
        {
            lines.Add($"  - {pkg.Name}: {pkg.Constants.Count} constants");
            foreach (var constant in pkg.Constants)
            {
                lines.Add($"      {constant.Name} = {constant.Value}");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>
/// Represents a VHDL package definition.
/// </summary>
public class PackageDefinition
{
    /// <summary>
    /// Gets or sets the package name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets the constants defined in this package.
    /// </summary>
    public List<Variable> Constants { get; } = new();

    /// <summary>
    /// Gets the types defined in this package.
    /// </summary>
    public TypeRegistry Types { get; } = new();

    /// <summary>
    /// The scalar subtypes this package declares (<c>subtype small is integer range 0 to 15;</c>), by name only (v3.3.1 H,
    /// C8): an object of one reads as its base type, as before; the name is kept so a unit that uses it without seeing the
    /// package is told so, like GHDL.
    /// </summary>
    public HashSet<string> ScalarSubtypes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the function names defined in this package (for backwards compatibility).
    /// </summary>
    public List<string> FunctionNames { get; } = new();

    /// <summary>
    /// Gets the function definitions in this package.
    /// </summary>
    public Dictionary<string, FunctionDefinition> Functions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Registers a function definition.
    /// </summary>
    /// <param name="function">The function definition to register.</param>
    public void RegisterFunction(FunctionDefinition function)
    {
        function.PackageName = Name;
        Functions[function.Name] = function;
        if (!FunctionNames.Contains(function.Name, StringComparer.OrdinalIgnoreCase))
        {
            FunctionNames.Add(function.Name);
        }
    }

    /// <summary>
    /// Gets a function by name.
    /// </summary>
    /// <param name="name">The function name.</param>
    /// <returns>The function definition or null if not found.</returns>
    public FunctionDefinition? GetFunction(string name)
    {
        return Functions.TryGetValue(name, out var func) ? func : null;
    }

    /// <summary>
    /// Returns a string representation of the package.
    /// </summary>
    public override string ToString() => $"Package '{Name}': {Constants.Count} constants, {Functions.Count} functions, {Types.Count} types";
}
