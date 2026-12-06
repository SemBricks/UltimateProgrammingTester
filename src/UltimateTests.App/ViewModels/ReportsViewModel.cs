using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using UltimateTests.Core.Model;
using UltimateTests.Core.Reporting;
using UltimateTests.Core.Storage;

namespace UltimateTests.App.ViewModels;

/// <summary>The Reports tab: one report per test cycle, re-ranked by whatever the user finds most important.</summary>
public sealed class ReportsViewModel : ViewModelBase
{
    private readonly Action<Guid?> _deleteCycle;
    private CycleReport? _selectedCycle;
    private MetricInfo _selectedMetric = Metrics.Speed;
    private string _selectedStrategy = AllStrategies;

    public const string AllStrategies = "All strategies";

    private readonly Func<string, PlausibilityRule?> _plausibility;

    public ReportsViewModel(Action<Guid?> deleteCycle, Func<string, PlausibilityRule?> plausibility)
    {
        _deleteCycle = deleteCycle;
        _plausibility = plausibility;
        DeleteCycleCommand = new RelayCommand(() =>
        {
            if (SelectedCycle is { } cycle)
            {
                _deleteCycle(cycle.CycleId);
            }
        });
    }

    public ObservableCollection<CycleReport> Cycles { get; } = [];
    public IReadOnlyList<MetricInfo> MetricChoices => Metrics.All;
    public ObservableCollection<InsightSection> Insights { get; } = [];
    public ObservableCollection<string> StrategyFilters { get; } = [];
    public bool HasStrategyFilter => StrategyFilters.Count > 2;

    public string SelectedStrategy
    {
        get => _selectedStrategy;
        set
        {
            if (value is not null && SetField(ref _selectedStrategy, value))
            {
                Rebuild();
            }
        }
    }
    public ObservableCollection<WinnerCardViewModel> Winners { get; } = [];
    public ObservableCollection<ChartViewModel> Charts { get; } = [];
    public ObservableCollection<ResultRowViewModel> Runs { get; } = [];
    public RelayCommand DeleteCycleCommand { get; }

    private string _exportStatus = string.Empty;

    /// <summary>Result of the last export ("Saved …" or what went wrong).</summary>
    public string ExportStatus
    {
        get => _exportStatus;
        set
        {
            if (SetField(ref _exportStatus, value))
            {
                OnPropertyChanged(nameof(HasExportStatus));
            }
        }
    }

    public bool HasExportStatus => !string.IsNullOrEmpty(ExportStatus);

    public bool HasCycles => Cycles.Count > 0;
    public bool HasSelection => SelectedCycle is not null;

    public CycleReport? SelectedCycle
    {
        get => _selectedCycle;
        set
        {
            if (SetField(ref _selectedCycle, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                StrategyFilters.ReplaceAll(new[] { AllStrategies }.Concat(value?.Strategies ?? []));
                OnPropertyChanged(nameof(HasStrategyFilter));
                _selectedStrategy = AllStrategies;
                OnPropertyChanged(nameof(SelectedStrategy));
                Rebuild();
            }
        }
    }

    public MetricInfo SelectedMetric
    {
        get => _selectedMetric;
        set
        {
            if (value is not null && SetField(ref _selectedMetric, value))
            {
                Rebuild();
            }
        }
    }

    /// <summary>Reloads the cycle list, keeping (or switching to) the given cycle.</summary>
    public void Reload(IEnumerable<RunResult> results, Guid? select = null)
    {
        var previous = select ?? SelectedCycle?.CycleId;
        var cycles = CycleReport.Build(results, _plausibility);
        Cycles.ReplaceAll(cycles);
        OnPropertyChanged(nameof(HasCycles));
        _selectedCycle = null;
        SelectedCycle = cycles.FirstOrDefault(c => previous is not null && c.CycleId == previous) ?? cycles.FirstOrDefault();
    }

    public async Task ExportSelectedCsvAsync(Stream stream)
    {
        if (SelectedCycle is null)
        {
            return;
        }

        await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
        CsvExporter.Write(writer, SelectedCycle.Runs);
    }

    /// <summary>The selected report exactly as shown (ranking, strategy filter), ready for the HTML/PDF export.</summary>
    public ReportDocument? BuildDocument()
    {
        if (SelectedCycle is not { } cycle)
        {
            return null;
        }

        var header = new List<string> { cycle.Subtitle, "Parameters: " + cycle.ParametersText, "Machine: " + (cycle.Machine ?? "unknown") };
        if (SelectedStrategy != AllStrategies)
        {
            header.Add("Strategy shown: " + SelectedStrategy);
        }

        var findings = Insights.Select(section => section with
        {
            Items = section.Items.Select(item => item.Replace(
                "Hover the ? next to it in the graphs for the numbers of each run.",
                "The numbers of each run are listed under the graphs.",
                StringComparison.Ordinal)).ToList(),
        }).ToList();

        var charts = Charts.Select(c => new ReportChart(
            c.Title,
            c.Explanation,
            c.IsPrimary,
            c.Rows.Select(r => new ReportBar(r.Label, r.ValueText, r.BarValue, r.Color, r.Relative, r.Range, r.IsBest, r.Help)).ToList(),
            c.IsPrimary ? c.ExportNote : null)).ToList();

        string Ms(double? v) => v is { } x ? Metrics.FormatMs(x) : "–";
        string Bytes(double? v) => v is { } x ? Metrics.FormatBytes(x) : "–";
        var table = new ReportTable(
            ["Configuration", "Strategy", "Threads", "Status", "Time", "Total time", "CPU time", "Peak memory", "Leaked", "Allocated", "GC runs", "GC pause", "Runtime"],
            Runs.Select(r => (IReadOnlyList<string>)
            [
                r.Configuration, r.Strategy ?? "–", r.Threads.ToString(CultureInfo.CurrentCulture), r.Status,
                Ms(r.ElapsedMs), Ms(r.ProcessWallMs), Ms(r.CpuTimeMs), Bytes(r.Result.PeakMemoryBytes ?? r.Result.HostPeakMemoryBytes),
                Bytes(r.LeakedBytes), Bytes(r.AllocatedBytes), r.GcCount?.ToString("N0", CultureInfo.CurrentCulture) ?? "–", Ms(r.GcPauseMs),
                r.Runtime ?? r.Error ?? string.Empty,
            ]).ToList());

        var version = typeof(ReportsViewModel).Assembly.GetName().Version?.ToString(3) ?? "?";
        return new ReportDocument(
            cycle.Title,
            header,
            SelectedMetric.Title,
            findings,
            Winners.Select(w => new ReportTile(w.Title, w.Winner, w.Value, w.Color)).ToList(),
            charts,
            table,
            $"Created {DateTime.Now:yyyy-MM-dd HH:mm} with Ultimate Programming Tester {version} by SemBricks · www.sembricks.com");
    }

    private void Rebuild()
    {
        var report = SelectedCycle?.WithStrategy(SelectedStrategy == AllStrategies ? null : SelectedStrategy);
        if (report is null)
        {
            Insights.Clear();
            Winners.Clear();
            Charts.Clear();
            Runs.Clear();
            return;
        }

        Insights.ReplaceAll(report.Insights(SelectedMetric));

        Winners.ReplaceAll(Metrics.All
            .Select(m => (Metric: m, Best: report.Ranked(m).FirstOrDefault(g => g.Median(m) is not null && !g.WorkSkipped)))
            .Where(x => x.Best is not null && report.Groups.Count(g => g.Median(x.Metric) is not null) > 1)
            // A GC "winner" would be misleading while languages without any garbage collector are in the cycle.
            .Where(x => x.Metric.Metric is not (ReportMetric.GcPause or ReportMetric.GcCount) ||
                        report.Groups.Where(g => g.AnySucceeded).All(g => g.Median(x.Metric) is not null))
            .Select(x => new WinnerCardViewModel(
                char.ToUpperInvariant(x.Metric.BestWord[0]) + x.Metric.BestWord[1..],
                x.Best!.Label,
                $"{x.Metric.ShortTitle}: {x.Metric.Format(x.Best.Median(x.Metric)!.Value)}",
                LanguageColors.Hex(x.Best.Language))));

        Charts.ReplaceAll(new[] { SelectedMetric }.Concat(Metrics.All.Where(m => m != SelectedMetric))
            .Select(m => ChartViewModel.Build(report, m, m == SelectedMetric))
            .Where(c => c.HasData));

        Runs.ReplaceAll(report.Runs
            .OrderBy(r => SelectedMetric.Selector(r) is null ? 1 : 0)
            .ThenBy(r => SelectedMetric.Selector(r) ?? 0)
            .Select(r => new ResultRowViewModel(r)));
    }
}
