// Word count (hash map) benchmark — C implementation (C11 + POSIX threads). See ../SPEC.md.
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
        fprintf(stderr, "ERROR out of memory\n");
        exit(3);
    }

    memcpy(raw, &size, sizeof size);
    atomic_fetch_add_explicit(&g_live_bytes, (long long)size, memory_order_relaxed);
    atomic_fetch_add_explicit(&g_total_allocated, (unsigned long long)size, memory_order_relaxed);
    return raw + sizeof(max_align_t);
}

static void *tracked_calloc(size_t count, size_t size)
{
    void *p = tracked_malloc(count * size);
    memset(p, 0, count * size);
    return p;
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
// Text generation (identical in every language, not timed)
// ---------------------------------------------------------------------------

typedef struct
{
    char *data; // zero-terminated
    size_t length;
} text_buffer;

static text_buffer generate_text(uint64_t words, uint32_t vocabulary, uint32_t seed)
{
    uint32_t bits = 0;
    while (bits < 32 && (1ULL << bits) <= vocabulary)
    {
        bits++; // smallest B with 2^B > V
    }

    size_t capacity = (size_t)words * 6 + 16, length = 0;
    char *data = tracked_malloc(capacity);
    uint32_t x = seed;
    for (uint64_t w = 0; w < words; w++)
    {
        x ^= x << 13; x ^= x >> 17; x ^= x << 5;
        uint32_t k = x % (bits + 1);
        x ^= x << 13; x ^= x >> 17; x ^= x << 5;
        uint32_t id = (x & (uint32_t)((1ULL << k) - 1)) % vocabulary;

        if (length + 16 > capacity)
        {
            size_t bigger = capacity * 2;
            char *grown = tracked_malloc(bigger);
            memcpy(grown, data, length);
            tracked_free(data);
            data = grown;
            capacity = bigger;
        }

        if (w > 0)
        {
            data[length++] = ' ';
        }

        uint32_t y = id;
        do
        {
            data[length++] = (char)('a' + y % 26);
            y /= 26;
        } while (y > 0);
        for (uint32_t extra = 0; extra < id % 6; extra++)
        {
            data[length++] = (char)('a' + (id + extra) % 26);
        }
    }

    data[length] = '\0';
    return (text_buffer){data, length};
}

// ---------------------------------------------------------------------------
// Hash table shared by both strategies (C has no standard hash map).
// FNV-1a hash, power-of-two capacity starting at 1024, linear probing, grow x2 at load factor 0.5,
// parallel arrays. The two strategies differ only in how keys are stored:
//   builtin        — every distinct word is copied into its own allocated, zero-terminated string
//                    (what C code without a library map typically does: tokenize + strdup + strcmp);
//   openaddressing — zero-copy: keys are (start, length) into the shared text bytes.
// ---------------------------------------------------------------------------

typedef struct
{
    const char *base;  // openaddressing: the text; builtin: NULL (keys own their bytes)
    char **key_ptr;    // builtin only: owned copies
    int32_t *key_start; // openaddressing only
    int32_t *key_len;
    uint32_t *hash;
    int32_t *count;
    size_t cap, size;
} table;

static void table_init(table *t, const char *base)
{
    t->base = base;
    t->cap = 1024;
    t->size = 0;
    t->key_ptr = base == NULL ? tracked_calloc(t->cap, sizeof(char *)) : NULL;
    t->key_start = base != NULL ? tracked_calloc(t->cap, sizeof(int32_t)) : NULL;
    t->key_len = tracked_calloc(t->cap, sizeof(int32_t));
    t->hash = tracked_calloc(t->cap, sizeof(uint32_t));
    t->count = tracked_calloc(t->cap, sizeof(int32_t));
}

static void table_free(table *t)
{
    if (t->key_ptr != NULL)
    {
        for (size_t i = 0; i < t->cap; i++)
        {
            tracked_free(t->key_ptr[i]);
        }
    }

    tracked_free(t->key_ptr);
    tracked_free(t->key_start);
    tracked_free(t->key_len);
    tracked_free(t->hash);
    tracked_free(t->count);
}

static inline const char *table_key(const table *t, size_t i)
{
    return t->base != NULL ? t->base + t->key_start[i] : t->key_ptr[i];
}

static void table_grow(table *t)
{
    size_t cap = t->cap * 2, mask = cap - 1;
    char **key_ptr = t->key_ptr != NULL ? tracked_calloc(cap, sizeof(char *)) : NULL;
    int32_t *key_start = t->key_start != NULL ? tracked_calloc(cap, sizeof(int32_t)) : NULL;
    int32_t *key_len = tracked_calloc(cap, sizeof(int32_t));
    uint32_t *hash = tracked_calloc(cap, sizeof(uint32_t));
    int32_t *count = tracked_calloc(cap, sizeof(int32_t));
    for (size_t j = 0; j < t->cap; j++)
    {
        if (t->key_len[j] != 0)
        {
            size_t i = t->hash[j] & mask;
            while (key_len[i] != 0)
            {
                i = (i + 1) & mask;
            }

            if (key_ptr != NULL) key_ptr[i] = t->key_ptr[j];
            if (key_start != NULL) key_start[i] = t->key_start[j];
            key_len[i] = t->key_len[j];
            hash[i] = t->hash[j];
            count[i] = t->count[j];
        }
    }

    tracked_free(t->key_ptr);
    tracked_free(t->key_start);
    tracked_free(t->key_len);
    tracked_free(t->hash);
    tracked_free(t->count);
    t->key_ptr = key_ptr;
    t->key_start = key_start;
    t->key_len = key_len;
    t->hash = hash;
    t->count = count;
    t->cap = cap;
}

// Adds `amount` to the word `word` (length `len`, hash `h`). For a new key, `owned` (builtin only)
// is taken over if non-NULL; otherwise a copy is made (builtin) or `start` is stored (openaddressing).
static void table_add(table *t, const char *word, int32_t start, int32_t len, uint32_t h, int32_t amount, char *owned)
{
    size_t mask = t->cap - 1, i = h & mask;
    while (t->key_len[i] != 0)
    {
        if (t->hash[i] == h && t->key_len[i] == len && memcmp(table_key(t, i), word, (size_t)len) == 0)
        {
            t->count[i] += amount;
            tracked_free(owned);
            return;
        }

        i = (i + 1) & mask;
    }

    if (t->size * 2 > t->cap)
    {
        table_grow(t);
        mask = t->cap - 1;
        i = h & mask;
        while (t->key_len[i] != 0)
        {
            i = (i + 1) & mask;
        }
    }

    if (t->key_ptr != NULL)
    {
        if (owned == NULL)
        {
            owned = tracked_malloc((size_t)len + 1); // strdup of the word
            memcpy(owned, word, (size_t)len);
            owned[len] = '\0';
        }

        t->key_ptr[i] = owned;
    }
    else
    {
        t->key_start[i] = start;
    }

    t->key_len[i] = len;
    t->hash[i] = h;
    t->count[i] = amount;
    t->size++;
}

// ---------------------------------------------------------------------------
// Strategies
// ---------------------------------------------------------------------------

// <strategy:builtin>
// C has no standard hash map. The typical C approach: tokenize the text on spaces, and keep one
// strdup'ed, zero-terminated copy of every distinct word in a hand-written hash table (the same
// FNV-1a / linear-probing table as `openaddressing`, but with allocated keys compared by bytes).
NOINLINE void countBuiltin(const char *text, size_t start, size_t end, table *out)
{
    table_init(out, NULL);
    size_t i = start;
    while (i < end)
    {
        while (i < end && text[i] == ' ') i++;
        size_t word_start = i;
        while (i < end && text[i] != ' ') i++;
        if (i > word_start)
        {
            int32_t len = (int32_t)(i - word_start);
            uint32_t h = 2166136261u;
            for (size_t b = word_start; b < i; b++)
            {
                h ^= (unsigned char)text[b];
                h *= 16777619u;
            }

            table_add(out, text + word_start, 0, len, h, 1, NULL);
        }
    }
}
// </strategy:builtin>

// <strategy:openaddressing>
// The same hand-written hash table in every language: FNV-1a hash, power-of-two capacity, linear
// probing, load factor 0.5, parallel arrays. Zero-copy: keys are (start, length) into the text bytes.
NOINLINE void countOpenAddressing(const char *text, size_t start, size_t end, table *out)
{
    table_init(out, text);
    size_t i = start;
    while (i < end)
    {
        while (i < end && text[i] == ' ') i++;
        size_t word_start = i;
        uint32_t h = 2166136261u;
        while (i < end && text[i] != ' ')
        {
            h ^= (unsigned char)text[i];
            h *= 16777619u;
            i++;
        }

        if (i > word_start)
        {
            table_add(out, text + word_start, (int32_t)word_start, (int32_t)(i - word_start), h, 1, NULL);
        }
    }
}
// </strategy:openaddressing>

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

typedef struct
{
    const char *text;
    size_t start, end;
    int builtin;
    table result;
} task;

static void *count_task(void *arg)
{
    task *t = arg;
    if (t->builtin)
    {
        countBuiltin(t->text, t->start, t->end, &t->result);
    }
    else
    {
        countOpenAddressing(t->text, t->start, t->end, &t->result);
    }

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

typedef struct
{
    int32_t count;
    int32_t slot;
} entry;

// Sort by count descending (the standard library sort; ties in any order).
static int compare_entries(const void *a, const void *b)
{
    int32_t x = ((const entry *)a)->count, y = ((const entry *)b)->count;
    return (y > x) - (y < x);
}

typedef struct
{
    uint64_t distinct, total, top[10];
} summary;

static summary measured(const text_buffer *text, uint64_t threads, int builtin, int report)
{
    uint64_t total_steps = threads + 1;
    progress(report, 0, total_steps);

    task *tasks = tracked_calloc(threads, sizeof(task));
    for (uint64_t t = 0; t < threads; t++)
    {
        tasks[t].text = text->data;
        tasks[t].builtin = builtin;
    }

    // Chunk boundaries at word boundaries: nominal start len*t/T, moved to just after the next space.
    size_t previous = 0;
    for (uint64_t t = 0; t < threads; t++)
    {
        size_t start = 0;
        if (t > 0)
        {
            start = (size_t)((uint64_t)text->length * t / threads);
            while (start < text->length && text->data[start] != ' ') start++;
            if (start < text->length) start++;
            if (start < previous) start = previous;
        }

        tasks[t].start = start;
        if (t > 0) tasks[t - 1].end = start;
        previous = start;
    }

    tasks[threads - 1].end = text->length;

    if (threads == 1)
    {
        count_task(&tasks[0]);
    }
    else
    {
        pthread_t *handles = tracked_malloc(sizeof(pthread_t) * threads);
        for (uint64_t t = 0; t < threads; t++)
        {
            if (pthread_create(&handles[t], NULL, count_task, &tasks[t]) != 0)
            {
                fprintf(stderr, "ERROR could not start thread\n");
                exit(3);
            }
        }

        for (uint64_t t = 0; t < threads; t++)
        {
            pthread_join(handles[t], NULL);
        }

        tracked_free(handles);
    }

    progress(report, threads, total_steps);

    // Merge tables 1..T-1 into table 0 (builtin: the key copies change owner, no new copy).
    table *merged = &tasks[0].result;
    for (uint64_t t = 1; t < threads; t++)
    {
        table *src = &tasks[t].result;
        for (size_t j = 0; j < src->cap; j++)
        {
            if (src->key_len[j] != 0)
            {
                const char *word = table_key(src, j);
                char *owned = NULL;
                if (src->key_ptr != NULL)
                {
                    owned = src->key_ptr[j]; // ownership moves to the merged table (or is freed if the key exists)
                    src->key_ptr[j] = NULL;
                }

                table_add(merged, word, src->key_start != NULL ? src->key_start[j] : 0, src->key_len[j], src->hash[j],
                          src->count[j], owned);
            }
        }

        table_free(src);
    }

    // Top 10: all entries sorted by count, descending.
    entry *entries = tracked_malloc(sizeof(entry) * (merged->size + 1));
    size_t n = 0;
    for (size_t j = 0; j < merged->cap; j++)
    {
        if (merged->key_len[j] != 0)
        {
            entries[n].count = merged->count[j];
            entries[n].slot = (int32_t)j;
            n++;
        }
    }

    qsort(entries, n, sizeof(entry), compare_entries);
    summary s = {0};
    s.distinct = n;
    for (size_t r = 0; r < n; r++)
    {
        s.total += (uint64_t)entries[r].count;
        if (r < 10) s.top[r] = (uint64_t)entries[r].count;
    }

    tracked_free(entries);
    table_free(merged);
    tracked_free(tasks);
    progress(report, total_steps, total_steps);
    return s;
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

// One complete cycle: generate the text, count (timed), verify, release everything.
typedef struct
{
    uint64_t elapsed_ns, cpu_ns, checksum;
    int valid;
} outcome;

static outcome run_cycle(uint64_t words, uint32_t vocabulary, uint32_t seed, uint64_t threads, int builtin, int report)
{
    text_buffer text = generate_text(words, vocabulary, seed);

    outcome out;
    uint64_t cpu_before = cpu_time_ns();
    uint64_t start = now_ns();
    summary s = measured(&text, threads, builtin, report);
    out.elapsed_ns = now_ns() - start;
    uint64_t cpu_after = cpu_time_ns();
    out.cpu_ns = cpu_after > cpu_before ? cpu_after - cpu_before : 0;

    out.valid = s.total == words && (words == 0 || s.distinct > 0);
    uint64_t weighted = 0;
    for (int r = 0; r < 10; r++)
    {
        weighted += (uint64_t)(r + 1) * s.top[r];
    }

    out.checksum = s.distinct * 100000000ULL + weighted;
    tracked_free(text.data);
    return out;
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
    uint64_t threads = 1, words = 5000000, vocabulary = 100000, seed = 42;
    int builtin = 1;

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
            if (key_is(kv, key_length, "words"))
            {
                if (!parse_u64(value, 1, 100000000ULL, &words))
                {
                    return fail("words must be an integer between 1 and 100000000");
                }
            }
            else if (key_is(kv, key_length, "vocabulary"))
            {
                if (!parse_u64(value, 1, 10000000ULL, &vocabulary))
                {
                    return fail("vocabulary must be an integer between 1 and 10000000");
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
                if (strcmp(value, "builtin") == 0)
                {
                    builtin = 1;
                }
                else if (strcmp(value, "openaddressing") == 0)
                {
                    builtin = 0;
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
    run_cycle(20000, (uint32_t)vocabulary, (uint32_t)seed, threads, builtin, 0);

    long long heap_before = atomic_load(&g_live_bytes);
    unsigned long long allocated_before = atomic_load(&g_total_allocated);
    outcome result = run_cycle(words, (uint32_t)vocabulary, (uint32_t)seed, threads, builtin, 1);
    long long heap_after = atomic_load(&g_live_bytes);
    unsigned long long allocated_after = atomic_load(&g_total_allocated);

    char runtime[512];
    json_escape(COMPILER_ID, runtime, sizeof runtime);
    printf("RESULT {\"protocol\":1,\"language\":\"c\",\"runtime\":\"%s\",\"threads\":%" PRIu64 ",\"operations\":%" PRIu64
           ",\"checksum\":%" PRIu64 ",\"valid\":%s,\"elapsedNs\":%" PRIu64 ",\"cpuTimeNs\":%" PRIu64 ",\"peakMemoryBytes\":%" PRIu64
           "%s}\n",
           runtime, threads, words, result.checksum, result.valid ? "true" : "false", result.elapsed_ns, result.cpu_ns,
           peak_memory_bytes(), upt_memory_json(heap_before, heap_after, allocated_after - allocated_before));
    fflush(stdout);
    return 0;
}
