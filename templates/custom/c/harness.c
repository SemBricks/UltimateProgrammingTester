// Custom test harness — C. Do not edit: your code goes in user.c.
// C11 + pthreads.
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

#include "user.h"

#if defined(__clang__)
#define COMPILER_ID "clang " __clang_version__
#elif defined(__GNUC__)
#define COMPILER_ID "gcc " __VERSION__
#else
#define COMPILER_ID "unknown C compiler"
#endif

// ---------------------------------------------------------------------------
// Allocation tracking: C has no garbage collector, so "leaked" means memory allocated through
// test_malloc (by the harness or by your code) and not freed again.
// ---------------------------------------------------------------------------
#ifndef UPT_NO_ALLOC_TRACKING

static atomic_llong g_live_bytes;
static atomic_ullong g_total_allocated;

void *test_malloc(size_t size)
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

void test_free(void *ptr)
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
// Track allocations = off: test_malloc/test_free are plain malloc/free, no counters.
static atomic_llong g_live_bytes;
static atomic_ullong g_total_allocated;

void *test_malloc(size_t size)
{
    return malloc(size);
}

void test_free(void *ptr)
{
    free(ptr);
}
#endif

// ---------------------------------------------------------------------------
// Threads
// ---------------------------------------------------------------------------

typedef struct
{
    int64_t n;
    int thread;
    int threads;
    int64_t result;
} job_t;

static void *worker(void *arg)
{
    job_t *job = (job_t *)arg;
    job->result = work(job->n, job->thread, job->threads);
    return NULL;
}

// Runs work() on `threads` threads at once and adds up the results (wrapping 64-bit).
static int execute(int64_t n, int threads, int64_t *sum_out)
{
    job_t *jobs = test_malloc(sizeof(job_t) * (size_t)threads);
    pthread_t *handles = test_malloc(sizeof(pthread_t) * (size_t)threads);
    if (jobs == NULL || handles == NULL)
    {
        test_free(jobs);
        test_free(handles);
        return 0;
    }

    for (int t = 0; t < threads; t++)
    {
        jobs[t].n = n;
        jobs[t].thread = t;
        jobs[t].threads = threads;
        jobs[t].result = 0;
        if (pthread_create(&handles[t], NULL, worker, &jobs[t]) != 0)
        {
            for (int j = 0; j < t; j++)
            {
                pthread_join(handles[j], NULL);
            }

            test_free(jobs);
            test_free(handles);
            return 0;
        }
    }

    uint64_t sum = 0;
    for (int t = 0; t < threads; t++)
    {
        pthread_join(handles[t], NULL);
        sum += (uint64_t)jobs[t].result;
    }

    test_free(jobs);
    test_free(handles);
    *sum_out = (int64_t)sum;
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

static int parse_i64(const char *text, int64_t min, int64_t max, int64_t *out)
{
    if (text == NULL || *text == '\0' || strlen(text) > 18)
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

    long long value = strtoll(text, NULL, 10);
    if (value < min || value > max)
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
    int64_t n = 1, threads64 = 1;
    for (int i = 1; i < argc; i++)
    {
        if (strcmp(argv[i], "--threads") == 0 && i + 1 < argc)
        {
            if (!parse_i64(argv[++i], 1, 4096, &threads64))
            {
                return fail("threads must be an integer between 1 and 4096");
            }
        }
        else if (strcmp(argv[i], "--param") == 0 && i + 1 < argc)
        {
            const char *kv = argv[++i];
            if (strncmp(kv, "n=", 2) != 0 || !parse_i64(kv + 2, 1, 1000000000000LL, &n))
            {
                return fail("expected --param n=<1..1000000000000>");
            }
        }
        else
        {
            return fail("unknown argument");
        }
    }

    int threads = (int)threads64;
    setvbuf(stdout, NULL, _IOLBF, 0);
    printf("READY\n");

    // Warm-up: pages in the code and the thread machinery before anything is measured.
    int64_t ignored;
    work(n < 1000 ? n : 1000, 0, 1);
    if (!execute(n < 1000 ? n : 1000, threads < 2 ? threads : 2, &ignored))
    {
        return fail("could not start threads");
    }

    long long heap_before = atomic_load(&g_live_bytes);
    unsigned long long allocated_before = atomic_load(&g_total_allocated);
    printf("PROGRESS 0 1\n");

    uint64_t cpu_before = cpu_time_ns();
    uint64_t start = now_ns();
    int64_t checksum = 0;
    if (!execute(n, threads, &checksum))
    {
        return fail("could not start threads");
    }

    uint64_t elapsed = now_ns() - start;
    uint64_t cpu_after = cpu_time_ns();
    printf("PROGRESS 1 1\n");

    long long heap_after = atomic_load(&g_live_bytes);
    unsigned long long allocated_after = atomic_load(&g_total_allocated);

    char runtime[512];
    json_escape(COMPILER_ID, runtime, sizeof runtime);
    printf("RESULT {\"protocol\":1,\"language\":\"c\",\"runtime\":\"%s\",\"threads\":%d,\"operations\":%" PRId64
           ",\"checksum\":%" PRId64 ",\"valid\":true,\"elapsedNs\":%" PRIu64 ",\"cpuTimeNs\":%" PRIu64
           ",\"peakMemoryBytes\":%" PRIu64 "%s}\n",
           runtime, threads, n, checksum, elapsed, cpu_after - cpu_before, peak_memory_bytes(),
           upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    return 0;
}
