# Reference for benchmarks/recursion/SPEC.md: exact results and call counts.
from functools import lru_cache
def fib(n):
    a, b = 0, 1
    for _ in range(n): a, b = b, a + b
    return a
def fib_calls(n):            # calls of naive fib(n) with fib(0)=0, fib(1)=1
    return 2 * fib(n + 1) - 1
def ack3(m):                 # A(3, m) = 2^(m+3) - 3
    return (1 << (m + 3)) - 3
def c1(n): return 2 * n + 2                      # calls of A(1, n)
@lru_cache(None)
def c2(n): return 2 * n * n + 7 * n + 5          # calls of A(2, n) (closed form of the recurrence)
@lru_cache(None)
def c3(n): return 1 + c2(1) if n == 0 else 1 + c3(n - 1) + c2(ack3(n - 1))
def ack_depth(m):            # maximum nesting depth reached by the recursion, approximately A(3,m)+1 frames
    return ack3(m) + 1
import sys; sys.setrecursionlimit(100000)
# sanity: verify call counts against a direct recursive count for small cases
def A(m, n, cnt):
    cnt[0] += 1
    if m == 0: return n + 1
    if n == 0: return A(m - 1, 1, cnt)
    return A(m - 1, A(m, n - 1, cnt), cnt)
for m in range(0, 6):
    cnt = [0]; v = A(3, m, cnt); assert v == ack3(m) and cnt[0] == c3(m), (m, v, cnt[0], c3(m))
for n in range(0, 20):
    calls = [0]
    def f(k):
        calls[0] += 1
        return k if k < 2 else f(k - 1) + f(k - 2)
    assert f(n) == fib(n) and calls[0] == fib_calls(n)
print("fibonacci n: value, calls")
for n in (20, 27, 30, 32, 35, 40): print(f"  fib({n}) = {fib(n)}, calls = {fib_calls(n)}")
print("ackermann A(3,m): value, calls, max depth")
for m in (5, 7, 8, 9, 10, 11, 12): print(f"  A(3,{m}) = {ack3(m)}, calls = {c3(m)}, depth ~ {ack_depth(m)}")
