using UltimateTests.Core.Model;
using Xunit;

namespace UltimateTests.Core.Tests;

/// <summary>Guards every shipped benchmark: each declared language has its source, strategy markers and symbols.</summary>
public sealed class BenchmarkCatalogTests
{
    private static readonly string[] Languages = ["csharp", "rust", "java", "go", "c", "cpp", "node", "python"];

    public static TheoryData<string> BenchmarkIds()
    {
        var data = new TheoryData<string>();
        foreach (var benchmark in BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")))
        {
            data.Add(benchmark.Id);
        }

        return data;
    }

    private static BenchmarkDefinition Load(string id) =>
        BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")).Single(b => b.Id == id);

    [Fact]
    public void ShipsCountLoopAndSort()
    {
        var ids = BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")).Select(b => b.Id).ToList();
        Assert.Contains("count-loop", ids);
        Assert.Contains("sort", ids);
    }

    [Theory]
    [MemberData(nameof(BenchmarkIds))]
    public void EveryLanguageHasSourceStrategiesAndSymbols(string id)
    {
        var benchmark = Load(id);
        Assert.NotNull(benchmark.Strategy);
        foreach (var language in Languages)
        {
            Assert.True(benchmark.Supports(language), $"{id} lacks {language}");
            Assert.False(string.IsNullOrWhiteSpace(benchmark.ReadMainSource(language)));
            foreach (var strategy in benchmark.Strategy!.Options!)
            {
                Assert.False(string.IsNullOrWhiteSpace(benchmark.ReadStrategySource(language, strategy)), $"{id}/{language}: no <strategy:{strategy}> markers");
                Assert.NotNull(benchmark.GetSymbol(language, strategy));
            }
        }
    }

    [Theory]
    [MemberData(nameof(BenchmarkIds))]
    public void DefaultsAndQuickParametersAreValid(string id)
    {
        var benchmark = Load(id);
        benchmark.NormalizeParameters(null);
        Assert.NotEmpty(benchmark.QuickRunArguments(benchmark.Strategy?.Default));
        Assert.Contains(benchmark.Parameters, p => p.Work);
    }
}

public sealed class StrategyLimitTests
{
    private static BenchmarkDefinition Sort() =>
        BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")).Single(b => b.Id == "sort");

    [Fact]
    public void BubbleSortIsRefusedForLargeN()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            Sort().NormalizeParameters(new Dictionary<string, string> { ["n"] = "10000000", ["algorithm"] = "bubblesort" }));
        Assert.Contains("n²", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BubbleSortIsAllowedForSmallNAndOtherStrategiesForLargeN()
    {
        Sort().NormalizeParameters(new Dictionary<string, string> { ["n"] = "100000", ["algorithm"] = "bubblesort" });
        Sort().NormalizeParameters(new Dictionary<string, string> { ["n"] = "10000000", ["algorithm"] = "radixsort" });
    }
}

public sealed class LanguageLimitTests
{
    private static BenchmarkDefinition Sort() =>
        BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")).Single(b => b.Id == "sort");

    [Fact]
    public void PythonBubbleSortHasItsOwnLowerLimit()
    {
        var p = Sort().NormalizeParameters(new Dictionary<string, string> { ["n"] = "100000", ["algorithm"] = "bubblesort" });
        Assert.Throws<ArgumentException>(() => Sort().CheckLanguageLimits("python", p));
        Sort().CheckLanguageLimits("rust", p);

        var small = Sort().NormalizeParameters(new Dictionary<string, string> { ["n"] = "20000", ["algorithm"] = "bubblesort" });
        Sort().CheckLanguageLimits("python", small);
    }

    [Fact]
    public void PythonIsLimitedForHugeSorts()
    {
        var p = Sort().NormalizeParameters(new Dictionary<string, string> { ["n"] = "10000000", ["algorithm"] = "radixsort" });
        Assert.Throws<ArgumentException>(() => Sort().CheckLanguageLimits("python", p));
    }
}

public sealed class WorkEstimateTests
{
    private static BenchmarkDefinition Load(string id) =>
        BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")).Single(b => b.Id == id);

    [Theory]
    [InlineData("6", 4398)]
    [InlineData("18", 68332206)]
    [InlineData("21", 613766494)]
    public void BinaryTreesEstimateMatchesReference(string depth, long expected) =>
        Assert.Equal(expected, (long)Load("binary-trees").EstimateWork(new Dictionary<string, string> { ["depth"] = depth })!.Value);

    [Fact]
    public void ProductOfWorkParametersByDefault() =>
        Assert.Equal(2_000_000_000L, (long)Load("count-loop").EstimateWork(new Dictionary<string, string> { ["x"] = "2000", ["y"] = "1.000.000" })!.Value);
}

public sealed class CubeWorkTests
{
    [Fact]
    public void MatrixMultiplyIsNCubed() =>
        Assert.Equal(1_073_741_824L, (long)BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks"))
            .Single(b => b.Id == "matrix-multiply").EstimateWork(new Dictionary<string, string> { ["n"] = "1024" })!.Value);
}

public sealed class RecursionLimitTests
{
    private static BenchmarkDefinition Recursion() =>
        BenchmarkCatalog.Load(Path.Combine(AppContext.BaseDirectory, "benchmarks")).Single(b => b.Id == "recursion");

    private static void Check(string strategy, string fib, string ack) =>
        Recursion().CheckLanguageLimits("python", Recursion().NormalizeParameters(
            new Dictionary<string, string> { ["fib"] = fib, ["ackermann"] = ack, ["strategy"] = strategy }));

    [Fact]
    public void PythonLimitsOnlyApplyToTheValueTheStrategyUses()
    {
        Check("fibonacci", "27", "9");      // Ackermann value irrelevant for Fibonacci
        Check("ackermann", "32", "7");      // Fibonacci value irrelevant for Ackermann
        Assert.Throws<ArgumentException>(() => Check("fibonacci", "32", "5"));
        Assert.Throws<ArgumentException>(() => Check("explicitstack", "32", "5"));
        Assert.Throws<ArgumentException>(() => Check("ackermann", "20", "9"));
    }
}
