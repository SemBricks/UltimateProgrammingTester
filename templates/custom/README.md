# Custom test harness templates

A custom test is a normal benchmark folder generated in the app's data folder (`custom-tests/<id>/`), built from these
templates. Per language the user edits exactly one file (`userFile` in template.json) that defines:

| language | signature |
|---|---|
| C# | `public static long Work(long n, int thread, int threads)` in `public static class UserCode` |
| Rust | `pub fn work(n: i64, thread: i64, threads: i64) -> i64` in `src/user.rs` |
| Java | `public static long work(long n, int thread, int threads)` in `public final class UserCode` |
| Go | `func work(n int64, thread int, threads int) int64` in package main |
| C | `int64_t work(int64_t n, int thread, int threads)` (declared in user.h) |
| C++ | `int64_t work(int64_t n, int thread, int threads)` (declared extern "C" in user.h) |
| Node.js | `function work(n, thread, threads)` exported as `module.exports.work` (return a Number) |
| Python | `def work(n, thread, threads)` (return an int) |

The harness (same protocol as benchmarks/README.md):
* parses `--threads T --param n=N`, prints READY;
* warm-up: calls work(min(N, 1000), 0, 1) once;
* takes the memory baseline, starts timer + CPU time, runs `work(N, t, T)` on T threads in parallel (t = 0..T-1),
  sums the returned values with wrapping 64-bit addition (Node/Python: modulo 2^64 as signed),
  stops timer, measures memory again;
* prints `PROGRESS 0 1` before and `PROGRESS 1 1` after, then RESULT with operations = N, checksum = the sum,
  valid = true (the app compares checksums across languages instead).

The default user code in every language computes the same value, so a new test is "apples to apples" out of the box:
each thread sums `(i * i) % 1000` for i in its share `[N*t/T, N*(t+1)/T)`, computed as `r = i % 1000; r * r % 1000`
so it never overflows (also exact in JavaScript). For N = 10,000,000 the checksum is 4615000000 in every language.

Language notes:
* C: allocate through `test_malloc` / `test_free` (declared in user.h) to have your memory counted for leaks.
* C++: every `new`/`delete` (also inside std containers) is counted automatically.
* Node.js: the worker pool is started and warmed up before the timer (starting a V8 isolate costs tens of ms);
  `node --check` reports syntax errors during "compile".
* All toolchains compile every source file of the folder, so errors point at the user's own file and line.
