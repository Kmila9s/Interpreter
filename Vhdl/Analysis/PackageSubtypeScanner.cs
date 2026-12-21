using System.Text.RegularExpressions;
using Parser.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Regex-based file scanner that walks VHDL package declarations and
/// registers each <c>subtype NAME is BASE(HI downto LO);</c> in the
/// <see cref="PackageRegistry"/> of the load it is given. Enables cross-file resolution
/// of package-declared subtypes such as <c>q16_t</c> when a downstream
/// entity file uses them in port declarations.
/// </summary>
/// <remarks>
/// Session-6 hardening of the F-G-04 fallback (2026-07-09). Prior to
/// this scanner, package subtypes were invisible to <c>VariableSyntetizer</c>
/// because <c>EntityRegistry.ScanFile</c> only looks for entity blocks and
/// <c>Program.ParsePackageConstants</c> only extracts constants (not
/// subtypes). Ports typed with a subtype fell into the "unknown type"
/// branch and were registered under a best-effort <c>STD_LOGIC_VECTOR</c>
/// placeholder — that let elaboration finish, but arithmetic on those
/// ports read as zero because signed / unsigned semantics weren't
/// propagated. This scanner closes that gap for the common
/// <c>subtype NAME is (signed|unsigned|std_logic_vector) (HI downto LO);</c>
/// pattern.
/// </remarks>
public static class PackageSubtypeScanner
{
    // package X is ... end [package] [X];  — lazy body (`end package;`, `end X;`, `end;`)
    // Comments in the source are already stripped by the caller if needed;
    // we operate on the raw file text with re-multiline options set.
    private static readonly Regex PackageRe = new(
        @"\bpackage\s+(?<name>\w+)\s+is\b(?<body>[\s\S]*?)\bend(?:\s+package)?(?:\s+\k<name>)?\s*;",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    // package body X is … — up to `end package body`, or the next design unit.
    private static readonly Regex PackageBodyRe = new(
        @"\bpackage\s+body\s+(?<name>\w+)\s+is\b(?<body>[\s\S]*?)(?:\bend\s+package\s+body\b|^\s*(?:library|use|entity|architecture|package|configuration)\b|\z)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    // subtype NAME is (signed|unsigned|std_logic_vector|bit_vector) (HI downto LO);
    // Bounds allow simple arithmetic: literals, constants, and `NAME±LITERAL`.
    // Non-greedy on the operand halves so the outer `)` boundary catches.
    private static readonly Regex SubtypeRe = new(
        @"\bsubtype\s+(?<name>\w+)\s+is\s+(?<base>signed|unsigned|std_logic_vector|bit_vector|std_ulogic_vector)\s*\(\s*(?<hi>[\w\s\+\-]+?)\s+(?<dir>downto|to)\s+(?<lo>[\w\s\+\-]+?)\s*\)\s*;",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    // subtype NAME is SCALAR [range …]; — a scalar subtype's name only (v3.3.1 H, C8: the visibility notice).
    private static readonly Regex ScalarSubtypeRe = new(
        @"\bsubtype\s+(?<name>\w+)\s+is\s+(?:integer|natural|positive|real|boolean|character|time)\b[^;]*;",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    // constant NAME : TYPE := VALUE; — extracts VALUE as int when possible.
    // Only integer-literal RHS handled; range/vector literals ignored.
    private static readonly Regex ConstantRe = new(
        @"\bconstant\s+(?<name>\w+)\s*:\s*(?<type>\w+)(?:\s*\([^)]*\))?\s*:=\s*(?<val>[^;]+?)\s*;",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    /// <summary>The value text of a constant of <paramref name="package"/> declared so far, else of any package.</summary>
    private static Func<string, string?> PackageConstant(PackageRegistry registry, PackageDefinition package) => name =>
        package.Constants.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString()
        ?? registry.GetConstant(name)?.Value?.ToString();

    /// <summary>
    /// Scans a VHDL file for package-declared subtypes and registers each
    /// resolvable one in the load's <see cref="PackageRegistry"/>, and the
    /// procedures of its package bodies (with their file and lines). Skips a
    /// missing file and unresolvable bounds (e.g. constant-expression widths
    /// that would need the constant table already in place); a file that
    /// cannot be read throws (the caller reports it with the file name).
    /// </summary>
    public static void ScanFile(DesignContext design, string filePath)
    {
        if (!File.Exists(filePath)) return;
        ScanText(design, GenericPackages.Read(design, filePath), filePath);
    }

    /// <summary>
    /// The declarations of <c>STD.STANDARD</c> Kmila does not build in (C9): the kinds and
    /// statuses of <c>file_open</c>, visible everywhere like the rest of the package.
    /// </summary>
    public const string StandardDeclarations = """
        package standard is
          type file_open_kind is (read_mode, write_mode, append_mode);
          type file_open_status is (open_ok, status_error, name_error, mode_error);
        end package standard;
        """;

    /// <summary><see cref="ScanFile"/> of the text <paramref name="text"/> of <paramref name="filePath"/>.</summary>
    public static void ScanText(DesignContext design, string source, string filePath)
    {
        // Strip line-comments (string-aware) -- they can hide inside package
        // bodies and confuse the greedy match. Line breaks are kept, so an
        // offset in this text is on the same line as in the file.
        string src = VhdlText.StripLineComments(source);

        var registry = design.Packages;

        foreach (Match pkg in PackageRe.Matches(src))
        {
            string pkgName = pkg.Groups["name"].Value;
            string body    = pkg.Groups["body"].Value;

            // Ensure the package exists in the registry — RegisterPackage /
            // RegisterConstant will lazily create it, but subtypes are
            // attached to PackageDefinition.Types which needs the package
            // record itself present.
            var pkgDef = registry.GetPackage(pkgName);
            if (pkgDef == null)
            {
                pkgDef = new PackageDefinition { Name = pkgName };
                registry.TryRegisterPackage(pkgDef);
            }

            // Scalar subtypes: their names, for the visibility notice (C8); an object of one reads as its base type.
            foreach (Match st in ScalarSubtypeRe.Matches(body))
                pkgDef.ScalarSubtypes.Add(st.Groups["name"].Value);

            // Pass 1: constants — must precede subtype resolution so a
            // `subtype q16_t is signed(WORD_W-1 downto 0);` can look up
            // `WORD_W` before computing the range width. Also captures
            // string-literal constants (`constant OP_ADD : opcode_t := "00001";`)
            // so downstream `case op is when OP_ADD =>` arms match at
            // simulation time — otherwise the case falls through to
            // `when others =>` and every arithmetic op returns zero.
            foreach (Match cn in ConstantRe.Matches(body))
            {
                string cName = cn.Groups["name"].Value;
                string cVal  = cn.Groups["val"].Value.Trim();

                // Skip if already registered — a later file's package
                // body shouldn't overwrite a canonical constant.
                if (pkgDef.Constants.Any(k => string.Equals(k.Name, cName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                object? valObj = null;
                string cleaned = cVal.Replace("_", string.Empty);
                if (int.TryParse(cleaned, out int cInt))
                {
                    valObj = cInt;
                }
                else if (cVal.Length >= 2 && cVal[0] == '"' && cVal[^1] == '"')
                {
                    // Bit-string literal — strip outer quotes, keep the raw
                    // bit pattern so DeltaCycleEngine's case matcher can
                    // string-compare against it.
                    valObj = cVal.Substring(1, cVal.Length - 2);
                }
                else if (cVal.Length == 3 && cVal[0] == '\'' && cVal[^1] == '\'')
                {
                    // Single-bit literal — keep the bare character.
                    valObj = cVal.Substring(1, 1);
                }
                else if (cn.Groups["type"].Value.ToLowerInvariant() is "integer" or "natural" or "positive"
                         && StaticExpression.TryEvaluate(cVal, PackageConstant(registry, pkgDef), out long folded)
                         && folded is >= int.MinValue and <= int.MaxValue)
                {
                    // An integer expression over literals and the constants before it
                    // (`2 ** WIDTH - 1`, `WIDTH * 2`; C24b): before, only a literal had a value.
                    valObj = (int)folded;
                }

                // A real literal (`MATH_PI : REAL := 3.14159_26535…`, C24b): a real object, as an architecture's.
                if (valObj is null && cn.Groups["type"].Value.Equals("real", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(cleaned, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double real))
                {
                    registry.RegisterConstant(new Variable { Name = cName, Value = real, Type = Constants.DATATYPES.INTEGER, TypeMark = "real" }, pkgName);
                    continue;
                }

                if (valObj != null)
                {
                    registry.RegisterConstant(new Variable { Name = cName, Value = valObj }, pkgName);
                }
            }

            // Pass 2: subtypes.
            foreach (Match st in SubtypeRe.Matches(body))
            {
                string subName = st.Groups["name"].Value;
                string baseTy  = st.Groups["base"].Value.ToLowerInvariant();
                string hiStr   = st.Groups["hi"].Value;
                string loStr   = st.Groups["lo"].Value;
                string dir     = st.Groups["dir"].Value.ToLowerInvariant();

                if (!TryResolveBound(registry, hiStr, pkgDef, out int hi)) continue;
                if (!TryResolveBound(registry, loStr, pkgDef, out int lo)) continue;

                int high = dir == "downto" ? hi : lo;
                int low  = dir == "downto" ? lo : hi;
                int width = high - low + 1;
                if (width <= 0) continue;

                var def = new TypeDefinition
                {
                    Name          = subName,
                    Kind          = TypeKind.Subtype,
                    BaseType      = Constants.DATATYPES.STD_LOGIC_VECTOR,
                    BaseTypeName  = baseTy,
                    SubtypeRange  = (high, low),
                    IsDownto      = (dir == "downto"),
                };

                pkgDef.Types.TryRegister(def);
#if DEBUG
                Console.WriteLine($"[PackageSubtypeScanner] {pkgName}.{subName} = {baseTy}({high} downto {low})  width={width}");
#endif
            }

            // Pass 3: record / enumeration / array types, parsed by the
            // architecture's own type parser (bounds see the constants from
            // pass 1). Enum literals become package constants so a design
            // that `use`s the package resolves them like any other constant.
            int bodyLine = new DesignLibrary.LineIndex(src).LineOf(pkg.Groups["body"].Index);
            foreach (var type in VariableSyntetizer.RegisterTypeDeclarations(design, body, pkgDef.Types, bodyLine, pkgName))
            {
                if (type.Kind != TypeKind.Enumeration) continue;
                foreach (var literal in type.LiteralConstants())
                    if (pkgDef.Constants.All(c => !c.Name.Equals(literal.Name, StringComparison.OrdinalIgnoreCase)))
                        registry.RegisterConstant(literal, pkgName);
            }
            // Pass 4: the constants pass 1 did not read (arrays, records), now that the types are known.
            VariableSyntetizer.RegisterPackageConstants(design, body, filePath, bodyLine, pkgName, pkgDef.Types);
        }

        // Package bodies: register their subprograms (with bodies) for call sites, each
        // body with the file and line it starts on.
        DesignLibrary.LineIndex? lines = null;
        foreach (Match body in PackageBodyRe.Matches(src))
        {
            var text = body.Groups["body"];
            lines ??= new DesignLibrary.LineIndex(src);
            VariableSyntetizer.RegisterPackageBodySubprograms(design, text.Value, filePath, lines.LineOf(text.Index), body.Groups["name"].Value);
        }
    }

    /// <summary>
    /// Resolves a range-bound expression. Handles integer literals,
    /// simple constant references, and one level of arithmetic
    /// (<c>WORD_W - 1</c>, <c>DEPTH + 1</c>). Anything more complex
    /// (parentheses, chained ops) falls out to "unresolved" and its
    /// subtype is skipped.
    /// </summary>
    private static bool TryResolveBound(PackageRegistry registry, string expr, PackageDefinition pkg, out int value)
    {
        string tok = expr.Replace("_", string.Empty).Trim();

        if (int.TryParse(tok, out value)) return true;

        // Simple arithmetic: NAME(+|-)LITERAL or LITERAL(+|-)NAME.
        var m = Regex.Match(tok, @"^\s*(?<a>\w+)\s*(?<op>[+\-])\s*(?<b>\w+)\s*$");
        if (m.Success)
        {
            if (TryResolveTerm(registry, m.Groups["a"].Value, pkg, out int a)
             && TryResolveTerm(registry, m.Groups["b"].Value, pkg, out int b))
            {
                value = m.Groups["op"].Value == "+" ? a + b : a - b;
                return true;
            }
        }

        return TryResolveTerm(registry, tok, pkg, out value);
    }

    /// <summary>
    /// Resolves a bare term to an integer — literal or named constant.
    /// </summary>
    private static bool TryResolveTerm(PackageRegistry registry, string term, PackageDefinition pkg, out int value)
    {
        term = term.Trim();
        if (int.TryParse(term, out value)) return true;

        var local = pkg.Constants.FirstOrDefault(c =>
            string.Equals(c.Name, term, StringComparison.OrdinalIgnoreCase));
        if (local?.Value is int li) { value = li; return true; }
        if (local?.Value is string ls && int.TryParse(ls, out int lp)) { value = lp; return true; }

        var global = registry.GetConstant(term);
        if (global?.Value is int gi) { value = gi; return true; }
        if (global?.Value is string gs && int.TryParse(gs, out int gp)) { value = gp; return true; }

        value = 0;
        return false;
    }
}
