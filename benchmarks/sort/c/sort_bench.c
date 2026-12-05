// Sort benchmark — C implementation (C11 + POSIX threads). See ../SPEC.md.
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
// Strategies
// ---------------------------------------------------------------------------

// <strategy:builtin>
// The C standard library sort: qsort with a comparison function (called through a pointer).
static int compare_int32(const void *a, const void *b)
{
    int32_t x = *(const int32_t *)a;
    int32_t y = *(const int32_t *)b;
    return (x > y) - (x < y);
}

NOINLINE void sortBuiltin(int32_t *a, ptrdiff_t lo, ptrdiff_t hi)
{
    qsort(a + lo, (size_t)(hi - lo), sizeof(int32_t), compare_int32);
}
// </strategy:builtin>

// <strategy:quicksort>
// The same hand-written quicksort in every language: median-of-three pivot, Hoare-style partition,
// recursion on the smaller side only, insertion sort for small ranges. Sorts a[lo..hi).
NOINLINE void quickSort(int32_t *a, ptrdiff_t lo, ptrdiff_t hi)
{
    while (hi - lo > 16)
    {
        ptrdiff_t mid = lo + (hi - lo) / 2;
        int32_t x = a[lo], y = a[mid], z = a[hi - 1];
        int32_t mn = x < y ? x : y, mx = x < y ? y : x;
        int32_t pivot = mn > (mx < z ? mx : z) ? mn : (mx < z ? mx : z);
        ptrdiff_t i = lo, j = hi - 1;
        while (i <= j)
        {
            while (a[i] < pivot) i++;
            while (a[j] > pivot) j--;
            if (i <= j)
            {
                int32_t t = a[i];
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

    for (ptrdiff_t i = lo + 1; i < hi; i++)
    {
        int32_t v = a[i];
        ptrdiff_t k = i - 1;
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
// between the array and a scratch buffer allocated here. Sorts a[lo..hi).
NOINLINE void mergeSort(int32_t *a, ptrdiff_t lo, ptrdiff_t hi)
{
    ptrdiff_t len = hi - lo;
    if (len < 2)
    {
        return;
    }

    int32_t *base = a + lo;
    for (ptrdiff_t s = 0; s < len; s += 32)
    {
        ptrdiff_t e = s + 32 < len ? s + 32 : len;
        for (ptrdiff_t i = s + 1; i < e; i++)
        {
            int32_t v = base[i];
            ptrdiff_t k = i;
            while (k > s && base[k - 1] > v)
            {
                base[k] = base[k - 1];
                k--;
            }

            base[k] = v;
        }
    }

    int32_t *tmp = tracked_malloc((size_t)len * sizeof(int32_t));
    if (tmp == NULL)
    {
        fprintf(stderr, "ERROR out of memory\n");
        exit(3);
    }

    int32_t *src = base, *dst = tmp;
    for (ptrdiff_t width = 32; width < len; width *= 2)
    {
        for (ptrdiff_t left = 0; left < len; left += 2 * width)
        {
            ptrdiff_t mid = left + width < len ? left + width : len;
            ptrdiff_t right = left + 2 * width < len ? left + 2 * width : len;
            ptrdiff_t i = left, j = mid, k = left;
            while (i < mid && j < right)
            {
                dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
            }

            while (i < mid) dst[k++] = src[i++];
            while (j < right) dst[k++] = src[j++];
        }

        int32_t *t = src;
        src = dst;
        dst = t;
    }

    if (src == tmp)
    {
        memcpy(base, tmp, (size_t)len * sizeof(int32_t));
    }

    tracked_free(tmp);
}
// </strategy:mergesort>

// <strategy:radixsort>
// LSD radix sort on non-negative 31-bit values: 4 counting passes over the bytes (shift 0, 8, 16, 24),
// ping-ponging between the array and a scratch buffer allocated here. After 4 passes the result is back
// in a[lo..hi). No comparisons at all.
NOINLINE void radixSort(int32_t *a, ptrdiff_t lo, ptrdiff_t hi)
{
    ptrdiff_t len = hi - lo;
    int32_t *tmp = tracked_malloc((size_t)(len > 0 ? len : 1) * sizeof(int32_t));
    if (tmp == NULL)
    {
        fprintf(stderr, "ERROR out of memory\n");
        exit(3);
    }

    int32_t *src = a + lo, *dst = tmp;
    for (int shift = 0; shift < 32; shift += 8)
    {
        size_t count[256] = {0};
        for (ptrdiff_t i = 0; i < len; i++)
        {
            count[(src[i] >> shift) & 255]++;
        }

        size_t sum = 0;
        for (int k = 0; k < 256; k++)
        {
            size_t c = count[k];
            count[k] = sum;
            sum += c;
        }

        for (ptrdiff_t i = 0; i < len; i++)
        {
            int32_t v = src[i];
            dst[count[(v >> shift) & 255]++] = v;
        }

        int32_t *t = src;
        src = dst;
        dst = t;
    }

    tracked_free(tmp);
}
// </strategy:radixsort>

// <strategy:bubblesort>
// Bubble sort with early exit: n² comparisons — only sensible for small N. Sorts a[lo..hi).
NOINLINE void bubbleSort(int32_t *a, ptrdiff_t lo, ptrdiff_t hi)
{
    for (ptrdiff_t end = hi; end > lo + 1; end--)
    {
        int swapped = 0;
        for (ptrdiff_t i = lo; i < end - 1; i++)
        {
            if (a[i] > a[i + 1])
            {
                int32_t t = a[i];
                a[i] = a[i + 1];
                a[i + 1] = t;
                swapped = 1;
            }
        }

        if (!swapped)
        {
            break;
        }
    }
}
// </strategy:bubblesort>

enum
{
    ALGO_BUILTIN,
    ALGO_QUICK,
    ALGO_MERGE,
    ALGO_RADIX,
    ALGO_BUBBLE
};

static void sort_range(int32_t *a, ptrdiff_t lo, ptrdiff_t hi, int algo)
{
    switch (algo)
    {
    case ALGO_QUICK: quickSort(a, lo, hi); break;
    case ALGO_MERGE: mergeSort(a, lo, hi); break;
    case ALGO_RADIX: radixSort(a, lo, hi); break;
    case ALGO_BUBBLE: bubbleSort(a, lo, hi); break;
    default: sortBuiltin(a, lo, hi); break;
    }
}

// Standard two-pointer merge of src[lo..mid) and src[mid..hi) into dst[lo..hi); ties take the left run.
static void merge(const int32_t *src, int32_t *dst, ptrdiff_t lo, ptrdiff_t mid, ptrdiff_t hi)
{
    ptrdiff_t i = lo, j = mid, k = lo;
    while (i < mid && j < hi)
    {
        dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
    }

    while (i < mid) dst[k++] = src[i++];
    while (j < hi) dst[k++] = src[j++];
}

// ---------------------------------------------------------------------------
// Parallel sort: chunks sorted in parallel, then pairwise merge rounds in parallel.
// ---------------------------------------------------------------------------

typedef struct
{
    int32_t *src;
    int32_t *dst;
    ptrdiff_t lo, mid, hi;
    int algo;
} task;

static void *sort_task(void *arg)
{
    task *t = arg;
    sort_range(t->src, t->lo, t->hi, t->algo);

    return NULL;
}

static void *merge_task(void *arg)
{
    task *t = arg;
    merge(t->src, t->dst, t->lo, t->mid, t->hi);
    return NULL;
}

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

static void run_all(pthread_t *handles, task *tasks, size_t count, void *(*fn)(void *))
{
    for (size_t t = 0; t < count; t++)
    {
        if (pthread_create(&handles[t], NULL, fn, &tasks[t]) != 0)
        {
            fprintf(stderr, "ERROR could not start thread\n");
            exit(3);
        }
    }

    for (size_t t = 0; t < count; t++)
    {
        pthread_join(handles[t], NULL);
    }
}

static uint64_t merge_rounds(uint64_t threads)
{
    uint64_t rounds = 0;
    for (uint64_t runs = threads; runs > 1; runs = (runs + 1) / 2)
    {
        rounds++;
    }

    return rounds;
}

// Sorts data[0..n). Returns the array that holds the result (data or buffer).
static int32_t *parallel_sort(int32_t *data, int32_t *buffer, ptrdiff_t n, uint64_t threads, int algo, int report,
                              pthread_t *handles, task *tasks, ptrdiff_t *bounds)
{
    uint64_t total = threads + merge_rounds(threads);
    uint64_t done = 0;
    progress(report, done, total);

    for (uint64_t t = 0; t <= threads; t++)
    {
        bounds[t] = (ptrdiff_t)((uint64_t)n * t / threads);
    }

    if (threads == 1)
    {
        sort_range(data, 0, n, algo);
    }
    else
    {
        for (uint64_t t = 0; t < threads; t++)
        {
            tasks[t] = (task){data, NULL, bounds[t], 0, bounds[t + 1], algo};
        }

        run_all(handles, tasks, threads, sort_task);
    }

    done += threads;
    progress(report, done, total);

    int32_t *src = data, *dst = buffer;
    uint64_t runs = threads;
    while (runs > 1)
    {
        uint64_t pairs = runs / 2;
        for (uint64_t p = 0; p < pairs; p++)
        {
            tasks[p] = (task){src, dst, bounds[2 * p], bounds[2 * p + 1], bounds[2 * p + 2], algo};
        }

        run_all(handles, tasks, pairs, merge_task);
        if (runs % 2 == 1)
        {
            memcpy(dst + bounds[runs - 1], src + bounds[runs - 1], (size_t)(bounds[runs] - bounds[runs - 1]) * sizeof(int32_t));
        }

        uint64_t next = 0;
        for (uint64_t r = 0; r < runs; r += 2)
        {
            bounds[next++] = bounds[r];
        }

        bounds[next] = n;
        runs = next;
        int32_t *swap = src;
        src = dst;
        dst = swap;
        done++;
        progress(report, done, total);
    }

    return src;
}

static void generate(int32_t *a, ptrdiff_t n, uint32_t seed, uint32_t *sum32)
{
    uint32_t x = seed, sum = 0;
    for (ptrdiff_t i = 0; i < n; i++)
    {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        a[i] = (int32_t)(x >> 1);
        sum += (uint32_t)a[i];
    }

    *sum32 = sum;
}

static int verify(const int32_t *a, ptrdiff_t n, uint32_t expected_sum)
{
    uint32_t sum = 0;
    for (ptrdiff_t i = 0; i < n; i++)
    {
        if (i > 0 && a[i - 1] > a[i])
        {
            return 0;
        }

        sum += (uint32_t)a[i];
    }

    return sum == expected_sum;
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

// One complete sort cycle (allocate, generate, sort, verify, free). Returns 0 on out-of-memory.
typedef struct
{
    uint64_t elapsed_ns, cpu_ns;
    int valid;
    int32_t median;
} outcome;

static int run_cycle(ptrdiff_t n, uint32_t seed, uint64_t threads, int algo, int report, outcome *out)
{
    int32_t *data = tracked_malloc((size_t)n * sizeof(int32_t));
    int32_t *buffer = threads > 1 ? tracked_malloc((size_t)n * sizeof(int32_t)) : NULL;
    pthread_t *handles = tracked_malloc(sizeof(pthread_t) * threads);
    task *tasks = tracked_malloc(sizeof(task) * threads);
    ptrdiff_t *bounds = tracked_malloc(sizeof(ptrdiff_t) * (threads + 1));
    if (data == NULL || (threads > 1 && buffer == NULL) || handles == NULL || tasks == NULL || bounds == NULL)
    {
        tracked_free(data);
        tracked_free(buffer);
        tracked_free(handles);
        tracked_free(tasks);
        tracked_free(bounds);
        return 0;
    }

    uint32_t sum32;
    generate(data, n, seed, &sum32);

    uint64_t cpu_before = cpu_time_ns();
    uint64_t start = now_ns();
    int32_t *result = parallel_sort(data, buffer, n, threads, algo, report, handles, tasks, bounds);
    out->elapsed_ns = now_ns() - start;
    uint64_t cpu_after = cpu_time_ns();
    out->cpu_ns = cpu_after > cpu_before ? cpu_after - cpu_before : 0;

    out->valid = verify(result, n, sum32);
    out->median = result[n / 2];

    tracked_free(data);
    tracked_free(buffer);
    tracked_free(handles);
    tracked_free(tasks);
    tracked_free(bounds);
    return 1;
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
    uint64_t threads = 1, n = 10000000, seed = 42;
    int algo = 0;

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
            if (key_length == 1 && kv[0] == 'n')
            {
                if (!parse_u64(value, 1, 200000000ULL, &n))
                {
                    return fail("n must be an integer between 1 and 200000000");
                }
            }
            else if (key_length == 4 && strncmp(kv, "seed", 4) == 0)
            {
                if (!parse_u64(value, 1, 4294967295ULL, &seed))
                {
                    return fail("seed must be an integer between 1 and 4294967295");
                }
            }
            else if (key_length == 9 && strncmp(kv, "algorithm", 9) == 0)
            {
                if (strcmp(value, "builtin") == 0)
                {
                    algo = ALGO_BUILTIN;
                }
                else if (strcmp(value, "quicksort") == 0)
                {
                    algo = ALGO_QUICK;
                }
                else if (strcmp(value, "mergesort") == 0)
                {
                    algo = ALGO_MERGE;
                }
                else if (strcmp(value, "radixsort") == 0)
                {
                    algo = ALGO_RADIX;
                }
                else if (strcmp(value, "bubblesort") == 0)
                {
                    algo = ALGO_BUBBLE;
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

    // Warm-up: a small sort with the same algorithm and thread count, before the baseline.
    outcome warm;
    if (!run_cycle(20000, (uint32_t)seed, threads, algo, 0, &warm))
    {
        return fail("out of memory");
    }

    long long heap_before = atomic_load(&g_live_bytes);
    unsigned long long allocated_before = atomic_load(&g_total_allocated);

    outcome result;
    if (!run_cycle((ptrdiff_t)n, (uint32_t)seed, threads, algo, 1, &result))
    {
        return fail("out of memory");
    }

    long long heap_after = atomic_load(&g_live_bytes);
    unsigned long long allocated_after = atomic_load(&g_total_allocated);

    char runtime[512];
    json_escape(COMPILER_ID, runtime, sizeof runtime);
    printf("RESULT {\"protocol\":1,\"language\":\"c\",\"runtime\":\"%s\",\"threads\":%" PRIu64 ",\"operations\":%" PRIu64
           ",\"checksum\":%" PRId32 ",\"valid\":%s,\"elapsedNs\":%" PRIu64 ",\"cpuTimeNs\":%" PRIu64 ",\"peakMemoryBytes\":%" PRIu64
           "%s}\n",
           runtime, threads, n, result.median, result.valid ? "true" : "false", result.elapsed_ns, result.cpu_ns,
           peak_memory_bytes(), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    fflush(stdout);
    return 0;
}
