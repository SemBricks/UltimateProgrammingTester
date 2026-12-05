using UltimateTests.Core.Model;

namespace UltimateTests.Core.Toolchains;

/// <summary>Installs, lists and builds with one language's runtime/compiler versions.</summary>
public interface IToolchain
{
    string Id { get; }
    string DisplayName { get; }
    string DefaultVersion { get; }
    string Notes { get; }
    bool SupportsCustomVersions { get; }
    IReadOnlyList<SettingDefinition> Settings { get; }

    Task<IReadOnlyList<RuntimeVersionInfo>> GetAvailableVersionsAsync(CancellationToken ct);
    IReadOnlyList<InstalledRuntime> GetInstalled();
    bool IsInstalled(string version);
    void ValidateVersion(string version);

    /// <summary>Fills in defaults and rejects unknown keys / values.</summary>
    Dictionary<string, string> NormalizeSettings(IReadOnlyDictionary<string, string>? values);
    Task InstallAsync(string version, IProgress<string> log, CancellationToken ct);
    Task UninstallAsync(string version, IProgress<string> log, CancellationToken ct);

    /// <summary>
    /// Compiles the benchmark (cached) and returns the machine code / bytecode of the function that
    /// implements <paramref name="strategy"/>, so users can see what the compiler actually produced.
    /// </summary>
    Task<CodeListing> DisassembleAsync(
        BenchmarkDefinition benchmark,
        string version,
        IReadOnlyDictionary<string, string> settings,
        string strategy,
        IProgress<string> log,
        CancellationToken ct);

    Task<PreparedBenchmark> PrepareAsync(
        BenchmarkDefinition benchmark,
        string version,
        IReadOnlyDictionary<string, string> settings,
        IProgress<string> log,
        CancellationToken ct);
}

public sealed class ToolchainException(string message, Exception? inner = null) : Exception(message, inner);
