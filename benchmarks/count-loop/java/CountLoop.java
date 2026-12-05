// Count loop benchmark — Java implementation.
// Keep this file compatible with Java 11 so every selectable JDK can build it.

import java.lang.invoke.MethodHandles;
import java.lang.invoke.VarHandle;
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

public final class CountLoop {
    private static final AtomicLong PROGRESS = new AtomicLong();

    // Opaque access to one long[] element. Padding keeps each thread's slot on its own cache line.
    private static final VarHandle SLOT = MethodHandles.arrayElementVarHandle(long[].class);
    private static final int SLOT_INDEX = 8;
    private static final int SLOT_LENGTH = 16;

    private CountLoop() {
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

        // Warm-up with a tiny workload: initialises threading, class loading and statics so the
        // baseline below is not polluted by one-time runtime allocations.
        com.sun.management.ThreadMXBean threadBean = threadBean();
        cpuTimeNs();
        peakMemoryBytes();
        execute(o.threads, o.threads, 1, o.opaque, false, new long[o.threads]);
        PROGRESS.set(0);

        // Measure twice: the first full GC may still release start-up garbage.
        collectAndMeasure();
        long heapBefore = collectAndMeasure();
        long mainAllocBefore = allocatedBytes(threadBean, Thread.currentThread());
        long cpuBefore = cpuTimeNs();

        long[] workerAllocated = new long[o.threads];
        long[] gcBefore = gcTotals();
        long start = System.nanoTime();
        long checksum = execute(o.threads, o.x, o.y, o.opaque, true, workerAllocated);
        long elapsedNs = System.nanoTime() - start;
        long[] gcAfter = gcTotals();

        long cpuAfter = cpuTimeNs();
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

        long operations = o.x * o.y;
        StringBuilder json = new StringBuilder(512);
        json.append("{\"protocol\":1,\"language\":\"java\"");
        json.append(",\"runtime\":\"").append(escape("Java " + Runtime.version() + " (" + System.getProperty("java.vm.name") + ")")).append('"');
        json.append(",\"threads\":").append(o.threads);
        json.append(",\"operations\":").append(operations);
        json.append(",\"checksum\":").append(checksum);
        json.append(",\"valid\":").append(checksum == operations);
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

    private static long execute(int threads, long x, long y, boolean opaque, boolean reportProgress, long[] allocated) {
        long[] partials = new long[threads];
        Thread[] workers = new Thread[threads];
        com.sun.management.ThreadMXBean bean = threadBean();
        for (int t = 0; t < threads; t++) {
            final int index = t;
            final long from = x * t / threads;
            final long to = x * (t + 1) / threads;
            workers[t] = new Thread(() -> {
                long before = allocatedBytes(bean, Thread.currentThread());
                partials[index] = opaque ? countOpaque(from, to, y) : countPlain(from, to, y);
                long after = allocatedBytes(bean, Thread.currentThread());
                allocated[index] = before >= 0 && after >= 0 ? after - before : -1;
            }, "count-worker-" + t);
            workers[t].setDaemon(true);
        }

        for (Thread worker : workers) {
            worker.start();
        }

        for (Thread worker : workers) {
            while (true) {
                try {
                    worker.join(250);
                } catch (InterruptedException ex) {
                    Thread.currentThread().interrupt();
                    throw new IllegalStateException(ex);
                }
                if (!worker.isAlive()) {
                    break;
                }
                if (reportProgress) {
                    writeProgress(x);
                }
            }
        }

        if (reportProgress) {
            writeProgress(x);
        }

        long total = 0;
        for (long p : partials) {
            total += p;
        }
        return total;
    }

    private static void writeProgress(long total) {
        System.out.println("PROGRESS " + PROGRESS.get() + " " + total);
        System.out.flush();
    }

    // <strategy:opaque>
    // Every increment is an opaque read + opaque write of a memory slot (VarHandle getOpaque /
    // setOpaque): the JIT must perform the work and cannot fold the loop, but no memory fences
    // are emitted. Mirrors Volatile.Read/Write in C# and ptr::read_volatile/write_volatile in Rust.
    static long countOpaque(long from, long to, long y) {
        long[] slot = new long[SLOT_LENGTH];
        for (long i = from; i < to; i++) {
            for (long j = 0; j < y; j++) {
                SLOT.setOpaque(slot, SLOT_INDEX, (long) SLOT.getOpaque(slot, SLOT_INDEX) + 1);
            }
            PROGRESS.incrementAndGet();
        }
        return (long) SLOT.getOpaque(slot, SLOT_INDEX);
    }
    // </strategy:opaque>

    // <strategy:plain>
    // Ordinary counter: the JIT is free to do whatever it can.
    static long countPlain(long from, long to, long y) {
        long counter = 0;
        for (long i = from; i < to; i++) {
            for (long j = 0; j < y; j++) {
                counter++;
            }
            PROGRESS.incrementAndGet();
        }
        return counter;
    }
    // </strategy:plain>

    // Heap bytes still live right after a full GC: the sum of every heap pool's "usage after last
    // collection". Unlike totalMemory()-freeMemory() this ignores allocation buffers handed out after the GC.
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
        long x = 1_000_000;
        long y = 1_000_000;
        boolean opaque = true;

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
                    if (key.equals("x")) {
                        o.x = parseLong(value, "x", 1, 1_000_000_000L);
                    } else if (key.equals("y")) {
                        o.y = parseLong(value, "y", 1, 1_000_000_000L);
                    } else if (key.equals("mode")) {
                        if (value.equals("opaque")) {
                            o.opaque = true;
                        } else if (value.equals("plain")) {
                            o.opaque = false;
                        } else {
                            throw new IllegalArgumentException("unknown mode '" + value + "'");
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
