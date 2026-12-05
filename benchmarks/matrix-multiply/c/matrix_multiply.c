// Matrix multiplication benchmark — C implementation (C11 + POSIX threads). See ../SPEC.md.
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
// Plain C loops over flat row-major double arrays: no BLAS, no SIMD intrinsics, no `restrict` — the compiler is left
// to vectorise on its own.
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
// Allocation tracking (same design as the binary-trees test). C has no garbage collector and no hook into malloc, so
// the program counts its own allocations: every malloc/free below reports its size into a per-thread, cache-line-padded
// counter slot (relaxed load + store, no locked instruction). Sums over all slots stay exact.
// "Leaked" = memory this program allocated and did not free again.
// ---------------------------------------------------------------------------
#ifndef UPT_NO_ALLOC_TRACKING

typedef struct
{
    _Alignas(64) atomic_llong live;
    atomic_ullong total;
} counter_slot;

// Slot 0 = main thread, slot 1 + t = worker t (threads are capped at 4096).
static counter_slot g_slots[4097];

static void count_memory(counter_slot *slot, long long delta, unsigned long long allocated)
{
    atomic_store_explicit(&slot->live, atomic_load_explicit(&slot->live, memory_order_relaxed) + delta, memory_order_relaxed);
    if (allocated > 0)
    {
        atomic_store_explicit(&slot->total, atomic_load_explicit(&slot->total, memory_order_relaxed) + allocated, memory_order_relaxed);
    }
}

static long long live_bytes(void)
{
    long long sum = 0;
    for (size_t i = 0; i < sizeof g_slots / sizeof g_slots[0]; i++)
    {
        sum += atomic_load(&g_slots[i].live);
    }

    return sum;
}

static unsigned long long total_allocated(void)
{
    unsigned long long sum = 0;
    for (size_t i = 0; i < sizeof g_slots / sizeof g_slots[0]; i++)
    {
        sum += atomic_load(&g_slots[i].total);
    }

    return sum;
}

static void *counted_malloc(counter_slot *mem, size_t size)
{
    void *p = malloc(size == 0 ? 1 : size);
    if (p == NULL)
    {
        fprintf(stderr, "ERROR out of memory\n");
        exit(3);
    }

    count_memory(mem, (long long)size, (unsigned long long)size);
    return p;
}

static void *counted_calloc(counter_slot *mem, size_t count, size_t size)
{
    void *p = calloc(count == 0 ? 1 : count, size);
    if (p == NULL)
    {
        fprintf(stderr, "ERROR out of memory\n");
        exit(3);
    }

    count_memory(mem, (long long)(count * size), (unsigned long long)(count * size));
    return p;
}

static void counted_free(counter_slot *mem, void *p, size_t size)
{
    if (p != NULL)
    {
        free(p);
        count_memory(mem, -(long long)size, 0);
    }
}
#else
// Track allocations = off: plain malloc/free, no counters (the RESULT omits the memory fields).
typedef struct
{
    char unused;
} counter_slot;

static counter_slot g_slots[4097];

static long long live_bytes(void)
{
    return 0;
}

static unsigned long long total_allocated(void)
{
    return 0;
}

__attribute__((unused)) static void *counted_malloc(counter_slot *mem, size_t size)
{
    (void)mem;
    void *p = malloc(size);
    if (p == NULL)
    {
        fprintf(stderr, "ERROR out of memory\n");
        exit(3);
    }

    return p;
}

__attribute__((unused)) static void *counted_calloc(counter_slot *mem, size_t count, size_t size)
{
    (void)mem;
    void *p = calloc(count, size);
    if (p == NULL)
    {
        fprintf(stderr, "ERROR out of memory\n");
        exit(3);
    }

    return p;
}

__attribute__((unused)) static void counted_free(counter_slot *mem, void *p, size_t size)
{
    (void)mem;
    (void)size;
    free(p);
}
#endif

// ---------------------------------------------------------------------------
// Data
// ---------------------------------------------------------------------------

// Fills A, then B (index order) with (xorshift32 % 17) - 8: small whole numbers, so every product and sum is exact.
static void generate(double *a, double *b, size_t n, uint32_t seed)
{
    uint32_t x = seed;
    size_t count = n * n;
    for (size_t i = 0; i < 2 * count; i++)
    {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        double value = (double)((int)(x % 17) - 8);
        if (i < count)
        {
            a[i] = value;
        }
        else
        {
            b[i - count] = value;
        }
    }
}

// ---------------------------------------------------------------------------
// Strategies. Each computes rows [row_begin, row_end) of C and adds finished rows to *rows_done.
// ---------------------------------------------------------------------------

// <strategy:naive>
// Textbook i-j-k order: walks B column by column (stride n), so large matrices miss the cache on almost every step.
NOINLINE void multiplyNaive(const double *a, const double *b, double *c, size_t n, size_t row_begin, size_t row_end,
                            atomic_size_t *rows_done)
{
    for (size_t i = row_begin; i < row_end; i++)
    {
        const double *a_row = a + i * n;
        double *c_row = c + i * n;
        for (size_t j = 0; j < n; j++)
        {
            double sum = 0.0;
            for (size_t k = 0; k < n; k++)
            {
                sum += a_row[k] * b[k * n + j];
            }

            c_row[j] = sum;
        }

        atomic_fetch_add_explicit(rows_done, 1, memory_order_relaxed);
    }
}
// </strategy:naive>

// <strategy:ikj>
// Same work in i-k-j order: every array is read row by row and the inner loop is a simple c_row[j] += a * b_row[j],
// which the compiler vectorises.
NOINLINE void multiplyIkj(const double *a, const double *b, double *c, size_t n, size_t row_begin, size_t row_end,
                          atomic_size_t *rows_done)
{
    for (size_t i = row_begin; i < row_end; i++)
    {
        const double *a_row = a + i * n;
        double *c_row = c + i * n;
        for (size_t k = 0; k < n; k++)
        {
            const double a_ik = a_row[k];
            const double *b_row = b + k * n;
            for (size_t j = 0; j < n; j++)
            {
                c_row[j] += a_ik * b_row[j];
            }
        }

        atomic_fetch_add_explicit(rows_done, 1, memory_order_relaxed);
    }
}
// </strategy:ikj>

// <strategy:blocked>
enum
{
    BLOCK = 64
};

static size_t min_size(size_t x, size_t y)
{
    return x < y ? x : y;
}

// Tiled i-k-j with 64 x 64 blocks, so the pieces of A, B and C being combined stay in the CPU cache.
NOINLINE void multiplyBlocked(const double *a, const double *b, double *c, size_t n, size_t row_begin, size_t row_end,
                              atomic_size_t *rows_done)
{
    for (size_t ii = row_begin; ii < row_end; ii += BLOCK)
    {
        size_t i_end = min_size(ii + BLOCK, row_end);
        for (size_t kk = 0; kk < n; kk += BLOCK)
        {
            size_t k_end = min_size(kk + BLOCK, n);
            for (size_t jj = 0; jj < n; jj += BLOCK)
            {
                size_t j_end = min_size(jj + BLOCK, n);
                for (size_t i = ii; i < i_end; i++)
                {
                    const double *a_row = a + i * n;
                    double *c_row = c + i * n;
                    for (size_t k = kk; k < k_end; k++)
                    {
                        const double a_ik = a_row[k];
                        const double *b_row = b + k * n;
                        for (size_t j = jj; j < j_end; j++)
                        {
                            c_row[j] += a_ik * b_row[j];
                        }
                    }
                }
            }
        }

        atomic_fetch_add_explicit(rows_done, i_end - ii, memory_order_relaxed);
    }
}
// </strategy:blocked>

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

typedef enum
{
    NAIVE,
    IKJ,
    BLOCKED
} strategy_t;

static void print_line(const char *text)
{
    fputs(text, stdout);
    fputc('\n', stdout);
    fflush(stdout);
}

static void progress(int report, uint64_t done, uint64_t total)
{
    if (report)
    {
        char line[96];
        snprintf(line, sizeof line, "PROGRESS %" PRIu64 " %" PRIu64, done, total);
        print_line(line);
    }
}

typedef struct
{
    const double *a, *b;
    double *c;
    size_t n, row_begin, row_end;
    strategy_t strategy;
    atomic_size_t *rows_done;
    pthread_mutex_t *mutex;
    pthread_cond_t *finished;
    int *remaining;
} worker_args;

static void *worker(void *p)
{
    worker_args *w = p;
    switch (w->strategy)
    {
    case NAIVE:
        multiplyNaive(w->a, w->b, w->c, w->n, w->row_begin, w->row_end, w->rows_done);
        break;
    case IKJ:
        multiplyIkj(w->a, w->b, w->c, w->n, w->row_begin, w->row_end, w->rows_done);
        break;
    default:
        multiplyBlocked(w->a, w->b, w->c, w->n, w->row_begin, w->row_end, w->rows_done);
        break;
    }

    // Wake the coordinating thread as soon as the last worker is done (it would otherwise wait up to 250 ms).
    pthread_mutex_lock(w->mutex);
    if (--*w->remaining == 0)
    {
        pthread_cond_signal(w->finished);
    }

    pthread_mutex_unlock(w->mutex);
    return NULL;
}

// Splits the rows of C over the threads (thread t: rows n*t/T .. n*(t+1)/T) and multiplies. The coordinating thread
// prints PROGRESS every 250 ms while it waits.
static void multiply(const double *a, const double *b, double *c, size_t n, int threads, strategy_t strategy, int report)
{
    counter_slot *mem = &g_slots[0];
    atomic_size_t rows_done;
    atomic_init(&rows_done, 0);
    pthread_mutex_t mutex;
    pthread_cond_t finished;
    pthread_mutex_init(&mutex, NULL);
    pthread_cond_init(&finished, NULL);
    int remaining = threads;
    progress(report, 0, n);

    pthread_t *ids = counted_malloc(mem, (size_t)threads * sizeof(pthread_t));
    worker_args *args = counted_malloc(mem, (size_t)threads * sizeof(worker_args));
    for (int t = 0; t < threads; t++)
    {
        size_t first = (size_t)((uint64_t)n * (uint64_t)t / (uint64_t)threads);
        size_t last = (size_t)((uint64_t)n * ((uint64_t)t + 1) / (uint64_t)threads);
        args[t] = (worker_args){a, b, c, n, first, last, strategy, &rows_done, &mutex, &finished, &remaining};
        if (pthread_create(&ids[t], NULL, worker, &args[t]) != 0)
        {
            fprintf(stderr, "ERROR could not start a thread\n");
            exit(3);
        }
    }

    pthread_mutex_lock(&mutex);
    while (remaining > 0)
    {
        struct timespec deadline;
        timespec_get(&deadline, TIME_UTC);
        deadline.tv_nsec += 250000000L;
        if (deadline.tv_nsec >= 1000000000L)
        {
            deadline.tv_sec += 1;
            deadline.tv_nsec -= 1000000000L;
        }

        pthread_cond_timedwait(&finished, &mutex, &deadline);
        if (remaining > 0)
        {
            progress(report, atomic_load_explicit(&rows_done, memory_order_relaxed), n);
        }
    }

    pthread_mutex_unlock(&mutex);
    for (int t = 0; t < threads; t++)
    {
        pthread_join(ids[t], NULL);
    }

    counted_free(mem, args, (size_t)threads * sizeof(worker_args));
    counted_free(mem, ids, (size_t)threads * sizeof(pthread_t));
    pthread_cond_destroy(&finished);
    pthread_mutex_destroy(&mutex);
    progress(report, n, n);
}

// Checksum = sum of C[i][j] * ((i*31 + j*17) % 13 + 1) over the exact whole numbers in C; *whole tells whether every
// value really is a whole number.
static int64_t verify(const double *c, size_t n, int *whole)
{
    uint64_t checksum = 0; // unsigned: wrapping arithmetic is well defined
    *whole = 1;
    for (size_t i = 0; i < n; i++)
    {
        for (size_t j = 0; j < n; j++)
        {
            double v = c[i * n + j];
            // In range for int64 (this also rejects NaN and infinities) and equal to its integer part.
            // Plain comparisons instead of floor()/isfinite(), so no math library has to be linked.
            int64_t whole_value = 0;
            if (v > -9.0e18 && v < 9.0e18)
            {
                whole_value = (int64_t)v;
                if ((double)whole_value != v)
                {
                    *whole = 0;
                }
            }
            else
            {
                *whole = 0;
            }

            uint64_t weight = (uint64_t)((i * 31 + j * 17) % 13 + 1);
            checksum += (uint64_t)whole_value * weight;
        }
    }

    return (int64_t)checksum;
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

static int key_is(const char *kv, size_t key_length, const char *name)
{
    return key_length == strlen(name) && strncmp(kv, name, key_length) == 0;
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
    uint64_t threads = 1, n = 1024, seed = 42;
    strategy_t strategy = IKJ;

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
            if (key_is(kv, key_length, "n"))
            {
                if (!parse_u64(value, 1, 4096, &n))
                {
                    return fail("n must be an integer between 1 and 4096");
                }
            }
            else if (key_is(kv, key_length, "seed"))
            {
                if (!parse_u64(value, 1, 4294967295ULL, &seed))
                {
                    return fail("seed must be an integer between 1 and 4294967295");
                }
            }
            else if (key_is(kv, key_length, "strategy"))
            {
                if (strcmp(value, "naive") == 0)
                {
                    strategy = NAIVE;
                }
                else if (strcmp(value, "ikj") == 0)
                {
                    strategy = IKJ;
                }
                else if (strcmp(value, "blocked") == 0)
                {
                    strategy = BLOCKED;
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
    counter_slot *mem = &g_slots[0];

    // Warm-up: a 64 x 64 multiplication with the same strategy and thread count, before the baseline.
    {
        size_t w = 64;
        double *a = counted_malloc(mem, w * w * sizeof(double));
        double *b = counted_malloc(mem, w * w * sizeof(double));
        double *c = counted_calloc(mem, w * w, sizeof(double));
        generate(a, b, w, (uint32_t)seed);
        multiply(a, b, c, w, (int)threads, strategy, 0);
        counted_free(mem, c, w * w * sizeof(double));
        counted_free(mem, b, w * w * sizeof(double));
        counted_free(mem, a, w * w * sizeof(double));
    }

    size_t size = (size_t)n;
    size_t bytes = size * size * sizeof(double);
    long long heap_before = live_bytes();
    unsigned long long allocated_before = total_allocated();
    double *a = counted_malloc(mem, bytes);
    double *b = counted_malloc(mem, bytes);
    double *c = counted_calloc(mem, size * size, sizeof(double));
    generate(a, b, size, (uint32_t)seed);

    uint64_t cpu_before = cpu_time_ns();
    uint64_t start = now_ns();
    multiply(a, b, c, size, (int)threads, strategy, 1);
    uint64_t elapsed = now_ns() - start;
    uint64_t cpu_after = cpu_time_ns();

    int valid;
    int64_t checksum = verify(c, size, &valid);
    unsigned long long allocated_after = total_allocated();
    counted_free(mem, c, bytes);
    counted_free(mem, b, bytes);
    counted_free(mem, a, bytes);
    long long heap_after = live_bytes();

    char runtime[512];
    json_escape(COMPILER_ID, runtime, sizeof runtime);
    printf("RESULT {\"protocol\":1,\"language\":\"c\",\"runtime\":\"%s\",\"threads\":%" PRIu64 ",\"operations\":%" PRIu64
           ",\"checksum\":%" PRId64 ",\"valid\":%s,\"elapsedNs\":%" PRIu64 ",\"cpuTimeNs\":%" PRIu64 ",\"peakMemoryBytes\":%" PRIu64
           "%s}\n",
           runtime, threads, n * n * n, checksum, valid ? "true" : "false", elapsed, cpu_after > cpu_before ? cpu_after - cpu_before : 0,
           peak_memory_bytes(), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    fflush(stdout);
    return 0;
}
