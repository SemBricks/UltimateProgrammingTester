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
/// Python (CPython). Every minor version is installed as a private, relocatable build from
/// astral-sh/python-build-standalone (the builds uv uses), verified against the SHA-256 digest GitHub
/// publishes for each release asset. "3.14t" style versions are the free-threaded builds (no GIL).
/// Programs run with <c>-I</c> (isolated mode: PYTHON* variables, user site-packages and the current
/// directory are ignored), so nothing on the machine can change or inject code into a run.
/// </summary>
public sealed partial class PythonToolchain(AppPaths paths, SecureDownloader downloader) : ToolchainBase(paths, downloader)
{
    private const string Repository = "astral-sh/python-build-standalone";
    private const string InstallInfoFile = "upt-install.json";
    private const int OldestMinor = 10;
    private static readonly TimeSpan ReleaseCacheLifetime = TimeSpan.FromMinutes(30);
    private static readonly SemaphoreSlim ReleaseCacheGate = new(1, 1);
    private static (DateTimeOffset At, List<PythonBuild> Builds)? s_cache;

    public override string Id => "python";
    public override string DisplayName => "Python";
    public override string DefaultVersion => "3.15";
    public override bool SupportsCustomVersions => false;

    public override string Notes =>
        "CPython builds from python-build-standalone (the builds uv uses), installed privately and SHA-256 verified. " +
        "Versions ending in “t” are free-threaded builds without the GIL, so threads can really run in parallel. " +
        "Python is interpreted and much slower than compiled languages — use small workloads.";

    public override IReadOnlyList<SettingDefinition> Settings { get; } =
    [
        new("optimize", "Optimize flag (-O)", ["off", "on"], "off",
            "on = run with -O (removes assert statements and __debug__ blocks). CPython has no optimizing compiler, so the effect is usually tiny."),
    ];

    public override void ValidateVersion(string version)
    {
        if (!VersionRegex().IsMatch(version))
        {
            throw new ArgumentException($"'{version}' is not a Python version such as 3.14 or 3.14t (free-threaded).");
        }
    }

    public override async Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct)
    {
        var builds = await LoadBuildsAsync(ct).ConfigureAwait(false);
        return builds.Select(b => new RuntimeVersionInfo(
                b.VersionId,
                b.FreeThreaded ? $"Python {b.Minor} (no GIL)" : $"Python {b.Minor}",
                $"CPython {b.FullVersion} ({(b.FreeThreaded ? "free-threaded build" : "standard build with GIL")}), build {b.Tag}",
                IsInstalled(b.VersionId)))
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
            var version = Path.GetFileName(dir);
            if (!VersionRegex().IsMatch(version) || PythonExe(dir) is null)
            {
                continue;
            }

            var info = ReadInstallInfo(dir);
            list.Add(new InstalledRuntime(version, info is null ? $"Python {version}" : $"CPython {info.FullVersion}{(version.EndsWith('t') ? " (no GIL)" : string.Empty)}"));
        }

        return list.OrderByDescending(i => SortKey(i.Version)).ToList();
    }

    public override async Task InstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            log.Report($"Looking up Python {version} on GitHub…");
            var build = (await LoadBuildsAsync(ct).ConfigureAwait(false)).FirstOrDefault(b => b.VersionId == version)
                ?? throw new ToolchainException($"Python {version} is not available for this platform in the latest python-build-standalone release.");

            var target = VersionDirectory(version);
            await InstallArchiveAsync(
                build.Url,
                HashAlgorithmName.SHA256,
                build.Sha256,
                target,
                $"CPython {build.FullVersion}{(build.FreeThreaded ? " (free-threaded)" : string.Empty)}",
                root =>
                {
                    if (PythonExe(root) is null)
                    {
                        throw new ToolchainException("The downloaded Python archive does not contain a python executable.");
                    }
                },
                log,
                ct).ConfigureAwait(false);

            File.WriteAllText(
                Path.Combine(target, InstallInfoFile),
                JsonSerializer.Serialize(new InstallInfo(version, build.FullVersion, build.Tag, build.Sha256, DateTimeOffset.UtcNow), Json.Options));
            log.Report($"Python {version} installed (CPython {build.FullVersion}).");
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
            await Task.Run(() => FileSystem.DeleteDirectory(VersionDirectory(version), ToolchainRoot), ct).ConfigureAwait(false);
            log.Report($"Python {version} removed.");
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
        var root = VersionDirectory(version);
        var python = PythonExe(root) ?? throw new ToolchainException($"Python {version} is not installed.");
        var info = ReadInstallInfo(root);
        var (sourceDir, entry) = benchmark.GetImplementation(Id);
        if (!SafeNameRegex().IsMatch(entry))
        {
            throw new ToolchainException($"Invalid Python script name '{entry}'.");
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = FileSystem.ShortHash($"{FileSystem.HashDirectory(sourceDir)}|{version}|{info?.FullVersion}|v1");
            var work = WorkDirectory(benchmark, key);
            var src = Path.Combine(work, "src");
            var script = Path.Combine(src, entry + ".py");
            var marker = Path.Combine(work, ".upt-build-ok");
            if (!File.Exists(marker) || !File.Exists(script))
            {
                log.Report($"Checking {benchmark.Name} with CPython {info?.FullVersion ?? version}…");
                PrepareWorkDirectory(work, sourceDir, "src");
                if (!File.Exists(script))
                {
                    throw new ToolchainException($"The benchmark has no {entry}.py.");
                }

                // Python has no separate build: the "compile" step is a full syntax check of every file.
                var files = Directory.EnumerateFiles(src, "*.py", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
                var spec = Spec(python, ["-I", "-B", "-c", SyntaxCheckScript, .. files], work);
                var output = new StringBuilder();
                var outcome = await ProcessRunner.RunAsync(
                    spec,
                    line => { lock (output) { output.AppendLine(line); } log.Report(line); },
                    line => { lock (output) { output.AppendLine(line); } log.Report(line); },
                    ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0)
                {
                    throw new ToolchainException("Python syntax check failed:" + Environment.NewLine + output.ToString().Trim());
                }

                File.WriteAllText(marker, key);
            }

            var arguments = new List<string> { "-I", "-X", "utf8", "-B" };
            if (normalized["optimize"] == "on")
            {
                arguments.Add("-O");
            }

            arguments.Add(script);
            return new PreparedBenchmark(python, arguments, new Dictionary<string, string?>(), work,
                $"CPython {info?.FullVersion ?? version}{(version.EndsWith('t') ? " (free-threaded)" : string.Empty)}");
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
        var src = Path.Combine(prepared.WorkingDirectory, "src");

        // Find the module that defines the function (custom tests keep user code in user.py).
        var definition = new Regex($@"^\s*def\s+{Regex.Escape(symbol)}\s*\(", RegexOptions.Multiline);
        var module = Directory.EnumerateFiles(src, "*.py", SearchOption.AllDirectories)
            .Where(f => Path.GetDirectoryName(f) == src)
            .FirstOrDefault(f => definition.IsMatch(File.ReadAllText(f)))
            ?? throw new ToolchainException($"No Python file defines {symbol}().");
        var moduleName = Path.GetFileNameWithoutExtension(module);
        if (!SafeNameRegex().IsMatch(moduleName))
        {
            throw new ToolchainException($"Invalid Python module name '{moduleName}'.");
        }

        log.Report($"Printing the CPython bytecode of {symbol}…");
        var spec = Spec(prepared.FileName, ["-I", "-B", "-c", DisassembleScript, src, moduleName, symbol], prepared.WorkingDirectory);
        var output = new StringBuilder();
        var outcome = await ProcessRunner.RunAsync(spec, line => { lock (output) { output.AppendLine(line); } }, null, ct).ConfigureAwait(false);
        if (outcome.ExitCode != 0)
        {
            throw new ToolchainException($"Could not disassemble {symbol} ({outcome.ErrorSummary}).");
        }

        return new CodeListing(
            $"{symbol} — CPython bytecode ({prepared.ToolchainDescription})",
            output.ToString().TrimEnd(),
            "CPython runs this bytecode in its interpreter loop: every instruction is dispatched one by one, which is why Python is " +
            "so much slower than compiled languages. Since 3.11 the interpreter specializes hot instructions (e.g. BINARY_OP → " +
            "BINARY_OP_ADD_INT); the experimental JIT of 3.13+ is not shown here.");
    }

    private const string SyntaxCheckScript =
        "import os, sys\n" +
        "bad = 0\n" +
        "for f in sys.argv[1:]:\n" +
        "    try:\n" +
        "        with open(f, encoding='utf-8') as h:\n" +
        "            compile(h.read(), f, 'exec')\n" +
        "    except SyntaxError as e:\n" +
        "        bad += 1\n" +
        "        print(f'{os.path.basename(e.filename or f)}:{e.lineno}:{e.offset or 0}: error: {e.msg}')\n" +
        "        if e.text: print('    ' + e.text.rstrip())\n" +
        "sys.exit(1 if bad else 0)\n";

    private const string DisassembleScript =
        "import sys, dis, importlib\n" +
        "sys.path.insert(0, sys.argv[1])\n" +
        "m = importlib.import_module(sys.argv[2])\n" +
        "dis.dis(getattr(m, sys.argv[3]))\n";

    private ProcessSpec Spec(string python, List<string> args, string workingDirectory) => new()
    {
        FileName = python,
        Arguments = args,
        WorkingDirectory = workingDirectory,
        RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
    };

    private async Task<List<PythonBuild>> LoadBuildsAsync(CancellationToken ct)
    {
        await ReleaseCacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (s_cache is { } cache && DateTimeOffset.UtcNow - cache.At < ReleaseCacheLifetime)
            {
                return cache.Builds;
            }

            var triple = Triple();
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(await Downloader.GetStringAsync(new Uri($"https://api.github.com/repos/{Repository}/releases/latest"), ct).ConfigureAwait(false));
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
            {
                throw new ToolchainException("GitHub's API limit for anonymous requests (60 per hour) was reached. Please try again later.", ex);
            }

            using (doc)
            {
                var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? string.Empty;
                var byVersion = new Dictionary<string, PythonBuild>(StringComparer.Ordinal);
                foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? string.Empty;
                    var match = AssetRegex().Match(name);
                    if (!match.Success || match.Groups["triple"].Value != triple)
                    {
                        continue;
                    }

                    var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
                    if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !Sha256Regex().IsMatch(digest[7..]))
                    {
                        continue; // never offer something we cannot verify
                    }

                    var minor = $"{match.Groups["major"].Value}.{match.Groups["minor"].Value}";
                    if (int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture) < OldestMinor || match.Groups["major"].Value != "3")
                    {
                        continue;
                    }

                    var freeThreaded = match.Groups["ft"].Success;
                    var url = new Uri(asset.GetProperty("browser_download_url").GetString()!);
                    SecureDownloader.EnsureAllowed(url);
                    var build = new PythonBuild(
                        freeThreaded ? minor + "t" : minor, minor, match.Groups["full"].Value, freeThreaded, tag, url, digest[7..]);
                    byVersion[build.VersionId] = build;
                }

                var builds = byVersion.Values.OrderByDescending(b => SortKey(b.VersionId)).ToList();
                s_cache = (DateTimeOffset.UtcNow, builds);
                return builds;
            }
        }
        finally
        {
            ReleaseCacheGate.Release();
        }
    }

    /// <summary>Newest minor first; the standard build before the free-threaded build of the same minor.</summary>
    private static (int Minor, int Standard) SortKey(string versionId)
    {
        var t = versionId.EndsWith('t');
        var minor = int.Parse(versionId.TrimEnd('t').Split('.')[1], CultureInfo.InvariantCulture);
        return (minor, t ? 0 : 1);
    }

    private static string Triple() => (RuntimeInformation.OSArchitecture, OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS()) switch
    {
        (Architecture.X64, true, _, _) => "x86_64-pc-windows-msvc",
        (Architecture.Arm64, true, _, _) => "aarch64-pc-windows-msvc",
        (Architecture.X64, _, true, _) => "x86_64-unknown-linux-gnu",
        (Architecture.Arm64, _, true, _) => "aarch64-unknown-linux-gnu",
        (Architecture.X64, _, _, true) => "x86_64-apple-darwin",
        (Architecture.Arm64, _, _, true) => "aarch64-apple-darwin",
        _ => throw new PlatformNotSupportedException("Python builds are not available for this platform."),
    };

    private string VersionDirectory(string version) => Path.Combine(ToolchainRoot, version);

    private static string? PythonExe(string root)
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["python.exe"]
            : ["bin/python3", "bin/python"];
        return candidates.Select(c => Path.Combine(root, c)).FirstOrDefault(File.Exists);
    }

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

    private sealed record PythonBuild(string VersionId, string Minor, string FullVersion, bool FreeThreaded, string Tag, Uri Url, string Sha256);

    private sealed record InstallInfo(string VersionId, string FullVersion, string Tag, string Sha256, DateTimeOffset InstalledAt);

    [GeneratedRegex(@"^3\.\d{1,2}t?$")]
    internal static partial Regex VersionRegex();

    // e.g. cpython-3.14.10+20261201-x86_64-pc-windows-msvc-freethreaded-install_only.tar.gz (stable releases only)
    [GeneratedRegex(@"^cpython-(?<full>(?<major>\d+)\.(?<minor>\d+)\.\d+)\+\d{8}-(?<triple>[a-z0-9_-]+?)(?<ft>-freethreaded)?-install_only\.tar\.gz$")]
    private static partial Regex AssetRegex();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex SafeNameRegex();
}
