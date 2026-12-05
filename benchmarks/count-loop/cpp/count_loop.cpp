// Count loop benchmark — C++ implementation (C++17 or newer, std::thread).
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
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
// Workload
// ---------------------------------------------------------------------------

std::atomic<std::uint64_t> g_progress{0};

extern "C"
{
// <strategy:opaque>
// Every increment is a volatile read + volatile write of a local, so the optimizer must do the
// work and cannot fold the loop. Same idea as Volatile.Read/Write in C# and read/write_volatile in Rust.
NOINLINE std::uint64_t countOpaque(std::uint64_t from, std::uint64_t to, std::uint64_t y)
{
    volatile std::uint64_t counter = 0;
    for (std::uint64_t i = from; i < to; i++)
    {
        for (std::uint64_t j = 0; j < y; j++)
        {
            counter = counter + 1;
        }

        g_progress.fetch_add(1, std::memory_order_relaxed);
    }

    return counter;
}
// </strategy:opaque>

// <strategy:plain>
// Ordinary counter: the optimizer is free to do whatever it can.
NOINLINE std::uint64_t countPlain(std::uint64_t from, std::uint64_t to, std::uint64_t y)
{
    std::uint64_t counter = 0;
    for (std::uint64_t i = from; i < to; i++)
    {
        for (std::uint64_t j = 0; j < y; j++)
        {
            counter++;
        }

        g_progress.fetch_add(1, std::memory_order_relaxed);
    }

    return counter;
}
// </strategy:plain>
}

namespace
{
void print_line(const char *text)
{
    std::fputs(text, stdout);
    std::fputc('\n', stdout);
    std::fflush(stdout);
}

std::uint64_t execute(std::uint64_t threads, std::uint64_t x, std::uint64_t y, bool opaque, bool report_progress)
{
    std::vector<std::uint64_t> results(threads, 0);
    std::vector<std::thread> workers;
    workers.reserve(threads);
    std::mutex lock;
    std::condition_variable done;
    std::uint64_t remaining = threads;

    for (std::uint64_t t = 0; t < threads; t++)
    {
        // x <= 1e9 and threads <= 4096, so x * threads fits easily in 64 bits.
        std::uint64_t from = x * t / threads;
        std::uint64_t to = x * (t + 1) / threads;
        workers.emplace_back([&, t, from, to] {
            results[t] = opaque ? countOpaque(from, to, y) : countPlain(from, to, y);
            std::lock_guard<std::mutex> guard(lock);
            if (--remaining == 0)
            {
                done.notify_one();
            }
        });
    }

    {
        std::unique_lock<std::mutex> guard(lock);
        while (remaining > 0)
        {
            done.wait_for(guard, std::chrono::milliseconds(250));
            if (report_progress)
            {
                char line[96];
                std::snprintf(line, sizeof line, "PROGRESS %llu %llu",
                              static_cast<unsigned long long>(g_progress.load()), static_cast<unsigned long long>(x));
                print_line(line);
            }
        }
    }

    std::uint64_t total = 0;
    for (std::uint64_t t = 0; t < threads; t++)
    {
        workers[t].join();
        total += results[t];
    }

    return total;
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
    std::uint64_t threads = 1, x = 1000000, y = 1000000;
    bool opaque = true;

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
            if (key == "x")
            {
                if (!parse_u64(value.c_str(), 1, 1000000000ULL, x))
                {
                    return fail("x must be an integer between 1 and 1000000000");
                }
            }
            else if (key == "y")
            {
                if (!parse_u64(value.c_str(), 1, 1000000000ULL, y))
                {
                    return fail("y must be an integer between 1 and 1000000000");
                }
            }
            else if (key == "mode")
            {
                if (value == "opaque")
                {
                    opaque = true;
                }
                else if (value == "plain")
                {
                    opaque = false;
                }
                else
                {
                    return fail("unknown mode");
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

    // Warm-up with a tiny workload: initialises the thread runtime before the baseline is taken.
    execute(threads, threads, 1, opaque, false);
    g_progress.store(0);

    long long heap_before = g_live_bytes.load();
    unsigned long long allocated_before = g_total_allocated.load();

    std::uint64_t cpu_before = cpu_time_ns();
    auto start = std::chrono::steady_clock::now();
    std::uint64_t checksum = execute(threads, x, y, opaque, true);
    auto elapsed = std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count();
    std::uint64_t cpu_after = cpu_time_ns();

    unsigned long long allocated_after = g_total_allocated.load();
    long long heap_after = g_live_bytes.load();
    std::uint64_t operations = x * y;

    std::string runtime = json_escape(COMPILER_ID);
    std::printf("RESULT {\"protocol\":1,\"language\":\"cpp\",\"runtime\":\"%s\",\"threads\":%llu,\"operations\":%llu,"
                "\"checksum\":%llu,\"valid\":%s,\"elapsedNs\":%lld,\"cpuTimeNs\":%llu,\"peakMemoryBytes\":%llu%s}\n",
                runtime.c_str(), static_cast<unsigned long long>(threads), static_cast<unsigned long long>(operations),
                static_cast<unsigned long long>(checksum), checksum == operations ? "true" : "false",
                static_cast<long long>(elapsed), static_cast<unsigned long long>(cpu_after > cpu_before ? cpu_after - cpu_before : 0),
                static_cast<unsigned long long>(peak_memory_bytes()), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    std::fflush(stdout);
    return 0;
}
