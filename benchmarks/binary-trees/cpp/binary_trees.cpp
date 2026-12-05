// Binary trees benchmark — C++ implementation (C++17 or newer, std::thread). See ../SPEC.md.
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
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
#include <optional>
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
// "leaked" = heap memory allocated via new and not deleted again. This test allocates tens of millions of nodes from
// many threads at once, so every thread owns a cache-line-padded counter slot that only it writes to (relaxed load +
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

// <strategy:heap>
// One heap object per node owned by std::unique_ptr; dropping the root frees the whole tree.
struct Node
{
    std::unique_ptr<Node> left;
    std::unique_ptr<Node> right;
};

extern "C" NOINLINE Node *bottomUpTree(int depth)
{
    auto node = std::make_unique<Node>();
    if (depth > 0)
    {
        node->left.reset(bottomUpTree(depth - 1));
        node->right.reset(bottomUpTree(depth - 1));
    }

    return node.release();
}

extern "C" NOINLINE std::uint64_t check(const Node *node)
{
    return node->left ? 1 + check(node->left.get()) + check(node->right.get()) : 1;
}

std::unique_ptr<Node> make_tree(int depth)
{
    return std::unique_ptr<Node>(bottomUpTree(depth));
}
// </strategy:heap>

// <strategy:arena>
// No per-node allocation: nodes are indices into two int32 arrays owned by one thread (-1 = no child).
struct Arena
{
    explicit Arena(std::size_t nodes) : left(nodes, -1), right(nodes, -1) {}

    std::vector<std::int32_t> left;
    std::vector<std::int32_t> right;
    std::int32_t next = 0;
};

extern "C" NOINLINE std::int32_t bottomUpTreeArena(Arena *arena, int depth)
{
    std::int32_t idx = arena->next++;
    if (depth > 0)
    {
        std::int32_t l = bottomUpTreeArena(arena, depth - 1);
        std::int32_t r = bottomUpTreeArena(arena, depth - 1);
        arena->left[idx] = l;
        arena->right[idx] = r;
    }
    else
    {
        arena->left[idx] = -1;
        arena->right[idx] = -1;
    }

    return idx;
}

extern "C" NOINLINE std::uint64_t checkArena(const Arena *arena, std::int32_t idx)
{
    std::int32_t l = arena->left[idx];
    return l < 0 ? 1 : 1 + checkArena(arena, l) + checkArena(arena, arena->right[idx]);
}
// </strategy:arena>

namespace
{
// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

constexpr int kMinDepth = 4;

std::uint64_t nodes(int depth)
{
    return (1ULL << (depth + 1)) - 1;
}

// Independent formula for the expected total (stretch + long-lived + every iteration tree).
std::uint64_t expected_nodes(int max_depth)
{
    std::uint64_t total = nodes(max_depth + 1) + nodes(max_depth);
    for (int d = kMinDepth; d <= max_depth; d += 2)
    {
        total += (1ULL << (max_depth - d + kMinDepth)) * nodes(d);
    }

    return total;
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

// std::barrier is C++20; this small barrier keeps the code C++17.
class Barrier
{
public:
    explicit Barrier(int parties) : parties_(parties) {}

    void wait()
    {
        std::unique_lock<std::mutex> lock(mutex_);
        unsigned long generation = generation_;
        if (++waiting_ == parties_)
        {
            waiting_ = 0;
            generation_++;
            cv_.notify_all();
        }
        else
        {
            cv_.wait(lock, [&] { return generation != generation_; });
        }
    }

private:
    std::mutex mutex_;
    std::condition_variable cv_;
    int parties_;
    int waiting_ = 0;
    unsigned long generation_ = 0;
};

// Builds and checks this worker's share of every depth level. Workers live for the whole of step 3 so that each
// owns exactly ONE arena (sized for the largest tree it builds); a barrier separates the depth levels.
void worker(int t, int threads, int max_depth, bool use_arena, std::uint64_t *sums, Barrier &level_done)
{
    std::optional<Arena> arena;
    if (use_arena)
    {
        arena.emplace(static_cast<std::size_t>(nodes(max_depth)));
    }

    int level = 0;
    for (int d = kMinDepth; d <= max_depth; d += 2, level++)
    {
        std::uint64_t iterations = 1ULL << (max_depth - d + kMinDepth);
        std::uint64_t from = iterations * static_cast<std::uint64_t>(t) / static_cast<std::uint64_t>(threads);
        std::uint64_t to = iterations * (static_cast<std::uint64_t>(t) + 1) / static_cast<std::uint64_t>(threads);
        std::uint64_t sum = 0;
        for (std::uint64_t i = from; i < to; i++)
        {
            if (arena)
            {
                arena->next = 0; // discard the previous tree
                std::int32_t root = bottomUpTreeArena(&*arena, d);
                sum += checkArena(&*arena, root);
            }
            else
            {
                auto tree = make_tree(d);
                sum += check(tree.get());
            }
        }

        sums[level] = sum;
        level_done.wait();
    }
}

// Steps 1-4 of the spec; returns the total of all checks.
std::uint64_t run_algorithm(int n, int threads, bool use_arena, bool report, int &max_depth)
{
    max_depth = n > kMinDepth + 2 ? n : kMinDepth + 2;
    int levels = (max_depth - kMinDepth) / 2 + 1;
    std::uint64_t total_steps = 3 + static_cast<std::uint64_t>(levels);
    progress(report, 0, total_steps);

    // 1. Stretch tree: build, check, discard.
    std::uint64_t checksum;
    if (use_arena)
    {
        Arena stretch(static_cast<std::size_t>(nodes(max_depth + 1)));
        checksum = checkArena(&stretch, bottomUpTreeArena(&stretch, max_depth + 1));
    }
    else
    {
        checksum = check(make_tree(max_depth + 1).get());
    }

    progress(report, 1, total_steps);

    // 2. Long-lived tree, kept alive until step 4.
    std::unique_ptr<Node> long_lived;
    std::optional<Arena> long_arena;
    std::int32_t long_root = -1;
    if (use_arena)
    {
        long_arena.emplace(static_cast<std::size_t>(nodes(max_depth)));
        long_root = bottomUpTreeArena(&*long_arena, max_depth);
    }
    else
    {
        long_lived = make_tree(max_depth);
    }

    progress(report, 2, total_steps);

    // 3. Short-lived trees, depth level by depth level, spread over the worker threads.
    {
        Barrier level_done(threads + 1);
        std::vector<std::uint64_t> sums(static_cast<std::size_t>(threads) * static_cast<std::size_t>(levels), 0);
        std::vector<std::thread> workers;
        workers.reserve(static_cast<std::size_t>(threads));
        for (int t = 0; t < threads; t++)
        {
            workers.emplace_back(worker, t, threads, max_depth, use_arena, sums.data() + static_cast<std::size_t>(t) * static_cast<std::size_t>(levels),
                                 std::ref(level_done));
        }

        for (int level = 0; level < levels; level++)
        {
            level_done.wait();
            progress(report, 3 + static_cast<std::uint64_t>(level), total_steps);
        }

        for (auto &w : workers)
        {
            w.join();
        }

        for (std::uint64_t s : sums)
        {
            checksum += s;
        }
    }

    // 4. Check the long-lived tree, then discard it.
    if (use_arena)
    {
        checksum += checkArena(&*long_arena, long_root);
        long_arena.reset();
    }
    else
    {
        checksum += check(long_lived.get());
        long_lived.reset();
    }

    progress(report, total_steps, total_steps);
    return checksum;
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
    std::uint64_t threads = 1, depth = 18;
    bool use_arena = false;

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
            if (key == "depth")
            {
                if (!parse_u64(value.c_str(), 6, 22, depth))
                {
                    return fail("depth must be an integer between 6 and 22");
                }
            }
            else if (key == "strategy")
            {
                if (value == "heap")
                {
                    use_arena = false;
                }
                else if (value == "arena")
                {
                    use_arena = true;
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

    // Warm-up: the whole algorithm once with depth 6, before the baseline.
    int warm_depth = 0;
    run_algorithm(6, static_cast<int>(threads), use_arena, false, warm_depth);

    long long heap_before = live_bytes();
    unsigned long long allocated_before = total_allocated();
    std::uint64_t cpu_before = cpu_time_ns();
    auto start = std::chrono::steady_clock::now();
    int max_depth = 0;
    std::uint64_t checksum = run_algorithm(static_cast<int>(depth), static_cast<int>(threads), use_arena, true, max_depth);
    auto elapsed = static_cast<unsigned long long>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count());
    std::uint64_t cpu_after = cpu_time_ns();
    long long heap_after = live_bytes();
    unsigned long long allocated_after = total_allocated();
    bool valid = checksum == expected_nodes(max_depth);

    std::string runtime = json_escape(COMPILER_ID);
    std::printf("RESULT {\"protocol\":1,\"language\":\"cpp\",\"runtime\":\"%s\",\"threads\":%llu,\"operations\":%llu,\"checksum\":%llu,"
                "\"valid\":%s,\"elapsedNs\":%llu,\"cpuTimeNs\":%llu,\"peakMemoryBytes\":%llu%s}\n",
                runtime.c_str(), static_cast<unsigned long long>(threads), static_cast<unsigned long long>(checksum),
                static_cast<unsigned long long>(checksum), valid ? "true" : "false", elapsed,
                static_cast<unsigned long long>(cpu_after > cpu_before ? cpu_after - cpu_before : 0),
                static_cast<unsigned long long>(peak_memory_bytes()), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    std::fflush(stdout);
    return 0;
}
