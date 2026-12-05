//! Recursion benchmark — Rust implementation. See ../../SPEC.md.
//! Keep compatible with edition 2021 / Rust 1.70+ so every selectable toolchain can build it.
//! Plain safe Rust recursion on 64-bit integers; every computation runs on a worker thread with a 256 MB stack.
#![cfg_attr(upt_no_alloc_tracking, allow(dead_code, unused_imports))]

use std::alloc::{GlobalAlloc, Layout, System};
#[cfg(not(all(windows, target_env = "gnu")))]
use std::cell::Cell;
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, AtomicUsize, Ordering};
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
    Fibonacci,
    Ackermann,
    ExplicitStack,
}

struct Options {
    threads: usize,
    fib: u64,
    ackermann: u64,
    repeat: usize,
    strategy: Strategy,
}

fn parse_u64(text: &str, name: &str, min: u64, max: u64) -> Result<u64, String> {
    match text.parse::<u64>() {
        Ok(v) if v >= min && v <= max => Ok(v),
        _ => Err(format!("{} must be an integer between {} and {}", name, min, max)),
    }
}

fn parse_args() -> Result<Options, String> {
    let mut o = Options { threads: 1, fib: 32, ackermann: 9, repeat: 16, strategy: Strategy::Fibonacci };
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
                    "fib" => o.fib = parse_u64(value, "fib", 1, 45)?,
                    "ackermann" => o.ackermann = parse_u64(value, "ackermann", 0, 12)?,
                    "repeat" => o.repeat = parse_u64(value, "repeat", 1, 1024)? as usize,
                    "strategy" => {
                        o.strategy = match value {
                            "fibonacci" => Strategy::Fibonacci,
                            "ackermann" => Strategy::Ackermann,
                            "explicitstack" => Strategy::ExplicitStack,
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
// Strategies
// ---------------------------------------------------------------------------

// <strategy:fibonacci>
/// Naive recursive Fibonacci: millions of tiny calls.
#[inline(never)]
fn fib(n: u64) -> u64 {
    if n < 2 {
        n
    } else {
        fib(n - 1) + fib(n - 2)
    }
}
// </strategy:fibonacci>

// <strategy:ackermann>
/// The Ackermann function, called as ack(3, m): very deep recursion (about 2^(m+3) nested calls).
#[inline(never)]
fn ack(m: u64, n: u64) -> u64 {
    if m == 0 {
        n + 1
    } else if n == 0 {
        ack(m - 1, 1)
    } else {
        ack(m - 1, ack(m, n - 1))
    }
}
// </strategy:ackermann>

// <strategy:explicitstack>
/// The same Fibonacci tree walked with a manual stack instead of recursive calls.
#[inline(never)]
fn fib_stack(n: u64) -> u64 {
    let mut stack: Vec<u64> = Vec::with_capacity(n as usize + 2);
    stack.push(n);
    let mut sum = 0;
    while let Some(k) = stack.pop() {
        if k < 2 {
            sum += k;
        } else {
            stack.push(k - 1);
            stack.push(k - 2);
        }
    }
    sum
}
// </strategy:explicitstack>

// ---------------------------------------------------------------------------
// Expected values (simple formulas, used only for verification)
// ---------------------------------------------------------------------------

/// Calls of ack(3, m) for m = 0..12 (see reference/reference.py).
const ACK_CALLS: [u64; 13] = [
    15, 106, 541, 2432, 10307, 42438, 172233, 693964, 2785999, 11164370, 44698325, 178875096, 715664091,
];

fn fib_loop(n: u64) -> u64 {
    let (mut a, mut b) = (0u64, 1u64);
    for _ in 0..n {
        let next = a + b;
        a = b;
        b = next;
    }
    a
}

fn expected_value(strategy: Strategy, input: u64) -> u64 {
    match strategy {
        Strategy::Ackermann => (1u64 << (input + 3)) - 3,
        _ => fib_loop(input),
    }
}

fn calls_per_computation(strategy: Strategy, input: u64) -> u64 {
    match strategy {
        Strategy::Ackermann => ACK_CALLS[input as usize],
        _ => 2 * fib_loop(input + 1) - 1,
    }
}

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

/// Runs repetitions [R·t/T, R·(t+1)/T) on each of T worker threads with a 256 MB stack; repetition r reads its input
/// from inputs[r]. Returns (sum of results, every result was the expected value).
fn compute(inputs: &[u64], threads: usize, strategy: Strategy, expected: u64, report: bool) -> (u64, bool) {
    const STACK_SIZE: usize = 256 * 1024 * 1024;
    let repeat = inputs.len();
    let done = AtomicUsize::new(0);
    let remaining = AtomicUsize::new(threads);
    let all_ok = AtomicBool::new(true);
    let checksum = AtomicU64::new(0);
    let main_thread = std::thread::current();
    if report {
        println!("PROGRESS 0 {}", repeat);
    }

    std::thread::scope(|scope| {
        for t in 0..threads {
            let first = repeat * t / threads;
            let last = repeat * (t + 1) / threads;
            let (done, remaining, all_ok, checksum, main_thread) = (&done, &remaining, &all_ok, &checksum, main_thread.clone());
            std::thread::Builder::new()
                .stack_size(STACK_SIZE)
                .spawn_scoped(scope, move || {
                    let mut sum = 0u64;
                    let mut ok = true;
                    for input in &inputs[first..last] {
                        // Read the input from memory every repetition (black_box: the optimizer may not assume it is
                        // the same value), so no repetition can be skipped or hoisted out of the loop.
                        let value = std::hint::black_box(*input);
                        let result = match strategy {
                            Strategy::Fibonacci => fib(value),
                            Strategy::Ackermann => ack(3, value),
                            Strategy::ExplicitStack => fib_stack(value),
                        };
                        ok &= result == expected;
                        sum = sum.wrapping_add(result);
                        done.fetch_add(1, Ordering::Relaxed);
                    }
                    checksum.fetch_add(sum, Ordering::Relaxed);
                    if !ok {
                        all_ok.store(false, Ordering::Relaxed);
                    }
                    if remaining.fetch_sub(1, Ordering::AcqRel) == 1 {
                        main_thread.unpark();
                    }
                })
                .expect("could not start a worker thread");
        }

        while remaining.load(Ordering::Acquire) > 0 {
            std::thread::park_timeout(Duration::from_millis(250));
            if report && remaining.load(Ordering::Acquire) > 0 {
                println!("PROGRESS {} {}", done.load(Ordering::Relaxed), repeat);
            }
        }
    });

    if report {
        println!("PROGRESS {} {}", repeat, repeat);
    }
    (checksum.load(Ordering::Relaxed), all_ok.load(Ordering::Relaxed))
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
    let input = if o.strategy == Strategy::Ackermann { o.ackermann } else { o.fib };

    // Warm-up: the same strategy with n = 20 / m = 5, R = T, same thread count, before the baseline.
    {
        let warm_input = if o.strategy == Strategy::Ackermann { 5 } else { 20 };
        let inputs = vec![warm_input; o.threads];
        compute(&inputs, o.threads, o.strategy, expected_value(o.strategy, warm_input), false);
    }

    let heap_before = live_bytes();
    let allocated_before = total_allocated();
    let expected = expected_value(o.strategy, input);
    let inputs: Vec<u64> = vec![input; o.repeat];

    let cpu_before = cpu_time_ns();
    let start = Instant::now();
    let (checksum, all_ok) = compute(&inputs, o.threads, o.strategy, expected, true);
    let elapsed = start.elapsed().as_nanos();
    let cpu_ns = cpu_time_ns().saturating_sub(cpu_before);

    let valid = all_ok && checksum == expected.wrapping_mul(o.repeat as u64);
    let allocated_after = total_allocated();
    drop(inputs);
    let heap_after = live_bytes();

    println!(
        "RESULT {{\"protocol\":1,\"language\":\"rust\",\"runtime\":\"{}\",\"threads\":{},\"operations\":{},\"checksum\":{},\"valid\":{},\"elapsedNs\":{},\"cpuTimeNs\":{},\"peakMemoryBytes\":{}{}}}",
        json_escape(env!("PUT_RUSTC_VERSION")),
        o.threads,
        calls_per_computation(o.strategy, input) * o.repeat as u64,
        checksum,
        valid,
        elapsed,
        cpu_ns,
        peak_memory_bytes(),
        memory_fields(heap_before, heap_after, allocated_after - allocated_before)
    );
}
