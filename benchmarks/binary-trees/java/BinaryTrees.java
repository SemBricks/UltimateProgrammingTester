// Binary trees benchmark — Java implementation. See ../SPEC.md.
// Keep this file compatible with Java 11 so every selectable JDK can build it.

import java.lang.management.GarbageCollectorMXBean;
import java.lang.management.ManagementFactory;
import java.lang.management.MemoryPoolMXBean;
import java.lang.management.MemoryType;
import java.lang.management.MemoryUsage;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.List;
import java.util.concurrent.atomic.AtomicLong;
import java.util.function.IntConsumer;

public final class BinaryTrees {
    private static final int MIN_DEPTH = 4;
    private static final AtomicLong WORKER_ALLOCATED = new AtomicLong();
    private static volatile boolean allocationTrackingBroken;

    private BinaryTrees() {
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

        // Warm-up: the whole algorithm once with depth 6 (same strategy and thread count) so class loading,
        // JIT compilation and thread start-up are not part of the measurement.
        com.sun.management.ThreadMXBean threadBean = threadBean();
        cpuTimeNs();
        peakMemoryBytes();
        gcTotals();
        // In its own method: an interpreted main() would keep the warm-up objects reachable.
        warmUp(o);
        WORKER_ALLOCATED.set(0);

        // Several full GCs: the first ones may still release warm-up and start-up garbage.
        collectAndMeasure();
        collectAndMeasure();
        long heapBefore = collectAndMeasure();
        long mainAllocBefore = allocatedBytes(threadBean, Thread.currentThread());

        // All trees live only inside measure(), so they are unreachable once it returns.
        long[] m = measure(o);
        long checksum = m[0];
        long elapsedNs = m[1];
        long cpuBefore = m[2];
        long cpuAfter = m[3];
        long gcCount = m[4];
        long gcPauseNs = m[5];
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
        json.append(",\"operations\":").append(checksum);
        json.append(",\"checksum\":").append(checksum);
        json.append(",\"valid\":").append(checksum == expectedNodes(o.depth));
        json.append(",\"elapsedNs\":").append(elapsedNs);
        if (cpuBefore >= 0 && cpuAfter >= 0) {
            json.append(",\"cpuTimeNs\":").append(cpuAfter - cpuBefore);
        }
        if (gcCount >= 0) {
            json.append(",\"gcCount\":").append(gcCount);
            json.append(",\"gcPauseNs\":").append(gcPauseNs);
        }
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
        run(6, o.threads, o.arena, false);
    }

    /** Runs the measured section. Returns {checksum, elapsedNs, cpuBefore, cpuAfter, gcCount, gcPauseNs}. */
    static long[] measure(Options o) {
        long[] gcBefore = gcTotals();
        long cpuBefore = cpuTimeNs();
        long start = System.nanoTime();
        long checksum = run(o.depth, o.threads, o.arena, true);
        long elapsedNs = System.nanoTime() - start;
        long cpuAfter = cpuTimeNs();
        long[] gcAfter = gcTotals();
        return new long[] {checksum, elapsedNs, cpuBefore, cpuAfter, gcAfter[0] - gcBefore[0], gcAfter[1] - gcBefore[1]};
    }

    /** Independent formula: total number of nodes the algorithm builds for depth parameter n. */
    static long expectedNodes(int n) {
        int maxDepth = Math.max(MIN_DEPTH + 2, n);
        long total = nodes(maxDepth + 1) + nodes(maxDepth);
        for (int d = MIN_DEPTH; d <= maxDepth; d += 2) {
            total += (1L << (maxDepth - d + MIN_DEPTH)) * nodes(d);
        }
        return total;
    }

    private static long nodes(int d) {
        return (1L << (d + 1)) - 1;
    }

    // ------------------------------------------------------------------ measured section

    /** Stretch tree, long-lived tree, all depth levels (in parallel), long-lived check. Returns the sum of all checks. */
    static long run(int n, int threads, boolean arena, boolean reportProgress) {
        int maxDepth = Math.max(MIN_DEPTH + 2, n);
        int total = 3 + (maxDepth - MIN_DEPTH) / 2 + 1;
        Progress progress = new Progress(total, reportProgress);
        return arena ? runArena(maxDepth, threads, progress) : runHeap(maxDepth, threads, progress);
    }

    static long runHeap(int maxDepth, int threads, Progress progress) {
        long checksum = stretchHeap(maxDepth + 1);
        progress.step();

        Node longLived = bottomUpTree(maxDepth);
        progress.step();

        for (int d = MIN_DEPTH; d <= maxDepth; d += 2) {
            final long iterations = 1L << (maxDepth - d + MIN_DEPTH);
            final int depth = d;
            final long[] sums = new long[threads];
            runParallel(threads, t -> {
                long from = iterations * t / threads;
                long to = iterations * (t + 1) / threads;
                long sum = 0;
                for (long i = from; i < to; i++) {
                    sum += check(bottomUpTree(depth));
                }
                sums[t] = sum;
            });
            for (long s : sums) {
                checksum += s;
            }
            progress.step();
        }

        checksum += check(longLived);
        progress.step();
        return checksum;
    }

    static long stretchHeap(int depth) {
        return check(bottomUpTree(depth));
    }

    static long runArena(int maxDepth, int threads, Progress progress) {
        long checksum = stretchArena(maxDepth + 1);
        progress.step();

        Arena longLived = new Arena(maxDepth);
        int longLivedRoot = bottomUpTreeArena(longLived, maxDepth);
        progress.step();

        // One arena per worker thread, sized for the largest tree it builds, reused for every tree.
        final Arena[] arenas = new Arena[threads];
        for (int d = MIN_DEPTH; d <= maxDepth; d += 2) {
            final long iterations = 1L << (maxDepth - d + MIN_DEPTH);
            final int depth = d;
            final long[] sums = new long[threads];
            runParallel(threads, t -> {
                if (arenas[t] == null) {
                    arenas[t] = new Arena(maxDepth);
                }
                Arena a = arenas[t];
                long from = iterations * t / threads;
                long to = iterations * (t + 1) / threads;
                long sum = 0;
                for (long i = from; i < to; i++) {
                    a.next = 0;
                    sum += checkArena(a, bottomUpTreeArena(a, depth));
                }
                sums[t] = sum;
            });
            for (long s : sums) {
                checksum += s;
            }
            progress.step();
        }

        checksum += checkArena(longLived, longLivedRoot);
        progress.step();
        return checksum;
    }

    static long stretchArena(int depth) {
        Arena a = new Arena(depth);
        return checkArena(a, bottomUpTreeArena(a, depth));
    }

    // <strategy:heap>
    // One normal heap object per node: every tree is millions of small objects for the allocator
    // and garbage collector. Discarding a tree = dropping the last reference to its root.
    static final class Node {
        final Node left;
        final Node right;

        Node(Node left, Node right) {
            this.left = left;
            this.right = right;
        }
    }

    static Node bottomUpTree(int depth) {
        return depth > 0 ? new Node(bottomUpTree(depth - 1), bottomUpTree(depth - 1)) : new Node(null, null);
    }

    static int check(Node node) {
        return node.left == null ? 1 : 1 + check(node.left) + check(node.right);
    }
    // </strategy:heap>

    // <strategy:arena>
    // No per-node allocation: nodes live in two int arrays (index -1 = no child) owned by one thread.
    // Discarding a tree = resetting next to 0.
    static final class Arena {
        final int[] left;
        final int[] right;
        int next;

        Arena(int depth) {
            int size = (1 << (depth + 1)) - 1;
            left = new int[size];
            right = new int[size];
        }
    }

    static int bottomUpTreeArena(Arena arena, int depth) {
        int index = arena.next++;
        if (depth > 0) {
            arena.left[index] = bottomUpTreeArena(arena, depth - 1);
            arena.right[index] = bottomUpTreeArena(arena, depth - 1);
        } else {
            arena.left[index] = -1;
            arena.right[index] = -1;
        }
        return index;
    }

    static int checkArena(Arena arena, int index) {
        int left = arena.left[index];
        return left < 0 ? 1 : 1 + checkArena(arena, left) + checkArena(arena, arena.right[index]);
    }
    // </strategy:arena>

    /** Prints PROGRESS lines (only for the measured run). */
    static final class Progress {
        private final int total;
        private final boolean report;
        private int done;

        Progress(int total, boolean report) {
            this.total = total;
            this.report = report;
            write();
        }

        void step() {
            done++;
            write();
        }

        private void write() {
            if (report) {
                System.out.println("PROGRESS " + done + " " + total);
                System.out.flush();
            }
        }
    }

    /** One thread per index (a single index runs on the calling thread); adds worker allocations to WORKER_ALLOCATED. */
    static void runParallel(int threads, IntConsumer job) {
        if (threads == 1) {
            job.accept(0);
            return;
        }
        com.sun.management.ThreadMXBean bean = threadBean();
        Thread[] workers = new Thread[threads];
        for (int t = 0; t < threads; t++) {
            final int index = t;
            workers[t] = new Thread(() -> {
                long before = allocatedBytes(bean, Thread.currentThread());
                job.accept(index);
                long after = allocatedBytes(bean, Thread.currentThread());
                if (before >= 0 && after >= 0) {
                    WORKER_ALLOCATED.addAndGet(after - before);
                } else {
                    allocationTrackingBroken = true;
                }
            }, "binarytrees-worker-" + t);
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
        for (GarbageCollectorMXBean gc : ManagementFactory.getGarbageCollectorMXBeans()) {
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
        int depth = 18;
        boolean arena;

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
                    if (key.equals("depth")) {
                        o.depth = (int) parseLong(value, "depth", 6, 22);
                    } else if (key.equals("strategy")) {
                        if (value.equals("heap")) {
                            o.arena = false;
                        } else if (value.equals("arena")) {
                            o.arena = true;
                        } else {
                            throw new IllegalArgumentException("unknown strategy '" + value + "'");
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
