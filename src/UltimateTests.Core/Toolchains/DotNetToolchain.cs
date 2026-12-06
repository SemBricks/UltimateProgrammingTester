using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Toolchains;

/// <summary>
/// C# on .NET. Each channel (e.g. "10.0") gets its own private SDK folder downloaded from Microsoft's
/// official release metadata and verified with the published SHA-512 hash.
/// </summary>
public sealed partial class DotNetToolchain(AppPaths paths, SecureDownloader downloader) : ToolchainBase(paths, downloader)
{
    private static readonly Uri ReleasesIndex = new("https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json");
    private const int MinimumMajor = 6;
    private const string InstallInfoFile = "upt-install.json";

    public override string Id => "csharp";
    public override string DisplayName => "C# (.NET)";
    public override string DefaultVersion => "10.0";
    public override bool SupportsCustomVersions => false;

    public override string Notes =>
        "Each .NET channel is installed as a private SDK inside the app's data folder (downloaded from Microsoft, SHA-512 verified). " +
        "Nothing is installed system-wide. End-of-life versions are offered for comparison only.";

    public override IReadOnlyList<SettingDefinition> Settings { get; } =
    [
        new("gc", "Garbage collector", ["workstation", "server"], "workstation", "Workstation or Server GC (DOTNET_gcServer)."),
        new("gcConcurrent", "Concurrent GC", ["on", "off"], "on", "Background garbage collection (DOTNET_gcConcurrent)."),
        new("tiered", "Tiered compilation", ["on", "off"], "on", "off = every method is compiled fully optimised up-front (DOTNET_TieredCompilation)."),
        new("pgo", "Dynamic PGO", ["on", "off"], "on", "Profile-guided re-optimisation at run time (DOTNET_TieredPGO)."),
    ];

    public override void ValidateVersion(string version)
    {
        if (!ChannelRegex().IsMatch(version))
        {
            throw new ArgumentException($"'{version}' is not a .NET channel such as 10.0.");
        }
    }

    public override async Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Downloader.GetStringAsync(ReleasesIndex, ct).ConfigureAwait(false));
        var list = new List<RuntimeVersionInfo>();
        foreach (var entry in doc.RootElement.GetProperty("releases-index").EnumerateArray())
        {
            var channel = entry.GetProperty("channel-version").GetString() ?? string.Empty;
            if (!ChannelRegex().IsMatch(channel) || Major(channel) < MinimumMajor)
            {
                continue;
            }

            var phase = entry.TryGetProperty("support-phase", out var p) ? p.GetString() : null;
            var type = entry.TryGetProperty("release-type", out var t) ? t.GetString()?.ToUpperInvariant() : null;
            var sdk = entry.TryGetProperty("latest-sdk", out var s) ? s.GetString() : null;
            var label = $".NET {channel}" + (type is null ? string.Empty : $" ({type})");
            var notes = $"latest SDK {sdk}, support: {phase}" + (phase == "eol" ? " — no longer receives security fixes" : string.Empty);
            list.Add(new RuntimeVersionInfo(channel, label, notes, IsInstalled(channel)));
        }

        return list.OrderByDescending(v => Version.Parse(v.Version)).ToList();
    }

    public override IReadOnlyList<InstalledRuntime> GetInstalled()
    {
        if (!Directory.Exists(ToolchainRoot))
        {
            return [];
        }

        var list = new List<InstalledRuntime>();
        foreach (var dir in Directory.EnumerateDirectories(ToolchainRoot))
        {
            var channel = Path.GetFileName(dir);
            if (!ChannelRegex().IsMatch(channel) || !File.Exists(DotnetExe(dir)))
            {
                continue;
            }

            var info = ReadInstallInfo(dir);
            list.Add(new InstalledRuntime(channel, info is null ? $".NET {channel}" : $".NET {channel} (SDK {info.SdkVersion}, runtime {info.RuntimeVersion})"));
        }

        return list.OrderByDescending(i => Version.Parse(i.Version)).ToList();
    }

    public override async Task InstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        var download = NewDownloadDirectory();
        try
        {
            var rid = RuntimeIdentifier();
            log.Report($"Looking up the latest .NET {version} SDK for {rid}…");
            using var index = JsonDocument.Parse(await Downloader.GetStringAsync(ReleasesIndex, ct).ConfigureAwait(false));
            var channelEntry = index.RootElement.GetProperty("releases-index").EnumerateArray()
                .FirstOrDefault(e => e.GetProperty("channel-version").GetString() == version);
            if (channelEntry.ValueKind != JsonValueKind.Object)
            {
                throw new ToolchainException($".NET channel {version} was not found in Microsoft's release index.");
            }

            var releasesUri = new Uri(channelEntry.GetProperty("releases.json").GetString()!);
            using var releases = JsonDocument.Parse(await Downloader.GetStringAsync(releasesUri, ct).ConfigureAwait(false));
            var (sdkVersion, runtimeVersion, fileUrl, hash) = FindSdkFile(releases.RootElement, rid);

            var archive = Path.Combine(download, Path.GetFileName(fileUrl.AbsolutePath));
            log.Report($"Downloading .NET SDK {sdkVersion} from {fileUrl.Host}…");
            await Downloader.DownloadVerifiedAsync(fileUrl, archive, HashAlgorithmName.SHA512, hash, DownloadLogger(log, $"SDK {sdkVersion}"), ct).ConfigureAwait(false);
            log.Report("SHA-512 verified. Extracting…");

            FileSystem.CreatePrivateDirectory(ToolchainRoot);
            var staging = Path.Combine(ToolchainRoot, ".staging-" + Guid.NewGuid().ToString("N"));
            try
            {
                await ArchiveExtractor.ExtractAsync(archive, staging, ct).ConfigureAwait(false);
                if (!File.Exists(DotnetExe(staging)))
                {
                    throw new ToolchainException("The downloaded SDK archive does not contain a dotnet executable.");
                }

                var info = new InstallInfo(version, sdkVersion, runtimeVersion, hash, DateTimeOffset.UtcNow);
                File.WriteAllText(Path.Combine(staging, InstallInfoFile), JsonSerializer.Serialize(info, Json.Options));

                var target = ChannelDirectory(version);
                if (Directory.Exists(target))
                {
                    FileSystem.DeleteDirectory(target, ToolchainRoot);
                }

                Directory.Move(staging, target);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    FileSystem.DeleteDirectory(staging, ToolchainRoot);
                }
            }

            log.Report($".NET {version} installed (SDK {sdkVersion}, runtime {runtimeVersion}).");
        }
        finally
        {
            CleanupDownload(download);
            Gate.Release();
        }
    }

    public override async Task UninstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => FileSystem.DeleteDirectory(ChannelDirectory(version), ToolchainRoot), ct).ConfigureAwait(false);
            var work = Path.Combine(Paths.WorkRoot, Id);
            if (Directory.Exists(work))
            {
                FileSystem.DeleteDirectory(work, Paths.WorkRoot);
            }

            log.Report($".NET {version} removed.");
        }
        finally
        {
            Gate.Release();
        }
    }

    public override async Task<PreparedBenchmark> PrepareAsync(
        BenchmarkDefinition benchmark,
        string version,
        IReadOnlyDictionary<string, string> settings,
        IProgress<string> log,
        CancellationToken ct)
    {
        ValidateVersion(version);
        var normalized = NormalizeSettings(settings);
        var root = ChannelDirectory(version);
        var dotnet = DotnetExe(root);
        if (!File.Exists(dotnet))
        {
            throw new ToolchainException($".NET {version} is not installed.");
        }

        var info = ReadInstallInfo(root) ?? new InstallInfo(version, "unknown", "unknown", string.Empty, DateTimeOffset.MinValue);
        var (sourceDir, entry) = benchmark.GetImplementation(Id);
        if (!SafeNameRegex().IsMatch(entry))
        {
            throw new ToolchainException($"Invalid C# entry name '{entry}'.");
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Build settings never change the binary (they are runtime knobs), so the cache key is
            // source + SDK only.
            var key = FileSystem.ShortHash($"{FileSystem.HashDirectory(sourceDir)}|{version}|{info.SdkVersion}|v2");
            var work = WorkDirectory(benchmark, key);
            var output = Path.Combine(work, "out");
            var assembly = Path.Combine(output, entry + ".dll");
            var marker = Path.Combine(output, ".upt-build-ok");

            if (!File.Exists(marker) || !File.Exists(assembly))
            {
                log.Report($"Building {benchmark.Name} with .NET SDK {info.SdkVersion}…");
                PrepareWorkDirectory(work, sourceDir, "src");
                // Isolate the build from anything above the work folder and from user NuGet sources.
                File.WriteAllText(Path.Combine(work, "Directory.Build.props"), "<Project />");
                File.WriteAllText(Path.Combine(work, "Directory.Build.targets"), "<Project />");
                // MSBuild/the SDK also search parent folders for these; stub them so nothing above can take part.
                File.WriteAllText(Path.Combine(work, "Directory.Packages.props"), "<Project />");
                File.WriteAllText(Path.Combine(work, "global.json"), GlobalJson(info.SdkVersion));
                File.WriteAllText(Path.Combine(work, "NuGet.config"), IsolatedNuGetConfig);

                var spec = new ProcessSpec
                {
                    FileName = dotnet,
                    WorkingDirectory = work,
                    Arguments =
                    [
                        "build", Path.Combine(work, "src", entry + ".csproj"),
                        "-c", "Release",
                        "-o", output,
                        $"-p:TargetFramework=net{version}",
                        "-p:UseSharedCompilation=false",
                        "-nodeReuse:false",
                        "--nologo",
                        "-v:minimal",
                    ],
                    Environment = BaseEnvironment(root),
                    RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
                };
                var outcome = await ProcessRunner.RunAsync(spec, log.Report, log.Report, ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0 || !File.Exists(assembly))
                {
                    throw new ToolchainException($"dotnet build failed ({outcome.ErrorSummary}).");
                }

                File.WriteAllText(marker, key);
            }

            var environment = BaseEnvironment(root);
            environment["DOTNET_gcServer"] = normalized["gc"] == "server" ? "1" : "0";
            environment["DOTNET_gcConcurrent"] = normalized["gcConcurrent"] == "on" ? "1" : "0";
            environment["DOTNET_TieredCompilation"] = normalized["tiered"] == "on" ? "1" : "0";
            environment["DOTNET_TieredPGO"] = normalized["pgo"] == "on" ? "1" : "0";

            return new PreparedBenchmark(dotnet, ["exec", assembly], environment, work, $".NET SDK {info.SdkVersion} / runtime {info.RuntimeVersion}");
        }
        finally
        {
            Gate.Release();
        }
    }

    public override async Task<CodeListing> DisassembleAsync(
        BenchmarkDefinition benchmark,
        string version,
        IReadOnlyDictionary<string, string> settings,
        string strategy,
        IProgress<string> log,
        CancellationToken ct)
    {
        ValidateVersion(version);
        var symbol = RequireSymbol(benchmark, Id, strategy);
        if (Major(version) < 7)
        {
            return new CodeListing($"{symbol} — .NET {version}", string.Empty, "Printing JIT machine code needs .NET 7 or newer.");
        }

        var prepared = await PrepareAsync(benchmark, version, settings, log, ct).ConfigureAwait(false);
        log.Report($"Running {symbol} briefly with the JIT disassembler enabled…");
        var text = await CaptureQuickRunAsync(
            prepared,
            benchmark,
            strategy,
            [],
            new Dictionary<string, string?> { ["DOTNET_JitDisasm"] = symbol, ["DOTNET_JitDisasmSummary"] = "0", ["DOTNET_JitDisasmDiffable"] = "1" },
            ct).ConfigureAwait(false);
        // Show the optimized versions first (that is where a long run spends its time), Tier0 last.
        const string Marker = "; Assembly listing for method";
        var blocks = text.Split(Marker, StringSplitOptions.RemoveEmptyEntries)
            .Where(b => b.Trim().Length > 0)
            .Select(b => Marker + b.TrimEnd())
            .OrderBy(b => b[..Math.Min(b.Length, 300)].Contains("Tier0", StringComparison.Ordinal) ? 1 : 0)
            .ToList();
        return new CodeListing(
            $"{symbol} — x86/ARM machine code from the .NET {version} JIT",
            string.Join(Environment.NewLine + Environment.NewLine, blocks),
            "The JIT compiles a method several times: 'Tier0' is the quick first version, 'OSR'/'Tier1' are the optimized versions that " +
            "replace it while the loop is running. The optimized listing is what the long benchmark spends its time in.");
    }

    /// <summary>Pins the build to the SDK the app installed, so a global.json higher up cannot redirect it.</summary>
    internal static string GlobalJson(string sdkVersion) =>
        "{ \"sdk\": { \"version\": \"" + sdkVersion + "\", \"rollForward\": \"disable\", \"allowPrerelease\": true } }";

    private const string IsolatedNuGetConfig = """
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <packageSources>
            <clear />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
          </packageSources>
          <packageSourceMapping>
            <packageSource key="nuget.org"><package pattern="*" /></packageSource>
          </packageSourceMapping>
        </configuration>
        """;

    private Dictionary<string, string?> BaseEnvironment(string root)
    {
        var home = Path.Combine(Paths.DataRoot, "dotnet-home");
        Directory.CreateDirectory(home);
        return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOTNET_ROOT"] = root,
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
            ["DOTNET_CLI_HOME"] = home,
            ["NUGET_PACKAGES"] = Path.Combine(Paths.DataRoot, "nuget-packages"),
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
            ["MSBUILDDISABLENODEREUSE"] = "1",
        };
    }

    private static (string SdkVersion, string RuntimeVersion, Uri Url, string Hash) FindSdkFile(JsonElement root, string rid)
    {
        var latest = root.TryGetProperty("latest-release", out var lr) ? lr.GetString() : null;
        var releases = root.GetProperty("releases").EnumerateArray().ToList();
        var ordered = releases.Where(r => r.GetProperty("release-version").GetString() == latest).Concat(releases);
        var extension = OperatingSystem.IsWindows() ? ".zip" : ".tar.gz";

        foreach (var release in ordered)
        {
            if (!release.TryGetProperty("sdk", out var sdk) || sdk.ValueKind != JsonValueKind.Object ||
                !sdk.TryGetProperty("files", out var files))
            {
                continue;
            }

            // Skip previews / release candidates.
            var sdkVersion = sdk.GetProperty("version").GetString() ?? string.Empty;
            if (sdkVersion.Contains('-', StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var file in files.EnumerateArray())
            {
                var name = file.GetProperty("name").GetString() ?? string.Empty;
                if (file.GetProperty("rid").GetString() == rid &&
                    name.StartsWith("dotnet-sdk", StringComparison.Ordinal) &&
                    name.EndsWith(extension, StringComparison.Ordinal))
                {
                    var runtime = release.TryGetProperty("runtime", out var rt) && rt.ValueKind == JsonValueKind.Object
                        ? rt.GetProperty("version").GetString() ?? "unknown"
                        : "unknown";
                    var url = new Uri(file.GetProperty("url").GetString()!);
                    SecureDownloader.EnsureAllowed(url);
                    return (sdkVersion, runtime, url, file.GetProperty("hash").GetString() ?? string.Empty);
                }
            }
        }

        throw new ToolchainException($"No .NET SDK download found for {rid}.");
    }

    private static string RuntimeIdentifier()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux"
            : throw new PlatformNotSupportedException("Unsupported operating system.");
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            var other => throw new PlatformNotSupportedException($"Unsupported architecture {other}."),
        };
        return $"{os}-{arch}";
    }

    private string ChannelDirectory(string channel) => Path.Combine(ToolchainRoot, channel);

    private static string DotnetExe(string root) => Path.Combine(root, "dotnet" + Platform.ExeSuffix);

    private static int Major(string channel) => int.Parse(channel.AsSpan(0, channel.IndexOf('.')), CultureInfo.InvariantCulture);

    private static InstallInfo? ReadInstallInfo(string root)
    {
        var file = Path.Combine(root, InstallInfoFile);
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<InstallInfo>(File.ReadAllText(file), Json.Options) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record InstallInfo(string Channel, string SdkVersion, string RuntimeVersion, string Sha512, DateTimeOffset InstalledAt);

    [GeneratedRegex(@"^\d{1,2}\.\d{1,2}$")]
    private static partial Regex ChannelRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$")]
    private static partial Regex SafeNameRegex();
}
