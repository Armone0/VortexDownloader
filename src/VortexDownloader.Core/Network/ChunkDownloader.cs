using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using VortexDownloader.Core.Common;
using VortexDownloader.Core.Models;

namespace VortexDownloader.Core.Network;

public class ChunkDownloader
{
    private const int BufferSize = 131072; // 128 KB buffer, perfectly aligned with ArrayPool 2^17 bucket
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public static HttpClient CreateOptimizedHttpClient(bool allowInvalidCertificates = false)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 64,
            EnableMultipleHttp2Connections = true,
            InitialHttp2StreamWindowSize = 16 * 1024 * 1024, // 16 MB flow control window prevents Gigabit BDP bottleneck
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.None, // Essential for byte-range integrity
            ActivityHeadersPropagator = null // Prevents AWS S3 & CloudFront 403 Forbidden SignatureDoesNotMatch
        };

        if (allowInvalidCertificates)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true;
        }

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan // Infinite stream timeout: prevents .NET 60s silent pause bug
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");
        return client;
    }

    public static async Task DownloadChunkAsync(
        HttpClient httpClient,
        string url,
        DownloadChunk chunk,
        SpeedLimiter speedLimiter,
        Action<int>? onBytesReceived = null,
        CancellationToken cancellationToken = default,
        bool supportsRange = true,
        string? cookies = null,
        string? referrer = null,
        string? userAgent = null,
        HttpCredential? credential = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(chunk);
        ArgumentNullException.ThrowIfNull(speedLimiter);

        const int maxRetries = 3;
        int attempt = 0;

        while (true)
        {
            long posBefore = chunk.CurrentPos;
            try
            {
                await DownloadChunkInternalAsync(
                    httpClient, url, chunk, speedLimiter, onBytesReceived, cancellationToken,
                    supportsRange, cookies, referrer, userAgent, credential).ConfigureAwait(false);
                return;
            }
            // A 401 is not retried: repeating a wrong password can lock the account.
            catch (Exception ex) when (ex is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested &&
                ex is not HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
            {
                // An attempt that moved the chunk forward is not a failure streak: a flaky link that keeps making progress must not run out of retries.
                if (chunk.CurrentPos > posBefore) attempt = 0;
                if (attempt >= maxRetries - 1) throw;
                attempt++;
                int delayMs = (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }) 
                    ? attempt * 2000 
                    : attempt * 1000;
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task DownloadChunkInternalAsync(
        HttpClient httpClient,
        string url,
        DownloadChunk chunk,
        SpeedLimiter speedLimiter,
        Action<int>? onBytesReceived,
        CancellationToken cancellationToken,
        bool supportsRange = true,
        string? cookies = null,
        string? referrer = null,
        string? userAgent = null,
        HttpCredential? credential = null)
    {
        if (chunk.IsCompleted)
        {
            return;
        }

        // If chunk is already completed by position check
        if (chunk.EndPos >= 0 && chunk.CurrentPos > chunk.EndPos)
        {
            chunk.IsCompleted = true;
            return;
        }

        string? dir = Path.GetDirectoryName(chunk.TempFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        long downloadedBytesSoFar = chunk.DownloadedBytes;

        await using var fileStream = new FileStream(
            chunk.TempFilePath,
            FileMode.OpenOrCreate,
            FileAccess.Write,
            FileShare.ReadWrite,
            bufferSize: 4096, // 4 KB stream buffer: 128 KB writes bypass managed buffer directly to OS
            useAsync: true);

        // Position file pointer to current downloaded offset
        if (fileStream.Length > downloadedBytesSoFar)
        {
            fileStream.SetLength(downloadedBytesSoFar);
        }
        fileStream.Seek(downloadedBytesSoFar, SeekOrigin.Begin);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        // Browser headers & cookies forwarding
        request.Headers.Accept.ParseAdd("*/*");
        request.Headers.AcceptLanguage.ParseAdd("tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");

        if (!string.IsNullOrWhiteSpace(cookies))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookies);
        }
        if (!string.IsNullOrWhiteSpace(referrer))
        {
            request.Headers.TryAddWithoutValidation("Referer", referrer);
        }
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd(userAgent);
        }
        // Only for the credential's own origin; .NET drops it on redirects.
        request.Headers.Authorization = credential?.HeaderFor(url);

        long startByte = chunk.CurrentPos;
        if (supportsRange)
        {
            if (chunk.EndPos >= 0)
            {
                if (startByte > chunk.EndPos)
                {
                    chunk.IsCompleted = true;
                    return;
                }
                request.Headers.Range = new RangeHeaderValue(startByte, chunk.EndPos);
            }
            else if (startByte > 0)
            {
                request.Headers.Range = new RangeHeaderValue(startByte, null);
            }
        }

        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            chunk.IsCompleted = true;
            return;
        }

        // Range was requested but server returned 200 OK (ignored range): body starts at byte 0 of the file.
        if (startByte > 0 && response.StatusCode == HttpStatusCode.OK)
        {
            // Not an HttpRequestException/IOException, so the retry loop does not repeat it.
            if (chunk.StartPos > 0)
            {
                throw new InvalidOperationException(
                    $"Server ignored the Range header (200 OK) for a segment starting at byte {chunk.StartPos}; cannot download this chunk safely.");
            }
            fileStream.SetLength(0);
            fileStream.Seek(0, SeekOrigin.Begin);
            chunk.CurrentPos = chunk.StartPos;
        }

        response.EnsureSuccessStatusCode();

        await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        // A server that stops sending without closing would otherwise hang this chunk forever.
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int maxToRead = buffer.Length;
                if (chunk.EndPos >= 0)
                {
                    long remaining = chunk.EndPos - chunk.CurrentPos + 1;
                    if (remaining <= 0)
                    {
                        chunk.IsCompleted = true;
                        break;
                    }
                    maxToRead = (int)Math.Min(buffer.Length, remaining);
                }

                int bytesRead;
                stallCts.CancelAfter(StallTimeout);
                try
                {
                    bytesRead = await contentStream.ReadAsync(
                        buffer.AsMemory(0, maxToRead),
                        stallCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // IOException so the retry loop above reconnects from CurrentPos.
                    throw new IOException($"No data received for {StallTimeout.TotalSeconds:0} s; reconnecting.");
                }

                if (bytesRead == 0)
                {
                    // Stream ended
                    // CurrentPos is the next byte to write, so CurrentPos == EndPos still misses the last byte.
                    if (chunk.EndPos < 0 || chunk.CurrentPos > chunk.EndPos)
                    {
                        chunk.IsCompleted = true;
                    }
                    break;
                }

                await speedLimiter.ConsumeAsync(bytesRead, cancellationToken).ConfigureAwait(false);

                int maxBytesToWrite = bytesRead;
                if (chunk.EndPos >= 0)
                {
                    long allowedToWrite = chunk.EndPos - chunk.CurrentPos + 1;
                    if (allowedToWrite <= 0)
                    {
                        chunk.IsCompleted = true;
                        break;
                    }
                    maxBytesToWrite = (int)Math.Min(bytesRead, allowedToWrite);
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, maxBytesToWrite), cancellationToken).ConfigureAwait(false);

                chunk.CurrentPos += maxBytesToWrite;
                onBytesReceived?.Invoke(maxBytesToWrite);

                if (chunk.EndPos >= 0 && chunk.CurrentPos > chunk.EndPos)
                {
                    chunk.IsCompleted = true;
                    break;
                }
            }

            await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
