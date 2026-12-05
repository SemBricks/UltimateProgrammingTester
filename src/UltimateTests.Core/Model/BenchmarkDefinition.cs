using System.Globalization;
using System.Text.Json.Serialization;

namespace UltimateTests.Core.Model;

public sealed class BenchmarkDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public List<BenchmarkParameter> Parameters { get; init; } = [];
    public Dictionary<string, BenchmarkImplementation> Implementations { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folder containing benchmark.json (set by the catalog).</summary>
    [JsonIgnore]
    public string Directory { get; set; } = string.Empty;

    public bool Supports(string languageId) => Implementations.ContainsKey(languageId);

    /// <summary>Returns the language sub-project folder, guaranteed to be inside the benchmark folder.</summary>
    public (string SourceDirectory, string Entry) GetImplementation(string languageId)
    {
        if (!Implementations.TryGetValue(languageId, out var impl))
        {
            throw new InvalidOperationException($"Benchmark '{Name}' has no {languageId} implementation.");
        }

        var source = Path.GetFullPath(Path.Combine(Directory, impl.Path));
        if (!Infrastructure.FileSystem.IsStrictlyUnder(source, Directory) || !System.IO.Directory.Exists(source))
        {
            throw new InvalidOperationException($"Invalid implementation path '{impl.Path}' in benchmark '{Id}'.");
        }

        return (source, impl.Entry);
    }

    /// <summary>Validates user input and returns the complete, normalised parameter set.</summary>
    public Dictionary<string, string> NormalizeParameters(IReadOnlyDictionary<string, string>? values)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in Parameters)
        {
            var raw = values is not null && values.TryGetValue(p.Key, out var v) ? v.Trim() : p.Default;
            result[p.Key] = p.Validate(raw);
        }

        if (values is not null)
        {
            foreach (var key in values.Keys)
            {
                if (Parameters.All(p => p.Key != key))
                {
                    throw new ArgumentException($"Unknown parameter '{key}' for benchmark '{Id}'.");
                }
            }
        }

        return result;
    }
}

public sealed class BenchmarkParameter
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string Kind { get; init; } = "integer";
    public string Default { get; init; } = string.Empty;
    public long? Min { get; init; }
    public long? Max { get; init; }
    public List<string>? Options { get; init; }
    public string? Description { get; init; }

    [JsonIgnore]
    public bool IsChoice => string.Equals(Kind, "choice", StringComparison.OrdinalIgnoreCase);

    public string Validate(string raw)
    {
        if (IsChoice)
        {
            if (Options is null || !Options.Contains(raw, StringComparer.Ordinal))
            {
                throw new ArgumentException($"{Label}: '{raw}' is not one of {string.Join(", ", Options ?? [])}.");
            }

            return raw;
        }

        // Accept digit grouping such as 1_000_000, 1,000,000, 1.000.000 or 1 000 000.
        var cleaned = System.Text.RegularExpressions.Regex.IsMatch(raw, @"^\d{1,3}([_,. ]\d{3})+$")
            ? new string(raw.Where(char.IsAsciiDigit).ToArray())
            : raw;
        if (!long.TryParse(cleaned, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            throw new ArgumentException($"{Label}: '{raw}' is not a whole number.");
        }

        if ((Min is { } min && value < min) || (Max is { } max && value > max))
        {
            throw new ArgumentException($"{Label}: must be between {Min:N0} and {Max:N0}.");
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }
}

public sealed class BenchmarkImplementation
{
    public required string Path { get; init; }
    public required string Entry { get; init; }
}
