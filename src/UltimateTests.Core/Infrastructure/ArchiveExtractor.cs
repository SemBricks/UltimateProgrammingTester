using System.Formats.Tar;
using System.IO.Compression;

namespace UltimateTests.Core.Infrastructure;

/// <summary>
/// Extracts .zip / .tar.gz archives. The BCL extractors reject entries that would escape the
/// destination directory (path traversal / "zip slip").
/// </summary>
public static class ArchiveExtractor
{
    public static async Task ExtractAsync(string archive, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(destination);
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, destination, overwriteFiles: false), ct).ConfigureAwait(false);
        }
        else if (archive.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archive.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            await using var file = File.OpenRead(archive);
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gzip, destination, overwriteFiles: false, ct).ConfigureAwait(false);
        }
        else
        {
            throw new NotSupportedException($"Unsupported archive format: {Path.GetFileName(archive)}");
        }
    }
}
