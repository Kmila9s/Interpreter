using Parser.Models;
using Interpreter.Vhdl.Analysis;
using Interpreter.Vhdl.Models;
using Interpreter.Vhdl.Readers;
using Interpreter.Ir;
using Interpreter.Ir.Statements;

namespace Interpreter.Vhdl.Lowering;

/// <summary>
/// Lowers a parsed VHDL design unit (<see cref="Entity"/> with its architecture) to the
/// language-neutral <see cref="IrDesign"/>: one <see cref="IrSignal"/> per port, generic,
/// body object and process variable, and one <see cref="IrProcess"/> per concurrent unit
/// (generates unrolled), with its sensitivity. The parsed objects stay the run's value cells,
/// held by each run's <see cref="SignalStore"/>, by the number <see cref="DesignCells"/> gives each object.
/// </summary>
public static class VhdlDesignAdapter
{
    /// <summary>The language id of the designs this adapter lowers (<see cref="IrDesign.Language"/>; the front-end's <c>HdlLanguages.Vhdl.Id</c>).</summary>
    public const string LanguageId = "vhdl";

    // One description per design unit: every reader (the engine, the stimulus builder, synthesis,
    // the flow diagrams) shares it, so expressions bind to one scope (v3.2.4 D). Lowering binds each
    // IrExpr's scope («the first wins»), so it runs once even when two threads ask at once (v3.2.7 C7b):
    // the table may make two Lazy, but publishes one, and only the published one lowers.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Entity, Lazy<IrDesign>> Described = new();

    /// <summary>
    /// The IR of <paramref name="entity"/>, whose elaborated lines come from <paramref name="lineMap"/>;
    /// lowered once per unit. An entity without an architecture lowers to its interface
    /// (<see cref="IrDesign.HasBody"/> false).
    /// </summary>
    public static IrDesign From(Entity entity, ElaborationLineMap? lineMap = null)
    {
        var design = Described.GetValue(entity, e => new Lazy<IrDesign>(() => Lower(e, lineMap), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        if (!ReferenceEquals(design.LineMap, lineMap))
            throw new InvalidOperationException(
                $"internal: design '{entity.Name}' was already described with another elaboration line map (a unit belongs to one parse)");
        return design;
    }

    /// <summary>
    /// The interface of a unit known only by its declaration (an entity another file declares,
    /// read by the registry's scan): its ports and generics, no body.
    /// </summary>
    public static IrDesign Interface(DesignContext load, string name, IEnumerable<Variable> ports, IEnumerable<Variable> generics)
    {
        var cells = new Dictionary<IrSignal, Variable>();
        var scope = new VhdlScope();
        IrSignal Lower(Variable v, IrObjectKind kind)
        {
            var signal = VhdlTypes.SignalOf(v, kind, numericIsBit: load.Packages.NumericIsBit,
                origin: kind == IrObjectKind.Port ? TypeOrigin(load, null, v) : null);
            cells[signal] = v;
            scope.Bind(v, signal);
            return signal;
        }
        var portList = ports.Where(p => p is not null).Select(p => Lower(p, IrObjectKind.Port)).ToList();
        return new IrDesign
        {
            Runtime = load,
            Language = LanguageId,
            Logic = Interpreter.Vhdl.Semantics.Std1164.Instance,
            Name = name,
            Ports = portList,
            Generics = [.. generics.Where(g => g is not null).Select(g => Lower(g, IrObjectKind.Generic))],
            Cells = new DesignCells(cells, portList, runnable: false),
            Scope = scope,
            HasBody = false,
        };
    }

    /// <summary>
    /// The package that declares the type of port <paramref name="v"/> (<see cref="IrType.Origin"/>, v3.3.2 F): one the
    /// unit's context clause names first (the LRM makes a port's type visible there), else the only package of the load
    /// that declares it; null for a standard type (std_logic_1164, numeric_std…), one the unit declares or none found.
    /// </summary>
    private static string? TypeOrigin(DesignContext load, Visibility? visibility, Variable v)
    {
        string? name = v.EnumTypeName ?? v.Layout?.TypeName ?? v.TypeMark;
        if (string.IsNullOrWhiteSpace(name) || load.Packages.PackageType(name) is null) return null;
        var declaring = load.Packages.RegionsDeclaring(name).OfType<string>()
            .Where(p => load.Packages.TypeIn(p, name) is not null && !StandardLibraries.IsStandard(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return visibility?.Uses.Select(u => u.Package).FirstOrDefault(u => declaring.Contains(u, StringComparer.OrdinalIgnoreCase))
            ?? (declaring.Count == 1 ? declaring[0] : null);
    }

    private static IrDesign Lower(Entity entity, ElaborationLineMap? lineMap)
    {
        var arch = entity.Architecture;
        var cells = new Dictionary<IrSignal, Variable>();
        var scope = new VhdlScope();
        bool numericIsBit = entity.Design.Packages.NumericIsBit;
        // The objects of the top in order — its ports, then its own signals (the inlined ones hold the separator) — to place
        // every flat object back in its scope (v3.3.2 B).
        var places = entity.Design.Scopes;
        // The copies of the generates the parser elaborates itself (those without declarations): scopes, even empty.
        foreach (var copy in GenerateBlock.CopiesOf(arch?.Tasks ?? [])) places.RegisterCopy(copy);
        List<string> topNames = [.. entity.Ports.Where(p => p is not null).Select(p => p.Name),
            .. (arch?.Signals ?? []).Select(s => s.Name).Where(n => !n.Contains("__", StringComparison.Ordinal))];
        IrSignal Lower(Variable v, IrObjectKind kind)
        {
            var signal = VhdlTypes.SignalOf(v, kind, numericIsBit: numericIsBit,
                origin: kind == IrObjectKind.Port ? TypeOrigin(entity.Design, entity.Visibility, v) : null,
                // An implicit signal (`S'delayed(T)`) is no declared object: it has no place in a scope (GHDL dumps none).
                place: kind is IrObjectKind.Port or IrObjectKind.Signal or IrObjectKind.Constant && v is not ImplicitSignal ? places.Place(v.Name, topNames) : null);
            cells[signal] = v;
            scope.Bind(v, signal);
            return signal;
        }

        var ports = entity.Ports.Where(p => p is not null).Select(p => Lower(p, IrObjectKind.Port)).ToList();
        var generics = entity.Generics.Where(g => g is not null).Select(g => Lower(g, IrObjectKind.Generic)).ToList();
        if (arch is null)
            return new IrDesign
            {
                Runtime = entity.Design,
                Language = LanguageId,
                Logic = Interpreter.Vhdl.Semantics.Std1164.Instance,
                Name = entity.Name,
                Ports = ports,
                Generics = generics,
                LineMap = lineMap,
                Cells = new DesignCells(cells, ports, runnable: false),
                Scope = scope,
                HasBody = false,
            };
        // An alias of an object is not an object of its own (G138): its references read and write the target.
        // Nor is an enumeration literal (a value: GHDL dumps none, UI queue M3).
        var signals = arch.Signals.Where(s => s.AliasOf is null && s is not EnumLiteral).Select(s => Lower(s, s.IsConstant ? IrObjectKind.Constant : IrObjectKind.Signal)).ToList();
        // The implicit signals the statements read (`S'delayed(T)`, LRM 16.2.3, G145) are signals of the design,
        // each driven by its equivalent process (`R <= transport S after T`), a concurrent unit like any other.
        // A concurrent assignment is lowered once, here: its body gives both what it reads and its unit.
        // The signals of each copy of a generate's body (v3.2.8 L2): described so that its statements name them apart (one
        // object per iteration); the run reads them through the parser's objects, as before.
        foreach (var local in GenerateBlock.LocalsOf(arch.Tasks)) scope.Declare(local, v => VhdlTypes.SignalOf(v, IrObjectKind.Signal, numericIsBit: numericIsBit));
        var tasks = GenerateBlock.Flatten(arch.Tasks).Select(t => (Task: t, Body: t is IAssignment ? VhdlStatementLowering.Lower([t]) : null)).ToList();
        var implicitSignals = tasks.SelectMany(t => IrWalk.Descendants(t.Body ?? (t.Task as Process)?.Statements ?? []))
            .SelectMany(s => VhdlReads.Objects(s.ReadItems)).OfType<ImplicitSignal>().Distinct().ToList();
        signals.AddRange(implicitSignals.Select(r => Lower(r, IrObjectKind.Signal)));
        tasks.AddRange(implicitSignals.Select(r => (Task: (object)r.Driver, Body: (IReadOnlyList<IrStatement>?)null)));

        // Sensitivity lists name objects of the architecture scope (compared by name, as VHDL does).
        var byName = new Dictionary<Variable, IrSignal>();
        foreach (var signal in ports.Concat(signals)) byName.TryAdd(cells[signal], signal);
        List<IrSignal> Named(IEnumerable<Variable> read) =>
            [.. read.Select(v => byName.GetValueOrDefault(v)).OfType<IrSignal>().Distinct()];

        HashSet<Variable> objectCells = [.. ports.Concat(signals).Select(s => cells[s])];
        // The names a statement reads: the objects, and the aliases that stand for them (G138).
        HashSet<Variable> readable = [.. objectCells, .. arch.Signals.Where(s => s.AliasOf is not null)];
        var processes = tasks
            .Select(t => ProcessOf(t.Task, t.Body, readable, Named, Lower))
            .ToList();
        foreach (var process in processes) IrBind.Body(process.Body, scope);
        // A process's `for` parameters hold their values in the run too (v3.2.7 C3b): a cell each, like its variables.
        var loopParameters = processes.SelectMany(p => IrWalk.Descendants(p.Body)).OfType<IrLoop>()
            .Select(Interpreter.Vhdl.Lowering.VhdlForRange.ParameterOf).OfType<Variable>().Distinct()
            .Select(v => { var signal = scope.Resolve(v)!; cells[signal] = v; return signal; }).ToList();
        var visible = new AnalysisScope(entity.Design, [.. objectCells, .. generics.Select(g => cells[g])]);

        return new IrDesign
        {
            Runtime = entity.Design,
            Language = LanguageId,
            Logic = Interpreter.Vhdl.Semantics.Std1164.Instance,
            Name = entity.Name,
            ScopeTree = places.Tree(ports.Concat(signals).Select(s => s.Place).OfType<IrPlace>(),
                flat => ports.Concat(signals).Any(s => string.Equals(s.Name, flat, StringComparison.OrdinalIgnoreCase))),
            Ports = ports,
            Generics = generics,
            Signals = signals,
            Processes = processes,
            LineMap = lineMap,
            // Built last: the process variables are lowered with the processes.
            Cells = new DesignCells(cells, ports.Concat(signals)),
            LoopParameters = loopParameters,
            Scope = scope,
            BodyName = arch.Name,
            Instances = [.. arch.Instances.Select(i => VhdlInstance.Lower(i, scope, visible))],
        };
    }

    /// <summary>The signals read by the actuals of <paramref name="call"/>'s <c>in</c> and <c>inout</c> formals (LRM 11.4).</summary>
    private static IEnumerable<Variable> InputSignals(ProcedureCallStatement call) => VhdlReads.Signals(call.InputReads ?? [], call.Scope);

    /// <summary>
    /// The concurrent unit <paramref name="task"/> (a process or a concurrent statement); <paramref name="lowered"/>
    /// is the body of a concurrent assignment, already lowered.
    /// </summary>
    private static IrProcess ProcessOf(object task, IReadOnlyList<IrStatement>? lowered, HashSet<Variable> objects,
        Func<IEnumerable<Variable>, List<IrSignal>> named, Func<Variable, IrObjectKind, IrSignal> lower)
    {
        switch (task)
        {
            case Process { IsEquivalent: true, Tasks: [ProcedureCallStatement call], FirstWait: not null } p:
                // G120 (LRM 11.4): a concurrent call of a procedure that waits is a process without a
                // sensitivity list: the call, then `wait on` the signals of its in/inout actuals.
                return new IrProcess
                {
                    Label = p.Label,
                    SourceLine = p.SourceLine,
                    Origin = IrProcessOrigin.Equivalent,
                    SensitivityKind = IrSensitivityKind.Wait,
                    Body = [.. p.Statements, VhdlWaits.OnSignals(InputSignals(call), [], call.SourceLine)],
                };
            case Process p:
                bool waits = p.FirstWait is not null;
                // A list that names parts of signals (C6): their signals, and the parts that filter their events.
                var partSignals = p.SensitiveParts.Select(x => x.Signal).Where(s => !p.SensitiveList.Contains(s)).ToList();
                return new IrProcess
                {
                    Label = p.Label,
                    SourceLine = p.SourceLine,
                    Origin = p.IsEquivalent ? IrProcessOrigin.Equivalent : IrProcessOrigin.Written,
                    SensitivityKind = waits ? IrSensitivityKind.Wait
                        : p.SensitiveToAll ? IrSensitivityKind.All
                        : p.IsEquivalent ? IrSensitivityKind.Implicit
                        : IrSensitivityKind.Explicit,
                    Sensitivity = waits ? [] : named([.. p.SensitiveList, .. partSignals]),
                    SensitivityPartReads = waits ? [] : [.. p.SensitiveParts.Select(s => s.Value)],
                    PartSignals = waits ? [] : named(partSignals),
                    Variables = [.. p.Variables.Where(v => v.AliasOf is null && v is not EnumLiteral).Select(v => lower(v, v.IsConstant ? IrObjectKind.Constant : IrObjectKind.Variable))],
                    // R1 under rule 26: a process with a list that also waits keeps the list as its final wait.
                    Body = waits && p.HasSensitivityList
                        ? [.. p.Statements, VhdlWaits.OnSignals(p.SensitiveList, p.SensitiveParts, p.SourceLine)]
                        : p.Statements,
                };
            case IAssignment assignment:
            {
                // A concurrent assignment is sensitive to what it reads (LRM 11.6), from its compiled
                // pieces (v3.2.5 D5); reading the time (now, 'stable…) it runs every delta.
                var body = lowered ?? VhdlStatementLowering.Lower([task]);
                var items = ((IrAssign)body[0]).ReadItems.ToList();
                bool everyDelta = VhdlReads.ReadsTime(items);
                return new IrProcess
                {
                    SourceLine = assignment.SourceLine,
                    Origin = IrProcessOrigin.Equivalent,
                    SensitivityKind = everyDelta ? IrSensitivityKind.EveryDelta : IrSensitivityKind.Implicit,
                    Sensitivity = everyDelta ? [] : named(VhdlReads.Signals(items, objects)),
                    Body = body,
                };
            }
            default:
                // A concurrent control structure that is not a statement with a read set runs every delta.
                return new IrProcess { Origin = IrProcessOrigin.Equivalent, SensitivityKind = IrSensitivityKind.EveryDelta, Body = VhdlStatementLowering.Lower([task]) };
        }
    }
}
