using UltimateTests.Core.Model;

namespace UltimateTests.Core.Reporting;

/// <summary>Runs of one configuration + strategy + thread count (repetitions are aggregated).</summary>
public sealed class ReportGroup
{
    public ReportGroup(IReadOnlyList<RunResult> runs)
    {
        Runs = runs;
        var first = runs[0];
        Language = first.Language;
        LanguageName = first.LanguageName;
        Configuration = first.ConfigurationName;
        Strategy = first.Strategy;
        Threads = first.Threads;
    }

    public IReadOnlyList<RunResult> Runs { get; }
    public string Language { get; }
    public string LanguageName { get; }
    public string Configuration { get; }
    public string? Strategy { get; }
    public int Threads { get; }

    public string ThreadsText => Threads == 1 ? "single-threaded" : $"{Threads} threads";

    public string Label => string.Join(" · ", new[] { Configuration, Strategy, ThreadsText }.Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>Same configuration + strategy, ignoring threads (for scaling comparisons).</summary>
    public string ConfigStrategyKey => $"{Configuration}|{Strategy}";

    /// <summary>Same configuration + threads, ignoring strategy (for strategy comparisons).</summary>
    public string ConfigThreadsKey => $"{Configuration}|{Threads}";

    public IEnumerable<RunResult> Succeeded => Runs.Where(r => r.Status == RunStatus.Succeeded);

    public bool AnySucceeded => Succeeded.Any();

    /// <summary>Median over the successful repetitions (robust against one noisy run).</summary>
    public double? Median(MetricInfo metric)
    {
        var values = Succeeded.Select(metric.Selector).Where(v => v.HasValue).Select(v => v!.Value).Order().ToList();
        if (values.Count == 0)
        {
            return null;
        }

        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    public (double Min, double Max)? Range(MetricInfo metric)
    {
        var values = Succeeded.Select(metric.Selector).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return values.Count < 2 ? null : (values.Min(), values.Max());
    }

    public double? CoresUsed => Succeeded.Select(r => r.CoresUsed).Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty().Average() is var c and > 0 ? c : null;
}

/// <summary>All runs started together by one click on Run, with rankings and plain-language findings.</summary>
public sealed class CycleReport
{
    private const double NegligibleLeakBytes = 64 * 1024;

    private CycleReport(IReadOnlyList<RunResult> runs)
    {
        Runs = runs.OrderBy(r => r.StartedAt).ToList();
        var first = Runs[0];
        CycleId = first.CycleId;
        StartedAt = first.CycleStartedAt ?? first.StartedAt;
        BenchmarkName = first.BenchmarkName;
        Machine = first.Machine;
        Groups = Runs
            .GroupBy(r => $"{r.ConfigurationName}|{r.Strategy}|{r.Threads}|{r.Language}")
            .Select(g => new ReportGroup(g.ToList()))
            .ToList();

        var strategyKeys = Runs.Where(r => r.Strategy is not null).Select(r => r.Strategy).Distinct().ToList();
        ParametersText = string.Join(", ", first.Parameters
            .Where(kv => strategyKeys.Count == 0 || !strategyKeys.Contains(kv.Value))
            .Select(kv => $"{kv.Key} = {FormatParameter(kv.Value)}"));
    }

    public Guid? CycleId { get; }
    public DateTimeOffset StartedAt { get; }
    public string BenchmarkName { get; }
    public string? Machine { get; }
    public string ParametersText { get; }
    public IReadOnlyList<RunResult> Runs { get; }
    public IReadOnlyList<ReportGroup> Groups { get; }

    public int SucceededCount => Runs.Count(r => r.Status == RunStatus.Succeeded);
    public IReadOnlyList<string> Languages => Runs.Select(r => r.LanguageName).Distinct().ToList();

    public string Title => BenchmarkName;

    public string Subtitle =>
        $"{StartedAt.LocalDateTime:ddd d MMM yyyy, HH:mm} · {Runs.Count} run{(Runs.Count == 1 ? "" : "s")} · {string.Join(", ", Languages)}" +
        (SucceededCount < Runs.Count ? $" · {Runs.Count - SucceededCount} failed" : string.Empty);

    /// <summary>Groups results into cycles; results from before cycles existed are grouped per test and minute.</summary>
    public static IReadOnlyList<CycleReport> Build(IEnumerable<RunResult> results) =>
        results
            .GroupBy(r => r.CycleId?.ToString() ?? $"{r.BenchmarkId}|{r.StartedAt.LocalDateTime:yyyyMMddHHmm}")
            .Select(g => new CycleReport(g.ToList()))
            .OrderByDescending(c => c.StartedAt)
            .ToList();

    /// <summary>Groups ordered best-first by <paramref name="metric"/>; groups without a value come last.</summary>
    public IReadOnlyList<ReportGroup> Ranked(MetricInfo metric) =>
        Groups.OrderBy(g => g.Median(metric) is null ? 1 : 0).ThenBy(g => g.Median(metric) ?? 0).ThenBy(g => g.Label).ToList();

    /// <summary>Plain-language findings, most important first.</summary>
    public IReadOnlyList<string> Insights(MetricInfo primary)
    {
        var insights = new List<string>();
        var ranked = Ranked(primary).Where(g => g.Median(primary) is not null).ToList();

        if (ranked.Count >= 1)
        {
            var best = ranked[0];
            var bestValue = best.Median(primary)!.Value;
            var text = $"{best.Label} was the {primary.BestWord}: {primary.Format(bestValue)}.";
            if (ranked.Count >= 2 && bestValue > 0)
            {
                var second = ranked[1];
                text += $" That is {Metrics.FormatRatio(second.Median(primary)!.Value / bestValue)} better than the runner-up ({second.Label}).";
            }

            insights.Add(text);

            if (ranked.Count >= 3 && bestValue > 0)
            {
                var worst = ranked[^1];
                insights.Add($"{worst.Label} came last with {primary.Format(worst.Median(primary)!.Value)} " +
                    $"({Metrics.FormatRatio(worst.Median(primary)!.Value / bestValue)} the best result).");
            }
        }

        // Multi-threading scaling.
        foreach (var pair in Groups.GroupBy(g => g.ConfigStrategyKey))
        {
            var single = pair.FirstOrDefault(g => g.Threads == 1);
            var multi = pair.Where(g => g.Threads > 1).MaxBy(g => g.Threads);
            if (single?.Median(Metrics.Speed) is { } t1 && multi?.Median(Metrics.Speed) is { } tn && tn > 0)
            {
                var speedup = t1 / tn;
                var name = string.Join(" · ", new[] { single.Configuration, single.Strategy }.Where(s => !string.IsNullOrEmpty(s)));
                var cores = multi.CoresUsed is { } c ? $", keeping {c:0.0} cores busy on average" : string.Empty;
                insights.Add(speedup >= 1.1
                    ? $"Multi-threading made {name} {Metrics.FormatRatio(speedup)} faster on {multi.Threads} threads " +
                      $"({speedup / multi.Threads:P0} scaling efficiency{cores})."
                    : $"Multi-threading did not help {name} ({Metrics.FormatRatio(speedup)} on {multi.Threads} threads) — " +
                      "the work per thread is probably too small to outweigh starting the threads.");
            }
        }

        // Strategy comparison.
        foreach (var pair in Groups.Where(g => g.Strategy is not null).GroupBy(g => g.ConfigThreadsKey))
        {
            var byStrategy = pair.Where(g => g.Median(Metrics.Speed) is > 0).OrderBy(g => g.Median(Metrics.Speed)).ToList();
            if (byStrategy.Count >= 2)
            {
                var fast = byStrategy[0];
                var slow = byStrategy[^1];
                var ratio = slow.Median(Metrics.Speed)!.Value / fast.Median(Metrics.Speed)!.Value;
                var text = $"{fast.Configuration} ({fast.ThreadsText}): strategy '{fast.Strategy}' was {Metrics.FormatRatio(ratio)} faster than '{slow.Strategy}'.";
                if (ratio >= 50)
                {
                    text += " A difference this large means the compiler skipped most of the work — open the Code tab to see the machine code.";
                }

                insights.Add(text);
            }
        }

        // Memory footprint.
        var memory = Ranked(Metrics.PeakMemory).Where(g => g.Median(Metrics.PeakMemory) is > 0).ToList();
        if (memory.Count >= 2)
        {
            var low = memory[0];
            var high = memory[^1];
            var ratio = high.Median(Metrics.PeakMemory)!.Value / low.Median(Metrics.PeakMemory)!.Value;
            if (ratio >= 1.5)
            {
                insights.Add($"{high.LanguageName} needed {Metrics.FormatRatio(ratio)} more memory than {low.LanguageName} " +
                    $"({Metrics.FormatBytes(high.Median(Metrics.PeakMemory)!.Value)} vs {Metrics.FormatBytes(low.Median(Metrics.PeakMemory)!.Value)}). " +
                    "For a test that allocates almost nothing, this is mostly the size of the runtime itself (JIT, garbage collector, VM).");
            }
        }

        // Leaks.
        var leaky = Groups.Where(g => g.Median(Metrics.Leaked) is > NegligibleLeakBytes).ToList();
        if (Groups.Any(g => g.Median(Metrics.Leaked) is not null))
        {
            insights.Add(leaky.Count == 0
                ? "No memory leaks: every run released (practically) all memory after the test. Small amounts (under 64 KB) are runtime bookkeeping, e.g. thread or goroutine structures kept for reuse — not a leak in the test code."
                : $"Possible leaks: {string.Join("; ", leaky.Select(g => $"{g.Label} kept {Metrics.FormatBytes(g.Median(Metrics.Leaked)!.Value)}"))}.");
        }

        var failed = Runs.Where(r => r.Status != RunStatus.Succeeded).ToList();
        if (failed.Count > 0)
        {
            insights.Add($"{failed.Count} run(s) did not finish: " +
                string.Join("; ", failed.Take(3).Select(r => $"{r.ConfigurationName} — {r.Status}: {r.Error}")));
        }

        return insights;
    }

    private static string FormatParameter(string value) =>
        long.TryParse(value, out var number) ? number.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) : value;
}
