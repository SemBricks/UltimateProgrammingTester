//! Count loop benchmark — Rust implementation.
//! Keep compatible with edition 2021 / Rust 1.66+ so every selectable toolchain can build it.
#![cfg_attr(upt_no_alloc_tracking, allow(dead_code, unused_imports))]

use std::alloc::{GlobalAlloc, Layout, System};
use std::sync::atomic::{AtomicI64, AtomicU64, Ordering};
use std::time::{Duration, Instant};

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
enum Mode {
    Opaque,
    Plain,
}

struct Options {
    threads: u64,
    x: u64,
    y: u64,
    mode: Mode,
}

fn parse_u64(text: &str, name: &str, min: u64, max: u64) -> Result<u64, String> {
    match text.parse::<u64>() {
        Ok(v) if v >= min && v <= max => Ok(v),
        _ => Err(format!("{} must be an integer between {} and {}", name, min, max)),
    }
}

fn parse_args() -> Result<Options, String> {
    let mut o = Options { threads: 1, x: 1_000_000, y: 1_000_000, mode: Mode::Opaque };
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--threads" => {
                let v = args.next().ok_or("--threads needs a value")?;
                o.threads = parse_u64(&v, "threads", 1, 4096)?;
            }
            "--param" => {
                let kv = args.next().ok_or("--param needs key=value")?;
                let (key, value) = kv.split_once('=').ok_or("--param needs key=value")?;
                match key {
                    "x" => o.x = parse_u64(value, "x", 1, 1_000_000_000)?,
                    "y" => o.y = parse_u64(value, "y", 1, 1_000_000_000)?,
                    "mode" => {
                        o.mode = match value {
                            "opaque" => Mode::Opaque,
                            "plain" => Mode::Plain,
                            _ => return Err(format!("unknown mode '{}'", value)),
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
// Workload
// ---------------------------------------------------------------------------

// <strategy:opaque>
/// Every increment is a volatile read + volatile write of a local, so the optimizer must do
/// the work. Mirrors Volatile.Read/Volatile.Write in the C# implementation.
#[inline(never)]
fn count_opaque(from: u64, to: u64, y: u64, progress: &AtomicU64) -> u64 {
    let mut counter: u64 = 0;
    for _ in from..to {
        for _ in 0..y {
            unsafe {
                let next = std::ptr::read_volatile(&counter) + 1;
                std::ptr::write_volatile(&mut counter, next);
            }
        }
        progress.fetch_add(1, Ordering::Relaxed);
    }
    counter
}
// </strategy:opaque>

// <strategy:plain>
/// Ordinary counter: the optimizer is free to do whatever it can.
#[inline(never)]
fn count_plain(from: u64, to: u64, y: u64, progress: &AtomicU64) -> u64 {
    let mut counter: u64 = 0;
    for _ in from..to {
        for _ in 0..y {
            counter += 1;
        }
        progress.fetch_add(1, Ordering::Relaxed);
    }
    counter
}
// </strategy:plain>

fn execute(threads: u64, x: u64, y: u64, mode: Mode, report_progress: bool) -> u64 {
    let progress = AtomicU64::new(0);
    let remaining = AtomicU64::new(threads);
    let main_thread = std::thread::current();

    std::thread::scope(|scope| {
        let mut handles = Vec::with_capacity(threads as usize);
        for t in 0..threads {
            let from = ((x as u128) * (t as u128) / (threads as u128)) as u64;
            let to = ((x as u128) * ((t + 1) as u128) / (threads as u128)) as u64;
            let progress = &progress;
            let remaining = &remaining;
            let main_thread = main_thread.clone();
            handles.push(scope.spawn(move || {
                let count = match mode {
                    Mode::Opaque => count_opaque(from, to, y, progress),
                    Mode::Plain => count_plain(from, to, y, progress),
                };
                if remaining.fetch_sub(1, Ordering::AcqRel) == 1 {
                    main_thread.unpark();
                }
                count
            }));
        }

        while remaining.load(Ordering::Acquire) > 0 {
            std::thread::park_timeout(Duration::from_millis(250));
            if report_progress {
                println!("PROGRESS {} {}", progress.load(Ordering::Relaxed), x);
            }
        }

        let mut total: u64 = 0;
        for handle in handles {
            total += handle.join().expect("worker thread panicked");
        }
        total
    })
}

// ---------------------------------------------------------------------------
// OS memory statistics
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

    // Warm-up with a tiny workload: initialises threading and stdout buffers so the
    // baseline below is not polluted by one-time runtime allocations.
    execute(o.threads, o.threads, 1, o.mode, false);

    let heap_before = LIVE_BYTES.load(Ordering::SeqCst);
    let allocated_before = TOTAL_ALLOCATED.load(Ordering::SeqCst);

    let cpu_before = cpu_time_ns();
    let start = Instant::now();
    let checksum = execute(o.threads, o.x, o.y, o.mode, true);
    let elapsed = start.elapsed();
    let cpu_after = cpu_time_ns();

    let allocated_after = TOTAL_ALLOCATED.load(Ordering::SeqCst);
    let heap_after = LIVE_BYTES.load(Ordering::SeqCst);
    let operations = o.x * o.y;

    println!(
        "RESULT {{\"protocol\":1,\"language\":\"rust\",\"runtime\":\"{}\",\"threads\":{},\"operations\":{},\"checksum\":{},\"valid\":{},\"elapsedNs\":{},\"cpuTimeNs\":{},\"peakMemoryBytes\":{}{}}}",
        json_escape(env!("PUT_RUSTC_VERSION")),
        o.threads,
        operations,
        checksum,
        checksum == operations,
        elapsed.as_nanos(),
        cpu_after.saturating_sub(cpu_before),
        peak_memory_bytes(),
        memory_fields(heap_before, heap_after, allocated_after - allocated_before)
    );
}
