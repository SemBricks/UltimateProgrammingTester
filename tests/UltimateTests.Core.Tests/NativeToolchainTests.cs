using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Toolchains;
using Xunit;

namespace UltimateTests.Core.Tests;

public sealed class NativeToolchainTests
{
    [Theory]
    [InlineData("clang-23.1.7", true)]
    [InlineData("gcc-16.2.0", true)]
    [InlineData("system-gcc", true)]
    [InlineData("system-clang", true)]
    [InlineData("gcc-16", false)]
    [InlineData("msvc-19.0.0", false)]
    [InlineData("clang-23.1.7; rm -rf /", false)]
    [InlineData("../gcc-16.2.0", false)]
    [InlineData("", false)]
    public void ValidatesVersionIds(string version, bool valid)
    {
        using var downloader = new SecureDownloader();
        var c = new CToolchain(new AppPaths(Path.GetTempPath(), Path.GetTempPath()), downloader);
        if (valid)
        {
            c.ValidateVersion(version);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => c.ValidateVersion(version));
        }
    }

    [Fact]
    public void SettingsDifferPerLanguageStandard()
    {
        using var downloader = new SecureDownloader();
        var paths = new AppPaths(Path.GetTempPath(), Path.GetTempPath());
        Assert.Equal("c17", new CToolchain(paths, downloader).NormalizeSettings(null)["std"]);
        Assert.Equal("c++20", new CppToolchain(paths, downloader).NormalizeSettings(null)["std"]);
        Assert.Throws<ArgumentException>(() => new CToolchain(paths, downloader).NormalizeSettings(new Dictionary<string, string> { ["std"] = "c++20" }));
    }

    [Fact]
    public void ExtractsClangFunctionWithCommentedLabels()
    {
        string[] asm =
        [
            "\t.globl\tcountOpaque                     # -- Begin function countOpaque",
            "\t.p2align\t4",
            "countOpaque:                            # @countOpaque",
            "# %bb.0:",
            "\tpush\trax",
            ".LBB0_5:                                # =>This Inner Loop Header: Depth=1",
            "\tinc\tqword ptr [rsp]",
            "\tret",
            ".Lfunc_end0:",
            "countPlain:                             # @countPlain",
            "\tret",
        ];
        var listing = AsmListing.ExtractFunction(asm, "countOpaque");
        Assert.NotNull(listing);
        Assert.Contains("inc qword ptr [rsp]", listing);
        Assert.Contains(".LBB0_5:", listing);
        Assert.DoesNotContain("countPlain", listing);
    }

    [Fact]
    public void ExtractsGccFunctionWithQuotedLabel()
    {
        string[] asm =
        [
            "\t.globl\t\"countPlain\"",
            "\"countPlain\":",
            "\tcmp\trcx, rdx",
            ".L95:",
            "\tadd\trax, r8",
            "\tret",
            "\t.seh_endproc",
            "\"countOpaque\":",
            "\tret",
        ];
        var listing = AsmListing.ExtractFunction(asm, "countPlain");
        Assert.NotNull(listing);
        Assert.Contains("add rax, r8", listing);
        Assert.DoesNotContain("countOpaque", listing);
    }
}
