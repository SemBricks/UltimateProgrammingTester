# Recursion — implementation spec

Function-call overhead and stack use. Three strategies: naive recursive Fibonacci (millions of tiny calls),
the Ackermann function A(3, m) (very deep recursion, tens of thousands of nested calls) and the same Fibonacci
computation with an explicit stack instead of function calls (shows what a call costs). Every implementation MUST
follow this spec exactly.

## Arguments
`--threads T --param fib=<n> --param ackermann=<m> --param repeat=<R> --param strategy=fibonacci|ackermann|explicitstack`
(n: 1..45, m: 0..12, R: 1..1024). Unknown arguments → `ERROR ...` on stderr, exit 2.
`fibonacci` and `explicitstack` use n; `ackermann` uses m. Every run computes the function R times.

## Stack and threads (all strategies)
Run every computation on worker threads created with a **256 MB stack** (also when T = 1) so deep recursion never
depends on the platform's small default stack: C# `new Thread(start, 256 MB)`, Java `new Thread(null, r, name, 256 MB)`,
Rust `thread::Builder::stack_size`, C/C++ `pthread_attr_setstacksize` (pthreads, also in C++ — std::thread can't set
it), Go goroutines (stacks grow automatically; no setting needed), Node.js worker threads with
`resourceLimits.stackSizeMb = 256` (always workers, also for T = 1; pool started before the timer like the other
Node tests), Python `threading.stack_size(256 MB)` + `sys.setrecursionlimit(100000)`.
Repetitions are split over the threads: thread t does repetitions [R·t/T, R·(t+1)/T).

## Defeating "compute once, reuse" optimisations
Before the timer, fill an array `inputs[R]` with the input value (n or m) parsed from the arguments. Repetition r reads
its input from `inputs[r]` (memory, not a constant), and the results are summed. (Rust may additionally use
`std::hint::black_box`, C/C++ a `volatile` read.) Never memoise, never use closed formulas inside the measured code.

## Strategies (measured: all R repetitions)
* `fibonacci` — `fib(k) = k < 2 ? k : fib(k-1) + fib(k-2)` on 64-bit integers. Function `fib` (C#: `Fib`, Rust: `fib`).
* `ackermann` — `ack(m, n) = m == 0 ? n + 1 : n == 0 ? ack(m-1, 1) : ack(m-1, ack(m, n-1))`, called as `ack(3, m)`,
  64-bit integers, plain recursion (no manual tail-call rewriting). Function `ack` (C#: `Ack`, Rust: `ack`).
* `explicitstack` — the same Fibonacci tree walked with a manual stack, no recursive calls. Function `fibStack`
  (C#: `FibStack`, Rust: `fib_stack`):
  ```
  fibStack(n): stack = int array of capacity n + 2 (allocated in this function); push n; sum = 0
    while stack not empty: k = pop
      if k < 2: sum += k else: push k - 1; push k - 2
    return sum
  ```
Mark the functions non-inlinable where possible (they're recursive anyway). Wrap each strategy's function(s) in
`// <strategy:fibonacci>` … `// </strategy:fibonacci>` etc. (Python `# <strategy:…>`). Idiomatic release code; no
exotic tricks.

## Verification and RESULT
`checksum` = Σ of the R results. `valid` = every result equals the expected value: fib(n) computed with a simple
loop (a,b = b,a+b), or A(3, m) = 2^(m+3) − 3. `operations` = number of function calls / stack visits:
fibonacci and explicitstack: R · (2·fib(n+1) − 1); ackermann: R · calls(m) from the table below
(implementations may compute the call count with the formula in reference/reference.py or a small lookup table).

| n | fib(n) | calls | | m | A(3, m) | calls | max depth |
|---|---|---|---|---|---|---|---|
| 20 | 6,765 | 21,891 | | 5 | 253 | 42,438 | ~254 |
| 27 | 196,418 | 635,621 | | 7 | 1,021 | 693,964 | ~1,022 |
| 30 | 832,040 | 2,692,537 | | 8 | 2,045 | 2,785,999 | ~2,046 |
| 32 (default) | 2,178,309 | 7,049,155 | | 9 (default) | 4,093 | 11,164,370 | ~4,094 |
| 35 | 9,227,465 | 29,860,703 | | 10 | 8,189 | 44,698,325 | ~8,190 |
| 40 | 102,334,155 | 331,160,281 | | 12 | 32,765 | 715,664,091 | ~32,766 |

Ackermann call counts for all m in 0..12: calls(0) = 15, and in general compute them with reference.py's c3(m).
(c3: 0→15, 1→106, 2→541, 3→2432, 4→10307, 5→42438, 6→172233, 7→693964, 8→2785999, 9→11164370, 10→44698325,
11→178875096, 12→715664091.)

## Progress, memory, GC, warm-up
`PROGRESS <repetitions done> <R>` from the coordinating thread every 250 ms while waiting (shared atomic counter),
plus a final `PROGRESS R R`. Memory baseline before the measured section, leakedBytes after; gcCount/gcPauseNs as in
benchmarks/README.md. Warm-up before the baseline: the same strategy with n = 20 / m = 5, R = T, same thread count.

## Files / entries
| lang | folder | entry | main file |
|---|---|---|---|
| csharp | csharp | Recursion (Recursion.csproj) | Program.cs |
| rust | rust | recursion (Cargo package name) | src/main.rs |
| java | java | Recursion | Recursion.java |
| go | go | recursion (module recursion) | main.go |
| c | c | recursion | recursion.c |
| cpp | cpp | recursion | recursion.cpp |
| node | node | recursion | recursion.js |
| python | python | recursion | recursion.py |
