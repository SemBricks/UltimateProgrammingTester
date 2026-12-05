namespace UltimateTests.Core.Model;

/// <summary>A user-selectable option that changes how a benchmark is built or run.</summary>
public sealed record SettingDefinition(string Key, string Label, IReadOnlyList<string> Options, string Default, string Description);

/// <summary>A runtime/toolchain version that can be installed.</summary>
public sealed record RuntimeVersionInfo(string Version, string Label, string Notes, bool IsInstalled);

/// <summary>A runtime/toolchain version that is installed locally.</summary>
public sealed record InstalledRuntime(string Version, string Description);

/// <summary>Everything needed to start a built benchmark.</summary>
public sealed record PreparedBenchmark(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment,
    string WorkingDirectory,
    string ToolchainDescription);

/// <summary>Compiled form of a function (assembly or bytecode) for the Code view.</summary>
public sealed record CodeListing(string Title, string Text, string Note);
