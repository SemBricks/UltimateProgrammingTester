'use strict';
// Custom test harness — Node.js. Do not edit: your code goes in user.js.
// CommonJS, Node 18+, no dependencies.
// Threads are worker_threads (this same file is the worker). The workers are started and warmed up
// BEFORE the timer — starting a V8 isolate costs tens of milliseconds, which is not part of your work.

const { Worker, isMainThread, parentPort, workerData } = require('node:worker_threads');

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
const { work } = require('./user.js');

if (typeof work !== 'function') {
  throw new Error('user.js must export a function: module.exports.work = function work(n, thread, threads) { ... }');
}

function toBigInt(value) {
  if (typeof value === 'bigint') return value;
  if (typeof value === 'number' && Number.isFinite(value)) return BigInt(Math.trunc(value));
  throw new Error('work() must return a number, got ' + typeof value);
}

if (!isMainThread) {
  // Worker: warm up, report ready, then run once when told to.
  const { n, thread, threads } = workerData;
  work(Math.min(n, 1000), 0, 1);
  parentPort.on('message', async () => {
    const before = gcTracker.current();
    let message;
    try {
      message = { result: toBigInt(work(n, thread, threads)).toString() };
    } catch (error) {
      message = { error: String(error && error.stack ? error.stack : error) };
    }
    const after = await gcTracker.snapshot();
    message.gcCount = after.count - before.count;
    message.gcPauseNs = after.pauseNs - before.pauseNs;
    parentPort.postMessage(message);
    parentPort.close();
  });
  // Drain the warm-up's GC entries first, so they never count towards the measured run.
  gcTracker.snapshot().then(() => parentPort.postMessage({ ready: true }));
} else {
  main().catch((error) => {
    process.stderr.write('ERROR ' + (error && error.message ? error.message : String(error)) + '\n');
    process.exit(1);
  });
}

function parseArgs(argv) {
  let n = 1;
  let threads = 1;
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--threads' && i + 1 < argv.length) {
      threads = parseInteger(argv[++i], 'threads', 1, 4096);
    } else if (arg === '--param' && i + 1 < argv.length) {
      const kv = argv[++i];
      if (!kv.startsWith('n=')) throw usage('unknown parameter \'' + kv + '\'');
      n = parseInteger(kv.slice(2), 'n', 1, 1e12);
    } else {
      throw usage('unknown argument \'' + arg + '\'');
    }
  }
  return { n, threads };
}

function usage(message) {
  const error = new Error(message);
  error.usage = true;
  return error;
}

function parseInteger(text, name, min, max) {
  if (!/^[0-9]{1,13}$/.test(text)) throw usage(name + ' must be an integer between ' + min + ' and ' + max);
  const value = Number(text);
  if (value < min || value > max) throw usage(name + ' must be an integer between ' + min + ' and ' + max);
  return value;
}

// Starts `threads` workers and resolves once every worker has warmed up.
function startPool(n, threads) {
  const workers = [];
  const ready = [];
  for (let t = 0; t < threads; t++) {
    const worker = new Worker(__filename, { workerData: { n, thread: t, threads } });
    workers.push(worker);
    ready.push(new Promise((resolve, reject) => {
      worker.once('message', (m) => (m && m.ready ? resolve() : reject(new Error('worker ' + t + ' failed to start'))));
      worker.once('error', reject);
    }));
  }
  return Promise.all(ready).then(() => workers);
}

// Tells every worker to run work() and adds up the results (wrapping 64-bit).
function execute(workers) {
  return new Promise((resolve, reject) => {
    let remaining = workers.length;
    let sum = 0n;
    let failed = false;
    workers.forEach((worker, t) => {
      let result = null;
      worker.on('message', (m) => {
        if (m.error) {
          failed = true;
          reject(new Error('your work function threw: ' + m.error));
        } else if (m.result !== undefined) {
          result = BigInt(m.result);
          addWorkerGc(m);
        }
      });
      worker.once('error', (error) => {
        failed = true;
        reject(error);
      });
      // Like joining a thread: done when the worker has exited.
      worker.once('exit', () => {
        if (failed) return;
        if (result === null) {
          failed = true;
          reject(new Error('worker ' + t + ' exited without a result'));
          return;
        }
        sum = BigInt.asIntN(64, sum + result);
        if (--remaining === 0) resolve(sum);
      });
      worker.postMessage('go');
    });
  });
}

function heapUsed() {
  if (typeof global.gc === 'function') {
    global.gc();
    global.gc();
  }
  return process.memoryUsage().heapUsed;
}

function cpuTimeNs() {
  const usage = process.cpuUsage(); // microseconds, all threads of the process
  return BigInt(usage.user + usage.system) * 1000n;
}

async function main() {
  let options;
  try {
    options = parseArgs(process.argv.slice(2));
  } catch (error) {
    process.stderr.write('ERROR ' + error.message + '\n');
    process.exit(2);
    return;
  }

  const { n, threads } = options;
  process.stdout.write('READY\n');

  // Warm-up: the main isolate, plus a throwaway pool so the worker machinery's one-time allocations
  // happen before the memory baseline.
  work(Math.min(n, 1000), 0, 1);
  await execute(await startPool(Math.min(n, 1000), Math.min(threads, 2)));

  // The pool exists during both heap measurements (Node frees exited workers lazily), so "leaked"
  // covers exactly what happened while your work ran.
  const workers = await startPool(n, threads);
  const heapBefore = heapUsed();
  process.stdout.write('PROGRESS 0 1\n');
  const gcBefore = await gcTracker.snapshot();
  workerGc.count = 0;
  workerGc.pauseNs = 0;
  const cpuBefore = cpuTimeNs();
  const start = process.hrtime.bigint();
  const checksum = await execute(workers);
  const elapsedNs = process.hrtime.bigint() - start;
  const cpuAfter = cpuTimeNs();
  const gcAfter = await gcTracker.snapshot();
  process.stdout.write('PROGRESS 1 1\n');
  const heapAfter = heapUsed();
  workers.length = 0;

  const peakMemoryBytes = peakRssBytes();
  const runtime = 'Node.js ' + process.version + ' (V8 ' + process.versions.v8 + ')';

  process.stdout.write(
    'RESULT {"protocol":1,"language":"node","runtime":' + JSON.stringify(runtime) +
      ',"threads":' + threads +
      ',"operations":' + n +
      ',"checksum":' + checksum +
      ',"valid":true' +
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
