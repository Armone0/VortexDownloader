using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VortexDownloader.Core.Network;

namespace VortexDownloader.Tests;

/// <summary>File transfer between phone and PC. Plain HTTP on loopback; TLS is covered by VortexSendServerTests.</summary>
public sealed class VortexSendFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vortex-send-" + Guid.NewGuid().ToString("N"));
    private readonly string _inbox;
    private readonly ConcurrentQueue<string> _saved = new();
    private readonly VortexSendServer _server;

    public VortexSendFilesTests()
    {
        _inbox = Path.Combine(_root, "Telefon");
        Directory.CreateDirectory(_root);
        _server = Start(_inbox);
    }

    public void Dispose()
    {
        _server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private VortexSendServer Start(string inbox)
    {
        var server = new VortexSendServer(IPAddress.Loopback, _ => { }, IPAddress.IsLoopback, uploadFolder: () => inbox, onFile: _saved.Enqueue);
        server.Start();
        return server;
    }

    private string[] Inbox => Directory.Exists(_inbox) ? Directory.GetFiles(_inbox).Select(f => Path.GetFileName(f)!).Order().ToArray() : [];

    private static string Head(VortexSendServer s, string method, string sub, string extra = "", string? token = null) =>
        $"{method} /s/{token ?? s.Token}{sub} HTTP/1.1\r\nHost: 127.0.0.1:{s.Port}\r\n{extra}\r\n";

    private static async Task<(string Head, byte[] Body)> SendAsync(VortexSendServer server, string head, byte[]? body = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await stream.WriteAsync(Encoding.UTF8.GetBytes(head), cts.Token);
        if (body != null) await stream.WriteAsync(body, cts.Token);
        client.Client.Shutdown(SocketShutdown.Send);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cts.Token);
        byte[] all = ms.ToArray();
        int end = all.AsSpan().IndexOf("\r\n\r\n"u8);
        return end < 0 ? ("", all) : (Encoding.UTF8.GetString(all, 0, end), all[(end + 4)..]);
    }

    private Task<(string Head, byte[] Body)> UploadAsync(string name, byte[] data, VortexSendServer? server = null) =>
        SendAsync(server ?? _server, Head(server ?? _server, "POST", "/upload?name=" + Uri.EscapeDataString(name),
            $"Content-Type: application/octet-stream\r\nContent-Length: {data.Length}\r\n"), data);

    // ---------------------------------------------------------------- phone -> PC

    [Fact]
    public async Task Upload_SavesFileAndNotifies()
    {
        byte[] data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        var (head, _) = await UploadAsync("rapor.pdf", data);
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Equal(["rapor.pdf"], Inbox);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(_inbox, "rapor.pdf")));
        Assert.Equal([Path.Combine(_inbox, "rapor.pdf")], _saved);
    }

    [Fact]
    public async Task Upload_SameName_KeepsBoth_AndReturnsWhereItWasSaved()
    {
        await UploadAsync("a.pdf", [1]);
        var (_, body) = await UploadAsync("a.pdf", [2]);
        Assert.Equal(["a (1).pdf", "a.pdf"], Inbox);
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(_inbox, "a.pdf")));

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal("a (1).pdf", json.GetProperty("name").GetString());
        Assert.Equal(Path.Combine(Path.GetFileName(_root), "Telefon"), json.GetProperty("folder").GetString());
    }

    [Theory]
    [InlineData("..\\..\\x.txt")]
    [InlineData("../../x.txt")]
    [InlineData("C:\\x.txt")]
    [InlineData("x.txt:gizli")]
    [InlineData("CON.txt")]
    [InlineData("")]
    public async Task Upload_UnsafeNames_StayInFolder(string name)
    {
        var (head, _) = await UploadAsync(name, [1, 2, 3]);
        Assert.StartsWith("HTTP/1.1 200", head);
        string file = Assert.Single(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
        Assert.Equal(_inbox, Path.GetDirectoryName(file));
        Assert.Equal(3, new FileInfo(file).Length);
    }

    [Fact]
    public async Task Upload_TurkishName_IsKept()
    {
        await UploadAsync("Şema ğüı.pdf", [1]);
        Assert.Equal(["Şema ğüı.pdf"], Inbox);
    }

    [Fact]
    public async Task Upload_LongName_IsShortened()
    {
        var (head, _) = await UploadAsync(new string('a', 300) + ".pdf", [1]);
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.EndsWith("a.pdf", Assert.Single(Inbox));
    }

    [Fact]
    public async Task Upload_Empty_IsSaved()
    {
        await UploadAsync("bos.txt", []);
        Assert.Equal(["bos.txt"], Inbox);
    }

    [Fact]
    public async Task Upload_Aborted_LeavesNothing()
    {
        await SendAsync(_server, Head(_server, "POST", "/upload?name=yarim.bin",
            "Content-Type: application/octet-stream\r\nContent-Length: 200000\r\n"), new byte[100000]);
        for (int i = 0; i < 100 && _server.ActiveConnections != 0; i++) await Task.Delay(20);
        Assert.Empty(Inbox);
        Assert.Empty(_saved);
    }

    [Theory]
    [InlineData("Content-Type: application/octet-stream\r\nContent-Length: 2147483649\r\n", "413")]
    [InlineData("Content-Type: application/octet-stream\r\n", "411")]
    [InlineData("Content-Type: text/plain\r\nContent-Length: 0\r\n", "415")]
    [InlineData("Content-Type: application/octet-stream\r\nContent-Length: 0\r\nOrigin: http://evil.example\r\n", "403")]
    public async Task Upload_BadRequests_AreRejected(string headers, string status)
    {
        var (head, _) = await SendAsync(_server, Head(_server, "POST", "/upload?name=a", headers));
        Assert.StartsWith("HTTP/1.1 " + status, head);
        Assert.Empty(Inbox);
    }

    [Fact]
    public async Task Upload_WrongToken_Is404()
    {
        var (head, _) = await SendAsync(_server, Head(_server, "POST", "/upload?name=a",
            "Content-Type: application/octet-stream\r\nContent-Length: 0\r\n", new string('0', 32)));
        Assert.StartsWith("HTTP/1.1 404", head);
        Assert.Empty(Inbox);
    }

    [Fact]
    public async Task Upload_FolderNotWritable_Is507()
    {
        string blocked = Path.Combine(_root, "dosya");
        File.WriteAllText(blocked, "");
        using var server = Start(blocked);
        var (head, _) = await UploadAsync("a.txt", [1], server);
        Assert.StartsWith("HTTP/1.1 507", head);
        var (page, _) = await SendAsync(server, Head(server, "GET", ""));
        Assert.StartsWith("HTTP/1.1 200", page);
    }
}
