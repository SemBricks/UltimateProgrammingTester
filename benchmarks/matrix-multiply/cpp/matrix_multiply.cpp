// Matrix multiplication benchmark — C++ implementation (C++17, std::thread). See ../SPEC.md.
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
// Plain loops over flat row-major std::vector<double>: no BLAS, no SIMD intrinsics, no __restrict — the compiler is
// left to vectorise on its own.
#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <thread>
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
// Allocation tracking: every global operator new / delete of this program is replaced with a counting version, so
// "leaked" = heap memory allocated via new and not deleted again (same design as the binary-trees test). Every thread
// owns a cache-line-padded counter slot that only it writes to (relaxed load +
// store, no locked instruction); sums over all slots stay exact. Normal allocations carry a 16-byte header with their
// size (over-aligned ones use their own layout, freed by the aligned delete overloads).
// ---------------------------------------------------------------------------
#ifndef UPT_NO_ALLOC_TRACKING

namespace
{
struct alignas(64) CounterSlot
{
    std::atomic<long long> live{0};
    std::atomic<unsigned long long> total{0};
};

constexpr int kSlotCount = 1024;
CounterSlot g_slots[kSlotCount];
CounterSlot g_shared; // threads beyond kSlotCount use atomic read-modify-write here
std::atomic<int> g_next_slot{0};

#if defined(_WIN32) && defined(__GNUC__) && !defined(__clang__)
// GCC on MinGW implements thread_local with an emulation function call that would dominate the cost of counting
// tens of millions of allocations; the native Windows TLS slot (a read from the thread block) is much cheaper.
DWORD tls_index() noexcept
{
    static const DWORD index = TlsAlloc();
    return index;
}

int my_slot() noexcept
{
    auto value = reinterpret_cast<std::intptr_t>(TlsGetValue(tls_index()));
    if (value == 0)
    {
        value = g_next_slot.fetch_add(1, std::memory_order_relaxed) + 1;
        TlsSetValue(tls_index(), reinterpret_cast<void *>(value));
    }

    return static_cast<int>(value - 1);
}
#else
thread_local int t_slot = -1;

int my_slot() noexcept
{
    if (t_slot < 0)
    {
        t_slot = g_next_slot.fetch_add(1, std::memory_order_relaxed);
    }

    return t_slot;
}
#endif

void count_memory(long long delta, unsigned long long allocated) noexcept
{
    int slot = my_slot();
    if (slot < kSlotCount)
    {
        CounterSlot &s = g_slots[slot];
        s.live.store(s.live.load(std::memory_order_relaxed) + delta, std::memory_order_relaxed);
        if (allocated > 0)
        {
            s.total.store(s.total.load(std::memory_order_relaxed) + allocated, std::memory_order_relaxed);
        }
    }
    else
    {
        g_shared.live.fetch_add(delta, std::memory_order_relaxed);
        g_shared.total.fetch_add(allocated, std::memory_order_relaxed);
    }
}

long long live_bytes()
{
    long long sum = g_shared.live.load();
    for (const auto &s : g_slots)
    {
        sum += s.live.load();
    }

    return sum;
}

unsigned long long total_allocated()
{
    unsigned long long sum = g_shared.total.load();
    for (const auto &s : g_slots)
    {
        sum += s.total.load();
    }

    return sum;
}

constexpr std::size_t kHeader = alignof(std::max_align_t) > 16 ? alignof(std::max_align_t) : 16;

// Normal allocations: [size_t size | padding up to kHeader | user data].
void *tracked_alloc(std::size_t size) noexcept
{
    auto *raw = static_cast<unsigned char *>(std::malloc(size + kHeader));
    if (raw == nullptr)
    {
        return nullptr;
    }

    std::memcpy(raw, &size, sizeof size);
    count_memory(static_cast<long long>(size), size);
    return raw + kHeader;
}

void tracked_free(void *ptr) noexcept
{
    if (ptr == nullptr)
    {
        return;
    }

    auto *raw = static_cast<unsigned char *>(ptr) - kHeader;
    std::size_t size;
    std::memcpy(&size, raw, sizeof size);
    count_memory(-static_cast<long long>(size), 0);
    std::free(raw);
}

// Over-aligned allocations: [raw malloc block ... | void* raw | size_t size | user data (aligned)].
void *tracked_alloc_aligned(std::size_t size, std::size_t align) noexcept
{
    void *raw = std::malloc(size + align + 2 * sizeof(std::size_t));
    if (raw == nullptr)
    {
        return nullptr;
    }

    auto start = reinterpret_cast<std::uintptr_t>(raw) + 2 * sizeof(std::size_t);
    auto aligned = (start + align - 1) & ~(static_cast<std::uintptr_t>(align) - 1);
    reinterpret_cast<void **>(aligned)[-2] = raw;
    reinterpret_cast<std::size_t *>(aligned)[-1] = size;
    count_memory(static_cast<long long>(size), size);
    return reinterpret_cast<void *>(aligned);
}

void tracked_free_aligned(void *ptr) noexcept
{
    if (ptr == nullptr)
    {
        return;
    }

    auto size = static_cast<std::size_t *>(ptr)[-1];
    void *raw = static_cast<void **>(ptr)[-2];
    count_memory(-static_cast<long long>(size), 0);
    std::free(raw);
}

void *throwing(void *p)
{
    if (p == nullptr)
    {
        throw std::bad_alloc();
    }

    return p;
}
} // namespace

void *operator new(std::size_t n) { return throwing(tracked_alloc(n == 0 ? 1 : n)); }
void *operator new[](std::size_t n) { return throwing(tracked_alloc(n == 0 ? 1 : n)); }
void *operator new(std::size_t n, const std::nothrow_t &) noexcept { return tracked_alloc(n == 0 ? 1 : n); }
void *operator new[](std::size_t n, const std::nothrow_t &) noexcept { return tracked_alloc(n == 0 ? 1 : n); }
void *operator new(std::size_t n, std::align_val_t a) { return throwing(tracked_alloc_aligned(n == 0 ? 1 : n, static_cast<std::size_t>(a))); }
void *operator new[](std::size_t n, std::align_val_t a) { return throwing(tracked_alloc_aligned(n == 0 ? 1 : n, static_cast<std::size_t>(a))); }
void *operator new(std::size_t n, std::align_val_t a, const std::nothrow_t &) noexcept { return tracked_alloc_aligned(n == 0 ? 1 : n, static_cast<std::size_t>(a)); }
void *operator new[](std::size_t n, std::align_val_t a, const std::nothrow_t &) noexcept { return tracked_alloc_aligned(n == 0 ? 1 : n, static_cast<std::size_t>(a)); }
void operator delete(void *p) noexcept { tracked_free(p); }
void operator delete[](void *p) noexcept { tracked_free(p); }
void operator delete(void *p, std::size_t) noexcept { tracked_free(p); }
void operator delete[](void *p, std::size_t) noexcept { tracked_free(p); }
void operator delete(void *p, const std::nothrow_t &) noexcept { tracked_free(p); }
void operator delete[](void *p, const std::nothrow_t &) noexcept { tracked_free(p); }
void operator delete(void *p, std::align_val_t) noexcept { tracked_free_aligned(p); }
void operator delete[](void *p, std::align_val_t) noexcept { tracked_free_aligned(p); }
void operator delete(void *p, std::size_t, std::align_val_t) noexcept { tracked_free_aligned(p); }
void operator delete[](void *p, std::size_t, std::align_val_t) noexcept { tracked_free_aligned(p); }
void operator delete(void *p, std::align_val_t, const std::nothrow_t &) noexcept { tracked_free_aligned(p); }
void operator delete[](void *p, std::align_val_t, const std::nothrow_t &) noexcept { tracked_free_aligned(p); }
#else
// Track allocations = off: the default operator new / delete, no counters (the RESULT omits the memory fields).
namespace
{
long long live_bytes()
{
    return 0;
}

unsigned long long total_allocated()
{
    return 0;
}
} // namespace
#endif

// ---------------------------------------------------------------------------
// Strategies (extern "C" so the symbols stay plain for the Code view). Each computes rows [row_begin, row_end) of C
// and adds finished rows to *rows_done.
// ---------------------------------------------------------------------------

// <strategy:naive>
// Textbook i-j-k order: walks B column by column (stride n), so large matrices miss the cache on almost every step.
extern "C" NOINLINE void multiplyNaive(const double *a, const double *b, double *c, std::size_t n, std::size_t row_begin,
                                       std::size_t row_end, std::atomic<std::size_t> *rows_done)
{
    for (std::size_t i = row_begin; i < row_end; i++)
    {
        const double *a_row = a + i * n;
        double *c_row = c + i * n;
        for (std::size_t j = 0; j < n; j++)
        {
            double sum = 0.0;
            for (std::size_t k = 0; k < n; k++)
            {
                sum += a_row[k] * b[k * n + j];
            }

            c_row[j] = sum;
        }

        rows_done->fetch_add(1, std::memory_order_relaxed);
    }
}
// </strategy:naive>

// <strategy:ikj>
// Same work in i-k-j order: every array is read row by row and the inner loop is a simple c_row[j] += a * b_row[j],
// which the compiler vectorises.
extern "C" NOINLINE void multiplyIkj(const double *a, const double *b, double *c, std::size_t n, std::size_t row_begin,
                                     std::size_t row_end, std::atomic<std::size_t> *rows_done)
{
    for (std::size_t i = row_begin; i < row_end; i++)
    {
        const double *a_row = a + i * n;
        double *c_row = c + i * n;
        for (std::size_t k = 0; k < n; k++)
        {
            const double a_ik = a_row[k];
            const double *b_row = b + k * n;
            for (std::size_t j = 0; j < n; j++)
            {
                c_row[j] += a_ik * b_row[j];
            }
        }

        rows_done->fetch_add(1, std::memory_order_relaxed);
    }
}
// </strategy:ikj>

// <strategy:blocked>
constexpr std::size_t kBlock = 64;

// Tiled i-k-j with 64 x 64 blocks, so the pieces of A, B and C being combined stay in the CPU cache.
extern "C" NOINLINE void multiplyBlocked(const double *a, const double *b, double *c, std::size_t n, std::size_t row_begin,
                                         std::size_t row_end, std::atomic<std::size_t> *rows_done)
{
    for (std::size_t ii = row_begin; ii < row_end; ii += kBlock)
    {
        const std::size_t i_end = std::min(ii + kBlock, row_end);
        for (std::size_t kk = 0; kk < n; kk += kBlock)
        {
            const std::size_t k_end = std::min(kk + kBlock, n);
            for (std::size_t jj = 0; jj < n; jj += kBlock)
            {
                const std::size_t j_end = std::min(jj + kBlock, n);
                for (std::size_t i = ii; i < i_end; i++)
                {
                    const double *a_row = a + i * n;
                    double *c_row = c + i * n;
                    for (std::size_t k = kk; k < k_end; k++)
                    {
                        const double a_ik = a_row[k];
                        const double *b_row = b + k * n;
                        for (std::size_t j = jj; j < j_end; j++)
                        {
                            c_row[j] += a_ik * b_row[j];
                        }
                    }
                }
            }
        }

        rows_done->fetch_add(i_end - ii, std::memory_order_relaxed);
    }
}
// </strategy:blocked>

namespace
{
enum class Strategy
{
    Naive,
    Ikj,
    Blocked
};

void print_line(const std::string &text)
{
    std::fputs(text.c_str(), stdout);
    std::fputc('\n', stdout);
    std::fflush(stdout);
}

void progress(bool report, std::size_t done, std::size_t total)
{
    if (report)
    {
        print_line("PROGRESS " + std::to_string(done) + " " + std::to_string(total));
    }
}

// Fills A, then B (index order) with (xorshift32 % 17) - 8: small whole numbers, so every product and sum is exact.
void generate(std::vector<double> &a, std::vector<double> &b, std::uint32_t seed)
{
    std::uint32_t x = seed;
    auto next = [&x]() {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        return static_cast<double>(static_cast<int>(x % 17) - 8);
    };
    for (double &v : a)
    {
        v = next();
    }

    for (double &v : b)
    {
        v = next();
    }
}

// Splits the rows of C over the threads (thread t: rows n*t/T .. n*(t+1)/T) and multiplies. The coordinating thread
// prints PROGRESS every 250 ms while it waits.
void multiply(const std::vector<double> &a, const std::vector<double> &b, std::vector<double> &c, std::size_t n, int threads,
              Strategy strategy, bool report)
{
    std::atomic<std::size_t> rows_done{0};
    std::mutex mutex;
    std::condition_variable finished;
    int remaining = threads;
    progress(report, 0, n);

    std::vector<std::thread> workers;
    workers.reserve(static_cast<std::size_t>(threads));
    for (int t = 0; t < threads; t++)
    {
        auto first = static_cast<std::size_t>(static_cast<std::uint64_t>(n) * static_cast<std::uint64_t>(t) / static_cast<std::uint64_t>(threads));
        auto last = static_cast<std::size_t>(static_cast<std::uint64_t>(n) * (static_cast<std::uint64_t>(t) + 1) / static_cast<std::uint64_t>(threads));
        workers.emplace_back([&, first, last]() {
            switch (strategy)
            {
            case Strategy::Naive:
                multiplyNaive(a.data(), b.data(), c.data(), n, first, last, &rows_done);
                break;
            case Strategy::Ikj:
                multiplyIkj(a.data(), b.data(), c.data(), n, first, last, &rows_done);
                break;
            case Strategy::Blocked:
                multiplyBlocked(a.data(), b.data(), c.data(), n, first, last, &rows_done);
                break;
            }

            std::lock_guard<std::mutex> lock(mutex);
            if (--remaining == 0)
            {
                finished.notify_one();
            }
        });
    }

    {
        std::unique_lock<std::mutex> lock(mutex);
        while (remaining > 0)
        {
            if (!finished.wait_for(lock, std::chrono::milliseconds(250), [&]() { return remaining == 0; }))
            {
                progress(report, rows_done.load(std::memory_order_relaxed), n);
            }
        }
    }

    for (auto &worker : workers)
    {
        worker.join();
    }

    progress(report, n, n);
}

// Checksum = sum of C[i][j] * ((i*31 + j*17) % 13 + 1) over the exact whole numbers in C; `whole` tells whether every
// value really is a whole number.
std::int64_t verify(const std::vector<double> &c, std::size_t n, bool &whole)
{
    std::uint64_t checksum = 0; // unsigned: wrapping arithmetic is well defined
    whole = true;
    for (std::size_t i = 0; i < n; i++)
    {
        for (std::size_t j = 0; j < n; j++)
        {
            const double v = c[i * n + j];
            std::int64_t value = 0;
            if (v > -9.0e18 && v < 9.0e18) // also rejects NaN and infinities
            {
                value = static_cast<std::int64_t>(v);
                if (static_cast<double>(value) != v)
                {
                    whole = false;
                }
            }
            else
            {
                whole = false;
            }

            checksum += static_cast<std::uint64_t>(value) * static_cast<std::uint64_t>((i * 31 + j * 17) % 13 + 1);
        }
    }

    return static_cast<std::int64_t>(checksum);
}

// ---------------------------------------------------------------------------
// OS statistics
// ---------------------------------------------------------------------------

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
    std::uint64_t threads = 1, n = 1024, seed = 42;
    Strategy strategy = Strategy::Ikj;

    for (int i = 1; i < argc; i++)
    {
        std::string arg = argv[i];
        if (arg == "--threads" && i + 1 < argc)
        {
            if (!parse_u64(argv[++i], 1, 4096, threads))
            {
                return fail("threads must be an integer between 1 and 4096");
            }
        }
        else if (arg == "--param" && i + 1 < argc)
        {
            std::string kv = argv[++i];
            auto eq = kv.find('=');
            if (eq == std::string::npos || eq == 0)
            {
                return fail("--param needs key=value");
            }

            std::string key = kv.substr(0, eq), value = kv.substr(eq + 1);
            if (key == "n")
            {
                if (!parse_u64(value.c_str(), 1, 4096, n))
                {
                    return fail("n must be an integer between 1 and 4096");
                }
            }
            else if (key == "seed")
            {
                if (!parse_u64(value.c_str(), 1, 4294967295ULL, seed))
                {
                    return fail("seed must be an integer between 1 and 4294967295");
                }
            }
            else if (key == "strategy")
            {
                if (value == "naive")
                {
                    strategy = Strategy::Naive;
                }
                else if (value == "ikj")
                {
                    strategy = Strategy::Ikj;
                }
                else if (value == "blocked")
                {
                    strategy = Strategy::Blocked;
                }
                else
                {
                    return fail("unknown strategy");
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

    // Warm-up: a 64 x 64 multiplication with the same strategy and thread count, before the baseline.
    {
        std::vector<double> a(64 * 64), b(64 * 64), c(64 * 64, 0.0);
        generate(a, b, static_cast<std::uint32_t>(seed));
        multiply(a, b, c, 64, static_cast<int>(threads), strategy, false);
    }

    const auto size = static_cast<std::size_t>(n);
    long long heap_before = live_bytes();
    unsigned long long allocated_before = total_allocated();
    auto a = std::make_unique<std::vector<double>>(size * size);
    auto b = std::make_unique<std::vector<double>>(size * size);
    auto c = std::make_unique<std::vector<double>>(size * size, 0.0);
    generate(*a, *b, static_cast<std::uint32_t>(seed));

    std::uint64_t cpu_before = cpu_time_ns();
    auto start = std::chrono::steady_clock::now();
    multiply(*a, *b, *c, size, static_cast<int>(threads), strategy, true);
    auto elapsed = static_cast<unsigned long long>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count());
    std::uint64_t cpu_after = cpu_time_ns();

    bool valid = false;
    std::int64_t checksum = verify(*c, size, valid);
    unsigned long long allocated_after = total_allocated();
    a.reset();
    b.reset();
    c.reset();
    long long heap_after = live_bytes();

    std::string runtime = json_escape(COMPILER_ID);
    std::printf("RESULT {\"protocol\":1,\"language\":\"cpp\",\"runtime\":\"%s\",\"threads\":%llu,\"operations\":%llu,\"checksum\":%lld,"
                "\"valid\":%s,\"elapsedNs\":%llu,\"cpuTimeNs\":%llu,\"peakMemoryBytes\":%llu%s}\n",
                runtime.c_str(), static_cast<unsigned long long>(threads), static_cast<unsigned long long>(n * n * n),
                static_cast<long long>(checksum), valid ? "true" : "false", elapsed,
                static_cast<unsigned long long>(cpu_after > cpu_before ? cpu_after - cpu_before : 0),
                static_cast<unsigned long long>(peak_memory_bytes()), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    std::fflush(stdout);
    return 0;
}
