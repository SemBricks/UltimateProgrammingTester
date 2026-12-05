using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Text;
using Avalonia.Threading;
using UltimateTests.Core;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;
using UltimateTests.Core.Running;
using UltimateTests.Core.Storage;
using UltimateTests.Core.Toolchains;

namespace UltimateTests.App.ViewModels;

public sealed class MainViewModel : ViewModelBase
{
    private const int MaxLogChars = 300_000;

    private readonly AppPaths _paths;
    private readonly ToolchainRegistry _registry;
    private readonly BenchmarkRunner _runner;
    private readonly JsonFileStore<RunResult> _resultStore;
    private readonly JsonFileStore<BenchmarkConfiguration> _configurationStore;
    private readonly List<RunResult> _allResults = [];
    private readonly StringBuilder _log = new();
    private readonly DispatcherTimer _logTimer;
    private bool _logDirty;
    private CancellationTokenSource? _runCts;

    private BenchmarkDefinition? _selectedBenchmark;
    private bool _runSingleThreaded = true;
    private bool _runMultiThreaded = true;
    private string _repetitions = "1";
    private string _workEstimate = string.Empty;
    private ToolchainViewModel? _newConfigToolchain;
    private RuntimeVersionRowViewModel? _newConfigVersion;
    private bool _isRunning;
    private string _statusText = "Ready";
    private double _progressValue;
    private bool _isProgressIndeterminate;
    private string _queueText = string.Empty;

    public MainViewModel(AppPaths paths, ToolchainRegistry registry)
    {
        _paths = paths;
        _registry = registry;
        _runner = new BenchmarkRunner(registry);
        _resultStore = new JsonFileStore<RunResult>(paths.ResultsFile);
        _configurationStore = new JsonFileStore<BenchmarkConfiguration>(paths.ConfigurationsFile);

        Benchmarks = BenchmarkCatalog.Load(paths.BenchmarksRoot);
        Toolchains = registry.All.Select(t => new ToolchainViewModel(t, AppendLog, OnInstalledRuntimesChanged)).ToList();

        RunCommand = new AsyncRelayCommand(RunSelectedAsync, () => !IsRunning, ex => AppendLog("Unexpected error: " + ex));
        CancelCommand = new RelayCommand(() => _runCts?.Cancel(), () => IsRunning);
        AddConfigurationCommand = new RelayCommand(AddConfiguration);
        ClearResultsCommand = new RelayCommand(ClearResults, () => !IsRunning);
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
    }

    // ---------------------------------------------------------------- setup

    public IReadOnlyList<BenchmarkDefinition> Benchmarks { get; }
    public ObservableCollection<ParameterInputViewModel> Parameters { get; } = [];
    public IReadOnlyList<ToolchainViewModel> Toolchains { get; }
    public ObservableCollection<ConfigurationViewModel> Configurations { get; } = [];
    public ObservableCollection<SettingInputViewModel> NewConfigSettings { get; } = [];
    public ObservableCollection<ResultRowViewModel> Results { get; } = [];
    public ObservableCollection<ComparisonRowViewModel> Comparison { get; } = [];

    public AsyncRelayCommand RunCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand AddConfigurationCommand { get; }
    public RelayCommand ClearResultsCommand { get; }
    public RelayCommand ClearLogCommand { get; }

    public string DataFolder => _paths.DataRoot;
    public int MultiThreadCount => BenchmarkRunner.DefaultMultiThreadCount;
    public string MultiThreadLabel => $"Multi-threaded ({MultiThreadCount} threads = {Environment.ProcessorCount} cores − 1)";

    public BenchmarkDefinition? SelectedBenchmark
    {
        get => _selectedBenchmark;
        set
        {
            if (SetField(ref _selectedBenchmark, value))
            {
                Parameters.ReplaceAll(value?.Parameters.Select(p => new ParameterInputViewModel(p, UpdateWorkEstimate)) ?? []);
                UpdateWorkEstimate();
            }
        }
    }

    public bool RunSingleThreaded
    {
        get => _runSingleThreaded;
        set => SetField(ref _runSingleThreaded, value);
    }

    public bool RunMultiThreaded
    {
        get => _runMultiThreaded;
        set => SetField(ref _runMultiThreaded, value);
    }

    public string Repetitions
    {
        get => _repetitions;
        set => SetField(ref _repetitions, value ?? string.Empty);
    }

    public string WorkEstimate
    {
        get => _workEstimate;
        private set => SetField(ref _workEstimate, value);
    }

    public ToolchainViewModel? NewConfigToolchain
    {
        get => _newConfigToolchain;
        set
        {
            if (SetField(ref _newConfigToolchain, value))
            {
                NewConfigSettings.ReplaceAll(value?.Toolchain.Settings.Select(s => new SettingInputViewModel(s)) ?? []);
                NewConfigVersion = value?.Find(value.Toolchain.DefaultVersion) ?? value?.Versions.FirstOrDefault();
            }
        }
    }

    public RuntimeVersionRowViewModel? NewConfigVersion
    {
        get => _newConfigVersion;
        set => SetField(ref _newConfigVersion, value);
    }

    // ---------------------------------------------------------------- execution state

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetField(ref _isRunning, value))
            {
                RunCommand.NotifyCanExecuteChanged();
                CancelCommand.NotifyCanExecuteChanged();
                ClearResultsCommand.NotifyCanExecuteChanged();
            }
        }
    }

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
        SelectedBenchmark = Benchmarks.FirstOrDefault();
        NewConfigToolchain = Toolchains.FirstOrDefault();

        var saved = SafeLoad(_configurationStore);
        if (saved.Count == 0)
        {
            saved = _registry.All.Select(t => new BenchmarkConfiguration
            {
                Language = t.Id,
                Version = t.DefaultVersion,
                Settings = t.NormalizeSettings(null),
            }).ToList();
        }

        foreach (var model in saved)
        {
            if (_registry.All.Any(t => t.Id == model.Language))
            {
                Configurations.Add(CreateConfigurationViewModel(model));
            }
        }

        SaveConfigurations();

        _allResults.AddRange(SafeLoad(_resultStore));
        foreach (var result in _allResults.OrderByDescending(r => r.StartedAt))
        {
            Results.Add(new ResultRowViewModel(result));
        }

        AppendLog($"Data folder: {_paths.DataRoot}");
        if (Benchmarks.Count == 0)
        {
            AppendLog($"No benchmarks found in {_paths.BenchmarksRoot}.");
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

    // ---------------------------------------------------------------- configurations

    private ConfigurationViewModel CreateConfigurationViewModel(BenchmarkConfiguration model) =>
        new(model, _registry.Get(model.Language), SaveConfigurations, RemoveConfiguration);

    private void AddConfiguration()
    {
        if (NewConfigToolchain is null || NewConfigVersion is null)
        {
            StatusText = "Choose a language and a version first.";
            return;
        }

        var settings = NewConfigSettings.ToDictionary(s => s.Definition.Key, s => s.Value);
        var model = new BenchmarkConfiguration
        {
            Language = NewConfigToolchain.Toolchain.Id,
            Version = NewConfigVersion.Version,
            Settings = NewConfigToolchain.Toolchain.NormalizeSettings(settings),
        };

        var duplicate = Configurations.FirstOrDefault(c =>
            c.Model.Language == model.Language && c.Model.Version == model.Version &&
            c.Model.Settings.OrderBy(kv => kv.Key).SequenceEqual(model.Settings.OrderBy(kv => kv.Key)));
        if (duplicate is not null)
        {
            duplicate.IsSelected = true;
            StatusText = $"{duplicate.Name} already exists — selected it.";
            return;
        }

        Configurations.Add(CreateConfigurationViewModel(model));
        SaveConfigurations();
        StatusText = NewConfigVersion.IsInstalled
            ? "Configuration added."
            : $"Configuration added. {NewConfigToolchain.DisplayName} {model.Version} will be installed automatically on the first run.";
    }

    private void RemoveConfiguration(ConfigurationViewModel configuration)
    {
        Configurations.Remove(configuration);
        SaveConfigurations();
    }

    private void SaveConfigurations()
    {
        var snapshot = Configurations.Select(c => c.Model).ToList();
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

    private void OnInstalledRuntimesChanged()
    {
        // The version picker rows update themselves; nothing else depends on installed runtimes.
    }

    // ---------------------------------------------------------------- running

    private async Task RunSelectedAsync()
    {
        var benchmark = SelectedBenchmark;
        if (benchmark is null)
        {
            StatusText = "No benchmark selected.";
            return;
        }

        Dictionary<string, string> parameters;
        try
        {
            parameters = benchmark.NormalizeParameters(Parameters.ToDictionary(p => p.Key, p => p.Value));
        }
        catch (ArgumentException ex)
        {
            StatusText = ex.Message;
            return;
        }

        if (!int.TryParse(Repetitions, NumberStyles.None, CultureInfo.InvariantCulture, out var repetitions) || repetitions is < 1 or > 1000)
        {
            StatusText = "Repetitions must be a whole number between 1 and 1000.";
            return;
        }

        var threadCounts = new List<int>();
        if (RunSingleThreaded)
        {
            threadCounts.Add(1);
        }

        if (RunMultiThreaded && (MultiThreadCount > 1 || !RunSingleThreaded))
        {
            threadCounts.Add(MultiThreadCount);
        }

        if (threadCounts.Count == 0)
        {
            StatusText = "Tick single-threaded and/or multi-threaded.";
            return;
        }

        var configurations = Configurations.Where(c => c.IsSelected && benchmark.Supports(c.Model.Language)).ToList();
        if (configurations.Count == 0)
        {
            StatusText = "Tick at least one language configuration.";
            return;
        }

        var requests = (
            from configuration in configurations
            from threads in threadCounts
            from repetition in Enumerable.Range(1, repetitions)
            select (Repetition: repetition, Request: new RunRequest(
                benchmark,
                configuration.Model.Language,
                configuration.Model.Version,
                configuration.Model.Settings,
                parameters,
                threads,
                configuration.Name))).ToList();

        Comparison.Clear();
        var batch = new List<RunResult>();
        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        IsRunning = true;
        try
        {
            for (var i = 0; i < requests.Count; i++)
            {
                var (repetition, request) = requests[i];
                QueueText = $"Run {i + 1} of {requests.Count}";
                ProgressValue = 0;
                IsProgressIndeterminate = true;
                var title = $"{request.ConfigurationName} · {Threads(request.Threads)}" + (repetitions > 1 ? $" · repetition {repetition}" : string.Empty);
                StatusText = title;
                AppendLog($"=== {title} · {string.Join(", ", parameters.Select(kv => $"{kv.Key}={kv.Value}"))} ===");

                var progress = new CallbackProgress<RunProgress>(p => Dispatcher.UIThread.Post(() => OnRunProgress(title, p)));
                var result = await Task.Run(() => _runner.RunAsync(request, progress, token), CancellationToken.None);

                AppendLog(result.Status == RunStatus.Succeeded
                    ? $"Done in {result.ElapsedMs:N1} ms (process {result.ProcessWallMs:N0} ms), peak memory {result.PeakMemoryBytes / 1048576.0:N1} MB, leaked {result.LeakedBytes:N0} B — {result.Runtime}"
                    : $"{result.Status}: {result.Error}");
                AddResult(result);
                batch.Add(result);
                UpdateComparison(batch);

                if (result.Status == RunStatus.Cancelled || token.IsCancellationRequested)
                {
                    break;
                }
            }

            var succeeded = batch.Count(r => r.Status == RunStatus.Succeeded);
            StatusText = token.IsCancellationRequested
                ? $"Cancelled after {batch.Count} of {requests.Count} runs."
                : $"Finished: {succeeded} of {requests.Count} runs succeeded.";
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
                StatusText = $"{title} — {progress.Message}";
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

    private void UpdateComparison(IReadOnlyList<RunResult> batch)
    {
        var fastest = batch.Where(r => r.Status == RunStatus.Succeeded && r.ElapsedMs > 0).Select(r => r.ElapsedMs!.Value).DefaultIfEmpty(0).Min();
        var slowest = batch.Where(r => r.Status == RunStatus.Succeeded).Select(r => r.ElapsedMs ?? 0).DefaultIfEmpty(0).Max();
        Comparison.ReplaceAll(batch
            .OrderBy(r => r.Status == RunStatus.Succeeded ? r.ElapsedMs ?? double.MaxValue : double.MaxValue)
            .Select(r =>
            {
                var label = $"{r.ConfigurationName} · {Threads(r.Threads)}";
                if (r.Status != RunStatus.Succeeded || slowest <= 0)
                {
                    return new ComparisonRowViewModel(label, r, 0, string.Empty);
                }

                var elapsed = r.ElapsedMs ?? 0;
                var relative = fastest > 0 && elapsed > fastest ? $"{elapsed / fastest:N2}× slower" : "fastest";
                return new ComparisonRowViewModel(label, r, elapsed / slowest, relative);
            }));
    }

    private void ClearResults()
    {
        _allResults.Clear();
        Results.Clear();
        Comparison.Clear();
        _ = Task.Run(() => _resultStore.Save([]));
        StatusText = "Results cleared.";
    }

    // ---------------------------------------------------------------- helpers

    private void UpdateWorkEstimate()
    {
        BigInteger product = 1;
        var count = 0;
        foreach (var parameter in Parameters.Where(p => p.IsInteger))
        {
            if (!BigInteger.TryParse(new string(parameter.Value.Where(char.IsAsciiDigit).ToArray()), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                WorkEstimate = string.Empty;
                return;
            }

            product *= value;
            count++;
        }

        WorkEstimate = count > 1 ? $"Total work: {product:N0} operations per run" : string.Empty;
    }

    /// <summary>Thread-safe; the text box is refreshed by a timer so heavy output never floods the UI.</summary>
    private void AppendLog(string message)
    {
        lock (_log)
        {
            _log.Append(DateTime.Now.ToString("HH:mm:ss ", CultureInfo.InvariantCulture)).AppendLine(message);
            if (_log.Length > MaxLogChars)
            {
                _log.Remove(0, _log.Length - (MaxLogChars * 3 / 4));
            }

            _logDirty = true;
        }
    }

    private void FlushLog()
    {
        bool dirty;
        lock (_log)
        {
            dirty = _logDirty;
            _logDirty = false;
        }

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

    private static string Threads(int threads) => threads == 1 ? "single-threaded" : $"{threads} threads";

    private static string Truncate(string text, int max) => text.Length > max ? text[..max] + "…" : text;
}
