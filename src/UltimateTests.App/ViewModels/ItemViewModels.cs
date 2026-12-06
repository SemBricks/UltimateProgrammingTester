using System.Collections.ObjectModel;
using Avalonia.Media;
using UltimateTests.Core.Model;
using UltimateTests.Core.Reporting;

namespace UltimateTests.App.ViewModels;

/// <summary>Consistent colour per language across all charts.</summary>
public static class LanguageColors
{
    public static string Hex(string languageId) => languageId switch
    {
        "csharp" => "#A179DC",
        "rust" => "#E5703A",
        "java" => "#4E8CC2",
        "go" => "#00ADD8",
        "c" => "#7D8C9E",
        "cpp" => "#F34B7D",
        "node" => "#5FA04E",
        "python" => "#D9A400",
        _ => "#8A8A8A",
    };

    public static IBrush For(string languageId) => new SolidColorBrush(Color.Parse(Hex(languageId)));
}

public sealed class OptionToggleViewModel(string name, string? description, bool isChecked, Action changed) : ViewModelBase
{
    private bool _isChecked = isChecked;

    public string Name { get; } = name;
    public string? Description { get; } = description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetField(ref _isChecked, value))
            {
                changed();
            }
        }
    }
}

public sealed class ParameterInputViewModel : ViewModelBase
{
    private readonly Action _changed;
    private string _value;

    public ParameterInputViewModel(BenchmarkParameter definition, bool isStrategy, Action changed)
    {
        Definition = definition;
        IsStrategy = isStrategy;
        _changed = changed;
        _value = definition.Default;
        StrategyOptions = isStrategy
            ? (definition.Options ?? []).Select(o => new OptionToggleViewModel(
                o, definition.OptionDescriptions?.GetValueOrDefault(o),
                definition.DefaultSelection?.Contains(o) ?? o == definition.Default, changed)).ToList()
            : [];
    }

    public BenchmarkParameter Definition { get; }
    public string Key => Definition.Key;
    public string Label => Definition.Label;
    public string? Description => Definition.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Definition.Description);
    public bool IsStrategy { get; }
    public bool IsChoice => Definition.IsChoice && !IsStrategy;
    public bool IsInteger => !Definition.IsChoice;
    public bool IsWork => Definition.Work;
    public IReadOnlyList<string> Options => Definition.Options ?? [];
    public IReadOnlyList<OptionToggleViewModel> StrategyOptions { get; }

    public IReadOnlyList<string> SelectedStrategies => StrategyOptions.Where(o => o.IsChecked).Select(o => o.Name).ToList();

    public string Value
    {
        get => _value;
        set
        {
            if (SetField(ref _value, value ?? string.Empty))
            {
                _changed();
            }
        }
    }
}

public sealed class SettingInputViewModel(SettingDefinition definition, string value, Action<SettingInputViewModel> changed) : ViewModelBase
{
    private string _value = value;

    public SettingDefinition Definition { get; } = definition;
    public string Label => Definition.Label;
    public string Description => Definition.Description;
    public IReadOnlyList<string> Options => Definition.Options;
    public bool IsDefault => Value == Definition.Default;

    public string Value
    {
        get => _value;
        set
        {
            if (SetField(ref _value, value ?? Definition.Default))
            {
                changed(this);
            }
        }
    }
}

/// <summary>An editable language + version + settings card on the Run tab.</summary>
public sealed class ConfigurationViewModel : ViewModelBase
{
    private readonly Action _changed;
    private RuntimeVersionRowViewModel? _selectedVersion;

    public ConfigurationViewModel(
        BenchmarkConfiguration model,
        ToolchainViewModel toolchain,
        Action changed,
        Action<ConfigurationViewModel> remove,
        Action<ConfigurationViewModel> duplicate)
    {
        Model = model;
        Toolchain = toolchain;
        _changed = changed;
        _selectedVersion = toolchain.GetOrAdd(model.Version);
        Settings = new ObservableCollection<SettingInputViewModel>(toolchain.Toolchain.Settings.Select(s =>
            new SettingInputViewModel(s, model.Settings.GetValueOrDefault(s.Key, s.Default), OnSettingChanged)));
        RemoveCommand = new RelayCommand(() => remove(this));
        DuplicateCommand = new RelayCommand(() => duplicate(this));
        toolchain.InstalledChanged += () => OnPropertyChanged(nameof(InstallHint));
    }

    public BenchmarkConfiguration Model { get; }
    public ToolchainViewModel Toolchain { get; }
    public ObservableCollection<SettingInputViewModel> Settings { get; }
    public ObservableCollection<RuntimeVersionRowViewModel> Versions => Toolchain.Versions;
    public RelayCommand RemoveCommand { get; }
    public RelayCommand DuplicateCommand { get; }
    public IBrush Color => LanguageColors.For(Model.Language);
    public string LanguageName => Toolchain.DisplayName;

    public RuntimeVersionRowViewModel? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (value is not null && SetField(ref _selectedVersion, value))
            {
                Model.Version = value.Version;
                OnPropertyChanged(nameof(Name));
                OnPropertyChanged(nameof(InstallHint));
                _changed();
            }
        }
    }

    /// <summary>Name used in results and reports, e.g. "Rust stable [LTO: fat]".</summary>
    public string Name
    {
        get
        {
            var changed = Settings.Where(s => !s.IsDefault).Select(s => $"{s.Label}: {s.Value}").ToList();
            var name = $"{LanguageName} {Model.Version}";
            return changed.Count == 0 ? name : $"{name} [{string.Join(", ", changed)}]";
        }
    }

    public string InstallHint => Toolchain.Toolchain.IsInstalled(Model.Version)
        ? string.Empty
        : "Not installed yet — it will be downloaded automatically on the first run.";

    public bool IsSelected
    {
        get => Model.Enabled;
        set
        {
            if (Model.Enabled != value)
            {
                Model.Enabled = value;
                OnPropertyChanged();
                _changed();
            }
        }
    }

    private void OnSettingChanged(SettingInputViewModel setting)
    {
        Model.Settings[setting.Definition.Key] = setting.Value;
        OnPropertyChanged(nameof(Name));
        _changed();
    }
}

public sealed class RuntimeVersionRowViewModel : ViewModelBase
{
    private bool _isInstalled;
    private string _label;
    private string _notes;

    public RuntimeVersionRowViewModel(string version, string label, string notes, bool isInstalled, ToolchainViewModel owner)
    {
        Version = version;
        _label = label;
        _notes = notes;
        _isInstalled = isInstalled;
        InstallCommand = new AsyncRelayCommand(() => owner.InstallAsync(Version), () => !owner.IsBusy);
        UninstallCommand = new AsyncRelayCommand(() => owner.UninstallAsync(Version), () => !owner.IsBusy);
    }

    public string Version { get; }
    public AsyncRelayCommand InstallCommand { get; }
    public AsyncRelayCommand UninstallCommand { get; }

    public string Label
    {
        get => _label;
        set
        {
            if (SetField(ref _label, value))
            {
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string Notes
    {
        get => _notes;
        set => SetField(ref _notes, value);
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (SetField(ref _isInstalled, value))
            {
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string DisplayLabel => IsInstalled ? $"{Label}  ✓" : Label;
}

/// <summary>One run in a table.</summary>
public sealed class ResultRowViewModel(RunResult result)
{
    public RunResult Result { get; } = result;
    public DateTime StartedAt => Result.StartedAt.LocalDateTime;
    public string Benchmark => Result.BenchmarkName;
    public string Language => Result.LanguageName;
    public string Version => Result.Version;
    public string Configuration => Result.ConfigurationName;
    public string Settings => Result.SettingsText;
    public string Parameters => Result.ParametersText;
    public string? Strategy => Result.Strategy;
    public int Threads => Result.Threads;
    public string Status => Result.Status.ToString();
    public double? ElapsedMs => Result.ElapsedMs;
    public double? CpuTimeMs => Result.CpuTimeMs;
    public double? CoresUsed => Result.CoresUsed;
    public double? ProcessWallMs => Result.ProcessWallMs;
    public double? PeakMemoryMb => (Result.PeakMemoryBytes ?? Result.HostPeakMemoryBytes) / 1048576.0;
    public long? LeakedBytes => Result.LeakedBytes;
    public long? AllocatedBytes => Result.AllocatedBytes;
    public long? GcCount => Result.GcCount;
    public double? GcPauseMs => Result.GcPauseMs;
    public string? Runtime => Result.Runtime;
    public string? Error => Result.Error;
}

/// <summary>One bar in a chart.</summary>
public sealed class BarRowViewModel(string label, string valueText, double barValue, string color, string relative, string? range, bool isBest, string? help = null)
{
    public string Color { get; } = color;
    /// <summary>Explanation behind the "?" (e.g. why a result is marked "work skipped").</summary>
    public string? Help { get; } = help;
    public bool IsSkipped => !string.IsNullOrEmpty(Help);
    public string Label { get; } = label;
    public string ValueText { get; } = valueText;
    public double BarValue { get; } = barValue;
    public IBrush Brush { get; } = new SolidColorBrush(Avalonia.Media.Color.Parse(color));
    public string Relative { get; } = relative;
    public string? Range { get; } = range;
    public bool HasRange => !string.IsNullOrEmpty(Range);
    public bool IsBest { get; } = isBest;
    public string Tooltip => HasRange ? $"{Label}\n{ValueText} (median), range {Range}" : $"{Label}\n{ValueText}";
}

/// <summary>A bar chart for one metric.</summary>
public sealed class ChartViewModel(MetricInfo metric, IReadOnlyList<BarRowViewModel> rows, bool isPrimary, string? skippedNote = null)
{
    /// <summary>Short warning when some bars are not real results (work skipped by the compiler).</summary>
    public string? SkippedNote { get; } = skippedNote;
    public bool HasSkippedNote => !string.IsNullOrEmpty(SkippedNote);

    /// <summary>The note for exported reports (there is nothing to hover in a file).</summary>
    public string? ExportNote => SkippedNote?.Replace("hover the ? next to \"work skipped\" for why.", "see the warning under Findings for why.", StringComparison.Ordinal);
    public MetricInfo Metric { get; } = metric;
    public string Title => Metric.Title;
    public string Explanation => Metric.Explanation;
    public IReadOnlyList<BarRowViewModel> Rows { get; } = rows;
    public bool IsPrimary { get; } = isPrimary;
    public bool HasData => Rows.Count > 0;

    /// <summary>Builds bars from report groups, best first. Longer bar = worse.</summary>
    public static ChartViewModel Build(CycleReport report, MetricInfo metric, bool isPrimary)
    {
        var ranked = report.Ranked(metric).Where(g => g.Median(metric) is not null).ToList();
        if (ranked.Count == 0)
        {
            return new ChartViewModel(metric, [], isPrimary);
        }

        var bestGroup = ranked.FirstOrDefault(g => !g.WorkSkipped) ?? ranked[0];
        var best = bestGroup.Median(metric)!.Value;
        var max = Math.Max(ranked.Max(g => Math.Max(0, g.Median(metric)!.Value)), 1e-9);
        // When every real result is identical (e.g. no garbage collections at all) nobody wins.
        var real = ranked.Where(g => !g.WorkSkipped).Select(g => g.Median(metric)!.Value).ToList();
        var allEqual = real.Count > 1 && real.Max() - real.Min() <= Math.Abs(real.Max()) * 1e-9;
        var rows = ranked.Select((g, index) =>
        {
            var value = g.Median(metric)!.Value;
            string relative;
            if (g.WorkSkipped)
            {
                relative = "work skipped";
            }
            else if (allEqual)
            {
                relative = "same for all";
            }
            else if (g == bestGroup)
            {
                relative = "best";
            }
            else if (best > 0)
            {
                relative = $"{Metrics.FormatRatio(value / best)} worse";
            }
            else
            {
                relative = $"+{metric.Format(value - best)}";
            }

            var range = g.Range(metric) is { } r
                ? $"±{g.Variation(metric) ?? 0:P0} over {g.SucceededCount} runs ({metric.Format(r.Min)} – {metric.Format(r.Max)})"
                : null;
            return new BarRowViewModel(g.Label, metric.Format(value), Math.Max(0, value) / max * 100, LanguageColors.Hex(g.Language), relative, range,
                g == bestGroup && !g.WorkSkipped && !allEqual, g.SkippedExplanation);
        }).ToList();
        var skipped = ranked.Where(g => g.WorkSkipped).Select(g => g.Label.Replace(" ⚠ work skipped", string.Empty, StringComparison.Ordinal)).ToList();
        var note = skipped.Count == 0
            ? null
            : $"⚠ {string.Join(", ", skipped)} {(skipped.Count == 1 ? "was" : "were")} impossibly fast: the compiler skipped the work and only produced the answer. " +
              "Not counted as a win — hover the ? next to \"work skipped\" for why.";
        return new ChartViewModel(metric, rows, isPrimary, note);
    }
}

/// <summary>"Winner" tile at the top of a report.</summary>
public sealed class WinnerCardViewModel(string title, string winner, string value, string color)
{
    public string Color { get; } = color;
    public IBrush Brush { get; } = new SolidColorBrush(Avalonia.Media.Color.Parse(color));
    public string Title { get; } = title;
    public string Winner { get; } = winner;
    public string Value { get; } = value;
}

public static class CollectionExtensions
{
    public static void ReplaceAll<T>(this ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items)
        {
            collection.Add(item);
        }
    }
}
