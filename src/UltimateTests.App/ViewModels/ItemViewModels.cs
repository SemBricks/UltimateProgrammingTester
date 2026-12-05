using System.Collections.ObjectModel;
using System.Globalization;
using UltimateTests.Core.Model;
using UltimateTests.Core.Toolchains;

namespace UltimateTests.App.ViewModels;

public sealed class ParameterInputViewModel(BenchmarkParameter definition, Action changed) : ViewModelBase
{
    private string _value = definition.Default;

    public BenchmarkParameter Definition { get; } = definition;
    public string Key => Definition.Key;
    public string Label => Definition.Label;
    public string? Description => Definition.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Definition.Description);
    public bool IsChoice => Definition.IsChoice;
    public bool IsInteger => !Definition.IsChoice;
    public IReadOnlyList<string> Options => Definition.Options ?? [];

    public string Value
    {
        get => _value;
        set
        {
            if (SetField(ref _value, value ?? string.Empty))
            {
                changed();
            }
        }
    }
}

public sealed class SettingInputViewModel(SettingDefinition definition) : ViewModelBase
{
    private string _value = definition.Default;

    public SettingDefinition Definition { get; } = definition;
    public string Label => Definition.Label;
    public string Description => Definition.Description;
    public IReadOnlyList<string> Options => Definition.Options;

    public string Value
    {
        get => _value;
        set => SetField(ref _value, value ?? Definition.Default);
    }
}

public sealed class ConfigurationViewModel : ViewModelBase
{
    private readonly Action _changed;

    public ConfigurationViewModel(BenchmarkConfiguration model, IToolchain toolchain, Action changed, Action<ConfigurationViewModel> remove)
    {
        Model = model;
        Toolchain = toolchain;
        _changed = changed;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public BenchmarkConfiguration Model { get; }
    public IToolchain Toolchain { get; }
    public RelayCommand RemoveCommand { get; }

    public string Title => $"{Toolchain.DisplayName} {Model.Version}";

    /// <summary>Only settings that differ from the defaults, to keep the list readable.</summary>
    public string Details
    {
        get
        {
            var changed = Toolchain.Settings
                .Where(s => Model.Settings.TryGetValue(s.Key, out var v) && v != s.Default)
                .Select(s => $"{s.Label}: {Model.Settings[s.Key]}")
                .ToList();
            return changed.Count == 0 ? "default settings" : string.Join(" · ", changed);
        }
    }

    public string Name => $"{Title} ({Details})";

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

    public string DisplayLabel => IsInstalled ? $"{Label}  ✓ installed" : Label;
}

public sealed class ResultRowViewModel(RunResult result)
{
    public RunResult Result { get; } = result;
    public DateTime StartedAt => Result.StartedAt.LocalDateTime;
    public string Benchmark => Result.BenchmarkName;
    public string Language => Result.LanguageName;
    public string Version => Result.Version;
    public string Settings => Result.SettingsText;
    public string Parameters => Result.ParametersText;
    public int Threads => Result.Threads;
    public string Status => Result.Status.ToString();
    public double? ElapsedMs => Result.ElapsedMs;
    public double? ProcessWallMs => Result.ProcessWallMs;
    public double? PeakMemoryMb => Result.PeakMemoryBytes / 1048576.0;
    public double? HostPeakMemoryMb => Result.HostPeakMemoryBytes / 1048576.0;
    public long? LeakedBytes => Result.LeakedBytes;
    public long? AllocatedBytes => Result.AllocatedBytes;
    public string? Runtime => Result.Runtime;
    public string? Error => Result.Error;
}

/// <summary>One bar in the "this batch" comparison.</summary>
public sealed class ComparisonRowViewModel(string label, RunResult result, double fraction, string relative)
{
    public string Label { get; } = label;
    public RunResult Result { get; } = result;
    public double BarValue { get; } = fraction * 100;
    public string Relative { get; } = relative;
    public bool Succeeded => Result.Status == RunStatus.Succeeded;

    public string Summary => Succeeded
        ? string.Create(CultureInfo.CurrentCulture,
            $"{Result.ElapsedMs:N1} ms · peak {Result.PeakMemoryBytes / 1048576.0:N1} MB · leaked {Result.LeakedBytes:N0} B")
        : $"{Result.Status}: {Result.Error}";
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
