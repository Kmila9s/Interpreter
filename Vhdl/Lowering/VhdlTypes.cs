using Parser.Models;
using Interpreter.Ir;
using static Parser.Models.Constants;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// How a parsed VHDL object reads in the IR: its language-neutral type and its description as
/// an <see cref="IrSignal"/>. One place for the design objects, subprogram parameters, loop
/// parameters and expression operands (v3.2.4 D).
/// </summary>
internal static class VhdlTypes
{
    /// <summary>The IR description of <paramref name="v"/> as a <paramref name="kind"/> (its shape, never its value).</summary>
    public static IrSignal SignalOf(Variable v, IrObjectKind kind, IrPortMode? mode = null) => new()
    {
        Name = v.Name,
        Kind = kind,
        PortMode = kind == IrObjectKind.Port ? ModeOf(v.PortType) : mode,
        Type = KindOf(v),
        Width = v.Size,
        Range = v.HasDeclaredRange ? new IrRange(v.LeftBound!.Value, v.RightBound!.Value, v.IsDownto) : null,
        DeclaredType = new IrType(v.EnumTypeName ?? v.TypeMark, TypeMarks.IsResolved(v))
        {
            RecordLeaves = v.Layout is { } layout
                ? [.. layout.Leaves().Select(l => new IrRecordLeaf(l.Path, l.Field.Name, l.Offset, l.Field.Width,
                    l.Field.Kind == Parser.Models.FieldKind.Integer, l.Field.Signed))]
                : null,
        },
        Signed = TypeMarks.SignednessOf(v.TypeMark) == Signedness.Signed,
        Layout = v.Layout,
        EnumLiterals = v.EnumLiterals,
        ValueRange = v.ScalarRange is { } values ? (values.Low, values.High) : null,
        ElementWidth = v.ElementSize,
        ElementSigned = v.ElementShape is { } element && (TypeMarks.SignednessOf(element.TypeMark) == Signedness.Signed
            || KindOf(element) == IrTypeKind.Integer && (element.ScalarRange is not { } range || range.Low < 0)),
        Length = v.ElementSize > 0 ? v.ArrayLength : 0,
        StaticValue = kind is IrObjectKind.Constant or IrObjectKind.Generic ? v.Value?.ToString() : null,
        // A value computed at each call (`:= val`, IrSubprogram.Starts) is not a constant: its placeholder is not text.
        InitialValue = kind == IrObjectKind.Variable && v.CallInitial is null && v.Value is string or long or int or bool ? v.Value.ToString() : null,
        IsImplicit = v is Interpreter.Vhdl.Models.ImplicitSignal,
        HasInitializer = v.HasInitializer,
    };

    /// <summary>The IR port mode of a VHDL port.</summary>
    public static IrPortMode ModeOf(PortType mode) => mode switch
    {
        PortType.OUT => IrPortMode.Out,
        PortType.INOUT => IrPortMode.InOut,
        PortType.BUFFER => IrPortMode.Buffer,
        _ => IrPortMode.In,
    };

    /// <summary>The direction of a subprogram formal.</summary>
    public static IrPortMode ModeOf(Interpreter.Vhdl.Models.ParameterMode mode) => mode switch
    {
        Interpreter.Vhdl.Models.ParameterMode.Out => IrPortMode.Out,
        Interpreter.Vhdl.Models.ParameterMode.InOut => IrPortMode.InOut,
        _ => IrPortMode.In,
    };

    /// <summary>The class of a subprogram formal: a signal, else a constant (<c>in</c>) or a variable.</summary>
    public static IrParameterClass ClassOf(Interpreter.Vhdl.Models.ParameterDefinition formal) =>
        formal.IsSignal ? IrParameterClass.Signal
        : formal.Mode == Interpreter.Vhdl.Models.ParameterMode.In ? IrParameterClass.Constant
        : IrParameterClass.Variable;

    /// <summary>The language-neutral type of <paramref name="v"/>.</summary>
    public static IrTypeKind KindOf(Variable v)
    {
        if (v.EnumLiterals is not null || v.EnumTypeName is not null) return IrTypeKind.Enum;
        if (v.Layout is not null) return IrTypeKind.Record;
        if (v.ElementSize > 0 || v.ElementShape is not null) return IrTypeKind.Array;   // array of vectors/records (memories)
        if (string.Equals(v.TypeMark, "real", StringComparison.OrdinalIgnoreCase)) return IrTypeKind.Real;
        return KindOf(v.Type);
    }

    /// <summary>The language-neutral type of a VHDL data type.</summary>
    public static IrTypeKind KindOf(DATATYPES type) => type switch
    {
        DATATYPES.STD_LOGIC => IrTypeKind.Logic,
        DATATYPES.STD_LOGIC_VECTOR => IrTypeKind.LogicVector,
        DATATYPES.BIT => IrTypeKind.Bit,
        DATATYPES.BOOLEAN => IrTypeKind.Boolean,
        DATATYPES.INTEGER or DATATYPES.NATURAL or DATATYPES.RANGE => IrTypeKind.Integer,
        DATATYPES.CHARACTER => IrTypeKind.Character,
        DATATYPES.STRING => IrTypeKind.String,
        _ => IrTypeKind.Unknown,
    };
}
