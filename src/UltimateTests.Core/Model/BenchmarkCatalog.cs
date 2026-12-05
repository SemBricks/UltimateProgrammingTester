using System.Text.Json;

namespace UltimateTests.Core.Model;

public static class BenchmarkCatalog
{
    public static IReadOnlyList<BenchmarkDefinition> Load(string benchmarksRoot)
    {
        var list = new List<BenchmarkDefinition>();
        if (!Directory.Exists(benchmarksRoot))
        {
            return list;
        }

        foreach (var dir in Directory.EnumerateDirectories(benchmarksRoot).Order(StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, "benchmark.json");
            if (!File.Exists(file))
            {
                continue;
            }

            var definition = JsonSerializer.Deserialize<BenchmarkDefinition>(File.ReadAllText(file), Json.Options)
                ?? throw new InvalidDataException($"Empty benchmark definition: {file}");
            definition.Directory = Path.GetFullPath(dir);
            list.Add(definition);
        }

        return list;
    }
}
