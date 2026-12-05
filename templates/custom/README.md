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
each thread sums `(i * i) % 1000` for i in its share `[N*t/T, N*(t+1)/T)` (use 64-bit math; the default N is 10,000,000).
