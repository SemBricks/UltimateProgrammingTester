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
`elapsedNs`, `cpuTimeNs`, `peakMemoryBytes`, `heapBeforeBytes`, `heapAfterBytes`, `leakedBytes`, `allocatedBytes`.

* `elapsedNs` – time spent in the measured section only (excludes process start-up / JIT start).
* `cpuTimeNs` – CPU time (user + kernel, all threads) consumed during the measured section.
* `peakMemoryBytes` – peak working set / resident set of the process, as reported by the OS.
* `leakedBytes` – heap bytes still held after the test finished and cleaned up, relative to the baseline
  taken just before the test (C#: managed heap after full GC, Rust: live bytes from a counting allocator).
* `allocatedBytes` – total heap bytes allocated during the measured section.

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
