// Word count benchmark — Java implementation. See ../SPEC.md.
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
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicLong;

public final class WordCount {
    private static final AtomicLong WORKER_ALLOCATED = new AtomicLong();
    private static volatile boolean allocationTrackingBroken;

    private WordCount() {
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

        // Warm-up: the full measured section once on a small text (same strategy and thread count) so class
        // loading, JIT compilation and thread start-up are not part of the measurement.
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

        // The text and all maps live only inside measure(), so they are unreachable once it returns.
        long[] m = measure(o);
        boolean valid = m[0] == 1;
        long checksum = m[1];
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

        StringBuilder json = new StringBuilder(512);
        json.append("{\"protocol\":1,\"language\":\"java\"");
        json.append(",\"runtime\":\"").append(escape("Java " + Runtime.version() + " (" + System.getProperty("java.vm.name") + ")")).append('"');
        json.append(",\"threads\":").append(o.threads);
        json.append(",\"operations\":").append(o.words);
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
        Options warm = new Options();
        warm.threads = o.threads;
        warm.words = 20_000;
        warm.vocabulary = o.vocabulary;
        warm.seed = o.seed;
        warm.strategy = o.strategy;
        run(Text.create(generate(warm.words, warm.vocabulary, warm.seed), warm.strategy), warm.threads, false);
    }

    /** Generates (not timed), counts (timed) and verifies. Returns {valid, checksum, elapsedNs, cpuBefore, cpuAfter, gcCount, gcPauseNs}. */
    static long[] measure(Options o) {
        // builtin works on a normal String, openaddressing on the raw bytes (converted before the timer).
        Text text = Text.create(generate(o.words, o.vocabulary, o.seed), o.strategy);

        long[] gcBefore = gcTotals();
        long cpuBefore = cpuTimeNs();
        long start = System.nanoTime();
        long[] r = run(text, o.threads, true);
        long elapsedNs = System.nanoTime() - start;
        long cpuAfter = cpuTimeNs();
        long[] gcAfter = gcTotals();

        long distinct = r[0];
        long total = r[1];
        boolean valid = total == o.words && (o.words == 0 || distinct > 0);
        long checksum = distinct * 100_000_000L;
        for (int k = 0; k < 10; k++) {
            checksum += (k + 1L) * r[2 + k];
        }
        long gcCount = gcBefore[0] < 0 ? -1 : gcAfter[0] - gcBefore[0];
        long gcPauseNs = gcBefore[0] < 0 ? -1 : (gcAfter[1] - gcBefore[1]) * 1_000_000L;
        return new long[] {valid ? 1 : 0, checksum, elapsedNs, cpuBefore, cpuAfter, gcCount, gcPauseNs};
    }

    /** {collections, collection time in ms} summed over all collectors, or {-1, -1}. */
    private static long[] gcTotals() {
        long count = 0;
        long timeMs = 0;
        boolean any = false;
        for (GarbageCollectorMXBean gc : ManagementFactory.getGarbageCollectorMXBeans()) {
            long c = gc.getCollectionCount();
            long t = gc.getCollectionTime();
            if (c >= 0) {
                count += c;
                any = true;
            }
            if (t >= 0) {
                timeMs += t;
            }
        }
        return any ? new long[] {count, timeMs} : new long[] {-1, -1};
    }

    // ------------------------------------------------------------------ text generation (not timed)

    /** Zipf-like ASCII text: W words from a vocabulary of V, joined by single spaces (identical in every language). */
    static byte[] generate(long words, long vocabulary, long seed) {
        int bits = 0;
        while ((1L << bits) <= vocabulary) {
            bits++;
        }
        byte[] buffer = new byte[(int) Math.min(Integer.MAX_VALUE - 64, Math.max(16, words * 8))];
        int length = 0;
        byte[] spelling = new byte[32];
        int x = (int) seed;
        for (long w = 0; w < words; w++) {
            x ^= x << 13;
            x ^= x >>> 17;
            x ^= x << 5;
            int k = (int) (Integer.toUnsignedLong(x) % (bits + 1));
            x ^= x << 13;
            x ^= x >>> 17;
            x ^= x << 5;
            long mask = (1L << k) - 1;
            long id = (Integer.toUnsignedLong(x) & mask) % vocabulary;

            int n = spell(id, spelling);
            if (length + n + 1 > buffer.length) {
                buffer = Arrays.copyOf(buffer, (int) Math.min(Integer.MAX_VALUE - 64, (long) buffer.length * 2));
            }
            if (w > 0) {
                buffer[length++] = ' ';
            }
            System.arraycopy(spelling, 0, buffer, length, n);
            length += n;
        }
        return Arrays.copyOf(buffer, length);
    }

    private static int spell(long id, byte[] s) {
        int n = 0;
        long x = id;
        do {
            s[n++] = (byte) ('a' + x % 26);
            x /= 26;
        } while (x > 0);
        for (long k = 0; k < id % 6; k++) {
            s[n++] = (byte) ('a' + (id + k) % 26);
        }
        return n;
    }

    // ------------------------------------------------------------------ measured section

    /** The generated text in the form the strategy works on. */
    static final class Text {
        final byte[] bytes;
        final String string;

        private Text(byte[] bytes, String string) {
            this.bytes = bytes;
            this.string = string;
        }

        static Text create(byte[] bytes, String strategy) {
            return strategy.equals("builtin") ? new Text(null, new String(bytes, StandardCharsets.US_ASCII)) : new Text(bytes, null);
        }

        int length() {
            return bytes != null ? bytes.length : string.length();
        }

        boolean isSpace(int i) {
            return bytes != null ? bytes[i] == ' ' : string.charAt(i) == ' ';
        }
    }

    /** Chunk boundaries at word starts: nominal len*t/T moved to just after the next space. */
    static int[] chunkBounds(Text text, int threads) {
        int len = text.length();
        int[] bounds = new int[threads + 1];
        for (int t = 1; t < threads; t++) {
            int pos = (int) ((long) len * t / threads);
            while (pos < len && !text.isSpace(pos)) {
                pos++;
            }
            bounds[t] = pos < len ? pos + 1 : len;
        }
        bounds[threads] = len;
        return bounds;
    }

    /** Counts all chunks in parallel, merges and finds the 10 highest counts. Returns {distinct, total, top0..top9}. */
    static long[] run(Text text, int threads, boolean reportProgress) {
        int[] bounds = chunkBounds(text, threads);
        int total = threads + 1;
        if (reportProgress) {
            writeProgress(0, total);
        }

        long[] result = new long[12];
        long sum = 0;
        if (text.string != null) {
            String str = text.string;
            @SuppressWarnings({"unchecked", "rawtypes"})
            HashMap<String, Integer>[] maps = new HashMap[threads];
            List<Runnable> jobs = new ArrayList<>(threads);
            for (int t = 0; t < threads; t++) {
                final int index = t;
                final int start = bounds[t];
                final int end = bounds[t + 1];
                jobs.add(() -> maps[index] = countBuiltin(start == 0 && end == str.length() ? str : str.substring(start, end)));
            }
            runParallel(jobs);
            if (reportProgress) {
                writeProgress(threads, total);
            }

            HashMap<String, Integer> merged = maps[0];
            for (int t = 1; t < threads; t++) {
                for (Map.Entry<String, Integer> e : maps[t].entrySet()) {
                    merged.merge(e.getKey(), e.getValue(), Integer::sum);
                }
            }

            List<Map.Entry<String, Integer>> entries = new ArrayList<>(merged.entrySet());
            entries.sort((a, b) -> Integer.compare(b.getValue(), a.getValue()));
            for (Map.Entry<String, Integer> e : entries) {
                sum += e.getValue();
            }
            result[0] = merged.size();
            for (int k = 0; k < 10 && k < entries.size(); k++) {
                result[2 + k] = entries.get(k).getValue();
            }
        } else {
            byte[] bytes = text.bytes;
            OpenAddressingTable[] tables = new OpenAddressingTable[threads];
            List<Runnable> jobs = new ArrayList<>(threads);
            for (int t = 0; t < threads; t++) {
                final int index = t;
                final int start = bounds[t];
                final int end = bounds[t + 1];
                jobs.add(() -> tables[index] = countOpenAddressing(bytes, start, end));
            }
            runParallel(jobs);
            if (reportProgress) {
                writeProgress(threads, total);
            }

            OpenAddressingTable merged = tables[0];
            for (int t = 1; t < threads; t++) {
                merged.mergeFrom(tables[t], bytes);
            }

            int[] counts = merged.counts();
            for (int c : counts) {
                sum += c;
            }
            Arrays.sort(counts); // standard sort, ascending: the highest counts are at the end
            result[0] = merged.size;
            for (int k = 0; k < 10 && k < counts.length; k++) {
                result[2 + k] = counts[counts.length - 1 - k];
            }
        }
        result[1] = sum;
        if (reportProgress) {
            writeProgress(total, total);
        }
        return result;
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
            }, "wordcount-worker-" + t);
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

    // <strategy:builtin>
    // What a typical developer writes: split the text on spaces and count in a HashMap<String, Integer>.
    // Every word becomes its own String (and counts are boxed Integers), so this strategy allocates a lot.
    static HashMap<String, Integer> countBuiltin(String chunk) {
        HashMap<String, Integer> counts = new HashMap<>();
        for (String word : chunk.split(" ")) {
            if (!word.isEmpty()) {
                counts.merge(word, 1, Integer::sum);
            }
        }
        return counts;
    }
    // </strategy:builtin>

    // <strategy:openaddressing>
    // The same hand-written hash table in every language: FNV-1a hash, power-of-two capacity, linear probing,
    // load factor 0.5. Keys are (start, length) pairs pointing into the text bytes — no String per word.
    static OpenAddressingTable countOpenAddressing(byte[] text, int start, int end) {
        OpenAddressingTable table = new OpenAddressingTable();
        int i = start;
        while (i < end) {
            while (i < end && text[i] == ' ') {
                i++;
            }
            if (i >= end) {
                break;
            }
            int wordStart = i;
            int h = 0x811C9DC5; // 2166136261
            while (i < end && text[i] != ' ') {
                h ^= text[i] & 0xFF;
                h *= 16777619;
                i++;
            }
            table.add(text, wordStart, i - wordStart, h, 1);
        }
        return table;
    }

    static final class OpenAddressingTable {
        int[] keyStart = new int[1024];
        int[] keyLen = new int[1024];
        int[] hash = new int[1024];
        int[] count = new int[1024];
        int size;

        void add(byte[] text, int start, int length, int h, int amount) {
            int mask = keyLen.length - 1;
            int i = h & mask;
            while (true) {
                int len = keyLen[i];
                if (len == 0) {
                    if (size * 2 > keyLen.length) {
                        grow();
                        add(text, start, length, h, amount);
                        return;
                    }
                    keyStart[i] = start;
                    keyLen[i] = length;
                    hash[i] = h;
                    count[i] = amount;
                    size++;
                    return;
                }
                if (hash[i] == h && len == length
                        && Arrays.equals(text, keyStart[i], keyStart[i] + length, text, start, start + length)) {
                    count[i] += amount;
                    return;
                }
                i = (i + 1) & mask;
            }
        }

        void mergeFrom(OpenAddressingTable other, byte[] text) {
            for (int i = 0; i < other.keyLen.length; i++) {
                if (other.keyLen[i] != 0) {
                    add(text, other.keyStart[i], other.keyLen[i], other.hash[i], other.count[i]);
                }
            }
        }

        int[] counts() {
            int[] counts = new int[size];
            int n = 0;
            for (int i = 0; i < keyLen.length; i++) {
                if (keyLen[i] != 0) {
                    counts[n++] = count[i];
                }
            }
            return counts;
        }

        private void grow() {
            int[] oldStart = keyStart;
            int[] oldLen = keyLen;
            int[] oldHash = hash;
            int[] oldCount = count;
            int capacity = oldLen.length * 2;
            keyStart = new int[capacity];
            keyLen = new int[capacity];
            hash = new int[capacity];
            count = new int[capacity];
            int mask = capacity - 1;
            for (int j = 0; j < oldLen.length; j++) {
                if (oldLen[j] == 0) {
                    continue;
                }
                int i = oldHash[j] & mask;
                while (keyLen[i] != 0) {
                    i = (i + 1) & mask;
                }
                keyStart[i] = oldStart[j];
                keyLen[i] = oldLen[j];
                hash[i] = oldHash[j];
                count[i] = oldCount[j];
            }
        }
    }
    // </strategy:openaddressing>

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
        long words = 5_000_000;
        long vocabulary = 100_000;
        long seed = 42;
        String strategy = "builtin";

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
                    if (key.equals("words")) {
                        o.words = parseLong(value, "words", 1, 100_000_000L);
                    } else if (key.equals("vocabulary")) {
                        o.vocabulary = parseLong(value, "vocabulary", 1, 10_000_000L);
                    } else if (key.equals("seed")) {
                        o.seed = parseLong(value, "seed", 1, 4_294_967_295L);
                    } else if (key.equals("strategy")) {
                        if (value.equals("builtin") || value.equals("openaddressing")) {
                            o.strategy = value;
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
