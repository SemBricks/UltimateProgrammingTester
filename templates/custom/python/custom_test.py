"""Custom test harness for Python — do not edit; write your code in user.py.

Protocol: see templates/custom/README.md. Calls user.work(n, thread, threads) on T threads, sums the
results (wrapping to a signed 64-bit value like the other languages) and reports time, CPU time,
peak memory and a leak check (separate untimed pass under tracemalloc).
"""
import gc
import json
import os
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

# Isolated mode (-I) leaves the script folder off sys.path; add it so user.py can be imported.
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import user  # noqa: E402  (user code)


def parse_args(argv):
    opts = {"threads": 1, "n": 1000}
    i = 0
    while i < len(argv):
        arg = argv[i]
        if arg == "--threads" and i + 1 < len(argv):
            opts["threads"] = parse_int(argv[i + 1], "threads", 1, 4096)
            i += 2
        elif arg == "--param" and i + 1 < len(argv):
            key, sep, value = argv[i + 1].partition("=")
            if not sep or key != "n":
                raise ValueError(f"unknown parameter '{argv[i + 1]}'")
            opts["n"] = parse_int(value, "n", 1, 1_000_000_000_000)
            i += 2
        else:
            raise ValueError(f"unknown argument '{arg}'")
    return opts


def parse_int(text, name, low, high):
    if not text.isdigit() or not (low <= int(text) <= high):
        raise ValueError(f"{name} must be an integer between {low} and {high}")
    return int(text)


def to_int64(value):
    value &= 0xFFFFFFFFFFFFFFFF
    return value - (1 << 64) if value >= (1 << 63) else value


def execute(n, threads):
    results = [0] * threads
    errors = []

    def run(t):
        try:
            results[t] = int(user.work(n, t, threads))
        except BaseException as e:  # report user errors instead of losing them in a thread
            errors.append(e)

    if threads == 1:
        run(0)
    else:
        pool = [threading.Thread(target=run, args=(t,)) for t in range(threads)]
        for p in pool:
            p.start()
        for p in pool:
            p.join()
    if errors:
        raise errors[0]
    return to_int64(sum(results))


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


def main():
    try:
        o = parse_args(sys.argv[1:])
    except ValueError as e:
        print(f"ERROR {e}", file=sys.stderr)
        return 2

    print("READY", flush=True)
    try:
        execute(min(o["n"], 1000), 1)  # warm-up
        gc.collect()
        print("PROGRESS 0 1", flush=True)
        cpu_before = time.process_time_ns()
        gc_monitor = GcMonitor().start()
        start = time.perf_counter_ns()
        checksum = execute(o["n"], o["threads"])
        elapsed = time.perf_counter_ns() - start
        gc_monitor.stop()
        cpu_after = time.process_time_ns()
        print("PROGRESS 1 1", flush=True)

        # Leak check: untimed pass with a smaller n under tracemalloc.
        gc.collect()
        tracemalloc.start()
        execute(min(o["n"], 100_000), o["threads"])
        gc.collect()
        leaked, _peak = tracemalloc.get_traced_memory()
        tracemalloc.stop()
    except Exception as e:  # noqa: BLE001 — surface user errors with their traceback
        import traceback
        traceback.print_exc()
        print(f"ERROR {type(e).__name__}: {e}", file=sys.stderr)
        return 1

    gil = "free-threaded" if hasattr(sys, "_is_gil_enabled") and not sys._is_gil_enabled() else "GIL"
    result = {
        "protocol": 1,
        "language": "python",
        "runtime": f"CPython {sys.version.split()[0]} ({gil})",
        "threads": o["threads"],
        "operations": o["n"],
        "checksum": checksum,
        "valid": True,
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
