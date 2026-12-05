// Your test — Rust.
//
// `work` is called once per thread: single-threaded => thread = 0, threads = 1.
// Multi-threaded => every thread t (0 .. threads-1) calls work(n, t, threads) at the same time,
// so split the work by thread. The values you return are added together into the run's checksum:
// if every language returns the same total, the report confirms they did the same work.
// Only the time spent inside `work` is measured.

#[inline(never)]
pub fn work(n: i64, thread: i64, threads: i64) -> i64 {
    // Example: sum (i * i) % 1000 over this thread's share of 0 .. n-1.
    let from = n * thread / threads;
    let to = n * (thread + 1) / threads;
    let mut sum: i64 = 0;
    for i in from..to {
        let r = i % 1000;
        sum += r * r % 1000;
    }
    sum
}
