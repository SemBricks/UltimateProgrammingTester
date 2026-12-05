using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Toolchains;

/// <summary>
/// Shared logic for C and C++ (ahead-of-time compiled with GCC or Clang). Both languages use the
/// same compiler installs in runtimes/native.
/// <list type="bullet">
/// <item>Windows: self-contained MinGW-w64 compilers downloaded from GitHub releases — Clang from
/// mstorsjo/llvm-mingw, GCC from brechtsanders/winlibs_mingw — verified against the SHA-256 digest
/// GitHub publishes for every release asset. No Visual Studio needed.</item>
/// <item>Linux/macOS: the system's gcc/clang from PATH (version ids "system-gcc" / "system-clang").</item>
/// </list>
/// </summary>
public abstract partial class NativeToolchainBase(AppPaths paths, SecureDownloader downloader) : ToolchainBase(paths, downloader)
{
    /// <summary>
    /// Default compiler on Windows when nothing is installed yet. Pinned (not "latest") so a configuration keeps
    /// meaning the same compiler; GitHub keeps old releases downloadable. The newest installed Clang wins if present.
    /// </summary>
    public const string WindowsFallbackDefault = "clang-23.1.7";

    private const int MaxMajorVersionsPerCompiler = 4;
    private const string InstallInfoFile = "upt-install.json";
    private static readonly TimeSpan ReleaseCacheLifetime = TimeSpan.FromMinutes(30);

    // C and C++ share installs, so installs/uninstalls are serialised across both toolchains.
    private static readonly SemaphoreSlim SharedInstallGate = new(1, 1);
    private static readonly SemaphoreSlim ReleaseCacheGate = new(1, 1);
    private static List<NativeRelease>? s_releaseCache;
    private static DateTime s_releaseCacheTime;

    /// <summary>True for C++ (g++/clang++), false for C (gcc/clang).</summary>
    protected abstract bool IsCpp { get; }

    private static readonly string[] CExtensions = [".c"];
    private static readonly string[] CppExtensions = [".cpp", ".cc", ".cxx"];

    /// <summary>Language standard options; the first one is the default.</summary>
    protected abstract IReadOnlyList<string> Standards { get; }

    /// <summary>Text for <see cref="IToolchain.Notes"/> that names the language.</summary>
    protected abstract string LanguageNoun { get; }

    protected override string ToolchainRoot => Path.Combine(Paths.RuntimesRoot, "native");

    public override bool SupportsCustomVersions => false;

    public override string DefaultVersion =>
        OperatingSystem.IsWindows()
            ? GetInstalled().Select(i => i.Version).Where(v => v.StartsWith("clang-", StringComparison.Ordinal))
                .OrderByDescending(ParseVersion).FirstOrDefault() ?? WindowsFallbackDefault
            : "system-gcc";

    public override string Notes => OperatingSystem.IsWindows()
        ? $"{LanguageNoun} is compiled ahead of time with GCC or Clang. On Windows the compilers are self-contained MinGW-w64 " +
          "builds downloaded into the app's data folder (Clang: llvm-mingw, GCC: WinLibs), verified against the SHA-256 GitHub publishes. " +
          "No Visual Studio needed. C and C++ share the same compiler installs."
        : $"{LanguageNoun} is compiled ahead of time with the system's GCC or Clang. Install them once, e.g. " +
          "'sudo apt install build-essential clang' (Debian/Ubuntu), 'sudo dnf install gcc gcc-c++ clang' (Fedora) " +
          "or 'xcode-select --install' (macOS).";

    public override IReadOnlyList<SettingDefinition> Settings =>
    [
        new("opt", "Optimisation level", ["O3", "O2", "O1", "O0", "Os"], "O3", "Compiler optimisation flag (-O3 … -O0, -Os = optimise for size)."),
        new("targetCpu", "Target CPU", ["generic", "native"], "generic", "native = -march=native: use every instruction set extension of this CPU."),
        new("lto", "Link-time optimisation", ["off", "on"], "off", "on = -flto: optimise across the whole program at link time."),
        new("std", "Language standard", Standards, Standards[0], IsCpp ? "C++ language standard (-std=…)." : "C language standard (-std=…)."),
        new("trackAllocations", "Track allocations", ["on", "off"], "on", "Counts every memory allocation so reports can show allocated memory and leaks. It costs a little speed in allocation-heavy tests (binary trees with the heap strategy: Rust and C++ about 13–17% faster when off, C practically no difference; other tests: no measurable difference). Turn it off for maximum speed; the allocation and leak figures are then not available for that run."),
    ];

    public override void ValidateVersion(string version)
    {
        if (!VersionIdRegex().IsMatch(version))
        {
            throw new ArgumentException($"'{version}' is not a compiler version such as clang-23.1.7, gcc-16.2.0, system-gcc or system-clang.");
        }
    }

    public override async Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct)
    {
        var installed = GetInstalled();
        if (!OperatingSystem.IsWindows())
        {
            return
            [
                SystemInfo("system-gcc", "GCC (system)"),
                SystemInfo("system-clang", "Clang (system)"),
            ];
        }

        var releases = await LoadReleasesAsync(ct).ConfigureAwait(false);
        var list = releases
            .Select(r => new RuntimeVersionInfo(r.VersionId, r.Label, r.Notes, IsInstalled(r.VersionId)))
            .ToList();
        foreach (var item in installed.Where(i => list.All(l => l.Version != i.Version)))
        {
            list.Add(new RuntimeVersionInfo(item.Version, item.Description, "installed", true));
        }

        return list;

        RuntimeVersionInfo SystemInfo(string id, string label)
        {
            var found = installed.FirstOrDefault(i => i.Version == id);
            return found is null
                ? new RuntimeVersionInfo(id, label, "not found on PATH — install it with your package manager", false)
                : new RuntimeVersionInfo(id, label, found.Description, true);
        }
    }

    public override IReadOnlyList<InstalledRuntime> GetInstalled()
    {
        if (!OperatingSystem.IsWindows())
        {
            var list = new List<InstalledRuntime>();
            foreach (var id in new[] { "system-gcc", "system-clang" })
            {
                if (SystemCompiler(id) is { } path)
                {
                    list.Add(new InstalledRuntime(id, $"{Path.GetFileName(path)} at {path}"));
                }
            }

            return list;
        }

        if (!Directory.Exists(ToolchainRoot))
        {
            return [];
        }

        var installed = new List<InstalledRuntime>();
        foreach (var dir in Directory.EnumerateDirectories(ToolchainRoot))
        {
            var id = Path.GetFileName(dir);
            if (!VersionIdRegex().IsMatch(id) || id.StartsWith("system-", StringComparison.Ordinal) || !File.Exists(CompilerPath(id)))
            {
                continue;
            }

            var info = ReadInstallInfo(dir);
            installed.Add(new InstalledRuntime(id, info is null ? id : $"{info.Label} ({info.Package} {info.Tag})"));
        }

        return installed.OrderByDescending(i => ParseVersion(i.Version)).ToList();
    }

    public override async Task InstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        if (!OperatingSystem.IsWindows())
        {
            if (IsInstalled(version))
            {
                log.Report($"{version} is provided by the system and already available.");
                return;
            }

            throw new ToolchainException(
                $"{version} uses the system compiler, which the app cannot install for you. Install it once, e.g. " +
                "'sudo apt install build-essential clang' (Debian/Ubuntu), 'sudo dnf install gcc gcc-c++ clang' (Fedora) or " +
                "'xcode-select --install' (macOS), then refresh this list.");
        }

        if (version.StartsWith("system-", StringComparison.Ordinal))
        {
            throw new ToolchainException("System compilers are only used on Linux/macOS. On Windows choose a clang-… or gcc-… version.");
        }

        await SharedInstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsInstalled(version))
            {
                log.Report($"{version} is already installed (shared by C and C++).");
                return;
            }

            log.Report($"Looking up {version} on GitHub…");
            var releases = await LoadReleasesAsync(ct).ConfigureAwait(false);
            var release = releases.FirstOrDefault(r => r.VersionId == version)
                ?? throw new ToolchainException($"{version} was not found in the published releases.");

            var target = Path.Combine(ToolchainRoot, version);
            var compiler = Path.GetFileName(CompilerPath(version));
            await InstallArchiveAsync(
                release.Url,
                HashAlgorithmName.SHA256,
                release.Sha256,
                target,
                $"{release.Label} ({release.Size / 1048576.0:N0} MB)",
                root =>
                {
                    if (!File.Exists(Path.Combine(root, "bin", compiler)))
                    {
                        throw new ToolchainException($"The downloaded archive does not contain bin/{compiler}.");
                    }
                },
                log,
                ct).ConfigureAwait(false);

            var info = new InstallInfo(version, release.Label, release.Package, release.Tag, release.Sha256, DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(target, InstallInfoFile), JsonSerializer.Serialize(info, Json.Options));
            log.Report($"{release.Label} installed (shared by C and C++).");
        }
        finally
        {
            SharedInstallGate.Release();
        }
    }

    public override async Task UninstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        if (!OperatingSystem.IsWindows() || version.StartsWith("system-", StringComparison.Ordinal))
        {
            throw new ToolchainException("System compilers are managed by your operating system's package manager, not by this app.");
        }

        await SharedInstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = Path.Combine(ToolchainRoot, version);
            await Task.Run(() => FileSystem.DeleteDirectory(dir, ToolchainRoot), ct).ConfigureAwait(false);
            log.Report($"{version} removed (for both C and C++).");
        }
        finally
        {
            SharedInstallGate.Release();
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
        var (sourceDir, entry, mainFile) = Implementation(benchmark);
        var compiler = RequireCompiler(version);

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var compilerVersion = await CompilerVersionAsync(compiler, ct).ConfigureAwait(false);
            var key = BuildKey(sourceDir, version, compilerVersion, normalized);
            var work = WorkDirectory(benchmark, key);
            var output = Path.Combine(work, "out", entry + Platform.ExeSuffix);
            var marker = Path.Combine(work, ".upt-build-ok");

            if (!File.Exists(marker) || !File.Exists(output))
            {
                log.Report($"Compiling {benchmark.Name} with {compilerVersion} ({SettingsText(normalized)})…");
                PrepareWorkDirectory(work, sourceDir, "src");
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                var args = CompileFlags(normalized, forAssembly: false);
                // Compile every translation unit of the implementation (custom tests keep the user's code in its own file).
                var sources = Directory.EnumerateFiles(Path.Combine(work, "src"), "*", SearchOption.TopDirectoryOnly)
                    .Where(f => (IsCpp ? CppExtensions : CExtensions).Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .Order(StringComparer.Ordinal)
                    .ToList();
                if (sources.Count == 0)
                {
                    throw new ToolchainException($"No {LanguageNoun} source files found.");
                }

                args.Add("-o");
                args.Add(output);
                args.AddRange(sources);
                if (OperatingSystem.IsWindows())
                {
                    args.Add("-lpsapi");
                }

                var outcome = await ProcessRunner.RunAsync(CompilerSpec(compiler, args, work), log.Report, log.Report, ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0 || !File.Exists(output))
                {
                    throw new ToolchainException($"Compilation failed ({outcome.ErrorSummary}).");
                }

                File.WriteAllText(marker, key);
            }

            return new PreparedBenchmark(output, [], new Dictionary<string, string?>(), work, compilerVersion);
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
        var (_, entry, mainFile) = Implementation(benchmark);
        var compiler = RequireCompiler(version);
        var work = prepared.WorkingDirectory;
        var asmFile = Path.Combine(work, "asm", entry + ".s");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(asmFile))
            {
                log.Report("Compiling to assembly (-S)…");
                Directory.CreateDirectory(Path.GetDirectoryName(asmFile)!);
                var args = CompileFlags(normalized, forAssembly: true);
                args.AddRange(["-S", "-fno-asynchronous-unwind-tables", "-o", asmFile, Path.Combine(work, "src", mainFile)]);
                if (RuntimeInformation.OSArchitecture == Architecture.X64)
                {
                    args.Add("-masm=intel");
                }

                var outcome = await ProcessRunner.RunAsync(CompilerSpec(compiler, args, work), log.Report, log.Report, ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0 || !File.Exists(asmFile))
                {
                    throw new ToolchainException($"Compiling to assembly failed ({outcome.ErrorSummary}).");
                }
            }

            var listing = AsmListing.ExtractFunction(await File.ReadAllLinesAsync(asmFile, ct).ConfigureAwait(false), symbol);
            return new CodeListing(
                $"{symbol} — machine code from {prepared.ToolchainDescription} (-{normalized["opt"]})",
                listing ?? $"Function '{symbol}' was not found in the assembly output (it may have been inlined).",
                $"{LanguageNoun} is compiled ahead of time: this is exactly the machine code that runs, there is no JIT." +
                (normalized["lto"] == "on" ? " Shown without link-time optimisation (LTO only happens when linking the final program)." : string.Empty));
        }
        finally
        {
            Gate.Release();
        }
    }

    // ------------------------------------------------------------------ helpers

    private List<string> CompileFlags(IReadOnlyDictionary<string, string> normalized, bool forAssembly)
    {
        var args = new List<string> { $"-std={normalized["std"]}", "-" + normalized["opt"], "-pthread" };
        if (normalized["trackAllocations"] == "off")
        {
            // Compiles the allocation-counting wrappers out entirely (zero overhead).
            args.Add("-DUPT_NO_ALLOC_TRACKING");
        }

        if (normalized["targetCpu"] == "native")
        {
            args.Add("-march=native");
        }

        if (!forAssembly && normalized["lto"] == "on")
        {
            args.Add("-flto");
        }

        if (!forAssembly && OperatingSystem.IsWindows())
        {
            // Self-contained executable: no MinGW runtime DLLs needed on PATH when the benchmark runs.
            args.Add("-static");
        }

        return args;
    }

    private ProcessSpec CompilerSpec(string compiler, List<string> args, string workDirectory)
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            // Variables that silently change what GCC/Clang compile or link.
            ["CPATH"] = null,
            ["C_INCLUDE_PATH"] = null,
            ["CPLUS_INCLUDE_PATH"] = null,
            ["OBJC_INCLUDE_PATH"] = null,
            ["LIBRARY_PATH"] = null,
            ["GCC_EXEC_PREFIX"] = null,
            ["COMPILER_PATH"] = null,
            ["CCC_OVERRIDE_OPTIONS"] = null,
            ["CL"] = null,
            ["_CL_"] = null,
        };
        if (OperatingSystem.IsWindows())
        {
            // The compiler finds its own assembler/linker next to it.
            environment["PATH"] = Path.GetDirectoryName(compiler) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        }

        return new ProcessSpec
        {
            FileName = compiler,
            Arguments = args,
            WorkingDirectory = workDirectory,
            Environment = environment,
            RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
        };
    }

    private (string SourceDir, string Entry, string MainFile) Implementation(BenchmarkDefinition benchmark)
    {
        var (sourceDir, entry) = benchmark.GetImplementation(Id);
        var mainFile = benchmark.Implementations[Id].MainFile;
        if (!SafeNameRegex().IsMatch(entry) || mainFile is null || !SafeFileRegex().IsMatch(mainFile))
        {
            throw new ToolchainException($"Invalid {DisplayName} entry or main file in benchmark '{benchmark.Id}'.");
        }

        return (sourceDir, entry, mainFile);
    }

    private string RequireCompiler(string version)
    {
        var compiler = OperatingSystem.IsWindows() ? CompilerPath(version) : SystemCompiler(version);
        if (compiler is null || !File.Exists(compiler))
        {
            throw new ToolchainException(OperatingSystem.IsWindows()
                ? $"{version} is not installed."
                : $"{version}: no {(IsCpp ? "C++" : "C")} compiler found on PATH. Install it with your package manager (e.g. 'sudo apt install build-essential clang').");
        }

        return compiler;
    }

    /// <summary>Compiler executable inside a Windows install folder.</summary>
    private string CompilerPath(string version)
    {
        var family = version.StartsWith("gcc-", StringComparison.Ordinal) ? "gcc" : "clang";
        var exe = (family, IsCpp) switch
        {
            ("gcc", false) => "gcc",
            ("gcc", true) => "g++",
            (_, false) => "clang",
            _ => "clang++",
        };
        return Path.Combine(ToolchainRoot, version, "bin", exe + Platform.ExeSuffix);
    }

    private string? SystemCompiler(string version) => version switch
    {
        "system-gcc" => Platform.FindOnPath(IsCpp ? "g++" : "gcc"),
        "system-clang" => Platform.FindOnPath(IsCpp ? "clang++" : "clang"),
        _ => null,
    };

    private async Task<string> CompilerVersionAsync(string compiler, CancellationToken ct)
    {
        var spec = CompilerSpec(compiler, ["--version"], Path.GetDirectoryName(compiler)!);
        var output = await ProcessRunner.CaptureAsync(spec, ct).ConfigureAwait(false)
            ?? throw new ToolchainException($"{Path.GetFileName(compiler)} does not start. Try reinstalling it.");
        return output.Split('\n')[0].Trim();
    }

    private static string BuildKey(string sourceDir, string version, string compilerVersion, IReadOnlyDictionary<string, string> settings) =>
        FileSystem.ShortHash($"{FileSystem.HashDirectory(sourceDir)}|{version}|{compilerVersion}|{SettingsText(settings)}|v1");

    private static string SettingsText(IReadOnlyDictionary<string, string> settings) =>
        string.Join(";", settings.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));

    internal static Version ParseVersion(string versionId)
    {
        var match = Regex.Match(versionId, @"(\d+)\.(\d+)\.(\d+)$");
        return match.Success
            ? new Version(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture))
            : new Version(0, 0);
    }

    private static InstallInfo? ReadInstallInfo(string dir)
    {
        var file = Path.Combine(dir, InstallInfoFile);
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<InstallInfo>(File.ReadAllText(file), Json.Options) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ GitHub releases

    private async Task<List<NativeRelease>> LoadReleasesAsync(CancellationToken ct)
    {
        await ReleaseCacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (s_releaseCache is not null && DateTime.UtcNow - s_releaseCacheTime < ReleaseCacheLifetime)
            {
                return s_releaseCache;
            }

            var releases = new List<NativeRelease>();
            releases.AddRange(await LoadClangAsync(ct).ConfigureAwait(false));
            if (RuntimeInformation.OSArchitecture == Architecture.X64)
            {
                releases.AddRange(await LoadGccAsync(ct).ConfigureAwait(false));
            }

            s_releaseCache = releases;
            s_releaseCacheTime = DateTime.UtcNow;
            return releases;
        }
        finally
        {
            ReleaseCacheGate.Release();
        }
    }

    private async Task<List<NativeRelease>> LoadClangAsync(CancellationToken ct)
    {
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        var result = new List<NativeRelease>();
        using var doc = await GitHubAsync("mstorsjo/llvm-mingw", 1, ct).ConfigureAwait(false);
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.GetProperty("prerelease").GetBoolean() || release.GetProperty("draft").GetBoolean())
            {
                continue;
            }

            var name = release.GetProperty("name").GetString() ?? string.Empty;
            var tag = release.GetProperty("tag_name").GetString() ?? string.Empty;
            var llvm = LlvmVersionRegex().Match(name);
            if (!llvm.Success)
            {
                continue;
            }

            var versionId = "clang-" + llvm.Groups[1].Value;
            var major = llvm.Groups[1].Value.Split('.')[0];
            if (result.Any(r => r.VersionId == versionId || r.VersionId.StartsWith($"clang-{major}.", StringComparison.Ordinal)))
            {
                continue; // newest release of each LLVM major only
            }

            if (FindAsset(release, $"llvm-mingw-{tag}-ucrt-{arch}.zip") is { } asset)
            {
                result.Add(new NativeRelease(versionId, $"Clang {llvm.Groups[1].Value}", "llvm-mingw", tag, asset.Url, asset.Sha256, asset.Size,
                    $"LLVM/Clang + MinGW-w64 (llvm-mingw {tag}), ~{asset.Size / 1048576} MB download"));
            }

            if (result.Count >= MaxMajorVersionsPerCompiler)
            {
                break;
            }
        }

        return result;
    }

    private async Task<List<NativeRelease>> LoadGccAsync(CancellationToken ct)
    {
        var result = new List<NativeRelease>();
        for (var page = 1; page <= 3 && result.Count < MaxMajorVersionsPerCompiler; page++)
        {
            using var doc = await GitHubAsync("brechtsanders/winlibs_mingw", page, ct).ConfigureAwait(false);
            if (doc.RootElement.GetArrayLength() == 0)
            {
                break;
            }

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.GetProperty("prerelease").GetBoolean() || release.GetProperty("draft").GetBoolean())
                {
                    continue;
                }

                var tag = release.GetProperty("tag_name").GetString() ?? string.Empty;
                foreach (var asset in release.GetProperty("assets").EnumerateArray())
                {
                    var assetName = asset.GetProperty("name").GetString() ?? string.Empty;
                    var match = WinLibsAssetRegex().Match(assetName);
                    if (!match.Success)
                    {
                        continue;
                    }

                    var gcc = match.Groups[1].Value;
                    var major = gcc.Split('.')[0];
                    if (result.Any(r => r.VersionId.StartsWith($"gcc-{major}.", StringComparison.Ordinal)))
                    {
                        break; // newest release of each GCC major only
                    }

                    if (FindAsset(release, assetName) is { } found)
                    {
                        result.Add(new NativeRelease($"gcc-{gcc}", $"GCC {gcc}", "WinLibs", tag, found.Url, found.Sha256, found.Size,
                            $"GCC + MinGW-w64 {match.Groups[2].Value} UCRT (WinLibs {tag}), ~{found.Size / 1048576} MB download"));
                    }

                    break;
                }

                if (result.Count >= MaxMajorVersionsPerCompiler)
                {
                    break;
                }
            }
        }

        return result;
    }

    private async Task<JsonDocument> GitHubAsync(string repository, int page, CancellationToken ct)
    {
        var uri = new Uri($"https://api.github.com/repos/{repository}/releases?per_page=100&page={page}");
        try
        {
            return JsonDocument.Parse(await Downloader.GetStringAsync(uri, ct).ConfigureAwait(false));
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            throw new ToolchainException("GitHub's API limit for anonymous requests (60 per hour) was reached. Please try again later.", ex);
        }
    }

    /// <summary>Finds an asset by exact name; refuses assets without a published SHA-256 digest.</summary>
    private static (Uri Url, string Sha256, long Size)? FindAsset(JsonElement release, string name)
    {
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name)
            {
                continue;
            }

            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !Sha256Regex().IsMatch(digest[7..]))
            {
                return null;
            }

            var url = new Uri(asset.GetProperty("browser_download_url").GetString()!);
            SecureDownloader.EnsureAllowed(url);
            return (url, digest[7..], asset.GetProperty("size").GetInt64());
        }

        return null;
    }

    private sealed record NativeRelease(string VersionId, string Label, string Package, string Tag, Uri Url, string Sha256, long Size, string Notes);

    private sealed record InstallInfo(string VersionId, string Label, string Package, string Tag, string Sha256, DateTimeOffset InstalledAt);

    [GeneratedRegex(@"^((clang|gcc)-\d{1,3}\.\d{1,3}\.\d{1,3}|system-(gcc|clang))$")]
    internal static partial Regex VersionIdRegex();

    [GeneratedRegex(@"with LLVM (\d+\.\d+\.\d+)")]
    private static partial Regex LlvmVersionRegex();

    [GeneratedRegex(@"^winlibs-x86_64-posix-seh-gcc-(\d+\.\d+\.\d+)-mingw-w64ucrt-([\d.]+)-r\d+\.zip$")]
    private static partial Regex WinLibsAssetRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,64}$")]
    private static partial Regex SafeNameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,64}\.(c|cc|cpp|cxx)$")]
    private static partial Regex SafeFileRegex();
}

/// <summary>C, compiled ahead of time with GCC or Clang.</summary>
public sealed class CToolchain(AppPaths paths, SecureDownloader downloader) : NativeToolchainBase(paths, downloader)
{
    public override string Id => "c";
    public override string DisplayName => "C";
    protected override bool IsCpp => false;
    protected override IReadOnlyList<string> Standards { get; } = ["c17", "c11", "c23"];
    protected override string LanguageNoun => "C";
}

/// <summary>C++, compiled ahead of time with GCC (g++) or Clang (clang++).</summary>
public sealed class CppToolchain(AppPaths paths, SecureDownloader downloader) : NativeToolchainBase(paths, downloader)
{
    public override string Id => "cpp";
    public override string DisplayName => "C++";
    protected override bool IsCpp => true;
    protected override IReadOnlyList<string> Standards { get; } = ["c++20", "c++17", "c++23"];
    protected override string LanguageNoun => "C++";
}
