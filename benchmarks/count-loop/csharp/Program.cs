// Count loop benchmark — C# implementation.
// Keep this file compatible with C# 10 / .NET 6 so every selectable .NET version can build it.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace CountLoop;

internal static class Program
{
    private static long s_progress;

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

        // Warm-up with a tiny workload: initialises threading, statics and JIT so the
        // baseline below is not polluted by one-time runtime allocations.
        Execute(options.Threads, options.Threads, 1, options.Opaque, reportProgress: false);
        Interlocked.Exchange(ref s_progress, 0);

        long heapBefore = CollectAndMeasure();
        long allocatedBefore = GC.GetTotalAllocatedBytes(true);

        TimeSpan cpuBefore = CpuTime();
        GcSnapshot gcBefore = GcSnapshot.Take();
        var stopwatch = Stopwatch.StartNew();
        ulong checksum = Execute(options.Threads, options.X, options.Y, options.Opaque, reportProgress: true);
        stopwatch.Stop();
        GcSnapshot gcAfter = GcSnapshot.Take();
        TimeSpan cpuAfter = CpuTime();

        long allocatedAfter = GC.GetTotalAllocatedBytes(true);
        long heapAfter = CollectAndMeasure();
        long peakMemory;
        using (var self = Process.GetCurrentProcess())
        {
            self.Refresh();
            peakMemory = self.PeakWorkingSet64;
        }

        ulong operations = (ulong)options.X * (ulong)options.Y;
        long elapsedNs = (long)(stopwatch.ElapsedTicks * (1_000_000_000.0 / Stopwatch.Frequency));

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteString("language", "csharp");
            json.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            json.WriteNumber("threads", options.Threads);
            json.WriteNumber("operations", operations);
            json.WriteNumber("checksum", checksum);
            json.WriteBoolean("valid", checksum == operations);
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

    private static ulong Execute(int threads, long x, long y, bool opaque, bool reportProgress)
    {
        var partials = new ulong[threads];
        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int index = t;
            long from = x * t / threads;
            long to = x * (t + 1) / threads;
            workers[t] = new Thread(() =>
            {
                partials[index] = opaque ? CountOpaque(from, to, y) : CountPlain(from, to, y);
            })
            {
                IsBackground = true,
                Name = "count-worker-" + index.ToString(CultureInfo.InvariantCulture),
            };
        }

        foreach (var worker in workers)
        {
            worker.Start();
        }

        foreach (var worker in workers)
        {
            while (!worker.Join(250))
            {
                if (reportProgress)
                {
                    WriteProgress(x);
                }
            }
        }

        if (reportProgress)
        {
            WriteProgress(x);
        }

        ulong total = 0;
        foreach (var partial in partials)
        {
            total += partial;
        }

        return total;
    }

    private static void WriteProgress(long total) =>
        Console.WriteLine("PROGRESS " + Interlocked.Read(ref s_progress).ToString(CultureInfo.InvariantCulture)
            + " " + total.ToString(CultureInfo.InvariantCulture));

    // <strategy:opaque>
    // Every increment is a volatile read + volatile write of a local: the JIT must perform
    // the work and cannot fold the loop. Mirrors ptr::read_volatile/write_volatile in Rust.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong CountOpaque(long from, long to, long y)
    {
        ulong counter = 0;
        for (long i = from; i < to; i++)
        {
            for (long j = 0; j < y; j++)
            {
                Volatile.Write(ref counter, Volatile.Read(ref counter) + 1);
            }

            Interlocked.Increment(ref s_progress);
        }

        return counter;
    }
    // </strategy:opaque>

    // <strategy:plain>
    // Ordinary counter: the optimizer is free to do whatever it can.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong CountPlain(long from, long to, long y)
    {
        ulong counter = 0;
        for (long i = from; i < to; i++)
        {
            for (long j = 0; j < y; j++)
            {
                counter++;
            }

            Interlocked.Increment(ref s_progress);
        }

        return counter;
    }
    // </strategy:plain>

    private sealed class Options
    {
        public int Threads { get; private set; } = 1;
        public long X { get; private set; } = 1_000_000;
        public long Y { get; private set; } = 1_000_000;
        public bool Opaque { get; private set; } = true;

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--threads":
                        o.Threads = checked((int)ParseLong(Next(args, ref i), "threads", 1, 4096));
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
                            case "x": o.X = ParseLong(value, "x", 1, 1_000_000_000); break;
                            case "y": o.Y = ParseLong(value, "y", 1, 1_000_000_000); break;
                            case "mode":
                                o.Opaque = value switch
                                {
                                    "opaque" => true,
                                    "plain" => false,
                                    _ => throw new ArgumentException("unknown mode '" + value + "'"),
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
