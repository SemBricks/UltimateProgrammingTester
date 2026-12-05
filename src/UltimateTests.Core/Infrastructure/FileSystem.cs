using System.Security.Cryptography;
using System.Text;

namespace UltimateTests.Core.Infrastructure;

public static class FileSystem
{
    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "target", ".vs", ".idea", ".git",
    };

    /// <summary>Creates a directory readable only by the current user on Unix.</summary>
    public static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Returns true when <paramref name="path"/> is strictly inside <paramref name="root"/>.</summary>
    public static bool IsStrictlyUnder(string path, string root)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullPath.StartsWith(fullRoot, comparison) && fullPath.Length > fullRoot.Length;
    }

    /// <summary>Recursively deletes a directory, but only if it lies inside <paramref name="allowedRoot"/>.</summary>
    public static void DeleteDirectory(string path, string allowedRoot)
    {
        if (!IsStrictlyUnder(path, allowedRoot))
        {
            throw new InvalidOperationException($"Refusing to delete '{path}': it is outside '{allowedRoot}'.");
        }

        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(200 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 5)
            {
                Thread.Sleep(200 * (attempt + 1));
            }
        }
    }

    /// <summary>Copies a source tree, skipping build output folders. Symbolic links are not followed.</summary>
    public static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                continue;
            }

            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo dir)
            {
                if (!ExcludedDirectoryNames.Contains(dir.Name))
                {
                    CopyDirectory(dir.FullName, target);
                }
            }
            else if (entry is FileInfo file && !file.Name.Equals("Cargo.lock", StringComparison.OrdinalIgnoreCase))
            {
                file.CopyTo(target, overwrite: true);
            }
        }
    }

    /// <summary>Content hash of a source tree (relative paths + bytes), ignoring build output.</summary>
    public static string HashDirectory(string root)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = EnumerateSourceFiles(root)
            .Select(f => (Relative: Path.GetRelativePath(root, f).Replace('\\', '/'), Full: f))
            .OrderBy(f => f.Relative, StringComparer.Ordinal);
        foreach (var (relative, full) in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\n"));
            hash.AppendData(File.ReadAllBytes(full));
            hash.AppendData("\n"u8);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string ShortHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();

    /// <summary>Writes a file atomically (temp file + rename).</summary>
    public static void WriteAllTextAtomic(string path, string contents)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, contents, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private static IEnumerable<string> EnumerateSourceFiles(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                continue;
            }

            if (entry is DirectoryInfo sub)
            {
                if (ExcludedDirectoryNames.Contains(sub.Name))
                {
                    continue;
                }

                foreach (var f in EnumerateSourceFiles(sub.FullName))
                {
                    yield return f;
                }
            }
            else if (!entry.Name.Equals("Cargo.lock", StringComparison.OrdinalIgnoreCase))
            {
                yield return entry.FullName;
            }
        }
    }
}
