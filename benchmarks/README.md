# Benchmarks

Each benchmark lives in its own folder with a `benchmark.json` and one sub-project per language.
The GUI copies a sub-project into its private work directory, builds it with the selected runtime
version and runs it as a **separate process**.

## Child process protocol

Arguments passed by the host:

```
--threads <n>            number of worker threads (1 = single-threaded)
--param <key>=<value>    one per parameter declared in benchmark.json
```

Lines written to stdout:

```
READY                                   process initialised
PROGRESS <done> <total>                 optional, any number of times
RESULT {json}                           exactly once, at the end
```

RESULT fields: `protocol`, `language`, `runtime`, `threads`, `operations`, `checksum`, `valid`,
`elapsedNs`, `cpuTimeNs`, `gcCount`, `gcPauseNs`, `peakMemoryBytes`, `heapBeforeBytes`, `heapAfterBytes`, `leakedBytes`, `allocatedBytes`.

* `elapsedNs` – time spent in the measured section only (excludes process start-up / JIT start).
* `cpuTimeNs` – CPU time (user + kernel, all threads) consumed during the measured section.
* `peakMemoryBytes` – peak working set / resident set of the process, as reported by the OS.
* `leakedBytes` – heap bytes still held after the test finished and cleaned up, relative to the baseline
  taken just before the test (C#: managed heap after full GC, Rust: live bytes from a counting allocator).
* `allocatedBytes` – total heap bytes allocated during the measured section.
* `gcCount` – (garbage-collected languages only) number of garbage collections that ran during the measured section.
* `gcPauseNs` – (garbage-collected languages only) total time spent in those collections / pauses, in nanoseconds.
  Read both right before the timer starts and right after it stops — NOT including the forced collections the harness
  does afterwards for the leak measurement. Languages without a garbage collector (Rust, C, C++) omit both fields.
  Sources: C# `GC.CollectionCount(0)` (every GC includes gen 0) and `GC.GetTotalPauseDuration()` (.NET 7+, guard with
  `#if NET7_0_OR_GREATER`); Java `GarbageCollectorMXBean.getCollectionCount/getCollectionTime`; Go `MemStats.NumGC /
  PauseTotalNs`; Node.js `PerformanceObserver` 'gc' entries (count + duration); Python `gc.callbacks` (count and time
  between the "start" and "stop" phases of the cyclic collector — reference counting itself is not a collection).

Errors go to stderr; a non-zero exit code marks the run as failed.

## Strategies and code view

`strategyParameter` names the choice parameter whose values are alternative implementations (e.g. `opaque` / `plain`).
Wrap each strategy's code in the source with markers so the app's Code view can show it:

```
// <strategy:opaque>
...code...
// </strategy:opaque>
```

`implementations.<lang>.symbols` maps each strategy to the function name used to extract its compiled code
(assembly / bytecode) in the Code view. `mainFile` is the source file shown there.

`quickParameters` is a small workload used when the app only needs to warm up the code (e.g. to capture JIT output).

Python files use `# <strategy:NAME>` / `# </strategy:NAME>` instead of `//` comments.

## Allocation tracking switch (Rust, C, C++)
Rust, C and C++ count allocations themselves (a counting global allocator / tracked malloc / replaced operator new).
The "Track allocations" setting can turn that off for maximum speed:
* C / C++: compiled with `-DUPT_NO_ALLOC_TRACKING` → use plain malloc/free / the default operator new, no counters.
* Rust: compiled with `--cfg upt_no_alloc_tracking` → no `#[global_allocator]` wrapper (add
  `println!("cargo:rustc-check-cfg=cfg(upt_no_alloc_tracking)");` to build.rs so newer compilers don't warn).
When tracking is off, OMIT `heapBeforeBytes`, `heapAfterBytes`, `leakedBytes` and `allocatedBytes` from RESULT
(the report then shows those figures as unavailable). Everything else (time, CPU, peak memory, checksum) is unchanged.
