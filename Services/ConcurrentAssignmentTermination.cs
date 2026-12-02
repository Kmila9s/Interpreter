using System;
using System.Collections.Generic;
using Parser.Models;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Services;

/// <summary>
/// Shared detector for the C11 check — an assignment whose RHS ran past a missing
/// ';' into the next statement. Centralises the single false-positive-sensitive
/// decision so the tricky conditional-context logic lives in exactly one auditable
/// place; since v3.2.5 I (rule 26) it also says where the next statement starts, so
/// the reader ends the assignment there and runs both statements.
/// </summary>
internal static class ConcurrentAssignmentTermination
{
    /// <summary>
    /// Operator keywords that the tokenizer may classify as <c>IDENTIFIERS</c>
    /// rather than <c>KEYWORDS</c> — notably <c>mod</c>, which is absent from the
    /// keyword regex. A token with one of these values is an operator, never an
    /// operand, so it must not satisfy the operand test below. (The rest are
    /// already typed <c>KEYWORDS</c>; they are listed for belt-and-suspenders.)
    /// </summary>
    private static readonly HashSet<string> OperatorKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "or", "not", "nand", "nor", "xor", "xnor",
        "mod", "rem", "abs", "sll", "srl", "sla", "sra", "rol", "ror",
    };

    /// <summary>Result of <see cref="StrayTargetStart"/> when the operator is not stray.</summary>
    public const int NotStray = -1;

    /// <summary>
    /// When <paramref name="cur"/> is a stray assignment operator at the top level of a
    /// right-hand side — the ';' terminating the assignment is missing and the next
    /// statement has already begun — the index in <paramref name="history"/> where that
    /// next statement (its target) starts; otherwise <see cref="NotStray"/>. For a ':='
    /// whose target cannot be told apart the index is <c>history.Count</c> (the next
    /// statement starts at the operator itself).
    /// </summary>
    /// <param name="cur">The token under inspection.</param>
    /// <param name="parenDepth">Current parenthesis nesting (0 = top level).</param>
    /// <param name="history">The RHS tokens emitted BEFORE <paramref name="cur"/>, in order.</param>
    public static int StrayTargetStart(Token cur, int parenDepth, IReadOnlyList<Token> history)
    {
        if (parenDepth != 0) return NotStray;

        // ':=' is never valid inside an expression → always a missing ';' (the next
        // statement is a variable assignment); its target is found the same way.
        if (cur.Value == ":=") return TargetStart(history, requireOperandBefore: false) ?? history.Count;
        if (cur.Value != "<=") return NotStray;

        // A '<=' is normally a relational comparison — in a when…else condition and in a
        // value too (`y <= a <= b` assigns a boolean, v3.2.4 I). It is the next statement ONLY when it reads as
        // `<operand> <target> <=` — two operands with no operator between them,
        // which is never valid in a boolean condition.
        return TargetStart(history, requireOperandBefore: true) ?? NotStray;
    }

    /// <summary>
    /// Index of the target that ends <paramref name="history"/> — a plain identifier
    /// (<c>z</c>) or an indexed/sliced name (<c>z(0)</c>, whose last token is ')') — or
    /// null when it does not end with one. With <paramref name="requireOperandBefore"/>
    /// the token before the target must end an operand (two operands side by side).
    /// </summary>
    private static int? TargetStart(IReadOnlyList<Token> history, bool requireOperandBefore)
    {
        if (history is null || history.Count == 0) return null;

        Token last = history[^1];
        Token target;
        int precedingIdx;

        if (last.Type == IDENTIFIERS)
        {
            target = last;
            precedingIdx = history.Count - 2;
        }
        else if (last.Value == ")")
        {
            // Walk back to the matching '(' then the identifier before it (the base
            // target name), so an indexed/sliced next-target `z(0) <=` is seen.
            int depth = 0, i = history.Count - 1;
            for (; i >= 0; i--)
            {
                if (history[i].Value == ")") depth++;
                else if (history[i].Value == "(") { depth--; if (depth == 0) break; }
            }
            if (i - 1 < 0 || history[i - 1].Type != IDENTIFIERS) return null;
            target = history[i - 1];
            precedingIdx = i - 2;
        }
        else
        {
            return null;
        }

        // Target must be a plain identifier that isn't an operator keyword leaking
        // in as IDENTIFIERS (mod). Time units / attributes are other types already.
        if (OperatorKeywords.Contains(target.Value)) return null;
        int start = precedingIdx + 1;
        if (!requireOperandBefore) return start;

        // The token before the target must END an operand (identifier, literal,
        // qualified name, or a closing ')'), and not be an operator keyword — so a
        // comparison like `a and cnt <= max` (preceding = `and`, KEYWORDS) and the
        // condition's first operand (preceding = `when`) are never flagged.
        if (precedingIdx < 0) return null;
        Token preceding = history[precedingIdx];
        bool precedingIsOperand =
            preceding.Type == IDENTIFIERS ||
            preceding.Type == LITERALS ||
            preceding.Type == QUALIFIED_IDENTIFIERS ||
            preceding.Value == ")";
        if (!precedingIsOperand) return null;
        if (OperatorKeywords.Contains(preceding.Value)) return null;

        return start;
    }
}
