"""Matrix multiplication — Python implementation (CPython 3.11+, standard library only). See ../SPEC.md.

Notes on fairness:
* The matrices are flat, row-major Python lists of floats. A list is about 2x faster than array('d') for this
  interpreted inner loop (an array creates a new float object on every read; a list hands out the existing one),
  measured on CPython 3.15: ikj 160x160 228 ms (list) vs 441 ms (array).
* The three strategies are plain Python loops in exactly the spec's loop order, with row offsets hoisted into locals.
  NumPy (which calls an optimised BLAS) would be roughly 1000x faster, but libraries are not allowed: this measures
  the Python language itself.
* Threads are threading.Thread. With the GIL only one thread runs Python code at a time, so extra threads cannot
  speed this up; free-threaded builds ("3.14t") run them in parallel.
* Memory: leaks are checked in a separate, untimed pass under tracemalloc (N <= 64); "allocatedBytes" is not reported
  (CPython has no cheap byte counter).
* Garbage collector: gcCount / gcPauseNs count the cyclic collector runs (gc.callbacks) during the measured section.
"""
import gc
import json
import sys
import threading
import time
import tracemalloc

STRATEGIES = ("naive", "ikj", "blocked")
BLOCK = 64


def parse_args(argv):
    opts = {"threads": 1, "n": 1024, "seed": 42, "strategy": "ikj"}
    i = 0
    while i < len(argv):
        arg = argv[i]
        if arg == "--threads" and i + 1 < len(argv):
            opts["threads"] = parse_int(argv[i + 1], "threads", 1, 4096)
            i += 2
        elif arg == "--param" and i + 1 < len(argv):
            key, sep, value = argv[i + 1].partition("=")
            if not sep:
                raise ValueError("--param needs key=value")
            if key == "n":
                opts["n"] = parse_int(value, "n", 1, 4096)
            elif key == "seed":
                opts["seed"] = parse_int(value, "seed", 1, 4294967295)
            elif key == "strategy":
                if value not in STRATEGIES:
                    raise ValueError(f"unknown strategy '{value}'")
                opts["strategy"] = value
            else:
                raise ValueError(f"unknown parameter '{key}'")
            i += 2
        else:
            raise ValueError(f"unknown argument '{arg}'")
    return opts


def parse_int(text, name, low, high):
    if not text.isdigit() or not (low <= int(text) <= high):
        raise ValueError(f"{name} must be an integer between {low} and {high}")
    return int(text)


def generate(n, seed):
    """A, then B (index order) filled with (xorshift32 % 17) - 8: small whole numbers, so every result is exact."""
    x = seed
    values = []
    append = values.append
    for _ in range(2 * n * n):
        x ^= (x << 13) & 0xFFFFFFFF
        x ^= x >> 17
        x ^= (x << 5) & 0xFFFFFFFF
        append(float(x % 17 - 8))
    return values[:n * n], values[n * n:]


class RowCounter:
    """Finished rows, shared by the worker threads (a lock keeps it exact on free-threaded builds too)."""

    def __init__(self):
        self.done = 0
        self.lock = threading.Lock()

    def add(self, rows):
        with self.lock:
            self.done += rows


# Each thread accumulates into a private list and copies it into the shared C once per row (block). On free-threaded
# CPython every store into a list takes that list's lock, so 15 threads storing into the one shared C would spend
# their time waiting (measured: ikj 256x256 on 15 threads 9.0 s instead of 1.7 s). The arithmetic and loop order are
# exactly the spec's.

# <strategy:naive>
def multiplyNaive(a, b, c, n, row_begin, row_end, rows_done):
    """Textbook i-j-k order: walks B column by column (stride n)."""
    for i in range(row_begin, row_end):
        ai = i * n
        c_row = [0.0] * n
        for j in range(n):
            total = 0.0
            for k in range(n):
                total += a[ai + k] * b[k * n + j]
            c_row[j] = total
        c[ai:ai + n] = c_row
        rows_done.add(1)
# </strategy:naive>


# <strategy:ikj>
def multiplyIkj(a, b, c, n, row_begin, row_end, rows_done):
    """Same work in i-k-j order: every list is read row by row."""
    for i in range(row_begin, row_end):
        ci = i * n
        c_row = c[ci:ci + n]
        for k in range(n):
            a_ik = a[ci + k]
            bk = k * n
            for j in range(n):
                c_row[j] += a_ik * b[bk + j]
        c[ci:ci + n] = c_row
        rows_done.add(1)
# </strategy:ikj>


# <strategy:blocked>
def multiplyBlocked(a, b, c, n, row_begin, row_end, rows_done):
    """Tiled i-k-j with 64 x 64 blocks (in CPython the interpreter, not the cache, dominates the cost)."""
    for ii in range(row_begin, row_end, BLOCK):
        i_end = min(ii + BLOCK, row_end)
        block = c[ii * n:i_end * n]  # private copy of this row block of C
        for kk in range(0, n, BLOCK):
            k_end = min(kk + BLOCK, n)
            for jj in range(0, n, BLOCK):
                j_end = min(jj + BLOCK, n)
                for i in range(ii, i_end):
                    ai = i * n
                    bi = (i - ii) * n
                    for k in range(kk, k_end):
                        a_ik = a[ai + k]
                        bk = k * n
                        for j in range(jj, j_end):
                            block[bi + j] += a_ik * b[bk + j]
        c[ii * n:i_end * n] = block
        rows_done.add(i_end - ii)
# </strategy:blocked>


FUNCTIONS = {"naive": multiplyNaive, "ikj": multiplyIkj, "blocked": multiplyBlocked}


def multiply(a, b, c, n, threads, strategy, report):
    """Splits the rows of C over the threads (thread t: rows n*t//T .. n*(t+1)//T); prints PROGRESS every 250 ms."""
    rows_done = RowCounter()
    function = FUNCTIONS[strategy]
    finished = threading.Event()
    remaining = [threads]
    remaining_lock = threading.Lock()

    def work(first, last):
        function(a, b, c, n, first, last, rows_done)
        with remaining_lock:
            remaining[0] -= 1
            if remaining[0] == 0:
                finished.set()

    if report:
        print(f"PROGRESS 0 {n}", flush=True)
    workers = [threading.Thread(target=work, args=(n * t // threads, n * (t + 1) // threads)) for t in range(threads)]
    for w in workers:
        w.start()
    while not finished.wait(0.25):
        if report:
            print(f"PROGRESS {rows_done.done} {n}", flush=True)
    for w in workers:
        w.join()
    if report:
        print(f"PROGRESS {n} {n}", flush=True)


def verify(c, n):
    """Checksum = sum of C[i][j] * ((i*31 + j*17) % 13 + 1) over the exact whole numbers in C, and whether every
    value really is a whole number."""
    checksum = 0
    whole = True
    for i in range(n):
        ci = i * n
        for j in range(n):
            v = c[ci + j]
            if v != v or v in (float("inf"), float("-inf")) or not v.is_integer():
                whole = False
                continue
            checksum += int(v) * ((i * 31 + j * 17) % 13 + 1)
    # Same wrapping 64-bit result as the other languages (values here never come close to the limit).
    checksum &= 0xFFFFFFFFFFFFFFFF
    if checksum >= 1 << 63:
        checksum -= 1 << 64
    return checksum, whole


class GcMeter:
    """Counts cyclic garbage collections and their duration while `active` (gc.callbacks is process-wide)."""

    def __init__(self):
        self.active = False
        self.count = 0
        self.pause_ns = 0
        self._started = None

    def __call__(self, phase, _info):
        if phase == "start":
            self._started = time.perf_counter_ns() if self.active else None
        elif self._started is not None:
            self.pause_ns += time.perf_counter_ns() - self._started
            self.count += 1
            self._started = None


def leak_check(o):
    """Untimed pass under tracemalloc (N <= 64): bytes still allocated after everything was released = leaked."""
    gc.collect()
    tracemalloc.start()
    n = min(o["n"], 64)
    a, b = generate(n, o["seed"])
    c = [0.0] * (n * n)
    multiply(a, b, c, n, o["threads"], o["strategy"], False)
    verify(c, n)
    del a, b, c
    gc.collect()
    current, _peak = tracemalloc.get_traced_memory()
    tracemalloc.stop()
    return current


def peak_memory_bytes():
    if sys.platform == "win32":
        import ctypes
        from ctypes import wintypes

        class Counters(ctypes.Structure):
            _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                        ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                        ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                        ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                        ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.GetCurrentProcess.restype = wintypes.HANDLE
        kernel32.K32GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(Counters), wintypes.DWORD]
        counters = Counters()
        counters.cb = ctypes.sizeof(Counters)
        if kernel32.K32GetProcessMemoryInfo(kernel32.GetCurrentProcess(), ctypes.byref(counters), counters.cb):
            return int(counters.PeakWorkingSetSize)
        return None
    try:
        if sys.platform.startswith("linux"):
            # VmHWM is this program's own peak. On Linux ru_maxrss also keeps the parent's peak from before exec (e.g. the GUI), so it can be far too high.
            try:
                with open("/proc/self/status", encoding="ascii", errors="replace") as status:
                    for line in status:
                        if line.startswith("VmHWM:"):
                            return int(line.split()[1]) * 1024
            except (OSError, ValueError, IndexError):
                pass
        import resource
        peak = resource.getrusage(resource.RUSAGE_SELF).ru_maxrss
        return peak if sys.platform == "darwin" else peak * 1024
    except (ImportError, OSError):
        return None


def runtime_description():
    gil = "free-threaded" if hasattr(sys, "_is_gil_enabled") and not sys._is_gil_enabled() else "GIL"
    return f"CPython {sys.version.split()[0]} ({gil})"


def main():
    try:
        o = parse_args(sys.argv[1:])
    except ValueError as e:
        print(f"ERROR {e}", file=sys.stderr)
        return 2

    print("READY", flush=True)

    # Warm-up: a 64 x 64 multiplication with the same strategy and thread count.
    wa, wb = generate(64, o["seed"])
    multiply(wa, wb, [0.0] * (64 * 64), 64, o["threads"], o["strategy"], False)
    del wa, wb

    n = o["n"]
    a, b = generate(n, o["seed"])
    c = [0.0] * (n * n)
    gc.collect()

    meter = GcMeter()
    gc.callbacks.append(meter)
    try:
        meter.active = True
        cpu_before = time.process_time_ns()
        start = time.perf_counter_ns()
        multiply(a, b, c, n, o["threads"], o["strategy"], True)
        elapsed = time.perf_counter_ns() - start
        cpu = time.process_time_ns() - cpu_before
        meter.active = False
    finally:
        gc.callbacks.remove(meter)

    checksum, valid = verify(c, n)
    del a, b, c
    leaked = leak_check(o)

    result = {
        "protocol": 1,
        "language": "python",
        "runtime": runtime_description(),
        "threads": o["threads"],
        "operations": n * n * n,
        "checksum": checksum,
        "valid": valid,
        "elapsedNs": elapsed,
        "cpuTimeNs": cpu,
        "gcCount": meter.count,
        "gcPauseNs": meter.pause_ns,
        "heapBeforeBytes": 0,
        "heapAfterBytes": leaked,
        "leakedBytes": leaked,
    }
    peak = peak_memory_bytes()
    if peak:
        result["peakMemoryBytes"] = peak
    print("RESULT " + json.dumps(result, separators=(",", ":")), flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
