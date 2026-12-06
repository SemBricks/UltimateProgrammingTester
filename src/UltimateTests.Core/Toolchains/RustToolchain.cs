using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Toolchains;

/// <summary>
/// Rust via a private rustup installation inside the app's data folder (RUSTUP_HOME / CARGO_HOME),
/// so it never touches a system-wide Rust install. rustup-init is SHA-256 verified; rustup itself
/// verifies every toolchain component it downloads.
/// On Windows the GNU host toolchain is used because it ships its own linker (no Visual Studio needed).
/// </summary>
public sealed partial class RustToolchain(AppPaths paths, SecureDownloader downloader) : ToolchainBase(paths, downloader)
{
    private const int OldestOfferedMinor = 70;
    private static readonly Uri StableManifest = new("https://static.rust-lang.org/dist/channel-rust-stable.toml");

    public override string Id => "rust";
    public override string DisplayName => "Rust";
    public override string DefaultVersion => "stable";
    public override bool SupportsCustomVersions => true;

    public override string Notes =>
        "Toolchains are installed with a private copy of rustup inside the app's data folder (nothing system-wide). " +
        (OperatingSystem.IsWindows()
            ? "Windows uses the GNU toolchain, which brings its own linker."
            : "Linux/macOS need a system C linker ('cc', e.g. package build-essential or gcc).") +
        " Custom versions: stable, beta, nightly, 1.85, 1.85.1, nightly-2025-06-01 …";

    public override IReadOnlyList<SettingDefinition> Settings { get; } =
    [
        new("opt", "Optimisation level", ["3", "2", "1", "0", "s", "z"], "3", "cargo opt-level of the release profile."),
        new("lto", "Link-time optimisation", ["off", "thin", "fat"], "off", "Cross-crate link-time optimisation."),
        new("codegenUnits", "Codegen units", ["16", "1"], "16", "1 = slower build, sometimes faster code."),
        new("targetCpu", "Target CPU", ["generic", "native"], "generic", "native = use every instruction set extension of this CPU."),
        new("trackAllocations", "Track allocations", ["on", "off"], "on", "Counts every memory allocation so reports can show allocated memory and leaks. It costs a little speed in allocation-heavy tests (binary trees with the heap strategy: Rust and C++ about 13–17% faster when off, C practically no difference; other tests: no measurable difference). Turn it off for maximum speed; the allocation and leak figures are then not available for that run."),
    ];

    private string RustupHome => Path.Combine(ToolchainRoot, "rustup");
    private string CargoHome => Path.Combine(ToolchainRoot, "cargo");
    private string CargoBin => Path.Combine(CargoHome, "bin");
    private string RustupExe => Path.Combine(CargoBin, "rustup" + Platform.ExeSuffix);

    public override void ValidateVersion(string version)
    {
        if (!VersionRegex().IsMatch(version))
        {
            throw new ArgumentException($"'{version}' is not a Rust toolchain version (use stable, beta, nightly, 1.85, 1.85.1 or nightly-YYYY-MM-DD).");
        }
    }

    public override async Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct)
    {
        var manifest = await Downloader.GetStringAsync(StableManifest, ct).ConfigureAwait(false);
        var match = StableVersionRegex().Match(manifest);
        var list = new List<RuntimeVersionInfo>
        {
            Info("stable", match.Success ? $"stable (currently {match.Groups[1].Value})" : "stable", "latest stable release, updated every 6 weeks"),
            Info("beta", "beta", "next stable release"),
            Info("nightly", "nightly", "bleeding edge, may break"),
        };

        if (match.Success)
        {
            var latestMinor = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            for (var minor = latestMinor; minor >= OldestOfferedMinor; minor--)
            {
                var v = $"1.{minor}";
                list.Add(Info(v, $"Rust {v}", "latest patch release of this version"));
            }
        }

        foreach (var installed in GetInstalled().Where(i => list.All(l => l.Version != i.Version)))
        {
            list.Add(new RuntimeVersionInfo(installed.Version, installed.Version, "installed custom version", true));
        }

        return list;

        RuntimeVersionInfo Info(string version, string label, string notes) => new(version, label, notes, IsInstalled(version));
    }

    public override IReadOnlyList<InstalledRuntime> GetInstalled()
    {
        var host = TryHostTriple();
        var dir = Path.Combine(RustupHome, "toolchains");
        if (host is null || !Directory.Exists(dir))
        {
            return [];
        }

        var suffix = "-" + host;
        return Directory.EnumerateDirectories(dir)
            .Select(Path.GetFileName)
            .Where(n => n is not null && n.EndsWith(suffix, StringComparison.Ordinal))
            .Select(n => n![..^suffix.Length])
            .Where(v => VersionRegex().IsMatch(v))
            .Select(v => new InstalledRuntime(v, $"Rust {v} ({host})"))
            .OrderBy(i => i.Version, StringComparer.Ordinal)
            .ToList();
    }

    public override async Task InstallAsync(string version, IProgress<string> log, CancellationToken ct)
    {
        ValidateVersion(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRustupAsync(log, ct).ConfigureAwait(false);
            var toolchain = FullToolchainName(version);
            log.Report($"Installing Rust toolchain {toolchain} (rustup verifies every component)…");
            var outcome = await ProcessRunner.RunAsync(
                RustupSpec(["toolchain", "install", toolchain, "--profile", "minimal", "--no-self-update"]),
                log.Report, log.Report, ct).ConfigureAwait(false);
            if (outcome.ExitCode != 0)
            {
                throw new ToolchainException($"rustup could not install {toolchain} ({outcome.ErrorSummary}).");
            }

            log.Report($"Rust {version} installed.");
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
            if (!File.Exists(RustupExe))
            {
                return;
            }

            var toolchain = FullToolchainName(version);
            var outcome = await ProcessRunner.RunAsync(RustupSpec(["toolchain", "uninstall", toolchain]), log.Report, log.Report, ct).ConfigureAwait(false);
            if (outcome.ExitCode != 0)
            {
                throw new ToolchainException($"rustup could not remove {toolchain} ({outcome.ErrorSummary}).");
            }

            log.Report($"Rust {version} removed.");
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
        if (!IsInstalled(version))
        {
            throw new ToolchainException($"Rust {version} is not installed.");
        }

        if (!OperatingSystem.IsWindows() && Platform.FindOnPath("cc") is null)
        {
            throw new ToolchainException(
                "Rust needs a C linker ('cc') on Linux/macOS. Install it once, e.g. 'sudo apt install build-essential', " +
                "'sudo dnf install gcc' or 'xcode-select --install', then try again.");
        }

        var (sourceDir, entry) = benchmark.GetImplementation(Id);
        if (!SafeNameRegex().IsMatch(entry))
        {
            throw new ToolchainException($"Invalid Rust binary name '{entry}'.");
        }

        var toolchain = FullToolchainName(version);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rustc = await ProcessRunner.CaptureAsync(Spec(Path.Combine(CargoBin, "rustc" + Platform.ExeSuffix), ["--version"], toolchain), ct).ConfigureAwait(false)
                ?? throw new ToolchainException($"rustc for {toolchain} does not start. Try reinstalling Rust {version}.");

            var settingsKey = string.Join(";", normalized.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
            var key = FileSystem.ShortHash($"{FileSystem.HashDirectory(sourceDir)}|{toolchain}|{rustc}|{settingsKey}|v1");
            var work = WorkDirectory(benchmark, key);
            var target = Path.Combine(work, "target");
            var binary = Path.Combine(target, "release", entry + Platform.ExeSuffix);
            var marker = Path.Combine(work, ".upt-build-ok");

            if (!File.Exists(marker) || !File.Exists(binary))
            {
                log.Report($"Building {benchmark.Name} with {rustc} ({settingsKey})…");
                PrepareWorkDirectory(work, sourceDir, "src");

                var spec = CargoSpec(
                    ["build", "--release", "--offline", "--color", "never", "--manifest-path", Path.Combine(work, "src", "Cargo.toml")],
                    toolchain, normalized, target);

                GuardCargoConfig(log);
                var outcome = await ProcessRunner.RunAsync(spec, log.Report, log.Report, ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0 || !File.Exists(binary))
                {
                    throw new ToolchainException($"cargo build failed ({outcome.ErrorSummary}).");
                }

                File.WriteAllText(marker, key);
            }

            return new PreparedBenchmark(binary, [], new Dictionary<string, string?>(), work, rustc);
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
        var toolchain = FullToolchainName(version);
        var work = prepared.WorkingDirectory;
        var target = Path.Combine(work, "asm-target");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Cargo's output layout differs between versions, and LLVM may split the code over several
            // files (one per codegen unit), so search every .s file below the target folder.
            List<string> AsmFiles() => Directory.Exists(target) ? Directory.EnumerateFiles(target, "*.s", SearchOption.AllDirectories).ToList() : [];
            if (AsmFiles().Count == 0)
            {
                log.Report("Compiling to assembly (cargo rustc --emit asm)…");
                var args = new List<string>
                {
                    "rustc", "--release", "--offline", "--color", "never", "--bin", Path.GetFileNameWithoutExtension(prepared.FileName),
                    "--manifest-path", Path.Combine(work, "src", "Cargo.toml"), "--", "--emit", "asm",
                };
                if (RuntimeInformation.OSArchitecture == Architecture.X64)
                {
                    args.AddRange(["-C", "llvm-args=-x86-asm-syntax=intel"]);
                }

                GuardCargoConfig(log);
                var outcome = await ProcessRunner.RunAsync(CargoSpec(args, toolchain, normalized, target), log.Report, log.Report, ct).ConfigureAwait(false);
                if (outcome.ExitCode != 0)
                {
                    throw new ToolchainException($"cargo rustc --emit asm failed ({outcome.ErrorSummary}).");
                }
            }

            var listing = AsmFiles()
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Select(file => ExtractAsmFunction(File.ReadAllLines(file), symbol))
                .FirstOrDefault(l => l is not null);
            return new CodeListing(
                $"{symbol} — machine code from rustc/LLVM ({normalized["opt"] switch { "0" => "no optimization", var o => "opt-level " + o }})",
                listing ?? $"Function '{symbol}' was not found in the assembly output (it may have been inlined).",
                "This is exactly the machine code that runs: Rust compiles ahead of time, there is no JIT.");
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Extracts one function from an LLVM .s file and drops assembler directives.</summary>
    internal static string? ExtractAsmFunction(IReadOnlyList<string> lines, string symbol) => AsmListing.ExtractFunction(lines, symbol);

    /// <summary>
    /// Cargo merges <c>.cargo/config.toml</c> from its working folder and every parent folder, up to the drive root,
    /// and that cannot be switched off. A config file there can run any program during a build (rustc-wrapper, linker).
    /// Files outside the user's own home folder (e.g. <c>C:\.cargo</c>, which any user on the PC can create) are refused;
    /// the user's own file is allowed but reported, because it changes how the benchmark is built.
    /// </summary>
    private void GuardCargoConfig(IProgress<string> log)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var (file, foreign) in FindCargoConfigs(ToolchainRoot, CargoHome, home))
        {
            if (foreign)
            {
                throw new ToolchainException(
                    $"Found a Cargo configuration file at {file}. Cargo would apply it to every Rust build, and it can make Cargo run other programs. " +
                    "Because it is outside your own user folder, someone else may have placed it there. Remove it (or ask your administrator), then try again.");
            }

            log.Report($"Note: your own Cargo configuration {file} also applies to this build and may change the results.");
        }
    }

    /// <summary>Cargo config files Cargo would load for <paramref name="workingDirectory"/>, flagged when outside <paramref name="userHome"/>.</summary>
    internal static IEnumerable<(string File, bool Foreign)> FindCargoConfigs(string workingDirectory, string cargoHome, string userHome)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var homePrefix = string.IsNullOrEmpty(userHome) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userHome)) + Path.DirectorySeparatorChar;
        var privateHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cargoHome));
        for (var dir = new DirectoryInfo(Path.GetFullPath(workingDirectory)); dir is not null; dir = dir.Parent)
        {
            var cargoDir = Path.Combine(dir.FullName, ".cargo");
            if (string.Equals(Path.TrimEndingDirectorySeparator(cargoDir), privateHome, comparison))
            {
                continue;
            }

            foreach (var name in new[] { "config.toml", "config" })
            {
                var file = Path.Combine(cargoDir, name);
                if (File.Exists(file))
                {
                    var insideHome = homePrefix is not null && (dir.FullName + Path.DirectorySeparatorChar).StartsWith(homePrefix, comparison);
                    yield return (file, !insideHome);
                }
            }
        }
    }

    private ProcessSpec CargoSpec(List<string> args, string toolchain, IReadOnlyDictionary<string, string> normalized, string target)
    {
        var spec = Spec(Path.Combine(CargoBin, "cargo" + Platform.ExeSuffix), args, toolchain);
        spec.Environment["CARGO_TARGET_DIR"] = target;
        spec.Environment["CARGO_INCREMENTAL"] = "0";
        spec.Environment["CARGO_PROFILE_RELEASE_OPT_LEVEL"] = normalized["opt"];
        spec.Environment["CARGO_PROFILE_RELEASE_LTO"] = normalized["lto"] == "off" ? "false" : normalized["lto"];
        spec.Environment["CARGO_PROFILE_RELEASE_CODEGEN_UNITS"] = normalized["codegenUnits"];
        // RUSTFLAGS: target CPU and the cfg that compiles the counting allocator out entirely (zero overhead).
        var rustFlags = new List<string>();
        if (normalized["targetCpu"] == "native")
        {
            rustFlags.Add("-C target-cpu=native");
        }

        if (normalized["trackAllocations"] == "off")
        {
            rustFlags.Add("--cfg upt_no_alloc_tracking");
        }

        if (rustFlags.Count > 0)
        {
            spec.Environment["RUSTFLAGS"] = string.Join(' ', rustFlags);
        }

        return spec;
    }

    private async Task EnsureRustupAsync(IProgress<string> log, CancellationToken ct)
    {
        if (File.Exists(RustupExe))
        {
            return;
        }

        var initTriple = RustupInitTriple();
        var fileName = "rustup-init" + Platform.ExeSuffix;
        var url = new Uri($"https://static.rust-lang.org/rustup/dist/{initTriple}/{fileName}");
        var download = NewDownloadDirectory();
        try
        {
            log.Report("Downloading rustup (the official Rust installer)…");
            var shaText = await Downloader.GetStringAsync(new Uri(url + ".sha256"), ct).ConfigureAwait(false);
            var expected = shaText.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (!Sha256Regex().IsMatch(expected))
            {
                throw new ToolchainException("Could not read the published SHA-256 of rustup-init.");
            }

            var installer = Path.Combine(download, fileName);
            await Downloader.DownloadVerifiedAsync(url, installer, HashAlgorithmName.SHA256, expected, DownloadLogger(log, "rustup-init"), ct).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(installer, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            log.Report("SHA-256 verified. Setting up private rustup…");
            FileSystem.CreatePrivateDirectory(ToolchainRoot);
            var spec = Spec(installer,
            [
                "-y", "--no-modify-path", "--profile", "minimal",
                "--default-toolchain", "none", "--default-host", HostTriple(),
            ], toolchain: null);
            spec.Environment["RUSTUP_INIT_SKIP_PATH_CHECK"] = "yes";
            var outcome = await ProcessRunner.RunAsync(spec, log.Report, log.Report, ct).ConfigureAwait(false);
            if (outcome.ExitCode != 0 || !File.Exists(RustupExe))
            {
                throw new ToolchainException($"rustup-init failed ({outcome.ErrorSummary}).");
            }
        }
        finally
        {
            CleanupDownload(download);
        }
    }

    private ProcessSpec RustupSpec(List<string> args) => Spec(RustupExe, args, toolchain: null);

    private ProcessSpec Spec(string fileName, List<string> args, string? toolchain)
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["RUSTUP_HOME"] = RustupHome,
            ["CARGO_HOME"] = CargoHome,
            ["RUSTUP_AUTO_INSTALL"] = "0",
            ["RUSTUP_UPDATE_ROOT"] = "https://static.rust-lang.org/rustup",
            ["RUSTUP_DIST_SERVER"] = "https://static.rust-lang.org",
            ["PATH"] = CargoBin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
        };
        if (toolchain is not null)
        {
            environment["RUSTUP_TOOLCHAIN"] = toolchain;
        }

        return new ProcessSpec
        {
            FileName = fileName,
            Arguments = args,
            WorkingDirectory = ToolchainRoot,
            Environment = environment,
            RemoveEnvironmentPrefixes = SanitizedEnvironmentPrefixes,
        };
    }

    private static string FullToolchainName(string version) => $"{version}-{HostTriple()}";

    private static string HostTriple() =>
        TryHostTriple() ?? throw new PlatformNotSupportedException($"Rust is not supported on {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}.");

    private static string? TryHostTriple() => (RuntimeInformation.OSArchitecture, OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS()) switch
    {
        (Architecture.X64, true, _, _) => "x86_64-pc-windows-gnu",
        (Architecture.Arm64, true, _, _) => "aarch64-pc-windows-msvc",
        (Architecture.X64, _, true, _) => "x86_64-unknown-linux-gnu",
        (Architecture.Arm64, _, true, _) => "aarch64-unknown-linux-gnu",
        (Architecture.X64, _, _, true) => "x86_64-apple-darwin",
        (Architecture.Arm64, _, _, true) => "aarch64-apple-darwin",
        _ => null,
    };

    // rustup-init itself is a standalone executable; on Windows the MSVC build is the official one.
    private static string RustupInitTriple() => OperatingSystem.IsWindows()
        ? (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64-pc-windows-msvc" : "x86_64-pc-windows-msvc")
        : HostTriple();

    [GeneratedRegex(@"^(stable|beta|nightly|1\.\d{1,3}(\.\d{1,3})?)(-\d{4}-\d{2}-\d{2})?$")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\[pkg\.rustc\]\s*\r?\nversion\s*=\s*""(1\.(\d+)\.\d+)")]
    private static partial Regex StableVersionRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,64}$")]
    private static partial Regex SafeNameRegex();
}
