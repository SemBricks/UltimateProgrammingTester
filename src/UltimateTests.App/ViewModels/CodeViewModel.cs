using System.Collections.ObjectModel;
using System.Text;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;
using UltimateTests.Core.Reporting;

namespace UltimateTests.App.ViewModels;

/// <summary>The Code tab: two panes side by side to compare source, machine code and measurements.</summary>
public sealed class CodeViewModel : ViewModelBase
{
    private BenchmarkDefinition? _benchmark;

    public CodeViewModel(IReadOnlyList<BenchmarkDefinition> benchmarks, ObservableCollection<ConfigurationViewModel> configurations, Func<IReadOnlyList<RunResult>> results, Action<string> log)
    {
        Benchmarks = benchmarks;
        Left = new CodePaneViewModel(this, configurations, results, log);
        Right = new CodePaneViewModel(this, configurations, results, log);
        Benchmark = benchmarks.FirstOrDefault();
    }

    public IReadOnlyList<BenchmarkDefinition> Benchmarks { get; }
    public CodePaneViewModel Left { get; }
    public CodePaneViewModel Right { get; }

    public BenchmarkDefinition? Benchmark
    {
        get => _benchmark;
        set
        {
            if (SetField(ref _benchmark, value))
            {
                Left.OnBenchmarkChanged();
                Right.OnBenchmarkChanged();
            }
        }
    }

    /// <summary>Default view: the first configuration, its first strategy left and its second strategy right.</summary>
    public void SelectDefaults(IReadOnlyList<ConfigurationViewModel> configurations)
    {
        var first = configurations.FirstOrDefault();
        var strategies = Benchmark?.Strategy?.Options ?? [];
        Left.Select(first, strategies.ElementAtOrDefault(0));
        Right.Select(first, strategies.ElementAtOrDefault(1) ?? strategies.ElementAtOrDefault(0));
    }

    public void RefreshMeasurements()
    {
        Left.RefreshMeasurements();
        Right.RefreshMeasurements();
    }
}

public sealed class CodePaneViewModel : ViewModelBase
{
    private static readonly TimeSpan CompileTimeout = TimeSpan.FromMinutes(3);

    private readonly CodeViewModel _owner;
    private readonly Func<IReadOnlyList<RunResult>> _results;
    private readonly Action<string> _log;
    private ConfigurationViewModel? _configuration;
    private string? _strategy;
    private bool _showFullSource;
    private string _sourceText = string.Empty;
    private string _compiledTitle = "Compiled code";
    private string _compiledText = string.Empty;
    private string _compiledNote = "Press “Show compiled code” to compile this configuration and see the instructions the CPU actually executes.";
    private string _measurements = string.Empty;
    private bool _isBusy;
    private CancellationTokenSource? _cts;

    public CodePaneViewModel(CodeViewModel owner, ObservableCollection<ConfigurationViewModel> configurations, Func<IReadOnlyList<RunResult>> results, Action<string> log)
    {
        _owner = owner;
        _results = results;
        _log = log;
        Configurations = configurations;
        ShowCompiledCommand = new AsyncRelayCommand(ShowCompiledAsync, () => !IsBusy && Configuration is not null && (Strategy is not null || !HasStrategies));
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
    }

    public ObservableCollection<ConfigurationViewModel> Configurations { get; }
    public IReadOnlyList<string> Strategies => _owner.Benchmark?.Strategy?.Options ?? [];
    public bool HasStrategies => Strategies.Count > 0;
    public string? LanguageId => Configuration?.Model.Language;
    public AsyncRelayCommand ShowCompiledCommand { get; }
    public RelayCommand CancelCommand { get; }

    public ConfigurationViewModel? Configuration
    {
        get => _configuration;
        set
        {
            if (SetField(ref _configuration, value))
            {
                Refresh();
            }
        }
    }

    public string? Strategy
    {
        get => _strategy;
        set
        {
            if (SetField(ref _strategy, value))
            {
                Refresh();
            }
        }
    }

    public string? StrategyDescription => Strategy is null ? null : _owner.Benchmark?.Strategy?.OptionDescriptions?.GetValueOrDefault(Strategy);

    public bool ShowFullSource
    {
        get => _showFullSource;
        set
        {
            if (SetField(ref _showFullSource, value))
            {
                Refresh();
            }
        }
    }

    public string SourceText
    {
        get => _sourceText;
        private set => SetField(ref _sourceText, value);
    }

    public string CompiledTitle
    {
        get => _compiledTitle;
        private set => SetField(ref _compiledTitle, value);
    }

    public string CompiledText
    {
        get => _compiledText;
        private set => SetField(ref _compiledText, value);
    }

    public string CompiledNote
    {
        get => _compiledNote;
        private set => SetField(ref _compiledNote, value);
    }

    public string Measurements
    {
        get => _measurements;
        private set => SetField(ref _measurements, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                ShowCompiledCommand.NotifyCanExecuteChanged();
                CancelCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public void Select(ConfigurationViewModel? configuration, string? strategy)
    {
        _configuration = configuration;
        _strategy = strategy;
        OnPropertyChanged(nameof(Configuration));
        OnPropertyChanged(nameof(Strategy));
        Refresh();
    }

    public void OnBenchmarkChanged()
    {
        OnPropertyChanged(nameof(Strategies));
        OnPropertyChanged(nameof(HasStrategies));
        if (Strategy is not null && !Strategies.Contains(Strategy))
        {
            _strategy = Strategies.FirstOrDefault();
            OnPropertyChanged(nameof(Strategy));
        }

        Refresh();
    }

    public void RefreshMeasurements()
    {
        var benchmark = _owner.Benchmark;
        if (benchmark is null || Configuration is null)
        {
            Measurements = string.Empty;
            return;
        }

        var name = Configuration.Name;
        var latest = _results()
            .Where(r => r.Status == RunStatus.Succeeded && r.BenchmarkId == benchmark.Id && r.ConfigurationName == name && r.Strategy == Strategy)
            .GroupBy(r => r.Threads)
            .Select(g => g.MaxBy(r => r.StartedAt)!)
            .OrderBy(r => r.Threads)
            .ToList();
        if (latest.Count == 0)
        {
            Measurements = "No measurements yet for this configuration and strategy — run it on the Run tab.";
            return;
        }

        var text = new StringBuilder("Latest measurements (" + latest[0].ParametersText + "):\n");
        foreach (var r in latest)
        {
            text.Append(r.Threads == 1 ? "  single-threaded: " : $"  {r.Threads} threads: ")
                .Append(Metrics.FormatMs(r.ElapsedMs ?? 0))
                .Append(r.CpuTimeMs is { } cpu ? $" · CPU {Metrics.FormatMs(cpu)}" : string.Empty)
                .Append(r.CoresUsed is { } cores ? $" ({cores:0.0} cores busy)" : string.Empty)
                .Append(" · peak ").Append(Metrics.FormatBytes(r.PeakMemoryBytes ?? r.HostPeakMemoryBytes ?? 0))
                .Append(r.LeakedBytes is { } leak ? $" · leaked {Metrics.FormatBytes(leak)}" : string.Empty)
                .Append('\n');
        }

        Measurements = text.ToString().TrimEnd();
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(StrategyDescription));
        OnPropertyChanged(nameof(LanguageId));
        ShowCompiledCommand.NotifyCanExecuteChanged();
        _cts?.Cancel();
        CompiledTitle = "Compiled code";
        CompiledText = string.Empty;
        CompiledNote = "Press “Show compiled code” to compile this configuration and see the instructions the CPU actually executes.";

        var benchmark = _owner.Benchmark;
        if (benchmark is null || Configuration is null)
        {
            SourceText = string.Empty;
            Measurements = string.Empty;
            return;
        }

        var language = Configuration.Model.Language;
        try
        {
            if (!benchmark.Supports(language))
            {
                SourceText = $"“{benchmark.Name}” has no {Configuration.LanguageName} implementation yet.";
            }
            else if (!ShowFullSource && Strategy is not null && benchmark.ReadStrategySource(language, Strategy) is { } snippet)
            {
                SourceText = snippet;
            }
            else
            {
                SourceText = benchmark.ReadMainSource(language);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            SourceText = "Could not read the source: " + ex.Message;
        }

        RefreshMeasurements();
    }

    /// <summary>Rough size of the compiled code: lines that are instructions (not labels, comments or directives).</summary>
    private static string CountInstructions(string text)
    {
        var count = text.Split('\n')
            .Select(l => l.Trim())
            .Count(l => l.Length > 0 && !l.EndsWith(':') && !l.StartsWith(';') && !l.StartsWith("//", StringComparison.Ordinal) &&
                        !l.StartsWith('.') && !l.StartsWith('#') && !l.StartsWith("Code:", StringComparison.Ordinal) &&
                        !l.StartsWith("--", StringComparison.Ordinal) && !l.StartsWith("==", StringComparison.Ordinal) && char.IsLetterOrDigit(l[0]));
        return count > 0 ? $"  ·  {count} instruction lines in total" : string.Empty;
    }

    private async Task ShowCompiledAsync()
    {
        var benchmark = _owner.Benchmark;
        var configuration = Configuration;
        var strategy = Strategy ?? (HasStrategies ? null : Core.Custom.CustomTestStore.StrategyName);
        if (benchmark is null || configuration is null || strategy is null)
        {
            return;
        }

        var toolchain = configuration.Toolchain.Toolchain;
        var version = configuration.Model.Version;
        var settings = new Dictionary<string, string>(configuration.Model.Settings);
        IsBusy = true;
        _cts = new CancellationTokenSource(CompileTimeout);
        var token = _cts.Token;
        CompiledText = string.Empty;
        var started = DateTime.Now;
        var step = "Compiling… (the first time can take a while)";
        CompiledNote = step;
        _log($"--- Show compiled code: {benchmark.Name} · {configuration.Name} · {strategy} ---");

        // Show elapsed time so "slow" is never mistaken for "stuck".
        var ticker = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), Avalonia.Threading.DispatcherPriority.Background,
            (_, _) => CompiledNote = $"{step}  ({(DateTime.Now - started).TotalSeconds:0} s)");
        ticker.Start();
        var progress = new CallbackProgress<string>(m =>
        {
            _log(m);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                step = m.Length > 160 ? m[..160] + "…" : m;
                CompiledNote = $"{step}  ({(DateTime.Now - started).TotalSeconds:0} s)";
            });
        });

        try
        {
            var listing = await Task.Run(async () =>
            {
                if (!toolchain.IsInstalled(version))
                {
                    progress.Report($"{toolchain.DisplayName} {version} is not installed yet — installing…");
                    await toolchain.InstallAsync(version, progress, token);
                }

                return await toolchain.DisassembleAsync(benchmark, version, settings, strategy, progress, token);
            }, token);

            CompiledTitle = listing.Title + CountInstructions(listing.Text);
            CompiledText = string.IsNullOrWhiteSpace(listing.Text) ? "(no output)" : listing.Text;
            CompiledNote = listing.Note;
            configuration.Toolchain.RefreshInstalledFlags(updateStatus: false);
        }
        catch (OperationCanceledException)
        {
            CompiledNote = DateTime.Now - started >= CompileTimeout
                ? $"Stopped after {CompileTimeout.TotalMinutes:0} minutes without a result. The log (Run tab, also saved in the data folder's logs) shows the last step."
                : "Cancelled.";
            _log(CompiledNote);
        }
        catch (Exception ex)
        {
            CompiledNote = "Could not produce compiled code: " + ex.Message;
            _log(CompiledNote);
        }
        finally
        {
            ticker.Stop();
            _log($"--- Show compiled code finished after {(DateTime.Now - started).TotalSeconds:0.0} s ---");
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }
}
