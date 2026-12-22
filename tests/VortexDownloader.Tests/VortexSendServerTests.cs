using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using VortexDownloader.Core.Network;

namespace VortexDownloader.Tests;

public class VortexSendServerTests : IDisposable
{
    private readonly ConcurrentQueue<string> _received = new();
    private readonly VortexSendServer _server;

    public VortexSendServerTests()
    {
        // Loopback stands in for the LAN; the private-address check is injected.
        _server = new VortexSendServer(IPAddress.Loopback, _received.Enqueue, IPAddress.IsLoopback);
        _server.Start();
    }

    public void Dispose() => _server.Dispose();

    private string Host => $"127.0.0.1:{_server.Port}";
    private string TokenPath => $"/s/{_server.Token}";

    private async Task<string> SendRawAsync(string request, VortexSendServer? server = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, (server ?? _server).Port);
        var stream = client.GetStream();
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            // The server may drop us (cap, disallowed client) before or while we write.
            await stream.WriteAsync(Encoding.UTF8.GetBytes(request), cts.Token);
            client.Client.Shutdown(SocketShutdown.Send);
            await stream.CopyToAsync(ms, cts.Token);
        }
        catch (Exception e) when (e is IOException or SocketException) { }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private Task<string> PostAsync(string path, string contentType, string body) => SendRawAsync(
        $"POST {path} HTTP/1.1\r\nHost: {Host}\r\nContent-Type: {contentType}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");

    private async Task WaitForIdleAsync()
    {
        for (int i = 0; i < 100 && _server.ActiveConnections != 0; i++) await Task.Delay(50);
        Assert.Equal(0, _server.ActiveConnections);
    }

    [Fact]
    public async Task FormPost_WithValidToken_InvokesCallback()
    {
        string resp = await PostAsync(TokenPath, "application/x-www-form-urlencoded", "url=" + Uri.EscapeDataString("https://example.com/file.zip"));
        Assert.StartsWith("HTTP/1.1 200", resp);
        Assert.Contains("Gönderildi", resp);
        Assert.Equal(new[] { "https://example.com/file.zip" }, _received);
    }

    [Fact]
    public async Task JsonPost_WithValidToken_InvokesCallback()
    {
        string resp = await PostAsync(TokenPath, "application/json; charset=utf-8", "{\"url\":\"http://example.com/a.iso\"}");
        Assert.StartsWith("HTTP/1.1 200", resp);
        Assert.Contains("\"sent\"", resp);
        Assert.Equal(new[] { "http://example.com/a.iso" }, _received);
    }

    [Fact]
    public async Task Get_ServesPageWithSecurityHeaders()
    {
        string resp = await SendRawAsync($"GET {TokenPath} HTTP/1.1\r\nHost: {Host}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", resp);
        Assert.Contains("Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; form-action 'self'", resp);
        Assert.Contains("X-Content-Type-Options: nosniff", resp);
        Assert.Contains("Cache-Control: no-store", resp);
        Assert.Contains("Connection: close", resp);
        Assert.Contains("<form method=\"post\">", resp);
    }

    [Fact]
    public async Task WrongToken_Returns404_AndDoesNotInvokeCallback()
    {
        string resp = await PostAsync("/s/" + new string('0', 32), "application/x-www-form-urlencoded", "url=https%3A%2F%2Fexample.com%2F");
        Assert.StartsWith("HTTP/1.1 404", resp);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task ManyWrongTokens_DoNotLockOutValidToken()
    {
        for (int i = 0; i < 20; i++)
            await SendRawAsync($"GET /s/bad{i} HTTP/1.1\r\nHost: {Host}\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 200", await SendRawAsync($"GET {TokenPath} HTTP/1.1\r\nHost: {Host}\r\n\r\n"));
    }

    [Fact]
    public async Task WrongHost_IsRejected()
    {
        string resp = await SendRawAsync($"GET {TokenPath} HTTP/1.1\r\nHost: evil.example:{_server.Port}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", resp);
    }

    [Fact]
    public async Task ForeignOrigin_IsRejected()
    {
        string body = "url=https%3A%2F%2Fexample.com%2F";
        string resp = await SendRawAsync(
            $"POST {TokenPath} HTTP/1.1\r\nHost: {Host}\r\nOrigin: http://evil.example\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: {body.Length}\r\n\r\n{body}");
        Assert.StartsWith("HTTP/1.1 403", resp);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task OversizedHeaders_AreRejected()
    {
        string resp = await SendRawAsync($"GET {TokenPath} HTTP/1.1\r\nHost: {Host}\r\nX-Pad: {new string('a', VortexSendServer.MaxHeaderBytes)}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 431", resp);
    }

    [Fact]
    public async Task OversizedBody_IsRejected()
    {
        string body = "url=https%3A%2F%2Fexample.com%2F" + new string('a', VortexSendServer.MaxBodyBytes);
        string resp = await PostAsync(TokenPath, "application/x-www-form-urlencoded", body);
        Assert.StartsWith("HTTP/1.1 413", resp);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task ChunkedBody_IsRejected()
    {
        string resp = await SendRawAsync($"POST {TokenPath} HTTP/1.1\r\nHost: {Host}\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\n\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", resp);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://example.com/a")]
    [InlineData("not a url")]
    public async Task NonHttpUrl_IsRejected(string url)
    {
        string resp = await PostAsync(TokenPath, "application/x-www-form-urlencoded", "url=" + Uri.EscapeDataString(url));
        Assert.StartsWith("HTTP/1.1 400", resp);
        Assert.Empty(_received);
    }

    [Theory]
    [InlineData("https://example.com/a.zip", true)]
    [InlineData("  http://example.com/a  ", true)]
    [InlineData("HTTPS://EXAMPLE.COM/", true)]
    [InlineData("https://user:pass@example.com/", false)]
    [InlineData("https://example.com/a\nb", false)]
    [InlineData("data:text/html,hi", false)]
    [InlineData("/relative/path", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryValidateUrl_AcceptsOnlyHttpAndHttps(string? raw, bool expected)
    {
        Assert.Equal(expected, VortexSendServer.TryValidateUrl(raw, out _));
    }

    [Fact]
    public void TryValidateUrl_RejectsOverlongUrl()
    {
        Assert.False(VortexSendServer.TryValidateUrl("https://example.com/" + new string('a', VortexSendServer.MaxUrlLength), out _));
    }

    [Theory]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("::ffff:192.168.1.20", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("172.15.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::1", false)]
    public void IsPrivateAddress_AllowsOnlyRfc1918(string address, bool expected)
    {
        Assert.Equal(expected, VortexSendServer.IsPrivateAddress(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task DisallowedClient_GetsNoResponse()
    {
        var received = new ConcurrentQueue<string>();
        using var server = new VortexSendServer(IPAddress.Loopback, received.Enqueue, _ => false);
        server.Start();
        string body = "url=https%3A%2F%2Fexample.com%2F";
        string resp = await SendRawAsync(
            $"POST /s/{server.Token} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: {body.Length}\r\n\r\n{body}", server);
        Assert.Equal("", resp);
        Assert.Empty(received);
    }

    [Fact]
    public void Pages_EscapeHtml()
    {
        string sent = VortexSendServer.BuildSentPage("https://x/\"><script>alert(1)</script>", "tok\"en");
        Assert.DoesNotContain("<script>", sent);
        Assert.Contains("&lt;script&gt;", sent);
        Assert.DoesNotContain("tok\"en", sent);

        string error = VortexSendServer.BuildErrorPage("<img src=x onerror=alert(1)>");
        Assert.DoesNotContain("<img", error);
    }

    [Fact]
    public async Task Dispose_StopsServerAndReleasesPort()
    {
        var server = new VortexSendServer(IPAddress.Loopback, _ => { }, IPAddress.IsLoopback);
        server.Start();
        int port = server.Port;
        server.Dispose();
        server.Dispose(); // idempotent

        using (var client = new TcpClient())
            await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));

        var rebind = new TcpListener(IPAddress.Loopback, port);
        rebind.Start();
        rebind.Stop();
    }

    [Fact]
    public async Task ManyRequests_LeaveNoOpenConnections()
    {
        for (int i = 0; i < 40; i++)
            await PostAsync(TokenPath, "application/x-www-form-urlencoded", $"url=https%3A%2F%2Fexample.com%2F{i}");

        // Burst above the connection cap: extra connections are dropped, none leak.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SendRawAsync($"GET {TokenPath} HTTP/1.1\r\nHost: {Host}\r\n\r\n")));

        await WaitForIdleAsync();
        Assert.Equal(40, _received.Count);
    }

    [Fact]
    public async Task ConnectionCap_DropsExtraClients()
    {
        var idle = new List<TcpClient>();
        try
        {
            for (int i = 0; i < VortexSendServer.MaxConnections; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, _server.Port);
                idle.Add(c);
            }
            for (int i = 0; i < 100 && _server.ActiveConnections < VortexSendServer.MaxConnections; i++) await Task.Delay(20);
            Assert.Equal(VortexSendServer.MaxConnections, _server.ActiveConnections);

            string resp = await SendRawAsync($"GET {TokenPath} HTTP/1.1\r\nHost: {Host}\r\n\r\n");
            Assert.Equal("", resp);
        }
        finally
        {
            foreach (var c in idle) c.Dispose();
        }
        await WaitForIdleAsync();
    }

    // ---------------------------------------------------------------- persistent identity + TLS

    private static VortexSendServer StartTls(X509Certificate2 cert, int port = 0, string? token = null)
    {
        var server = new VortexSendServer(IPAddress.Loopback, _ => { }, IPAddress.IsLoopback, port, token, cert);
        server.Start();
        return server;
    }

    private static async Task<(string Response, string Thumbprint)> SendTlsAsync(VortexSendServer server, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync("127.0.0.1");
        await tls.WriteAsync(Encoding.UTF8.GetBytes(request));
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await tls.CopyToAsync(ms, cts.Token);
        return (Encoding.UTF8.GetString(ms.ToArray()), PhoneCertificate.Fingerprint(new X509Certificate2(tls.RemoteCertificate!)));
    }

    [Fact]
    public void FixedPortAndToken_AreUsed()
    {
        using var cert = PhoneCertificate.Load(PhoneCertificate.CreatePfx())!;
        int port;
        using (var probe = StartTls(cert)) port = probe.Port;
        string token = PhoneCertificate.NewToken();
        using var server = StartTls(cert, port, token);
        Assert.Equal($"https://127.0.0.1:{port}/s/{token}", server.Url);
        Assert.Matches("^[0-9a-f]{32}$", token);
    }

    [Fact]
    public async Task Tls_ServesPage()
    {
        using var cert = PhoneCertificate.Load(PhoneCertificate.CreatePfx())!;
        using var server = StartTls(cert);
        var (response, thumbprint) = await SendTlsAsync(server, $"GET /s/{server.Token} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", response);
        Assert.EndsWith("</html>", response.TrimEnd());
        Assert.Equal(PhoneCertificate.Fingerprint(cert), thumbprint);
    }

    [Fact]
    public async Task Tls_PlainHttpClient_GetsNothing()
    {
        using var cert = PhoneCertificate.Load(PhoneCertificate.CreatePfx())!;
        using var server = StartTls(cert);
        string response = await SendRawAsync($"GET /s/{server.Token} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n\r\n", server);
        Assert.DoesNotContain("HTTP/1.1", response);
    }

    [Fact]
    public async Task Tls_StalledHandshake_ReleasesSlot()
    {
        using var cert = PhoneCertificate.Load(PhoneCertificate.CreatePfx())!;
        using var server = StartTls(cert);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        for (int i = 0; i < 100 && server.ActiveConnections == 0; i++) await Task.Delay(20);
        Assert.Equal(1, server.ActiveConnections);
        for (int i = 0; i < 70 && server.ActiveConnections != 0; i++) await Task.Delay(100);
        Assert.Equal(0, server.ActiveConnections);
    }

    [Theory]
    [InlineData("http", "HTTP/1.1 403")]
    [InlineData("https", "HTTP/1.1 200")]
    public async Task Tls_OriginMustBeHttps(string scheme, string expected)
    {
        using var cert = PhoneCertificate.Load(PhoneCertificate.CreatePfx())!;
        using var server = StartTls(cert);
        string body = "url=https%3A%2F%2Fexample.com%2F";
        var (response, _) = await SendTlsAsync(server,
            $"POST /s/{server.Token} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nOrigin: {scheme}://127.0.0.1:{server.Port}\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: {body.Length}\r\n\r\n{body}");
        Assert.StartsWith(expected, response);
    }

    [Fact]
    public void Certificate_RoundTrips()
    {
        string pfx = PhoneCertificate.CreatePfx();
        using var first = PhoneCertificate.Load(pfx)!;
        using var second = PhoneCertificate.Load(pfx)!;
        Assert.Equal(PhoneCertificate.Fingerprint(first), PhoneCertificate.Fingerprint(second));
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", PhoneCertificate.Fingerprint(first));
        Assert.Null(PhoneCertificate.Load("bozuk"));
        Assert.Null(PhoneCertificate.Load(null));
    }

    [Fact]
    public async Task Dispose_WithOpenConnection_FreesThePortForAnImmediateRestart()
    {
        using var cert = PhoneCertificate.Load(PhoneCertificate.CreatePfx())!;
        var first = StartTls(cert);
        int port = first.Port;
        using var stalled = new TcpClient();
        await stalled.ConnectAsync(IPAddress.Loopback, port);
        for (int i = 0; i < 100 && first.ActiveConnections == 0; i++) await Task.Delay(20);

        first.Dispose();
        Assert.Equal(0, first.ActiveConnections);
        using var second = StartTls(cert, port);
        var (response, _) = await SendTlsAsync(second, $"GET /s/{second.Token} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", response);
    }

    [Fact]
    public async Task Tls_WorksAfterTheSameCertificateIsReloaded()
    {
        string pfx = PhoneCertificate.CreatePfx();
        for (int i = 0; i < 3; i++)
        {
            using var cert = PhoneCertificate.Load(pfx)!;
            using var server = StartTls(cert);
            var (response, _) = await SendTlsAsync(server, $"GET /s/{server.Token} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200", response);
        }
    }
}
