"""Sort N numbers — Python implementation (CPython 3.11+, standard library only). See ../SPEC.md.

Notes on fairness:
* The data is a plain Python list of ints: it is the natural container in Python and indexing a list is
  faster than an array('i') (which boxes a new int object on every read).
* builtin = list.sort() (Timsort, written in C). A chunk is sorted via a slice copy:
  a[lo:hi] = sorted(a[lo:hi]) — Python lists cannot sort a sub-range in place.
* The hand-written strategies run in the interpreter, so they are typically 50–100× slower than in
  compiled languages; that is exactly what this benchmark shows.
* Threads are threading.Thread. With the GIL only one thread runs Python code at a time; free-threaded
  builds ("3.14t") run them in parallel.
* Memory: leaks are checked in a separate, untimed pass of the same algorithm under tracemalloc (with a
  reduced N); "allocatedBytes" is not reported (CPython has no cheap byte counter).
"""
import gc
import json
import sys
import threading
import time
import tracemalloc


class GcMonitor:
    """Garbage-collector activity (see benchmarks/README.md): counts runs of CPython's cyclic collector
    and the time between their "start" and "stop" phases via gc.callbacks. The callbacks are
    process-wide, so collections triggered by any thread are counted. Reference counting frees most
    objects immediately and is not a collection."""

    def __init__(self):
        self.count = 0
        self.pause_ns = 0
        self._started = None

    def _callback(self, phase, _info):
        if phase == "start":
            self._started = time.perf_counter_ns()
        elif phase == "stop" and self._started is not None:
            self.count += 1
            self.pause_ns += time.perf_counter_ns() - self._started
            self._started = None

    def start(self):
        gc.callbacks.append(self._callback)
        return self

    def stop(self):
        if self._callback in gc.callbacks:
            gc.callbacks.remove(self._callback)
        return self

ALGORITHMS = ("builtin", "quicksort", "mergesort", "radixsort", "bubblesort")


def parse_args(argv):
    opts = {"threads": 1, "n": 10_000_000, "seed": 42, "algorithm": "builtin"}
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
                opts["n"] = parse_int(value, "n", 1, 200_000_000)
            elif key == "seed":
                opts["seed"] = parse_int(value, "seed", 1, 4_294_967_295)
            elif key == "algorithm":
                if value not in ALGORITHMS:
                    raise ValueError(f"unknown algorithm '{value}'")
                opts["algorithm"] = value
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
    """xorshift32, values = next() >> 1 (identical in every language)."""
    x = seed & 0xFFFFFFFF
    data = [0] * n
    for i in range(n):
        x ^= (x << 13) & 0xFFFFFFFF
        x ^= x >> 17
        x ^= (x << 5) & 0xFFFFFFFF
        data[i] = x >> 1
    return data


# <strategy:builtin>
def sortBuiltin(a, lo, hi):
    # list.sort() (Timsort, in C) on a slice copy — Python cannot sort a sub-range in place.
    chunk = a[lo:hi]
    chunk.sort()
    a[lo:hi] = chunk
# </strategy:builtin>


def insertion_sort(a, lo, hi):
    for i in range(lo + 1, hi):
        v = a[i]
        j = i - 1
        while j >= lo and a[j] > v:
            a[j + 1] = a[j]
            j -= 1
        a[j + 1] = v


# <strategy:quicksort>
def quickSort(a, lo, hi):
    while hi - lo > 16:
        mid = lo + (hi - lo) // 2
        x, y, z = a[lo], a[mid], a[hi - 1]
        pivot = max(min(x, y), min(max(x, y), z))
        i, j = lo, hi - 1
        while i <= j:
            while a[i] < pivot:
                i += 1
            while a[j] > pivot:
                j -= 1
            if i <= j:
                a[i], a[j] = a[j], a[i]
                i += 1
                j -= 1
        if (j + 1 - lo) < (hi - i):
            quickSort(a, lo, j + 1)
            lo = i
        else:
            quickSort(a, i, hi)
            hi = j + 1
    insertion_sort(a, lo, hi)
# </strategy:quicksort>


def merge(src, dst, lo, mid, hi):
    """Two-pointer merge of src[lo:mid] and src[mid:hi] into dst[lo:hi], left wins ties."""
    i, j, k = lo, mid, lo
    while i < mid and j < hi:
        if src[i] <= src[j]:
            dst[k] = src[i]
            i += 1
        else:
            dst[k] = src[j]
            j += 1
        k += 1
    if i < mid:
        dst[k:k + (mid - i)] = src[i:mid]
    elif j < hi:
        dst[k:k + (hi - j)] = src[j:hi]


# <strategy:mergesort>
def mergeSort(a, lo, hi):
    length = hi - lo
    if length < 2:
        return
    for s in range(lo, hi, 32):
        insertion_sort(a, s, min(s + 32, hi))
    src = a[lo:hi]
    dst = [0] * length
    width = 32
    while width < length:
        for left in range(0, length, 2 * width):
            mid = min(left + width, length)
            right = min(left + 2 * width, length)
            merge(src, dst, left, mid, right)
        src, dst = dst, src
        width *= 2
    a[lo:hi] = src
# </strategy:mergesort>


# <strategy:radixsort>
def radixSort(a, lo, hi):
    length = hi - lo
    src = a[lo:hi]
    dst = [0] * length
    for shift in (0, 8, 16, 24):
        count = [0] * 256
        for v in src:
            count[(v >> shift) & 255] += 1
        total = 0
        for k in range(256):
            c = count[k]
            count[k] = total
            total += c
        for v in src:
            b = (v >> shift) & 255
            dst[count[b]] = v
            count[b] += 1
        src, dst = dst, src
    a[lo:hi] = src
# </strategy:radixsort>


# <strategy:bubblesort>
def bubbleSort(a, lo, hi):
    end = hi
    while end > lo + 1:
        swapped = False
        for i in range(lo, end - 1):
            if a[i] > a[i + 1]:
                a[i], a[i + 1] = a[i + 1], a[i]
                swapped = True
        if not swapped:
            break
        end -= 1
# </strategy:bubblesort>


SORTERS = {"builtin": sortBuiltin, "quicksort": quickSort, "mergesort": mergeSort,
           "radixsort": radixSort, "bubblesort": bubbleSort}


def sort_chunk(sorter, data, lo, hi):
    """Sorts a private copy of data[lo:hi] and writes it back with one slice assignment.

    In free-threaded CPython every list has its own lock; many threads writing into the same big list
    would contend on it on every element. Working on a private list per thread avoids that (and costs
    one copy, also paid single-threaded so both modes do the same work)."""
    local = data[lo:hi]
    sorter(local, 0, hi - lo)
    data[lo:hi] = local


def merge_runs(src, dst, lo, mid, hi):
    """Merge into a private list, then write back with one slice assignment (see sort_chunk)."""
    out = [0] * (hi - lo)
    merge(src[lo:mid] + src[mid:hi], out, 0, mid - lo, hi - lo)
    dst[lo:hi] = out


def run_parallel(jobs):
    threads = [threading.Thread(target=fn, args=args) for fn, args in jobs]
    for t in threads:
        t.start()
    for t in threads:
        t.join()


def parallel_sort(data, buffer, threads, algorithm, report):
    """Chunk sort + pairwise merge rounds; returns the list that holds the sorted result."""
    n = len(data)
    sorter = SORTERS[algorithm]
    bounds = [n * t // threads for t in range(threads + 1)]
    rounds = 0
    runs = threads
    while runs > 1:
        runs = (runs + 1) // 2
        rounds += 1
    total = threads + rounds
    if report:
        print(f"PROGRESS 0 {total}", flush=True)

    if threads == 1:
        sort_chunk(sorter, data, 0, n)
    else:
        run_parallel([(sort_chunk, (sorter, data, bounds[t], bounds[t + 1])) for t in range(threads)])
    done = threads
    if report:
        print(f"PROGRESS {done} {total}", flush=True)

    src, dst = data, buffer
    runs = [(bounds[t], bounds[t + 1]) for t in range(threads)]
    while len(runs) > 1:
        jobs = []
        merged = []
        for r in range(0, len(runs), 2):
            if r + 1 < len(runs):
                lo, mid, hi = runs[r][0], runs[r][1], runs[r + 1][1]
                jobs.append((merge_runs, (src, dst, lo, mid, hi)))
                merged.append((lo, hi))
            else:
                lo, hi = runs[r]
                jobs.append((copy_run, (src, dst, lo, hi)))
                merged.append((lo, hi))
        run_parallel(jobs)
        src, dst = dst, src
        runs = merged
        done += 1
        if report:
            print(f"PROGRESS {done} {total}", flush=True)
    return src


def copy_run(src, dst, lo, hi):
    dst[lo:hi] = src[lo:hi]


def one_pass(n, seed, threads, algorithm, report):
    """Generate, sort (timed) and verify. Returns (elapsedNs, cpuNs, valid, median, gc_monitor)."""
    data = generate(n, seed)
    expected_sum = sum(data) & 0xFFFFFFFF
    buffer = [0] * n if threads > 1 else None
    gc.collect()

    cpu_before = time.process_time_ns()
    gc_monitor = GcMonitor().start()
    start = time.perf_counter_ns()
    result = parallel_sort(data, buffer, threads, algorithm, report)
    elapsed = time.perf_counter_ns() - start
    gc_monitor.stop()
    cpu_after = time.process_time_ns()

    ordered = all(result[i] <= result[i + 1] for i in range(n - 1))
    valid = ordered and (sum(result) & 0xFFFFFFFF) == expected_sum
    median = result[n // 2]
    del data, buffer, result
    return elapsed, cpu_after - cpu_before, valid, median, gc_monitor


def leak_check(n, seed, threads, algorithm):
    """Untimed pass under tracemalloc: bytes still allocated after everything was released = leaked."""
    gc.collect()
    tracemalloc.start()
    one_pass(min(n, 5_000), seed, threads, algorithm, False)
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
    one_pass(min(20_000, o["n"]), o["seed"], o["threads"], o["algorithm"], False)  # warm-up

    elapsed, cpu, valid, median, gc_monitor = one_pass(o["n"], o["seed"], o["threads"], o["algorithm"], True)
    leaked = leak_check(o["n"], o["seed"], o["threads"], o["algorithm"])
    result = {
        "protocol": 1,
        "language": "python",
        "runtime": runtime_description(),
        "threads": o["threads"],
        "operations": o["n"],
        "checksum": median,
        "valid": valid,
        "elapsedNs": elapsed,
        "cpuTimeNs": cpu,
        "gcCount": gc_monitor.count,
        "gcPauseNs": gc_monitor.pause_ns,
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
