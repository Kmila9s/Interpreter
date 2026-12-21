using Parser.Models;
using Interpreter.Vhdl.Models;
using Interpreter.Ir;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// v3.2.5 E: the objects a compiled expression reads — its operands, the sources and index
/// expressions of indexed reads, the signal of an attribute, the arguments of standard and user
/// calls, the base of a field read and the elements of an aggregate. The single walk the implicit
/// sensitivity (<c>wait until</c>) and the static-expression check read.
/// </summary>
internal static class VhdlReads
{
    /// <summary>Every object <paramref name="items"/> (a postfix form or call arguments) reads, in order (repeats possible).</summary>
    public static IEnumerable<Variable> Objects(IEnumerable<object> items)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case Variable v:
                    yield return v;
                    break;
                case IrExpr nested:
                    foreach (var o in Objects(nested.Postfix)) yield return o;
                    break;
                case DeferredFunction call:
                    foreach (var o in Objects(call.ResolvedArguments.Where(a => a is not string))) yield return o;
                    break;
                case DeferredUserFunction call:
                    foreach (var o in Objects(call.Actuals.OfType<IrExpr>())) yield return o;
                    break;
                case DeferredAttribute attribute:
                    yield return attribute.Implicit ?? attribute.Signal; // `S'delayed(T)` reads its implicit signal (G145)
                    if (attribute.Part is { } part) yield return part.Source;
                    break;
                case TypeAttribute { Argument: { } argument }:
                    foreach (var o in Objects(argument.Postfix)) yield return o;
                    break;
                case DeferredIndex index:
                    yield return index.Source;
                    break;
                case DynamicIndex index:
                    if (index.Call is { } indexed) foreach (var o in Objects([indexed])) yield return o;
                    else yield return index.Source;
                    foreach (var o in Objects(Indexes(index.Index))) yield return o;
                    if (index.SliceRight is { } right) foreach (var o in Objects(Indexes(right))) yield return o;
                    break;
                case FieldRead field:
                    yield return field.Path.Base;
                    foreach (var o in Objects(PathIndexes(field.Path))) yield return o;
                    break;
                case Aggregate aggregate:
                    foreach (var o in Objects(aggregate.ValueExpressions)) yield return o;
                    break;
            }
        }
    }

    // What an index reads: its object, or its compiled expression.
    private static IEnumerable<object> Indexes(IndexValue index) =>
        index.Source is { } at ? [at] : index.Compiled is { } expr ? [expr] : [];

    // What the index steps of a path read.
    private static IEnumerable<object> PathIndexes(ValuePath path) =>
        path.Steps.OfType<ValuePath.IndexStep>().SelectMany(step => step.Right is { } right ? Indexes(step.Left).Concat(Indexes(right)) : Indexes(step.Left));

    /// <summary>What the indexes of an assignment target read (<c>(addr)</c> of <c>mem(addr) &lt;= …</c>); nothing for a whole object.</summary>
    public static IEnumerable<object> TargetIndexes(AssignmentTarget? target) => target is null ? [] : PathIndexes(target.Path);

    /// <summary>
    /// True when <paramref name="items"/> read the time: <c>now</c>, or a signal's <c>'stable</c>,
    /// <c>'quiet</c> or <c>'transaction</c> (a concurrent statement with them runs every delta: its value
    /// can change without an event on what it names). <c>'delayed</c> is not: it reads its implicit
    /// signal, whose events wake its readers (v3.2.7 G145).
    /// </summary>
    public static bool ReadsTime(IEnumerable<object> items)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case NowOperand:
                    return true;
                case DeferredAttribute { AttributeName: "stable" or "quiet" or "transaction" }:
                    return true;
                case IrExpr nested when ReadsTime(nested.Postfix):
                    return true;
                case DeferredFunction call when ReadsTime(call.ResolvedArguments.Where(a => a is not string)):
                    return true;
                case DeferredUserFunction call when ReadsTime(call.Actuals.OfType<IrExpr>()):
                    return true;
                case TypeAttribute { Argument: { } argument } when ReadsTime(argument.Postfix):
                    return true;
                case Aggregate aggregate when ReadsTime(aggregate.ValueExpressions):
                    return true;
            }
        }
        return false;
    }

    /// <summary>The signals (non-constant objects of <paramref name="scope"/>) <paramref name="expression"/> reads: its implicit sensitivity.</summary>
    public static IEnumerable<Variable> SignalsIn(IrExpr expression, HashSet<Variable> scope) =>
        InScope(Objects(expression.Postfix), scope);

    /// <summary>
    /// The signals of <paramref name="scope"/> that <paramref name="items"/> read (constants are not signals),
    /// an alias standing for its target (G138): an implicit sensitivity (LRM 10.2, 11; v3.2.5 D5/D6).
    /// </summary>
    public static IEnumerable<Variable> Signals(IEnumerable<object> items, HashSet<Variable> scope) =>
        InScope(Objects(items), scope).Select(v => ObjectAliases.Target(v, scope)).Distinct(ReferenceEqualityComparer.Instance).Cast<Variable>();

    // The non-constant objects of scope among reads (by name, as declared there).
    private static IEnumerable<Variable> InScope(IEnumerable<Variable> reads, HashSet<Variable> scope) =>
        reads
            .Select(v => scope.TryGetValue(v, out var held) ? held : null)
            .OfType<Variable>().Where(v => !v.IsConstant).Distinct(ReferenceEqualityComparer.Instance).Cast<Variable>();
}
