using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Defines the mode of a parameter in a function or procedure.
/// </summary>
public enum ParameterMode
{
    /// <summary>Input parameter (default, read-only).</summary>
    In,
    /// <summary>Output parameter (write-only, modified by callee).</summary>
    Out,
    /// <summary>Input/Output parameter (read-write, modified by callee).</summary>
    InOut
}

/// <summary>
/// Represents a parameter definition for a VHDL function or procedure.
/// </summary>
/// <remarks>
/// <para><strong>VHDL Syntax Examples:</strong></para>
/// <code>
/// function add(a, b : integer) return integer;
/// procedure swap(variable x, y : inout integer);
/// function to_vector(val : integer; size : natural) return std_logic_vector;
/// </code>
/// </remarks>
public class ParameterDefinition
{
    /// <summary>
    /// Gets or sets the parameter name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the parameter data type.
    /// </summary>
    public Constants.DATATYPES Type { get; set; } = Constants.DATATYPES.UNKNOWN;

    /// <summary>
    /// Gets or sets the custom type name (for user-defined types).
    /// </summary>
    public string? CustomTypeName { get; set; }

    /// <summary>
    /// Gets or sets the parameter mode (In, Out, InOut).
    /// </summary>
    public ParameterMode Mode { get; set; } = ParameterMode.In;

    /// <summary>The declared type mark (lower case), as <see cref="Variable.TypeMark"/>.</summary>
    public string? TypeMark { get; set; }

    /// <summary>
    /// Where its type mark is read (v3.2.7 C8): its subprogram's <see cref="FunctionDefinition.Visibility"/>, so a formal
    /// of <c>c8.next_value</c> of type <c>word</c> is c8's <c>word</c>, not c4's; null: the reading without visibility.
    /// </summary>
    public Interpreter.Vhdl.Analysis.Visibility? Visibility { get; set; }

    /// <summary>
    /// F-G-14 (Session 23, 2026-07-18): true when the formal is declared
    /// with the <c>signal</c> object class. Signals passed as procedure
    /// arguments must be aliased to the caller's Variable object at call
    /// time so <c>&lt;=</c> inside the procedure body schedules against
    /// the caller's driver via the delta cycle rather than writing to a
    /// local shadow. The <c>signal</c> / <c>variable</c> keyword before
    /// the name list is captured in <see cref="Interpreter.Vhdl.Analysis.VariableSyntetizer"/>'s
    /// parameter parser (previously silently dropped).
    /// </summary>
    public bool IsSignal { get; set; } = false;

    /// <summary>
    /// Gets or sets the size for vector types.
    /// </summary>
    public int Size { get; set; } = 0;

    /// <summary>The index constraint as written (<c>(7 downto 0)</c> → (7, 0, true)); null when none could be folded.</summary>
    public (int Left, int Right, bool IsDownto)? Range { get; set; }

    /// <summary>
    /// A vector formal written without an index constraint (<c>s : std_logic_vector</c>):
    /// it takes its actual's shape at each call (G101).
    /// </summary>
    public bool IsUnconstrained { get; set; }

    /// <summary>
    /// Gets or sets the optional default value for the parameter.
    /// </summary>
    public object? DefaultValue { get; set; }

    /// <summary>
    /// Creates a Variable instance from this parameter definition with a given value.
    /// </summary>
    /// <param name="value">The value to assign to the variable.</param>
    /// <returns>A new Variable instance.</returns>
    /// <summary>
    /// The type an untyped aggregate actual takes (<c>p((others => '0'))</c>): the formal's
    /// constrained shape; null for an unconstrained formal, which gives an aggregate no width (v3.2.5 C6).
    /// </summary>
    public Variable? AggregateShapeIn(Interpreter.Vhdl.Analysis.PackageRegistry packages) => IsUnconstrained ? null : CreateVariable(packages);

    /// <summary>
    /// The formal as an object: its type and shape from its declaration (types looked up in <paramref name="packages"/>), holding
    /// <paramref name="value"/>; an unconstrained formal takes the shape of <paramref name="actual"/> (the shape it has now).
    /// </summary>
    public Variable CreateVariable(Interpreter.Vhdl.Analysis.PackageRegistry packages, object? value = null, Variable? actual = null)
    {
        var variable = new Variable(Name, value?.ToString() ?? "", Type)
        {
            CustomTypeName = CustomTypeName,
            TypeMark = TypeMark,
        };

        // A composite formal (record, array of records) takes its actual object's shape (LRM).
        if (Type != Constants.DATATYPES.STD_LOGIC_VECTOR && actual is { } shaped && (shaped.Layout != null || shaped.ElementShape != null))
        {
            variable.CopyShapeFrom(shaped);
            variable.Size = shaped.Size;
        }
        // Without an actual (the body read once at analysis), a record formal takes its type's
        // layout, so `a.re` in the body names its field (G135).
        else if (CustomTypeName is { } named && packages.LookupType(named, Visibility) is { Kind: TypeKind.Record, Layout: { } layout })
        {
            variable.Layout = layout;
            variable.Size = layout.Width;
        }
        // An enumeration of the design (`cordic_mode : cordic_mode_type`, C24b): its literals, as an object of it has.
        else if (CustomTypeName is { } enumName && packages.LookupType(enumName, Visibility) is { Kind: TypeKind.Enumeration } enumType)
        {
            variable.Type = Constants.DATATYPES.INTEGER;
            variable.EnumTypeName = enumType.Name;
            variable.EnumLiterals = enumType.EnumValues;
        }
        // An array of integers, reals… (`d : natural_vector`, C24b): its type's element slots, and — when the
        // type is unconstrained — the range of the actual, or as many elements as the value holds.
        else if (CustomTypeName is { } array && packages.LookupType(array, Visibility) is { Kind: TypeKind.Array, ElementSize: > 1 } arrayType)
        {
            arrayType.ShapeArray(variable);
            string bits = value?.ToString() ?? string.Empty;
            if (arrayType.IsUnconstrained)
            {
                if (actual is { HasDeclaredRange: true })
                    variable.SetDeclaredRange(actual.LeftBound!.Value, actual.RightBound!.Value, actual.IsDownto);
                else if (bits.Length > 0 && bits.Length % arrayType.ElementSize == 0)
                    variable.SetDeclaredRange(arrayType.UnconstrainedLow, arrayType.UnconstrainedLow + bits.Length / arrayType.ElementSize - 1, false);
                if (variable.HasDeclaredRange)
                    variable.ArrayLength = Math.Abs(variable.LeftBound!.Value - variable.RightBound!.Value) + 1;
            }
            variable.Size = bits.Length > 0 ? bits.Length : arrayType.TotalSize;
        }
        if (Type != Constants.DATATYPES.STD_LOGIC_VECTOR) return variable;

        // Set once: the Size setter fits the value to it.
        if (!IsUnconstrained)
        {
            variable.Size = Math.Max(Size, 1);
            if (Range is var (left, right, downto)) variable.SetDeclaredRange(left, right, downto);
        }
        else if (actual is { Size: > 0 } or { HasDeclaredRange: true })
        {
            // A call's result has its range but no size of its own (C24b: to_X01(cleanvec(arg)) in fixed_pkg).
            variable.Size = actual.Size > 0 ? actual.Size : Math.Abs(actual.LeftBound!.Value - actual.RightBound!.Value) + 1;
            if (actual.HasDeclaredRange)
                variable.SetDeclaredRange(actual.LeftBound!.Value, actual.RightBound!.Value, actual.IsDownto);
            else
                variable.SetDeclaredRange(0, variable.Size - 1, false);   // G141: a value without a range of its own ascends from the index type's left (LRM 9.3.2)
        }
        else if (value is string literal && literal.Length > 0 && StdLogic.IsVector(literal))
        {
            // A literal actual (`f("1010")`, G141): its subtype is the index type's, ascending from its left: (0 to n-1).
            variable.Size = literal.Length;
            variable.SetDeclaredRange(0, literal.Length - 1, false);
        }
        else
        {
            // No actual (the body as declared): one element until a call gives the range.
            variable.Size = 1;
        }
        return variable;
    }

    /// <summary>
    /// True when each call gives the formal its range (an unconstrained array: its actual's), so the
    /// body is compiled once with the formal as declared and the range applied per call (v3.2.5 D7).
    /// </summary>
    public bool RangePerCallIn(Interpreter.Vhdl.Analysis.PackageRegistry packages) => IsUnconstrained
        || CustomTypeName is { } named && packages.LookupType(named, Visibility) is { Kind: TypeKind.Array, ElementSize: > 1, IsUnconstrained: true };

    /// <summary>
    /// Returns a string representation of the parameter.
    /// </summary>
    public override string ToString()
    {
        string modeStr = Mode switch
        {
            ParameterMode.Out => "out ",
            ParameterMode.InOut => "inout ",
            _ => ""
        };
        string typeStr = CustomTypeName ?? Type.ToString().ToLowerInvariant();
        return $"{modeStr}{Name} : {typeStr}";
    }
}
