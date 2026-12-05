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

    /// <summary>Key of the choice parameter whose values are alternative implementations (strategies).</summary>
    public string? StrategyParameter { get; init; }

    /// <summary>
    /// Optional named formula for the workload estimate when it is not simply the product of the work parameters
    /// (e.g. "binary-trees": exact number of nodes for a depth).
    /// </summary>
    public string? WorkFormula { get; init; }

    /// <summary>Estimated amount of work for the given (raw) parameter values, or null when it can't be computed.</summary>
    public System.Numerics.BigInteger? EstimateWork(IReadOnlyDictionary<string, string> values)
    {
        long Value(string key) =>
            values.TryGetValue(key, out var raw) &&
            long.TryParse(new string(raw.Where(char.IsAsciiDigit).ToArray()), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v)
                ? v
                : -1;

        if (WorkFormula == "binary-trees")
        {
            var n = Value("depth");
            if (n is < 0 or > 40)
            {
                return null;
            }

            const int minDepth = 4;
            var maxDepth = (int)Math.Max(minDepth + 2, n);
            System.Numerics.BigInteger Nodes(int d) => (System.Numerics.BigInteger.One << (d + 1)) - 1;
            var total = Nodes(maxDepth + 1) + Nodes(maxDepth);
            for (var d = minDepth; d <= maxDepth; d += 2)
            {
                total += (System.Numerics.BigInteger.One << (maxDepth - d + minDepth)) * Nodes(d);
            }

            return total;
        }

        if (WorkFormula == "cube")
        {
            var n = Parameters.FirstOrDefault(p => p.Work && !p.IsChoice) is { } p0 ? Value(p0.Key) : -1;
            return n < 0 ? null : System.Numerics.BigInteger.Pow(n, 3);
        }

        System.Numerics.BigInteger product = 1;
        var any = false;
        foreach (var p in Parameters.Where(p => p.Work && !p.IsChoice))
        {
            var v = Value(p.Key);
            if (v < 0)
            {
                return null;
            }

            product *= v;
            any = true;
        }

        return any ? product : null;
    }

    /// <summary>What one unit of work is called (e.g. "increments"), used for the workload estimate.</summary>
    public string WorkUnit { get; init; } = "operations";

    /// <summary>
    /// Per-strategy parameter limits, e.g. bubble sort only up to N = 100,000:
    /// strategy → parameter key → limit.
    /// </summary>
    public Dictionary<string, Dictionary<string, StrategyLimit>>? StrategyLimits { get; init; }

    /// <summary>Per-language parameter limits (e.g. Python only up to a smaller N): language → parameter key → limit.</summary>
    public Dictionary<string, Dictionary<string, StrategyLimit>>? LanguageLimits { get; init; }

    /// <summary>
    /// Upper bound for real work: a result faster than this many operations per nanosecond per thread is physically
    /// impossible, so the compiler must have skipped the work (e.g. replaced a counting loop by one multiplication).
    /// </summary>
    public double? MaxPlausibleOpsPerNsPerThread { get; init; }

    /// <summary>Test-specific advice shown when a result is flagged as "work skipped" (e.g. which strategy forces the work).</summary>
    public string? WorkSkippedAdvice { get; init; }

    /// <summary>The rule that recognises skipped work, or null when this test has none.</summary>
    public Reporting.PlausibilityRule? Plausibility =>
        MaxPlausibleOpsPerNsPerThread is { } max ? new Reporting.PlausibilityRule(max, WorkSkippedAdvice, WorkUnit) : null;

    /// <summary>Limits for one language + strategy combination (e.g. Python bubble sort): language → strategy → parameter → limit.</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, StrategyLimit>>>? LanguageStrategyLimits { get; init; }

    /// <summary>True for tests the user created in the Custom tests tab.</summary>
    public bool Custom { get; init; }

    /// <summary>Throws when a parameter exceeds the limit for <paramref name="languageId"/> (e.g. Python with a huge workload).</summary>
    public void CheckLanguageLimits(string languageId, IReadOnlyDictionary<string, string> parameters)
    {
        if (StrategyParameter is not null && LanguageStrategyLimits is not null &&
            LanguageStrategyLimits.TryGetValue(languageId, out var byStrategy) &&
            parameters.TryGetValue(StrategyParameter, out var strategy) &&
            byStrategy.TryGetValue(strategy, out var combined))
        {
            CheckLimits(combined, parameters, languageId);
        }

        if (LanguageLimits is not null && LanguageLimits.TryGetValue(languageId, out var limits))
        {
            CheckLimits(limits, parameters, languageId);
        }
    }

    private void CheckLimits(Dictionary<string, StrategyLimit> limits, IReadOnlyDictionary<string, string> parameters, string languageId)
    {
        foreach (var (key, limit) in limits)
        {
            if (limit.Max is { } max && parameters.TryGetValue(key, out var raw) &&
                long.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > max)
            {
                var label = Parameters.FirstOrDefault(p => p.Key == key)?.Label ?? key;
                throw new ArgumentException(limit.Reason ?? $"{languageId} allows {label} up to {max:N0}.");
            }
        }
    }

    /// <summary>A tiny workload used for warm-up runs (e.g. capturing JIT output).</summary>
    public Dictionary<string, string>? QuickParameters { get; init; }

    /// <summary>Command-line arguments for a quick run of <paramref name="strategy"/> on one thread.</summary>
    public List<string> QuickRunArguments(string? strategy)
    {
        var values = new Dictionary<string, string>(QuickParameters ?? [], StringComparer.Ordinal);
        if (strategy is not null && StrategyParameter is not null)
        {
            values[StrategyParameter] = strategy;
        }

        var args = new List<string> { "--threads", "1" };
        foreach (var (key, value) in NormalizeParameters(values))
        {
            args.Add("--param");
            args.Add($"{key}={value}");
        }

        return args;
    }

    [JsonIgnore]
    public BenchmarkParameter? Strategy => Parameters.FirstOrDefault(p => p.Key == StrategyParameter && p.IsChoice);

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

    /// <summary>Full text of the language's main source file.</summary>
    public string ReadMainSource(string languageId)
    {
        var (sourceDir, _) = GetImplementation(languageId);
        var impl = Implementations[languageId];
        var file = Path.GetFullPath(Path.Combine(sourceDir, impl.MainFile ?? string.Empty));
        if (impl.MainFile is null || !Infrastructure.FileSystem.IsStrictlyUnder(file, sourceDir) || !File.Exists(file))
        {
            throw new InvalidOperationException($"Benchmark '{Id}' declares no readable main file for {languageId}.");
        }

        return File.ReadAllText(file);
    }

    /// <summary>The code between <c>// &lt;strategy:name&gt;</c> markers, or null when not marked.</summary>
    public string? ReadStrategySource(string languageId, string strategy)
    {
        var lines = ReadMainSource(languageId).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        // Markers are comments: "// <strategy:x>" (C-family, Go, Rust, JS) or "# <strategy:x>" (Python).
        static bool IsMarker(string line, string tag) => line.Trim() is var t && (t == "// " + tag || t == "# " + tag);
        var start = Array.FindIndex(lines, l => IsMarker(l, $"<strategy:{strategy}>"));
        var end = Array.FindIndex(lines, l => IsMarker(l, $"</strategy:{strategy}>"));
        if (start < 0 || end <= start)
        {
            return null;
        }

        var block = lines[(start + 1)..end];
        var indent = block.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return string.Join("\n", block.Select(l => l.Length >= indent ? l[indent..] : l.TrimStart()));
    }

    /// <summary>Throws when a parameter exceeds the limit of the selected strategy (e.g. bubble sort with a huge N).</summary>
    private void CheckStrategyLimits(IReadOnlyDictionary<string, string> parameters)
    {
        if (StrategyParameter is null || StrategyLimits is null ||
            !parameters.TryGetValue(StrategyParameter, out var strategy) ||
            !StrategyLimits.TryGetValue(strategy, out var limits))
        {
            return;
        }

        foreach (var (key, limit) in limits)
        {
            if (limit.Max is { } max && parameters.TryGetValue(key, out var raw) &&
                long.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > max)
            {
                var label = Parameters.FirstOrDefault(p => p.Key == key)?.Label ?? key;
                throw new ArgumentException(limit.Reason ?? $"Strategy '{strategy}' allows {label} up to {max:N0}.");
            }
        }
    }

    public string? GetSymbol(string languageId, string strategy) =>
        Implementations.TryGetValue(languageId, out var impl) && impl.Symbols is not null && impl.Symbols.TryGetValue(strategy, out var symbol)
            ? symbol
            : null;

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

        CheckStrategyLimits(result);
        return result;
    }
}

public sealed class StrategyLimit
{
    public long? Max { get; init; }
    public string? Reason { get; init; }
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
    public Dictionary<string, string>? OptionDescriptions { get; init; }

    /// <summary>For strategy parameters: options ticked by default (falls back to <see cref="Default"/>).</summary>
    public List<string>? DefaultSelection { get; init; }

    /// <summary>True when this parameter scales the amount of work (the estimate multiplies these).</summary>
    public bool Work { get; init; }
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
    public string? MainFile { get; init; }
    public Dictionary<string, string>? Symbols { get; init; }
}
