using Parser.Models;
using Interpreter.Ir;
using Interpreter.Vhdl.Models;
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
    /// <param name="numericIsBit">The load's <see cref="Interpreter.Vhdl.Analysis.PackageRegistry.NumericIsBit"/>, for the starting
    /// bits of a record's leaves (<see cref="IrRecordLeaf.InitialBits"/>); objects of a subprogram take numeric_std's.</param>
    /// <param name="origin">The package that declares the object's type (<see cref="IrType.Origin"/>), when the caller placed it.</param>
    /// <param name="place">Where the object comes from in the design's hierarchy (<see cref="IrSignal.Place"/>).</param>
    public static IrSignal SignalOf(Variable v, IrObjectKind kind, IrPortMode? mode = null, bool numericIsBit = false, string? origin = null,
        IrPlace? place = null) => new IrSignal
    {
        Place = place,
        Name = v.Name,
        Kind = kind,
        PortMode = kind == IrObjectKind.Port ? ModeOf(v.PortType) : mode,
        Type = KindOf(v),
        Width = v.Size,
        Range = v.HasDeclaredRange ? new IrRange(v.LeftBound!.Value, v.RightBound!.Value, v.IsDownto) : null,
        DeclaredType = new IrType(v.EnumTypeName ?? v.TypeMark, TypeMarks.IsResolved(v))
        {
            Origin = origin,
            RecordLeaves = v.Layout is { } layout ? [.. layout.Leaves().Select(l => LeafOf(l.Path, l.Offset, l.Field, numericIsBit))] : null,
        },
        Signed = TypeMarks.SignednessOf(v.TypeMark) == Signedness.Signed,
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
    }.WithLayout(v.Layout);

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

    /// <summary>
    /// A leaf of a record as the IR describes it (v3.3.2 F, engine queue M14): where it sits, its class, type and literals,
    /// and its starting bits — the field's <see cref="Interpreter.Vhdl.Models.FieldCodec"/> encoding, so the IR decodes what the record holds.
    /// </summary>
    private static IrRecordLeaf LeafOf(string path, int offset, Parser.Models.FieldSlot field, bool numericIsBit) =>
        new(path, field.Name, offset, field.Width, field.Kind == Parser.Models.FieldKind.Integer, field.Signed)
        {
            Kind = field.Kind switch
            {
                Parser.Models.FieldKind.Integer => IrTypeKind.Integer,
                Parser.Models.FieldKind.Boolean => IrTypeKind.Boolean,
                Parser.Models.FieldKind.Enum => IrTypeKind.Enum,
                Parser.Models.FieldKind.Real => IrTypeKind.Real,
                Parser.Models.FieldKind.Logic => KindOf(field.Shape) == IrTypeKind.Bit ? IrTypeKind.Bit : IrTypeKind.Logic,
                _ => KindOf(field.Shape) == IrTypeKind.Array ? IrTypeKind.Array : IrTypeKind.LogicVector,
            },
            Type = new IrType(field.Shape.EnumTypeName ?? field.Shape.TypeMark, TypeMarks.IsResolved(field.Shape)),
            EnumLiterals = field.Shape.EnumLiterals,
            InitialBits = Interpreter.Vhdl.Models.FieldCodec.DefaultBits(field, numericIsBit),
        };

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
