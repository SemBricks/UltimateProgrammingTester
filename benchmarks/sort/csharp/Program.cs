// Sort benchmark — C# implementation. See ../SPEC.md.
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

namespace SortBench;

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

        // Warm-up: a small sort with the same algorithm and thread count, so JIT compilation and
        // one-time runtime allocations are not part of the measurement.
        WarmUp(options);

        long heapBefore = CollectAndMeasure();
        long allocatedBefore = GC.GetTotalAllocatedBytes(true);

        // All arrays live only inside Measure(), so they are unreachable once it returns.
        var m = Measure(options);
        long allocatedAfter = GC.GetTotalAllocatedBytes(true);
        long heapAfter = CollectAndMeasure();
        bool valid = m.Valid;
        long checksum = m.Checksum;
        TimeSpan cpuBefore = m.CpuBefore;
        TimeSpan cpuAfter = m.CpuAfter;
        var stopwatch = m.Stopwatch;

        long peakMemory;
        using (var self = Process.GetCurrentProcess())
        {
            self.Refresh();
            peakMemory = self.PeakWorkingSet64;
        }

        long elapsedNs = (long)(stopwatch.ElapsedTicks * (1_000_000_000.0 / Stopwatch.Frequency));

        using var output = new MemoryStream();
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteString("language", "csharp");
            json.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            json.WriteNumber("threads", options.Threads);
            json.WriteNumber("operations", options.N);
            json.WriteNumber("checksum", checksum);
            json.WriteBoolean("valid", valid);
            json.WriteNumber("elapsedNs", elapsedNs);
            json.WriteNumber("cpuTimeNs", (cpuAfter - cpuBefore).Ticks * 100);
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
        int[] w = Generate(20_000, options.Seed);
        int[]? wb = options.Threads > 1 ? new int[w.Length] : null;
        SortAll(w, wb, options.Threads, options.Quicksort, reportProgress: false);
    }

    private sealed record Measurement(bool Valid, long Checksum, TimeSpan CpuBefore, TimeSpan CpuAfter, Stopwatch Stopwatch);

    /// <summary>Generates the data, sorts it (timed) and verifies it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Measurement Measure(Options options)
    {
        int[] data = Generate(options.N, options.Seed);
        uint sumBefore = Sum32(data);
        int[]? buffer = options.Threads > 1 ? new int[options.N] : null;

        TimeSpan cpuBefore = CpuTime();
        var stopwatch = Stopwatch.StartNew();
        int[] sorted = SortAll(data, buffer, options.Threads, options.Quicksort, reportProgress: true);
        stopwatch.Stop();
        TimeSpan cpuAfter = CpuTime();

        bool valid = IsSorted(sorted) && Sum32(sorted) == sumBefore;
        return new Measurement(valid, sorted[options.N / 2], cpuBefore, cpuAfter, stopwatch);
    }

    // xorshift32; values are 31-bit non-negative integers (identical in every language).
    private static int[] Generate(int n, uint seed)
    {
        var a = new int[n];
        uint x = seed;
        for (int i = 0; i < n; i++)
        {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            a[i] = (int)(x >> 1);
        }

        return a;
    }

    private static uint Sum32(int[] a)
    {
        uint s = 0;
        foreach (int v in a)
        {
            s = unchecked(s + (uint)v);
        }

        return s;
    }

    private static bool IsSorted(int[] a)
    {
        for (int i = 1; i < a.Length; i++)
        {
            if (a[i - 1] > a[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sorts T chunks in parallel, then merges them pairwise in parallel rounds.</summary>
    private static int[] SortAll(int[] data, int[]? buffer, int threads, bool quicksort, bool reportProgress)
    {
        int n = data.Length;
        var bounds = new int[threads + 1];
        for (int t = 0; t <= threads; t++)
        {
            bounds[t] = (int)((long)n * t / threads);
        }

        int rounds = 0;
        for (int runs = threads; runs > 1; runs = (runs + 1) / 2)
        {
            rounds++;
        }

        int total = threads + rounds;
        int done = 0;
        if (reportProgress)
        {
            WriteProgress(done, total);
        }

        var jobs = new List<Action>(threads);
        for (int t = 0; t < threads; t++)
        {
            int lo = bounds[t];
            int hi = bounds[t + 1];
            jobs.Add(() =>
            {
                if (quicksort)
                {
                    QuickSort(data, lo, hi);
                }
                else
                {
                    SortBuiltin(data, lo, hi);
                }
            });
        }

        RunParallel(jobs);
        done += threads;
        if (reportProgress)
        {
            WriteProgress(done, total);
        }

        int[] src = data;
        int[] dst = buffer ?? data;
        while (bounds.Length - 1 > 1)
        {
            int runs = bounds.Length - 1;
            int newRuns = (runs + 1) / 2;
            var newBounds = new int[newRuns + 1];
            var merges = new List<Action>(newRuns);
            int[] s = src;
            int[] d = dst;
            for (int r = 0; r < newRuns; r++)
            {
                int a = bounds[2 * r];
                newBounds[r] = a;
                if (2 * r + 1 < runs)
                {
                    int b = bounds[2 * r + 1];
                    int c = bounds[2 * r + 2];
                    merges.Add(() => Merge(s, a, b, c, d));
                }
                else
                {
                    int c = bounds[runs];
                    merges.Add(() => Array.Copy(s, a, d, a, c - a));
                }
            }

            newBounds[newRuns] = n;
            RunParallel(merges);
            bounds = newBounds;
            (src, dst) = (dst, src);
            done++;
            if (reportProgress)
            {
                WriteProgress(done, total);
            }
        }

        return src;
    }

    /// <summary>Two-pointer merge of src[a..b) and src[b..c) into dst[a..c); the left run wins ties.</summary>
    private static void Merge(int[] src, int a, int b, int c, int[] dst)
    {
        int i = a, j = b, k = a;
        while (i < b && j < c)
        {
            dst[k++] = src[i] <= src[j] ? src[i++] : src[j++];
        }

        while (i < b)
        {
            dst[k++] = src[i++];
        }

        while (j < c)
        {
            dst[k++] = src[j++];
        }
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
                Name = "sort-worker-" + t.ToString(CultureInfo.InvariantCulture),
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

    // <strategy:builtin>
    // The standard library sort: an introsort (quicksort + heapsort + insertion sort).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SortBuiltin(int[] a, int lo, int hi)
    {
        Array.Sort(a, lo, hi - lo);
    }
    // </strategy:builtin>

    // <strategy:quicksort>
    // Identical hand-written quicksort in every language (median-of-three, Hoare-style partition,
    // insertion sort below 17 elements, recursion on the smaller side only).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void QuickSort(int[] a, int lo, int hi)
    {
        while (hi - lo > 16)
        {
            int mid = lo + ((hi - lo) >> 1);
            int x = a[lo], y = a[mid], z = a[hi - 1];
            int pivot = Math.Max(Math.Min(x, y), Math.Min(Math.Max(x, y), z));
            int i = lo, j = hi - 1;
            while (i <= j)
            {
                while (a[i] < pivot)
                {
                    i++;
                }

                while (a[j] > pivot)
                {
                    j--;
                }

                if (i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }

            if (j + 1 - lo < hi - i)
            {
                QuickSort(a, lo, j + 1);
                lo = i;
            }
            else
            {
                QuickSort(a, i, hi);
                hi = j + 1;
            }
        }

        for (int i = lo + 1; i < hi; i++)
        {
            int v = a[i];
            int k = i - 1;
            while (k >= lo && a[k] > v)
            {
                a[k + 1] = a[k];
                k--;
            }

            a[k + 1] = v;
        }
    }
    // </strategy:quicksort>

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
        public int N { get; private set; } = 10_000_000;
        public uint Seed { get; private set; } = 42;
        public bool Quicksort { get; private set; }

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
                            case "n": o.N = (int)ParseLong(value, "n", 1, 200_000_000); break;
                            case "seed": o.Seed = (uint)ParseLong(value, "seed", 1, 4_294_967_295); break;
                            case "algorithm":
                                o.Quicksort = value switch
                                {
                                    "builtin" => false,
                                    "quicksort" => true,
                                    _ => throw new ArgumentException("unknown algorithm '" + value + "'"),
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
