using Parser.Models;

namespace Interpreter.Vhdl.Models;

// Operands the expression compiler synthesizes that are not written by the user. They are
// ordinary constants to the evaluator (same name, value and type as before v3.2.4), but carry
// what they stand for so the descriptive expression tree (Ir.Expressions) can describe the
// source faithfully instead of guessing from a name.

/// <summary>
/// The <c>0</c> the compiler inserts before a prefix sign: <c>-x</c> evaluates as <c>0 - x</c>.
/// The expression tree reads <c>0 - x</c> with this marker as a negation.
/// </summary>
internal sealed class SignZero : Variable
{
    internal SignZero(string name) : base(name, "0", Constants.DATATYPES.INTEGER) => IsConstant = true;
}

/// <summary>A static attribute folded when compiled (<c>x'length</c>, <c>x'high</c>, <c>x'ascending</c>…).</summary>
internal sealed class StaticAttributeValue : Variable
{
    /// <summary>The object the attribute applies to (<c>x</c> in <c>x'length</c>).</summary>
    internal string Prefix { get; }

    /// <summary>The attribute name in lower case (<c>length</c>, <c>high</c>, <c>ascending</c>…).</summary>
    internal string Attribute { get; }

    internal StaticAttributeValue(string prefix, string attribute, string value, Constants.DATATYPES type)
        : base($"Attribute-{prefix}'{attribute}", value, type)
    {
        Prefix = prefix;
        Attribute = attribute;
    }
}

/// <summary>
/// The placeholder result of a call to a function whose body is not available (declared in a
/// package header only, or a black box): the evaluator reads it as <c>0</c>.
/// </summary>
internal sealed class UnresolvedCallResult : Variable
{
    /// <summary>The called function's name, as written.</summary>
    internal string FunctionName { get; }

    internal UnresolvedCallResult(string functionName)
        : base($"UserFunction-{functionName}", "0", Constants.DATATYPES.STD_LOGIC_VECTOR)
    {
        FunctionName = functionName;
        HasPlaceholderType = true; // black-box result: the real type is unknown
    }
}
