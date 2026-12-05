namespace UltimateTests.Core;

/// <summary>Well-known locations. All writable state lives under <see cref="DataRoot"/>.</summary>
public sealed class AppPaths
{
    public const string DataDirEnvVar = "UPT_DATA_DIR";

    public AppPaths(string dataRoot, string benchmarksRoot)
    {
        DataRoot = Path.GetFullPath(dataRoot);
        BenchmarksRoot = Path.GetFullPath(benchmarksRoot);
    }

    public string DataRoot { get; }
    public string BenchmarksRoot { get; }
    public string RuntimesRoot => Path.Combine(DataRoot, "runtimes");
    public string WorkRoot => Path.Combine(DataRoot, "work");
    public string DownloadsRoot => Path.Combine(DataRoot, "downloads");
    public string ResultsFile => Path.Combine(DataRoot, "results.json");
    public string ConfigurationsFile => Path.Combine(DataRoot, "configurations.json");

    public static AppPaths CreateDefault()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        var data = !string.IsNullOrWhiteSpace(overrideDir)
            ? overrideDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
                "UltimateProgrammingTester");
        return new AppPaths(data, Path.Combine(AppContext.BaseDirectory, "benchmarks"));
    }

    public void EnsureCreated()
    {
        foreach (var dir in new[] { DataRoot, RuntimesRoot, WorkRoot, DownloadsRoot })
        {
            Infrastructure.FileSystem.CreatePrivateDirectory(dir);
        }
    }
}
