// Custom test harness — C++. Do not edit: your code goes in user.cpp.
// C++17.
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <exception>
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

#include "user.h"

#if defined(__clang__)
#define COMPILER_ID "clang " __clang_version__
#elif defined(__GNUC__)
#define COMPILER_ID "gcc " __VERSION__
#else
#define COMPILER_ID "unknown C++ compiler"
#endif

// ---------------------------------------------------------------------------
// Allocation tracking: every global operator new / delete of the program (harness and your code)
// is replaced with a counting version, so "leaked" = heap memory allocated via new and not deleted.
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

namespace
{
// Runs work() on `threads` threads at once and adds up the results (wrapping 64-bit).
std::int64_t execute(std::int64_t n, int threads)
{
    std::vector<std::int64_t> results(static_cast<std::size_t>(threads));
    std::vector<std::exception_ptr> errors(static_cast<std::size_t>(threads));
    {
        std::vector<std::thread> workers;
        workers.reserve(static_cast<std::size_t>(threads));
        for (int t = 0; t < threads; t++)
        {
            workers.emplace_back([&, t] {
                try
                {
                    results[static_cast<std::size_t>(t)] = work(n, t, threads);
                }
                catch (...)
                {
                    errors[static_cast<std::size_t>(t)] = std::current_exception();
                }
            });
        }

        for (auto &worker : workers)
        {
            worker.join();
        }
    }

    for (auto &error : errors)
    {
        if (error)
        {
            std::rethrow_exception(error);
        }
    }

    std::uint64_t sum = 0;
    for (auto r : results)
    {
        sum += static_cast<std::uint64_t>(r);
    }

    return static_cast<std::int64_t>(sum);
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

bool parse_i64(const char *text, long long min, long long max, long long &out)
{
    if (text == nullptr || *text == '\0' || std::strlen(text) > 18)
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

    long long value = std::strtoll(text, nullptr, 10);
    if (value < min || value > max)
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
    long long n = 1, threads64 = 1;
    for (int i = 1; i < argc; i++)
    {
        if (std::strcmp(argv[i], "--threads") == 0 && i + 1 < argc)
        {
            if (!parse_i64(argv[++i], 1, 4096, threads64))
            {
                return fail("threads must be an integer between 1 and 4096");
            }
        }
        else if (std::strcmp(argv[i], "--param") == 0 && i + 1 < argc)
        {
            const char *kv = argv[++i];
            if (std::strncmp(kv, "n=", 2) != 0 || !parse_i64(kv + 2, 1, 1000000000000LL, n))
            {
                return fail("expected --param n=<1..1000000000000>");
            }
        }
        else
        {
            return fail("unknown argument");
        }
    }

    const int threads = static_cast<int>(threads64);
    std::setvbuf(stdout, nullptr, _IOLBF, 0);
    std::printf("READY\n");

    try
    {
        // Warm-up: pages in the code and the thread machinery before anything is measured.
        const std::int64_t small = n < 1000 ? n : 1000;
        work(small, 0, 1);
        execute(small, threads < 2 ? threads : 2);

        const long long heap_before = g_live_bytes.load();
        const unsigned long long allocated_before = g_total_allocated.load();
        std::printf("PROGRESS 0 1\n");

        const std::uint64_t cpu_before = cpu_time_ns();
        const auto start = std::chrono::steady_clock::now();
        const std::int64_t checksum = execute(n, threads);
        const auto elapsed = std::chrono::steady_clock::now() - start;
        const std::uint64_t cpu_after = cpu_time_ns();

        std::printf("PROGRESS 1 1\n");
        const long long heap_after = g_live_bytes.load();
        const unsigned long long allocated_after = g_total_allocated.load();

        const std::string runtime = json_escape(COMPILER_ID);
        std::printf("RESULT {\"protocol\":1,\"language\":\"cpp\",\"runtime\":\"%s\",\"threads\":%d,\"operations\":%lld,"
                    "\"checksum\":%lld,\"valid\":true,\"elapsedNs\":%lld,\"cpuTimeNs\":%llu,\"peakMemoryBytes\":%llu%s}\n",
                    runtime.c_str(), threads, n, static_cast<long long>(checksum),
                    static_cast<long long>(std::chrono::duration_cast<std::chrono::nanoseconds>(elapsed).count()),
                    static_cast<unsigned long long>(cpu_after - cpu_before),
                    static_cast<unsigned long long>(peak_memory_bytes()),
                    upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    }
    catch (const std::exception &ex)
    {
        std::fprintf(stderr, "ERROR your work function threw: %s\n", ex.what());
        return 1;
    }

    return 0;
}
