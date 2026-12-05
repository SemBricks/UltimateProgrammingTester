# Reference for benchmarks/binary-trees/SPEC.md: exact node counts (checksum) per depth parameter.
MIN_DEPTH = 4
def totals(n):
    max_depth = max(MIN_DEPTH + 2, n)
    nodes = lambda d: (1 << (d + 1)) - 1          # nodes in a complete tree of depth d
    stretch = nodes(max_depth + 1)
    long_lived = nodes(max_depth)
    iterations = 0
    for d in range(MIN_DEPTH, max_depth + 1, 2):
        iterations += (1 << (max_depth - d + MIN_DEPTH)) * nodes(d)
    return stretch + iterations + long_lived
for n in (6, 10, 16, 18, 20, 21):
    print(f"depth={n}: checksum/nodes = {totals(n)}")
