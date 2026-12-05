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
            _ => 10).Single();

        var skipped = Assert.Single(report.Groups, g => g.WorkSkipped);
        Assert.Equal("plain", skipped.Strategy);

        var insights = report.Insights(Metrics.Speed).SelectMany(s => s.Items).ToList();
        Assert.Contains(insights, i => i.Contains("physically impossible", StringComparison.Ordinal));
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
