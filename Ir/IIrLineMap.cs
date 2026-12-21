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
}
