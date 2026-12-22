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
    private readonly PhoneOutbox _outbox = new();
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
        var server = new VortexSendServer(IPAddress.Loopback, _ => { }, IPAddress.IsLoopback, uploadFolder: () => inbox, onFile: _saved.Enqueue, outbox: _outbox);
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

    [Fact]
    public async Task Dispose_DuringUpload_LeavesNoPartialFile()
    {
        for (int round = 0; round < 10; round++)
        {
            var server = Start(_inbox);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(Head(server, "POST", "/upload?name=yarim.bin",
                "Content-Type: application/octet-stream\r\nContent-Length: 200000\r\n") + new string('x', 1000)));
            for (int i = 0; i < 200 && Inbox.Length == 0; i++) await Task.Delay(10);
            Assert.Equal(["yarim.bin.part"], Inbox);
            server.Dispose();
            Assert.Empty(Inbox);
        }
    }

    // ---------------------------------------------------------------- PC -> phone

    private PhoneOutboxItem Offer(string name, byte[] data)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, data);
        return _outbox.Add(path)!;
    }

    private Task<(string Head, byte[] Body)> GetAsync(string sub) => SendAsync(_server, Head(_server, "GET", sub));

    [Fact]
    public async Task Files_ListsIdNameSize_NotPath()
    {
        var item = Offer("Şema.pdf", [1, 2, 3]);
        var (head, body) = await GetAsync("/files");
        Assert.StartsWith("HTTP/1.1 200", head);
        var only = Assert.Single(JsonDocument.Parse(body).RootElement.EnumerateArray());
        Assert.Equal(["id", "name", "size"], only.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal((item.Id, "Şema.pdf", 3L), (only.GetProperty("id").GetString(), only.GetProperty("name").GetString(), only.GetProperty("size").GetInt64()));
    }

    [Fact]
    public async Task File_Downloads_WithTurkishName()
    {
        byte[] data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        var item = Offer("Şema ğ.pdf", data);
        var (head, body) = await GetAsync("/files/" + item.Id);
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Contains($"Content-Length: {data.Length}\r\n", head);
        Assert.Contains("Content-Disposition: attachment; filename=\"dosya.pdf\"; filename*=UTF-8''%C5%9Eema%20%C4%9F.pdf", head);
        Assert.Contains("X-Content-Type-Options: nosniff", head);
        Assert.Equal(data, body);
    }

    [Fact]
    public async Task File_Empty_Downloads()
    {
        var (head, body) = await GetAsync("/files/" + Offer("bos.txt", []).Id);
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Empty(body);
    }

    [Theory]
    [InlineData("/files/yok")]
    [InlineData("/files/")]
    [InlineData("/files/..%5C..%5Cx")]
    [InlineData("/files/../../x")]
    [InlineData("/baska")]
    public async Task UnknownRoutes_Are404(string sub)
    {
        Offer("a.txt", [1]);
        Assert.StartsWith("HTTP/1.1 404", (await GetAsync(sub)).Head);
    }

    [Fact]
    public async Task File_DeletedOrRemoved_Is404_AndServerLives()
    {
        var deleted = Offer("a.txt", [1]);
        File.Delete(deleted.Path);
        Assert.StartsWith("HTTP/1.1 404", (await GetAsync("/files/" + deleted.Id)).Head);

        var removed = Offer("b.txt", [1]);
        _outbox.Remove(removed.Id);
        Assert.StartsWith("HTTP/1.1 404", (await GetAsync("/files/" + removed.Id)).Head);
        Assert.StartsWith("HTTP/1.1 200", (await GetAsync("")).Head);
    }

    [Fact]
    public async Task Files_WrongToken_Is404()
    {
        var item = Offer("a.txt", [1]);
        var (head, _) = await SendAsync(_server, Head(_server, "GET", "/files/" + item.Id, token: new string('0', 32)));
        Assert.StartsWith("HTTP/1.1 404", head);
    }

    [Fact]
    public async Task Icon_IsServedOnlyWithTheToken()
    {
        var (head, body) = await GetAsync("/icon.png");
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Contains("Content-Type: image/png", head);
        Assert.True(body.AsSpan().StartsWith<byte>([0x89, (byte)'P', (byte)'N', (byte)'G']));
        Assert.StartsWith("HTTP/1.1 404", (await SendAsync(_server, Head(_server, "GET", "/icon.png", token: new string('0', 32)))).Head);
    }

    [Fact]
    public void Outbox_IgnoresFoldersAndDuplicates()
    {
        Assert.Null(_outbox.Add(_root));
        Assert.Null(_outbox.Add(Path.Combine(_root, "yok.txt")));
        var item = Offer("a.txt", [1]);
        Assert.Null(_outbox.Add(item.Path.ToUpperInvariant()));
        Assert.Equal([item], _outbox.Items);
    }

    [Fact]
    public async Task Page_ScriptUsesFreshNonce_AndKeepsLinkForm()
    {
        async Task<string> NonceAsync()
        {
            var (head, body) = await GetAsync("");
            string page = Encoding.UTF8.GetString(body);
            string nonce = System.Text.RegularExpressions.Regex.Match(head, "script-src 'nonce-([^']+)'").Groups[1].Value;
            Assert.NotEmpty(nonce);
            Assert.Contains("connect-src 'self'", head);
            Assert.Contains($"<script nonce=\"{nonce}\">", page);
            Assert.Contains("<form method=\"post\">", page);
            Assert.DoesNotContain("innerHTML", page);
            // Chromium cancels <a download> when the certificate warning was clicked through; a plain link works.
            Assert.DoesNotContain("'download'", page);
            Assert.DoesNotMatch(@"\{(token|nonce|maxUrl|maxFile)\}", page);
            return nonce;
        }
        Assert.NotEqual(await NonceAsync(), await NonceAsync());
    }
}
