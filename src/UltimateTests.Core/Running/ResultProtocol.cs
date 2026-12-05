using System.Globalization;
using System.Text.Json;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Running;

/// <summary>Parses the stdout protocol of benchmark processes (see benchmarks/README.md).</summary>
public static class ResultProtocol
{
    public const string ProgressPrefix = "PROGRESS ";
    public const string ResultPrefix = "RESULT ";

    public static bool TryParseProgress(string line, out long done, out long total)
    {
        done = total = 0;
        if (!line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = line[ProgressPrefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out done)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out total);
    }

    public static bool TryGetResultJson(string line, out string json)
    {
        json = line.StartsWith(ResultPrefix, StringComparison.Ordinal) ? line[ResultPrefix.Length..] : string.Empty;
        return json.Length > 0;
    }

    /// <summary>Copies the measurements from a RESULT payload into <paramref name="result"/>.</summary>
    public static void Apply(string json, RunResult result)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("RESULT payload is not a JSON object.");
        }

        result.Runtime = String(root, "runtime");
        result.Operations = root.TryGetProperty("operations", out var ops) && ops.TryGetUInt64(out var o) ? o : null;
        result.Checksum = root.TryGetProperty("checksum", out var checksum) && checksum.ValueKind is JsonValueKind.Number or JsonValueKind.String
            ? checksum.ToString()
            : null;
        result.Valid = root.TryGetProperty("valid", out var valid) && valid.ValueKind is JsonValueKind.True or JsonValueKind.False ? valid.GetBoolean() : null;
        result.ElapsedMs = Int64(root, "elapsedNs") is { } ns ? ns / 1_000_000.0 : null;
        result.CpuTimeMs = Int64(root, "cpuTimeNs") is { } cpu and > 0 ? cpu / 1_000_000.0 : null;
        result.PeakMemoryBytes = Int64(root, "peakMemoryBytes") is { } peak and > 0 ? peak : null;
        result.HeapBeforeBytes = Int64(root, "heapBeforeBytes");
        result.HeapAfterBytes = Int64(root, "heapAfterBytes");
        result.LeakedBytes = Int64(root, "leakedBytes");
        result.AllocatedBytes = Int64(root, "allocatedBytes");
        result.GcCount = Int64(root, "gcCount");
        result.GcPauseMs = Int64(root, "gcPauseNs") is { } gcNs ? gcNs / 1_000_000.0 : null;
        if (Int64(root, "threads") is { } threads)
        {
            result.Threads = (int)threads;
        }
    }

    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static long? Int64(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var v) ? v : null;
}
