using System.Text.RegularExpressions;
using Interpreter.Ir;
using Parser.Models;
using Parser.Repositories;
using Parser.Services;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Readers;
using Interpreter.Vhdl.Semantics;
using Interpreter.Vhdl.Lowering;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Compiles the text of one VHDL expression, once, into an <see cref="IrExpr"/>: tokenizes it,
/// resolves every name against the scope (objects, constants, functions, attributes), and
/// orders operands and operators in postfix (<see cref="ShuntingYard"/>). It never splits on
/// <c>&lt;=</c>/<c>:=</c>: <c>a &lt;= b</c> here is the relational operator (G105). The text of an
/// assignment's right-hand side and of every condition goes through here; nothing compiles
/// again while simulating (v3.2.2).
/// </summary>
internal sealed class ExpressionCompiler
{
    /// <summary>The objects visible to the expression.</summary>
    private AnalysisScope Variables { get; }

    /// <summary>1-based source line, for diagnostics (0 = unknown).</summary>
    private int SourceLine { get; }

    // The type an aggregate without a typed partner takes: the assignment target's shape.
    private readonly Variable? _shape;
    private readonly List<string> _undeclared = [];

    private readonly string _text;

    /// <param name="text">The expression as written.</param>
    /// <param name="scope">The objects visible to it.</param>
    /// <param name="sourceLine">1-based source line (0 = unknown).</param>
    /// <param name="shape">The type an untyped aggregate takes (the assignment target's), or null.</param>
    public ExpressionCompiler(string text, AnalysisScope scope, int sourceLine, Variable? shape = null)
    {
        text = Interpreter.Vhdl.Models.ObjectAliases.Rewrite(text, scope); // an alias of an object is its target (G138)
        text = Interpreter.Vhdl.Models.MultiIndex.Rewrite(text, scope);   // m(i, j) of a matrix → m(i)(j) (G127)
        _text = text;
        Variables = scope;
        SourceLine = sourceLine;
        _shape = shape;
        _data = DropQualifierMarks(new Tokenizer(Variables.Parser).TokenizeLineReturn(text));
    }

    /// <summary>
    /// Compiles <paramref name="text"/> as an expression (never as an assignment);
    /// <paramref name="shape"/> is the type an untyped aggregate in it takes (the object it is
    /// assigned to, returned as or passed for), or null.
    /// </summary>
    public static IrExpr Compile(string text, AnalysisScope scope, int sourceLine = 0, Variable? shape = null) =>
        new ExpressionCompiler(text, scope, sourceLine, shape).Compile();


    /// <summary>The compiled expression.</summary>
    public IrExpr Compile()
    {
        // A call or an aggregate inside the expression compiles its own by recursion: deeper than the stack stops here, with its line.
        Interpreter.Engine.Models.NestingTooDeepException.ThrowIfTooDeep(SourceLine);
        if (Variables.Design.ReservedNames.OperatorNameIn(_text) is { } word)
            throw new ParserException(
                $"Kmila cannot yet read the operator word '{word}' as the name declared with it inside an expression " +
                $"(G136; GHDL rejects the declaration too: «an identifier is expected instead of '{word}'»); give it another name",
                SourceLine, 0, word);
        CheckComplete();
        var profile = ParseProfile.Enabled ? System.Diagnostics.Stopwatch.StartNew() : null;
        var postfix = new ShuntingYard(WithUnarySigns([.. Syntetize()], Variables.Design)).Result.ToArray();
        profile?.Stop();
        Variables.Parser.Profile.RecordExpressionCompile(profile?.ElapsedTicks ?? 0);
        postfix = UserOperators.Apply(postfix, Variables, SourceLine);
        CheckOperandTypes(postfix);
        foreach (var name in _undeclared)
            Variables.Diagnostics.AddConformance("BROKEN-NAME", name, $"no declaration for \"{name}\"", "reads 'U' for it", SourceLine, broken: true);
        return new VhdlExpr(postfix, _text, SourceLine, Variables.Design.Packages);
    }

    /// <summary>
    /// Operators that need an operand to their right (+, - and the reductions also stand alone, VHDL-2008): the
    /// symbols and every operator word (<see cref="ReservedNames.OperatorWords"/>) but the unary <c>abs</c> and <c>not</c>.
    /// </summary>
    private static readonly HashSet<string> BinaryOnly = new(
        new[] { "*", "/", "**", "&", "=", "/=", "<", "<=", ">", ">=", "?=", "?/=", "?<", "?<=", "?>", "?>=", "+", "-" }
            .Concat(ReservedNames.OperatorWords.Where(w => w is not ("abs" or "not"))),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// An expression that cannot be complete (M5 from the UI, v3.2.7): an operator with no operand to its right
    /// (<c>a and ;</c>, GHDL «primary expression expected») or a parenthesis never closed (<c>(a and b;</c>, GHDL
    /// «missing ')'»). Thrown as a <see cref="ParserException"/>: the statement reader reports it as a broken statement
    /// at its line, an error for <c>kmila check</c> too.
    /// </summary>
    private void CheckComplete()
    {
        static bool Literal(string t) => t.Length > 1 && (t[0] == '"' || t[0] == '\'' && t[^1] == '\'');
        int depth = 0;
        for (int i = 0; i < _data.Length; i++)
        {
            string token = _data[i];
            if (Literal(token)) continue;
            foreach (char c in token)
            {
                if (c == '(') depth++;
                else if (c == ')' && --depth < 0)
                    throw new ParserException($"')' without a '(' that it closes in \"{_text.Trim()}\": remove it or open the parenthesis it closes",
                        SourceLine, 0, ")");
            }
            string? next = i + 1 < _data.Length ? _data[i + 1] : null;
            if (BinaryOnly.Contains(token) && (next is null || next is ")" or ","))
                throw new ParserException(
                    $"primary expression expected after '{token}' in \"{_text.Trim()}\": the operator has no operand to its right; write it, or remove '{token}'",
                    SourceLine, 0, token);
        }
        if (depth > 0)
            throw new ParserException(
                $"missing ')' in \"{_text.Trim()}\": {depth} parenthes{(depth == 1 ? "is is" : "es are")} opened and never closed; close {(depth == 1 ? "it" : "them")} before the end of the expression",
                SourceLine, 0, "(");
    }

    /// <summary>
    /// A name declared nowhere (GHDL: «no declaration for "x"»): rule 26 (I5) — the expression
    /// still runs and this name reads 'U' (of the width of the expression's shape when known),
    /// with an error at its line (also for <c>kmila check</c>).
    /// </summary>
    private Variable Undeclared(string name)
    {
        // A reserved word where a name should be is no name at all: the text has no meaning.
        if (ReservedNames.IsReserved(name))
            throw new ParserException($"'{name}' is a reserved word, not a name, in '{_text}'", SourceLine, 0, name);
        _undeclared.Add(name);   // reported once the text is known to be an expression (Compile)
        return UnknownOfShape(name);
    }

    /// <summary>An all-'U' operand named <paramref name="name"/>, of the width of the expression's shape when known.</summary>
    private Variable UnknownOfShape(string name)
    {
        int width = _shape is { Type: Constants.DATATYPES.STD_LOGIC_VECTOR, Size: > 0 } s ? s.Size : 1;
        return width > 1
            ? new Variable(name, new string('U', width), Constants.DATATYPES.STD_LOGIC_VECTOR) { Size = width }
            : new Variable(name, "U", Constants.DATATYPES.STD_LOGIC);
    }

    /// <summary>The static type of a postfix entry as far as <see cref="CheckOperandTypes"/> knows it.</summary>
    private readonly record struct StaticOperand(Constants.DATATYPES? Type, int Size, string Name);

    /// <summary>
    /// Rule 26 (v3.2.5 I4j): operands of declared types that GHDL has no operator for (an analysis
    /// error in GHDL) — a std_logic with a boolean in <c>and</c>/<c>or</c>/…, a std_logic in integer
    /// arithmetic. Kmila runs them with their natural meaning (<see cref="Operator"/>) and says so
    /// here, at the expression's line. (Vectors of different widths in a logical operation are a
    /// simulation error in GHDL, so the run reports them: <see cref="Ir.IrExpr"/>.) Only operands whose type is certain (declared objects, literals,
    /// comparisons) are checked; anything else is not judged.
    /// </summary>
    private void CheckOperandTypes(object[] postfix)
    {
        if (OperandsSideBySide(_data) is { } stray)
            throw new ParserException(
                $"'{_text}' is not an expression: '{stray}' follows an operand with no operator between them", SourceLine, 0, stray);
        var stack = new List<StaticOperand>();
        foreach (var item in postfix)
        {
            if (item is not Operator op)
            {
                stack.Add(item is Variable { IsStub: false } v ? new(v.Type, v.Size, v.Name) : new(null, 0, string.Empty));
                continue;
            }
            if (op.IsUnary) { if (stack.Count == 0) return; continue; }
            if (stack.Count < 2) return;
            var (l, r) = (stack[^2], stack[^1]);
            stack.RemoveRange(stack.Count - 2, 2);
            stack.Add(StaticResult(op, l, r));
        }
    }

    /// <summary>
    /// Text with no meaning as an expression (rule 26, I5): a name right after an operand at the
    /// top level (<c>n + 1 by one</c>) — not a reserved word (<c>when</c>, <c>after</c>, <c>downto</c>…)
    /// nor a time unit (<c>10 ns</c>). Returns that name, or null.
    /// </summary>
    private static string? OperandsSideBySide(string[] tokens)
    {
        int depth = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            string t = tokens[i];
            if (t == "(") depth++;
            else if (t == ")") depth--;
            if (depth != 0 || i == 0 || !IsPlainName(t)) continue;
            string before = tokens[i - 1];
            if (before == ")" || IsPlainName(before) || IsLiteral(before)) return t;
        }
        return null;
    }

    private static bool IsPlainName(string t) =>
        t.Length > 0 && (char.IsLetter(t[0]) || t[0] == '_') && t.All(c => char.IsLetterOrDigit(c) || c == '_')
        && !ReservedNames.IsReserved(t) && !PhysicalTime.IsUnit(t);

    private static bool IsLiteral(string t) =>
        t.Length > 0 && (char.IsDigit(t[0]) || t[0] is '\'' or '"');

    private StaticOperand StaticResult(Operator op, StaticOperand l, StaticOperand r)
    {
        string name = op.OperatorName.ToLowerInvariant();
        if (op.OperatorType == Constants.OperatorType.COMPARATION) return new(Constants.DATATYPES.BOOLEAN, 0, string.Empty);
        var matching = new StaticOperand(Constants.DATATYPES.STD_LOGIC, 1, string.Empty);   // `?=` gives a std_logic
        if (op.OperatorType == Constants.OperatorType.LOGIC_OPERATION && name is "and" or "or" or "xor" or "nand" or "nor" or "xnor" or "?=" or "?/=")
        {
            if (Operator.LogicAsBoolean(name, l.Type, r.Type) || Operator.LogicAsBoolean(name, r.Type, l.Type))
            {
                var logic = Operator.IsLogic(l.Type) ? l : r;
                Conformance(name, $"no function declarations for operator \"{name}\" between a boolean and a {logic.Type!.Value.ToString().ToLowerInvariant()}",
                    $"reads {Shown(logic)} as {Shown(logic)} = '1'");
                return new(Constants.DATATYPES.BOOLEAN, 0, string.Empty);
            }
            if (name is "?=" or "?/=") return matching;
        }
        if (Operator.LogicAsInteger(op.OperatorType, l.Type, r.Type) || Operator.LogicAsInteger(op.OperatorType, r.Type, l.Type))
        {
            var logic = Operator.IsLogic(l.Type) ? l : r;
            Conformance(name, $"no function declarations for operator \"{name}\" between a {logic.Type!.Value.ToString().ToLowerInvariant()} and an integer",
                $"reads {Shown(logic)} as the integer 1 when it is '1' (else 0)");
            return new(Constants.DATATYPES.INTEGER, 0, string.Empty);
        }
        return l.Type == r.Type ? l with { Name = string.Empty } : new(null, 0, string.Empty);
    }

    private static string Shown(StaticOperand o) => o.Name.StartsWith("Literal", StringComparison.Ordinal) || o.Name.Length == 0 ? "the operand" : $"'{o.Name}'";

    private void Conformance(string subject, string ghdl, string executedAs) =>
        Variables.Diagnostics.AddConformance("GHDL-OPERAND-TYPES", subject, ghdl, executedAs, SourceLine);

    private string[] _data;
    private int _currentSyntetizeIndex = 0;

    // v0.13.0 Fix: Use static shared Regex instances to prevent memory bloat
    // Previously each Operation created 4 new Regex objects, causing significant memory allocation
    // when processing many expressions (e.g., large VHDL files with many signals/assignments)
    private static readonly RegexOptions _optionsCompiled = RegexOptions.Compiled;
    private static readonly Regex _variableRegex = new(Constants.IDENTIFIERS, _optionsCompiled);
    private static readonly Regex _operators = new(Constants.OPERATORS, _optionsCompiled);
    private static readonly Regex _logicOperators = new(Constants.LOGIC_OPERATORS, _optionsCompiled);
    private static readonly Regex _arithOperators = new(Constants.ARITH_OPERATORS, _optionsCompiled);
    private static readonly LiteralsFinder _finder = new();

    /// <summary>
    /// VHDL sign operators: a <c>-</c>/<c>+</c> that starts an expression (first item, or right after
    /// <c>(</c>, <c>,</c> or another operator) applies to the whole following term, so it reads
    /// as <c>0 - term</c> / <c>0 + term</c> (<c>a &lt;= -7;</c>, <c>x := -n * 2;</c>). A logical
    /// operator in that position is a VHDL-2008 unary reduction (<c>and v</c>).
    /// </summary>
    internal static List<object> WithUnarySigns(List<object> items, DesignContext design)
    {
        var result = new List<object>(items.Count + 1);
        foreach (var item in items)
        {
            bool prefix = result.Count == 0 || result[^1] is Operator { OperatorName: not ")" };
            if (prefix && item is Operator { OperatorName: "-" or "+" })
                result.Add(new SignZero(design.NextLiteralName()));
            else if (prefix && item is Operator op && StdLogic.Binary(op.OperatorName) is not null && !op.OperatorName.StartsWith('?'))
            {
                result.Add(op.ReductionCopy());
                continue;
            }
            result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// Synthesizes the operation.
    /// </summary>
    /// <returns>The synthesized operation.</returns>
    private object[] Syntetize(){
        List<object> items = new();
        int iterations = 0;
        const int maxIterations = 5000;
        while (_currentSyntetizeIndex < _data.Length && iterations < maxIterations)
        {
            iterations++;
            var currentItem = _data[_currentSyntetizeIndex];
            // `T'(e)`: the mark only types the group after it (QualifiedShape); the group is read as `(e)`.
            if (_qualifiers?.ContainsKey(_currentSyntetizeIndex + 1) == true && Parser.Models.Token.IsQualifierMarkText(currentItem))
            {
                _currentSyntetizeIndex++;
                continue;
            }
            object item = new();
            if (currentItem == ";")
            {
                _currentSyntetizeIndex++;
                continue;
            }

            // Record / array aggregates: `(lo => a, hi => b)`, `(a, b)`,
            // `(0 => a, others => '0')`, at operand position.
            if (currentItem == "(" && (items.Count == 0 || items[^1] is Operator { OperatorName: not ")" })
                && TryParseAggregate(items) is { } aggregate)
            {
                items.Add(aggregate);
                continue;
            }

            // Handle aggregate expressions like (others => '0')
            if (currentItem.ToLowerInvariant() == "others")
            {
                // G144: `others` outside an aggregate choice (`x <= others(9 downto 0);`) is no
                // primary at all (GHDL: «unexpected token 'others' in a primary»). Rule 26 (I5):
                // no meaning to run — the expression reads 'U' and `kmila check` reports GHDL's error.
                bool inAggregate = items.Count > 0 && items[^1] is Operator { OperatorName: "(" };
                bool choice = _currentSyntetizeIndex + 1 < _data.Length && _data[_currentSyntetizeIndex + 1] == "=>";
                if (!inAggregate || !choice)
                {
                    int next = _currentSyntetizeIndex + 1;
                    int after = next < _data.Length && _data[next] == "(" && MatchingClose(next) is var close and >= 0 ? close + 1 : next;
                    string written = string.Join(" ", _data[_currentSyntetizeIndex..after]);
                    _currentSyntetizeIndex = after;
                    Variables.Diagnostics.AddConformance("GHDL-OTHERS-PRIMARY", "others",
                        "unexpected token 'others' in a primary",
                        $"reads 'U' for '{written}' ('others' only names the remaining choices of an aggregate, as in (others => '0'))",
                        SourceLine);
                    items.Add(UnknownOfShape("others"));
                    continue;
                }
                // The leading `(` of the aggregate was already pushed onto
                // `items` by a previous loop iteration that fell through to
                // the generic operator path. ParseOthersAggregate consumes
                // the closing `)` token but not the opening `(` from items —
                // so without this step, the postfix output ends up with an
                // unmatched `(` operator that later tries to pop two
                // operands and stack-empties (cycle 7 of the m3-counter-wrap
                // / clk-divider-toggle exercises was the real-world repro:
                // the aggregate body fired the moment the wrap condition
                // evaluated true). Drop the trailing `(` so the aggregate
                // becomes a single self-contained operand.
                if (items.Count > 0 &&
                    items[^1] is Operator stray &&
                    stray.OperatorName == "(")
                {
                    items.RemoveAt(items.Count - 1);
                }

                // Parse (others => value) and create a variable with the aggregate value
                var aggregateResult = ParseOthersAggregate();
                if (aggregateResult.success)
                {
                    items.Add(aggregateResult.variable);
                    continue;
                }
                // v0.13.0: If parsing failed, skip this token to avoid infinite loop
                _currentSyntetizeIndex++;
                continue;
            }

            // v0.13.0 Fix: Skip 'downto' and 'to' keywords - they're handled within ParseIndexedAccess
            // but if we encounter them at the top level during expression synthesis, skip them
            // Example: signal(7 downto 0) - the 'downto' is not part of the arithmetic expression
            if (currentItem.ToLowerInvariant() == "downto" || currentItem.ToLowerInvariant() == "to")
            {
                _currentSyntetizeIndex++;
                continue;
            }

            // v0.13.0 Fix: Skip 'when' and 'else' keywords for conditional signal assignments
            // These are used in concurrent conditional assignments like:
            // signal <= value1 when condition1 else value2 when condition2 else default;
            // For simulation purposes, we use the first value and skip the conditional part
            // (Full conditional assignment support would require additional infrastructure)
            if (currentItem.ToLowerInvariant() == "when")
            {
                // Skip everything until we find 'else' or end of expression
                while (_currentSyntetizeIndex < _data.Length)
                {
                    if (_data[_currentSyntetizeIndex].ToLowerInvariant() == "else")
                    {
                        _currentSyntetizeIndex++; // skip 'else'
                        break;
                    }
                    _currentSyntetizeIndex++;
                }
                continue;
            }

            // Check for signal attributes (e.g., clk'event). Tier 4.1: dynamic
            // attributes now come back as DeferredAttribute so Execute() re-
            // evaluates against live handler state; static ones stay Variable.
            if (TryParsePartAttribute(currentItem) is { } partAttribute)
            {
                items.Add(partAttribute);
                continue;
            }
            var attributeResult = TryParseSignalAttribute(currentItem);
            if (attributeResult.isAttribute)
            {
                items.Add(attributeResult.result);
                _currentSyntetizeIndex++;
                continue;
            }

            // Check for standard function calls (e.g., rising_edge(clk))
            var functionResult = TryParseStandardFunction(currentItem);
            if (functionResult.isFunction)
            {
                item = functionResult.result;  // Can be Variable or DeferredFunction
                items.Add(item);
                _currentSyntetizeIndex++;
                continue;
            }

            // A physical literal (`10 ns`, `2.5 us`) is one time value, in femtoseconds.
            if (_currentSyntetizeIndex + 1 < _data.Length && PhysicalTime.IsUnit(_data[_currentSyntetizeIndex + 1])
                && PhysicalTime.TryLiteral(currentItem, _data[_currentSyntetizeIndex + 1], out long timeFs))
            {
                items.Add(PhysicalTime.Value(timeFs, Variables.Design.NextLiteralName()));
                _currentSyntetizeIndex += 2;
                continue;
            }

            // `now`: the simulation time, read when the expression is evaluated.
            if (currentItem.Equals("now", StringComparison.OrdinalIgnoreCase) && !Variables.Contains(currentItem))
            {
                items.Add(new NowOperand());
                _currentSyntetizeIndex++;
                continue;
            }

            if (_operators.IsMatch(currentItem.ToLowerInvariant()))
            {
                item = NewOperator(currentItem);
            }
            else if (_arithOperators.IsMatch(currentItem) || _logicOperators.IsMatch(currentItem.ToLowerInvariant()))
            {
                item = NewOperator(currentItem);
            }
            else if (_finder.IsLiteral(currentItem))
            {
                Constants.DATATYPES type = _finder.GetDataType(currentItem);
                // A based bit-string literal (x"0F", o"7", b"01") stands for its bits.
                object literal = currentItem.Length > 2 && currentItem[1] == '"' && HdlLiteral.TryBits(currentItem, out string based)
                    ? based : currentItem;
                item = new Variable(Variables.Design.NextLiteralName(), literal, type) { IsConstant = true };
            }
            else if (_variableRegex.IsMatch(currentItem))
            {
                // Check if this is a function call (next token will be parenthesis)
                if (_currentSyntetizeIndex + 1 < _data.Length &&
                    _data[_currentSyntetizeIndex + 1] == "(")
                {
                    // Could be standard function, user-defined function, or array access
                    // An object in scope hides a function of the same name (LRM 12.3: float_pkg's formal `arg`
                    // against math_complex's ARG, C24b): `arg(2 downto 0)` is a slice of it, not a call.
                    if (!Variables.Contains(currentItem) && StandardFunctions.IsStandardFunction(Variables.Design.Packages, currentItem)
                        && !StandardFunctions.IsDeclaredByDesign(Variables.Design.Packages, currentItem, Variables.Visibility))
                    {
                        var funcResult = ParseFunctionCall(currentItem);
                        if (funcResult.success)
                        {
                            // Variable or DeferredFunction; an element or slice of it follows (C12).
                            items.Add(IndexedResult(funcResult.result));
                            continue;
                        }
                    }
                    // A conversion to an array type of the design (`UNRESOLVED_ufixed(arg)`, `uf(x)`; C24b): the operand's
                    // elements, in the type's shape; before, it was taken for an unknown function and read "0".
                    else if (!Variables.Contains(currentItem) && Variables.Design.Packages.GetFunction(currentItem) is null
                             && (Variables.Design.Packages.LookupType(currentItem) is { Kind: TypeKind.Array } || Variables.LocalTypes?.Get(currentItem) is { CallRange: not null })
                             && MatchingClose(_currentSyntetizeIndex + 1) is var convertedClose and > 0)
                    {
                        string operand = string.Join(" ", _data[(_currentSyntetizeIndex + 2)..convertedClose]);
                        _currentSyntetizeIndex = convertedClose + 1;
                        items.Add(Compile(operand, Variables, SourceLine));
                        continue;
                    }
                    // A package constant followed by `(` is an element of it (`eps(k)`, a ROM table: C24b), not a call.
                    else if (!Variables.Contains(currentItem) && Variables.Design.Packages.GetConstant(currentItem) is null
                             && StandardFunctions.CouldBeFunction(currentItem))
                    {
                        // User-defined function. 2026-07-20 — wrapper (DeferredUserFunction
                        // when body is registered, or legacy stub Variable otherwise) is
                        // returned as `object`; Execute() branches on the type at fire time.
                        var funcResult = ParseUserDefinedFunctionCall(currentItem);
                        if (funcResult.success)
                        {
                            items.Add(IndexedResult(funcResult.item));
                            continue;
                        }
                    }
                }

                // v1.17.0 (P3): resolve an undeclared identifier against the
                // package-constant registry before giving up. A name that is a
                // real constant materialises as a typed Variable (this also fixes
                // the latent "package constant evaluates to 0" bug, where such a
                // name used to fall through to the 8-bit stub). A name that is
                // neither a signal/port/generic/alias nor a package constant is a
                // genuine undeclared-identifier error — GHDL: `no declaration for
                // "X"`. A token still followed by `(` is a function/array edge
                // that slipped past the branches above (e.g. a standard-function
                // parse that failed); keep the historical stub there rather than
                // mis-reporting it as undeclared.
                Variable variable;
                if (!Variables.Contains(currentItem))
                {
                    // NB: `GetConstant(...) is { }` — a true null test. Variable
                    // overloads `operator !=`/`==`, so a plain `!= null` would
                    // bind to those overloads and report a null reference as
                    // non-null; the pattern bypasses them.
                    if (VisibleConstant(currentItem) is { } pkgConst)
                    {
                        variable = MaterializeConstant(pkgConst);
                    }
                    else if (Variables.Design.Packages.GetFunction(currentItem, Variables.Visibility) is { HasBody: true } call
                             && call.Parameters.All(p => p.DefaultValue is not null))
                    {
                        // G132: a function called without parentheses (no parameters, or every
                        // parameter with a default: LRM 4.2.2.1): its value, not a stub of 0.
                        items.Add(new Interpreter.Vhdl.Models.DeferredUserFunction(currentItem, [], call.ReturnType, call.ReturnTypeSize, Variables, SourceLine));
                        _currentSyntetizeIndex++;
                        continue;
                    }
                    else if (_currentSyntetizeIndex + 1 < _data.Length &&
                             _data[_currentSyntetizeIndex + 1] == "(")
                    {
                        variable = new Variable(currentItem, "00000000", Constants.DATATYPES.STD_LOGIC_VECTOR)
                        {
                            Size = 8,
                            IsStub = true
                        };
                    }
                    else if (IsPredefinedName(currentItem) ||
                             Variables.Design.Packages.IsDeclaredName(currentItem))
                    {
                        // Either a VHDL predefined name always in scope (e.g. `now`)
                        // or a name that IS declared somewhere in the source but that
                        // Kmila's scope-builder did not evaluate into the live Variable
                        // set (e.g. a local constant whose initializer references a
                        // generic). Not an undeclared-identifier error — keep the
                        // historical stub so synthesis proceeds as before.
                        variable = new Variable(currentItem, "00000000", Constants.DATATYPES.STD_LOGIC_VECTOR)
                        {
                            Size = 8,
                            IsStub = true
                        };
                    }
                    else
                    {
                        variable = Undeclared(currentItem);
                    }
                }
                else
                {
                    variable = Variables.First(p => p.Name.ToLowerInvariant().Equals(currentItem.ToLowerInvariant(), StringComparison.Ordinal));
                }

                // Record field paths through this object (`m(i).lo`, `p.a.b`).
                if ((variable.Layout != null || variable.ElementShape?.Layout != null)
                    && TryParseFieldPath() is { } fieldRead)
                {
                    items.Add(fieldRead);
                    continue;
                }

                // G125 (v3.2.4): an element of an element (`t(i)(j)`), or a slice whose right bound is
                // computed (`a(N-1 downto N-W)`, `x(4*i+1 downto 4*i)`): read through the object's
                // path, its indices evaluated each time (the index-by-index forms below took only a
                // literal right bound and one selector, leaving the rest unreduced).
                if (TryParseGeneralSelectors() is { } selected)
                {
                    items.Add(selected);
                    continue;
                }

                // Check for array/vector element access: var(index). Use
                // the deferred form so the bit is re-read at expression
                // evaluation time rather than frozen at parse time.
                // Bench Phase F bug #5 sub-cause D fix.
                if (_currentSyntetizeIndex + 1 < _data.Length && _data[_currentSyntetizeIndex + 1] == "(")
                {
                    _pendingDynamicIndexSource = null;
                    _pendingDynamicIndexVar = null;
                    _pendingDynamicIndexExpression = null;
                    var idx = ParseIndexedAccessDeferred(variable);
                    if (idx.success)
                    {
                        items.Add(idx.deferred!);
                        continue;
                    }
                    if (_pendingDynamicIndexSource is not null && _pendingDynamicIndexVar is not null)
                    {
                        items.Add(new Interpreter.Vhdl.Models.DynamicIndex(_pendingDynamicIndexSource, _pendingDynamicIndexVar, Interpreter.Vhdl.Models.DeferredIndex.ArithmeticOf(Variables.Design.Packages, _pendingDynamicIndexSource)));
                        _pendingDynamicIndexSource = null;
                        _pendingDynamicIndexVar = null;
                        continue;
                    }
                    if (_pendingDynamicIndexSource is not null && _pendingDynamicIndexExpression is not null)
                    {
                        items.Add(new Interpreter.Vhdl.Models.DynamicIndex(_pendingDynamicIndexSource,
                                                          _pendingDynamicIndexExpression,
                                                          Variables));
                        _pendingDynamicIndexSource = null;
                        _pendingDynamicIndexExpression = null;
                        continue;
                    }
                }

                item = variable;
            }
            else if (currentItem.Contains('.') && TryParseFieldPath() is { } fieldRead)
            {
                // `p.lo`, `q.a.hi`, `r.d(2)` — one selected-name token.
                items.Add(fieldRead);
                continue;
            }
            else if (currentItem.Split('.') is [.., var package, var name]
                     && Variables.Design.Packages.GetConstant(package, name) is { } selected)
            {
                // `work.pkg.c` / `pkg.c` — a package constant by selected name.
                item = MaterializeConstant(selected);
            }
            else if (currentItem.Split('.') is [.., var calledIn, var called]
                     && _currentSyntetizeIndex + 1 < _data.Length && _data[_currentSyntetizeIndex + 1] == "("
                     && Variables.Design.Packages.OverloadsIn(calledIn, called) is { Count: > 0 }
                     && ParseUserDefinedFunctionCall(called, calledIn) is { success: true } selectedCall)
            {
                // `work.pkg.f(x)` / `pkg.f(x)` — a function of that package, whatever the use clauses make visible
                // (v3.2.7 C8, G139: before, the call read as an operator and failed with «Stack empty»).
                items.Add(IndexedResult(selectedCall.item));
                continue;
            }
            else
                item = NewOperator(currentItem);

            items.Add(item);
            _currentSyntetizeIndex++;
        }
        return items.ToArray();
    }

    /// <summary>
    /// The tokens inside the parentheses that open at the cursor (on its <c>(</c>), leaving the
    /// cursor on the matching <c>)</c>.
    /// </summary>
    private List<string> ReadBalancedArgument()
    {
        var inside = new List<string>();
        int depth = 0;
        for (; _currentSyntetizeIndex < _data.Length; _currentSyntetizeIndex++)
        {
            string t = _data[_currentSyntetizeIndex];
            if (t == "(" && depth++ == 0) continue;
            if (t == ")" && --depth == 0) return inside;
            inside.Add(t);
        }
        throw new ParserException($"')' expected to close the argument in '{_text}'", SourceLine, 0, _text);
    }

    /// <summary>
    /// Attempts to parse a signal attribute expression like "clk'event".
    /// Tier 4.1 (2026-07-28): dynamic attributes (`event`, `last_value`,
    /// `stable`, `active`) return a <see cref="Interpreter.Vhdl.Models.DeferredAttribute"/>
    /// so Execute() re-evaluates against live SignalAttributeHandler state;
    /// static integer-class attributes (`length`/`high`/`low`/`left`/`right`)
    /// still inline-evaluate to a plain Variable since their value is fixed
    /// at declaration time.
    /// </summary>
    /// <param name="token">The token to parse.</param>
    /// <returns>Tuple of (isAttribute, result) where result is either a Variable (static attrs) or DeferredAttribute (dynamic).</returns>
    private (bool isAttribute, object result) TryParseSignalAttribute(string token)
    {
        if (!token.Contains("'")) return (false, null!);
        int apostropheIndex = token.IndexOf("'", StringComparison.Ordinal);
        if (apostropheIndex == 0) return (false, null!);

        string signalName = token[..apostropheIndex].Trim();
        string attributeName = token[(apostropheIndex + 1)..].Trim().ToLowerInvariant();

        // An attribute of a type, not of an object (C18): `st'pos(s)`, `bit'pos(b)`, `integer'high`.
        if (!Variables.Contains(signalName) && Interpreter.Vhdl.Models.TypeAttribute.IsTypeAttribute(attributeName))
        {
            Ir.IrExpr? argument = null;
            if (Interpreter.Vhdl.Models.TypeAttribute.TakesArgument(attributeName) && _currentSyntetizeIndex + 1 < _data.Length && _data[_currentSyntetizeIndex + 1] == "(")
            {
                _currentSyntetizeIndex++;   // on '('; left on its ')', which the caller steps past
                argument = Compile(string.Join(' ', ReadBalancedArgument()), Variables, SourceLine);
            }
            if (Interpreter.Vhdl.Models.TypeAttribute.Of(signalName, attributeName, argument, SourceLine, Variables.Design.Packages) is { } typeAttribute)
                return (true, typeAttribute);
        }

        // Known signal attributes. Bench bug #23 (P4): 'length is a
        // value-class array attribute (returns the vector / array length
        // as an integer). Without it, `to_unsigned(N, slot_cnt'length)`
        // tokens corrupted the surrounding function-call arg list and the
        // parser ran past `end architecture;` consuming tokens until EOF.
        string[] validAttributes = ["event", "last_value", "stable", "quiet", "delayed", "active", "length", "high", "low", "left", "right", "ascending"];
        if (!validAttributes.Contains(attributeName)) return (false, null!);

        // An object in scope, or a package constant (`TWO'length` in a package body, C24b).
        var signal = Variables.FirstOrDefault(v => v.Name.Equals(signalName, StringComparison.OrdinalIgnoreCase))
            ?? (VisibleConstant(signalName) is { } constant ? MaterializeConstant(constant) : null);
        if (signal is null) return (false, null!);

        // Dynamic attributes: wrap in DeferredAttribute so Execute() re-evaluates.
        if (attributeName is "event" or "last_value" or "stable" or "quiet" or "delayed" or "active")
        {
            Constants.DATATYPES resultType = attributeName is "last_value" or "delayed"
                ? signal.Type
                : Constants.DATATYPES.BOOLEAN;

            // Peek ahead for the `(T)` of `'stable(T)`, `'quiet(T)`, `'delayed(T)`. VECTORS_ATTRIBUTES
            // tokens glue as `sig'stable`; the (T) part arrives as separate tokens.
            long? timeArg = attributeName is "stable" or "quiet" or "delayed" ? TryConsumeTimeArg(signalName, attributeName) : null;

            return (true, new Interpreter.Vhdl.Models.DeferredAttribute(signal, attributeName, resultType, timeArg)
            {
                // `S'delayed(T)` reads its implicit signal (LRM 16.2.3, G145), declared in this load at this line.
                Implicit = attributeName == "delayed" ? new Interpreter.Vhdl.Models.ImplicitSignal(Variables.Design, signal, timeArg ?? 0, SourceLine) : null,
            });
        }

        // The range of a local elaborated at each call (`variable t : tbl_t(0 to n - 1)`) or of an unconstrained
        // formal (its actual's, v3.2.5 D7): read when evaluated.
        if (signal.RangePerCall && attributeName is "length" or "high" or "low" or "left" or "right" or "ascending")
            return (true, new Interpreter.Vhdl.Models.DeferredAttribute(signal, attributeName,
                attributeName == "ascending" ? Constants.DATATYPES.BOOLEAN : Constants.DATATYPES.INTEGER));

        // Range-aware static attributes. Derive 'left/'right/'high/'low/'ascending
        // from the declared range when present; otherwise fall back to the
        // conventional (Size-1 downto 0) form (identical to the legacy values).
        int effLeft  = signal.HasDeclaredRange ? signal.LeftBound!.Value  : Math.Max(0, signal.Size - 1);
        int effRight = signal.HasDeclaredRange ? signal.RightBound!.Value : 0;
        bool effDownto = !signal.HasDeclaredRange || signal.IsDownto;

        // 'ascending is a BOOLEAN attribute — type the result accordingly.
        if (attributeName == "ascending")
        {
            var ascVar = new StaticAttributeValue(signalName, "ascending",
                effDownto ? "false" : "true",
                Constants.DATATYPES.BOOLEAN);
            ascVar.PortType = Constants.PortType.OUT;
            return (true, ascVar);
        }

        object attributeValue = attributeName switch
        {
            // Elements, not characters: an array of reals or integers stores several per element.
            "length" => signal.HasDeclaredRange ? Math.Abs(effLeft - effRight) + 1 : signal.ElementSize > 1 ? signal.ArrayLength : signal.Size,
            "high"   => Math.Max(effLeft, effRight),
            "low"    => Math.Min(effLeft, effRight),
            "left"   => effLeft,
            "right"  => effRight,
            _        => 0
        };
        var resultVar = new StaticAttributeValue(signalName, attributeName,
            attributeValue.ToString() ?? "0",
            Constants.DATATYPES.INTEGER);
        resultVar.PortType = Constants.PortType.OUT;
        return (true, resultVar);
    }

    /// <summary>
    /// <c>clk_in(i)'event</c>, <c>v(3 downto 2)'last_value</c>: a signal attribute of a static element or
    /// slice (LRM 16.2), with the stream left past the attribute; null (nothing consumed) for anything else.
    /// </summary>
    private Interpreter.Vhdl.Models.DeferredAttribute? TryParsePartAttribute(string token)
    {
        int open = _currentSyntetizeIndex + 1;
        if (open >= _data.Length || _data[open] != "(") return null;
        int close = MatchingClose(open);
        if (close < 0 || close + 1 >= _data.Length || _data[close + 1] is not { Length: > 1 } attribute || attribute[0] != '\'') return null;
        string name = attribute[1..].ToLowerInvariant();
        if (name is not ("event" or "last_value" or "stable" or "active")) return null;
        var signal = Variables.FirstOrDefault(v => v.Name.Equals(token, StringComparison.OrdinalIgnoreCase));
        if (signal is null) return null;
        int start = _currentSyntetizeIndex;
        if (TryConsumeSliceArg(signal) is not { } part) { _currentSyntetizeIndex = start; return null; }
        // On the attribute token: `'stable(T)` reads its argument from here.
        long? timeArg = name == "stable" ? TryConsumeTimeArg(token, name) : null;
        _currentSyntetizeIndex++;
        return new Interpreter.Vhdl.Models.DeferredAttribute(signal, name, name == "last_value" ? part.DeclaredType : Constants.DATATYPES.BOOLEAN, timeArg, part);
    }

    /// <summary>
    /// Consumes the <c>(T)</c> after <c>sig'stable</c>, <c>sig'quiet</c> or <c>sig'delayed</c> when present and
    /// returns T in femtoseconds (what <c>SignalAttributeHandler.GetStable(sig, fs)</c> compares with, or the
    /// delay of the implicit signal); null when no parenthesis follows. T is a static expression of type
    /// <c>time</c> (LRM 16.2.3): a literal, a constant or generic, arithmetic over them (G149: only a literal
    /// was read before); a bare integer is read as nanoseconds, as Kmila always did.
    /// </summary>
    private long? TryConsumeTimeArg(string signalName, string attributeName)
    {
        int open = _currentSyntetizeIndex + 1;
        if (open >= _data.Length || _data[open] != "(") return null;
        int close = MatchingClose(open);
        if (close < 0) return null;
        string text = string.Join(' ', _data[(open + 1)..close]);
        long fs;
        if (close - open == 2 && long.TryParse(_data[open + 1], out long ns))
            fs = ns * PhysicalTime.FsPerNs;  // bare integer — treated as ns
        else if (TimeExpr.Compile(text, Variables, SourceLine) is not { IsStatic: true } time || !time.TryEvaluateFs(Ir.Values.EvalContext.Elaboration(Variables.Design), out fs))
            throw new ParserException(
                $"the time of {signalName}'{attributeName}({text}) is not a static expression of type time (LRM 16.2.3): " +
                "write a time literal, a constant or a generic (for example 2 ns or SETUP_TIME)", SourceLine, 0);
        if (fs < 0)
            throw new ParserException($"the time of {signalName}'{attributeName}({text}) is {PhysicalTime.Ghdl((ulong)(-fs))} below zero: it must not be negative (LRM 16.2.3)", SourceLine, 0);
        // Past the `)`; the outer loop steps past it.
        _currentSyntetizeIndex = close;
        return fs;
    }

    /// <summary>
    /// Attempts to parse a standard function call like "rising_edge(clk)".
    /// This handles the case where the function call is a single token.
    /// </summary>
    /// <returns>
    /// A tuple where the result can be either a Variable (for functions evaluated at parse time)
    /// or a DeferredFunction (for functions that must be evaluated at execution time).
    /// </returns>
    private (bool isFunction, object result) TryParseStandardFunction(string token)
    {
        // Check if token contains parentheses (function call pattern: funcname(arg))
        int openParen = token.IndexOf('(');
        int closeParen = token.LastIndexOf(')');

        if (openParen <= 0 || closeParen < openParen)
        {
            return (false, null!);
        }

        string functionName = token[..openParen].Trim().ToLowerInvariant();
        string argsString = token[(openParen + 1)..closeParen].Trim();

        // Check if it's a standard function
        if (!StandardFunctions.IsStandardFunction(Variables.Design.Packages, functionName) || StandardFunctions.IsDeclaredByDesign(Variables.Design.Packages, functionName, Variables.Visibility))
        {
            return (false, null!);
        }

        // Parse arguments
        List<object> args = new();
        if (!string.IsNullOrEmpty(argsString))
        {
            var argParts = argsString.Split(',');
            foreach (var arg in argParts)
            {
                string trimmedArg = arg.Trim();
                var variable = Variables.FirstOrDefault(v => v.Name.Equals(trimmedArg, StringComparison.OrdinalIgnoreCase));
                args.Add(ArgOperand(trimmedArg, variable) ?? trimmedArg);
            }
        }

        return (true, StandardCall(functionName, args));
    }

    /// <summary>
    /// Parses a function call where the function name and parentheses are separate tokens.
    /// </summary>
    /// <returns>
    /// A tuple where the result can be either a Variable (for functions evaluated at parse time)
    /// or a DeferredFunction (for functions that must be evaluated at execution time).
    /// </returns>
    private (bool success, object result) ParseFunctionCall(string functionName)
    {
        // Skip the function name
        _currentSyntetizeIndex++;

        // Expect opening parenthesis
        if (_currentSyntetizeIndex >= _data.Length || _data[_currentSyntetizeIndex] != "(")
        {
            return (false, null!);
        }
        _currentSyntetizeIndex++; // Skip (

        // Collect arguments until closing parenthesis.
        //
        // Historical shape: each token at depth 1 was pushed to `args`
        // individually; commas were the ONLY arg separator (and were
        // no-op'd rather than triggering a flush). That collapsed a
        // sub-expression like `unsigned(a) + unsigned(b)` into three
        // args `[a-val, "+", b-val]` — the outer cast primitive then
        // saw a malformed arg count and returned empty. `argBuffer`
        // buffers tokens *within one comma-separated arg*, and
        // `FoldArgExpression` reduces the buffered items (which may
        // contain Operators) to a single Variable before pushing to
        // `args`. Single-token args behave identically to the legacy
        // path — the fix is invisible unless the arg is a sub-expr.
        List<object> args = new();
        List<object> argBuffer = new();
        int parenDepth = 1;

        void FlushArg()
        {
            if (argBuffer.Count == 0) return;
            args.Add(FoldArgExpression(argBuffer));
            argBuffer.Clear();
        }

        while (_currentSyntetizeIndex < _data.Length && parenDepth > 0)
        {
            string token = _data[_currentSyntetizeIndex];

            // A qualified expression in an argument (`resize(unsigned'(3 downto 0 => '1'), 8)`, G151): an operand of
            // its own, compiled with its mark so an aggregate takes the type's shape (QualifiedShape). Before, the
            // mark was a bare token and the group's tokens were skipped: the argument lost its value.
            if (parenDepth == 1 && Parser.Models.Token.IsQualifierMarkText(token)
                && _currentSyntetizeIndex + 1 < _data.Length && _data[_currentSyntetizeIndex + 1] == "("
                && MatchingClose(_currentSyntetizeIndex + 1) is var qualifiedClose and > 0)
            {
                argBuffer.Add(Compile(string.Join(" ", _data[_currentSyntetizeIndex..(qualifiedClose + 1)]), Variables, SourceLine));
                _currentSyntetizeIndex = qualifiedClose + 1;
                continue;
            }
            // A parenthesised group in an argument (`integer(real(n) * (g - 1.0))`, C24b): a sub-expression, and an
            // aggregate (`resize((others => '0'), 8)`, G151) an operand compiled on its own — it has no shape there, which
            // GHDL rejects (the compiler gives the notice); before, its tokens were skipped and the argument was lost.
            if (token == "(" && parenDepth == 1 && MatchingClose(_currentSyntetizeIndex) is var group and > 0
                && string.Join(" ", _data[(_currentSyntetizeIndex + 1)..group]) is var inner && inner.Length > 0)
            {
                argBuffer.Add(Compile(Interpreter.Vhdl.Models.Aggregate.IsAggregate(inner) || inner.TrimStart().StartsWith("others", StringComparison.OrdinalIgnoreCase)
                    ? $"( {inner} )" : inner, Variables, SourceLine));
                _currentSyntetizeIndex = group + 1;
                continue;
            }
            if (token == "(")
            {
                parenDepth++;
            }
            else if (token == ")")
            {
                parenDepth--;
                if (parenDepth == 0)
                {
                    FlushArg();
                    _currentSyntetizeIndex++;
                    break;
                }
            }
            else if (token == "," && parenDepth == 1)
            {
                FlushArg();
            }
            else if (token != ";" && parenDepth == 1)
            {
                // Detect a nested function call:
                //   <fn_name> (              ← we want to recurse so the
                //                              inner call's args don't get
                //                              swallowed by the outer loop's
                //                              depth tracking.
                // The `_currentSyntetizeIndex+1 < _data.Length` guard avoids
                // walking off the end on a malformed expression. Function
                // identity is established via:
                //   • StandardFunctions.IsStandardFunction — covers IEEE
                //     names + clog2 + the legacy aliases (to_integer,
                //     unsigned, signed, conv_*, …);
                //   • Models.FunctionRegistry.IsKnown — covers user-defined
                //     functions registered by the IEEE library compiler or
                //     by the user's own package source.
                // When the recursive call succeeds, _currentSyntetizeIndex
                // already advanced past the inner `)`, so we `continue` to
                // skip the trailing index increment and let the outer loop
                // re-check `parenDepth > 0` against the next token.
                bool nextIsParen = _currentSyntetizeIndex + 1 < _data.Length
                                && _data[_currentSyntetizeIndex + 1] == "(";
                // An object in scope hides a function of its name (`arg(2 downto 0)` vs math_complex's ARG, C24b).
                bool isKnownFn = nextIsParen && _variableRegex.IsMatch(token) && !Variables.Contains(token)
                              && (StandardFunctions.IsStandardFunction(Variables.Design.Packages, token)
                               || Variables.Design.Functions.IsKnown(token));
                if (isKnownFn)
                {
                    // A user function inside a standard call (`to_unsigned(f(x), 8)`) is a
                    // user call, evaluated with its body (G101: it was taken as a builtin → 0).
                    (bool success, object result) nested = StandardFunctions.IsStandardFunction(Variables.Design.Packages, token)
                        ? ParseFunctionCall(token)
                        : ParseUserDefinedFunctionCall(token);
                    if (nested.success)
                    {
                        // An element or slice of the nested result (`to_unsigned(13, 8)(3 downto 0)`, C12).
                        argBuffer.Add(IndexedResult(nested.result));
                        continue;
                    }
                    // Recursive parse failed — fall through to the legacy
                    // bare-string path so the original behaviour (silent
                    // arg drop) is preserved on error paths.
                }

                // This is an argument (legacy path: identifier resolves to
                // a Variable, integer literal, or bare token).
                var variable = Variables.Where(v => !ReferenceEquals(v, null))
                    .FirstOrDefault(v => !string.IsNullOrEmpty(v.Name) &&
                        v.Name.Equals(token, StringComparison.OrdinalIgnoreCase));

                // Record field argument: `to_unsigned(c.lim, 4)`, `f(m(i).lo)`.
                if ((token.Contains('.') || variable?.Layout != null || variable?.ElementShape?.Layout != null)
                    && TryParseFieldPath() is { } fieldArg)
                {
                    argBuffer.Add(VhdlExpr.FromInfix([fieldArg], Variables.Design));
                    continue;
                }

                // Bench bug #20 (P2A LOAD pipeline): a slice / index access
                // on a Variable arg — `mbr_reg(7 downto 0)`, `mem(idx)` —
                // would otherwise lose the slice info and the called
                // function would see the whole vector. When the arg looks
                // like `<var> ( <int> [downto|to <int>] )`, build a
                // DeferredIndex so the slice is re-evaluated at call time.
                if (!ReferenceEquals(variable, null) && nextIsParen)
                {
                    var idxArg = TryConsumeSliceArg(variable);
                    if (idxArg != null)
                    {
                        argBuffer.Add(idxArg);
                        continue; // index already past the inner ')'
                    }
                    // An element or slice with an index computed while running (`arg(-1 - i)`,
                    // `arg(w-1 downto 0)`, `w` a constant of each call: float_pkg, C24b): compiled like an
                    // operand outside a call; before, the object went whole and its `( … )` was left over.
                    int open = _currentSyntetizeIndex + 1, close = MatchingClose(open);
                    if (close > open)
                    {
                        argBuffer.Add(Compile(string.Join(" ", _data[_currentSyntetizeIndex..(close + 1)]), Variables, SourceLine));
                        _currentSyntetizeIndex = close + 1;
                        continue;
                    }
                }

                if (ArgOperand(token, variable) is { } operand)
                {
                    argBuffer.Add(operand);
                }
                else if (token == "&" || _arithOperators.IsMatch(token) || _logicOperators.IsMatch(token.ToLowerInvariant()))
                {
                    // Binary / unary operator inside a function-call argument.
                    // Recording it as an Operator (not a bare string) lets
                    // FoldArgExpression collapse the sub-expression into a
                    // single Variable when the arg is flushed. Was the
                    // silent-empty-arg trap that broke `std_logic_vector(
                    // unsigned(a) + unsigned(b))`-style one-liners.
                    argBuffer.Add(NewOperator(token));
                }
                else
                {
                    argBuffer.Add(token);
                }
            }

            _currentSyntetizeIndex++;
        }
        FlushArg();

        // v0.17.0: functions read while simulating (edges, conversions of live values) are deferred.
        return (true, StandardCall(functionName, args));
    }

    /// <summary>
    /// One function-call argument token as an operand: the declared object
    /// <paramref name="variable"/> it names, an attribute (<c>s'length</c>, G84),
    /// or an integer literal; null otherwise. Shared by both call parse paths.
    /// </summary>
    private object? ArgOperand(string token, Variable? variable) =>
        variable is not null ? variable
        : TryParseSignalAttribute(token) is (true, var attribute) ? attribute
        : int.TryParse(token, out int n) ? n
        : null;

    /// <summary>
    /// A standard-function call: deferred (evaluated while simulating) when its value
    /// depends on live state, else its value now — the single place both parse paths build one.
    /// </summary>
    private object StandardCall(string functionName, List<object> args) =>
        Interpreter.Vhdl.Models.DeferredFunction.ShouldDefer(functionName)
            ? new Interpreter.Vhdl.Models.DeferredFunction(functionName, args.ToArray(), StandardFunctions.ResultType(functionName, args), Variables)
            : StandardFunctions.Result(functionName, StandardFunctions.EvaluateFunction(Ir.Values.EvalContext.Elaboration(Variables.Design), functionName, args.ToArray(), Variables), args);

    /// <summary>The operator <paramref name="name"/>, its result in this load's arithmetic.</summary>
    private Operator NewOperator(string name) => new(name, Variables.Design.Packages.ArithmeticFor("Temp"));

    // Reduce a buffered function-call argument (mix of Variables,
    // DeferredFunctions, DeferredIndex, ints, and Operators) into a single
    // value suitable for passing to a StandardFunctions primitive.
    //
    // Called by ParseFunctionCall on every comma / closing paren so a
    // sub-expression like `unsigned(a) + unsigned(b)` inside
    // `std_logic_vector(...)` reduces to one arg rather than three
    // pseudo-args.
    //
    // When the buffer holds a real expression (>1 item), we wrap the item
    // list in an IrExpr instead of evaluating at parse time.
    // This is essential: IEEE cast/arith primitives run through
    // DeferredFunction — evaluating the sub-expression at parse time
    // would capture the pre-elaboration values of any Variables it
    // reads (typically all 0s), and the outer DeferredFunction would
    // keep evaluating that frozen constant on every tick regardless of
    // how the source ports change. The IrExpr re-evaluates on
    // each Evaluate call so live values flow through.
    private object FoldArgExpression(List<object> items)
    {
        if (items.Count == 0) return "";
        if (items.Count == 1) return items[0];
        // Preserve the buffered list under a defensive copy so subsequent
        // ParseFunctionCall reuse of the shared buffer doesn't mutate us.
        return VhdlExpr.FromInfix(new List<object>(items), Variables.Design);
    }

    /// <summary>
    /// Resolves a buffered expression item to a <see cref="Variable"/> using the same rules as the parse-time
    /// fold, in the run of <paramref name="ctx"/>: an object stays itself, a deferred read or call is evaluated
    /// now, anything else is a literal (<see cref="LiteralOperand"/>). For <see cref="IrExpr"/> and the standard
    /// functions.
    /// </summary>
    internal static Variable ToArgVariable(Ir.Values.EvalContext ctx, object item) => item switch
    {
        Variable v => Sized(v, ctx.Read(v)),
        // A lone user-function item keeps the literal reading it always had here (its text as a vector constant).
        Interpreter.Vhdl.Models.DeferredUserFunction => LiteralOperand(item),
        // Run-time reads and calls (a lone attribute argument such as `resize(expon, exp'length)`, float_pkg's
        // normalize, C24b, included) are read now, as inside an expression.
        Interpreter.Vhdl.Models.IDeferredOperand deferred => Sized(deferred.Evaluate(ctx)),
        IrExpr de => Sized(de.EvaluateResult(ctx)),
        _ => LiteralOperand(item),
    };

    /// <summary>A literal operand: an integer constant, or any other item's text as a vector constant.</summary>
    internal static Variable LiteralOperand(object? item) => Sized(item is int i
        ? new Variable("__ArgInt", i, Constants.DATATYPES.INTEGER)
        : new Variable("__ArgRaw", item?.ToString() ?? "", Constants.DATATYPES.STD_LOGIC_VECTOR));

    private static Variable Sized(Variable v) => Sized(v, v.Value);

    // Function-call return Variables (Name="Function-<fn>") come out of
    // ParseFunctionCall / StandardFunctions without a Size set. When
    // they're then used as an arith operand inside a folded expression,
    // the arithmetic operators read Size to pick the modular width —
    // a missing Size collapses width to 1 and turns 3+5 into 0. Infer
    // Size from the string length of the current value so downstream
    // arith uses the right width. Only touches vector-typed values so
    // we don't clobber INTEGER / BOOLEAN sizes elsewhere.
    private static Variable Sized(Variable v, object? value)
    {
        if (v.Type == Constants.DATATYPES.STD_LOGIC_VECTOR && v.Size <= 0)
        {
            var s = value?.ToString();
            if (!string.IsNullOrEmpty(s)) v.Size = s.Length;
        }
        return v;
    }

    /// <summary>
    /// A qualified expression <c>T'(e)</c> has the value of <c>(e)</c>: the type mark only fixes the
    /// type GHDL resolves the expression to. The mark stays in the tokens (an argument's text keeps it)
    /// and is remembered by the position of its <c>(</c> (<see cref="_qualifiers"/>): the main loop steps
    /// over it, and an aggregate there takes its type (<c>natural_vector'(100, 90)</c>, C24b).
    /// </summary>
    private string[] DropQualifierMarks(string[] tokens)
    {
        for (int i = 0; i + 1 < tokens.Length; i++)
            if (Parser.Models.Token.IsQualifierMarkText(tokens[i]) && tokens[i + 1] == "(")
                (_qualifiers ??= [])[i + 1] = tokens[i][..^1];
        return tokens;
    }

    // The type mark that qualified the parenthesised group starting at each position (DropQualifierMarks).
    private Dictionary<int, string>? _qualifiers;

    /// <summary>
    /// The shape of an aggregate qualified by an array type (<c>natural_vector'(100, 90)</c>): the type's element
    /// slots, and — for an unconstrained type — as many elements as the aggregate has positionally; null otherwise.
    /// </summary>
    private Variable? QualifiedShape(int open, string inner)
    {
        if (_qualifiers?.GetValueOrDefault(open) is not { } mark) return null;
        if (TypeMarks.IsBitVector(mark)) return BitVectorShape(mark, inner);
        if (Variables.Design.Packages.LookupType(mark) is not { Kind: TypeKind.Array, ElementSize: > 1 } type) return null;
        var shape = type.ShapeArray(new Variable { Type = Constants.DATATYPES.STD_LOGIC_VECTOR, Size = type.TotalSize });
        if (!type.IsUnconstrained) return shape;
        if (inner.Contains("=>", StringComparison.Ordinal)) return null;   // named choices: their bounds give the range
        int count = 1;
        for (int i = 0, depth = 0; i < inner.Length; i++)
        {
            if (inner[i] == '(') depth++;
            else if (inner[i] == ')') depth--;
            else if (inner[i] == ',' && depth == 0) count++;
        }
        shape.SetDeclaredRange(type.UnconstrainedLow, type.UnconstrainedLow + count - 1, false);
        shape.ArrayLength = count;
        shape.Size = count * type.ElementSize;
        return shape;
    }

    /// <summary>
    /// The shape of an aggregate qualified by a vector of bits (<c>unsigned'(3 => '1', 2 downto 0 => '0')</c>,
    /// G151): its own index range, never the context's, and its type mark (<c>signed'</c> reads signed). The type is unconstrained with index subtype
    /// <c>natural</c>, so the range is ascending (LRM 9.3.3.3): positional elements run from 0, named ones from
    /// the lowest choice to the highest (GHDL: that example is <c>"0001"</c>, 1). Null when a choice is
    /// <c>others</c> or not static (the aggregate then takes its context's shape, as before).
    /// </summary>
    private Variable? BitVectorShape(string mark, string inner)
    {
        var associations = VhdlText.TopLevelSplit(inner, ",");
        int low, high;
        if (associations.All(a => VhdlText.TopLevelSplit(a, "=>").Count == 1))
            (low, high) = (0, associations.Count - 1);
        else
        {
            (low, high) = (int.MaxValue, int.MinValue);
            var constants = StaticExpression.ConstantsIn(Variables.Design.Packages, Variables);
            foreach (string association in associations)
            {
                var sides = VhdlText.TopLevelSplit(association, "=>");
                if (sides.Count != 2) return null;   // positional and named mixed: GHDL rejects it
                foreach (string choice in VhdlText.TopLevelSplit(sides[0], "|"))
                {
                    var (left, right, _) = Interpreter.Vhdl.Models.AssignmentTarget.SplitRange(choice.Trim());
                    if (!StaticExpression.TryEvaluate(left, constants, out long l)) return null;
                    long r = l;
                    if (right is not null && !StaticExpression.TryEvaluate(right, constants, out r)) return null;
                    low = (int)Math.Min(low, Math.Min(l, r));
                    high = (int)Math.Max(high, Math.Max(l, r));
                }
            }
        }
        if (high < low) return null;
        var shape = new Variable { Type = Constants.DATATYPES.STD_LOGIC_VECTOR, TypeMark = mark };   // signed'(…) reads signed
        shape.SetDeclaredRange(low, high, false);
        shape.Size = high - low + 1;
        return shape;
    }

    /// <summary>
    /// v1.17.0 (P3): VHDL predefined parameterless names that resolve to no
    /// user declaration yet are always in scope, so the undeclared-identifier
    /// check must not reject them. <c>now</c> (the current simulation time) is
    /// the one the sample corpus exercises.
    /// </summary>
    private static bool IsPredefinedName(string name) =>
        string.Equals(name, "now", StringComparison.OrdinalIgnoreCase);

    private static Variable MaterializeConstant(Variable c)
    {
        object value = c.Value;
        Constants.DATATYPES type = c.Type;
        int size = c.Size;

        if (type == Constants.DATATYPES.UNKNOWN)
        {
            if (value is int)
            {
                type = Constants.DATATYPES.INTEGER;
            }
            else if (value is string vs)
            {
                string bare = vs.Trim().Trim('"');
                if (int.TryParse(bare.Replace("_", string.Empty), out _))
                {
                    type = Constants.DATATYPES.INTEGER;
                }
                else if (bare.Length > 0 &&
                         bare.All(ch => "01UXZWLH-".IndexOf(char.ToUpperInvariant(ch)) >= 0))
                {
                    type = Constants.DATATYPES.STD_LOGIC_VECTOR;
                    size = bare.Length;
                    value = bare;
                }
                else
                {
                    // Unresolvable value (e.g. an enum-literal name) — fall back
                    // to the historical vector shape so synthesis still proceeds.
                    type = Constants.DATATYPES.STD_LOGIC_VECTOR;
                }
            }
        }

        var mv = new Variable(c.Name, value, type, size) { IsConstant = true };
        mv.CopyShapeFrom(c);
        return mv;
    }

    /// <summary>
    /// Parse a user-defined function call and return either a
    /// <see cref="Interpreter.Vhdl.Models.DeferredUserFunction"/> wrapper (when the function
    /// body is registered — Evaluate each fire) or a static stub
    /// <see cref="Variable"/> (unknown / IEEE-stub — pre-existing legacy path).
    /// </summary>
    /// <remarks>
    /// 2026-07-20 — pre-fix, this method evaluated argument expressions
    /// eagerly and baked the function result into a <see cref="Variable"/>
    /// pushed onto the operation's <c>Items</c>. On re-fire of the
    /// enclosing <see cref="Operation"/> the frozen variable just
    /// re-pushed its stale value — an LFSR routed through a user
    /// <c>function</c> would transition once then freeze. Now the wrapper
    /// carries the argument <b>expressions</b> and re-evaluates them
    /// against the live scope on every <see cref="Interpreter.Vhdl.Models.DeferredUserFunction.Evaluate"/>
    /// call. Returned as <c>object</c> so the caller pushes it as-is onto
    /// <c>Items</c> — <see cref="Execute()"/> switches on the type and
    /// invokes <c>Evaluate</c> per fire.
    /// </remarks>
    /// <summary>
    /// The package constant <paramref name="name"/> as this text sees it (v3.2.7 C8: its own package's first, then the
    /// one its <c>use</c> clauses make visible); one no <c>use</c> makes visible is still read, and reported (rule 26).
    /// </summary>
    private Variable? VisibleConstant(string name)
    {
        var constant = Variables.Design.Packages.GetConstant(name, Variables.Visibility, out bool visible);
        if (constant is not null && !visible) Variables.ReportNotVisible(name, SourceLine);
        return constant;
    }

    /// <param name="functionName">The function's simple name.</param>
    /// <param name="package">The package a selected name (<c>work.pkg.f</c>) names; null for a simple name.</param>
    private (bool success, object item) ParseUserDefinedFunctionCall(string functionName, string? package = null)
    {
        int nameAt = _currentSyntetizeIndex;
        // Skip the function name (already processed), move to "("
        _currentSyntetizeIndex++;

        if (_currentSyntetizeIndex >= _data.Length || _data[_currentSyntetizeIndex] != "(")
            return (false, null!);

        // Bench bug #19 follow-up: collect each top-level comma-separated
        // association element (`a` or `f => a`) for the function's binder.
        _currentSyntetizeIndex++; // consume '('
        var argExpressions = new List<string>();
        var currentArg = new System.Text.StringBuilder();
        int parenDepth = 1;
        while (_currentSyntetizeIndex < _data.Length && parenDepth > 0)
        {
            string token = _data[_currentSyntetizeIndex];
            if (token == "(") parenDepth++;
            else if (token == ")")
            {
                parenDepth--;
                if (parenDepth == 0) { _currentSyntetizeIndex++; break; }
            }
            if (parenDepth == 1 && token == ",")
            {
                if (currentArg.Length > 0)
                {
                    argExpressions.Add(currentArg.ToString().Trim());
                    currentArg.Clear();
                }
            }
            else
            {
                currentArg.Append(token).Append(' ');
            }
            _currentSyntetizeIndex++;
        }
        if (currentArg.Length > 0)
            argExpressions.Add(currentArg.ToString().Trim());

        // Real path: function body registered → build a DeferredUserFunction
        // wrapper that re-evaluates on every Operation.Execute. Falls back
        // to the legacy "0" stub Variable when the function is unknown or
        // has no body (keeps black-box / IEEE stubs working as before).
        // A predefined function no declared body takes these arguments for (`Is_X` of a std_ulogic_vector in
        // fixed_pkg, whose Is_X are for ufixed and sfixed; C24b): the predefined one.
        if (package is null && StandardFunctions.IsNative(Variables.Design.Packages, functionName) && !OverloadResolution.AnyAccepts(functionName, argExpressions, Variables, SourceLine))
        {
            _currentSyntetizeIndex = nameAt;
            var standard = ParseFunctionCall(functionName);
            return (standard.success, standard.result);
        }

        FunctionDefinition? def = null;
        try
        {
            def = package is null ? Variables.Design.Packages.GetFunction(functionName, Variables.Visibility)
                : Variables.Design.Packages.OverloadsIn(package, functionName) is { Count: > 0 } named ? named[^1] : null;
            if (def is { HasBody: true })
            {
                var deferred = new Interpreter.Vhdl.Models.DeferredUserFunction(
                    functionName,
                    argExpressions,
                    def.ReturnType,
                    def.ReturnTypeSize,
                    Variables,
                    SourceLine,
                    _shape,
                    package);
                return (true, deferred);
            }
        }
        catch (Parser.Models.ParserException e) when (def is { HasBody: true })
        {
            // Rule 26: a body that cannot be read does not stop the design; this call reads its
            // type's unknown value and the error is reported once, where the body breaks.
            return (true, Interpreter.Vhdl.Models.BrokenCall.Of(def, e, Variables.Diagnostics));
        }
        catch (Exception e)
        {
            // Best effort: on a registry error the call falls through to the stub below so the rest
            // of the expression still compiles; the log says which function and why.
            Variables.Diagnostics.AddWarning("VHD-CALL-UNRESOLVED", functionName,
                $"the call to \"{functionName}\" could not be resolved ({e.GetType().Name}: {e.Message}); it is read as an unknown value", SourceLine);
        }

        // v1.17.0 (P3): a call to a name unknown to every registry is an
        // undefined subprogram — GHDL: `no declaration for "X"`. Signature-only
        // package/IEEE functions (q_mul, resize, …) and constant arrays indexed
        // like a call (rom_data(addr)) are NOT undefined: they are known to a
        // registry, so they keep the legacy black-box stub below. Mirrors the
        // known-callable predicate already used by ParseFunctionCall.
        bool knownCallable = Variables.Design.IsKnownName(functionName);
        if (!knownCallable)
            return (true, Undeclared(functionName));

        // Return a stub variable representing an unresolved function result
        // (black-box / package-header / unknown-name path).
        var resultVar = new UnresolvedCallResult(functionName);
        resultVar.PortType = Constants.PortType.OUT;

        return (true, resultVar);
    }

    /// <summary>
    /// <c>(others => c)</c> where nothing gives the aggregate its shape (a known shape goes through
    /// <see cref="Interpreter.Vhdl.Models.Aggregate"/> in TryParseAggregate): GHDL rejects it (LRM 9.3.3.3: <c>others</c> needs the
    /// aggregate's index range from its context). Kmila runs it as one element <c>c</c> (rule 26), with the notice.
    /// </summary>
    private (bool success, Variable variable) ParseOthersAggregate()
    {
        int at = _currentSyntetizeIndex;
        string fill = ParseOthersFill();
        Variables.Diagnostics.AddConformance("GHDL-OTHERS-NO-SHAPE", "others",
            "'others' is not allowed in an aggregate whose index range its context does not give (LRM 9.3.3.3)",
            $"reads '({string.Join(" ", _data[at..Math.Min(_currentSyntetizeIndex, _data.Length)])}' as the one element {fill}; " +
            "give it a shape: a qualified aggregate (std_logic_vector'(7 downto 0 => '0')) or a constrained target",
            SourceLine);
        return (true, new Variable
        {
            Name = $"Aggregate_others_{fill}",
            Type = Constants.DATATYPES.STD_LOGIC_VECTOR,
            Value = fill,
            PortType = Constants.PortType.OUT,
        });
    }

    // The fill of `others => c` (a nested `(others => c)` fills with its own fill), consuming through the closing ')'.
    private string ParseOthersFill()
    {
        _currentSyntetizeIndex++;   // 'others'
        if (_currentSyntetizeIndex < _data.Length && _data[_currentSyntetizeIndex] == "=>") _currentSyntetizeIndex++;
        string fill = "0";
        if (_currentSyntetizeIndex < _data.Length)
        {
            if (_data[_currentSyntetizeIndex] == "("
                && _currentSyntetizeIndex + 1 < _data.Length
                && string.Equals(_data[_currentSyntetizeIndex + 1], "others", StringComparison.OrdinalIgnoreCase))
            {
                _currentSyntetizeIndex++;   // inner '('
                fill = ParseOthersFill();
            }
            else
            {
                fill = _data[_currentSyntetizeIndex].Replace("'", "").Replace("\"", "");
                _currentSyntetizeIndex++;
            }
        }
        if (_currentSyntetizeIndex < _data.Length && _data[_currentSyntetizeIndex] == ")") _currentSyntetizeIndex++;
        return fill;
    }

    /// <summary>
    /// Parses an indexed array/vector access like A(7) or A(7 downto 0).
    /// </summary>
    /// <param name="variable">The variable being indexed.</param>
    /// <returns>Tuple indicating success and the resulting indexed variable.</returns>
    // Backward-compatible Variable-returning wrapper used by call sites
    // that don't care about evaluation timing. Internally promotes to the
    // deferred path so the value re-reads at execution time.
    private (bool success, Variable variable) ParseIndexedAccess(Variable variable)
    {
        var deferred = ParseIndexedAccessDeferred(variable);
        if (!deferred.success) return (false, null!);
        return (true, deferred.deferred!.Evaluate(Ir.Values.EvalContext.Elaboration(Variables.Design)));
    }

    /// <summary>True for an operator or a constant (literals, declared constants, generics): an operand whose value never changes during the run.</summary>
    private static bool IsConstantOperand(object item) => item is Operator || item is Variable { IsConstant: true };

    /// <summary>
    /// Parses `name(N)` or `name(H downto L)` and returns a
    /// <see cref="Interpreter.Vhdl.Models.DeferredIndex"/> that re-reads the source variable's
    /// bits each time the containing expression is evaluated. The legacy
    /// <see cref="ParseIndexedAccess"/> entry point still resolves
    /// immediately for non-engine callers (e.g. tests).
    /// </summary>
    /// <summary>
    /// G125b: a call followed by <c>(i)</c> is an element of its result (<c>rev(a)(3)</c>), and C12:
    /// <c>(l downto r)</c> a slice of it, read on every evaluation; any other call stays as it is.
    /// </summary>
    private object IndexedResult(object call)
    {
        if (call is not (Interpreter.Vhdl.Models.DeferredUserFunction or Interpreter.Vhdl.Models.DeferredFunction)
            || _currentSyntetizeIndex >= _data.Length || _data[_currentSyntetizeIndex] != "(") return call;
        int open = _currentSyntetizeIndex, close = MatchingClose(open);
        if (close < 0) return call;
        var inner = _data[(open + 1)..close];
        _currentSyntetizeIndex = close + 1;
        // A slice of the result (`rev(a)(3 downto 1)`, C12): its direction keyword at depth 0.
        int depth = 0, direction = -1;
        for (int i = 0; i < inner.Length && direction < 0; i++)
        {
            if (inner[i] == "(") depth++;
            else if (inner[i] == ")") depth--;
            else if (depth == 0 && (inner[i].Equals("downto", StringComparison.OrdinalIgnoreCase) || inner[i].Equals("to", StringComparison.OrdinalIgnoreCase)))
                direction = i;
        }
        return direction > 0
            ? new Interpreter.Vhdl.Models.DynamicIndex(call, string.Join(" ", inner[..direction]), string.Join(" ", inner[(direction + 1)..]),
                inner[direction].Equals("downto", StringComparison.OrdinalIgnoreCase), Variables)
            : new Interpreter.Vhdl.Models.DynamicIndex(call, string.Join(" ", inner), Variables);
    }

    /// <summary>Index of the <c>)</c> token closing the <c>(</c> at <paramref name="open"/> in the token list, or -1.</summary>
    private int MatchingClose(int open)
    {
        int depth = 0;
        for (int i = open; i < _data.Length; i++)
        {
            if (_data[i] == "(") depth++;
            else if (_data[i] == ")" && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// At a name token, gathers it with its following <c>( … )</c> groups and
    /// <c>.field</c> tokens; when that forms a <see cref="Interpreter.Vhdl.Models.ValuePath"/>
    /// with a record field, consumes it and returns its <see cref="Interpreter.Vhdl.Models.FieldRead"/>.
    /// Null (nothing consumed) when there is no field selector.
    /// </summary>
    /// <summary>
    /// At an object followed by selectors: when they are chained (<c>t(i)(j)</c>) or a slice whose
    /// right bound is not one integer literal, consumes them and returns a read of the object's
    /// path (<see cref="Interpreter.Vhdl.Models.ValuePath"/>); null otherwise (the simpler forms keep their path).
    /// </summary>
    private Interpreter.Vhdl.Models.FieldRead? TryParseGeneralSelectors()
    {
        int next = _currentSyntetizeIndex + 1;
        var groups = new List<(int Open, int Close)>();
        while (next < _data.Length && _data[next] == "(")
        {
            int close = MatchingClose(next);
            if (close < 0) return null;
            groups.Add((next, close));
            next = close + 1;
        }
        if (groups.Count == 0) return null;
        bool computedSlice = false;
        if (groups.Count == 1)
        {
            var (open, end) = groups[0];
            // `x(y'range)`: a slice whose bounds are y's (C24b), read through the path.
            if (Interpreter.Vhdl.Models.RangeAttribute.Match(string.Join(" ", _data[(open + 1)..end])) is not null) computedSlice = true;
            for (int k = open + 1, depth = 0; k < end; k++)
            {
                string t = _data[k];
                if (t == "(") depth++;
                else if (t == ")") depth--;
                else if (depth == 0 && (t.Equals("downto", StringComparison.OrdinalIgnoreCase) || t.Equals("to", StringComparison.OrdinalIgnoreCase)))
                {
                    // A right bound that is not one integer literal, or a left bound with an attribute
                    // (`x(x'high - W downto 0)`) or not static (`arg(w-1 downto 0)`, `w` a subprogram
                    // constant computed at each call: float_pkg, C24b), is computed.
                    computedSlice = !(end - k - 1 == 1 && int.TryParse(_data[k + 1], out _))
                        || _data[(open + 1)..k].Any(t => t.Contains('\''))
                        || Interpreter.Vhdl.Models.IndexValue.Parse(string.Join(" ", _data[(open + 1)..k]), Variables).StaticValue is null;
                    break;
                }
            }
            if (!computedSlice) return null;
        }
        string text = string.Join(" ", _data[_currentSyntetizeIndex..next]);
        if (Interpreter.Vhdl.Models.ValuePath.Parse(text, Variables) is not { } path) return null;
        _currentSyntetizeIndex = next;
        return new Interpreter.Vhdl.Models.FieldRead(path);
    }

    private Interpreter.Vhdl.Models.FieldRead? TryParseFieldPath()
    {
        var parts = new List<string> { _data[_currentSyntetizeIndex] };
        int next = _currentSyntetizeIndex + 1;
        while (next < _data.Length)
        {
            if (_data[next] == "(")
            {
                int close = MatchingClose(next);
                if (close < 0) break;
                parts.AddRange(_data[next..(close + 1)]);
                next = close + 1;
            }
            else if (Parser.Models.Token.IsFieldSelectorText(_data[next]))
                parts.Add(_data[next++]);
            else break;
        }

        string text = string.Join(" ", parts);
        if (Interpreter.Vhdl.Models.ValuePath.Parse(text, Variables) is not { HasField: true } path)
            return null;
        if (path.FieldError is { } error)
            throw new Parser.Models.ParserException(error, SourceLine, 0, text);
        _currentSyntetizeIndex = next;
        return new Interpreter.Vhdl.Models.FieldRead(path);
    }

    /// <summary>
    /// At a <c>(</c> in operand position: when the group is an aggregate, consumes
    /// it and returns it typed by its context — the operand it is compared or
    /// concatenated with, else the assignment target. A lone
    /// <c>(others =&gt; c)</c> whose width is unknown keeps the fill-marker path.
    /// </summary>
    private Interpreter.Vhdl.Models.Aggregate? TryParseAggregate(List<object> items)
    {
        int open = _currentSyntetizeIndex, close = MatchingClose(open);
        if (close < 0) return null;
        string inner = string.Join(" ", _data[(open + 1)..close]);
        if (!Interpreter.Vhdl.Models.Aggregate.IsAggregate(inner)) return null;

        Variable? shape = QualifiedShape(open, inner)
            ?? (items.Count >= 2 && items[^1] is Operator && items[^2] is Variable partner
                          && (partner.Layout != null || partner.ElementSize > 1)
            ? partner
            : _shape);
        bool othersOnly = _data[open + 1].Equals("others", StringComparison.OrdinalIgnoreCase)
                          && !inner.Contains(',');
        // Rule 26: `v = (others => '0')` — GHDL rejects an `others` aggregate whose type only the
        // other operand of a comparison or logical operator gives; Kmila runs it with that width.
        if (othersOnly && items.Count >= 2 && items[^1] is Operator op && SameLengthOperands(op.OperatorName)
            && items[^2] is Variable { Type: Constants.DATATYPES.STD_LOGIC_VECTOR, Size: > 0, Layout: null, ElementSize: <= 1 } plain)
        {
            shape = plain;
            Variables.Diagnostics.AddConformance("GHDL-OTHERS-CONTEXT", "others",
                "'others' choice not allowed for an aggregate in this context",
                $"gives the aggregate ({inner}) the width of '{plain.Name}' ({plain.Size} bits)", SourceLine);
        }
        // With a known width the aggregate yields the bits itself (G85, G87); only an
        // unknown width keeps the `(others=>X)` marker, expanded at the write.
        if (othersOnly && shape?.Layout == null && shape is not { Size: > 0 })
            return null;

        _currentSyntetizeIndex = close + 1;
        return Interpreter.Vhdl.Models.Aggregate.Parse(inner, shape, Variables);
    }

    // The operators whose vector operands have one length: comparisons and the logical operators.
    private static bool SameLengthOperands(string op) => op.ToLowerInvariant() is
        "=" or "/=" or "<" or "<=" or ">" or ">=" or "?=" or "?/=" or "and" or "or" or "xor" or "nand" or "nor" or "xnor";

    private (bool success, Interpreter.Vhdl.Models.DeferredIndex? deferred) ParseIndexedAccessDeferred(Variable variable)
    {
        // Skip the variable name (already processed), move to "("
        _currentSyntetizeIndex++;

        if (_currentSyntetizeIndex >= _data.Length || _data[_currentSyntetizeIndex] != "(")
            return (false, null);

        _currentSyntetizeIndex++; // skip "("

        // Parse the index expression - could be simple "7" or range "7 downto 0"
        // Null until known: a bound may be negative (`sfixed(3 downto -4)`, C24b).
        int? startIndex = null;
        int? endIndex = null;
        bool isDownto = false;
        bool isTo = false;

        // Get start index - could be a simple number, variable, or expression.
        // Paren-aware: the index expression itself may contain nested parens
        // (e.g. `rom(to_integer(unsigned(addr)))`), so we track depth and
        // only break on `downto`/`to`/`)` at the outer (depth==0) level.
        if (_currentSyntetizeIndex < _data.Length)
        {
            string expr = "";
            int tokenCount = 0;
            int parenDepth = 0;
            while (_currentSyntetizeIndex + tokenCount < _data.Length)
            {
                string token = _data[_currentSyntetizeIndex + tokenCount];
                string tokenLower = token.ToLowerInvariant();
                if (parenDepth == 0 && (tokenLower == "downto" || tokenLower == "to" || token == ")"))
                    break;
                if (token == "(") parenDepth++;
                else if (token == ")") parenDepth--;
                expr += token + " ";
                tokenCount++;
            }
            expr = expr.Trim();
            _currentSyntetizeIndex += tokenCount;

            // Try to evaluate the expression
            if (!string.IsNullOrEmpty(expr))
            {
                if (int.TryParse(expr, out int idx))
                {
                    startIndex = idx;
                }
                else if (expr.Contains("-") || expr.Contains("+") || expr.Contains("*") || expr.Contains("/"))
                {
                    // Arithmetic over constants only (`N-1`) folds to a fixed
                    // index; one over a signal or variable
                    // (`to_integer(unsigned(sel)) + 1`) stays a run-time index
                    // (below) instead of freezing the operands' parse-time values.
                    // v3.2.4 I: compiled here (never an Operation without a target). Best effort: a
                    // bound that does not compile here stays a run-time index, and the log says why.
                    try
                    {
                        var bound = Compile(expr, Variables, SourceLine);
                        if (bound.Postfix.All(IsConstantOperand))
                            startIndex = Convert.ToInt32(bound.Evaluate(Ir.Values.EvalContext.Elaboration(Variables.Design)), System.Globalization.CultureInfo.InvariantCulture);
                    }
                    catch (Exception e) when (e is ParserException or FormatException or InvalidCastException or OverflowException)
                    {
                        Variables.Diagnostics.AddInfo("VHD-INDEX-RUNTIME", expr,
                            $"the index '{expr}' of '{variable.Name}' is not folded when analysed ({e.Message}); it is read while running", SourceLine);
                    }
                }
                else if (!expr.Contains(' '))
                {
                    // Bug #14: runtime-variable index. Only fires when the
                    // index is a single identifier referring to an INTEGER
                    // variable in scope (typically a for-loop counter).
                    var candidate = Variables.FirstOrDefault(v =>
                        v is not null && !string.IsNullOrEmpty(v.Name) &&
                        v.Name.Equals(expr, StringComparison.OrdinalIgnoreCase));
                    if (candidate is not null && candidate.Type == Constants.DATATYPES.INTEGER)
                    {
                        _pendingDynamicIndexSource = variable;
                        _pendingDynamicIndexVar = candidate;
                        // Swallow remaining tokens up to and including ')'
                        // so the outer Syntetize stream stays aligned.
                        while (_currentSyntetizeIndex < _data.Length && _data[_currentSyntetizeIndex] != ")")
                            _currentSyntetizeIndex++;
                        if (_currentSyntetizeIndex < _data.Length && _data[_currentSyntetizeIndex] == ")")
                            _currentSyntetizeIndex++;
                        return (false, null);
                    }
                }

                // Bench bug #19: still no concrete int but the expression is
                // non-trivial (function call, signal-dependent arithmetic).
                // Capture it as a runtime-deferred expression that will be
                // re-evaluated each delta cycle when the indexed access fires.
                if (startIndex is null)
                {
                    _pendingDynamicIndexSource = variable;
                    _pendingDynamicIndexExpression = expr;
                    // Swallow the closing ')' so the outer stream stays aligned.
                    if (_currentSyntetizeIndex < _data.Length && _data[_currentSyntetizeIndex] == ")")
                        _currentSyntetizeIndex++;
                    return (false, null);
                }
            }
        }

        // Check for range (downto or to)
        if (_currentSyntetizeIndex < _data.Length)
        {
            string rangeToken = _data[_currentSyntetizeIndex].ToLowerInvariant();
            if (rangeToken == "downto")
            {
                isDownto = true;
                _currentSyntetizeIndex++;
                endIndex = ReadStaticBound();
            }
            else if (rangeToken == "to")
            {
                isTo = true;
                _currentSyntetizeIndex++;
                endIndex = ReadStaticBound();
            }
        }

        // Skip closing ")"
        if (_currentSyntetizeIndex < _data.Length && _data[_currentSyntetizeIndex] == ")")
        {
            _currentSyntetizeIndex++;
        }

        // Build a DeferredIndex so the bits are re-read from the source
        // variable each time the containing expression evaluates. Bench
        // Phase F bug #5 sub-cause D fix.
        bool isSlice = isDownto || isTo;
        if (startIndex is not int first || (isSlice && endIndex is null)) return (false, null);
        int last = endIndex ?? first;
        int high = isSlice ? (isDownto ? first : last) : first;
        int low = isSlice ? (isDownto ? last : first) : first;
        return (true, new Interpreter.Vhdl.Models.DeferredIndex(variable, high, low, isSlice, Interpreter.Vhdl.Models.DeferredIndex.ArithmeticOf(Variables.Design.Packages, variable)));
    }

    /// <summary>
    /// The right bound of a slice up to its <c>)</c> (not consumed) when it is static — a literal,
    /// a negative one (<c>-4</c>), or an expression over constants — else null; the stream is left on the <c>)</c>.
    /// </summary>
    private int? ReadStaticBound()
    {
        int start = _currentSyntetizeIndex, depth = 0;
        while (_currentSyntetizeIndex < _data.Length && (depth > 0 || _data[_currentSyntetizeIndex] != ")"))
        {
            if (_data[_currentSyntetizeIndex] == "(") depth++;
            else if (_data[_currentSyntetizeIndex] == ")") depth--;
            _currentSyntetizeIndex++;
        }
        return Interpreter.Vhdl.Models.IndexValue.Parse(string.Join(" ", _data[start.._currentSyntetizeIndex]), Variables).StaticValue;
    }

    /// <summary>
    /// Bench bug #20 (P2A LOAD): when ParseFunctionCall encounters an arg
    /// shaped like <c>&lt;var&gt; ( &lt;int&gt; [downto|to &lt;int&gt;] )</c>,
    /// produce a <see cref="Interpreter.Vhdl.Models.DeferredIndex"/> so the inner slice is
    /// re-read at call time rather than collapsing to the whole vector.
    /// Returns null when the next tokens don't fit the slice pattern; in
    /// that case the caller falls back to passing the Variable bare.
    /// </summary>
    private Interpreter.Vhdl.Models.DeferredIndex? TryConsumeSliceArg(Variable source)
    {
        int open = _currentSyntetizeIndex + 1; // points at '('
        if (open >= _data.Length || _data[open] != "(") return null;
        int close = MatchingClose(open);
        if (close <= open + 1) return null;

        // `var(N)`, `var(H downto L)` or `var(L to H)` with static bounds: literals or
        // expressions over constants (`3-1` after generic substitution, G98).
        var (leftText, rightText, downto) = Interpreter.Vhdl.Models.AssignmentTarget.SplitRange(string.Join(" ", _data[(open + 1)..close]));
        if (Interpreter.Vhdl.Models.IndexValue.Parse(leftText, Variables).StaticValue is not int left) return null;
        if (rightText is null)
        {
            _currentSyntetizeIndex = close + 1;
            return new Interpreter.Vhdl.Models.DeferredIndex(source, left, left, isSlice: false, Interpreter.Vhdl.Models.DeferredIndex.ArithmeticOf(Variables.Design.Packages, source));
        }
        if (Interpreter.Vhdl.Models.IndexValue.Parse(rightText, Variables).StaticValue is not int right) return null;
        _currentSyntetizeIndex = close + 1;
        return new Interpreter.Vhdl.Models.DeferredIndex(source, downto ? left : right, downto ? right : left, isSlice: true, Interpreter.Vhdl.Models.DeferredIndex.ArithmeticOf(Variables.Design.Packages, source));
    }

    // Bug #14 side-channel: ParseIndexedAccessDeferred writes the source +
    // index Variable pair here when it detects a runtime-variable index;
    // Syntetize() reads + clears them right after the call to install a
    // DynamicIndex operand instead of a frozen DeferredIndex.
    private Variable? _pendingDynamicIndexSource;
    private Variable? _pendingDynamicIndexVar;

    // Bench bug #19 side-channel: ParseIndexedAccessDeferred writes the raw
    // index expression text here when the index is a non-trivial expression
    // (function call, signal-dependent arithmetic) that the parser can't
    // reduce to a single integer Variable at parse time. The DynamicIndex
    // operand built from this re-evaluates the expression each delta cycle.
    private string? _pendingDynamicIndexExpression;
}
