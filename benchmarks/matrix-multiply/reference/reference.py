# Reference for benchmarks/matrix-multiply/SPEC.md. Exact integer arithmetic (numpy int64),
# so it matches every correct implementation bit for bit regardless of summation order.
import sys
def gen(n, seed):
    x = seed & 0xFFFFFFFF
    vals = []
    for _ in range(2 * n * n):
        x ^= (x << 13) & 0xFFFFFFFF; x ^= x >> 17; x ^= (x << 5) & 0xFFFFFFFF
        vals.append(int(x % 17) - 8)
    return vals[:n*n], vals[n*n:]
def checksum(n, seed):
    import numpy as np
    a, b = gen(n, seed)
    A = np.array(a, dtype=np.int64).reshape(n, n); B = np.array(b, dtype=np.int64).reshape(n, n)
    C = A @ B
    i = np.arange(n).reshape(n, 1); j = np.arange(n).reshape(1, n)
    w = (i * 31 + j * 17) % 13 + 1
    return int(C.sum()), int((C * w).sum()), int(C[0, 0]), int(C[n-1, n-1])
for n in (1, 3, 64, 256, 1000, 1024):
    s, cs, c00, cnn = checksum(n, 42)
    print(f"n={n}: sum={s} checksum={cs} C[0][0]={c00} C[n-1][n-1]={cnn}")
