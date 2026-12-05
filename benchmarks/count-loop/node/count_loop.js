// Count loop benchmark — Node.js implementation (CommonJS, no dependencies).
// Keep compatible with Node.js 18+ so every selectable version can run it.
//
// Threads are worker_threads; this same file is the worker. Each worker gets its own V8 isolate,
// like an OS thread with its own JS heap. Worker start-up is part of the measured time, just as
// thread creation is for the other languages.
'use strict';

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

// <strategy:opaque>
// JavaScript has no `volatile`. The closest equivalent is a slot in a typed array: every
// iteration reads the slot from memory and writes the new value back as an integer, with no
// atomics or fences. The slot is 32-bit (Y ≤ 1e9 fits), so the per-repetition count is added
// to an ordinary total afterwards. Check the Code tab to see what V8 generated for this loop.
function countOpaque(from, to, y, progress) {
  const slot = new Int32Array(1);
  let counter = 0;
  for (let i = from; i < to; i++) {
    slot[0] = 0;
    for (let j = 0; j < y; j++) {
      slot[0] = slot[0] + 1;
    }
    counter += slot[0];
    Atomics.add(progress, 0, 1);
  }
  return counter;
}
// </strategy:opaque>

// <strategy:plain>
// Ordinary local counter: V8's optimizing compiler is free to do whatever it can.
function countPlain(from, to, y, progress) {
  let counter = 0;
  for (let i = from; i < to; i++) {
    for (let j = 0; j < y; j++) {
      counter++;
    }
    Atomics.add(progress, 0, 1);
  }
  return counter;
}
// </strategy:plain>

if (!isMainThread) {
  const { from, to, y, opaque, progressBuffer } = workerData;
  const progress = new Int32Array(progressBuffer);
  const count = opaque ? countOpaque(from, to, y, progress) : countPlain(from, to, y, progress);
  gcTracker.snapshot().then((gc) => parentPort.postMessage({ count, gcCount: gc.count, gcPauseNs: gc.pauseNs }));
} else {
  main().catch((error) => {
    process.stderr.write('ERROR ' + (error && error.message ? error.message : String(error)) + '\n');
    process.exitCode = 2;
  });
}

function parseArgs(argv) {
  const o = { threads: 1, x: 1000000, y: 1000000, opaque: true };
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
      if (key === 'x') o.x = integer(value, 'x', 1, 1000000000);
      else if (key === 'y') o.y = integer(value, 'y', 1, 1000000000);
      else if (key === 'mode') {
        if (value !== 'opaque' && value !== 'plain') throw new Error("unknown mode '" + value + "'");
        o.opaque = value === 'opaque';
      } else throw new Error("unknown parameter '" + key + "'");
    } else {
      throw new Error("unknown argument '" + arg + "'");
    }
  }

  // JS numbers are exact up to 2^53; each worker's counter must stay below that.
  const perThread = Math.ceil(o.x / o.threads) * o.y;
  if (!Number.isSafeInteger(perThread)) {
    throw new Error('x * y per thread exceeds 2^53 (the largest exact JavaScript number); use more threads or smaller values');
  }
  return o;
}

function execute(threads, x, y, opaque, reportProgress) {
  return new Promise((resolve, reject) => {
    const progressBuffer = new SharedArrayBuffer(4);
    const progress = new Int32Array(progressBuffer);
    let remaining = threads;
    let total = 0n;
    let failed = false;
    const print = () => process.stdout.write('PROGRESS ' + Atomics.load(progress, 0) + ' ' + x + '\n');
    const timer = reportProgress ? setInterval(print, 250) : null;

    for (let t = 0; t < threads; t++) {
      const from = Math.floor((x * t) / threads);
      const to = Math.floor((x * (t + 1)) / threads);
      const worker = new Worker(__filename, { workerData: { from, to, y, opaque, progressBuffer } });
      let received = false;
      worker.once('message', (message) => {
        received = true;
        total += BigInt(message.count);
        addWorkerGc(message);
      });
      worker.once('error', (error) => {
        failed = true;
        if (timer) clearInterval(timer);
        reject(error);
      });
      // Like joining a thread: done when the worker has exited, not just when it replied.
      worker.once('exit', (code) => {
        if (failed) return;
        if (!received || code !== 0) {
          failed = true;
          if (timer) clearInterval(timer);
          reject(new Error('worker ' + t + ' exited with code ' + code + ' without a result'));
          return;
        }
        if (--remaining === 0) {
          if (timer) {
            clearInterval(timer);
            print();
          }
          resolve(total);
        }
      });
    }
  });
}

// Heap of the main isolate after full GCs (workers' heaps are destroyed when they exit).
// About 20 KB typically remains regardless of workload: V8/Node keep some code and handle
// bookkeeping around after the first workers ran. That is runtime state, not a leak in the test.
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
  const o = parseArgs(process.argv.slice(2));
  process.stdout.write('READY\n');

  // Warm-up with a tiny workload: loads the worker machinery so the baseline below is not
  // polluted by one-time runtime allocations.
  await execute(o.threads, o.threads, 1, o.opaque, false);
  await execute(o.threads, o.threads, 1, o.opaque, false);

  const heapBefore = heapUsed();
  const gcBefore = await gcTracker.snapshot();
  workerGc.count = 0;
  workerGc.pauseNs = 0;
  const cpuBefore = cpuTimeNs();
  const start = process.hrtime.bigint();
  const checksum = await execute(o.threads, o.x, o.y, o.opaque, true);
  const elapsedNs = process.hrtime.bigint() - start;
  const cpuAfter = cpuTimeNs();
  const gcAfter = await gcTracker.snapshot();
  const heapAfter = heapUsed();

  const operations = BigInt(o.x) * BigInt(o.y);
  const peakMemoryBytes = peakRssBytes();
  const runtime = 'Node.js ' + process.version + ' (V8 ' + process.versions.v8 + ')';

  process.stdout.write(
    'RESULT {"protocol":1,"language":"node","runtime":' + JSON.stringify(runtime) +
      ',"threads":' + o.threads +
      ',"operations":' + operations +
      ',"checksum":' + checksum +
      ',"valid":' + (checksum === operations) +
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
