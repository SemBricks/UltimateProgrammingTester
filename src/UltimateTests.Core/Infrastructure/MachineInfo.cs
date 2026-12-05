using System.Runtime.InteropServices;

namespace UltimateTests.Core.Infrastructure;

/// <summary>Human-readable description of this computer, stored with every result.</summary>
public static class MachineInfo
{
    private static readonly Lazy<string> Cached = new(Describe);

    public static string Description => Cached.Value;

    private static string Describe()
    {
        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var parts = new List<string>
        {
            CpuName() ?? RuntimeInformation.ProcessArchitecture.ToString(),
            $"{Environment.ProcessorCount} logical cores",
        };
        if (memory > 0)
        {
            parts.Add($"{memory / (1024.0 * 1024 * 1024):N0} GB RAM");
        }

        parts.Add(RuntimeInformation.OSDescription.Trim());
        return string.Join(" · ", parts);
    }

    private static string? CpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return (Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string)?.Trim();
            }

            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
                return line?[(line.IndexOf(':') + 1)..].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }

        return null;
    }
}
