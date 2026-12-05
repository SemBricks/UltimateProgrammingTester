// Interface between the harness (harness.c) and your code (user.c). Do not edit.
#ifndef UPT_USER_H
#define UPT_USER_H

#include <stddef.h>
#include <stdint.h>

// Your function: see user.c.
int64_t work(int64_t n, int thread, int threads);

// Optional: allocate through these instead of malloc/free so the report can measure
// your memory use and detect leaks (C has no garbage collector to ask).
void *test_malloc(size_t size);
void test_free(void *ptr);

#endif
