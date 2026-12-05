// Custom test harness — Java. Do not edit: your code goes in UserCode.java.
// Keep this file compatible with Java 11 so every selectable JDK can build it.

import java.lang.management.ManagementFactory;
import java.lang.management.MemoryPoolMXBean;
import java.lang.management.MemoryType;
import java.lang.management.MemoryUsage;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.List;

public final class CustomTest {
    private CustomTest() {
    }

    public static void main(String[] args) {
        long n = 1;
        int threads = 1;
        try {
            for (int i = 0; i < args.length; i++) {
                switch (args[i]) {
                    case "--threads":
                        threads = (int) parseLong(next(args, i++), "threads", 1, 4096);
                        break;
                    case "--param":
                        String kv = next(args, i++);
                        int eq = kv.indexOf('=');
                        if (eq <= 0 || !kv.substring(0, eq).equals("n")) {
                            throw new IllegalArgumentException("unknown parameter '" + kv + "'");
                        }
                        n = parseLong(kv.substring(eq + 1), "n", 1, 1_000_000_000_000L);
                        break;
                    default:
                        throw new IllegalArgumentException("unknown argument '" + args[i] + "'");
                }
            }
        } catch (IllegalArgumentException ex) {
            System.err.println("ERROR " + ex.getMessage());
            System.exit(2);
            return;
        }

        try {
            run(n, threads);
        } catch (Throwable ex) {
            System.err.println("ERROR your work method threw: " + ex);
            System.exit(1);
        }
    }

    private static void run(long n, int threads) throws Throwable {
        System.out.println("READY");
        System.out.flush();

        // Warm-up: loads and interprets the user's code once before anything is measured.
        com.sun.management.ThreadMXBean threadBean = threadBean();
        cpuTimeNs();
        peakMemoryBytes();
        warmup(n, threads);

        collectAndMeasure();
        long heapBefore = collectAndMeasure();
        long mainAllocBefore = allocatedBytes(threadBean, Thread.currentThread());
        System.out.println("PROGRESS 0 1");
        System.out.flush();

        long[] workerAllocated = new long[threads];
        long cpuBefore = cpuTimeNs();
        long[] gcBefore = gcTotals();
        long start = System.nanoTime();
        long checksum = execute(n, threads, workerAllocated);
        long elapsedNs = System.nanoTime() - start;
        long[] gcAfter = gcTotals();
        long cpuAfter = cpuTimeNs();

        System.out.println("PROGRESS 1 1");
        long mainAllocAfter = allocatedBytes(threadBean, Thread.currentThread());
        long heapAfter = collectAndMeasure();

        long allocated = -1;
        if (mainAllocBefore >= 0 && mainAllocAfter >= 0) {
            allocated = mainAllocAfter - mainAllocBefore;
            for (long a : workerAllocated) {
                if (a < 0) {
                    allocated = -1;
                    break;
                }
                allocated += a;
            }
        }

        StringBuilder json = new StringBuilder(512);
        json.append("{\"protocol\":1,\"language\":\"java\"");
        json.append(",\"runtime\":\"").append(escape("Java " + Runtime.version() + " (" + System.getProperty("java.vm.name") + ")")).append('"');
        json.append(",\"threads\":").append(threads);
        json.append(",\"operations\":").append(n);
        json.append(",\"checksum\":").append(checksum);
        json.append(",\"valid\":true");
        json.append(",\"elapsedNs\":").append(elapsedNs);
        if (cpuBefore >= 0 && cpuAfter >= 0) {
            json.append(",\"cpuTimeNs\":").append(cpuAfter - cpuBefore);
        }
        json.append(",\"gcCount\":").append(gcAfter[0] - gcBefore[0]);
        json.append(",\"gcPauseNs\":").append(gcAfter[1] - gcBefore[1]);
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

    // Separate method so the warm-up's objects are unreachable before the baseline is taken.
    private static void warmup(long n, int threads) throws Throwable {
        UserCode.work(Math.min(n, 1000), 0, 1);
        execute(Math.min(n, 1000), Math.min(threads, 2), new long[Math.min(threads, 2)]);
    }

    /** Runs UserCode.work on `threads` threads at once and adds up the results (wrapping 64-bit). */
    private static long execute(long n, int threads, long[] allocated) throws Throwable {
        long[] partials = new long[threads];
        Throwable[] failure = new Throwable[1];
        Thread[] workers = new Thread[threads];
        com.sun.management.ThreadMXBean bean = threadBean();
        for (int t = 0; t < threads; t++) {
            final int index = t;
            final int count = threads;
            workers[t] = new Thread(() -> {
                long before = allocatedBytes(bean, Thread.currentThread());
                try {
                    partials[index] = UserCode.work(n, index, count);
                } catch (Throwable ex) {
                    synchronized (failure) {
                        if (failure[0] == null) {
                            failure[0] = ex;
                        }
                    }
                }
                long after = allocatedBytes(bean, Thread.currentThread());
                allocated[index] = before >= 0 && after >= 0 ? after - before : -1;
            }, "work-" + t);
            workers[t].setDaemon(true);
        }

        for (Thread worker : workers) {
            worker.start();
        }

        for (Thread worker : workers) {
            worker.join();
        }

        if (failure[0] != null) {
            throw failure[0];
        }

        long total = 0;
        for (long p : partials) {
            total += p;
        }
        return total;
    }

    // Heap bytes still live right after a full GC (sum of every heap pool's usage after the last collection).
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

    private static String next(String[] args, int i) {
        if (i + 1 >= args.length) {
            throw new IllegalArgumentException(args[i] + " needs a value");
        }
        return args[i + 1];
    }

    private static long parseLong(String text, String name, long min, long max) {
        long v;
        try {
            v = Long.parseLong(text);
        } catch (NumberFormatException ex) {
            v = Long.MIN_VALUE;
        }
        if (v < min || v > max) {
            throw new IllegalArgumentException(name + " must be an integer between " + min + " and " + max);
        }
        return v;
    }
}
