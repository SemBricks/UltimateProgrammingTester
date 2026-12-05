// Binary trees benchmark — C# implementation. See ../SPEC.md.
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

namespace BinaryTrees;

internal static class Program
{
    private const int MinDepth = 4;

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

        // Warm-up: the whole algorithm once with depth 6, same strategy and thread count, so JIT compilation
        // and one-time runtime allocations are not part of the measurement.
        WarmUp(options);

        long heapBefore = CollectAndMeasure();
        long allocatedBefore = GC.GetTotalAllocatedBytes(true);

        // All trees live only inside Measure(), so they are unreachable once it returns.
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
        long expected = ExpectedNodes(options.Depth);

        using var output = new MemoryStream();
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteString("language", "csharp");
            json.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            json.WriteNumber("threads", options.Threads);
            json.WriteNumber("operations", m.Checksum);
            json.WriteNumber("checksum", m.Checksum);
            json.WriteBoolean("valid", m.Checksum == expected);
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
    private static void WarmUp(Options options) => Run(6, options.Threads, options.Arena, reportProgress: false);

    private sealed record Measurement(long Checksum, TimeSpan CpuBefore, TimeSpan CpuAfter, Stopwatch Stopwatch, long GcCount, long GcPauseNs);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Measurement Measure(Options options)
    {
        int gcBefore = GC.CollectionCount(0);
        long pauseBefore = GcPauseTicks();
        TimeSpan cpuBefore = CpuTime();
        var stopwatch = Stopwatch.StartNew();
        long checksum = Run(options.Depth, options.Threads, options.Arena, reportProgress: true);
        stopwatch.Stop();
        TimeSpan cpuAfter = CpuTime();
        long pauseAfter = GcPauseTicks();
        int gcAfter = GC.CollectionCount(0);

        long pauseNs = pauseBefore < 0 ? -1 : (pauseAfter - pauseBefore) * 100;
        return new Measurement(checksum, cpuBefore, cpuAfter, stopwatch, gcAfter - gcBefore, pauseNs);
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

    /// <summary>Independent formula: total number of nodes the algorithm builds for depth parameter N.</summary>
    private static long ExpectedNodes(int n)
    {
        int maxDepth = Math.Max(MinDepth + 2, n);
        long total = Nodes(maxDepth + 1) + Nodes(maxDepth);
        for (int d = MinDepth; d <= maxDepth; d += 2)
        {
            total += (1L << (maxDepth - d + MinDepth)) * Nodes(d);
        }

        return total;

        static long Nodes(int d) => (1L << (d + 1)) - 1;
    }

    // ------------------------------------------------------------------ measured section

    /// <summary>Stretch tree, long-lived tree, all depth levels (in parallel), long-lived check. Returns the sum of all checks.</summary>
    private static long Run(int n, int threads, bool arena, bool reportProgress)
    {
        int maxDepth = Math.Max(MinDepth + 2, n);
        int levels = (maxDepth - MinDepth) / 2 + 1;
        int total = 3 + levels;
        int done = 0;
        if (reportProgress)
        {
            WriteProgress(done, total);
        }

        return arena
            ? RunArena(maxDepth, threads, reportProgress, ref done, total)
            : RunHeap(maxDepth, threads, reportProgress, ref done, total);
    }

    private static long RunHeap(int maxDepth, int threads, bool reportProgress, ref int done, int total)
    {
        long checksum = StretchHeap(maxDepth + 1);
        Step(reportProgress, ref done, total);

        Node longLived = BottomUpTree(maxDepth);
        Step(reportProgress, ref done, total);

        for (int d = MinDepth; d <= maxDepth; d += 2)
        {
            long iterations = 1L << (maxDepth - d + MinDepth);
            int depth = d;
            var sums = new long[threads];
            RunParallel(threads, t =>
            {
                long from = iterations * t / threads;
                long to = iterations * (t + 1) / threads;
                long sum = 0;
                for (long i = from; i < to; i++)
                {
                    sum += Check(BottomUpTree(depth));
                }

                sums[t] = sum;
            });

            foreach (long s in sums)
            {
                checksum += s;
            }

            Step(reportProgress, ref done, total);
        }

        checksum += Check(longLived);
        Step(reportProgress, ref done, total);
        return checksum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StretchHeap(int depth) => Check(BottomUpTree(depth));

    private static long RunArena(int maxDepth, int threads, bool reportProgress, ref int done, int total)
    {
        long checksum = StretchArena(maxDepth + 1);
        Step(reportProgress, ref done, total);

        var longLived = new Arena(maxDepth);
        int longLivedRoot = BottomUpTreeArena(longLived, maxDepth);
        Step(reportProgress, ref done, total);

        // One arena per worker thread, sized for the largest tree it builds, reused for every tree.
        var arenas = new Arena?[threads];
        for (int d = MinDepth; d <= maxDepth; d += 2)
        {
            long iterations = 1L << (maxDepth - d + MinDepth);
            int depth = d;
            var sums = new long[threads];
            RunParallel(threads, t =>
            {
                Arena a = arenas[t] ??= new Arena(maxDepth);
                long from = iterations * t / threads;
                long to = iterations * (t + 1) / threads;
                long sum = 0;
                for (long i = from; i < to; i++)
                {
                    a.Next = 0;
                    sum += CheckArena(a, BottomUpTreeArena(a, depth));
                }

                sums[t] = sum;
            });

            foreach (long s in sums)
            {
                checksum += s;
            }

            Step(reportProgress, ref done, total);
        }

        checksum += CheckArena(longLived, longLivedRoot);
        Step(reportProgress, ref done, total);
        GC.KeepAlive(arenas);
        return checksum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StretchArena(int depth)
    {
        var a = new Arena(depth);
        return CheckArena(a, BottomUpTreeArena(a, depth));
    }

    // <strategy:heap>
    // One normal heap object per node: every tree is millions of small objects for the allocator
    // and garbage collector. Discarding a tree = dropping the last reference to its root.
    private sealed class Node
    {
        public readonly Node? Left;
        public readonly Node? Right;

        public Node(Node? left, Node? right)
        {
            Left = left;
            Right = right;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node BottomUpTree(int depth) =>
        depth > 0 ? new Node(BottomUpTree(depth - 1), BottomUpTree(depth - 1)) : new Node(null, null);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Check(Node node) =>
        node.Left is null ? 1 : 1 + Check(node.Left) + Check(node.Right!);
    // </strategy:heap>

    // <strategy:arena>
    // No per-node allocation: nodes live in two int arrays (index -1 = no child) owned by one thread.
    // Discarding a tree = resetting Next to 0.
    private sealed class Arena
    {
        public readonly int[] Left;
        public readonly int[] Right;
        public int Next;

        public Arena(int depth)
        {
            int size = (1 << (depth + 1)) - 1;
            Left = new int[size];
            Right = new int[size];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int BottomUpTreeArena(Arena arena, int depth)
    {
        int index = arena.Next++;
        if (depth > 0)
        {
            arena.Left[index] = BottomUpTreeArena(arena, depth - 1);
            arena.Right[index] = BottomUpTreeArena(arena, depth - 1);
        }
        else
        {
            arena.Left[index] = -1;
            arena.Right[index] = -1;
        }

        return index;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CheckArena(Arena arena, int index)
    {
        int left = arena.Left[index];
        return left < 0 ? 1 : 1 + CheckArena(arena, left) + CheckArena(arena, arena.Right[index]);
    }
    // </strategy:arena>

    private static void Step(bool reportProgress, ref int done, int total)
    {
        done++;
        if (reportProgress)
        {
            WriteProgress(done, total);
        }
    }

    /// <summary>One thread per job index (a single job runs on the calling thread).</summary>
    private static void RunParallel(int threads, Action<int> job)
    {
        if (threads == 1)
        {
            job(0);
            return;
        }

        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int index = t;
            workers[t] = new Thread(() => job(index))
            {
                IsBackground = true,
                Name = "binarytrees-worker-" + t.ToString(CultureInfo.InvariantCulture),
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

    private static void WriteProgress(int done, int total) =>
        Console.WriteLine("PROGRESS " + done.ToString(CultureInfo.InvariantCulture) + " " + total.ToString(CultureInfo.InvariantCulture));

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
        public int Threads { get; private set; } = 1;
        public int Depth { get; private set; } = 18;
        public bool Arena { get; private set; }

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
                            case "depth": o.Depth = (int)ParseLong(value, "depth", 6, 22); break;
                            case "strategy":
                                o.Arena = value switch
                                {
                                    "heap" => false,
                                    "arena" => true,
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
