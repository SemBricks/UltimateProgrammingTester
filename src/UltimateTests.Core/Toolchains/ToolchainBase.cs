using System.Security.Cryptography;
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
        "JAVA_", "_JAVA_", "JDK_JAVA_", "JAVA_HOME", "CLASSPATH",
        "GO", "CGO_",
        "NODE_", "NPM_",
        "PYTHON", "VIRTUAL_ENV", "CONDA_",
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

    public abstract Task<CodeListing> DisassembleAsync(
        BenchmarkDefinition benchmark,
        string version,
        IReadOnlyDictionary<string, string> settings,
        string strategy,
        IProgress<string> log,
        CancellationToken ct);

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

    /// <summary>Folder that holds this toolchain's installs (overridable so languages can share compilers).</summary>
    protected virtual string ToolchainRoot => Path.Combine(Paths.RuntimesRoot, Id);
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

    /// <summary>
    /// Downloads an archive, verifies its hash, extracts it and moves it to <paramref name="targetDirectory"/>
    /// (inside this toolchain's root). A single top-level folder in the archive (e.g. "go/" or "jdk-21/")
    /// is flattened. <paramref name="validate"/> receives the extracted root and should throw if it is unusable.
    /// </summary>
    protected async Task InstallArchiveAsync(
        Uri url,
        HashAlgorithmName hashAlgorithm,
        string expectedHash,
        string targetDirectory,
        string what,
        Action<string> validate,
        IProgress<string> log,
        CancellationToken ct)
    {
        if (!FileSystem.IsStrictlyUnder(targetDirectory, ToolchainRoot))
        {
            throw new InvalidOperationException("Install target must be inside the toolchain folder.");
        }

        var fileName = Path.GetFileName(url.AbsolutePath);
        if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolchainException($"Unexpected archive type: {fileName}");
        }

        var download = NewDownloadDirectory();
        FileSystem.CreatePrivateDirectory(ToolchainRoot);
        var staging = Path.Combine(ToolchainRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            var archive = Path.Combine(download, fileName);
            log.Report($"Downloading {what} from {url.Host}…");
            await Downloader.DownloadVerifiedAsync(url, archive, hashAlgorithm, expectedHash, DownloadLogger(log, what), ct).ConfigureAwait(false);
            log.Report($"{hashAlgorithm.Name} verified. Extracting…");
            await ArchiveExtractor.ExtractAsync(archive, staging, ct).ConfigureAwait(false);

            var root = staging;
            var entries = Directory.GetFileSystemEntries(staging);
            if (entries.Length == 1 && Directory.Exists(entries[0]))
            {
                root = entries[0];
            }

            validate(root);
            if (Directory.Exists(targetDirectory))
            {
                FileSystem.DeleteDirectory(targetDirectory, ToolchainRoot);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetDirectory)!);
            Directory.Move(root, targetDirectory);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                FileSystem.DeleteDirectory(staging, ToolchainRoot);
            }

            CleanupDownload(download);
        }
    }

    /// <summary>Runs a prepared benchmark briefly and returns its non-protocol stdout lines (e.g. JIT output).</summary>
    protected static async Task<string> CaptureQuickRunAsync(
        PreparedBenchmark prepared,
        BenchmarkDefinition benchmark,
        string strategy,
        IEnumerable<string> extraArguments,
        IReadOnlyDictionary<string, string?> extraEnvironment,
        CancellationToken ct)
    {
        var environment = new Dictionary<string, string?>(prepared.Environment, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in extraEnvironment)
        {
            environment[key] = value;
        }

        var output = new System.Text.StringBuilder();
        var spec = new ProcessSpec
        {
            FileName = prepared.FileName,
            Arguments = [.. extraArguments, .. prepared.Arguments, .. benchmark.QuickRunArguments(strategy)],
            WorkingDirectory = prepared.WorkingDirectory,
            Environment = environment,
            RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
        };
        var outcome = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (line != "READY" && !line.StartsWith("PROGRESS ", StringComparison.Ordinal) && !line.StartsWith("RESULT ", StringComparison.Ordinal))
                {
                    lock (output)
                    {
                        output.AppendLine(line);
                    }
                }
            },
            null,
            ct).ConfigureAwait(false);
        if (outcome.ExitCode != 0)
        {
            throw new ToolchainException($"Quick run failed ({outcome.ErrorSummary}).");
        }

        return output.ToString();
    }

    protected static string RequireSymbol(BenchmarkDefinition benchmark, string languageId, string strategy)
    {
        var symbol = benchmark.GetSymbol(languageId, strategy)
            ?? throw new ToolchainException($"Benchmark '{benchmark.Name}' declares no {languageId} function for strategy '{strategy}'.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(symbol, "^[A-Za-z_][A-Za-z0-9_]{0,127}$"))
        {
            throw new ToolchainException($"Invalid symbol name '{symbol}'.");
        }

        return symbol;
    }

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
