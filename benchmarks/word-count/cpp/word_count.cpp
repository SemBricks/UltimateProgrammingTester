// Word count (hash map) benchmark — C++ implementation (C++17 or newer, std::thread). See ../SPEC.md.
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
#include <string_view>
#include <thread>
#include <unordered_map>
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
// Map types used by the two strategies
// ---------------------------------------------------------------------------

// builtin: the standard hash map with the standard string type as key.
using CountMap = std::unordered_map<std::string, int>;

// openaddressing: the same hand-written hash table in every language: FNV-1a hash, power-of-two capacity,
// linear probing, load factor 0.5, parallel arrays. Zero-copy: keys are (start, length) into the text bytes.
struct OpenTable
{
    std::vector<std::int32_t> key_start = std::vector<std::int32_t>(1024);
    std::vector<std::int32_t> key_len = std::vector<std::int32_t>(1024);
    std::vector<std::uint32_t> hash = std::vector<std::uint32_t>(1024);
    std::vector<std::int32_t> count = std::vector<std::int32_t>(1024);
    std::size_t size = 0;

    // Adds `amount` to the word text[start .. start+len) with hash h.
    void add(const char *text, std::int32_t start, std::int32_t len, std::uint32_t h, std::int32_t amount)
    {
        std::size_t mask = key_len.size() - 1, i = h & mask;
        while (key_len[i] != 0)
        {
            if (hash[i] == h && key_len[i] == len && std::memcmp(text + key_start[i], text + start, static_cast<std::size_t>(len)) == 0)
            {
                count[i] += amount;
                return;
            }

            i = (i + 1) & mask;
        }

        // New key: grow first when the table is more than half full, then find the empty slot again.
        if (size * 2 > key_len.size())
        {
            grow();
            mask = key_len.size() - 1;
            i = h & mask;
            while (key_len[i] != 0)
            {
                i = (i + 1) & mask;
            }
        }

        key_start[i] = start;
        key_len[i] = len;
        hash[i] = h;
        count[i] = amount;
        size++;
    }

    void grow()
    {
        std::size_t cap = key_len.size() * 2, mask = cap - 1;
        std::vector<std::int32_t> new_start(cap), new_len(cap), new_count(cap);
        std::vector<std::uint32_t> new_hash(cap);
        for (std::size_t j = 0; j < key_len.size(); j++)
        {
            if (key_len[j] != 0)
            {
                std::size_t i = hash[j] & mask;
                while (new_len[i] != 0)
                {
                    i = (i + 1) & mask;
                }

                new_start[i] = key_start[j];
                new_len[i] = key_len[j];
                new_hash[i] = hash[j];
                new_count[i] = count[j];
            }
        }

        key_start.swap(new_start);
        key_len.swap(new_len);
        hash.swap(new_hash);
        count.swap(new_count);
    }
};

// ---------------------------------------------------------------------------
// Strategies (extern "C" so the symbol names stay plain for the Code view)
// ---------------------------------------------------------------------------

extern "C"
{
// <strategy:builtin>
// What a typical C++17 developer writes: split into std::string_view tokens and count in
// std::unordered_map<std::string, int> (operator[] builds a std::string key for every lookup).
NOINLINE void countBuiltin(const std::string *text, std::size_t start, std::size_t end, CountMap *counts)
{
    std::string_view chunk(text->data() + start, end - start);
    std::size_t i = 0;
    while (i < chunk.size())
    {
        std::size_t space = chunk.find(' ', i);
        if (space == std::string_view::npos)
        {
            space = chunk.size();
        }

        if (space > i)
        {
            ++(*counts)[std::string(chunk.substr(i, space - i))];
        }

        i = space + 1;
    }
}
// </strategy:builtin>

// <strategy:openaddressing>
// Counts the words of text[start..end) into the shared hand-written table (hash computed while scanning).
NOINLINE void countOpenAddressing(const char *text, std::size_t start, std::size_t end, OpenTable *table)
{
    std::size_t i = start;
    while (i < end)
    {
        while (i < end && text[i] == ' ') i++;
        std::size_t word_start = i;
        std::uint32_t h = 2166136261u;
        while (i < end && text[i] != ' ')
        {
            h ^= static_cast<unsigned char>(text[i]);
            h *= 16777619u;
            i++;
        }

        if (i > word_start)
        {
            table->add(text, static_cast<std::int32_t>(word_start), static_cast<std::int32_t>(i - word_start), h, 1);
        }
    }
}
// </strategy:openaddressing>
}

// ---------------------------------------------------------------------------
// Text generation (identical in every language, not timed) and measured section
// ---------------------------------------------------------------------------

namespace
{
std::vector<char> generate_text(std::uint64_t words, std::uint32_t vocabulary, std::uint32_t seed)
{
    std::uint32_t bits = 0;
    while (bits < 32 && (1ULL << bits) <= vocabulary)
    {
        bits++; // smallest B with 2^B > V
    }

    std::vector<char> text;
    text.reserve(static_cast<std::size_t>(words) * 6);
    std::uint32_t x = seed;
    auto next = [&x]() {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        return x;
    };

    for (std::uint64_t w = 0; w < words; w++)
    {
        std::uint32_t k = next() % (bits + 1);
        std::uint32_t id = (next() & static_cast<std::uint32_t>((1ULL << k) - 1)) % vocabulary;
        if (w > 0)
        {
            text.push_back(' ');
        }

        std::uint32_t y = id;
        do
        {
            text.push_back(static_cast<char>('a' + y % 26));
            y /= 26;
        } while (y > 0);
        for (std::uint32_t extra = 0; extra < id % 6; extra++)
        {
            text.push_back(static_cast<char>('a' + (id + extra) % 26));
        }
    }

    return text;
}

// Chunk boundaries at word boundaries: nominal start len*t/T, moved forward to just after the next space.
std::vector<std::size_t> chunk_bounds(const char *text, std::size_t length, std::uint64_t threads)
{
    std::vector<std::size_t> bounds{0};
    for (std::uint64_t t = 1; t < threads; t++)
    {
        auto start = static_cast<std::size_t>(static_cast<std::uint64_t>(length) * t / threads);
        while (start < length && text[start] != ' ') start++;
        if (start < length) start++;
        bounds.push_back(std::max(start, bounds.back()));
    }

    bounds.push_back(length);
    return bounds;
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

struct Summary
{
    std::uint64_t distinct = 0, total = 0, top[10] = {};
};

// `entries` must already be sorted by count, descending.
template <typename Entries, typename CountOf>
Summary summarize(const Entries &entries, CountOf count_of)
{
    Summary s;
    s.distinct = entries.size();
    for (std::size_t r = 0; r < entries.size(); r++)
    {
        auto c = static_cast<std::uint64_t>(count_of(entries[r]));
        s.total += c;
        if (r < 10) s.top[r] = c;
    }

    return s;
}

// Runs `count(t, start, end)` for every chunk: on this thread for T = 1, otherwise one thread per chunk.
template <typename Count>
void count_chunks(const std::vector<std::size_t> &bounds, Count count)
{
    std::size_t threads = bounds.size() - 1;
    if (threads == 1)
    {
        count(0, bounds[0], bounds[1]);
        return;
    }

    std::vector<std::thread> workers;
    workers.reserve(threads);
    for (std::size_t t = 0; t < threads; t++)
    {
        workers.emplace_back([&count, &bounds, t] { count(t, bounds[t], bounds[t + 1]); });
    }

    for (auto &worker : workers)
    {
        worker.join();
    }
}

Summary measured_builtin(const std::string &text, const std::vector<std::size_t> &bounds, bool report)
{
    std::size_t threads = bounds.size() - 1;
    progress(report, 0, threads + 1);
    std::vector<CountMap> maps(threads);
    count_chunks(bounds, [&](std::size_t t, std::size_t start, std::size_t end) { countBuiltin(&text, start, end, &maps[t]); });
    progress(report, threads, threads + 1);

    CountMap &merged = maps[0];
    for (std::size_t t = 1; t < threads; t++)
    {
        for (const auto &entry : maps[t])
        {
            merged[entry.first] += entry.second;
        }

        CountMap().swap(maps[t]);
    }

    std::vector<std::pair<std::string_view, int>> entries(merged.begin(), merged.end());
    std::sort(entries.begin(), entries.end(), [](const auto &a, const auto &b) { return a.second > b.second; });
    Summary s = summarize(entries, [](const auto &e) { return e.second; });
    progress(report, threads + 1, threads + 1);
    return s;
}

Summary measured_open_addressing(const std::vector<char> &text, const std::vector<std::size_t> &bounds, bool report)
{
    std::size_t threads = bounds.size() - 1;
    progress(report, 0, threads + 1);
    std::vector<OpenTable> tables(threads);
    count_chunks(bounds, [&](std::size_t t, std::size_t start, std::size_t end) { countOpenAddressing(text.data(), start, end, &tables[t]); });
    progress(report, threads, threads + 1);

    OpenTable &merged = tables[0];
    for (std::size_t t = 1; t < threads; t++)
    {
        const OpenTable &src = tables[t];
        for (std::size_t j = 0; j < src.key_len.size(); j++)
        {
            if (src.key_len[j] != 0)
            {
                merged.add(text.data(), src.key_start[j], src.key_len[j], src.hash[j], src.count[j]);
            }
        }
    }

    std::vector<std::pair<std::int32_t, std::int32_t>> entries; // (count, keyStart)
    entries.reserve(merged.size);
    for (std::size_t j = 0; j < merged.key_len.size(); j++)
    {
        if (merged.key_len[j] != 0)
        {
            entries.emplace_back(merged.count[j], merged.key_start[j]);
        }
    }

    std::sort(entries.begin(), entries.end(), [](const auto &a, const auto &b) { return a.first > b.first; });
    Summary s = summarize(entries, [](const auto &e) { return e.first; });
    progress(report, threads + 1, threads + 1);
    return s;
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

struct Outcome
{
    std::uint64_t elapsed_ns = 0, cpu_ns = 0, checksum = 0;
    bool valid = false;
};

// One complete cycle: generate the text, count (timed), verify, release everything.
Outcome run_cycle(std::uint64_t words, std::uint32_t vocabulary, std::uint32_t seed, std::uint64_t threads, bool builtin, bool report)
{
    std::vector<char> bytes = generate_text(words, vocabulary, seed);
    std::vector<std::size_t> bounds = chunk_bounds(bytes.data(), bytes.size(), threads);

    Outcome out;
    Summary s;
    std::uint64_t cpu_before = 0;
    std::chrono::steady_clock::time_point start;
    if (builtin)
    {
        std::string text(bytes.begin(), bytes.end());
        std::vector<char>().swap(bytes);
        cpu_before = cpu_time_ns();
        start = std::chrono::steady_clock::now();
        s = measured_builtin(text, bounds, report);
    }
    else
    {
        cpu_before = cpu_time_ns();
        start = std::chrono::steady_clock::now();
        s = measured_open_addressing(bytes, bounds, report);
    }

    out.elapsed_ns = static_cast<std::uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count());
    std::uint64_t cpu_after = cpu_time_ns();
    out.cpu_ns = cpu_after > cpu_before ? cpu_after - cpu_before : 0;

    out.valid = s.total == words && (words == 0 || s.distinct > 0);
    std::uint64_t weighted = 0;
    for (int r = 0; r < 10; r++)
    {
        weighted += static_cast<std::uint64_t>(r + 1) * s.top[r];
    }

    out.checksum = s.distinct * 100000000ULL + weighted;
    return out;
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
    std::uint64_t threads = 1, words = 5000000, vocabulary = 100000, seed = 42;
    bool builtin = true;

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
            if (key == "words")
            {
                if (!parse_u64(value.c_str(), 1, 100000000ULL, words))
                {
                    return fail("words must be an integer between 1 and 100000000");
                }
            }
            else if (key == "vocabulary")
            {
                if (!parse_u64(value.c_str(), 1, 10000000ULL, vocabulary))
                {
                    return fail("vocabulary must be an integer between 1 and 10000000");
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
                if (value == "builtin")
                {
                    builtin = true;
                }
                else if (value == "openaddressing")
                {
                    builtin = false;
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

    // Warm-up: the full measured section once on a small text, before the baseline.
    run_cycle(20000, static_cast<std::uint32_t>(vocabulary), static_cast<std::uint32_t>(seed), threads, builtin, false);

    long long heap_before = g_live_bytes.load();
    unsigned long long allocated_before = g_total_allocated.load();
    Outcome result = run_cycle(words, static_cast<std::uint32_t>(vocabulary), static_cast<std::uint32_t>(seed), threads, builtin, true);
    long long heap_after = g_live_bytes.load();
    unsigned long long allocated_after = g_total_allocated.load();

    std::string runtime = json_escape(COMPILER_ID);
    std::printf("RESULT {\"protocol\":1,\"language\":\"cpp\",\"runtime\":\"%s\",\"threads\":%llu,\"operations\":%llu,\"checksum\":%llu,"
                "\"valid\":%s,\"elapsedNs\":%llu,\"cpuTimeNs\":%llu,\"peakMemoryBytes\":%llu%s}\n",
                runtime.c_str(), static_cast<unsigned long long>(threads), static_cast<unsigned long long>(words),
                static_cast<unsigned long long>(result.checksum), result.valid ? "true" : "false",
                static_cast<unsigned long long>(result.elapsed_ns), static_cast<unsigned long long>(result.cpu_ns),
                static_cast<unsigned long long>(peak_memory_bytes()), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    std::fflush(stdout);
    return 0;
}
