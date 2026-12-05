// Count loop benchmark — C implementation (C11 + POSIX threads).
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
#if !defined(_WIN32) && !defined(_POSIX_C_SOURCE)
#define _POSIX_C_SOURCE 200809L
#endif

#include <inttypes.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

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
#define COMPILER_ID "unknown C compiler"
#endif

// ---------------------------------------------------------------------------
// Allocation tracking. C has no garbage collector and no hook into malloc, so every allocation
// this program makes goes through these wrappers. "Leaked" therefore means: memory this program
// allocated and did not free again.
// ---------------------------------------------------------------------------
#ifndef UPT_NO_ALLOC_TRACKING

static atomic_llong g_live_bytes;
static atomic_ullong g_total_allocated;

static void *tracked_malloc(size_t size)
{
    unsigned char *raw = malloc(size + sizeof(max_align_t));
    if (raw == NULL)
    {
        return NULL;
    }

    memcpy(raw, &size, sizeof size);
    atomic_fetch_add_explicit(&g_live_bytes, (long long)size, memory_order_relaxed);
    atomic_fetch_add_explicit(&g_total_allocated, (unsigned long long)size, memory_order_relaxed);
    return raw + sizeof(max_align_t);
}

static void tracked_free(void *ptr)
{
    if (ptr == NULL)
    {
        return;
    }

    unsigned char *raw = (unsigned char *)ptr - sizeof(max_align_t);
    size_t size;
    memcpy(&size, raw, sizeof size);
    atomic_fetch_sub_explicit(&g_live_bytes, (long long)size, memory_order_relaxed);
    free(raw);
}
#else
// Track allocations = off: plain malloc/free, no counters (the RESULT omits the memory fields).
static atomic_llong g_live_bytes;
static atomic_ullong g_total_allocated;
#define tracked_malloc(size) malloc(size)
#define tracked_calloc(count, size) calloc((count), (size))
#define tracked_free(ptr) free(ptr)
#endif

// ---------------------------------------------------------------------------
// Workload
// ---------------------------------------------------------------------------

static atomic_ullong g_progress;

// <strategy:opaque>
// Every increment is a volatile read + volatile write of a local, so the optimizer must do the
// work and cannot fold the loop. Same idea as Volatile.Read/Write in C# and read/write_volatile in Rust.
NOINLINE uint64_t countOpaque(uint64_t from, uint64_t to, uint64_t y)
{
    volatile uint64_t counter = 0;
    for (uint64_t i = from; i < to; i++)
    {
        for (uint64_t j = 0; j < y; j++)
        {
            counter = counter + 1;
        }

        atomic_fetch_add_explicit(&g_progress, 1, memory_order_relaxed);
    }

    return counter;
}
// </strategy:opaque>

// <strategy:plain>
// Ordinary counter: the optimizer is free to do whatever it can.
NOINLINE uint64_t countPlain(uint64_t from, uint64_t to, uint64_t y)
{
    uint64_t counter = 0;
    for (uint64_t i = from; i < to; i++)
    {
        for (uint64_t j = 0; j < y; j++)
        {
            counter++;
        }

        atomic_fetch_add_explicit(&g_progress, 1, memory_order_relaxed);
    }

    return counter;
}
// </strategy:plain>

typedef struct
{
    uint64_t from;
    uint64_t to;
    uint64_t y;
    int opaque;
    uint64_t result;
} work_item;

static pthread_mutex_t g_done_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t g_done_cond = PTHREAD_COND_INITIALIZER;
static int g_remaining;

static void *worker(void *arg)
{
    work_item *item = arg;
    item->result = item->opaque ? countOpaque(item->from, item->to, item->y) : countPlain(item->from, item->to, item->y);
    pthread_mutex_lock(&g_done_lock);
    if (--g_remaining == 0)
    {
        pthread_cond_signal(&g_done_cond);
    }

    pthread_mutex_unlock(&g_done_lock);
    return NULL;
}

static void print_line(const char *text)
{
    fputs(text, stdout);
    fputc('\n', stdout);
    fflush(stdout);
}

static int execute(uint64_t threads, uint64_t x, uint64_t y, int opaque, int report_progress, uint64_t *total_out)
{
    pthread_t *handles = tracked_malloc(sizeof(pthread_t) * threads);
    work_item *items = tracked_malloc(sizeof(work_item) * threads);
    if (handles == NULL || items == NULL)
    {
        tracked_free(handles);
        tracked_free(items);
        return 0;
    }

    g_remaining = (int)threads;
    for (uint64_t t = 0; t < threads; t++)
    {
        // x <= 1e9 and threads <= 4096, so x * threads fits easily in 64 bits.
        items[t].from = x * t / threads;
        items[t].to = x * (t + 1) / threads;
        items[t].y = y;
        items[t].opaque = opaque;
        items[t].result = 0;
        if (pthread_create(&handles[t], NULL, worker, &items[t]) != 0)
        {
            fprintf(stderr, "ERROR could not start thread\n");
            exit(3);
        }
    }

    pthread_mutex_lock(&g_done_lock);
    while (g_remaining > 0)
    {
        struct timespec deadline;
        timespec_get(&deadline, TIME_UTC);
        deadline.tv_nsec += 250 * 1000000L;
        if (deadline.tv_nsec >= 1000000000L)
        {
            deadline.tv_sec += 1;
            deadline.tv_nsec -= 1000000000L;
        }

        pthread_cond_timedwait(&g_done_cond, &g_done_lock, &deadline);
        if (report_progress)
        {
            char line[96];
            snprintf(line, sizeof line, "PROGRESS %llu %" PRIu64, (unsigned long long)atomic_load(&g_progress), x);
            print_line(line);
        }
    }

    pthread_mutex_unlock(&g_done_lock);

    uint64_t total = 0;
    for (uint64_t t = 0; t < threads; t++)
    {
        pthread_join(handles[t], NULL);
        total += items[t].result;
    }

    tracked_free(handles);
    tracked_free(items);
    *total_out = total;
    return 1;
}

// ---------------------------------------------------------------------------
// OS statistics
// ---------------------------------------------------------------------------

static uint64_t now_ns(void)
{
#ifdef _WIN32
    LARGE_INTEGER frequency, counter;
    QueryPerformanceFrequency(&frequency);
    QueryPerformanceCounter(&counter);
    uint64_t f = (uint64_t)frequency.QuadPart, c = (uint64_t)counter.QuadPart;
    return c / f * 1000000000ULL + c % f * 1000000000ULL / f;
#else
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000ULL + (uint64_t)ts.tv_nsec;
#endif
}

// CPU time (user + kernel) of all threads of this process, in nanoseconds.
static uint64_t cpu_time_ns(void)
{
#ifdef _WIN32
    FILETIME creation, exit_time, kernel, user;
    if (!GetProcessTimes(GetCurrentProcess(), &creation, &exit_time, &kernel, &user))
    {
        return 0;
    }

    uint64_t k = ((uint64_t)kernel.dwHighDateTime << 32) | kernel.dwLowDateTime;
    uint64_t u = ((uint64_t)user.dwHighDateTime << 32) | user.dwLowDateTime;
    return (k + u) * 100;
#else
    struct rusage usage;
    if (getrusage(RUSAGE_SELF, &usage) != 0)
    {
        return 0;
    }

    return ((uint64_t)usage.ru_utime.tv_sec + (uint64_t)usage.ru_stime.tv_sec) * 1000000000ULL +
           ((uint64_t)usage.ru_utime.tv_usec + (uint64_t)usage.ru_stime.tv_usec) * 1000ULL;
#endif
}

static uint64_t peak_memory_bytes(void)
{
#ifdef _WIN32
    PROCESS_MEMORY_COUNTERS counters;
    return K32GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof counters) ? (uint64_t)counters.PeakWorkingSetSize : 0;
#else
    struct rusage usage;
    if (getrusage(RUSAGE_SELF, &usage) != 0)
    {
        return 0;
    }
#ifdef __APPLE__
    return (uint64_t)usage.ru_maxrss; // bytes on macOS
#else
    /* VmHWM is this program's own peak. On Linux ru_maxrss also keeps the parent's peak from before exec (e.g. the GUI), so it can be far too high. */
    FILE *status = fopen("/proc/self/status", "r");
    if (status != NULL)
    {
        char line[256];
        unsigned long long kb = 0;
        int found = 0;
        while (!found && fgets(line, sizeof line, status) != NULL)
        {
            found = strncmp(line, "VmHWM:", 6) == 0 && sscanf(line + 6, "%llu", &kb) == 1;
        }
        fclose(status);
        if (found)
        {
            return (uint64_t)kb * 1024ULL;
        }
    }
    return (uint64_t)usage.ru_maxrss * 1024ULL; // kilobytes on Linux
#endif
#endif
}

static void json_escape(const char *in, char *out, size_t out_size)
{
    size_t o = 0;
    for (; *in != '\0' && o + 7 < out_size; in++)
    {
        unsigned char c = (unsigned char)*in;
        if (c == '"' || c == '\\')
        {
            out[o++] = '\\';
            out[o++] = (char)c;
        }
        else if (c < 0x20)
        {
            o += (size_t)snprintf(out + o, out_size - o, "\\u%04x", c);
        }
        else
        {
            out[o++] = (char)c;
        }
    }

    out[o] = '\0';
}

// ---------------------------------------------------------------------------
// Main
// ---------------------------------------------------------------------------

static int parse_u64(const char *text, uint64_t min, uint64_t max, uint64_t *out)
{
    if (text == NULL || *text == '\0')
    {
        return 0;
    }

    for (const char *p = text; *p; p++)
    {
        if (*p < '0' || *p > '9')
        {
            return 0;
        }
    }

    char *end = NULL;
    unsigned long long value = strtoull(text, &end, 10);
    if (*end != '\0' || value < min || value > max)
    {
        return 0;
    }

    *out = value;
    return 1;
}

static int fail(const char *message)
{
    fprintf(stderr, "ERROR %s\n", message);
    return 2;
}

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
    snprintf(buffer, sizeof buffer, ",\"heapBeforeBytes\":%lld,\"heapAfterBytes\":%lld,\"leakedBytes\":%lld,\"allocatedBytes\":%llu",
             heap_before, heap_after, heap_after - heap_before, allocated);
    return buffer;
#endif
}

int main(int argc, char **argv)
{
    uint64_t threads = 1, x = 1000000, y = 1000000;
    int opaque = 1;

    for (int i = 1; i < argc; i++)
    {
        if (strcmp(argv[i], "--threads") == 0 && i + 1 < argc)
        {
            if (!parse_u64(argv[++i], 1, 4096, &threads))
            {
                return fail("threads must be an integer between 1 and 4096");
            }
        }
        else if (strcmp(argv[i], "--param") == 0 && i + 1 < argc)
        {
            const char *kv = argv[++i];
            const char *eq = strchr(kv, '=');
            if (eq == NULL || eq == kv)
            {
                return fail("--param needs key=value");
            }

            size_t key_length = (size_t)(eq - kv);
            const char *value = eq + 1;
            if (key_length == 1 && kv[0] == 'x')
            {
                if (!parse_u64(value, 1, 1000000000ULL, &x))
                {
                    return fail("x must be an integer between 1 and 1000000000");
                }
            }
            else if (key_length == 1 && kv[0] == 'y')
            {
                if (!parse_u64(value, 1, 1000000000ULL, &y))
                {
                    return fail("y must be an integer between 1 and 1000000000");
                }
            }
            else if (key_length == 4 && strncmp(kv, "mode", 4) == 0)
            {
                if (strcmp(value, "opaque") == 0)
                {
                    opaque = 1;
                }
                else if (strcmp(value, "plain") == 0)
                {
                    opaque = 0;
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

    // Warm-up with a tiny workload: initialises the thread library before the baseline is taken.
    uint64_t ignored;
    execute(threads, threads, 1, opaque, 0, &ignored);
    atomic_store(&g_progress, 0);

    long long heap_before = atomic_load(&g_live_bytes);
    unsigned long long allocated_before = atomic_load(&g_total_allocated);

    uint64_t cpu_before = cpu_time_ns();
    uint64_t start = now_ns();
    uint64_t checksum = 0;
    if (!execute(threads, x, y, opaque, 1, &checksum))
    {
        return fail("out of memory");
    }

    uint64_t elapsed = now_ns() - start;
    uint64_t cpu_after = cpu_time_ns();

    unsigned long long allocated_after = atomic_load(&g_total_allocated);
    long long heap_after = atomic_load(&g_live_bytes);
    uint64_t operations = x * y;

    char runtime[512];
    json_escape(COMPILER_ID, runtime, sizeof runtime);
    printf("RESULT {\"protocol\":1,\"language\":\"c\",\"runtime\":\"%s\",\"threads\":%" PRIu64 ",\"operations\":%" PRIu64
           ",\"checksum\":%" PRIu64 ",\"valid\":%s,\"elapsedNs\":%" PRIu64 ",\"cpuTimeNs\":%" PRIu64 ",\"peakMemoryBytes\":%" PRIu64
           "%s}\n",
           runtime, threads, operations, checksum, checksum == operations ? "true" : "false", elapsed,
           cpu_after > cpu_before ? cpu_after - cpu_before : 0, peak_memory_bytes(),
           upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    fflush(stdout);
    return 0;
}
