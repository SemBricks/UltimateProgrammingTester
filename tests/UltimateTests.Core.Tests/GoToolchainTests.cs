using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Toolchains;
using Xunit;

namespace UltimateTests.Core.Tests;

public sealed class GoToolchainTests
{
    [Theory]
    [InlineData("1.27", true)]
    [InlineData("1.18", true)]
    [InlineData("1.27.4", false)]
    [InlineData("go1.27", false)]
    [InlineData("1.27; rm -rf /", false)]
    [InlineData("", false)]
    public void ValidatesVersions(string version, bool valid)
    {
        using var downloader = new SecureDownloader();
        var go = new GoToolchain(new AppPaths(Path.GetTempPath(), Path.GetTempPath()), downloader);
        if (valid)
        {
            go.ValidateVersion(version);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => go.ValidateVersion(version));
        }
    }

    [Fact]
    public void ExtractsOnlyInstructionsOfTheRequestedFunction()
    {
        string[] lines =
        [
            "main.countPlain STEXT nosplit size=43 args=0x20 locals=0x0",
            "\t0x0000 00000 (count_loop/main.go:107)\tTEXT\tmain.countPlain(SB), NOSPLIT, $0-32",
            "\t0x0000 00000 (count_loop/main.go:107)\tFUNCDATA\t$0, gclocals·x(SB)",
            "\t0x001a 00026 (count_loop/main.go:110)\tINCQ\tSI",
            "\t0x0000 31 d2 eb 0d be 01 00 00 00 f0 48 0f c1 37 48 ff  1.........H..7H.",
            "\trel 2+4 t=R_CALL runtime.foo+0",
            "main.countOpaque STEXT nosplit size=43",
            "\t0x0018 00024 (count_loop/main.go:94)\tINCQ\t(DI)",
        ];

        var listing = GoToolchain.ExtractGoAsm(lines, "countPlain");

        Assert.NotNull(listing);
        Assert.Contains("INCQ SI", listing);
        Assert.Contains("TEXT", listing);
        Assert.DoesNotContain("FUNCDATA", listing);
        Assert.DoesNotContain("31 d2", listing);
        Assert.DoesNotContain("INCQ (DI)", listing);
        Assert.Null(GoToolchain.ExtractGoAsm(lines, "missing"));
    }
}
