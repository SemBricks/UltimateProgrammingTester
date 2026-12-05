using UltimateTests.Core.Custom;
using UltimateTests.Core.Model;
using Xunit;

namespace UltimateTests.Core.Tests;

public sealed class CustomTestStoreTests : IDisposable
{
    private static readonly string[] Harnessed = ["csharp", "rust", "java", "go", "c", "cpp", "node"];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "upt-custom-" + Guid.NewGuid().ToString("N"));
    private readonly CustomTestStore _store;

    public CustomTestStoreTests()
    {
        _store = new CustomTestStore(Path.Combine(AppContext.BaseDirectory, "templates", "custom"), _root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ShipsTemplatesForEveryHarnessedLanguage()
    {
        foreach (var language in Harnessed)
        {
            Assert.Contains(language, _store.Languages);
            Assert.Contains("work", _store.TemplateUserCode(language), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void CreateWritesEveryLanguageAndALoadableBenchmark()
    {
        var def = _store.Create("  My first test  ");
        Assert.Equal("My first test", def.Name);
        Assert.Matches("^custom-[a-f0-9]{12}$", def.Id);

        foreach (var language in _store.Languages)
        {
            var user = Path.Combine(_root, def.Id, language, _store.Template(language).UserFile);
            Assert.True(File.Exists(user), $"missing {user}");
        }

        var benchmark = BenchmarkCatalog.Load(_root).Single();
        Assert.Equal(def.Id, benchmark.Id);
        Assert.True(benchmark.Custom);
        Assert.Null(benchmark.Strategy);
        Assert.Equal("10000000", benchmark.NormalizeParameters(null)["n"]);
        foreach (var language in _store.Languages)
        {
            Assert.Equal(_store.Template(language).Symbol, benchmark.GetSymbol(language, CustomTestStore.StrategyName));
            Assert.Contains("work", benchmark.ReadMainSource(language), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SaveWritesUserCodeRefreshesHarnessAndRegeneratesBenchmark()
    {
        var def = _store.Create("Before");
        var harness = Path.Combine(_root, def.Id, "csharp", "Program.cs");
        File.Delete(harness);

        def.Name = "After";
        def.DefaultN = 1234;
        _store.Save(def, new Dictionary<string, string> { ["c"] = "// changed\r\nint64_t work(int64_t n, int t, int ts) { return n; }\r\n" });

        Assert.True(File.Exists(harness), "harness file was not restored");
        var code = _store.ReadUserCode(def.Id, "c");
        Assert.StartsWith("// changed\n", code, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", code, StringComparison.Ordinal);
        Assert.Contains("(i * i) % 1000", _store.ReadUserCode(def.Id, "rust"), StringComparison.Ordinal);

        var benchmark = BenchmarkCatalog.Load(_root).Single();
        Assert.Equal("After", benchmark.Name);
        Assert.Equal("1234", benchmark.NormalizeParameters(null)["n"]);
        Assert.Equal("After", _store.Load(def.Id).Name);
    }

    [Fact]
    public void SaveRejectsInvalidDefinitions()
    {
        var def = _store.Create("Valid");
        def.Name = "   ";
        Assert.Throws<ArgumentException>(() => _store.Save(def, new Dictionary<string, string>()));
        def.Name = "Valid";
        def.DefaultN = 0;
        Assert.Throws<ArgumentException>(() => _store.Save(def, new Dictionary<string, string>()));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("custom-../../x")]
    [InlineData("custom-ABCDEF123456")]
    [InlineData("other-0123456789ab")]
    public void RejectsUnsafeIds(string id)
    {
        Assert.Throws<ArgumentException>(() => _store.Load(id));
        Assert.Throws<ArgumentException>(() => _store.Delete(id));
        Assert.Throws<ArgumentException>(() => _store.ReadUserCode(id, "c"));
    }

    [Fact]
    public void DuplicateCopiesCodeAndDeleteRemoves()
    {
        var original = _store.Create("Original");
        _store.Save(original, new Dictionary<string, string> { ["go"] = "package main\n\n// mine\nfunc work(n int64, thread int, threads int) int64 { return 1 }\n" });

        var copy = _store.Duplicate(original.Id, "Copy");
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Contains("// mine", _store.ReadUserCode(copy.Id, "go"), StringComparison.Ordinal);
        Assert.Equal(2, _store.List().Count);

        _store.Delete(original.Id);
        Assert.False(Directory.Exists(Path.Combine(_root, original.Id)));
        Assert.Equal(["Copy"], _store.List().Select(d => d.Name));
    }

    [Fact]
    public void UnknownLanguageIsRejected() =>
        Assert.Throws<ArgumentException>(() => _store.Template("cobol"));
}
