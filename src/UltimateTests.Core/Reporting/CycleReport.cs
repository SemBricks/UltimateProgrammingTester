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

    /// <summary>True when the measured time is physically impossible for the work: the compiler skipped it.</summary>
    public bool WorkSkipped => SkippedExplanation is not null;

    /// <summary>Plain-language explanation why this result cannot be real (null when the work really happened).</summary>
    public string? SkippedExplanation { get; internal set; }

    public string Language { get; }
    public string LanguageName { get; }
    public string Configuration { get; }
    public string? Strategy { get; }
    public int Threads { get; }

    public string ThreadsText => Threads == 1 ? "single-threaded" : $"{Threads} threads";

    public string Label => string.Join(" · ", new[] { Configuration, Strategy, ThreadsText }.Where(s => !string.IsNullOrEmpty(s))) +
        (WorkSkipped ? " ⚠ work skipped" : string.Empty);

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

    /// <summary>Run-to-run variation (relative standard deviation, e.g. 0.03 = ±3%) when there are 2+ successful runs.</summary>
    public double? Variation(MetricInfo metric)
    {
        var values = Succeeded.Select(metric.Selector).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        if (values.Count < 2)
        {
            return null;
        }

        var mean = values.Average();
        if (mean <= 0)
        {
            return null;
        }

        var variance = values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
        return Math.Sqrt(variance) / mean;
    }

    public int SucceededCount => Succeeded.Count();

    public (double Min, double Max)? Range(MetricInfo metric)
    {
        var values = Succeeded.Select(metric.Selector).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return values.Count < 2 ? null : (values.Min(), values.Max());
    }

    public double? CoresUsed => Succeeded.Select(r => r.CoresUsed).Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty().Average() is var c and > 0 ? c : null;
}

public sealed record InsightSection(string Title, IReadOnlyList<string> Items);

/// <summary>
/// How to recognise a result whose work was skipped by the compiler.
/// </summary>
/// <param name="MaxOpsPerNsPerThread">Faster than this per thread is physically impossible for real work.</param>
/// <param name="Advice">Test-specific advice, e.g. which strategy forces the work to happen.</param>
/// <param name="WorkUnit">What one operation is called in this test (operations, nodes, ...).</param>
public sealed record PlausibilityRule(double MaxOpsPerNsPerThread, string? Advice = null, string WorkUnit = "operations")
{
    /// <summary>Why a skipped result is not real, in plain language.</summary>
    public const string Why =
        "The compiler saw that the result could be worked out in advance (or that the work had no visible effect) and replaced the work with the answer. " +
        "The answer is still correct, but the time says nothing about speed — it shows that the compiler is clever enough to skip pointless work.";

    /// <summary>Where to see it for yourself.</summary>
    public const string SeeCode = "The Code tab shows it: the work is missing from the machine code.";

    /// <summary>The measured numbers when <paramref name="run"/> is impossibly fast, otherwise null.</summary>
    public string? Check(RunResult run)
    {
        if (run.Status != RunStatus.Succeeded || run.Operations is not > 0 || run.ElapsedMs is not > 0)
        {
            return null;
        }

        var perNsPerThread = run.Operations.Value / (run.ElapsedMs.Value * 1_000_000.0) / Math.Max(1, run.Threads);
        if (perNsPerThread <= MaxOpsPerNsPerThread)
        {
            return null;
        }

        var threads = run.Threads == 1 ? "one CPU core" : "each thread";
        return $"It reported {run.Operations.Value:N0} {WorkUnit} in {Metrics.FormatMs(run.ElapsedMs.Value)}: about {FormatRate(perNsPerThread)} {WorkUnit} " +
            $"per nanosecond on {threads}, while a CPU core manages at most about {FormatRate(MaxOpsPerNsPerThread)}.";
    }

    /// <summary>The full explanation for one run: numbers, why, advice.</summary>
    public string Explain(string numbers) =>
        string.Join("\n\n", new[] { "⚠ Work skipped — this result is too fast to be real.\n" + numbers, Why + " It is left out of the ranking.", Advice, SeeCode }
            .Where(t => !string.IsNullOrEmpty(t)));

    private static string FormatRate(double value) => value >= 100 ? $"{value:N0}" : value >= 10 ? $"{value:0}" : $"{value:0.#}";
}

/// <summary>All runs started together by one click on Run, with rankings and plain-language findings.</summary>
public sealed class CycleReport
{
    private const double NegligibleLeakBytes = 64 * 1024;

    private CycleReport(IReadOnlyList<RunResult> runs, Func<string, PlausibilityRule?>? plausibility = null)
    {
        _plausibility = plausibility;
        _rule = plausibility?.Invoke(runs[0].BenchmarkId);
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
        if (plausibility?.Invoke(first.BenchmarkId) is { } rule)
        {
            foreach (var group in Groups)
            {
                var run = group.Succeeded.FirstOrDefault(r => r.Operations > 0 && r.ElapsedMs > 0);
                if (run is not null)
                {
                    group.SkippedExplanation = rule.Check(run) is { } numbers ? rule.Explain(numbers) : null;
                }
            }
        }

        var strategyKeys = Runs.Where(r => r.Strategy is not null).Select(r => r.Strategy).Distinct().ToList();
        ParametersText = string.Join(", ", first.Parameters
            .Where(kv => strategyKeys.Count == 0 || !strategyKeys.Contains(kv.Value))
            .Select(kv => $"{kv.Key} = {FormatParameter(kv.Value)}"));
    }

    private readonly Func<string, PlausibilityRule?>? _plausibility;
    private readonly PlausibilityRule? _rule;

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
    /// <param name="plausibility">Benchmark id → max plausible operations per ns per thread (detects skipped work).</param>
    public static IReadOnlyList<CycleReport> Build(IEnumerable<RunResult> results, Func<string, PlausibilityRule?>? plausibility = null) =>
        results
            .GroupBy(r => r.CycleId?.ToString() ?? $"{r.BenchmarkId}|{r.StartedAt.LocalDateTime:yyyyMMddHHmm}")
            .Select(g => new CycleReport(g.ToList(), plausibility))
            .OrderByDescending(c => c.StartedAt)
            .ToList();

    /// <summary>Groups ordered best-first by <paramref name="metric"/>; groups without a value come last.</summary>
    public IReadOnlyList<ReportGroup> Ranked(MetricInfo metric) =>
        Groups.OrderBy(g => g.Median(metric) is null ? 2 : g.WorkSkipped ? 1 : 0).ThenBy(g => g.Median(metric) ?? 0).ThenBy(g => g.Label).ToList();

    /// <summary>A copy of this report containing only the runs of one strategy (null = all).</summary>
    public CycleReport WithStrategy(string? strategy)
    {
        if (strategy is null)
        {
            return this;
        }

        var runs = Runs.Where(r => r.Strategy == strategy).ToList();
        return runs.Count == 0 ? this : new CycleReport(runs, _plausibility);
    }

    public IReadOnlyList<string> Strategies => Runs.Select(r => r.Strategy).OfType<string>().Distinct().ToList();

    /// <summary>Plain-language findings grouped by topic, most important first.</summary>
    public IReadOnlyList<InsightSection> Insights(MetricInfo primary)
    {
        var sections = new List<InsightSection>();
        var ranked = Ranked(primary).Where(g => g.Median(primary) is not null && !g.WorkSkipped).ToList();

        // Headline.
        var headline = new List<string>();
        var skipped = Groups.Where(g => g.WorkSkipped).ToList();
        if (skipped.Count > 0)
        {
            var names = skipped.Select(g => g.Label.Replace(" ⚠ work skipped", string.Empty, StringComparison.Ordinal)).ToList();
            var one = names.Count == 1;
            var times = string.Join(" / ", skipped.Select(g => Metrics.FormatMs(g.Median(Metrics.Speed) ?? 0)).Distinct());
            var items = new List<string>
            {
                $"{JoinNames(names)} {(one ? "was" : "were")} far too fast to be real: {(one ? "it" : "they")} finished in {times}. " +
                $"A CPU core can do at most about {_rule?.MaxOpsPerNsPerThread ?? 0:0.#} {_rule?.WorkUnit ?? "operations"} per nanosecond; " +
                $"{(one ? "this result needs" : "these results need")} far more than that.",
                PlausibilityRule.Why,
                $"That is why {(one ? "it is" : "they are")} marked \"⚠ work skipped\" and left out of the ranking and the winner tiles. Hover the ? next to it in the graphs for the numbers of each run.",
            };
            if (!string.IsNullOrEmpty(_rule?.Advice))
            {
                items.Add(_rule.Advice);
            }

            items.Add(PlausibilityRule.SeeCode);
            sections.Add(new InsightSection("⚠ Work skipped — why some results are impossibly fast", items));
        }

        if (ranked.Count >= 1)
        {
            var best = ranked[0];
            var bestValue = best.Median(primary)!.Value;
            var text = $"{best.Label} was the {primary.BestWord}: {primary.Format(bestValue)}.";
            if (ranked.Count >= 2 && bestValue > 0)
            {
                var second = ranked[1];
                var ratio = second.Median(primary)!.Value / bestValue;
                // A difference smaller than the measured run-to-run noise is a tie, not a win.
                var noise = Math.Max(0.05, 2 * Math.Max(best.Variation(primary) ?? 0, second.Variation(primary) ?? 0));
                text += ratio < 1 + noise
                    ? $" Practically tied with {second.Label} ({primary.Format(second.Median(primary)!.Value)}) — within measuring noise."
                    : $" That is {Metrics.FormatRatio(ratio)} better than the runner-up, {second.Label} ({primary.Format(second.Median(primary)!.Value)}).";
            }

            headline.Add(text);
            if (ranked.Count >= 3)
            {
                var worst = ranked[^1];
                headline.Add($"{worst.Label} came last with {primary.Format(worst.Median(primary)!.Value)}" +
                    (bestValue > 0 ? $" ({Metrics.FormatRatio(worst.Median(primary)!.Value / bestValue)} the best result)." : "."));
            }
        }

        var failed = Runs.Where(r => r.Status != RunStatus.Succeeded).ToList();
        if (failed.Count > 0)
        {
            headline.Add($"{failed.Count} run(s) did not finish: " +
                string.Join("; ", failed.Take(3).Select(r => $"{r.ConfigurationName} — {r.Status}: {r.Error}")));
        }

        // Cross-language correctness: same parameters must give the same fingerprint everywhere.
        var fingerprints = Runs.Where(r => r.Status == RunStatus.Succeeded && r.Checksum is not null)
            .GroupBy(r => r.ParametersText)
            .Select(g => g.GroupBy(r => r.Checksum).ToList())
            .ToList();
        if (fingerprints.Count > 0 && fingerprints.All(f => f.Count == 1))
        {
            var languages = Runs.Select(r => r.LanguageName).Distinct().Count();
            headline.Add(languages > 1
                ? $"All {languages} languages produced exactly the same result (checksum {fingerprints[0][0].Key}) — the comparison is apples to apples."
                : $"Every run produced the same result (checksum {fingerprints[0][0].Key}).");
        }
        else if (fingerprints.Any(f => f.Count > 1))
        {
            headline.Add("Warning: not all runs produced the same result for the same input — " + string.Join("; ",
                fingerprints.Where(f => f.Count > 1).SelectMany(f => f).Select(g => $"{string.Join(", ", g.Select(r => r.LanguageName).Distinct())}: {g.Key}")));
        }

        Add("Headline", headline);

        // Multi-threading scaling: per configuration when there are few, otherwise one summary line per strategy.
        var scaling = new List<string>();
        var pairs = new List<(ReportGroup Single, ReportGroup Multi, double Speedup)>();
        foreach (var pair in Groups.GroupBy(g => g.ConfigStrategyKey))
        {
            var single = pair.FirstOrDefault(g => g.Threads == 1);
            var multi = pair.Where(g => g.Threads > 1).MaxBy(g => g.Threads);
            if (single?.Median(Metrics.Speed) is { } t1 && multi?.Median(Metrics.Speed) is { } tn && tn > 0)
            {
                pairs.Add((single, multi, t1 / tn));
            }
        }

        foreach (var byStrategy in pairs.GroupBy(p => p.Single.Strategy))
        {
            var items = byStrategy.OrderByDescending(p => p.Speedup).ToList();
            if (items.Count <= 3)
            {
                scaling.AddRange(items.Select(p => DescribeScaling(p.Single, p.Multi, p.Speedup)));
                continue;
            }

            var threads = items.Max(p => p.Multi.Threads);
            var prefix = byStrategy.Key is null ? "All languages" : $"Strategy '{byStrategy.Key}'";
            var best = items[0];
            var worst = items[^1];
            string Speed(double x) => x >= 1 ? $"{Metrics.FormatRatio(x)} faster" : $"{Metrics.FormatRatio(1 / x)} slower";
            if (items.All(p => p.Speedup > p.Multi.Threads * 1.2))
            {
                scaling.Add($"{prefix}: {Metrics.FormatRatio(worst.Speedup)} to {Metrics.FormatRatio(best.Speedup)} faster with {threads} threads in every language — " +
                    "more than the ideal, because splitting the data made the algorithm itself do less work (not a fair threading comparison).");
            }
            else if (items.All(p => p.Speedup <= 0.87))
            {
                scaling.Add($"{prefix}: slower with {threads} threads in every language ({Speed(best.Speedup)} at best, {Speed(worst.Speedup)} at worst) — " +
                    SlowdownReason(worst.Single, worst.Multi));
            }
            else
            {
                scaling.Add($"{prefix}: with {threads} threads, {best.Single.Configuration} scaled best ({Speed(best.Speedup)}" +
                    (best.Multi.CoresUsed is { } c ? $", {c:0.0} cores busy" : string.Empty) +
                    $") and {worst.Single.Configuration} worst ({Speed(worst.Speedup)}).");
            }
        }

        if (pairs.Any(p => p.Speedup is >= 1.15 and <= 15) && Environment.ProcessorCount > 2)
        {
            scaling.Add("Tip: on CPUs with hyper-threading/SMT, two threads share one physical core, so the ideal speed-up is roughly the number of physical cores, not threads.");
        }

        Add("Multi-threading", scaling);

        // Strategy comparison: per configuration when there are few, otherwise summarised per threading mode.
        var strategies = new List<string>();
        var comparisons = Groups.Where(g => g.Strategy is not null).GroupBy(g => g.ConfigThreadsKey)
            .Select(g => g.Where(x => x.Median(Metrics.Speed) is > 0 && !x.WorkSkipped).OrderBy(x => x.Median(Metrics.Speed)).ToList())
            .Where(list => list.Count >= 2)
            .ToList();
        if (comparisons.Count <= 4)
        {
            foreach (var byStrategy in comparisons)
            {
                var fast = byStrategy[0];
                var slow = byStrategy[^1];
                var ratio = slow.Median(Metrics.Speed)!.Value / fast.Median(Metrics.Speed)!.Value;
                var prefix = $"{fast.Configuration} ({fast.ThreadsText})";
                if (ratio < 1.15)
                {
                    strategies.Add($"{prefix}: '{fast.Strategy}' and '{slow.Strategy}' performed the same (within 15%).");
                }
                else if (ratio >= 50)
                {
                    strategies.Add($"{prefix}: '{fast.Strategy}' was {Metrics.FormatRatio(ratio)} faster than '{slow.Strategy}'. " +
                        "A difference this large means one strategy does far less work — a smarter algorithm, or a compiler that skipped work. " +
                        "Compare both in the Code tab.");
                }
                else
                {
                    strategies.Add($"{prefix}: '{fast.Strategy}' was {Metrics.FormatRatio(ratio)} faster than '{slow.Strategy}'.");
                }
            }
        }
        else
        {
            foreach (var mode in comparisons.GroupBy(c => c[0].Threads).OrderBy(g => g.Key))
            {
                var total = mode.Count();
                var fastest = mode.GroupBy(c => c[0].Strategy).OrderByDescending(g => g.Count()).First();
                var slowest = mode.GroupBy(c => c[^1].Strategy).OrderByDescending(g => g.Count()).First();
                var ratios = mode.Select(c => c[^1].Median(Metrics.Speed)!.Value / c[0].Median(Metrics.Speed)!.Value).Order().ToList();
                var threadsText = mode.Key == 1 ? "Single-threaded" : $"With {mode.Key} threads";
                strategies.Add($"{threadsText}: '{fastest.Key}' was the fastest strategy in {fastest.Count()} of {total} configurations, " +
                    $"'{slowest.Key}' the slowest in {slowest.Count()} of {total} " +
                    $"(fastest vs slowest strategy: {Metrics.FormatRatio(ratios[0])} to {Metrics.FormatRatio(ratios[^1])} apart).");
            }

            strategies.Add("Pick a single strategy above to compare the languages fairly on identical code.");
        }

        var skippedStrategies = Groups.Where(g => g.WorkSkipped && g.Strategy is not null).ToList();
        if (skippedStrategies.Count > 0)
        {
            strategies.Add($"Not compared: {JoinNames(skippedStrategies.Select(g => $"{g.Configuration} '{g.Strategy}'").Distinct().ToList())} — " +
                "the compiler skipped that work, so there is no real time to compare (see the warning at the top).");
        }

        Add("Strategies", strategies);

        // Memory.
        var memoryFindings = new List<string>();
        var memory = Ranked(Metrics.PeakMemory).Where(g => g.Median(Metrics.PeakMemory) is > 0).ToList();
        if (memory.Count >= 2)
        {
            var low = memory[0];
            var high = memory[^1];
            var ratio = high.Median(Metrics.PeakMemory)!.Value / low.Median(Metrics.PeakMemory)!.Value;
            if (ratio >= 1.5)
            {
                memoryFindings.Add($"{high.LanguageName} needed {Metrics.FormatRatio(ratio)} more memory than {low.LanguageName} " +
                    $"({Metrics.FormatBytes(high.Median(Metrics.PeakMemory)!.Value)} vs {Metrics.FormatBytes(low.Median(Metrics.PeakMemory)!.Value)}). " +
                    (low.Median(Metrics.Allocated) is { } data and > 1024 * 1024
                        ? $"Both hold the same data (about {Metrics.FormatBytes(data)}); the difference is the runtime itself (JIT compiler, garbage collector, VM, worker threads) and how much spare memory it keeps."
                        : "For a test that allocates almost nothing, this is mostly the size of the runtime itself (JIT compiler, garbage collector, VM)."));
            }
            else
            {
                memoryFindings.Add("All languages used a similar amount of memory.");
            }
        }

        // A real leak grows with the work; runtimes keep a little bookkeeping (thread/goroutine structures) for reuse.
        // So only flag what exceeds 64 KB AND 0.05% of everything the run allocated AND 0.2% of the process's peak memory
        // (the last one covers runtimes that can't report allocations, e.g. Node.js).
        static double LeakThreshold(ReportGroup g) =>
            Math.Max(NegligibleLeakBytes, Math.Max((g.Median(Metrics.Allocated) ?? 0) * 0.0005, (g.Median(Metrics.PeakMemory) ?? 0) * 0.002));
        var leaky = Groups.Where(g => g.Median(Metrics.Leaked) is { } leaked && leaked > LeakThreshold(g)).ToList();
        if (Groups.Any(g => g.Median(Metrics.Leaked) is not null))
        {
            memoryFindings.Add(leaky.Count == 0
                ? "No memory leaks: every run gave back (practically) all memory after the test. Small amounts (under 64 KB, or tiny compared with what the run allocated or its peak memory) are runtime bookkeeping, e.g. thread or goroutine structures kept for reuse — not a leak in the test code."
                : $"Possible leaks: {string.Join("; ", leaky.Select(g => $"{g.Label} kept {Metrics.FormatBytes(g.Median(Metrics.Leaked)!.Value)}"))}.");
        }

        // Garbage collection.
        var gcGroups = Groups.Where(g => g.Median(Metrics.GcCount) is not null).ToList();
        if (gcGroups.Count > 0)
        {
            var busiest = gcGroups.MaxBy(g => g.Median(Metrics.GcPause) ?? g.Median(Metrics.GcCount) ?? 0)!;
            var quiet = gcGroups.Where(g => g.Median(Metrics.GcCount) == 0).Select(g => g.LanguageName).Distinct().ToList();
            var noGc = Groups.Where(g => g.AnySucceeded && g.Median(Metrics.GcCount) is null).Select(g => g.LanguageName).Distinct().ToList();
            if ((busiest.Median(Metrics.GcCount) ?? 0) > 0)
            {
                var pause = busiest.Median(Metrics.GcPause) is { } ms ? $" pausing for {Metrics.FormatMs(ms)} in total" : string.Empty;
                // With several threads the pauses are summed over all threads/isolates, so a share of wall time would mislead.
                var share = busiest.Threads > 1
                    ? $" (summed over all {busiest.Threads} threads)"
                    : busiest.Median(Metrics.GcPause) is { } p && busiest.Median(Metrics.Speed) is > 0
                        ? $" ({Math.Min(1, p / busiest.Median(Metrics.Speed)!.Value):P0} of its run time)"
                        : string.Empty;
                memoryFindings.Add($"Garbage collector: {busiest.Label} collected {busiest.Median(Metrics.GcCount):N0} times{pause}{share}.");
            }

            if (quiet.Count > 0)
            {
                memoryFindings.Add($"{string.Join(", ", quiet)}: the garbage collector never had to run during the test.");
            }

            if (noGc.Count > 0)
            {
                memoryFindings.Add($"{string.Join(", ", noGc)} {(noGc.Count == 1 ? "has" : "have")} no garbage collector — memory is freed explicitly or by ownership rules, so there are no GC pauses.");
            }
        }

        var untracked = Groups.Where(g => g.Runs.Any(r => r.Settings.TryGetValue("trackAllocations", out var t) && t == "off"))
            .Select(g => g.Configuration).Distinct().ToList();
        if (untracked.Count > 0)
        {
            memoryFindings.Add($"Allocation tracking was switched off for {string.Join(", ", untracked)} (maximum speed), " +
                "so allocated memory and leaks were not measured for those runs.");
        }

        Add("Memory", memoryFindings);

        // Stability across repetitions.
        var stability = new List<string>();
        var measured = Groups.Where(g => g.Variation(Metrics.Speed) is not null).ToList();
        if (measured.Count == 0)
        {
            if (Groups.Count > 0)
            {
                stability.Add("Each combination ran once, so run-to-run noise is unknown. Set Repetitions to 3 or more to see how stable these numbers are; differences below about 5% may be noise.");
            }
        }
        else
        {
            var variations = measured.Select(g => g.Variation(Metrics.Speed)!.Value).Order().ToList();
            var typical = variations[variations.Count / 2];
            stability.Add(typical <= 0.03
                ? $"Very stable: repeated runs typically differed by only ±{typical:P1}, so small differences between languages are real."
                : typical <= 0.10
                    ? $"Reasonably stable: repeated runs typically differed by ±{typical:P1}. Treat differences smaller than about {2 * typical:P0} as a tie."
                    : $"Noisy: repeated runs typically differed by ±{typical:P1}. Close other programs or add repetitions; differences below about {2 * typical:P0} are not meaningful.");
            var noisy = measured.Where(g => g.Variation(Metrics.Speed) > Math.Max(0.10, 2 * typical)).OrderByDescending(g => g.Variation(Metrics.Speed)).Take(3).ToList();
            if (noisy.Count > 0)
            {
                stability.Add("Least stable: " + string.Join("; ", noisy.Select(g => $"{g.Label} ±{g.Variation(Metrics.Speed):P0}")) +
                    " — often JIT warm-up, garbage collection or other programs competing for the CPU.");
            }
        }

        Add("Stability", stability);
        return sections;

        void Add(string title, List<string> items)
        {
            if (items.Count > 0)
            {
                sections.Add(new InsightSection(title, items));
            }
        }
    }

    private static string DescribeScaling(ReportGroup single, ReportGroup multi, double speedup)
    {
        var name = string.Join(" · ", new[] { single.Configuration, single.Strategy }.Where(s => !string.IsNullOrEmpty(s)));
        var cores = multi.CoresUsed is { } c ? $" It kept {c:0.0} cores busy on average." : string.Empty;
        if (speedup > multi.Threads * 1.2)
        {
            return $"{name}: {Metrics.FormatRatio(speedup)} faster with {multi.Threads} threads — more than the ideal {multi.Threads}×. " +
                $"Splitting the data made the algorithm itself do less work (e.g. an n² algorithm on 1/{multi.Threads} of the data does far fewer steps), " +
                "so this is not a fair threading comparison.";
        }

        if (speedup >= 1.15)
        {
            return $"{name}: {Metrics.FormatRatio(speedup)} faster with {multi.Threads} threads ({speedup / multi.Threads:P0} of the ideal {multi.Threads}× speed-up).{cores}";
        }

        if (speedup <= 0.87)
        {
            return $"{name}: {Metrics.FormatRatio(1 / speedup)} slower with {multi.Threads} threads — {SlowdownReason(single, multi)}";
        }

        return $"{name}: no real gain from {multi.Threads} threads.";
    }

    /// <summary>Explains why more threads made a run slower, based on the evidence that was measured.</summary>
    internal static string SlowdownReason(ReportGroup single, ReportGroup multi)
    {
        var multiTime = multi.Median(Metrics.Speed) ?? 0;
        var gcSingle = single.Median(Metrics.GcPause) ?? 0;
        var gcMulti = multi.Median(Metrics.GcPause) ?? 0;
        if (gcMulti > Math.Max(20, gcSingle * 2) && gcMulti > multiTime * 0.2)
        {
            return $"the garbage collector became the bottleneck ({Metrics.FormatMs(gcSingle)} of GC pauses single-threaded vs " +
                $"{Metrics.FormatMs(gcMulti)} with {multi.Threads} threads): all threads allocate at once and have to wait for the collector.";
        }

        if (multiTime < 50)
        {
            return "the work itself took almost no time, so starting and coordinating the threads cost more than it saved.";
        }

        return "the threads got in each other's way (shared memory allocator, locks or memory bandwidth), so they could not work independently.";
    }

    private static string FormatParameter(string value) =>
        long.TryParse(value, out var number) ? number.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) : value;

    private static string JoinNames(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Concat(names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
}
