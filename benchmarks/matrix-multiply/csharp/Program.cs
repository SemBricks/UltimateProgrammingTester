// Matrix multiplication benchmark — C# implementation. See ../SPEC.md.
// Keep this file compatible with C# 10 / .NET 6 so every selectable .NET version can build it.
// Plain loops over flat double[] arrays: no libraries, no SIMD intrinsics, no unsafe code — the JIT does its normal job.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace MatrixMultiply;

internal static class Program
{
    private const int Block = 64;

    private static long s_rowsDone;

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

        // Warm-up: a 64×64 multiplication with the same strategy and thread count, so the JIT has compiled
        // (and tiered up) the hot loop before the measurement.
        WarmUp(options);

        long heapBefore = CollectAndMeasure();
        long allocatedBefore = GC.GetTotalAllocatedBytes(true);

        // The matrices live only inside Measure(), so they are unreachable once it returns.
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
        long n = options.N;

        using var output = new MemoryStream();
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteString("language", "csharp");
            json.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            json.WriteNumber("threads", options.Threads);
            json.WriteNumber("operations", n * n * n);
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
        const int n = 64;
        var (a, b, c) = Generate(n, options.Seed);
        Multiply(a, b, c, n, options.Threads, options.Strategy, reportProgress: false);
    }

    private sealed record Measurement(long Checksum, bool Valid, TimeSpan CpuBefore, TimeSpan CpuAfter, Stopwatch Stopwatch, long GcCount, long GcPauseNs);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Measurement Measure(Options options)
    {
        int n = options.N;
        var (a, b, c) = Generate(n, options.Seed);

        int gcBefore = GC.CollectionCount(0);
        long pauseBefore = GcPauseTicks();
        TimeSpan cpuBefore = CpuTime();
        var stopwatch = Stopwatch.StartNew();
        Multiply(a, b, c, n, options.Threads, options.Strategy, reportProgress: true);
        stopwatch.Stop();
        TimeSpan cpuAfter = CpuTime();
        long pauseAfter = GcPauseTicks();
        int gcAfter = GC.CollectionCount(0);

        var (checksum, valid) = Verify(c, n);
        long pauseNs = pauseBefore < 0 ? -1 : (pauseAfter - pauseBefore) * 100;
        return new Measurement(checksum, valid, cpuBefore, cpuAfter, stopwatch, gcAfter - gcBefore, pauseNs);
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

    /// <summary>A, then B, filled from xorshift32 with (next() % 17) - 8; C all zeros.</summary>
    private static (double[] A, double[] B, double[] C) Generate(int n, uint seed)
    {
        int size = n * n;
        var a = new double[size];
        var b = new double[size];
        var c = new double[size];
        uint x = seed;
        for (int i = 0; i < size; i++)
        {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            a[i] = (int)(x % 17) - 8;
        }

        for (int i = 0; i < size; i++)
        {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            b[i] = (int)(x % 17) - 8;
        }

        return (a, b, c);
    }

    /// <summary>checksum = Σ C[i][j] · ((i·31 + j·17) % 13 + 1); valid = every value is a whole number.</summary>
    private static (long Checksum, bool Valid) Verify(double[] c, int n)
    {
        long checksum = 0;
        bool valid = true;
        for (int i = 0; i < n; i++)
        {
            int row = i * n;
            for (int j = 0; j < n; j++)
            {
                double v = c[row + j];
                long whole = (long)v;
                if (whole != v)
                {
                    valid = false;
                }

                checksum += whole * (((i * 31L) + (j * 17L)) % 13 + 1);
            }
        }

        return (checksum, valid);
    }

    // ------------------------------------------------------------------ measured section

    /// <summary>Thread t computes rows [N·t/T, N·(t+1)/T); the calling thread reports progress every 250 ms.</summary>
    private static void Multiply(double[] a, double[] b, double[] c, int n, int threads, Strategy strategy, bool reportProgress)
    {
        Interlocked.Exchange(ref s_rowsDone, 0);
        if (reportProgress)
        {
            WriteProgress(0, n);
        }

        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int rowStart = (int)((long)n * t / threads);
            int rowEnd = (int)((long)n * (t + 1) / threads);
            workers[t] = new Thread(() => RunRows(a, b, c, n, rowStart, rowEnd, strategy))
            {
                IsBackground = true,
                Name = "matrix-worker-" + t.ToString(CultureInfo.InvariantCulture),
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
                    WriteProgress(Interlocked.Read(ref s_rowsDone), n);
                }
            }
        }

        if (reportProgress)
        {
            WriteProgress(n, n);
        }
    }

    private static void RunRows(double[] a, double[] b, double[] c, int n, int rowStart, int rowEnd, Strategy strategy)
    {
        switch (strategy)
        {
            case Strategy.Naive:
                MultiplyNaive(a, b, c, n, rowStart, rowEnd);
                break;
            case Strategy.Ikj:
                MultiplyIkj(a, b, c, n, rowStart, rowEnd);
                break;
            default:
                MultiplyBlocked(a, b, c, n, rowStart, rowEnd);
                break;
        }
    }

    // <strategy:naive>
    // Textbook i-j-k order: the inner loop walks B column by column (stride N), so for large N
    // almost every B access is a cache miss.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MultiplyNaive(double[] a, double[] b, double[] c, int n, int rowStart, int rowEnd)
    {
        for (int i = rowStart; i < rowEnd; i++)
        {
            int rowI = i * n;
            for (int j = 0; j < n; j++)
            {
                double sum = 0.0;
                int bIndex = j;
                for (int k = 0; k < n; k++)
                {
                    sum += a[rowI + k] * b[bIndex];
                    bIndex += n;
                }

                c[rowI + j] = sum;
            }

            Interlocked.Increment(ref s_rowsDone);
        }
    }
    // </strategy:naive>

    // <strategy:ikj>
    // Same work in i-k-j order: every array is read row by row, and the inner loop is a simple
    // "c[j] += a * b[j]" over row slices (Span<T>), so the JIT can drop most bounds checks.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MultiplyIkj(double[] a, double[] b, double[] c, int n, int rowStart, int rowEnd)
    {
        for (int i = rowStart; i < rowEnd; i++)
        {
            Span<double> rowC = c.AsSpan(i * n, n);
            ReadOnlySpan<double> rowA = a.AsSpan(i * n, n);
            for (int k = 0; k < rowA.Length; k++)
            {
                double aik = rowA[k];
                ReadOnlySpan<double> rowB = b.AsSpan(k * n, n);
                for (int j = 0; j < rowC.Length; j++)
                {
                    rowC[j] += aik * rowB[j];
                }
            }

            Interlocked.Increment(ref s_rowsDone);
        }
    }
    // </strategy:ikj>

    // <strategy:blocked>
    // Tiled i-k-j with 64×64 blocks: each tile of B is reused for 64 rows while it is still in the CPU cache.
    // Tile rows are taken as Span<T> slices, the normal C# way to work on part of an array.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MultiplyBlocked(double[] a, double[] b, double[] c, int n, int rowStart, int rowEnd)
    {
        for (int ii = rowStart; ii < rowEnd; ii += Block)
        {
            int iEnd = Math.Min(ii + Block, rowEnd);
            for (int kk = 0; kk < n; kk += Block)
            {
                int kEnd = Math.Min(kk + Block, n);
                for (int jj = 0; jj < n; jj += Block)
                {
                    int jEnd = Math.Min(jj + Block, n);
                    int width = jEnd - jj;
                    for (int i = ii; i < iEnd; i++)
                    {
                        int rowI = i * n;
                        Span<double> tileC = c.AsSpan(rowI + jj, width);
                        for (int k = kk; k < kEnd; k++)
                        {
                            double aik = a[rowI + k];
                            ReadOnlySpan<double> tileB = b.AsSpan(k * n + jj, width);
                            for (int j = 0; j < tileC.Length; j++)
                            {
                                tileC[j] += aik * tileB[j];
                            }
                        }
                    }
                }
            }

            Interlocked.Add(ref s_rowsDone, iEnd - ii);
        }
    }
    // </strategy:blocked>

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
        Naive,
        Ikj,
        Blocked,
    }

    private sealed class Options
    {
        public int Threads { get; private set; } = 1;
        public int N { get; private set; } = 1024;
        public uint Seed { get; private set; } = 42;
        public Strategy Strategy { get; private set; } = Strategy.Ikj;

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
                            case "n": o.N = (int)ParseLong(value, "n", 1, 4096); break;
                            case "seed": o.Seed = (uint)ParseLong(value, "seed", 1, uint.MaxValue); break;
                            case "strategy":
                                o.Strategy = value switch
                                {
                                    "naive" => Strategy.Naive,
                                    "ikj" => Strategy.Ikj,
                                    "blocked" => Strategy.Blocked,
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
