//! Matrix multiplication benchmark — Rust implementation. See ../../SPEC.md.
//! Keep compatible with edition 2021 / Rust 1.70+ so every selectable toolchain can build it.
//! Plain safe Rust: slices and iterators (they let the compiler drop bounds checks and auto-vectorise),
//! no unsafe indexing, no SIMD intrinsics, no BLAS.
#![cfg_attr(upt_no_alloc_tracking, allow(dead_code, unused_imports))]

use std::alloc::{GlobalAlloc, Layout, System};
#[cfg(not(all(windows, target_env = "gnu")))]
use std::cell::Cell;
use std::sync::atomic::{AtomicI64, AtomicU64, AtomicUsize, Ordering};
use std::time::{Duration, Instant};

// ---------------------------------------------------------------------------
// Counting allocator: lets us measure heap usage and leaks precisely (same design as the binary-trees test).
// Every thread owns its own cache-line-padded counter slot that only it writes to (plain load + store, no locked
// instruction), so counting adds almost no cost and no contention between threads. Reading sums all slots, which
// keeps the totals exact (memory freed by another thread simply shows up as a negative amount in that thread's slot).
// ---------------------------------------------------------------------------

struct CountingAllocator;

#[repr(align(64))]
struct Slot {
    live: AtomicI64,
    total: AtomicU64,
}

const SLOT_COUNT: usize = 1024;
#[allow(clippy::declare_interior_mutable_const)]
const EMPTY_SLOT: Slot = Slot { live: AtomicI64::new(0), total: AtomicU64::new(0) };
static SLOTS: [Slot; SLOT_COUNT] = [EMPTY_SLOT; SLOT_COUNT];
/// Shared slot (atomic read-modify-write) for threads beyond SLOT_COUNT or during thread teardown.
static SHARED: Slot = EMPTY_SLOT;
static NEXT_SLOT: AtomicUsize = AtomicUsize::new(0);

#[cfg(not(all(windows, target_env = "gnu")))]
thread_local! {
    // const-initialised and without destructor: safe to use from inside the allocator.
    static MY_SLOT: Cell<usize> = const { Cell::new(usize::MAX) };
}

/// This thread's private slot, or None when it has to use the shared atomic slot.
#[cfg(not(all(windows, target_env = "gnu")))]
fn own_slot() -> Option<&'static Slot> {
    let index = MY_SLOT
        .try_with(|slot| {
            let mut v = slot.get();
            if v == usize::MAX {
                v = NEXT_SLOT.fetch_add(1, Ordering::Relaxed);
                slot.set(v);
            }
            v
        })
        .unwrap_or(usize::MAX);
    SLOTS.get(index)
}

/// On the Windows GNU toolchain `thread_local!` is emulated through a slow function call; the native Windows TLS
/// slot is a cheap read from the thread block.
#[cfg(all(windows, target_env = "gnu"))]
fn own_slot() -> Option<&'static Slot> {
    use std::ffi::c_void;
    use std::sync::atomic::AtomicU32;

    #[link(name = "kernel32")]
    extern "system" {
        fn TlsAlloc() -> u32;
        fn TlsFree(index: u32) -> i32;
        fn TlsGetValue(index: u32) -> *mut c_void;
        fn TlsSetValue(index: u32, value: *mut c_void) -> i32;
    }

    static TLS_INDEX: AtomicU32 = AtomicU32::new(u32::MAX);
    let mut tls = TLS_INDEX.load(Ordering::Acquire);
    if tls == u32::MAX {
        let fresh = unsafe { TlsAlloc() };
        tls = match TLS_INDEX.compare_exchange(u32::MAX, fresh, Ordering::AcqRel, Ordering::Acquire) {
            Ok(_) => fresh,
            Err(existing) => {
                unsafe { TlsFree(fresh) };
                existing
            }
        };
    }

    // Stored as slot + 1 so that 0 (the initial value) means "not assigned yet".
    let mut stored = unsafe { TlsGetValue(tls) } as usize;
    if stored == 0 {
        stored = NEXT_SLOT.fetch_add(1, Ordering::Relaxed) + 1;
        unsafe { TlsSetValue(tls, stored as *mut c_void) };
    }
    SLOTS.get(stored - 1)
}

#[inline]
fn add_live(delta: i64, allocated: u64) {
    match own_slot() {
        Some(s) => {
            // Single writer per slot: a plain load + store is enough and avoids a locked instruction.
            s.live.store(s.live.load(Ordering::Relaxed) + delta, Ordering::Relaxed);
            if allocated > 0 {
                s.total.store(s.total.load(Ordering::Relaxed) + allocated, Ordering::Relaxed);
            }
        }
        None => {
            SHARED.live.fetch_add(delta, Ordering::Relaxed);
            SHARED.total.fetch_add(allocated, Ordering::Relaxed);
        }
    }
}

fn track_alloc(size: usize) {
    add_live(size as i64, size as u64);
}

fn live_bytes() -> i64 {
    SLOTS.iter().chain(std::iter::once(&SHARED)).map(|s| s.live.load(Ordering::SeqCst)).sum()
}

fn total_allocated() -> u64 {
    SLOTS.iter().chain(std::iter::once(&SHARED)).map(|s| s.total.load(Ordering::SeqCst)).sum()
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
        add_live(-(layout.size() as i64), 0);
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        let new_ptr = System.realloc(ptr, layout, new_size);
        if !new_ptr.is_null() {
            let old = layout.size();
            add_live(new_size as i64 - old as i64, if new_size > old { (new_size - old) as u64 } else { 0 });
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
    Naive,
    Ikj,
    Blocked,
}

struct Options {
    threads: usize,
    n: usize,
    seed: u32,
    strategy: Strategy,
}

fn parse_u64(text: &str, name: &str, min: u64, max: u64) -> Result<u64, String> {
    match text.parse::<u64>() {
        Ok(v) if v >= min && v <= max => Ok(v),
        _ => Err(format!("{} must be an integer between {} and {}", name, min, max)),
    }
}

fn parse_args() -> Result<Options, String> {
    let mut o = Options { threads: 1, n: 1024, seed: 42, strategy: Strategy::Ikj };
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
                    "n" => o.n = parse_u64(value, "n", 1, 4096)? as usize,
                    "seed" => o.seed = parse_u64(value, "seed", 1, 4_294_967_295)? as u32,
                    "strategy" => {
                        o.strategy = match value {
                            "naive" => Strategy::Naive,
                            "ikj" => Strategy::Ikj,
                            "blocked" => Strategy::Blocked,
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
// Data
// ---------------------------------------------------------------------------

/// Fills A, then B (index order) with (xorshift32 % 17) - 8: small whole numbers, so every product and sum is exact.
fn generate(n: usize, seed: u32) -> (Vec<f64>, Vec<f64>) {
    let mut x = seed;
    let mut next = move || {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        ((x % 17) as i32 - 8) as f64
    };
    let a: Vec<f64> = (0..n * n).map(|_| next()).collect();
    let b: Vec<f64> = (0..n * n).map(|_| next()).collect();
    (a, b)
}

// ---------------------------------------------------------------------------
// Strategies. Each computes the rows of C held in `c` (rows first_row .. first_row + c.len() / n).
// ---------------------------------------------------------------------------

// <strategy:naive>
/// Textbook i-j-k order: walks B column by column (stride n), so large matrices miss the cache on almost every step.
#[inline(never)]
fn multiply_naive(a: &[f64], b: &[f64], c: &mut [f64], n: usize, first_row: usize, rows_done: &AtomicUsize) {
    for (local, c_row) in c.chunks_exact_mut(n).enumerate() {
        let i = first_row + local;
        let a_row = &a[i * n..i * n + n];
        for (j, c_ij) in c_row.iter_mut().enumerate() {
            let mut sum = 0.0;
            for (k, &a_ik) in a_row.iter().enumerate() {
                sum += a_ik * b[k * n + j];
            }
            *c_ij = sum;
        }
        rows_done.fetch_add(1, Ordering::Relaxed);
    }
}
// </strategy:naive>

// <strategy:ikj>
/// Same work in i-k-j order: every array is read row by row and the inner loop is a simple
/// `c_row[j] += a * b_row[j]` over two slices, which the compiler vectorises.
#[inline(never)]
fn multiply_ikj(a: &[f64], b: &[f64], c: &mut [f64], n: usize, first_row: usize, rows_done: &AtomicUsize) {
    for (local, c_row) in c.chunks_exact_mut(n).enumerate() {
        let i = first_row + local;
        let a_row = &a[i * n..i * n + n];
        for (k, &a_ik) in a_row.iter().enumerate() {
            let b_row = &b[k * n..k * n + n];
            for (c_ij, &b_kj) in c_row.iter_mut().zip(b_row) {
                *c_ij += a_ik * b_kj;
            }
        }
        rows_done.fetch_add(1, Ordering::Relaxed);
    }
}
// </strategy:ikj>

// <strategy:blocked>
const BLOCK: usize = 64;

/// Tiled i-k-j with 64 x 64 blocks, so the pieces of A, B and C being combined stay in the CPU cache.
#[inline(never)]
fn multiply_blocked(a: &[f64], b: &[f64], c: &mut [f64], n: usize, first_row: usize, rows_done: &AtomicUsize) {
    let rows = c.len() / n;
    let mut ii = 0;
    while ii < rows {
        let i_end = (ii + BLOCK).min(rows);
        let mut kk = 0;
        while kk < n {
            let k_end = (kk + BLOCK).min(n);
            let mut jj = 0;
            while jj < n {
                let j_end = (jj + BLOCK).min(n);
                for local in ii..i_end {
                    let i = first_row + local;
                    let a_part = &a[i * n + kk..i * n + k_end];
                    let c_part = &mut c[local * n + jj..local * n + j_end];
                    for (k, &a_ik) in (kk..k_end).zip(a_part) {
                        let b_part = &b[k * n + jj..k * n + j_end];
                        for (c_ij, &b_kj) in c_part.iter_mut().zip(b_part) {
                            *c_ij += a_ik * b_kj;
                        }
                    }
                }
                jj += BLOCK;
            }
            kk += BLOCK;
        }
        rows_done.fetch_add(i_end - ii, Ordering::Relaxed);
        ii += BLOCK;
    }
}
// </strategy:blocked>

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

/// Splits the rows of C over the threads (thread t: rows n*t/T .. n*(t+1)/T) and multiplies.
fn multiply(a: &[f64], b: &[f64], c: &mut [f64], n: usize, threads: usize, strategy: Strategy, report: bool) {
    let rows_done = AtomicUsize::new(0);
    let remaining = AtomicUsize::new(threads);
    let main_thread = std::thread::current();
    if report {
        println!("PROGRESS 0 {}", n);
    }

    std::thread::scope(|scope| {
        let mut rest: &mut [f64] = c;
        for t in 0..threads {
            let first = n * t / threads;
            let last = n * (t + 1) / threads;
            let (mine, tail) = std::mem::take(&mut rest).split_at_mut((last - first) * n);
            rest = tail;
            let (rows_done, remaining, main_thread) = (&rows_done, &remaining, main_thread.clone());
            scope.spawn(move || {
                match strategy {
                    Strategy::Naive => multiply_naive(a, b, mine, n, first, rows_done),
                    Strategy::Ikj => multiply_ikj(a, b, mine, n, first, rows_done),
                    Strategy::Blocked => multiply_blocked(a, b, mine, n, first, rows_done),
                }
                if remaining.fetch_sub(1, Ordering::AcqRel) == 1 {
                    main_thread.unpark();
                }
            });
        }

        while remaining.load(Ordering::Acquire) > 0 {
            std::thread::park_timeout(Duration::from_millis(250));
            if report && remaining.load(Ordering::Acquire) > 0 {
                println!("PROGRESS {} {}", rows_done.load(Ordering::Relaxed), n);
            }
        }
    });

    if report {
        println!("PROGRESS {} {}", n, n);
    }
}

/// Checksum = Σ C[i][j] · ((i·31 + j·17) % 13 + 1) over the exact whole numbers in C; also reports whether every
/// value really is a whole number.
fn verify(c: &[f64], n: usize) -> (i64, bool) {
    let mut checksum: i64 = 0;
    let mut whole = true;
    for (i, row) in c.chunks_exact(n).enumerate() {
        for (j, &v) in row.iter().enumerate() {
            if !(v.is_finite() && v.fract() == 0.0) {
                whole = false;
            }
            let weight = ((i * 31 + j * 17) % 13 + 1) as i64;
            checksum = checksum.wrapping_add((v as i64).wrapping_mul(weight));
        }
    }
    (checksum, whole)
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

    // Warm-up: a 64 x 64 multiplication with the same strategy and thread count, before the baseline.
    {
        let (a, b) = generate(64, o.seed);
        let mut c = vec![0.0; 64 * 64];
        multiply(&a, &b, &mut c, 64, o.threads, o.strategy, false);
    }

    let n = o.n;
    let heap_before = live_bytes();
    let allocated_before = total_allocated();
    let (a, b) = generate(n, o.seed);
    let mut c = vec![0.0f64; n * n];

    let cpu_before = cpu_time_ns();
    let start = Instant::now();
    multiply(&a, &b, &mut c, n, o.threads, o.strategy, true);
    let elapsed = start.elapsed().as_nanos();
    let cpu_ns = cpu_time_ns().saturating_sub(cpu_before);

    let (checksum, valid) = verify(&c, n);
    let allocated_after = total_allocated();
    drop((a, b, c));
    let heap_after = live_bytes();

    println!(
        "RESULT {{\"protocol\":1,\"language\":\"rust\",\"runtime\":\"{}\",\"threads\":{},\"operations\":{},\"checksum\":{},\"valid\":{},\"elapsedNs\":{},\"cpuTimeNs\":{},\"peakMemoryBytes\":{}{}}}",
        json_escape(env!("PUT_RUSTC_VERSION")),
        o.threads,
        (n as u64) * (n as u64) * (n as u64),
        checksum,
        valid,
        elapsed,
        cpu_ns,
        peak_memory_bytes(),
        memory_fields(heap_before, heap_after, allocated_after - allocated_before)
    );
}
