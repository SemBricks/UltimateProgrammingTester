"""Word count (hash map) — Python implementation (CPython 3.11+, standard library only). See ../SPEC.md.

Notes on fairness:
* builtin = what a typical Python developer writes: str.split(' ') and a plain dict with dict.get
  (no collections.Counter, which would hide the loop in C). The dict itself is implemented in C.
* openaddressing = the same hand-written table as in every other language, over the text as bytes.
  It runs in the interpreter, so it is typically far slower than in compiled languages — that is the point.
  Word ends are found with bytes.find (the idiomatic way to scan bytes in Python); the FNV-1a hash is
  computed byte by byte in Python, exactly as specified.
* Threads are threading.Thread. With the GIL only one thread runs Python code at a time; free-threaded
  builds ("3.14t") run them in parallel. Every thread works on its own chunk and its own map.
* Memory: leaks are checked in a separate, untimed pass under tracemalloc (with a reduced number of words);
  "allocatedBytes" is not reported (CPython has no cheap byte counter).
* Garbage collector: gcCount / gcPauseNs count the cyclic collector runs (gc.callbacks) during the measured
  section. Reference counting frees most objects immediately and is not a "collection".
"""
import gc
import json
import sys
import threading
import time
import tracemalloc
from operator import itemgetter

STRATEGIES = ("builtin", "openaddressing")
SPACE = 0x20


def parse_args(argv):
    opts = {"threads": 1, "words": 5_000_000, "vocabulary": 100_000, "seed": 42, "strategy": "builtin"}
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
            if key == "words":
                opts["words"] = parse_int(value, "words", 1, 100_000_000)
            elif key == "vocabulary":
                opts["vocabulary"] = parse_int(value, "vocabulary", 1, 10_000_000)
            elif key == "seed":
                opts["seed"] = parse_int(value, "seed", 1, 4_294_967_295)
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


def generate_text(words, vocabulary, seed):
    """Zipf-like text, identical in every language (see SPEC.md). Not timed."""
    bits = vocabulary.bit_length()  # smallest B with 2^B > V
    x = seed & 0xFFFFFFFF
    spellings = {}
    out = []
    for _ in range(words):
        x ^= (x << 13) & 0xFFFFFFFF
        x ^= x >> 17
        x ^= (x << 5) & 0xFFFFFFFF
        k = x % (bits + 1)
        x ^= (x << 13) & 0xFFFFFFFF
        x ^= x >> 17
        x ^= (x << 5) & 0xFFFFFFFF
        word_id = (x & ((1 << k) - 1)) % vocabulary
        word = spellings.get(word_id)
        if word is None:
            letters = []
            y = word_id
            while True:
                letters.append(chr(97 + y % 26))
                y //= 26
                if y == 0:
                    break
            for extra in range(word_id % 6):
                letters.append(chr(97 + (word_id + extra) % 26))
            word = "".join(letters)
            spellings[word_id] = word
        out.append(word)
    return " ".join(out)


def chunk_bounds(text, threads):
    """Nominal start len*t/T, moved forward to just after the next space (works for str and bytes)."""
    length = len(text)
    space = " " if isinstance(text, str) else b" "
    bounds = [0]
    for t in range(1, threads):
        start = length * t // threads
        found = text.find(space, start)
        start = length if found < 0 else found + 1
        bounds.append(max(start, bounds[-1]))
    bounds.append(length)
    return bounds


# <strategy:builtin>
def countBuiltin(text, start, end):
    """Typical Python: split the chunk on ' ' and count in a plain dict."""
    counts = {}
    get = counts.get
    for word in text[start:end].split(" "):
        if word:
            counts[word] = get(word, 0) + 1
    return counts
# </strategy:builtin>


# <strategy:openaddressing>
class OpenTable:
    """The same hand-written table in every language: FNV-1a hash, power-of-two capacity (start 1024),
    linear probing, grow x2 at load factor 0.5, parallel arrays. Zero-copy: keys are (start, length)
    into the shared text bytes."""

    __slots__ = ("key_start", "key_len", "hash", "count", "size")

    def __init__(self):
        self.key_start = [0] * 1024
        self.key_len = [0] * 1024
        self.hash = [0] * 1024
        self.count = [0] * 1024
        self.size = 0

    def add(self, text, start, length, h, amount):
        key_start, key_len, hashes = self.key_start, self.key_len, self.hash
        mask = len(key_len) - 1
        i = h & mask
        while key_len[i]:
            if hashes[i] == h and key_len[i] == length:
                s = key_start[i]
                if text[s:s + length] == text[start:start + length]:
                    self.count[i] += amount
                    return
            i = (i + 1) & mask

        # New key: grow first when the table is more than half full, then find the empty slot again.
        if self.size * 2 > len(key_len):
            self.grow()
            key_start, key_len, hashes = self.key_start, self.key_len, self.hash
            mask = len(key_len) - 1
            i = h & mask
            while key_len[i]:
                i = (i + 1) & mask
        key_start[i] = start
        key_len[i] = length
        hashes[i] = h
        self.count[i] = amount
        self.size += 1

    def grow(self):
        cap = len(self.key_len) * 2
        mask = cap - 1
        key_start, key_len, hashes, count = [0] * cap, [0] * cap, [0] * cap, [0] * cap
        old_start, old_len, old_hash, old_count = self.key_start, self.key_len, self.hash, self.count
        for j in range(len(old_len)):
            if old_len[j]:
                i = old_hash[j] & mask
                while key_len[i]:
                    i = (i + 1) & mask
                key_start[i] = old_start[j]
                key_len[i] = old_len[j]
                hashes[i] = old_hash[j]
                count[i] = old_count[j]
        self.key_start, self.key_len, self.hash, self.count = key_start, key_len, hashes, count


def countOpenAddressing(text, start, end):
    """Counts the words of text[start:end] (bytes) into a new open-addressing table."""
    table = OpenTable()
    add = table.add
    find = text.find
    i = start
    while i < end:
        while i < end and text[i] == SPACE:
            i += 1
        if i >= end:
            break
        stop = find(b" ", i, end)
        if stop < 0:
            stop = end
        h = 2166136261
        for b in text[i:stop]:
            h = ((h ^ b) * 16777619) & 0xFFFFFFFF
        add(text, i, stop - i, h, 1)
        i = stop
    return table
# </strategy:openaddressing>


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


def run_parallel(jobs):
    workers = [threading.Thread(target=fn, args=args) for fn, args in jobs]
    for w in workers:
        w.start()
    for w in workers:
        w.join()


def measured(text, bounds, strategy, report):
    """Count chunks in parallel, merge into the first map, top 10. Returns (distinct, total, top10)."""
    threads = len(bounds) - 1
    if report:
        print(f"PROGRESS 0 {threads + 1}", flush=True)

    counter = countBuiltin if strategy == "builtin" else countOpenAddressing
    results = [None] * threads

    def work(t):
        results[t] = counter(text, bounds[t], bounds[t + 1])

    if threads == 1:
        work(0)
    else:
        run_parallel([(work, (t,)) for t in range(threads)])
    if report:
        print(f"PROGRESS {threads} {threads + 1}", flush=True)

    merged = results[0]
    if strategy == "builtin":
        get = merged.get
        for other in results[1:]:
            for word, count in other.items():
                merged[word] = get(word, 0) + count
        entries = list(merged.items())
        entries.sort(key=itemgetter(1), reverse=True)
        counts = [c for _, c in entries]
    else:
        for other in results[1:]:
            for j, length in enumerate(other.key_len):
                if length:
                    merged.add(text, other.key_start[j], length, other.hash[j], other.count[j])
        entries = [(merged.count[j], merged.key_start[j]) for j, length in enumerate(merged.key_len) if length]
        entries.sort(key=itemgetter(0), reverse=True)
        counts = [c for c, _ in entries]

    if report:
        print(f"PROGRESS {threads + 1} {threads + 1}", flush=True)
    return len(counts), sum(counts), counts[:10]


def one_pass(words, vocabulary, seed, threads, strategy, report, meter=None):
    """Generate, count (timed) and verify. Returns (elapsedNs, cpuNs, valid, checksum)."""
    text = generate_text(words, vocabulary, seed)
    if strategy == "openaddressing":
        text = text.encode("ascii")
    bounds = chunk_bounds(text, threads)
    gc.collect()

    if meter is not None:
        meter.active = True
    cpu_before = time.process_time_ns()
    start = time.perf_counter_ns()
    distinct, total, top = measured(text, bounds, strategy, report)
    elapsed = time.perf_counter_ns() - start
    cpu_after = time.process_time_ns()
    if meter is not None:
        meter.active = False

    valid = total == words and (words == 0 or distinct > 0)
    top = top + [0] * (10 - len(top))
    checksum = distinct * 100_000_000 + sum((r + 1) * top[r] for r in range(10))
    del text, bounds
    return elapsed, cpu_after - cpu_before, valid, checksum


def leak_check(o):
    """Untimed pass under tracemalloc: bytes still allocated after everything was released = leaked."""
    gc.collect()
    tracemalloc.start()
    one_pass(min(o["words"], 5_000), o["vocabulary"], o["seed"], o["threads"], o["strategy"], False)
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
    args = (o["vocabulary"], o["seed"], o["threads"], o["strategy"])
    one_pass(20_000, *args, False)  # warm-up: the full measured section once on a small text

    meter = GcMeter()
    gc.callbacks.append(meter)
    try:
        elapsed, cpu, valid, checksum = one_pass(o["words"], *args, True, meter)
    finally:
        gc.callbacks.remove(meter)
    leaked = leak_check(o)

    result = {
        "protocol": 1,
        "language": "python",
        "runtime": runtime_description(),
        "threads": o["threads"],
        "operations": o["words"],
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
