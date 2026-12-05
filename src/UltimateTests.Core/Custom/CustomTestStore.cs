using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Custom;

/// <summary>User-editable metadata of a custom test (stored as test.json next to the generated benchmark.json).</summary>
public sealed class CustomTestDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = "My test";
    public string Description { get; set; } = string.Empty;
    public string ParameterLabel { get; set; } = "N (size / iterations)";
    public long DefaultN { get; set; } = 10_000_000;
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset Modified { get; set; } = DateTimeOffset.Now;
}

/// <summary>Per-language harness template info (templates/custom/template.json).</summary>
public sealed record CustomLanguageTemplate(string Entry, string UserFile, string Symbol);

/// <summary>
/// Creates, saves and deletes user-defined tests. Every test is generated as a normal benchmark folder
/// (benchmark.json + one sub-folder per language), so building, running, reports and the Code view work unchanged.
/// The user only edits one file per language; the harness files are refreshed from the app's templates on save.
/// </summary>
public sealed partial class CustomTestStore
{
    public const string StrategyName = "main";
    private const string MetaFile = "test.json";
    private const long MaxN = 1_000_000_000_000;

    private readonly string _templatesRoot;
    private readonly IReadOnlyDictionary<string, CustomLanguageTemplate> _templates;

    public CustomTestStore(AppPaths paths)
        : this(Path.Combine(AppContext.BaseDirectory, "templates", "custom"), Path.Combine(paths.DataRoot, "custom-tests"))
    {
    }

    public CustomTestStore(string templatesRoot, string testsRoot)
    {
        _templatesRoot = Path.GetFullPath(templatesRoot);
        TestsRoot = Path.GetFullPath(testsRoot);
        var manifest = Path.Combine(_templatesRoot, "template.json");
        var languages = new Dictionary<string, CustomLanguageTemplate>(StringComparer.Ordinal);
        if (File.Exists(manifest))
        {
            var root = JsonNode.Parse(File.ReadAllText(manifest))!["languages"]!.AsObject();
            foreach (var (id, node) in root)
            {
                languages[id] = new CustomLanguageTemplate(
                    node!["entry"]!.GetValue<string>(), node["userFile"]!.GetValue<string>(), node["symbol"]!.GetValue<string>());
            }
        }

        _templates = languages;
    }

    /// <summary>Folder that contains one sub-folder per custom test (load it with <see cref="BenchmarkCatalog"/>).</summary>
    public string TestsRoot { get; }

    /// <summary>Languages that have a harness template (and are present in the app's templates folder).</summary>
    public IReadOnlyList<string> Languages =>
        _templates.Keys.Where(l => Directory.Exists(Path.Combine(_templatesRoot, l))).ToList();

    public CustomLanguageTemplate Template(string languageId) =>
        _templates.TryGetValue(languageId, out var t) ? t : throw new ArgumentException($"No custom-test template for {languageId}.");

    public IReadOnlyList<CustomTestDefinition> List()
    {
        if (!Directory.Exists(TestsRoot))
        {
            return [];
        }

        var list = new List<CustomTestDefinition>();
        foreach (var dir in Directory.EnumerateDirectories(TestsRoot))
        {
            var meta = Path.Combine(dir, MetaFile);
            try
            {
                if (File.Exists(meta) && JsonSerializer.Deserialize<CustomTestDefinition>(File.ReadAllText(meta), Json.Options) is { } def &&
                    def.Id == Path.GetFileName(dir))
                {
                    list.Add(def);
                }
            }
            catch (JsonException)
            {
                // Ignore a damaged test rather than breaking the whole list.
            }
        }

        return list.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public CustomTestDefinition Create(string name)
    {
        FileSystem.CreatePrivateDirectory(TestsRoot);
        var def = new CustomTestDefinition
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..12],
            Name = string.IsNullOrWhiteSpace(name) ? "My test" : name.Trim(),
            Description = "Describe what this test measures.",
        };
        var dir = TestDirectory(def.Id);
        FileSystem.CreatePrivateDirectory(dir);
        foreach (var language in Languages)
        {
            CopyTemplate(language, Path.Combine(dir, language), includeUserFile: true);
        }

        WriteMeta(def);
        return def;
    }

    /// <summary>A copy of an existing test (including all user code) under a new name.</summary>
    public CustomTestDefinition Duplicate(string id, string newName)
    {
        var source = Load(id);
        var copy = Create(newName);
        copy.Description = source.Description;
        copy.ParameterLabel = source.ParameterLabel;
        copy.DefaultN = source.DefaultN;
        Save(copy, Languages.ToDictionary(l => l, l => ReadUserCode(id, l)));
        return copy;
    }

    public CustomTestDefinition Load(string id)
    {
        var meta = Path.Combine(TestDirectory(id), MetaFile);
        return JsonSerializer.Deserialize<CustomTestDefinition>(File.ReadAllText(meta), Json.Options)
            ?? throw new InvalidDataException($"Custom test '{id}' is damaged.");
    }

    public string ReadUserCode(string id, string languageId)
    {
        var file = UserFilePath(id, languageId);
        return File.Exists(file) ? File.ReadAllText(file) : TemplateUserCode(languageId);
    }

    public string TemplateUserCode(string languageId) =>
        File.ReadAllText(SafeCombine(Path.Combine(_templatesRoot, languageId), Template(languageId).UserFile));

    /// <summary>Saves metadata and user code, refreshes the harness files and regenerates benchmark.json.</summary>
    public void Save(CustomTestDefinition def, IReadOnlyDictionary<string, string> userCode)
    {
        Validate(def);
        var dir = TestDirectory(def.Id);
        if (!Directory.Exists(dir))
        {
            throw new DirectoryNotFoundException($"Custom test '{def.Name}' no longer exists.");
        }

        foreach (var language in Languages)
        {
            var languageDir = Path.Combine(dir, language);
            CopyTemplate(language, languageDir, includeUserFile: !File.Exists(UserFilePath(def.Id, language)));
            if (userCode.TryGetValue(language, out var code))
            {
                File.WriteAllText(UserFilePath(def.Id, language), code.Replace("\r\n", "\n", StringComparison.Ordinal));
            }
        }

        def.Modified = DateTimeOffset.Now;
        WriteMeta(def);
    }

    public void Delete(string id) => FileSystem.DeleteDirectory(TestDirectory(id), TestsRoot);

    private void WriteMeta(CustomTestDefinition def)
    {
        var dir = TestDirectory(def.Id);
        FileSystem.WriteAllTextAtomic(Path.Combine(dir, MetaFile), JsonSerializer.Serialize(def, Json.Options));

        var implementations = new JsonObject();
        foreach (var language in Languages)
        {
            var t = Template(language);
            implementations[language] = new JsonObject
            {
                ["path"] = language,
                ["entry"] = t.Entry,
                ["mainFile"] = t.UserFile,
                ["symbols"] = new JsonObject { [StrategyName] = t.Symbol },
            };
        }

        var benchmark = new JsonObject
        {
            ["id"] = def.Id,
            ["name"] = def.Name,
            ["description"] = def.Description,
            ["custom"] = true,
            ["workUnit"] = "work items",
            ["parameters"] = new JsonArray(new JsonObject
            {
                ["key"] = "n",
                ["label"] = def.ParameterLabel,
                ["kind"] = "integer",
                ["default"] = def.DefaultN.ToString(CultureInfo.InvariantCulture),
                ["min"] = 1,
                ["max"] = MaxN,
                ["work"] = true,
                ["description"] = "Passed to your work(n, thread, threads) function in every language.",
            }),
            ["quickParameters"] = new JsonObject { ["n"] = Math.Min(def.DefaultN, 1000).ToString(CultureInfo.InvariantCulture) },
            ["implementations"] = implementations,
        };
        FileSystem.WriteAllTextAtomic(Path.Combine(dir, "benchmark.json"), benchmark.ToJsonString(Json.Options));
    }

    private void CopyTemplate(string languageId, string target, bool includeUserFile)
    {
        var source = Path.Combine(_templatesRoot, languageId);
        var userFile = Path.GetFullPath(SafeCombine(source, Template(languageId).UserFile));
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if (!includeUserFile && string.Equals(Path.GetFullPath(file), userFile, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private string UserFilePath(string id, string languageId) =>
        SafeCombine(Path.Combine(TestDirectory(id), languageId), Template(languageId).UserFile);

    private string TestDirectory(string id)
    {
        if (!IdRegex().IsMatch(id))
        {
            throw new ArgumentException($"Invalid custom test id '{id}'.");
        }

        return Path.Combine(TestsRoot, id);
    }

    private static string SafeCombine(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!FileSystem.IsStrictlyUnder(full, root))
        {
            throw new InvalidOperationException($"Path '{relative}' escapes its folder.");
        }

        return full;
    }

    private static void Validate(CustomTestDefinition def)
    {
        if (string.IsNullOrWhiteSpace(def.Name) || def.Name.Length > 80)
        {
            throw new ArgumentException("Give the test a name (at most 80 characters).");
        }

        if (def.DefaultN is < 1 or > MaxN)
        {
            throw new ArgumentException($"The default N must be between 1 and {MaxN:N0}.");
        }

        if (string.IsNullOrWhiteSpace(def.ParameterLabel))
        {
            def.ParameterLabel = "N (size / iterations)";
        }

        def.Name = def.Name.Trim();
        def.Description = (def.Description ?? string.Empty).Trim();
    }

    [GeneratedRegex("^custom-[a-f0-9]{12}$")]
    private static partial Regex IdRegex();
}
