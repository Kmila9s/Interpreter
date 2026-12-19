using System.Runtime.CompilerServices;

// The engine suites (Tests/Unit/Kmila.Engine.Tests) check internal synthesis types.
[assembly: InternalsVisibleTo("Kmila.Engine.Tests")]

// The VHDL front-end (App/Kmila/Kmila.Frontend) lowers its designs here and reads the load a design comes from
// (IrDesign.Context, internal since v3.3.0 B: other readers go through the IR).
[assembly: InternalsVisibleTo("Kmila.Frontend")]
