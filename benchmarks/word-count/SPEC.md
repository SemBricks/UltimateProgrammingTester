# Word count (hash map) — implementation spec

Counts how often every word occurs in a generated text and reports the 10 most frequent words. This is the most
"real-world" test: string handling, hashing, many small allocations — so memory, allocation and garbage-collector
numbers matter here. Every implementation MUST follow this spec exactly so results are comparable.

## Arguments
`--threads T --param words=<W> --param vocabulary=<V> --param seed=<S> --param strategy=builtin|openaddressing`
(W: 1..100,000,000, V: 1..10,000,000, seed: 1..4,294,967,295). Unknown arguments → `ERROR ...` on stderr, exit 2.

## Text generation (identical in every language, NOT timed)
xorshift32 with `uint32 x = seed` (same as the sort test):
```
next(): x ^= x << 13; x ^= x >> 17; x ^= x << 5; return x
```
`B` = number of bits of V (the smallest B with 2^B > V, e.g. V = 100,000 → B = 17). For each of the W words:
```
k  = next() % (B + 1)
id = (next() & ((1 << k) - 1)) % V          (uint32 math; k ≤ 24 because V ≤ 10,000,000)
```
This gives a Zipf-like distribution (P(word) ≈ 1/rank) using integers only, like real language: with V = 100,000 the
most common word is ~11% of the text, the top 100 words ~48% (English: ~50%).

Spelling of word `id` (ASCII lowercase):
```
s = ""
x = id
do { s += char('a' + x % 26); x = x / 26 } while (x > 0)
for k in 0 .. (id % 6) - 1:  s += char('a' + (id + k) % 26)
```
The text is all words joined by exactly one space ' ' (no leading/trailing space).
Keep it in the language's natural form for the strategy: a string for `builtin` (C# string, Java String, Python str,
JS string, Go string, Rust String, C++ std::string, C char*), and a byte array for `openaddressing`
(C# byte[], Java byte[], Python bytes, Node Buffer/Uint8Array, Go []byte, Rust Vec<u8>, C/C++ char buffer).

## Measured section (timer + CPU time + GC readings around exactly this)
1. **Split into T chunks at word boundaries**: nominal start of chunk t = len*t/T (64-bit); for t > 0 move the start
   forward to just after the next space (or to len). Chunk t ends where chunk t+1 starts (the last chunk ends at len;
   a chunk may be empty). T = 1 → one chunk on one worker thread or the main thread.
2. **Count** every chunk in parallel (one thread per chunk) into its own map with the selected strategy.
3. **Merge** (if T > 1): on the coordinating thread, add the counts of maps 1..T-1 into map 0.
4. **Top 10**: collect all (word, count) entries of the final map, sort by count descending with the standard sort
   (ties in any order), take the first 10 counts.

## Strategies
* `builtin` — what a typical developer writes with the standard library: split the chunk on ' ' with the standard
  split/tokenizer and count in the standard hash map with the standard string type as key. Function `countBuiltin`
  (C#: `CountBuiltin`, Rust: `count_builtin`). Per language:
  C# `chunk.Split(' ')` + `Dictionary<string,int>` (`CollectionsMarshal.GetValueRefOrAddDefault` is fine);
  Java `split(" ")` / manual indexOf loop + `HashMap<String,Integer>.merge`; Python `str.split()` + `dict.get`
  (not Counter — keep it a plain dict loop); Node `split(' ')` + `Map`; Go `strings.Fields` + `map[string]int`;
  Rust `split(' ')` + `HashMap<&str, u32>` (borrowing is idiomatic Rust); C++ `std::string_view` tokens +
  `std::unordered_map<std::string, int>`; **C has no standard hash map**: use the same table as `openaddressing`
  but with `strtok_r`/manual tokenizing into `strdup`ed keys (document this).
* `openaddressing` — the same hand-written table in every language, zero-copy (keys point into the text bytes).
  Function `countOpenAddressing` (C#: `CountOpenAddressing`, Rust: `count_open_addressing`):
  - Hash: FNV-1a 32-bit over the word bytes: `h = 2166136261; for b: h ^= b; h *= 16777619` (uint32 wrapping).
  - Table: power-of-two capacity, starting at 1024; parallel arrays `keyStart[int32]`, `keyLen[int32]`,
    `hash[uint32]`, `count[int32]`; empty slot = keyLen 0 (words are never empty).
  - Lookup: `i = h & (cap-1)`; linear probing (`i = (i+1) & (cap-1)`); match = same hash AND same length AND
    same bytes.
  - Grow ×2 and re-insert all entries when `size * 2 > cap` (load factor 0.5), checked before inserting a new key.
  - Tokenize by scanning bytes: a word is a maximal run of non-space bytes.
  - Merge (T > 1): insert each entry of tables 1..T-1 into table 0, adding counts (keys still point into the shared text).

Mark the strategy functions non-inlinable where the language allows. Wrap each in `// <strategy:builtin>` …
`// </strategy:builtin>` and `// <strategy:openaddressing>` … `// </strategy:openaddressing>` (Python: `# <strategy:…>`).
Implementations must be reasonable, idiomatic and optimized (release builds, no debug checks, no deliberately slow
code) — but no exotic tricks either (no SIMD intrinsics, no custom allocators, no unsafe hacks beyond what the
language's normal style uses).

## Verification and RESULT (after the timer)
`valid` = (sum of all counts in the final map == W) AND (W == 0 OR distinct > 0).
`operations` = W.
`checksum` = distinct * 100000000 + Σ_{r=0..9} (r+1) * top[r]   (top[r] = r-th highest count, missing ranks = 0).
Identical in every language and strategy for the same W, V and seed.

## Memory, GC, progress
Heap baseline (and allocation / GC readings for the memory metrics) BEFORE generating the text; release the text
and all maps after verification, force collection where applicable, measure again → leakedBytes.
`gcCount` / `gcPauseNs` around the measured section only (see benchmarks/README.md).
Progress: `PROGRESS <done> <total>`, total = T + 1; print 0 before counting, after all chunks are counted (T), and
after merge + top-10 (T + 1).
Warm-up before the baseline: run the full measured section once on a small text (W = 20,000, same V and seed) with
the same strategy and thread count.

## Files / entries
| lang | folder | entry | main file |
|---|---|---|---|
| csharp | csharp | WordCount (WordCount.csproj) | Program.cs |
| rust | rust | word_count (Cargo package name) | src/main.rs |
| java | java | WordCount | WordCount.java |
| go | go | word_count (module word_count) | main.go |
| c | c | word_count | word_count.c |
| cpp | cpp | word_count | word_count.cpp |
| node | node | word_count | word_count.js |
| python | python | word_count | word_count.py |

## Reference checksums (seed 42) — every language and strategy MUST produce these
Computed by `reference/reference.py` (plain Python, slow but obviously correct):

| W | V | checksum | distinct words | top 3 counts | text bytes |
|---|---|---|---|---|---|
| 1,000 | 7 | 700002146 | 7 | 506, 212, 92 | 3,004 |
| 20,000 | 100,000 | 666900018546 | 6,669 | 2,149, 1,096, 564 | 105,426 |
| 1,000,000 | 100,000 | 6748500910812 | 67,485 | 111,173, 55,847, 27,939 | 5,246,386 |
| 5,000,000 | 100,000 | 9584004553702 | 95,840 | 556,041, 277,150, 139,008 | 26,249,261 |
