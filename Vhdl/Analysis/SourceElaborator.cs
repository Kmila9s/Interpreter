using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Parser.Models;
using Interpreter.Engine;
using Interpreter.Ir;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Source-level elaboration of a VHDL design hierarchy. Inlines every component
/// instance under the top unit so the simulator — which doesn't execute child
/// architectures at run time — sees one flat entity that mirrors the modular
/// design's behaviour. The user's files are never modified; the flattened text
/// is handed to the parser.
/// </summary>
/// <remarks>
/// <para>The design units come from <see cref="DesignLibrary"/> (files analysed
/// in <see cref="SourceOrder"/>): each instance is bound by its explicit
/// <c>(arch)</c>, a configuration declaration, a configuration specification, or
/// by default to the entity of the same name and its last analysed architecture
/// (G18–G20). Port-map associations rename child ports to alias signals wired to
/// the parent's actuals; child signals are prefixed with the instance path.
/// Generate statements holding instances or local declarations are unrolled
/// first (<see cref="GenerateUnroller"/>, G57).</para>
/// </remarks>
public sealed partial class SourceElaborator
{
    // ---------- Public entry points ----------

    /// <summary>
    /// Elaborates the unit <paramref name="entry"/> (an entity, or a configuration
    /// of one) of the design in <paramref name="files"/> (analysis order) into one
    /// flattened source.
    /// </summary>
    /// <returns>The flattened source, or null when the parser can take the top's
    /// own file as is (no instance or generate to elaborate, the selected
    /// architecture in the entity's file, no configuration) or the unit is unknown.</returns>
    /// <exception cref="ParserException">A named architecture, configuration or binding cannot be resolved.</exception>
    public static string? ElaborateOrNull(DesignContext design, IReadOnlyList<string> files, string entry)
    {
        var lib = DesignLibrary.Scan(design, files);
        if (lib.ResolveTop(entry) is not var (top, block)) return null;
        var arch = DesignLibrary.SelectArchitecture(top, block?.Architecture);
        if (arch == null) return null;
        if (block == null && arch.File == top.File
            && !VhdlUnitText.HasComponentInstance(arch.Body, lib.UnitNamed(arch)) && !GenerateUnroller.NeedsUnroll(arch.Body))
            return null;

        var generics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ExtractGenericDefaults(generics, top.EntityText);
        design.Packages.RegisterUnitContext(string.Empty, top.Context + "\n" + arch.Context);
        var (decl, body, _) = Inline(design, arch, block, lib, generics, path: [], pathPrefix: string.Empty);

        var sb = new StringBuilder();
        // Library / use clauses (and packages) of the top's files; children's
        // clauses are covered by the top's preamble for the designs we target.
        sb.Append(top.Header);
        if (arch.File != top.File) sb.Append('\n').Append(arch.Header);
        sb.Append('\n');
        sb.Append(top.EntityText);
        sb.Append('\n');
        sb.AppendLine(CultureInfo.InvariantCulture, $"architecture {arch.Name} of {top.Name} is");
        sb.Append(decl);
        sb.AppendLine();
        sb.AppendLine("begin");
        sb.Append(body);
        sb.AppendLine();
        sb.AppendLine("end architecture;");
        return sb.ToString();
    }

    /// <summary>
    /// The entity a top unit name designates: the entity itself, or the entity a
    /// configuration <paramref name="entry"/> configures (G20); null when the design
    /// has neither.
    /// </summary>
    public static string? ResolveEntityName(DesignContext design, IReadOnlyList<string> files, string entry) =>
        DesignLibrary.Scan(design, files).ResolveTop(entry)?.Entity.Name;

    /// <summary>
    /// The notices of the design units of <paramref name="files"/> (C13: a binding indication GHDL
    /// rejects), each with its file and line. The library is read once per load: the elaboration and
    /// the top resolution reuse it (<see cref="DesignLibrary.Scan"/>).
    /// </summary>
    public static IReadOnlyList<SkipDiagnostic> DesignUnitNotices(DesignContext design, IReadOnlyList<string> files) => DesignLibrary.Scan(design, files).Notices;

    /// <summary>
    /// Design units of other files that <paramref name="source"/> needs to parse on
    /// its own (G21): the entity declarations of architectures it holds whose entity
    /// lives elsewhere, and the selected architecture of each entity it declares
    /// without one.
    /// </summary>
    public static (IReadOnlyList<string> Entities, IReadOnlyList<string> Architectures) CompanionUnits(
        DesignContext design, IReadOnlyList<string> files, string source)
    {
        var own = DesignLibrary.FromSources(design.Diagnostics, [("<source>", source)]);
        var foreignEntities = own.ForeignEntities.ToList();
        var bareEntities = own.Entities.Values.Where(e => e.Architectures.Count == 0).Select(e => e.Name).ToList();
        if (foreignEntities.Count == 0 && bareEntities.Count == 0) return ([], []);   // the common case: no scan

        var lib = DesignLibrary.Scan(design, files);
        var entities = foreignEntities.Where(lib.Entities.ContainsKey).Select(n => lib.Entities[n].EntityText).ToList();
        var architectures = new List<string>();
        foreach (var name in bareEntities)
            if (lib.Entities.TryGetValue(name, out var rec) && DesignLibrary.SelectArchitecture(rec, null) is { } a)
                architectures.Add(a.Text);
        return (entities, architectures);
    }

    private static readonly Regex ConstantValueRe = new(
        @"\bconstant\s+(?<names>[\w,\s]+?)\s*:[^:;]*:=\s*(?<value>[^;]+);", RegexOptions.IgnoreCase);

    /// <summary>
    /// Resolves names in generate ranges/conditions: <paramref name="generics"/>,
    /// then the constants <paramref name="decl"/> declares, then package constants.
    /// </summary>
    private static Func<string, string?> Lookup(PackageRegistry packages, string decl, IReadOnlyDictionary<string, string> generics)
    {
        var constants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ConstantValueRe.Matches(decl))
            foreach (var n in m.Groups["names"].Value.Split(','))
                constants[n.Trim()] = m.Groups["value"].Value.Trim();
        return name => generics.TryGetValue(name, out var g) ? g
            : constants.TryGetValue(name, out var c) ? c
            : packages.GetConstant(name)?.Value?.ToString();
    }

    // ---------- Inlining ----------

    // A hierarchy ends where an architecture comes back with the same generics on its own path (an instantiation that recurses
    // for ever, v3.3.3 N6); this cap only guards against a design too deep to be meant (GHDL has none).
    private const int MaxElaborationDepth = 256;

    /// <summary>What an instance elaborates to: the entity, its architecture and the block configuration that applies inside it.</summary>
    private sealed record Resolved(EntityRecord Entity, ArchRecord Arch, BlockConfig? Block, Binding? Binding = null);

    /// <summary>
    /// Binds instance <paramref name="im"/>; null when it is left as written (unknown
    /// unit) or bound to <c>open</c> (<paramref name="open"/>).
    /// </summary>
    private static Resolved? Resolve(Match im, BlockConfig specs, BlockConfig? config, DesignLibrary lib, out bool open)
    {
        open = false;
        string label = im.Groups["label"].Value, name = im.Groups["ent"].Value;
        string kind = im.Groups["kind"].Value.ToLowerInvariant();
        string? archName = im.Groups["arch"].Success ? im.Groups["arch"].Value : null;
        BlockConfig? block = null;
        Binding? binding = null;
        string entityName = name;

        if (kind == "configuration")
        {
            if (!lib.TryConfiguration(name, out var configured, out var root)) return null;
            (entityName, archName, block) = (configured.Name, root.Architecture, root);
        }
        else if (kind != "entity")
        {
            var cc = config?.Find(label, name) ?? specs.Find(label, name);
            binding = cc?.Binding;
            if (cc?.Binding is { Open: true }) { open = true; return null; }
            if (cc?.Binding?.Configuration is { } cfgName)
            {
                if (!lib.TryConfiguration(cfgName, out var configured, out var root)) return null;
                (entityName, archName, block) = (configured.Name, root.Architecture, cc.Nested ?? root);
            }
            else
            {
                entityName = cc?.Binding?.Entity ?? name;
                archName = cc?.Binding?.Architecture;
                block = cc?.Nested;
            }
        }
        if (!lib.Entities.TryGetValue(entityName, out var entity))
        {
            // An entity instantiation names its unit: missing is an error (GHDL: unit not
            // found), never a silently empty instance. An unbound component stays open.
            if (kind == "entity")
                throw new ParserException($"entity \"{entityName}\" of instance \"{label}\" not found in library \"work\"", 0, 0, label);
            return null;
        }
        var arch = DesignLibrary.SelectArchitecture(entity, archName ?? block?.Architecture);
        // An entity it binds to (named, or a component's default binding) without the architecture: GHDL rejects it when it
        // elaborates («no architecture in library for entity», v3.3.2 E); before, a component instance stayed open in silence.
        if (arch == null)
            throw new ParserException($"entity \"{entityName}\" of instance \"{label}\" has no architecture{(archName is null ? "" : $" \"{archName}\"")}" +
                (kind == "entity" ? "" : " (GHDL: no architecture in library for entity)"), 0, 0, label);
        return arch == null ? null : new Resolved(entity, arch, block, binding);
    }

    /// <summary>
    /// Flattens one architecture (<paramref name="arch"/>, with its configuration
    /// specifications): unrolls its generates, then inlines every instance — recursively, so a child
    /// with further instances arrives already flattened (three-level
    /// <c>tb → dut → sub</c>, audit F-G-06). Returns the declarative part, the body
    /// and the local names the generate unrolling added (unprefixed by the caller's
    /// instance path yet). Marker comments locate every copied piece in its file (G82).
    /// </summary>
    private static (string Decl, string Body, List<string> NewLocals) Inline(
        DesignContext design, ArchRecord arch, BlockConfig? config,
        DesignLibrary lib, IReadOnlyDictionary<string, string> generics, IReadOnlyList<string> path, string pathPrefix)
    {
        string decl = arch.DeclPart, body = arch.Body;
        // This architecture with these generics: met again on its own path, its instances would repeat for ever.
        string key = $"{arch.Order}|{string.Join(",", generics.OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}={g.Value}"))}";
        bool cycle = path.Contains(key);
        if (cycle || path.Count > MaxElaborationDepth)
        {
            string instance = design.Scopes.Place(pathPrefix + "x", []).PathText;   // as GHDL names it: g(3) for a for-generate copy
            // A design diagnostic (shown with the unit's notices), not a line on stderr nobody sees (rule 25).
            design.Diagnostics.AddWarning("ELAB-DEPTH", arch.Name,
                (cycle
                    ? $"the instance \"{instance}\" of architecture {arch.Name} instantiates it again with the same generics, so " +
                      "the hierarchy would never end; give it a generic that ends the recursion"
                    : $"the instance \"{instance}\" (architecture {arch.Name}) is {path.Count} instances deep, more than the " +
                      $"{MaxElaborationDepth} Kmila elaborates") +
                ": its own instances stay unresolved", arch.BodyLine, arch.File);
            return (decl, body, []);
        }
        path = [.. path, key];

        var specs = arch.Specs;
        var isUnit = lib.UnitNamed(arch);   // `u : leaf;` without a port map is an instance of a component or entity (v3.3.2 D H5)
        var unrolled = GenerateUnroller.Unroll(decl, body, Lookup(design.Packages, decl, generics));
        foreach (var copy in unrolled.Copies) design.Scopes.RegisterCopy(pathPrefix + copy.Prefix, copy.Block, copy.Names);   // v3.3.2 B
        // Statement lines map back to the file only while the text is the file's: an
        // unrolled generate repeats its statements, so its body gets no origin (G82); a
        // block's renamed names keep every line where it was (v3.3.2 C).
        bool linesExact = unrolled.LinesKept;
        decl = unrolled.Decl;
        body = unrolled.Body;
        var bodyLines = new DesignLibrary.LineIndex(body, arch.BodyLine);
        string MarkerAt(int offset) => linesExact ? ElaborationLineMap.Marker(arch.File, bodyLines.LineOf(offset)) : ElaborationLineMap.Unknown;
        string PinnedAt(int offset) => linesExact ? ElaborationLineMap.Pinned(arch.File, bodyLines.LineOf(offset)) : ElaborationLineMap.Unknown;

        var declSb = new StringBuilder(ElaborationLineMap.Marker(arch.File, arch.DeclLine)).Append('\n').Append(decl);
        var bodySb = new StringBuilder(MarkerAt(0)).Append('\n');
        // Type declarations already in the flattened declarative part (name → text).
        var emittedTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, text, _, _) in TypeDeclarations(decl))
            emittedTypes.TryAdd(name, text);

        int cursor = 0;
        // An error about an instance (unit not found, a port it cannot connect) cites the instance's
        // line in its file (regla 25), not position 0.
        Match? current = null;
        try
        {
            foreach (Match im in VhdlUnitText.InstanceRe.Matches(body))
            {
                // Each level may instantiate the next several times: the copies grow exponentially with no level too deep,
                // so the load stops at its host's cut here, once per instance.
                design.ThrowIfCancellationRequested();
                current = im;
                bodySb.Append(body, cursor, im.Index - cursor);
                cursor = im.Index + im.Length;
                // The instance's port connections and alias declarations are all its line.
                string instanceMarker = PinnedAt(im.Index);

                string label = im.Groups["label"].Value;
                string entName = im.Groups["ent"].Value;
                string portMapRaw = im.Groups["pmap"].Value;
                string genericMapRaw = im.Groups["gmap"].Success ? im.Groups["gmap"].Value : string.Empty;

                // Labelled concurrent statements the instance regex misreads, and a declaration without a port map
                // (`variable sent : boolean;`) that is not an instance.
                if (!VhdlUnitText.IsInstance(im, isUnit)) { bodySb.Append(im.Value); continue; }

                var resolved = Resolve(im, specs, config, lib, out bool open);
                if (open)
                {
                    bodySb.AppendLine(CultureInfo.InvariantCulture, $"  -- {label} : {entName} bound to open (not elaborated)");
                    bodySb.AppendLine(MarkerAt(cursor));
                    continue;
                }
                // Unknown unit: left as written, so the parser reports it.
                if (resolved == null) { bodySb.Append(im.Value); continue; }
                var (child, childArch, childBlock, binding) = resolved;
                // A binding with its own maps (G80): entity ⇐ component ⇐ actual.
                if (binding?.PortMap is { } bindingPorts) portMapRaw = ComposeMap(bindingPorts, portMapRaw);
                if (binding?.GenericMap is { } bindingGenerics) genericMapRaw = ComposeMap(bindingGenerics, genericMapRaw, substitute: true);

                // For each port, allocate an alias signal in the parent's decl section.
                // The inlined body references the alias rather than the mapped
                // expression directly, which keeps sensitivity lists, subscript LHS
                // targets and concurrent assignments valid — even when the parent maps
                // a slice or a literal to a child port. `in` aliases are driven from the
                // actual, `out` aliases drive it.
                var rename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var portMappings = BuildPortMappings(child.Ports, portMapRaw);
                var portInfo = ExtractPortInfo(child.EntityText);

                // F-G-06 sibling-collision fix: the caller's path prefix composes into
                // the alias prefix (`u1__u_scan__foo` / `u2__u_scan__foo`).
                string aliasPrefix = $"{pathPrefix}{label}__";
                // The numeric package the child's own context clause selects (std_logic_signed…).
                design.Packages.RegisterUnitContext(aliasPrefix, child.Context + "\n" + childArch.Context);
                // A formal written with selectors (`p.lo => a`, `v(0) => b`) renames
                // and declares its base port once; each association wires its part.
                // An input left `open` or not associated takes its default (LRM 6.5.6.3): its
                // alias is declared with the default and has no driver; an output left
                // `open` gets its own alias too, so it never drives a parent signal of
                // the same name.
                portMappings.RemoveAll(kv => kv.Value.Equals("open", StringComparison.OrdinalIgnoreCase));
                // A conversion function on an output's formal (`to_slv(y) => bus`, C15) converts the
                // value the port drives; a type-mark conversion keeps the bits.
                var formalConversions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                portMappings = portMappings.Select(kv => WithoutTypeConversions(kv, portInfo, label, formalConversions)).ToList();
                var associated = portMappings.Select(kv => FormalBase(kv.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var unassociated = portInfo.Where(p => !associated.Contains(p.Key))
                    .Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                // An `inout` formal is its actual (G53): the child reads the resolved
                // value and its drivers join the actual's, with no copy in either
                // direction (two copies of a resolved signal would latch each other).
                // Whole formals → their actual text (`a => x`; `a(0) => x` is a partial association).
                var actualOf = portMappings.Where(kv => string.Equals(kv.Key, FormalBase(kv.Key), StringComparison.OrdinalIgnoreCase))
                    .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Value.Trim(), StringComparer.OrdinalIgnoreCase);
                var inoutActuals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var inoutParts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in portMappings)
                {
                    if (!portInfo.TryGetValue(FormalBase(kv.Key), out var pi) || !pi.IsInout) continue;
                    if (!string.Equals(kv.Key, FormalBase(kv.Key), StringComparison.OrdinalIgnoreCase))
                        throw new ParserException($"inout port \"{kv.Key}\" of {label}: a part of an inout formal associated on its own is not supported yet; associate the whole port", 0, 0);
                    // A part of a signal (`bus => data(7 downto 4)`, C14 = G104): the formal is an alias of
                    // that part (G138), with the formal's own indices; the child reads and drives the part.
                    if (StaticPartRe().IsMatch(kv.Value.Trim()))
                    {
                        inoutParts[kv.Key] = kv.Value.Trim();
                        continue;
                    }
                    if (!StaticNameRe().IsMatch(kv.Value.Trim()))
                        throw new ParserException($"inout port \"{kv.Key}\" of {label} must be associated with a signal or a part of one (\"{kv.Value.Trim()}\" is an expression; GHDL rejects it too)", 0, 0);
                    inoutActuals[kv.Key] = kv.Value.Trim();
                }
                foreach (var kv in portMappings)
                    rename[FormalBase(kv.Key)] = inoutActuals.TryGetValue(kv.Key, out var actual) ? actual : aliasPrefix + FormalBase(kv.Key);
                foreach (var formal in unassociated)
                    rename[formal] = aliasPrefix + formal;

                // Generic values: the child's defaults, overridden by the generic map
                // (P4: without the defaults the alias declarations would keep
                // unresolved `WIDTH-1` bounds).
                var genericValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                ExtractGenericDefaults(genericValues, child.EntityText);
                ApplyGenericMap(genericValues, child.Generics, genericMapRaw, generics);
                // P4: port type text may reference the child's generics (`STD_LOGIC_VECTOR(WIDTH-1 downto 0)`):
                // substituted, so the parent's parser sees concrete bounds.
                string TypeTextOf(PortInfo info)
                {
                    string typeText = info.TypeText;
                    foreach (var gv in genericValues)
                        typeText = VhdlUnitText.RenameTokens(typeText,
                            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [gv.Key] = gv.Value });
                    return typeText;
                }

                // Where its objects go back to (v3.3.2 B): the ports in the entity's order, then its architecture's signals; an
                // inout formal is its actual, a whole signal or a part of one, with its own declared range (v3.3.2 C).
                var formalLookup = Lookup(design.Packages, childArch.DeclPart, genericValues);
                design.Scopes.Register(aliasPrefix, pathPrefix, label, child.Name, [.. child.Ports, .. childArch.LocalSignals],
                    [.. inoutActuals.Concat(inoutParts).Select(kv => new ElaborationScopes.InoutFormal(kv.Key, kv.Value,
                        portInfo.TryGetValue(kv.Key, out var formalInfo) ? DeclaredRange(TypeTextOf(formalInfo), formalLookup) : null))]);

                // Flatten the child's own instances and generates first, so the
                // fragments renamed here already have every descendant inlined.
                var (grandDecl, grandBody, childLocals) = Inline(design, childArch, childBlock, lib, genericValues, path, aliasPrefix);
                foreach (var sig in childArch.LocalSignals.Concat(childLocals))
                    rename[sig] = aliasPrefix + sig;

                // Substitute port + signal names in the child's body & decl.
                string childDecl = VhdlUnitText.RenameTokens(grandDecl, rename);
                string childBody = VhdlUnitText.RenameTokens(grandBody, rename);

                // Apply generic substitutions on top.
                foreach (var kv in genericValues)
                {
                    childDecl = VhdlUnitText.RenameTokens(childDecl, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        { [kv.Key] = kv.Value });
                    childBody = VhdlUnitText.RenameTokens(childBody, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        { [kv.Key] = kv.Value });
                }

                childDecl = DeduplicateTypes(childDecl, ref childBody, emittedTypes, aliasPrefix);

                declSb.AppendLine();
                declSb.AppendLine(instanceMarker);
                declSb.AppendLine(CultureInfo.InvariantCulture, $"  -- ↓ inlined from component {label} : {entName}");
                // Declaration order = association order (the flattened text must stay stable), then the defaults.
                foreach (var formal in portMappings.Select(kv => FormalBase(kv.Key)).Distinct(StringComparer.OrdinalIgnoreCase).Concat(unassociated))
                {
                    if (inoutActuals.ContainsKey(formal)) continue;
                    var aliasName = aliasPrefix + formal;
                    if (portInfo.TryGetValue(formal, out var info))
                    {
                        string typeText = TypeTextOf(info);
                        // An unassociated port starts at its default; an input associated with a
                        // plain signal is that signal (one object in the LRM), so its alias starts
                        // at the actual's value, not at 'U' for the first delta (G88).
                        string init = unassociated.Contains(formal) && info.Default is { } d ? $" := {d}"
                            : !info.IsOutput && actualOf.TryGetValue(formal, out var actual)
                              && System.Text.RegularExpressions.Regex.IsMatch(actual, global::Parser.Models.Constants.IDENTIFIERS) ? $" := {actual}"
                            : "";
                        if (inoutParts.TryGetValue(formal, out var part))
                            declSb.AppendLine(CultureInfo.InvariantCulture, $"  alias {aliasName} : {typeText} is {part};");
                        else
                            declSb.AppendLine(CultureInfo.InvariantCulture, $"  signal {aliasName} : {typeText}{init};");
                    }
                    else
                    {
                        declSb.AppendLine(CultureInfo.InvariantCulture, $"  signal {aliasName} : STD_LOGIC;");
                    }
                }
                declSb.Append(childDecl);

                bodySb.AppendLine();
                bodySb.AppendLine(instanceMarker);
                bodySb.AppendLine(CultureInfo.InvariantCulture, $"  -- ↓ inlined body for component {label} : {entName}");
                foreach (var kv in portMappings)
                {
                    var aliasName = aliasPrefix + kv.Key;
                    var mapped = kv.Value;
                    if (inoutActuals.ContainsKey(kv.Key) || inoutParts.ContainsKey(kv.Key)) continue;
                    if (!portInfo.TryGetValue(FormalBase(kv.Key), out var info))
                    {
                        bodySb.AppendLine(CultureInfo.InvariantCulture, $"  {aliasName} <= {mapped};");
                        continue;
                    }
                    if (info.IsOutput)
                    {
                        bodySb.AppendLine(formalConversions.TryGetValue(kv.Key, out var conversion)
                            ? $"  {mapped} <= {conversion}({aliasName});"
                            : $"  {mapped} <= {aliasName};");
                    }
                    else
                    {
                        bodySb.AppendLine(CultureInfo.InvariantCulture, $"  {aliasName} <= {mapped};");
                    }
                }
                // The child's actual concurrent body.
                bodySb.Append(childBody);
                bodySb.AppendLine();
                bodySb.AppendLine(CultureInfo.InvariantCulture, $"  -- ↑ end inlined body for {label} : {entName}");
                // The parent's statements resume at the instance's last line.
                bodySb.AppendLine(MarkerAt(cursor));
            }
        }
        catch (ParserException e) when (e.Line == 0 && current is not null)
        {
            throw e.Relocated(arch.File, bodyLines.LineOf(current.Index));
        }
        // Trailing text after the last instance.
        bodySb.Append(body, cursor, body.Length - cursor);

        return (declSb.ToString(), bodySb.ToString(), unrolled.NewLocals);
    }

    /// <summary>
    /// Builds an ordered mapping of child-port-name → parent-mapped-expression.
    /// Handles both named and positional associations.
    /// </summary>
    private static List<KeyValuePair<string, string>> BuildPortMappings(
        List<string> childPorts,
        string portMapRaw)
    {
        var assocs = VhdlUnitText.SplitBalanced(portMapRaw, ',');
        var result = new List<KeyValuePair<string, string>>();
        bool anyArrow = assocs.Any(a => a.Contains("=>"));

        if (anyArrow)
        {
            foreach (var a in assocs)
            {
                int arrow = a.IndexOf("=>", StringComparison.Ordinal);
                if (arrow < 0) continue;
                var left  = a.Substring(0, arrow).Trim();
                var right = a.Substring(arrow + 2).Trim();
                if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) continue;
                result.Add(new KeyValuePair<string, string>(left.ToLowerInvariant(), right));
            }
        }
        else
        {
            for (int i = 0; i < Math.Min(assocs.Count, childPorts.Count); i++)
            {
                result.Add(new KeyValuePair<string, string>(childPorts[i], assocs[i]));
            }
        }
        return result;
    }

    /// <summary>
    /// Information about a single port: direction (in/out/inout) and type text.
    /// Extracted from a child entity's `port (...)` clause.
    /// </summary>
    /// <summary>The range a type mark with an index constraint declares (<c>std_logic_vector(3 downto 0)</c>), when its bounds are static; else null.</summary>
    private static IrRange? DeclaredRange(string typeText, Func<string, string?> lookup)
    {
        var m = ConstraintRangeRe().Match(typeText);
        return m.Success && StaticExpression.TryEvaluate(m.Groups["l"].Value, lookup, out long left)
            && StaticExpression.TryEvaluate(m.Groups["r"].Value, lookup, out long right)
            ? new IrRange(checked((int)left), checked((int)right), m.Groups["dir"].Value.Equals("downto", StringComparison.OrdinalIgnoreCase))
            : null;
    }

    [GeneratedRegex(@"\(\s*(?<l>[^()]+?)\s+(?<dir>downto|to)\s+(?<r>[^()]+?)\s*\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ConstraintRangeRe();

    private sealed class PortInfo
    {
        public string TypeText { get; init; } = "STD_LOGIC";
        public bool   IsOutput { get; init; }
        /// <summary>True for an <c>inout</c> port: renamed to its actual, which it reads and drives.</summary>
        public bool   IsInout { get; init; }
        /// <summary>The port's default expression (<c>:= …</c>), or null.</summary>
        public string? Default { get; init; }
    }

    private static Dictionary<string, PortInfo> ExtractPortInfo(string entityText)
    {
        var info = new Dictionary<string, PortInfo>(StringComparer.OrdinalIgnoreCase);
        var portsText = VhdlUnitText.ExtractParenBlockAfter(entityText, VhdlUnitText.PortStartRe);
        if (portsText == null) return info;
        foreach (var clause in VhdlUnitText.SplitBalanced(portsText, ';'))
        {
            int colon = clause.IndexOf(':');
            if (colon < 0) continue;
            var left  = clause.Substring(0, colon).Trim();
            var right = clause.Substring(colon + 1).Trim();

            // Parse direction + type. VHDL grammar:
            //   <names> : [direction] <type>
            // direction ∈ {in, out, inout, buffer, linkage}
            string direction = "in";
            string typeText = right;
            var firstSpace = SpaceOrTab(right);
            if (firstSpace > 0)
            {
                var maybeDir = right.Substring(0, firstSpace).ToLowerInvariant();
                if (maybeDir is "in" or "out" or "inout" or "buffer" or "linkage")
                {
                    direction = maybeDir;
                    typeText = right.Substring(firstSpace + 1).Trim();
                }
            }
            bool isOutput = direction is "out" or "buffer";

            foreach (var name in left.Split(','))
            {
                var t = name.Trim();
                if (string.IsNullOrEmpty(t)) continue;
                var (type, @default) = SplitDefault(typeText);
                info[t.ToLowerInvariant()] = new PortInfo
                {
                    TypeText = type,
                    IsOutput = isOutput,
                    IsInout = direction == "inout",
                    Default = @default,
                };
            }
        }
        return info;

        static int SpaceOrTab(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r') return i;
            }
            return -1;
        }
        // `type := default` → (type, default or null).
        static (string Type, string? Default) SplitDefault(string typeText)
        {
            int idx = typeText.IndexOf(":=", StringComparison.Ordinal);
            return idx >= 0 ? (typeText[..idx].Trim(), typeText[(idx + 2)..].Trim()) : (typeText.Trim(), null);
        }
    }

    /// <summary>
    /// Reads default values out of a child entity's <c>generic (...)</c>
    /// clause and seeds <paramref name="values"/> with them. The parent's
    /// explicit <c>generic map</c> overrides these in the subsequent
    /// <see cref="ApplyGenericMap"/> call. Generics declared without a
    /// default (e.g. <c>generic (WIDTH : natural)</c>) are left alone so
    /// the existing legacy behaviour is preserved.
    /// </summary>
    private static void ExtractGenericDefaults(
        Dictionary<string, string> values,
        string entityText)
    {
        string? genericsText = VhdlUnitText.ExtractParenBlockAfter(entityText, VhdlUnitText.GenericStartRe);
        if (genericsText == null) return;
        foreach (var clause in VhdlUnitText.SplitBalanced(genericsText, ';'))
        {
            int colon = clause.IndexOf(':');
            if (colon < 0) continue;
            string left  = clause.Substring(0, colon);
            string right = clause.Substring(colon + 1);
            int assign = right.IndexOf(":=", StringComparison.Ordinal);
            if (assign < 0) continue;
            string defaultValue = right.Substring(assign + 2).Trim();
            foreach (var name in left.Split(','))
            {
                var n = name.Trim();
                if (!string.IsNullOrEmpty(n))
                    values[n.ToLowerInvariant()] = defaultValue;
            }
        }
    }

    private static void ApplyGenericMap(
        Dictionary<string, string> values,
        List<string> childGenerics,
        string genericMapRaw,
        IReadOnlyDictionary<string, string> parentGenerics)
    {
        if (string.IsNullOrWhiteSpace(genericMapRaw)) return;
        // An actual is read in the parent's scope (LRM 6.5.7.2): the parent's generics in it take the parent's values, so
        // a child of the same entity (`u : entity work.d generic map (n => n - 1)`) does not read its own n (v3.3.3 N6).
        var outer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in parentGenerics)
            outer[name] = value.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '"' or '\'') ? value : $"({value})";
        string Outer(string actual) => outer.Count == 0 ? actual : VhdlUnitText.RenameTokens(actual, outer);
        var assocs = VhdlUnitText.SplitBalanced(genericMapRaw, ',');
        bool anyArrow = assocs.Any(a => a.Contains("=>"));
        if (anyArrow)
        {
            foreach (var a in assocs)
            {
                int arrow = a.IndexOf("=>", StringComparison.Ordinal);
                if (arrow < 0) continue;
                var left  = a.Substring(0, arrow).Trim();
                var right = a.Substring(arrow + 2).Trim();
                if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) continue;
                values[left.ToLowerInvariant()] = Outer(right);
            }
        }
        else
        {
            for (int i = 0; i < Math.Min(assocs.Count, childGenerics.Count); i++)
            {
                values[childGenerics[i]] = Outer(assocs[i]);
            }
        }
    }

    /// <summary>
    /// An association whose formal is converted (<c>unsigned(b) =&gt; std_logic_vector(u)</c>,
    /// G83): with a type conversion between closely related vector types on both sides the
    /// bits are the same, so it is the plain association <c>b =&gt; u</c>. A conversion
    /// function on the formal (<c>to_bit(b) =&gt; …</c>) is rejected instead of being
    /// dropped as an association with an unknown port.
    /// </summary>
    private static KeyValuePair<string, string> WithoutTypeConversions(
        KeyValuePair<string, string> association, Dictionary<string, PortInfo> ports, string label, Dictionary<string, string> formalConversions)
    {
        if (ConversionRe().Match(association.Key) is not { Success: true } formal
            || ports.ContainsKey(formal.Groups["fn"].Value) || !ports.TryGetValue(formal.Groups["arg"].Value, out var port))
            return association;
        string portName = formal.Groups["arg"].Value, actual = association.Value.Trim();
        var actualConversion = ConversionRe().Match(actual);
        bool formalIsTypeMark = TypeMarks.IsBitVector(formal.Groups["fn"].Value);
        bool actualIsTypeMark = actualConversion.Success && TypeMarks.IsBitVector(actualConversion.Groups["fn"].Value);
        // An inout is its actual (no copy), so only type marks, which keep the bits, can convert it.
        if (port.IsInout && !(formalIsTypeMark && actualIsTypeMark))
            throw new ParserException($"port \"{portName}\" of {label}: the inout association \"{association.Key.Trim()} => {actual}\" converts with a function; " +
                "Kmila wires an inout port to its actual signal and cannot convert it yet (use the same type on both sides, or type marks)", 0, 0);
        // An output's function converts the value it drives (C15); an input's formal conversion does
        // not apply to the value read (LRM 6.5.7.1: it converts the formal for the actual).
        if (!formalIsTypeMark && port.IsOutput) formalConversions[portName] = formal.Groups["fn"].Value;
        return new(portName, port.IsInout ? actualConversion.Groups["arg"].Value : actual);
    }

    /// <summary><c>f(name)</c>: a conversion (function or type mark) applied to one name.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?<fn>[A-Za-z]\w*)\s*\(\s*(?<arg>[A-Za-z]\w*)\s*\)\s*$")]
    private static partial System.Text.RegularExpressions.Regex ConversionRe();

    /// <summary>Port named by a formal that may carry selectors: <c>p</c> for <c>p.lo</c> or <c>p(3)</c>.</summary>
    private static string FormalBase(string formal)
    {
        int cut = formal.IndexOfAny(['.', '(']);
        return (cut < 0 ? formal : formal[..cut]).Trim();
    }

    private static readonly Regex TypeDeclStartRe = new(@"\btype\s+(?<name>\w+)\s+is\s+(?<kind>record\b)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EndRecordRe = new(@"\bend\s+record\b[^;]*;", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// <c>type … ;</c> declarations of a declarative part: name, normalised text
    /// (lowercase, single spaces) and the span they occupy.
    /// </summary>
    private static IEnumerable<(string Name, string Text, int Start, int Length)> TypeDeclarations(string decl)
    {
        string masked = VhdlText.MaskStringLiterals(VhdlText.BlankLineComments(decl));
        foreach (Match m in TypeDeclStartRe.Matches(masked))
        {
            int end = m.Groups["kind"].Success
                ? EndRecordRe.Match(masked, m.Index) is { Success: true } er ? er.Index + er.Length : -1
                : masked.IndexOf(';', m.Index) + 1;
            if (end <= m.Index) continue;
            string text = Regex.Replace(masked[m.Index..end], @"\s+", " ").Trim().ToLowerInvariant();
            yield return (m.Groups["name"].Value, text, m.Index, end - m.Index);
        }
    }

    /// <summary>
    /// Keeps one copy of each type in the flattened architecture: a child's type
    /// identical to one already emitted is dropped; one with the same name but
    /// different text (e.g. sized by a generic) is renamed with the instance
    /// prefix in the child's declarations and body (fields keep their names).
    /// </summary>
    private static string DeduplicateTypes(string childDecl, ref string childBody,
        Dictionary<string, string> emitted, string aliasPrefix)
    {
        var drop = new List<(int Start, int Length)>();
        var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, text, start, length) in TypeDeclarations(childDecl))
        {
            if (!emitted.TryGetValue(name, out var existing)) emitted[name] = text;
            else if (existing == text) drop.Add((start, length));
            else
            {
                renames[name] = aliasPrefix + name;
                emitted[aliasPrefix + name] = text;
            }
        }
        // A dropped declaration keeps its line breaks: the lines after it stay the file's (G82).
        foreach (var (start, length) in drop.OrderByDescending(d => d.Start))
            childDecl = childDecl.Remove(start, length).Insert(start, new string('\n', childDecl.AsSpan(start, length).Count('\n')));
        if (renames.Count > 0)
        {
            childDecl = VhdlUnitText.RenameTokens(childDecl, renames);
            childBody = VhdlUnitText.RenameTokens(childBody, renames);
        }
        return childDecl;
    }

    // ---------- Standalone generic specialization (for resource estimation) ----------

    /// <summary>
    /// Produces a <em>standalone</em> VHDL source for a single entity with its
    /// generics resolved to concrete values — the entity's own declared defaults,
    /// overridden by <paramref name="genericOverrides"/>. Unlike
    /// <see cref="ElaborateOrNull"/>, the entity keeps its ports (it is not
    /// inlined), so a resource estimate over the result counts clocked <em>port</em>
    /// targets the same way the un-parameterized child would. The
    /// <c>generic (...)</c> clause is stripped since every generic becomes a
    /// constant, and generic references in the port/signal widths are substituted
    /// with their values.
    /// </summary>
    /// <remarks>
    /// Intended for the hierarchical resource estimator: when a parent instantiates
    /// a width-parameterized component (e.g. <c>reg_n generic map (N =&gt; 16)</c>),
    /// re-parsing this specialized source yields the child's resource usage at the
    /// <em>instantiated</em> width instead of its default. Returns null when the
    /// entity isn't found in <paramref name="sourceText"/> or declares no generics.
    /// Nested generic expressions (a generic whose value references another
    /// generic) are not resolved to a fixed point and may be left unsubstituted.
    /// </remarks>
    /// <param name="sourceText">The VHDL source containing the entity (its own file).</param>
    /// <param name="entityName">Name of the entity to specialize.</param>
    /// <param name="genericOverrides">Generic name → value (e.g. "N" → "16").</param>
    /// <returns>Standalone specialized source, or null.</returns>
    public static string? SpecializeEntitySource(
        DesignContext design, string sourceText, string entityName,
        IReadOnlyDictionary<string, string> genericOverrides)
    {
        if (string.IsNullOrEmpty(sourceText) || string.IsNullOrEmpty(entityName))
            return null;

        if (!DesignLibrary.FromSources(design.Diagnostics, [("<source>", sourceText)]).Entities.TryGetValue(entityName, out var rec))
            return null;

        // Resolve generics: the entity's declared defaults, then explicit overrides.
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ExtractGenericDefaults(values, rec.EntityText);
        if (genericOverrides != null)
            foreach (var kv in genericOverrides)
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    values[kv.Key.Trim().ToLowerInvariant()] = (kv.Value ?? string.Empty).Trim();
        if (values.Count == 0) return null; // no generics → nothing to specialize

        // Strip the generic clause first (all generics are now constants), THEN
        // substitute references, so we never corrupt the `generic (...)` block.
        string entityText = RemoveGenericClause(rec.EntityText);
        string archText   = DesignLibrary.SelectArchitecture(rec, null)?.Text ?? string.Empty;
        foreach (var kv in values)
        {
            var one = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [kv.Key] = kv.Value };
            entityText = VhdlUnitText.RenameTokens(entityText, one);
            archText   = VhdlUnitText.RenameTokens(archText, one);
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(rec.Header)) sb.AppendLine(rec.Header.Trim());
        sb.AppendLine(entityText.Trim());
        sb.AppendLine(archText.Trim());
        return sb.ToString();
    }

    /// <summary>Removes the <c>generic (...)</c> clause (and its trailing
    /// semicolon) from an entity declaration, balancing nested parens.</summary>
    private static string RemoveGenericClause(string entityText)
    {
        var m = VhdlUnitText.GenericStartRe.Match(entityText);
        if (!m.Success) return entityText;
        int open = m.Index;              // start of "generic ("
        int i = m.Index + m.Length;      // just past "generic ("
        int depth = 1;
        while (i < entityText.Length && depth > 0)
        {
            if (entityText[i] == '(') depth++;
            else if (entityText[i] == ')') depth--;
            i++;
        }
        if (depth != 0) return entityText; // unbalanced — leave untouched
        int j = i;
        while (j < entityText.Length && char.IsWhiteSpace(entityText[j])) j++;
        if (j < entityText.Length && entityText[j] == ';') j++;
        return entityText.Remove(open, j - open);
    }

    /// <summary>
    /// The associations of a binding's map (<c>entity formal =&gt; component name</c>) with
    /// each component name replaced by what the instance associates with it, giving
    /// <c>entity formal =&gt; actual</c>. A port the instance leaves out becomes
    /// <c>open</c>; with <paramref name="substitute"/> (generic maps) names inside an
    /// expression are replaced and others kept (the component's default).
    /// </summary>
    private static string ComposeMap(string bindingMap, string instanceMap, bool substitute = false)
    {
        var actuals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in VhdlUnitText.SplitBalanced(instanceMap, ','))
        {
            int arrow = a.IndexOf("=>", StringComparison.Ordinal);
            if (arrow > 0) actuals[a[..arrow].Trim()] = a[(arrow + 2)..].Trim();
        }
        var composed = new List<string>();
        foreach (var a in VhdlUnitText.SplitBalanced(bindingMap, ','))
        {
            int arrow = a.IndexOf("=>", StringComparison.Ordinal);
            if (arrow < 0) continue;
            string formal = a[..arrow].Trim(), local = a[(arrow + 2)..].Trim();
            string actual = substitute
                ? (actuals.Count == 0 ? local : VhdlUnitText.RenameTokens(local, actuals))
                : actuals.TryGetValue(local, out var mapped) ? mapped : "open";
            composed.Add($"{formal} => {actual}");
        }
        return string.Join(", ", composed);
    }

    /// <summary>A signal name, optionally with one static index or range: the actuals an <c>inout</c> formal may take.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z]\w*(?:\.[A-Za-z]\w*)*(?:\s*\([^()]*\))?$")]
    private static partial System.Text.RegularExpressions.Regex StaticNameRe();

    /// <summary>A name with selectors: <c>data(7 downto 4)</c>, <c>bus(3)</c>, <c>r.f</c> (static indices or not: the alias maps them).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z]\w*(\s*\([^()]*\)|\.\w+)+$")]
    private static partial System.Text.RegularExpressions.Regex StaticPartRe();
}
