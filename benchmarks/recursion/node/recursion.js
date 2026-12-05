// Recursion benchmark — Node.js implementation (CommonJS, no dependencies). See ../SPEC.md.
// Keep compatible with Node.js 18+ so every selectable version can run it.
//
// Every computation runs on a pool of T worker_threads (T = 1 → one worker) created with
// resourceLimits.stackSizeMb = 256, so deep recursion (A(3, 12) nests ~32,766 calls) never hits the small default
// stack. The pool is started and warmed up BEFORE the timer: starting a Node worker costs tens of milliseconds (a
// whole new V8 isolate). The main thread stays free and prints PROGRESS every 250 ms from a shared counter.
// Values are JavaScript numbers: fib(45) = 1,134,903,170 and every checksum (≤ 1024 · fib(45)) stay far below 2^53,
// so all arithmetic is exact (V8 even keeps fib values as small integers).
'use strict';

const { Worker, isMainThread, parentPort } = require('node:worker_threads');
const { PerformanceObserver } = require('node:perf_hooks');

const STACK_SIZE_MB = 256;
const STRATEGIES = ['fibonacci', 'ackermann', 'explicitstack'];

// Ackermann call counts for A(3, m), m = 0..12 (see ../reference/reference.py, c3).
const ACKERMANN_CALLS = [
  15, 106, 541, 2432, 10307, 42438, 172233, 693964, 2785999, 11164370, 44698325, 178875096, 715664091,
];

// <strategy:fibonacci>
// Naive recursive Fibonacci: millions of tiny calls, measuring the cost of a function call.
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

function fib(k) {
  return k < 2 ? k : fib(k - 1) + fib(k - 2);
}
// </strategy:fibonacci>

// <strategy:ackermann>
// The Ackermann function, called as ack(3, m): very deep recursion (A(3, 12) nests ~32,766 calls).
function ack(m, n) {
  return m === 0 ? n + 1
    : n === 0 ? ack(m - 1, 1)
      : ack(m - 1, ack(m, n - 1));
}
// </strategy:ackermann>

// <strategy:explicitstack>
// The same Fibonacci tree walked with a manual stack instead of recursive calls.
function fibStack(n) {
  const stack = new Int32Array(n + 2);
  let top = 0;
  stack[top++] = n;
  let sum = 0;
  while (top > 0) {
    const k = stack[--top];
    if (k < 2) {
      sum += k;
    } else {
      stack[top++] = k - 1;
      stack[top++] = k - 2;
    }
  }
  return sum;
}
// </strategy:explicitstack>

function parseArgs(argv) {
  const o = { threads: 1, fib: 32, ackermann: 9, repeat: 16, strategy: 'fibonacci' };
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
      if (key === 'fib') o.fib = integer(value, 'fib', 1, 45);
      else if (key === 'ackermann') o.ackermann = integer(value, 'ackermann', 0, 12);
      else if (key === 'repeat') o.repeat = integer(value, 'repeat', 1, 1024);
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

/** The input of the strategy: n for fibonacci / explicitstack, m for ackermann. */
const inputOf = (o) => (o.strategy === 'ackermann' ? o.ackermann : o.fib);

function fibLoop(n) {
  let a = 0;
  let b = 1;
  for (let i = 0; i < n; i++) {
    const next = a + b;
    a = b;
    b = next;
  }
  return a;
}

/** fib(n) with a simple loop, or A(3, m) = 2^(m+3) − 3. */
const expectedValue = (strategy, input) => (strategy === 'ackermann' ? 2 ** (input + 3) - 3 : fibLoop(input));

// ------------------------------------------------------------------ worker side

/** Computes repetitions [from, to): the input is read from the shared inputs array every time. */
function runRepetitions(job) {
  const inputs = new Int32Array(job.inputs);
  const done = new Int32Array(job.done);
  let sum = 0;
  let ok = true;
  for (let r = job.from; r < job.to; r++) {
    let value;
    if (job.strategy === 'fibonacci') value = fib(inputs[r]);
    else if (job.strategy === 'ackermann') value = ack(3, inputs[r]);
    else value = fibStack(inputs[r]);
    ok = ok && value === job.expected;
    sum += value;
    Atomics.add(done, 0, 1);
  }
  return { sum, ok };
}

// ------------------------------------------------------------------ measured section

/** Shared input array (memory, not a constant) so no compiler can compute the value once and reuse it. */
function makeInputs(input, repeat) {
  const inputs = new Int32Array(new SharedArrayBuffer(repeat * 4));
  inputs.fill(input);
  return inputs;
}

/** Worker t does repetitions [R·t/T, R·(t+1)/T); the main thread prints PROGRESS every 250 ms meanwhile. */
async function run(inputs, threads, strategy, expected, pool, report) {
  const repeat = inputs.length;
  const doneBuffer = new SharedArrayBuffer(4);
  const done = new Int32Array(doneBuffer);
  const jobs = [];
  for (let t = 0; t < threads; t++) {
    jobs.push({
      kind: 'run', strategy, expected, inputs: inputs.buffer, done: doneBuffer,
      from: Math.floor((repeat * t) / threads), to: Math.floor((repeat * (t + 1)) / threads),
    });
  }
  if (report) process.stdout.write('PROGRESS 0 ' + repeat + '\n');
  const timer = report
    ? setInterval(() => process.stdout.write('PROGRESS ' + Atomics.load(done, 0) + ' ' + repeat + '\n'), 250)
    : null;
  let results;
  try {
    results = await pool.run(jobs);
  } finally {
    if (timer !== null) clearInterval(timer);
  }
  let checksum = 0;
  let allCorrect = true;
  for (const r of results) {
    checksum += r.sum;
    allCorrect = allCorrect && r.ok;
  }
  return { checksum, allCorrect };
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

/** A fixed pool of 256 MB-stack workers; run() executes jobs in parallel, one job per worker. */
class Pool {
  constructor(size) {
    this.workers = [];
    this.online = [];
    for (let t = 0; t < size; t++) {
      const worker = new Worker(__filename, { resourceLimits: { stackSizeMb: STACK_SIZE_MB } });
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

  /** Forces a full collection in every worker. */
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

/** Runs the timed repetitions (inputs prepared before the timer). */
async function measure(o, pool, gcMain) {
  const input = inputOf(o);
  const inputs = makeInputs(input, o.repeat);
  const expected = expectedValue(o.strategy, input);

  await tick();
  gcMain.flush();
  const gcBefore = { count: gcMain.count, durationMs: gcMain.durationMs };
  const gcWorkersBefore = await pool.gcStats();

  const cpuBefore = cpuTimeNs();
  const start = process.hrtime.bigint();
  const { checksum, allCorrect } = await run(inputs, o.threads, o.strategy, expected, pool, true);
  const elapsedNs = process.hrtime.bigint() - start;
  const cpuAfter = cpuTimeNs();
  process.stdout.write('PROGRESS ' + o.repeat + ' ' + o.repeat + '\n');

  await tick(); // let buffered 'gc' performance entries be delivered
  gcMain.flush();
  const gcWorkersAfter = await pool.gcStats();
  const gcCount = gcMain.count - gcBefore.count + gcWorkersAfter.count - gcWorkersBefore.count;
  const gcPauseNs = Math.round((gcMain.durationMs - gcBefore.durationMs + gcWorkersAfter.durationMs - gcWorkersBefore.durationMs) * 1e6);

  return { checksum, allCorrect, expected, elapsedNs, cpuNs: cpuAfter - cpuBefore, gcCount, gcPauseNs };
}

async function main() {
  const o = parseArgs(process.argv.slice(2));
  process.stdout.write('READY\n');

  const gcMain = createGcCounter();
  const pool = new Pool(o.threads);
  await pool.ready();

  // Warm-up: same strategy and thread count with n = 20 / m = 5 and R = T, twice, so every worker's JIT has
  // optimised the recursive function before the measurement.
  const warm = o.strategy === 'ackermann' ? 5 : 20;
  for (let round = 0; round < 2; round++) {
    await run(makeInputs(warm, o.threads), o.threads, o.strategy, expectedValue(o.strategy, warm), pool, false);
  }
  await pool.gc();

  const heapBefore = heapUsed();
  const r = await measure(o, pool, gcMain);
  await pool.gc();
  const heapAfter = heapUsed();
  await pool.close();

  const input = inputOf(o);
  const valid = r.allCorrect && r.checksum === r.expected * o.repeat;
  const calls = o.strategy === 'ackermann' ? ACKERMANN_CALLS[input] : 2 * fibLoop(input + 1) - 1;
  const peakMemoryBytes = peakRssBytes();
  const runtime = 'Node.js ' + process.version + ' (V8 ' + process.versions.v8 + ')';

  process.stdout.write(
    'RESULT {"protocol":1,"language":"node","runtime":' + JSON.stringify(runtime) +
      ',"threads":' + o.threads +
      ',"operations":' + (BigInt(calls) * BigInt(o.repeat)) +
      ',"checksum":' + r.checksum +
      ',"valid":' + valid +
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
      parentPort.postMessage(runRepetitions(message));
    }
  });
} else {
  main().catch((error) => {
    process.stderr.write('ERROR ' + (error && error.message ? error.message : String(error)) + '\n');
    process.exitCode = 2;
  });
}
