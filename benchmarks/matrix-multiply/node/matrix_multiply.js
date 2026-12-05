// Matrix multiplication benchmark — Node.js implementation (CommonJS, no dependencies). See ../SPEC.md.
// Keep compatible with Node.js 18+ so every selectable version can run it.
//
// The matrices are Float64Arrays backed by SharedArrayBuffers, so every worker reads A and B and writes its own
// rows of C in place — nothing is copied between threads. The multiplication always runs on a pool of T
// worker_threads (T = 1 → one worker) that is started and warmed up BEFORE the timer: starting a Node worker costs
// tens of milliseconds (a whole new V8 isolate). Keeping the main thread free lets it print PROGRESS every 250 ms
// from a shared row counter, like the other languages do.
'use strict';

const { Worker, isMainThread, parentPort } = require('node:worker_threads');
const { PerformanceObserver } = require('node:perf_hooks');

const BLOCK = 64;
const STRATEGIES = ['naive', 'ikj', 'blocked'];

// <strategy:naive>
// Textbook i-j-k order: the inner loop walks B column by column (stride N), so for large N
// almost every B access is a cache miss.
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

function multiplyNaive(a, b, c, n, rowStart, rowEnd, rowsDone) {
  for (let i = rowStart; i < rowEnd; i++) {
    const rowI = i * n;
    for (let j = 0; j < n; j++) {
      let sum = 0.0;
      let bIndex = j;
      for (let k = 0; k < n; k++) {
        sum += a[rowI + k] * b[bIndex];
        bIndex += n;
      }
      c[rowI + j] = sum;
    }
    Atomics.add(rowsDone, 0, 1);
  }
}
// </strategy:naive>

// <strategy:ikj>
// Same work in i-k-j order: every array is read row by row, and the inner loop is a simple
// "c[j] += a * b[j]" that the optimizing compiler turns into tight machine code.
function multiplyIkj(a, b, c, n, rowStart, rowEnd, rowsDone) {
  for (let i = rowStart; i < rowEnd; i++) {
    const rowI = i * n;
    for (let k = 0; k < n; k++) {
      const aik = a[rowI + k];
      const rowK = k * n;
      for (let j = 0; j < n; j++) {
        c[rowI + j] += aik * b[rowK + j];
      }
    }
    Atomics.add(rowsDone, 0, 1);
  }
}
// </strategy:ikj>

// <strategy:blocked>
// Tiled i-k-j with 64×64 blocks: each tile of B is reused for 64 rows while it is still in the CPU cache.
function multiplyBlocked(a, b, c, n, rowStart, rowEnd, rowsDone) {
  for (let ii = rowStart; ii < rowEnd; ii += BLOCK) {
    const iEnd = Math.min(ii + BLOCK, rowEnd);
    for (let kk = 0; kk < n; kk += BLOCK) {
      const kEnd = Math.min(kk + BLOCK, n);
      for (let jj = 0; jj < n; jj += BLOCK) {
        const jEnd = Math.min(jj + BLOCK, n);
        for (let i = ii; i < iEnd; i++) {
          const rowI = i * n;
          for (let k = kk; k < kEnd; k++) {
            const aik = a[rowI + k];
            const rowK = k * n;
            for (let j = jj; j < jEnd; j++) {
              c[rowI + j] += aik * b[rowK + j];
            }
          }
        }
      }
    }
    Atomics.add(rowsDone, 0, iEnd - ii);
  }
}
// </strategy:blocked>

function parseArgs(argv) {
  const o = { threads: 1, n: 1024, seed: 42, strategy: 'ikj' };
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
      if (key === 'n') o.n = integer(value, 'n', 1, 4096);
      else if (key === 'seed') o.seed = integer(value, 'seed', 1, 4294967295);
      else if (key === 'strategy') {
        if (!STRATEGIES.includes(value)) throw new Error("unknown strategy '" + value + "'");
        o.strategy = value;
      } else throw new Error("unknown parameter '" + key + "'");
    } else {
      throw new Error("unknown argument '" + arg + "'");
    }
  }
  return o;
}

/** A, then B, filled from xorshift32 with (next() % 17) - 8; C all zeros. All three are shared between threads. */
function generate(n, seed) {
  const size = n * n;
  const a = new Float64Array(new SharedArrayBuffer(size * 8));
  const b = new Float64Array(new SharedArrayBuffer(size * 8));
  const c = new Float64Array(new SharedArrayBuffer(size * 8));
  let x = seed >>> 0;
  for (let i = 0; i < size; i++) {
    x = (x ^ (x << 13)) >>> 0;
    x = (x ^ (x >>> 17)) >>> 0;
    x = (x ^ (x << 5)) >>> 0;
    a[i] = (x % 17) - 8;
  }
  for (let i = 0; i < size; i++) {
    x = (x ^ (x << 13)) >>> 0;
    x = (x ^ (x >>> 17)) >>> 0;
    x = (x ^ (x << 5)) >>> 0;
    b[i] = (x % 17) - 8;
  }
  return { a, b, c };
}

/**
 * checksum = Σ C[i][j] · ((i·31 + j·17) % 13 + 1) as a BigInt (exact 64-bit math);
 * valid = every value is a whole number.
 */
function verify(c, n) {
  let checksum = 0n;
  let valid = true;
  for (let i = 0; i < n; i++) {
    const row = i * n;
    let rowSum = 0; // |rowSum| <= N * 64 * N * 13 < 2^53 for N <= 4096, so a Number is exact per row
    for (let j = 0; j < n; j++) {
      const v = c[row + j];
      if (!Number.isInteger(v)) valid = false;
      rowSum += v * (((i * 31 + j * 17) % 13) + 1);
    }
    checksum += BigInt(rowSum);
  }
  return { checksum, valid };
}

// ------------------------------------------------------------------ worker side

/** Computes rows [rowStart, rowEnd) of C with the requested strategy (runs inside a worker). */
function runRows(job) {
  const a = new Float64Array(job.a);
  const b = new Float64Array(job.b);
  const c = new Float64Array(job.c);
  const rowsDone = new Int32Array(job.rowsDone);
  if (job.strategy === 'naive') multiplyNaive(a, b, c, job.n, job.rowStart, job.rowEnd, rowsDone);
  else if (job.strategy === 'ikj') multiplyIkj(a, b, c, job.n, job.rowStart, job.rowEnd, rowsDone);
  else multiplyBlocked(a, b, c, job.n, job.rowStart, job.rowEnd, rowsDone);
  return 0;
}

// ------------------------------------------------------------------ measured section

/** Worker t computes rows [N·t/T, N·(t+1)/T); the main thread prints PROGRESS every 250 ms meanwhile. */
async function multiply(m, n, threads, strategy, pool, report) {
  const rowsDoneBuffer = new SharedArrayBuffer(4);
  const rowsDone = new Int32Array(rowsDoneBuffer);
  const jobs = [];
  for (let t = 0; t < threads; t++) {
    jobs.push({
      kind: 'multiply', strategy, n,
      a: m.a.buffer, b: m.b.buffer, c: m.c.buffer, rowsDone: rowsDoneBuffer,
      rowStart: Math.floor((n * t) / threads), rowEnd: Math.floor((n * (t + 1)) / threads),
    });
  }
  if (report) process.stdout.write('PROGRESS 0 ' + n + '\n');
  const timer = report
    ? setInterval(() => process.stdout.write('PROGRESS ' + Atomics.load(rowsDone, 0) + ' ' + n + '\n'), 250)
    : null;
  try {
    await pool.run(jobs);
  } finally {
    if (timer !== null) clearInterval(timer);
  }
  if (report) process.stdout.write('PROGRESS ' + n + ' ' + n + '\n');
}

// ------------------------------------------------------------------ garbage-collector statistics

/** Counts V8 garbage collections of this isolate (PerformanceObserver 'gc' entries). */
function createGcCounter() {
  const stats = { count: 0, durationMs: 0 };
  const observer = new PerformanceObserver((list) => {
    for (const entry of list.getEntries()) {
      stats.count++;
      stats.durationMs += entry.duration;
    }
  });
  observer.observe({ entryTypes: ['gc'] });
  stats.flush = () => {
    if (typeof observer.takeRecords === 'function') {
      for (const entry of observer.takeRecords()) {
        stats.count++;
        stats.durationMs += entry.duration;
      }
    }
  };
  return stats;
}

/** A fixed pool of workers; run() executes jobs in parallel, one job per worker, and returns their results. */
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
      worker.once('message', (result) => {
        worker.off('error', onError);
        resolve(result);
      });
      worker.postMessage(job);
    })));
  }

  /** Total {count, durationMs} of garbage collections in all workers so far. */
  async gcStats() {
    const all = await this.run(this.workers.map(() => ({ kind: 'gcstats' })));
    return all.reduce((s, r) => ({ count: s.count + r.count, durationMs: s.durationMs + r.durationMs }), { count: 0, durationMs: 0 });
  }

  /** Forces a full collection in every worker (drops their views on the shared matrices). */
  gc() {
    return this.run(this.workers.map(() => ({ kind: 'gc' })));
  }

  close() {
    return Promise.all(this.workers.map((w) => w.terminate()));
  }
}

// Main-isolate heap plus memory outside the JS heap (e.g. SharedArrayBuffers), after full GCs.
function heapUsed() {
  if (typeof global.gc === 'function') {
    global.gc();
    global.gc();
  }
  const mem = process.memoryUsage();
  return mem.heapUsed + mem.external;
}

function cpuTimeNs() {
  const usage = process.cpuUsage(); // microseconds, all threads of the process
  return BigInt(usage.user + usage.system) * 1000n;
}

const tick = () => new Promise((resolve) => setImmediate(resolve));

/** Allocates the matrices (after the baseline), runs the timed multiplication and verifies. */
async function measure(o, pool, gcMain) {
  const m = generate(o.n, o.seed);

  await tick();
  gcMain.flush();
  const gcBefore = { count: gcMain.count, durationMs: gcMain.durationMs };
  const gcWorkersBefore = await pool.gcStats();

  const cpuBefore = cpuTimeNs();
  const start = process.hrtime.bigint();
  await multiply(m, o.n, o.threads, o.strategy, pool, true);
  const elapsedNs = process.hrtime.bigint() - start;
  const cpuAfter = cpuTimeNs();

  await tick(); // let buffered 'gc' performance entries be delivered
  gcMain.flush();
  const gcWorkersAfter = await pool.gcStats();
  const gcCount = gcMain.count - gcBefore.count + gcWorkersAfter.count - gcWorkersBefore.count;
  const gcPauseNs = Math.round((gcMain.durationMs - gcBefore.durationMs + gcWorkersAfter.durationMs - gcWorkersBefore.durationMs) * 1e6);

  const { checksum, valid } = verify(m.c, o.n);
  return { checksum, valid, elapsedNs, cpuNs: cpuAfter - cpuBefore, gcCount, gcPauseNs };
}

async function main() {
  const o = parseArgs(process.argv.slice(2));
  process.stdout.write('READY\n');

  const gcMain = createGcCounter();
  const pool = new Pool(o.threads);
  await pool.ready();

  // Warm-up: a 64×64 multiplication with the same strategy and thread count, twice, so every worker's JIT
  // has seen the hot loop before the measurement.
  for (let round = 0; round < 2; round++) {
    await multiply(generate(64, o.seed), 64, o.threads, o.strategy, pool, false);
  }
  await pool.gc();

  const heapBefore = heapUsed();
  const r = await measure(o, pool, gcMain);
  await pool.gc();
  const heapAfter = heapUsed();
  await pool.close();

  const peakMemoryBytes = peakRssBytes();
  const runtime = 'Node.js ' + process.version + ' (V8 ' + process.versions.v8 + ')';
  const n = BigInt(o.n);

  process.stdout.write(
    'RESULT {"protocol":1,"language":"node","runtime":' + JSON.stringify(runtime) +
      ',"threads":' + o.threads +
      ',"operations":' + (n * n * n) +
      ',"checksum":' + r.checksum +
      ',"valid":' + r.valid +
      ',"elapsedNs":' + r.elapsedNs +
      ',"cpuTimeNs":' + r.cpuNs +
      ',"gcCount":' + r.gcCount +
      ',"gcPauseNs":' + r.gcPauseNs +
      ',"peakMemoryBytes":' + peakMemoryBytes +
      ',"heapBeforeBytes":' + heapBefore +
      ',"heapAfterBytes":' + heapAfter +
      ',"leakedBytes":' + (heapAfter - heapBefore) +
      '}\n');
}

// Entry point (at the end so every function above is initialised).
if (!isMainThread) {
  const gcWorker = createGcCounter();
  parentPort.on('message', async (message) => {
    if (message.kind === 'gc') {
      if (typeof global.gc === 'function') {
        global.gc();
        global.gc();
      }
      parentPort.postMessage('done');
    } else if (message.kind === 'gcstats') {
      await tick();
      gcWorker.flush();
      parentPort.postMessage({ count: gcWorker.count, durationMs: gcWorker.durationMs });
    } else {
      parentPort.postMessage(runRows(message));
    }
  });
} else {
  main().catch((error) => {
    process.stderr.write('ERROR ' + (error && error.message ? error.message : String(error)) + '\n');
    process.exitCode = 2;
  });
}
