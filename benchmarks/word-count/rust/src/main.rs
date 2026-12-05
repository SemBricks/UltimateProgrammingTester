//! Word count (hash map) benchmark — Rust implementation. See ../../SPEC.md.
//! Keep compatible with edition 2021 / Rust 1.70+ so every selectable toolchain can build it.
#![cfg_attr(upt_no_alloc_tracking, allow(dead_code, unused_imports))]

use std::alloc::{GlobalAlloc, Layout, System};
use std::collections::HashMap;
use std::sync::atomic::{AtomicI64, AtomicU64, Ordering};
use std::time::Instant;

// ---------------------------------------------------------------------------
// Counting allocator: lets us measure heap usage and leaks precisely.
// ---------------------------------------------------------------------------

struct CountingAllocator;

static LIVE_BYTES: AtomicI64 = AtomicI64::new(0);
static TOTAL_ALLOCATED: AtomicU64 = AtomicU64::new(0);

fn track_alloc(size: usize) {
    LIVE_BYTES.fetch_add(size as i64, Ordering::Relaxed);
    TOTAL_ALLOCATED.fetch_add(size as u64, Ordering::Relaxed);
}

// Track allocations = off (--cfg upt_no_alloc_tracking): no counting allocator at all.
#[cfg(not(upt_no_alloc_tracking))]
unsafe impl GlobalAlloc for CountingAllocator {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        let ptr = System.alloc(layout);
        if !ptr.is_null() {
            track_alloc(layout.size());
        }
        ptr
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        let ptr = System.alloc_zeroed(layout);
        if !ptr.is_null() {
            track_alloc(layout.size());
        }
        ptr
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        System.dealloc(ptr, layout);
        LIVE_BYTES.fetch_sub(layout.size() as i64, Ordering::Relaxed);
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        let new_ptr = System.realloc(ptr, layout, new_size);
        if !new_ptr.is_null() {
            let old = layout.size();
            LIVE_BYTES.fetch_add(new_size as i64 - old as i64, Ordering::Relaxed);
            if new_size > old {
                TOTAL_ALLOCATED.fetch_add((new_size - old) as u64, Ordering::Relaxed);
            }
        }
        new_ptr
    }
}

#[cfg(not(upt_no_alloc_tracking))]
#[global_allocator]
static GLOBAL: CountingAllocator = CountingAllocator;

// ---------------------------------------------------------------------------
// Options
// ---------------------------------------------------------------------------

#[derive(Clone, Copy, PartialEq)]
enum Strategy {
    Builtin,
    OpenAddressing,
}

struct Options {
    threads: usize,
    words: u64,
    vocabulary: u64,
    seed: u64,
    strategy: Strategy,
}

fn parse_u64(text: &str, name: &str, min: u64, max: u64) -> Result<u64, String> {
    match text.parse::<u64>() {
        Ok(v) if v >= min && v <= max => Ok(v),
        _ => Err(format!("{} must be an integer between {} and {}", name, min, max)),
    }
}

fn parse_args() -> Result<Options, String> {
    let mut o = Options { threads: 1, words: 5_000_000, vocabulary: 100_000, seed: 42, strategy: Strategy::Builtin };
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--threads" => {
                let v = args.next().ok_or("--threads needs a value")?;
                o.threads = parse_u64(&v, "threads", 1, 4096)? as usize;
            }
            "--param" => {
                let kv = args.next().ok_or("--param needs key=value")?;
                let (key, value) = kv.split_once('=').ok_or("--param needs key=value")?;
                match key {
                    "words" => o.words = parse_u64(value, "words", 1, 100_000_000)?,
                    "vocabulary" => o.vocabulary = parse_u64(value, "vocabulary", 1, 10_000_000)?,
                    "seed" => o.seed = parse_u64(value, "seed", 1, 4_294_967_295)?,
                    "strategy" => {
                        o.strategy = match value {
                            "builtin" => Strategy::Builtin,
                            "openaddressing" => Strategy::OpenAddressing,
                            _ => return Err(format!("unknown strategy '{}'", value)),
                        }
                    }
                    _ => return Err(format!("unknown parameter '{}'", key)),
                }
            }
            other => return Err(format!("unknown argument '{}'", other)),
        }
    }
    Ok(o)
}

// ---------------------------------------------------------------------------
// Text generation (identical in every language, not timed)
// ---------------------------------------------------------------------------

/// Generates W words with a Zipf-like distribution, joined by single spaces (ASCII only).
fn generate_text(words: u64, vocabulary: u64, seed: u32) -> Vec<u8> {
    let v = vocabulary as u32;
    let bits = 32 - v.leading_zeros(); // smallest B with 2^B > V
    let mut x = seed;
    let mut next = move || {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        x
    };

    let mut text = Vec::with_capacity((words as usize).saturating_mul(6));
    for w in 0..words {
        let k = next() % (bits + 1);
        let mask = ((1u64 << k) - 1) as u32;
        let id = (next() & mask) % v;
        if w > 0 {
            text.push(b' ');
        }

        let mut y = id;
        loop {
            text.push(b'a' + (y % 26) as u8);
            y /= 26;
            if y == 0 {
                break;
            }
        }
        for extra in 0..id % 6 {
            text.push(b'a' + ((id + extra) % 26) as u8);
        }
    }
    text
}

/// Chunk boundaries at word boundaries: nominal start len*t/T, moved forward to just after the next space.
fn chunk_bounds(text: &[u8], threads: usize) -> Vec<usize> {
    let len = text.len();
    let mut bounds = Vec::with_capacity(threads + 1);
    bounds.push(0);
    for t in 1..threads {
        let mut start = ((len as u128) * (t as u128) / (threads as u128)) as usize;
        while start < len && text[start] != b' ' {
            start += 1;
        }
        if start < len {
            start += 1; // just after the space
        }
        let previous = *bounds.last().unwrap();
        bounds.push(start.max(previous));
    }
    bounds.push(len);
    bounds
}

// ---------------------------------------------------------------------------
// Strategies
// ---------------------------------------------------------------------------

// <strategy:builtin>
/// What a typical Rust developer writes: split on ' ' and count in the standard HashMap.
/// Borrowing the words (`&str`) instead of allocating a String per word is idiomatic Rust.
#[inline(never)]
fn count_builtin(chunk: &str) -> HashMap<&str, u32> {
    let mut counts: HashMap<&str, u32> = HashMap::new();
    for word in chunk.split(' ') {
        if !word.is_empty() {
            *counts.entry(word).or_insert(0) += 1;
        }
    }
    counts
}
// </strategy:builtin>

// <strategy:openaddressing>
/// The same hand-written hash table in every language: FNV-1a hash, power-of-two capacity, linear probing,
/// load factor 0.5, parallel arrays. Zero-copy: keys are (start, length) into the shared text bytes.
struct OpenTable {
    key_start: Vec<i32>,
    key_len: Vec<i32>,
    hash: Vec<u32>,
    count: Vec<i32>,
    size: usize,
}

impl OpenTable {
    fn new() -> OpenTable {
        let cap = 1024;
        OpenTable { key_start: vec![0; cap], key_len: vec![0; cap], hash: vec![0; cap], count: vec![0; cap], size: 0 }
    }

    /// Adds `amount` to the word text[start..start+len] with hash `h`.
    #[inline]
    fn add(&mut self, text: &[u8], start: usize, len: usize, h: u32, amount: i32) {
        let mut mask = self.key_len.len() - 1;
        let mut i = h as usize & mask;
        loop {
            let slot_len = self.key_len[i] as usize;
            if slot_len == 0 {
                break;
            }
            if self.hash[i] == h && slot_len == len {
                let s = self.key_start[i] as usize;
                if text[s..s + len] == text[start..start + len] {
                    self.count[i] += amount;
                    return;
                }
            }
            i = (i + 1) & mask;
        }

        // New key: grow first when the table is more than half full, then find the empty slot again.
        if self.size * 2 > self.key_len.len() {
            self.grow();
            mask = self.key_len.len() - 1;
            i = h as usize & mask;
            while self.key_len[i] != 0 {
                i = (i + 1) & mask;
            }
        }
        self.key_start[i] = start as i32;
        self.key_len[i] = len as i32;
        self.hash[i] = h;
        self.count[i] = amount;
        self.size += 1;
    }

    fn grow(&mut self) {
        let cap = self.key_len.len() * 2;
        let mask = cap - 1;
        let mut key_start = vec![0i32; cap];
        let mut key_len = vec![0i32; cap];
        let mut hash = vec![0u32; cap];
        let mut count = vec![0i32; cap];
        for j in 0..self.key_len.len() {
            if self.key_len[j] != 0 {
                let mut i = self.hash[j] as usize & mask;
                while key_len[i] != 0 {
                    i = (i + 1) & mask;
                }
                key_start[i] = self.key_start[j];
                key_len[i] = self.key_len[j];
                hash[i] = self.hash[j];
                count[i] = self.count[j];
            }
        }
        self.key_start = key_start;
        self.key_len = key_len;
        self.hash = hash;
        self.count = count;
    }
}

/// Counts the words of text[start..end] into a new open-addressing table (hash computed while scanning).
#[inline(never)]
fn count_open_addressing(text: &[u8], start: usize, end: usize) -> OpenTable {
    let mut table = OpenTable::new();
    let mut i = start;
    while i < end {
        while i < end && text[i] == b' ' {
            i += 1;
        }
        let word_start = i;
        let mut h: u32 = 2166136261;
        while i < end && text[i] != b' ' {
            h ^= text[i] as u32;
            h = h.wrapping_mul(16777619);
            i += 1;
        }
        if i > word_start {
            table.add(text, word_start, i - word_start, h, 1);
        }
    }
    table
}
// </strategy:openaddressing>

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

fn progress(report: bool, done: usize, total: usize) {
    if report {
        println!("PROGRESS {} {}", done, total);
    }
}

/// Top-10 counts and totals of the final map.
struct Summary {
    distinct: u64,
    total: u64,
    top: [u64; 10],
}

/// `sorted_counts` must already be sorted by count, descending.
fn summarize(sorted_counts: impl Iterator<Item = u64>) -> Summary {
    let mut top = [0u64; 10];
    let (mut distinct, mut total) = (0u64, 0u64);
    for (r, c) in sorted_counts.enumerate() {
        if r < 10 {
            top[r] = c;
        }
        distinct += 1;
        total += c;
    }
    Summary { distinct, total, top }
}

fn measured_builtin(text: &str, bounds: &[usize], report: bool) -> Summary {
    let threads = bounds.len() - 1;
    progress(report, 0, threads + 1);
    let mut maps: Vec<HashMap<&str, u32>> = if threads == 1 {
        vec![count_builtin(text)]
    } else {
        std::thread::scope(|scope| {
            let handles: Vec<_> = bounds.windows(2).map(|b| {
                let chunk = &text[b[0]..b[1]];
                scope.spawn(move || count_builtin(chunk))
            }).collect();
            handles.into_iter().map(|h| h.join().expect("worker panicked")).collect()
        })
    };
    progress(report, threads, threads + 1);

    let mut merged = maps.swap_remove(0);
    for map in maps {
        for (word, count) in map {
            *merged.entry(word).or_insert(0) += count;
        }
    }

    let mut entries: Vec<(&str, u32)> = merged.into_iter().collect();
    entries.sort_unstable_by(|a, b| b.1.cmp(&a.1));
    let summary = summarize(entries.iter().map(|e| e.1 as u64));
    progress(report, threads + 1, threads + 1);
    summary
}

fn measured_open_addressing(text: &[u8], bounds: &[usize], report: bool) -> Summary {
    let threads = bounds.len() - 1;
    progress(report, 0, threads + 1);
    let mut tables: Vec<OpenTable> = if threads == 1 {
        vec![count_open_addressing(text, 0, text.len())]
    } else {
        std::thread::scope(|scope| {
            let handles: Vec<_> = bounds.windows(2).map(|b| {
                let (start, end) = (b[0], b[1]);
                scope.spawn(move || count_open_addressing(text, start, end))
            }).collect();
            handles.into_iter().map(|h| h.join().expect("worker panicked")).collect()
        })
    };
    progress(report, threads, threads + 1);

    let mut merged = tables.swap_remove(0);
    for table in &tables {
        for j in 0..table.key_len.len() {
            if table.key_len[j] != 0 {
                merged.add(text, table.key_start[j] as usize, table.key_len[j] as usize, table.hash[j], table.count[j]);
            }
        }
    }
    drop(tables);

    let mut entries: Vec<(i32, i32)> = Vec::with_capacity(merged.size);
    for j in 0..merged.key_len.len() {
        if merged.key_len[j] != 0 {
            entries.push((merged.count[j], merged.key_start[j]));
        }
    }
    entries.sort_unstable_by(|a, b| b.0.cmp(&a.0));
    let summary = summarize(entries.iter().map(|e| e.0 as u64));
    progress(report, threads + 1, threads + 1);
    summary
}

// ---------------------------------------------------------------------------
// OS statistics
// ---------------------------------------------------------------------------

#[cfg(windows)]
fn peak_memory_bytes() -> u64 {
    #[repr(C)]
    struct ProcessMemoryCounters {
        cb: u32,
        page_fault_count: u32,
        peak_working_set_size: usize,
        working_set_size: usize,
        quota_peak_paged_pool_usage: usize,
        quota_paged_pool_usage: usize,
        quota_peak_non_paged_pool_usage: usize,
        quota_non_paged_pool_usage: usize,
        pagefile_usage: usize,
        peak_pagefile_usage: usize,
    }

    #[link(name = "kernel32")]
    extern "system" {
        fn GetCurrentProcess() -> isize;
        fn K32GetProcessMemoryInfo(process: isize, counters: *mut ProcessMemoryCounters, cb: u32) -> i32;
    }

    unsafe {
        let mut counters: ProcessMemoryCounters = std::mem::zeroed();
        counters.cb = std::mem::size_of::<ProcessMemoryCounters>() as u32;
        if K32GetProcessMemoryInfo(GetCurrentProcess(), &mut counters, counters.cb) != 0 {
            counters.peak_working_set_size as u64
        } else {
            0
        }
    }
}

#[cfg(target_os = "linux")]
fn peak_memory_bytes() -> u64 {
    // VmHWM = peak resident set size.
    std::fs::read_to_string("/proc/self/status")
        .ok()
        .and_then(|status| {
            status.lines().find(|l| l.starts_with("VmHWM:")).and_then(|line| {
                line.split_whitespace().nth(1).and_then(|kb| kb.parse::<u64>().ok())
            })
        })
        .map(|kb| kb * 1024)
        .unwrap_or(0)
}

#[cfg(not(any(windows, target_os = "linux")))]
fn peak_memory_bytes() -> u64 {
    0
}

/// Total CPU time (user + kernel) consumed by all threads of this process, in nanoseconds.
#[cfg(windows)]
fn cpu_time_ns() -> u64 {
    #[repr(C)]
    #[derive(Default, Clone, Copy)]
    struct FileTime {
        low: u32,
        high: u32,
    }

    #[link(name = "kernel32")]
    extern "system" {
        fn GetCurrentProcess() -> isize;
        fn GetProcessTimes(process: isize, creation: *mut FileTime, exit: *mut FileTime, kernel: *mut FileTime, user: *mut FileTime) -> i32;
    }

    let (mut c, mut e, mut k, mut u) = (FileTime::default(), FileTime::default(), FileTime::default(), FileTime::default());
    unsafe {
        if GetProcessTimes(GetCurrentProcess(), &mut c, &mut e, &mut k, &mut u) == 0 {
            return 0;
        }
    }
    let to_u64 = |t: FileTime| ((t.high as u64) << 32) | t.low as u64;
    (to_u64(k) + to_u64(u)) * 100
}

#[cfg(target_os = "linux")]
fn cpu_time_ns() -> u64 {
    // Fields 14 (utime) and 15 (stime) of /proc/self/stat, in clock ticks (USER_HZ = 100 on Linux).
    std::fs::read_to_string("/proc/self/stat")
        .ok()
        .and_then(|stat| {
            let after = &stat[stat.rfind(')')? + 1..];
            let fields: Vec<&str> = after.split_whitespace().collect();
            let utime = fields.get(11)?.parse::<u64>().ok()?;
            let stime = fields.get(12)?.parse::<u64>().ok()?;
            Some((utime + stime) * 10_000_000)
        })
        .unwrap_or(0)
}

#[cfg(not(any(windows, target_os = "linux")))]
fn cpu_time_ns() -> u64 {
    0
}

fn json_escape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            c if (c as u32) < 0x20 => out.push_str(&format!("\\u{:04x}", c as u32)),
            c => out.push(c),
        }
    }
    out
}

// ---------------------------------------------------------------------------
// Main
// ---------------------------------------------------------------------------

struct Outcome {
    elapsed_ns: u128,
    cpu_ns: u64,
    valid: bool,
    checksum: u64,
}

/// One complete cycle: generate the text, count (timed), verify, release everything.
fn run_cycle(o: &Options, words: u64, report: bool) -> Outcome {
    let bytes = generate_text(words, o.vocabulary, o.seed as u32);
    let bounds = chunk_bounds(&bytes, o.threads);

    let (summary, elapsed_ns, cpu_ns) = match o.strategy {
        Strategy::Builtin => {
            // The text is pure ASCII, so it is valid UTF-8 (the check happens before the timer).
            let text = String::from_utf8(bytes).expect("generated text is ASCII");
            let cpu_before = cpu_time_ns();
            let start = Instant::now();
            let summary = measured_builtin(&text, &bounds, report);
            let elapsed = start.elapsed().as_nanos();
            (summary, elapsed, cpu_time_ns().saturating_sub(cpu_before))
        }
        Strategy::OpenAddressing => {
            let cpu_before = cpu_time_ns();
            let start = Instant::now();
            let summary = measured_open_addressing(&bytes, &bounds, report);
            let elapsed = start.elapsed().as_nanos();
            (summary, elapsed, cpu_time_ns().saturating_sub(cpu_before))
        }
    };

    let valid = summary.total == words && (words == 0 || summary.distinct > 0);
    let weighted: u64 = summary.top.iter().enumerate().map(|(r, c)| (r as u64 + 1) * c).sum();
    Outcome { elapsed_ns, cpu_ns, valid, checksum: summary.distinct * 100_000_000 + weighted }
}

/// Memory fields of RESULT; omitted when allocation tracking is compiled out (Track allocations = off).
fn memory_fields(heap_before: i64, heap_after: i64, allocated: u64) -> String {
    if cfg!(upt_no_alloc_tracking) {
        String::new()
    } else {
        format!(
            ",\"heapBeforeBytes\":{},\"heapAfterBytes\":{},\"leakedBytes\":{},\"allocatedBytes\":{}",
            heap_before,
            heap_after,
            heap_after - heap_before,
            allocated
        )
    }
}

fn main() {
    let o = match parse_args() {
        Ok(o) => o,
        Err(e) => {
            eprintln!("ERROR {}", e);
            std::process::exit(2);
        }
    };

    println!("READY");

    // Warm-up: the full measured section once on a small text, before the baseline.
    run_cycle(&o, 20_000, false);

    let heap_before = LIVE_BYTES.load(Ordering::SeqCst);
    let allocated_before = TOTAL_ALLOCATED.load(Ordering::SeqCst);
    let r = run_cycle(&o, o.words, true);
    let heap_after = LIVE_BYTES.load(Ordering::SeqCst);
    let allocated_after = TOTAL_ALLOCATED.load(Ordering::SeqCst);

    println!(
        "RESULT {{\"protocol\":1,\"language\":\"rust\",\"runtime\":\"{}\",\"threads\":{},\"operations\":{},\"checksum\":{},\"valid\":{},\"elapsedNs\":{},\"cpuTimeNs\":{},\"peakMemoryBytes\":{}{}}}",
        json_escape(env!("PUT_RUSTC_VERSION")),
        o.threads,
        o.words,
        r.checksum,
        r.valid,
        r.elapsed_ns,
        r.cpu_ns,
        peak_memory_bytes(),
        memory_fields(heap_before, heap_after, allocated_after - allocated_before)
    );
}
