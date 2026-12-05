using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Toolchains;

public abstract class ToolchainBase(AppPaths paths, SecureDownloader downloader) : IToolchain
{
    /// <summary>
    /// Inherited variables that could silently change how a runtime/compiler behaves (or inject code,
    /// e.g. DOTNET_STARTUP_HOOKS / profilers / RUSTC_WRAPPER). They are stripped from every child process
    /// so results are reproducible and only the settings chosen in the app apply.
    /// </summary>
    public static readonly IReadOnlyList<string> SanitizedEnvironmentPrefixes =
    [
        "DOTNET_", "COMPlus_", "CORECLR_", "COR_", "MSBuild", "MSBUILD", "NUGET_",
        "RUSTUP_", "CARGO", "RUSTC", "RUSTFLAGS", "RUSTDOCFLAGS",
    ];

    protected AppPaths Paths { get; } = paths;
    protected SecureDownloader Downloader { get; } = downloader;

    /// <summary>Serialises install / uninstall / build for this toolchain.</summary>
    protected SemaphoreSlim Gate { get; } = new(1, 1);

    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public abstract string DefaultVersion { get; }
    public abstract string Notes { get; }
    public abstract bool SupportsCustomVersions { get; }
    public abstract IReadOnlyList<SettingDefinition> Settings { get; }

    public abstract Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct);
    public abstract IReadOnlyList<InstalledRuntime> GetInstalled();
    public abstract void ValidateVersion(string version);
    public abstract Task InstallAsync(string version, IProgress<string> log, CancellationToken ct);
    public abstract Task UninstallAsync(string version, IProgress<string> log, CancellationToken ct);

    public abstract Task<PreparedBenchmark> PrepareAsync(
        BenchmarkDefinition benchmark,
        string version,
        IReadOnlyDictionary<string, string> settings,
        IProgress<string> log,
        CancellationToken ct);

    public bool IsInstalled(string version) =>
        GetInstalled().Any(i => string.Equals(i.Version, version, StringComparison.OrdinalIgnoreCase));

    /// <summary>Fills in defaults and rejects unknown keys / values.</summary>
    public Dictionary<string, string> NormalizeSettings(IReadOnlyDictionary<string, string>? values)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var setting in Settings)
        {
            var value = values is not null && values.TryGetValue(setting.Key, out var v) ? v : setting.Default;
            if (!setting.Options.Contains(value, StringComparer.Ordinal))
            {
                throw new ArgumentException($"{DisplayName}: '{value}' is not a valid value for '{setting.Label}'.");
            }

            result[setting.Key] = value;
        }

        if (values is not null)
        {
            foreach (var key in values.Keys.Where(k => Settings.All(s => s.Key != k)))
            {
                throw new ArgumentException($"{DisplayName}: unknown setting '{key}'.");
            }
        }

        return result;
    }

    protected string ToolchainRoot => Path.Combine(Paths.RuntimesRoot, Id);
    protected string WorkDirectory(BenchmarkDefinition benchmark, string key) => Path.Combine(Paths.WorkRoot, Id, benchmark.Id, key);

    protected string NewDownloadDirectory()
    {
        var dir = Path.Combine(Paths.DownloadsRoot, Guid.NewGuid().ToString("N"));
        FileSystem.CreatePrivateDirectory(dir);
        return dir;
    }

    protected void CleanupDownload(string dir)
    {
        try
        {
            FileSystem.DeleteDirectory(dir, Paths.DownloadsRoot);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    protected static IProgress<DownloadProgress> DownloadLogger(IProgress<string> log, string what) =>
        new CallbackProgress<DownloadProgress>(p => log.Report(p.TotalBytes is > 0
            ? $"Downloading {what}: {p.BytesReceived / 1048576.0:N0} / {p.TotalBytes.Value / 1048576.0:N0} MB"
            : $"Downloading {what}: {p.BytesReceived / 1048576.0:N0} MB"));

    /// <summary>Copies benchmark sources into a fresh work directory (removing an old, failed one first).</summary>
    protected void PrepareWorkDirectory(string workDir, string sourceDir, string sourceSubdir)
    {
        if (Directory.Exists(workDir))
        {
            FileSystem.DeleteDirectory(workDir, Paths.WorkRoot);
        }

        FileSystem.CreatePrivateDirectory(workDir);
        FileSystem.CopyDirectory(sourceDir, Path.Combine(workDir, sourceSubdir));
    }
}
