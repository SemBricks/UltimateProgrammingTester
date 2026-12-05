namespace UltimateTests.Core.Model;

public sealed record RunRequest(
    BenchmarkDefinition Benchmark,
    string Language,
    string Version,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> Parameters,
    int Threads,
    string ConfigurationName,
    Guid? CycleId = null,
    DateTimeOffset? CycleStartedAt = null);

public enum RunPhase
{
    Installing,
    Building,
    Running,
    Finished,
}

public sealed record RunProgress(RunPhase Phase, string Message, double? Fraction = null);

public enum RunStatus
{
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>One measured execution. Persisted to results.json.</summary>
public sealed class RunResult
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>All runs started together by one click on "Run" share a cycle.</summary>
    public Guid? CycleId { get; set; }
    public DateTimeOffset? CycleStartedAt { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public string BenchmarkId { get; set; } = string.Empty;
    public string BenchmarkName { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public string LanguageName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ConfigurationName { get; set; } = string.Empty;
    public Dictionary<string, string> Settings { get; set; } = [];
    public Dictionary<string, string> Parameters { get; set; } = [];
    public int Threads { get; set; }

    /// <summary>Value of the benchmark's strategy parameter (e.g. "opaque"), if it has one.</summary>
    public string? Strategy { get; set; }

    /// <summary>Short description of the machine the run was executed on.</summary>
    public string? Machine { get; set; }

    public RunStatus Status { get; set; }
    public string? Error { get; set; }

    /// <summary>Exact runtime/compiler reported by the benchmark process.</summary>
    public string? Runtime { get; set; }

    public ulong? Operations { get; set; }

    /// <summary>Result fingerprint reported by the test; must be identical across languages for the same parameters.</summary>
    public string? Checksum { get; set; }
    public bool? Valid { get; set; }

    /// <summary>Time spent in the measured section (reported by the benchmark itself).</summary>
    public double? ElapsedMs { get; set; }

    /// <summary>CPU time (user + kernel, all threads) used during the measured section.</summary>
    public double? CpuTimeMs { get; set; }

    /// <summary>Average number of cores kept busy during the measured section.</summary>
    public double? CoresUsed => CpuTimeMs is { } cpu && ElapsedMs is > 0 ? cpu / ElapsedMs : null;

    /// <summary>Wall time of the whole process including start-up, measured by the host.</summary>
    public double? ProcessWallMs { get; set; }

    /// <summary>Peak working set / RSS as reported by the benchmark process.</summary>
    public long? PeakMemoryBytes { get; set; }

    /// <summary>Peak working set observed by the host while sampling the process.</summary>
    public long? HostPeakMemoryBytes { get; set; }

    public long? HeapBeforeBytes { get; set; }
    public long? HeapAfterBytes { get; set; }

    /// <summary>Heap bytes still held after the test cleaned up, relative to the baseline.</summary>
    public long? LeakedBytes { get; set; }

    public long? AllocatedBytes { get; set; }

    /// <summary>Garbage collections during the measured section (null = language has no garbage collector / not reported).</summary>
    public long? GcCount { get; set; }

    /// <summary>Total garbage-collection pause time during the measured section.</summary>
    public double? GcPauseMs { get; set; }

    public string SettingsText => Settings.Count == 0 ? "defaults" : string.Join(", ", Settings.Select(kv => $"{kv.Key}={kv.Value}"));
    public string ParametersText => string.Join(", ", Parameters.Select(kv => $"{kv.Key}={kv.Value}"));
}

/// <summary>A saved language + version + settings combination the user can tick for a run.</summary>
public sealed class BenchmarkConfiguration
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Language { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public Dictionary<string, string> Settings { get; set; } = [];
    public bool Enabled { get; set; } = true;
}
