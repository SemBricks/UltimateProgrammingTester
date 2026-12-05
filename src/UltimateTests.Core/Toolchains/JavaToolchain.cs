using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Toolchains;

/// <summary>
/// Java on Eclipse Temurin (OpenJDK). Each feature release (e.g. "25") gets its own private JDK folder,
/// looked up via the Adoptium API and verified against the SHA-256 checksum the API publishes.
/// </summary>
public sealed partial class JavaToolchain(AppPaths paths, SecureDownloader downloader) : ToolchainBase(paths, downloader)
{
    private static readonly Uri AvailableReleases = new("https://api.adoptium.net/v3/info/available_releases");
    private const int MinimumFeature = 11;
    private const string InstallInfoFile = "upt-install.json";

    public override string Id => "java";
    public override string DisplayName => "Java";
    public override string DefaultVersion => "25";
    public override bool SupportsCustomVersions => false;

    public override string Notes =>
        "Each Java version is installed as a private Eclipse Temurin JDK inside the app's data folder " +
        "(found via the Adoptium API, SHA-256 verified). Nothing is installed system-wide. " +
        "Non-LTS versions that have been superseded no longer receive security fixes and are offered for comparison only.";

    public override IReadOnlyList<SettingDefinition> Settings { get; } =
    [
        new("gc", "Garbage collector", ["g1", "parallel", "serial", "zgc"], "g1", "HotSpot garbage collector (-XX:+UseG1GC / ParallelGC / SerialGC / ZGC)."),
        new("jit", "JIT compiler", ["tiered", "c2-only", "interpreter"], "tiered",
            "tiered = C1 then C2 (default); c2-only = -XX:-TieredCompilation; interpreter = -Xint (no JIT at all, very slow)."),
        new("heap", "Max heap", ["default", "512m", "2g"], "default", "Maximum heap size (-Xmx)."),
    ];

    public override void ValidateVersion(string version)
    {
        if (!FeatureRegex().IsMatch(version) || int.Parse(version, CultureInfo.InvariantCulture) < MinimumFeature)
        {
            throw new ArgumentException($"'{version}' is not a Java feature release such as 21 or 25 (Java {MinimumFeature} or newer).");
        }
    }

    public override async Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Downloader.GetStringAsync(AvailableReleases, ct).ConfigureAwait(false));
        var root = doc.RootElement;
        var lts = root.GetProperty("available_lts_releases").EnumerateArray().Select(e => e.GetInt32()).ToHashSet();
        var latest = root.GetProperty("most_recent_feature_release").GetInt32();
        var latestLts = root.TryGetProperty("most_recent_lts", out var l) ? l.GetInt32() : lts.DefaultIfEmpty(0).Max();

        var list = new List<RuntimeVersionInfo>();
        foreach (var feature in root.GetProperty("available_releases").EnumerateArray().Select(e => e.GetInt32()).Where(f => f >= MinimumFeature).OrderDescending())
        {
            var version = feature.ToString(CultureInfo.InvariantCulture);
            var isLts = lts.Contains(feature);
            var label = $"Java {version}" + (isLts ? " (LTS)" : string.Empty);
            var notes = feature == latest
                ? "latest feature release"
                : isLts
                    ? feature == latestLts ? "latest long-term-support release" : "long-term-support release"
                    : "superseded non-LTS release — no longer receives security fixes";
            list.Add(new RuntimeVersionInfo(version, label, notes, IsInstalled(version)));
        }

        return list;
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
            var feature = Path.GetFileName(dir);
            if (!FeatureRegex().IsMatch(feature) || !File.Exists(JavaExe(JavaHome(dir))))
            {
                continue;
            }

            var info = ReadInstallInfo(dir);
            list.Add(new InstalledRuntime(feature, info is null ? $"Java {feature}" : $"Java {feature} (Temurin {info.Release})"));
        }

        return list.OrderByDescending(i => int.Parse(i.Version, CultureInfo.InvariantCulture)).ToList();
    }

    public override async Task InstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (os, arch) = TargetPlatform();
            log.Report($"Looking up the latest Eclipse Temurin JDK {version} for {os}-{arch}…");
            var query = new Uri(
                $"https://api.adoptium.net/v3/assets/latest/{version}/hotspot?architecture={arch}&image_type=jdk&os={os}&vendor=eclipse");
            using var doc = JsonDocument.Parse(await Downloader.GetStringAsync(query, ct).ConfigureAwait(false));
            var extension = OperatingSystem.IsWindows() ? ".zip" : ".tar.gz";
            var asset = doc.RootElement.EnumerateArray()
                .Select(a => (Asset: a, Package: a.GetProperty("binary").GetProperty("package")))
                .FirstOrDefault(a => (a.Package.GetProperty("name").GetString() ?? string.Empty).EndsWith(extension, StringComparison.OrdinalIgnoreCase));
            if (asset.Asset.ValueKind != JsonValueKind.Object)
            {
                throw new ToolchainException($"No Temurin JDK {version} download found for {os}-{arch}.");
            }

            var url = new Uri(asset.Package.GetProperty("link").GetString()!);
            SecureDownloader.EnsureAllowed(url);
            var checksum = asset.Package.GetProperty("checksum").GetString() ?? string.Empty;
            var release = asset.Asset.TryGetProperty("release_name", out var rn) ? rn.GetString() ?? version : version;

            var target = FeatureDirectory(version);
            await InstallArchiveAsync(
                url,
                HashAlgorithmName.SHA256,
                checksum,
                target,
                $"JDK {release}",
                root =>
                {
                    if (!File.Exists(JavaExe(JavaHome(root))) || !File.Exists(JavacExe(JavaHome(root))))
                    {
                        throw new ToolchainException("The downloaded archive does not contain a JDK (java + javac).");
                    }
                },
                log,
                ct).ConfigureAwait(false);

            var info = new InstallInfo(version, release, checksum, DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(target, InstallInfoFile), JsonSerializer.Serialize(info, Json.Options));
            log.Report($"Java {version} installed (Temurin {release}).");
        }
        finally
        {
            Gate.Release();
        }
    }

    public override async Task UninstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => FileSystem.DeleteDirectory(FeatureDirectory(version), ToolchainRoot), ct).ConfigureAwait(false);
            var work = Path.Combine(Paths.WorkRoot, Id);
            if (Directory.Exists(work))
            {
                FileSystem.DeleteDirectory(work, Paths.WorkRoot);
            }

            log.Report($"Java {version} removed.");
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
        var home = JavaHome(FeatureDirectory(version));
        if (!File.Exists(JavaExe(home)))
        {
            throw new ToolchainException($"Java {version} is not installed.");
        }

        var info = ReadInstallInfo(FeatureDirectory(version));
        var release = info?.Release ?? version;
        var (sourceDir, entry) = benchmark.GetImplementation(Id);
        if (!ClassNameRegex().IsMatch(entry))
        {
            throw new ToolchainException($"Invalid Java main class '{entry}'.");
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // JVM settings are run-time flags, so the compiled classes only depend on source + JDK.
            var key = FileSystem.ShortHash($"{FileSystem.HashDirectory(sourceDir)}|{version}|{release}|v1");
            var work = WorkDirectory(benchmark, key);
            var output = Path.Combine(work, "out");
            var marker = Path.Combine(output, ".upt-build-ok");
            var classFile = Path.Combine(output, entry + ".class");

            if (!File.Exists(marker) || !File.Exists(classFile))
            {
                log.Report($"Compiling {benchmark.Name} with javac (Temurin {release})…");
                PrepareWorkDirectory(work, sourceDir, "src");
                var sources = Directory.EnumerateFiles(Path.Combine(work, "src"), "*.java", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
                if (sources.Count == 0)
                {
                    throw new ToolchainException("No .java sources found.");
                }

                var spec = new ProcessSpec
                {
                    FileName = JavacExe(home),
                    WorkingDirectory = work,
                    Arguments = ["--release", version, "-encoding", "UTF-8", "-d", output, .. sources],
                    Environment = BaseEnvironment(home),
                    RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
                };
                var outcome = await ProcessRunner.RunAsync(spec, log.Report, log.Report, ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0 || !File.Exists(classFile))
                {
                    throw new ToolchainException($"javac failed ({outcome.ErrorSummary}).");
                }

                File.WriteAllText(marker, key);
            }

            List<string> arguments = [.. JvmFlags(normalized), "-cp", output, entry];
            return new PreparedBenchmark(JavaExe(home), arguments, BaseEnvironment(home), work, $"Temurin {release}");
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
        var symbol = RequireSymbol(benchmark, Id, strategy);
        var prepared = await PrepareAsync(benchmark, version, settings, log, ct).ConfigureAwait(false);
        var home = JavaHome(FeatureDirectory(version));
        var output = Path.Combine(prepared.WorkingDirectory, "out");
        // The method may live in any class (custom tests keep the user's code in UserCode), so disassemble all of them.
        var classes = Directory.EnumerateFiles(output, "*.class", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileNameWithoutExtension)
            .Where(c => c is not null && ClassNameRegex().IsMatch(c))
            .Select(c => c!)
            .Order(StringComparer.Ordinal)
            .ToList();

        log.Report($"Reading the bytecode of {symbol} with javap…");
        var javap = await ProcessRunner.CaptureAsync(
            new ProcessSpec
            {
                FileName = Path.Combine(home, "bin", "javap" + Platform.ExeSuffix),
                WorkingDirectory = prepared.WorkingDirectory,
                Arguments = ["-c", "-p", "-cp", output, .. classes],
                Environment = BaseEnvironment(home),
                RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
            },
            ct).ConfigureAwait(false) ?? throw new ToolchainException("javap failed.");

        var bytecode = ExtractJavapMethod(javap, symbol) ?? $"Method '{symbol}' was not found in the javap output.";

        // A quick run with -XX:+PrintCompilation shows when the JIT tiers compile the method.
        var compilation = string.Empty;
        if (NormalizeSettings(settings)["jit"] != "interpreter")
        {
            log.Report($"Running {symbol} briefly to record JIT compilation events…");
            var events = await CaptureQuickRunAsync(prepared, benchmark, strategy, ["-XX:+PrintCompilation"], new Dictionary<string, string?>(), ct).ConfigureAwait(false);
            var lines = events.Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => l.Contains($"::{symbol}", StringComparison.Ordinal))
                .ToList();
            compilation = lines.Count == 0
                ? "(no JIT compilation of this method was recorded during the quick run)"
                : string.Join(Environment.NewLine, lines);
        }

        var text = new StringBuilder()
            .AppendLine("// JVM bytecode (javap -c -p)")
            .AppendLine(bytecode)
            .AppendLine()
            .AppendLine("// JIT compilation events (-XX:+PrintCompilation): time-ms  id  flags  tier  method  size")
            .AppendLine(compilation.Length == 0 ? "(interpreter-only: the JIT is disabled)" : compilation)
            .ToString();

        return new CodeListing(
            $"{symbol} — JVM bytecode from javac (Java {version})",
            text.TrimEnd(),
            "Java compiles to portable bytecode; HotSpot's JIT turns it into machine code while running " +
            "(tier 1-3 = C1 quick compiles, tier 4 = fully optimized C2; '%' marks on-stack replacement of a running loop). " +
            "Showing the JIT's machine code needs the 'hsdis' disassembler plugin, which Temurin does not ship, so the bytecode is shown instead.");
    }

    /// <summary>Extracts one method (signature + Code block) from javap -c output.</summary>
    internal static string? ExtractJavapMethod(string javap, string symbol)
    {
        var lines = javap.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("  ", StringComparison.Ordinal) && !l.StartsWith("   ", StringComparison.Ordinal) &&
                                                l.Contains($" {symbol}(", StringComparison.Ordinal));
        if (start < 0)
        {
            return null;
        }

        var result = new List<string>();
        for (var i = start; i < lines.Length; i++)
        {
            if (i > start && (lines[i].Trim().Length == 0 || lines[i].Trim() == "}"))
            {
                break;
            }

            result.Add(lines[i].Length >= 2 ? lines[i][2..] : lines[i]);
        }

        return string.Join(Environment.NewLine, result);
    }

    private static List<string> JvmFlags(IReadOnlyDictionary<string, string> s)
    {
        var flags = new List<string>
        {
            s["gc"] switch
            {
                "parallel" => "-XX:+UseParallelGC",
                "serial" => "-XX:+UseSerialGC",
                "zgc" => "-XX:+UseZGC",
                _ => "-XX:+UseG1GC",
            },
        };
        switch (s["jit"])
        {
            case "c2-only":
                flags.Add("-XX:-TieredCompilation");
                break;
            case "interpreter":
                flags.Add("-Xint");
                break;
        }

        if (s["heap"] != "default")
        {
            flags.Add("-Xmx" + s["heap"]);
        }

        return flags;
    }

    private Dictionary<string, string?> BaseEnvironment(string home) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["JAVA_HOME"] = home,
    };

    private static (string Os, string Arch) TargetPlatform()
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "mac" : OperatingSystem.IsLinux() ? "linux"
            : throw new PlatformNotSupportedException("Unsupported operating system.");
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "aarch64",
            var other => throw new PlatformNotSupportedException($"Unsupported architecture {other}."),
        };
        return (os, arch);
    }

    private string FeatureDirectory(string feature) => Path.Combine(ToolchainRoot, feature);

    /// <summary>macOS JDK archives keep the actual JDK in Contents/Home.</summary>
    private static string JavaHome(string root)
    {
        var mac = Path.Combine(root, "Contents", "Home");
        return Directory.Exists(mac) ? mac : root;
    }

    private static string JavaExe(string home) => Path.Combine(home, "bin", "java" + Platform.ExeSuffix);

    private static string JavacExe(string home) => Path.Combine(home, "bin", "javac" + Platform.ExeSuffix);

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

    private sealed record InstallInfo(string Feature, string Release, string Sha256, DateTimeOffset InstalledAt);

    [GeneratedRegex(@"^\d{1,3}$")]
    private static partial Regex FeatureRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ClassNameRegex();
}
