using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace UltimateTests.Core.Infrastructure;

public sealed record DownloadProgress(long BytesReceived, long? TotalBytes);

/// <summary>
/// HTTPS-only downloader restricted to an allow-list of official vendor hosts. Redirects are followed
/// manually so every hop is checked, and every binary download is verified against a published hash.
/// </summary>
public sealed class SecureDownloader : IDisposable
{
    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // .NET (Microsoft)
        "builds.dotnet.microsoft.com",
        "dotnetcli.blob.core.windows.net",
        "dotnetcli.azureedge.net",
        "dotnetbuilds.azureedge.net",
        "download.visualstudio.microsoft.com",
        // Rust (Rust project)
        "static.rust-lang.org",
        // Java (Eclipse Adoptium / Temurin: API on adoptium.net, binaries on GitHub releases)
        "api.adoptium.net",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        // Go (Google)
        "go.dev",
        "dl.google.com",
        // C/C++ (GitHub releases API; binaries come from the GitHub release hosts above)
        "api.github.com",
        // Node.js
        "nodejs.org",
    };

    private const int MaxRedirects = 5;
    private const long MaxTextBytes = 64L * 1024 * 1024;

    private readonly HttpClient _http;

    public SecureDownloader()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("UltimateProgrammingTester/0.1");
    }

    public static void EnsureAllowed(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new SecurityException($"Only HTTPS downloads are allowed (got '{uri}').");
        }

        if (!AllowedHosts.Contains(uri.IdnHost))
        {
            throw new SecurityException($"Host '{uri.IdnHost}' is not on the download allow-list.");
        }
    }

    public async Task<string> GetStringAsync(Uri uri, CancellationToken ct)
    {
        using var response = await SendAsync(uri, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > MaxTextBytes)
        {
            throw new InvalidDataException($"Response from {uri} is too large.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxTextBytes)
            {
                throw new InvalidDataException($"Response from {uri} is too large.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Downloads to <paramref name="destination"/> and verifies the hash; the file is deleted on mismatch.</summary>
    public async Task DownloadVerifiedAsync(
        Uri uri,
        string destination,
        HashAlgorithmName algorithm,
        string expectedHashHex,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedHashHex))
        {
            throw new SecurityException("Refusing to download without a published hash to verify against.");
        }

        using var response = await SendAsync(uri, ct).ConfigureAwait(false);
        var total = response.Content.Headers.ContentLength;
        using var hash = IncrementalHash.CreateHash(algorithm);
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var chunk = new byte[1 << 16];
                long received = 0;
                long lastReport = 0;
                int read;
                while ((read = await source.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(chunk, 0, read);
                    await target.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (received - lastReport >= 4 * 1024 * 1024)
                    {
                        lastReport = received;
                        progress?.Report(new DownloadProgress(received, total));
                    }
                }

                progress?.Report(new DownloadProgress(received, total));
            }

            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(actual, expectedHashHex.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException(
                    $"Hash mismatch for {uri}: expected {expectedHashHex.Trim()}, got {actual}. The download was discarded.");
            }
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task<HttpResponseMessage> SendAsync(Uri uri, CancellationToken ct)
    {
        var current = uri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            EnsureAllowed(current);
            var response = await _http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                continue;
            }

            try
            {
                response.EnsureSuccessStatusCode();
            }
            catch
            {
                response.Dispose();
                throw;
            }

            return response;
        }

        throw new HttpRequestException($"Too many redirects while downloading {uri}.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
