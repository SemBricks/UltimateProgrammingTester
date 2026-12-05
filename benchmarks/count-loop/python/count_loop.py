"""Count loop benchmark — Python implementation (CPython 3.11+, standard library only).

Same protocol as the other languages (see benchmarks/README.md).

Notes on fairness:
* CPython has no optimizing compiler, so nothing ever removes the loop: "plain" (a local counter) and
  "opaque" (a list slot read and written every iteration — the closest Python has to a volatile memory
  access) both really do the work; "opaque" costs a little more per step.
* Threads are threading.Thread. On standard builds the GIL lets only one thread run Python code at a
  time, so multi-threading gives no speed-up there; free-threaded builds ("3.14t") run them in parallel.
* Memory: CPython does not expose a cheap byte counter, so leaks are checked in a separate, untimed pass
  of the same code under tracemalloc (with a reduced workload); "allocatedBytes" is not reported.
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


def parse_args(argv):
    opts = {"threads": 1, "x": 1_000_000, "y": 1_000_000, "mode": "opaque"}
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
            if key in ("x", "y"):
                opts[key] = parse_int(value, key, 1, 1_000_000_000)
            elif key == "mode":
                if value not in ("opaque", "plain"):
                    raise ValueError(f"unknown mode '{value}'")
                opts["mode"] = value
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


# <strategy:opaque>
def countOpaque(start, end, y, progress, slot):
    # Every increment reads and writes a list slot in memory (Python's closest thing to a volatile access).
    cell = [0]
    for _ in range(start, end):
        for _ in range(y):
            cell[0] = cell[0] + 1
        progress[slot] += 1
    return cell[0]
# </strategy:opaque>


# <strategy:plain>
def countPlain(start, end, y, progress, slot):
    # Ordinary local counter; CPython executes every step anyway (no optimizer removes the loop).
    counter = 0
    for _ in range(start, end):
        for _ in range(y):
            counter += 1
        progress[slot] += 1
    return counter
# </strategy:plain>


def execute(threads, x, y, mode, report):
    worker = countOpaque if mode == "opaque" else countPlain
    progress = [0] * threads
    results = [0] * threads

    def run(t):
        results[t] = worker(x * t // threads, x * (t + 1) // threads, y, progress, t)

    pool = [threading.Thread(target=run, args=(t,)) for t in range(threads)]
    for p in pool:
        p.start()
    for p in pool:
        while p.is_alive():
            p.join(0.25)
            if report and p.is_alive():
                print(f"PROGRESS {sum(progress)} {x}", flush=True)
    if report:
        print(f"PROGRESS {sum(progress)} {x}", flush=True)
    return sum(results)


def leak_check(threads, x, y, mode):
    """Untimed pass under tracemalloc: bytes still allocated after the work finished = leaked."""
    gc.collect()
    tracemalloc.start()
    execute(threads, min(x, threads), min(y, 2_000), mode, False)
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
    # Warm-up: starts threads and lets the interpreter specialize the loop before measuring.
    execute(o["threads"], o["threads"], 1000, o["mode"], False)
    gc.collect()

    cpu_before = time.process_time_ns()
    gc_monitor = GcMonitor().start()
    start = time.perf_counter_ns()
    checksum = execute(o["threads"], o["x"], o["y"], o["mode"], True)
    elapsed = time.perf_counter_ns() - start
    gc_monitor.stop()
    cpu_after = time.process_time_ns()

    leaked = leak_check(o["threads"], o["x"], o["y"], o["mode"])
    operations = o["x"] * o["y"]
    result = {
        "protocol": 1,
        "language": "python",
        "runtime": runtime_description(),
        "threads": o["threads"],
        "operations": operations,
        "checksum": checksum,
        "valid": checksum == operations,
        "elapsedNs": elapsed,
        "cpuTimeNs": cpu_after - cpu_before,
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
