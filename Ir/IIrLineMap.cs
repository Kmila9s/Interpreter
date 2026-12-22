namespace Interpreter.Ir;

/// <summary>
/// Where the lines of an elaborated design come from (G82; neutral since v3.3.1 G1b): the front-end flattens a design
/// into one text and maps each of its lines back to the file and line the user wrote.
/// </summary>
public interface IIrLineMap
{
    /// <summary>
    /// <paramref name="error"/> located in the file and line the user wrote, when it is an error of the design that names a
    /// line of the flattened text; any other error as it is.
    /// </summary>
    Exception Locate(Exception error);

    /// <summary>
    /// The file and line the user wrote of 1-based line <paramref name="flatLine"/> of the flattened text; null when unknown
    /// (a line of an unrolled generate, G82). A <c>report</c> of an instantiated unit is placed with it (v3.3.2 D, H4).
    /// </summary>
    (string File, int Line)? Origin(int flatLine);
}
