<p align="right"><a href="README.md">English</a></p>

<p align="center"><img src="docs/assets/banner-es.png" alt="Interpreter — Motor de simulación por ciclos delta y síntesis" width="100%"></p>

<p align="center"><a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-3c82f6" alt="License: MIT"></a> <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10-475569" alt=".NET 10"></a> <a href="https://kmila.com.mx"><img src="https://img.shields.io/badge/HDL-VHDL-475569" alt="VHDL"></a> <a href="https://github.com/Kmila9s/Interpreter/releases"><img src="https://img.shields.io/github/v/release/Kmila9s/Interpreter?color=3c82f6&label=release" alt="Release"></a></p>

<p align="center">
  <a href="https://kmila.com.mx/demo"><b>Prueba la demo en el navegador</b></a> · <a href="https://kmila.com.mx">Sitio web</a> · <a href="https://github.com/Kmila9s/Documentation/releases">Manual de usuario (PDF) y tesis</a>
</p>

## Qué es

El núcleo de simulación de Kmila: un motor por ciclos delta con drivers y resolución IEEE 1164, salida de formas de onda (VCD) y la síntesis de VHDL a netlist que alimenta la vista de esquemático.

Desde v3.3.3 el IR neutral y el motor (`Interpreter.Ir.*`, `Interpreter.Engine.*`) son el repositorio hermano **Core** (ensamblado `Interpreter.Core`, que no referencia ningún front-end); este repositorio es el front-end de VHDL —analizador, bajada al IR— y la síntesis, sobre Core.

El motor ejecuta un diseño neutral respecto al lenguaje (`Interpreter.Ir`: `IrDesign`, `IrSignal`, `IrProcess`) al que cada front-end de HDL baja su árbol de análisis; `Vhdl.Lowering.VhdlDesignAdapter` es el de VHDL. Cada expresión, expresión de tiempo, elección de `case` y mensaje de `report` se compila una sola vez (`IrExpr`, `TimeExpr`, `CompiledChoice`, `ReportMessage`): nada se parsea mientras se simula. Funciones y procedimientos ejecutan su cuerpo, compilado una vez, en una activación nueva por llamada (copia de entrada y salida, formales señal como la señal actual, recursión).

Cada proceso, sentencia concurrente y cuerpo de subprograma es una lista de sentencias del IR (`IrStatement`) que ejecuta un solo ejecutor (`Services.Execution.Executor`) sobre una pila de marcos: un `wait` lo suspende y el proceso sigue donde estaba, y el control de flujo (`exit`, `next`, `return`) son valores, no excepciones. El tiempo es exacto en femtosegundos, con la clave `SimTime` (instante, delta); no hay tick de simulación. Las tablas del motor (drivers, historia, atributos, despertares) van por `IrSignal`, y las escrituras desde fuera del diseño (relojes, estímulos, entradas interactivas) pasan por `DeltaCycleEngine.Deposit`.

La síntesis, la estimación de recursos y los diagramas de flujo leen una descripción pública y de solo lectura del mismo IR —el árbol de expresión `IrNode`, las vistas de sentencias e `IrWalk`— sin reflexión ni texto; los recursos se cuentan sobre el netlist sintetizado (`ResourceEstimator`). Los errores de ejecución y los mensajes de `report`/`assert` usan el formato de GHDL (`archivo:línea:@instante:(severidad): texto`).

<p align="center"><img src="docs/assets/screenshot.png" alt="" width="90%"></p>

## Inicio rápido

```bash
# Interpreter se compila junto con sus repos hermanos (referencias de proyecto);
# build.sh clona todos los repos lado a lado en un espacio de trabajo y compila la app
git clone https://github.com/Kmila9s/Kmila.git
Kmila/build.sh --native --workdir ~/kmila-ws
dotnet build ~/kmila-ws/Interpreter/Interpreter.csproj
```

## Dónde encaja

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
  ghdl["GHDL 6<br/>(referencia)"]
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

<sub>Las flechas van de un proyecto a lo que usa (referencias de proyecto). El recuadro resaltado es este repositorio.</sub>

## Documentación

- [Referencia técnica (arquitectura, API, historial de cambios)](docs/reference.md)
- [Manual de usuario (PDF) y tesis](https://github.com/Kmila9s/Documentation/releases)

## La familia Kmila

| | | |
|---|---|---|
| <img src="https://github.com/Kmila9s/Kmila/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Kmila**](https://github.com/Kmila9s/Kmila) | Escribe, simula y depura HDL sin FPGA |
| <img src="https://github.com/Kmila9s/Parser/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Parser**](https://github.com/Kmila9s/Parser) | Analizador léxico y sintáctico de VHDL para Kmila |
| <img src="https://github.com/Kmila9s/Debugger/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Debugger**](https://github.com/Kmila9s/Debugger) | Validación estructural y lint de diseños VHDL |
| <img src="https://github.com/Kmila9s/LibraryCompiler/raw/main/docs/assets/icon.png" width="28" alt=""> | [**LibraryCompiler**](https://github.com/Kmila9s/LibraryCompiler) | Librerías IEEE, cláusulas use y primitivas |
| <img src="https://github.com/Kmila9s/TimeMachine/raw/main/docs/assets/icon.png" width="28" alt=""> | [**TimeMachine**](https://github.com/Kmila9s/TimeMachine) | Base de tiempo discreta: ticks, relojes y eventos |
| <img src="https://github.com/Kmila9s/PracticeValidator/raw/main/docs/assets/icon.png" width="28" alt=""> | [**PracticeValidator**](https://github.com/Kmila9s/PracticeValidator) | Valida cada práctica contra GHDL |
| <img src="https://github.com/Kmila9s/SimulatorBench/raw/main/docs/assets/icon.png" width="28" alt=""> | [**SimulatorBench**](https://github.com/Kmila9s/SimulatorBench) | Banco de exactitud Kmila contra GHDL |
| <img src="https://github.com/Kmila9s/Tests/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Tests**](https://github.com/Kmila9s/Tests) | Pruebas unitarias, de extremo a extremo y de rendimiento |
| <img src="https://github.com/Kmila9s/Documentation/raw/main/docs/assets/icon.png" width="28" alt=""> | [**Documentation**](https://github.com/Kmila9s/Documentation/releases) | Tesis y manual de usuario (PDF) |

## Contribuir

Se aceptan issues y merge requests; consulta [CONTRIBUTING.es.md](CONTRIBUTING.es.md).

## Licencia

MIT © 2026 Ulrich Tamayo Daniel. Consulta [LICENSE](LICENSE).

<sub>Desarrollado como Trabajo Terminal TT 2026-B059 en el IPN ESCOM (México).</sub>
