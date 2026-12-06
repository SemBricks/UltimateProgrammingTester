using System.Globalization;
using UltimateTests.Core.Model;

namespace UltimateTests.Core.Storage;

public static class CsvExporter
{
    private static readonly string[] Header =
    [
        "started", "benchmark", "language", "version", "configuration", "settings", "parameters", "threads", "status",
        "elapsed_ms", "cpu_time_ms", "cores_used", "process_wall_ms", "peak_memory_bytes", "host_peak_memory_bytes", "heap_before_bytes", "heap_after_bytes",
        "leaked_bytes", "allocated_bytes", "operations", "checksum", "gc_count", "gc_pause_ms", "runtime", "error",
    ];

    public static void Write(TextWriter writer, IEnumerable<RunResult> results)
    {
        writer.WriteLine(string.Join(",", Header));
        foreach (var r in results)
        {
            string[] row =
            [
                r.StartedAt.ToString("o", CultureInfo.InvariantCulture), Text(r.BenchmarkName), Text(r.LanguageName), Text(r.Version),
                Text(r.ConfigurationName), Text(r.SettingsText), Text(r.ParametersText), Num(r.Threads), Text(r.Status.ToString()),
                Num(r.ElapsedMs), Num(r.CpuTimeMs), Num(r.CoresUsed), Num(r.ProcessWallMs), Num(r.PeakMemoryBytes), Num(r.HostPeakMemoryBytes), Num(r.HeapBeforeBytes),
                Num(r.HeapAfterBytes), Num(r.LeakedBytes), Num(r.AllocatedBytes), Num(r.Operations), Text(r.Checksum), Num(r.GcCount), Num(r.GcPauseMs), Text(r.Runtime), Text(r.Error),
            ];
            writer.WriteLine(string.Join(",", row));
        }
    }

    private static string Num<TNumber>(TNumber? value) where TNumber : struct, IFormattable =>
        value?.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Quotes text and neutralises spreadsheet formula injection (=, +, -, @ at the start).</summary>
    internal static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // Spreadsheets ignore leading whitespace before a formula, so look at the first visible character too.
        var firstVisible = value.TrimStart(' ', '\t', '\r', '\n', ' ').FirstOrDefault();
        if (value[0] is '=' or '+' or '-' or '@' or '|' or '\t' or '\r' or '\n' ||
            firstVisible is '=' or '+' or '-' or '@' or '|')
        {
            value = "'" + value;
        }

        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ') + "\"";
    }
}
