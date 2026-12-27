using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Parser.Models;
using Interpreter.Vhdl.Models;

namespace Interpreter.Vhdl.Analysis;

/// <summary>
/// Elaborates the <c>for … generate</c> / <c>if … generate</c> statements of an
/// architecture body that hold component instances or local declarations (G57),
/// as GHDL's elaboration does: one copy of the body per iteration with the
/// parameter replaced by its value, local signals/constants/types and statement
/// labels renamed <c>{label}__{i}__name</c> (moved to the architecture's
/// declarative part), and an <c>if</c> generate kept or dropped by its folded
/// condition. Each iteration therefore gets its own instance copies and signals.
/// A generate with neither (or whose range/condition cannot be folded, or whose
/// parameter is shadowed) is left as written for <see cref="Interpreter.Vhdl.Readers.GenerateBlock"/>.
/// </summary>
internal static class GenerateUnroller
{
    /// <summary>
    /// The unrolled declarative part and body; the local names it added (already prefixed); each scope it made, in order
    /// (v3.3.2 B: a copy of a for or if generate, <c>g__0__</c>, <c>small__</c>, or a block, <c>b__</c>, a scope even when it
    /// declares nothing); and whether every line of the body is still the line it was (<see cref="LinesKept"/>).
    /// </summary>
    /// <param name="LinesKept">
    /// True when no generate was unrolled: the body differs from the original at most by renamed names (a block's), each line
    /// still the source's, so the lines map back to the file (G82).
    /// </param>
    public sealed record Result(string Decl, string Body, List<string> NewLocals, List<ScopeCopy> Copies, bool LinesKept);

    /// <summary>
    /// A scope the elaboration made: a copy of a generate or a block (<paramref name="Block"/>), whose objects are named
    /// <paramref name="Prefix"/><c>name</c>; <paramref name="Names"/> are its declarations in order (where its objects sit).
    /// </summary>
    public sealed record ScopeCopy(string Prefix, bool Block, IReadOnlyList<string> Names);

    private static readonly Regex HeadRe = new(@"(?<label>\b[A-Za-z]\w*)\s*:\s*(?<kind>for|if|case)\b", RegexOptions.IgnoreCase);
    /// <summary>A branch boundary of an if generate (<c>elsif C generate</c>, <c>else generate</c>), outside literals and nesting.</summary>
    private static readonly Regex IfBranchRe = new(@"\b(?:elsif\b(?<cond>[^;]*?)|else\s*)\bgenerate\b", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    /// <summary>An alternative of a case generate: <c>[label :] when choices =&gt;</c>.</summary>
    private static readonly Regex CaseAlternativeRe = new(@"(?:\b[A-Za-z]\w*\s*:\s*)?\bwhen\b(?<choices>[^;]*?)=>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexLimits.Timeout);
    private static readonly Regex GenerateWordRe = new(@"\b(?:end\s+generate|generate)\b", RegexOptions.IgnoreCase);
    private static readonly Regex ForHeaderRe = new(@"^\s*(?<k>\w+)\s+in\s+(?<a>.+?)\s+(?<dir>to|downto)\s+(?<b>.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex StatementLabelRe = new(@"(?:^|;|\bbegin\b|\bgenerate\b)\s*(?<l>[A-Za-z]\w*)\s*:(?!=)", RegexOptions.IgnoreCase | RegexOptions.Multiline, RegexLimits.Timeout);
    private static readonly Regex TypeNameRe = new(@"\b(?:sub)?type\s+(?<n>\w+)\s+is\b", RegexOptions.IgnoreCase);
    private static readonly Regex NestingRe = new(
        @"\b(process|block|function|procedure|generate|begin|end)\b(?:[ \t]+(process|block|function|procedure|generate|if|case|loop|record|units|component)\b)?",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// True when <paramref name="body"/> has to be rewritten to elaborate it: a generate this pass unrolls, or a block, whose
    /// declarations are renamed after it (v3.3.2 C) and which is a scope of the design.
    /// </summary>
    public static bool NeedsUnroll(string body) =>
        Generates(body).Any(g => ShouldUnroll(g) || HasBranches(g)) || BlockHeadRe.IsMatch(VhdlText.MaskStringLiterals(body));

    /// <summary>Unrolls the generates of <paramref name="body"/>; names in ranges and conditions resolve through <paramref name="lookup"/>.</summary>
    public static Result Unroll(string decl, string body, Func<string, string?> lookup)
    {
        var declSb = new StringBuilder(decl);
        var locals = new List<string>();
        var copies = new List<ScopeCopy>();
        // The blocks outside generates first (v3.3.2 C); a generate's are renamed in each of its copies.
        string renamed = RenameBlockLocals(body, locals, copies);
        string unrolled = UnrollRegion(renamed, lookup, declSb, locals, copies);
        return new Result(declSb.ToString(), unrolled, locals, copies, LinesKept: unrolled == renamed);
    }

    /// <summary>One generate statement: its span, label, kind, header, body and the body split at its own <c>begin</c>.</summary>
    private sealed record Generate(int Start, int End, string Label, bool IsFor, string Header, string Inner, bool IsCase = false)
    {
        private (string Decl, string Statements)? _split;
        public (string Decl, string Statements) Split => _split ??= SplitDecl(Inner);
    }

    private static readonly Regex BranchOpenerRe = new(@"^\s*(?:else|elsif)\b", RegexOptions.IgnoreCase);

    /// <summary>The top-level generate statements of <paramref name="text"/>, in order.</summary>
    private static IEnumerable<Generate> Generates(string text)
    {
        string masked = VhdlText.MaskStringLiterals(text);
        int cursor = 0;
        foreach (Match head in HeadRe.Matches(masked))
        {
            if (head.Index < cursor) continue;
            var gen = GenerateWordRe.Match(masked, head.Index + head.Length);
            if (!gen.Success || gen.Value.StartsWith("end", StringComparison.OrdinalIgnoreCase)) continue;
            string header = masked[(head.Index + head.Length)..gen.Index];
            // A labelled loop (`lp: for … loop`) or if statement (`chk: if … then`) is no generate.
            if (header.Contains(';') || Regex.IsMatch(header, @"\b(loop|then)\b", RegexOptions.IgnoreCase)) continue;

            int depth = 1, innerStart = gen.Index + gen.Length;
            var w = gen.NextMatch();
            for (int previous = innerStart; w.Success; previous = w.Index + w.Length, w = w.NextMatch())
            {
                if (w.Value.StartsWith("end", StringComparison.OrdinalIgnoreCase)) depth--;
                // `else generate` / `elsif c generate` continue the same if generate.
                else if (!BranchOpenerRe.IsMatch(masked[Math.Max(previous, masked.LastIndexOf(';', w.Index) + 1)..w.Index])) depth++;
                if (depth == 0) break;
            }
            if (!w.Success) yield break;
            int semi = masked.IndexOf(';', w.Index);
            if (semi < 0) yield break;
            cursor = semi + 1;
            yield return new Generate(head.Index, cursor, head.Groups["label"].Value,
                head.Groups["kind"].Value.Equals("for", StringComparison.OrdinalIgnoreCase),
                text[(head.Index + head.Length)..gen.Index], text[innerStart..w.Index],
                head.Groups["kind"].Value.Equals("case", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static bool ShouldUnroll(Generate g) =>
        VhdlUnitText.HasComponentInstance(g.Inner) || g.Split.Decl.Trim().Length > 0;

    /// <summary>Splits a generate body at its own <c>begin</c> (declarative part, statements).</summary>
    private static (string Decl, string Statements) SplitDecl(string inner)
    {
        string masked = VhdlText.MaskStringLiterals(inner);
        int depth = 0;
        foreach (Match m in NestingRe.Matches(masked))
        {
            string kw = m.Groups[1].Value.ToLowerInvariant();
            if (kw == "begin")
            {
                if (depth == 0) return (inner[..m.Index], inner[(m.Index + m.Length)..]);
            }
            else if (kw == "end")
            {
                string closer = m.Groups[2].Value.ToLowerInvariant();
                if (closer is "" or "process" or "block" or "function" or "procedure" or "generate") depth--;
            }
            else depth++;
        }
        return (string.Empty, inner);
    }

    private static string UnrollRegion(string text, Func<string, string?> lookup, StringBuilder declSb, List<string> locals, List<ScopeCopy> copies)
    {
        var sb = new StringBuilder();
        int cursor = 0;
        foreach (var found in Generates(text))
        {
            var g = found;
            sb.Append(text, cursor, g.Start - cursor);
            cursor = g.End;
            string original = text[g.Start..g.End];
            string? parameter;
            List<long> iterations;
            // A case generate's alternative is a scope of its own only with its own label (GHDL dumps no unlabelled one).
            bool scoped = !g.IsCase;
            if (HasBranches(g))
            {
                // if … elsif … else generate / case … generate (G80): elaborated to the one
                // branch whose condition or choice holds, which is then an if generate.
                if (!TrySelectBranch(g, lookup, out string? branch)) { sb.Append(original); continue; }
                g = g with { Inner = branch ?? string.Empty, IsCase = false };
                (parameter, iterations) = (null, branch is null ? [] : [0]);
            }
            else if (!ShouldUnroll(g) || !TryIterations(g, lookup, out parameter, out iterations))
            {
                sb.Append(original);
                continue;
            }
            var (decl, statements) = g.Split;
            // Renamed per iteration: the local declarations and the statement labels.
            var names = LocalNames(decl).Distinct().ToList();
            var labels = OwnLabels(statements).ToList();
            foreach (var value in iterations)
            {
                string suffix = g.IsFor ? string.Create(CultureInfo.InvariantCulture, $"({value})") : "";
                string prefix = g.IsFor ? $"{g.Label}__{(value < 0 ? "m" + (-value) : value.ToString(CultureInfo.InvariantCulture))}__" : $"{g.Label}__";
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (parameter != null) map[parameter] = value < 0 ? string.Create(CultureInfo.InvariantCulture, $"({value})") : value.ToString(CultureInfo.InvariantCulture);
                foreach (var name in names)
                {
                    map[name] = prefix + name;
                    locals.Add(prefix + name);
                }
                foreach (var label in labels)
                    map.TryAdd(label, prefix + label);

                if (decl.Trim().Length > 0)
                {
                    declSb.AppendLine();
                    declSb.AppendLine(CultureInfo.InvariantCulture, $"  -- ↓ declarations of generate {g.Label}{suffix}");
                    declSb.Append(VhdlUnitText.RenameTokens(decl, map));
                }
                if (scoped) copies.Add(new ScopeCopy(prefix, Block: false, names));
                string copy = RenameBlockLocals(VhdlUnitText.RenameTokens(statements, map), locals, copies);
                sb.AppendLine();
                sb.AppendLine(CultureInfo.InvariantCulture, $"  -- ↓ generate {g.Label}{suffix}");
                sb.Append(UnrollRegion(copy, lookup, declSb, locals, copies));
                sb.AppendLine();
            }
        }
        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static readonly Regex BlockHeadRe = new(@"(?<label>\b[A-Za-z]\w*)\s*:\s*block\b", RegexOptions.IgnoreCase);

    /// <summary>
    /// <paramref name="text"/> (an architecture's statements, or one copy of a generate's, its labels already renamed) with the
    /// declarations and statement labels of each of its blocks renamed after the block, inside the block only (v3.3.2 B, C):
    /// <c>b</c>'s <c>u</c> → <c>b__u</c>, <c>g__0__b</c>'s → <c>g__0__b__u</c>, an instance <c>u1</c> in it → <c>b__u1</c>. Each
    /// block declares objects of its own (LRM 14.5.3), where the flattened text had one object for every block of that name
    /// (two blocks, two instances or two copies of a generate). Nested blocks follow; each block is recorded as a scope, its
    /// renamed declarations as locals.
    /// </summary>
    private static string RenameBlockLocals(string text, List<string> locals, List<ScopeCopy> copies)
    {
        string masked = VhdlText.MaskStringLiterals(text);
        var sb = new StringBuilder();
        int cursor = 0;
        foreach (var block in Blocks(text, masked))
        {
            string label = block.Label.Value, prefix = label + "__";
            var names = LocalNames(text[block.Open..block.Begin]).Distinct().ToList();
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var local in names)
            {
                map[local] = prefix + local;
                locals.Add(prefix + local);
            }
            string statements = text[block.Begin..block.End];
            foreach (var own in OwnLabels(statements)) map.TryAdd(own, prefix + own);
            copies.Add(new ScopeCopy(prefix, Block: true, names));
            sb.Append(text, cursor, block.Open - cursor);
            sb.Append(VhdlUnitText.RenameTokens(text[block.Open..block.Begin], map));
            // A nested block's label is renamed with the rest (`b__inner`): its own pass names its declarations after it.
            sb.Append(RenameBlockLocals(VhdlUnitText.RenameTokens(statements, map), locals, copies));
            sb.Append(text, block.End, block.Close - block.End);
            cursor = block.Close;
        }
        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    /// <summary>A block statement: its label, where its declarative part opens, its own <c>begin</c>, its <c>end</c> and past its <c>;</c>.</summary>
    private sealed record BlockSpanInfo(Group Label, int Open, int Begin, int End, int Close);

    /// <summary>The blocks of <paramref name="text"/> outside generates and other blocks, in order (<paramref name="masked"/>: its literals masked).</summary>
    private static List<BlockSpanInfo> Blocks(string text, string masked)
    {
        var generates = Generates(text).ToList();
        var blocks = new List<BlockSpanInfo>();
        int cursor = 0;
        foreach (Match head in BlockHeadRe.Matches(masked))
        {
            if (head.Index < cursor || generates.Any(g => head.Index > g.Start && head.Index < g.End)) continue;
            int open = head.Index + head.Length;
            if (BlockSpan(masked, open) is not var (begin, end)) continue;
            int semi = masked.IndexOf(';', end);
            int close = semi < 0 ? end : semi + 1;
            blocks.Add(new BlockSpanInfo(head.Groups["label"], open, begin, end, close));
            cursor = close;
        }
        return blocks;
    }

    /// <summary>
    /// The block opened just before <paramref name="from"/> in <paramref name="masked"/>: where its own <c>begin</c> starts and
    /// where its <c>end block</c> starts; null when the text does not close it.
    /// </summary>
    private static (int Begin, int End)? BlockSpan(string masked, int from)
    {
        int depth = 0, begin = -1;
        for (var m = NestingRe.Match(masked, from); m.Success; m = m.NextMatch())
        {
            string kw = m.Groups[1].Value.ToLowerInvariant(), closer = m.Groups[2].Value.ToLowerInvariant();
            if (kw == "begin") { if (depth == 0 && begin < 0) begin = m.Index; }
            else if (kw == "end")
            {
                if (closer is "" or "process" or "block" or "function" or "procedure" or "generate")
                {
                    if (depth == 0) return begin < 0 || closer is not ("block" or "") ? null : (begin, m.Index);
                    depth--;
                }
            }
            else depth++;
        }
        return null;
    }

    /// <summary>The names <paramref name="decl"/> declares: objects, aliases, subprograms and types.</summary>
    private static IEnumerable<string> LocalNames(string decl) =>
        VhdlUnitText.DeclaredNames(decl).Concat(TypeNameRe.Matches(decl).Select(m => m.Groups["n"].Value.ToLowerInvariant()));

    /// <summary>
    /// Statement labels of <paramref name="statements"/> outside nested generate and block
    /// bodies (a nested generate's or block's own label is included; the labels inside it are
    /// renamed when that generate is unrolled or that block renamed).
    /// </summary>
    private static IEnumerable<string> OwnLabels(string statements)
    {
        string masked = VhdlText.MaskStringLiterals(statements);
        var nested = Generates(statements).Select(g => (g.Start, g.End))
            .Concat(Blocks(statements, masked).Select(b => (Start: b.Label.Index, End: b.Close))).ToList();
        foreach (Match lm in StatementLabelRe.Matches(masked))
        {
            int at = lm.Groups["l"].Index;
            if (!nested.Any(n => at > n.Start && at < n.End)) yield return lm.Groups["l"].Value;
        }
    }

    /// <summary>True for a case generate, or an if generate with <c>elsif</c>/<c>else</c> branches.</summary>
    private static bool HasBranches(Generate g) =>
        g.IsCase || !g.IsFor && TopLevel(IfBranchRe, g.Inner).Any();

    /// <summary>Matches of <paramref name="re"/> in <paramref name="inner"/> outside its nested generates.</summary>
    private static IEnumerable<Match> TopLevel(Regex re, string inner)
    {
        var nested = Generates(inner).ToList();
        return re.Matches(VhdlText.MaskStringLiterals(inner)).Where(m => !nested.Any(n => m.Index >= n.Start && m.Index < n.End));
    }

    /// <summary>
    /// The statements of the branch an if/case generate elaborates to (null when no
    /// condition holds and there is no <c>else</c>/<c>others</c>); false when a
    /// condition or the case expression cannot be folded.
    /// </summary>
    private static bool TrySelectBranch(Generate g, Func<string, string?> lookup, out string? branch)
    {
        branch = null;
        if (g.IsCase)
        {
            if (!StaticExpression.TryEvaluate(g.Header, lookup, out long selector)) return false;
            var alternatives = TopLevel(CaseAlternativeRe, g.Inner).ToList();
            for (int i = 0; i < alternatives.Count; i++)
            {
                int start = alternatives[i].Index + alternatives[i].Length;
                int end = i + 1 < alternatives.Count ? alternatives[i + 1].Index : g.Inner.Length;
                foreach (var choice in alternatives[i].Groups["choices"].Value.Split('|'))
                {
                    string c = choice.Trim();
                    long v = 0;
                    bool others = c.Equals("others", StringComparison.OrdinalIgnoreCase);
                    if (!others && !StaticExpression.TryEvaluate(c, lookup, out v)) return false;
                    if (others || v == selector) { branch = g.Inner[start..end]; return true; }
                }
            }
            return true;
        }
        var boundaries = TopLevel(IfBranchRe, g.Inner).ToList();
        string? condition = g.Header;
        for (int i = 0; i <= boundaries.Count; i++)
        {
            int start = i == 0 ? 0 : boundaries[i - 1].Index + boundaries[i - 1].Length;
            int end = i < boundaries.Count ? boundaries[i].Index : g.Inner.Length;
            bool holds = true;
            if (condition is not null)
            {
                if (!StaticExpression.TryEvaluate(condition, lookup, out long c)) return false;
                holds = c != 0;
            }
            if (holds) { branch = g.Inner[start..end]; return true; }
            condition = i < boundaries.Count && boundaries[i].Groups["cond"].Success ? boundaries[i].Groups["cond"].Value : null;
        }
        return true;
    }

    /// <summary>
    /// The parameter values of a for generate (range order), or one/zero
    /// iterations of an if generate; false when the range or condition cannot be
    /// folded, the if generate has <c>elsif</c>/<c>else</c> branches, or the
    /// parameter is shadowed inside the body.
    /// </summary>
    private static bool TryIterations(Generate g, Func<string, string?> lookup, out string? parameter, out List<long> values)
    {
        values = [];
        parameter = null;
        if (!g.IsFor)
        {
            if (!StaticExpression.TryEvaluate(g.Header, lookup, out long cond)) return false;
            if (cond != 0) values.Add(0);
            return true;
        }
        var h = ForHeaderRe.Match(g.Header);
        if (!h.Success) return false;
        string k = parameter = h.Groups["k"].Value;
        if (Regex.IsMatch(g.Inner, $@"\bfor\s+{Regex.Escape(k)}\s+in\b|\b(?:signal|constant|variable)\s+{Regex.Escape(k)}\b", RegexOptions.IgnoreCase))
            return false;
        if (!StaticExpression.TryEvaluate(h.Groups["a"].Value, lookup, out long a)
            || !StaticExpression.TryEvaluate(h.Groups["b"].Value, lookup, out long b))
            return false;
        bool down = h.Groups["dir"].Value.Equals("downto", StringComparison.OrdinalIgnoreCase);
        if (Math.Abs(b - a) > 4096) return false;
        for (long i = a; down ? i >= b : i <= b; i += down ? -1 : 1) values.Add(i);
        return true;
    }
}
