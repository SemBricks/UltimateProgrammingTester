// Binary trees benchmark — Node.js implementation (CommonJS, no dependencies). See ../SPEC.md.
// Keep compatible with Node.js 18+ so every selectable version can run it.
//
// Multi-threaded runs use a pool of T worker_threads that is started (and warmed up) BEFORE the timer:
// starting a Node worker costs tens of milliseconds (a whole new V8 isolate), which would otherwise dominate.
// The stretch and long-lived trees are built on the main thread; for every depth level each worker builds its
// share of the short-lived trees in its own isolate (own heap and garbage collector) and sends back only its sum.
'use strict';

const { Worker, isMainThread, parentPort } = require('node:worker_threads');
const { PerformanceObserver } = require('node:perf_hooks');

const MIN_DEPTH = 4;

// <strategy:heap>
// One normal heap object per node: every tree is millions of small objects for the allocator
// and garbage collector. Discarding a tree = dropping the last reference to its root.
class Node {
  constructor(left, right) {
    this.left = left;
    this.right = right;
  }
}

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

function bottomUpTree(depth) {
  return depth > 0 ? new Node(bottomUpTree(depth - 1), bottomUpTree(depth - 1)) : new Node(null, null);
}

function check(node) {
  return node.left === null ? 1 : 1 + check(node.left) + check(node.right);
}
// </strategy:heap>

// <strategy:arena>
// No per-node allocation: nodes live in two Int32Arrays (index -1 = no child) owned by one thread.
// Discarding a tree = resetting next to 0.
class Arena {
  constructor(depth) {
    const size = 2 ** (depth + 1) - 1;
    this.depth = depth;
    this.left = new Int32Array(size);
    this.right = new Int32Array(size);
    this.next = 0;
  }
}

function bottomUpTreeArena(arena, depth) {
  const index = arena.next++;
  if (depth > 0) {
    arena.left[index] = bottomUpTreeArena(arena, depth - 1);
    arena.right[index] = bottomUpTreeArena(arena, depth - 1);
  } else {
    arena.left[index] = -1;
    arena.right[index] = -1;
  }
  return index;
}

function checkArena(arena, index) {
  const left = arena.left[index];
  return left < 0 ? 1 : 1 + checkArena(arena, left) + checkArena(arena, arena.right[index]);
}
// </strategy:arena>

const STRATEGIES = ['heap', 'arena'];

function parseArgs(argv) {
  const o = { threads: 1, depth: 18, strategy: 'heap' };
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
      if (key === 'depth') o.depth = integer(value, 'depth', 6, 22);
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

/** Independent formula: total number of nodes the algorithm builds for depth parameter n. */
function expectedNodes(n) {
  const maxDepth = Math.max(MIN_DEPTH + 2, n);
  const nodes = (d) => 2 ** (d + 1) - 1;
  let total = nodes(maxDepth + 1) + nodes(maxDepth);
  for (let d = MIN_DEPTH; d <= maxDepth; d += 2) total += 2 ** (maxDepth - d + MIN_DEPTH) * nodes(d);
  return total;
}

// ------------------------------------------------------------------ measured section

// The arena this thread reuses for every short-lived tree (allocated once, inside the measured section).
let threadArena = null;

/** Builds and checks trees iterations [from, to) of one depth level; returns the sum of the checks. */
function runLevel(job) {
  let sum = 0;
  if (job.strategy === 'heap') {
    for (let i = job.from; i < job.to; i++) sum += check(bottomUpTree(job.depth));
  } else {
    if (threadArena === null || threadArena.depth < job.maxDepth) threadArena = new Arena(job.maxDepth);
    const a = threadArena;
    for (let i = job.from; i < job.to; i++) {
      a.next = 0;
      sum += checkArena(a, bottomUpTreeArena(a, job.depth));
    }
  }
  return sum;
}

/** Stretch tree, long-lived tree, all depth levels (in parallel), long-lived check. Returns the sum of all checks. */
async function run(n, threads, strategy, pool, report) {
  const maxDepth = Math.max(MIN_DEPTH + 2, n);
  const total = 3 + (maxDepth - MIN_DEPTH) / 2 + 1;
  let done = 0;
  const step = () => {
    if (report) process.stdout.write('PROGRESS ' + done + ' ' + total + '\n');
    done++;
  };
  step();
  threadArena = null;

  let checksum = 0;
  let longLived;
  let longLivedRoot = -1;
  if (strategy === 'heap') {
    checksum += check(bottomUpTree(maxDepth + 1));
    step();
    longLived = bottomUpTree(maxDepth);
  } else {
    const stretch = new Arena(maxDepth + 1);
    checksum += checkArena(stretch, bottomUpTreeArena(stretch, maxDepth + 1));
    step();
    longLived = new Arena(maxDepth);
    longLivedRoot = bottomUpTreeArena(longLived, maxDepth);
  }
  step();

  for (let d = MIN_DEPTH; d <= maxDepth; d += 2) {
    const iterations = 2 ** (maxDepth - d + MIN_DEPTH);
    const jobs = [];
    for (let t = 0; t < threads; t++) {
      jobs.push({
        kind: 'level', strategy, maxDepth, depth: d,
        from: Math.floor((iterations * t) / threads), to: Math.floor((iterations * (t + 1)) / threads),
      });
    }
    const sums = threads === 1 ? [runLevel(jobs[0])] : await pool.run(jobs);
    for (const s of sums) checksum += s;
    step();
  }

  checksum += strategy === 'heap' ? check(longLived) : checkArena(longLived, longLivedRoot);
  longLived = null;
  threadArena = null;
  step();
  return checksum;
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

  /** Releases each worker's arena and forces a full collection in every worker. */
  gc() {
    return this.run(this.workers.map(() => ({ kind: 'gc' })));
  }

  close() {
    return Promise.all(this.workers.map((w) => w.terminate()));
  }
}

// Main-isolate heap plus memory outside the JS heap (e.g. ArrayBuffers), after full GCs.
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

const tick = () => new Promise((resolve) => setImmediate(resolve));

async function main() {
  const o = parseArgs(process.argv.slice(2));
  process.stdout.write('READY\n');

  const gcMain = createGcCounter();
  const pool = o.threads > 1 ? new Pool(o.threads) : null;
  if (pool) await pool.ready();

  // Warm-up: the whole algorithm with depth 6 (same strategy and thread count), twice, so the JIT has
  // compiled the tree code in every worker before the measurement.
  for (let round = 0; round < 2; round++) {
    await run(6, o.threads, o.strategy, pool, false);
  }
  if (pool) await pool.gc();

  const heapBefore = heapUsed();

  await tick();
  gcMain.flush();
  const gcBefore = { count: gcMain.count, durationMs: gcMain.durationMs };
  const gcWorkersBefore = pool ? await pool.gcStats() : { count: 0, durationMs: 0 };

  const cpuBefore = cpuTimeNs();
  const start = process.hrtime.bigint();
  const checksum = await run(o.depth, o.threads, o.strategy, pool, true);
  const elapsedNs = process.hrtime.bigint() - start;
  const cpuAfter = cpuTimeNs();

  await tick(); // let buffered 'gc' performance entries be delivered
  gcMain.flush();
  const gcWorkersAfter = pool ? await pool.gcStats() : { count: 0, durationMs: 0 };
  const gcCount = gcMain.count - gcBefore.count + gcWorkersAfter.count - gcWorkersBefore.count;
  const gcPauseNs = Math.round((gcMain.durationMs - gcBefore.durationMs + gcWorkersAfter.durationMs - gcWorkersBefore.durationMs) * 1e6);

  if (pool) await pool.gc();
  const heapAfter = heapUsed();
  if (pool) await pool.close();

  const peakMemoryBytes = peakRssBytes();
  const runtime = 'Node.js ' + process.version + ' (V8 ' + process.versions.v8 + ')';

  process.stdout.write(
    'RESULT {"protocol":1,"language":"node","runtime":' + JSON.stringify(runtime) +
      ',"threads":' + o.threads +
      ',"operations":' + checksum +
      ',"checksum":' + checksum +
      ',"valid":' + (checksum === expectedNodes(o.depth)) +
      ',"elapsedNs":' + elapsedNs +
      ',"cpuTimeNs":' + (cpuAfter - cpuBefore) +
      ',"gcCount":' + gcCount +
      ',"gcPauseNs":' + gcPauseNs +
      ',"peakMemoryBytes":' + peakMemoryBytes +
      ',"heapBeforeBytes":' + heapBefore +
      ',"heapAfterBytes":' + heapAfter +
      ',"leakedBytes":' + (heapAfter - heapBefore) +
      '}\n');
}

// Entry point (at the end so every class and function above is initialised).
if (!isMainThread) {
  const gcWorker = createGcCounter();
  parentPort.on('message', async (message) => {
    if (message.kind === 'gc') {
      threadArena = null;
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
      parentPort.postMessage(runLevel(message));
    }
  });
} else {
  main().catch((error) => {
    process.stderr.write('ERROR ' + (error && error.message ? error.message : String(error)) + '\n');
    process.exitCode = 2;
  });
}
