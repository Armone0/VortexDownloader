using System.IO;
using System.Net;
using System.Net.Http;
using VortexDownloader.Core.Common;
using VortexDownloader.Core.Models;
using VortexDownloader.Core.Network;
using Xunit;

namespace VortexDownloader.Tests;

public class ChunkEndOfStreamTests
{
    /// <summary>Answers every request with 206 and a body that ends cleanly after <paramref name="bodyLength"/> bytes.</summary>
    private sealed class ShortBodyHandler(int bodyLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[bodyLength])
            });
    }

    [Theory]
    [InlineData(99)] // exactly one byte short: CurrentPos == EndPos when the stream ends
    [InlineData(50)]
    public async Task StreamEndsBeforeEndPos_ChunkIsNotMarkedCompleted(int bodyLength)
    {
        string path = Path.Combine(Path.GetTempPath(), "vortex_eos_" + Guid.NewGuid().ToString("N") + ".bin");
        var chunk = new DownloadChunk { StartPos = 0, CurrentPos = 0, EndPos = 99, TempFilePath = path };
        try
        {
            using var client = new HttpClient(new ShortBodyHandler(bodyLength));
            await ChunkDownloader.DownloadChunkAsync(client, "http://127.0.0.1/file.bin", chunk, new SpeedLimiter(0));

            Assert.Equal(bodyLength, chunk.CurrentPos);
            Assert.False(chunk.IsCompleted, "a chunk missing bytes must not be marked complete");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task StreamDeliversWholeRange_ChunkIsCompleted()
    {
        string path = Path.Combine(Path.GetTempPath(), "vortex_eos_" + Guid.NewGuid().ToString("N") + ".bin");
        var chunk = new DownloadChunk { StartPos = 0, CurrentPos = 0, EndPos = 99, TempFilePath = path };
        try
        {
            using var client = new HttpClient(new ShortBodyHandler(100));
            await ChunkDownloader.DownloadChunkAsync(client, "http://127.0.0.1/file.bin", chunk, new SpeedLimiter(0));

            Assert.True(chunk.IsCompleted);
            Assert.Equal(100, new FileInfo(path).Length);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
