// Sort benchmark — Java implementation. See ../SPEC.md.
// Keep this file compatible with Java 11 so every selectable JDK can build it.

import java.lang.management.ManagementFactory;
import java.lang.management.MemoryPoolMXBean;
import java.lang.management.MemoryType;
import java.lang.management.MemoryUsage;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.concurrent.atomic.AtomicLong;

public final class SortBench {
    private static final AtomicLong WORKER_ALLOCATED = new AtomicLong();
    private static volatile boolean allocationTrackingBroken;

    private SortBench() {
    }

    public static void main(String[] args) {
        Options o;
        try {
            o = Options.parse(args);
        } catch (IllegalArgumentException ex) {
            System.err.println("ERROR " + ex.getMessage());
            System.exit(2);
            return;
        }

        System.out.println("READY");
        System.out.flush();

        // Warm-up: sort a small array with the same algorithm and thread count so class loading,
        // JIT compilation and thread start-up are not part of the measurement.
        com.sun.management.ThreadMXBean threadBean = threadBean();
        cpuTimeNs();
        peakMemoryBytes();
        // In its own method: an interpreted main() would keep the warm-up arrays reachable.
        warmUp(o);
        WORKER_ALLOCATED.set(0);

        // Several full GCs: the first ones may still release warm-up and start-up garbage.
        collectAndMeasure();
        collectAndMeasure();
        long heapBefore = collectAndMeasure();
        long mainAllocBefore = allocatedBytes(threadBean, Thread.currentThread());

        // All arrays live only inside measure(), so they are unreachable once it returns.
        long[] m = measure(o);
        boolean valid = m[0] == 1;
        long checksum = m[1];
        long elapsedNs = m[2];
        long cpuBefore = m[3];
        long cpuAfter = m[4];
        long mainAllocAfter = allocatedBytes(threadBean, Thread.currentThread());
        collectAndMeasure();
        collectAndMeasure();
        long heapAfter = collectAndMeasure();

        long allocated = -1;
        if (mainAllocBefore >= 0 && mainAllocAfter >= 0 && !allocationTrackingBroken) {
            allocated = mainAllocAfter - mainAllocBefore + WORKER_ALLOCATED.get();
        }

        StringBuilder json = new StringBuilder(512);
        json.append("{\"protocol\":1,\"language\":\"java\"");
        json.append(",\"runtime\":\"").append(escape("Java " + Runtime.version() + " (" + System.getProperty("java.vm.name") + ")")).append('"');
        json.append(",\"threads\":").append(o.threads);
        json.append(",\"operations\":").append(o.n);
        json.append(",\"checksum\":").append(checksum);
        json.append(",\"valid\":").append(valid);
        json.append(",\"elapsedNs\":").append(elapsedNs);
        if (cpuBefore >= 0 && cpuAfter >= 0) {
            json.append(",\"cpuTimeNs\":").append(cpuAfter - cpuBefore);
        }
        json.append(",\"gcCount\":").append(m[5]);
        json.append(",\"gcPauseNs\":").append(m[6]);
        long peak = peakMemoryBytes();
        if (peak > 0) {
            json.append(",\"peakMemoryBytes\":").append(peak);
        }
        json.append(",\"heapBeforeBytes\":").append(heapBefore);
        json.append(",\"heapAfterBytes\":").append(heapAfter);
        json.append(",\"leakedBytes\":").append(heapAfter - heapBefore);
        if (allocated >= 0) {
            json.append(",\"allocatedBytes\":").append(allocated);
        }
        json.append('}');
        System.out.println("RESULT " + json);
        System.out.flush();
    }

    static void warmUp(Options o) {
        int[] w = generate(20_000, o.seed);
        int[] wb = o.threads > 1 ? new int[w.length] : null;
        sortAll(w, wb, o.threads, o.algorithm, false);
    }

    /** Generates, sorts (timed) and verifies. Returns {valid, checksum, elapsedNs, cpuBefore, cpuAfter, gcCount, gcPauseNs}. */
    static long[] measure(Options o) {
        int[] data = generate(o.n, o.seed);
        int sumBefore = sum32(data);
        int[] buffer = o.threads > 1 ? new int[o.n] : null;

        long cpuBefore = cpuTimeNs();
        long[] gcBefore = gcTotals();
        long start = System.nanoTime();
        int[] sorted = sortAll(data, buffer, o.threads, o.algorithm, true);
        long elapsedNs = System.nanoTime() - start;
        long[] gcAfter = gcTotals();
        long cpuAfter = cpuTimeNs();

        boolean valid = isSorted(sorted) && sum32(sorted) == sumBefore;
        return new long[] {valid ? 1 : 0, sorted[o.n / 2], elapsedNs, cpuBefore, cpuAfter,
            gcAfter[0] - gcBefore[0], gcAfter[1] - gcBefore[1]};
    }

    // xorshift32; values are 31-bit non-negative integers (identical in every language).
    static int[] generate(int n, long seed) {
        int[] a = new int[n];
        int x = (int) seed;
        for (int i = 0; i < n; i++) {
            x ^= x << 13;
            x ^= x >>> 17;
            x ^= x << 5;
            a[i] = x >>> 1;
        }
        return a;
    }

    static int sum32(int[] a) {
        int s = 0;
        for (int v : a) {
            s += v;
        }
        return s;
    }

    static boolean isSorted(int[] a) {
        for (int i = 1; i < a.length; i++) {
            if (a[i - 1] > a[i]) {
                return false;
            }
        }
        return true;
    }

    /** Sorts T chunks in parallel, then merges them pairwise in parallel rounds. Returns the sorted array. */
    static int[] sortAll(int[] data, int[] buffer, int threads, String algorithm, boolean reportProgress) {
        int n = data.length;
        int[] bounds = new int[threads + 1];
        for (int t = 0; t <= threads; t++) {
            bounds[t] = (int) ((long) n * t / threads);
        }

        int rounds = 0;
        for (int runs = threads; runs > 1; runs = (runs + 1) / 2) {
            rounds++;
        }

        int total = threads + rounds;
        int done = 0;
        if (reportProgress) {
            writeProgress(done, total);
        }

        List<Runnable> jobs = new ArrayList<>(threads);
        for (int t = 0; t < threads; t++) {
            final int lo = bounds[t];
            final int hi = bounds[t + 1];
            jobs.add(() -> sortChunk(data, lo, hi, algorithm));
        }
        runParallel(jobs);
        done += threads;
        if (reportProgress) {
            writeProgress(done, total);
        }

        int[] src = data;
        int[] dst = buffer;
        while (bounds.length - 1 > 1) {
            int runs = bounds.length - 1;
            int newRuns = (runs + 1) / 2;
            int[] newBounds = new int[newRuns + 1];
            List<Runnable> merges = new ArrayList<>(newRuns);
            final int[] s = src;
            final int[] d = dst;
            for (int r = 0; r < newRuns; r++) {
                final int a = bounds[2 * r];
                newBounds[r] = a;
                if (2 * r + 1 < runs) {
                    final int b = bounds[2 * r + 1];
                    final int c = bounds[2 * r + 2];
                    merges.add(() -> merge(s, a, b, c, d));
                } else {
                    final int c = bounds[runs];
                    merges.add(() -> System.arraycopy(s, a, d, a, c - a));
                }
            }
            newBounds[newRuns] = n;
            runParallel(merges);
            bounds = newBounds;
            int[] tmp = src;
            src = dst;
            dst = tmp;
            done++;
            if (reportProgress) {
                writeProgress(done, total);
            }
        }

        return src;
    }

    /** Two-pointer merge of src[a..b) and src[b..c) into dst[a..c), left run wins ties. */
    static void merge(int[] src, int a, int b, int c, int[] dst) {
        int i = a;
        int j = b;
        int k = a;
        while (i < b && j < c) {
            dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
        }
        while (i < b) {
            dst[k++] = src[i++];
        }
        while (j < c) {
            dst[k++] = src[j++];
        }
    }

    /** One thread per job; also adds the bytes each worker allocated to WORKER_ALLOCATED. */
    static void runParallel(List<Runnable> jobs) {
        if (jobs.size() == 1) {
            jobs.get(0).run();
            return;
        }
        com.sun.management.ThreadMXBean bean = threadBean();
        Thread[] workers = new Thread[jobs.size()];
        for (int t = 0; t < workers.length; t++) {
            final Runnable job = jobs.get(t);
            workers[t] = new Thread(() -> {
                long before = allocatedBytes(bean, Thread.currentThread());
                job.run();
                long after = allocatedBytes(bean, Thread.currentThread());
                if (before >= 0 && after >= 0) {
                    WORKER_ALLOCATED.addAndGet(after - before);
                } else {
                    allocationTrackingBroken = true;
                }
            }, "sort-worker-" + t);
            workers[t].setDaemon(true);
        }
        for (Thread w : workers) {
            w.start();
        }
        for (Thread w : workers) {
            try {
                w.join();
            } catch (InterruptedException ex) {
                Thread.currentThread().interrupt();
                throw new IllegalStateException(ex);
            }
        }
    }

    private static void writeProgress(int done, int total) {
        System.out.println("PROGRESS " + done + " " + total);
        System.out.flush();
    }

    static void sortChunk(int[] a, int lo, int hi, String algorithm) {
        switch (algorithm) {
            case "quicksort": quickSort(a, lo, hi); break;
            case "mergesort": mergeSort(a, lo, hi); break;
            case "radixsort": radixSort(a, lo, hi); break;
            case "bubblesort": bubbleSort(a, lo, hi); break;
            default: sortBuiltin(a, lo, hi); break;
        }
    }

    // <strategy:builtin>
    // The standard library sort: a dual-pivot quicksort for int[].
    static void sortBuiltin(int[] a, int lo, int hi) {
        Arrays.sort(a, lo, hi);
    }
    // </strategy:builtin>

    // <strategy:quicksort>
    // Identical hand-written quicksort in every language (median-of-three, Hoare-style partition,
    // insertion sort below 17 elements, recursion on the smaller side only).
    static void quickSort(int[] a, int lo, int hi) {
        while (hi - lo > 16) {
            int mid = lo + ((hi - lo) >>> 1);
            int x = a[lo];
            int y = a[mid];
            int z = a[hi - 1];
            int pivot = Math.max(Math.min(x, y), Math.min(Math.max(x, y), z));
            int i = lo;
            int j = hi - 1;
            while (i <= j) {
                while (a[i] < pivot) {
                    i++;
                }
                while (a[j] > pivot) {
                    j--;
                }
                if (i <= j) {
                    int t = a[i];
                    a[i] = a[j];
                    a[j] = t;
                    i++;
                    j--;
                }
            }
            if (j + 1 - lo < hi - i) {
                quickSort(a, lo, j + 1);
                lo = i;
            } else {
                quickSort(a, i, hi);
                hi = j + 1;
            }
        }
        for (int i = lo + 1; i < hi; i++) {
            int v = a[i];
            int k = i - 1;
            while (k >= lo && a[k] > v) {
                a[k + 1] = a[k];
                k--;
            }
            a[k + 1] = v;
        }
    }
    // </strategy:quicksort>

    // <strategy:mergesort>
    // Bottom-up merge sort: insertion-sort blocks of 32, then merge runs of doubling width
    // between the array and a scratch buffer (allocated here: part of the algorithm's cost).
    static void mergeSort(int[] a, int lo, int hi) {
        int len = hi - lo;
        if (len < 2) {
            return;
        }
        for (int s = lo; s < hi; s += 32) {
            int e = Math.min(s + 32, hi);
            for (int i = s + 1; i < e; i++) {
                int v = a[i];
                int k = i - 1;
                while (k >= s && a[k] > v) {
                    a[k + 1] = a[k];
                    k--;
                }
                a[k + 1] = v;
            }
        }
        int[] tmp = new int[len];
        int[] src = a;
        int srcOff = lo;
        int[] dst = tmp;
        int dstOff = 0;
        for (int width = 32; width < len; width *= 2) {
            for (int left = 0; left < len; left += 2 * width) {
                int mid = Math.min(left + width, len);
                int right = Math.min(left + 2 * width, len);
                int i = left, j = mid, k = left;
                while (i < mid && j < right) {
                    dst[dstOff + k++] = src[srcOff + i] <= src[srcOff + j] ? src[srcOff + i++] : src[srcOff + j++];
                }
                while (i < mid) {
                    dst[dstOff + k++] = src[srcOff + i++];
                }
                while (j < right) {
                    dst[dstOff + k++] = src[srcOff + j++];
                }
            }
            int[] t = src; src = dst; dst = t;
            int o = srcOff; srcOff = dstOff; dstOff = o;
        }
        if (src == tmp) {
            System.arraycopy(tmp, 0, a, lo, len);
        }
    }
    // </strategy:mergesort>

    // <strategy:radixsort>
    // LSD radix sort: 4 passes over the bytes of each (non-negative 31-bit) value, counting
    // and scattering into a scratch buffer — no comparisons at all.
    static void radixSort(int[] a, int lo, int hi) {
        int len = hi - lo;
        int[] tmp = new int[len];
        int[] src = a;
        int srcOff = lo;
        int[] dst = tmp;
        int dstOff = 0;
        int[] count = new int[256];
        for (int shift = 0; shift < 32; shift += 8) {
            java.util.Arrays.fill(count, 0);
            for (int i = 0; i < len; i++) {
                count[(src[srcOff + i] >> shift) & 255]++;
            }
            int sum = 0;
            for (int b = 0; b < 256; b++) {
                int c = count[b];
                count[b] = sum;
                sum += c;
            }
            for (int i = 0; i < len; i++) {
                int v = src[srcOff + i];
                dst[dstOff + count[(v >> shift) & 255]++] = v;
            }
            int[] t = src; src = dst; dst = t;
            int o = srcOff; srcOff = dstOff; dstOff = o;
        }
    }
    // </strategy:radixsort>

    // <strategy:bubblesort>
    // Bubble sort with early exit: n² comparisons — only usable for small N.
    static void bubbleSort(int[] a, int lo, int hi) {
        for (int end = hi; end > lo + 1; end--) {
            boolean swapped = false;
            for (int i = lo; i < end - 1; i++) {
                if (a[i] > a[i + 1]) {
                    int t = a[i];
                    a[i] = a[i + 1];
                    a[i + 1] = t;
                    swapped = true;
                }
            }
            if (!swapped) {
                break;
            }
        }
    }
    // </strategy:bubblesort>

    // Heap bytes still live right after a full GC (sum of heap pools' usage after last collection).
    private static long collectAndMeasure() {
        for (int i = 0; i < 2; i++) {
            System.gc();
            try {
                Thread.sleep(20);
            } catch (InterruptedException ex) {
                Thread.currentThread().interrupt();
            }
        }
        long used = 0;
        boolean any = false;
        for (MemoryPoolMXBean pool : ManagementFactory.getMemoryPoolMXBeans()) {
            if (pool.getType() == MemoryType.HEAP) {
                MemoryUsage after = pool.getCollectionUsage();
                if (after != null) {
                    used += after.getUsed();
                    any = true;
                }
            }
        }
        if (!any) {
            Runtime rt = Runtime.getRuntime();
            return rt.totalMemory() - rt.freeMemory();
        }
        return used;
    }

    private static com.sun.management.ThreadMXBean threadBean() {
        try {
            java.lang.management.ThreadMXBean bean = ManagementFactory.getThreadMXBean();
            if (bean instanceof com.sun.management.ThreadMXBean) {
                com.sun.management.ThreadMXBean b = (com.sun.management.ThreadMXBean) bean;
                if (b.isThreadAllocatedMemorySupported() && b.isThreadAllocatedMemoryEnabled()) {
                    return b;
                }
            }
        } catch (RuntimeException ex) {
            // Not available on this JVM.
        }
        return null;
    }

    private static long allocatedBytes(com.sun.management.ThreadMXBean bean, Thread thread) {
        return bean == null ? -1 : bean.getThreadAllocatedBytes(thread.getId());
    }

    /**
     * Garbage-collector totals {collections, pauseNs} (see benchmarks/README.md). Beans named "... Pauses" (ZGC,
     * Shenandoah) carry the stop-the-world time, the matching "... Cycles" beans the number of collections;
     * concurrent-only beans (e.g. "G1 Concurrent GC") are skipped because they are not pauses.
     */
    static long[] gcTotals() {
        long count = 0;
        long pauseMs = 0;
        long cyclePauseMs = 0;
        boolean hasPauseBeans = false;
        for (java.lang.management.GarbageCollectorMXBean gc : ManagementFactory.getGarbageCollectorMXBeans()) {
            String name = gc.getName();
            long c = gc.getCollectionCount();
            long t = gc.getCollectionTime();
            if (name.contains("Pauses")) {
                hasPauseBeans = true;
                pauseMs += Math.max(0, t);
            } else if (!name.contains("Concurrent")) {
                count += Math.max(0, c);
                cyclePauseMs += Math.max(0, t);
            }
        }
        return new long[] {count, (hasPauseBeans ? pauseMs : cyclePauseMs) * 1_000_000L};
    }

    private static long cpuTimeNs() {
        try {
            java.lang.management.OperatingSystemMXBean os = ManagementFactory.getOperatingSystemMXBean();
            if (os instanceof com.sun.management.OperatingSystemMXBean) {
                return ((com.sun.management.OperatingSystemMXBean) os).getProcessCpuTime();
            }
        } catch (RuntimeException ex) {
            // Not available on this JVM.
        }
        return -1;
    }

    // VmHWM = peak resident set size (Linux only). Elsewhere the host's sampled peak is used.
    private static long peakMemoryBytes() {
        Path status = Paths.get("/proc/self/status");
        if (!Files.isReadable(status)) {
            return 0;
        }
        try {
            List<String> lines = Files.readAllLines(status, StandardCharsets.UTF_8);
            for (String line : lines) {
                if (line.startsWith("VmHWM:")) {
                    String[] parts = line.trim().split("\\s+");
                    return Long.parseLong(parts[1]) * 1024;
                }
            }
        } catch (Exception ex) {
            return 0;
        }
        return 0;
    }

    private static String escape(String s) {
        StringBuilder out = new StringBuilder(s.length());
        for (char c : s.toCharArray()) {
            if (c == '"') {
                out.append("\\\"");
            } else if (c == '\\') {
                out.append("\\\\");
            } else if (c < 0x20) {
                out.append(String.format("\\u%04x", (int) c));
            } else {
                out.append(c);
            }
        }
        return out.toString();
    }

    private static final class Options {
        int threads = 1;
        int n = 10_000_000;
        long seed = 42;
        String algorithm = "builtin";

        static Options parse(String[] args) {
            Options o = new Options();
            for (int i = 0; i < args.length; i++) {
                String arg = args[i];
                if (arg.equals("--threads")) {
                    o.threads = (int) parseLong(next(args, i), "threads", 1, 4096);
                    i++;
                } else if (arg.equals("--param")) {
                    String kv = next(args, i);
                    i++;
                    int eq = kv.indexOf('=');
                    if (eq <= 0) {
                        throw new IllegalArgumentException("--param needs key=value");
                    }
                    String key = kv.substring(0, eq);
                    String value = kv.substring(eq + 1);
                    if (key.equals("n")) {
                        o.n = (int) parseLong(value, "n", 1, 200_000_000L);
                    } else if (key.equals("seed")) {
                        o.seed = parseLong(value, "seed", 1, 4_294_967_295L);
                    } else if (key.equals("algorithm")) {
                        if (value.equals("builtin") || value.equals("quicksort") || value.equals("mergesort")
                                || value.equals("radixsort") || value.equals("bubblesort")) {
                            o.algorithm = value;
                        } else {
                            throw new IllegalArgumentException("unknown algorithm '" + value + "'");
                        }
                    } else {
                        throw new IllegalArgumentException("unknown parameter '" + key + "'");
                    }
                } else {
                    throw new IllegalArgumentException("unknown argument '" + arg + "'");
                }
            }
            return o;
        }

        private static String next(String[] args, int i) {
            if (i + 1 >= args.length) {
                throw new IllegalArgumentException(args[i] + " needs a value");
            }
            return args[i + 1];
        }

        private static long parseLong(String text, String name, long min, long max) {
            String message = name + " must be an integer between " + min + " and " + max;
            if (text.isEmpty() || !text.chars().allMatch(c -> c >= '0' && c <= '9')) {
                throw new IllegalArgumentException(message);
            }
            long v;
            try {
                v = Long.parseLong(text);
            } catch (NumberFormatException ex) {
                throw new IllegalArgumentException(message);
            }
            if (v < min || v > max) {
                throw new IllegalArgumentException(message);
            }
            return v;
        }
    }
}
