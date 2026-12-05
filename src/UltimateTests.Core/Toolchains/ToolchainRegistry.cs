using UltimateTests.Core.Infrastructure;

namespace UltimateTests.Core.Toolchains;

public sealed class ToolchainRegistry
{
    private readonly Dictionary<string, IToolchain> _byId;

    public ToolchainRegistry(IEnumerable<IToolchain> toolchains)
    {
        All = toolchains.ToList();
        _byId = All.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<IToolchain> All { get; }

    public static ToolchainRegistry CreateDefault(AppPaths paths, SecureDownloader downloader) =>
        new(
        [
            new DotNetToolchain(paths, downloader),
            new RustToolchain(paths, downloader),
            new JavaToolchain(paths, downloader),
            new GoToolchain(paths, downloader),
            new CToolchain(paths, downloader),
            new CppToolchain(paths, downloader),
            new NodeToolchain(paths, downloader),
            new PythonToolchain(paths, downloader),
        ]);

    public IToolchain Get(string id) =>
        _byId.TryGetValue(id, out var toolchain) ? toolchain : throw new ArgumentException($"Unknown language '{id}'.");
}
