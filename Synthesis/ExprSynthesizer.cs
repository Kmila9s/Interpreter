using System.Globalization;
using Interpreter.Ir;
using Interpreter.Ir.Expressions;

namespace Interpreter.Synthesis;

/// <summary>
/// Where the objects of a body read from while it is synthesized: a loop parameter is a
/// constant, a variable reads its value so far, a subprogram formal reads its actual. Null from
/// both means the object's own net.
/// </summary>
internal interface ISynthFrame
{
    /// <summary>The value <paramref name="s"/> holds as a constant here (a loop parameter), or null.</summary>
    long? ConstantOf(IrSignal s);

    /// <summary>The net a read of <paramref name="s"/> gives here (a variable's value so far, a formal's actual), or null for its own net.</summary>
    Net? Read(IrSignal s);

    /// <summary>The net of a call of a user function (inlined), or null when it cannot be.</summary>
    Net? Call(IrFunctionCall call, ExprSynthesizer expressions);

    /// <summary>
    /// The actual a subprogram formal stands for here, with the caller's expressions to read it in
    /// (so a part of the formal is that part of the actual); null for anything else.
    /// </summary>
    (IrNode Node, ExprSynthesizer Caller)? Actual(IrSignal s);
}

/// <summary>
/// Turns an expression tree (<see cref="IrNode"/>) into cells (v3.2.4 G): one cell per operator,
/// IEEE functions lowered by <see cref="IEEEPrimitives"/>, indexed reads of memories as ROM/RAM
/// cells, constants folded. A construct it cannot draw throws <see cref="SynthesisUnsupported"/>.
/// </summary>
internal sealed class ExprSynthesizer(SynthesisContext ctx, ISynthFrame frame, string? sourceLine, int line) : IIrNodeVisitor<Net>
{
    /// <summary>The group (cell <c>SourceLine</c>) the cells belong to.</summary>
    public string? SourceLine { get; } = sourceLine;

    /// <summary>The source line, for diagnostics.</summary>
    public int Line { get; } = line;

    /// <summary>The context the cells go to.</summary>
    public SynthesisContext Context { get; } = ctx;

    /// <summary>The net of <paramref name="node"/>.</summary>
    public Net Of(IrNode node) => node.Accept(this);

    /// <summary>The integer value of <paramref name="node"/> when it is a constant here, else null.</summary>
    public long? Fold(IrNode node) => node switch
    {
        IrConst c => Number(c.Value),
        IrRef { Signal: { } s } => frame.ConstantOf(s) ?? (s.Kind is IrObjectKind.Constant or IrObjectKind.Generic && s.StaticValue is { } v ? Number(v) : null),
        IrUnary { Op: IrOp.Negate } u => Fold(u.Operand) is long x ? -x : null,
        IrUnary { Op: IrOp.Identity } u => Fold(u.Operand),
        IrBinary b when Fold(b.Left) is long l && Fold(b.Right) is long r => FoldBinary(b.Op, b.Symbol, l, r),
        _ => null,
    };

    /// <summary>
    /// <paramref name="l"/> <paramref name="op"/> <paramref name="r"/> by the simulator's integer rule
    /// (<see cref="Models.IntegerArithmetic"/>); null when it is not folded here: a zero divisor
    /// (the simulator's run-time error, left to the netlist's divider cell), an exponent out of
    /// 0..62 or a power beyond 64 bits, or an operator that is not arithmetic.
    /// </summary>
    private static long? FoldBinary(IrOp op, string symbol, long l, long r) => op switch
    {
        IrOp.Div or IrOp.Mod or IrOp.Rem when r == 0 => null,
        IrOp.Pow when r is < 0 or >= 63 => null,
        IrOp.Pow => Models.LogicVector.Apply(symbol, l, r) is var p && p >= long.MinValue && p <= long.MaxValue ? (long)p : null,
        IrOp.Add or IrOp.Sub or IrOp.Mul or IrOp.Div or IrOp.Mod or IrOp.Rem => Models.IntegerArithmetic.Apply(symbol, l, r),
        _ => null,
    };

    private static long? Number(object? value) => Models.HdlLiteral.TryInteger(value, out long n) ? n : null;

    public Net Visit(IrConst node)
    {
        string text = node.Value switch
        {
            bool b => b ? "1" : "0",
            null => node.Text,
            var v => v.ToString() ?? node.Text,
        };
        // An integer is its bits at the width of its value (L2, v3.2.7): its decimal text would read as bits.
        if (node.Type == IrTypeKind.Integer && Number(node.Value) is long n)
            return ctx.Integer(n, node.Width is > 0 and < 64 ? node.Width : SynthWidth.RangeBits(Math.Min(n, 0), Math.Max(n, 0)));
        // An enumeration literal takes its type's encoding, as an object of the type does (SynthWidth).
        int width = node.Type == IrTypeKind.Enum ? SynthWidth.Enum(node.EnumLiterals) : Math.Max(1, node.Width is > 0 and < 64 ? node.Width : WidthOfText(text));
        return ctx.Constant(text, width);
    }

    private static int WidthOfText(string text) => text.All(c => c is '0' or '1' or 'U' or 'X' or 'Z' or '-' or 'L' or 'H' or 'W') ? text.Length : 1;

    public Net Visit(IrRef node)
    {
        if (node.Signal is not { } s) return ctx.NetOf(ctx.Undescribed(node.Name, node.Width));
        if (frame.ConstantOf(s) is long k) return ctx.ObjectConstant(s, k.ToString(CultureInfo.InvariantCulture));
        if (frame.Read(s) is { } read) return read;
        if (s.Kind is IrObjectKind.Constant or IrObjectKind.Generic && s.StaticValue is { Length: > 0 } value)
            return ctx.ObjectConstant(s, value);
        return ctx.NetOf(s);
    }

    public Net Visit(IrIndex node)
    {
        int width = Math.Max(1, node.Width);
        long? fixedIndex = Fold(node.Index);
        if (node.Source is IrRef { Signal: { } formal } && frame.Actual(formal) is { } actual)
        {
            // A part of a formal is that part of its actual, read where the call is.
            if (fixedIndex is long at) return actual.Caller.Of(node with { Source = actual.Node, Index = Ir.Vhdl.VhdlExpressionTree.Number(at) });
            var whole = actual.Caller.Of(actual.Node);
            return Select(whole, Of(node.Index), width, formal.Name);
        }
        var (signal, source) = SourceOf(node.Source);
        if (fixedIndex is long k && signal is not null)
        {
            // An element whose type has no width of its own in the IR (an integer of an array of integers): the array's
            // element width (v3.2.8 L2; before, one bit: COEFFICIENTS(i) of a FIR read as its lowest bit).
            if (node.Width <= 0 && signal.ElementWidth > 1) width = signal.ElementWidth;
            var y = ctx.NewInternal(width, SourceLine);
            ctx.AddCell(CellKind.BUF, [new Pin("A", source.Id)], [new Pin("Y", y.Id)], SourceLine,
                SynthWidth.PartAttributes("slice", $"{k}:{k}", signal));
            if (signal.ElementSigned) ctx.MarkSigned(y);
            return y;
        }
        var sel = Of(node.Index);
        if (signal is { ElementWidth: > 0 } memory)
        {
            if (memory.Kind == IrObjectKind.Constant && memory.StaticValue is { } bits
                && bits.Length >= memory.ElementWidth && bits.Length % memory.ElementWidth == 0)
            {
                int n = bits.Length / memory.ElementWidth;
                var inputs = new List<Pin>(n + 1) { new("Sel", sel.Id) };
                for (int i = 0; i < n; i++) inputs.Add(new Pin($"D{i}", ctx.Constant(bits.Substring(i * memory.ElementWidth, memory.ElementWidth), memory.ElementWidth).Id));
                var rom = ctx.NewInternal(memory.ElementWidth, SourceLine);
                ctx.AddCell(CellKind.ROM_LOOKUP, inputs, [new Pin("Y", rom.Id)], SourceLine, new Dictionary<string, string>
                {
                    ["N"] = n.ToString(CultureInfo.InvariantCulture),
                    ["Element"] = memory.ElementWidth.ToString(CultureInfo.InvariantCulture),
                    ["Source"] = memory.Name,
                });
                return rom;
            }
            var ram = ctx.NewInternal(memory.ElementWidth, SourceLine);
            var attrs = new Dictionary<string, string>
            {
                ["Element"] = memory.ElementWidth.ToString(CultureInfo.InvariantCulture),
                ["Source"] = memory.Name,
            };
            if (memory.Length > 0) attrs["N"] = memory.Length.ToString(CultureInfo.InvariantCulture);
            ctx.AddCell(CellKind.RAM_READ, [new Pin("Src", source.Id), new Pin("Sel", sel.Id)], [new Pin("Y", ram.Id)], SourceLine, attrs);
            if (memory.ElementSigned) ctx.MarkSigned(ram);
            return ram;
        }
        // A bit of a vector chosen while running: a selector cell over the source vector.
        return Select(source, sel, width, signal?.Name ?? source.Name);
    }


    /// <summary>An element chosen while running: a selector cell over <paramref name="source"/>.</summary>
    private Net Select(Net source, Net sel, int width, string name)
    {
        var y = ctx.NewInternal(width, SourceLine);
        ctx.AddCell(CellKind.RAM_READ, [new Pin("Src", source.Id), new Pin("Sel", sel.Id)], [new Pin("Y", y.Id)], SourceLine,
            new Dictionary<string, string> { ["Element"] = width.ToString(CultureInfo.InvariantCulture), ["Source"] = name });
        return y;
    }

    /// <summary>Bits <paramref name="high"/>..<paramref name="low"/> of a computed value: a BUF that cuts them (attribute <c>Op=slice</c>).</summary>
    private Net Cut(Net source, int high, int low, int width)
    {
        var y = ctx.NewInternal(width, SourceLine);
        ctx.AddCell(CellKind.BUF, [new Pin("A", source.Id)], [new Pin("Y", y.Id)], SourceLine, new Dictionary<string, string>
        {
            ["Op"] = "slice",
            ["Range"] = $"{high}:{low}",
        });
        return y;
    }

    public Net Visit(IrSlice node)
    {
        if (Fold(node.Left) is not long l || Fold(node.Right) is not long r)
            throw new SynthesisUnsupported(Line, $"slice of '{(node.Source as IrRef)?.Name ?? "an expression"}'", "its bounds are not constant here");
        if (node.Source is IrRef { Signal: { } formal } && frame.Actual(formal) is { } actual)
            return actual.Caller.Of(node with { Source = actual.Node, Left = Ir.Vhdl.VhdlExpressionTree.Number(l), Right = Ir.Vhdl.VhdlExpressionTree.Number(r) });
        var (signal, whole) = SourceOf(node.Source);
        int high = (int)Math.Max(l, r), low = (int)Math.Min(l, r);
        return Cut(whole, high, low, high - low + 1);
    }

    /// <summary>The object an index or slice reads (null when it is not a described object) and its net.</summary>
    private (IrSignal? Signal, Net Whole) SourceOf(IrNode source) => source switch
    {
        IrRef { Signal: { } s } r => (s, Visit(r)),
        _ => (null, Of(source)),
    };

    public Net Visit(IrField node)
    {
        var baseNet = Of(node.Source);
        // A field of a record object (`r.valid`, `r.a.b`): the net its register drives, named after it.
        if (IsObjectField(node)) return ctx.UniqueNetFor($"{baseNet.Name}.{node.Field}", Math.Max(1, node.Width));
        // A field of a record value computed here — an element read while running (`t(i).valid`), a call's result —: its
        // bits cut from that value (v3.2.8 L2; before, a net nothing drove, so the read and the table behind it vanished).
        if (node.Offset >= 0 && node.Width > 0 && node.Offset + node.Width <= baseNet.Width)
        {
            int high = baseNet.Width - 1 - node.Offset;
            return Cut(baseNet, high, high - node.Width + 1, node.Width);
        }
        throw new SynthesisUnsupported(Line, $"field '{node.Field}' of a {baseNet.Width}-bit value",
            node.Offset < 0 ? "the record's layout is not known here" : $"the field (bits {node.Offset}..{node.Offset + node.Width - 1} from the left) does not fit in it");
    }

    // True for `r.f`, `r.f.g`: fields of a record object, each a net of its own.
    private static bool IsObjectField(IrField node) => node.Source switch
    {
        IrRef => true,
        IrField inner => IsObjectField(inner),
        _ => false,
    };

    public Net Visit(IrUnary node)
    {
        bool integer = node.Type == IrTypeKind.Integer || node.Operand.Type == IrTypeKind.Integer;
        // A negative integer literal (`-3`) is its value in bits (L2, v3.2.7).
        if (integer && node.Op == IrOp.Negate && Fold(node) is long k)
            return ctx.Integer(k, SynthWidth.RangeBits(Math.Min(k, 0), Math.Max(k, 0)));
        var a = Of(node.Operand);
        switch (node.Op)
        {
            case IrOp.Identity:
                return a;
            case IrOp.Negate:
            {
                // The negation of a non-negative integer takes a sign bit more, and is signed.
                if (integer && !ctx.IsSigned(a)) a = ctx.Widen(a, a.Width + 1, SourceLine);
                var y = ctx.NewInternal(a.Width, SourceLine);
                ctx.AddCell(CellKind.SUB, [new Pin("A", ctx.Constant("0", a.Width).Id), new Pin("B", a.Id)], [new Pin("Y", y.Id)], SourceLine,
                    new Dictionary<string, string> { ["Op"] = "-" });
                if (integer) ctx.MarkSigned(y);
                return y;
            }
            default:
            {
                var (kind, width) = node.Op switch
                {
                    IrOp.Not => (CellKind.NOT, a.Width),
                    IrOp.Abs or IrOp.Condition => (CellKind.BUF, node.Op == IrOp.Condition ? 1 : a.Width),
                    IrOp.And => (CellKind.AND, 1),
                    IrOp.Or => (CellKind.OR, 1),
                    IrOp.Nand => (CellKind.NAND, 1),
                    IrOp.Nor => (CellKind.NOR, 1),
                    IrOp.Xor => (CellKind.XOR, 1),
                    IrOp.Xnor => (CellKind.XNOR, 1),
                    _ => throw new SynthesisUnsupported(Line, $"operator '{node.Symbol}'", "a one-operand operator synthesis does not draw"),
                };
                var y = ctx.NewInternal(width, SourceLine);
                var attrs = new Dictionary<string, string> { ["Op"] = node.Symbol };
                if (node.Op is not (IrOp.Not or IrOp.Abs or IrOp.Condition)) attrs["Reduction"] = "true";
                ctx.AddCell(kind, [new Pin("A", a.Id)], [new Pin("Y", y.Id)], SourceLine, attrs);
                return y;
            }
        }
    }

    public Net Visit(IrBinary node)
    {
        if (Fold(node) is long folded && node.Type == IrTypeKind.Integer)
            return ctx.Integer(folded, Math.Max(1, node.Width is > 0 and < 64 ? node.Width : 32));
        // `x = '1'` on one bit is x itself (a condition, an enable): no comparator.
        if (node.Op == IrOp.Eq && node.Right is IrConst { Value: var one } && (one?.ToString() ?? "").Trim('\'') == "1" && Of(node.Left) is { Width: 1 } bit)
            return bit;
        var a = Of(node.Left);
        var b = Of(node.Right);
        // A concatenation of constants is one constant (its bits side by side).
        if (node.Op == IrOp.Concat && ConstantBits(a) is { } left && ConstantBits(b) is { } right)
            return ctx.Constant(left + right, left.Length + right.Length);
        var kind = Kind(node.Op);
        // Two integers meet at one width, each extended by its own sign (L2, v3.2.7): `phase = 3` compares the value 3
        // on every bit, and `x + (-1)` adds a negative number, as the 32-bit integers GHDL hands to yosys.
        if (node.Left.Type == IrTypeKind.Integer && node.Right.Type == IrTypeKind.Integer && kind != CellKind.CONCAT)
        {
            int common = Math.Max(a.Width, b.Width);
            a = ctx.Widen(a, common, SourceLine);
            b = ctx.Widen(b, common, SourceLine);
        }
        // S15: a concatenation is as wide as its parts together (the IR's one width rule).
        int width = Math.Max(1, IrOps.ResultWidth(node.Op, a.Width, b.Width,
            node.Left.Type == IrTypeKind.Integer, node.Right.Type == IrTypeKind.Integer));
        // A product of two integers holds every value of its operands' widths together, up to the 32 bits GHDL computes
        // integers on (wreduce keeps those): `k * 8` with k in 0 to 3 is 5 bits, not the 4 of the wider operand (v3.2.7 L8).
        if (kind == CellKind.MUL && node.Left.Type == IrTypeKind.Integer && node.Right.Type == IrTypeKind.Integer)
            width = Math.Max(width, Math.Min(a.Width + b.Width, 32));
        return ctx.Gate(kind, node.Symbol, a, b, width, SourceLine, signedDividend: kind is CellKind.DIV or CellKind.MOD && SignedValue(node.Left));
    }

    /// <summary>
    /// Whether <paramref name="node"/> is signed by its type, as GHDL hands it to yosys: an integer object that takes
    /// negative values (or has no range), a <c>signed</c> vector, and any integer expression (computed on the base type).
    /// </summary>
    private static bool SignedValue(IrNode node) => node switch
    {
        IrRef { Signal: { } s } => s.Type == IrTypeKind.Integer ? SynthWidth.IsSigned(s) : s.Signed,
        _ => node.Type == IrTypeKind.Integer,
    };

    /// <summary>The bits of a constant net as written, exactly as wide as the net; null for anything else.</summary>
    private static string? ConstantBits(Net net) =>
        net.Origin == NetOrigin.Constant && net.ConstValue?.Trim('"', '\'') is { } bits
        && bits.Length == net.Width && Models.StdLogic.IsVector(bits) ? bits : null;

    /// <summary>The cell of a two-operand operator (a concatenation is a CONCAT joining its inputs, attribute <c>Op=&amp;</c>).</summary>
    internal static CellKind Kind(IrOp op) => op switch
    {
        IrOp.And => CellKind.AND,
        IrOp.Nand => CellKind.NAND,
        IrOp.Or => CellKind.OR,
        IrOp.Nor => CellKind.NOR,
        IrOp.Xor => CellKind.XOR,
        IrOp.Xnor => CellKind.XNOR,
        IrOp.Add => CellKind.ADD,
        IrOp.Sub => CellKind.SUB,
        IrOp.Mul => CellKind.MUL,
        IrOp.Div => CellKind.DIV,
        IrOp.Pow => CellKind.POW,
        IrOp.Mod or IrOp.Rem => CellKind.MOD,
        IrOp.Sll or IrOp.Sla => CellKind.SHL,
        IrOp.Srl or IrOp.Sra => CellKind.SHR,
        IrOp.Rol => CellKind.ROL,
        IrOp.Ror => CellKind.ROR,
        IrOp.Eq or IrOp.MatchEq => CellKind.EQ,
        IrOp.Ne or IrOp.MatchNe => CellKind.NEQ,
        IrOp.Lt => CellKind.LT,
        IrOp.Le => CellKind.LTE,
        IrOp.Gt => CellKind.GT,
        IrOp.Ge => CellKind.GTE,
        IrOp.Concat => CellKind.CONCAT,
        _ => throw new InvalidOperationException($"internal: the operator {op} has no two-operand cell"),
    };

    public Net Visit(IrFunctionCall node)
    {
        if (!node.IsStandard)
        {
            if (frame.Call(node, this) is { } inlined) return inlined;
            // A body that could not be inlined, or shaped, was reported with its cause (one diagnostic per site, v3.2.7 L8).
            if (node.Callee is null && node.ShapedBy is null)
                ctx.AddDiagnostic("UserFunctionBlackBox",
                    $"function \"{node.Name}\" at line {Line} is drawn as an opaque constant: its body is not available (declared only, or in a package Kmila did not read)",
                    SourceLine, DiagnosticSeverity.Info);
            return ctx.Constant($"UserFunction-{node.Name}", Math.Max(1, node.Width));
        }
        var args = node.Arguments.Select(a => a is null ? ctx.Constant("@open", 1) : Of(a)).ToList();
        if (IEEEPrimitives.TryLower(node.Name, new IEEEPrimitiveArgs(args, ctx, SourceLine)) is { } lowered) return lowered.OutputNet;
        ctx.AddDiagnostic("UnknownIEEEFunction",
            $"no synthesis model for the library function \"{node.Name}\" (line {Line}): drawn as a constant placeholder; the simulation evaluates it",
            SourceLine);
        return ctx.Constant($"@{node.Name}", Math.Max(1, node.Width));
    }

    public Net Visit(IrEdge node)
    {
        var clk = Of(node.Clock);
        var y = ctx.NewInternal(1, SourceLine);
        ctx.AddCell(CellKind.EDGE_DETECT, [new Pin("CLK", clk.Id)], [new Pin("Y", y.Id)], SourceLine,
            new Dictionary<string, string> { ["Edge"] = node.Rising ? "rising" : "falling" });
        return y;
    }

    public Net Visit(IrAttribute node)
    {
        var src = Of(node.Signal);
        switch (node.Kind)
        {
            case IrAttributeKind.Event:
            {
                var y = ctx.NewInternal(1, SourceLine);
                ctx.AddCell(CellKind.EDGE_DETECT, [new Pin("CLK", src.Id)], [new Pin("Y", y.Id)], SourceLine,
                    new Dictionary<string, string> { ["Edge"] = "any" });
                return y;
            }
            case IrAttributeKind.LastValue:
            {
                var y = ctx.NewInternal(src.Width, SourceLine);
                ctx.AddCell(CellKind.LAST_VALUE, [new Pin("Src", src.Id)], [new Pin("Y", y.Id)], SourceLine);
                return y;
            }
            case IrAttributeKind.Stable:
            {
                var y = ctx.NewInternal(1, SourceLine);
                var attrs = node.TimeFs is long fs
                    ? new Dictionary<string, string> { ["TimeNs"] = (fs / (double)Models.PhysicalTime.FsPerNs).ToString(CultureInfo.InvariantCulture) }
                    : null;
                ctx.AddCell(CellKind.STABLE, [new Pin("Src", src.Id)], [new Pin("Y", y.Id)], SourceLine, attrs);
                return y;
            }
            default:
                return ctx.UniqueNetFor($"attr_{src.Name}__active", 1);
        }
    }

    public Net Visit(IrAggregate node)
    {
        int width = Math.Max(1, node.Width);
        // (others => c) and positional constants fold to one constant.
        if (node.Elements is [{ Choices: [IrChoiceOthers], Value: IrConst only }] && Bits(only) is { Length: 1 } bit)
            return ctx.Constant(new string(bit[0], width), width);
        if (node.Elements.All(e => e.Choices is null && e.Value is IrConst) && string.Concat(node.Elements.Select(e => Bits((IrConst)e.Value))) is { Length: > 0 } joined)
            return ctx.Constant(joined, joined.Length);
        // A table of integers (`(16384, 15137, -6270)`): each element folds to a number, its bits at the element's width.
        if (node.Elements.Count > 0 && width % node.Elements.Count == 0 && node.Elements.All(e => e.Choices is null && e.Value.Type == IrTypeKind.Integer)
            && node.Elements.Select(e => Fold(e.Value)).ToList() is var values && values.All(v => v is not null))
        {
            int element = width / node.Elements.Count;
            string table = string.Concat(values.Select(v => Interpreter.Models.LogicVector.FromInteger(v!.Value, element)));
            return ctx.Constant(table, width);
        }
        var net = ctx.NewInternal(width, SourceLine);
        ctx.AddDiagnostic("Aggregate", $"aggregate at line {Line} with values read while running is drawn as an opaque {width}-bit net", SourceLine, DiagnosticSeverity.Info);
        return net;
    }

    private static string? Bits(IrConst c) => c.Value is string s && s.All(ch => ch is '0' or '1' or 'U' or 'X' or 'Z' or '-' or 'L' or 'H' or 'W') ? s : null;

    public Net Visit(IrNow node) => ctx.UniqueNetFor("now", 64);

    public Net Visit(IrOpaque node) => throw new SynthesisUnsupported(Line, $"expression '{node.Text}'", node.Reason);
}
