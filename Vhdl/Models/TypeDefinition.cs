using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Represents the kind of custom VHDL type.
/// </summary>
public enum TypeKind
{
    /// <summary>Enumeration type: type state_t is (IDLE, RUN, STOP);</summary>
    Enumeration,
    /// <summary>Array type: type mem_t is array (0 to 255) of std_logic;</summary>
    Array,
    /// <summary>Record type: type packet_t is record ... end record;</summary>
    Record,
    /// <summary>Subtype: subtype byte is std_logic_vector(7 downto 0);</summary>
    Subtype
}

/// <summary>
/// Represents a custom VHDL type definition.
/// Supports enumeration, array, record, and subtype declarations.
/// </summary>
/// <remarks>
/// <para>Examples of supported type declarations:</para>
/// <code>
/// -- Enumeration
/// type state_t is (IDLE, RUNNING, STOPPED);
///
/// -- Array (constrained)
/// type memory_t is array (0 to 1023) of std_logic_vector(7 downto 0);
///
/// -- Array (unconstrained) - partially supported
/// type data_array is array (natural range &lt;&gt;) of std_logic_vector(7 downto 0);
///
/// -- Record
/// type packet_t is record
///     valid : std_logic;
///     data  : std_logic_vector(31 downto 0);
/// end record;
///
/// -- Subtype
/// subtype byte is std_logic_vector(7 downto 0);
/// </code>
/// </remarks>
public class TypeDefinition
{
    /// <summary>
    /// Gets or sets the name of the custom type.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the kind of type (Enumeration, Array, Record, Subtype).
    /// </summary>
    public TypeKind Kind { get; set; }

    /// <summary>
    /// Gets or sets the base/element type for arrays and subtypes.
    /// For arrays, this is the element type (e.g., STD_LOGIC in "array of STD_LOGIC").
    /// For subtypes, this is the parent type.
    /// </summary>
    public Constants.DATATYPES BaseType { get; set; } = Constants.DATATYPES.UNKNOWN;

    /// <summary>
    /// Gets or sets the base type name as string (for custom base types).
    /// Used when BaseType is UNKNOWN but references another custom type.
    /// </summary>
    public string BaseTypeName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the enumeration values for enumeration types.
    /// Example: for "type state_t is (IDLE, RUN, STOP)", this contains ["IDLE", "RUN", "STOP"].
    /// </summary>
    public List<string> EnumValues { get; set; } = new();

    /// <summary>
    /// Gets or sets the array bounds for array types.
    /// Low is the lower bound, High is the upper bound.
    /// Example: for "array (0 to 255)", Low=0, High=255.
    /// </summary>
    public (int Low, int High) ArrayBounds { get; set; } = (0, 0);

    /// <summary>
    /// Gets or sets whether the array uses 'downto' (true) or 'to' (false) direction.
    /// </summary>
    public bool IsDownto { get; set; } = false;

    /// <summary>
    /// Gets or sets whether the array is unconstrained (uses "natural range &lt;&gt;").
    /// </summary>
    public bool IsUnconstrained { get; set; } = false;

    /// <summary>
    /// For an unconstrained array, the left bound its index subtype starts at
    /// (<c>natural range &lt;&gt;</c> → 0, <c>positive range &lt;&gt;</c> → 1): where an
    /// object constrained by its initializer begins.
    /// </summary>
    public int UnconstrainedLow { get; set; }

    /// <summary>
    /// Gets or sets the element size in bits for array types.
    /// Example: for "array of std_logic_vector(7 downto 0)", ElementSize=8.
    /// For "array of std_logic", ElementSize=1.
    /// </summary>
    public int ElementSize { get; set; } = 1;

    /// <summary>
    /// For record types: the packed field layout (offsets, widths, encodings).
    /// </summary>
    public RecordLayout? Layout { get; set; }

    /// <summary>
    /// For array types: template of the element subtype (record layout, vector
    /// range), carried onto objects as <see cref="Variable.ElementShape"/>.
    /// </summary>
    public Variable? ElementShape { get; set; }

    /// <summary>2 for a two-dimensional array (an array of rows, <see cref="ElementShape"/> the row; G127), else 0.</summary>
    public int Dimensions { get; set; }

    /// <summary>
    /// Gets or sets the subtype constraint range for subtypes.
    /// Example: for "subtype nibble is std_logic_vector(3 downto 0)", this is (3, 0).
    /// </summary>
    public (int High, int Low) SubtypeRange { get; set; } = (0, 0);

    /// <summary>
    /// The left bound of a floating subtype or type with a range (<c>real range 0.5 to 1.0</c>, <c>type t is range -1.0 to
    /// 1.0</c>): its objects' <c>T'left</c> (v3.3.2 D, H6). Null without a range: the base's, <c>real'left</c>.
    /// </summary>
    public double? RealLeft { get; init; }

    /// <summary>The range of a floating subtype or type, lowest bound first (v3.3.3 N6: enforced on assignment); null without one.</summary>
    public (double Low, double High)? RealRange { get; init; }

    /// <summary>
    /// The positions an enumeration subtype takes (<c>subtype rgb is color range r to b</c>: 0 to 2), lowest first (v3.3.3 N6);
    /// null for the whole type.
    /// </summary>
    public (int Low, int High)? EnumRange { get; set; }

    /// <summary>
    /// The range of a subtype of <c>time</c> in femtoseconds, lowest first (<c>delay_length</c>: 0 to <c>time'high</c>;
    /// <c>subtype short is time range 0 ns to 10 ns</c>; v3.3.3 N6): its objects are times, checked against it.
    /// </summary>
    public (long Low, long High)? TimeRange { get; init; }

    /// <summary>True for a subtype of <c>time</c> (<see cref="TimeRange"/>).</summary>
    public bool IsTimeSubtype => Kind == TypeKind.Subtype && BaseTypeName.Equals(PhysicalTime.TypeMark, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>std.standard.delay_length</c>, the predefined subtype of <c>time</c> that takes no negative delay.</summary>
    public static TypeDefinition DelayLength { get; } = new()
    {
        Name = "delay_length", Kind = TypeKind.Subtype, BaseType = Parser.Models.Constants.DATATYPES.INTEGER,
        BaseTypeName = PhysicalTime.TypeMark, TimeRange = (0, long.MaxValue),
    };

    /// <summary>
    /// Gets the total size in bits for this type.
    /// </summary>
    public int TotalSize
    {
        get
        {
            return Kind switch
            {
                TypeKind.Enumeration => (int)Math.Ceiling(Math.Log2(Math.Max(EnumValues.Count, 1))),
                TypeKind.Array => (ArrayBounds.High - ArrayBounds.Low + 1) * ElementSize,
                TypeKind.Record => Layout?.Width ?? 0,
                TypeKind.Subtype => SubtypeRange.High - SubtypeRange.Low + 1,
                _ => 1
            };
        }
    }

    /// <summary>
    /// Gets the array length (number of elements) for array types.
    /// </summary>
    public int ArrayLength => ArrayBounds.High - ArrayBounds.Low + 1;

    /// <summary>
    /// The literals of an enumeration as named constants, so expressions resolve them; each is an
    /// <see cref="EnumLiteral"/> — a value, not an object: never dumped, never driven, not lowered as an object.
    /// </summary>
    public IEnumerable<Variable> LiteralConstants() =>
        EnumValues.Where(l => !string.IsNullOrEmpty(l)).Select(literal => new EnumLiteral
        {
            Name = literal,
            Type = Constants.DATATYPES.INTEGER,
            Value = literal,
            IsConstant = true,
            EnumTypeName = Name,
            // The literal knows its type's literals, so its description has the type's encoding width.
            EnumLiterals = EnumValues,
        });

    /// <summary>
    /// This unconstrained array type with the index constraint given where it is
    /// used (<c>coeff_array_t(0 to N-1)</c>): a copy with those bounds.
    /// </summary>
    /// <summary>This type under another name (a subtype that adds no constraint: <c>subtype v is real_vector;</c>).</summary>
    public TypeDefinition Renamed(string name)
    {
        var renamed = (TypeDefinition)MemberwiseClone();
        renamed.RootName = RootName ?? Name;
        renamed.Name = name;
        return renamed;
    }

    /// <summary>
    /// The type a subtype comes from (<c>ufixed</c> and <c>sfixed</c> are subtypes of <c>UNRESOLVED_ufixed</c> and
    /// <c>UNRESOLVED_sfixed</c>): two subtypes of one type are one type for an overload (C24b); null for a type.
    /// </summary>
    public string? RootName { get; set; }

    /// <summary>
    /// The range of a subtype declared in a subprogram with its parameters (<c>subtype t is signed(arg'high - arg'low downto 0)</c>,
    /// fixed_pkg's to_s; C24b), as text: its objects take it at each call (<see cref="Parser.Models.Variable.CallRange"/>).
    /// </summary>
    public string? CallRange { get; set; }

    public TypeDefinition Constrain(int left, int right, bool isDownto)
    {
        var constrained = (TypeDefinition)MemberwiseClone();
        // A null range (`0 downto 1`, `1 to 0`; fixed_pkg's NAUF) has no elements.
        bool empty = isDownto ? left < right : left > right;
        constrained.ArrayBounds = empty ? (0, -1) : (Math.Min(left, right), Math.Max(left, right));
        constrained.IsDownto = isDownto;
        constrained.IsUnconstrained = false;
        return constrained;
    }

    /// <summary>The array's bounds as written: <c>(0 to 3)</c> → (0, 3), <c>(7 downto 0)</c> → (7, 0).</summary>
    public (int Left, int Right) DeclaredRange =>
        IsDownto ? (ArrayBounds.High, ArrayBounds.Low) : (ArrayBounds.Low, ArrayBounds.High);

    /// <summary>
    /// Creates a default value for this type.
    /// </summary>
    /// <param name="numericIsBit">The load's <see cref="Interpreter.Vhdl.Analysis.PackageRegistry.NumericIsBit"/>.</param>
    /// <returns>Default value appropriate for the type kind.</returns>
    public object GetDefaultValue(bool numericIsBit)
    {
        return Kind switch
        {
            TypeKind.Enumeration => EnumValues.Count > 0 ? EnumValues[0] : "UNKNOWN",
            // Unconstrained over the whole of `integer range <>` (fixed_pkg's ufixed, C24b): no value until an object
            // of it is constrained (its range, or its initial value, gives it one).
            // A null range (`0 downto 1`) has none either.
            TypeKind.Array when ArrayLength <= 0 || TotalSize < 0 => string.Empty,
            // A two-dimensional array (G127): each row its elements' defaults.
            TypeKind.Array when ElementShape is { ElementSize: > 1 } row && FieldCodec.ElementSlot(row) is { } rowSlot =>
                string.Concat(Enumerable.Repeat(FieldCodec.DefaultBits(rowSlot, numericIsBit), row.ArrayLength * ArrayLength)),
            TypeKind.Array => ElementShape?.Layout is { } element
                ? string.Concat(Enumerable.Repeat(FieldCodec.DefaultBits(element, numericIsBit), ArrayLength))
                : FieldCodec.ElementSlot(ElementShape, ElementSize) is { } slot
                    ? string.Concat(Enumerable.Repeat(FieldCodec.DefaultBits(slot, numericIsBit), ArrayLength))
                    : new string(ElementShape is { } shape ? FieldCodec.LogicLeft(shape, numericIsBit)
                        : TypeMarks.LogicLeft(BaseTypeName, BaseType, numericIsBit), TotalSize),
            TypeKind.Record => FieldCodec.DefaultBits(Layout!, numericIsBit),
            TypeKind.Subtype => new string('U', TotalSize),
            _ => "U"
        };
    }

    /// <summary>
    /// Returns a string representation of this type definition.
    /// </summary>
    public override string ToString()
    {
        return Kind switch
        {
            TypeKind.Enumeration => $"type {Name} is ({string.Join(", ", EnumValues)});",
            TypeKind.Array => $"type {Name} is array ({ArrayBounds.Low} {(IsDownto ? "downto" : "to")} {ArrayBounds.High}) of {BaseTypeName};",
            TypeKind.Record => $"type {Name} is record ({Layout?.Fields.Count ?? 0} fields);",
            TypeKind.Subtype => $"subtype {Name} is {BaseTypeName}({SubtypeRange.High} downto {SubtypeRange.Low});",
            _ => $"type {Name};"
        };
    }

    /// <summary>
    /// Gives <paramref name="v"/> this array type's geometry: dimensions, declared range (when
    /// constrained), element width, count and template, and the type name. The single place an
    /// object, a record field, an array element or a function's result gets an array shape.
    /// </summary>
    public Variable ShapeArray(Variable v)
    {
        v.Dimensions = Dimensions;
        if (!IsUnconstrained)
        {
            var (l, r) = DeclaredRange;
            v.SetDeclaredRange(l, r, IsDownto);
        }
        if (ElementSize > 1)
        {
            v.ElementSize = ElementSize;
            v.ArrayLength = ArrayLength;
            v.ElementShape = ElementShape;
            if (string.IsNullOrEmpty(v.CustomTypeName))
                v.CustomTypeName = Name;
        }
        return v;
    }
}
