using Interpreter.Models;
using LibraryCompiler.Repositories;
using LibraryCompiler.Services;

namespace Interpreter.Services;

/// <summary>
/// Backwards-compatible facade that delegates to the new
/// <see cref="LibraryCompiler.Services.LibraryCompiler"/> module while
/// keeping the <c>IEEELibraryLoader.Instance.EnsureLoaded(design)</c>
/// call shape for its callers (Interpreter test runner, Debugger Parser,
/// in-process probes). The instance is the one process-wide object the
/// engine keeps (v3.2.7 C3): an immutable library, compiled once and then
/// only read; each load is seeded from it explicitly.
/// </summary>
/// <remarks>
/// <para>
/// History: v1 of #20 shipped this class as the only IEEE entry point —
/// it walked candidate paths, regex-scanned the .vhd stubs, and seeded
/// <see cref="FunctionRegistry"/>. v2 (#22) lifted that work into the
/// <c>LibraryCompiler</c> sibling module behind a host-driven option
/// surface. To avoid breaking every existing call site, this class
/// remains as a thin process-singleton that synthesises a default
/// <c>LibraryCompilerOptions</c> appropriate for the standalone
/// Interpreter / Debugger test runners and forwards the work.
/// </para>
/// <para>
/// Hosts that want full control (custom blob store, plugin sources,
/// non-default policy) should construct <see cref="LibraryCompiler.Services.LibraryCompiler"/>
/// directly via DI; this class is for the no-host case (CLI runners,
/// unit tests).
/// </para>
/// </remarks>
public sealed class IEEELibraryLoader
{
    private static readonly IEEELibraryLoader _instance = new();
    /// <summary>The process-wide library (immutable once compiled; not ambient state: each load is seeded from it explicitly).</summary>
    public static IEEELibraryLoader Instance => _instance;

    private readonly object _lock = new();
    // The IEEE subprograms, compiled once per process and never changed afterwards (v3.2.7 C1): every
    // load's registry is seeded from this list, read-only.
    private IReadOnlyList<FunctionDefinition>? _symbols;

    private IEEELibraryLoader() { }

    /// <summary>Library names this loader seeds (forwarded to the compiler).</summary>
    public static readonly string[] SupportedPackages =
        { "std_logic_1164", "numeric_std" };

    /// <summary>True once the IEEE symbols are compiled (each load is seeded by <see cref="EnsureLoaded"/>).</summary>
    public bool IsLoaded => _symbols is not null;

    /// <summary>
    /// For diagnostics — the source-key prefix the underlying compiler
    /// resolved from. Returns "(embedded resource fallback)" when the
    /// embedded .vhd files were used (the lib's portable default).
    /// </summary>
    public string? StubRoot { get; private set; }

    /// <summary>
    /// Seeds the <see cref="FunctionRegistry"/> of the load <paramref name="design"/> with every IEEE symbol the
    /// library compiler discovers; the compilation runs once per process (thread-safe), the seeding in each load
    /// that asks (a name already there is replaced by the same signature).
    /// </summary>
    public void EnsureLoaded(DesignContext design)
    {
        var registry = design.Functions;
        foreach (var symbol in Symbols())
            registry.Register(new FunctionDefinition { Name = symbol.Name, PackageName = symbol.PackageName, IsFunction = symbol.IsFunction });
    }

    private IReadOnlyList<FunctionDefinition> Symbols()
    {
        if (_symbols is { } known) return known;
        lock (_lock)
        {
            if (_symbols is { } loaded) return loaded;
            // Build a default compiler. The standalone Interpreter / Debugger
            // runners have no host-supplied OpenLibrarySource — we hand the
            // compiler a callback that returns null for every key, which
            // makes it fall back to its embedded-resource builtins.
            var compiler = new LibraryCompiler.Services.LibraryCompiler(
                new LibraryCompilerOptions(
                    OpenLibrarySource: (_, _) => Task.FromResult<Stream?>(null),
                    CacheStore:        NullBlobStore.Instance,
                    AdditionalSources: null,
                    Policy:            LibraryBuildPolicy.AlwaysProcessCached));
            List<FunctionDefinition> symbols;
            try
            {
                symbols = [.. compiler.CompileAsync(SupportedPackages).GetAwaiter().GetResult()
                    .SelectMany(lib => lib.Functions
                        .Where(sym => sym.Kind is LibrarySymbolKind.Function or LibrarySymbolKind.Procedure)
                        .Select(sym => new FunctionDefinition { Name = sym.Name, PackageName = lib.LibraryName, IsFunction = sym.Kind == LibrarySymbolKind.Function }))];
                StubRoot = "(LibraryCompiler / embedded IEEE builtins)";
            }
            catch (Exception e)
            {
                // Degraded path — even the embedded fallback failed: the canonical name list, so user code that
                // references IEEE functions still parses; why goes to the diagnostic trace.
                System.Diagnostics.Trace.TraceWarning($"[IEEE] the library compiler failed ({e.GetType().Name}: {e.Message}); the hard-coded IEEE names are seeded");
                symbols = HardCodedFallback();
                StubRoot = "(hard-coded fallback — compiler unavailable)";
            }
            _symbols = symbols;
            return symbols;
        }
    }

    /// <summary>
    /// Drops the compiled symbols (the next <see cref="EnsureLoaded"/> compiles again). Used by tests that want to
    /// re-exercise the load path; does NOT clear <see cref="FunctionRegistry"/> (caller's job).
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _symbols = null;
            StubRoot = null;
        }
    }

    /// <summary>
    /// Last-resort name list used when even the embedded-resource lookup
    /// fails. Mirrors <c>LibraryBuilder.BuildFallback</c> verbatim so the
    /// degraded behaviour is consistent across both code paths.
    /// </summary>
    private static List<FunctionDefinition> HardCodedFallback()
    {
        string[] names =
        {
            "rising_edge", "falling_edge",
            "to_integer", "to_unsigned", "to_signed",
            "resize",
            "shift_left", "shift_right", "rotate_left", "rotate_right",
            "to_x01", "to_x01z", "to_ux01", "is_x",
            "conv_integer", "conv_std_logic_vector"
        };
        return [.. names.Select(name => new FunctionDefinition { Name = name, PackageName = "std_logic_1164/numeric_std (fallback)", IsFunction = true })];
    }
}
