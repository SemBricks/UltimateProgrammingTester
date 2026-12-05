using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Toolchains;
using Xunit;

namespace UltimateTests.Core.Tests;

public sealed class PythonToolchainTests
{
    [Theory]
    [InlineData("3.15", true)]
    [InlineData("3.14t", true)]
    [InlineData("3.10", true)]
    [InlineData("3", false)]
    [InlineData("3.14.2", false)]
    [InlineData("3.14tt", false)]
    [InlineData("2.7", false)]
    [InlineData("3.14; rm -rf /", false)]
    [InlineData("", false)]
    public void ValidatesVersions(string version, bool valid)
    {
        using var downloader = new SecureDownloader();
        var python = new PythonToolchain(new AppPaths(Path.GetTempPath(), Path.GetTempPath()), downloader);
        if (valid)
        {
            python.ValidateVersion(version);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => python.ValidateVersion(version));
        }
    }

    [Fact]
    public void StripsInheritedPythonVariables()
    {
        Assert.Contains("PYTHON", ToolchainBase.SanitizedEnvironmentPrefixes);
    }
}
