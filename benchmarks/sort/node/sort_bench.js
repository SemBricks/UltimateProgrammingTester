// Sort benchmark — Node.js implementation (CommonJS, no dependencies). See ../SPEC.md.
// Keep compatible with Node.js 18+ so every selectable version can run it.
//
// The numbers live in SharedArrayBuffers so worker_threads can sort them in place. Multi-threaded
// runs use a pool of T workers that is started (and warmed up) BEFORE the timer: starting a Node
// worker costs tens of milliseconds (a whole new V8 isolate), which would otherwise dominate.
'use strict';

const { Worker, isMainThread, parentPort } = require('node:worker_threads');

// Garbage-collector activity (see benchmarks/README.md). A PerformanceObserver only sees the
// collections of its own isolate, so the main thread and every worker track their own and the
// workers report theirs together with their result. GC entries are delivered asynchronously:
// snapshot() waits one event-loop turn and drains pending entries so nothing is missed.
const { PerformanceObserver } = require('node:perf_hooks');

// Peak resident memory of this process. On Linux VmHWM is used: VmHWM is this program's own peak. On Linux maxRSS also keeps the parent's peak from before exec (e.g. the GUI), so it can be far too high.
function peakRssBytes() {
  if (process.platform === 'linux') {
    try {
      const match = /^VmHWM:\s*(\d+)\s*kB/m.exec(require('node:fs').readFileSync('/proc/self/status', 'utf8'));
      if (match) return Number(match[1]) * 1024;
    } catch {
      // fall back to maxRSS below
    }
  }
  return process.resourceUsage().maxRSS * 1024; // maxRSS is in kilobytes
}

function createGcTracker() {
  let count = 0;
  let durationMs = 0;
  const add = (entries) => {
    for (const entry of entries) {
      count++;
      durationMs += entry.duration;
    }
  };
  const observer = new PerformanceObserver((list) => add(list.getEntries()));
  observer.observe({ entryTypes: ['gc'] });
  const current = () => ({ count, pauseNs: Math.round(durationMs * 1e6) });
  return {
    current,
    async snapshot() {
      await new Promise((resolve) => setImmediate(resolve));
      if (typeof observer.takeRecords === 'function') add(observer.takeRecords());
      return current();
    },
  };
}

const gcTracker = createGcTracker();
// GC activity reported by workers for the measured section (reset right before the timer).
const workerGc = { count: 0, pauseNs: 0 };
function addWorkerGc(message) {
  if (message && typeof message.gcCount === 'number') {
    workerGc.count += message.gcCount;
    workerGc.pauseNs += message.gcPauseNs;
  }
}

// <strategy:builtin>
// The standard library sort: TypedArray.prototype.sort sorts numerically (V8's built-in sort).
function sortBuiltin(a, lo, hi) {
  a.subarray(lo, hi).sort();
}
// </strategy:builtin>

// <strategy:quicksort>
// Identical hand-written quicksort in every language (median-of-three, Hoare-style partition,
// insertion sort below 17 elements, recursion on the smaller side only).
function quickSort(a, lo, hi) {
  while (hi - lo > 16) {
    const mid = lo + ((hi - lo) >> 1);
    const x = a[lo];
    const y = a[mid];
    const z = a[hi - 1];
    const pivot = Math.max(Math.min(x, y), Math.min(Math.max(x, y), z));
    let i = lo;
    let j = hi - 1;
    while (i <= j) {
      while (a[i] < pivot) i++;
      while (a[j] > pivot) j--;
      if (i <= j) {
        const t = a[i];
        a[i] = a[j];
        a[j] = t;
        i++;
        j--;
      }
    }
    if (j + 1 - lo < hi - i) {
      quickSort(a, lo, j + 1);
      lo = i;
    } else {
      quickSort(a, i, hi);
      hi = j + 1;
    }
  }
  for (let i = lo + 1; i < hi; i++) {
    const v = a[i];
    let k = i - 1;
    while (k >= lo && a[k] > v) {
      a[k + 1] = a[k];
      k--;
    }
    a[k + 1] = v;
  }
}
// </strategy:quicksort>

// <strategy:mergesort>
// Bottom-up merge sort: insertion-sort blocks of 32, then merge runs of doubling width
// between the array and a scratch buffer (allocated here: part of the algorithm's cost).
function mergeSort(a, lo, hi) {
  const len = hi - lo;
  if (len < 2) return;
  for (let s = lo; s < hi; s += 32) {
    const e = Math.min(s + 32, hi);
    for (let i = s + 1; i < e; i++) {
      const v = a[i];
      let k = i - 1;
      while (k >= s && a[k] > v) {
        a[k + 1] = a[k];
        k--;
      }
      a[k + 1] = v;
    }
  }
  const tmp = new Int32Array(len);
  let src = a.subarray(lo, hi);
  let dst = tmp;
  for (let width = 32; width < len; width *= 2) {
    for (let left = 0; left < len; left += 2 * width) {
      const mid = Math.min(left + width, len);
      const right = Math.min(left + 2 * width, len);
      let i = left;
      let j = mid;
      let k = left;
      while (i < mid && j < right) {
        dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
      }
      while (i < mid) dst[k++] = src[i++];
      while (j < right) dst[k++] = src[j++];
    }
    const t = src;
    src = dst;
    dst = t;
  }
  if (src === tmp) a.set(tmp, lo);
}
// </strategy:mergesort>

// <strategy:radixsort>
// LSD radix sort: 4 passes over the bytes of each (non-negative 31-bit) value, counting
// and scattering into a scratch buffer — no comparisons at all.
function radixSort(a, lo, hi) {
  const len = hi - lo;
  let src = a.subarray(lo, hi);
  let dst = new Int32Array(len);
  const count = new Int32Array(256);
  for (let shift = 0; shift < 32; shift += 8) {
    count.fill(0);
    for (let i = 0; i < len; i++) count[(src[i] >> shift) & 255]++;
    let sum = 0;
    for (let b = 0; b < 256; b++) {
      const c = count[b];
      count[b] = sum;
      sum += c;
    }
    for (let i = 0; i < len; i++) {
      const v = src[i];
      dst[count[(v >> shift) & 255]++] = v;
    }
    const t = src;
    src = dst;
    dst = t;
  }
}
// </strategy:radixsort>

// <strategy:bubblesort>
// Bubble sort with early exit: n² comparisons — only usable for small N.
function bubbleSort(a, lo, hi) {
  for (let end = hi; end > lo + 1; end--) {
    let swapped = false;
    for (let i = lo; i < end - 1; i++) {
      if (a[i] > a[i + 1]) {
        const t = a[i];
        a[i] = a[i + 1];
        a[i + 1] = t;
        swapped = true;
      }
    }
    if (!swapped) break;
  }
}
// </strategy:bubblesort>

const ALGORITHMS = ['builtin', 'quicksort', 'mergesort', 'radixsort', 'bubblesort'];

function sortChunk(a, lo, hi, algorithm) {
  switch (algorithm) {
    case 'quicksort': quickSort(a, lo, hi); break;
    case 'mergesort': mergeSort(a, lo, hi); break;
    case 'radixsort': radixSort(a, lo, hi); break;
    case 'bubblesort': bubbleSort(a, lo, hi); break;
    default: sortBuiltin(a, lo, hi); break;
  }
}

// Two-pointer merge of src[a..b) and src[b..c) into dst[a..c); the left run wins ties.
function merge(src, a, b, c, dst) {
  let i = a;
  let j = b;
  let k = a;
  while (i < b && j < c) {
    dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
  }
  while (i < b) dst[k++] = src[i++];
  while (j < c) dst[k++] = src[j++];
}

// Runs one job on the given shared arrays (used by workers and by the main thread when T = 1).
function runJob(job, arrays) {
  if (job.kind === 'sort') {
    const a = arrays[job.target];
    sortChunk(a, job.lo, job.hi, job.algorithm);
  } else if (job.kind === 'merge') {
    merge(arrays[job.src], job.a, job.b, job.c, arrays[1 - job.src]);
  } else if (job.kind === 'copy') {
    arrays[1 - job.src].set(arrays[job.src].subarray(job.a, job.c), job.a);
  }
}

function parseArgs(argv) {
  const o = { threads: 1, n: 10000000, seed: 42, algorithm: 'builtin' };
  const integer = (text, name, min, max) => {
    if (!/^\d+$/.test(text) || Number(text) < min || Number(text) > max) {
      throw new Error(name + ' must be an integer between ' + min + ' and ' + max);
    }
    return Number(text);
  };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    const next = () => {
      if (i + 1 >= argv.length) throw new Error(arg + ' needs a value');
      return argv[++i];
    };
    if (arg === '--threads') {
      o.threads = integer(next(), 'threads', 1, 4096);
    } else if (arg === '--param') {
      const kv = next();
      const eq = kv.indexOf('=');
      if (eq <= 0) throw new Error('--param needs key=value');
      const key = kv.slice(0, eq);
      const value = kv.slice(eq + 1);
      if (key === 'n') o.n = integer(value, 'n', 1, 200000000);
      else if (key === 'seed') o.seed = integer(value, 'seed', 1, 4294967295);
      else if (key === 'algorithm') {
        if (!ALGORITHMS.includes(value)) throw new Error("unknown algorithm '" + value + "'");
        o.algorithm = value;
      } else throw new Error("unknown parameter '" + key + "'");
    } else {
      throw new Error("unknown argument '" + arg + "'");
    }
  }
  return o;
}

// xorshift32; values are 31-bit non-negative integers (identical in every language).
function generate(n, seed) {
  const a = new Int32Array(new SharedArrayBuffer(n * 4));
  let x = seed | 0;
  for (let i = 0; i < n; i++) {
    x ^= x << 13;
    x ^= x >>> 17;
    x ^= x << 5;
    a[i] = x >>> 1;
  }
  return a;
}

function sum32(a) {
  let s = 0;
  for (let i = 0; i < a.length; i++) s = (s + a[i]) >>> 0;
  return s;
}

function isSorted(a) {
  for (let i = 1; i < a.length; i++) {
    if (a[i - 1] > a[i]) return false;
  }
  return true;
}

/** A fixed pool of workers; run() executes jobs in parallel, one job per worker. */
class Pool {
  constructor(size) {
    this.workers = [];
    this.online = [];
    for (let t = 0; t < size; t++) {
      const worker = new Worker(__filename);
      this.workers.push(worker);
      this.online.push(new Promise((resolve, reject) => {
        worker.once('online', resolve);
        worker.once('error', reject);
      }));
    }
  }

  ready() {
    return Promise.all(this.online);
  }

  run(jobs) {
    return Promise.all(jobs.map((job, index) => new Promise((resolve, reject) => {
      const worker = this.workers[index];
      const onError = (error) => reject(error);
      worker.once('error', onError);
      worker.once('message', (message) => {
        worker.off('error', onError);
        addWorkerGc(message);
        resolve();
      });
      worker.postMessage(job);
    })));
  }

  gc() {
    return this.run(this.workers.map(() => ({ kind: 'gc' })));
  }

  close() {
    return Promise.all(this.workers.map((w) => w.terminate()));
  }
}

/** Sorts T chunks in parallel, then merges them pairwise in parallel rounds. Returns the sorted array. */
async function sortAll(data, buffer, threads, algorithm, pool, report) {
  const n = data.length;
  const buffers = [data.buffer, buffer ? buffer.buffer : null];
  const arrays = [data, buffer];
  let bounds = [];
  for (let t = 0; t <= threads; t++) bounds.push(Math.floor((n * t) / threads));
  let rounds = 0;
  for (let runs = threads; runs > 1; runs = (runs + 1) >> 1) rounds++;
  const total = threads + rounds;
  let done = 0;
  const progress = () => {
    if (report) process.stdout.write('PROGRESS ' + done + ' ' + total + '\n');
  };
  const execute = async (jobs) => {
    if (jobs.length === 1 || !pool) {
      for (const job of jobs) runJob(job, arrays);
    } else {
      await pool.run(jobs.map((job) => Object.assign({ buffers }, job)));
    }
  };

  progress();
  const sorts = [];
  for (let t = 0; t < threads; t++) {
    sorts.push({ kind: 'sort', target: 0, lo: bounds[t], hi: bounds[t + 1], algorithm });
  }
  await execute(sorts);
  done += threads;
  progress();

  let src = 0;
  while (bounds.length - 1 > 1) {
    const runs = bounds.length - 1;
    const newRuns = (runs + 1) >> 1;
    const newBounds = [];
    const jobs = [];
    for (let r = 0; r < newRuns; r++) {
      const a = bounds[2 * r];
      newBounds.push(a);
      if (2 * r + 1 < runs) jobs.push({ kind: 'merge', src, a, b: bounds[2 * r + 1], c: bounds[2 * r + 2] });
      else jobs.push({ kind: 'copy', src, a, c: bounds[runs] });
    }
    newBounds.push(n);
    await execute(jobs);
    bounds = newBounds;
    src = 1 - src;
    done++;
    progress();
  }
  return arrays[src];
}

// Main-isolate heap plus memory outside the JS heap (the SharedArrayBuffers), after full GCs.
function heapUsed() {
  if (typeof global.gc === 'function') {
    global.gc();
    global.gc();
  }
  const m = process.memoryUsage();
  return m.heapUsed + m.external;
}

function cpuTimeNs() {
  const usage = process.cpuUsage(); // microseconds, all threads of the process
  return BigInt(usage.user + usage.system) * 1000n;
}

async function main() {
  const o = parseArgs(process.argv.slice(2));
  process.stdout.write('READY\n');

  const pool = o.threads > 1 ? new Pool(o.threads) : null;
  if (pool) await pool.ready();

  // Warm-up with the same algorithm and thread count, so the JIT has compiled the sort code
  // in every worker before the measurement.
  for (let round = 0; round < 2; round++) {
    const w = generate(20000, o.seed);
    const wb = o.threads > 1 ? new Int32Array(new SharedArrayBuffer(w.length * 4)) : null;
    await sortAll(w, wb, o.threads, o.algorithm, pool, false);
  }
  if (pool) await pool.gc();

  const heapBefore = heapUsed();
  let data = generate(o.n, o.seed);
  const sumBefore = sum32(data);
  let buffer = o.threads > 1 ? new Int32Array(new SharedArrayBuffer(o.n * 4)) : null;

  const gcBefore = await gcTracker.snapshot();
  workerGc.count = 0;
  workerGc.pauseNs = 0;
  const cpuBefore = cpuTimeNs();
  const start = process.hrtime.bigint();
  let sorted = await sortAll(data, buffer, o.threads, o.algorithm, pool, true);
  const elapsedNs = process.hrtime.bigint() - start;
  const cpuAfter = cpuTimeNs();
  const gcAfter = await gcTracker.snapshot();

  const valid = isSorted(sorted) && sum32(sorted) === sumBefore;
  const checksum = sorted[o.n >> 1];

  data = null;
  buffer = null;
  sorted = null;
  if (pool) await pool.gc();
  const heapAfter = heapUsed();
  if (pool) await pool.close();

  const peakMemoryBytes = peakRssBytes();
  const runtime = 'Node.js ' + process.version + ' (V8 ' + process.versions.v8 + ')';

  process.stdout.write(
    'RESULT {"protocol":1,"language":"node","runtime":' + JSON.stringify(runtime) +
      ',"threads":' + o.threads +
      ',"operations":' + o.n +
      ',"checksum":' + checksum +
      ',"valid":' + valid +
      ',"elapsedNs":' + elapsedNs +
      ',"cpuTimeNs":' + (cpuAfter - cpuBefore) +
      ',"gcCount":' + (gcAfter.count - gcBefore.count + workerGc.count) +
      ',"gcPauseNs":' + (gcAfter.pauseNs - gcBefore.pauseNs + workerGc.pauseNs) +
      ',"peakMemoryBytes":' + peakMemoryBytes +
      ',"heapBeforeBytes":' + heapBefore +
      ',"heapAfterBytes":' + heapAfter +
      ',"leakedBytes":' + (heapAfter - heapBefore) +
      '}\n');
}

// Entry point (at the end so every class and function above is initialised).
if (!isMainThread) {
  parentPort.on('message', async (message) => {
    if (message.kind === 'gc') {
      if (typeof global.gc === 'function') {
        global.gc();
        global.gc();
      }
      // Drain the entries of these forced collections so they never count towards a job.
      await gcTracker.snapshot();
      parentPort.postMessage({ done: true });
    } else {
      const before = gcTracker.current();
      const arrays = message.buffers.map((b) => (b ? new Int32Array(b) : null));
      runJob(message, arrays);
      const after = await gcTracker.snapshot();
      parentPort.postMessage({ done: true, gcCount: after.count - before.count, gcPauseNs: after.pauseNs - before.pauseNs });
    }
  });
} else {
  main().catch((error) => {
    process.stderr.write('ERROR ' + (error && error.message ? error.message : String(error)) + '\n');
    process.exitCode = 2;
  });
}
