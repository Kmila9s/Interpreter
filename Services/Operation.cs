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

    /// <summary>A validation error about this operation's target, located at its line and name.</summary>
    private Parser.Models.ValidationException ResultError(string message) =>
        new(message, SourceLine, 0, Result?.Name);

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
    public Operation(string RawData, HashSet<Variable> Variables, int sourceLine = 0, bool isAssignmentStatement = false)
    {
        SourceLine = sourceLine;
        this.Variables = Variables;
        _rawData = RawData;

        // v0.16.1: Support both signal assignment (<=) and variable assignment (:=)
        bool isSignalAssignment = RawData.Contains("<=");
        bool isVariableAssignment = RawData.Contains(":=");
        IsVariableAssignment = isVariableAssignment && !isSignalAssignment;

        if (isSignalAssignment || isVariableAssignment)
        {
            // Determine which operator to use for splitting
            string assignOp = isSignalAssignment ? "<=" : ":=";
            var splitted = RawData.Trim().Split(assignOp);

            if (splitted.Length >= 2)
            {
                string varName = splitted[0].Trim();
                AggregateTarget = AggregateTarget.TryParse(varName, this.Variables, SourceLine);
                Target = AggregateTarget is null ? AssignmentTarget.Resolve(varName, this.Variables) : null;
                if (Target?.Path.FieldError is { } fieldError)
                    throw new Parser.Models.ParserException(fieldError, SourceLine, 0, varName);
                var foundVar = Target?.Base ?? AggregateTarget?.Elements[0].Base;

                if (foundVar is null)
                {
                    if (isSignalAssignment)
                    {
                        // The <= might be a comparison operator, not assignment
                        // Create a temporary result variable for condition
                        Result = new Variable("ConditionResult", "false", Constants.DATATYPES.BOOLEAN);
                        Result.PortType = Constants.PortType.OUT;
                    }
                    else
                    {
                        // For := with unknown variable, create a temporary variable
                        // This handles local variables in procedures/processes
                        Result = new Variable(varName, "0", Constants.DATATYPES.STD_LOGIC_VECTOR);
                        Result.PortType = Constants.PortType.OUT;
                        RawData = splitted[1].Trim();
                    }
                }
                else
                {
                    Result = foundVar;
                    RawData = splitted[1].Trim();
                    if (isSignalAssignment)
                    {
                        Waveform = Models.Waveform.Parse(RawData, this.Variables);
                        RawData = Waveform.FirstValue;
                        if (Waveform.Elements.Count > 1)
                            _laterElements = [.. Waveform.Elements.Skip(1).Select(e => ExpressionCompiler.Compile(e.Value, this.Variables, SourceLine))];
                    }
                }
            }
            else
            {
                // Malformed assignment - treat as condition
                Result = new Variable("ConditionResult", "false", Constants.DATATYPES.BOOLEAN);
                Result.PortType = Constants.PortType.OUT;
            }
        }
        else
        {
            // No assignment operator - this is a condition/expression, not an assignment
            // Create a temporary result variable to hold the condition result
            Result = new Variable("ConditionResult", "false", Constants.DATATYPES.BOOLEAN);
            Result.PortType = Constants.PortType.OUT;
        }
        // v1.18.0 (P4/C8): a signal assignment whose target is an input port is
        // illegal — GHDL: `port "X" can't be assigned`. Gated on
        // isAssignmentStatement (set only by the concurrent/process assignment
        // statement parsers) because the ctor also splits a comparison like
        // `if din <= x` on `<=`, and `din` may legitimately be an input port read.
        if (isAssignmentStatement)
        {
            foreach (var written in WrittenObjects)
                if (written is { IsPort: true, PortType: Constants.PortType.IN })
                    throw ResultError($"cannot assign to input port \"{written.Name}\"");
        }

        // The value (or condition) expression, compiled once; an untyped aggregate takes the target's shape.
        var compiler = new ExpressionCompiler(RawData, Variables, SourceLine,
            shape: AggregateTarget is not null ? null : Target?.Path.StaticShape ?? Result);
        Expr = compiler.Compile();
        if (compiler.HasComparison) Result.PortType = Constants.PortType.OUT;

        // v1.19.0 (P4/C4+C5): type/width validation for a single-atom assignment
        // (gated like C8 so comparisons are never mistaken for assignments).
        if (isAssignmentStatement)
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
            else Result.Value = computedValue;   // procedure-local temporary (no declared target)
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
    public IEnumerable<string> ReadTexts => [TargetSelectors(AssignmentSides(_rawData).Lhs), RawRhs];

    /// <summary>The text before and after the assignment operator (<c>&lt;=</c>, else <c>:=</c>); empty sides when there is none.</summary>
    internal static (string Lhs, string Rhs) AssignmentSides(string statement)
    {
        int opIdx = statement.IndexOf("<=", StringComparison.Ordinal);
        if (opIdx < 0) opIdx = statement.IndexOf(":=", StringComparison.Ordinal);
        return opIdx < 0 ? (string.Empty, string.Empty) : (statement[..opIdx].Trim(), statement[(opIdx + 2)..].Trim());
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

    /// <summary>The assignment's right-hand side as written (empty when there is no <c>&lt;=</c>/<c>:=</c>).</summary>
    private string RawRhs => AssignmentSides(_rawData).Rhs;


    /// <summary>
    /// The objects this assignment writes: the target's object, every element of an
    /// aggregate target, or nothing for a condition.
    /// </summary>
    public IEnumerable<Variable> WrittenObjects =>
        AggregateTarget is { } aggregate ? aggregate.Elements.Select(e => e.Base)
        : Result is null ? [] : [Result];

    /// <summary>
    /// G55: an aggregate target takes a value of exactly its total width when
    /// both widths are certain (GHDL rejects the mismatch at analysis).
    /// </summary>
    private void ValidateAggregateTargetWidth()
    {
        if (AggregateTarget?.StaticWidth(Variables) is int targetWidth
            && ExpressionWidthInference.TryComputeWidth(RawRhs, Variables) is int w && w != targetWidth)
            throw ResultError($"width mismatch: {targetWidth}-bit aggregate target assigned a {w}-bit value");
    }

    /// <summary>
    /// G17/G49 (v3.1.1): a part target with literal indices must lie inside
    /// its object, and a range target takes a value of exactly its width
    /// when that width is certain (as GHDL checks).
    /// </summary>
    private void ValidatePartialTarget()
    {
        if (Target is not { IsPartial: true, StaticIndices: { } idx } || Result.Size <= 0) return;
        if (VectorIndexing.Range(Result, idx.Left, idx.Right, Result.Size) == null)
            throw ResultError(idx.Left == idx.Right
                ? $"index {idx.Left} out of range of \"{Result.Name}\""
                : $"range {idx.Left}..{idx.Right} out of range of \"{Result.Name}\"");
        if (idx.Left == idx.Right || Result.ElementSize > 1) return;

        int targetWidth = VectorIndexing.RangeWidth(Result, idx.Left, idx.Right);
        if (ExpressionWidthInference.TryComputeWidth(RawRhs, Variables) is int w && w != targetWidth)
            throw ResultError($"width mismatch: {targetWidth}-bit slice of \"{Result.Name}\" assigned a {w}-bit value");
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
        // LHS must be a real, whole declared target (not a stub, not the BOOLEAN
        // ConditionResult of a comparison, not a part target — checked by
        // ValidatePartialTarget — and not undetermined).
        if (Result is null || Result.IsStub || Target is { IsPartial: true }) return;
        if (string.Equals(Result.Name, "ConditionResult", StringComparison.Ordinal)) return;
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
                throw ResultError($"type mismatch: cannot assign a {rhsClass} value to {lhsClass} signal \"{Result.Name}\"");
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
                    throw ResultError($"width mismatch: {lhsW}-bit signal \"{Result.Name}\" assigned a {w}-bit value");
            }
            return;
        }

        // ---- Expression RHS (v1.26.0): conservative certain-width inference ----
        // Everything here is purely additive; it only fires when the width/type is
        // provably certain, so it never false-rejects an expression Kmila can't size.

        // C4 — a concatenation is always an array, so it is illegal into a scalar target.
        if (lhsScalar && ExpressionWidthInference.HasTopLevelConcat(rawRhs))
            throw ResultError($"type mismatch: cannot assign a std_logic_vector value to std_logic signal \"{Result.Name}\"");

        // C5 — compare a fully-certain RHS width against a RELIABLE LHS width.
        if (lhsVector && Result.HasDeclaredRange && Result.Size > 0)
        {
            int? exprW = ExpressionWidthInference.TryComputeWidth(rawRhs, Variables);
            if (exprW is int ew && ew != Result.Size)
                throw ResultError($"width mismatch: {Result.Size}-bit signal \"{Result.Name}\" assigned a {ew}-bit value");
        }
    }

}