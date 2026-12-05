"""Recursion — Python implementation (CPython 3.11+, standard library only). See ../SPEC.md.

Notes:
* Every computation runs on a threading.Thread created after threading.stack_size(255 MB; CPython rejects 256 MB), and the recursion limit
  is raised to 100,000, so the deep Ackermann recursion (A(3, m) nests about 2^(m+3) calls) never hits the default
  limit of 1,000 frames.
* With the GIL only one thread runs Python code at a time, so extra threads cannot speed this up; free-threaded builds
  ("3.14t") run them in parallel.
* Memory: leaks are checked in a separate, untimed pass under tracemalloc (small inputs); "allocatedBytes" is not
  reported (CPython has no cheap byte counter).
* Garbage collector: gcCount / gcPauseNs count the cyclic collector runs (gc.callbacks) during the measured section.
"""
import gc
import json
import sys
import threading
import time
import tracemalloc

STRATEGIES = ("fibonacci", "ackermann", "explicitstack")
# The spec asks for 256 MB stacks; CPython rejects sizes of 256 MB and more (THREAD_MAX_STACKSIZE = 0x10000000 is an
# exclusive upper bound on Windows), so Python uses 255 MB — far more than even A(3, 12) needs.
STACK_SIZE = 255 * 1024 * 1024

# Calls of ack(3, m) for m = 0..12 (see reference/reference.py).
ACK_CALLS = (15, 106, 541, 2432, 10307, 42438, 172233, 693964, 2785999, 11164370, 44698325, 178875096, 715664091)


def parse_args(argv):
    opts = {"threads": 1, "fib": 32, "ackermann": 9, "repeat": 16, "strategy": "fibonacci"}
    limits = {"fib": (1, 45), "ackermann": (0, 12), "repeat": (1, 1024)}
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
            if key in limits:
                opts[key] = parse_int(value, key, *limits[key])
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


# <strategy:fibonacci>
def fib(n):
    """Naive recursive Fibonacci: millions of tiny calls."""
    return n if n < 2 else fib(n - 1) + fib(n - 2)
# </strategy:fibonacci>


# <strategy:ackermann>
def ack(m, n):
    """The Ackermann function, called as ack(3, m): very deep recursion."""
    if m == 0:
        return n + 1
    if n == 0:
        return ack(m - 1, 1)
    return ack(m - 1, ack(m, n - 1))
# </strategy:ackermann>


# <strategy:explicitstack>
def fibStack(n):
    """The same Fibonacci tree walked with a manual stack (a list) instead of recursive calls."""
    stack = [n]
    push = stack.append
    pop = stack.pop
    total = 0
    while stack:
        k = pop()
        if k < 2:
            total += k
        else:
            push(k - 1)
            push(k - 2)
    return total
# </strategy:explicitstack>


def compute_one(strategy, value):
    if strategy == "fibonacci":
        return fib(value)
    if strategy == "ackermann":
        return ack(3, value)
    return fibStack(value)


def fib_loop(n):
    a, b = 0, 1
    for _ in range(n):
        a, b = b, a + b
    return a


def expected_value(strategy, value):
    return (1 << (value + 3)) - 3 if strategy == "ackermann" else fib_loop(value)


def calls_per_computation(strategy, value):
    return ACK_CALLS[value] if strategy == "ackermann" else 2 * fib_loop(value + 1) - 1


class Counter:
    """Finished repetitions, shared by the worker threads (a lock keeps it exact on free-threaded builds too)."""

    def __init__(self):
        self.done = 0
        self.lock = threading.Lock()

    def add(self):
        with self.lock:
            self.done += 1


def compute(inputs, threads, strategy, expected, report):
    """Runs repetitions [R*t//T, R*(t+1)//T) on each of T threads with a 256 MB stack; repetition r reads its input from
    inputs[r]. Returns (sum of results, every result was the expected value)."""
    repeat = len(inputs)
    done = Counter()
    finished = threading.Event()
    remaining = [threads]
    sums = [0] * threads
    oks = [True] * threads
    lock = threading.Lock()

    def work(t, first, last):
        total = 0
        ok = True
        for r in range(first, last):
            result = compute_one(strategy, inputs[r])
            ok = ok and result == expected
            total += result
            done.add()
        sums[t] = total
        oks[t] = ok
        with lock:
            remaining[0] -= 1
            if remaining[0] == 0:
                finished.set()

    if report:
        print(f"PROGRESS 0 {repeat}", flush=True)
    previous = threading.stack_size(STACK_SIZE)
    try:
        workers = [threading.Thread(target=work, args=(t, repeat * t // threads, repeat * (t + 1) // threads))
                   for t in range(threads)]
        for w in workers:
            w.start()
    finally:
        threading.stack_size(previous)
    while not finished.wait(0.25):
        if report:
            print(f"PROGRESS {done.done} {repeat}", flush=True)
    for w in workers:
        w.join()
    if report:
        print(f"PROGRESS {repeat} {repeat}", flush=True)
    return sum(sums), all(oks)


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
    """Untimed pass under tracemalloc with small inputs: bytes still allocated after everything was released = leaked."""
    gc.collect()
    tracemalloc.start()
    value = min(o["ackermann"], 5) if o["strategy"] == "ackermann" else min(o["fib"], 18)
    inputs = [value] * o["threads"]
    compute(inputs, o["threads"], o["strategy"], expected_value(o["strategy"], value), False)
    del inputs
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

    sys.setrecursionlimit(100000)
    print("READY", flush=True)
    strategy = o["strategy"]
    value = o["ackermann"] if strategy == "ackermann" else o["fib"]

    # Warm-up: the same strategy with n = 20 / m = 5, R = T, same thread count.
    warm = 5 if strategy == "ackermann" else 20
    compute([warm] * o["threads"], o["threads"], strategy, expected_value(strategy, warm), False)

    expected = expected_value(strategy, value)
    inputs = [value] * o["repeat"]
    gc.collect()

    meter = GcMeter()
    gc.callbacks.append(meter)
    try:
        meter.active = True
        cpu_before = time.process_time_ns()
        start = time.perf_counter_ns()
        checksum, all_ok = compute(inputs, o["threads"], strategy, expected, True)
        elapsed = time.perf_counter_ns() - start
        cpu = time.process_time_ns() - cpu_before
        meter.active = False
    finally:
        gc.callbacks.remove(meter)

    valid = all_ok and checksum == expected * o["repeat"]
    del inputs
    leaked = leak_check(o)

    result = {
        "protocol": 1,
        "language": "python",
        "runtime": runtime_description(),
        "threads": o["threads"],
        "operations": calls_per_computation(strategy, value) * o["repeat"],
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
