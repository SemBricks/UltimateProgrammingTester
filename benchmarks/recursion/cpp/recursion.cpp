// Recursion benchmark — C++ implementation (C++17, POSIX threads for the 256 MB stacks). See ../SPEC.md.
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
// Plain recursion on 64-bit integers; every computation runs on a pthread with a 256 MB stack.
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
#include <pthread.h>
#include <string>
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
// Strategies (extern "C" so the symbols stay plain for the Code view)
// ---------------------------------------------------------------------------

// <strategy:fibonacci>
// Naive recursive Fibonacci: millions of tiny calls. (The compiler may legally restructure the recursion, e.g. turn
// one of the two calls into a loop; that is normal optimisation work and part of what is being measured.)
extern "C" NOINLINE std::int64_t fib(std::int64_t n)
{
    return n < 2 ? n : fib(n - 1) + fib(n - 2);
}
// </strategy:fibonacci>

// <strategy:ackermann>
// The Ackermann function, called as ack(3, m): very deep recursion (about 2^(m+3) nested calls).
extern "C" NOINLINE std::int64_t ack(std::int64_t m, std::int64_t n)
{
    if (m == 0)
    {
        return n + 1;
    }

    if (n == 0)
    {
        return ack(m - 1, 1);
    }

    return ack(m - 1, ack(m, n - 1));
}
// </strategy:ackermann>

// <strategy:explicitstack>
// The same Fibonacci tree walked with a manual stack (std::vector) instead of recursive calls.
extern "C" NOINLINE std::int64_t fibStack(std::int64_t n)
{
    std::vector<std::int64_t> stack;
    stack.reserve(static_cast<std::size_t>(n) + 2);
    stack.push_back(n);
    std::int64_t sum = 0;
    while (!stack.empty())
    {
        const std::int64_t k = stack.back();
        stack.pop_back();
        if (k < 2)
        {
            sum += k;
        }
        else
        {
            stack.push_back(k - 1);
            stack.push_back(k - 2);
        }
    }

    return sum;
}
// </strategy:explicitstack>

namespace
{
enum class Strategy
{
    Fibonacci,
    Ackermann,
    ExplicitStack
};

// Calls of ack(3, m) for m = 0..12 (see reference/reference.py).
constexpr std::uint64_t kAckCalls[13] = {15ULL, 106ULL, 541ULL, 2432ULL, 10307ULL, 42438ULL, 172233ULL, 693964ULL,
                                         2785999ULL, 11164370ULL, 44698325ULL, 178875096ULL, 715664091ULL};

std::uint64_t fib_loop(std::uint64_t n)
{
    std::uint64_t a = 0, b = 1;
    for (std::uint64_t i = 0; i < n; i++)
    {
        const std::uint64_t next = a + b;
        a = b;
        b = next;
    }

    return a;
}

std::uint64_t expected_value(Strategy strategy, std::uint64_t input)
{
    return strategy == Strategy::Ackermann ? (1ULL << (input + 3)) - 3 : fib_loop(input);
}

std::uint64_t calls_per_computation(Strategy strategy, std::uint64_t input)
{
    return strategy == Strategy::Ackermann ? kAckCalls[input] : 2 * fib_loop(input + 1) - 1;
}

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

// Every computation runs on a thread with a 256 MB stack. std::thread can't set the stack size, so the workers are
// POSIX threads (available with MinGW-w64, Linux and macOS).
constexpr std::size_t kStackSize = 256u * 1024u * 1024u;

struct Shared
{
    const std::uint64_t *inputs;
    Strategy strategy;
    std::uint64_t expected;
    std::atomic<std::size_t> done{0};
    std::mutex mutex;
    std::condition_variable finished;
    int remaining = 0;
};

struct Worker
{
    Shared *shared;
    std::size_t first, last;
    std::uint64_t sum = 0;
    bool ok = true;
};

void *run_worker(void *p)
{
    auto &w = *static_cast<Worker *>(p);
    auto &s = *w.shared;
    // Read every input through a volatile pointer: the compiler must load it each repetition, so no repetition can
    // be skipped or the call hoisted out of the loop.
    const volatile std::uint64_t *inputs = s.inputs;
    for (std::size_t r = w.first; r < w.last; r++)
    {
        const auto value = static_cast<std::int64_t>(inputs[r]);
        std::int64_t result;
        switch (s.strategy)
        {
        case Strategy::Fibonacci:
            result = fib(value);
            break;
        case Strategy::Ackermann:
            result = ack(3, value);
            break;
        default:
            result = fibStack(value);
            break;
        }

        w.ok = w.ok && static_cast<std::uint64_t>(result) == s.expected;
        w.sum += static_cast<std::uint64_t>(result);
        s.done.fetch_add(1, std::memory_order_relaxed);
    }

    std::lock_guard<std::mutex> lock(s.mutex);
    if (--s.remaining == 0)
    {
        s.finished.notify_one();
    }

    return nullptr;
}

// Runs repetitions [R*t/T, R*(t+1)/T) on each of T worker threads; returns the sum of all results and sets all_ok.
std::uint64_t compute(const std::vector<std::uint64_t> &inputs, int threads, Strategy strategy, std::uint64_t expected,
                      bool report, bool &all_ok)
{
    const std::size_t repeat = inputs.size();
    Shared shared;
    shared.inputs = inputs.data();
    shared.strategy = strategy;
    shared.expected = expected;
    shared.remaining = threads;
    progress(report, 0, repeat);

    pthread_attr_t attr;
    pthread_attr_init(&attr);
    if (pthread_attr_setstacksize(&attr, kStackSize) != 0)
    {
        std::fprintf(stderr, "ERROR could not set a 256 MB thread stack\n");
        std::exit(3);
    }

    std::vector<Worker> workers(static_cast<std::size_t>(threads));
    std::vector<pthread_t> ids(static_cast<std::size_t>(threads));
    for (int t = 0; t < threads; t++)
    {
        auto &w = workers[static_cast<std::size_t>(t)];
        w.shared = &shared;
        w.first = static_cast<std::size_t>(static_cast<std::uint64_t>(repeat) * static_cast<std::uint64_t>(t) / static_cast<std::uint64_t>(threads));
        w.last = static_cast<std::size_t>(static_cast<std::uint64_t>(repeat) * (static_cast<std::uint64_t>(t) + 1) / static_cast<std::uint64_t>(threads));
        if (pthread_create(&ids[static_cast<std::size_t>(t)], &attr, run_worker, &w) != 0)
        {
            std::fprintf(stderr, "ERROR could not start a thread\n");
            std::exit(3);
        }
    }

    pthread_attr_destroy(&attr);
    {
        std::unique_lock<std::mutex> lock(shared.mutex);
        while (shared.remaining > 0)
        {
            if (!shared.finished.wait_for(lock, std::chrono::milliseconds(250), [&]() { return shared.remaining == 0; }))
            {
                progress(report, shared.done.load(std::memory_order_relaxed), repeat);
            }
        }
    }

    std::uint64_t sum = 0;
    all_ok = true;
    for (std::size_t t = 0; t < workers.size(); t++)
    {
        pthread_join(ids[t], nullptr);
        sum += workers[t].sum;
        all_ok = all_ok && workers[t].ok;
    }

    progress(report, repeat, repeat);
    return sum;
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
    std::uint64_t threads = 1, fib_n = 32, ack_m = 9, repeat = 16;
    Strategy strategy = Strategy::Fibonacci;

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
            if (key == "fib")
            {
                if (!parse_u64(value.c_str(), 1, 45, fib_n))
                {
                    return fail("fib must be an integer between 1 and 45");
                }
            }
            else if (key == "ackermann")
            {
                if (!parse_u64(value.c_str(), 0, 12, ack_m))
                {
                    return fail("ackermann must be an integer between 0 and 12");
                }
            }
            else if (key == "repeat")
            {
                if (!parse_u64(value.c_str(), 1, 1024, repeat))
                {
                    return fail("repeat must be an integer between 1 and 1024");
                }
            }
            else if (key == "strategy")
            {
                if (value == "fibonacci")
                {
                    strategy = Strategy::Fibonacci;
                }
                else if (value == "ackermann")
                {
                    strategy = Strategy::Ackermann;
                }
                else if (value == "explicitstack")
                {
                    strategy = Strategy::ExplicitStack;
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
    const std::uint64_t input = strategy == Strategy::Ackermann ? ack_m : fib_n;

    // Warm-up: the same strategy with n = 20 / m = 5, R = T, same thread count, before the baseline.
    {
        const std::uint64_t warm_input = strategy == Strategy::Ackermann ? 5 : 20;
        std::vector<std::uint64_t> inputs(static_cast<std::size_t>(threads), warm_input);
        bool ok = false;
        compute(inputs, static_cast<int>(threads), strategy, expected_value(strategy, warm_input), false, ok);
    }

    long long heap_before = live_bytes();
    unsigned long long allocated_before = total_allocated();
    const std::uint64_t expected = expected_value(strategy, input);
    auto inputs = std::make_unique<std::vector<std::uint64_t>>(static_cast<std::size_t>(repeat), input);

    bool all_ok = false;
    std::uint64_t cpu_before = cpu_time_ns();
    auto start = std::chrono::steady_clock::now();
    const std::uint64_t checksum = compute(*inputs, static_cast<int>(threads), strategy, expected, true, all_ok);
    auto elapsed = static_cast<unsigned long long>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count());
    std::uint64_t cpu_after = cpu_time_ns();

    const bool valid = all_ok && checksum == expected * repeat;
    unsigned long long allocated_after = total_allocated();
    inputs.reset();
    long long heap_after = live_bytes();

    std::string runtime = json_escape(COMPILER_ID);
    std::printf("RESULT {\"protocol\":1,\"language\":\"cpp\",\"runtime\":\"%s\",\"threads\":%llu,\"operations\":%llu,\"checksum\":%llu,"
                "\"valid\":%s,\"elapsedNs\":%llu,\"cpuTimeNs\":%llu,\"peakMemoryBytes\":%llu%s}\n",
                runtime.c_str(), static_cast<unsigned long long>(threads),
                static_cast<unsigned long long>(calls_per_computation(strategy, input) * repeat),
                static_cast<unsigned long long>(checksum), valid ? "true" : "false", elapsed,
                static_cast<unsigned long long>(cpu_after > cpu_before ? cpu_after - cpu_before : 0),
                static_cast<unsigned long long>(peak_memory_bytes()), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    std::fflush(stdout);
    return 0;
}
