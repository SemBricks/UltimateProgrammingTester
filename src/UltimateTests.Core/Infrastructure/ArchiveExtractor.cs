using System.Formats.Tar;
using System.IO.Compression;

namespace UltimateTests.Core.Infrastructure;

/// <summary>
/// Extracts .zip / .tar.gz archives. The BCL extractors reject entries that would escape the
/// destination directory (path traversal / "zip slip") and links pointing outside it. On top of that the
/// unpacked size and the number of entries are capped, so a malformed archive cannot fill the disk.
/// </summary>
public static class ArchiveExtractor
{
    /// <summary>The largest toolchain unpacks to a few GB; this leaves plenty of room.</summary>
    public const long MaxUnpackedBytes = 12L * 1024 * 1024 * 1024;

    public const int MaxEntries = 500_000;

    public static async Task ExtractAsync(string archive, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(destination);
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() =>
            {
                using (var zip = ZipFile.OpenRead(archive))
                {
                    CheckZipLimits(zip.Entries.Count, zip.Entries.Sum(e => e.Length));
                }

                ZipFile.ExtractToDirectory(archive, destination, overwriteFiles: false);
            }, ct).ConfigureAwait(false);
        }
        else if (archive.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archive.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            await using var file = File.OpenRead(archive);
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            await using var limited = new LimitedReadStream(gzip, MaxUnpackedBytes);
            await TarFile.ExtractToDirectoryAsync(limited, destination, overwriteFiles: false, ct).ConfigureAwait(false);
        }
        else
        {
            throw new NotSupportedException($"Unsupported archive format: {Path.GetFileName(archive)}");
        }
    }

    internal static void CheckZipLimits(int entries, long unpackedBytes)
    {
        if (entries > MaxEntries || unpackedBytes > MaxUnpackedBytes)
        {
            throw new InvalidDataException(
                $"The archive is unusually large ({entries:N0} files, {unpackedBytes / (1024 * 1024):N0} MB unpacked) and was not extracted.");
        }
    }
}

/// <summary>Read-only stream that fails once more than <c>limit</c> bytes have been read (decompression-bomb guard).</summary>
internal sealed class LimitedReadStream(Stream inner, long limit) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Count(int read)
    {
        _read += read;
        if (_read > limit)
        {
            throw new InvalidDataException($"The archive unpacks to more than {limit / (1024 * 1024 * 1024)} GB and was not extracted.");
        }

        return read;
    }
}
