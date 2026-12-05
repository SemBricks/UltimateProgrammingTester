// Recursion benchmark — C implementation (C11 + POSIX threads). See ../SPEC.md.
// Builds with GCC and Clang on Windows (MinGW-w64), Linux and macOS.
// Plain recursion on 64-bit integers; every computation runs on a pthread with a 256 MB stack.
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
// Strategies
// ---------------------------------------------------------------------------

// <strategy:fibonacci>
// Naive recursive Fibonacci: millions of tiny calls. (The compiler may legally restructure the recursion, e.g. turn
// one of the two calls into a loop; that is normal optimisation work and part of what is being measured.)
NOINLINE int64_t fib(int64_t n)
{
    return n < 2 ? n : fib(n - 1) + fib(n - 2);
}
// </strategy:fibonacci>

// <strategy:ackermann>
// The Ackermann function, called as ack(3, m): very deep recursion (about 2^(m+3) nested calls).
NOINLINE int64_t ack(int64_t m, int64_t n)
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
// The same Fibonacci tree walked with a manual stack instead of recursive calls.
NOINLINE int64_t fibStack(counter_slot *mem, int64_t n)
{
    size_t capacity = (size_t)n + 2;
    int64_t *stack = counted_malloc(mem, capacity * sizeof(int64_t));
    size_t top = 0;
    stack[top++] = n;
    int64_t sum = 0;
    while (top > 0)
    {
        int64_t k = stack[--top];
        if (k < 2)
        {
            sum += k;
        }
        else
        {
            stack[top++] = k - 1;
            stack[top++] = k - 2;
        }
    }

    counted_free(mem, stack, capacity * sizeof(int64_t));
    return sum;
}
// </strategy:explicitstack>

// ---------------------------------------------------------------------------
// Expected values (simple formulas, used only for verification)
// ---------------------------------------------------------------------------

typedef enum
{
    FIBONACCI,
    ACKERMANN,
    EXPLICIT_STACK
} strategy_t;

// Calls of ack(3, m) for m = 0..12 (see reference/reference.py).
static const uint64_t ACK_CALLS[13] = {15ULL, 106ULL, 541ULL, 2432ULL, 10307ULL, 42438ULL, 172233ULL, 693964ULL,
                                       2785999ULL, 11164370ULL, 44698325ULL, 178875096ULL, 715664091ULL};

static uint64_t fib_loop(uint64_t n)
{
    uint64_t a = 0, b = 1;
    for (uint64_t i = 0; i < n; i++)
    {
        uint64_t next = a + b;
        a = b;
        b = next;
    }

    return a;
}

static uint64_t expected_value(strategy_t strategy, uint64_t input)
{
    return strategy == ACKERMANN ? (1ULL << (input + 3)) - 3 : fib_loop(input);
}

static uint64_t calls_per_computation(strategy_t strategy, uint64_t input)
{
    return strategy == ACKERMANN ? ACK_CALLS[input] : 2 * fib_loop(input + 1) - 1;
}

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

enum
{
    STACK_SIZE = 256 * 1024 * 1024 // every computation runs on a thread with a 256 MB stack
};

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
    const uint64_t *inputs;
    size_t first, last;
    strategy_t strategy;
    uint64_t expected;
    counter_slot *mem;
    uint64_t sum;
    int ok;
    atomic_size_t *done;
    pthread_mutex_t *mutex;
    pthread_cond_t *finished;
    int *remaining;
} worker_args;

static void *worker(void *p)
{
    worker_args *w = p;
    // Read every input through a volatile pointer: the compiler must load it each repetition, so no repetition can
    // be skipped or the call hoisted out of the loop.
    const volatile uint64_t *inputs = w->inputs;
    uint64_t sum = 0;
    int ok = 1;
    for (size_t r = w->first; r < w->last; r++)
    {
        int64_t value = (int64_t)inputs[r];
        int64_t result;
        switch (w->strategy)
        {
        case FIBONACCI:
            result = fib(value);
            break;
        case ACKERMANN:
            result = ack(3, value);
            break;
        default:
            result = fibStack(w->mem, value);
            break;
        }

        ok &= (uint64_t)result == w->expected;
        sum += (uint64_t)result;
        atomic_fetch_add_explicit(w->done, 1, memory_order_relaxed);
    }

    w->sum = sum;
    w->ok = ok;

    // Wake the coordinating thread as soon as the last worker is done (it would otherwise wait up to 250 ms).
    pthread_mutex_lock(w->mutex);
    if (--*w->remaining == 0)
    {
        pthread_cond_signal(w->finished);
    }

    pthread_mutex_unlock(w->mutex);
    return NULL;
}

// Runs repetitions [R*t/T, R*(t+1)/T) on each of T worker threads with a 256 MB stack. Returns the sum of all results;
// *all_ok tells whether every result was the expected value.
static uint64_t compute(const uint64_t *inputs, size_t repeat, int threads, strategy_t strategy, uint64_t expected, int report,
                        int *all_ok)
{
    counter_slot *mem = &g_slots[0];
    atomic_size_t done;
    atomic_init(&done, 0);
    pthread_mutex_t mutex;
    pthread_cond_t finished;
    pthread_mutex_init(&mutex, NULL);
    pthread_cond_init(&finished, NULL);
    int remaining = threads;
    progress(report, 0, repeat);

    pthread_attr_t attr;
    pthread_attr_init(&attr);
    if (pthread_attr_setstacksize(&attr, STACK_SIZE) != 0)
    {
        fprintf(stderr, "ERROR could not set a 256 MB thread stack\n");
        exit(3);
    }

    pthread_t *ids = counted_malloc(mem, (size_t)threads * sizeof(pthread_t));
    worker_args *args = counted_malloc(mem, (size_t)threads * sizeof(worker_args));
    for (int t = 0; t < threads; t++)
    {
        size_t first = (size_t)((uint64_t)repeat * (uint64_t)t / (uint64_t)threads);
        size_t last = (size_t)((uint64_t)repeat * ((uint64_t)t + 1) / (uint64_t)threads);
        args[t] = (worker_args){inputs, first, last, strategy, expected, &g_slots[1 + t], 0, 1, &done, &mutex, &finished, &remaining};
        if (pthread_create(&ids[t], &attr, worker, &args[t]) != 0)
        {
            fprintf(stderr, "ERROR could not start a thread\n");
            exit(3);
        }
    }

    pthread_attr_destroy(&attr);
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
            progress(report, atomic_load_explicit(&done, memory_order_relaxed), repeat);
        }
    }

    pthread_mutex_unlock(&mutex);
    uint64_t sum = 0;
    *all_ok = 1;
    for (int t = 0; t < threads; t++)
    {
        pthread_join(ids[t], NULL);
        sum += args[t].sum;
        *all_ok &= args[t].ok;
    }

    counted_free(mem, args, (size_t)threads * sizeof(worker_args));
    counted_free(mem, ids, (size_t)threads * sizeof(pthread_t));
    pthread_cond_destroy(&finished);
    pthread_mutex_destroy(&mutex);
    progress(report, repeat, repeat);
    return sum;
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
    uint64_t threads = 1, fib_n = 32, ack_m = 9, repeat = 16;
    strategy_t strategy = FIBONACCI;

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
            if (key_is(kv, key_length, "fib"))
            {
                if (!parse_u64(value, 1, 45, &fib_n))
                {
                    return fail("fib must be an integer between 1 and 45");
                }
            }
            else if (key_is(kv, key_length, "ackermann"))
            {
                if (!parse_u64(value, 0, 12, &ack_m))
                {
                    return fail("ackermann must be an integer between 0 and 12");
                }
            }
            else if (key_is(kv, key_length, "repeat"))
            {
                if (!parse_u64(value, 1, 1024, &repeat))
                {
                    return fail("repeat must be an integer between 1 and 1024");
                }
            }
            else if (key_is(kv, key_length, "strategy"))
            {
                if (strcmp(value, "fibonacci") == 0)
                {
                    strategy = FIBONACCI;
                }
                else if (strcmp(value, "ackermann") == 0)
                {
                    strategy = ACKERMANN;
                }
                else if (strcmp(value, "explicitstack") == 0)
                {
                    strategy = EXPLICIT_STACK;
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
    uint64_t input = strategy == ACKERMANN ? ack_m : fib_n;

    // Warm-up: the same strategy with n = 20 / m = 5, R = T, same thread count, before the baseline.
    {
        uint64_t warm_input = strategy == ACKERMANN ? 5 : 20;
        uint64_t *inputs = counted_malloc(mem, (size_t)threads * sizeof(uint64_t));
        for (uint64_t r = 0; r < threads; r++)
        {
            inputs[r] = warm_input;
        }

        int ok;
        compute(inputs, (size_t)threads, (int)threads, strategy, expected_value(strategy, warm_input), 0, &ok);
        counted_free(mem, inputs, (size_t)threads * sizeof(uint64_t));
    }

    long long heap_before = live_bytes();
    unsigned long long allocated_before = total_allocated();
    uint64_t expected = expected_value(strategy, input);
    uint64_t *inputs = counted_malloc(mem, (size_t)repeat * sizeof(uint64_t));
    for (uint64_t r = 0; r < repeat; r++)
    {
        inputs[r] = input;
    }

    int all_ok;
    uint64_t cpu_before = cpu_time_ns();
    uint64_t start = now_ns();
    uint64_t checksum = compute(inputs, (size_t)repeat, (int)threads, strategy, expected, 1, &all_ok);
    uint64_t elapsed = now_ns() - start;
    uint64_t cpu_after = cpu_time_ns();

    int valid = all_ok && checksum == expected * repeat;
    unsigned long long allocated_after = total_allocated();
    counted_free(mem, inputs, (size_t)repeat * sizeof(uint64_t));
    long long heap_after = live_bytes();

    char runtime[512];
    json_escape(COMPILER_ID, runtime, sizeof runtime);
    printf("RESULT {\"protocol\":1,\"language\":\"c\",\"runtime\":\"%s\",\"threads\":%" PRIu64 ",\"operations\":%" PRIu64
           ",\"checksum\":%" PRIu64 ",\"valid\":%s,\"elapsedNs\":%" PRIu64 ",\"cpuTimeNs\":%" PRIu64 ",\"peakMemoryBytes\":%" PRIu64
           "%s}\n",
           runtime, threads, calls_per_computation(strategy, input) * repeat, checksum, valid ? "true" : "false", elapsed,
           cpu_after > cpu_before ? cpu_after - cpu_before : 0, peak_memory_bytes(), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    fflush(stdout);
    return 0;
}
