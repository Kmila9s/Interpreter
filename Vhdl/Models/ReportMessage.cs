using Interpreter.Ir;
using Interpreter.Ir.Values;
using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Lowering;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The message of a <c>report</c> (or of an assertion), compiled once from its tokens
/// (v3.2.2) into parts that only read values when the message is rendered:
/// <list type="bullet">
/// <item><description>String literals lose their quotes (<c>""</c> unescaped); fragmented
/// literals (callers that re-split joined text on blanks) are rebuilt.</description></item>
/// <item><description>A bare identifier of an object in scope is that object's current value;
/// any other token is its text.</description></item>
/// <item><description><c>to_string</c>/<c>to_hstring</c>/<c>to_bstring</c> of an object, or of a
/// slice <c>name(hi downto|to lo)</c>, are rendered from the object's value (range-aware
/// slice); a slice outside the value renders its tokens one by one instead. Any other argument
/// (an element <c>q(i)</c>, an expression) is compiled once and rendered from its value (v3.3.2 D, H3).</description></item>
/// <item><description><c>T'image(e)</c>, optionally indexed (<c>std_logic'image(x)(2)</c>):
/// <c>e</c> compiled once and written as GHDL does (G81).</description></item>
/// <item><description><c>&amp;</c> joins its operands without a blank, as GHDL prints them;
/// everything else is separated by single blanks.</description></item>
/// </list>
/// </summary>
public sealed class ReportMessage
{
    private readonly IReadOnlyList<Part> _parts;

    private ReportMessage(IReadOnlyList<Part> parts) => _parts = parts;

    /// <summary>What the message reads (objects and compiled expressions): part of a statement's read set (v3.2.5 D6).</summary>
    internal IEnumerable<object> ReadItems => _parts.SelectMany(p => p.Reads);

    /// <summary>Compiles <paramref name="tokens"/> against <paramref name="scope"/>; <paramref name="line"/> is where they are written (what an error of a conversion in them names).</summary>
    public static ReportMessage Compile(IReadOnlyList<string> tokens, AnalysisScope scope, int line)
    {
        scope.Parser.Profile.RecordCompile();
        return new ReportMessage(Parts(tokens, 0, tokens.Count, scope, line));
    }

    /// <summary>The message with the current values.</summary>
    public string Render(EvalContext ctx)
    {
        var sb = new System.Text.StringBuilder();
        bool needSpace = false;
        Render(ctx, _parts, sb, ref needSpace);
        return sb.ToString();
    }

    private static void Render(EvalContext ctx, IReadOnlyList<Part> parts, System.Text.StringBuilder sb, ref bool needSpace)
    {
        foreach (var part in parts)
        {
            if (part is Concat) { needSpace = false; continue; }
            if (part is TypedString { } typed)
            {
                // A slice outside the value is not rendered as one: its tokens are, one by one.
                if (typed.TryText(ctx) is { } text) Append(sb, text, ref needSpace);
                else Render(ctx, typed.Fallback, sb, ref needSpace);
                continue;
            }
            if (part is Image { } image)
            {
                Append(sb, image.Text(ctx, out bool indexed), ref needSpace);
                // An index outside the image is not one: its tokens are rendered one by one.
                if (!indexed) Render(ctx, image.IndexTokens, sb, ref needSpace);
                continue;
            }
            Append(sb, part.Text(ctx), ref needSpace);
        }
    }

    private static void Append(System.Text.StringBuilder sb, string s, ref bool needSpace)
    {
        if (s.Length == 0) return;
        if (needSpace) sb.Append(' ');
        sb.Append(s);
        needSpace = true;
    }

    private static List<Part> Parts(IReadOnlyList<string> tokens, int from, int to, AnalysisScope scope, int line)
    {
        var parts = new List<Part>();
        for (int i = from; i < to; i++)
        {
            var t = tokens[i];
            if (t == "&") { parts.Add(new Concat()); continue; }

            var lower = t.ToLowerInvariant();
            if ((lower == "to_string" || lower == "to_hstring" || lower == "to_bstring")
                && TypedString.TryCompile(tokens, i, to, scope, lower, line) is { } typed)
            {
                parts.Add(typed);
                i += typed.Consumed - 1;
                continue;
            }

            if (lower.EndsWith("'image", StringComparison.Ordinal) && Image.TryCompile(tokens, i, to, scope, line) is { } image)
            {
                parts.Add(image);
                i += image.Consumed - 1;
                continue;
            }

            // A string literal token (the tokenizer keeps it whole, G56): its text, with `""` unescaped.
            if (t.Length >= 2 && t.StartsWith('"') && t.EndsWith('"'))
            {
                parts.Add(new Fixed(t.Substring(1, t.Length - 2).Replace("\"\"", "\"")));
                continue;
            }

            // Fragmented string literal opener: `"foo` with no matching close.
            if (t.StartsWith('"'))
            {
                var frag = new System.Text.StringBuilder(t.Substring(1));
                string prev = t.Substring(1);
                while (++i < to && !tokens[i].EndsWith('"'))
                {
                    var cur = tokens[i];
                    // A run of the same single character (`====`) keeps its shape.
                    if (cur.Length == 1 && prev.Length >= 1 && prev[^1] == cur[0]) frag.Append(cur);
                    else frag.Append(' ').Append(cur);
                    prev = cur;
                }
                if (i < to)
                {
                    var lastContent = tokens[i][..^1];
                    if (lastContent.Length == 1 && prev.Length >= 1 && prev[^1] == lastContent[0]) frag.Append(lastContent);
                    else if (lastContent.Length > 0) frag.Append(' ').Append(lastContent);
                }
                parts.Add(new Fixed(frag.ToString()));
                continue;
            }

            // Bare identifier: the object's current value; else the text.
            var v = scope.Find(t);
            parts.Add(v is not null ? new ObjectValue(v) : new Fixed(t));
        }
        return parts;
    }

    /// <summary>Index of the <c>)</c> closing the <c>(</c> token at <paramref name="open"/>, or -1.</summary>
    private static int Close(IReadOnlyList<string> tokens, int open, int to)
    {
        int depth = 0;
        for (int k = open; k < to; k++)
        {
            if (tokens[k] == "(") depth++;
            else if (tokens[k] == ")" && --depth == 0) return k;
        }
        return -1;
    }

    private abstract class Part
    {
        public abstract string Text(EvalContext ctx);

        /// <summary>The objects and compiled expressions the part reads.</summary>
        public virtual IEnumerable<object> Reads => [];
    }

    private sealed class Concat : Part
    {
        public override string Text(EvalContext ctx) => string.Empty;
    }

    private sealed class Fixed(string text) : Part
    {
        public override string Text(EvalContext ctx) => text;
    }

    private sealed class ObjectValue(Variable v) : Part
    {
        // Its value packed, written by its text (v3.2.6 D8: never by the CLR type of an object).
        public override string Text(EvalContext ctx) => ctx.ReadPacked(v).ToString();

        public override IEnumerable<object> Reads => [v];
    }

    /// <summary>
    /// <c>to_string(name)</c>, <c>to_string(name(hi downto|to lo))</c> or <c>to_string(expression)</c>; and with a second argument
    /// (v3.3.2 D, H8) <c>to_string(real, digits)</c>, <c>to_string(real, format)</c> and <c>to_string(time, unit)</c> (LRM 5.7).
    /// </summary>
    private sealed class TypedString : Part
    {
        private readonly Variable? _object;
        private readonly string _caller;
        private readonly (int High, int Low)? _slice;
        private readonly IrExpr? _expression;
        private Exception? _error;
        /// <summary>
        /// The value's static type as it is rendered (H7/H8): a real as GHDL writes a real, a time (to_string only) with its unit,
        /// fs unless <see cref="_unit"/> says.
        /// </summary>
        private readonly ImageKind _kind;
        /// <summary><c>to_string(real, digits)</c>: the digits; <c>to_string(real, format)</c>: the format; <c>to_string(time, unit)</c>: the unit (H8).</summary>
        private IrExpr? _digits;
        private string? _format;
        // The line the message is written at: what an error of to_string(real, format) names (also outside the executor).
        private int _line;
        private (long Fs, string Name)? _unit;

        /// <summary>The tokens it spans.</summary>
        public int Consumed { get; }

        /// <summary>Its tokens rendered one by one, when the slice falls outside the value.</summary>
        public IReadOnlyList<Part> Fallback { get; }

        private TypedString(Variable obj, string caller, (int, int)? slice, int consumed, IReadOnlyList<Part> fallback)
        {
            _object = obj; _caller = caller; _slice = slice; Consumed = consumed; Fallback = fallback;
            _kind = slice is not null ? ImageKind.Other : ForCaller(OverloadResolution.ImageKindOf(obj), caller);
        }

        private TypedString(IrExpr? expression, Exception? error, string caller, int consumed, AnalysisScope scope)
        {
            _expression = expression; _error = error; _caller = caller; Consumed = consumed; Fallback = [];
            _kind = expression is null ? ImageKind.Other : ForCaller(OverloadResolution.ImageKindOf(scope, expression), caller);
        }

        public static TypedString? TryCompile(IReadOnlyList<string> tokens, int start, int to, AnalysisScope scope, string caller, int line)
        {
            // Minimum: `<caller>` `(` `<name>` `)` → 4 tokens.
            if (start + 3 >= to || tokens[start + 1] != "(") return null;
            var v = scope.Find(tokens[start + 2]);
            if (v is not null && tokens[start + 3] == ")") return new TypedString(v, caller, null, 4, []);

            // <caller>(<name>(<hi> downto|to <lo>)) — 9 tokens.
            if (v is not null && start + 8 < to && tokens[start + 3] == "(" && tokens[start + 7] == ")" && tokens[start + 8] == ")"
                && tokens[start + 5].ToLowerInvariant() is "downto" or "to"
                && int.TryParse(tokens[start + 4], out int hi) && int.TryParse(tokens[start + 6], out int lo))
            {
                bool downto = tokens[start + 5].Equals("downto", StringComparison.OrdinalIgnoreCase);
                int high = downto ? hi : lo, low = downto ? lo : hi;
                if (high >= low) return new TypedString(v, caller, (high, low), 9, FallbackParts(tokens, start, scope, line));
            }
            return Expression(tokens, start, to, scope, caller, line);
        }

        /// <summary>
        /// <c>&lt;caller&gt;(expression)</c>: an element (<c>q(i)</c>), a slice with computed bounds or any other value,
        /// compiled once. A value that does not compile fails when the message is rendered, as <c>T'image</c> does.
        /// </summary>
        private static TypedString? Expression(IReadOnlyList<string> tokens, int start, int to, AnalysisScope scope, string caller, int line)
        {
            int close = Close(tokens, start + 1, to);
            if (close < 0) return null;
            int comma = VariableSyntetizer.TopLevelComma(tokens, start + 2, close);
            string first = Text(tokens, start + 2, comma < 0 ? close : comma);
            IrExpr? expression = null;
            Exception? error = null;
            try { expression = ExpressionCompiler.Compile(first, scope); }
            catch (Exception e) when (e is not SimulationRuntimeException) { error = e; }
            var typed = new TypedString(expression, error, caller, close - start + 1, scope) { _line = line };
            if (comma >= 0 && error is null) typed.ReadSecond(first, tokens, comma + 1, close, scope);
            return typed;
        }

        // The second argument (H8): the digits or the format of a real, the unit of a time. Anything else fails when the
        // message is rendered, as a value that does not compile does.
        private void ReadSecond(string first, IReadOnlyList<string> tokens, int from, int close, AnalysisScope scope)
        {
            string second = Text(tokens, from, close);
            try
            {
                if (_caller == "to_string" && _kind == ImageKind.Time)
                {
                    if (close - from != 1 || !PhysicalTime.UnitFs.TryGetValue(tokens[from], out long fs))
                        throw new ParserException($"to_string({first}, {second}): the unit of a time is one of {string.Join(", ", PhysicalTime.UnitFs.Keys)}; '{second}' is not");
                    _unit = (fs, tokens[from]);
                }
                else if (_caller == "to_string" && _kind == ImageKind.Real)
                {
                    if (close - from == 1 && tokens[from] is { Length: >= 2 } s && s[0] == '"' && s[^1] == '"') _format = s[1..^1].Replace("\"\"", "\"");
                    else _digits = ExpressionCompiler.Compile(second, scope);
                }
                else
                    throw new ParserException($"{_caller}({first}, {second}): Kmila writes a second argument of to_string for a real (its digits " +
                                              $"or a format) or a time (its unit); '{first}' is neither by its type");
            }
            catch (Exception e) when (e is not SimulationRuntimeException) { _error = e; }
        }

        // The tokens [from, to) as one text.
        private static string Text(IReadOnlyList<string> tokens, int from, int to) => string.Join(" ", Enumerable.Range(from, to - from).Select(k => tokens[k]));


        // The tokens of a to_string call rendered one by one (no to_string match at the start).
        private static List<Part> FallbackParts(IReadOnlyList<string> tokens, int start, AnalysisScope scope, int line)
        {
            var parts = new List<Part> { ObjectOrText(tokens[start], scope) };
            parts.AddRange(Parts(tokens, start + 1, start + 9, scope, line));
            return parts;
        }

        private static Part ObjectOrText(string t, AnalysisScope scope) =>
            scope.Find(t) is { } v ? new ObjectValue(v) : new Fixed(t);

        /// <summary>The rendered value, or null when the slice falls outside it.</summary>
        public string? TryText(EvalContext ctx)
        {
            if (_error is not null) throw _error;
            var value = _expression is not null ? _expression.Evaluate(ctx) : ctx.Read(_object!);
            if (_kind != ImageKind.Other && TypedText(value, ctx) is { } typed) return typed;
            if (_expression is not null || _slice is not var (high, low)) return ParseTrace.FormatValue(value, null, _caller, _kind == ImageKind.Real);
            var raw = value?.ToString() ?? string.Empty;
            var (startChar, length) = ctx.ShapeOf(_object!).SliceToSpan(high, low, raw.Length);
            if (startChar < 0 || length <= 0 || startChar + length > raw.Length) return null;
            return ParseTrace.FormatValue(value, raw.Substring(startChar, length), _caller);
        }

        // A time only to_string writes with its unit (to_hstring and the like write its bits).
        private static ImageKind ForCaller(ImageKind kind, string caller) => kind == ImageKind.Time && caller != "to_string" ? ImageKind.Other : kind;

        // A real or a time as its static type writes it (its own method: the digits' closure is made only for one).
        private string? TypedText(object? value, EvalContext ctx) =>
            ValueImage.Typed(value, _kind, _unit, _format, _digits is null ? null : () => Digits(ctx), _line);

        // The digits of to_string(real, digits), evaluated now.
        private int Digits(EvalContext ctx)
        {
            var value = _digits!.Evaluate(ctx);
            return ValueImage.TryNatural(value, out int n) ? n
                : throw new SimulationRuntimeException($"to_string(real, digits): the digits '{_digits.Text}' are '{value}', not a natural");
        }

        public override string Text(EvalContext ctx) => TryText(ctx) ?? string.Empty;

        public override IEnumerable<object> Reads => _expression is not null
            ? _digits is not null ? [_expression, _digits] : [_expression]
            : _object is not null ? [_object] : [];
    }

    /// <summary><c>T'image(e)</c>, optionally indexed by <c>(n)</c>.</summary>
    private sealed class Image : Part
    {
        private readonly string _type;
        private readonly IrExpr? _value;
        private readonly Exception? _error;
        private readonly int? _index;
        /// <summary>The type is real, a subtype of it or a floating type: the image is GHDL's text of a real (H7).</summary>
        private readonly bool _real;

        /// <summary>The tokens it spans (with a trailing <c>(n)</c>).</summary>
        public int Consumed { get; }

        /// <summary>The <c>( n )</c> tokens, rendered one by one when <c>n</c> is outside the image.</summary>
        public IReadOnlyList<Part> IndexTokens { get; }

        private Image(string type, bool real, IrExpr? value, Exception? error, int? index, int consumed, IReadOnlyList<Part> indexTokens)
        {
            _type = type; _real = real; _value = value; _error = error; _index = index; Consumed = consumed; IndexTokens = indexTokens;
        }

        public override IEnumerable<object> Reads => _value is { } value ? [value] : [];

        public static Image? TryCompile(IReadOnlyList<string> tokens, int start, int to, AnalysisScope scope, int line)
        {
            if (start + 1 >= to || tokens[start + 1] != "(") return null;
            int close = Close(tokens, start + 1, to);
            if (close < 0) return null;
            string type = tokens[start][..tokens[start].IndexOf('\'')].ToLowerInvariant();
            IrExpr? value = null;
            Exception? error = null;
            // A value that does not compile fails when the message is rendered, as it did before.
            try { value = ExpressionCompiler.Compile(string.Join(" ", Enumerable.Range(start + 2, close - start - 2).Select(k => tokens[k])), scope); }
            catch (Exception e) when (e is not SimulationRuntimeException) { error = e; }
            int consumed = close - start + 1;
            bool real = OverloadResolution.IsRealMark(scope, type);
            if (close + 3 < to && tokens[close + 1] == "(" && tokens[close + 3] == ")" && int.TryParse(tokens[close + 2], out int n))
                return new Image(type, real, value, error, n, consumed + 3, Parts(tokens, close + 1, close + 4, scope, line));
            return new Image(type, real, value, error, null, consumed, []);
        }

        public override string Text(EvalContext ctx) => Text(ctx, out _);

        /// <summary>The image now; <paramref name="indexed"/> is false when a written <c>(n)</c> falls outside it.</summary>
        public string Text(EvalContext ctx, out bool indexed)
        {
            if (_error is not null) throw _error;
            // The value packed: a boolean is written by its kind (VHDL's `true`), anything else by its text (v3.2.6 D8).
            var value = _value!.EvaluateArgument(ctx, out _);
            string raw = value.Kind == Ir.IrValueKind.Boolean ? (value.Bool ? "true" : "false") : value.ToString();
            string text = _real ? ValueImage.Real(value.Kind == Ir.IrValueKind.Real ? value.Double : raw) : _type switch
            {
                "time" => PhysicalTime.TryFs(raw, out long fs) ? PhysicalTime.Image(fs) : raw,
                "std_logic" or "std_ulogic" or "bit" or "character" => $"'{raw.Trim('\'')}'",
                "boolean" => raw.ToLowerInvariant(),
                _ => raw,
            };
            // `(n)`: one character of the image (1-based).
            indexed = _index is not int n || (n >= 1 && n <= text.Length);
            return _index is int i && indexed ? text[i - 1].ToString() : text;
        }
    }
}
