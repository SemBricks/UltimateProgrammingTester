//! Binary trees benchmark — Rust implementation. See ../../SPEC.md.
//! Keep compatible with edition 2021 / Rust 1.70+ so every selectable toolchain can build it.
#![cfg_attr(upt_no_alloc_tracking, allow(dead_code, unused_imports))]

use std::alloc::{GlobalAlloc, Layout, System};
#[cfg(not(all(windows, target_env = "gnu")))]
use std::cell::Cell;
use std::sync::atomic::{AtomicI64, AtomicU64, AtomicUsize, Ordering};
use std::sync::Barrier;
use std::time::Instant;

// ---------------------------------------------------------------------------
// Counting allocator: lets us measure heap usage and leaks precisely.
// This test allocates tens of millions of nodes from many threads at once. Every thread therefore owns its own
// cache-line-padded counter slot that only it writes to (plain load + store, no locked instruction), so counting adds
// almost no cost and no contention between threads. Reading sums all slots, which keeps the totals exact (memory
// freed by another thread simply shows up as a negative amount in that thread's slot).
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

/// On the Windows GNU toolchain `thread_local!` is emulated through a slow function call, which would dominate
/// the cost of counting tens of millions of allocations (and stop them from scaling over threads). The native
/// Windows TLS slot is a cheap read from the thread block.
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
    Heap,
    Arena,
}

struct Options {
    threads: usize,
    depth: u32,
    strategy: Strategy,
}

fn parse_u64(text: &str, name: &str, min: u64, max: u64) -> Result<u64, String> {
    match text.parse::<u64>() {
        Ok(v) if v >= min && v <= max => Ok(v),
        _ => Err(format!("{} must be an integer between {} and {}", name, min, max)),
    }
}

fn parse_args() -> Result<Options, String> {
    let mut o = Options { threads: 1, depth: 18, strategy: Strategy::Heap };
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
                    "depth" => o.depth = parse_u64(value, "depth", 6, 22)? as u32,
                    "strategy" => {
                        o.strategy = match value {
                            "heap" => Strategy::Heap,
                            "arena" => Strategy::Arena,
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

// <strategy:heap>
/// One normal heap allocation (Box) per node; dropping the root frees the whole tree.
struct Node {
    left: Option<Box<Node>>,
    right: Option<Box<Node>>,
}

#[inline(never)]
fn bottom_up_tree(depth: u32) -> Box<Node> {
    if depth > 0 {
        Box::new(Node { left: Some(bottom_up_tree(depth - 1)), right: Some(bottom_up_tree(depth - 1)) })
    } else {
        Box::new(Node { left: None, right: None })
    }
}

#[inline(never)]
fn check(node: &Node) -> u64 {
    match (&node.left, &node.right) {
        (Some(left), Some(right)) => 1 + check(left) + check(right),
        _ => 1,
    }
}
// </strategy:heap>

// <strategy:arena>
/// No per-node allocation: nodes are indices into two int32 arrays owned by one thread (-1 = no child).
struct Arena {
    left: Vec<i32>,
    right: Vec<i32>,
    next: usize,
}

impl Arena {
    fn new(nodes: usize) -> Arena {
        Arena { left: vec![-1; nodes], right: vec![-1; nodes], next: 0 }
    }
}

#[inline(never)]
fn bottom_up_tree_arena(arena: &mut Arena, depth: u32) -> i32 {
    let idx = arena.next;
    arena.next += 1;
    if depth > 0 {
        let left = bottom_up_tree_arena(arena, depth - 1);
        let right = bottom_up_tree_arena(arena, depth - 1);
        arena.left[idx] = left;
        arena.right[idx] = right;
    } else {
        arena.left[idx] = -1;
        arena.right[idx] = -1;
    }
    idx as i32
}

#[inline(never)]
fn check_arena(arena: &Arena, idx: i32) -> u64 {
    let i = idx as usize;
    let left = arena.left[i];
    if left < 0 {
        1
    } else {
        1 + check_arena(arena, left) + check_arena(arena, arena.right[i])
    }
}
// </strategy:arena>

// ---------------------------------------------------------------------------
// Measured section
// ---------------------------------------------------------------------------

const MIN_DEPTH: u32 = 4;

fn nodes(depth: u32) -> u64 {
    (1u64 << (depth + 1)) - 1
}

/// Independent formula for the expected total (stretch + long-lived + every iteration tree).
fn expected_nodes(max_depth: u32) -> u64 {
    let mut total = nodes(max_depth + 1) + nodes(max_depth);
    let mut d = MIN_DEPTH;
    while d <= max_depth {
        total += (1u64 << (max_depth - d + MIN_DEPTH)) * nodes(d);
        d += 2;
    }
    total
}

fn progress(report: bool, done: usize, total: usize) {
    if report {
        println!("PROGRESS {} {}", done, total);
    }
}

/// Builds and checks this worker's share of every depth level. Workers live for the whole of step 3 so that each
/// owns exactly ONE arena (sized for the largest tree it builds); a barrier separates the depth levels.
fn worker(t: usize, threads: usize, max_depth: u32, strategy: Strategy, sums: &[AtomicU64], barrier: &Barrier) {
    let mut arena = if strategy == Strategy::Arena { Some(Arena::new(nodes(max_depth) as usize)) } else { None };
    let mut level = 0;
    let mut d = MIN_DEPTH;
    while d <= max_depth {
        let iterations = 1u64 << (max_depth - d + MIN_DEPTH);
        let from = iterations * t as u64 / threads as u64;
        let to = iterations * (t as u64 + 1) / threads as u64;
        let mut sum = 0u64;
        for _ in from..to {
            match arena.as_mut() {
                None => {
                    let tree = bottom_up_tree(d);
                    sum += check(&tree);
                }
                Some(a) => {
                    a.next = 0; // discard the previous tree
                    let root = bottom_up_tree_arena(a, d);
                    sum += check_arena(a, root);
                }
            }
        }
        sums[level].fetch_add(sum, Ordering::Relaxed);
        barrier.wait();
        level += 1;
        d += 2;
    }
}

/// Steps 1-4 of the spec; returns the total of all checks and the effective maximum depth.
fn run_algorithm(n: u32, threads: usize, strategy: Strategy, report: bool) -> (u64, u32) {
    let max_depth = (MIN_DEPTH + 2).max(n);
    let levels = ((max_depth - MIN_DEPTH) / 2 + 1) as usize;
    let total_steps = 3 + levels;
    progress(report, 0, total_steps);

    // 1. Stretch tree: build, check, discard.
    let mut checksum = match strategy {
        Strategy::Heap => check(&bottom_up_tree(max_depth + 1)),
        Strategy::Arena => {
            let mut arena = Arena::new(nodes(max_depth + 1) as usize);
            let root = bottom_up_tree_arena(&mut arena, max_depth + 1);
            check_arena(&arena, root)
        }
    };
    progress(report, 1, total_steps);

    // 2. Long-lived tree, kept alive until step 4.
    let long_heap = if strategy == Strategy::Heap { Some(bottom_up_tree(max_depth)) } else { None };
    let long_arena = if strategy == Strategy::Arena {
        let mut arena = Arena::new(nodes(max_depth) as usize);
        let root = bottom_up_tree_arena(&mut arena, max_depth);
        Some((arena, root))
    } else {
        None
    };
    progress(report, 2, total_steps);

    // 3. Short-lived trees, depth level by depth level, spread over the worker threads.
    let sums: Vec<AtomicU64> = (0..levels).map(|_| AtomicU64::new(0)).collect();
    let barrier = Barrier::new(threads + 1);
    std::thread::scope(|scope| {
        for t in 0..threads {
            let (sums, barrier) = (&sums, &barrier);
            scope.spawn(move || worker(t, threads, max_depth, strategy, sums, barrier));
        }
        for level in 0..levels {
            barrier.wait();
            progress(report, 3 + level, total_steps);
        }
    });
    checksum += sums.iter().map(|s| s.load(Ordering::Relaxed)).sum::<u64>();

    // 4. Check the long-lived tree, then discard it (dropped at the end of this function).
    if let Some(tree) = long_heap {
        checksum += check(&tree);
    }
    if let Some((arena, root)) = long_arena {
        checksum += check_arena(&arena, root);
    }
    progress(report, total_steps, total_steps);
    (checksum, max_depth)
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

    // Warm-up: the whole algorithm once with depth 6, before the baseline.
    run_algorithm(6, o.threads, o.strategy, false);

    let heap_before = live_bytes();
    let allocated_before = total_allocated();
    let cpu_before = cpu_time_ns();
    let start = Instant::now();
    let (checksum, max_depth) = run_algorithm(o.depth, o.threads, o.strategy, true);
    let elapsed = start.elapsed().as_nanos();
    let cpu_ns = cpu_time_ns().saturating_sub(cpu_before);
    let heap_after = live_bytes();
    let allocated_after = total_allocated();
    let valid = checksum == expected_nodes(max_depth);

    println!(
        "RESULT {{\"protocol\":1,\"language\":\"rust\",\"runtime\":\"{}\",\"threads\":{},\"operations\":{},\"checksum\":{},\"valid\":{},\"elapsedNs\":{},\"cpuTimeNs\":{},\"peakMemoryBytes\":{}{}}}",
        json_escape(env!("PUT_RUSTC_VERSION")),
        o.threads,
        checksum,
        checksum,
        valid,
        elapsed,
        cpu_ns,
        peak_memory_bytes(),
        memory_fields(heap_before, heap_after, allocated_after - allocated_before)
    );
}
