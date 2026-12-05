// Your test — C++.
//
// work is called once per thread: single-threaded => thread = 0, threads = 1.
// Multi-threaded => every thread t (0 .. threads-1) calls work(n, t, threads) at the same time,
// so split the work by thread. The values you return are added together into the run's checksum:
// if every language returns the same total, the report confirms they did the same work.
// Only the time spent inside work is measured. Every new/delete (also inside std containers)
// is counted, so the report shows your allocations and leaks.

#include "user.h"

extern "C" std::int64_t work(std::int64_t n, int thread, int threads)
{
    // Example: sum (i * i) % 1000 over this thread's share of 0 .. n-1.
    std::int64_t from = n * thread / threads;
    std::int64_t to = n * (thread + 1) / threads;
    std::int64_t sum = 0;
    for (std::int64_t i = from; i < to; i++)
    {
        std::int64_t r = i % 1000;
        sum += r * r % 1000;
    }

    return sum;
}
