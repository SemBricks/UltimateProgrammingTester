using System.Security;
using UltimateTests.Core;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;
using UltimateTests.Core.Running;
using UltimateTests.Core.Storage;
using UltimateTests.Core.Toolchains;
using Xunit;

namespace UltimateTests.Core.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void ParsesProgressLines()
    {
        Assert.True(ResultProtocol.TryParseProgress("PROGRESS 5 10", out var done, out var total));
        Assert.Equal(5, done);
        Assert.Equal(10, total);
        Assert.False(ResultProtocol.TryParseProgress("PROGRESS x 10", out _, out _));
        Assert.False(ResultProtocol.TryParseProgress("hello", out _, out _));
    }

    [Fact]
    public void AppliesResultPayload()
    {
        var result = new RunResult();
        ResultProtocol.Apply(
            """{"protocol":1,"runtime":".NET 10","threads":4,"operations":100,"checksum":100,"valid":true,"elapsedNs":2500000,"peakMemoryBytes":1024,"leakedBytes":-8,"allocatedBytes":64}""",
            result);
        Assert.Equal(".NET 10", result.Runtime);
        Assert.Equal(4, result.Threads);
        Assert.Equal(2.5, result.ElapsedMs);
        Assert.Equal(1024, result.PeakMemoryBytes);
        Assert.Equal(-8, result.LeakedBytes);
        Assert.True(result.Valid);
    }
}

public sealed class ValidationTests
{
    private static BenchmarkDefinition CountLoop() =>
        BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")).Single(b => b.Id == "count-loop");

    [Theory]
    [InlineData("1000000", "1000000")]
    [InlineData("1_000_000", "1000000")]
    [InlineData("1.000.000", "1000000")]
    [InlineData("1,000,000", "1000000")]
    public void AcceptsGroupedIntegers(string input, string expected) =>
        Assert.Equal(expected, CountLoop().NormalizeParameters(new Dictionary<string, string> { ["x"] = input })["x"]);

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("abc")]
    [InlineData("10000000000")]
    public void RejectsInvalidIntegers(string input) =>
        Assert.Throws<ArgumentException>(() => CountLoop().NormalizeParameters(new Dictionary<string, string> { ["x"] = input }));

    [Fact]
    public void RejectsUnknownParametersAndChoices()
    {
        Assert.Throws<ArgumentException>(() => CountLoop().NormalizeParameters(new Dictionary<string, string> { ["evil"] = "1" }));
        Assert.Throws<ArgumentException>(() => CountLoop().NormalizeParameters(new Dictionary<string, string> { ["mode"] = "fast" }));
    }

    [Theory]
    [InlineData("stable", true)]
    [InlineData("nightly-2025-06-01", true)]
    [InlineData("1.85", true)]
    [InlineData("1.85.1", true)]
    [InlineData("1.85; rm -rf /", false)]
    [InlineData("--force", false)]
    [InlineData("", false)]
    public void ValidatesRustVersions(string version, bool valid)
    {
        using var downloader = new SecureDownloader();
        var rust = new RustToolchain(new AppPaths(Path.GetTempPath(), Path.GetTempPath()), downloader);
        if (valid)
        {
            rust.ValidateVersion(version);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => rust.ValidateVersion(version));
        }
    }

    [Theory]
    [InlineData("25", true)]
    [InlineData("11", true)]
    [InlineData("8", false)]
    [InlineData("25.0.1", false)]
    [InlineData("25; calc", false)]
    [InlineData("", false)]
    public void ValidatesJavaVersions(string version, bool valid)
    {
        using var downloader = new SecureDownloader();
        var java = new JavaToolchain(new AppPaths(Path.GetTempPath(), Path.GetTempPath()), downloader);
        if (valid)
        {
            java.ValidateVersion(version);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => java.ValidateVersion(version));
        }
    }

    [Fact]
    public void ExtractsJavapMethod()
    {
        const string javap = """
            class X {
              static long countPlain(long, long, long);
                Code:
                   0: lconst_0
                   1: lreturn

              static long other();
                Code:
                   0: lconst_0
            }
            """;
        var method = JavaToolchain.ExtractJavapMethod(javap, "countPlain");
        Assert.NotNull(method);
        Assert.Contains("lreturn", method);
        Assert.DoesNotContain("other", method);
    }

    [Fact]
    public void RejectsUnknownSettings()
    {
        using var downloader = new SecureDownloader();
        var dotnet = new DotNetToolchain(new AppPaths(Path.GetTempPath(), Path.GetTempPath()), downloader);
        Assert.Equal("workstation", dotnet.NormalizeSettings(null)["gc"]);
        Assert.Throws<ArgumentException>(() => dotnet.NormalizeSettings(new Dictionary<string, string> { ["gc"] = "turbo" }));
        Assert.Throws<ArgumentException>(() => dotnet.NormalizeSettings(new Dictionary<string, string> { ["x"] = "1" }));
    }
}

public sealed class SecurityTests
{
    [Theory]
    [InlineData("http://static.rust-lang.org/x")]
    [InlineData("https://evil.example.com/x")]
    [InlineData("https://static.rust-lang.org.evil.com/x")]
    public void DownloaderRejectsNonAllowListedUrls(string url) =>
        Assert.Throws<SecurityException>(() => SecureDownloader.EnsureAllowed(new Uri(url)));

    [Fact]
    public void DownloaderAcceptsOfficialHosts()
    {
        SecureDownloader.EnsureAllowed(new Uri("https://static.rust-lang.org/rustup/dist/x/rustup-init"));
        SecureDownloader.EnsureAllowed(new Uri("https://builds.dotnet.microsoft.com/dotnet/x.zip"));
        SecureDownloader.EnsureAllowed(new Uri("https://github.com/adoptium/temurin25-binaries/releases/download/x/OpenJDK.zip"));
        SecureDownloader.EnsureAllowed(new Uri("https://github.com/astral-sh/python-build-standalone/releases/download/x/cpython.tar.gz"));
        SecureDownloader.EnsureAllowed(new Uri("https://api.github.com/repos/mstorsjo/llvm-mingw/releases?per_page=100"));
    }

    [Theory]
    [InlineData("https://github.com/someone/evil/releases/download/x/OpenJDK.zip")]
    [InlineData("https://github.com/adoptium-evil/x/releases/download/x.zip")]
    [InlineData("https://github.com/mstorsjo/llvm-mingw-fork/releases/download/x.zip")]
    [InlineData("https://api.github.com/repos/someone/evil/releases")]
    public void DownloaderOnlyAllowsKnownGitHubProjects(string url) =>
        Assert.Throws<SecurityException>(() => SecureDownloader.EnsureAllowed(new Uri(url)));

    [Fact]
    public void ArchiveLimitsRejectHugeArchives()
    {
        ArchiveExtractor.CheckZipLimits(1000, 500L * 1024 * 1024);
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.CheckZipLimits(ArchiveExtractor.MaxEntries + 1, 1));
        Assert.Throws<InvalidDataException>(() => ArchiveExtractor.CheckZipLimits(10, ArchiveExtractor.MaxUnpackedBytes + 1));

        using var limited = new LimitedReadStream(new MemoryStream(new byte[100]), 64);
        Assert.Throws<InvalidDataException>(() => limited.CopyTo(Stream.Null));
    }

    [Fact]
    public void DeleteRefusesPathsOutsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "upt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.Throws<InvalidOperationException>(() => FileSystem.DeleteDirectory(Path.Combine(root, ".."), root));
            Assert.Throws<InvalidOperationException>(() => FileSystem.DeleteDirectory(root, root));
            var inside = Path.Combine(root, "a");
            Directory.CreateDirectory(inside);
            FileSystem.DeleteDirectory(inside, root);
            Assert.False(Directory.Exists(inside));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("=cmd()", "\"'=cmd()\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("  =HYPERLINK(\"x\")", "\"'  =HYPERLINK(\"\"x\"\")\"")]
    [InlineData("|cmd", "\"'|cmd\"")]
    [InlineData("C# 10.0", "\"C# 10.0\"")]
    public void CsvNeutralisesFormulas(string input, string expected) => Assert.Equal(expected, CsvExporter.Text(input));
}

public sealed class ToolchainIsolationTests
{
    [Fact]
    public void CargoConfigOutsideHomeIsForeignInsideHomeIsNot()
    {
        var root = Path.Combine(Path.GetTempPath(), "upt-cargo-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        var cargoHome = Path.Combine(home, "data", "runtimes", "rust", ".cargo");
        var work = Path.Combine(home, "data", "runtimes", "rust");
        try
        {
            Directory.CreateDirectory(cargoHome);
            File.WriteAllText(Path.Combine(cargoHome, "config.toml"), ""); // the app's own private CARGO_HOME: ignored
            Assert.Empty(UltimateTests.Core.Toolchains.RustToolchain.FindCargoConfigs(work, cargoHome, home));

            Directory.CreateDirectory(Path.Combine(home, ".cargo"));
            File.WriteAllText(Path.Combine(home, ".cargo", "config.toml"), "");
            Directory.CreateDirectory(Path.Combine(root, ".cargo"));
            File.WriteAllText(Path.Combine(root, ".cargo", "config"), "");

            var found = UltimateTests.Core.Toolchains.RustToolchain.FindCargoConfigs(work, cargoHome, home).ToList();
            Assert.Contains(found, f => f.File == Path.Combine(home, ".cargo", "config.toml") && !f.Foreign);
            Assert.Contains(found, f => f.File == Path.Combine(root, ".cargo", "config") && f.Foreign);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DotNetGlobalJsonPinsTheInstalledSdk()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(UltimateTests.Core.Toolchains.DotNetToolchain.GlobalJson("10.0.404"));
        Assert.Equal("10.0.404", doc.RootElement.GetProperty("sdk").GetProperty("version").GetString());
        Assert.Equal("disable", doc.RootElement.GetProperty("sdk").GetProperty("rollForward").GetString());
    }
}

public sealed class ProcessOutputTests
{
    [Fact]
    public async Task LinesAreSplitLikeReadLineAndCappedInLength()
    {
        var lines = new List<string>();
        var text = "a\r\nb\nc\rd\n" + new string('x', UltimateTests.Core.Infrastructure.ProcessRunner.MaxLineChars + 10) + "\nlast";
        await UltimateTests.Core.Infrastructure.ProcessRunner.ReadLinesAsync(new StringReader(text), lines.Add);

        Assert.Equal(["a", "b", "c", "d"], lines.Take(4));
        Assert.StartsWith(new string('x', 100), lines[4], StringComparison.Ordinal);
        Assert.EndsWith("(line cut off: longer than 64K characters)", lines[4], StringComparison.Ordinal);
        Assert.True(lines[4].Length < UltimateTests.Core.Infrastructure.ProcessRunner.MaxLineChars + 100);
        Assert.Equal("last", lines[5]);
        Assert.Equal(6, lines.Count);
    }
}

public sealed class CatalogSafetyTests
{
    [Fact]
    public void BrokenOrUnsafeDefinitionsAreSkippedNotFatal()
    {
        var root = Path.Combine(Path.GetTempPath(), "upt-catalog-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string folder, string json)
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllText(Path.Combine(root, folder, "benchmark.json"), json);
            }

            Write("a-good", """{ "id": "good", "name": "Good", "implementations": { "c": { "path": "c", "entry": "good" } } }""");
            Write("b-traversal", """{ "id": "../../evil", "name": "Evil", "implementations": {} }""");
            Write("c-entry", """{ "id": "entry", "name": "Entry", "implementations": { "c": { "path": "c", "entry": "--evil" } } }""");
            Write("d-broken", "{ this is not json");
            Write("e-duplicate", """{ "id": "good", "name": "Again", "implementations": {} }""");

            var problems = new List<string>();
            var loaded = UltimateTests.Core.Model.BenchmarkCatalog.Load(root, problems.Add);

            Assert.Equal("good", Assert.Single(loaded).Id);
            Assert.Equal(4, problems.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
