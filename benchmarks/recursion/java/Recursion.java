// Recursion benchmark — Java implementation. See ../SPEC.md.
// Keep this file compatible with Java 11 so every selectable JDK can build it.
// Every computation runs on a worker thread created with a 256 MB stack, so deep recursion (A(3, 12) nests
// ~32,766 calls) never depends on the JVM's default thread stack size.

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

public final class Recursion {
    private static final long STACK_SIZE = 256L * 1024 * 1024;
    private static final int FIBONACCI = 0;
    private static final int ACKERMANN = 1;
    private static final int EXPLICIT_STACK = 2;

    /** Ackermann call counts for A(3, m), m = 0..12 (see ../reference/reference.py, c3). */
    private static final long[] ACKERMANN_CALLS = {
        15L, 106L, 541L, 2432L, 10307L, 42438L, 172233L, 693964L, 2785999L, 11164370L, 44698325L, 178875096L, 715664091L,
    };

    private static final AtomicLong REPETITIONS_DONE = new AtomicLong();
    private static final AtomicLong WORKER_ALLOCATED = new AtomicLong();
    private static volatile boolean allocationTrackingBroken;

    private Recursion() {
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
        // Warm-up: same strategy and thread count with n = 20 / m = 5 and R = T, in its own method so nothing it
        // allocated stays reachable from an interpreted main().
        warmUp(o);
        WORKER_ALLOCATED.set(0);

        collectAndMeasure();
        collectAndMeasure();
        long heapBefore = collectAndMeasure();
        long mainAllocBefore = allocatedBytes(threadBean, Thread.currentThread());

        int input = o.input();
        long[] m = measure(o, input, o.repeat, true);
        long checksum = m[0];
        boolean allCorrect = m[1] != 0;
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

        long expected = expected(o.strategy, input);
        boolean valid = allCorrect && checksum == expected * o.repeat;
        long callsPerComputation = o.strategy == ACKERMANN ? ACKERMANN_CALLS[input] : 2 * fibLoop(input + 1) - 1;

        StringBuilder json = new StringBuilder(512);
        json.append("{\"protocol\":1,\"language\":\"java\"");
        json.append(",\"runtime\":\"").append(escape("Java " + Runtime.version() + " (" + System.getProperty("java.vm.name") + ")")).append('"');
        json.append(",\"threads\":").append(o.threads);
        json.append(",\"operations\":").append(callsPerComputation * o.repeat);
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
        measure(o, o.strategy == ACKERMANN ? 5 : 20, o.threads, false);
    }

    /** Returns {checksum, allCorrect(0/1), elapsedNs, cpuBefore, cpuAfter, gcCount, gcPauseNs}. */
    static long[] measure(Options o, int input, int repeat, boolean reportProgress) {
        // The input is read from memory for every repetition, so no compiler can compute it once and reuse it.
        long[] inputs = new long[repeat];
        for (int r = 0; r < repeat; r++) {
            inputs[r] = input;
        }
        final long expected = expected(o.strategy, input);
        final int threads = o.threads;
        final int strategy = o.strategy;
        final long[] sums = new long[threads];
        final boolean[] correct = new boolean[threads];
        com.sun.management.ThreadMXBean bean = threadBean();

        long[] gcBefore = gcTotals();
        long cpuBefore = cpuTimeNs();
        long start = System.nanoTime();

        REPETITIONS_DONE.set(0);
        if (reportProgress) {
            writeProgress(0, repeat);
        }
        Thread[] workers = new Thread[threads];
        for (int t = 0; t < threads; t++) {
            final int index = t;
            final int from = (int) ((long) repeat * t / threads);
            final int to = (int) ((long) repeat * (t + 1) / threads);
            workers[t] = new Thread(null, () -> {
                long before = allocatedBytes(bean, Thread.currentThread());
                long sum = 0;
                boolean ok = true;
                for (int r = from; r < to; r++) {
                    long value;
                    if (strategy == FIBONACCI) {
                        value = fib(inputs[r]);
                    } else if (strategy == ACKERMANN) {
                        value = ack(3, inputs[r]);
                    } else {
                        value = fibStack(inputs[r]);
                    }
                    ok &= value == expected;
                    sum += value;
                    REPETITIONS_DONE.incrementAndGet();
                }
                sums[index] = sum;
                correct[index] = ok;
                long after = allocatedBytes(bean, Thread.currentThread());
                if (before >= 0 && after >= 0) {
                    WORKER_ALLOCATED.addAndGet(after - before);
                } else {
                    allocationTrackingBroken = true;
                }
            }, "recursion-worker-" + t, STACK_SIZE);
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
                        writeProgress(REPETITIONS_DONE.get(), repeat);
                    }
                }
            } catch (InterruptedException ex) {
                Thread.currentThread().interrupt();
                throw new IllegalStateException(ex);
            }
        }

        long elapsedNs = System.nanoTime() - start;
        long cpuAfter = cpuTimeNs();
        long[] gcAfter = gcTotals();
        if (reportProgress) {
            writeProgress(repeat, repeat);
        }

        long checksum = 0;
        boolean allCorrect = true;
        for (int t = 0; t < threads; t++) {
            checksum += sums[t];
            allCorrect &= correct[t];
        }
        return new long[] {checksum, allCorrect ? 1 : 0, elapsedNs, cpuBefore, cpuAfter, gcAfter[0] - gcBefore[0], gcAfter[1] - gcBefore[1]};
    }

    // ------------------------------------------------------------------ measured functions

    // <strategy:fibonacci>
    // Naive recursive Fibonacci: millions of tiny calls, measuring the cost of a function call.
    static long fib(long k) {
        return k < 2 ? k : fib(k - 1) + fib(k - 2);
    }
    // </strategy:fibonacci>

    // <strategy:ackermann>
    // The Ackermann function, called as ack(3, m): very deep recursion (A(3, 12) nests ~32,766 calls).
    static long ack(long m, long n) {
        return m == 0 ? n + 1
            : n == 0 ? ack(m - 1, 1)
            : ack(m - 1, ack(m, n - 1));
    }
    // </strategy:ackermann>

    // <strategy:explicitstack>
    // The same Fibonacci tree walked with a manual stack instead of recursive calls.
    static long fibStack(long n) {
        long[] stack = new long[(int) n + 2];
        int top = 0;
        stack[top++] = n;
        long sum = 0;
        while (top > 0) {
            long k = stack[--top];
            if (k < 2) {
                sum += k;
            } else {
                stack[top++] = k - 1;
                stack[top++] = k - 2;
            }
        }
        return sum;
    }
    // </strategy:explicitstack>

    /** fib(n) with a simple loop, or A(3, m) = 2^(m+3) - 3. */
    static long expected(int strategy, int input) {
        return strategy == ACKERMANN ? (1L << (input + 3)) - 3 : fibLoop(input);
    }

    static long fibLoop(int n) {
        long a = 0;
        long b = 1;
        for (int i = 0; i < n; i++) {
            long next = a + b;
            a = b;
            b = next;
        }
        return a;
    }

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
        int fib = 32;
        int ackermann = 9;
        int repeat = 16;
        int strategy = FIBONACCI;

        /** The input of the selected strategy: n for fibonacci / explicitstack, m for ackermann. */
        int input() {
            return strategy == ACKERMANN ? ackermann : fib;
        }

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
                    if (key.equals("fib")) {
                        o.fib = (int) parseLong(value, "fib", 1, 45);
                    } else if (key.equals("ackermann")) {
                        o.ackermann = (int) parseLong(value, "ackermann", 0, 12);
                    } else if (key.equals("repeat")) {
                        o.repeat = (int) parseLong(value, "repeat", 1, 1024);
                    } else if (key.equals("strategy")) {
                        if (value.equals("fibonacci")) {
                            o.strategy = FIBONACCI;
                        } else if (value.equals("ackermann")) {
                            o.strategy = ACKERMANN;
                        } else if (value.equals("explicitstack")) {
                            o.strategy = EXPLICIT_STACK;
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
