<div align="center">

<img src="src/UltimateTests.App/Assets/logo.png" width="96" alt="Logo">

# Ultimate Programming Tester

**Run the same test in every language, on any runtime version, and see who wins — and why.**

[![CI](https://github.com/SemBricks/UltimateProgrammingTester/actions/workflows/ci.yml/badge.svg)](https://github.com/SemBricks/UltimateProgrammingTester/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/SemBricks/UltimateProgrammingTester?label=download)](https://github.com/SemBricks/UltimateProgrammingTester/releases/latest)
[![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-informational)](#download)
[![License: EUPL-1.2](https://img.shields.io/badge/license-EUPL--1.2-blue)](LICENSE)

![C#](https://img.shields.io/badge/C%23-A179DC?logo=dotnet&logoColor=white)
![Rust](https://img.shields.io/badge/Rust-E5703A?logo=rust&logoColor=white)
![Java](https://img.shields.io/badge/Java-4E8CC2?logo=openjdk&logoColor=white)
![Go](https://img.shields.io/badge/Go-00ADD8?logo=go&logoColor=white)
![C](https://img.shields.io/badge/C-7D8C9E?logo=c&logoColor=white)
![C++](https://img.shields.io/badge/C%2B%2B-F34B7D?logo=cplusplus&logoColor=white)
![Node.js](https://img.shields.io/badge/Node.js-5FA04E?logo=nodedotjs&logoColor=white)
![Python](https://img.shields.io/badge/Python-D9A400?logo=python&logoColor=white)

<img src="docs/images/report-speed.png" alt="Report: speed of every language and strategy, best first" width="900">

</div>

A desktop app for **Windows and Linux** that measures how fast and how memory-efficient programming languages are.
It runs the **same test** in each language, on the **runtime versions** and **settings** you pick, and explains the
result in plain language. Every runtime is downloaded, checksum-verified and kept in the app's own folder — nothing
to install, no admin rights needed.

**Languages:** C# (.NET 6 – 11) · Rust (1.70 – latest, beta, nightly) · Java (Eclipse Temurin 11 – latest) ·
Go (1.18 – latest) · C and C++ (Clang and GCC) · Node.js (18 – latest) · Python (3.11 – latest, incl. free-threaded
no-GIL builds).

## Download

Get the latest version from **[Releases](https://github.com/SemBricks/UltimateProgrammingTester/releases/latest)**:

| System | File | Start |
|---|---|---|
| Windows 10/11 (x64) | `UltimateProgrammingTester-<version>-win-x64.zip` | unzip anywhere, run `UltimateProgrammingTester.exe` |
| Linux (x64) | `UltimateProgrammingTester-<version>-linux-x64.tar.gz` | extract, run `./UltimateProgrammingTester` (`./install-desktop-entry.sh` adds a menu entry) |
| Linux (ARM64) | `UltimateProgrammingTester-<version>-linux-arm64.tar.gz` | same as above |

No .NET installation is needed. The command-line version `upt` is in every package. The Windows build is not
code-signed: if SmartScreen says *"Windows protected your PC"*, click **More info → Run anyway** (check the file
against `SHA256SUMS.txt` first if you like).

## A quick tour

### 1 · Pick a test, languages, versions and settings
Every language/version/settings combination is a card you can edit, duplicate and compare — e.g. .NET 8 vs .NET 10,
Rust with and without LTO, Java G1 vs ZGC. Run single-threaded, multi-threaded, or both.

<img src="docs/images/run.png" alt="Run tab: test, strategies, threads and a card per language" width="900">

### 2 · Get a report in plain language
Each test cycle gets its own report: what won and by how much, how strategies compare, which runtime used the most
memory and why, whether anything leaked, and how stable the numbers are. Winner tiles show the best result per metric.

<img src="docs/images/report-findings.png" alt="Report findings and winner tiles" width="900">

### 3 · Compare every metric
Speed, total time incl. start-up, CPU time, peak memory, leaks, allocations, GC pauses and GC runs — each as a chart.
Pick what matters most and the whole report re-ranks. Export any report as **PDF** or a **single-file HTML** page.

<table>
  <tr>
    <td><img src="docs/images/report-memory.png" alt="Peak memory and memory leaks per language"></td>
    <td><img src="docs/images/report-gc.png" alt="Allocations, garbage-collector pauses and collections"></td>
  </tr>
  <tr>
    <td align="center"><sub>Peak memory and leaks</sub></td>
    <td align="center"><sub>Allocations and garbage collection</sub></td>
  </tr>
</table>

### 4 · See the code — and what the CPU actually runs
Two panes side by side: the source of each implementation, its measured performance, and the machine code the
compiler produced (C# JIT disassembly, Rust LLVM assembly, Go assembly, Java bytecode + JIT events).

<img src="docs/images/code.png" alt="Code tab: C# and Go source side by side with their measurements" width="900">

### 5 · Test your own code
Write one `work(n, thread, threads)` function per language in a highlighted editor, check it with one click (errors
point at your own lines), and run it like a built-in test. The app checks that every language returns the same result.

<img src="docs/images/custom-tests.png" alt="Custom tests: code editor with an example per language" width="900">

### 6 · Any runtime version, installed for you
Runtimes come only from the official vendors, are verified against their published checksums and live in the app's
own data folder. Install or remove versions with one click.

<img src="docs/images/runtimes.png" alt="Runtimes tab: .NET and Rust versions to install or remove" width="900">

## Features

- **Self-contained** – the app downloads every runtime it needs (private .NET SDKs, private rustup) into its
  own data folder. Nothing is installed system-wide and the user does not need admin rights.
- **Every version selectable** – pick e.g. .NET 8 vs 10 vs 11, or Rust 1.85 vs stable vs nightly.
- **Settings per language** – .NET: GC mode, concurrent GC, tiered compilation, dynamic PGO.
  Rust: opt-level, LTO, codegen units, target-cpu. Java: garbage collector, JIT mode, max heap.
  Go: GOGC, optimizations on/off, GOAMD64 level. C/C++: -O level, -march=native, LTO, language standard.
  Node.js: JIT tiers (default / no TurboFan / interpreter only), heap sizes. Every language/version/settings combination is an editable card;
  duplicate a card to compare two variants of the same language.
- **Runs in a separate process** – each test is a separate project, built with the chosen toolchain and started as a
  child process. The UI stays responsive, runs can be cancelled at any time, and runs are executed one after another
  so they never disturb each other's measurements.
- **Single- and multi-threaded** – pick any thread count from 2 up to all cores − 1 with a slider.
- **Strategies** – tests can have alternative implementations (e.g. `opaque` vs `plain`); tick several to compare them.
- **Batch comparisons** – tick multiple language/version/settings configurations and run them all, optionally
  repeated N times. A live comparison shows the fastest first.
- **Reports per test cycle** – every click on Run produces a report: plain-language findings (winner, multi-threading
  scaling, strategy differences, memory, leaks), winner tiles and a bar chart per metric. Choose what matters most
  (time, total time, CPU time, peak memory, leaks, allocations) and the whole report re-ranks; filter by strategy.
  Results that are impossibly fast (the compiler skipped the work) are flagged "work skipped" and explained.
- **Report export** – save a report exactly as shown as a **PDF** (A4, ready to print or send) or as a **single-file
  HTML page** (no scripts, no internet needed, opens in any browser).
- **Code view** – two panes side by side: the source of each strategy, its measured performance, and the machine code
  the compiler produced (C#: JIT disassembly, Rust: LLVM assembly, Go: compiler assembly, Java: bytecode + JIT events).
- **Custom tests** – create your own test: write one `work(n, thread, threads)` function per language in a
  highlighted code editor (line numbers), check/compile it with one click (errors point at your own lines),
  and the app verifies all languages return the same result. Custom tests run like built-in ones, with full reports.
- **All runs** – sortable grid of every run, persisted between sessions, exportable to CSV.

## Measurements

| Metric | Meaning |
|---|---|
| Elapsed | Time of the measured section only, reported by the test itself (excludes process start-up). |
| Process | Wall time of the whole process incl. runtime start-up/JIT, measured by the app. |
| CPU time | Processor time of all threads during the measured section; CPU time ÷ elapsed = cores kept busy. |
| Peak memory | Peak working set / resident set of the process, reported by the OS. |
| Sampled peak | Peak working set observed by the app while polling the process (cross-check). |
| Leaked | Heap bytes still held after the test finished and cleaned up, relative to a baseline taken right before the test. C#: managed heap after full GC. Rust: live bytes from a counting allocator. |
| Allocated | Total heap bytes allocated during the measured section. |
| GC runs / GC pauses | Garbage collections during the test and their total pause time (C#, Java, Go, Node.js, Python; Rust/C/C++ have no GC). |
| Stability | With repetitions > 1: run-to-run variation (±%). Differences smaller than the noise are reported as a tie. |

Every test also returns a checksum; a run with a wrong result is marked as failed.

## Tests

### Count X times to Y
Counts from 0 to Y, X times (default 1,000,000 × 1,000,000 = 10¹² increments).

- **opaque** (default): each increment is a volatile read + write, so no compiler can skip the work – a fair comparison.
- **plain**: an ordinary counter. Optimising compilers may collapse the whole loop – this shows optimiser strength,
  not loop speed.

### Sort N numbers
Sorts N pseudo-random integers (identical in every language). Strategies: builtin (standard library), quicksort,
mergesort, radixsort and bubblesort (n², limited to small N) — identical hand-written algorithms in every language.

### Word count (hash map)
Counts word frequencies in a generated, Zipf-distributed text (like real language) and finds the top 10.
Strategies: builtin (everyday code: split + standard hash map with string keys — shows allocations and garbage
collection) and openaddressing (the same allocation-free hash table in every language). Verified against a reference
implementation (`benchmarks/word-count/reference/reference.py`).

### Binary trees (allocation & GC)
Builds tens of millions of small tree nodes, counts and discards them while one long-lived tree stays alive (after
the Computer Language Benchmarks Game). Strategies: heap (a normal object per node — allocator and garbage
collector under pressure) and arena (nodes in one array per thread — the same work without per-node allocations).
The node count is verified exactly.

### Matrix multiplication (floating point)
Multiplies two N×N matrices of doubles. Strategies: naive (textbook loop order, cache-unfriendly), ikj (same work,
cache-friendly order that compilers vectorise) and blocked (64×64 tiles). The values are small whole numbers, so the
result is exact and every language must produce the identical matrix (checked against `reference/reference.py`).

### Recursion (function calls & stack)
Function-call overhead and deep call stacks. Strategies: fibonacci (naive recursive Fibonacci, millions of tiny
calls), ackermann (A(3, m), thousands of nested calls deep — runs on 256 MB-stack threads in every language) and
explicitstack (the same Fibonacci work with a manual stack, showing the price of a function call). Results and call
counts are verified exactly (`reference/reference.py`).

## Getting started (development)

Requirements: .NET 10 SDK (or newer). Rust is **not** required – the app installs it itself.

```bash
dotnet run --project src/UltimateTests.App          # the desktop app
dotnet test --solution UltimateProgrammingTester.slnx
```

On Linux/macOS, Rust, C and C++ use the system C compiler/linker, e.g. `sudo apt install build-essential clang`.
On Windows nothing extra is needed (the GNU Rust toolchain brings its own linker).

### Command line

The same engine is available as `upt` for scripting:

```bash
upt list
upt versions rust
upt install csharp 11.0
upt run count-loop rust stable --threads multi --param x=1000 --set opt=2 --set lto=fat
upt results --csv results.csv
```

## Releases

Push a tag like `v1.0.0`: the Release workflow tests, builds and packages every platform and creates a draft GitHub
release with checksums and build provenance. Windows code signing is optional and switches on once configured. See
[docs/RELEASING.md](docs/RELEASING.md).

Local builds without a release:

```bash
scripts/publish.sh            # or scripts\publish.ps1 on Windows
```

Produces self-contained folders in `publish/<rid>` (win-x64, linux-x64, linux-arm64). The customer does not need .NET
installed; just start `UltimateProgrammingTester` (or `.exe`).

## Testing on Linux (Docker)

`docker/linux-gui/` contains a test desktop: Ubuntu with the published Linux build, viewable in your browser via
noVNC (port bound to localhost only). See `docker/linux-gui/README.md`:

```bash
scripts/publish.sh linux-x64
docker build -f docker/linux-gui/Dockerfile -t upt-linux-gui .
docker run -d --name upt-linux-gui -p 127.0.0.1:6080:6080 --shm-size=1g -v upt-linux-data:/home/tester/.local/share upt-linux-gui
# GUI: http://localhost:6080/vnc.html?autoconnect=1&resize=remote      CLI: docker exec -it upt-linux-gui upt list
```

## Logs

Everything shown in the app's log panel is also written to `logs/app-YYYY-MM-DD.log` in the data folder, including
unexpected errors — attach it when reporting a problem.

## Where data is stored

| OS | Folder |
|---|---|
| Windows | `%LOCALAPPDATA%\UltimateProgrammingTester` |
| Linux | `~/.local/share/UltimateProgrammingTester` |

Override with the `UPT_DATA_DIR` environment variable. Contains `runtimes/`, `work/` (build cache), `custom-tests/`,
`logs/`, `results.json`, `configurations.json`. Deleting the folder resets the app completely.

## Security

- Downloads are **HTTPS-only** and restricted to an allow-list of official hosts (Microsoft .NET CDN,
  `static.rust-lang.org`, Adoptium API + GitHub release hosts, `go.dev` / `dl.google.com`, `api.github.com` for the
  C/C++ compiler releases, `nodejs.org`); every redirect hop is re-checked.
- Every downloaded binary is **hash-verified** before use: .NET SDKs against the SHA-512 in Microsoft's release
  metadata, `rustup-init` against its published SHA-256 (rustup verifies all components it installs), JDKs against
  the SHA-256 from the Adoptium API, Go against the SHA-256 from go.dev, C/C++ compilers against GitHub's published
  SHA-256 asset digest, Node.js against its SHASUMS256.txt.
- GitHub downloads are limited to the exact projects used (Adoptium, llvm-mingw, WinLibs, python-build-standalone);
  downloads and unpacked archives have size limits.
- Archive extraction rejects path-traversal entries; deletes are restricted to the app's own data folder.
- Child processes are started without a shell (argument lists, no string concatenation), user input (versions,
  parameters, settings) is validated against strict allow-lists, and environment variables that could inject code
  or change behaviour (`DOTNET_STARTUP_HOOKS`, profilers, `RUSTC_WRAPPER`, `RUSTFLAGS`, …) are stripped.
- Benchmark builds are isolated from the user's NuGet/Cargo configuration and from any parent `Directory.Build.*`,
  `Directory.Packages.props` or `global.json`; a Cargo config file outside the user's own folder (e.g. `C:\.cargo`)
  stops Rust builds with a clear message.
- Test processes never outlive the app (Windows Job Object; SIGTERM/SIGHUP handling on Linux); test output is
  capped so a chatty test cannot flood memory or the log.
- The app never requests elevation; data folders are created user-private on Unix.
- NuGet: central package management, package source mapping (nuget.org only), audit of direct + transitive packages
  with vulnerabilities failing the build, lock files (locked restore in CI). CI actions are pinned to commit SHAs;
  Dependabot keeps everything current. Releases come with SHA-256 checksums and GitHub build provenance
  (`gh attestation verify <file> --repo SemBricks/UltimateProgrammingTester`).

## Project layout

```
benchmarks/<test>/benchmark.json      test definition (parameters, implementations)
benchmarks/<test>/<language>/         one standalone project per language
src/UltimateTests.Core/               runtimes, secure downloads, builds, runner, storage
src/UltimateTests.App/                Avalonia desktop app
src/UltimateTests.Cli/                command-line front-end (upt)
tests/UltimateTests.Core.Tests/       unit tests
```

### Adding a test
Create `benchmarks/<id>/benchmark.json` plus one sub-project per language that follows the protocol in
[benchmarks/README.md](benchmarks/README.md). The app picks it up automatically.

### Adding a language
Implement `IToolchain` (see `DotNetToolchain` / `RustToolchain`) and register it in `ToolchainRegistry`.

## License

Copyright © 2026 SemBricks B.V.

Ultimate Programming Tester is licensed under the **European Union Public Licence v. 1.2 (EUPL-1.2)** — see
[LICENSE](LICENSE). The EUPL is available in all official EU languages, including
[Dutch](https://interoperable-europe.ec.europa.eu/collection/eupl/eupl-text-eupl-12); all language versions are equally
valid. Third-party components and their licences are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
"SemBricks" and the SemBricks logo are not covered by the licence.
