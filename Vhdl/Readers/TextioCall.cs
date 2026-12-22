using System.Text;
using Interpreter.Ir;
using Parser.Models;
using Interpreter.Engine;
using Interpreter.Engine.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Semantics;

namespace Interpreter.Vhdl.Readers;

/// <summary>
/// <c>std.textio</c> (VHDL-2008 §16.4). Output: <c>write</c>, <c>hwrite</c>, <c>owrite</c>,
/// <c>bwrite</c> append to a <c>line</c> variable; <c>writeline(output, l)</c> prints it on the
/// same channel as <c>report</c> (<see cref="ReportBus"/>) and <c>writeline(f, l)</c> appends it to
/// a file the design opened for writing (C8). Input (G80): <c>readline(f, l)</c> takes the next
/// line of a file opened for reading (<see cref="TextioFiles"/>), <c>read</c>/<c>hread</c>/<c>oread</c>
/// consume the next value of the target's type from it. <c>file_open</c>/<c>file_close</c> (C9).
/// The text of a <c>line</c> lives beside its variable.
/// </summary>
public sealed class TextioCall : ISControl, ISimpleStatement
{
    /// <summary>
    /// The text accumulated in <paramref name="line"/> in this run (<see cref="Interpreter.Vhdl.Models.TextioRunState.LineTexts"/>),
    /// kept by what holds its value now (v3.2.7 G148): for a local of a subprogram, the cell of the current call (each
    /// call starts with an empty line, as GHDL's null access); for an object of the design, its run cell.
    /// </summary>
    private static StringBuilder TextOf(Ir.Values.EvalContext ctx, Variable line)
    {
        var (cell, o) = ctx.Locate(line);   // one walk of the calls running now (v3.2.8 S4)
        return ctx.Simulation.FrontEnd<Interpreter.Vhdl.Models.TextioRunState>().LineTexts.GetOrCreateValue((object?)cell ?? o);
    }

    private readonly string _procedure;

    /// <summary>The textio procedure (<c>write</c>, <c>writeline</c>…).</summary>
    internal string Procedure => _procedure;
    private readonly Variable _line;
    /// <summary>Text of a literal value (rendered once at analysis); null for an expression.</summary>
    private readonly string? _literal;
    /// <summary>The value expression (built once at analysis); null for a literal or <c>writeline</c>.</summary>
    private readonly Ir.IrExpr? _value;
    /// <summary>The value is a real by its static type: written as GHDL writes a real (v3.3.2 D, H7).</summary>
    private readonly bool _real;
    /// <summary>
    /// <c>write</c>'s optional arguments (LRM 16.4, v3.3.2 D, H8): <c>justified</c> (right unless <c>left</c>), <c>field</c>
    /// (null: 0), and a real's <c>digits</c> or a time's <c>unit</c> (ns when left out; <see cref="_time"/>).
    /// </summary>
    private readonly WriteFormat? _format;
    /// <summary>The value is a time by its static type: written in its unit (H8).</summary>
    private readonly bool _time;

    /// <summary><c>write</c>'s <c>justified</c>, <c>field</c> and <c>digits</c>/<c>unit</c>, compiled once.</summary>
    private sealed record WriteFormat(bool Right, Ir.IrExpr? Field, Ir.IrExpr? Digits, (long Fs, string Name) Unit);

    /// <summary>What the call reads among the design's objects: the value it writes (v3.2.5 D6).</summary>
    internal IEnumerable<object> ReadItems => _value is { } value ? [value] : [];

    /// <summary>The file of <c>readline</c>, <c>writeline</c> to a file, <c>file_open</c>, <c>file_close</c>; null otherwise.</summary>
    private readonly Variable? _file;
    /// <summary><c>file_open</c>: the file name (a literal or a string object), the mode and the status object (or null).</summary>
    private readonly string? _fileName;
    private readonly Variable? _fileNameObject;
    private readonly TextioFiles.Mode _mode;
    private readonly AssignmentTarget? _status;
    /// <summary>The object <c>read</c> fills; null otherwise.</summary>
    private readonly AssignmentTarget? _target;
    private readonly int _sourceLine;

    /// <inheritdoc/>
    public int SourceLine => _sourceLine;

    private TextioCall(string procedure, Variable line, string? literal, Ir.IrExpr? value,
        Variable? file = null, AssignmentTarget? target = null, int sourceLine = 0,
        string? fileName = null, Variable? fileNameObject = null, TextioFiles.Mode mode = TextioFiles.Mode.Read, AssignmentTarget? status = null,
        bool real = false, bool time = false, WriteFormat? format = null)
    {
        _procedure = procedure;
        _real = real;
        _time = time;
        _format = format;
        _fileName = fileName;
        _fileNameObject = fileNameObject;
        _mode = mode;
        _status = status;
        _line = line;
        _literal = literal;
        _value = value;
        _file = file;
        _target = target;
        _sourceLine = sourceLine;
    }

    /// <summary>Procedures handled here.</summary>
    public static bool Handles(string name) => name is "write" or "hwrite" or "owrite" or "bwrite" or "writeline" or "readline"
        or "read" or "hread" or "oread" or "file_open" or "file_close";

    /// <summary>Builds the call from its arguments.</summary>
    /// <exception cref="ParserException">Unsupported file, missing or undeclared arguments.</exception>
    public static TextioCall Create(string name, SimpleStatement call, AnalysisScope scope)
    {
        var args = call.CallArguments();
        int line = call.First.SourceLine;
        if (name == "file_close")
        {
            if (args.Count != 1 || args[0].Count != 1) throw new ParserException("'file_close' expects one file", call.First);
            return new TextioCall(name, null!, null, null, file: LineVariable(args[0][0], scope), sourceLine: line);
        }
        if (name == "file_open") return FileOpen(args, call, scope, line);
        if (args.Count < 2 || args[0].Count == 0 || args[1].Count == 0)
            throw new ParserException($"'{name}' expects a line and a value", call.First);
        if (name == "readline")
            return new TextioCall(name, LineVariable(args[1][0], scope), null, null, file: LineVariable(args[0][0], scope), sourceLine: line);
        if (name is "read" or "hread" or "oread")
        {
            string targetText = string.Join(' ', args[1].Select(t => t.Value));
            var target = AssignmentTarget.Resolve(targetText, scope) ?? throw ParserException.UndeclaredVariable(targetText, args[1][0]);
            return new TextioCall(name, LineVariable(args[0][0], scope), null, null, target: target, sourceLine: line);
        }
        if (name == "writeline")
            return new TextioCall(name, LineVariable(args[1][0], scope), null, null, sourceLine: line,
                file: args[0][0].Value.Equals("output", StringComparison.OrdinalIgnoreCase) ? null : LineVariable(args[0][0], scope));
        var value = args[1];
        // A string (`"…"`, `string'("…")`) is text; a bit-string literal or another qualified type
        // (`std_logic_vector'(x"A7")`) is a value, rendered in the procedure's radix.
        string qualifier = string.Concat(value.TakeWhile(t => t.Value != "(").Select(t => t.Value));
        bool text = value.Any(t => t.IsStringLiteral) && value.Where(t => t.IsStringLiteral).All(t => t.Value[0] == '"')
                    && (!qualifier.EndsWith('\'') || qualifier.Equals("string'", StringComparison.OrdinalIgnoreCase));
        if (text)
        {
            // string'("…") or "…" [& …]: rendered once by the shared report renderer.
            var literal = value.SkipWhile(t => !t.IsStringLiteral).Select(t => t.Value).ToList();
            if (literal.Count > 0 && literal[^1] == ")") literal.RemoveAt(literal.Count - 1);
            return new TextioCall(name, LineVariable(args[0][0], scope), ReportMessage.Compile(literal, scope).Render(Ir.Values.EvalContext.Elaboration(scope.Design)), null, sourceLine: line,
                format: Format(name, args, scope, line, time: false));
        }
        if (value.Count == 1 && value[0].Value is { Length: 3 } c && c[0] == '\'' && c[2] == '\'')
            return new TextioCall(name, LineVariable(args[0][0], scope), c[1].ToString(), null, sourceLine: line, format: Format(name, args, scope, line, time: false));
        var compiled = ExpressionCompiler.Compile(string.Join(' ', value.Select(t => t.Value)), scope, line);
        bool isTime = OverloadResolution.IsTime(compiled);
        return new TextioCall(name, LineVariable(args[0][0], scope), null, compiled, sourceLine: line, real: OverloadResolution.IsReal(scope, compiled),
            time: isTime, format: Format(name, args, scope, line, isTime));
    }

    /// <summary>
    /// <c>write(L, value, justified, field, digits|unit)</c>'s optional arguments (LRM 16.4, v3.3.2 D, H8); null when there are
    /// none and the value is not a time (it is written as it always was).
    /// </summary>
    /// <exception cref="ParserException"><c>justified</c> is not <c>left</c> or <c>right</c>, or a time's unit is not one.</exception>
    private static WriteFormat? Format(string name, IReadOnlyList<IReadOnlyList<Token>> args, AnalysisScope scope, int line, bool time)
    {
        (long Fs, string Name) ns = (PhysicalTime.UnitFs["ns"], "ns");
        if (args.Count <= 2) return time ? new WriteFormat(true, null, null, ns) : null;
        string Joined(int i) => string.Join(' ', args[i].Select(t => t.Value));
        string side = Joined(2);
        if (!side.Equals("left", StringComparison.OrdinalIgnoreCase) && !side.Equals("right", StringComparison.OrdinalIgnoreCase))
            throw new ParserException($"'{name}': justified is left or right (type side, LRM 16.4); '{side}' is neither", args[2][0]);
        var field = args.Count > 3 ? ExpressionCompiler.Compile(Joined(3), scope, line) : null;
        Ir.IrExpr? digits = null;
        var unit = ns;
        if (args.Count > 4 && time)
        {
            if (args[4].Count != 1 || !PhysicalTime.UnitFs.TryGetValue(args[4][0].Value, out long fs))
                throw new ParserException($"'{name}' of a time: the unit is one of {string.Join(", ", PhysicalTime.UnitFs.Keys)}; '{Joined(4)}' is not", args[4][0]);
            unit = (fs, args[4][0].Value);
        }
        else if (args.Count > 4) digits = ExpressionCompiler.Compile(Joined(4), scope, line);
        return new WriteFormat(side.Equals("right", StringComparison.OrdinalIgnoreCase), field, digits, unit);
    }

    // The text of the value now (H7/H8): a time in its unit, a real with its digits, anything else as before.
    private string Render(Ir.Values.EvalContext ctx)
    {
        var value = _value!.Evaluate(ctx);
        if (_time && _format is { } f && PhysicalTime.TryFs(value, out long fs)) return ValueImage.Time(fs, f.Unit.Fs, f.Unit.Name);
        if (_real && _format?.Digits is { } digits && ValueImage.TryDouble(value, out double real))
            return ValueImage.RealDigits(real, Natural(ctx, digits, "digits"));
        return ParseTrace.FormatValue(value, null, _procedure switch
        {
            "hwrite" => "to_hstring",
            "owrite" => "to_ostring",
            _ => "to_string",
        }, _real);
    }

    // A natural argument of write (field, digits), evaluated now.
    private int Natural(Ir.Values.EvalContext ctx, Ir.IrExpr argument, string what)
    {
        var value = argument.Evaluate(ctx);
        return HdlLiteral.TryInteger(value, out long n) && n is >= 0 and <= int.MaxValue ? (int)n
            : throw new SimulationRuntimeException($"'{_procedure}': {what} '{argument.Text}' is '{value}', not a natural (LRM 16.4)", _sourceLine);
    }

    /// <summary>
    /// <c>file_open([status,] f, name [, mode])</c>: the status form when the first argument is not a
    /// file. The mode is <c>read_mode</c> when left out (LRM 5.5.2).
    /// </summary>
    private static TextioCall FileOpen(IReadOnlyList<IReadOnlyList<Token>> args, SimpleStatement call, AnalysisScope scope, int line)
    {
        if (args.Count is < 2 or > 4 || args.Any(a => a.Count == 0))
            throw new ParserException("'file_open' expects ([status,] file, name [, mode])", call.First);
        var first = LineVariable(args[0][0], scope);
        bool withStatus = !string.Equals(first.TypeMark, "text", StringComparison.OrdinalIgnoreCase) && args.Count >= 3;
        int at = withStatus ? 1 : 0;
        var status = withStatus ? AssignmentTarget.Resolve(string.Join(' ', args[0].Select(t => t.Value)), scope) : null;
        var file = withStatus ? LineVariable(args[1][0], scope) : first;
        var nameArg = args[at + 1];
        string? literal = nameArg.FirstOrDefault(t => t.IsStringLiteral)?.Value.Trim('"');
        var nameObject = literal is null ? LineVariable(nameArg[^1], scope) : null;
        string modeWord = args.Count > at + 2 ? args[at + 2][^1].Value.ToLowerInvariant() : "read_mode";
        var mode = modeWord switch
        {
            "read_mode" => TextioFiles.Mode.Read,
            "write_mode" => TextioFiles.Mode.Write,
            "append_mode" => TextioFiles.Mode.Append,
            _ => throw new ParserException($"'file_open': the mode must be read_mode, write_mode or append_mode, not '{modeWord}'", args[at + 2][^1]),
        };
        return new TextioCall("file_open", null!, null, null, file: file, sourceLine: line,
            fileName: literal, fileNameObject: nameObject, mode: mode, status: status);
    }

    private static Variable LineVariable(Token name, AnalysisScope scope) =>
        scope.FirstOrDefault(v => v.Name.Equals(name.Value, StringComparison.OrdinalIgnoreCase))
        ?? throw ParserException.UndeclaredVariable(name.Value, name);

    /// <summary>Nothing to read: the call was parsed by <see cref="SimpleStatement"/>.</summary>
    public void Syntetize() { }

    /// <inheritdoc/>
    public SimulationEnd? Run(Ir.Values.EvalContext ctx)
    {
        if (_procedure == "file_close")
        {
            TextioFiles.Close(ctx, _file!);
            return null;
        }
        if (_procedure == "file_open")
        {
            TextioFiles.Open(ctx, _file!, _fileName ?? ctx.Read(_fileNameObject!)?.ToString()?.Trim('"') ?? string.Empty, _mode, _sourceLine);
            // OPEN_OK: a failure to open is a run-time error with its reason (TextioFiles), never a silent status.
            int ok = _status?.Base.EnumLiterals?.ToList().FindIndex(l => l.Equals("open_ok", StringComparison.OrdinalIgnoreCase)) ?? -1;
            _status?.Assign(ctx, ok >= 0 ? IrValue.Integer(ok) : IrValue.Text("open_ok"), _sourceLine);
            return null;
        }
        var text = TextOf(ctx, _line);
        if (_procedure == "readline")
        {
            text.Clear().Append(TextioFiles.ReadLine(ctx, _file!, _sourceLine));
            return null;
        }
        if (_procedure is "read" or "hread" or "oread")
        {
            string rest = text.ToString();
            var shape = ctx.ShapeOf(_target!.Base);
            object value = _procedure == "read" ? TextioFiles.Read(ref rest, shape, _sourceLine)
                : TextioFiles.ReadRadix(ref rest, shape, _procedure == "hread" ? 4 : 3, _sourceLine);
            text.Clear().Append(rest);
            _target.Assign(ctx, Interpreter.Vhdl.Lowering.VhdlValues.Of(value, shape), _sourceLine);
            return null;
        }
        if (_procedure == "writeline")
        {
            if (_file is null) ctx.Simulation.Reports.Emit(text.ToString(), severity: null);
            else TextioFiles.WriteLine(ctx, _file, text.ToString(), _sourceLine);
            text.Clear();
        }
        else
        {
            string piece = _literal ?? Render(ctx);
            text.Append(_format?.Field is { } field ? ValueImage.Justify(piece, _format.Right, Natural(ctx, field, "field")) : piece);
        }
        return null;
    }
}
