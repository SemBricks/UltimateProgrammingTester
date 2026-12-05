// Recursion benchmark — C# implementation. See ../SPEC.md.
// Keep this file compatible with C# 10 / .NET 6 so every selectable .NET version can build it.
// Every computation runs on a worker thread with a 256 MB stack, so deep recursion (A(3, 12) is ~32,766 calls
// deep) never depends on the default 1 MB stack.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Recursion;

internal static class Program
{
    private const int StackSize = 256 * 1024 * 1024;

    // Ackermann call counts for A(3, m), m = 0..12 (see ../reference/reference.py, c3).
    private static readonly long[] AckermannCalls =
    {
        15, 106, 541, 2432, 10307, 42438, 172233, 693964, 2785999, 11164370, 44698325, 178875096, 715664091,
    };

    private static long s_repetitionsDone;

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

        // Warm-up: same strategy and thread count with n = 20 / m = 5 and R = T, so the JIT has compiled
        // (and tiered up) the recursive functions before the measurement.
        WarmUp(options);

        long heapBefore = CollectAndMeasure();
        long allocatedBefore = GC.GetTotalAllocatedBytes(true);

        var m = Measure(options, options.Input, options.Repeat, reportProgress: true);

        long allocatedAfter = GC.GetTotalAllocatedBytes(true);
        long heapAfter = CollectAndMeasure();

        long peakMemory;
        using (var self = Process.GetCurrentProcess())
        {
            self.Refresh();
            peakMemory = self.PeakWorkingSet64;
        }

        long elapsedNs = (long)(m.Stopwatch.ElapsedTicks * (1_000_000_000.0 / Stopwatch.Frequency));
        long expected = Expected(options.Strategy, options.Input);
        bool valid = m.AllCorrect && m.Checksum == expected * options.Repeat;
        long callsPerComputation = options.Strategy == Strategy.Ackermann
            ? AckermannCalls[options.Input]
            : 2 * FibLoop(options.Input + 1) - 1;

        using var output = new MemoryStream();
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteString("language", "csharp");
            json.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            json.WriteNumber("threads", options.Threads);
            json.WriteNumber("operations", callsPerComputation * options.Repeat);
            json.WriteNumber("checksum", m.Checksum);
            json.WriteBoolean("valid", valid);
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
        int input = options.Strategy == Strategy.Ackermann ? 5 : 20;
        Measure(options, input, options.Threads, reportProgress: false);
    }

    private sealed record Measurement(long Checksum, bool AllCorrect, TimeSpan CpuBefore, TimeSpan CpuAfter, Stopwatch Stopwatch, long GcCount, long GcPauseNs);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Measurement Measure(Options options, int input, int repeat, bool reportProgress)
    {
        // The input is read from memory for every repetition, so no compiler can compute it once and reuse it.
        var inputs = new long[repeat];
        for (int r = 0; r < repeat; r++)
        {
            inputs[r] = input;
        }

        long expected = Expected(options.Strategy, input);
        int threads = options.Threads;
        var sums = new long[threads];
        var correct = new bool[threads];

        int gcBefore = GC.CollectionCount(0);
        long pauseBefore = GcPauseTicks();
        TimeSpan cpuBefore = CpuTime();
        var stopwatch = Stopwatch.StartNew();

        Interlocked.Exchange(ref s_repetitionsDone, 0);
        if (reportProgress)
        {
            WriteProgress(0, repeat);
        }

        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int index = t;
            int from = (int)((long)repeat * t / threads);
            int to = (int)((long)repeat * (t + 1) / threads);
            workers[t] = new Thread(() => RunRepetitions(options.Strategy, inputs, from, to, expected, sums, correct, index), StackSize)
            {
                IsBackground = true,
                Name = "recursion-worker-" + t.ToString(CultureInfo.InvariantCulture),
            };
        }

        foreach (var w in workers)
        {
            w.Start();
        }

        foreach (var w in workers)
        {
            while (!w.Join(250))
            {
                if (reportProgress)
                {
                    WriteProgress(Interlocked.Read(ref s_repetitionsDone), repeat);
                }
            }
        }

        stopwatch.Stop();
        TimeSpan cpuAfter = CpuTime();
        long pauseAfter = GcPauseTicks();
        int gcAfter = GC.CollectionCount(0);

        if (reportProgress)
        {
            WriteProgress(repeat, repeat);
        }

        long checksum = 0;
        bool allCorrect = true;
        for (int t = 0; t < threads; t++)
        {
            checksum += sums[t];
            allCorrect &= correct[t];
        }

        long pauseNs = pauseBefore < 0 ? -1 : (pauseAfter - pauseBefore) * 100;
        return new Measurement(checksum, allCorrect, cpuBefore, cpuAfter, stopwatch, gcAfter - gcBefore, pauseNs);
    }

    private static void RunRepetitions(Strategy strategy, long[] inputs, int from, int to, long expected, long[] sums, bool[] correct, int index)
    {
        long sum = 0;
        bool ok = true;
        for (int r = from; r < to; r++)
        {
            long value = strategy switch
            {
                Strategy.Fibonacci => Fib(inputs[r]),
                Strategy.Ackermann => Ack(3, inputs[r]),
                _ => FibStack(inputs[r]),
            };
            ok &= value == expected;
            sum += value;
            Interlocked.Increment(ref s_repetitionsDone);
        }

        sums[index] = sum;
        correct[index] = ok;
    }

    // <strategy:fibonacci>
    // Naive recursive Fibonacci: millions of tiny calls, measuring the cost of a function call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Fib(long k) => k < 2 ? k : Fib(k - 1) + Fib(k - 2);
    // </strategy:fibonacci>

    // <strategy:ackermann>
    // The Ackermann function, called as Ack(3, m): very deep recursion (A(3, 12) nests ~32,766 calls).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Ack(long m, long n) =>
        m == 0 ? n + 1
        : n == 0 ? Ack(m - 1, 1)
        : Ack(m - 1, Ack(m, n - 1));
    // </strategy:ackermann>

    // <strategy:explicitstack>
    // The same Fibonacci tree walked with a manual stack instead of recursive calls.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long FibStack(long n)
    {
        var stack = new long[n + 2];
        int top = 0;
        stack[top++] = n;
        long sum = 0;
        while (top > 0)
        {
            long k = stack[--top];
            if (k < 2)
            {
                sum += k;
            }
            else
            {
                stack[top++] = k - 1;
                stack[top++] = k - 2;
            }
        }

        return sum;
    }
    // </strategy:explicitstack>

    /// <summary>fib(n) with a simple loop, or A(3, m) = 2^(m+3) − 3.</summary>
    private static long Expected(Strategy strategy, int input) =>
        strategy == Strategy.Ackermann ? (1L << (input + 3)) - 3 : FibLoop(input);

    private static long FibLoop(int n)
    {
        long a = 0, b = 1;
        for (int i = 0; i < n; i++)
        {
            long next = a + b;
            a = b;
            b = next;
        }

        return a;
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

    private static void WriteProgress(long done, long total) =>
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

    private enum Strategy
    {
        Fibonacci,
        Ackermann,
        ExplicitStack,
    }

    private sealed class Options
    {
        private int _fib = 32;
        private int _ackermann = 9;

        public int Threads { get; private set; } = 1;
        public int Repeat { get; private set; } = 16;
        public Strategy Strategy { get; private set; } = Strategy.Fibonacci;

        /// <summary>The input of the selected strategy: n for fibonacci / explicitstack, m for ackermann.</summary>
        public int Input => Strategy == Strategy.Ackermann ? _ackermann : _fib;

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
                            case "fib": o._fib = (int)ParseLong(value, "fib", 1, 45); break;
                            case "ackermann": o._ackermann = (int)ParseLong(value, "ackermann", 0, 12); break;
                            case "repeat": o.Repeat = (int)ParseLong(value, "repeat", 1, 1024); break;
                            case "strategy":
                                o.Strategy = value switch
                                {
                                    "fibonacci" => Strategy.Fibonacci,
                                    "ackermann" => Strategy.Ackermann,
                                    "explicitstack" => Strategy.ExplicitStack,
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
