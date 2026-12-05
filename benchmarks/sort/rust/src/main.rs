//! Sort benchmark — Rust implementation. See ../../SPEC.md.
//! Keep compatible with edition 2021 / Rust 1.70+ so every selectable toolchain can build it.
#![cfg_attr(upt_no_alloc_tracking, allow(dead_code, unused_imports))]

use std::alloc::{GlobalAlloc, Layout, System};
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
enum Algo {
    Builtin,
    Quick,
    Merge,
    Radix,
    Bubble,
}

struct Options {
    threads: u64,
    n: u64,
    seed: u64,
    algo: Algo,
}

fn parse_u64(text: &str, name: &str, min: u64, max: u64) -> Result<u64, String> {
    match text.parse::<u64>() {
        Ok(v) if v >= min && v <= max => Ok(v),
        _ => Err(format!("{} must be an integer between {} and {}", name, min, max)),
    }
}

fn parse_args() -> Result<Options, String> {
    let mut o = Options { threads: 1, n: 10_000_000, seed: 42, algo: Algo::Builtin };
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
                    "n" => o.n = parse_u64(value, "n", 1, 200_000_000)?,
                    "seed" => o.seed = parse_u64(value, "seed", 1, 4_294_967_295)?,
                    "algorithm" => {
                        o.algo = match value {
                            "builtin" => Algo::Builtin,
                            "quicksort" => Algo::Quick,
                            "mergesort" => Algo::Merge,
                            "radixsort" => Algo::Radix,
                            "bubblesort" => Algo::Bubble,
                            _ => return Err(format!("unknown algorithm '{}'", value)),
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

// <strategy:builtin>
/// The Rust standard library sort for integers: `sort_unstable` (pattern-defeating quicksort /
/// ipnsort, comparisons inlined). `sort()` would be the stable merge-based variant.
#[inline(never)]
fn sort_builtin(a: &mut [i32]) {
    a.sort_unstable();
}
// </strategy:builtin>

// <strategy:quicksort>
/// The same hand-written quicksort in every language: median-of-three pivot, Hoare-style partition,
/// recursion on the smaller side only, insertion sort for small ranges. Sorts a[lo..hi).
/// Uses signed indices because `j` can drop below `lo`.
#[inline(never)]
fn quick_sort(a: &mut [i32], mut lo: isize, mut hi: isize) {
    while hi - lo > 16 {
        let mid = lo + (hi - lo) / 2;
        let (x, y, z) = (a[lo as usize], a[mid as usize], a[(hi - 1) as usize]);
        let pivot = x.min(y).max(x.max(y).min(z));
        let mut i = lo;
        let mut j = hi - 1;
        while i <= j {
            while a[i as usize] < pivot {
                i += 1;
            }
            while a[j as usize] > pivot {
                j -= 1;
            }
            if i <= j {
                a.swap(i as usize, j as usize);
                i += 1;
                j -= 1;
            }
        }
        if j + 1 - lo < hi - i {
            quick_sort(a, lo, j + 1);
            lo = i;
        } else {
            quick_sort(a, i, hi);
            hi = j + 1;
        }
    }

    let mut i = lo + 1;
    while i < hi {
        let v = a[i as usize];
        let mut k = i - 1;
        while k >= lo && a[k as usize] > v {
            a[(k + 1) as usize] = a[k as usize];
            k -= 1;
        }
        a[(k + 1) as usize] = v;
        i += 1;
    }
}
// </strategy:quicksort>

// <strategy:mergesort>
/// Bottom-up merge sort: insertion sort on blocks of 32, then merge passes of doubling width,
/// ping-ponging between the array and a scratch buffer allocated here. Sorts a[lo..hi).
#[inline(never)]
fn merge_sort(a: &mut [i32], lo: usize, hi: usize) {
    let len = hi - lo;
    if len < 2 {
        return;
    }
    let a = &mut a[lo..hi];
    let mut s = 0;
    while s < len {
        let e = (s + 32).min(len);
        let mut i = s + 1;
        while i < e {
            let v = a[i];
            let mut k = i;
            while k > s && a[k - 1] > v {
                a[k] = a[k - 1];
                k -= 1;
            }
            a[k] = v;
            i += 1;
        }
        s += 32;
    }

    let mut tmp: Vec<i32> = vec![0; len];
    let mut src_is_tmp = false;
    let mut width = 32;
    while width < len {
        {
            let (src, dst): (&[i32], &mut [i32]) = if src_is_tmp { (&tmp[..], &mut *a) } else { (&*a, &mut tmp[..]) };
            let mut left = 0;
            while left < len {
                let mid = (left + width).min(len);
                let right = (left + 2 * width).min(len);
                let (mut i, mut j, mut k) = (left, mid, left);
                while i < mid && j < right {
                    if src[i] <= src[j] {
                        dst[k] = src[i];
                        i += 1;
                    } else {
                        dst[k] = src[j];
                        j += 1;
                    }
                    k += 1;
                }
                while i < mid {
                    dst[k] = src[i];
                    i += 1;
                    k += 1;
                }
                while j < right {
                    dst[k] = src[j];
                    j += 1;
                    k += 1;
                }
                left += 2 * width;
            }
        }
        src_is_tmp = !src_is_tmp;
        width *= 2;
    }
    if src_is_tmp {
        a.copy_from_slice(&tmp);
    }
}
// </strategy:mergesort>

// <strategy:radixsort>
/// LSD radix sort on non-negative 31-bit values: 4 counting passes over the bytes (shift 0, 8, 16, 24),
/// ping-ponging between the array and a scratch buffer allocated here. After 4 passes the result is
/// back in a[lo..hi). No comparisons at all.
#[inline(never)]
fn radix_sort(a: &mut [i32], lo: usize, hi: usize) {
    let len = hi - lo;
    let a = &mut a[lo..hi];
    let mut tmp: Vec<i32> = vec![0; len];
    let mut src_is_tmp = false;
    for pass in 0..4u32 {
        let shift = pass * 8;
        let (src, dst): (&[i32], &mut [i32]) = if src_is_tmp { (&tmp[..], &mut *a) } else { (&*a, &mut tmp[..]) };
        let mut count = [0usize; 256];
        for &v in src.iter() {
            count[((v >> shift) & 255) as usize] += 1;
        }
        let mut sum = 0;
        for c in count.iter_mut() {
            let k = *c;
            *c = sum;
            sum += k;
        }
        for &v in src.iter() {
            let b = ((v >> shift) & 255) as usize;
            dst[count[b]] = v;
            count[b] += 1;
        }
        src_is_tmp = !src_is_tmp;
    }
}
// </strategy:radixsort>

// <strategy:bubblesort>
/// Bubble sort with early exit: n² comparisons — only sensible for small N. Sorts a[lo..hi).
#[inline(never)]
fn bubble_sort(a: &mut [i32], lo: usize, hi: usize) {
    let mut end = hi;
    while end > lo + 1 {
        let mut swapped = false;
        let mut i = lo;
        while i < end - 1 {
            if a[i] > a[i + 1] {
                a.swap(i, i + 1);
                swapped = true;
            }
            i += 1;
        }
        if !swapped {
            break;
        }
        end -= 1;
    }
}
// </strategy:bubblesort>

fn sort_chunk(chunk: &mut [i32], algo: Algo) {
    let len = chunk.len();
    match algo {
        Algo::Builtin => sort_builtin(chunk),
        Algo::Quick => quick_sort(chunk, 0, len as isize),
        Algo::Merge => merge_sort(chunk, 0, len),
        Algo::Radix => radix_sort(chunk, 0, len),
        Algo::Bubble => bubble_sort(chunk, 0, len),
    }
}

/// Standard two-pointer merge of two sorted runs into `dst`; ties take the left run.
fn merge(left: &[i32], right: &[i32], dst: &mut [i32]) {
    let (mut i, mut j, mut k) = (0, 0, 0);
    while i < left.len() && j < right.len() {
        if left[i] <= right[j] {
            dst[k] = left[i];
            i += 1;
        } else {
            dst[k] = right[j];
            j += 1;
        }
        k += 1;
    }
    dst[k..k + left.len() - i].copy_from_slice(&left[i..]);
    k += left.len() - i;
    dst[k..].copy_from_slice(&right[j..]);
}

fn progress(report: bool, done: u64, total: u64) {
    if report {
        println!("PROGRESS {} {}", done, total);
    }
}

/// Splits `slice` into consecutive mutable pieces at the given boundaries.
fn split_at_bounds<'a>(mut slice: &'a mut [i32], bounds: &[usize]) -> Vec<&'a mut [i32]> {
    let mut pieces = Vec::with_capacity(bounds.len().saturating_sub(1));
    for w in bounds.windows(2) {
        let (head, tail) = slice.split_at_mut(w[1] - w[0]);
        pieces.push(head);
        slice = tail;
    }
    pieces
}

/// Chunks sorted in parallel, then pairwise merge rounds in parallel.
/// Returns true when the result ended up in `buffer` instead of `data`.
fn parallel_sort(data: &mut [i32], buffer: &mut [i32], threads: usize, algo: Algo, report: bool) -> bool {
    let n = data.len();
    let mut rounds = 0u64;
    let mut runs = threads;
    while runs > 1 {
        rounds += 1;
        runs = (runs + 1) / 2;
    }
    let total = threads as u64 + rounds;
    let mut done = 0u64;
    progress(report, done, total);

    let mut bounds: Vec<usize> = (0..=threads).map(|t| ((n as u128) * (t as u128) / (threads as u128)) as usize).collect();

    if threads == 1 {
        sort_chunk(data, algo);
    } else {
        let pieces = split_at_bounds(data, &bounds);
        std::thread::scope(|scope| {
            for piece in pieces {
                scope.spawn(move || sort_chunk(piece, algo));
            }
        });
    }
    done += threads as u64;
    progress(report, done, total);

    let mut in_buffer = false;
    let mut runs = threads;
    while runs > 1 {
        {
            let (src, dst): (&[i32], &mut [i32]) = if in_buffer { (&*buffer, &mut *data) } else { (&*data, &mut *buffer) };
            let pairs = runs / 2;
            // Destination pieces: one per pair, plus the odd last run.
            let mut dst_bounds: Vec<usize> = (0..pairs).map(|p| bounds[2 * p]).collect();
            if runs % 2 == 1 {
                dst_bounds.push(bounds[runs - 1]);
            }
            dst_bounds.push(n);
            let dst_pieces = split_at_bounds(dst, &dst_bounds);
            std::thread::scope(|scope| {
                for (p, piece) in dst_pieces.into_iter().enumerate() {
                    if p < pairs {
                        let left = &src[bounds[2 * p]..bounds[2 * p + 1]];
                        let right = &src[bounds[2 * p + 1]..bounds[2 * p + 2]];
                        scope.spawn(move || merge(left, right, piece));
                    } else {
                        piece.copy_from_slice(&src[bounds[runs - 1]..bounds[runs]]);
                    }
                }
            });
            bounds = dst_bounds;
        }
        runs = bounds.len() - 1;
        in_buffer = !in_buffer;
        done += 1;
        progress(report, done, total);
    }
    in_buffer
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
    median: i32,
}

/// One complete sort cycle: allocate, generate, sort (timed), verify, release.
fn run_cycle(n: usize, seed: u32, threads: usize, algo: Algo, report: bool) -> Outcome {
    let mut data = vec![0i32; n];
    let mut buffer = vec![0i32; if threads > 1 { n } else { 0 }];

    let mut x = seed;
    let mut sum: u32 = 0;
    for value in data.iter_mut() {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        *value = (x >> 1) as i32;
        sum = sum.wrapping_add(*value as u32);
    }

    let cpu_before = cpu_time_ns();
    let start = Instant::now();
    let in_buffer = parallel_sort(&mut data, &mut buffer, threads, algo, report);
    let elapsed_ns = start.elapsed().as_nanos();
    let cpu_ns = cpu_time_ns().saturating_sub(cpu_before);

    let result: &[i32] = if in_buffer { &buffer } else { &data };
    let sorted = result.windows(2).all(|w| w[0] <= w[1]);
    let check = result.iter().fold(0u32, |acc, &v| acc.wrapping_add(v as u32));
    Outcome { elapsed_ns, cpu_ns, valid: sorted && check == sum, median: result[n / 2] }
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

    // Warm-up: a small sort with the same algorithm and thread count, before the baseline.
    run_cycle(20_000, o.seed as u32, o.threads as usize, o.algo, false);

    let heap_before = LIVE_BYTES.load(Ordering::SeqCst);
    let allocated_before = TOTAL_ALLOCATED.load(Ordering::SeqCst);
    let r = run_cycle(o.n as usize, o.seed as u32, o.threads as usize, o.algo, true);
    let heap_after = LIVE_BYTES.load(Ordering::SeqCst);
    let allocated_after = TOTAL_ALLOCATED.load(Ordering::SeqCst);

    println!(
        "RESULT {{\"protocol\":1,\"language\":\"rust\",\"runtime\":\"{}\",\"threads\":{},\"operations\":{},\"checksum\":{},\"valid\":{},\"elapsedNs\":{},\"cpuTimeNs\":{},\"peakMemoryBytes\":{}{}}}",
        json_escape(env!("PUT_RUSTC_VERSION")),
        o.threads,
        o.n,
        r.median,
        r.valid,
        r.elapsed_ns,
        r.cpu_ns,
        peak_memory_bytes(),
        memory_fields(heap_before, heap_after, allocated_after - allocated_before)
    );
}
