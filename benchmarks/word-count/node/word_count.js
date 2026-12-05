// Word count benchmark — Node.js implementation (CommonJS, no dependencies). See ../SPEC.md.
// Keep compatible with Node.js 18+ so every selectable version can run it.
//
// Multi-threaded runs use a pool of T worker_threads that is started (and warmed up) BEFORE the timer:
// starting a Node worker costs tens of milliseconds (a whole new V8 isolate), which would otherwise dominate.
// - builtin: each worker receives its chunk as a string (postMessage copies it) and sends its Map back
//   (structured clone) — exactly what a typical Node program pays for using workers.
// - openaddressing: the text bytes live in a SharedArrayBuffer (zero-copy for every worker); the tables come
//   back as transferred typed arrays.
'use strict';

const { Worker, isMainThread, parentPort } = require('node:worker_threads');
const { PerformanceObserver } = require('node:perf_hooks');

// <strategy:builtin>
// What a typical developer writes: split the text on spaces and count in a Map.
// Every word becomes its own string, so this strategy allocates (and garbage-collects) a lot.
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

function countBuiltin(chunk) {
  const counts = new Map();
  for (const word of chunk.split(' ')) {
    if (word.length > 0) counts.set(word, (counts.get(word) || 0) + 1);
  }
  return counts;
}
// </strategy:builtin>

// <strategy:openaddressing>
// The same hand-written hash table in every language: FNV-1a hash, power-of-two capacity, linear probing,
// load factor 0.5. Keys are (start, length) pairs pointing into the text bytes — no string per word.
function countOpenAddressing(text, start, end) {
  const table = new OpenAddressingTable();
  let i = start;
  while (i < end) {
    while (i < end && text[i] === 32) i++;
    if (i >= end) break;
    const wordStart = i;
    let h = 0x811c9dc5 | 0; // 2166136261
    while (i < end && text[i] !== 32) {
      h = Math.imul(h ^ text[i], 16777619);
      i++;
    }
    table.add(text, wordStart, i - wordStart, h >>> 0, 1);
  }
  return table;
}

class OpenAddressingTable {
  constructor(arrays) {
    if (arrays) {
      this.keyStart = arrays.keyStart;
      this.keyLen = arrays.keyLen;
      this.hash = arrays.hash;
      this.count = arrays.count;
      this.size = arrays.size;
    } else {
      this.keyStart = new Int32Array(1024);
      this.keyLen = new Int32Array(1024);
      this.hash = new Uint32Array(1024);
      this.count = new Int32Array(1024);
      this.size = 0;
    }
  }

  add(text, start, length, h, amount) {
    for (;;) {
      const mask = this.keyLen.length - 1;
      let i = h & mask;
      for (;;) {
        const len = this.keyLen[i];
        if (len === 0) {
          if (this.size * 2 > this.keyLen.length) {
            this.grow();
            break; // probe again in the bigger table
          }
          this.keyStart[i] = start;
          this.keyLen[i] = length;
          this.hash[i] = h;
          this.count[i] = amount;
          this.size++;
          return;
        }
        if (this.hash[i] === h && len === length && sameBytes(text, this.keyStart[i], start, length)) {
          this.count[i] += amount;
          return;
        }
        i = (i + 1) & mask;
      }
    }
  }

  mergeFrom(other, text) {
    const len = other.keyLen;
    for (let i = 0; i < len.length; i++) {
      if (len[i] !== 0) this.add(text, other.keyStart[i], len[i], other.hash[i], other.count[i]);
    }
  }

  counts() {
    const counts = new Int32Array(this.size);
    let n = 0;
    for (let i = 0; i < this.keyLen.length; i++) {
      if (this.keyLen[i] !== 0) counts[n++] = this.count[i];
    }
    return counts;
  }

  grow() {
    const oldStart = this.keyStart;
    const oldLen = this.keyLen;
    const oldHash = this.hash;
    const oldCount = this.count;
    const capacity = oldLen.length * 2;
    this.keyStart = new Int32Array(capacity);
    this.keyLen = new Int32Array(capacity);
    this.hash = new Uint32Array(capacity);
    this.count = new Int32Array(capacity);
    const mask = capacity - 1;
    for (let j = 0; j < oldLen.length; j++) {
      if (oldLen[j] === 0) continue;
      let i = oldHash[j] & mask;
      while (this.keyLen[i] !== 0) i = (i + 1) & mask;
      this.keyStart[i] = oldStart[j];
      this.keyLen[i] = oldLen[j];
      this.hash[i] = oldHash[j];
      this.count[i] = oldCount[j];
    }
  }
}

function sameBytes(text, a, b, length) {
  for (let k = 0; k < length; k++) {
    if (text[a + k] !== text[b + k]) return false;
  }
  return true;
}
// </strategy:openaddressing>

const STRATEGIES = ['builtin', 'openaddressing'];

function parseArgs(argv) {
  const o = { threads: 1, words: 5000000, vocabulary: 100000, seed: 42, strategy: 'builtin' };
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
      if (key === 'words') o.words = integer(value, 'words', 1, 100000000);
      else if (key === 'vocabulary') o.vocabulary = integer(value, 'vocabulary', 1, 10000000);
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

// ------------------------------------------------------------------ text generation (not timed)

/** Zipf-like ASCII text: W words from a vocabulary of V, joined by single spaces (identical in every language). */
function generate(words, vocabulary, seed) {
  let bits = 0;
  while (2 ** bits <= vocabulary) bits++;
  let buf = Buffer.allocUnsafe(Math.max(16, words * 8));
  let length = 0;
  let x = seed | 0;
  for (let w = 0; w < words; w++) {
    x ^= x << 13;
    x ^= x >>> 17;
    x ^= x << 5;
    const k = (x >>> 0) % (bits + 1);
    x ^= x << 13;
    x ^= x >>> 17;
    x ^= x << 5;
    const mask = 2 ** k - 1;
    const id = ((x >>> 0) & mask) % vocabulary; // mask < 2^25, so & gives a non-negative int
    if (length + 32 > buf.length) {
      const bigger = Buffer.allocUnsafe(buf.length * 2);
      buf.copy(bigger, 0, 0, length);
      buf = bigger;
    }
    if (w > 0) buf[length++] = 32;
    let y = id;
    do {
      buf[length++] = 97 + (y % 26);
      y = Math.floor(y / 26);
    } while (y > 0);
    for (let j = 0; j < id % 6; j++) buf[length++] = 97 + ((id + j) % 26);
  }
  return buf.subarray(0, length);
}

/** The text in the form the strategy works on: a string for builtin, bytes in a SharedArrayBuffer otherwise. */
function makeText(o, words) {
  const bytes = generate(words, o.vocabulary, o.seed);
  if (o.strategy === 'builtin') return { string: bytes.toString('latin1'), bytes: null };
  const shared = new Uint8Array(new SharedArrayBuffer(bytes.length));
  shared.set(bytes);
  return { string: null, bytes: shared };
}

// ------------------------------------------------------------------ measured section

/** Chunk boundaries at word starts: nominal len*t/T moved to just after the next space. */
function chunkBounds(length, isSpace, threads) {
  const bounds = [0];
  for (let t = 1; t < threads; t++) {
    let pos = Math.floor((length * t) / threads);
    while (pos < length && !isSpace(pos)) pos++;
    bounds.push(pos < length ? pos + 1 : length);
  }
  bounds.push(length);
  return bounds;
}

/** Runs one counting job (on a worker, or on the main thread when T = 1). */
function runJob(job) {
  if (job.strategy === 'builtin') return countBuiltin(job.chunk);
  return countOpenAddressing(job.text, job.lo, job.hi);
}

/** Counts all chunks in parallel, merges and finds the 10 highest counts. */
async function run(text, threads, pool, report) {
  const total = threads + 1;
  const progress = (done) => {
    if (report) process.stdout.write('PROGRESS ' + done + ' ' + total + '\n');
  };
  progress(0);

  let distinct;
  let counts;
  if (text.string !== null) {
    const str = text.string;
    const bounds = chunkBounds(str.length, (i) => str.charCodeAt(i) === 32, threads);
    const jobs = [];
    for (let t = 0; t < threads; t++) jobs.push({ strategy: 'builtin', chunk: str.slice(bounds[t], bounds[t + 1]) });
    const maps = threads === 1 ? [runJob(jobs[0])] : await pool.run(jobs);
    progress(threads);

    const merged = maps[0];
    for (let t = 1; t < threads; t++) {
      for (const [word, c] of maps[t]) merged.set(word, (merged.get(word) || 0) + c);
    }
    distinct = merged.size;
    counts = Array.from(merged.values()).sort((a, b) => b - a);
  } else {
    const bytes = text.bytes;
    const bounds = chunkBounds(bytes.length, (i) => bytes[i] === 32, threads);
    const jobs = [];
    for (let t = 0; t < threads; t++) jobs.push({ strategy: 'openaddressing', text: bytes, lo: bounds[t], hi: bounds[t + 1] });
    const tables = threads === 1 ? [runJob(jobs[0])] : (await pool.run(jobs)).map((a) => new OpenAddressingTable(a));
    progress(threads);

    const merged = tables[0];
    for (let t = 1; t < threads; t++) merged.mergeFrom(tables[t], bytes);
    distinct = merged.size;
    counts = merged.counts().sort().reverse(); // TypedArray sort is numeric
  }

  let sum = 0;
  for (let i = 0; i < counts.length; i++) sum += counts[i];
  const top = [];
  for (let k = 0; k < 10; k++) top.push(k < counts.length ? counts[k] : 0);
  progress(total);
  return { distinct, total: sum, top };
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

  // Warm-up: the full measured section on a small text (same strategy and thread count), twice, so the JIT
  // has compiled the counting code in every worker before the measurement.
  for (let round = 0; round < 2; round++) {
    await run(makeText(o, 20000), o.threads, pool, false);
  }
  if (pool) await pool.gc();

  const heapBefore = heapUsed();
  let text = makeText(o, o.words);

  await tick();
  gcMain.flush();
  const gcBefore = { count: gcMain.count, durationMs: gcMain.durationMs };
  const gcWorkersBefore = pool ? await pool.gcStats() : { count: 0, durationMs: 0 };

  const cpuBefore = cpuTimeNs();
  const start = process.hrtime.bigint();
  const r = await run(text, o.threads, pool, true);
  const elapsedNs = process.hrtime.bigint() - start;
  const cpuAfter = cpuTimeNs();

  await tick(); // let buffered 'gc' performance entries be delivered
  gcMain.flush();
  const gcWorkersAfter = pool ? await pool.gcStats() : { count: 0, durationMs: 0 };
  const gcCount = gcMain.count - gcBefore.count + gcWorkersAfter.count - gcWorkersBefore.count;
  const gcPauseNs = Math.round((gcMain.durationMs - gcBefore.durationMs + gcWorkersAfter.durationMs - gcWorkersBefore.durationMs) * 1e6);

  const valid = r.total === o.words && (o.words === 0 || r.distinct > 0);
  let checksum = r.distinct * 100000000;
  for (let k = 0; k < 10; k++) checksum += (k + 1) * r.top[k];

  text = null;
  if (pool) await pool.gc();
  const heapAfter = heapUsed();
  if (pool) await pool.close();

  const peakMemoryBytes = peakRssBytes();
  const runtime = 'Node.js ' + process.version + ' (V8 ' + process.versions.v8 + ')';

  process.stdout.write(
    'RESULT {"protocol":1,"language":"node","runtime":' + JSON.stringify(runtime) +
      ',"threads":' + o.threads +
      ',"operations":' + o.words +
      ',"checksum":' + checksum +
      ',"valid":' + valid +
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
      if (typeof global.gc === 'function') {
        global.gc();
        global.gc();
      }
      parentPort.postMessage('done');
    } else if (message.kind === 'gcstats') {
      await tick();
      gcWorker.flush();
      parentPort.postMessage({ count: gcWorker.count, durationMs: gcWorker.durationMs });
    } else if (message.strategy === 'builtin') {
      parentPort.postMessage(runJob(message));
    } else {
      const table = runJob(message);
      const arrays = { keyStart: table.keyStart, keyLen: table.keyLen, hash: table.hash, count: table.count, size: table.size };
      parentPort.postMessage(arrays, [table.keyStart.buffer, table.keyLen.buffer, table.hash.buffer, table.count.buffer]);
    }
  });
} else {
  main().catch((error) => {
    process.stderr.write('ERROR ' + (error && error.message ? error.message : String(error)) + '\n');
    process.exitCode = 2;
  });
}
