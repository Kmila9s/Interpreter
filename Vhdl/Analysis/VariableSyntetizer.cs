using System.Globalization;
using Parser.Models;
using Parser.Repositories;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Readers;
using Interpreter.Vhdl.Semantics;
using static Parser.Models.Constants.TYPE;
using Interpreter.Vhdl.Lowering;
namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Synthesizes variables from a token stream.
/// </summary>
public class VariableSyntetizer : ISControl
{
    /// <summary>
    /// Gets the synthesized variables.
    /// </summary>
    public HashSet<Variable> Variables { get; private set; } = new();

    // True when a subprogram body read here is checked at once (compile errors, R2): the parse of a
    // design text. False for the package-body scan, which lacks the package's objects (v3.2.4 E).
    private bool _checkBodies = true;

    // The subprogram bodies read in this declarative region, checked when the region ends: a body
    // may call a subprogram declared ahead and defined later in the region (mutual recursion).
    private readonly List<FunctionDefinition> _regionBodies = [];

    /// <summary>
    /// Checks the subprogram bodies of the region just read (v3.2.4 E), called or not. A body that
    /// cannot be read no longer stops the design (rule 26, v3.2.5 I): it is reported once at its
    /// own line and every call of it reads its unknown value (<see cref="BrokenCall"/>).
    /// </summary>
    private void CheckRegionBodies()
    {
        foreach (var definition in _regionBodies)
        {
            try { SubprogramBody.For(definition, _comparator.Nested(Variables)); }
            catch (ParserException e) { BrokenCall.Report(definition, e, _comparator.Diagnostics); }
        }
        _regionBodies.Clear();
    }

    /// <summary>
    /// Gets the parsed custom type definitions.
    /// </summary>
    public TypeRegistry ParsedTypes { get; private set; } = new();

    private AnalysisScope _comparator;
    private readonly string _breaker = "begin";
    private bool _isPort, _isGeneric, _isSignal;

    // A subprogram's declarative region: a range that cannot be computed here depends on the
    // parameters and is elaborated at each call, so its width is not a fallback to report.
    private bool _subprogramRegion;
    // The package whose body is read here (RegisterPackageBodySubprograms): its subprograms see the package, not their callers.
    private string? _package;
    // The region of the subprogram whose declarative part is read here (Visibility.Nested): the subprograms nested in
    // it are visible only inside it (v3.2.7 C8, G142); null at the level of a unit or a package body.
    private string? _region;
    // The types of the subprogram whose declarative part was read last (its local subtypes), for its definition.
    private TypeRegistry? _subprogramTypes;
    private TokenStream _streamer;
    private TypeRegistry? _typeRegistry;

    /// <summary>
    /// The file this reader's tokens come from when it is not the parsed text (a package
    /// body read by <see cref="RegisterPackageBodySubprograms"/>); null for the parsed text.
    /// Stamped on the subprograms it registers, so an error in their bodies cites this file.
    /// </summary>
    private string? _sourceFile;

    /// <summary>
    /// Shape of the object whose initializer is being parsed, so an aggregate
    /// (<c>:= (lo =&gt; '0', hi =&gt; '1')</c>, ROM tables) packs against its
    /// record layout or array geometry. Null outside an object initializer.
    /// </summary>
    private Variable? _currentShape;

    /// <summary>
    /// F-G-08 pass 4 (2026-07-17): cancellation token in effect for the
    /// current Synthesize call. Threading a CancellationToken through every
    /// Skip*/Parse* signature would inflate this class by hundreds of lines
    /// of boilerplate; a per-call field is minimally invasive. Set at the
    /// top of <see cref="Syntetize(CancellationToken)"/>; read by each Skip*
    /// method's <see cref="ParseTrace.Step"/> call.
    /// </summary>
    private CancellationToken _currentCt = CancellationToken.None;

    /// <summary>
    /// Initializes a new instance of the <see cref="VariableSyntetizer"/> class.
    /// </summary>
    /// <param name="Streamer">The token stream.</param>
    /// <param name="Comparator">The set of variables to compare against.</param>
    /// <param name="IsPort">Whether the variable is a port.</param>
    /// <param name="IsGeneric">Whether the variable is a generic.</param>
    /// <param name="Breaker">The token that breaks the synthesis.</param>
    /// <param name="IsSignal">Whether the variable is a signal.</param>
    /// <param name="TypeRegistry">Optional type registry for custom type resolution.</param>
    public VariableSyntetizer(TokenStream Streamer, AnalysisScope Comparator, bool IsPort = false, bool IsGeneric = false, string Breaker = "begin", bool IsSignal = false, TypeRegistry? TypeRegistry = null)
    {
        _streamer = Streamer;
        _isPort = IsPort;
        _isSignal = IsSignal;
        _isGeneric = IsGeneric;
        _comparator = Comparator;
        _breaker = _isPort || _isGeneric ? ")" : Breaker.ToLowerInvariant();
        _typeRegistry = TypeRegistry;
    }

    /// <summary>
    /// Synthesizes the variables from a token stream.
    /// </summary>
    public void Syntetize() => Syntetize(CancellationToken.None);

    /// <summary>
    /// Synthesizes the variables from a token stream.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public void Syntetize(CancellationToken cancellationToken)
    {
        // F-G-08 pass 4 (2026-07-17): make the token available to every Skip*
        // method via a field so we don't have to thread it through 10+
        // signatures. Restored to CancellationToken.None on the way out.
        _currentCt = cancellationToken;

        // v0.16.1: Track parenthesis depth for port/generic parsing
        // This ensures we only stop at the closing ')' of the Port/Generic section,
        // not at inner parentheses used in type declarations like std_logic_vector(7 downto 0)
        int portGenericParenDepth = 0;

        while (_streamer.Current != null)
        {
            // For ports/generics, track parenthesis depth
            if (_isPort || _isGeneric)
            {
                if (_streamer.Current.Value == "(")
                {
                    portGenericParenDepth++;
                }
                else if (_streamer.Current.Value == ")")
                {
                    if (portGenericParenDepth == 0)
                    {
                        // This is the closing ')' of the Port/Generic section
                        break;
                    }
                    portGenericParenDepth--;
                }
            }
            else
            {
                // For signals/variables, use the string breaker (typically "begin")
                // A region also ends at `end` (an entity's declarations with no statement part, C16).
                if (_streamer.Current?.Value.ToLowerInvariant() is { } word && (word == _breaker || word == "end"))
                    break;
            }

            // Check for cancellation at each iteration
            cancellationToken.ThrowIfCancellationRequested();

            // A statement where a declaration should be: the `begin` of this region is missing
            // (GHDL rejects it). The region ends here; the caller reads the statements (rule 26).
            if (!_isPort && !_isGeneric && _breaker == "begin" && StartsStatement(_streamer.Current!))
            {
                StatementStartedAt = _streamer.Current;
                break;
            }

            // F-G-08 pass 4 diag: one trace per declaration so we can see
            // exactly which decl the outer loop is about to dispatch.
            int _declStartLine = (_streamer.Current?.Line ?? 0) + 1;
            string _declToken = _streamer.Current?.Value ?? "?";
            if (ParseTrace.Enabled)
                ParseTrace.Log($"decl-begin='{_declToken}' @{_declStartLine}");

            // Skip component declarations
            if (_streamer.Current?.Value?.ToLowerInvariant() == "component")
            {
                SkipComponentDeclaration();
                continue;
            }
            // Configuration specification `for (u|all|others) : c use …;` (G19): it
            // binds instances (the elaborator applies it) and declares no object.
            if (_streamer.Current?.Value?.ToLowerInvariant() == "for")
            {
                _streamer.SkipPastSemicolon();
                continue;
            }
            // Skip type declarations
            if (_streamer.Current?.Value?.ToLowerInvariant() == "type")
            {
                ParseTypeDeclaration();
                continue;
            }
            // Skip subtype declarations
            if (_streamer.Current?.Value?.ToLowerInvariant() == "subtype")
            {
                SkipSubtypeDeclaration();
                continue;
            }
            // Skip alias declarations
            if (_streamer.Current?.Value?.ToLowerInvariant() == "alias")
            {
                SkipAliasDeclaration();
                continue;
            }
            // `pure function` / `impure function` (G119): the purity keyword only qualifies the
            // function that follows; impure functions read objects outside their parameters.
            if (_streamer.Current?.Value?.ToLowerInvariant() is "pure" or "impure" && _streamer.Peek()?.Value?.ToLowerInvariant() == "function")
                _streamer.MoveNext();
            // Skip function declarations
            if (_streamer.Current?.Value?.ToLowerInvariant() == "function")
            {
                SkipFunctionDeclaration();
                // Safety check: if we reached the breaker or null, stop
                if (_streamer.Current == null || _streamer.Current.Value.ToLowerInvariant() == _breaker)
                    break;
                continue;
            }
            // Skip procedure declarations
            if (_streamer.Current?.Value?.ToLowerInvariant() == "procedure")
            {
                SkipProcedureDeclaration();
                // Safety check: if we reached the breaker or null, stop
                if (_streamer.Current == null || _streamer.Current.Value.ToLowerInvariant() == _breaker)
                    break;
                continue;
            }
            // `file f : text open read_mode is "data.txt";` (std.textio input, G80)
            if (_streamer.Current?.Value?.ToLowerInvariant() == "file")
            {
                ParseFileDeclaration();
                continue;
            }
            // Skip attribute declarations and specifications
            if (_streamer.Current?.Value?.ToLowerInvariant() == "attribute")
            {
                SkipAttributeDeclaration();
                continue;
            }
            // Skip disconnect specifications
            if (_streamer.Current?.Value?.ToLowerInvariant() == "disconnect")
            {
                SkipDisconnectSpec();
                continue;
            }

            List<Variable> variables = new();
            string varType = _streamer.Current?.Value ?? string.Empty;
            if (!_isPort && !_isGeneric)
            {
                // Check for unknown/custom type at beginning of declaration
                // If next token after names is a custom type, skip this declaration
                if (_streamer.Current is { Type: not KEYWORDS } stray)
                {
                    // A declaration opens with its object class (or `type`, `alias`, …): text that starts a
                    // declaration without one (`kmila_broken;`) is skipped up to its ';', with GHDL's error at its
                    // line (M10, rule 26). The rest of a declaration another reader left unread is skipped as before.
                    if (_streamer.Previous is null or { Value: ";" or "is" })
                        _comparator.Diagnostics.AddConformance("GHDL-OBJECT-CLASS-EXPECTED", stray,
                            "object class keyword such as 'variable' is expected", "ignores this declaration up to its ';'", broken: true);
                    _streamer.SkipPastSemicolon();
                    continue;
                }
                _streamer.Expect(KEYWORDS);
            }
            bool colonMissing = false;
            while (_streamer.Current?.Value != ":")
            {
                _comparator.Design.ReservedNames.TryDeclare(_streamer, _comparator.Diagnostics); // `signal range : …` (I4i, C17)
                if (variables.Count > 0 && _streamer.Current is { Type: KEYWORDS } typeWord
                    && _streamer.Peek()?.Value is not (":" or ","))
                {
                    // `signal p, q std_logic;`: the ':' is missing; GHDL rejects it (rule 26).
                    _comparator.Diagnostics.AddConformance("GHDL-MISSING-COLON", typeWord,
                        $"':' is expected instead of \"{typeWord.Value}\"", "reads the declaration as if the ':' were there");
                    colonMissing = true;
                    break;
                }
                string varName = _streamer.Current?.Value ?? string.Empty;
                var nameToken = _streamer.Current;
                int namePosition = _streamer.Position;
                _streamer.Expect(IDENTIFIERS);
                if (_streamer.Current?.Value == ",")
                    _streamer.MoveNext();
                if (Variables.FirstOrDefault(v => v.Name.Equals(varName, StringComparison.OrdinalIgnoreCase)) is { } earlier)
                {
                    // A homograph spelled with other letter case (constant H_ACTIVE and signal h_active,
                    // literal RX_PARITY and signal rx_parity) is two objects to its author: GHDL rejects
                    // it; Kmila keeps them apart by their exact spelling (I7) — this declaration and the
                    // later uses spelled like it get a name of their own.
                    if (!string.Equals(earlier.Name, varName, StringComparison.Ordinal))
                    {
                        string own = $"{varName}__";
                        while (Variables.Concat(_comparator).Any(v => v.Name.Equals(own, StringComparison.OrdinalIgnoreCase))) own += "_";
                        _comparator.Diagnostics.AddConformance("GHDL-HOMOGRAPH", nameToken!,
                            $"identifier \"{varName.ToLowerInvariant()}\" already used for a declaration",
                            $"keeps \"{earlier.Name}\" and \"{varName}\" apart by their spelling (this one is shown as \"{own}\")");
                        foreach (var token in _streamer.Slice(namePosition, int.MaxValue))
                            if (token.Value == varName) token.Value = own;
                        variables.Add(new() { Name = own });
                        continue;
                    }
                    // GHDL rejects the second declaration; Kmila lets it replace the first (rule 26).
                    _comparator.Diagnostics.AddConformance("GHDL-DUPLICATE-DECLARATION", nameToken!,
                        $"identifier \"{varName.ToLowerInvariant()}\" already used for a declaration",
                        $"uses this declaration of \"{varName}\" in place of the earlier one");
                    Variables.Remove(earlier);
                }
                // Note: Don't check if varName is in _comparator here - we're DECLARING the variable,
                // not using it. Forward reference checks belong in initializer parsing.
                variables.Add(new() { Name = varName });
            }
            if (!colonMissing) _streamer.Expect(OPERATORS); // :

            // v0.16.1: Handle port direction - VHDL allows omitting direction (defaults to 'in')
            Constants.PortType portType = Constants.PortType.IN; // Default per VHDL spec
            if (_isPort || _isGeneric)
            {
                string currentVal = _streamer.Current?.Value?.ToLowerInvariant() ?? "";
                if (currentVal == "in" || currentVal == "out" || currentVal == "inout" || currentVal == "buffer")
                {
                    // Direction keyword present - parse it
                    portType = currentVal switch
                    {
                        "in" => Constants.PortType.IN,
                        "out" => Constants.PortType.OUT,
                        "inout" => Constants.PortType.INOUT,
                        "buffer" => Constants.PortType.BUFFER,
                        _ => Constants.PortType.IN
                    };
                    _streamer.MoveNext(); // Consume direction keyword
                }
                // If no direction keyword, portType stays as IN (default)
            }
            else if (varType.ToLowerInvariant() == "constant")
            {
                portType = Constants.PortType.IN;
            }

        retypePort:
            var mark = PeekTypeMark();
            var dataType = mark.Type;
            TypeDefinition? customTypeDef = mark.Custom;

            // If datatype is UNKNOWN and NOT in registry, skip this declaration
            if (dataType == Constants.DATATYPES.UNKNOWN && customTypeDef == null && !_isPort && !_isGeneric)
            {
                // F-G-04 extension (Phase G Ring 4 audit 2026-07-09): the
                // SourceElaborator inlines child architectures by promoting
                // their ports to top-level signals (renamed as
                // `<label>__<port>`) and their signals to top-level signals
                // (same rename scheme). When those child items are typed
                // with a package-declared subtype (`q16_t`, `opcode_t`, …),
                // the same drop-on-skip pattern that dropped ports also
                // drops the elaborated signals — every downstream reference
                // then fails with "Undeclared variable". Register the
                // signal name(s) as a placeholder Variable so name
                // resolution succeeds; arithmetic semantics remain the same
                // "best-effort STD_LOGIC_VECTOR width 32" as the port
                // fallback, but the elaborated top compiles.
                string fallbackSignalType = _streamer.Current?.Value ?? string.Empty;
                foreach (var v in variables)
                {
                    Variables.Add(new Variable
                    {
                        Name = v.Name,
                        Type = Constants.DATATYPES.STD_LOGIC_VECTOR,
                        Size = 32,
                        IsPort = false,
                        CustomTypeName = fallbackSignalType,
                    });
                }
                _streamer.SkipPastSemicolon();
                continue;
            }
            // For ports with unknown type, try to skip gracefully
            if (dataType == Constants.DATATYPES.UNKNOWN && customTypeDef == null && (_isPort || _isGeneric))
            {
                // Strictness: when the unknown port type is within Levenshtein
                // distance 2 of a canonical VHDL type name, fail loudly with a
                // "did you mean" hint. Catches STDLOGIC / STD_LGIC slips that
                // would otherwise be silently absorbed by the skip loop below.
                // Mirrors the check in Parser.Repositories.PortsParser — that
                // path isn't reachable from the App's pipeline, this one is.
                var typoTok = _streamer.Current;
                var suggestion = Constants.FindTypoSuggestion(typoTok?.Value ?? string.Empty, _comparator.Parser.Types);
                if (suggestion != null && typoTok is not null)
                {
                    // GHDL rejects the unknown type; Kmila uses the type it was surely meant to be (rule 26).
                    _comparator.Diagnostics.AddConformance("GHDL-UNKNOWN-TYPE", typoTok,
                        $"no declaration for \"{typoTok.Value.ToLowerInvariant()}\"",
                        $"reads the port type '{typoTok.Value}' as '{suggestion}' (did you mean '{suggestion}'?)");
                    typoTok.Value = suggestion;
                    typoTok.Type = KEYWORDS;
                    goto retypePort; // read the declaration's type again, now with the suggested name
                }
                // F-G-04 (Phase G audit 2026-07-09): package-declared subtypes
                // (e.g. `subtype q16_t is signed(31 downto 0);` in `types_pkg`)
                // don't currently make it into the headless pipeline's port
                // parser — `use work.types_pkg.all;` doesn't yet load the
                // parent package's subtype table into a scope this method
                // consults. Without this branch, `port (a : in q16_t; …)`
                // would silently drop `a` from `Variables`, and any process
                // sensitivity list or expression referencing `a` would fail
                // with "Undeclared variable 'a'". Register each port under a
                // best-effort placeholder type (STD_LOGIC_VECTOR, size 32) so
                // downstream name resolution succeeds. Arithmetic semantics
                // for signed/unsigned subtypes may not be honored, but that's
                // a strictly narrower gap than a dropped port.
                string fallbackTypeName = _streamer.Current?.Value ?? string.Empty;
                foreach (var v in variables)
                {
                    Variables.Add(new Variable
                    {
                        Name = v.Name,
                        Type = Constants.DATATYPES.STD_LOGIC_VECTOR,
                        Size = 32,
                        IsPort = _isPort,
                        PortType = portType,
                        CustomTypeName = fallbackTypeName,
                    });
                }
                // Skip to semicolon or closing paren of port list (not inner parens)
                int parenDepth = 0;
                while (_streamer.Current != null)
                {
                    if (_streamer.Current.Value == "(")
                        parenDepth++;
                    else if (_streamer.Current.Value == ")")
                    {
                        if (parenDepth == 0)
                            break; // This is the port list's closing paren
                        parenDepth--;
                    }
                    else if (_streamer.Current.Value == ";" && parenDepth == 0)
                        break;
                    _streamer.MoveNext();
                }
                if (_streamer.Current?.Value == ";")
                    _streamer.MoveNext();
                continue;
            }
            var subtype = ParseSubtypeIndication(mark);
            dataType = subtype.Type;
            int VectorSize = subtype.Width;

            // v0.13.0: Handle 'bus' keyword for guarded signals (e.g., signal x : std_logic_vector bus := ...)
            // The 'bus' keyword appears after the type to indicate a guarded/resolved signal
            if (_streamer.Current?.Value?.ToLowerInvariant() == "bus")
            {
                _streamer.MoveNext(); // Skip 'bus' keyword
            }

            object value = new();
            bool hasInitializer = false;
            string? callInitial = null;
            // Handle initialization with :=
            if (_streamer.Current?.Value == ":=")
            {
                hasInitializer = true;
                _streamer.Expect(OPERATORS); // consume ":="

                // The declared object's shape, so an aggregate initializer packs
                // against its record layout / array geometry; restored after.
                var prevShape = _currentShape;
                _currentShape = ShapeOf(subtype);

                // A subprogram local whose value reads names is computed at each call, never when it is read
                // (it may call a function whose locals do the same: math_real, fixed_pkg; C24b).
                callInitial = CallInitialOf(_streamer.Position, _currentShape);
                value = callInitial is not null ? new object()
                    : PhysicalTime.IsTimeMark(BaseTypeMark(subtype)) ? ParseTimeInitializer() : ParseInitializationValue();   // a time or a subtype of it (N6)

                _currentShape = prevShape;
            }
            // Handle "after" clause (skip it for now - temporal simulation not implemented)
            if (_streamer.Current?.Value?.ToLowerInvariant() == "after")
            {
                SkipAfterClause();
            }
            variables.ForEach(variable =>
            {
#if DEBUG
                if (_isPort && dataType == Constants.DATATYPES.STD_LOGIC_VECTOR)
                    Console.WriteLine($"[VariableSyntetizer] Creating port '{variable.Name}' with VectorSize={VectorSize}");
#endif
                // Without `:=` the object starts at its type's LRM default (T'left).
                object initValue = hasInitializer ? value : LrmDefault(subtype);
                // An aggregate or a concatenation read here takes the declared shape now (v3.2.7 C6).
                initValue = Shaped(initValue, subtype, variable);
                var newVar = new Variable()
                {
                    Name = variable.Name,
                    Type = dataType,
                    IsPort = _isPort,
                    PortType = portType,
                    // Mark arch-local constants so downstream (VCD exporter etc.)
                    // can distinguish them from signals. Audit F-G-03 (2026-07-09).
                    // Generics are constants too (fixed at elaboration).
                    IsConstant = _isGeneric || varType.Equals("constant", StringComparison.OrdinalIgnoreCase),
                    IsVariableObject = varType.ToLowerInvariant() is "variable" or "shared",
                    Size = VectorSize,  // Set Size BEFORE Value to avoid Size setter issues
                    Value = initValue,
                    HasInitializer = hasInitializer,
                    ScalarRange = subtype.ScalarRange,
                    RealRange = subtype.RealRange,
                };

                ApplyShape(newVar, subtype);
                newVar.CallRange = subtype.CallRange;
                newVar.CallInitial = callInitial;
                ConstrainByInitializer(newVar, subtype);
#if DEBUG
                if (_isPort && dataType == Constants.DATATYPES.STD_LOGIC_VECTOR)
                    Console.WriteLine($"[VariableSyntetizer] Created port '{newVar.Name}' actual Size={newVar.Size}");
#endif
                Variables.Add(newVar);
            });
            if ((_isPort || _isGeneric) && _streamer.Current?.Value != ";")
            {
                // We just finished a port/generic declaration but the next
                // token isn't `;` — and it isn't `)` either (the outer port
                // loop would already have broken on `)`). An identifier means the
                // user forgot the `;` between two consecutive declarations: GHDL
                // rejects it, Kmila reads the next declaration (rule 26).
                if (_streamer.Current is { Type: IDENTIFIERS } nextName && _streamer.Previous is { } last)
                {
                    // Placed on the next declaration, where GHDL reports it.
                    _comparator.Diagnostics.AddConformance("GHDL-MISSING-SEMICOLON", nextName,
                        "';' or ')' expected after interface",
                        $"ends the declaration after '{last.Value}' and reads '{nextName.Value}' as the next one");
                    continue;
                }
                break;
            }
            if (_streamer.Current is { Type: KEYWORDS } following && _streamer.Previous is { } end
                && (following.Value.Equals("begin", StringComparison.OrdinalIgnoreCase) || IsDeclarationWord(following.Value)))
            {
                // The `;` of this declaration is missing and the next one (or the body) begins.
                _comparator.Diagnostics.AddConformance("GHDL-MISSING-SEMICOLON", end,
                    "missing \";\" at end of object declaration",
                    $"ends the declaration after '{end.Value}' and reads '{following.Value}' as what follows it");
                continue;
            }
            _streamer.Expect(OPERATORS); // ;
            if (ParseTrace.Enabled)
                ParseTrace.Log($"decl-end='{_declToken}' @{_declStartLine} next='{_streamer.Current?.Value}'");
        }
        CheckRegionBodies();
    }

    /// <summary>
    /// Gets the value of a variable.
    /// </summary>
    /// <returns>The value of the variable.</returns>
    private object GetVariableValue() {
        object varValue = null!;
        _streamer.SetRollBack();
        string rawOperation = string.Empty;
        int index = 0;
        int parenDepth = 0;
        // Stop at 'downto', 'to', or ')' at depth 0 - these are range/bound delimiters
        // We need to track parenthesis depth for expressions like (2 * DATA_WIDTH) - 1
        while (_streamer.Current != null)
        {
            string? currentVal = _streamer.Current?.Value;
            string? currentValLower = currentVal?.ToLowerInvariant();

            // Check for terminators only at depth 0
            if (parenDepth == 0)
            {
                if (currentValLower == "downto" || currentValLower == "to" ||
                    currentVal == ")" || currentVal == ";")
                    break;
            }

            // Track parenthesis depth
            if (currentVal == "(")
                parenDepth++;
            else if (currentVal == ")")
                parenDepth--;

            index++;
            rawOperation += $"{currentVal} ";
            _streamer.MoveNext();
        }
        _streamer.RollBack();
        rawOperation = rawOperation.Trim();
        if (!String.IsNullOrEmpty(rawOperation))
        {
            string[] basicOps = ["**", "*", "-", "+", "/"];
            if (basicOps.Any(rawOperation.Contains))
            {
                // A bound or initial value with arithmetic (v3.2.4 I: compiled, never an Operation without a target).
                varValue = ElaborationValue.Of(rawOperation, _comparator, _streamer.Current?.SourceLine ?? 0,
                    $"the value '{rawOperation}'", requireStatic: false).Value!;
                for (int i = 0; i < index; _streamer?.MoveNext(), i++) ;
                return varValue;
            }
        }
        if (_streamer.Current?.Type == IDENTIFIERS)
        {
            string identifierName = _streamer.Current.Value;

            // Check if this is a standard function call like clog2(DEPTH)
            _streamer.SetRollBack();
            _streamer.MoveNext(); // move past identifier
            if (_streamer.Current?.Value == "(")
            {
                // This is a function call
                _streamer.MoveNext(); // consume '('

                // Parse arguments
                List<object> args = new();
                int argDepth = 1;
                string argExpr = "";
                while (_streamer.Current != null && argDepth > 0)
                {
                    if (_streamer.Current.Value == "(") argDepth++;
                    else if (_streamer.Current.Value == ")") argDepth--;

                    if (argDepth > 0)
                    {
                        if (_streamer.Current.Value == "," && argDepth == 1)
                        {
                            // End of argument
                            if (!string.IsNullOrWhiteSpace(argExpr))
                            {
                                // Try to evaluate the argument
                                var argVar = _comparator.FirstOrDefault(p => p.Name.Equals(argExpr.Trim(), StringComparison.OrdinalIgnoreCase));
                                if (!ReferenceEquals(argVar, null))
                                    args.Add(argVar.Value ?? 0);
                                else if (int.TryParse(argExpr.Trim(), out int argInt))
                                    args.Add(argInt);
                                else
                                    args.Add(argExpr.Trim());
                            }
                            argExpr = "";
                        }
                        else
                        {
                            argExpr += _streamer.Current.Value + " ";
                        }
                        _streamer.MoveNext();
                    }
                }

                // Add last argument
                if (!string.IsNullOrWhiteSpace(argExpr))
                {
                    var argVar = _comparator.FirstOrDefault(p => p.Name.Equals(argExpr.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (!ReferenceEquals(argVar, null))
                        args.Add(argVar.Value ?? 0);
                    else if (int.TryParse(argExpr.Trim(), out int argInt))
                        args.Add(argInt);
                    else
                        args.Add(argExpr.Trim());
                }

                _streamer.MoveNext(); // consume ')'

                // Check if it's a standard function
                if (StandardFunctions.IsStandardFunction(_comparator.Design.Packages, identifierName))
                {
                    varValue = StandardFunctions.EvaluateFunction(Ir.Values.EvalContext.Elaboration(_comparator.Design), identifierName, args.ToArray(), _comparator);
                }
                else
                {
                    // Unknown function - return 0 as default
                    varValue = 0;
                }
                return varValue;
            }
            else
            {
                // Not a function call - roll back and treat as variable
                _streamer.RollBack();
            }

            // Look up in the comparator (ports/generics) first, then in already-declared
            // Variables (constants/signals from this same pass). Without checking
            // Variables, expressions like `unsigned(FIFO_ADDR_WIDTH - 1 downto 0)`
            // that reference an earlier `constant FIFO_ADDR_WIDTH := log2ceil(...);`
            // would fail even though the constant is in scope.
            string lookupName = _streamer.Current?.Value ?? string.Empty;
            varValue = _comparator.FirstOrDefault(p => p.Name.Equals(lookupName, StringComparison.OrdinalIgnoreCase))?.Value!;
            if (varValue == null)
            {
                varValue = Variables.FirstOrDefault(p => p.Name.Equals(lookupName, StringComparison.OrdinalIgnoreCase))?.Value!;
            }
            if (varValue == null)
            {
                // Last-chance fallback: register an implicit placeholder so synthesis
                // can continue. Real value is unknown, but downstream sizing falls
                // back to defaults (size=1) and we keep the test moving instead of
                // throwing on every forward reference. Use int 0 so consumers
                // (Convert.ToInt32 in range arithmetic) don't fault.
                Variables.Add(new Variable { Name = lookupName, Value = 0 });
                varValue = 0;
            }
            _streamer.Expect(IDENTIFIERS);
        }
        else
        {
            varValue = _streamer.Current?.Value!;
            _streamer.Expect(LITERALS);
        }
        return varValue;
    }

    /// <summary>
    /// Parses initialization value after := operator.
    /// Handles literals, hex strings, aggregates (others => '0'), expressions, and concatenations.
    /// </summary>
    /// <returns>The parsed initialization value.</returns>
    private object ParseInitializationValue()
    {
        object value = new();

        // An initial value that is an expression (`2**N-1`, C22): evaluated whole at elaboration
        // (each branch below reads a single literal, name or call).
        if (_streamer.Current?.Value != "(" && ExpressionUpTo([";", ")"]) is { } expression)
            return ComputedInitialValue(expression.Text, expression.Line);

        // Check for aggregate expression like (others => '0')
        if (_streamer.Current?.Value == "(")
        {
            value = ParseAggregateOrExpression();
        }
        // Check for hex literal like x"FF"
        else if (_streamer.Current?.Value?.ToLowerInvariant().StartsWith("x\"", StringComparison.Ordinal) == true ||
                 _streamer.Current?.Value?.StartsWith("X\"", StringComparison.Ordinal) == true)
        {
            value = ParseHexLiteral(_streamer.Current.Value);
            _streamer.MoveNext();
        }
        // Check for time value (number followed by time unit)
        else if (_streamer.Current?.Type == LITERALS)
        {
            // Remove quotes from string literals for vectors
            value = _streamer.Current.Value?.Replace("\"", "").Replace("'", "") ?? string.Empty;
            _streamer.MoveNext();

            // Check if followed by time unit
            if (_streamer.Current?.Type == TIME_VARIABLES)
            {
                // Store as string with unit for now
                value = $"{value} {_streamer.Current.Value}";
                _streamer.MoveNext();
            }
        }
        // Check for boolean or keyword literal
        else if (_streamer.Current?.Type == KEYWORDS)
        {
            value = _streamer.Current.Value?.ToLowerInvariant() == "true";
            _streamer.MoveNext();
        }
        // Function call (`init_matrix(ROWS, COLS, x)`, `to_signed(0, W)`): evaluated
        // now when it can be; otherwise the object keeps its default value.
        else if (_streamer.Current?.Type == IDENTIFIERS && _streamer.Peek()?.Value == "(")
        {
            int line = _streamer.Current.SourceLine;
            string call = _streamer.Current.Value;
            _streamer.MoveNext();
            value = ComputedInitialValue($"{call} ( {string.Join(" ", ReadParenthesized())} )", line);
        }
        // A field of a record object (`R.a`, one selector token): computed now (C11).
        else if (_streamer.Current is { Type: FIELD_SELECTOR or QUALIFIED_IDENTIFIERS } selected && NamesComputedValue(selected.Value))
        {
            value = ComputedInitialValue(selected.Value, selected.SourceLine);
            _streamer.MoveNext();
        }
        // Check for identifier reference
        else if (_streamer.Current?.Type == IDENTIFIERS)
        {
            // First check comparator (ports/generics), then Variables (constants/signals being declared),
            // then the package constants in scope (G137: a generic whose default is `SYS_CLK_FREQ`).
            var refVar = _comparator.FirstOrDefault(p => p.Name.Equals(_streamer.Current?.Value, StringComparison.OrdinalIgnoreCase));
            if (ReferenceEquals(refVar, null))
            {
                refVar = Variables.FirstOrDefault(p => p.Name.Equals(_streamer.Current?.Value, StringComparison.OrdinalIgnoreCase));
            }
            string name = _streamer.Current?.Value ?? string.Empty;
            refVar ??= _comparator.Design.Packages.GetConstant(name);
            // C11: a function called without parentheses (`:= f`) or a field of a record object
            // (`:= R.a`) is computed now; any other name (an enumeration literal) stays as written.
            value = ReferenceEquals(refVar, null) && NamesComputedValue(name)
                ? ComputedInitialValue(name, _streamer.Current!.SourceLine)
                : refVar?.Value ?? name;
            _streamer.MoveNext();
        }
        else
        {
            // Skip unknown token
            _streamer.MoveNext();
        }

        // An arithmetic chain after the first operand (`2**N`, `W + 2 * K`) is folded with
        // precedence when static (G102); otherwise the first operand stands, as before.
        if (TryFoldInitializerChain(value) is int folded) value = folded;

        // Handle concatenation operator &
        // E.g., "0000" & A or x"FF" & B
        while (_streamer.Current?.Value == "&")
        {
            _streamer.MoveNext(); // skip '&'

            // Parse the right operand
            object rightValue = new();
            if (_streamer.Current?.Value == "(")
            {
                rightValue = ParseAggregateOrExpression();
            }
            else if (_streamer.Current?.Value?.ToLowerInvariant().StartsWith("x\"", StringComparison.Ordinal) == true)
            {
                rightValue = ParseHexLiteral(_streamer.Current.Value);
                _streamer.MoveNext();
            }
            else if (_streamer.Current?.Type == LITERALS)
            {
                rightValue = _streamer.Current.Value?.Replace("\"", "").Replace("'", "") ?? string.Empty;
                _streamer.MoveNext();
            }
            else if (_streamer.Current?.Type == IDENTIFIERS)
            {
                // Reference to another signal/variable - try to get its value
                var refVar = _comparator.FirstOrDefault(p => p.Name.Equals(_streamer.Current?.Value, StringComparison.OrdinalIgnoreCase));
                if (!ReferenceEquals(refVar, null))
                {
                    // If it's a port or has size info, use U padding
                    if (refVar.IsPort && refVar.Size > 0)
                    {
                        rightValue = new string('U', refVar.Size);
                    }
                    else if (refVar.Value != null && refVar.Value.ToString() != "System.Object")
                    {
                        rightValue = refVar.Value.ToString()?.Replace("\"", "").Replace("'", "") ?? string.Empty;
                    }
                    else if (refVar.Size > 0)
                    {
                        rightValue = new string('U', refVar.Size);
                    }
                    else
                    {
                        rightValue = string.Empty;
                    }
                }
                else
                {
                    // Can't resolve - use placeholder with same size as declared or unknown
                    rightValue = string.Empty;
                }
                _streamer.MoveNext();
            }
            else
            {
                _streamer.MoveNext();
                rightValue = string.Empty;
            }

            // Concatenate the values
            string leftStr = value?.ToString()?.Replace("\"", "").Replace("'", "") ?? string.Empty;
            string rightStr = rightValue?.ToString()?.Replace("\"", "").Replace("'", "") ?? string.Empty;

            // An operand without a value here (an object that has none yet, or a name that is not one):
            // the declared object takes the shape with 'U' elements (Shaped).
            if (string.IsNullOrEmpty(rightStr) || rightValue is OthersInitial || value is OthersInitial or UnknownConcatenation)
            {
                value = new UnknownConcatenation(leftStr, _streamer.Previous?.Value ?? "&");
            }
            else
            {
                value = leftStr + rightStr;
            }
        }

        return value;
    }

    /// <summary>
    /// After the first operand <paramref name="first"/> of an initializer, consumes the
    /// rest of an arithmetic chain (up to <c>; ) , &amp;</c>) and folds it with
    /// <see cref="StaticExpression"/> (precedence, <c>**</c>, <c>mod</c>/<c>rem</c>);
    /// null when no operator follows or the chain is not static here.
    /// </summary>
    private int? TryFoldInitializerChain(object first)
    {
        if (_streamer.Current?.Value?.ToLowerInvariant() is not ("+" or "-" or "*" or "/" or "**" or "mod" or "rem"))
            return null;
        var text = new System.Text.StringBuilder(first?.ToString());
        int depth = 0;
        while (_streamer.Current is { } t && !(depth == 0 && t.Value is ";" or ")" or "," or "&"))
        {
            if (t.Value == "(") depth++; else if (t.Value == ")") depth--;
            text.Append(' ').Append(t.Value);
            _streamer.MoveNext();
        }
        return StaticExpression.TryEvaluate(text.ToString(), ConstantLookup(), out long value) ? (int)value : null;
    }

    /// <summary>The constants (and generics) visible here, then package constants, as a <see cref="StaticExpression"/> lookup.</summary>
    private Func<string, string?> ConstantLookup() => StaticExpression.ConstantsIn(_comparator.Design.Packages, Variables, _comparator);

    /// <summary>
    /// Parses an aggregate expression like (others => '0') or a parenthesized expression.
    /// Bench bug #19: also recognises positional aggregates
    /// (`("10101010", "10111011", ...)`) used to initialise constant arrays,
    /// and returns them as a contiguous bitstring (element 0 first) so
    /// indexed reads via [[DeferredIndex]] / [[DynamicIndex]] can slice cleanly.
    /// Without this branch the parser fell into the generic stringify-tokens
    /// fallback below, which produced an unparseable `(  "..."  ,  "..."  )`
    /// blob and broke every `rom(addr)` lookup.
    /// </summary>
    private object ParseAggregateOrExpression()
    {
        // Check for 'others' keyword
        if (_streamer.Peek()?.Value?.ToLowerInvariant() == "others")
        {
            _streamer.MoveNext(); // consume '('
            _streamer.MoveNext(); // consume 'others'
            if (_streamer.Current?.Value == "=>")
            {
                _streamer.MoveNext(); // consume '=>'
            }
            // Get the default value. A nested aggregate (`others => (others => '0')`,
            // an array of vectors) fills every element, so its fill is the outer one.
            string defaultValue;
            if (_streamer.Current?.Value == "(")
            {
                var inner = ParseAggregateOrExpression();
                defaultValue = inner is OthersInitial nested ? nested.Fill : inner?.ToString() ?? "0";
            }
            else
            {
                defaultValue = _streamer.Current?.Value?.Replace("'", "").Replace("\"", "") ?? "0";
                _streamer.MoveNext(); // consume the value
            }
            _streamer.MoveNext(); // consume ')'

            // Filled to the declared shape by the declaration (Shaped).
            return new OthersInitial(defaultValue);
        }

        var tokens = ReadParenthesized();

        // An aggregate packs against the declared object's shape (records,
        // arrays, vectors); without a shape only positional elements can be
        // placed (concatenated as written).
        string group = string.Join(" ", tokens);
        if (Aggregate.IsAggregate(group) && (_currentShape != null || !group.Contains("=>")))
        {
            var scope = _comparator.With(_comparator);
            scope.UnionWith(Variables);
            return Aggregate.Parse(group, _currentShape, scope).Bits(Ir.Values.EvalContext.Elaboration(_comparator.Design));
        }

        // A parenthesized literal is the literal (`("0110")`, G96: the `(` was kept as element 0).
        if (tokens.Count == 1 && HdlLiteral.TryBits(tokens[0], out string bits)) return bits;

        // A regular parenthesized expression: kept as text.
        return ("(" + string.Concat(tokens.Select(t => t + " ")) + ")").Trim();
    }

    /// <summary>
    /// Parses a hex literal like x"FF" into a binary string.
    /// </summary>
    private string ParseHexLiteral(string hexLiteral)
    {
        // Remove x" prefix and " suffix
        string hex = hexLiteral.Substring(2, hexLiteral.Length - 3);
        return HdlLiteral.HexBits(hex);
    }

    /// <summary>
    /// Skips the 'after' timing clause (not implemented for simulation).
    /// </summary>
    private void SkipAfterClause()
    {
        _streamer.MoveNext(); // consume 'after'

        // Skip the time value
        if (_streamer.Current?.Type == LITERALS)
        {
            _streamer.MoveNext();
        }

        // Skip the time unit
        if (_streamer.Current?.Type == TIME_VARIABLES)
        {
            _streamer.MoveNext();
        }
    }

    /// <summary>
    /// Skips a component declaration until 'end component;'
    /// </summary>
    private void SkipComponentDeclaration()
    {
        int _iter = 0;
        ParseTrace.Log($"begin@{(_streamer.Current?.Line ?? 0) + 1}");
        // Skip 'component' keyword
        _streamer.MoveNext();

        // Skip until we find 'end component' or 'end <component_name>'
        while (_streamer.Current != null)
        {
            ParseTrace.Step(ref _iter, _streamer, _currentCt);
            string val = _streamer.Current.Value.ToLowerInvariant();

            // Safety check: if we hit 'begin', we've gone too far
            if (val == "begin" || val == _breaker)
            {
                break;
            }

            if (val == "end")
            {
                _streamer.MoveNext(); // skip 'end'
                if (_streamer.Current == null) break;

                string nextVal = _streamer.Current.Value.ToLowerInvariant();
                if (nextVal == "component" || _streamer.Current.Type == IDENTIFIERS)
                {
                    _streamer.MoveNext(); // skip 'component' or component name
                    // Optionally skip the component name if it was 'component'
                    if (_streamer.Current?.Type == IDENTIFIERS)
                    {
                        _streamer.MoveNext();
                    }
                    if (_streamer.Current?.Value == ";")
                    {
                        _streamer.MoveNext(); // skip ';'
                    }
                    break;
                }
            }
            _streamer.MoveNext();
        }
    }

    /// <summary>An initializer <c>(others => Fill)</c>: it takes the declared object's shape (<see cref="Shaped"/>).</summary>
    private sealed record OthersInitial(string Fill);

    /// <summary>
    /// An initializer <c>Left &amp; …</c> with an operand that has no value when the declaration is read: the declared
    /// object takes its shape with <c>'U'</c> elements (<see cref="Shaped"/>).
    /// </summary>
    private sealed record UnknownConcatenation(string Left, string Operator);

    /// <summary>
    /// The initial value of <paramref name="declared"/> (of <paramref name="subtype"/>) when the initializer is an
    /// aggregate or a concatenation read without a value: <paramref name="value"/> filled to the declared width (a null
    /// range, <c>(0 downto 1)</c>, is empty); anything else as it is. An <c>others</c> aggregate for an object with no
    /// index range is what GHDL rejects (LRM 9.3.3.3): it is the empty vector, with the notice (rule 26).
    /// </summary>
    private object Shaped(object value, SubtypeIndication subtype, Variable declared)
    {
        switch (value)
        {
            case OthersInitial others:
                if (subtype.Width == 0 && subtype.Left is null && subtype.Custom is null && subtype.CallRange is null)
                    _comparator.Diagnostics.AddConformance("GHDL-OTHERS-NO-SHAPE", declared.Name,
                        "'others' is not allowed in an aggregate whose index range its context does not give (LRM 9.3.3.3)",
                        $"\"{declared.Name}\" has no index range: its initial value '(others => {others.Fill})' is the empty vector; " +
                        "constrain the declaration (std_logic_vector(7 downto 0)) or give the aggregate its range",
                        _streamer.Previous?.SourceLine ?? 0);
                return new string(others.Fill.Length > 0 ? others.Fill[0] : '0', subtype.Width);
            case UnknownConcatenation:
                return new string('U', subtype.Width);
            default:
                return value;
        }
    }

    /// <summary>
    /// A parsed subtype indication — type mark plus optional constraint — as the
    /// object it declares will hold it: storage type, width in characters, the
    /// declared range as written, the user type (if any) and, for integers,
    /// whether the range needs a sign bit.
    /// </summary>
    private readonly record struct SubtypeIndication(
        Constants.DATATYPES Type, TypeDefinition? Custom, int Width,
        int? Left, int? Right, bool IsDownto, bool Signed,
        string TypeName = "", long? ScalarLeft = null, (long Low, long High)? ScalarRange = null, string? CallRange = null,
        double? RealLeft = null, (double Low, double High)? RealRange = null);

    /// <summary>
    /// The LRM initial value of an object of <paramref name="subtype"/> declared without
    /// <c>:=</c> (<c>T'left</c>): std_logic <c>'U'</c> (vectors all <c>'U'</c>), bit <c>'0'</c>,
    /// boolean FALSE, an integer its range's left bound (<c>integer'left</c> when unconstrained), a real its range's
    /// left bound (<c>real'left</c>, the most negative real, when unconstrained; v3.3.2 D, H6),
    /// an enumeration its first literal, a record/array field by field, character NUL.
    /// </summary>
    private object LrmDefault(SubtypeIndication subtype)
    {
        if (subtype.Custom is { } custom && custom.Kind is TypeKind.Record or TypeKind.Enumeration or TypeKind.Array)
            return custom.GetDefaultValue(_comparator.Design.Packages.NumericIsBit);
        return subtype.Type switch
        {
            Constants.DATATYPES.STD_LOGIC => "U",
            Constants.DATATYPES.STD_LOGIC_VECTOR => new string(TypeMarks.LogicLeft(BaseTypeMark(subtype), subtype.Type, _comparator.Design.Packages.NumericIsBit), subtype.Width),
            Constants.DATATYPES.BIT => "0",
            Constants.DATATYPES.BOOLEAN => false,
            Constants.DATATYPES.INTEGER or Constants.DATATYPES.NATURAL =>
                // Each branch boxed with its own type: a real a double, an integer (and time) a long, as it always was.
                PhysicalTime.IsTimeMark(BaseTypeMark(subtype)) ? subtype.ScalarRange?.Low ?? long.MinValue   // time'left, or its subtype's
                : BaseTypeMark(subtype) == "real" ? (object)(subtype.RealLeft ?? -double.MaxValue)
                : (long)(int)(subtype.ScalarLeft ?? int.MinValue),
            Constants.DATATYPES.STRING => new string('\0', subtype.Width),
            Constants.DATATYPES.CHARACTER => "\0",
            _ => new object(),
        };
    }

    /// <summary>
    /// An object of an unconstrained array type of records or vectors takes its
    /// range from its initializer (<c>constant p : pattern_array := ((…), (…))</c>
    /// → <c>0 to 1</c>), as the LRM constrains it (G99: it stayed <c>0 downto 0</c>).
    /// </summary>
    private static void ConstrainByInitializer(Variable v, SubtypeIndication subtype)
    {
        if (subtype.Custom is not { Kind: TypeKind.Array, IsUnconstrained: true } t || v.ElementSize <= 1
            || v.Value is not string bits || bits.Length == 0 || bits.Length % v.ElementSize != 0)
            return;
        int count = bits.Length / v.ElementSize;
        v.SetDeclaredRange(t.UnconstrainedLow, t.UnconstrainedLow + count - 1, isDownto: false);
        v.ArrayLength = count;
        v.Size = bits.Length;
    }

    /// <summary>The low bound of the predefined integer subtypes (<c>natural</c> → 0, <c>positive</c> → 1); null for any other name.</summary>
    private static long? IntegerSubtypeLow(string name) => name switch { "natural" => 0, "positive" => 1, _ => null };

    /// <summary>A template object of <paramref name="subtype"/> (record fields, array elements, initializer shape).</summary>
    private Variable ShapeOf(SubtypeIndication subtype) =>
        ApplyShape(new Variable { Type = subtype.Type, Size = subtype.Width, ScalarRange = subtype.ScalarRange, RealRange = subtype.RealRange }, subtype);

    /// <summary>
    /// Gives <paramref name="v"/> the shape declared by <paramref name="subtype"/>:
    /// declared range, array geometry (element width, element template, range of
    /// every constrained array — also arrays of scalars, so <c>array (0 to 7)</c>
    /// indexes ascending), record layout and user/enum type names. The single
    /// place objects, record fields and array elements get their shape.
    /// </summary>
    private Variable ApplyShape(Variable v, SubtypeIndication subtype)
    {
        v.TypeMark = BaseTypeMark(subtype);
        if (subtype.Left is int left && subtype.Right is int right)
            v.SetDeclaredRange(left, right, subtype.IsDownto);
        var t = subtype.Custom;
        switch (t?.Kind)
        {
            case TypeKind.Array:
                t.ShapeArray(v);
                break;
            case TypeKind.Record:
                v.Layout = t.Layout;
                v.CustomTypeName = t.Name;
                break;
            case TypeKind.Enumeration:
                // Kept apart from CustomTypeName so the case numeric/exhaustiveness
                // gates that key on CustomTypeName are unaffected (precise-C10). A subtype's objects are of its
                // enumeration (its literals), with the positions it takes as their range (v3.3.3 N6).
                v.EnumTypeName = t.RootName ?? t.Name;
                v.EnumLiterals = t.EnumValues;
                if (t.EnumRange is var (low, high)) v.ScalarRange = (low, high);
                break;
        }
        return v;
    }

    /// <summary>
    /// The local declarations of a subprogram (function or procedure) up to its
    /// body's <c>begin</c>, read with its <paramref name="parameters"/> and the
    /// enclosing objects and types in scope, seeing what its body sees (<paramref name="seen"/>;
    /// its nested subprograms are declared in <paramref name="region"/>).
    /// </summary>
    private List<Variable> ParseSubprogramLocals(List<ParameterDefinition> parameters, Visibility? seen, string region)
    {
        var scope = _comparator.With(_comparator, seen);
        scope.UnionWith(Variables);
        foreach (var p in parameters) scope.Add(p.CreateVariable(_comparator.Design.Packages));
        var types = new TypeRegistry();
        foreach (var t in (_typeRegistry?.Types.Values ?? []).Concat(ParsedTypes.Types.Values)) types.TryRegister(t);
        _subprogramTypes = types;
        return ParseSubprogramLocals(scope, types, region);
    }

    /// <summary>
    /// The declarative part of a subprogram, up to its <c>begin</c>, one declaration at a
    /// time with the shared declaration parser. A declaration whose range or initial
    /// value depends on the parameters (<c>integer range 0 to s'length</c>,
    /// <c>:= 2 ** (bits - 1)</c>) is elaborated at each call in VHDL; it is kept typed
    /// by its type mark only, so valid code is never rejected. A nested subprogram
    /// makes the whole part go through the parser at once, declaring it in <paramref name="nestedIn"/>
    /// and compiling its body when this reader does (G152: a package body's are compiled after the scan).
    /// </summary>
    private List<Variable> ParseSubprogramLocals(AnalysisScope scope, TypeRegistry types, string nestedIn)
    {
        var locals = new List<Variable>();
        if (string.Equals(_streamer.Current?.Value, "begin", StringComparison.OrdinalIgnoreCase)) return locals;
        int regionStart = _streamer.Position, regionEnd = regionStart, depth = 0;
        bool nestedSubprogram = false;
        for (var t = _streamer.Slice(regionStart, int.MaxValue); regionEnd - regionStart < t.Count; regionEnd++)
        {
            string v = t[regionEnd - regionStart].Value.ToLowerInvariant();
            if (v is "function" or "procedure") nestedSubprogram = true;
            if (v == "(") depth++; else if (v == ")") depth--;
            else if (v == "begin" && depth == 0 && !nestedSubprogram) break;
        }
        if (nestedSubprogram)
        {
            // A nested subprogram of a package's subprogram (float_pkg's Nextafter declares its own "=" and ">",
            // C24b) is the package's too: its file, and no caller's objects in sight.
            var whole = new VariableSyntetizer(_streamer, scope, TypeRegistry: types)
                { _subprogramRegion = true, _package = _package, _region = nestedIn, _sourceFile = _sourceFile, _checkBodies = _checkBodies };
            whole.Syntetize(_currentCt);
            return [.. whole.Variables];
        }
        var region = _streamer.Slice(regionStart, regionEnd);
        int start = 0;
        depth = 0;
        for (int i = 0; i < region.Count; i++)
        {
            if (region[i].Value == "(") depth++;
            else if (region[i].Value == ")") depth--;
            if (region[i].Value != ";" || depth != 0) continue;
            var decl = region.Skip(start).Take(i - start + 1).ToList();
            start = i + 1;
            var stream = new TokenStream([.. decl, new Token("begin", KEYWORDS)]);
            try
            {
                var parser = new VariableSyntetizer(stream, scope.Nested(locals), TypeRegistry: types) { _subprogramRegion = true };
                parser.Syntetize(_currentCt);
                locals.AddRange(parser.Variables);
                foreach (var t in parser.ParsedTypes.Types.Values) types.TryRegister(t);
            }
            catch (Exception e) when (e is ParserException or TokenStream.StreamerException)
            {
                // Not static here (it depends on the parameters): an object keeps its type
                // mark; another declaration (an attribute specification…) declares no object.
                int colon = decl.FindIndex(t => t.Value == ":");
                if (decl[0].Value.ToLowerInvariant() is not ("variable" or "constant") || colon < 0 || colon + 1 >= decl.Count) continue;
                string mark = decl[colon + 1].Value;
                foreach (var name in decl.Skip(1).Take(colon - 1).Where(t => t.Type == IDENTIFIERS))
                    locals.Add(new Variable(name.Value, string.Empty, Variable.GetDatatype(mark)) { TypeMark = mark.ToLowerInvariant() });
            }
        }
        while (_streamer.Position < regionEnd) _streamer.MoveNext();
        return locals;
    }

    /// <summary>
    /// A file declaration: <c>file f : text open read_mode is "name";</c> (or the
    /// VHDL-87 <c>is in "name"</c>): read mode opens the file for <c>readline</c>, write and
    /// append modes for <c>writeline</c> (<see cref="TextioFiles"/>).
    /// </summary>
    private void ParseFileDeclaration()
    {
        var start = _streamer.Current!;
        _streamer.MoveNext(); // file
        var names = new List<string>();
        while (_streamer.Current is { Type: IDENTIFIERS } n)
        {
            names.Add(n.Value);
            _streamer.MoveNext();
            if (_streamer.Current?.Value == ",") _streamer.MoveNext(); else break;
        }
        var words = new List<Token>();
        while (_streamer.Current is { } t && t.Value != ";") { words.Add(t); _streamer.MoveNext(); }
        if (_streamer.Current?.Value == ";") _streamer.MoveNext();
        string? path = words.FirstOrDefault(w => w.IsStringLiteral)?.Value.Trim('"');
        // VHDL-93 modes, and the VHDL-87 `is in|out "name"` (C10: written files go outside the project).
        var mode = words.Any(w => w.Value.Equals("append_mode", StringComparison.OrdinalIgnoreCase)) ? TextioFiles.Mode.Append
            : words.Any(w => w.Value.Equals("write_mode", StringComparison.OrdinalIgnoreCase) || w.Value.Equals("out", StringComparison.OrdinalIgnoreCase)) ? TextioFiles.Mode.Write
            : TextioFiles.Mode.Read;
        foreach (var name in names)
        {
            var file = new Variable(name, string.Empty, Constants.DATATYPES.UNKNOWN) { TypeMark = "text" };
            if (path is not null) TextioFiles.Declare(_comparator.Design, file, path, mode);
            Variables.Add(file);
        }
    }

    /// <summary>
    /// The initial value of a <c>time</c> object (<c>:= 4 ns</c>, <c>:= PERIOD / 2</c>):
    /// the expression up to the declaration's end, in femtoseconds.
    /// </summary>
    private object ParseTimeInitializer()
    {
        var tokens = new List<string>();
        int depth = 0;
        while (_streamer.Current is { } t && !(depth == 0 && (t.Value == ";" || t.Value == ")")))
        {
            if (t.Value == "(") depth++;
            else if (t.Value == ")") depth--;
            tokens.Add(t.Value);
            _streamer.MoveNext();
        }
        string text = string.Join(" ", tokens);
        // Generics (`PERIOD`) and the objects declared so far; an expression over
        // signals is kept as text and evaluated where it is used (`wait for`, `after`).
        return TimeExpr.TryEvaluateFs(text, _comparator.Nested(Variables), out long fs) ? fs : text;
    }

    /// <summary>
    /// The type mark an object of <paramref name="subtype"/> has: the predefined
    /// or user type a user subtype constrains (its base, recursively), else the
    /// written mark — <c>subtype byte is signed(7 downto 0)</c> gives <c>signed</c>.
    /// </summary>
    private string BaseTypeMark(SubtypeIndication subtype)
    {
        var t = subtype.Custom;
        for (int guard = 0; t is { Kind: TypeKind.Subtype } && guard < 16; guard++)
        {
            string baseName = t.BaseTypeName.ToLowerInvariant();
            var next = _comparator.Design.Packages.PackageType(baseName);
            if (next is null || ReferenceEquals(next, t)) return baseName;
            t = next;
        }
        return (t?.Name ?? subtype.TypeName).ToLowerInvariant();
    }

    /// <summary>
    /// Reads (without consuming) the type mark at the cursor and resolves a
    /// user type: local registry, this parser's types, then package types.
    /// </summary>
    private (Constants.DATATYPES Type, string Name, TypeDefinition? Custom) PeekTypeMark()
    {
        string name = Variable.CanonicalMark(_streamer.Current?.Value ?? string.Empty);
        var type = Variable.GetDatatype(name);
        TypeDefinition? custom = type != Constants.DATATYPES.UNKNOWN ? null
            : _typeRegistry?.Get(name) ?? ParsedTypes.Get(name) ?? VisiblePackageType(name, _streamer.Current)
              ?? (name == "delay_length" ? TypeDefinition.DelayLength : null);   // std.standard's (v3.3.3 N6)
        return (type, name, custom);
    }

    /// <summary>
    /// A package's type by its mark as this text sees it (v3.2.7 C8, G139): a selected name (<c>work.pkg.t</c>,
    /// <c>pkg.t</c>) names that package's; a simple name the one its regions or <c>use</c> clauses make visible. One only a
    /// package it does not see declares is still taken, and reported at <paramref name="at"/> (rule 26).
    /// </summary>
    private TypeDefinition? VisiblePackageType(string mark, Token? at)
    {
        var packages = _comparator.Design.Packages;
        if (mark.Split('.') is [.., var package, var simple]) return packages.TypeIn(package, simple);
        var type = packages.PackageType(mark, _comparator.Visibility, out bool visible);
        if (type is not null && !visible && at is not null) _comparator.ReportNotVisible(mark, at.SourceLine);
        // A package's scalar subtype is read as its base type (no TypeDefinition); only its visibility is reported (C8).
        else if (type is null && at is not null && packages.ScalarSubtypeNotVisible(mark, _comparator.Visibility))
            _comparator.ReportNotVisible(mark, at.SourceLine);
        return type;
    }

    /// <summary>
    /// Consumes a subtype indication whose type mark was resolved by
    /// <see cref="PeekTypeMark"/>. The single parser of «type + constraint» for
    /// object declarations, record fields and array elements.
    /// </summary>
    private SubtypeIndication ParseSubtypeIndication((Constants.DATATYPES Type, string Name, TypeDefinition? Custom) mark)
    {
        var dataType = mark.Type;
        string dataTypeStr = mark.Name;
        var customTypeDef = mark.Custom;
        bool signedInt = dataType == Constants.DATATYPES.INTEGER;
        // Integer subtypes: 'left and the bounds (natural = 0 to integer'high, positive = 1 to …).
        long? scalarLeft = IntegerSubtypeLow(dataTypeStr);
        (long Low, long High)? scalarRange = scalarLeft is long l0 ? (l0, int.MaxValue) : null;
        double? realLeft = null;   // a real's range constraint, or its subtype's (H6)
        (double Low, double High)? realRange = null;   // and both its bounds, lowest first (N6)
        // v0.13.0: Handle custom types - they are IDENTIFIERS not KEYWORDS
        // For custom types found in the registry, consume the type identifier directly
        // A custom type name, or another name of a predefined one (numeric_std's UNRESOLVED_UNSIGNED: C24b).
        if (customTypeDef != null && _streamer.Current?.Type == QUALIFIED_IDENTIFIERS)
        {
            _streamer.Expect(QUALIFIED_IDENTIFIERS); // a package's type by selected name (`work.pkg.word`, v3.2.7 C8)
        }
        else if (customTypeDef != null || _streamer.Current?.Type == IDENTIFIERS)
        {
            _streamer.Expect(IDENTIFIERS); // consume custom type name (e.g., 'reg_array_t')
        }
        else
        {
            _streamer.Expect(KEYWORDS); // consume standard type keyword (e.g., 'std_logic')
        }
        int VectorSize = 0;
        string? callRange = null;

        // Declared vector range (VHDL 'left/'right/direction), captured here
        // and applied to the created Variable below so index/slice/attribute
        // resolution honours to/downto and non-zero low bounds. Null => no
        // range recorded => conventional (Size-1 downto 0) fallback.
        int? declLeft = null;
        int? declRight = null;
        bool declIsDownto = true;

        // Set default size for single-bit types
        if (dataType == Constants.DATATYPES.STD_LOGIC || dataType == Constants.DATATYPES.BIT)
        {
            VectorSize = 1;
        }

        // Handle vector types with parentheses (std_logic_vector, bit_vector, signed, unsigned, etc.)
        if (dataType == Constants.DATATYPES.STD_LOGIC_VECTOR || dataType == Constants.DATATYPES.STRING ||
            dataTypeStr == "bit_vector" || dataTypeStr == "signed" || dataTypeStr == "unsigned" ||
            dataTypeStr == "std_ulogic_vector" || dataTypeStr == "boolean_vector" || dataTypeStr == "integer_vector")
        {
            if (_streamer.Current?.Value == "(")
            {
                // `(7 downto 0)`, `(0 to 7)`, `(W-1 downto 0)`: bounds folded from
                // literals, constants and generics; unresolvable bounds keep the
                // historical width of 8.
                int line = _streamer.Current.SourceLine;
                var rangeTokens = ReadParenthesized();
                if (FoldRange(rangeTokens) is { } range)
                {
                    int width = range.IsDownto ? range.Left - range.Right + 1 : range.Right - range.Left + 1;
                    VectorSize = width > 0 ? width : 8;
                    declLeft = range.Left;
                    declRight = range.Right;
                    declIsDownto = range.IsDownto;
                }
                else
                {
                    // Never the historical width in silence (rule 25): the warning says which range —
                    // outside subprograms, where it is not elaborated again at each call.
                    VectorSize = 8;
                    string text = string.Join(" ", rangeTokens);
                    if (_subprogramRegion) callRange = text;
                    if (!_subprogramRegion)
                        _comparator.Diagnostics.AddWarning("VHD-WIDTH-UNKNOWN", text,
                            $"the range ({text}) of {dataTypeStr} could not be computed when the design was read; Kmila gives the object 8 bits until it is known", line);
                }
            }
        }
        // A real with a range constraint (`real range 0.5 to 1.0`, `real range 2.0 downto -2.0`; v3.3.2 D, H6): its bounds
        // are reals, so the integer reading below does not apply; the left one is its objects' T'left.
        else if (dataTypeStr.Equals("real", StringComparison.OrdinalIgnoreCase))
        {
            if (_streamer.Current?.Value.Equals("range", StringComparison.OrdinalIgnoreCase) == true)
            {
                _streamer.MoveNext(); // range
                var bounds = ReadRealRange("the range of a real");
                realLeft = bounds?.Left;
                realRange = bounds is var (l, r) ? (Math.Min(l, r), Math.Max(l, r)) : null;
            }
        }
        // A time with a range constraint (`time range 0 ns to 10 ns`, v3.3.3 N6): its bounds are times (in fs), not integers.
        else if (PhysicalTime.IsTimeMark(dataTypeStr))
        {
            if (_streamer.Current?.Value.Equals("range", StringComparison.OrdinalIgnoreCase) == true)
            {
                _streamer.MoveNext(); // range
                scalarRange = ReadTimeRange("the range of a time");
            }
        }
        // Handle integer/natural/positive with optional range constraint
        else if (dataType == Constants.DATATYPES.INTEGER || dataType == Constants.DATATYPES.NATURAL ||
                 dataTypeStr == "positive")
        {
            if (_streamer.Current?.Value?.ToLowerInvariant() == "range")
            {
                _streamer.Expect(KEYWORDS); // consume "range"
                // F-G-02 fix (session 8, 2026-07-09): scoped
                // PackageRegistry lookup for range bounds. Prior code
                // called GetVariableValue which registers a placeholder
                // (Value=0) for any identifier not in local scope, so
                // `range 0 to BUZ_LONG_TICKS` collapsed to `0 to 0` and
                // yielded width 1. Now, if the current token is an
                // identifier that resolves in PackageRegistry, use that
                // constant's value directly and advance the stream —
                // otherwise fall back to GetVariableValue's legacy
                // behaviour. Keeping the PackageRegistry lookup ONLY in
                // this branch (not in GetVariableValue itself) avoids
                // disturbing initializer / expression paths that read
                // signals whose *names* happen to shadow constants.
                int initial = ReadRangeBound();
                _streamer.Expect(KEYWORDS); // consume "to"
                int end = ReadRangeBound();
                VectorSize = RangeToBitWidth(initial, end);
                scalarLeft = initial;
                scalarRange = (Math.Min(initial, end), Math.Max(initial, end));
            signedInt = Math.Min(initial, end) < 0;
            }
        }
        // Handle time type - will be handled in initialization
        // Handle real type - will be handled in initialization
        // Handle RANGE standalone type
        else if (dataType == Constants.DATATYPES.RANGE)
        {
            object varValue = GetVariableValue();
            int initial = Convert.ToInt32(varValue, CultureInfo.InvariantCulture);
            _streamer.Expect(KEYWORDS);
            varValue = GetVariableValue();
            int end = Convert.ToInt32(varValue, CultureInfo.InvariantCulture);
            VectorSize = Math.Abs(end - initial);
        }
        // Handle custom types from registry
        else if (customTypeDef != null)
        {
            // Index constraint at the use site: `coeff_array_t(0 to N-1)` for an
            // unconstrained array type (any other parenthesised constraint is skipped).
            if (_streamer.Current?.Value == "(")
            {
                var bounds = ReadParenthesized();
                if (customTypeDef is { Kind: TypeKind.Array, IsUnconstrained: true } && FoldRange(bounds) is { } range)
                    customTypeDef = customTypeDef.Constrain(range.Left, range.Right, range.IsDownto);
                else if (customTypeDef is { Kind: TypeKind.Array, IsUnconstrained: true } && _subprogramRegion)
                    callRange = string.Join(" ", bounds);   // `tbl_t(0 to n - 1)`: elaborated at each call
            }
            VectorSize = customTypeDef.TotalSize;
            // For custom types, use base type if available (for arrays/subtypes)
            if (customTypeDef.Kind == TypeKind.Array)
            {
                // An array of std_logic/bit elements of the design (ufixed, sfixed: C24b) is a vector, not its element.
                dataType = customTypeDef.BaseType is Constants.DATATYPES.UNKNOWN
                    || customTypeDef is { ElementSize: <= 1, BaseType: Constants.DATATYPES.STD_LOGIC or Constants.DATATYPES.BIT }
                    ? Constants.DATATYPES.STD_LOGIC_VECTOR
                    : customTypeDef.BaseType;
            }
            else if (customTypeDef.Kind == TypeKind.Enumeration)
            {
                // Enum types can be stored as integers representing enum index
                dataType = Constants.DATATYPES.INTEGER;
            }
            else if (customTypeDef.Kind == TypeKind.Subtype)
            {
                dataType = customTypeDef.BaseType;
                // A subtype sized at each call (TryVectorSubtype in a subprogram): its objects too.
                if (customTypeDef.CallRange is { } subtypeRange) callRange = subtypeRange;
                // A real subtype's objects start at its left bound (H6).
                if (customTypeDef.BaseTypeName.Equals("real", StringComparison.OrdinalIgnoreCase))
                {
                    realLeft = customTypeDef.RealLeft;
                    realRange = customTypeDef.RealRange;
                }
                // A subtype of time: a time (no width), with its range in fs (v3.3.3 N6).
                if (customTypeDef.IsTimeSubtype)
                {
                    VectorSize = 0;
                    scalarRange = customTypeDef.TimeRange;
                }
                else if (dataType is Constants.DATATYPES.INTEGER or Constants.DATATYPES.NATURAL
                    && !customTypeDef.BaseTypeName.Equals("real", StringComparison.OrdinalIgnoreCase))
                {
                    scalarLeft = customTypeDef.IsDownto ? customTypeDef.SubtypeRange.High : customTypeDef.SubtypeRange.Low;
                    scalarRange = (customTypeDef.SubtypeRange.Low, customTypeDef.SubtypeRange.High);
                    // An integer's width is the bits its range needs (as `integer range 0 to 15` reads), not the count of values.
                    VectorSize = RangeToBitWidth(customTypeDef.SubtypeRange.Low, customTypeDef.SubtypeRange.High);
                    signedInt = customTypeDef.SubtypeRange.Low < 0;
                }
                // Inherit the subtype's declared range so signals of a
                // subtype like `byte is std_logic_vector(7 downto 0)` index
                // correctly. SubtypeRange is stored (High=max, Low=min).
                if (customTypeDef.BaseType == Constants.DATATYPES.STD_LOGIC_VECTOR)
                {
                    declLeft = customTypeDef.IsDownto ? customTypeDef.SubtypeRange.High : customTypeDef.SubtypeRange.Low;
                    declRight = customTypeDef.IsDownto ? customTypeDef.SubtypeRange.Low : customTypeDef.SubtypeRange.High;
                    declIsDownto = customTypeDef.IsDownto;
                }
            }
            // For records, use STD_LOGIC_VECTOR as storage type
            else if (customTypeDef.Kind == TypeKind.Record)
            {
                dataType = Constants.DATATYPES.STD_LOGIC_VECTOR;
            }
        }
        return new SubtypeIndication(dataType, customTypeDef, VectorSize, declLeft, declRight, declIsDownto, signedInt,
            dataTypeStr, scalarLeft, scalarRange, callRange, realLeft, realRange);
    }

    /// <summary>
    /// Parses every <c>type … ;</c> declaration of a package's declarative text
    /// (records, enumerations, arrays) with the same type parser as an
    /// architecture and registers them into <paramref name="into"/>. Returns the
    /// parsed types so the caller can publish enum literals.
    /// </summary>
    public static IReadOnlyList<TypeDefinition> RegisterTypeDeclarations(DesignContext design, string declarativeText, TypeRegistry into, int firstLine, string packageName)
    {
        // Lines from firstLine, the text's own line in its file, so a notice cites the user's line.
        var streamer = TokenStream.FromLines(design.Parser, declarativeText.Split('\n'), firstLine);
        // A bound names a constant of its own package first (two instances of a generic package, C8).
        var parser = new VariableSyntetizer(streamer, new AnalysisScope(design, visibility: Visibility.InPackage(packageName)), TypeRegistry: into);
        while (streamer.Current != null)
        {
            if (streamer.Current.Value.Equals("type", StringComparison.OrdinalIgnoreCase))
                parser.ParseTypeDeclaration();
            // A subtype of an array type of the package (C24b); the vector subtypes are the scanner's own.
            else if (streamer.Current.Value.Equals("subtype", StringComparison.OrdinalIgnoreCase) && parser.PeekRegisteredSubtypeBase())
                parser.SkipSubtypeDeclaration();
            else
                streamer.MoveNext();
        }
        return parser.ParsedTypes.Types.Values.ToList();
    }

    /// <summary>
    /// Registers the subprograms of a package body (text after <c>package body X is</c>) —
    /// functions (also <c>pure</c>/<c>impure</c>) and procedures — with their bodies, the same way
    /// an architecture-local one is registered, so a call runs its body (G121: package functions
    /// were never registered and every call read as a stub 0). The text starts at 1-based line
    /// <paramref name="firstLine"/> of <paramref name="file"/>: the bodies keep those lines, and an
    /// error in them cites that file.
    /// </summary>
    public static void RegisterPackageBodySubprograms(DesignContext design, string packageBodyText, string file, int firstLine, string packageName)
    {
        // Its subprograms see their package's declarations first (v3.2.7 C8: `STEP` of each instance of a generic package).
        var scope = new AnalysisScope(design, file: file, visibility: Visibility.InPackage(packageName));
        var streamer = TokenStream.FromLines(scope.Parser, packageBodyText.Split('\n'), firstLine);
        // The body's own types and constants (math_real's `EPSILON`, C24b) go to its package, where its
        // subprograms read them.
        var types = design.Packages.GetPackage(packageName)?.Types;
        // A scan registers the bodies for cross-file calls without their package's objects in scope:
        // they are checked where they are compiled for a call, not here (v3.2.4 E).
        var parser = new VariableSyntetizer(streamer, scope, TypeRegistry: types) { _sourceFile = file, _checkBodies = false, _package = packageName };
        while (streamer.Current != null)
        {
            string word = streamer.Current.Value.ToLowerInvariant();
            bool afterEnd = Interpreter.Vhdl.Readers.EndClause.Is(streamer.Previous, "end");
            if (word is "pure" or "impure" && streamer.Peek()?.Value.ToLowerInvariant() == "function") streamer.MoveNext();
            else if (word == "function" && !afterEnd) parser.SkipFunctionDeclaration();
            else if (word == "procedure" && !afterEnd) parser.SkipProcedureDeclaration();
            else if (word is "type" or "subtype" && !afterEnd && types is not null)
            {
                if (word == "type") parser.ParseTypeDeclaration();
                else parser.SkipSubtypeDeclaration();
                foreach (var t in parser.ParsedTypes.Types.Values)
                {
                    types.TryRegister(t);   // visible to the constants after it
                    // An enumeration's literals are constants of the package, as for its declaration (math_real's VECTORING).
                    if (t.Kind == TypeKind.Enumeration)
                        foreach (var literal in t.LiteralConstants())
                            if (design.Packages.GetConstant(packageName, literal.Name) is null)
                                design.Packages.RegisterConstant(literal, packageName);
                }
            }
            else if (word == "constant" && types is not null) RegisterBodyConstant(scope, streamer, packageName, types);
            else streamer.MoveNext();
        }
    }

    /// <summary>
    /// The constants of a package declaration that the scanner's literal pass did not read (an array
    /// or a record: <c>constant eps : real_arr := (1.0, 0.5)</c>, a ROM table), read with the object
    /// declaration parser and registered in <paramref name="packageName"/>.
    /// </summary>
    public static void RegisterPackageConstants(DesignContext design, string declarativeText, string file, int firstLine, string packageName, TypeRegistry types)
    {
        // A value names a constant of its own package first (two instances of a generic package, C8).
        var scope = new AnalysisScope(design, file: file, visibility: Visibility.InPackage(packageName));
        var streamer = TokenStream.FromLines(scope.Parser, declarativeText.Split('\n'), firstLine);
        var package = design.Packages.GetPackage(packageName);
        // Only at the package's level: `constant left_index : integer` inside a subprogram's parameter list is a formal.
        int depth = 0;
        while (streamer.Current != null)
        {
            if (streamer.Current.Value == "(") depth++;
            else if (streamer.Current.Value == ")") depth--;
            if (depth > 0 || !streamer.Current.Value.Equals("constant", StringComparison.OrdinalIgnoreCase)) { streamer.MoveNext(); continue; }
            string name = streamer.Peek()?.Value ?? string.Empty;
            if (package?.Constants.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == true) { streamer.MoveNext(); continue; }
            RegisterBodyConstant(scope, streamer, packageName, types);
        }
    }

    /// <summary>
    /// The constant declaration at <paramref name="streamer"/> (up to its <c>;</c>), read with the object
    /// declaration parser and registered as a constant of <paramref name="packageName"/>.
    /// </summary>
    private static void RegisterBodyConstant(AnalysisScope scope, TokenStream streamer, string packageName, TypeRegistry types)
    {
        var declaration = new List<Token>();
        for (int depth = 0; streamer.Current is { } t; streamer.MoveNext())
        {
            declaration.Add(t);
            if (t.Value == "(") depth++;
            else if (t.Value == ")") depth--;
            else if (t.Value == ";" && depth == 0) { streamer.MoveNext(); break; }
        }
        try
        {
            var parser = new VariableSyntetizer(new TokenStream([.. declaration, new Token("begin", KEYWORDS)]), scope.With([]), TypeRegistry: types) { _sourceFile = scope.File };
            parser.Syntetize(CancellationToken.None);
            foreach (var constant in parser.Variables) scope.Design.Packages.RegisterConstant(constant, packageName);
        }
        catch (Exception e) when (e is ParserException or TokenStream.StreamerException)
        {
            // Not read here: its subprograms report the name when they use it; the log says why.
            scope.Diagnostics.AddInfo("VHD-BODY-CONSTANT", declaration.ElementAtOrDefault(1)?.Value ?? "constant",
                $"a constant of the body of package \"{packageName}\" could not be read when the package was scanned ({e.Message})",
                declaration[0].SourceLine, file: scope.File);
        }
    }

    /// <summary>
    /// Parses a type declaration and registers it in the type registry.
    /// Handles: enumeration types, array types, record types
    /// </summary>
    /// <remarks>
    /// <para>Supported type declarations:</para>
    /// <code>
    /// type state_t is (IDLE, RUN, STOP);                           -- Enumeration
    /// type mem_t is array (0 to 255) of std_logic;                 -- Array
    /// type packet_t is record valid: std_logic; end record;        -- Record
    /// </code>
    /// </remarks>
    private void ParseTypeDeclaration()
    {
        // Skip 'type' keyword
        if (_streamer.Current?.Value.ToLowerInvariant() == "type")
        {
            _streamer.MoveNext();
        }

        // Get type name
        string typeName = _streamer.Current?.Value ?? "unknown_type";
        _streamer.MoveNext(); // skip type name

        // Skip 'is' keyword
        if (_streamer.Current?.Value.ToLowerInvariant() == "is")
        {
            _streamer.MoveNext();
        }

        // Determine type kind based on next token
        string nextToken = _streamer.Current?.Value.ToLowerInvariant() ?? "";

        TypeDefinition? typeDef = null;

        if (nextToken == "(")
        {
            // Enumeration type: type state_t is (IDLE, RUN, STOP);
            typeDef = ParseEnumerationType(typeName);
        }
        else if (nextToken == "array")
        {
            // Array type: type mem_t is array (0 to 255) of std_logic;
            typeDef = ParseArrayType(typeName);
        }
        else if (nextToken == "record")
        {
            // Record type: type packet_t is record ... end record;
            typeDef = ParseRecordType(typeName);
        }
        else if (nextToken == "range")
        {
            // Integer or floating type: type my_int is range -3 to 3; (v3.3.2 D, H6)
            typeDef = ScalarType(typeName);
        }
        else
        {
            // Unknown or subtype - skip to semicolon
            _streamer.SkipPastSemicolon(EndsDeclarativeRegion);
        }

        // Register the parsed type
        if (typeDef != null)
        {
            ParsedTypes.TryRegister(typeDef);
            _comparator.Design.Packages.RegisterDesignType(typeDef);
            _typeRegistry?.TryRegister(typeDef);

            // Bug #16 fix: register every enum literal as a constant Variable
            // so expressions like `state <= sB` and `when sB =>` resolve. The
            // literal's Value is its own name; the case statement compares
            // string-to-string so the literal flows straight through.
            if (typeDef.Kind == TypeKind.Enumeration)
            {
                foreach (var literal in typeDef.LiteralConstants())
                {
                    var earlier = Variables.FirstOrDefault(v => v.Name.Equals(literal.Name, StringComparison.OrdinalIgnoreCase))
                                  ?? _comparator.FirstOrDefault(v => v.Name.Equals(literal.Name, StringComparison.OrdinalIgnoreCase));   // a port
                    if (earlier is null) { Variables.Add(literal); continue; }
                    if (string.Equals(earlier.Name, literal.Name, StringComparison.Ordinal)) continue;
                    // A homograph spelled with other letter case (signal rx_data, then literal RX_DATA):
                    // GHDL rejects it; Kmila keeps them apart by spelling (I7) — the literal and its later
                    // uses spelled like it get a name of their own; its value stays the literal.
                    string own = $"{literal.Name}__";
                    while (Variables.Concat(_comparator).Any(v => v.Name.Equals(own, StringComparison.OrdinalIgnoreCase))) own += "_";
                    _comparator.Diagnostics.AddConformance("GHDL-HOMOGRAPH", literal.Name,
                        $"identifier \"{literal.Name.ToLowerInvariant()}\" already used for a declaration",
                        $"keeps \"{earlier.Name}\" and the literal \"{literal.Name}\" of {typeName} apart by their spelling",
                        _streamer.Previous?.SourceLine ?? 0);
                    foreach (var token in _streamer.Slice(_streamer.Position, int.MaxValue))
                        if (token.Value == literal.Name) token.Value = own;
                    literal.Name = own;
                    Variables.Add(literal);
                }
            }
        }
    }

    /// <summary>
    /// Parses an enumeration type declaration.
    /// Example: type state_t is (IDLE, RUN, STOP);
    /// </summary>
    private TypeDefinition ParseEnumerationType(string typeName)
    {
        var typeDef = new TypeDefinition
        {
            Name = typeName,
            Kind = TypeKind.Enumeration
        };

        // Skip '('
        if (_streamer.Current?.Value == "(")
        {
            _streamer.MoveNext();
        }

        // Collect enum values until ')'
        int iterations = 0;
        while (_streamer.Current != null && _streamer.Current.Value != ")" && iterations < 1000)
        {
            iterations++;
            string val = _streamer.Current.Value;

            if (val != "," && val != "(" && val != ")")
            {
                typeDef.EnumValues.Add(val);
            }
            _streamer.MoveNext();
        }

        // Skip ')' and ';'
        if (_streamer.Current?.Value == ")")
            _streamer.MoveNext();
        if (_streamer.Current?.Value == ";")
            _streamer.MoveNext();

#if DEBUG
        Console.WriteLine($"[ParseTypeDeclaration] Enumeration '{typeName}': ({string.Join(", ", typeDef.EnumValues)})");
#endif

        return typeDef;
    }

    /// <summary>
    /// Parses <c>array (L to|downto R) of element</c> (or <c>(natural range &lt;&gt;)</c>).
    /// Bounds may be constant expressions (<c>0 to N-1</c>); the element subtype
    /// is parsed like a record element, so arrays of records and of constrained
    /// vectors carry their element width and template.
    /// </summary>
    private TypeDefinition ParseArrayType(string typeName)
    {
        var typeDef = new TypeDefinition { Name = typeName, Kind = TypeKind.Array };
        _streamer.MoveNext(); // 'array'

        List<string>? rows = null;
        if (_streamer.Current?.Value == "(")
        {
            var bounds = ReadParenthesized();
            // Two dimensions (`0 to 1, 0 to 2`, G127): the first is the array's, the second its rows'.
            int comma = TopLevelComma(bounds);
            if (comma > 0) { rows = bounds[(comma + 1)..]; bounds = bounds[..comma]; }
            // `natural range 0 to 4`: the index subtype's name before `range` does not change the bounds.
            int rangeWord = bounds.FindIndex(t => t.Equals("range", StringComparison.OrdinalIgnoreCase));
            if (rangeWord > 0 && !bounds.Contains("<>")) bounds = bounds[(rangeWord + 1)..];
            if (bounds.Contains("<>"))
            {
                typeDef.IsUnconstrained = true;
                typeDef.UnconstrainedLow = (int)(IntegerSubtypeLow(bounds[0].ToLowerInvariant()) ?? 0);
            }
            else if (FoldRange(bounds) is { } range)
            {
                typeDef.IsDownto = range.IsDownto;
                typeDef.ArrayBounds = (Math.Min(range.Left, range.Right), Math.Max(range.Left, range.Right));
            }
            else if (!bounds.Any(t => t.Equals("to", StringComparison.OrdinalIgnoreCase) || t.Equals("downto", StringComparison.OrdinalIgnoreCase)))
                typeDef.IsUnconstrained = true;
        }

        if (_streamer.Current?.Value.Equals("of", StringComparison.OrdinalIgnoreCase) == true)
            _streamer.MoveNext();

        typeDef.BaseTypeName = _streamer.Current?.Value ?? "std_logic";
        var element = ParseElementSubtype();
        if (rows is not null && RowOf(rows, element) is { } row) element = row;
        typeDef.Dimensions = rows is null ? 0 : 2;
        typeDef.BaseType = element.Shape.Type;
        // Integer, enumeration, boolean and real elements are stored with their width and read and
        // written through FieldCodec.ElementSlot (G129; before, one character per element).
        if (element.Kind is FieldKind.Vector or FieldKind.Record or FieldKind.Integer or FieldKind.Enum or FieldKind.Real)
        {
            typeDef.ElementSize = element.Width;
            typeDef.ElementShape = element.Shape;
        }

        if (_streamer.Current?.Value == ";")
            _streamer.MoveNext();
        return typeDef;
    }

    // The index of the first comma outside parentheses, or -1.
    private static int TopLevelComma(List<string> tokens) => TopLevelComma(tokens, 0, tokens.Count);

    /// <summary>The first comma at parenthesis depth 0 among <paramref name="tokens"/> [from, to), or -1.</summary>
    internal static int TopLevelComma(IReadOnlyList<string> tokens, int from, int to)
    {
        int depth = 0;
        for (int i = from; i < to; i++)
        {
            if (tokens[i] == "(") depth++;
            else if (tokens[i] == ")") depth--;
            else if (tokens[i] == "," && depth == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// The row of a two-dimensional array (G127): a one-dimensional array over the second index
    /// range of <paramref name="element"/>s, the element the array's first index selects. Null
    /// when the second range does not fold (the array then keeps one dimension, as before).
    /// </summary>
    private FieldSlot? RowOf(List<string> bounds, FieldSlot element)
    {
        int rangeWord = bounds.FindIndex(t => t.Equals("range", StringComparison.OrdinalIgnoreCase));
        if (rangeWord > 0) bounds = bounds[(rangeWord + 1)..];
        if (FoldRange(bounds) is not { } r) return null;
        int count = Math.Abs(r.Left - r.Right) + 1;
        bool logic = element.Kind == FieldKind.Logic;
        var row = new Variable
        {
            Type = logic ? Constants.DATATYPES.STD_LOGIC_VECTOR : element.Shape.Type,
            // A row of bits is a bit_vector (its elements start at '0', G146), of std_ulogic a std_logic_vector.
            TypeMark = logic ? (element.Shape.Type == Constants.DATATYPES.BIT ? "bit_vector" : "std_logic_vector") : element.Shape.TypeMark,
            Size = count * element.Width,
        };
        row.SetDeclaredRange(r.Left, r.Right, r.IsDownto);
        if (!logic)
        {
            row.ElementSize = element.Width;
            row.ArrayLength = count;
            row.ElementShape = element.Shape;
        }
        return new FieldSlot(string.Empty, 0, count * element.Width, FieldKind.Vector, row);
    }

    /// <summary>
    /// Parses <c>record … end record [name];</c>. Each element declaration is an
    /// identifier list (<c>lo, hi : std_logic;</c>) with a subtype indication
    /// parsed like an object's, so constants in bounds, integer ranges, enums,
    /// nested records and arrays get their real width.
    /// </summary>
    private TypeDefinition ParseRecordType(string typeName)
    {
        _streamer.MoveNext(); // 'record'
        var fields = new List<FieldSlot>();
        int guard = 0;
        while (_streamer.Current != null && guard++ < 1000)
        {
            if (_streamer.Current.Value.Equals("end", StringComparison.OrdinalIgnoreCase))
            {
                _streamer.MoveNext(); // 'end'
                if (_streamer.Current?.Value.Equals("record", StringComparison.OrdinalIgnoreCase) == true)
                    _streamer.MoveNext();
                if (_streamer.Current?.Type == IDENTIFIERS)
                    _streamer.MoveNext(); // optional type name
                break;
            }

            var names = new List<string>();
            _comparator.Design.ReservedNames.TryDeclare(_streamer, _comparator.Diagnostics); // a field named `buffer` (I4i)
            while (_streamer.Current?.Type == IDENTIFIERS)
            {
                names.Add(_streamer.Current.Value);
                _streamer.MoveNext();
                if (_streamer.Current?.Value != ",") break;
                _streamer.MoveNext(); // ','
                _comparator.Design.ReservedNames.TryDeclare(_streamer, _comparator.Diagnostics);
            }
            if (names.Count == 0 || _streamer.Current?.Value != ":")
            {
                _streamer.MoveNext();
                continue;
            }
            _streamer.MoveNext(); // ':'

            var field = ParseElementSubtype();
            _streamer.SkipPastSemicolon(EndsDeclarativeRegion);
            fields.AddRange(names.Select(n => field with { Name = n }));
        }
        if (_streamer.Current?.Value == ";")
            _streamer.MoveNext();

        return new TypeDefinition
        {
            Name = typeName,
            Kind = TypeKind.Record,
            Layout = new RecordLayout(typeName, fields),
        };
    }

    /// <summary>
    /// Parses the subtype indication of a record element or array element into
    /// a <see cref="FieldSlot"/> (name and offset are set by the caller /
    /// <see cref="RecordLayout"/>). An unresolvable type mark (e.g. a local
    /// subtype Kmila drops) becomes an opaque 32-bit vector, like an object
    /// of unknown type.
    /// </summary>
    private FieldSlot ParseElementSubtype()
    {
        var mark = PeekTypeMark();
        if (mark.Type == Constants.DATATYPES.UNKNOWN && mark.Custom == null)
        {
            var opaque = new Variable { Type = Constants.DATATYPES.STD_LOGIC_VECTOR, Size = 32, CustomTypeName = mark.Name };
            return new FieldSlot(string.Empty, 0, 32, FieldKind.Vector, opaque);
        }
        var subtype = ParseSubtypeIndication(mark);
        var shape = ShapeOf(subtype);
        var t = subtype.Custom;
        if (t?.Kind == TypeKind.Record)
            return new FieldSlot(string.Empty, 0, t.Layout!.Width, FieldKind.Record, shape);
        if (t?.Kind == TypeKind.Enumeration)
            return new FieldSlot(string.Empty, 0, Math.Max(subtype.Width, 1), FieldKind.Enum, shape);
        if (t?.Kind == TypeKind.Array)
            return new FieldSlot(string.Empty, 0, Math.Max(subtype.Width, 1), FieldKind.Vector, shape);
        return subtype.Type switch
        {
            Constants.DATATYPES.INTEGER or Constants.DATATYPES.NATURAL when BaseTypeMark(subtype) == "real" =>
                new FieldSlot(string.Empty, 0, 64, FieldKind.Real, shape),
            Constants.DATATYPES.INTEGER or Constants.DATATYPES.NATURAL =>
                new FieldSlot(string.Empty, 0, subtype.Width > 0 ? subtype.Width : 32, FieldKind.Integer, shape, subtype.Signed),
            Constants.DATATYPES.BOOLEAN => new FieldSlot(string.Empty, 0, 1, FieldKind.Boolean, shape),
            Constants.DATATYPES.STD_LOGIC or Constants.DATATYPES.BIT => new FieldSlot(string.Empty, 0, 1, FieldKind.Logic, shape),
            _ => new FieldSlot(string.Empty, 0, Math.Max(subtype.Width, 1), FieldKind.Vector, shape),
        };
    }

    /// <summary>
    /// G133 (v3.2.5): <c>subtype NAME is std_logic_vector(7 downto 0)</c> (or <c>signed</c>,
    /// <c>unsigned</c>, <c>bit_vector</c>, <c>std_ulogic_vector</c>) as a named shape, read with
    /// the declarations' own subtype parser (bounds fold constants and generics); null for any
    /// other subtype (an integer range, an unconstrained one), which stays its base type.
    /// </summary>
    private TypeDefinition? TryVectorSubtype(string name)
    {
        var mark = PeekTypeMark();
        bool vector = mark.Custom is null && (mark.Type == Constants.DATATYPES.STD_LOGIC_VECTOR
                      || mark.Name is "signed" or "unsigned" or "bit_vector" or "std_ulogic_vector");
        if (!vector || _streamer.Peek()?.Value != "(") return null;
        var subtype = ParseSubtypeIndication(mark);
        // In a subprogram, a range that reads the parameters (`subtype t is signed(arg'high - arg'low downto 0)`, fixed_pkg's
        // to_s; C24b): a subtype whose objects are sized at each call.
        if (subtype.CallRange is { } callRange)
            return new TypeDefinition { Name = name, Kind = TypeKind.Subtype, BaseType = Constants.DATATYPES.STD_LOGIC_VECTOR, BaseTypeName = mark.Name, CallRange = callRange };
        if (subtype.Left is not int left || subtype.Right is not int right) return null;
        return new TypeDefinition
        {
            Name = name,
            Kind = TypeKind.Subtype,
            BaseType = Constants.DATATYPES.STD_LOGIC_VECTOR,
            BaseTypeName = mark.Name,
            SubtypeRange = (Math.Max(left, right), Math.Min(left, right)),
            IsDownto = subtype.IsDownto,
        };
    }

    /// <summary>
    /// True when the <c>subtype</c> at the cursor is one this parser registers rather than the package scanner's
    /// vector subtypes: of an array type of the design (<see cref="ArraySubtype"/>) or of <c>real</c> (<see cref="RealSubtype"/>).
    /// </summary>
    private bool PeekRegisteredSubtypeBase()
    {
        // `subtype NAME is BASE …`: the base mark three tokens on (six after a resolution `(resolved)`).
        int at = _streamer.Slice(_streamer.Position + 3, _streamer.Position + 4) is [{ Value: "(" }] ? 6 : 3;
        var name = _streamer.Slice(_streamer.Position + at, _streamer.Position + at + 1) is [var mark] ? mark.Value.ToLowerInvariant() : string.Empty;
        if (name == "real") return true;
        // An integer subtype (v3.3.2 G5, C8): with a range, or natural/positive (their range is the base's).
        bool ranged = _streamer.Slice(_streamer.Position + at + 1, _streamer.Position + at + 2) is [{ Value: var next }]
                      && next.Equals("range", StringComparison.OrdinalIgnoreCase);
        var registered = _typeRegistry?.Get(name) ?? ParsedTypes.Get(name) ?? _comparator.Design.Packages.PackageType(name);
        if (name is "natural" or "positive" || ranged && (name == "integer" || IsIntegerSubtype(registered))) return true;
        return registered is { Kind: TypeKind.Array } or { Kind: TypeKind.Subtype, BaseTypeName: "real" };
    }

    /// <summary>True for a named integer subtype (<see cref="IntegerSubtype"/>).</summary>
    private static bool IsIntegerSubtype(TypeDefinition? t) =>
        t is { Kind: TypeKind.Subtype, BaseType: Constants.DATATYPES.INTEGER or Constants.DATATYPES.NATURAL }
        && !t.BaseTypeName.Equals("real", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// v3.3.2 G5 (C8): <c>subtype small is integer range 0 to 15</c> (or of <c>natural</c>, <c>positive</c> or another
    /// integer subtype) as a named integer subtype with its range, in an architecture or a package alike: its objects start
    /// at its <c>'left</c> and take its width (before, the name was dropped and an object of it read as an opaque vector).
    /// Null for any other base, or an integer subtype without a range (it stays its base type). The range is enforced on
    /// assignment, to the object or to a part of it (GHDL's «bound check failure», v3.3.3 N6).
    /// </summary>
    private TypeDefinition? IntegerSubtype(string name)
    {
        var mark = PeekTypeMark();
        bool integer = mark.Custom is null
            ? mark.Name is "integer" or "natural" or "positive"
            : IsIntegerSubtype(mark.Custom);
        if (!integer) return null;
        var subtype = ParseSubtypeIndication(mark);
        if (subtype.ScalarRange is not { } range || subtype.ScalarLeft is not long left) return null;
        int high = (int)range.High, low = (int)range.Low;
        return new TypeDefinition
        {
            Name = name,
            Kind = TypeKind.Subtype,
            BaseType = Constants.DATATYPES.INTEGER,
            BaseTypeName = mark.Custom?.BaseTypeName ?? "integer",
            SubtypeRange = (high, low),
            IsDownto = left == high && high != low,
        };
    }

    /// <summary>
    /// A subtype of <c>real</c> (<c>subtype principal_value is real range -math_pi to math_pi</c>, C24b): a real
    /// subtype, with its left bound (its objects' <c>T'left</c>, v3.3.2 D, H6) and its range, enforced on assignment
    /// (v3.3.3 N6); null for another base.
    /// </summary>
    private TypeDefinition? RealSubtype(string subtypeName)
    {
        var mark = PeekTypeMark();
        bool real = mark.Name == "real" || mark.Custom is { Kind: TypeKind.Subtype, BaseTypeName: var b } && b.Equals("real", StringComparison.OrdinalIgnoreCase);
        if (!real) return null;
        var subtype = ParseSubtypeIndication(mark);
        return new TypeDefinition
        {
            Name = subtypeName, Kind = TypeKind.Subtype, BaseType = Constants.DATATYPES.INTEGER, BaseTypeName = "real",
            RealLeft = subtype.RealLeft, RealRange = subtype.RealRange,
        };
    }

    /// <summary>
    /// <c>L to|downto R</c> of a real range at the cursor (after <c>range</c>), both bounds evaluated now. Null, with a
    /// notice that says which bound and why, when one is not known when the design is read: its objects then start at
    /// <c>real'left</c> (v3.3.2 D, H6).
    /// </summary>
    /// <summary>
    /// A subtype of <c>time</c> (<c>subtype short is time range 0 ns to 10 ns</c>, or of <c>delay_length</c>): a time with its
    /// range (v3.3.3 N6; before, the subtype was dropped and its objects read as opaque 32-bit vectors). Null for another base.
    /// </summary>
    private TypeDefinition? TimeSubtype(string subtypeName)
    {
        var mark = PeekTypeMark();
        if (!PhysicalTime.IsTimeMark(mark.Name) && mark.Custom is not { IsTimeSubtype: true }) return null;
        var subtype = ParseSubtypeIndication(mark);
        return new TypeDefinition
        {
            Name = subtypeName, Kind = TypeKind.Subtype, BaseType = Constants.DATATYPES.INTEGER, BaseTypeName = PhysicalTime.TypeMark,
            TimeRange = subtype.ScalarRange,
        };
    }

    /// <summary>The bounds of <c>time range L to|downto R</c> in fs, lowest first; null when they are not known now.</summary>
    private (long Low, long High)? ReadTimeRange(string what)
    {
        var left = ExpressionUpTo(["to", "downto"], any: true);
        if (_streamer.Current?.Value is not { } dir || !(dir.Equals("to", StringComparison.OrdinalIgnoreCase) || dir.Equals("downto", StringComparison.OrdinalIgnoreCase)))
            return null;
        _streamer.MoveNext(); // to|downto
        var right = ExpressionUpTo([":=", ";", ")", "units"], any: true);
        if (left is null || right is null) return null;
        return Ir.IrCodec.TryInteger(BoundValue(left.Value, what), out long l) && Ir.IrCodec.TryInteger(BoundValue(right.Value, what), out long r)
            ? (Math.Min(l, r), Math.Max(l, r)) : null;
    }

    private (double Left, double Right)? ReadRealRange(string what)
    {
        var left = ExpressionUpTo(["to", "downto"], any: true);
        if (_streamer.Current?.Value is not { } dir || !(dir.Equals("to", StringComparison.OrdinalIgnoreCase) || dir.Equals("downto", StringComparison.OrdinalIgnoreCase)))
            return null;
        _streamer.MoveNext(); // to|downto
        var right = ExpressionUpTo([":=", ";", ")", "units"], any: true);
        if (left is null || right is null) return null;
        return RealOf(BoundValue(left.Value, what), left.Value, what) is { } l && RealOf(BoundValue(right.Value, what), right.Value, what) is { } r ? (l, r) : null;
    }

    /// <summary>
    /// <c>type T is range L to|downto R;</c> (v3.3.2 D, H6): an integer type (both bounds integers) as a named integer
    /// subtype with its range, as <see cref="IntegerSubtype"/> registers one; a floating type (a real bound) as a real
    /// subtype with its left bound, as <see cref="RealSubtype"/> does. Before, the declaration was skipped and its objects
    /// read as 32-bit vectors. A physical type (<c>units</c>) is skipped as before. Null for it, or for bounds not known
    /// when the design is read (with a notice). The stream is left after the declaration.
    /// </summary>
    private TypeDefinition? ScalarType(string name)
    {
        _streamer.MoveNext(); // range
        string what = $"the range of type '{name}'";
        var left = ExpressionUpTo(["to", "downto"], any: true);
        bool downto = _streamer.Current?.Value.Equals("downto", StringComparison.OrdinalIgnoreCase) == true;
        bool to = _streamer.Current?.Value.Equals("to", StringComparison.OrdinalIgnoreCase) == true;
        (string Text, int Line)? right = null;
        if (left is not null && (to || downto))
        {
            _streamer.MoveNext(); // to|downto
            right = ExpressionUpTo([";", "units"], any: true);
        }
        bool physical = _streamer.Current?.Value.Equals("units", StringComparison.OrdinalIgnoreCase) == true;
        _streamer.SkipPastSemicolon(EndsDeclarativeRegion);
        if (physical || left is not { } l || right is not { } r) return null;
        object? low = BoundValue(l, what), high = BoundValue(r, what);
        if (low is null || high is null) return null;
        // A real bound makes it a floating type (LRM 5.2.5); else an integer type (LRM 5.2.3). An integer bound may come
        // as its text (`- 3` evaluates to "-3"), so a bound is real when it is a double or a text that is not an integer.
        static bool IsReal(object v) => v is double || !Ir.IrCodec.TryInteger(v, out _);
        if (IsReal(low) || IsReal(high))
            return RealOf(low, l, what) is { } realLeft && RealOf(high, r, what) is { } realRight
                ? new TypeDefinition
                {
                    Name = name, Kind = TypeKind.Subtype, BaseType = Constants.DATATYPES.INTEGER, BaseTypeName = "real",
                    RealLeft = realLeft, RealRange = (Math.Min(realLeft, realRight), Math.Max(realLeft, realRight)),
                }
                : null;
        if (!Ir.IrCodec.TryInteger(low, out long first) || !Ir.IrCodec.TryInteger(high, out long last)
            || Math.Min(first, last) < int.MinValue || Math.Max(first, last) > int.MaxValue)
        {
            _comparator.Diagnostics.AddInfo("VHD-SCALAR-TYPE", name,
                $"{what}: the bounds '{l.Text}' ({low}) and '{r.Text}' ({high}) are not integers in the 32-bit range; the type is not registered", l.Line);
            return null;
        }
        return new TypeDefinition
        {
            Name = name,
            Kind = TypeKind.Subtype,
            BaseType = Constants.DATATYPES.INTEGER,
            BaseTypeName = "integer",
            SubtypeRange = ((int)Math.Max(first, last), (int)Math.Min(first, last)),
            IsDownto = downto && first != last,
        };
    }

    // The value of a range bound evaluated now, or null with a notice (it reads something not known yet: a deferred constant).
    private object? BoundValue((string Text, int Line) bound, string what)
    {
        try
        {
            return ElaborationValue.Of(bound.Text, ElaborationScope(), bound.Line, $"{what}, bound '{bound.Text}'", requireStatic: false).Value;
        }
        catch (ParserException ex)
        {
            // Best effort: without its bounds the type has no range (none is checked); the notice says why it is unknown.
            _comparator.Diagnostics.AddInfo("VHD-SCALAR-RANGE", bound.Text,
                $"{what}: the bound '{bound.Text}' could not be computed when the design was read ({ex.Message}); its objects start at the base type's 'left " +
                "and their values are not checked against the range", bound.Line);
            return null;
        }
    }

    // A bound's value as a real, or null with a notice.
    private double? RealOf(object? value, (string Text, int Line) bound, string what)
    {
        if (value is null) return null;
        if (value is double d) return d;
        if (Ir.IrCodec.TryInteger(value, out long n)) return n;
        if (value is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return parsed;
        _comparator.Diagnostics.AddInfo("VHD-SCALAR-RANGE", bound.Text,
            $"{what}: the bound '{bound.Text}' is '{value}', not a real; its objects start at real'left", bound.Line);
        return null;
    }

    /// <summary>
    /// Steps over the resolution indication of a subtype (<c>(resolved)</c> of <c>subtype ufixed is (resolved)
    /// UNRESOLVED_ufixed</c>, or a function name before the mark): the values are resolved as std_logic's are.
    /// </summary>
    private void SkipResolutionIndication()
    {
        if (_streamer.Current?.Value == "(" && _streamer.Slice(_streamer.Position + 2, _streamer.Position + 3) is [{ Value: ")" }])
            for (int i = 0; i < 3; i++) _streamer.MoveNext();
        else if (_streamer.Current?.Type == IDENTIFIERS && _streamer.Peek() is { Type: IDENTIFIERS } && PeekTypeMark().Custom is null)
            _streamer.MoveNext();
    }

    /// <summary>
    /// A subtype of an array type of the design (<c>subtype real_vector_n is real_vector (0 to 27)</c>, C24b): that
    /// array type, constrained by the subtype's range when it has one, under the subtype's name; null for another base.
    /// The stream is left after the constraint.
    /// </summary>
    private TypeDefinition? ArraySubtype(string subtypeName)
    {
        SkipResolutionIndication();
        if (PeekTypeMark() is not { Custom: { Kind: TypeKind.Array } baseType }) return null;
        _streamer.MoveNext(); // the type mark
        if (_streamer.Current?.Value != "(") return baseType.Renamed(subtypeName);
        return FoldRange(ReadParenthesized()) is { } range
            ? baseType.Constrain(range.Left, range.Right, range.IsDownto).Renamed(subtypeName)
            : null;
    }

    /// <summary>
    /// A subtype of an enumeration (<c>subtype rgb is color range r to b</c>, or <c>is color</c>): the enumeration, with the
    /// positions its range takes (v3.3.3 N6; before, the subtype was dropped and its objects read as opaque 32-bit vectors).
    /// Null for another base. A bound that is not a literal of the type is a notice, and the subtype takes the whole type.
    /// </summary>
    private TypeDefinition? EnumSubtype(string subtypeName, int line)
    {
        if (PeekTypeMark() is not { Custom: { Kind: TypeKind.Enumeration } baseType }) return null;
        _streamer.MoveNext(); // the type mark
        var subtype = baseType.Renamed(subtypeName);
        if (_streamer.Current?.Value.Equals("range", StringComparison.OrdinalIgnoreCase) != true) return subtype;
        _streamer.MoveNext(); // range
        string left = _streamer.Current?.Value ?? string.Empty;
        _streamer.MoveNext();
        _streamer.MoveNext(); // to|downto
        string right = _streamer.Current?.Value ?? string.Empty;
        int first = baseType.EnumValues.FindIndex(l => l.Equals(left, StringComparison.OrdinalIgnoreCase));
        int last = baseType.EnumValues.FindIndex(l => l.Equals(right, StringComparison.OrdinalIgnoreCase));
        if (first < 0 || last < 0)
        {
            _comparator.Diagnostics.AddInfo("VHD-SUBTYPE-RANGE", subtypeName,
                $"the range '{left}' to '{right}' of subtype '{subtypeName}' does not name two literals of '{baseType.Name}' " +
                $"({string.Join(", ", baseType.EnumValues)}); its objects take every literal of '{baseType.Name}'", line);
            return subtype;
        }
        subtype.EnumRange = (Math.Min(first, last), Math.Max(first, last));
        return subtype;
    }

    /// <summary>1-based line of the current token (0 at the end of the text), for skip notices.</summary>
    private int CurrentSourceLine => _streamer.Current is { } t ? t.Line + 1 : 0;

    /// <summary>
    /// Skips a subtype declaration until ';'. Records the subtype's name in
    /// the diagnostic log — synth treats subtypes as their base type.
    /// </summary>
    private void SkipSubtypeDeclaration()
    {
        int _iter = 0;
        int declLine = CurrentSourceLine;
        ParseTrace.Log($"begin@{(_streamer.Current?.Line ?? 0) + 1}");
        _streamer.MoveNext(); // 'subtype'
        string subtypeName = _streamer.Current?.Value ?? string.Empty;
        _streamer.MoveNext(); // the name
        if (_streamer.Current?.Value.Equals("is", StringComparison.OrdinalIgnoreCase) == true) _streamer.MoveNext();
        var named = ArraySubtype(subtypeName) ?? EnumSubtype(subtypeName, declLine) ?? TimeSubtype(subtypeName) ?? RealSubtype(subtypeName)
                    ?? IntegerSubtype(subtypeName) ?? TryVectorSubtype(subtypeName);
        while (_streamer.Current != null && _streamer.Current.Value != ";")
        {
            ParseTrace.Step(ref _iter, _streamer, _currentCt);
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext(); // skip ';'
        }
        if (named is not null)
        {
            // G133: a constrained vector subtype names its shape (as a package one does).
            ParsedTypes.TryRegister(named);
            _comparator.Design.Packages.RegisterDesignType(named);
            _typeRegistry?.TryRegister(named);
            return;
        }
        _comparator.Diagnostics.AddInfo(
            "VHD-SUBTYPE-DROPPED",
            subtypeName,
            line: declLine,
            message:
            $"Subtype '{subtypeName}' is parsed but treated as its base type " +
            "in synthesis. Range constraints and resolution functions are " +
            "not enforced.");
    }

    /// <summary>
    /// Parses an alias declaration and registers the alias name as a Variable
    /// so later references resolve correctly. Supports the common forms:
    ///   <c>alias name is target(range);</c>
    ///   <c>alias name : subtype is target(range);</c>
    /// </summary>
    /// <remarks>
    /// Earlier this method consumed every token to the ';' without recording
    /// anything, so any reference to the alias later resolved through the
    /// fallback "implicit placeholder" path with size=0, value=0 — silently
    /// producing wrong netlists.
    ///
    /// Today the alias's effective width is derived from (in priority order):
    ///   1. An explicit subtype like <c>std_logic_vector(7 downto 0)</c>.
    ///   2. The slice expression on the target — <c>a(15 downto 8)</c> → 8.
    ///   3. Default to 1 when neither shape is recoverable.
    /// </remarks>
    private void SkipAliasDeclaration()
    {
        int declLine = CurrentSourceLine;
        _streamer.MoveNext(); // 'alias'
        string aliasName = _streamer.Current?.Value ?? string.Empty;
        if (_streamer.Current?.Type == IDENTIFIERS) _streamer.MoveNext();

        // `: subtype` (its range renumbers the indices) and `is target;`, as written.
        var subtypeTokens = new List<string>();
        var targetTokens = new List<string>();
        var into = subtypeTokens;
        if (_streamer.Current?.Value == ":") _streamer.MoveNext();
        for (int depth = 0; _streamer.Current is { } t && !(depth == 0 && t.Value == ";"); _streamer.MoveNext())
        {
            if (depth == 0 && t.Value.Equals("is", StringComparison.OrdinalIgnoreCase) && into == subtypeTokens) { into = targetTokens; continue; }
            if (t.Value == "(") depth++;
            else if (t.Value == ")") depth--;
            into.Add(t.Value);
        }
        if (_streamer.Current?.Value == ";") _streamer.MoveNext();
        if (string.IsNullOrEmpty(aliasName)) return;

        // G138: an alias of an object (`alias hi : std_logic_vector(3 downto 0) is a(7 downto 4);`)
        // names that object or that part of it; its references are rewritten to the target (ObjectAliases).
        string[] path = targetTokens.Count > 0 ? targetTokens[0].Split('.') : [];   // `r.lo` is one token
        string? targetBase = path.Length > 0 ? path[0] : null;
        var scope = ElaborationScope();
        var target = targetBase is null ? null
            : scope.FirstOrDefault(v => v.Name.Equals(targetBase, StringComparison.OrdinalIgnoreCase) && v.AliasOf is null);
        // A field of a record (`alias rlo is r.lo`): the field's shape.
        Variable? shape = target;
        foreach (var field in path.Skip(1))
            shape = shape?.Layout?.Field(field)?.Shape;
        if (target is not null && shape is not null)
        {
            var alias = new Variable { Name = aliasName, Type = shape.Type, Size = shape.Size, Value = target.Value, IsConstant = target.IsConstant };
            alias.CopyShapeFrom(shape);
            alias.AliasOf = string.Join(" ", targetTokens);
            alias.AliasRange = RangeOf(subtypeTokens);
            alias.AliasTargetRange = targetTokens.Count > 1 ? RangeOf(targetTokens[1..]) : target.HasDeclaredRange ? (target.LeftBound!.Value, target.RightBound!.Value, target.IsDownto) : null;
            // The alias's own shape: the part it names, indexed as its subtype says (or as the target part).
            if ((alias.AliasRange ?? alias.AliasTargetRange) is { } own && targetTokens.Count > 1)
            {
                alias.SetDeclaredRange(own.Left, own.Right, own.Downto);
                alias.Size = (Math.Abs(own.Left - own.Right) + 1) * Math.Max(1, target.ElementSize);
            }
            Variables.Add(alias);
            return;
        }
        // An alias of a subprogram, a type or a name Kmila does not see here: a placeholder, as before.
        int finalSize = Math.Max(1, subtypeTokens.Count > 0 && RangeOf(subtypeTokens) is { } r ? Math.Abs(r.Left - r.Right) + 1 : 1);
        Variables.Add(new Variable
        {
            Name = aliasName,
            Type = finalSize > 1 ? Constants.DATATYPES.STD_LOGIC_VECTOR : Constants.DATATYPES.STD_LOGIC,
            Size = finalSize,
            Value = 0,
        });
        _comparator.Diagnostics.AddInfo("VHD-ALIAS-PLACEHOLDER", aliasName, line: declLine,
            message: $"Alias '{aliasName}' of '{string.Join(" ", targetTokens)}': Kmila reads aliases of objects only; this one stands for a constant placeholder of {finalSize} bit(s)");
    }

    // The static range `(L to|downto R)` in <paramref name="tokens"/> (after a type mark or a name), or null.
    private (int Left, int Right, bool Downto)? RangeOf(List<string> tokens)
    {
        int open = tokens.IndexOf("(");
        if (open < 0 || tokens.LastIndexOf(")") is var close && close <= open) return null;
        return FoldRange(tokens[(open + 1)..close]) is { } range ? (range.Left, range.Right, range.IsDownto) : null;
    }

    /// <summary>
    /// Consumes a parenthesised range expression starting at <c>(</c>, returning
    /// the literal width when the form is <c>(N to M)</c> or <c>(N downto M)</c>
    /// with both bounds as integer literals. Returns 0 for any other shape so
    /// the caller can fall back to a default size.
    /// </summary>
    private int ConsumeAndMeasureRange()
    {
        if (_streamer.Current?.Value != "(") return 0;
        _streamer.MoveNext(); // '('

        var tokens = new List<string>();
        int depth = 1;
        while (_streamer.Current != null && depth > 0)
        {
            string v = _streamer.Current.Value;
            if (v == "(") depth++;
            else if (v == ")")
            {
                depth--;
                if (depth == 0) break;
            }
            tokens.Add(v);
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value == ")") _streamer.MoveNext();

        if (tokens.Count == 3
            && (tokens[1].Equals("downto", StringComparison.OrdinalIgnoreCase) ||
                tokens[1].Equals("to",     StringComparison.OrdinalIgnoreCase))
            && int.TryParse(tokens[0], out int a)
            && int.TryParse(tokens[2], out int b))
        {
            return Math.Abs(a - b) + 1;
        }
        return 0;
    }

    /// <summary>
    /// Skips a function declaration until 'end function;' or 'end &lt;function_name&gt;;'
    /// and records the function's name in <see cref="FunctionRegistry"/> as a
    /// black-box stub so downstream call-site parsing can recognise it.
    /// </summary>
    /// <remarks>
    /// Body capture (parameters, return type, statement list) is intentionally
    /// deferred — task #18 lands the name registration today; deeper
    /// signature + body extraction is part of task #20 (IEEE library
    /// synthesis), which needs the same machinery.
    /// </remarks>
    // The region a subprogram read here is declared in (v3.2.7 C8): the subprogram whose declarative part this reader
    // reads, else its package, else the design's own declarations.
    private string DeclaringRegion => _region ?? _package ?? Visibility.Global;

    /// <summary>
    /// The region of the subprogram <paramref name="name"/> read here (where its nested subprograms are declared) and
    /// what its signature and body see: that region first, then what this reader sees; its formals' type marks are read
    /// there too. Null when this reader's context is not known (the reading without visibility).
    /// </summary>
    private (string Region, Visibility? Seen) SubprogramRegion(string name, List<ParameterDefinition> parameters)
    {
        string region = Visibility.Nested(DeclaringRegion, name);
        var seen = _comparator.Visibility?.Inside(region);
        foreach (var p in parameters) p.Visibility = seen;
        return (region, seen);
    }

    private void SkipFunctionDeclaration()
    {
        // F-G-08 pass 4: shared iteration guard for the four while loops below.
        int _fnIter = 0;
        int _startLine = (_streamer.Current?.Line ?? 0) + 1;
        ParseTrace.Log($"begin@{_startLine}");
        // Skip 'function' keyword
        _streamer.MoveNext();

        // Get the function name (case-preserved for the registry, lowered
        // for matching the closing `end <name>;` token below).
        string functionNameRaw = _streamer.Current?.Value ?? "";
        string functionName    = functionNameRaw.ToLowerInvariant();
        _streamer.MoveNext(); // consume function name

        // Bench bug #19 follow-up: parse parameter list + return type + body
        // text so the function is callable, not a black-box stub. Anything
        // we can't decode falls back to the legacy stub behaviour silently.
        var parameters = new List<ParameterDefinition>();
        var returnType = Constants.DATATYPES.UNKNOWN;
        int returnTypeSize = 0;
        string? customReturnTypeName = null;
        string? returnTypeMark = null;

        if (_streamer.Current?.Value == "(")
        {
            _streamer.MoveNext(); // consume '('
            TryParseParameterList(parameters);
        }
        var (region, seen) = SubprogramRegion(functionNameRaw, parameters);

        if (_streamer.Current?.Value?.ToLowerInvariant() == "return")
        {
            _streamer.MoveNext(); // consume 'return'
            string retTypeTok = _streamer.Current?.Value ?? "std_logic";
            returnTypeMark = retTypeTok.ToLowerInvariant();
            returnType = Variable.GetDatatype(retTypeTok);
            if (returnType == Constants.DATATYPES.UNKNOWN)
                customReturnTypeName = retTypeTok;
            _streamer.MoveNext();
            // Optional vector range on return type, e.g. `return std_logic_vector(7 downto 0)`.
            if (_streamer.Current?.Value == "(")
            {
                _streamer.MoveNext();
                if (int.TryParse(_streamer.Current?.Value, out int hi))
                {
                    _streamer.MoveNext(); // hi
                    _streamer.MoveNext(); // downto/to
                    if (int.TryParse(_streamer.Current?.Value, out int lo))
                    {
                        returnTypeSize = Math.Abs(hi - lo) + 1;
                        _streamer.MoveNext();
                    }
                }
                while (_streamer.Current != null && _streamer.Current.Value != ")")
                {
                    ParseTrace.Step(ref _fnIter, _streamer, _currentCt);
                    _streamer.MoveNext();
                }
                if (_streamer.Current?.Value == ")") _streamer.MoveNext();
            }
            // G133: a return type named by a constrained vector subtype has its width and base mark.
            if (customReturnTypeName is not null
                && (_typeRegistry?.Get(customReturnTypeName) ?? ParsedTypes.Get(customReturnTypeName) ?? VisiblePackageType(customReturnTypeName, null))
                    is { Kind: TypeKind.Subtype, BaseType: Constants.DATATYPES.STD_LOGIC_VECTOR } named)
            {
                returnType = Constants.DATATYPES.STD_LOGIC_VECTOR;
                returnTypeSize = named.TotalSize;
                returnTypeMark = named.BaseTypeName.ToLowerInvariant();
            }
            // A subtype of time (delay_length, a user's `time range …`): the function returns a time (v3.3.3 N6).
            else if (customReturnTypeName is not null
                     && ((_typeRegistry?.Get(customReturnTypeName) ?? ParsedTypes.Get(customReturnTypeName) ?? VisiblePackageType(customReturnTypeName, null))
                         ?? (customReturnTypeName.Equals("delay_length", StringComparison.OrdinalIgnoreCase) ? TypeDefinition.DelayLength : null))
                        is { IsTimeSubtype: true })
            {
                returnType = Constants.DATATYPES.INTEGER;
                returnTypeMark = PhysicalTime.TypeMark;
            }
        }

        // A declaration ahead of its body (`function f(...) return t;`, for mutual recursion): no
        // body here; the definition that follows in the region registers it (G124).
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext();
            return;
        }
        // Look ahead for `is`, then capture body tokens from the
        // architecture-level `begin` to the matching `end`. Inner if/case/
        // loop blocks have their own `begin`/`end` pairs so we count depth.
        if (_streamer.Current?.Value?.ToLowerInvariant() == "is")
        {
            _streamer.MoveNext();
        }

        // Local declarations (variables, constants, types) until the body's `begin`,
        // read by the same declaration parser as a process's: user types (arrays of
        // vectors, records), constant bounds and initial values (G54: a local
        // `m : mem_t` was untyped and the function returned '0').
        var localVariables = ParseSubprogramLocals(parameters, seen, region);
        if (_streamer.Current?.Value?.ToLowerInvariant() == "begin")
        {
            _streamer.MoveNext(); // consume 'begin'
        }

        // Capture body tokens until the matching `end` of the function.
        // Track nesting on the canonical VHDL constructs that open a body:
        //   if / case / process / function / procedure / generate / block
        //   + for / while (the trailing `loop` keyword is part of the same
        //     construct and must NOT count as a second opener)
        //   + standalone `loop` (used as `loop ... end loop` — rare).
        // Closers come as `end <keyword>` (or `end <name>`); we peek the
        // token after each `end` and consume both as a single close so the
        // depth counter stays balanced. The legacy code treated `end if`
        // as decrement+increment, which silently terminated the body at
        // the first inner `end` for any function whose body contained an
        // `if` / `case` / `loop` / etc. Bench bug #24 (P4 key_index).
        var bodyTokens = new List<Token>();
        int innerDepth = 0;
        bool inWait = false; // inside `wait … ;`: its `for` is a timeout, not a loop (r2: «Unexpected end of input»)
        while (_streamer.Current != null)
        {
            ParseTrace.Step(ref _fnIter, _streamer, _currentCt);
            string val = _streamer.Current.Value ?? string.Empty;
            string low = val.ToLowerInvariant();
            if (low == "wait") inWait = true;
            else if (val == ";") inWait = false;

            if ((low == "for" && !inWait) || low == "while")
            {
                // Loop opener: increment once and consume tokens up to
                // (and including) the matching `loop` keyword so it
                // doesn't double-count below.
                innerDepth++;
                bodyTokens.Add(_streamer.Current);
                _streamer.MoveNext();
                while (_streamer.Current != null
                    && _streamer.Current.Value?.ToLowerInvariant() != "loop")
                {
                    ParseTrace.Step(ref _fnIter, _streamer, _currentCt);
                    bodyTokens.Add(_streamer.Current);
                    _streamer.MoveNext();
                }
                if (_streamer.Current != null)
                {
                    bodyTokens.Add(_streamer.Current); // the `loop`
                    _streamer.MoveNext();
                }
                continue;
            }

            if (low == "if" || low == "case" || low == "process"
             || low == "function" || low == "procedure"
             || low == "generate" || low == "block"
             || low == "loop")
            {
                innerDepth++;
                bodyTokens.Add(_streamer.Current);
                _streamer.MoveNext();
                continue;
            }

            if (low == "end")
            {
                if (innerDepth == 0)
                {
                    // The function's own `end` — let the caller consume
                    // the closer keyword + optional name + `;`.
                    break;
                }
                innerDepth--;
                bodyTokens.Add(_streamer.Current);
                _streamer.MoveNext();
                // Consume the following closer keyword / identifier so
                // the next iteration doesn't see `if`/`loop`/etc. and
                // mis-count it as a fresh opener.
                if (_streamer.Current != null)
                {
                    bodyTokens.Add(_streamer.Current);
                    _streamer.MoveNext();
                }
                continue;
            }

            bodyTokens.Add(_streamer.Current);
            _streamer.MoveNext();
        }

        if (!string.IsNullOrEmpty(functionNameRaw))
        {
            // Register a real FunctionDefinition (signature + body) so call
            // sites run its compiled body (DeferredUserFunction) instead of the
            // black-box stub. PackageRegistry is the registry those calls read;
            // FunctionRegistry still gets the entry so the parser-side
            // user-function detection (IsUserFunction etc.) keeps working.
            var def = new FunctionDefinition
            {
                Name = functionNameRaw,
                Parameters = parameters,
                ReturnType = returnType,
                ReturnTypeSize = returnTypeSize,
                CustomReturnTypeName = customReturnTypeName,
                ReturnTypeMark = returnTypeMark,
                Body = bodyTokens,
                SourceFile = _sourceFile,
                LocalVariables = localVariables,
                LocalTypes = _subprogramTypes,
                IsPackageMember = _package is not null,
                Region = DeclaringRegion,
                Visibility = seen,
                IsFunction = true,
            };
            _comparator.Design.Functions.Register(def);
            _comparator.Design.Packages.RegisterFunction(def);
            // Its body is checked now, called or not: compile errors and R2 are analysis errors (v3.2.4 E).
            if (_checkBodies) _regionBodies.Add(def);
        }

        // Now consume the closing `end function;` / `end <name>;` tokens.
        if (_streamer.Current?.Value?.ToLowerInvariant() == "end")
        {
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value?.ToLowerInvariant() == "function" ||
            (_streamer.Current?.Value?.ToLowerInvariant() == functionName))
        {
            _streamer.MoveNext();
        }
        // Optional second name (`end function pack`).
        if (_streamer.Current?.Type == IDENTIFIERS)
        {
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext();
        }
    }

    /// <summary>
    /// Parses a function parameter list starting after the opening '('.
    /// Recognises <c>name : type</c> and <c>name : type(H downto L)</c>;
    /// stops at the matching ')'. Best-effort: anything unrecognised is
    /// skipped so a partial parameter list doesn't poison the whole
    /// function declaration.
    /// </summary>
    private void TryParseParameterList(List<ParameterDefinition> parameters)
    {
        int _iter = 0;
        int depth = 1;
        while (_streamer.Current != null && depth > 0)
        {
            ParseTrace.Step(ref _iter, _streamer, _currentCt);
            // Param name(s) until ':'. F-G-14 (Session 23, 2026-07-18):
            // also capture the optional `signal`/`variable`/`constant`
            // object class that precedes the name list — previously
            // dropped by the KEYWORDS filter, but signal-class formals
            // need to be aliased to the caller's Variable object so
            // `<=` inside the body schedules against the caller's driver.
            var names = new List<string>();
            bool isSignal = false;
            while (_streamer.Current != null && _streamer.Current.Value != ":")
            {
                ParseTrace.Step(ref _iter, _streamer, _currentCt);
                if (_streamer.Current.Value == ")") { depth--; if (depth == 0) { _streamer.MoveNext(); return; } }
                var lower = _streamer.Current.Value?.ToLowerInvariant();
                if (lower == "signal") isSignal = true;
                if (_streamer.Current.Type == IDENTIFIERS) names.Add(_streamer.Current.Value!);
                _streamer.MoveNext();
            }
            if (_streamer.Current?.Value != ":") return;
            _streamer.MoveNext(); // consume ':'

            // Optional mode (`in`/`out`/`inout`).
            ParameterMode mode = ParameterMode.In;
            string modeTok = _streamer.Current?.Value?.ToLowerInvariant() ?? string.Empty;
            if (modeTok == "in" || modeTok == "out" || modeTok == "inout")
            {
                mode = modeTok switch
                {
                    "out"   => ParameterMode.Out,
                    "inout" => ParameterMode.InOut,
                    _       => ParameterMode.In,
                };
                _streamer.MoveNext();
            }

            string typeTok = _streamer.Current?.Value ?? "std_logic";
            var dataType = Variable.GetDatatype(typeTok);
            string? customTypeName = dataType == Constants.DATATYPES.UNKNOWN ? typeTok : null;
            bool constrained;
            (int Left, int Right, bool IsDownto)? range;
            int size;
            if (dataType == Constants.DATATYPES.UNKNOWN && PeekTypeMark() is { Custom: { Kind: TypeKind.Subtype } } subtypeMark)
            {
                // A subtype (`v : word`, `word is unsigned(WIDTH - 1 downto 0)`): its base type, mark and
                // range, read by the one subtype-indication parser objects use (C24b).
                var subtype = ParseSubtypeIndication(subtypeMark);
                dataType = subtype.Type;
                typeTok = BaseTypeMark(subtype);
                customTypeName = null;
                range = subtype.Left is int sl && subtype.Right is int sr ? (sl, sr, subtype.IsDownto) : null;
                constrained = range is not null;
                size = range is not null ? subtype.Width : 0;
            }
            else
            {
                // An array of std_logic/bit of the design (`arg : uf`, ufixed: C24b) is a vector formal: it takes its
                // actual's range when unconstrained; its type name stays for overloads.
                if (dataType == Constants.DATATYPES.UNKNOWN && PeekTypeMark() is { Custom: { Kind: TypeKind.Array, ElementSize: <= 1,
                        BaseType: Constants.DATATYPES.STD_LOGIC or Constants.DATATYPES.BIT } })
                    dataType = Constants.DATATYPES.STD_LOGIC_VECTOR;
                _streamer.MoveNext();
                // The index constraint, folded like any other range (`W-1 downto 0`); none
                // written means an unconstrained formal that takes its actual's shape.
                constrained = _streamer.Current?.Value == "(";
                range = constrained ? FoldRange(ReadParenthesized()) : null;
                size = range is var (rl, rr, _) ? Math.Abs(rl - rr) + 1 : 0;
            }

            // Optional default value `:= expr` (G109): its text, up to the next `;` or the closing `)`.
            string? defaultValue = null;
            if (_streamer.Current?.Value == ":=")
            {
                _streamer.MoveNext();
                var tokens = new List<string>();
                int nesting = 0;
                while (_streamer.Current is { } t && !(nesting == 0 && (t.Value == ";" || t.Value == ")")))
                {
                    if (t.Value == "(") nesting++;
                    else if (t.Value == ")") nesting--;
                    tokens.Add(t.Value);
                    _streamer.MoveNext();
                }
                defaultValue = string.Join(" ", tokens);
            }

            foreach (var n in names)
            {
                parameters.Add(new ParameterDefinition
                {
                    Name = n,
                    Type = dataType,
                    CustomTypeName = customTypeName,
                    TypeMark = Variable.CanonicalMark(typeTok),
                    Mode = mode,
                    Size = size,
                    Range = range,
                    // Also an unconstrained array type of the user (`d : natural_vector`): it takes its actual's range.
                    IsUnconstrained = (dataType == Constants.DATATYPES.STD_LOGIC_VECTOR && !constrained)
                        || (customTypeName is { } arrayMark && _comparator.Design.Packages.LookupType(arrayMark) is { Kind: TypeKind.Array, IsUnconstrained: true }),
                    IsSignal = isSignal,
                    DefaultValue = defaultValue,
                });
            }

            // Separator: ';' (next param) or ')' (end).
            if (_streamer.Current?.Value == ";")
            {
                _streamer.MoveNext();
                continue;
            }
            if (_streamer.Current?.Value == ")")
            {
                _streamer.MoveNext();
                return;
            }
            // Unexpected token — bail.
            return;
        }
    }

    /// <summary>
    /// Skips a procedure declaration until 'end procedure;' or 'end &lt;procedure_name&gt;;'
    /// and registers a black-box stub in <see cref="FunctionRegistry"/>.
    /// </summary>
    private void SkipProcedureDeclaration()
    {
        // Skip 'procedure' keyword
        _streamer.MoveNext();

        // Get the procedure name (case-preserved + lowered for matching).
        string procedureNameRaw = _streamer.Current?.Value ?? "";
        string procedureName    = procedureNameRaw.ToLowerInvariant();
        _streamer.MoveNext(); // consume procedure name

        // F-G-12 (2026-07-18): capture parameters + body tokens so
        // call sites can inline the procedure at runtime. Prior to F-G-12
        // this method registered only the name (black-box stub), so
        // `press_key(KEY_1);` in a testbench dropped silently.
        var parameters = new List<ParameterDefinition>();
        if (_streamer.Current?.Value == "(")
        {
            _streamer.MoveNext(); // consume '('
            TryParseParameterList(parameters);
        }
        var (region, seen) = SubprogramRegion(procedureNameRaw, parameters);

        // Optional 'is'.
        // A declaration ahead of its body (`procedure p(...);`, for mutual recursion): no body here;
        // the definition that follows in the region registers it (G124).
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext();
            return;
        }
        if (_streamer.Current?.Value?.ToLowerInvariant() == "is")
        {
            _streamer.MoveNext();
        }

        // Local declarations (variables, constants, types) between 'is' and the
        // body-opening 'begin', read like a function's (G94: a local `l : line`
        // was skipped, so `write(l, …)` in the body found no `l`).
        var localVariables = ParseSubprogramLocals(parameters, seen, region);
        if (_streamer.Current?.Value?.ToLowerInvariant() == "begin")
        {
            _streamer.MoveNext();
        }

        // Capture body tokens while walking until `end procedure` or
        // `end <procedure_name>`. F-G-12 (2026-07-18): the previous
        // begin/end-depth walk got confused by fragmented string literals
        // (`" end "` tokenized into a lone `end` token would false-fire)
        // and by `wait for N ns;` (misread as a for-loop header). The
        // two-token `end <procedure|name>` match here is naturally
        // string-safe: an `end` inside a report string is followed by
        // more string fragments, not `procedure`/`<name>`.
        var bodyTokens = new List<Token>();
        int _bodyIter = 0;
        bool consumedEnd = false;
        ParseTrace.Log($"proc-body-capture@{(_streamer.Current?.Line ?? 0) + 1}");
        while (_streamer.Current != null)
        {
            ParseTrace.Step(ref _bodyIter, _streamer, _currentCt);
            string val = _streamer.Current.Value ?? string.Empty;
            string low = val.ToLowerInvariant();

            if (low == "end")
            {
                // Peek one token ahead. If it's `procedure` or the
                // procedure name, THIS is the real end — bail out. Any
                // other `end` (from `end if` / `end loop` / `end case` /
                // even a stray `end` inside a string fragment) gets
                // captured as normal body content.
                var here = _streamer.Current;
                _streamer.MoveNext();
                string? next = _streamer.Current?.Value?.ToLowerInvariant();
                if (next == "procedure" || next == procedureName)
                {
                    // Consume `end`, `procedure`/<name>, optional
                    // second name identifier, `;`. Same shape as
                    // the pre-F-G-12 logic — no post-loop wrap needed.
                    _streamer.MoveNext(); // procedure / <name>
                    if (_streamer.Current?.Type == IDENTIFIERS)
                        _streamer.MoveNext(); // optional second name
                    if (_streamer.Current?.Value == ";")
                        _streamer.MoveNext();
                    consumedEnd = true;
                    break;
                }
                // Not the real end — record it and continue with the next token.
                bodyTokens.Add(here);
                continue;
            }

            bodyTokens.Add(_streamer.Current);
            _streamer.MoveNext();
        }

        if (!string.IsNullOrEmpty(procedureNameRaw))
        {
            var procedure = new FunctionDefinition
            {
                Name = procedureNameRaw,
                Parameters = parameters,
                Body = bodyTokens,
                SourceFile = _sourceFile,
                LocalVariables = localVariables,
                LocalTypes = _subprogramTypes,
                IsPackageMember = _package is not null,
                Region = DeclaringRegion,
                Visibility = seen,
                IsFunction = false,   // procedures may have side effects
            };
            _comparator.Design.Functions.Register(procedure);
            // Its body is checked now, called or not: compile errors are analysis errors (v3.2.4 E).
            if (_checkBodies && procedure.HasBody) _regionBodies.Add(procedure);
        }

        // If the loop exited without matching a real `end procedure`
        // (malformed input / EOF), fall back to the pre-F-G-12 tolerant
        // consume-any-end-and-run-off behaviour so the outer parser can
        // still make progress instead of dying at the very next token.
        if (!consumedEnd)
        {
            if (_streamer.Current?.Value?.ToLowerInvariant() == "end") _streamer.MoveNext();
            if (_streamer.Current?.Value?.ToLowerInvariant() == "procedure" ||
                _streamer.Current?.Value?.ToLowerInvariant() == procedureName)
                _streamer.MoveNext();
            if (_streamer.Current?.Type == IDENTIFIERS) _streamer.MoveNext();
            if (_streamer.Current?.Value == ";") _streamer.MoveNext();
        }
    }

    /// <summary>
    /// Skips an attribute declaration or specification until ';' and logs
    /// a diagnostic so the user knows the attribute is purely syntactic
    /// for now (synth pragmas like <c>attribute keep of sig : signal is true;</c>
    /// don't influence the netlist yet).
    /// </summary>
    private void SkipAttributeDeclaration()
    {
        int _iter = 0;
        int declLine = CurrentSourceLine;
        // Try to grab the attribute name for the diagnostic subject.
        _streamer.MoveNext(); // 'attribute'
        string attrName = _streamer.Current?.Value ?? string.Empty;
        while (_streamer.Current != null && _streamer.Current.Value != ";")
        {
            ParseTrace.Step(ref _iter, _streamer, _currentCt);
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext(); // skip ';'
        }
        _comparator.Diagnostics.AddInfo(
            "VHD-ATTR-DROPPED",
            attrName,
            line: declLine,
            message:
            $"Attribute '{attrName}' is recognised syntactically but does not " +
            "affect the synthesised netlist. Synth pragmas (keep / mark_debug / " +
            "ram_style / etc.) are read-only metadata in this build.");
    }

    /// <summary>
    /// Skips a disconnect specification until ';'.
    /// </summary>
    private void SkipDisconnectSpec()
    {
        int _iter = 0;
        int declLine = CurrentSourceLine;
        while (_streamer.Current != null && _streamer.Current.Value != ";")
        {
            ParseTrace.Step(ref _iter, _streamer, _currentCt);
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value == ";")
        {
            _streamer.MoveNext(); // skip ';'
        }
        _comparator.Diagnostics.AddInfo(
            "VHD-DISCONNECT-DROPPED",
            "",
            line: declLine,
            message:
            "Disconnect specification dropped — guarded-signal driver " +
            "disconnect timing is not modelled.");
    }

    /// <summary>
    /// The first token of the statement where this declarative region ended without its
    /// <c>begin</c> (GHDL rejects that; the caller reads the statements from here), or null.
    /// </summary>
    public Token? StatementStartedAt { get; private set; }

    /// <summary>
    /// Consumes the <c>begin</c> that ends this declarative region (of a <paramref name="region"/>).
    /// Without it, when a statement started the region's statements (<see cref="StatementStartedAt"/>),
    /// GHDL rejects it and Kmila reads them from there with a notice (rule 26).
    /// </summary>
    public void ConsumeBegin(string region)
    {
        // The statements read a name declared with a keyword's spelling as that name (I4i).
        _comparator.Design.ReservedNames.RetypeUses(_streamer);
        if (Interpreter.Vhdl.Readers.EndClause.Is(_streamer.Current, "begin")) { _streamer.MoveNext(); return; }
        if (StatementStartedAt is { } at && ReferenceEquals(at, _streamer.Current))
        {
            _comparator.Diagnostics.AddConformance("GHDL-MISSING-BEGIN", at,
                "object class keyword such as 'variable' is expected",
                $"ends the declarations of the {region} before '{at.Value}' and reads its statements from there (the 'begin' is missing)");
            return;
        }
        _streamer.Expect(KEYWORDS); // begin
    }

    /// <summary>
    /// True when <paramref name="token"/> starts a statement, not a declaration: a name (every
    /// declaration starts with its reserved word) or a statement's reserved word.
    /// </summary>
    private bool StartsStatement(Token token) =>
        token.Type == IDENTIFIERS
            ? !IsDeclarationWord(token.Value)
              && (_streamer.Peek()?.Value == ":" || Interpreter.Vhdl.Readers.SimpleStatement.PeekAfterTarget(_streamer)?.Value is "<=" or ":=")
            : token.Type == KEYWORDS && Interpreter.Vhdl.Readers.StatementWords.ConcurrentStart.Contains(token.Value);

    /// <summary>Words that start a declaration in a declarative region.</summary>
    private static readonly HashSet<string> DeclarationWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "signal", "variable", "constant", "shared", "type", "subtype", "file", "alias", "attribute",
        "component", "function", "procedure", "pure", "impure", "for", "use", "disconnect", "group", "package",
    };

    /// <summary>True when <paramref name="word"/> starts a declaration.</summary>
    private static bool IsDeclarationWord(string word) => DeclarationWords.Contains(word);

    /// <summary>
    /// Where a declaration skip must stop even without its ';': the end of this
    /// declarative region ('begin', or the region's own closing word).
    /// </summary>
    private bool EndsDeclarativeRegion(Token token)
    {
        string value = token.Value.ToLowerInvariant();
        return value == "begin" || value == _breaker;
    }

    /// <summary>
    /// Consumes a parenthesised group at the cursor and returns the tokens
    /// between its outer parentheses.
    /// </summary>
    private List<string> ReadParenthesized()
    {
        var tokens = new List<string>();
        _streamer.MoveNext(); // '('
        int depth = 0;
        while (_streamer.Current != null && !(_streamer.Current.Value == ")" && depth == 0))
        {
            if (_streamer.Current.Value == "(") depth++;
            else if (_streamer.Current.Value == ")") depth--;
            tokens.Add(_streamer.Current.Value);
            _streamer.MoveNext();
        }
        if (_streamer.Current?.Value == ")")
            _streamer.MoveNext();
        return tokens;
    }

    /// <summary>
    /// Folds <c>L to|downto R</c> range tokens with constant bounds; null when
    /// there is no direction keyword or a bound is not constant.
    /// </summary>
    private (int Left, int Right, bool IsDownto)? FoldRange(List<string> tokens)
    {
        int dir = tokens.FindIndex(t => t.Equals("to", StringComparison.OrdinalIgnoreCase)
                                     || t.Equals("downto", StringComparison.OrdinalIgnoreCase));
        if (dir <= 0) return null;
        return FoldSimpleExpr(tokens.GetRange(0, dir)) is int left
               && FoldSimpleExpr(tokens.GetRange(dir + 1, tokens.Count - dir - 1)) is int right
            ? (left, right, tokens[dir].Equals("downto", StringComparison.OrdinalIgnoreCase))
            : null;
    }

    /// <summary>
    /// Folds a range-bound expression to an integer with <see cref="StaticExpression"/>;
    /// names are this scope's constants and package constants (<see cref="ConstantLookup"/>).
    /// Null when it is not static here — the caller then falls back to its default.
    /// </summary>
    private int? FoldSimpleExpr(List<string> tokens)
    {
        // One static evaluator for every bound (precedence, `**`, `mod`, parentheses; G97:
        // `0 to 2**4-1` folded to nothing); names resolve as constants of this scope.
        string text = string.Join(" ", tokens);
        if (StaticExpression.TryEvaluate(text, ConstantLookup(), out long value)) return (int)value;
        // A bound that calls a function with a body (`log2c(DEPTH) - 1`, C11) is computed now by
        // the expression evaluator, like an initial value.
        bool callsFunction = tokens.Count > 1 && Enumerable.Range(0, tokens.Count - 1)
            .Any(i => tokens[i + 1] == "(" && _comparator.Design.Packages.GetFunction(tokens[i]) is { HasBody: true });
        return callsFunction
            ? ElaborationValue.Int(text, ElaborationScope(), (_streamer.Current ?? _streamer.Previous)?.SourceLine ?? 0, $"the range bound '{text}'", requireStatic: false)
            : null;
    }

    /// <summary>
    /// F-G-02 helper (session 8, 2026-07-09): coerce a <see cref="GetVariableValue"/>
    /// return to <c>int</c>, falling back to <see cref="PackageRegistry"/>
    /// when the value is an identifier string like <c>BUZ_LONG_TICKS</c> that
    /// the local lookup didn't resolve. Returns 0 on any resolution failure —
    /// matches the pre-existing <c>Convert.ToInt32</c> behaviour so downstream
    /// range-magnitude arithmetic keeps its old semantics on miss.
    /// </summary>
    private int ToInt32OrPackageConstant(object varValue)
    {
        if (varValue is int i) return i;
        if (varValue is string s)
        {
            string bare = s.Trim().Replace("_", string.Empty);
            if (int.TryParse(bare, out int lit)) return lit;
            var pkg = _comparator.Design.Packages.GetConstant(s.Trim());
            if (pkg?.Value is int pi) return pi;
            if (pkg?.Value is string ps && int.TryParse(ps, out int pp)) return pp;
        }
        try { return Convert.ToInt32(varValue, System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            // Best effort (the legacy range arithmetic): the bound counts as 0, and the log says which value was not a number.
            _comparator.Diagnostics.AddWarning("VHD-BOUND-NOT-INTEGER", varValue?.ToString() ?? "",
                $"the range bound or size '{varValue}' is not an integer ({e.Message}); 0 was used");
            return 0;
        }
    }

    /// <summary>
    /// F-G-02 helper: read one bound of an <c>integer range … to …</c>
    /// clause. If the current token is an identifier that resolves in
    /// <see cref="PackageRegistry"/>, take that constant's value and
    /// advance past the token — otherwise defer to <see cref="GetVariableValue"/>
    /// (legacy path). Kept as a scoped helper so package-constant lookup
    /// only fires for range bounds, not for every identifier throughout
    /// the parser.
    /// </summary>
    private int ReadRangeBound()
    {
        // A bound that is an expression (`2**N-1`, `-4`, C22): evaluated whole at elaboration.
        if (ExpressionUpTo(["to", "downto", ":=", ";", ")"]) is { } bound)
            return ElaborationValue.Int(bound.Text, ElaborationScope(), bound.Line, $"the range bound '{bound.Text}'", requireStatic: false);
        // One literal: its value (and nothing after it).
        if (_streamer.Current is { Type: LITERALS } literal && int.TryParse(literal.Value, out int number))
        {
            _streamer.MoveNext();
            return number;
        }
        // A signed bound (`range -4 to 3`): the sign applies to the bound after it.
        if (_streamer.Current?.Value is "-" or "+")
        {
            bool negative = _streamer.Current.Value == "-";
            _streamer.MoveNext();
            int magnitude = ReadRangeBound();
            return negative ? -magnitude : magnitude;
        }
        // Peek: identifier that PackageRegistry knows about?
        if (_streamer.Current?.Type == IDENTIFIERS)
        {
            string name = _streamer.Current.Value ?? string.Empty;
            var pkg = _comparator.Design.Packages.GetConstant(name);
            if (pkg?.Value != null)
            {
                if (pkg.Value is int pi)
                {
                    _streamer.MoveNext();
                    return pi;
                }
                if (pkg.Value is string ps && int.TryParse(ps, out int pp))
                {
                    _streamer.MoveNext();
                    return pp;
                }
            }
        }
        return ToInt32OrPackageConstant(GetVariableValue());
    }

    /// <summary>
    /// The value of the initial value <paramref name="text"/>, computed while the design is read by
    /// the one expression evaluator (expressions, function calls, C22 and C11). A value that cannot be
    /// computed yet (an operand known only when simulating) leaves the object at its type's default
    /// with a warning that says which value and why — never the default in silence (G54).
    /// </summary>
    /// <summary>
    /// The initializer read since <paramref name="start"/> when this is a subprogram's declarative
    /// region and it reads objects (a parameter, a local, a call): evaluated at each call; else null.
    /// </summary>
    private string? CallInitialOf(int start, Variable? shape)
    {
        if (!_subprogramRegion) return null;
        // Up to the declaration's `;` (the value readers may stop before it: `abs(y)` after `abs`).
        int end = start, depth = 0;
        for (; _streamer.Slice(end, end + 1) is [var t] && !(depth == 0 && t.Value == ";"); end++)
            depth += t.Value == "(" ? 1 : t.Value == ")" ? -1 : 0;
        string text = string.Join(" ", _streamer.Slice(start, end).Select(t => t.Value));
        // Anything but literals: a parameter (constant in VHDL, yet another value at each call), a local, a call.
        try
        {
            if (!ExpressionCompiler.Compile(text, ElaborationScope(), _streamer.Previous?.SourceLine ?? 0, shape).Postfix.Any(ReadsName)) return null;
            while (_streamer.Position < end) _streamer.MoveNext();   // all of it is the value, whatever the reader above took
            return text;
        }
        catch (ParserException e)
        {
            // Best effort: not an expression this compiler reads alone (an aggregate with `others` …);
            // the value read when the body was read stands, and the log says why.
            _comparator.Diagnostics.AddInfo("VHD-INITIAL-ONCE", text,
                $"the initial value '{text}' is computed once, when the subprogram is read, not at each call ({e.Message})", e.Line);
            return null;
        }
    }

    private static bool ReadsName(object item) =>
        item is not (Operator or int or string) && !(item is Variable v && v.Name.StartsWith("Literal", StringComparison.Ordinal));

    private object ComputedInitialValue(string text, int line)
    {
        try
        {
            return ElaborationValue.Of(text, ElaborationScope(), line, $"the initial value '{text}'", requireStatic: false).Value ?? new object();
        }
        catch (Exception e) when (e is SimulationRuntimeException || e.InnerException is SimulationRuntimeException)
        {
            // A subprogram local that reads its parameters is computed at each call (CallInitialOf).
            if (_subprogramRegion) return new object();
            _comparator.Diagnostics.AddWarning("VHD-INITIAL-UNKNOWN", text,
                $"the initial value '{text}' could not be computed when the design was read ({e.Message}); the object starts at its type's default",
                line);
            return new object();
        }
        catch (Exception e) when (e is not ParserException)
        {
            // A subprogram local: its value is computed at each call (CallInitialOf), with the parameters.
            if (_subprogramRegion) return new object();
            throw new ParserException($"cannot evaluate the initial value '{text}': {e.Message}", line, 0, text, e);
        }
    }

    /// <summary>
    /// True when the single name <paramref name="name"/> of an initial value stands for a value to
    /// compute (C11): a function with a body called without parentheses, or a field of an object in
    /// scope (<c>R.a</c>, <c>R.b.c</c>).
    /// </summary>
    private bool NamesComputedValue(string name)
    {
        if (_comparator.Design.Packages.GetFunction(name) is { HasBody: true }) return true;
        int dot = name.IndexOf('.');
        if (dot <= 0) return false;
        string prefix = name[..dot];
        return ElaborationScope().Any(v => v.Name.Equals(prefix, StringComparison.OrdinalIgnoreCase) && v.Layout != null)
               || _comparator.Design.Packages.GetConstant(prefix) is { Layout: not null };
    }

    /// <summary>The objects an initial value or a bound can read: the region's so far and the ones it sees.</summary>
    private AnalysisScope ElaborationScope()
    {
        var scope = _comparator.With(_comparator);
        scope.UnionWith(Variables);
        return scope;
    }

    /// <summary>Binary operators that make a run of tokens an expression rather than one value.</summary>
    private static readonly HashSet<string> ExpressionOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "+", "-", "*", "/", "**", "&", "mod", "rem", "and", "or", "xor", "nand", "nor", "xnor",
    };

    /// <summary>
    /// When the tokens from the cursor up to one of <paramref name="stops"/> (at the top level)
    /// form an expression with a binary operator, consumes them and returns their text and line;
    /// otherwise (one value) leaves the cursor and returns null.
    /// </summary>
    private (string Text, int Line)? ExpressionUpTo(string[] stops, bool any = false)
    {
        var tokens = new List<Token>();
        int depth = 0;
        foreach (var token in _streamer.Slice(_streamer.Position, int.MaxValue))
        {
            if (depth == 0 && stops.Any(s => token.Value.Equals(s, StringComparison.OrdinalIgnoreCase))) break;
            if (token.Value == "(") depth++;
            else if (token.Value == ")") depth--;
            tokens.Add(token);
        }
        bool expression = (tokens.Count > 2 && tokens.Skip(1).Any(t => ExpressionOperators.Contains(t.Value)))
                          || (tokens.Count >= 2 && tokens[0].Value is "-" or "+");
        if (!expression && !(any && tokens.Count > 0)) return null;
        foreach (var _ in tokens) _streamer.MoveNext();
        return (string.Join(' ', tokens.Select(t => t.Value)), tokens[0].SourceLine);
    }

    /// <summary>
    /// F-G-02 helper: minimum bit width needed to encode every integer in
    /// [low, high] (unordered — accepts <c>0 to N</c> or <c>N downto 0</c>).
    /// Uses <c>ceil(log2(max_magnitude + 1))</c> with a sign bit added when
    /// the range spans negatives. Returns 1 for degenerate/empty ranges.
    /// </summary>
    private static int RangeToBitWidth(int a, int b)
    {
        int lo = Math.Min(a, b);
        int hi = Math.Max(a, b);
        // Magnitude that needs to fit: farthest-from-zero endpoint.
        int magnitude = Math.Max(Math.Abs(lo), Math.Abs(hi));
        if (magnitude == 0) return 1;
        int bits = 0;
        int m = magnitude;
        while (m > 0) { bits++; m >>= 1; }
        if (lo < 0) bits += 1; // sign bit
        return bits;
    }
}