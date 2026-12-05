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
/// JavaScript on Node.js. Each major version (e.g. "24") is installed from nodejs.org's official
/// archive (latest release of that major, SHA-256 verified against SHASUMS256.txt) into a private folder.
/// No npm, no packages: the benchmark is a single dependency-free script.
/// </summary>
public sealed partial class NodeToolchain(AppPaths paths, SecureDownloader downloader) : ToolchainBase(paths, downloader)
{
    private static readonly Uri ReleaseIndex = new("https://nodejs.org/dist/index.json");
    private const int OldestMajor = 18;
    private const string InstallInfoFile = "upt-install.json";

    /// <summary>A major line without a release for this long is treated as end-of-life.</summary>
    private static readonly TimeSpan EndOfLifeAfter = TimeSpan.FromDays(150);

    public override string Id => "node";
    public override string DisplayName => "Node.js";
    public override string DefaultVersion => "26";
    public override bool SupportsCustomVersions => false;

    public override string Notes =>
        "Each Node.js version is installed as a private copy inside the app's data folder (downloaded from nodejs.org, SHA-256 verified). " +
        "Threads are worker_threads (one V8 isolate each). Inherited NODE_OPTIONS and other NODE_* variables are ignored.";

    public override IReadOnlyList<SettingDefinition> Settings { get; } =
    [
        new("jit", "JIT compilers", ["default", "no-turbofan", "interpreter"], "default",
            "default = all tiers; no-turbofan = without V8's top optimizing compiler (--no-opt); interpreter = no machine code at all (--jitless)."),
        new("maxOldSpace", "Max old-space heap", ["default", "512", "2048"], "default", "--max-old-space-size in MB."),
        new("semiSpace", "Young-generation size", ["default", "16", "64"], "default", "--max-semi-space-size in MB (larger = fewer minor GCs)."),
    ];

    public override void ValidateVersion(string version)
    {
        if (!MajorRegex().IsMatch(version))
        {
            throw new ArgumentException($"'{version}' is not a Node.js major version such as 24.");
        }
    }

    public override async Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct)
    {
        var releases = await LoadReleasesAsync(ct).ConfigureAwait(false);
        return releases.Select(r =>
        {
            var eol = DateTimeOffset.UtcNow - r.Date > EndOfLifeAfter;
            var line = r.LtsName is not null ? $", LTS “{r.LtsName}”" : eol ? string.Empty : ", current release (not LTS)";
            var notes = $"latest {r.Version}{line}" + (eol ? " — end-of-life, no longer receives security fixes" : string.Empty);
            return new RuntimeVersionInfo(r.Major, $"Node.js {r.Major}" + (r.LtsName is null ? string.Empty : " (LTS)"), notes, IsInstalled(r.Major));
        }).ToList();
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
            var major = Path.GetFileName(dir);
            if (!MajorRegex().IsMatch(major) || !File.Exists(NodeExe(dir)))
            {
                continue;
            }

            var info = ReadInstallInfo(dir);
            list.Add(new InstalledRuntime(major, info is null ? $"Node.js {major}" : $"Node.js {info.Version}"));
        }

        return list.OrderByDescending(i => int.Parse(i.Version, CultureInfo.InvariantCulture)).ToList();
    }

    public override async Task InstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            log.Report($"Looking up the latest Node.js {version} release…");
            var release = (await LoadReleasesAsync(ct).ConfigureAwait(false)).FirstOrDefault(r => r.Major == version)
                ?? throw new ToolchainException($"Node.js {version} was not found in nodejs.org's release index.");
            var fileName = $"node-{release.Version}-{PlatformSuffix()}";
            if (!SafeFileRegex().IsMatch(fileName))
            {
                throw new ToolchainException("Unexpected Node.js release name.");
            }

            var folder = $"https://nodejs.org/dist/{release.Version}/";
            var sums = await Downloader.GetStringAsync(new Uri(folder + "SHASUMS256.txt"), ct).ConfigureAwait(false);
            var hash = ParseShaSums(sums, fileName)
                ?? throw new ToolchainException($"{fileName} is not listed in SHASUMS256.txt.");

            var target = MajorDirectory(version);
            await InstallArchiveAsync(
                new Uri(folder + fileName),
                HashAlgorithmName.SHA256,
                hash,
                target,
                $"Node.js {release.Version}",
                root =>
                {
                    if (!File.Exists(NodeExe(root)))
                    {
                        throw new ToolchainException("The downloaded Node.js archive does not contain the node executable.");
                    }
                },
                log,
                ct).ConfigureAwait(false);

            File.WriteAllText(
                Path.Combine(target, InstallInfoFile),
                JsonSerializer.Serialize(new InstallInfo(version, release.Version, hash, DateTimeOffset.UtcNow), Json.Options));
            log.Report($"Node.js {version} installed ({release.Version}).");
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
            await Task.Run(() => FileSystem.DeleteDirectory(MajorDirectory(version), ToolchainRoot), ct).ConfigureAwait(false);
            log.Report($"Node.js {version} removed.");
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
        var root = MajorDirectory(version);
        var node = NodeExe(root);
        if (!File.Exists(node))
        {
            throw new ToolchainException($"Node.js {version} is not installed.");
        }

        var info = ReadInstallInfo(root);
        var (sourceDir, entry) = benchmark.GetImplementation(Id);
        if (!SafeNameRegex().IsMatch(entry))
        {
            throw new ToolchainException($"Invalid Node.js script name '{entry}'.");
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // JavaScript needs no build step; the sources are copied so the run never touches the app folder.
            var key = FileSystem.ShortHash($"{FileSystem.HashDirectory(sourceDir)}|{version}|v1");
            var work = WorkDirectory(benchmark, key);
            var script = Path.Combine(work, "src", entry + ".js");
            var marker = Path.Combine(work, ".upt-build-ok");
            if (!File.Exists(marker) || !File.Exists(script))
            {
                log.Report($"Preparing {benchmark.Name} for Node.js {info?.Version ?? version}…");
                PrepareWorkDirectory(work, sourceDir, "src");
                if (!File.Exists(script))
                {
                    throw new ToolchainException($"The benchmark has no {entry}.js.");
                }

                // JavaScript has no compiler, but `node --check` reports syntax errors (with file and line) before running.
                foreach (var file in Directory.EnumerateFiles(Path.Combine(work, "src"), "*.js", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                {
                    var check = await ProcessRunner.RunAsync(
                        new ProcessSpec
                        {
                            FileName = node,
                            Arguments = ["--check", file],
                            WorkingDirectory = Path.Combine(work, "src"),
                            RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
                        },
                        log.Report,
                        log.Report,
                        ct).ConfigureAwait(false);
                    if (check.ExitCode != 0)
                    {
                        throw new ToolchainException($"Syntax error in {Path.GetFileName(file)} ({check.ErrorSummary}).");
                    }
                }

                File.WriteAllText(marker, key);
            }

            var arguments = RuntimeFlags(normalized);
            arguments.Add("--expose-gc");
            arguments.Add(script);
            return new PreparedBenchmark(node, arguments, new Dictionary<string, string?>(), work, $"Node.js {info?.Version ?? version}");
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
        var normalized = NormalizeSettings(settings);
        var noEnvironment = new Dictionary<string, string?>();

        if (normalized["jit"] != "interpreter")
        {
            log.Report($"Running {symbol} briefly with V8's code printer enabled…");
            var text = await CaptureQuickRunAsync(
                prepared, benchmark, strategy, ["--print-opt-code", $"--print-opt-code-filter={symbol}"], noEnvironment, ct).ConfigureAwait(false);
            var listing = ExtractOptimizedCode(text.Split('\n'));
            if (listing is not null)
            {
                return new CodeListing(
                    $"{symbol} — x86/ARM machine code from V8 (Node.js {version})",
                    listing,
                    "V8 first interprets the function, then compiles hot code with its optimizing compilers while the loop runs " +
                    "(first listing = on-stack replacement of the running loop). This optimized code is where a long run spends its time.");
            }
        }

        log.Report($"Printing the Ignition bytecode of {symbol}…");
        var bytecode = await CaptureQuickRunAsync(
            prepared, benchmark, strategy, ["--print-bytecode", $"--print-bytecode-filter={symbol}"], noEnvironment, ct).ConfigureAwait(false);
        return new CodeListing(
            $"{symbol} — V8 Ignition bytecode (Node.js {version})",
            CleanBytecode(bytecode.Split('\n')),
            normalized["jit"] == "interpreter"
                ? "With the interpreter-only setting (--jitless) V8 never produces machine code: this bytecode is what runs."
                : "V8 did not optimize this function during the short sample run, so its interpreter bytecode is shown instead.");
    }

    /// <summary>Keeps the instructions of every "--- Optimized code ---" block, without addresses and metadata.</summary>
    internal static string? ExtractOptimizedCode(IReadOnlyList<string> lines)
    {
        var result = new List<string>();
        var inBlock = false;
        var inInstructions = false;
        var version = 0;
        string? compiler = null;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("--- Optimized code ---", StringComparison.Ordinal))
            {
                inBlock = true;
                inInstructions = false;
                compiler = null;
                continue;
            }

            if (!inBlock)
            {
                continue;
            }

            if (line.StartsWith("--- End code ---", StringComparison.Ordinal))
            {
                inBlock = false;
                continue;
            }

            if (line.StartsWith("compiler = ", StringComparison.Ordinal))
            {
                compiler = line["compiler = ".Length..].Trim();
            }
            else if (line.StartsWith("Instructions (", StringComparison.Ordinal))
            {
                version++;
                if (result.Count > 0)
                {
                    result.Add(string.Empty);
                }

                result.Add($"; Optimized version {version} ({compiler ?? "optimizing compiler"}), {line.Trim()}");
                inInstructions = true;
            }
            else if (inInstructions)
            {
                var match = V8InstructionRegex().Match(line);
                if (match.Success)
                {
                    result.Add($"{match.Groups["off"].Value,6}  {match.Groups["ins"].Value.TrimEnd()}");
                }
                else if (line.StartsWith("Source positions", StringComparison.Ordinal) || line.StartsWith("Inlined functions", StringComparison.Ordinal))
                {
                    inInstructions = false;
                }
            }
        }

        return version == 0 ? null : string.Join(Environment.NewLine, result);
    }

    /// <summary>
    /// Keeps the first printed copy of the function's bytecode (every worker isolate prints its own,
    /// identical copy) without addresses and raw bytes.
    /// </summary>
    internal static string CleanBytecode(IReadOnlyList<string> lines)
    {
        var result = new List<string>();
        var blocks = 0;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("[generated bytecode", StringComparison.Ordinal))
            {
                if (++blocks > 1)
                {
                    break;
                }

                result.Add(line.Trim());
                continue;
            }

            if (blocks == 0)
            {
                continue;
            }

            var match = BytecodeRegex().Match(line);
            if (match.Success)
            {
                result.Add($"{match.Groups["off"].Value,5}  {match.Groups["ins"].Value.Trim()}");
            }
            else if (line.StartsWith("Parameter count", StringComparison.Ordinal) || line.StartsWith("Register count", StringComparison.Ordinal) ||
                     line.StartsWith("Frame size", StringComparison.Ordinal) || line.StartsWith("Bytecode length", StringComparison.Ordinal))
            {
                result.Add(line.Trim());
            }
        }

        return result.Count == 0 ? "(no bytecode was printed)" : string.Join(Environment.NewLine, result);
    }

    private static List<string> RuntimeFlags(IReadOnlyDictionary<string, string> settings)
    {
        var flags = new List<string>();
        switch (settings["jit"])
        {
            case "no-turbofan":
                flags.Add("--no-opt");
                break;
            case "interpreter":
                flags.Add("--jitless");
                break;
        }

        if (settings["maxOldSpace"] != "default")
        {
            flags.Add($"--max-old-space-size={settings["maxOldSpace"]}");
        }

        if (settings["semiSpace"] != "default")
        {
            flags.Add($"--max-semi-space-size={settings["semiSpace"]}");
        }

        return flags;
    }

    internal static string? ParseShaSums(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1] == fileName && Sha256Regex().IsMatch(parts[0]))
            {
                return parts[0];
            }
        }

        return null;
    }

    private async Task<List<NodeRelease>> LoadReleasesAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Downloader.GetStringAsync(ReleaseIndex, ct).ConfigureAwait(false));
        var byMajor = new Dictionary<string, NodeRelease>(StringComparer.Ordinal);
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            var version = release.GetProperty("version").GetString() ?? string.Empty;
            var match = ReleaseRegex().Match(version);
            if (!match.Success)
            {
                continue; // pre-releases, nightlies
            }

            var majorNumber = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
            var major = match.Groups["major"].Value;
            if (majorNumber < OldestMajor || byMajor.ContainsKey(major))
            {
                continue; // index.json is newest-first: the first hit per major is its latest release
            }

            var lts = release.TryGetProperty("lts", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            var date = release.TryGetProperty("date", out var d) && DateTimeOffset.TryParse(d.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
            byMajor[major] = new NodeRelease(major, version, lts, date);
        }

        return byMajor.Values.OrderByDescending(r => int.Parse(r.Major, CultureInfo.InvariantCulture)).ToList();
    }

    private static string PlatformSuffix()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            var other => throw new PlatformNotSupportedException($"Node.js is not supported on {other}."),
        };
        if (OperatingSystem.IsWindows())
        {
            return $"win-{arch}.zip";
        }

        if (OperatingSystem.IsLinux())
        {
            return $"linux-{arch}.tar.gz";
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"darwin-{arch}.tar.gz";
        }

        throw new PlatformNotSupportedException("Unsupported operating system.");
    }

    private string MajorDirectory(string major) => Path.Combine(ToolchainRoot, major);

    private static string NodeExe(string root) =>
        OperatingSystem.IsWindows() ? Path.Combine(root, "node.exe") : Path.Combine(root, "bin", "node");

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

    private sealed record NodeRelease(string Major, string Version, string? LtsName, DateTimeOffset Date);

    private sealed record InstallInfo(string Major, string Version, string Sha256, DateTimeOffset InstalledAt);

    [GeneratedRegex(@"^\d{2,3}$")]
    private static partial Regex MajorRegex();

    [GeneratedRegex(@"^v(?<major>\d{1,3})\.\d{1,3}\.\d{1,3}$")]
    private static partial Regex ReleaseRegex();

    [GeneratedRegex(@"^node-v\d{1,3}\.\d{1,3}\.\d{1,3}-(win|linux|darwin)-(x64|arm64)\.(zip|tar\.gz)$")]
    private static partial Regex SafeFileRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,64}$")]
    private static partial Regex SafeNameRegex();

    // "00000231E970FE4C    8c  c4817b580c19         vaddsd xmm1,xmm0,[r9+r11*1]"
    [GeneratedRegex(@"^[0-9A-Fa-f]{8,16}\s+(?<off>[0-9a-f]+)\s+[0-9a-f]+\s+(?<ins>\S.*)$")]
    private static partial Regex V8InstructionRegex();

    // "  958 S> 00000083FD528170 @    0 : 23 00 00          LdaGlobal [0], [0]" (0x-prefixed on some platforms)
    [GeneratedRegex(@"(?:0x)?[0-9a-fA-F]{6,16} @\s+(?<off>\d+)\s*:\s*(?:[0-9a-f]{2}\s)+\s*(?<ins>\S.*)$")]
    private static partial Regex BytecodeRegex();
}
