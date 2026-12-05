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
/// Go. Each minor version (e.g. "1.24") is installed from Google's official archive (latest patch,
/// SHA-256 verified against go.dev's release list) into a private folder. Builds use CGO_ENABLED=0,
/// so no C compiler is needed on any platform.
/// </summary>
public sealed partial class GoToolchain(AppPaths paths, SecureDownloader downloader) : ToolchainBase(paths, downloader)
{
    private static readonly Uri ReleaseList = new("https://go.dev/dl/?mode=json&include=all");
    private const int OldestMinor = 18;
    private const string InstallInfoFile = "upt-install.json";

    public override string Id => "go";
    public override string DisplayName => "Go";
    public override string DefaultVersion => "1.27";
    public override bool SupportsCustomVersions => false;

    public override string Notes =>
        "Each Go version is installed as a private copy inside the app's data folder (downloaded from Google, SHA-256 verified). " +
        "Builds use CGO_ENABLED=0, so no C compiler is needed. The newest patch release of each version is used.";

    public override IReadOnlyList<SettingDefinition> Settings { get; } =
    [
        new("gc", "Garbage collector (GOGC)", ["100", "50", "200", "off"], "100", "Heap growth % before a collection; 'off' disables the GC."),
        new("optimizations", "Compiler optimizations", ["on", "off"], "on", "off = build with -gcflags=all=-N -l (no optimization, no inlining)."),
        new("cpuLevel", "CPU level (GOAMD64)", ["v1", "v3"], "v1", "v3 = allow AVX2/BMI etc. Only affects x86-64 machines."),
    ];

    public override void ValidateVersion(string version)
    {
        if (!MinorRegex().IsMatch(version))
        {
            throw new ArgumentException($"'{version}' is not a Go version such as 1.24.");
        }
    }

    public override async Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct)
    {
        var releases = await LoadReleasesAsync(ct).ConfigureAwait(false);
        return releases
            .Select(r => new RuntimeVersionInfo(r.Minor, $"Go {r.Minor}", $"latest patch {r.Patch}", IsInstalled(r.Minor)))
            .ToList();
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
            var minor = Path.GetFileName(dir);
            if (!MinorRegex().IsMatch(minor) || !File.Exists(GoExe(dir)))
            {
                continue;
            }

            var info = ReadInstallInfo(dir);
            list.Add(new InstalledRuntime(minor, info is null ? $"Go {minor}" : $"Go {info.Patch}"));
        }

        return list.OrderByDescending(i => Version.Parse(i.Version)).ToList();
    }

    public override async Task InstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            log.Report($"Looking up the latest Go {version} release…");
            var release = (await LoadReleasesAsync(ct).ConfigureAwait(false)).FirstOrDefault(r => r.Minor == version)
                ?? throw new ToolchainException($"Go {version} was not found in go.dev's release list.");
            var (os, arch) = OsArch();
            var file = release.Files.FirstOrDefault(f => f.Os == os && f.Arch == arch && f.Kind == "archive")
                ?? throw new ToolchainException($"Go {release.Patch} has no download for {os}-{arch}.");
            if (!SafeFileRegex().IsMatch(file.FileName) || !Sha256Regex().IsMatch(file.Sha256))
            {
                throw new ToolchainException("Unexpected entry in go.dev's release list.");
            }

            var target = MinorDirectory(version);
            await InstallArchiveAsync(
                new Uri($"https://dl.google.com/go/{file.FileName}"),
                HashAlgorithmName.SHA256,
                file.Sha256,
                target,
                $"Go {release.Patch}",
                root =>
                {
                    if (!File.Exists(GoExe(root)))
                    {
                        throw new ToolchainException("The downloaded Go archive does not contain bin/go.");
                    }
                },
                log,
                ct).ConfigureAwait(false);

            File.WriteAllText(
                Path.Combine(target, InstallInfoFile),
                JsonSerializer.Serialize(new InstallInfo(version, release.Patch, file.Sha256, DateTimeOffset.UtcNow), Json.Options));
            log.Report($"Go {version} installed ({release.Patch}).");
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
            await Task.Run(() => FileSystem.DeleteDirectory(MinorDirectory(version), ToolchainRoot), ct).ConfigureAwait(false);
            log.Report($"Go {version} removed.");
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
        var root = MinorDirectory(version);
        if (!File.Exists(GoExe(root)))
        {
            throw new ToolchainException($"Go {version} is not installed.");
        }

        var info = ReadInstallInfo(root);
        var (sourceDir, entry) = benchmark.GetImplementation(Id);
        if (!SafeNameRegex().IsMatch(entry))
        {
            throw new ToolchainException($"Invalid Go binary name '{entry}'.");
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var buildKey = $"{normalized["optimizations"]};{EffectiveCpuLevel(normalized)}";
            var key = FileSystem.ShortHash($"{FileSystem.HashDirectory(sourceDir)}|{version}|{info?.Patch}|{buildKey}|v1");
            var work = WorkDirectory(benchmark, key);
            var binary = Path.Combine(work, "out", entry + Platform.ExeSuffix);
            var marker = Path.Combine(work, ".upt-build-ok");

            if (!File.Exists(marker) || !File.Exists(binary))
            {
                log.Report($"Building {benchmark.Name} with Go {info?.Patch ?? version} ({buildKey})…");
                PrepareWorkDirectory(work, sourceDir, "src");
                var outcome = await ProcessRunner.RunAsync(
                    GoSpec(root, Path.Combine(work, "src"), BuildArguments(normalized, ["-o", binary]), normalized),
                    log.Report, log.Report, ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0 || !File.Exists(binary))
                {
                    throw new ToolchainException($"go build failed ({outcome.ErrorSummary}).");
                }

                File.WriteAllText(marker, key);
            }

            var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["GOGC"] = normalized["gc"],
            };
            return new PreparedBenchmark(binary, [], environment, work, $"Go {info?.Patch ?? version}");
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
        var root = MinorDirectory(version);
        var work = prepared.WorkingDirectory;
        var asmFile = Path.Combine(work, "asm.txt");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(asmFile) || ExtractGoAsm(File.ReadAllLines(asmFile), symbol) is null)
            {
                log.Report("Compiling with the assembly listing enabled (go build -gcflags=-S)…");
                var text = await CompileWithListingAsync(root, work, normalized, forceRebuild: false, ct).ConfigureAwait(false);
                if (ExtractGoAsm(text.Split('\n'), symbol) is null)
                {
                    // Go's build cache skips recompiling (and printing) an unchanged package; force it.
                    text = await CompileWithListingAsync(root, work, normalized, forceRebuild: true, ct).ConfigureAwait(false);
                }

                File.WriteAllText(asmFile, text);
            }

            var listing = ExtractGoAsm(File.ReadAllLines(asmFile), symbol);
            return new CodeListing(
                $"{symbol} — machine code from the Go {version} compiler" + (normalized["optimizations"] == "off" ? " (optimizations off)" : string.Empty),
                listing ?? $"Function '{symbol}' was not found in the compiler output.",
                "Go compiles ahead of time (no JIT). Listing is in Go's own assembler syntax (Plan 9 style: operands are source, destination).");
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<string> CompileWithListingAsync(string root, string work, IReadOnlyDictionary<string, string> settings, bool forceRebuild, CancellationToken ct)
    {
        var output = new StringBuilder();
        var target = new List<string> { "-o", Path.Combine(work, "asm-build" + Platform.ExeSuffix) };
        if (forceRebuild)
        {
            target.Insert(0, "-a");
        }

        var outcome = await ProcessRunner.RunAsync(
            GoSpec(root, Path.Combine(work, "src"), BuildArguments(settings, target, extraGcFlags: "-S"), settings),
            null,
            line =>
            {
                lock (output)
                {
                    output.AppendLine(line);
                }
            },
            ct).ConfigureAwait(false);
        if (outcome.ExitCode != 0)
        {
            throw new ToolchainException($"go build -gcflags=-S failed ({outcome.ErrorSummary}).");
        }

        return output.ToString();
    }

    /// <summary>Extracts one function from `go build -gcflags=-S` output, keeping only instruction lines.</summary>
    internal static string? ExtractGoAsm(IReadOnlyList<string> lines, string symbol)
    {
        var header = $"main.{symbol} STEXT";
        var start = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Contains(header, StringComparison.Ordinal))
            {
                start = i;
                break;
            }
        }

        if (start < 0)
        {
            return null;
        }

        var result = new List<string> { lines[start].Trim() };
        for (var i = start + 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                break; // next symbol header
            }

            // Instruction lines look like "\t0x0012 00018 (main.go:91)\tMOVQ\t(BX), DX";
            // hex-dump lines ("\t0x0000 48 8b ...") and relocation lines have no "(file:line)".
            var match = InstructionRegex().Match(line);
            if (match.Success && !NoiseRegex().IsMatch(match.Groups["ins"].Value))
            {
                result.Add($"{match.Groups["off"].Value}  {match.Groups["src"].Value,-14} {match.Groups["ins"].Value.Replace('\t', ' ')}");
            }
        }

        return string.Join(Environment.NewLine, result);
    }

    private static List<string> BuildArguments(IReadOnlyDictionary<string, string> settings, IEnumerable<string> output, string? extraGcFlags = null)
    {
        var args = new List<string> { "build", "-trimpath" };
        var gcFlags = new List<string>();
        if (settings["optimizations"] == "off")
        {
            gcFlags.AddRange(["-N", "-l"]);
        }

        if (extraGcFlags is not null)
        {
            gcFlags.Add(extraGcFlags);
        }

        if (gcFlags.Count > 0)
        {
            // "-S" must only apply to our own package; -N -l apply to everything for consistency.
            args.Add(extraGcFlags is null ? "-gcflags=all=" + string.Join(' ', gcFlags) : "-gcflags=" + string.Join(' ', gcFlags));
        }

        args.AddRange(output);
        args.Add(".");
        return args;
    }

    private ProcessSpec GoSpec(string root, string workingDirectory, List<string> args, IReadOnlyDictionary<string, string> settings)
    {
        var home = Path.Combine(Paths.DataRoot, "go-home");
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GOROOT"] = root,
            ["GOTOOLCHAIN"] = "local",
            ["GOFLAGS"] = string.Empty,
            ["GOPROXY"] = "off",
            ["GOSUMDB"] = "off",
            ["GOTELEMETRY"] = "off",
            ["GOENV"] = "off",
            ["GOWORK"] = "off",
            ["CGO_ENABLED"] = "0",
            ["GOPATH"] = Path.Combine(home, "path"),
            ["GOCACHE"] = Path.Combine(home, "cache"),
            ["GOMODCACHE"] = Path.Combine(home, "modcache"),
        };
        if (RuntimeInformation.OSArchitecture == Architecture.X64)
        {
            environment["GOAMD64"] = settings["cpuLevel"];
        }

        return new ProcessSpec
        {
            FileName = GoExe(root),
            Arguments = args,
            WorkingDirectory = workingDirectory,
            Environment = environment,
            RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
        };
    }

    private static string EffectiveCpuLevel(IReadOnlyDictionary<string, string> settings) =>
        RuntimeInformation.OSArchitecture == Architecture.X64 ? settings["cpuLevel"] : "native-arch";

    private async Task<List<GoRelease>> LoadReleasesAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Downloader.GetStringAsync(ReleaseList, ct).ConfigureAwait(false));
        var byMinor = new Dictionary<string, GoRelease>(StringComparer.Ordinal);
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (!release.TryGetProperty("stable", out var stable) || stable.ValueKind != JsonValueKind.True)
            {
                continue;
            }

            var match = ReleaseRegex().Match(release.GetProperty("version").GetString() ?? string.Empty);
            if (!match.Success || int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture) < OldestMinor)
            {
                continue;
            }

            var minor = $"1.{match.Groups["minor"].Value}";
            var patch = int.Parse(match.Groups["patch"].Success ? match.Groups["patch"].Value : "0", CultureInfo.InvariantCulture);
            if (byMinor.TryGetValue(minor, out var existing) && existing.PatchNumber >= patch)
            {
                continue;
            }

            var files = release.GetProperty("files").EnumerateArray().Select(f => new GoFile(
                f.GetProperty("filename").GetString() ?? string.Empty,
                f.GetProperty("os").GetString() ?? string.Empty,
                f.GetProperty("arch").GetString() ?? string.Empty,
                f.GetProperty("kind").GetString() ?? string.Empty,
                f.GetProperty("sha256").GetString() ?? string.Empty)).ToList();
            byMinor[minor] = new GoRelease(minor, match.Value[2..], patch, files);
        }

        return byMinor.Values.OrderByDescending(r => Version.Parse(r.Minor)).ToList();
    }

    private static (string Os, string Arch) OsArch()
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "darwin"
            : throw new PlatformNotSupportedException("Unsupported operating system.");
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            var other => throw new PlatformNotSupportedException($"Unsupported architecture {other}."),
        };
        return (os, arch);
    }

    private string MinorDirectory(string minor) => Path.Combine(ToolchainRoot, minor);

    private static string GoExe(string root) => Path.Combine(root, "bin", "go" + Platform.ExeSuffix);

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

    private sealed record GoFile(string FileName, string Os, string Arch, string Kind, string Sha256);

    private sealed record GoRelease(string Minor, string Patch, int PatchNumber, List<GoFile> Files);

    private sealed record InstallInfo(string Minor, string Patch, string Sha256, DateTimeOffset InstalledAt);

    [GeneratedRegex(@"^1\.\d{1,3}$")]
    private static partial Regex MinorRegex();

    [GeneratedRegex(@"^go1\.(?<minor>\d{1,3})(\.(?<patch>\d{1,3}))?$")]
    private static partial Regex ReleaseRegex();

    [GeneratedRegex(@"^go1\.\d{1,3}(\.\d{1,3})?\.[a-z0-9]+-[a-z0-9]+\.(zip|tar\.gz)$")]
    private static partial Regex SafeFileRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,64}$")]
    private static partial Regex SafeNameRegex();

    [GeneratedRegex(@"^\s+(?<off>0x[0-9a-f]{4,})\s+\d+\s+(?<src>\([^)]*\))\s+(?<ins>\S.*)$")]
    private static partial Regex InstructionRegex();

    // GC / debug metadata pseudo-instructions that carry no machine code.
    [GeneratedRegex(@"^(FUNCDATA|PCDATA)\b")]
    private static partial Regex NoiseRegex();
}
