# Binary trees — implementation spec

The classic memory-management stress test (after the Computer Language Benchmarks Game): build tens of millions of
small tree nodes, count them and throw them away again, while one long-lived tree stays alive the whole time.
It measures the allocator and garbage collector under heavy pressure — and, with the `arena` strategy, the same
work without per-node allocations. Every implementation MUST follow this spec exactly.

## Arguments
`--threads T --param depth=<N> --param strategy=heap|arena` (N: 6..22, T: 1..4096). Unknown arguments → `ERROR ...`
on stderr, exit 2.

## Algorithm (the measured section — timer, CPU time and GC readings around all of it)
```
minDepth = 4
maxDepth = max(minDepth + 2, N)

1. stretch:    build a tree of depth maxDepth + 1, check it, discard it            (main thread)
2. long-lived: build a tree of depth maxDepth, keep it alive until step 4            (main thread)
3. for d = minDepth; d <= maxDepth; d += 2:
       iterations = 1 << (maxDepth - d + minDepth)
       split the iterations evenly over T threads (thread t does iterations*t/T .. iterations*(t+1)/T)
       each thread: for each of its iterations: build a tree of depth d, check it, discard it; sum the checks
       wait for all threads, add their sums
4. check the long-lived tree, then discard it
checksum = sum of ALL checks (stretch + every iteration tree + long-lived)
```
A tree of depth 0 is a single node; depth d has two children of depth d-1. `check(node)` = number of nodes
= 1 + check(left) + check(right) (leaves: 1). Build and check recursively, exactly like this (no closed formulas,
no reuse of trees, no caching): the point is to really create and visit every node.

## Strategies
* `heap` — one normal heap object per node, the way you'd normally write a tree in the language:
  C# `sealed class Node { Node? Left, Right }`; Java `final class Node { Node left, right; }`;
  Go `type Node struct{ left, right *Node }` with `&Node{}`; Node.js `class Node { constructor(l, r) {...} }`;
  Python `class Node` with `__slots__ = ("left", "right")`; Rust `struct Node { left: Option<Box<Node>>, right: ... }`;
  C++ `struct Node { std::unique_ptr<Node> left, right; }` (std::make_unique); C `malloc` per node + recursive `free`.
  Discarding = dropping the last reference (GC languages) / dropping the Box or unique_ptr / recursive free (C).
  Functions: `bottomUpTree(depth)` and `check(node)` (C#: `BottomUpTree`/`Check`, Rust: `bottom_up_tree`/`check`).
* `arena` — no per-node allocation: nodes live in two preallocated int32 arrays `left[]` / `right[]` (index -1 = no
  child) owned by the building thread; `next` = next free index. `bottomUpTreeArena(arena, depth)`:
  `idx = next++; if depth > 0 { left[idx] = build(depth-1); right[idx] = build(depth-1) } else { left[idx] = right[idx] = -1 }`.
  Discarding a tree = resetting `next = 0`. Each worker thread allocates ONE arena sized for the largest tree it
  builds (2^(maxDepth+1) - 1 nodes) inside the measured section; the stretch and the long-lived tree get their own
  arenas (allocated inside the measured section, released when discarded).
  Functions: `bottomUpTreeArena`, `checkArena` (C#: `BottomUpTreeArena`/`CheckArena`, Rust: `bottom_up_tree_arena`/`check_arena`).

Mark build/check functions non-inlinable where the language allows. Wrap each strategy's code in
`// <strategy:heap>` … `// </strategy:heap>` and `// <strategy:arena>` … `// </strategy:arena>` (Python `# <strategy:…>`).
Release builds, idiomatic and reasonably optimized; no exotic tricks (no custom allocators for `heap`, no SIMD, no
object pools). Recursion depth is at most 23, so plain recursion is fine.

## Verification and RESULT
`checksum` = the total of all checks = total number of nodes built; `operations` = the same number.
`valid` = checksum equals the expected total, computed independently with the formula:
`nodes(d) = 2^(d+1) - 1; expected = nodes(maxDepth+1) + nodes(maxDepth) + Σ_d iterations(d) * nodes(d)`.

| depth | checksum / nodes built |
|---|---|
| 6 | 4,398 |
| 10 | 135,854 |
| 16 | 14,985,902 |
| 18 (default) | 68,332,206 |
| 20 | 306,883,246 |
| 21 | 613,766,494 |

## Memory, GC, progress, warm-up
Heap baseline (and allocation readings) BEFORE step 1; after step 4 everything is released → force collection
where applicable → measure again → leakedBytes. `gcCount`/`gcPauseNs` around the measured section
(benchmarks/README.md). Peak memory is especially interesting here (the long-lived tree stays alive).
Progress: total = 3 + number of depth levels; print 0 at the start, then after the stretch tree, after the long-lived
tree, after each depth level, and after step 4.
Warm-up before the baseline: run the whole algorithm once with depth 6 with the same strategy and thread count.

## Files / entries
| lang | folder | entry | main file |
|---|---|---|---|
| csharp | csharp | BinaryTrees (BinaryTrees.csproj) | Program.cs |
| rust | rust | binary_trees (Cargo package name) | src/main.rs |
| java | java | BinaryTrees | BinaryTrees.java |
| go | go | binary_trees (module binary_trees) | main.go |
| c | c | binary_trees | binary_trees.c |
| cpp | cpp | binary_trees | binary_trees.cpp |
| node | node | binary_trees | binary_trees.js |
| python | python | binary_trees | binary_trees.py |
