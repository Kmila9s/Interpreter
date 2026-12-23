<p align="right"><a href="README.es.md">Español</a></p>

<p align="center"><img src="docs/assets/banner-en.png" alt="Interpreter — Delta-cycle HDL simulation engine and synthesis" width="100%"></p>

<p align="center"><a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-3c82f6" alt="License: MIT"></a> <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10-475569" alt=".NET 10"></a> <a href="https://kmila.com.mx"><img src="https://img.shields.io/badge/HDL-VHDL-475569" alt="VHDL"></a> <a href="https://github.com/Kmila9s/Interpreter/releases"><img src="https://img.shields.io/github/v/release/Kmila9s/Interpreter?color=3c82f6&label=release" alt="Release"></a></p>

<p align="center">
  <a href="https://kmila.com.mx/demo"><b>Try the browser demo</b></a> · <a href="https://kmila.com.mx">Website</a> · <a href="https://github.com/Kmila9s/Documentation/releases">User manual (PDF) and thesis</a>
</p>

## What it is

The simulation core of Kmila: a delta-cycle engine with signal drivers and IEEE 1164 resolution, waveform (VCD) output, and the synthesis of VHDL into a netlist that powers the schematic view.

Since v3.3.3 the language-neutral IR and the engine (`Interpreter.Ir.*`, `Interpreter.Engine.*`) are the sibling repository **Core** (assembly `Interpreter.Core`, which references no front-end); this repository is the VHDL front-end — analyzer, lowering to the IR — and synthesis, built on Core.

The engine runs a language-neutral design (`Interpreter.Ir`: `IrDesign`, `IrSignal`, `IrProcess`) that each HDL front-end lowers its parse tree to; `Vhdl.Lowering.VhdlDesignAdapter` is the VHDL one. Every expression, time expression, case choice and report message is compiled once (`IrExpr`, `TimeExpr`, `CompiledChoice`, `ReportMessage`): nothing is parsed while simulating. Functions and procedures run their body, compiled once, in a fresh activation per call (copy-in/out, signal formals as the actual signal, recursion).

Every process, concurrent statement and subprogram body is a list of IR statements (`IrStatement`) run by one executor (`Services.Execution.Executor`) over a frame stack: a `wait` suspends it and the process resumes where it was, with control flow (`exit`, `next`, `return`) as values rather than exceptions. Time is exact in femtoseconds, keyed by `SimTime` (instant, delta); there is no simulation tick. The engine's tables (drivers, history, attributes, wake-ups) are keyed by `IrSignal`, and writes from outside the design (clocks, stimuli, interactive inputs) go through `DeltaCycleEngine.Deposit`.

Synthesis, resource estimation and flow diagrams read a public, read-only description of the same IR — the expression tree `IrNode`, statement views and `IrWalk` — with no reflection or text parsing; resources are counted from the synthesized netlist (`ResourceEstimator`). Run-time errors and `report`/`assert` messages use GHDL's format (`file:line:@time:(severity): text`).

<p align="center"><img src="docs/assets/screenshot.png" alt="" width="90%"></p>

## Quick start

```bash
# Interpreter is built together with its sibling repos (project references);
# build.sh clones every repo side by side into one workspace and builds the app
git clone https://github.com/Kmila9s/Kmila.git
Kmila/build.sh --native --workdir ~/kmila-ws
dotnet build ~/kmila-ws/Interpreter/Interpreter.csproj
```

## Where it fits

```mermaid
flowchart LR
  kmila["Kmila<br/>app · web · CLI"]
  debugger["Debugger"]
  interpreter["Interpreter"]
  parser["Parser"]
  librarycompiler["LibraryCompiler"]
  timemachine["TimeMachine"]
  practicevalidator["PracticeValidator"]
  simulatorbench["SimulatorBench"]
  tests["Tests"]
  ghdl["GHDL 6<br/>(reference)"]
  kmila-->debugger
  kmila-->interpreter
  kmila-->librarycompiler
  debugger-->interpreter
  interpreter-->parser
  interpreter-->librarycompiler
  librarycompiler-->parser
  practicevalidator-->kmila
  simulatorbench-->kmila
  tests-->kmila
  practicevalidator-.->ghdl
  simulatorbench-.->ghdl
  classDef me fill:#3c82f6,stroke:#1d4ed8,color:#fff
  classDef other fill:#475569,stroke:#334155,color:#fff
  classDef ext fill:#94a3b8,stroke:#64748b,color:#0f172a
  class kmila,debugger,parser,librarycompiler,timemachine,practicevalidator,simulatorbench,tests other
  class ghdl ext
  class interpreter me
  click kmila "https://github.com/Kmila9s/Kmila"
  click debugger "https://github.com/Kmila9s/Debugger"
  click interpreter "https://github.com/Kmila9s/Interpreter"
  click parser "https://github.com/Kmila9s/Parser"
  click librarycompiler "https://github.com/Kmila9s/LibraryCompiler"
  click timemachine "https://github.com/Kmila9s/TimeMachine"
  click practicevalidator "https://github.com/Kmila9s/PracticeValidator"
  click simulatorbench "https://github.com/Kmila9s/SimulatorBench"
  click tests "https://github.com/Kmila9s/Tests"
```

<sub>Arrows point from a project to what it uses (project references). The highlighted box is this repository.</sub>

## Documentation

- [Technical reference (architecture, API, changelog)](docs/reference.md)
- [User manual (PDF) and thesis](https://github.com/Kmila9s/Documentation/releases)

## The Kmila family

| | | |
|---|---|---|
| <img src="https://github.com/Kmila9s/Kmila/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Kmila**](https://github.com/Kmila9s/Kmila) | Write, simulate and debug HDL without an FPGA |
| <img src="https://github.com/Kmila9s/Parser/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Parser**](https://github.com/Kmila9s/Parser) | VHDL lexer and front-door parsing for Kmila |
| <img src="https://github.com/Kmila9s/Debugger/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Debugger**](https://github.com/Kmila9s/Debugger) | Structural checks and lint for VHDL designs |
| <img src="https://github.com/Kmila9s/LibraryCompiler/raw/main/docs/assets/icon.png" width="28" alt=""> | [**LibraryCompiler**](https://github.com/Kmila9s/LibraryCompiler) | IEEE libraries, use clauses and primitive lowering |
| <img src="https://github.com/Kmila9s/TimeMachine/raw/main/docs/assets/icon.png" width="28" alt=""> | [**TimeMachine**](https://github.com/Kmila9s/TimeMachine) | Discrete time base: ticks, clocks and events |
| <img src="https://github.com/Kmila9s/PracticeValidator/raw/main/docs/assets/icon.png" width="28" alt=""> | [**PracticeValidator**](https://github.com/Kmila9s/PracticeValidator) | Validates every practice against GHDL |
| <img src="https://github.com/Kmila9s/SimulatorBench/raw/main/docs/assets/icon.png" width="28" alt=""> | [**SimulatorBench**](https://github.com/Kmila9s/SimulatorBench) | Kmila vs GHDL accuracy bench |
| <img src="https://github.com/Kmila9s/Tests/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Tests**](https://github.com/Kmila9s/Tests) | Unit, end-to-end and performance suites |
| <img src="https://github.com/Kmila9s/Documentation/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Documentation**](https://github.com/Kmila9s/Documentation/releases) | Thesis and user manual (PDF) |

## Contributing

Issues and merge requests are welcome; see [CONTRIBUTING.md](CONTRIBUTING.md).

## License

MIT © 2026 Ulrich Tamayo Daniel. See [LICENSE](LICENSE).

<sub>Developed as the degree project TT 2026-B059 at IPN ESCOM (Mexico).</sub>
