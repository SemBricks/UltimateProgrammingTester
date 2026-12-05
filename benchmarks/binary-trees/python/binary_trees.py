"""Binary trees — Python implementation (CPython 3.11+, standard library only). See ../SPEC.md.

Notes on fairness:
* heap = one normal Python object per node: a class with __slots__ = ("left", "right") (the idiomatic, memory-lean
  way to write a node class). Dropping the last reference frees the tree (reference counting); the cyclic garbage
  collector also runs regularly because millions of container objects are created.
* arena = two array('i') (int32) arrays per thread and an index counter, exactly as specified. Still interpreted
  Python, so the arena saves allocations but not the interpreter overhead.
* Threads are threading.Thread. With the GIL only one thread runs Python code at a time; free-threaded builds
  ("3.14t") run them in parallel. Workers live for the whole of step 3 (one arena each) and a threading.Barrier
  separates the depth levels.
* Memory: leaks are checked in a separate, untimed pass under tracemalloc (depth 8); "allocatedBytes" is not
  reported (CPython has no cheap byte counter).
* Garbage collector: gcCount / gcPauseNs count the cyclic collector runs (gc.callbacks) during the measured
  section. Reference counting frees most objects immediately and is not a "collection".
"""
import gc
import json
import sys
import threading
import time
import tracemalloc
from array import array

STRATEGIES = ("heap", "arena")
MIN_DEPTH = 4


def parse_args(argv):
    opts = {"threads": 1, "depth": 18, "strategy": "heap"}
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
            if key == "depth":
                opts["depth"] = parse_int(value, "depth", 6, 22)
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


# <strategy:heap>
class Node:
    """One heap object per node; a leaf has no children."""

    __slots__ = ("left", "right")

    def __init__(self, left, right):
        self.left = left
        self.right = right


def bottomUpTree(depth):
    if depth > 0:
        return Node(bottomUpTree(depth - 1), bottomUpTree(depth - 1))
    return Node(None, None)


def check(node):
    left = node.left
    return 1 if left is None else 1 + check(left) + check(node.right)
# </strategy:heap>


# <strategy:arena>
class Arena:
    """No per-node allocation: nodes are indices into two int32 arrays (-1 = no child) owned by one thread."""

    __slots__ = ("left", "right", "next")

    def __init__(self, nodes):
        self.left = array("i", [-1]) * nodes
        self.right = array("i", [-1]) * nodes
        self.next = 0


def bottomUpTreeArena(arena, depth):
    idx = arena.next
    arena.next = idx + 1
    if depth > 0:
        left = bottomUpTreeArena(arena, depth - 1)
        right = bottomUpTreeArena(arena, depth - 1)
        arena.left[idx] = left
        arena.right[idx] = right
    else:
        arena.left[idx] = -1
        arena.right[idx] = -1
    return idx


def checkArena(arena, idx):
    left = arena.left[idx]
    return 1 if left < 0 else 1 + checkArena(arena, left) + checkArena(arena, arena.right[idx])
# </strategy:arena>


def nodes(depth):
    return (1 << (depth + 1)) - 1


def expected_nodes(max_depth):
    """Independent formula for the expected total (stretch + long-lived + every iteration tree)."""
    total = nodes(max_depth + 1) + nodes(max_depth)
    for d in range(MIN_DEPTH, max_depth + 1, 2):
        total += (1 << (max_depth - d + MIN_DEPTH)) * nodes(d)
    return total


def progress(report, done, total):
    if report:
        print(f"PROGRESS {done} {total}", flush=True)


def worker(t, threads, max_depth, strategy, sums, level_done):
    """This worker's share of every depth level; one arena for the whole of step 3, a barrier between levels."""
    arena = Arena(nodes(max_depth)) if strategy == "arena" else None
    level = 0
    for d in range(MIN_DEPTH, max_depth + 1, 2):
        iterations = 1 << (max_depth - d + MIN_DEPTH)
        first = iterations * t // threads
        last = iterations * (t + 1) // threads
        total = 0
        if arena is None:
            for _ in range(first, last):
                total += check(bottomUpTree(d))  # the tree is freed as soon as check() returns
        else:
            for _ in range(first, last):
                arena.next = 0  # discard the previous tree
                total += checkArena(arena, bottomUpTreeArena(arena, d))
        sums[t][level] = total
        level_done.wait()
        level += 1


def run_algorithm(n, threads, strategy, report):
    """Steps 1-4 of the spec. Returns (checksum, max_depth)."""
    max_depth = max(MIN_DEPTH + 2, n)
    levels = (max_depth - MIN_DEPTH) // 2 + 1
    total_steps = 3 + levels
    progress(report, 0, total_steps)

    # 1. Stretch tree: build, check, discard.
    if strategy == "arena":
        stretch = Arena(nodes(max_depth + 1))
        checksum = checkArena(stretch, bottomUpTreeArena(stretch, max_depth + 1))
        del stretch
    else:
        checksum = check(bottomUpTree(max_depth + 1))
    progress(report, 1, total_steps)

    # 2. Long-lived tree, kept alive until step 4.
    if strategy == "arena":
        long_arena = Arena(nodes(max_depth))
        long_root = bottomUpTreeArena(long_arena, max_depth)
    else:
        long_lived = bottomUpTree(max_depth)
    progress(report, 2, total_steps)

    # 3. Short-lived trees, depth level by depth level, spread over the worker threads.
    sums = [[0] * levels for _ in range(threads)]
    level_done = threading.Barrier(threads + 1)
    workers = [threading.Thread(target=worker, args=(t, threads, max_depth, strategy, sums, level_done))
               for t in range(threads)]
    for w in workers:
        w.start()
    for level in range(levels):
        level_done.wait()
        progress(report, 3 + level, total_steps)
    for w in workers:
        w.join()
    checksum += sum(sum(row) for row in sums)

    # 4. Check the long-lived tree, then discard it.
    if strategy == "arena":
        checksum += checkArena(long_arena, long_root)
        del long_arena
    else:
        checksum += check(long_lived)
        del long_lived
    progress(report, total_steps, total_steps)
    return checksum, max_depth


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
    """Untimed pass under tracemalloc (depth 8): bytes still allocated after everything was released = leaked."""
    gc.collect()
    tracemalloc.start()
    run_algorithm(min(o["depth"], 8), o["threads"], o["strategy"], False)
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
    run_algorithm(6, o["threads"], o["strategy"], False)  # warm-up: the whole algorithm once with depth 6
    gc.collect()

    meter = GcMeter()
    gc.callbacks.append(meter)
    try:
        meter.active = True
        cpu_before = time.process_time_ns()
        start = time.perf_counter_ns()
        checksum, max_depth = run_algorithm(o["depth"], o["threads"], o["strategy"], True)
        elapsed = time.perf_counter_ns() - start
        cpu = time.process_time_ns() - cpu_before
        meter.active = False
    finally:
        gc.callbacks.remove(meter)
    leaked = leak_check(o)

    result = {
        "protocol": 1,
        "language": "python",
        "runtime": runtime_description(),
        "threads": o["threads"],
        "operations": checksum,
        "checksum": checksum,
        "valid": checksum == expected_nodes(max_depth),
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
