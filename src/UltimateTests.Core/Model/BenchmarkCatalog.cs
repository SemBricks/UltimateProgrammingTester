using System.Text.Json;
using System.Text.RegularExpressions;

namespace UltimateTests.Core.Model;

public static partial class BenchmarkCatalog
{
    /// <summary>
    /// Loads every <c>benchmark.json</c> below <paramref name="benchmarksRoot"/>. A broken or unsafe definition is skipped
    /// (and reported through <paramref name="onProblem"/>) instead of breaking the whole list.
    /// </summary>
    public static IReadOnlyList<BenchmarkDefinition> Load(string benchmarksRoot, Action<string>? onProblem = null)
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

            try
            {
                var definition = JsonSerializer.Deserialize<BenchmarkDefinition>(File.ReadAllText(file), Json.Options)
                    ?? throw new InvalidDataException("the file is empty");
                Validate(definition);
                if (list.Any(b => string.Equals(b.Id, definition.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException($"another test already uses the id '{definition.Id}'");
                }

                definition.Directory = Path.GetFullPath(dir);
                list.Add(definition);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                onProblem?.Invoke($"Skipped the test in {dir}: {ex.Message}");
            }
        }

        return list;
    }

    /// <summary>Ids and entry names end up in folder names and command lines, so only plain names are accepted.</summary>
    internal static void Validate(BenchmarkDefinition definition)
    {
        if (!IdPattern().IsMatch(definition.Id))
        {
            throw new InvalidDataException($"the id '{definition.Id}' is not allowed (use lowercase letters, digits and '-')");
        }

        foreach (var (language, implementation) in definition.Implementations)
        {
            if (!IdPattern().IsMatch(language))
            {
                throw new InvalidDataException($"the language id '{language}' is not allowed");
            }

            if (!EntryPattern().IsMatch(implementation.Entry))
            {
                throw new InvalidDataException($"the {language} entry name '{implementation.Entry}' is not allowed");
            }
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex EntryPattern();
}
