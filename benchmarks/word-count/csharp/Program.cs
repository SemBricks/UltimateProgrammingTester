// Word count benchmark — C# implementation. See ../SPEC.md.
// Keep this file compatible with C# 10 / .NET 6 so every selectable .NET version can build it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WordCount;

internal static class Program
{
    private static int Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR " + ex.Message);
            return 2;
        }

        Console.WriteLine("READY");

        // Warm-up: the full measured section once on a small text with the same strategy and thread
        // count, so JIT compilation and one-time runtime allocations are not part of the measurement.
        WarmUp(options);

        long heapBefore = CollectAndMeasure();
        long allocatedBefore = GC.GetTotalAllocatedBytes(true);

        // The text and all maps live only inside Measure(), so they are unreachable once it returns.
        var m = Measure(options);
        long allocatedAfter = GC.GetTotalAllocatedBytes(true);
        long heapAfter = CollectAndMeasure();

        long peakMemory;
        using (var self = Process.GetCurrentProcess())
        {
            self.Refresh();
            peakMemory = self.PeakWorkingSet64;
        }

        long elapsedNs = (long)(m.Stopwatch.ElapsedTicks * (1_000_000_000.0 / Stopwatch.Frequency));

        using var output = new MemoryStream();
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteString("language", "csharp");
            json.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            json.WriteNumber("threads", options.Threads);
            json.WriteNumber("operations", options.Words);
            json.WriteNumber("checksum", m.Checksum);
            json.WriteBoolean("valid", m.Valid);
            json.WriteNumber("elapsedNs", elapsedNs);
            json.WriteNumber("cpuTimeNs", (m.CpuAfter - m.CpuBefore).Ticks * 100);
            json.WriteNumber("gcCount", m.GcCount);
            if (m.GcPauseNs >= 0)
            {
                json.WriteNumber("gcPauseNs", m.GcPauseNs);
            }

            json.WriteNumber("peakMemoryBytes", peakMemory);
            json.WriteNumber("heapBeforeBytes", heapBefore);
            json.WriteNumber("heapAfterBytes", heapAfter);
            json.WriteNumber("leakedBytes", heapAfter - heapBefore);
            json.WriteNumber("allocatedBytes", allocatedAfter - allocatedBefore);
            json.WriteEndObject();
        }

        Console.WriteLine("RESULT " + Encoding.UTF8.GetString(output.ToArray()));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WarmUp(Options options)
    {
        var warm = new Options(options.Threads, 20_000, options.Vocabulary, options.Seed, options.Strategy);
        Run(Text.Create(Generate(warm.Words, warm.Vocabulary, warm.Seed), warm.Strategy), warm, reportProgress: false);
    }

    private sealed record Measurement(bool Valid, long Checksum, TimeSpan CpuBefore, TimeSpan CpuAfter, Stopwatch Stopwatch, long GcCount, long GcPauseNs);

    /// <summary>Generates the text (not timed), counts the words (timed) and verifies the result.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Measurement Measure(Options options)
    {
        // builtin works on a normal .NET string, openaddressing on the raw bytes (converted before the timer).
        Text text = Text.Create(Generate(options.Words, options.Vocabulary, options.Seed), options.Strategy);

        int gcBefore = GC.CollectionCount(0);
        long pauseBefore = GcPauseTicks();
        TimeSpan cpuBefore = CpuTime();
        var stopwatch = Stopwatch.StartNew();
        var (distinct, total, top) = Run(text, options, reportProgress: true);
        stopwatch.Stop();
        TimeSpan cpuAfter = CpuTime();
        long pauseAfter = GcPauseTicks();
        int gcAfter = GC.CollectionCount(0);

        bool valid = total == options.Words && (options.Words == 0 || distinct > 0);
        long checksum = distinct * 100_000_000L;
        for (int r = 0; r < 10; r++)
        {
            checksum += (r + 1L) * (r < top.Length ? top[r] : 0);
        }

        long pauseNs = pauseBefore < 0 ? -1 : (pauseAfter - pauseBefore) * 100;
        return new Measurement(valid, checksum, cpuBefore, cpuAfter, stopwatch, gcAfter - gcBefore, pauseNs);
    }

    /// <summary>Total GC pause time in ticks (100 ns), or -1 when the runtime cannot report it (.NET 6).</summary>
    private static long GcPauseTicks()
    {
#if NET7_0_OR_GREATER
        return GC.GetTotalPauseDuration().Ticks;
#else
        return -1;
#endif
    }

    // ------------------------------------------------------------------ text generation (not timed)

    /// <summary>Zipf-like ASCII text: W words from a vocabulary of V, joined by single spaces (identical in every language).</summary>
    private static byte[] Generate(long words, uint vocabulary, uint seed)
    {
        int bits = 0;
        while ((1UL << bits) <= vocabulary)
        {
            bits++;
        }

        var buffer = new byte[Math.Max(16, words * 8)];
        long length = 0;
        Span<byte> spelling = stackalloc byte[32];
        uint x = seed;
        for (long w = 0; w < words; w++)
        {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            int k = (int)(x % (uint)(bits + 1));
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            uint mask = k >= 32 ? uint.MaxValue : (1u << k) - 1;
            uint id = (x & mask) % vocabulary;

            int n = Spell(id, spelling);
            if (length + n + 1 > buffer.Length)
            {
                Array.Resize(ref buffer, (int)Math.Min(int.MaxValue - 64, buffer.LongLength * 2));
            }

            if (w > 0)
            {
                buffer[length++] = (byte)' ';
            }

            spelling.Slice(0, n).CopyTo(buffer.AsSpan((int)length));
            length += n;
        }

        Array.Resize(ref buffer, (int)length);
        return buffer;
    }

    private static int Spell(uint id, Span<byte> s)
    {
        int n = 0;
        uint x = id;
        do
        {
            s[n++] = (byte)('a' + x % 26);
            x /= 26;
        }
        while (x > 0);

        for (uint k = 0; k < id % 6; k++)
        {
            s[n++] = (byte)('a' + (id + k) % 26);
        }

        return n;
    }

    // ------------------------------------------------------------------ measured section

    /// <summary>The generated text in the form the strategy works on.</summary>
    private sealed class Text
    {
        private Text(byte[]? bytes, string? str)
        {
            Bytes = bytes;
            String = str;
        }

        public byte[]? Bytes { get; }
        public string? String { get; }
        public int Length => Bytes?.Length ?? String!.Length;

        public static Text Create(byte[] bytes, string strategy) =>
            strategy == "builtin" ? new Text(null, Encoding.ASCII.GetString(bytes)) : new Text(bytes, null);

        public bool IsSpace(int i) => Bytes is not null ? Bytes[i] == (byte)' ' : String![i] == ' ';
    }

    /// <summary>Chunks the text, counts every chunk in parallel, merges and finds the 10 highest counts.</summary>
    private static (long Distinct, long Total, int[] Top) Run(Text text, Options options, bool reportProgress)
    {
        int threads = options.Threads;
        int[] bounds = ChunkBounds(text, threads);
        int total = threads + 1;
        if (reportProgress)
        {
            WriteProgress(0, total);
        }

        long distinct;
        int[] counts;
        if (text.String is { } str)
        {
            var maps = new Dictionary<string, int>[threads];
            var jobs = new List<Action>(threads);
            for (int t = 0; t < threads; t++)
            {
                int index = t;
                int start = bounds[t];
                int end = bounds[t + 1];
                jobs.Add(() => maps[index] = CountBuiltin(start == 0 && end == str.Length ? str : str.Substring(start, end - start)));
            }

            RunParallel(jobs);
            if (reportProgress)
            {
                WriteProgress(threads, total);
            }

            Dictionary<string, int> merged = maps[0];
            for (int t = 1; t < threads; t++)
            {
                foreach (var pair in maps[t])
                {
                    ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(merged, pair.Key, out _);
                    count += pair.Value;
                }
            }

            distinct = merged.Count;
            counts = new int[merged.Count];
            int n = 0;
            foreach (int c in merged.Values)
            {
                counts[n++] = c;
            }
        }
        else
        {
            byte[] bytes = text.Bytes!;
            var tables = new OpenAddressingTable[threads];
            var jobs = new List<Action>(threads);
            for (int t = 0; t < threads; t++)
            {
                int index = t;
                int start = bounds[t];
                int end = bounds[t + 1];
                jobs.Add(() => tables[index] = CountOpenAddressing(bytes, start, end));
            }

            RunParallel(jobs);
            if (reportProgress)
            {
                WriteProgress(threads, total);
            }

            OpenAddressingTable merged = tables[0];
            for (int t = 1; t < threads; t++)
            {
                merged.MergeFrom(tables[t], bytes);
            }

            distinct = merged.Size;
            counts = merged.Counts();
        }

        long sum = 0;
        foreach (int c in counts)
        {
            sum += c;
        }

        int[] top = Top10(counts);
        if (reportProgress)
        {
            WriteProgress(total, total);
        }

        return (distinct, sum, top);
    }

    /// <summary>Chunk boundaries at word starts: nominal len*t/T moved to just after the next space.</summary>
    private static int[] ChunkBounds(Text text, int threads)
    {
        int len = text.Length;
        var bounds = new int[threads + 1];
        for (int t = 1; t < threads; t++)
        {
            int pos = (int)((long)len * t / threads);
            while (pos < len && !text.IsSpace(pos))
            {
                pos++;
            }

            bounds[t] = pos < len ? pos + 1 : len;
        }

        bounds[threads] = len;
        return bounds;
    }

    /// <summary>One thread per job (a single job runs on the calling thread).</summary>
    private static void RunParallel(List<Action> jobs)
    {
        if (jobs.Count == 1)
        {
            jobs[0]();
            return;
        }

        var workers = new Thread[jobs.Count];
        for (int t = 0; t < workers.Length; t++)
        {
            Action job = jobs[t];
            workers[t] = new Thread(() => job())
            {
                IsBackground = true,
                Name = "wordcount-worker-" + t.ToString(CultureInfo.InvariantCulture),
            };
        }

        foreach (var w in workers)
        {
            w.Start();
        }

        foreach (var w in workers)
        {
            w.Join();
        }
    }

    /// <summary>Sorts all counts descending with the standard sort and returns the first 10.</summary>
    private static int[] Top10(int[] counts)
    {
        Array.Sort(counts, (a, b) => b.CompareTo(a));
        int n = Math.Min(10, counts.Length);
        var top = new int[n];
        Array.Copy(counts, top, n);
        return top;
    }

    private static void WriteProgress(int done, int total) =>
        Console.WriteLine("PROGRESS " + done.ToString(CultureInfo.InvariantCulture) + " " + total.ToString(CultureInfo.InvariantCulture));

    // <strategy:builtin>
    // What a typical developer writes: split the text on spaces and count in a Dictionary<string, int>.
    // Every word becomes its own string object, so this strategy allocates (and collects) a lot.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Dictionary<string, int> CountBuiltin(string chunk)
    {
        var counts = new Dictionary<string, int>();
        foreach (string word in chunk.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, word, out _);
            count++;
        }

        return counts;
    }
    // </strategy:builtin>

    // <strategy:openaddressing>
    // The same hand-written hash table in every language: FNV-1a hash, power-of-two capacity, linear probing,
    // load factor 0.5. Keys are (start, length) pairs pointing into the text bytes — no string per word.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static OpenAddressingTable CountOpenAddressing(byte[] text, int start, int end)
    {
        var table = new OpenAddressingTable();
        int i = start;
        while (i < end)
        {
            while (i < end && text[i] == (byte)' ')
            {
                i++;
            }

            if (i >= end)
            {
                break;
            }

            int wordStart = i;
            uint h = 2166136261;
            while (i < end && text[i] != (byte)' ')
            {
                h ^= text[i];
                h *= 16777619;
                i++;
            }

            table.Add(text, wordStart, i - wordStart, h, 1);
        }

        return table;
    }

    private sealed class OpenAddressingTable
    {
        private int[] _keyStart = new int[1024];
        private int[] _keyLen = new int[1024];
        private uint[] _hash = new uint[1024];
        private int[] _count = new int[1024];

        public int Size { get; private set; }

        public void Add(byte[] text, int start, int length, uint h, int amount)
        {
            int mask = _keyLen.Length - 1;
            int i = (int)(h & (uint)mask);
            while (true)
            {
                int len = _keyLen[i];
                if (len == 0)
                {
                    if (Size * 2 > _keyLen.Length)
                    {
                        Grow();
                        Add(text, start, length, h, amount);
                        return;
                    }

                    _keyStart[i] = start;
                    _keyLen[i] = length;
                    _hash[i] = h;
                    _count[i] = amount;
                    Size++;
                    return;
                }

                if (_hash[i] == h && len == length &&
                    text.AsSpan(_keyStart[i], length).SequenceEqual(text.AsSpan(start, length)))
                {
                    _count[i] += amount;
                    return;
                }

                i = (i + 1) & mask;
            }
        }

        public void MergeFrom(OpenAddressingTable other, byte[] text)
        {
            for (int i = 0; i < other._keyLen.Length; i++)
            {
                if (other._keyLen[i] != 0)
                {
                    Add(text, other._keyStart[i], other._keyLen[i], other._hash[i], other._count[i]);
                }
            }
        }

        public int[] Counts()
        {
            var counts = new int[Size];
            int n = 0;
            for (int i = 0; i < _keyLen.Length; i++)
            {
                if (_keyLen[i] != 0)
                {
                    counts[n++] = _count[i];
                }
            }

            return counts;
        }

        private void Grow()
        {
            int[] oldStart = _keyStart, oldLen = _keyLen, oldCount = _count;
            uint[] oldHash = _hash;
            int capacity = oldLen.Length * 2;
            _keyStart = new int[capacity];
            _keyLen = new int[capacity];
            _hash = new uint[capacity];
            _count = new int[capacity];
            int mask = capacity - 1;
            for (int j = 0; j < oldLen.Length; j++)
            {
                if (oldLen[j] == 0)
                {
                    continue;
                }

                int i = (int)(oldHash[j] & (uint)mask);
                while (_keyLen[i] != 0)
                {
                    i = (i + 1) & mask;
                }

                _keyStart[i] = oldStart[j];
                _keyLen[i] = oldLen[j];
                _hash[i] = oldHash[j];
                _count[i] = oldCount[j];
            }
        }
    }
    // </strategy:openaddressing>

    private static TimeSpan CpuTime()
    {
        using var self = Process.GetCurrentProcess();
        return self.TotalProcessorTime;
    }

    private static long CollectAndMeasure()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private sealed class Options
    {
        public Options()
        {
        }

        public Options(int threads, long words, uint vocabulary, uint seed, string strategy)
        {
            Threads = threads;
            Words = words;
            Vocabulary = vocabulary;
            Seed = seed;
            Strategy = strategy;
        }

        public int Threads { get; private set; } = 1;
        public long Words { get; private set; } = 5_000_000;
        public uint Vocabulary { get; private set; } = 100_000;
        public uint Seed { get; private set; } = 42;
        public string Strategy { get; private set; } = "builtin";

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--threads":
                        o.Threads = (int)ParseLong(Next(args, ref i), "threads", 1, 4096);
                        break;
                    case "--param":
                        string kv = Next(args, ref i);
                        int eq = kv.IndexOf('=');
                        if (eq <= 0)
                        {
                            throw new ArgumentException("--param needs key=value");
                        }

                        string key = kv.Substring(0, eq);
                        string value = kv.Substring(eq + 1);
                        switch (key)
                        {
                            case "words": o.Words = ParseLong(value, "words", 1, 100_000_000); break;
                            case "vocabulary": o.Vocabulary = (uint)ParseLong(value, "vocabulary", 1, 10_000_000); break;
                            case "seed": o.Seed = (uint)ParseLong(value, "seed", 1, 4_294_967_295); break;
                            case "strategy":
                                o.Strategy = value switch
                                {
                                    "builtin" or "openaddressing" => value,
                                    _ => throw new ArgumentException("unknown strategy '" + value + "'"),
                                };
                                break;
                            default: throw new ArgumentException("unknown parameter '" + key + "'");
                        }

                        break;
                    default:
                        throw new ArgumentException("unknown argument '" + args[i] + "'");
                }
            }

            return o;
        }

        private static string Next(string[] args, ref int i)
        {
            if (i + 1 >= args.Length)
            {
                throw new ArgumentException(args[i] + " needs a value");
            }

            return args[++i];
        }

        private static long ParseLong(string text, string name, long min, long max)
        {
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long v) || v < min || v > max)
            {
                throw new ArgumentException(name + " must be an integer between " + min + " and " + max);
            }

            return v;
        }
    }
}
