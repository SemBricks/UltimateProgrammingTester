// Custom test harness — C#. Do not edit: your code goes in UserCode.cs.
// Keep this file compatible with C# 10 / .NET 6.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace CustomTest;

internal static class Harness
{
    private static int Main(string[] args)
    {
        int threads = 1;
        long n = 1;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--threads":
                        threads = (int)ParseLong(Next(args, ref i), "threads", 1, 4096);
                        break;
                    case "--param":
                        string kv = Next(args, ref i);
                        int eq = kv.IndexOf('=');
                        if (eq <= 0 || kv.Substring(0, eq) != "n")
                        {
                            throw new ArgumentException("unknown parameter '" + kv + "'");
                        }

                        n = ParseLong(kv.Substring(eq + 1), "n", 1, 1_000_000_000_000);
                        break;
                    default:
                        throw new ArgumentException("unknown argument '" + args[i] + "'");
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR " + ex.Message);
            return 2;
        }

        try
        {
            return Run(n, threads);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR your Work function threw: " + ex);
            return 1;
        }
    }

    private static int Run(long n, int threads)
    {
        Console.WriteLine("READY");

        // Warm-up: JIT-compiles the user's code before anything is measured.
        Warmup(n);

        long heapBefore = CollectAndMeasure();
        long allocatedBefore = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("PROGRESS 0 1");

        TimeSpan cpuBefore = CpuTime();
        GcSnapshot gcBefore = GcSnapshot.Take();
        var stopwatch = Stopwatch.StartNew();
        long checksum = Execute(n, threads);
        stopwatch.Stop();
        GcSnapshot gcAfter = GcSnapshot.Take();
        TimeSpan cpuAfter = CpuTime();

        Console.WriteLine("PROGRESS 1 1");
        long allocatedAfter = GC.GetTotalAllocatedBytes(true);
        long heapAfter = CollectAndMeasure();
        long peakMemory;
        using (var self = Process.GetCurrentProcess())
        {
            self.Refresh();
            peakMemory = self.PeakWorkingSet64;
        }

        long elapsedNs = (long)(stopwatch.ElapsedTicks * (1_000_000_000.0 / Stopwatch.Frequency));
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteString("language", "csharp");
            json.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            json.WriteNumber("threads", threads);
            json.WriteNumber("operations", n);
            json.WriteNumber("checksum", checksum);
            json.WriteBoolean("valid", true);
            json.WriteNumber("elapsedNs", elapsedNs);
            json.WriteNumber("cpuTimeNs", (cpuAfter - cpuBefore).Ticks * 100);
            GcSnapshot.Write(json, gcBefore, gcAfter);
            json.WriteNumber("peakMemoryBytes", peakMemory);
            json.WriteNumber("heapBeforeBytes", heapBefore);
            json.WriteNumber("heapAfterBytes", heapAfter);
            json.WriteNumber("leakedBytes", heapAfter - heapBefore);
            json.WriteNumber("allocatedBytes", allocatedAfter - allocatedBefore);
            json.WriteEndObject();
        }

        Console.WriteLine("RESULT " + Encoding.UTF8.GetString(buffer.ToArray()));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Warmup(long n) => UserCode.Work(Math.Min(n, 1000), 0, 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Execute(long n, int threads)
    {
        var results = new long[threads];
        Exception? failure = null;
        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int index = t;
            workers[t] = new Thread(() =>
            {
                try
                {
                    results[index] = UserCode.Work(n, index, threads);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                }
            })
            {
                IsBackground = true,
                Name = "work-" + index.ToString(CultureInfo.InvariantCulture),
            };
        }

        foreach (var worker in workers)
        {
            worker.Start();
        }

        foreach (var worker in workers)
        {
            worker.Join();
        }

        if (failure is not null)
        {
            throw failure;
        }

        long sum = 0;
        foreach (var value in results)
        {
            sum = unchecked(sum + value);
        }

        return sum;
    }

    private static TimeSpan CpuTime()
    {
        using var self = Process.GetCurrentProcess();
        return self.TotalProcessorTime;
    }

    // Garbage-collector activity during the measured section (see benchmarks/README.md).
    private readonly struct GcSnapshot
    {
        private GcSnapshot(int count, long pauseTicks)
        {
            Count = count;
            PauseTicks = pauseTicks;
        }

        private int Count { get; }
        private long PauseTicks { get; }

        // Every collection includes generation 0, so its count is the total number of GCs.
        public static GcSnapshot Take() =>
#if NET7_0_OR_GREATER
            new(GC.CollectionCount(0), GC.GetTotalPauseDuration().Ticks);
#else
            new(GC.CollectionCount(0), -1);
#endif

        public static void Write(Utf8JsonWriter json, GcSnapshot before, GcSnapshot after)
        {
            json.WriteNumber("gcCount", after.Count - before.Count);
            if (before.PauseTicks >= 0)
            {
                json.WriteNumber("gcPauseNs", (after.PauseTicks - before.PauseTicks) * 100);
            }
        }
    }

    private static long CollectAndMeasure()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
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
