using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Text;
using Avalonia.Threading;
using UltimateTests.Core;
using UltimateTests.Core.Custom;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;
using UltimateTests.Core.Reporting;
using UltimateTests.Core.Running;
using UltimateTests.Core.Storage;
using UltimateTests.Core.Toolchains;

namespace UltimateTests.App.ViewModels;

public sealed class MainViewModel : ViewModelBase
{
    public const int RunTab = 0;
    public const int ReportsTab = 1;
    public const int CustomTab = 3;

    private const int MaxLogChars = 300_000;

    private readonly AppPaths _paths;
    private readonly ToolchainRegistry _registry;
    private readonly BenchmarkRunner _runner;
    private readonly JsonFileStore<RunResult> _resultStore;
    private readonly JsonFileStore<BenchmarkConfiguration> _configurationStore;
    private readonly List<RunResult> _allResults = [];
    private readonly CustomTestStore _customStore;
    private readonly StringBuilder _log = new();
    private readonly DispatcherTimer _logTimer;
    private bool _logDirty;
    private readonly List<string> _pendingLogLines = [];
    private CancellationTokenSource? _runCts;
    private Guid? _lastCycleId;

    private BenchmarkDefinition? _selectedBenchmark;
    private bool _runSingleThreaded = true;
    private bool _runMultiThreaded = true;
    private double _multiThreadCount;
    private string _repetitions = "1";
    private string _workEstimate = string.Empty;
    private string _cycleSummary = string.Empty;
    private bool _isRunning;
    private string _statusText = "Ready";
    private double _progressValue;
    private bool _isProgressIndeterminate;
    private string _queueText = string.Empty;
    private int _selectedTabIndex;
    private ChartViewModel? _liveChart;

    public MainViewModel(AppPaths paths, ToolchainRegistry registry)
    {
        _paths = paths;
        _registry = registry;
        _runner = new BenchmarkRunner(registry);
        _resultStore = new JsonFileStore<RunResult>(paths.ResultsFile);
        _configurationStore = new JsonFileStore<BenchmarkConfiguration>(paths.ConfigurationsFile);
        _multiThreadCount = MaxThreads;

        _customStore = new CustomTestStore(paths);
        Benchmarks = new ObservableCollection<BenchmarkDefinition>(LoadAllBenchmarks());
        Toolchains = registry.All.Select(t => new ToolchainViewModel(t, AppendLog, () => { })).ToList();
        foreach (var toolchain in Toolchains)
        {
            var captured = toolchain;
            toolchain.AddConfigurationCommand = new RelayCommand(() => AddConfiguration(captured));
        }

        Reports = new ReportsViewModel(DeleteCycle, id => Benchmarks.FirstOrDefault(b => b.Id == id)?.Plausibility);
        CustomTests = new CustomTestsViewModel(_customStore, Toolchains, Configurations, OnCustomTestsChanged, OpenCustomTestInRunTab, AppendLog);
        Code = new CodeViewModel(Benchmarks, Configurations, () => _allResults, AppendLog);

        RunCommand = new AsyncRelayCommand(RunSelectedAsync, () => !IsRunning, ex => AppendLog("Unexpected error: " + ex));
        StopCommand = new RelayCommand(() => _runCts?.Cancel(), () => IsRunning);
        ClearResultsCommand = new RelayCommand(ClearResults, () => !IsRunning);
        OpenReportCommand = new RelayCommand(() =>
        {
            Reports.Reload(_allResults, _lastCycleId);
            SelectedTabIndex = ReportsTab;
        });
        ClearLogCommand = new RelayCommand(() =>
        {
            lock (_log)
            {
                _log.Clear();
                _logDirty = true;
            }
        });

        _logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => FlushLog());
        _logTimer.Start();
        Configurations.CollectionChanged += (_, _) => UpdateCycleSummary();
    }

    // ---------------------------------------------------------------- collections & sub view models

    /// <summary>Built-in tests followed by the user's custom tests.</summary>
    public ObservableCollection<BenchmarkDefinition> Benchmarks { get; }
    public ObservableCollection<ParameterInputViewModel> Parameters { get; } = [];
    public IReadOnlyList<ToolchainViewModel> Toolchains { get; }
    public ObservableCollection<ConfigurationViewModel> Configurations { get; } = [];
    public ObservableCollection<ResultRowViewModel> Results { get; } = [];
    public ReportsViewModel Reports { get; }
    public CodeViewModel Code { get; }
    public CustomTestsViewModel CustomTests { get; }

    public AsyncRelayCommand RunCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand ClearResultsCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand OpenReportCommand { get; }

    public string DataFolder => _paths.DataRoot;
    public string Machine => MachineInfo.Description;

    // ---------------------------------------------------------------- test setup

    public BenchmarkDefinition? SelectedBenchmark
    {
        get => _selectedBenchmark;
        set
        {
            if (SetField(ref _selectedBenchmark, value))
            {
                Parameters.ReplaceAll(value?.Parameters.Select(p => new ParameterInputViewModel(p, p.Key == value.StrategyParameter, OnSetupChanged)) ?? []);
                OnSetupChanged();
                Code.Benchmark = value;
            }
        }
    }

    public bool RunSingleThreaded
    {
        get => _runSingleThreaded;
        set
        {
            if (SetField(ref _runSingleThreaded, value))
            {
                OnSetupChanged();
            }
        }
    }

    public bool RunMultiThreaded
    {
        get => _runMultiThreaded;
        set
        {
            if (SetField(ref _runMultiThreaded, value))
            {
                OnSetupChanged();
            }
        }
    }

    /// <summary>Upper bound for the thread slider: all cores but one, so the machine stays usable.</summary>
    public int MaxThreads => Math.Max(2, Environment.ProcessorCount - 1);
    public bool CanMultiThread => Environment.ProcessorCount >= 3;
    public string CoresText => $"This computer has {Environment.ProcessorCount} logical cores. Up to {MaxThreads} threads can be used so one core stays free for the app and the system.";

    public double MultiThreadCount
    {
        get => _multiThreadCount;
        set
        {
            var rounded = Math.Clamp(Math.Round(value), 2, MaxThreads);
            if (SetField(ref _multiThreadCount, rounded))
            {
                OnPropertyChanged(nameof(MultiThreadLabel));
                OnSetupChanged();
            }
        }
    }

    public string MultiThreadLabel => $"Multi-threaded: {(int)MultiThreadCount} threads";

    public string Repetitions
    {
        get => _repetitions;
        set
        {
            if (SetField(ref _repetitions, value ?? string.Empty))
            {
                OnSetupChanged();
            }
        }
    }

    public string WorkEstimate
    {
        get => _workEstimate;
        private set => SetField(ref _workEstimate, value);
    }

    public string CycleSummary
    {
        get => _cycleSummary;
        private set => SetField(ref _cycleSummary, value);
    }

    // ---------------------------------------------------------------- execution state

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetField(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                RunCommand.NotifyCanExecuteChanged();
                StopCommand.NotifyCanExecuteChanged();
                ClearResultsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsIdle => !IsRunning;

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public double ProgressValue
    {
        get => _progressValue;
        private set => SetField(ref _progressValue, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetField(ref _isProgressIndeterminate, value);
    }

    public string QueueText
    {
        get => _queueText;
        private set => SetField(ref _queueText, value);
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetField(ref _selectedTabIndex, value);
    }

    /// <summary>Speed chart of the cycle that is running / just ran.</summary>
    public ChartViewModel? LiveChart
    {
        get => _liveChart;
        private set
        {
            if (SetField(ref _liveChart, value))
            {
                OnPropertyChanged(nameof(HasLiveChart));
            }
        }
    }

    public bool HasLiveChart => LiveChart?.HasData == true;

    public string LogText
    {
        get
        {
            lock (_log)
            {
                return _log.ToString();
            }
        }
    }

    // ---------------------------------------------------------------- lifecycle

    public void Initialize()
    {
        var saved = SafeLoad(_configurationStore).Where(c => _registry.All.Any(t => t.Id == c.Language)).ToList();
        if (saved.Count == 0)
        {
            saved = _registry.All.Select(t => new BenchmarkConfiguration
            {
                Language = t.Id,
                Version = t.DefaultVersion,
                Settings = t.NormalizeSettings(null),
                Enabled = t.Id != "python", // much slower: opt-in
            }).ToList();
        }

        foreach (var model in saved)
        {
            // Older saves may miss settings that were added later.
            var toolchain = _registry.Get(model.Language);
            model.Settings = toolchain.NormalizeSettings(model.Settings
                .Where(kv => toolchain.Settings.Any(s => s.Key == kv.Key && s.Options.Contains(kv.Value)))
                .ToDictionary(kv => kv.Key, kv => kv.Value));
            Configurations.Add(CreateConfigurationViewModel(model));
        }

        // Make sure every language is present at least once (e.g. after new languages were added).
        foreach (var toolchain in _registry.All.Where(t => Configurations.All(c => c.Model.Language != t.Id)))
        {
            Configurations.Add(CreateConfigurationViewModel(new BenchmarkConfiguration
            {
                Language = toolchain.Id,
                Version = toolchain.DefaultVersion,
                Settings = toolchain.NormalizeSettings(null),
                Enabled = toolchain.Id != "python", // much slower: opt-in
            }));
        }

        SaveConfigurations();
        SelectedBenchmark = Benchmarks.FirstOrDefault();
        Code.SelectDefaults(Configurations);

        _allResults.AddRange(SafeLoad(_resultStore));
        Results.ReplaceAll(_allResults.OrderByDescending(r => r.StartedAt).Select(r => new ResultRowViewModel(r)));
        Reports.Reload(_allResults);

        AppendLog($"=== App started (version {typeof(MainViewModel).Assembly.GetName().Version}) ===");
        AppendLog($"Data folder: {_paths.DataRoot}");
        AppendLog($"Machine: {Machine}");
        if (Benchmarks.Count == 0)
        {
            AppendLog($"No tests found in {_paths.BenchmarksRoot}.");
        }

        foreach (var toolchain in Toolchains)
        {
            toolchain.RefreshCommand.Execute(null);
        }
    }

    /// <summary>Called when the window closes: stops every child process immediately.</summary>
    public void Shutdown()
    {
        _logTimer.Stop();
        AppendLog("=== App closing ===");
        WriteLogFile();
        CustomTests.SaveIfDirty();
        _runCts?.Cancel();
        foreach (var toolchain in Toolchains)
        {
            toolchain.Cancel();
        }
    }

    public async Task ExportCsvAsync(Stream stream)
    {
        var snapshot = _allResults.OrderBy(r => r.StartedAt).ToList();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
        CsvExporter.Write(writer, snapshot);
        StatusText = $"Exported {snapshot.Count} results.";
    }

    // ---------------------------------------------------------------- custom tests

    private List<BenchmarkDefinition> LoadAllBenchmarks()
    {
        var all = BenchmarkCatalog.Load(_paths.BenchmarksRoot, AppendLog).ToList();
        try
        {
            all.AddRange(BenchmarkCatalog.Load(_customStore.TestsRoot, AppendLog).Where(b => b.Custom).OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            AppendLog("Could not load custom tests: " + ex.Message);
        }

        return all;
    }

    /// <summary>Reloads the test list after a custom test was created, saved or deleted (keeps the current selection).</summary>
    private void OnCustomTestsChanged(string? changedId)
    {
        var selectedId = SelectedBenchmark?.Id;
        var codeId = Code.Benchmark?.Id;
        var fresh = LoadAllBenchmarks();
        Benchmarks.ReplaceAll(fresh);
        _selectedBenchmark = null;
        SelectedBenchmark = fresh.FirstOrDefault(b => b.Id == selectedId) ?? fresh.FirstOrDefault();
        Code.Benchmark = fresh.FirstOrDefault(b => b.Id == codeId) ?? SelectedBenchmark;
    }

    private void OpenCustomTestInRunTab(string id)
    {
        OnCustomTestsChanged(id);
        SelectedBenchmark = Benchmarks.FirstOrDefault(b => b.Id == id) ?? SelectedBenchmark;
        SelectedTabIndex = RunTab;
        StatusText = $"“{SelectedBenchmark?.Name}” is selected — choose languages and threads, then press Run.";
    }

    // ---------------------------------------------------------------- configurations

    private ConfigurationViewModel CreateConfigurationViewModel(BenchmarkConfiguration model) =>
        new(model, Toolchains.First(t => t.Id == model.Language), OnConfigurationChanged, RemoveConfiguration, DuplicateConfiguration);

    private void AddConfiguration(ToolchainViewModel toolchain)
    {
        var configuration = CreateConfigurationViewModel(new BenchmarkConfiguration
        {
            Language = toolchain.Id,
            Version = toolchain.Toolchain.DefaultVersion,
            Settings = toolchain.Toolchain.NormalizeSettings(null),
        });
        Configurations.Add(configuration);
        SaveConfigurations();
        StatusText = $"Added {configuration.Name} — choose its version and settings in the new card at the bottom of the list.";
    }

    private void DuplicateConfiguration(ConfigurationViewModel source)
    {
        var copy = CreateConfigurationViewModel(new BenchmarkConfiguration
        {
            Language = source.Model.Language,
            Version = source.Model.Version,
            Settings = new Dictionary<string, string>(source.Model.Settings),
        });
        Configurations.Insert(Configurations.IndexOf(source) + 1, copy);
        SaveConfigurations();
        StatusText = "Duplicated — change the version or a setting in the copy to compare them.";
    }

    private void RemoveConfiguration(ConfigurationViewModel configuration)
    {
        Configurations.Remove(configuration);
        SaveConfigurations();
    }

    private void OnConfigurationChanged()
    {
        SaveConfigurations();
        UpdateCycleSummary();
    }

    private void SaveConfigurations()
    {
        var snapshot = Configurations.Select(c => new BenchmarkConfiguration
        {
            Id = c.Model.Id,
            Language = c.Model.Language,
            Version = c.Model.Version,
            Settings = new Dictionary<string, string>(c.Model.Settings),
            Enabled = c.Model.Enabled,
        }).ToList();
        _ = Task.Run(() =>
        {
            try
            {
                _configurationStore.Save(snapshot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppendLog("Could not save configurations: " + ex.Message);
            }
        });
    }

    // ---------------------------------------------------------------- running

    private sealed record Plan(List<RunRequest> Requests, string? Error);

    private Plan BuildPlan(Guid cycleId, DateTimeOffset cycleStart)
    {
        var benchmark = SelectedBenchmark;
        if (benchmark is null)
        {
            return new Plan([], "Choose a test first.");
        }

        var strategyInput = Parameters.FirstOrDefault(p => p.IsStrategy);
        var strategies = strategyInput?.SelectedStrategies ?? [];
        if (strategyInput is not null && strategies.Count == 0)
        {
            return new Plan([], "Tick at least one strategy.");
        }

        Dictionary<string, string> baseParameters;
        try
        {
            baseParameters = benchmark.NormalizeParameters(Parameters.Where(p => !p.IsStrategy).ToDictionary(p => p.Key, p => p.Value));
        }
        catch (ArgumentException ex)
        {
            return new Plan([], ex.Message);
        }

        // Strategy-specific limits (e.g. bubble sort only for small N) — show them before anything runs.
        foreach (var strategy in strategies)
        {
            try
            {
                benchmark.NormalizeParameters(new Dictionary<string, string>(baseParameters) { [benchmark.StrategyParameter!] = strategy });
            }
            catch (ArgumentException ex)
            {
                return new Plan([], $"{strategy}: {ex.Message}");
            }
        }

        if (!int.TryParse(Repetitions, NumberStyles.None, CultureInfo.InvariantCulture, out var repetitions) || repetitions is < 1 or > 1000)
        {
            return new Plan([], "Repetitions must be a whole number between 1 and 1000.");
        }

        var threadCounts = new List<int>();
        if (RunSingleThreaded)
        {
            threadCounts.Add(1);
        }

        if (RunMultiThreaded && CanMultiThread)
        {
            threadCounts.Add((int)MultiThreadCount);
        }

        if (threadCounts.Count == 0)
        {
            return new Plan([], "Tick single-threaded and/or multi-threaded.");
        }

        var configurations = Configurations.Where(c => c.IsSelected && benchmark.Supports(c.Model.Language)).ToList();
        if (configurations.Count == 0)
        {
            return new Plan([], "Tick at least one language configuration.");
        }

        foreach (var configuration in configurations)
        {
            try
            {
                benchmark.CheckLanguageLimits(configuration.Model.Language, baseParameters);
                foreach (var strategy in strategies)
                {
                    benchmark.CheckLanguageLimits(configuration.Model.Language,
                        new Dictionary<string, string>(baseParameters) { [benchmark.StrategyParameter!] = strategy });
                }
            }
            catch (ArgumentException ex)
            {
                return new Plan([], $"{configuration.LanguageName}: {ex.Message}");
            }
        }

        var strategyValues = strategyInput is null ? [(string?)null] : strategies.Select(s => (string?)s).ToList();
        var requests = (
            from configuration in configurations
            from strategy in strategyValues
            from threads in threadCounts
            from repetition in Enumerable.Range(1, repetitions)
            let parameters = strategy is null
                ? baseParameters
                : new Dictionary<string, string>(baseParameters) { [benchmark.StrategyParameter!] = strategy }
            select new RunRequest(
                benchmark,
                configuration.Model.Language,
                configuration.Model.Version,
                new Dictionary<string, string>(configuration.Model.Settings),
                parameters,
                threads,
                configuration.Name,
                cycleId,
                cycleStart)).ToList();
        return new Plan(requests, null);
    }

    private async Task RunSelectedAsync()
    {
        var cycleId = Guid.NewGuid();
        var cycleStart = DateTimeOffset.Now;
        var plan = BuildPlan(cycleId, cycleStart);
        if (plan.Error is not null)
        {
            StatusText = plan.Error;
            return;
        }

        var requests = plan.Requests;
        _lastCycleId = cycleId;
        var batch = new List<RunResult>();
        LiveChart = null;
        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        IsRunning = true;
        AppendLog($"######## New test cycle: {requests[0].Benchmark.Name}, {requests.Count} runs ########");
        try
        {
            for (var i = 0; i < requests.Count; i++)
            {
                var request = requests[i];
                QueueText = $"Run {i + 1} of {requests.Count}";
                ProgressValue = 0;
                IsProgressIndeterminate = true;
                var strategy = request.Benchmark.StrategyParameter is { } sp ? request.Parameters.GetValueOrDefault(sp) : null;
                var title = string.Join(" · ", new[] { request.ConfigurationName, strategy, request.Threads == 1 ? "single-threaded" : $"{request.Threads} threads" }.Where(s => s is not null));
                StatusText = title;
                AppendLog($"=== {title} · {string.Join(", ", request.Parameters.Select(kv => $"{kv.Key}={kv.Value}"))} ===");

                var progress = new CallbackProgress<RunProgress>(p => Dispatcher.UIThread.Post(() => OnRunProgress(title, p)));
                var result = await Task.Run(() => _runner.RunAsync(request, progress, token), CancellationToken.None);

                AppendLog(result.Status == RunStatus.Succeeded
                    ? $"Done: {Metrics.FormatMs(result.ElapsedMs ?? 0)} (process {Metrics.FormatMs(result.ProcessWallMs ?? 0)}), " +
                      $"CPU {Metrics.FormatMs(result.CpuTimeMs ?? 0)}, peak memory {Metrics.FormatBytes(result.PeakMemoryBytes ?? 0)}, " +
                      $"leaked {Metrics.FormatBytes(result.LeakedBytes ?? 0)} — {result.Runtime}"
                    : $"{result.Status}: {result.Error}");
                if (Benchmarks.FirstOrDefault(b => b.Id == result.BenchmarkId)?.Plausibility is { } rule && rule.Check(result) is { } numbers)
                {
                    AppendLog(rule.Explain(numbers).Replace("\n\n", " ", StringComparison.Ordinal).Replace('\n', ' '));
                }

                AddResult(result);
                batch.Add(result);
                LiveChart = ChartViewModel.Build(
                    CycleReport.Build(batch, id => Benchmarks.FirstOrDefault(b => b.Id == id)?.Plausibility)[0],
                    Metrics.Speed, isPrimary: true);

                if (result.Status == RunStatus.Cancelled || token.IsCancellationRequested)
                {
                    break;
                }
            }

            var succeeded = batch.Count(r => r.Status == RunStatus.Succeeded);
            StatusText = token.IsCancellationRequested
                ? $"Stopped after {batch.Count} of {requests.Count} runs."
                : $"Finished: {succeeded} of {requests.Count} runs succeeded." +
                  (LiveChart?.HasSkippedNote == true ? " ⚠ Some results were impossibly fast (work skipped) — see the note under the graph." : string.Empty) +
                  " Open the report for all graphs and findings.";
        }
        finally
        {
            _runCts.Dispose();
            _runCts = null;
            IsRunning = false;
            IsProgressIndeterminate = false;
            ProgressValue = 0;
            QueueText = string.Empty;
            foreach (var toolchain in Toolchains)
            {
                toolchain.RefreshInstalledFlags();
            }

            Reports.Reload(_allResults, cycleId);
            Code.RefreshMeasurements();
        }
    }

    private void OnRunProgress(string title, RunProgress progress)
    {
        if (!IsRunning)
        {
            return;
        }

        switch (progress.Phase)
        {
            case RunPhase.Running when progress.Fraction is { } fraction:
                IsProgressIndeterminate = false;
                ProgressValue = fraction * 100;
                StatusText = $"{title} — {fraction:P0}";
                break;
            case RunPhase.Finished:
                break;
            default:
                IsProgressIndeterminate = progress.Phase != RunPhase.Running;
                StatusText = $"{title} — {Truncate(progress.Message, 120)}";
                AppendLog(progress.Message);
                break;
        }
    }

    private void AddResult(RunResult result)
    {
        _allResults.Add(result);
        Results.Insert(0, new ResultRowViewModel(result));
        SaveResults();
    }

    private void SaveResults()
    {
        var snapshot = _allResults.ToList();
        _ = Task.Run(() =>
        {
            try
            {
                _resultStore.Save(snapshot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppendLog("Could not save results: " + ex.Message);
            }
        });
    }

    private void DeleteCycle(Guid? cycleId)
    {
        var report = Reports.SelectedCycle;
        if (report is null || IsRunning)
        {
            return;
        }

        var ids = report.Runs.Select(r => r.Id).ToHashSet();
        _allResults.RemoveAll(r => ids.Contains(r.Id));
        Results.ReplaceAll(_allResults.OrderByDescending(r => r.StartedAt).Select(r => new ResultRowViewModel(r)));
        SaveResults();
        Reports.Reload(_allResults);
        StatusText = "Report deleted.";
    }

    private void ClearResults()
    {
        _allResults.Clear();
        Results.Clear();
        LiveChart = null;
        SaveResults();
        Reports.Reload(_allResults);
        StatusText = "All results cleared.";
    }

    // ---------------------------------------------------------------- helpers

    private void OnSetupChanged()
    {
        UpdateWorkEstimate();
        UpdateCycleSummary();
    }

    private void UpdateCycleSummary()
    {
        var plan = BuildPlan(Guid.Empty, DateTimeOffset.Now);
        if (plan.Error is not null)
        {
            CycleSummary = plan.Error;
            return;
        }

        var configurations = plan.Requests.Select(r => r.ConfigurationName).Distinct().Count();
        var strategies = Parameters.FirstOrDefault(p => p.IsStrategy)?.SelectedStrategies.Count ?? 1;
        var threadModes = plan.Requests.Select(r => r.Threads).Distinct().Count();
        var repetitions = int.TryParse(Repetitions, out var rep) ? rep : 1;
        CycleSummary =
            $"{configurations} configuration{S(configurations)} × {strategies} strateg{(strategies == 1 ? "y" : "ies")} × " +
            $"{threadModes} threading mode{S(threadModes)} × {repetitions} repetition{S(repetitions)} = {plan.Requests.Count} run{S(plan.Requests.Count)}";

        static string S(int n) => n == 1 ? string.Empty : "s";
    }

    private void UpdateWorkEstimate()
    {
        var work = SelectedBenchmark?.EstimateWork(Parameters.ToDictionary(p => p.Key, p => p.Value));
        WorkEstimate = work is { } w ? $"= {w:N0} {SelectedBenchmark!.WorkUnit} per run" : string.Empty;
    }

    /// <summary>Thread-safe; the text box is refreshed by a timer so heavy output never floods the UI.</summary>
    private void AppendLog(string message)
    {
        lock (_log)
        {
            var line = DateTime.Now.ToString("HH:mm:ss ", CultureInfo.InvariantCulture) + message;
            _log.AppendLine(line);
            _pendingLogLines.Add(line);
            if (_log.Length > MaxLogChars)
            {
                _log.Remove(0, _log.Length - (MaxLogChars * 3 / 4));
            }

            _logDirty = true;
        }
    }

    /// <summary>A day's log file never grows beyond this.</summary>
    private const long MaxLogFileBytes = 50L * 1024 * 1024;

    /// <summary>Folder with one log file per day, so problems can be diagnosed after the fact.</summary>
    public string LogFolder => Path.Combine(_paths.DataRoot, "logs");

    /// <summary>Writes buffered log lines to logs/app-YYYY-MM-DD.log (never throws).</summary>
    public void WriteLogFile()
    {
        string[] lines;
        lock (_log)
        {
            if (_pendingLogLines.Count == 0)
            {
                return;
            }

            lines = [.. _pendingLogLines];
            _pendingLogLines.Clear();
        }

        try
        {
            Directory.CreateDirectory(LogFolder);
            var file = Path.Combine(LogFolder, $"app-{DateTime.Now:yyyy-MM-dd}.log");
            var size = File.Exists(file) ? new FileInfo(file).Length : 0;
            if (size >= MaxLogFileBytes)
            {
                return; // the cap note below was already written; never let a chatty test fill the disk
            }

            if (size + lines.Sum(l => (long)l.Length + 2) >= MaxLogFileBytes)
            {
                lines = [.. lines, $"{DateTime.Now:HH:mm:ss} (log file reached {MaxLogFileBytes / (1024 * 1024)} MB — nothing more is written to it today)"];
            }

            File.AppendAllLines(file, lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Logging must never break the app.
        }
    }

    /// <summary>Records an unexpected error (also used by the global exception handlers).</summary>
    public void LogError(string where, Exception ex)
    {
        AppendLog($"ERROR in {where}: {ex}");
        WriteLogFile();
    }

    private void FlushLog()
    {
        bool dirty;
        lock (_log)
        {
            dirty = _logDirty;
            _logDirty = false;
        }

        WriteLogFile();

        if (dirty)
        {
            OnPropertyChanged(nameof(LogText));
        }
    }

    private List<T> SafeLoad<T>(JsonFileStore<T> store)
    {
        try
        {
            return store.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppendLog("Could not load saved data: " + ex.Message);
            return [];
        }
    }

    private static string Truncate(string text, int max) => text.Length > max ? text[..max] + "…" : text;
}
