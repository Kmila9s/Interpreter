using System.Text.RegularExpressions;
using Interpreter.Interfaces;
using Interpreter.Models;
using Interpreter.Repositories;
using Interpreter.Ir;
using Parser.Models;

namespace Interpreter.Services;

/// <summary>
/// Signal attribute types supported by the interpreter.
/// </summary>
public enum SignalAttributeType
{
    /// <summary>No signal attribute.</summary>
    None,
    /// <summary>'event attribute: true when the signal changed in the current delta cycle.</summary>
    Event,
    /// <summary>'last_value attribute: the signal's value before its most recent transition.</summary>
    LastValue,
    /// <summary>'stable attribute: true when the signal has not changed.</summary>
    Stable,
    /// <summary>'active attribute: true when a transaction occurred on the signal.</summary>
    Active
}

/// <summary>
/// A VHDL assignment (signal <c>&lt;=</c> or variable <c>:=</c>): its target
/// (<see cref="Target"/>/<see cref="AggregateTarget"/>), its waveform (delays) and its
/// value expression, compiled once into <see cref="Expr"/> (<see cref="ExpressionCompiler"/>).
/// Text without an assignment operator compiles as a plain expression whose result goes to a
/// scratch <see cref="Result"/>; conditions use <see cref="IrExpr"/> directly.
/// </summary>
public class Operation : IOperation, IConcurrentStatement, IAssignment {
    /// <summary>
    /// Gets the result of the operation.
    /// </summary>
    public Variable Result { get; private set; } = new();

    /// <summary>The compiled value expression (an assignment's right-hand side, or the condition).</summary>
    public IrExpr Expr { get; }

    /// <summary>The value expression's operands and operators in postfix order.</summary>
    public object[] Items => Expr.Postfix;

    /// <summary>
    /// Gets the variables of the operation.
    /// </summary>
    public HashSet<Variable> Variables { get; private set; }



    private string _rawData = string.Empty;

    // The target and the value as written, split once at the assignment operator.
    private readonly string _lhs, _rhs;

    /// <summary>
    /// Gets the raw data string of the operation for debugging.
    /// </summary>
    public string RawData => _rawData;

    /// <summary>
    /// Phase B+ Deep AST (2026-05-19): 1-based source-line number captured
    /// at parse time. Zero means "unknown" (synthetic operations, legacy
    /// construction paths). Plumbed through <see cref="Assign"/>
    /// into the <c>SignalScheduler</c> so each signal transition carries
    /// the line of the statement that caused it — used by the live replay
    /// to highlight only the firing branch, not every assignment to the
    /// signal across the source file.
    /// </summary>
    public int SourceLine { get; set; }

    /// <summary>
    /// A form of this assignment GHDL rejects that Kmila executes as <paramref name="executedAs"/>
    /// (rule 26, v3.2.5 I): a notice at its line and target, an error for the strict validator.
    /// </summary>
    private void Conformance(string ghdl, string executedAs) =>
        SkipDiagnosticLog.Instance.AddConformance("GHDL-ASSIGN", Result?.Name ?? string.Empty, ghdl, executedAs, SourceLine);

    /// <summary>
    /// The assignment's target (<see cref="Result"/> plus the index or range
    /// written, if any); null when this operation is a condition, not an
    /// assignment to a declared object.
    /// </summary>
    public AssignmentTarget? Target { get; private set; }

    /// <summary>
    /// The delay mechanism and waveform of a signal assignment
    /// (<c>y &lt;= transport a after 2 ns, b after 5 ns</c>); null for variable
    /// assignments and conditions. This operation evaluates the first element's
    /// value; <see cref="WaveformValues"/> evaluates the others and the delays.
    /// </summary>
    public Waveform? Waveform { get; private set; }

    /// <summary>The value expressions of the waveform elements after the first.</summary>
    private List<IrExpr>? _laterElements;

    /// <summary>
    /// The waveform to schedule, given the first element's value
    /// <paramref name="first"/>: every element with its delay evaluated now.
    /// </summary>
    public IReadOnlyList<WaveformElement> WaveformValues(object first)
    {
        if (Waveform is not { } w) return [new WaveformElement(first, 0)];
        if (w.IsPlain) return [new WaveformElement(first, 0)];
        var result = new WaveformElement[w.Elements.Count];
        result[0] = new(first, w.ElementDelayFs(0, SourceLine));
        for (int i = 1; i < result.Length; i++)
            result[i] = new(_laterElements![i - 1].Evaluate(), w.ElementDelayFs(i, SourceLine));
        return result;
    }

    /// <summary>The pulse-rejection limit in fs (negative = the first delay).</summary>
    public long RejectFs => Waveform?.RejectFs(SourceLine) ?? -1;

    /// <summary>
    /// True for variable assignments (<c>:=</c>) inside a process body.
    /// VHDL variable semantics require immediate update visible to the
    /// next statement (within the same delta cycle), unlike signal
    /// assignments (<c>&lt;=</c>) which are scheduled to a later delta.
    /// <see cref="Assign"/> writes the result at once when this is true rather
    /// than queuing it through the scheduler. Bug #14 follow-up.
    /// </summary>
    public bool IsVariableAssignment { get; private set; }

    /// <summary>The aggregate target of <c>(a, b) &lt;= value</c> (G55); null for any other assignment.</summary>
    public AggregateTarget? AggregateTarget { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="Operation"/> class.
    /// </summary>
    /// <param name="RawData">The raw data of the operation.</param>
    /// <param name="Variables">The variables of the operation.</param>
    /// <param name="sourceLine">Optional 1-based source line; 0 = unknown.</param>
    /// <param name="validate">
    /// Check the assignment as GHDL does at analysis (no write to an input port, type and width of
    /// the target): the statement readers pass true; a branch built while running
    /// (<see cref="Repositories.BranchTarget{T}"/>) and tests that build an operation by hand do not.
    /// </param>
    public Operation(string RawData, HashSet<Variable> Variables, int sourceLine = 0, bool validate = false)
    {
        SourceLine = sourceLine;
        this.Variables = Variables;
        _rawData = RawData;

        // v3.2.4 I: an Operation is an assignment with a target, split at its first top-level
        // `<=`/`:=` (`y <= a <= b` assigns a comparison; `v := a <= b` too). A condition or a value
        // is compiled by ExpressionCompiler, never built as an Operation.
        var (lhs, assignOp, rhs) = SplitAssignment(RawData) ?? throw new ArgumentException(
            $"internal: '{RawData}' (line {sourceLine}) is not an assignment; an Operation needs a target " +
            "(a condition or a value is compiled by ExpressionCompiler)", nameof(RawData));
        _lhs = lhs;
        _rhs = rhs;
        IsVariableAssignment = assignOp == ":=";
        AggregateTarget = AggregateTarget.TryParse(lhs, this.Variables, SourceLine);
        Target = AggregateTarget is null ? AssignmentTarget.Resolve(lhs, this.Variables) : null;
        if (Target?.Path.FieldError is { } fieldError)
            throw new Parser.Models.ParserException(fieldError, SourceLine, 0, lhs);
        string targetName = lhs[..^TargetSelectors(lhs).Length].Trim();
        Result = Target?.Base ?? AggregateTarget?.Elements[0].Base
            ?? throw new Parser.Models.ParserException($"no declaration for \"{targetName}\" (the target of '{RawData.Trim()}')", SourceLine, 0, targetName);
        RawData = rhs;
        if (!IsVariableAssignment)
        {
            Waveform = Models.Waveform.Parse(RawData, this.Variables, SourceLine);
            RawData = Waveform.FirstValue;
            if (Waveform.Elements.Count > 1)
                _laterElements = [.. Waveform.Elements.Skip(1).Select(e => ExpressionCompiler.Compile(e.Value, this.Variables, SourceLine,
                    AggregateTarget is not null ? null : Target?.Path.StaticShape ?? Result))];
        }
        // v1.18.0 (P4/C8): a signal assignment whose target is an input port is
        // illegal — GHDL: `port "X" can't be assigned`.
        if (validate)
        {
            foreach (var written in WrittenObjects)
                if (written is { IsPort: true, PortType: Constants.PortType.IN })
                {
                    // Rule 26: the design drives the port like a buffer/inout, resolved with the outside stimulus.
                    Conformance($"port \"{written.Name}\" can't be assigned (it is an input)",
                        $"drives \"{written.Name}\" from inside the design like an inout port (resolved with the outside stimulus)");
                    written.PortType = Constants.PortType.INOUT;
                }
        }

        // The value (or condition) expression, compiled once; an untyped aggregate takes the target's shape.
        var compiler = new ExpressionCompiler(RawData, Variables, SourceLine,
            shape: AggregateTarget is not null ? null : Target?.Path.StaticShape ?? Result);
        Expr = compiler.Compile();

        // v1.19.0 (P4/C4+C5): type/width validation of the target.
        if (validate)
        {
            if (AggregateTarget is null)
            {
                ValidatePartialTarget();
                ValidateAssignmentTypeWidth();
            }
            else ValidateAggregateTargetWidth();
        }
    }


    /// <summary>
    /// Evaluates the expression (assignment right-hand side or condition)
    /// against its operands' current values and returns the result without
    /// writing anything. Shared by <see cref="Execute"/> and <see cref="Assign"/>.
    /// </summary>
    public object Evaluate() => EvaluateResult().Value!;

    /// <summary><see cref="Evaluate"/> with the result's type, width and type mark.</summary>
    public Variable EvaluateResult() => Expr.EvaluateResult(Result?.Name);




    /// <summary>The target must be writable: VHDL forbids assigning an input port.</summary>
    internal void EnsureWritable()
    {
        if (Result is { IsPort: true, PortType: Constants.PortType.IN })
            throw new InvalidOperationException($"Input ports are not eligible for assignments: {Result.Name}");
    }

    /// <summary>
    /// Evaluates and writes the value — the one write path of an assignment: whole or part
    /// target, waveform with its delay mechanism through <paramref name="scheduler"/>'s drivers,
    /// or immediate variable (<c>:=</c>) semantics; without a scheduler, immediate.
    /// </summary>
    public void Assign(SignalScheduler? scheduler)
    {
        if (scheduler is null) { Execute(); return; }
        EnsureWritable();
        object computedValue = Evaluate();
        if (IsVariableAssignment)
        {
            if (AggregateTarget is { } va) va.Assign(scheduler, computedValue, SourceLine, immediate: true);
            else if (Target is { } vt) vt.Assign(scheduler, computedValue, SourceLine, immediate: true);
            else throw new InvalidOperationException($"internal: variable assignment without a target at Line {SourceLine}");
            return;
        }
        var waveform = WaveformValues(computedValue);
        var mechanism = Waveform?.Mechanism ?? DelayMechanism.Inertial;
        if (AggregateTarget is { } aggregate)
            aggregate.Schedule(scheduler, waveform, SourceLine, mechanism, RejectFs);
        else if (Target is { } target)
            target.Schedule(scheduler, waveform, SourceLine, mechanism, RejectFs);
        else
            throw new InvalidOperationException($"signal assignment without a target at Line {SourceLine}");
    }

    /// <summary>
    /// Evaluates and writes the result immediately (function bodies and condition
    /// evaluation). A part target writes only its part.
    /// </summary>
    public object Execute()
    {
        EnsureWritable();
        var value = Evaluate();
        if (AggregateTarget is { } aggregate) aggregate.Assign(null, value, SourceLine, immediate: true);
        else if (Target is { IsPartial: true } part) part.Assign(null, value, SourceLine, immediate: true);
        else Result.Value = value;
        return Result;
    }

    /// <summary>
    /// Executes the operation.
    /// </summary>
    /// <param name="Items">The items of the operation.</param>
    /// <param name="CurrentIndex">The current index of the operation.</param>
    /// <returns>The result of the operation.</returns>
    public object Execute(object[] Items, int CurrentIndex = 0) => throw new NotImplementedException();

    /// <summary>
    /// Executes the operation.
    /// </summary>
    /// <param name="leftSideOperator">The left side operator of the operation.</param>
    /// <param name="rightSideOperator">The right side operator of the operation.</param>
    /// <returns>The result of the operation.</returns>
    public object Execute(Variable leftSideOperator, Variable rightSideOperator) => throw new NotImplementedException();
    

    /// <inheritdoc/>
    public IEnumerable<string> ReadTexts => [TargetSelectors(_lhs), _rhs];

    /// <summary>The target as written (the text before the assignment operator).</summary>
    internal string TargetText => _lhs;

    /// <summary>
    /// The target, operator and value of an assignment, split at its first <c>&lt;=</c> or
    /// <c>:=</c> outside parentheses and literals; null when there is none.
    /// </summary>
    internal static (string Lhs, string Op, string Rhs)? SplitAssignment(string statement)
    {
        int signal = VhdlText.TopLevelSplit(statement, "<=") is { Count: > 1 } s ? s[0].Length : -1;
        int variable = VhdlText.TopLevelSplit(statement, ":=") is { Count: > 1 } v ? v[0].Length : -1;
        int at = signal < 0 ? variable : variable < 0 ? signal : Math.Min(signal, variable);
        if (at < 0) return null;
        return (statement[..at].Trim(), statement.Substring(at, 2), statement[(at + 2)..].Trim());
    }

    /// <summary>
    /// The selectors of an assignment target <paramref name="lhs"/> (<c>(addr)</c> of
    /// <c>mem(addr)</c>): read by the statement, unlike the target's name. Empty for an aggregate target.
    /// </summary>
    internal static string TargetSelectors(string lhs)
    {
        lhs = lhs.Trim();
        if (lhs.StartsWith('(')) return string.Empty;
        int end = 0;
        while (end < lhs.Length && (char.IsLetterOrDigit(lhs[end]) || lhs[end] == '_')) end++;
        return lhs[end..];
    }

    /// <summary>The assignment's right-hand side as written (waveform included), split once by the constructor.</summary>
    private string RawRhs => _rhs;


    /// <summary>
    /// The objects this assignment writes: the target's object, every element of an
    /// aggregate target, or nothing for a condition.
    /// </summary>
    public IEnumerable<Variable> WrittenObjects =>
        AggregateTarget is { } aggregate ? aggregate.Elements.Select(e => e.Base) : [Result];

    /// <summary>
    /// G55: an aggregate target takes a value of exactly its total width when
    /// both widths are certain (GHDL rejects the mismatch at analysis).
    /// </summary>
    private void ValidateAggregateTargetWidth()
    {
        if (AggregateTarget?.StaticWidth(Variables) is int targetWidth
            && ExpressionWidthInference.TryComputeWidth(RawRhs, Variables) is int w && w != targetWidth)
            Conformance($"width mismatch: {targetWidth}-bit aggregate target assigned a {w}-bit value", "aligns the value to the right (truncated on the left or extended with '0')");
    }

    /// <summary>
    /// G17/G49 (v3.1.1): a part target with literal indices must lie inside
    /// its object, and a range target takes a value of exactly its width
    /// when that width is certain (as GHDL checks).
    /// </summary>
    private void ValidatePartialTarget()
    {
        if (Target is not { IsPartial: true, StaticIndices: { } idx } || Result.Size <= 0) return;
        // A local whose range each call computes (`result (7 downto 0)` of float_pkg's normalize, G143): its
        // range is known only at the call, not from its shape at analysis.
        if (Result.CallRange is not null) return;
        if (VectorIndexing.Range(Result, idx.Left, idx.Right, Result.Size) == null)
        {
            Conformance(idx.Left == idx.Right
                ? $"index {idx.Left} out of range of \"{Result.Name}\""
                : $"range {idx.Left}..{idx.Right} out of range of \"{Result.Name}\"", "drops this write (those bits do not exist)");
            return;
        }
        if (idx.Left == idx.Right || Result.ElementSize > 1) return;

        int targetWidth = VectorIndexing.RangeWidth(Result, idx.Left, idx.Right);
        if (ExpressionWidthInference.TryComputeWidth(RawRhs, Variables) is int w && w != targetWidth)
            Conformance($"width mismatch: {targetWidth}-bit slice of \"{Result.Name}\" assigned a {w}-bit value", "aligns the value to the right (truncated on the left or extended with '0')");
    }

    /// <summary>
    /// v1.17.0 (P3): build a usable <see cref="Variable"/> from a package
    /// constant resolved out of <see cref="PackageRegistry"/>. The scanner
    /// registration path stores a constant's <c>Value</c> but leaves
    /// <c>Type = UNKNOWN</c>; infer a concrete datatype/size from the value so
    /// downstream <see cref="Operator"/> evaluation treats it like a real
    /// signal — an integer literal becomes INTEGER, a bit pattern like "00001"
    /// becomes a STD_LOGIC_VECTOR sized to its length — instead of silently
    /// collapsing to the old 8-bit "00000000" stub. An already-typed constant
    /// is copied through unchanged.
    /// </summary>
    /// <summary>
    /// v1.19.0 (P4): reject a single-atom assignment whose RHS type or width
    /// cannot match the LHS target — C4 (std_logic vs std_logic_vector) and C5
    /// (vector width mismatch), matching GHDL. Deliberately conservative: it
    /// fires only when the RHS is ONE lone literal or whole-signal reference,
    /// because the type/width of a general RHS expression (concatenation,
    /// conversions, <c>others =&gt;</c>, slices, function results) is not known
    /// until evaluation, and those constructs are pervasive in valid designs.
    /// </summary>
    private void ValidateAssignmentTypeWidth()
    {
        // LHS must be a real, whole declared target (not a stub, not a part target — checked by
        // ValidatePartialTarget — and not undetermined).
        if (Result.IsStub || Target is { IsPartial: true }) return;
        var lhsType = Result.Type;
        if (lhsType == Constants.DATATYPES.UNKNOWN) return;

        static bool IsScalar(Constants.DATATYPES t) =>
            t == Constants.DATATYPES.STD_LOGIC || t == Constants.DATATYPES.BIT;
        static bool IsVector(Constants.DATATYPES t) =>
            t == Constants.DATATYPES.STD_LOGIC_VECTOR;

        bool lhsScalar = IsScalar(lhsType), lhsVector = IsVector(lhsType);
        // Only std_logic / std_logic_vector targets are checked; INTEGER/NATURAL/
        // BOOLEAN etc. coerce legitimately and are left alone.
        if (!(lhsScalar || lhsVector)) return;

        // The raw source RHS (after the assignment operator). The engine re-joins
        // tokens with spaces, e.g. `a ( 22 downto 0 )`. Shared by the single-atom
        // char-literal reclassification and the expression-width path below.
        string rawRhs = RawRhs;

        // ---- Single-atom RHS (one Variable; existing behaviour, unchanged) ----
        if (Items.Length == 1 && Items[0] is Variable rhs)
        {
            if (rhs.IsStub || rhs.Type == Constants.DATATYPES.UNKNOWN) return;
            if (rhs.HasPlaceholderType) return;
            string rhsVal = rhs.Value?.ToString() ?? string.Empty;
            if (rhsVal.StartsWith("(others", StringComparison.OrdinalIgnoreCase)) return; // aggregate → width = LHS by construction

            bool rhsScalar = IsScalar(rhs.Type), rhsVector = IsVector(rhs.Type);

            // A SINGLE-quoted character literal ('0','1','X','W','L','H','Z','U','-')
            // is ALWAYS a scalar std_logic value. Kmila's datatype finder mislabels
            // 'X'/'W'/'L'/'H' as a vector, which would false-reject a legal `y <= 'X'`.
            // A DOUBLE-quoted `"0"` is a 1-bit vector and is deliberately NOT matched.
            if (rhs.Name.StartsWith("Literal-", StringComparison.Ordinal)
                && rawRhs.Length == 3 && rawRhs[0] == '\'' && rawRhs[^1] == '\'')
            {
                rhsScalar = true;
                rhsVector = false;
            }

            if (!(rhsScalar || rhsVector)) return;

            // C4 — scalar vs vector type mismatch.
            if ((lhsScalar && rhsVector) || (lhsVector && rhsScalar))
            {
                string lhsClass = lhsScalar ? "std_logic" : "std_logic_vector";
                string rhsClass = rhsScalar ? "std_logic" : "std_logic_vector";
                Conformance($"type mismatch: cannot assign a {rhsClass} value to {lhsClass} signal \"{Result.Name}\"",
                    lhsScalar ? "keeps the value's rightmost (least significant) bit" : "extends the bit with '0' to the vector's width");
                return;
            }

            // C5 — width mismatch. Only on RELIABLE widths (HasDeclaredRange LHS,
            // and a pure-binary literal or declared-range signal RHS).
            if (lhsVector && rhsVector && Result.HasDeclaredRange && Result.Size > 0)
            {
                int lhsW = Result.Size;
                int? rhsW = null;
                if (rhs.Name.StartsWith("Literal-", StringComparison.Ordinal))
                {
                    string bits = rhsVal.Replace("\"", string.Empty).Replace("'", string.Empty);
                    if (bits.Length > 0 &&
                        bits.All(c => "01UXZWLH-".IndexOf(char.ToUpperInvariant(c)) >= 0))
                        rhsW = bits.Length;
                }
                else if (rhs.HasDeclaredRange && rhs.Size > 0)
                {
                    rhsW = rhs.Size;
                }

                // Fallback for a based literal (x"…"/o"…"/b"…") whose stored value
                // isn't a pure-binary string: its length IS certain. (v1.27.0)
                rhsW ??= ExpressionWidthInference.TryComputeWidth(rawRhs, Variables);

                if (rhsW is int w && lhsW != w)
                    Conformance($"width mismatch: {lhsW}-bit signal \"{Result.Name}\" assigned a {w}-bit value", "aligns the value to the right (truncated on the left or extended with '0')");
            }
            return;
        }

        // ---- Expression RHS (v1.26.0): conservative certain-width inference ----
        // Everything here is purely additive; it only fires when the width/type is
        // provably certain, so it never false-rejects an expression Kmila can't size.

        // C4 — a concatenation is always an array, so it is illegal into a scalar target.
        if (lhsScalar && ExpressionWidthInference.HasTopLevelConcat(rawRhs))
        {
            Conformance($"type mismatch: cannot assign a std_logic_vector value to std_logic signal \"{Result.Name}\"", "keeps the value's rightmost (least significant) bit");
            return;
        }

        // C5 — compare a fully-certain RHS width against a RELIABLE LHS width.
        if (lhsVector && Result.HasDeclaredRange && Result.Size > 0)
        {
            int? exprW = ExpressionWidthInference.TryComputeWidth(rawRhs, Variables);
            if (exprW is int ew && ew != Result.Size)
                Conformance($"width mismatch: {Result.Size}-bit signal \"{Result.Name}\" assigned a {ew}-bit value", "aligns the value to the right (truncated on the left or extended with '0')");
        }
    }

}