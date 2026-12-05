# Matrix multiplication — implementation spec

Multiplies two N×N matrices of 64-bit floating-point numbers (C = A · B). Measures floating-point speed, how well
code uses the CPU caches, and whether the compiler/JIT vectorises (SIMD). Every implementation MUST follow this
spec exactly.

## Arguments
`--threads T --param n=<N> --param seed=<S> --param strategy=naive|ikj|blocked` (N: 1..4096, seed: 1..4,294,967,295).
Unknown arguments → `ERROR ...` on stderr, exit 2.

## Data (identical in every language, NOT timed)
Three contiguous row-major arrays of N·N doubles (`A`, `B`, `C`; element (i, j) at index i·N + j):
C# `double[]`, Java `double[]`, Rust `Vec<f64>`, Go `[]float64`, C/C++ `double*`/`std::vector<double>`,
Node `Float64Array`, Python `array('d')` or a flat list of floats (document which).
xorshift32 with `uint32 x = seed` (as in the other tests): fill A (all N·N values in index order) and then B with
`value = (next() % 17) - 8`, stored as a double. C starts as all zeros.
Because every value is a small whole number, every product and sum is EXACT in double precision, so every
strategy and every language must produce the identical C (no rounding differences, whatever the summation order).

## Measured section (timer, CPU time and GC readings around exactly this)
Split the ROWS of C over T threads: thread t computes rows [N·t/T, N·(t+1)/T) (64-bit math) with the selected
strategy. T = 1 → one worker thread or the main thread.
* `naive` — textbook order, function `multiplyNaive` (C#: `MultiplyNaive`, Rust: `multiply_naive`):
  ```
  for i in rows: for j in 0..N: sum = 0.0; for k in 0..N: sum += A[i*N+k] * B[k*N+j]; C[i*N+j] = sum
  ```
  (walks B column by column → a cache miss on almost every step for large N)
* `ikj` — same work, cache-friendly loop order, function `multiplyIkj` (C#: `MultiplyIkj`, Rust: `multiply_ikj`):
  ```
  for i in rows: for k in 0..N: a = A[i*N+k]; for j in 0..N: C[i*N+j] += a * B[k*N+j]
  ```
  (all memory accessed row by row; the inner loop is easy for compilers to vectorise)
* `blocked` — tiled ikj with block size 64, function `multiplyBlocked` (C#: `MultiplyBlocked`, Rust: `multiply_blocked`):
  ```
  for ii in rows step 64: for kk in 0..N step 64: for jj in 0..N step 64:
      for i in ii .. min(ii+64, rowEnd): for k in kk .. min(kk+64, N): a = A[i*N+k]
          for j in jj .. min(jj+64, N): C[i*N+j] += a * B[k*N+j]
  ```
Write plain loops over the arrays: no matrix libraries (NumPy, BLAS, …), no explicit SIMD intrinsics, no
`unsafe`/pointer tricks beyond the language's normal style (bounds checks stay where the language normally has
them; hoisting row offsets into locals is fine and expected). Release builds; mark the strategy functions
non-inlinable where possible. Wrap each strategy's function in `// <strategy:naive>` … `// </strategy:naive>` etc.
(Python `# <strategy:…>`).

## Progress
A shared counter of finished rows (atomic add per finished row — per finished row block of up to 64 rows for
`blocked`); the coordinating thread prints `PROGRESS <rows done> <N>` every 250 ms while waiting, and a final
`PROGRESS N N` (same pattern as count-loop).

## Verification and RESULT (after the timer)
Convert each C value to a 64-bit integer (exact). `sum` = Σ C[i][j]; `checksum` = Σ C[i][j] · ((i·31 + j·17) % 13 + 1)
(64-bit integer math; can be negative). `valid` = every C value is a whole number AND `checksum` equals the value
computed by the same formula — i.e. just report it; the app compares checksums across languages and with the table:

| N (seed 42) | checksum | sum | C[0][0] | C[N-1][N-1] |
|---|---|---|---|---|
| 1 | 8 | 8 | 8 | 8 |
| 3 | -394 | -23 | -20 | -20 |
| 64 | 4890 | 5099 | -17 | -106 |
| 256 | 559657 | 62577 | 145 | 0 |
| 1000 | 4579141 | 66087 | 1179 | 1200 |
| 1024 (default) | 6914643 | 847651 | -43 | 103 |

`operations` = N³ (multiply-adds).

## Memory, GC, warm-up
Baseline BEFORE allocating A, B, C; release them after verification → leakedBytes. `gcCount`/`gcPauseNs` around
the measured section (benchmarks/README.md). Warm-up before the baseline: multiply two 64×64 matrices with the same
strategy and thread count (lets JITs compile the hot loop).

## Files / entries
| lang | folder | entry | main file |
|---|---|---|---|
| csharp | csharp | MatrixMultiply (MatrixMultiply.csproj) | Program.cs |
| rust | rust | matrix_multiply (Cargo package name) | src/main.rs |
| java | java | MatrixMultiply | MatrixMultiply.java |
| go | go | matrix_multiply (module matrix_multiply) | main.go |
| c | c | matrix_multiply | matrix_multiply.c |
| cpp | cpp | matrix_multiply | matrix_multiply.cpp |
| node | node | matrix_multiply | matrix_multiply.js |
| python | python | matrix_multiply | matrix_multiply.py |
