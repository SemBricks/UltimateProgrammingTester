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
    public void CsvNeutralisesFormulas(string input, string expected) => Assert.Equal(expected, CsvExporter.Text(input));
}
