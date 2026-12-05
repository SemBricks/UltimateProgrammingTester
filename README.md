# Ultimate Programming Tester

A desktop app (Windows + Linux) that measures how fast and how memory-efficient programming languages are,
by running the **same test** in each language, on **selectable runtime versions** and **settings**.

Currently supported: **C# (.NET 6 – 11)** and **Rust (1.70 – latest, beta, nightly)**.

## Features

- **Self-contained** – the app downloads every runtime it needs (private .NET SDKs, private rustup) into its
  own data folder. Nothing is installed system-wide and the user does not need admin rights.
- **Every version selectable** – pick e.g. .NET 8 vs 10 vs 11, or Rust 1.85 vs stable vs nightly.
- **Settings per language** – .NET: GC mode, concurrent GC, tiered compilation, dynamic PGO.
  Rust: opt-level, LTO, codegen units, target-cpu.
- **Runs in a separate process** – each test is a separate project, built with the chosen toolchain and started as a
  child process. The UI stays responsive, runs can be cancelled at any time, and runs are executed one after another
  so they never disturb each other's measurements.
- **Single- and multi-threaded** – multi-threaded uses all cores − 1.
- **Batch comparisons** – tick multiple language/version/settings configurations and run them all, optionally
  repeated N times. A live comparison shows the fastest first.
- **Results** – sortable grid, persisted between sessions, exportable to CSV.

## Measurements

| Metric | Meaning |
|---|---|
| Elapsed | Time of the measured section only, reported by the test itself (excludes process start-up). |
| Process | Wall time of the whole process incl. runtime start-up/JIT, measured by the app. |
| Peak memory | Peak working set / resident set of the process, reported by the OS. |
| Sampled peak | Peak working set observed by the app while polling the process (cross-check). |
| Leaked | Heap bytes still held after the test finished and cleaned up, relative to a baseline taken right before the test. C#: managed heap after full GC. Rust: live bytes from a counting allocator. |
| Allocated | Total heap bytes allocated during the measured section. |

Every test also returns a checksum; a run with a wrong result is marked as failed.

## Tests

### Count X times to Y
Counts from 0 to Y, X times (default 1,000,000 × 1,000,000 = 10¹² increments).

- **opaque** (default): each increment is a volatile read + write, so no compiler can skip the work – a fair comparison.
- **plain**: an ordinary counter. Optimising compilers may collapse the whole loop – this shows optimiser strength,
  not loop speed.

## Getting started (development)

Requirements: .NET 10 SDK (or newer). Rust is **not** required – the app installs it itself.

```bash
dotnet run --project src/UltimateTests.App          # the desktop app
dotnet test --solution UltimateProgrammingTester.slnx
```

On Linux/macOS the Rust tests additionally need a system C linker (`cc`), e.g. `sudo apt install build-essential`.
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

## Packaging for customers

```bash
scripts/publish.sh            # or scripts\publish.ps1 on Windows
```

Produces self-contained folders in `publish/<rid>` (win-x64, linux-x64, linux-arm64). The customer does not need .NET
installed; just start `UltimateProgrammingTester` (or `.exe`).

## Where data is stored

| OS | Folder |
|---|---|
| Windows | `%LOCALAPPDATA%\UltimateProgrammingTester` |
| Linux | `~/.local/share/UltimateProgrammingTester` |

Override with the `UPT_DATA_DIR` environment variable. Contains `runtimes/`, `work/` (build cache), `results.json`,
`configurations.json`. Deleting the folder resets the app completely.

## Security

- Downloads are **HTTPS-only** and restricted to an allow-list of official hosts (Microsoft .NET CDN,
  `static.rust-lang.org`); every redirect hop is re-checked.
- Every downloaded binary is **hash-verified** before use: .NET SDKs against the SHA-512 in Microsoft's release
  metadata, `rustup-init` against its published SHA-256; rustup verifies all toolchain components it installs.
- Archive extraction rejects path-traversal entries; deletes are restricted to the app's own data folder.
- Child processes are started without a shell (argument lists, no string concatenation), user input (versions,
  parameters, settings) is validated against strict allow-lists, and environment variables that could inject code
  or change behaviour (`DOTNET_STARTUP_HOOKS`, profilers, `RUSTC_WRAPPER`, `RUSTFLAGS`, …) are stripped.
- Benchmark builds are isolated from the user's NuGet/Cargo configuration and from any parent `Directory.Build.*`.
- The app never requests elevation; data folders are created user-private on Unix.
- NuGet: central package management, package source mapping (nuget.org only), audit of direct + transitive packages
  with vulnerabilities failing the build. CI actions are pinned to commit SHAs; Dependabot keeps everything current.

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
