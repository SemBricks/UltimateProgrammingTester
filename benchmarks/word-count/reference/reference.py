# Reference implementation of benchmarks/word-count/SPEC.md (generator + checksum).
def gen(W, V, seed):
    B = V.bit_length()
    x = seed & 0xFFFFFFFF
    def nxt():
        nonlocal x
        x ^= (x << 13) & 0xFFFFFFFF; x ^= x >> 17; x ^= (x << 5) & 0xFFFFFFFF; return x
    cache = {}; out = []
    for _ in range(W):
        k = nxt() % (B + 1)
        i = (nxt() & ((1 << k) - 1)) % V
        w = cache.get(i)
        if w is None:
            s = []; y = i
            while True:
                s.append(chr(97 + y % 26)); y //= 26
                if y == 0: break
            for k2 in range(i % 6): s.append(chr(97 + (i + k2) % 26))
            w = ''.join(s); cache[i] = w
        out.append(w)
    return ' '.join(out)
def checksum(text, W):
    counts = {}
    for w in text.split(' '):
        counts[w] = counts.get(w, 0) + 1
    assert sum(counts.values()) == W
    top = sorted(counts.values(), reverse=True)[:10] + [0]*10
    return len(counts) * 100000000 + sum((r+1)*top[r] for r in range(10)), len(counts), top[:3], len(text)
for W, V in [(20000,100000),(1000000,100000),(5000000,100000),(1000,7)]:
    print(f"W={W} V={V} seed=42 -> checksum, distinct, top3, textBytes =", checksum(gen(W, V, 42), W))
