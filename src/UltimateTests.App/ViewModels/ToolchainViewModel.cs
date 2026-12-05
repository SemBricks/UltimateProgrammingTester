using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Toolchains;

namespace UltimateTests.App.ViewModels;

/// <summary>Runtime management for one language (Runtimes tab + version picker).</summary>
public sealed class ToolchainViewModel : ViewModelBase
{
    private readonly Action<string> _log;
    private readonly Action _installedChanged;
    private CancellationTokenSource? _cts;
    private bool _isBusy;
    private string _status = string.Empty;
    private string _customVersion = string.Empty;

    public ToolchainViewModel(IToolchain toolchain, Action<string> log, Action installedChanged)
    {
        Toolchain = toolchain;
        _log = log;
        _installedChanged = installedChanged;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        InstallCustomCommand = new AsyncRelayCommand(() => InstallAsync(CustomVersion.Trim()), () => !IsBusy && CustomVersion.Trim().Length > 0);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        Versions.Add(new RuntimeVersionRowViewModel(toolchain.DefaultVersion, toolchain.DefaultVersion, "default", false, this));
        RefreshInstalledFlags();
    }

    public IToolchain Toolchain { get; }
    public string DisplayName => Toolchain.DisplayName;
    public string Notes => Toolchain.Notes;
    public bool SupportsCustomVersions => Toolchain.SupportsCustomVersions;
    public ObservableCollection<RuntimeVersionRowViewModel> Versions { get; } = [];
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand InstallCustomCommand { get; }
    public RelayCommand CancelCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                InstallCustomCommand.NotifyCanExecuteChanged();
                CancelCommand.NotifyCanExecuteChanged();
                foreach (var row in Versions)
                {
                    row.InstallCommand.NotifyCanExecuteChanged();
                    row.UninstallCommand.NotifyCanExecuteChanged();
                }
            }
        }
    }

    public string Status
    {
        get => _status;
        private set => SetField(ref _status, value);
    }

    public string CustomVersion
    {
        get => _customVersion;
        set
        {
            if (SetField(ref _customVersion, value ?? string.Empty))
            {
                InstallCustomCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>Raised (on the UI thread) whenever the set of installed versions may have changed.</summary>
    public event Action? InstalledChanged;

    public string Id => Toolchain.Id;
    public IBrush Color => LanguageColors.For(Toolchain.Id);
    public string AddLabel => $"+ {DisplayName}";

    /// <summary>Set by the main view model: adds a new configuration card for this language.</summary>
    public RelayCommand? AddConfigurationCommand { get; set; }

    /// <summary>Returns the row for a version, adding one if the vendor list doesn't contain it (yet).</summary>
    public RuntimeVersionRowViewModel GetOrAdd(string version)
    {
        var row = Find(version);
        if (row is null)
        {
            row = new RuntimeVersionRowViewModel(version, version, string.Empty, Toolchain.IsInstalled(version), this);
            Versions.Add(row);
        }

        return row;
    }

    public RuntimeVersionRowViewModel? Find(string version) =>
        Versions.FirstOrDefault(v => string.Equals(v.Version, version, StringComparison.OrdinalIgnoreCase));

    public async Task RefreshAsync()
    {
        Status = "Loading available versions…";
        try
        {
            var available = await Task.Run(() => Toolchain.GetAvailableVersionsAsync(CancellationToken.None));
            foreach (var info in available)
            {
                var row = Find(info.Version);
                if (row is null)
                {
                    Versions.Add(new RuntimeVersionRowViewModel(info.Version, info.Label, info.Notes, info.IsInstalled, this));
                }
                else
                {
                    row.Label = info.Label;
                    row.Notes = info.Notes;
                }
            }

            // Keep the official order (newest first) from the vendor list.
            var order = available.Select((v, i) => (v.Version, i)).ToDictionary(x => x.Version, x => x.i, StringComparer.OrdinalIgnoreCase);
            // Reorder in place (Move instead of Clear) so bound selections survive the refresh.
            var sorted = Versions.OrderBy(v => order.TryGetValue(v.Version, out var i) ? i : int.MaxValue).ToList();
            for (var target = 0; target < sorted.Count; target++)
            {
                var current = Versions.IndexOf(sorted[target]);
                if (current != target)
                {
                    Versions.Move(current, target);
                }
            }

            RefreshInstalledFlags();
        }
        catch (Exception ex)
        {
            Status = $"Could not load the version list (offline?): {ex.Message}";
        }
    }

    public void RefreshInstalledFlags(bool updateStatus = true)
    {
        var installed = Toolchain.GetInstalled();
        foreach (var item in installed.Where(i => Find(i.Version) is null))
        {
            Versions.Add(new RuntimeVersionRowViewModel(item.Version, item.Version, item.Description, true, this));
        }

        foreach (var row in Versions)
        {
            row.IsInstalled = installed.Any(i => string.Equals(i.Version, row.Version, StringComparison.OrdinalIgnoreCase));
        }

        InstalledChanged?.Invoke();
        if (updateStatus)
        {
            Status = installed.Count == 0 ? "Nothing installed yet" : $"Installed: {string.Join(", ", installed.Select(i => i.Version))}";
        }
    }

    public Task InstallAsync(string version) => RunOperationAsync(
        $"Installing {DisplayName} {version}",
        (log, ct) => Toolchain.InstallAsync(version, log, ct),
        () => Toolchain.ValidateVersion(version));

    public Task UninstallAsync(string version) => RunOperationAsync(
        $"Removing {DisplayName} {version}",
        (log, ct) => Toolchain.UninstallAsync(version, log, ct),
        null);

    public void Cancel() => _cts?.Cancel();

    private async Task RunOperationAsync(string title, Func<IProgress<string>, CancellationToken, Task> operation, Action? validate)
    {
        try
        {
            validate?.Invoke();
        }
        catch (ArgumentException ex)
        {
            Status = ex.Message;
            return;
        }

        IsBusy = true;
        Status = title + "…";
        _log($"--- {title} ---");
        _cts = new CancellationTokenSource();
        var progress = new CallbackProgress<string>(message =>
        {
            _log(message);
            Dispatcher.UIThread.Post(() => Status = message.Length > 140 ? message[..140] + "…" : message);
        });

        try
        {
            var token = _cts.Token;
            await Task.Run(() => operation(progress, token), token);
            Status = title + " — done";
        }
        catch (OperationCanceledException)
        {
            Status = title + " — cancelled";
            _log(Status);
        }
        catch (Exception ex)
        {
            Status = $"{title} failed: {ex.Message}";
            _log(Status);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
            RefreshInstalledFlags(updateStatus: false);
            _installedChanged();
        }
    }
}
