using System.Globalization;

namespace Interpreter.Engine.Models;

/// <summary>
/// One message of a run — a <c>report</c>, an assertion, a run-time error, the end of a
/// failing run — where, when and how severe (v3.2.4 J). <see cref="Format"/> writes it as GHDL
/// does: <c>file:line:col:@20ns:(report note): text</c>. A message with no severity (a
/// <c>writeline</c>) is plain text, as GHDL prints it.
/// </summary>
/// <param name="Text">What the design (or the run) says.</param>
/// <param name="Severity">GHDL's label: <c>report note</c>, <c>assertion error</c>, <c>error</c>…; null for plain output.</param>
/// <param name="AtFs">The simulated instant.</param>
/// <param name="Line">1-based line (0 = unknown).</param>
/// <param name="Column">1-based column (0 = unknown).</param>
/// <param name="File">The source file when it is not the design's own (an elaborated child, a library); null for the design's.</param>
public sealed record RunMessage(string Text, string? Severity, ulong AtFs, int Line = 0, int Column = 0, string? File = null)
{
    /// <summary>
    /// This message at the file and line the user wrote (<paramref name="lines"/>, an elaborated design's map) when it names
    /// a line of the flattened text and no file of its own: a <c>report</c> of an instantiated unit names that unit's file
    /// (v3.3.2 D, H4), as GHDL does.
    /// </summary>
    public RunMessage Located(Interpreter.Ir.IIrLineMap? lines) =>
        File is null && Line > 0 && lines?.Origin(Line) is var (file, line) ? this with { File = file, Line = line } : this;

    /// <summary>
    /// The message as GHDL writes it, in <paramref name="designFile"/> unless it names its own
    /// file: <c>file:line:col:@t:(severity): text</c>; the line and column are left out when unknown.
    /// </summary>
    public string Format(string designFile)
    {
        if (Severity is null) return Text;
        string where = System.IO.Path.GetFileName(File ?? designFile);
        if (Line > 0) where += ":" + Line.ToString(CultureInfo.InvariantCulture);
        if (Line > 0 && Column > 0) where += ":" + Column.ToString(CultureInfo.InvariantCulture);
        return $"{where}:@{Interpreter.Ir.IrTime.Ghdl(AtFs)}:({Severity}): {Text}";
    }

    /// <summary>
    /// A run failure as GHDL writes it: <c>file:line:@t:(error): reason</c> for an error of the
    /// design (an elaborated design's error names the file and line the user wrote, G82), or
    /// <c>file:line:@t:(internal error): type: message — while running '…' in process "p"; …</c> for Kmila's own
    /// failure (G145: located at the statement that was running; <c>file:@t:</c> only when no statement was). Never the stack:
    /// the host logs the exception.
    /// </summary>
    public static string Describe(Exception ex, string designFile, ulong atFs, Interpreter.Ir.IIrLineMap? lines = null)
    {
        var located = lines?.Locate(ex) ?? ex;
        return located switch
        {
            SimulationRuntimeException e => new RunMessage(e.Reason, "error", atFs, e.Line, 0, e.File).Format(designFile),
            Parser.Models.ParserException e => new RunMessage(e.Reason, "error", atFs, e.Line, 0, e.File).Format(designFile),
            DeltaLimitExceededException e => new RunMessage(e.Message, "error", atFs).Format(designFile),
            InternalRunException e => new RunMessage(e.Reason, "internal error", atFs, e.Line, 0, e.File).Format(designFile),
            _ => new RunMessage($"{located.GetType().Name}: {located.Message}", "internal error", atFs).Format(designFile),
        };
    }
}
