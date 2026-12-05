using System.Runtime.InteropServices;

namespace UltimateTests.Core.Infrastructure;

public static class Platform
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static string ExeSuffix => IsWindows ? ".exe" : string.Empty;
    public static Architecture Arch => RuntimeInformation.OSArchitecture;

    /// <summary>Searches PATH for an executable (adds .exe on Windows).</summary>
    public static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), name + ExeSuffix);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry — ignore.
            }
        }

        return null;
    }
}
