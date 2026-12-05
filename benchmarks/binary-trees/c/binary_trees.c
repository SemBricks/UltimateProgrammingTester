// Binary trees benchmark — C implementation (C11 + POSIX threads). See ../SPEC.md.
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
// Allocation tracking. C has no garbage collector and no hook into malloc, so the program counts its own
// allocations: every malloc/free below reports its size. This test allocates tens of millions of nodes from many
// threads at once, so every thread owns a cache-line-padded counter slot that only it writes to (relaxed load + store,
// no locked instruction) and passes it down explicitly - no thread-local storage, which is slow on some toolchains
// (GCC on MinGW emulates it with a function call). Sums over all slots stay exact; memory freed by another thread is
// a negative amount in that thread's slot. "Leaked" = memory this program allocated and did not free again.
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
    void *p = malloc(size);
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

// <strategy:heap>
// One malloc per node; discarding a tree = freeing every node recursively.
typedef struct Node
{
    struct Node *left;
    struct Node *right;
} Node;

NOINLINE static Node *bottomUpTree(counter_slot *mem, int depth)
{
    Node *node = counted_malloc(mem, sizeof(Node));
    if (depth > 0)
    {
        node->left = bottomUpTree(mem, depth - 1);
        node->right = bottomUpTree(mem, depth - 1);
    }
    else
    {
        node->left = node->right = NULL;
    }

    return node;
}

NOINLINE static uint64_t check(const Node *node)
{
    return node->left == NULL ? 1 : 1 + check(node->left) + check(node->right);
}

static void freeTree(counter_slot *mem, Node *node)
{
    if (node->left != NULL)
    {
        freeTree(mem, node->left);
        freeTree(mem, node->right);
    }

    counted_free(mem, node, sizeof(Node));
}
// </strategy:heap>

// <strategy:arena>
// No per-node allocation: nodes are indices into two int32 arrays owned by one thread (-1 = no child).
typedef struct
{
    int32_t *left;
    int32_t *right;
    int32_t next;
    size_t capacity;
} arena;

static arena arena_new(counter_slot *mem, size_t nodes)
{
    arena a = {counted_malloc(mem, nodes * sizeof(int32_t)), counted_malloc(mem, nodes * sizeof(int32_t)), 0, nodes};
    return a;
}

static void arena_free(counter_slot *mem, arena *a)
{
    counted_free(mem, a->left, a->capacity * sizeof(int32_t));
    counted_free(mem, a->right, a->capacity * sizeof(int32_t));
    a->left = a->right = NULL;
}

NOINLINE static int32_t bottomUpTreeArena(arena *a, int depth)
{
    int32_t idx = a->next++;
    if (depth > 0)
    {
        int32_t left = bottomUpTreeArena(a, depth - 1);
        int32_t right = bottomUpTreeArena(a, depth - 1);
        a->left[idx] = left;
        a->right[idx] = right;
    }
    else
    {
        a->left[idx] = -1;
        a->right[idx] = -1;
    }

    return idx;
}

NOINLINE static uint64_t checkArena(const arena *a, int32_t idx)
{
    int32_t left = a->left[idx];
    return left < 0 ? 1 : 1 + checkArena(a, left) + checkArena(a, a->right[idx]);
}
// </strategy:arena>

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

enum
{
    MIN_DEPTH = 4
};

static uint64_t nodes(int depth)
{
    return (1ULL << (depth + 1)) - 1;
}

// Independent formula for the expected total (stretch + long-lived + every iteration tree).
static uint64_t expected_nodes(int max_depth)
{
    uint64_t total = nodes(max_depth + 1) + nodes(max_depth);
    for (int d = MIN_DEPTH; d <= max_depth; d += 2)
    {
        total += (1ULL << (max_depth - d + MIN_DEPTH)) * nodes(d);
    }

    return total;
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

// A small portable barrier (pthread_barrier_t is not available everywhere, e.g. macOS).
typedef struct
{
    pthread_mutex_t mutex;
    pthread_cond_t cond;
    int parties, waiting;
    unsigned long generation;
} barrier;

static void barrier_init(barrier *b, int parties)
{
    pthread_mutex_init(&b->mutex, NULL);
    pthread_cond_init(&b->cond, NULL);
    b->parties = parties;
    b->waiting = 0;
    b->generation = 0;
}

static void barrier_wait(barrier *b)
{
    pthread_mutex_lock(&b->mutex);
    unsigned long generation = b->generation;
    if (++b->waiting == b->parties)
    {
        b->waiting = 0;
        b->generation++;
        pthread_cond_broadcast(&b->cond);
    }
    else
    {
        while (generation == b->generation)
        {
            pthread_cond_wait(&b->cond, &b->mutex);
        }
    }

    pthread_mutex_unlock(&b->mutex);
}

static void barrier_destroy(barrier *b)
{
    pthread_cond_destroy(&b->cond);
    pthread_mutex_destroy(&b->mutex);
}

typedef struct
{
    int index, threads, max_depth, use_arena;
    barrier *level_done;
    uint64_t *sums; // one entry per depth level, written only by this worker
} worker_args;

// Builds and checks this worker's share of every depth level. Workers live for the whole of step 3 so that each
// owns exactly ONE arena (sized for the largest tree it builds); a barrier separates the depth levels.
static void *worker(void *p)
{
    worker_args *w = p;
    counter_slot *mem = &g_slots[1 + w->index];
    arena a = {0};
    if (w->use_arena)
    {
        a = arena_new(mem, (size_t)nodes(w->max_depth));
    }

    int level = 0;
    for (int d = MIN_DEPTH; d <= w->max_depth; d += 2, level++)
    {
        uint64_t iterations = 1ULL << (w->max_depth - d + MIN_DEPTH);
        uint64_t from = iterations * (uint64_t)w->index / (uint64_t)w->threads;
        uint64_t to = iterations * ((uint64_t)w->index + 1) / (uint64_t)w->threads;
        uint64_t sum = 0;
        for (uint64_t i = from; i < to; i++)
        {
            if (w->use_arena)
            {
                a.next = 0; // discard the previous tree
                int32_t root = bottomUpTreeArena(&a, d);
                sum += checkArena(&a, root);
            }
            else
            {
                Node *tree = bottomUpTree(mem, d);
                sum += check(tree);
                freeTree(mem, tree);
            }
        }

        w->sums[level] = sum;
        barrier_wait(w->level_done);
    }

    if (w->use_arena)
    {
        arena_free(mem, &a);
    }

    return NULL;
}

// Steps 1-4 of the spec; returns the total of all checks.
static uint64_t run_algorithm(int n, int threads, int use_arena, int report, int *max_depth_out)
{
    int max_depth = n > MIN_DEPTH + 2 ? n : MIN_DEPTH + 2;
    int levels = (max_depth - MIN_DEPTH) / 2 + 1;
    uint64_t total_steps = 3 + (uint64_t)levels;
    counter_slot *mem = &g_slots[0];
    progress(report, 0, total_steps);

    // 1. Stretch tree: build, check, discard.
    uint64_t checksum;
    if (use_arena)
    {
        arena stretch = arena_new(mem, (size_t)nodes(max_depth + 1));
        int32_t root = bottomUpTreeArena(&stretch, max_depth + 1);
        checksum = checkArena(&stretch, root);
        arena_free(mem, &stretch);
    }
    else
    {
        Node *stretch = bottomUpTree(mem, max_depth + 1);
        checksum = check(stretch);
        freeTree(mem, stretch);
    }

    progress(report, 1, total_steps);

    // 2. Long-lived tree, kept alive until step 4.
    Node *long_lived = NULL;
    arena long_arena = {0};
    int32_t long_root = -1;
    if (use_arena)
    {
        long_arena = arena_new(mem, (size_t)nodes(max_depth));
        long_root = bottomUpTreeArena(&long_arena, max_depth);
    }
    else
    {
        long_lived = bottomUpTree(mem, max_depth);
    }

    progress(report, 2, total_steps);

    // 3. Short-lived trees, depth level by depth level, spread over the worker threads.
    barrier level_done;
    barrier_init(&level_done, threads + 1);
    pthread_t *ids = counted_malloc(mem, (size_t)threads * sizeof(pthread_t));
    worker_args *args = counted_malloc(mem, (size_t)threads * sizeof(worker_args));
    uint64_t *sums = counted_malloc(mem, (size_t)threads * (size_t)levels * sizeof(uint64_t));
    for (int t = 0; t < threads; t++)
    {
        args[t] = (worker_args){t, threads, max_depth, use_arena, &level_done, sums + (size_t)t * (size_t)levels};
        if (pthread_create(&ids[t], NULL, worker, &args[t]) != 0)
        {
            fprintf(stderr, "ERROR could not start a thread\n");
            exit(3);
        }
    }

    for (int level = 0; level < levels; level++)
    {
        barrier_wait(&level_done);
        progress(report, 3 + (uint64_t)level, total_steps);
    }

    for (int t = 0; t < threads; t++)
    {
        pthread_join(ids[t], NULL);
    }

    for (size_t i = 0; i < (size_t)threads * (size_t)levels; i++)
    {
        checksum += sums[i];
    }

    barrier_destroy(&level_done);
    counted_free(mem, sums, (size_t)threads * (size_t)levels * sizeof(uint64_t));
    counted_free(mem, args, (size_t)threads * sizeof(worker_args));
    counted_free(mem, ids, (size_t)threads * sizeof(pthread_t));

    // 4. Check the long-lived tree, then discard it.
    if (use_arena)
    {
        checksum += checkArena(&long_arena, long_root);
        arena_free(mem, &long_arena);
    }
    else
    {
        checksum += check(long_lived);
        freeTree(mem, long_lived);
    }

    progress(report, total_steps, total_steps);
    *max_depth_out = max_depth;
    return checksum;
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
    uint64_t threads = 1, depth = 18;
    int use_arena = 0;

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
            if (key_is(kv, key_length, "depth"))
            {
                if (!parse_u64(value, 6, 22, &depth))
                {
                    return fail("depth must be an integer between 6 and 22");
                }
            }
            else if (key_is(kv, key_length, "strategy"))
            {
                if (strcmp(value, "heap") == 0)
                {
                    use_arena = 0;
                }
                else if (strcmp(value, "arena") == 0)
                {
                    use_arena = 1;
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
    int warm_depth;
    run_algorithm(6, (int)threads, use_arena, 0, &warm_depth);

    long long heap_before = live_bytes();
    unsigned long long allocated_before = total_allocated();
    uint64_t cpu_before = cpu_time_ns();
    uint64_t start = now_ns();
    int max_depth;
    uint64_t checksum = run_algorithm((int)depth, (int)threads, use_arena, 1, &max_depth);
    uint64_t elapsed = now_ns() - start;
    uint64_t cpu_after = cpu_time_ns();
    long long heap_after = live_bytes();
    unsigned long long allocated_after = total_allocated();
    int valid = checksum == expected_nodes(max_depth);

    char runtime[512];
    json_escape(COMPILER_ID, runtime, sizeof runtime);
    printf("RESULT {\"protocol\":1,\"language\":\"c\",\"runtime\":\"%s\",\"threads\":%" PRIu64 ",\"operations\":%" PRIu64
           ",\"checksum\":%" PRIu64 ",\"valid\":%s,\"elapsedNs\":%" PRIu64 ",\"cpuTimeNs\":%" PRIu64 ",\"peakMemoryBytes\":%" PRIu64
           "%s}\n",
           runtime, threads, checksum, checksum, valid ? "true" : "false", elapsed, cpu_after > cpu_before ? cpu_after - cpu_before : 0,
           peak_memory_bytes(), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    fflush(stdout);
    return 0;
}
