using Parser.Models;
using Interpreter.Vhdl.Analysis;
using static Parser.Models.Constants;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// v3.2.5 I (rule 26): the value of a call to a subprogram whose body cannot be read. The design
/// still runs; the call reads its return type's unknown value — <c>'U'</c> for logic values and
/// vectors (of the declared width), the type's leftmost value otherwise (as an object never
/// assigned) — and the body's error is reported once, at its own line, as text Kmila could not run.
/// </summary>
internal static class BrokenCall
{
    /// <summary>The result object of a call to broken <paramref name="definition"/>; reports <paramref name="error"/> the first time.</summary>
    public static Variable Of(FunctionDefinition definition, ParserException error, SkipDiagnosticLog log)
    {
        Report(definition, error, log);
        var type = definition.ReturnType == DATATYPES.UNKNOWN ? DATATYPES.STD_LOGIC_VECTOR : definition.ReturnType;
        object value = type switch
        {
            DATATYPES.STD_LOGIC or DATATYPES.BIT => "U",
            DATATYPES.STD_LOGIC_VECTOR => new string('U', Math.Max(1, definition.ReturnTypeSize)),
            DATATYPES.INTEGER or DATATYPES.NATURAL => int.MinValue,
            DATATYPES.BOOLEAN => false,
            _ => "U",
        };
        var result = new Variable($"UserFunction-{definition.Name}", value, type) { PortType = PortType.OUT, TypeMark = definition.ReturnTypeMark };
        if (type == DATATYPES.STD_LOGIC_VECTOR && definition.ReturnTypeSize > 0) result.Size = definition.ReturnTypeSize;
        return result;
    }

    /// <summary>Records that <paramref name="definition"/>'s body cannot be read (once: the first error found, at its line).</summary>
    public static void Report(FunctionDefinition definition, ParserException error, SkipDiagnosticLog log)
    {
        if (definition.Broken is not null) return;
        definition.Broken = error;
        string what = definition.IsFunction ? $"every call of \"{definition.Name}\" reads its unknown value" : $"every call of procedure \"{definition.Name}\" does nothing";
        log.AddConformance("BROKEN-BODY", error.Context ?? definition.Name, error.Reason.Length > 0 ? error.Reason : error.Message,
            $"runs the rest of the design: {what}", error.Line, broken: true, file: error.File);
    }
}
