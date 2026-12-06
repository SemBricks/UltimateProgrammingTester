using UltimateTests.Core.Model;
using UltimateTests.Core.Reporting;
using Xunit;

namespace UltimateTests.Core.Tests;

public sealed class ReportTests
{
    private static RunResult Run(string config, string strategy, double ms, Guid cycle) => new()
    {
        CycleId = cycle,
        BenchmarkId = "count-loop",
        BenchmarkName = "Count X times to Y",
        Language = "rust",
        LanguageName = "Rust",
        ConfigurationName = config,
        Strategy = strategy,
        Threads = 3,
        Status = RunStatus.Succeeded,
        Operations = 100_000_000_000,
        ElapsedMs = ms,
        Checksum = "100000000000",
        Parameters = new Dictionary<string, string> { ["x"] = "100000", ["y"] = "1000000", ["mode"] = strategy },
    };

    [Fact]
    public void ImpossiblyFastRunsAreFlaggedAndNotCrownedWinner()
    {
        var cycle = Guid.NewGuid();
        var report = CycleReport.Build(
            [Run("Rust stable", "plain", 0.5456, cycle), Run("Rust stable", "opaque", 8527.8, cycle), Run("C# 10.0", "opaque", 10990.7, cycle)],
            _ => new PlausibilityRule(10, "Tick only opaque.")).Single();

        var skipped = Assert.Single(report.Groups, g => g.WorkSkipped);
        Assert.Equal("plain", skipped.Strategy);

        Assert.Contains("too fast to be real", skipped.SkippedExplanation, StringComparison.Ordinal);
        Assert.Contains("Tick only opaque.", skipped.SkippedExplanation, StringComparison.Ordinal);

        var sections = report.Insights(Metrics.Speed);
        var warning = sections[0];
        Assert.StartsWith("⚠ Work skipped", warning.Title, StringComparison.Ordinal);
        Assert.StartsWith("Rust stable · plain · 3 threads was far too fast", warning.Items[0], StringComparison.Ordinal);
        Assert.Contains("Tick only opaque.", warning.Items);
        Assert.DoesNotContain(sections, s => s.Title == "Strategies" && s.Items.Any(i => i.Contains("faster than", StringComparison.Ordinal)));
        Assert.Contains(sections.Single(s => s.Title == "Strategies").Items, i => i.StartsWith("Not compared: Rust stable 'plain'", StringComparison.Ordinal));
        var insights = sections.SelectMany(s => s.Items).ToList();
        Assert.Contains(insights, i => i.StartsWith("Rust stable · opaque", StringComparison.Ordinal) && i.Contains("fastest", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutPlausibilityNothingIsFlagged()
    {
        var cycle = Guid.NewGuid();
        var report = CycleReport.Build([Run("Rust stable", "plain", 0.5, cycle)]).Single();
        Assert.DoesNotContain(report.Groups, g => g.WorkSkipped);
    }
}

public sealed class StabilityAndGcTests
{
    private static RunResult Run(string language, string name, double ms, long? gcCount, double? gcMs, Guid cycle) => new()
    {
        CycleId = cycle,
        BenchmarkId = "sort",
        BenchmarkName = "Sort N numbers",
        Language = language,
        LanguageName = name,
        ConfigurationName = name,
        Strategy = "builtin",
        Threads = 1,
        Status = RunStatus.Succeeded,
        Operations = 10_000_000,
        ElapsedMs = ms,
        GcCount = gcCount,
        GcPauseMs = gcMs,
        Parameters = new Dictionary<string, string> { ["n"] = "10000000", ["algorithm"] = "builtin" },
    };

    [Fact]
    public void VariationIsComputedFromRepetitions()
    {
        var cycle = Guid.NewGuid();
        var report = CycleReport.Build([Run("rust", "Rust", 100, null, null, cycle), Run("rust", "Rust", 110, null, null, cycle), Run("rust", "Rust", 90, null, null, cycle)]).Single();
        var variation = report.Groups.Single().Variation(Metrics.Speed);
        Assert.NotNull(variation);
        Assert.InRange(variation!.Value, 0.09, 0.11);
        Assert.Contains(report.Insights(Metrics.Speed), s => s.Title == "Stability");
    }

    [Fact]
    public void SingleRunsGetARepetitionsTip()
    {
        var cycle = Guid.NewGuid();
        var report = CycleReport.Build([Run("rust", "Rust", 100, null, null, cycle), Run("java", "Java", 200, 5, 12, cycle)]).Single();
        var stability = report.Insights(Metrics.Speed).Single(s => s.Title == "Stability");
        Assert.Contains("Repetitions", stability.Items[0], StringComparison.Ordinal);
    }

    [Fact]
    public void GarbageCollectionIsExplainedPerLanguage()
    {
        var cycle = Guid.NewGuid();
        var report = CycleReport.Build([Run("rust", "Rust", 100, null, null, cycle), Run("java", "Java", 200, 5, 12, cycle), Run("csharp", "C#", 150, 0, 0, cycle)]).Single();
        var memory = report.Insights(Metrics.Speed).Single(s => s.Title == "Memory").Items;
        Assert.Contains(memory, i => i.StartsWith("Garbage collector: Java", StringComparison.Ordinal) && i.Contains("5 times", StringComparison.Ordinal));
        Assert.Contains(memory, i => i.StartsWith("C#:", StringComparison.Ordinal) && i.Contains("never had to run", StringComparison.Ordinal));
        Assert.Contains(memory, i => i.StartsWith("Rust has no garbage collector", StringComparison.Ordinal));
    }

    [Fact]
    public void DifferenceWithinNoiseIsATie()
    {
        var cycle = Guid.NewGuid();
        var report = CycleReport.Build(
        [
            Run("rust", "Rust", 100, null, null, cycle), Run("rust", "Rust", 120, null, null, cycle),
            Run("c", "C", 112, null, null, cycle), Run("c", "C", 118, null, null, cycle),
        ]).Single();
        var headline = report.Insights(Metrics.Speed).Single(s => s.Title == "Headline").Items[0];
        Assert.Contains("Practically tied", headline, StringComparison.Ordinal);
    }
}

public sealed class LeakThresholdTests
{
    private static RunResult Run(long leaked, long? allocated, Guid cycle) => new()
    {
        CycleId = cycle, BenchmarkId = "binary-trees", BenchmarkName = "Binary trees", Language = "go", LanguageName = "Go",
        ConfigurationName = "Go 1.27", Strategy = "heap", Threads = 15, Status = RunStatus.Succeeded, ElapsedMs = 450,
        LeakedBytes = leaked, AllocatedBytes = allocated, Parameters = new Dictionary<string, string> { ["depth"] = "18" },
    };

    private static IReadOnlyList<string> Memory(RunResult r) =>
        CycleReport.Build([r]).Single().Insights(Metrics.Speed).Single(s => s.Title == "Memory").Items;

    [Fact]
    public void RuntimeBookkeepingAfterHugeAllocationIsNotALeak() =>
        Assert.Contains(Memory(Run(106_000, 1_043_000_000, Guid.NewGuid())), i => i.StartsWith("No memory leaks", StringComparison.Ordinal));

    [Fact]
    public void RealLeakIsStillReported() =>
        Assert.Contains(Memory(Run(40_000_000, 1_043_000_000, Guid.NewGuid())), i => i.StartsWith("Possible leaks", StringComparison.Ordinal));

    [Fact]
    public void WithoutAllocationOrPeakFigureThe64KbRuleApplies() =>
        Assert.Contains(Memory(Run(106_000, null, Guid.NewGuid())), i => i.StartsWith("Possible leaks", StringComparison.Ordinal));

    [Fact]
    public void RuntimeBookkeepingRelativeToPeakMemoryIsNotALeak()
    {
        var run = Run(91_000, null, Guid.NewGuid());
        run.PeakMemoryBytes = 78_000_000;
        Assert.Contains(Memory(run), i => i.StartsWith("No memory leaks", StringComparison.Ordinal));
    }
}

public sealed class SlowdownReasonTests
{
    private static RunResult Run(int threads, double ms, double? gcMs, Guid cycle) => new()
    {
        CycleId = cycle, BenchmarkId = "binary-trees", BenchmarkName = "Binary trees", Language = "csharp", LanguageName = "C#",
        ConfigurationName = "C# 10.0", Strategy = "heap", Threads = threads, Status = RunStatus.Succeeded, ElapsedMs = ms,
        GcCount = 130, GcPauseMs = gcMs, Parameters = new Dictionary<string, string> { ["depth"] = "18" },
    };

    private static string Scaling(params RunResult[] runs) =>
        CycleReport.Build(runs).Single().Insights(Metrics.Speed).Single(s => s.Title == "Multi-threading").Items[0];

    [Fact]
    public void GcContentionIsNamedAsTheCause()
    {
        var c = Guid.NewGuid();
        Assert.Contains("garbage collector became the bottleneck", Scaling(Run(1, 941, 204, c), Run(15, 1578, 1005, c)), StringComparison.Ordinal);
    }

    [Fact]
    public void TinyWorkIsNamedAsTheCause()
    {
        var c = Guid.NewGuid();
        Assert.Contains("almost no time", Scaling(Run(1, 2, null, c), Run(15, 6, null, c)), StringComparison.Ordinal);
    }
}

public sealed class TrackingOffTests
{
    [Fact]
    public void ReportSaysWhenAllocationTrackingWasOff()
    {
        var c = Guid.NewGuid();
        var run = new RunResult
        {
            CycleId = c, BenchmarkId = "binary-trees", BenchmarkName = "Binary trees", Language = "rust", LanguageName = "Rust",
            ConfigurationName = "Rust stable [Track allocations: off]", Strategy = "heap", Threads = 1, Status = RunStatus.Succeeded,
            ElapsedMs = 2600, Settings = new Dictionary<string, string> { ["trackAllocations"] = "off" },
            Parameters = new Dictionary<string, string> { ["depth"] = "18" },
        };
        var memory = CycleReport.Build([run]).Single().Insights(Metrics.Speed).Single(s => s.Title == "Memory").Items;
        Assert.Contains(memory, i => i.StartsWith("Allocation tracking was switched off", StringComparison.Ordinal));
    }
}

public sealed class HtmlExportTests
{
    private static ReportDocument Doc(string evil) => new(
        "Count <b>" + evil,
        ["Machine: " + evil],
        "Speed",
        [new InsightSection("⚠ Work skipped", [evil])],
        [new ReportTile("Fastest", evil, "Time: 1 s", "red;background:url(x)")],
        [new ReportChart("Speed", "Lower is better.", true,
            [new ReportBar(evil, "1 s", 150, "#E5703A", "best", null, true, null),
             new ReportBar("Rust · plain ⚠ work skipped", "1 µs", 0.1, "#E5703A", "work skipped", null, false, "⚠ Work skipped — numbers\n\nWhy.")],
            "note")],
        new ReportTable(["Configuration"], [[evil]]),
        "footer");

    [Fact]
    public void HtmlIsSelfContainedAndEscapesEverything()
    {
        const string evil = "<script>alert(1)</script>\"onmouseover=\"x";
        var html = HtmlReportWriter.Write(Doc(evil), [1, 2, 3]);

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("Content-Security-Policy", html, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", html, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", html, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", html, StringComparison.Ordinal);
        Assert.DoesNotContain("url(x)", html, StringComparison.Ordinal);       // invalid colour replaced
        Assert.Contains("border-left-color:#8A8A8A", html, StringComparison.Ordinal);
        Assert.Contains("width:100%", html, StringComparison.Ordinal);         // bar length clamped
        Assert.Contains("data:image/png;base64,AQID", html, StringComparison.Ordinal);
        Assert.Contains("Why is this marked", html, StringComparison.Ordinal);
        Assert.DoesNotContain("plain ⚠ work skipped</td>", html, StringComparison.Ordinal);
    }
}
