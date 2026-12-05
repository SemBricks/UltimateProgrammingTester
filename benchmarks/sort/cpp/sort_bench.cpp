// Sort benchmark — C++ implementation (C++17 or newer, std::thread). See ../SPEC.md.
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <new>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <psapi.h>
#else
#include <sys/resource.h>
#include <sys/time.h>
#endif

#if defined(__clang__)
#define NOINLINE __attribute__((noinline))
#define COMPILER_ID "clang " __clang_version__
#elif defined(__GNUC__)
#define NOINLINE __attribute__((noinline, noclone))
#define COMPILER_ID "gcc " __VERSION__
#else
#define NOINLINE
#define COMPILER_ID "unknown C++ compiler"
#endif

// ---------------------------------------------------------------------------
// Allocation tracking: every global operator new / delete of this program is replaced with a
// counting version, so "leaked" = heap memory allocated via new and not deleted again.
// ---------------------------------------------------------------------------
#ifndef UPT_NO_ALLOC_TRACKING

namespace
{
std::atomic<long long> g_live_bytes{0};
std::atomic<unsigned long long> g_total_allocated{0};

// Layout: [raw malloc block ... | void* raw | size_t size | user data (aligned)]
void *tracked_alloc(std::size_t size, std::size_t align) noexcept
{
    if (align < alignof(std::max_align_t))
    {
        align = alignof(std::max_align_t);
    }

    void *raw = std::malloc(size + align + 2 * sizeof(std::size_t));
    if (raw == nullptr)
    {
        return nullptr;
    }

    auto start = reinterpret_cast<std::uintptr_t>(raw) + 2 * sizeof(std::size_t);
    auto aligned = (start + align - 1) & ~(static_cast<std::uintptr_t>(align) - 1);
    reinterpret_cast<void **>(aligned)[-2] = raw;
    reinterpret_cast<std::size_t *>(aligned)[-1] = size;
    g_live_bytes.fetch_add(static_cast<long long>(size), std::memory_order_relaxed);
    g_total_allocated.fetch_add(size, std::memory_order_relaxed);
    return reinterpret_cast<void *>(aligned);
}

void tracked_free(void *ptr) noexcept
{
    if (ptr == nullptr)
    {
        return;
    }

    auto size = static_cast<std::size_t *>(ptr)[-1];
    void *raw = static_cast<void **>(ptr)[-2];
    g_live_bytes.fetch_sub(static_cast<long long>(size), std::memory_order_relaxed);
    std::free(raw);
}

void *throwing_alloc(std::size_t size, std::size_t align)
{
    void *p = tracked_alloc(size == 0 ? 1 : size, align);
    if (p == nullptr)
    {
        throw std::bad_alloc();
    }

    return p;
}
} // namespace

void *operator new(std::size_t n) { return throwing_alloc(n, 0); }
void *operator new[](std::size_t n) { return throwing_alloc(n, 0); }
void *operator new(std::size_t n, const std::nothrow_t &) noexcept { return tracked_alloc(n == 0 ? 1 : n, 0); }
void *operator new[](std::size_t n, const std::nothrow_t &) noexcept { return tracked_alloc(n == 0 ? 1 : n, 0); }
void *operator new(std::size_t n, std::align_val_t a) { return throwing_alloc(n, static_cast<std::size_t>(a)); }
void *operator new[](std::size_t n, std::align_val_t a) { return throwing_alloc(n, static_cast<std::size_t>(a)); }
void *operator new(std::size_t n, std::align_val_t a, const std::nothrow_t &) noexcept { return tracked_alloc(n == 0 ? 1 : n, static_cast<std::size_t>(a)); }
void *operator new[](std::size_t n, std::align_val_t a, const std::nothrow_t &) noexcept { return tracked_alloc(n == 0 ? 1 : n, static_cast<std::size_t>(a)); }
void operator delete(void *p) noexcept { tracked_free(p); }
void operator delete[](void *p) noexcept { tracked_free(p); }
void operator delete(void *p, std::size_t) noexcept { tracked_free(p); }
void operator delete[](void *p, std::size_t) noexcept { tracked_free(p); }
void operator delete(void *p, const std::nothrow_t &) noexcept { tracked_free(p); }
void operator delete[](void *p, const std::nothrow_t &) noexcept { tracked_free(p); }
void operator delete(void *p, std::align_val_t) noexcept { tracked_free(p); }
void operator delete[](void *p, std::align_val_t) noexcept { tracked_free(p); }
void operator delete(void *p, std::size_t, std::align_val_t) noexcept { tracked_free(p); }
void operator delete[](void *p, std::size_t, std::align_val_t) noexcept { tracked_free(p); }
void operator delete(void *p, std::align_val_t, const std::nothrow_t &) noexcept { tracked_free(p); }
void operator delete[](void *p, std::align_val_t, const std::nothrow_t &) noexcept { tracked_free(p); }
#else
// Track allocations = off: the default operator new / delete, no counters (the RESULT omits the memory fields).
namespace
{
std::atomic<long long> g_live_bytes{0};
std::atomic<unsigned long long> g_total_allocated{0};
} // namespace
#endif

// ---------------------------------------------------------------------------
// Strategies (extern "C" so the symbol names stay plain for the Code view)
// ---------------------------------------------------------------------------

extern "C"
{
// <strategy:builtin>
// The C++ standard library sort (introsort, comparisons inlined).
NOINLINE void sortBuiltin(std::int32_t *a, std::ptrdiff_t lo, std::ptrdiff_t hi)
{
    std::sort(a + lo, a + hi);
}
// </strategy:builtin>

// <strategy:quicksort>
// The same hand-written quicksort in every language: median-of-three pivot, Hoare-style partition,
// recursion on the smaller side only, insertion sort for small ranges. Sorts a[lo..hi).
NOINLINE void quickSort(std::int32_t *a, std::ptrdiff_t lo, std::ptrdiff_t hi)
{
    while (hi - lo > 16)
    {
        std::ptrdiff_t mid = lo + (hi - lo) / 2;
        std::int32_t x = a[lo], y = a[mid], z = a[hi - 1];
        std::int32_t pivot = std::max(std::min(x, y), std::min(std::max(x, y), z));
        std::ptrdiff_t i = lo, j = hi - 1;
        while (i <= j)
        {
            while (a[i] < pivot) i++;
            while (a[j] > pivot) j--;
            if (i <= j)
            {
                std::int32_t t = a[i];
                a[i] = a[j];
                a[j] = t;
                i++;
                j--;
            }
        }

        if (j + 1 - lo < hi - i)
        {
            quickSort(a, lo, j + 1);
            lo = i;
        }
        else
        {
            quickSort(a, i, hi);
            hi = j + 1;
        }
    }

    for (std::ptrdiff_t i = lo + 1; i < hi; i++)
    {
        std::int32_t v = a[i];
        std::ptrdiff_t k = i - 1;
        while (k >= lo && a[k] > v)
        {
            a[k + 1] = a[k];
            k--;
        }

        a[k + 1] = v;
    }
}
// </strategy:quicksort>

// <strategy:mergesort>
// Bottom-up merge sort: insertion sort on blocks of 32, then merge passes of doubling width, ping-ponging
// between the array and a scratch buffer allocated here (std::vector, counted by operator new). Sorts a[lo..hi).
NOINLINE void mergeSort(std::int32_t *a, std::ptrdiff_t lo, std::ptrdiff_t hi)
{
    const std::ptrdiff_t len = hi - lo;
    if (len < 2)
    {
        return;
    }

    std::int32_t *base = a + lo;
    for (std::ptrdiff_t s = 0; s < len; s += 32)
    {
        const std::ptrdiff_t e = std::min<std::ptrdiff_t>(s + 32, len);
        for (std::ptrdiff_t i = s + 1; i < e; i++)
        {
            const std::int32_t v = base[i];
            std::ptrdiff_t k = i;
            while (k > s && base[k - 1] > v)
            {
                base[k] = base[k - 1];
                k--;
            }

            base[k] = v;
        }
    }

    std::vector<std::int32_t> tmp(static_cast<std::size_t>(len));
    std::int32_t *src = base;
    std::int32_t *dst = tmp.data();
    for (std::ptrdiff_t width = 32; width < len; width *= 2)
    {
        for (std::ptrdiff_t left = 0; left < len; left += 2 * width)
        {
            const std::ptrdiff_t mid = std::min<std::ptrdiff_t>(left + width, len);
            const std::ptrdiff_t right = std::min<std::ptrdiff_t>(left + 2 * width, len);
            std::ptrdiff_t i = left, j = mid, k = left;
            while (i < mid && j < right)
            {
                dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
            }

            while (i < mid) dst[k++] = src[i++];
            while (j < right) dst[k++] = src[j++];
        }

        std::swap(src, dst);
    }

    if (src == tmp.data())
    {
        std::copy(tmp.begin(), tmp.end(), base);
    }
}
// </strategy:mergesort>

// <strategy:radixsort>
// LSD radix sort on non-negative 31-bit values: 4 counting passes over the bytes (shift 0, 8, 16, 24),
// ping-ponging between the array and a scratch buffer allocated here. After 4 passes the result is back
// in a[lo..hi). No comparisons at all.
NOINLINE void radixSort(std::int32_t *a, std::ptrdiff_t lo, std::ptrdiff_t hi)
{
    const std::ptrdiff_t len = hi - lo;
    std::vector<std::int32_t> tmp(static_cast<std::size_t>(len));
    std::int32_t *src = a + lo;
    std::int32_t *dst = tmp.data();
    for (int shift = 0; shift < 32; shift += 8)
    {
        std::size_t count[256] = {};
        for (std::ptrdiff_t i = 0; i < len; i++)
        {
            count[(src[i] >> shift) & 255]++;
        }

        std::size_t sum = 0;
        for (std::size_t &c : count)
        {
            const std::size_t k = c;
            c = sum;
            sum += k;
        }

        for (std::ptrdiff_t i = 0; i < len; i++)
        {
            const std::int32_t v = src[i];
            dst[count[(v >> shift) & 255]++] = v;
        }

        std::swap(src, dst);
    }
}
// </strategy:radixsort>

// <strategy:bubblesort>
// Bubble sort with early exit: n² comparisons — only sensible for small N. Sorts a[lo..hi).
NOINLINE void bubbleSort(std::int32_t *a, std::ptrdiff_t lo, std::ptrdiff_t hi)
{
    for (std::ptrdiff_t end = hi; end > lo + 1; end--)
    {
        bool swapped = false;
        for (std::ptrdiff_t i = lo; i < end - 1; i++)
        {
            if (a[i] > a[i + 1])
            {
                const std::int32_t t = a[i];
                a[i] = a[i + 1];
                a[i + 1] = t;
                swapped = true;
            }
        }

        if (!swapped)
        {
            break;
        }
    }
}
// </strategy:bubblesort>
}

namespace
{
// Standard two-pointer merge of src[lo..mid) and src[mid..hi) into dst[lo..hi); ties take the left run.
void merge(const std::int32_t *src, std::int32_t *dst, std::ptrdiff_t lo, std::ptrdiff_t mid, std::ptrdiff_t hi)
{
    std::ptrdiff_t i = lo, j = mid, k = lo;
    while (i < mid && j < hi)
    {
        dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
    }

    while (i < mid) dst[k++] = src[i++];
    while (j < hi) dst[k++] = src[j++];
}

void print_line(const char *text)
{
    std::fputs(text, stdout);
    std::fputc('\n', stdout);
    std::fflush(stdout);
}

void progress(bool report, std::uint64_t done, std::uint64_t total)
{
    if (report)
    {
        char line[96];
        std::snprintf(line, sizeof line, "PROGRESS %llu %llu", static_cast<unsigned long long>(done), static_cast<unsigned long long>(total));
        print_line(line);
    }
}

enum class Algo
{
    Builtin,
    Quick,
    Merge,
    Radix,
    Bubble,
};

void sort_range(std::int32_t *a, std::ptrdiff_t lo, std::ptrdiff_t hi, Algo algo)
{
    switch (algo)
    {
    case Algo::Quick: quickSort(a, lo, hi); break;
    case Algo::Merge: mergeSort(a, lo, hi); break;
    case Algo::Radix: radixSort(a, lo, hi); break;
    case Algo::Bubble: bubbleSort(a, lo, hi); break;
    default: sortBuiltin(a, lo, hi); break;
    }
}

// Chunks sorted in parallel, then pairwise merge rounds in parallel. Returns the array holding the result.
std::int32_t *parallel_sort(std::int32_t *data, std::int32_t *buffer, std::ptrdiff_t n, std::uint64_t threads, Algo algo, bool report)
{
    std::uint64_t rounds = 0;
    for (std::uint64_t runs = threads; runs > 1; runs = (runs + 1) / 2)
    {
        rounds++;
    }

    const std::uint64_t total = threads + rounds;
    std::uint64_t done = 0;
    progress(report, done, total);

    std::vector<std::ptrdiff_t> bounds(threads + 1);
    for (std::uint64_t t = 0; t <= threads; t++)
    {
        bounds[t] = static_cast<std::ptrdiff_t>(static_cast<std::uint64_t>(n) * t / threads);
    }

    if (threads == 1)
    {
        sort_range(data, 0, n, algo);
    }
    else
    {
        std::vector<std::thread> workers;
        workers.reserve(threads);
        for (std::uint64_t t = 0; t < threads; t++)
        {
            workers.emplace_back([=, &bounds] { sort_range(data, bounds[t], bounds[t + 1], algo); });
        }

        for (auto &w : workers)
        {
            w.join();
        }
    }

    done += threads;
    progress(report, done, total);

    std::int32_t *src = data;
    std::int32_t *dst = buffer;
    std::uint64_t runs = threads;
    while (runs > 1)
    {
        std::uint64_t pairs = runs / 2;
        std::vector<std::thread> workers;
        workers.reserve(pairs);
        for (std::uint64_t p = 0; p < pairs; p++)
        {
            std::ptrdiff_t lo = bounds[2 * p], mid = bounds[2 * p + 1], hi = bounds[2 * p + 2];
            workers.emplace_back([=] { merge(src, dst, lo, mid, hi); });
        }

        for (auto &w : workers)
        {
            w.join();
        }

        if (runs % 2 == 1)
        {
            std::copy(src + bounds[runs - 1], src + bounds[runs], dst + bounds[runs - 1]);
        }

        std::uint64_t next = 0;
        for (std::uint64_t r = 0; r < runs; r += 2)
        {
            bounds[next++] = bounds[r];
        }

        bounds[next] = n;
        runs = next;
        std::swap(src, dst);
        progress(report, ++done, total);
    }

    return src;
}

// CPU time (user + kernel) of all threads of this process, in nanoseconds.
std::uint64_t cpu_time_ns()
{
#ifdef _WIN32
    FILETIME creation, exit_time, kernel, user;
    if (!GetProcessTimes(GetCurrentProcess(), &creation, &exit_time, &kernel, &user))
    {
        return 0;
    }

    std::uint64_t k = (static_cast<std::uint64_t>(kernel.dwHighDateTime) << 32) | kernel.dwLowDateTime;
    std::uint64_t u = (static_cast<std::uint64_t>(user.dwHighDateTime) << 32) | user.dwLowDateTime;
    return (k + u) * 100;
#else
    rusage usage{};
    if (getrusage(RUSAGE_SELF, &usage) != 0)
    {
        return 0;
    }

    return (static_cast<std::uint64_t>(usage.ru_utime.tv_sec) + static_cast<std::uint64_t>(usage.ru_stime.tv_sec)) * 1000000000ULL +
           (static_cast<std::uint64_t>(usage.ru_utime.tv_usec) + static_cast<std::uint64_t>(usage.ru_stime.tv_usec)) * 1000ULL;
#endif
}

std::uint64_t peak_memory_bytes()
{
#ifdef _WIN32
    PROCESS_MEMORY_COUNTERS counters{};
    return K32GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof counters) ? counters.PeakWorkingSetSize : 0;
#else
    rusage usage{};
    if (getrusage(RUSAGE_SELF, &usage) != 0)
    {
        return 0;
    }
#ifdef __APPLE__
    return static_cast<std::uint64_t>(usage.ru_maxrss); // bytes on macOS
#else
    // VmHWM is this program's own peak. On Linux ru_maxrss also keeps the parent's peak from before exec (e.g. the GUI), so it can be far too high.
    if (std::FILE *status = std::fopen("/proc/self/status", "r"))
    {
        char line[256];
        unsigned long long kb = 0;
        bool found = false;
        while (!found && std::fgets(line, sizeof line, status) != nullptr)
        {
            found = std::strncmp(line, "VmHWM:", 6) == 0 && std::sscanf(line + 6, "%llu", &kb) == 1;
        }
        std::fclose(status);
        if (found)
        {
            return static_cast<std::uint64_t>(kb) * 1024ULL;
        }
    }
    return static_cast<std::uint64_t>(usage.ru_maxrss) * 1024ULL; // kilobytes on Linux
#endif
#endif
}

std::string json_escape(const char *in)
{
    std::string out;
    for (; *in != '\0'; in++)
    {
        auto c = static_cast<unsigned char>(*in);
        if (c == '"' || c == '\\')
        {
            out += '\\';
            out += static_cast<char>(c);
        }
        else if (c < 0x20)
        {
            char buffer[8];
            std::snprintf(buffer, sizeof buffer, "\\u%04x", c);
            out += buffer;
        }
        else
        {
            out += static_cast<char>(c);
        }
    }

    return out;
}

bool parse_u64(const char *text, std::uint64_t min, std::uint64_t max, std::uint64_t &out)
{
    if (text == nullptr || *text == '\0')
    {
        return false;
    }

    for (const char *p = text; *p; p++)
    {
        if (*p < '0' || *p > '9')
        {
            return false;
        }
    }

    char *end = nullptr;
    unsigned long long value = std::strtoull(text, &end, 10);
    if (*end != '\0' || value < min || value > max)
    {
        return false;
    }

    out = value;
    return true;
}

int fail(const char *message)
{
    std::fprintf(stderr, "ERROR %s\n", message);
    return 2;
}

struct Outcome
{
    std::uint64_t elapsed_ns = 0;
    std::uint64_t cpu_ns = 0;
    bool valid = false;
    std::int32_t median = 0;
};

// One complete sort cycle: allocate, generate, sort (timed), verify, release.
Outcome run_cycle(std::ptrdiff_t n, std::uint32_t seed, std::uint64_t threads, Algo algo, bool report)
{
    Outcome out;
    std::vector<std::int32_t> data(static_cast<std::size_t>(n));
    std::vector<std::int32_t> buffer(threads > 1 ? static_cast<std::size_t>(n) : 0);

    std::uint32_t x = seed;
    std::uint32_t sum = 0;
    for (auto &value : data)
    {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        value = static_cast<std::int32_t>(x >> 1);
        sum += static_cast<std::uint32_t>(value);
    }

    std::uint64_t cpu_before = cpu_time_ns();
    auto start = std::chrono::steady_clock::now();
    std::int32_t *result = parallel_sort(data.data(), buffer.data(), n, threads, algo, report);
    out.elapsed_ns = static_cast<std::uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count());
    std::uint64_t cpu_after = cpu_time_ns();
    out.cpu_ns = cpu_after > cpu_before ? cpu_after - cpu_before : 0;

    std::uint32_t check = 0;
    bool sorted = true;
    for (std::ptrdiff_t i = 0; i < n; i++)
    {
        if (i > 0 && result[i - 1] > result[i])
        {
            sorted = false;
        }

        check += static_cast<std::uint32_t>(result[i]);
    }

    out.valid = sorted && check == sum;
    out.median = result[n / 2];
    return out;
}
} // namespace

// Memory fields of RESULT; omitted when allocation tracking is compiled out (Track allocations = off).
static const char *upt_memory_json(long long heap_before, long long heap_after, unsigned long long allocated)
{
#ifdef UPT_NO_ALLOC_TRACKING
    (void)heap_before;
    (void)heap_after;
    (void)allocated;
    return "";
#else
    static char buffer[192];
    std::snprintf(buffer, sizeof buffer, ",\"heapBeforeBytes\":%lld,\"heapAfterBytes\":%lld,\"leakedBytes\":%lld,\"allocatedBytes\":%llu",
             heap_before, heap_after, heap_after - heap_before, allocated);
    return buffer;
#endif
}

int main(int argc, char **argv)
{
    std::uint64_t threads = 1, n = 10000000, seed = 42;
    Algo algo = Algo::Builtin;

    for (int i = 1; i < argc; i++)
    {
        if (std::strcmp(argv[i], "--threads") == 0 && i + 1 < argc)
        {
            if (!parse_u64(argv[++i], 1, 4096, threads))
            {
                return fail("threads must be an integer between 1 and 4096");
            }
        }
        else if (std::strcmp(argv[i], "--param") == 0 && i + 1 < argc)
        {
            std::string kv = argv[++i];
            auto eq = kv.find('=');
            if (eq == std::string::npos || eq == 0)
            {
                return fail("--param needs key=value");
            }

            std::string key = kv.substr(0, eq);
            std::string value = kv.substr(eq + 1);
            if (key == "n")
            {
                if (!parse_u64(value.c_str(), 1, 200000000ULL, n))
                {
                    return fail("n must be an integer between 1 and 200000000");
                }
            }
            else if (key == "seed")
            {
                if (!parse_u64(value.c_str(), 1, 4294967295ULL, seed))
                {
                    return fail("seed must be an integer between 1 and 4294967295");
                }
            }
            else if (key == "algorithm")
            {
                if (value == "builtin")
                {
                    algo = Algo::Builtin;
                }
                else if (value == "quicksort")
                {
                    algo = Algo::Quick;
                }
                else if (value == "mergesort")
                {
                    algo = Algo::Merge;
                }
                else if (value == "radixsort")
                {
                    algo = Algo::Radix;
                }
                else if (value == "bubblesort")
                {
                    algo = Algo::Bubble;
                }
                else
                {
                    return fail("unknown algorithm");
                }
            }
            else
            {
                return fail("unknown parameter");
            }
        }
        else
        {
            return fail("unknown argument");
        }
    }

    print_line("READY");

    Outcome result;
    long long heap_before = 0, heap_after = 0;
    unsigned long long allocated_before = 0, allocated_after = 0;
    try
    {
        // Warm-up: a small sort with the same algorithm and thread count, before the baseline.
        run_cycle(20000, static_cast<std::uint32_t>(seed), threads, algo, false);

        heap_before = g_live_bytes.load();
        allocated_before = g_total_allocated.load();
        result = run_cycle(static_cast<std::ptrdiff_t>(n), static_cast<std::uint32_t>(seed), threads, algo, true);
        heap_after = g_live_bytes.load();
        allocated_after = g_total_allocated.load();
    }
    catch (const std::bad_alloc &)
    {
        return fail("out of memory");
    }

    std::string runtime = json_escape(COMPILER_ID);
    std::printf("RESULT {\"protocol\":1,\"language\":\"cpp\",\"runtime\":\"%s\",\"threads\":%llu,\"operations\":%llu,\"checksum\":%ld,"
                "\"valid\":%s,\"elapsedNs\":%llu,\"cpuTimeNs\":%llu,\"peakMemoryBytes\":%llu%s}\n",
                runtime.c_str(), static_cast<unsigned long long>(threads), static_cast<unsigned long long>(n),
                static_cast<long>(result.median), result.valid ? "true" : "false",
                static_cast<unsigned long long>(result.elapsed_ns), static_cast<unsigned long long>(result.cpu_ns),
                static_cast<unsigned long long>(peak_memory_bytes()), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    std::fflush(stdout);
    return 0;
}
