// Your test — Java.
//
// work is called once per thread: single-threaded => thread = 0, threads = 1.
// Multi-threaded => every thread t (0 .. threads-1) calls work(n, t, threads) at the same time,
// so split the work by thread. The values you return are added together into the run's checksum:
// if every language returns the same total, the report confirms they did the same work.
// Only the time spent inside work is measured.

public final class UserCode {
    private UserCode() {
    }

    public static long work(long n, int thread, int threads) {
        // Example: sum (i * i) % 1000 over this thread's share of 0 .. n-1.
        long from = n * thread / threads;
        long to = n * (thread + 1) / threads;
        long sum = 0;
        for (long i = from; i < to; i++) {
            long r = i % 1000;
            sum += r * r % 1000;
        }
        return sum;
    }
}
