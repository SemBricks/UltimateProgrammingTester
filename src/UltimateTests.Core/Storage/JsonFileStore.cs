using System.Text.Json;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Storage;

/// <summary>Loads/saves a list as JSON with atomic writes. A corrupt file is moved aside, not lost.</summary>
public sealed class JsonFileStore<T>(string path)
{
    private readonly Lock _sync = new();

    public List<T> Load()
    {
        lock (_sync)
        {
            if (!File.Exists(path))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), Json.Options) ?? [];
            }
            catch (JsonException)
            {
                File.Move(path, path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), overwrite: true);
                return [];
            }
        }
    }

    public void Save(IEnumerable<T> items)
    {
        var snapshot = items.ToList();
        lock (_sync)
        {
            FileSystem.WriteAllTextAtomic(path, JsonSerializer.Serialize(snapshot, Json.Options));
        }
    }
}
