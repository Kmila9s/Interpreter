using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The files of <c>std.textio</c> a design uses (C8–C10): declared open
/// (<c>file f : text open read_mode is "data.txt";</c>) or opened with <c>file_open</c>, for
/// reading, writing or appending. Read files are found relative to the load's
/// <see cref="Interpreter.Vhdl.Analysis.DesignContext.TextioDirectory"/> (the project folder, where GHDL's working directory would be,
/// v3.2.7 C1); a file the run wrote is read from where it was written. Written files go to <see cref="OutputDirectory"/>,
/// never inside the project (rule 4), and the run says where. Every run starts from the declared opens
/// (<see cref="StartRun"/>): readers at their first line, written files empty. What is open and written
/// belongs to the run (<see cref="Interpreter.Engine.SimulationContext"/>, v3.2.7 C2), reached through the evaluation's context
/// (v3.2.7 C3a); the declared opens to the design, whose readers are open during its load too
/// (<see cref="Interpreter.Vhdl.Analysis.DesignContext.Elaboration"/>: an initializer may read a file).
/// </summary>
public static class TextioFiles
{
    /// <summary>How a file is open.</summary>
    public enum Mode { Read, Write, Append }

    internal sealed class OpenFile
    {
        public required string Path;
        public required Mode Mode;
        public string[]? Lines;
        public int Next;
        public string? WrittenTo;
    }

    // The open each file object was declared with (the design's, its load's context); what is open now and what was
    // written (the run's).
    internal sealed record DeclaredOpen(string Path, Mode Mode);

    /// <summary>The folder written files go to (rule 4: never the project): a temporary folder.</summary>
    public static string OutputDirectory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmila-textio");

    /// <summary>
    /// Declares <paramref name="file"/> of <paramref name="design"/> opened on <paramref name="path"/> in
    /// <paramref name="mode"/> (its open at the start of every run).
    /// </summary>
    internal static void Declare(Interpreter.Vhdl.Analysis.DesignContext design, Variable file, string path, Mode mode)
    {
        design.TextioDeclared.AddOrUpdate(file, new DeclaredOpen(path, mode));
        // A reader is ready during the load too; a written file is created when a run starts (StartRun), never while
        // reading the design.
        if (mode == Mode.Read) Open(design.Elaboration, file, path, mode, 0);
    }

    /// <summary>Before a run: every file <paramref name="ctx"/>'s design declares open again as declared (readers at their first line, written files empty).</summary>
    internal static void StartRun(Ir.Values.EvalContext ctx)
    {
        var run = ctx.Simulation;
        var state = run.FrontEnd<TextioRunState>();
        state.OpenFiles.Clear();
        state.WrittenFiles.Clear();
        foreach (var (file, open) in ctx.Design.TextioDeclared) Open(run, file, open.Path, open.Mode, 0);
    }

    /// <summary><c>file_open(f, name, mode)</c>: opens <paramref name="file"/>; an already open file is an error (LRM 5.5.2).</summary>
    internal static void Open(Ir.Values.EvalContext ctx, Variable file, string path, Mode mode, int line) =>
        Open(ctx.Simulation, file, path, mode, line);

    private static void Open(Interpreter.Engine.SimulationContext run, Variable file, string path, Mode mode, int line)
    {
        var state = run.FrontEnd<TextioRunState>();
        if (line > 0 && state.OpenFiles.TryGetValue(file, out var open))
            throw new SimulationRuntimeException($"file_open: file \"{file.Name}\" is already open (on \"{open.Path}\"); close it first with file_close", line);
        var f = new OpenFile { Path = path, Mode = mode };
        if (mode != Mode.Read)
        {
            var written = state.WrittenFiles;
            f.WrittenTo = WritePath(path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f.WrittenTo)!);
            if (mode == Mode.Write || !written.ContainsKey(path)) File.WriteAllText(f.WrittenTo, string.Empty);
            if (!written.ContainsKey(path))
                run.Reports.Emit($"kmila: file \"{path}\" of \"{file.Name}\" is written to {f.WrittenTo} (outside the project)", severity: null, line);
            written[path] = f.WrittenTo;
        }
        state.OpenFiles.AddOrUpdate(file, f);
    }

    /// <summary><c>file_close(f)</c>: closing a file that is not open does nothing (LRM 5.5.2).</summary>
    internal static void Close(Ir.Values.EvalContext ctx, Variable file) => ctx.Simulation.FrontEnd<TextioRunState>().OpenFiles.Remove(file);

    // Where a written file goes: its name under OutputDirectory (a rooted name or one that climbs out keeps only its file name).
    private static string WritePath(string path)
    {
        string root = System.IO.Path.GetFullPath(OutputDirectory);
        string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, System.IO.Path.IsPathRooted(path) ? System.IO.Path.GetFileName(path) : path));
        return full.StartsWith(root, StringComparison.Ordinal) ? full : System.IO.Path.Combine(root, System.IO.Path.GetFileName(path));
    }

    private static OpenFile Opened(Ir.Values.EvalContext ctx, Variable file, int line, Mode want)
    {
        if (!ctx.Simulation.FrontEnd<TextioRunState>().OpenFiles.TryGetValue(file, out var f))
            throw new SimulationRuntimeException($"file \"{file.Name}\" is not open", line);
        if ((want == Mode.Read) != (f.Mode == Mode.Read))
            throw new SimulationRuntimeException(
                $"file \"{file.Name}\" is open for {(f.Mode == Mode.Read ? "reading" : "writing")} (\"{f.Path}\"); it cannot be {(want == Mode.Read ? "read" : "written")}", line);
        if (want == Mode.Read && f.Lines is null)
        {
            string full = ctx.Simulation.FrontEnd<TextioRunState>().WrittenFiles.TryGetValue(f.Path, out var written) ? written
                : System.IO.Path.IsPathRooted(f.Path) ? f.Path
                : System.IO.Path.Combine(ctx.Design.TextioDirectory ?? Directory.GetCurrentDirectory(), f.Path);
            if (!File.Exists(full)) throw new SimulationRuntimeException($"cannot open file \"{f.Path}\" (looked for {full})", line);
            f.Lines = File.ReadAllLines(full);
        }
        return f;
    }

    /// <summary><c>writeline(f, l)</c> on a file the design opened for writing or appending.</summary>
    internal static void WriteLine(Ir.Values.EvalContext ctx, Variable file, string text, int line) =>
        File.AppendAllText(Opened(ctx, file, line, Mode.Write).WrittenTo!, text + "\n");

    /// <summary><c>endfile(f)</c>.</summary>
    internal static bool EndOfFile(Ir.Values.EvalContext ctx, Variable file) => Opened(ctx, file, 0, Mode.Read) is var f && f.Next >= f.Lines!.Length;

    /// <summary><c>readline(f, l)</c>: the next line's text.</summary>
    internal static string ReadLine(Ir.Values.EvalContext ctx, Variable file, int line)
    {
        var f = Opened(ctx, file, line, Mode.Read);
        if (f.Next >= f.Lines!.Length) throw new SimulationRuntimeException("file \"" + file.Name + "\": end of file reached", line);
        return f.Lines[f.Next++];
    }

    /// <summary>
    /// <c>read(l, v)</c>: removes the next value for <paramref name="target"/>'s type
    /// from <paramref name="text"/> (leading blanks skipped) and returns it — an
    /// integer, a vector of the target's length, one std_logic/bit/character, a boolean.
    /// </summary>
    public static object Read(ref string text, Variable target, int line)
    {
        string rest = text.TrimStart();
        object value;
        int used;
        switch (target.Type)
        {
            case Constants.DATATYPES.STD_LOGIC_VECTOR:
                used = Math.Max(1, target.Size);
                if (rest.Length < used || !StdLogic.IsVector(rest[..used])) throw ReadError(target, line);
                value = rest[..used].ToUpperInvariant();
                break;
            case Constants.DATATYPES.STD_LOGIC or Constants.DATATYPES.BIT or Constants.DATATYPES.CHARACTER:
                if (rest.Length == 0) throw ReadError(target, line);
                used = 1;
                value = rest[..1];
                break;
            case Constants.DATATYPES.BOOLEAN:
                used = rest.TakeWhile(char.IsLetter).Count();
                if (!bool.TryParse(rest[..used], out bool b)) throw ReadError(target, line);
                value = b;
                break;
            default:
                used = rest.Length > 0 && rest[0] is '-' or '+' ? 1 : 0;
                used += rest.Skip(used).TakeWhile(char.IsDigit).Count();
                if (!int.TryParse(rest[..used], out int n)) throw ReadError(target, line);
                value = n;
                break;
        }
        text = rest[used..];
        return value;
    }

    /// <summary>
    /// <c>hread(l, v)</c> / <c>oread(l, v)</c>: removes from <paramref name="text"/> the hex (4 bits
    /// per digit) or octal (3) digits of <paramref name="target"/>'s width (underscores allowed between
    /// digits) and returns the bits; extra leading bits must be 0, as in IEEE 1076-2008 16.4.
    /// </summary>
    public static string ReadRadix(ref string text, Variable target, int bitsPerDigit, int line)
    {
        string rest = text.TrimStart();
        int width = Math.Max(1, target.Size), count = (width + bitsPerDigit - 1) / bitsPerDigit;
        var bits = new System.Text.StringBuilder(count * bitsPerDigit);
        int used = 0;
        for (int digits = 0; digits < count; used++)
        {
            if (used >= rest.Length) throw ReadError(target, line);
            char c = rest[used];
            if (c == '_' && digits > 0) continue;
            if (!char.IsAsciiHexDigit(c)) throw ReadError(target, line);
            int d = Convert.ToInt32(c.ToString(), 16);
            if (d >= 1 << bitsPerDigit) throw ReadError(target, line);
            bits.Append(Convert.ToString(d, 2).PadLeft(bitsPerDigit, '0'));
            digits++;
        }
        string all = bits.ToString();
        if (all[..^width].Contains('1')) throw ReadError(target, line);
        text = rest[used..];
        return all[^width..];
    }

    private static SimulationRuntimeException ReadError(Variable target, int line) =>
        new($"read: no value of the type of \"{target.Name}\" in the line", line);
}

/// <summary>
/// The <c>std.textio</c> state of one run (v3.3.1 G1b, out of <see cref="Interpreter.Engine.SimulationContext"/>): the files
/// open now, the files written and the text of each <c>line</c>.
/// </summary>
internal sealed class TextioRunState
{
    /// <summary>The files open now (by their file object).</summary>
    public System.Runtime.CompilerServices.ConditionalWeakTable<Variable, TextioFiles.OpenFile> OpenFiles { get; } = new();

    /// <summary>The files this run wrote (by the name the design gave), so a later read finds them.</summary>
    public Dictionary<string, string> WrittenFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>The text accumulated in each <c>line</c> variable, by what holds its value (a call's cell, a run cell).</summary>
    public System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Text.StringBuilder> LineTexts { get; } = new();
}
