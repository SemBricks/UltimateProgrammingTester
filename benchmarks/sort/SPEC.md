# Sort N numbers — implementation spec

Every language implementation MUST follow this exactly, so results are comparable and verifiable.

## Arguments
`--threads T --param n=<N> --param seed=<S> --param algorithm=builtin|quicksort`
(n: 1..200,000,000, seed: 1..4,294,967,295, T: 1..4096). Unknown arguments → `ERROR ...` on stderr, exit 2.

## Data (identical in every language)
xorshift32 with `uint32 x = seed`:
```
next(): x ^= x << 13; x ^= x >> 17; x ^= x << 5; return x      (all uint32, wrapping)
a[i] = int32(next() >> 1)        for i = 0 .. N-1   (values 0 .. 2^31-1)
```
Store as a contiguous array of 32-bit signed integers (C# int[], Java int[], Rust Vec<i32>, Go []int32,
C int32_t*, C++ std::vector<int32_t>, Node Int32Array). `sum32` = sum of all values modulo 2^32.

## Measured section (only this is timed, and CPU time is taken around it)
1. Split into T chunks: chunk t = [N*t/T, N*(t+1)/T) (use 64-bit math). Sort every chunk in parallel
   (one thread per chunk; T = 1 → sort on one worker thread or the main thread) with the selected algorithm.
2. If T > 1: merge rounds. runs = the T sorted chunks. While more than one run: merge runs (0,1), (2,3), … in
   parallel (one thread per pair) from `src` into `dst`; an odd last run is copied unchanged; swap src/dst.
   The merge buffer (N ints) is allocated BEFORE the timer starts. Merge = standard two-pointer merge, taking
   from the left run on ties (<=).

## Strategies
* `builtin` — the language's standard library sort on the chunk:
  C#: `Array.Sort(a, lo, len)`; Java: `Arrays.sort(a, lo, hi)`; Rust: `slice.sort_unstable()`;
  Go: `slices.Sort` (go1.21+, use a `//go:build go1.21` file) with a `sort.Sort` typed fallback for older Go;
  C: `qsort` with an int32 comparator; C++: `std::sort`; Node: `Int32Array.prototype.subarray(lo,hi).sort()`.
  Wrap it in a function named `sortBuiltin` (C#: `SortBuiltin`, Rust: `sort_builtin`) so the Code view can show it.
* `quicksort` — this exact algorithm, function named `quickSort` (C#: `QuickSort`, Rust: `quick_sort`),
  sorting a[lo..hi) (hi exclusive), recursion on the smaller side only:
```
quickSort(a, lo, hi):
  while hi - lo > 16:
    mid = lo + (hi - lo) / 2
    pivot = median(a[lo], a[mid], a[hi-1])          // max(min(x,y), min(max(x,y), z))
    i = lo; j = hi - 1
    while i <= j:
      while a[i] < pivot: i++
      while a[j] > pivot: j--
      if i <= j: swap(a[i], a[j]); i++; j--
    if (j + 1 - lo) < (hi - i): quickSort(a, lo, j + 1); lo = i
    else:                       quickSort(a, i, hi);     hi = j + 1
  insertion sort a[lo..hi)
```
  (Use signed indices where `j` can drop below `lo`.) Mark sortBuiltin/quickSort as not inlinable where the language
  allows it. Wrap each strategy's function(s) in `// <strategy:builtin>` … `// </strategy:builtin>` and
  `// <strategy:quicksort>` … `// </strategy:quicksort>` markers.

## Verification (after the timer)
`valid` = array is non-decreasing AND sum32 of the result == sum32 of the input.
`checksum` = the median value `a[N/2]` (identical in every language for the same N and seed).
`operations` = N.

## Progress
`PROGRESS <done> <total>` where total = T + number of merge rounds; print `PROGRESS 0 <total>` before sorting,
after the chunk sorts, and after each merge round (from the coordinating thread).

## Memory
Take the heap baseline (and allocation counter) BEFORE generating the data. After verification release the
data and merge buffer (free / drop / null + GC as appropriate) and measure again: leakedBytes = after − before.
allocatedBytes = bytes allocated from the baseline until after verification (whatever the language can report,
same mechanisms as the count-loop implementations). Reuse each language's count-loop helpers for peak memory,
CPU time and timing (copy them; implementations stay self-contained).

## RESULT
Same JSON fields as count-loop: protocol, language, runtime, threads, operations, checksum, valid, elapsedNs,
cpuTimeNs, peakMemoryBytes, heapBeforeBytes, heapAfterBytes, leakedBytes, allocatedBytes (omit what you can't measure).
Print `READY` first. A small warm-up (sort 20,000 numbers with the same algorithm and thread count) runs before the
baseline so JIT/runtime one-time costs are excluded.

## Files / entries
| lang | folder | entry | main file |
|---|---|---|---|
| csharp | csharp | SortBench (SortBench.csproj) | Program.cs |
| rust | rust | sort_bench (Cargo package name) | src/main.rs |
| java | java | SortBench | SortBench.java |
| go | go | sort_bench (module sort_bench) | main.go |
| c | c | sort_bench | sort_bench.c |
| cpp | cpp | sort_bench | sort_bench.cpp |
| node | node | sort_bench | sort_bench.js |
