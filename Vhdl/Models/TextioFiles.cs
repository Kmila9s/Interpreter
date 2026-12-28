using Parser.Models;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// The files of <c>std.textio</c> a design uses (C8–C10): declared open
/// (<c>file f : text open read_mode is "data.txt";</c>) or opened with <c>file_open</c>, for
/// reading, writing or appending. Read files are found relative to the load's
/// <see cref="Interpreter.Vhdl.Analysis.DesignContext.TextioDirectory"/> (the project folder, where GHDL's working directory would be,
/// v3.2.7 C1); a file the run wrote is read from where it was written. Written files go to a folder of the run's own under
/// <see cref="OutputDirectory"/>, never inside the project (rule 4), and the run says where. Every run starts from the declared opens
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

    /// <summary>
    /// The temporary folder written files go to (rule 4: never the project), one folder per run, so two runs at once that write a file
    /// of the same name do not empty each other's; a run's folder older than a week is removed when another one writes.
    /// </summary>
    public static string OutputDirectory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmila-textio");

    /// <summary>
    /// The <see cref="AppContext"/> switch a host that runs designs it does not trust sets for the whole process
    /// (<c>AppContext.SetSwitch("Kmila.Textio.Confined", true)</c>, before any load): a design then reads only files inside its
    /// load's <see cref="Interpreter.Vhdl.Analysis.DesignContext.TextioDirectory"/> (no rooted name, no <c>..</c> out of it, no
    /// symbolic link) or files its own run wrote; each run writes to a folder of its own, at most <see cref="ConfinedWriteLimit"/>
    /// bytes, and a refusal never says whether a file exists nor where the folder is. Off (the default): as GHDL, any path.
    /// </summary>
    public const string ConfinedSwitch = "Kmila.Textio.Confined";

    /// <summary>The bytes one confined run may write in all (<see cref="ConfinedSwitch"/>).</summary>
    public const long ConfinedWriteLimit = 8L * 1024 * 1024;

    /// <summary>Where confined runs write, one folder each; a folder older than an hour is removed when another run writes.</summary>
    public static string ConfinedOutputRoot { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kmila-textio-runs");

    private static bool Confined => AppContext.TryGetSwitch(ConfinedSwitch, out bool on) && on;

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
        state.Written = 0;
        state.OutputDirectory = null;   // its folder is made when it first writes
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
            f.WrittenTo = WritePath(state.OutputDirectory ??= NewRunFolder(), path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f.WrittenTo)!);
            if (mode == Mode.Write || !written.ContainsKey(path)) File.WriteAllText(f.WrittenTo, string.Empty);
            if (!written.ContainsKey(path))
                run.Reports.Emit(Confined
                    ? $"kmila: file \"{path}\" of \"{file.Name}\" is written to a folder of this run (outside the project)"
                    : $"kmila: file \"{path}\" of \"{file.Name}\" is written to {f.WrittenTo} (outside the project)", severity: null, line);
            written[path] = f.WrittenTo;
        }
        state.OpenFiles.AddOrUpdate(file, f);
    }

    /// <summary><c>file_close(f)</c>: closing a file that is not open does nothing (LRM 5.5.2).</summary>
    internal static void Close(Ir.Values.EvalContext ctx, Variable file) => ctx.Simulation.FrontEnd<TextioRunState>().OpenFiles.Remove(file);

    // Where a written file goes: its name under the output folder (a rooted name or one that climbs out keeps only its file name).
    private static string WritePath(string folder, string path)
    {
        string root = System.IO.Path.GetFullPath(folder);
        string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, System.IO.Path.IsPathRooted(path) ? System.IO.Path.GetFileName(path) : path));
        return Inside(root, full) ? full : System.IO.Path.Combine(root, System.IO.Path.GetFileName(path));
    }

    // Whether full (normalized) is below root: compared with the separator, so "/a/bc" is not inside "/a/b".
    private static bool Inside(string root, string full)
    {
        string withSeparator = System.IO.Path.EndsInDirectorySeparator(root) ? root : root + System.IO.Path.DirectorySeparatorChar;
        return full.StartsWith(withSeparator, StringComparison.Ordinal);
    }

    // A new folder for what one run writes. Folders of older runs go: after an hour when confined (no run outlives that on a server
    // that confines), else after a week (the user may still want the file the run named). Only folders this method made: their
    // names are GUIDs.
    private static string NewRunFolder()
    {
        var root = Directory.CreateDirectory(Confined ? ConfinedOutputRoot : OutputDirectory);
        var oldest = DateTime.UtcNow - (Confined ? TimeSpan.FromHours(1) : TimeSpan.FromDays(7));
        foreach (var old in root.EnumerateDirectories().Where(d => d.CreationTimeUtc < oldest && Guid.TryParseExact(d.Name, "N", out _)))
        {
            try { old.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best effort: another process may still hold it; the next run tries again.
                System.Diagnostics.Trace.TraceWarning($"[textio] could not remove the old run folder {old.FullName}: {e.Message}");
            }
        }
        return root.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
    }

    // Confined (ConfinedSwitch): the file a design may read for name, or null. Inside the load's folder only, with no symbolic
    // link on the way (a link could lead anywhere).
    private static string? ConfinedRead(string? folder, string name)
    {
        if (folder is null || System.IO.Path.IsPathRooted(name)) return null;
        string root = System.IO.Path.GetFullPath(folder);
        if (new DirectoryInfo(root).LinkTarget is not null) root = System.IO.Path.GetFullPath(new DirectoryInfo(root).ResolveLinkTarget(true)!.FullName);
        string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, name));
        if (!Inside(root, full)) return null;
        for (string? p = full; p is not null && p.Length > root.Length; p = System.IO.Path.GetDirectoryName(p))
            if (new FileInfo(p).LinkTarget is not null) return null;
        return full;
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
            var state = ctx.Simulation.FrontEnd<TextioRunState>();
            if (state.WrittenFiles.TryGetValue(f.Path, out var written)) f.Lines = File.ReadAllLines(written);
            else if (Confined)
            {
                // Never whether the file exists, nor where the folder is: the same answer for both.
                string? allowed = ConfinedRead(ctx.Design.TextioDirectory, f.Path);
                if (allowed is null || !File.Exists(allowed))
                    throw new SimulationRuntimeException(
                        $"cannot open file \"{f.Path}\" of \"{file.Name}\": here a design reads only the files of its project, by a name relative to it " +
                        "(no absolute path, no \"..\" out of it), or a file its run wrote", line);
                f.Lines = File.ReadAllLines(allowed);
            }
            else
            {
                string full = System.IO.Path.IsPathRooted(f.Path) ? f.Path
                    : System.IO.Path.Combine(ctx.Design.TextioDirectory ?? Directory.GetCurrentDirectory(), f.Path);
                if (!File.Exists(full)) throw new SimulationRuntimeException($"cannot open file \"{f.Path}\" (looked for {full})", line);
                f.Lines = File.ReadAllLines(full);
            }
        }
        return f;
    }

    /// <summary><c>writeline(f, l)</c> on a file the design opened for writing or appending.</summary>
    internal static void WriteLine(Ir.Values.EvalContext ctx, Variable file, string text, int line)
    {
        var f = Opened(ctx, file, line, Mode.Write);
        var state = ctx.Simulation.FrontEnd<TextioRunState>();
        if (Confined && (state.Written += text.Length + 1) > ConfinedWriteLimit)
            throw new SimulationRuntimeException(
                $"writeline on \"{file.Name}\": this run already wrote {ConfinedWriteLimit / (1024 * 1024)} MiB, all a run may write here", line);
        File.AppendAllText(f.WrittenTo!, text + "\n");
    }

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

    /// <summary>The folder of this run's written files; null until it writes one.</summary>
    public string? OutputDirectory { get; set; }

    /// <summary>The characters this confined run wrote so far (its limit is <see cref="TextioFiles.ConfinedWriteLimit"/>).</summary>
    public long Written { get; set; }

    /// <summary>The files this run wrote (by the name the design gave), so a later read finds them.</summary>
    public Dictionary<string, string> WrittenFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>The text accumulated in each <c>line</c> variable, by what holds its value (a call's cell, a run cell).</summary>
    public System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Text.StringBuilder> LineTexts { get; } = new();
}
