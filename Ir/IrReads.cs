using Interpreter.Models;
using Parser.Models;

namespace Interpreter.Ir;

/// <summary>
/// v3.2.5 E: the objects a compiled expression reads — its operands, the sources and index
/// expressions of indexed reads, the signal of an attribute, the arguments of standard and user
/// calls, the base of a field read and the elements of an aggregate. The single walk the implicit
/// sensitivity (<c>wait until</c>) and the static-expression check read.
/// </summary>
internal static class IrReads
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
                    yield return attribute.Signal;
                    break;
                case DeferredIndex index:
                    yield return index.Source;
                    break;
                case DynamicIndex index:
                    if (index.Call is { } indexed) foreach (var o in Objects([indexed])) yield return o;
                    else yield return index.Source;
                    if (index.Index.Source is { } at) yield return at;
                    if (index.Index.Compiled is { } atExpr) foreach (var o in Objects(atExpr.Postfix)) yield return o;
                    break;
                case FieldRead field:
                    yield return field.Path.Base;
                    break;
                case Aggregate aggregate:
                    foreach (var o in Objects(aggregate.ValueExpressions)) yield return o;
                    break;
            }
        }
    }

    /// <summary>The signals (non-constant objects of <paramref name="scope"/>) <paramref name="expression"/> reads: its implicit sensitivity.</summary>
    public static IEnumerable<Variable> SignalsIn(IrExpr expression, HashSet<Variable> scope) =>
        InScope(Objects(expression.Postfix), scope);

    /// <summary>The non-constant objects of <paramref name="scope"/> among <paramref name="reads"/> (by name, as declared there).</summary>
    public static IEnumerable<Variable> InScope(IEnumerable<Variable> reads, HashSet<Variable> scope) =>
        reads
            .Select(v => scope.TryGetValue(v, out var held) ? held : null)
            .OfType<Variable>().Where(v => !v.IsConstant).Distinct(ReferenceEqualityComparer.Instance).Cast<Variable>();
}
