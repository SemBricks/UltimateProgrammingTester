using System.Collections.ObjectModel;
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
                LanguageColors.For(x.Best.Language))));

        Charts.ReplaceAll(new[] { SelectedMetric }.Concat(Metrics.All.Where(m => m != SelectedMetric))
            .Select(m => ChartViewModel.Build(report, m, m == SelectedMetric))
            .Where(c => c.HasData));

        Runs.ReplaceAll(report.Runs
            .OrderBy(r => SelectedMetric.Selector(r) is null ? 1 : 0)
            .ThenBy(r => SelectedMetric.Selector(r) ?? 0)
            .Select(r => new ResultRowViewModel(r)));
    }
}
