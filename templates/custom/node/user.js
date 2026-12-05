'use strict';
// Your test — Node.js.
//
// work is called once per thread: single-threaded => thread = 0, threads = 1.
// Multi-threaded => every thread t (0 .. threads-1) calls work(n, t, threads) at the same time
// (each in its own worker), so split the work by thread. The values you return are added together
// into the run's checksum: if every language returns the same total, the report confirms they did
// the same work. Only the time spent inside work is measured.
// Return a Number (exact up to 2^53) or a BigInt.

function work(n, thread, threads) {
  // Example: sum (i * i) % 1000 over this thread's share of 0 .. n-1.
  const from = Math.floor((n * thread) / threads);
  const to = Math.floor((n * (thread + 1)) / threads);
  let sum = 0;
  for (let i = from; i < to; i++) {
    const r = i % 1000;
    sum += (r * r) % 1000;
  }
  return sum;
}

module.exports.work = work;
