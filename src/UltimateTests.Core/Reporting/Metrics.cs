using System.Globalization;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Reporting;

public enum ReportMetric
{
    Speed,
    TotalTime,
    CpuTime,
    PeakMemory,
    Leaked,
    Allocated,
    GcPause,
    GcCount,
}

/// <summary>Describes one measurable aspect. For every metric lower is better.</summary>
public sealed record MetricInfo(
    ReportMetric Metric,
    string Title,
    string ShortTitle,
    string BestWord,
    string Explanation,
    Func<RunResult, double?> Selector,
    Func<double, string> Format)
{
    public override string ToString() => Title;
}

public static class Metrics
{
    public static readonly MetricInfo Speed = new(
        ReportMetric.Speed, "Speed (time of the test itself)", "Time", "fastest",
        "Time spent in the measured code only, without process start-up. Lower is better.",
        r => r.ElapsedMs, FormatMs);

    public static readonly MetricInfo TotalTime = new(
        ReportMetric.TotalTime, "Total time incl. start-up", "Total time", "quickest overall",
        "Wall time of the whole process, including runtime start-up, JIT warm-up and shutdown. Lower is better.",
        r => r.ProcessWallMs, FormatMs);

    public static readonly MetricInfo CpuTime = new(
        ReportMetric.CpuTime, "CPU time used", "CPU time", "most CPU-efficient",
        "Processor time summed over all threads during the test. Equal to the time × cores kept busy. Lower is better.",
        r => r.CpuTimeMs, FormatMs);

    public static readonly MetricInfo PeakMemory = new(
        ReportMetric.PeakMemory, "Peak memory usage", "Peak memory", "leanest",
        "Highest amount of RAM the process used at any moment (working set / resident set). Lower is better.",
        r => r.PeakMemoryBytes ?? r.HostPeakMemoryBytes, FormatBytes);

    public static readonly MetricInfo Leaked = new(
        ReportMetric.Leaked, "Memory leaks (retained after the test)", "Leaked", "cleanest",
        "Heap memory still held after the test finished and cleaned up, compared to just before it started. 0 is ideal.",
        r => r.LeakedBytes, FormatBytes);

    public static readonly MetricInfo Allocated = new(
        ReportMetric.Allocated, "Memory allocated during the test", "Allocated", "most frugal",
        "Total heap memory requested while the test ran (even if released again). Lower means less pressure on the allocator / GC.",
        r => r.AllocatedBytes, FormatBytes);

    public static readonly MetricInfo GcPause = new(
        ReportMetric.GcPause, "Garbage-collector pause time", "GC pauses", "least disturbed by the GC",
        "Time the garbage collector spent cleaning up memory during the test. Only C#, Java, Go, Node.js and Python have a garbage collector; Rust, C and C++ manage memory without one. Lower is better.",
        r => r.GcPauseMs, FormatMs);

    public static readonly MetricInfo GcCount = new(
        ReportMetric.GcCount, "Garbage collections", "GC runs", "fewest garbage collections",
        "How many times the garbage collector ran during the test. Many collections usually mean many short-lived allocations. Lower is better.",
        r => r.GcCount, v => $"{v:N0}×");

    public static readonly IReadOnlyList<MetricInfo> All = [Speed, TotalTime, CpuTime, PeakMemory, Leaked, Allocated, GcPause, GcCount];

    public static MetricInfo Get(ReportMetric metric) => All.First(m => m.Metric == metric);

    public static string FormatMs(double ms) => ms switch
    {
        >= 60_000 => $"{ms / 60_000:0.0} min",
        >= 10_000 => $"{ms / 1000:0.0} s",
        >= 1_000 => $"{ms / 1000:0.00} s",
        >= 100 => $"{ms:0} ms",
        >= 1 => $"{ms:0.0} ms",
        _ => $"{ms * 1000:0} µs",
    };

    public static string FormatBytes(double bytes)
    {
        var abs = Math.Abs(bytes);
        return abs switch
        {
            >= 1024d * 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024d * 1024 * 1024):0.00} GB"),
            >= 1024d * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024d * 1024):0.0} MB"),
            >= 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1024:0.0} KB"),
            _ => string.Create(CultureInfo.CurrentCulture, $"{bytes:0} B"),
        };
    }

    public static string FormatRatio(double ratio) => ratio >= 100 ? $"{ratio:N0}×" : ratio >= 10 ? $"{ratio:0}×" : $"{ratio:0.0}×";
}
