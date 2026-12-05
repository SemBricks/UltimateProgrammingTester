// Matrix multiplication benchmark — Java implementation. See ../SPEC.md.
// Keep this file compatible with Java 11 so every selectable JDK can build it.
// Plain loops over flat double[] arrays: no libraries, no Vector API — the JIT does its normal job.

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

public final class MatrixMultiply {
    private static final int BLOCK = 64;
    private static final int NAIVE = 0;
    private static final int IKJ = 1;
    private static final int BLOCKED = 2;
    private static final AtomicLong ROWS_DONE = new AtomicLong();
    private static final AtomicLong WORKER_ALLOCATED = new AtomicLong();
    private static volatile boolean allocationTrackingBroken;

    private MatrixMultiply() {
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

        com.sun.management.ThreadMXBean threadBean = threadBean();
        cpuTimeNs();
        peakMemoryBytes();
        gcTotals();
        // Warm-up: a 64x64 multiplication with the same strategy and thread count, in its own method so its
        // arrays are unreachable afterwards (an interpreted main() would keep them alive).
        warmUp(o);
        WORKER_ALLOCATED.set(0);

        collectAndMeasure();
        collectAndMeasure();
        long heapBefore = collectAndMeasure();
        long mainAllocBefore = allocatedBytes(threadBean, Thread.currentThread());

        // The matrices live only inside measure(), so they are unreachable once it returns.
        long[] m = measure(o);
        long checksum = m[0];
        boolean valid = m[1] != 0;
        long elapsedNs = m[2];
        long cpuBefore = m[3];
        long cpuAfter = m[4];
        long gcCount = m[5];
        long gcPauseNs = m[6];
        long mainAllocAfter = allocatedBytes(threadBean, Thread.currentThread());
        collectAndMeasure();
        collectAndMeasure();
        long heapAfter = collectAndMeasure();

        long allocated = -1;
        if (mainAllocBefore >= 0 && mainAllocAfter >= 0 && !allocationTrackingBroken) {
            allocated = mainAllocAfter - mainAllocBefore + WORKER_ALLOCATED.get();
        }

        long n = o.n;
        StringBuilder json = new StringBuilder(512);
        json.append("{\"protocol\":1,\"language\":\"java\"");
        json.append(",\"runtime\":\"").append(escape("Java " + Runtime.version() + " (" + System.getProperty("java.vm.name") + ")")).append('"');
        json.append(",\"threads\":").append(o.threads);
        json.append(",\"operations\":").append(n * n * n);
        json.append(",\"checksum\":").append(checksum);
        json.append(",\"valid\":").append(valid);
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
        double[][] abc = generate(64, o.seed);
        multiply(abc[0], abc[1], abc[2], 64, o.threads, o.strategy, false);
    }

    /** Returns {checksum, valid(0/1), elapsedNs, cpuBefore, cpuAfter, gcCount, gcPauseNs}. */
    static long[] measure(Options o) {
        int n = o.n;
        double[][] abc = generate(n, o.seed);
        long[] gcBefore = gcTotals();
        long cpuBefore = cpuTimeNs();
        long start = System.nanoTime();
        multiply(abc[0], abc[1], abc[2], n, o.threads, o.strategy, true);
        long elapsedNs = System.nanoTime() - start;
        long cpuAfter = cpuTimeNs();
        long[] gcAfter = gcTotals();
        long[] verified = verify(abc[2], n);
        return new long[] {verified[0], verified[1], elapsedNs, cpuBefore, cpuAfter, gcAfter[0] - gcBefore[0], gcAfter[1] - gcBefore[1]};
    }

    /** A, then B, filled from xorshift32 with (next() % 17) - 8; C all zeros. */
    static double[][] generate(int n, int seed) {
        int size = n * n;
        double[] a = new double[size];
        double[] b = new double[size];
        double[] c = new double[size];
        int x = seed;
        for (int i = 0; i < size; i++) {
            x ^= x << 13;
            x ^= x >>> 17;
            x ^= x << 5;
            a[i] = Integer.remainderUnsigned(x, 17) - 8;
        }
        for (int i = 0; i < size; i++) {
            x ^= x << 13;
            x ^= x >>> 17;
            x ^= x << 5;
            b[i] = Integer.remainderUnsigned(x, 17) - 8;
        }
        return new double[][] {a, b, c};
    }

    /** {checksum, valid}: checksum = sum C[i][j] * ((i*31 + j*17) % 13 + 1); valid = every value is a whole number. */
    static long[] verify(double[] c, int n) {
        long checksum = 0;
        boolean valid = true;
        for (int i = 0; i < n; i++) {
            int row = i * n;
            for (int j = 0; j < n; j++) {
                double v = c[row + j];
                long whole = (long) v;
                if (whole != v) {
                    valid = false;
                }
                checksum += whole * ((i * 31L + j * 17L) % 13 + 1);
            }
        }
        return new long[] {checksum, valid ? 1 : 0};
    }

    // ------------------------------------------------------------------ measured section

    /** Thread t computes rows [N*t/T, N*(t+1)/T); the calling thread reports progress every 250 ms. */
    static void multiply(double[] a, double[] b, double[] c, int n, int threads, int strategy, boolean reportProgress) {
        ROWS_DONE.set(0);
        if (reportProgress) {
            writeProgress(0, n);
        }
        com.sun.management.ThreadMXBean bean = threadBean();
        Thread[] workers = new Thread[threads];
        for (int t = 0; t < threads; t++) {
            final int rowStart = (int) ((long) n * t / threads);
            final int rowEnd = (int) ((long) n * (t + 1) / threads);
            workers[t] = new Thread(() -> {
                long before = allocatedBytes(bean, Thread.currentThread());
                if (strategy == NAIVE) {
                    multiplyNaive(a, b, c, n, rowStart, rowEnd);
                } else if (strategy == IKJ) {
                    multiplyIkj(a, b, c, n, rowStart, rowEnd);
                } else {
                    multiplyBlocked(a, b, c, n, rowStart, rowEnd);
                }
                long after = allocatedBytes(bean, Thread.currentThread());
                if (before >= 0 && after >= 0) {
                    WORKER_ALLOCATED.addAndGet(after - before);
                } else {
                    allocationTrackingBroken = true;
                }
            }, "matrix-worker-" + t);
            workers[t].setDaemon(true);
        }
        for (Thread w : workers) {
            w.start();
        }
        for (Thread w : workers) {
            try {
                while (true) {
                    w.join(250);
                    if (!w.isAlive()) {
                        break;
                    }
                    if (reportProgress) {
                        writeProgress(ROWS_DONE.get(), n);
                    }
                }
            } catch (InterruptedException ex) {
                Thread.currentThread().interrupt();
                throw new IllegalStateException(ex);
            }
        }
        if (reportProgress) {
            writeProgress(n, n);
        }
    }

    // <strategy:naive>
    // Textbook i-j-k order: the inner loop walks B column by column (stride N), so for large N
    // almost every B access is a cache miss.
    static void multiplyNaive(double[] a, double[] b, double[] c, int n, int rowStart, int rowEnd) {
        for (int i = rowStart; i < rowEnd; i++) {
            int rowI = i * n;
            for (int j = 0; j < n; j++) {
                double sum = 0.0;
                int bIndex = j;
                for (int k = 0; k < n; k++) {
                    sum += a[rowI + k] * b[bIndex];
                    bIndex += n;
                }
                c[rowI + j] = sum;
            }
            ROWS_DONE.incrementAndGet();
        }
    }
    // </strategy:naive>

    // <strategy:ikj>
    // Same work in i-k-j order: every array is read row by row, and the inner loop is a simple
    // "c[j] += a * b[j]" that the JIT can turn into tight (possibly vectorised) code.
    static void multiplyIkj(double[] a, double[] b, double[] c, int n, int rowStart, int rowEnd) {
        for (int i = rowStart; i < rowEnd; i++) {
            int rowI = i * n;
            for (int k = 0; k < n; k++) {
                double aik = a[rowI + k];
                int rowK = k * n;
                for (int j = 0; j < n; j++) {
                    c[rowI + j] += aik * b[rowK + j];
                }
            }
            ROWS_DONE.incrementAndGet();
        }
    }
    // </strategy:ikj>

    // <strategy:blocked>
    // Tiled i-k-j with 64x64 blocks: each tile of B is reused for 64 rows while it is still in the CPU cache.
    static void multiplyBlocked(double[] a, double[] b, double[] c, int n, int rowStart, int rowEnd) {
        for (int ii = rowStart; ii < rowEnd; ii += BLOCK) {
            int iEnd = Math.min(ii + BLOCK, rowEnd);
            for (int kk = 0; kk < n; kk += BLOCK) {
                int kEnd = Math.min(kk + BLOCK, n);
                for (int jj = 0; jj < n; jj += BLOCK) {
                    int jEnd = Math.min(jj + BLOCK, n);
                    for (int i = ii; i < iEnd; i++) {
                        int rowI = i * n;
                        for (int k = kk; k < kEnd; k++) {
                            double aik = a[rowI + k];
                            int rowK = k * n;
                            for (int j = jj; j < jEnd; j++) {
                                c[rowI + j] += aik * b[rowK + j];
                            }
                        }
                    }
                }
            }
            ROWS_DONE.addAndGet(iEnd - ii);
        }
    }
    // </strategy:blocked>

    private static void writeProgress(long done, long total) {
        System.out.println("PROGRESS " + done + " " + total);
        System.out.flush();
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
        int n = 1024;
        int seed = 42;
        int strategy = IKJ;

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
                        o.n = (int) parseLong(value, "n", 1, 4096);
                    } else if (key.equals("seed")) {
                        o.seed = (int) parseLong(value, "seed", 1, 4294967295L);
                    } else if (key.equals("strategy")) {
                        if (value.equals("naive")) {
                            o.strategy = NAIVE;
                        } else if (value.equals("ikj")) {
                            o.strategy = IKJ;
                        } else if (value.equals("blocked")) {
                            o.strategy = BLOCKED;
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
