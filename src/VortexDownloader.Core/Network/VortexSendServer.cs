using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using VortexDownloader.Core.Common;

namespace VortexDownloader.Core.Network;

/// <summary>
/// "Vortex Send": a tiny HTTP/1.1 server on the LAN that lets a phone swap files with the PC and hand it links.
/// The app always runs it over HTTPS with its own certificate. Every link still has to be confirmed on the PC.
/// Defenses: random 128-bit path token (constant-time compare; no lockout, which would let any LAN device switch it off),
/// RFC1918 clients only, strict size/time/connection caps, no keep-alive, escaped HTML, strict CSP.
/// </summary>
public sealed class VortexSendServer : IDisposable
{
    public const int MaxHeaderBytes = 8 * 1024;
    public const int MaxBodyBytes = 8 * 1024;
    public const int MaxUrlLength = 4 * 1024;
    public const int MaxConnections = 8;
    public const long MaxUploadBytes = 2L * 1024 * 1024 * 1024;
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    /// <summary>File bodies have no total limit, only this one between two reads or writes.</summary>
    public static readonly TimeSpan TransferIdleTimeout = TimeSpan.FromSeconds(30);

    private const string Csp = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    private readonly TcpListener _listener;
    private readonly IPAddress _bindAddress;
    private readonly Action<string> _onUrl;
    private readonly Func<IPAddress, bool> _isAllowedClient;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _tokenBytes;
    private readonly X509Certificate2? _certificate;
    private readonly string _scheme;
    private readonly Func<string>? _uploadFolder;
    private readonly Action<string>? _onFile;
    private readonly PhoneOutbox _outbox;
    private string _expectedHost = "";
    private Task? _acceptLoop;
    private int _active;
    private int _disposed;

    public string Token { get; }
    public int Port { get; private set; }
    public string Url => $"{_scheme}://{_expectedHost}/s/{Token}";
    public int ActiveConnections => Volatile.Read(ref _active);

    /// <param name="isAllowedClient">Client address filter; defaults to <see cref="IsPrivateAddress"/>. Tests inject a loopback filter.</param>
    /// <param name="port">0 picks a free port.</param>
    /// <param name="certificate">Owned by the caller. Without one the server speaks plain HTTP, which only tests do.</param>
    /// <param name="uploadFolder">Where files from the phone go; asked per upload. Null turns uploads off.</param>
    /// <param name="onFile">Full path of a finished upload, from a worker thread.</param>
    public VortexSendServer(IPAddress bindAddress, Action<string> onUrl, Func<IPAddress, bool>? isAllowedClient = null,
        int port = 0, string? token = null, X509Certificate2? certificate = null,
        Func<string>? uploadFolder = null, Action<string>? onFile = null, PhoneOutbox? outbox = null)
    {
        _bindAddress = bindAddress;
        _onUrl = onUrl;
        _isAllowedClient = isAllowedClient ?? IsPrivateAddress;
        _certificate = certificate;
        _uploadFolder = uploadFolder;
        _onFile = onFile;
        _outbox = outbox ?? new PhoneOutbox();
        _scheme = certificate == null ? "http" : "https";
        Token = token ?? PhoneCertificate.NewToken();
        _tokenBytes = Encoding.ASCII.GetBytes(Token);
        _listener = new TcpListener(bindAddress, port) { ExclusiveAddressUse = true };
    }

    public void Start()
    {
        _listener.Start(MaxConnections);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _expectedHost = $"{_bindAddress}:{Port}";
        var ct = _cts.Token;
        // Task.Run: keep the loop off the UI SynchronizationContext so Dispose can wait for it without deadlocking.
        _acceptLoop = Task.Run(() => AcceptLoopAsync(ct));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _listener.Dispose();
        try { _acceptLoop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        // Cancelled transfers still have to delete their .part file and let go of the port.
        SpinWait.SpinUntil(() => ActiveConnections == 0, TimeSpan.FromSeconds(2));
        _cts.Dispose();
    }

    // ---------------------------------------------------------------- helpers (public for tests)

    /// <summary>True for RFC1918 IPv4 addresses (10/8, 172.16/12, 192.168/16), including IPv4-mapped IPv6.</summary>
    public static bool IsPrivateAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>The private IPv4 address of the first active interface that has a default gateway, or null.</summary>
    public static IPAddress? FindLanAddress()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var props = nic.GetIPProperties();
            if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
            var address = props.UnicastAddresses.Select(u => u.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && IsPrivateAddress(a));
            if (address != null) return address;
        }
        return null;
    }

    /// <summary>Accepts only absolute http/https URLs up to <see cref="MaxUrlLength"/> chars, without user-info or control chars.</summary>
    public static bool TryValidateUrl(string? raw, out string url)
    {
        url = "";
        raw = raw?.Trim();
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxUrlLength || raw.Any(char.IsControl)) return false;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        url = uri.AbsoluteUri;
        return url.Length <= MaxUrlLength;
    }

    /// <summary>The phone page: send files, take files from the PC, send a link. <paramref name="token"/> and <paramref name="nonce"/> are our own random strings.</summary>
    public static string BuildPage(string token, string nonce) => PhonePage
        .Replace("{token}", token).Replace("{nonce}", nonce)
        .Replace("{maxUrl}", MaxUrlLength.ToString()).Replace("{maxFile}", MaxUploadBytes.ToString());

    private const string PhonePage = """
        <!doctype html><html lang="tr"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1"><title>Vortex</title>
        <style>
        body{font:16px/1.5 system-ui,sans-serif;background:#0f172a;color:#e2e8f0;margin:0;padding:20px}
        main{max-width:480px;margin:0 auto}
        header{display:flex;justify-content:space-between;align-items:center}
        h1{font-size:22px;margin:0}h2{font-size:16px;margin:28px 0 4px}
        #state{font-size:13px;padding:4px 10px;border-radius:8px;background:#14532d;color:#bbf7d0}
        #state.off{background:#7f1d1d;color:#fecaca}
        [hidden]{display:none!important}
        #pick{position:absolute;opacity:0;width:1px;height:1px}
        .pick{display:block;margin-top:16px;padding:26px 16px;border-radius:14px;background:#4f46e5;color:#fff;text-align:center;font-size:19px;font-weight:600}
        .pick small{display:block;font-size:14px;font-weight:400}
        #pick:focus-visible+.pick,a:focus-visible,button:focus-visible,summary:focus-visible{outline:3px solid #fbbf24;outline-offset:2px}
        ul{list-style:none;margin:0;padding:0}
        li{display:flex;justify-content:space-between;align-items:center;gap:12px;padding:12px 0;border-bottom:1px solid #334155}
        .n{min-width:0;overflow-wrap:anywhere}.s{display:block;font-size:14px;color:#94a3b8}.ok{color:#86efac}.bad{color:#fca5a5}
        progress{width:100%;height:6px;accent-color:#818cf8}
        .get{flex:none;padding:10px 16px;border-radius:10px;background:#1e293b;border:1px solid #475569;color:#c7d2fe;text-decoration:none}
        details{margin-top:28px;color:#94a3b8}summary{padding:8px 0}
        input[type=url],button{width:100%;box-sizing:border-box;font-size:17px;padding:14px;border-radius:10px;border:1px solid #334155;margin-top:10px}
        input[type=url]{background:#1e293b;color:#e2e8f0}button{background:#4f46e5;color:#fff;border:0;font-weight:600}
        </style></head><body><main>
        <header><h1>Vortex</h1><span id="state" role="status">PC'ye bağlı</span></header>
        <input id="pick" type="file" multiple><label class="pick" for="pick">Dosya seç<small>Seçince hemen gönderilir</small></label>
        <ul id="sent" aria-live="polite"></ul>
        <h2>PC'den gelenler</h2><ul id="files"></ul>
        <p id="none" class="s">PC'de Vortex'in Telefon penceresine dosya bırak, burada çıkar.</p>
        <details><summary>Bağlantı gönder</summary><p>İndirme bilgisayarda onaylanınca başlar.</p>
        <form method="post"><input name="url" type="url" inputmode="url" aria-label="Bağlantı" required maxlength="{maxUrl}" placeholder="https://…" autocomplete="off"><button type="submit">Gönder</button><p id="linkInfo" class="s" role="status"></p></form></details>
        </main><script nonce="{nonce}">
        const base='/s/{token}',$=id=>document.getElementById(id),queue=[];let busy=false,shown='';
        const el=(tag,cls,text)=>{const e=document.createElement(tag);if(cls)e.className=cls;if(text!=null)e.textContent=text;return e};
        const size=n=>n<1024?n+' B':n<1048576?(n/1024).toFixed(0)+' KB':n<1073741824?(n/1048576).toFixed(1).replace('.',',')+' MB':(n/1073741824).toFixed(2).replace('.',',')+' GB';
        const online=ok=>{$('state').textContent=ok?"PC'ye bağlı":'Bağlantı yok';$('state').className=ok?'':'off'};
        $('pick').onchange=e=>{for(const file of e.target.files){
          const row=el('li'),box=el('div','n',file.name),info=el('span','s','Sırada');box.style.flex='1';box.append(info);row.append(box);$('sent').prepend(row);queue.push({file,box,info})}
          e.target.value='';next()};
        function next(){
          if(busy||!queue.length)return;busy=true;
          const {file,box,info}=queue.shift(),bar=el('progress'),x=new XMLHttpRequest();
          const done=(cls,text)=>{bar.remove();info.className='s '+cls;info.textContent=text;busy=false;next()};
          if(file.size>{maxFile})return done('bad','Dosya 2 GB sınırından büyük.');
          bar.max=1;bar.value=0;bar.setAttribute('aria-label',file.name);box.append(bar);info.textContent='Gönderiliyor';
          x.open('POST',base+'/upload?name='+encodeURIComponent(file.name));
          x.setRequestHeader('Content-Type','application/octet-stream');
          x.upload.onprogress=e=>{if(e.total){bar.value=e.loaded/e.total;info.textContent='%'+Math.floor(100*e.loaded/e.total)}};
          x.onload=()=>{online(true);if(x.status!==200)return done('bad',x.status===507?"PC'ye yazılamadı. Diskte yer olduğundan emin ol.":'Gönderilemedi. Tekrar dene.');
            const r=JSON.parse(x.responseText);done('ok',"✓ PC'de: "+r.folder+(r.name===file.name?'':'\\'+r.name))};
          x.onerror=()=>{online(false);done('bad','Bağlantı koptu. Tekrar dene.')};
          x.send(file)}
        document.forms[0].onsubmit=async e=>{
          e.preventDefault();const input=e.target.url,info=$('linkInfo');info.className='s';info.textContent='Gönderiliyor';
          try{const r=await fetch(base,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({url:input.value})});
            if(r.ok){input.value='';info.className='s ok';info.textContent='✓ Gönderildi, bilgisayarda onayla.'}
            else{info.className='s bad';info.textContent='Yalnızca http:// veya https:// bağlantıları gönderilebilir.'}
          }catch{info.className='s bad';info.textContent='Bağlantı koptu. Tekrar dene.'}};
        async function refresh(){
          if(document.hidden)return;
          try{const r=await fetch(base+'/files',{cache:'no-store'});if(!r.ok)throw 0;const text=await r.text();online(true);
            if(text===shown)return;shown=text;const list=JSON.parse(text);$('none').hidden=list.length>0;
            $('files').replaceChildren(...list.map(f=>{const row=el('li'),box=el('div','n',f.name),get=el('a','get','İndir');box.append(el('span','s',size(f.size)));
              get.href=base+'/files/'+f.id;get.setAttribute('download','');get.setAttribute('aria-label',f.name+' indir');row.append(box,get);return row}))
          }catch{if(!busy)online(false)}}
        refresh();setInterval(refresh,5000);document.addEventListener('visibilitychange',refresh);
        </script></body></html>
        """;

    public static string BuildSentPage(string url, string token) => Page("Gönderildi",
        "<h1>Gönderildi ✓</h1><p>Bilgisayarda onayla.</p><p class=\"u\">" + WebUtility.HtmlEncode(url) + "</p>" +
        "<p><a href=\"" + WebUtility.HtmlEncode(token) + "\">Başka bağlantı gönder</a></p>");

    public static string BuildErrorPage(string message) => Page("Hata",
        "<h1>Gönderilemedi</h1><p>" + WebUtility.HtmlEncode(message) + "</p>");

    private static string Page(string title, string body) =>
        "<!doctype html><html lang=\"tr\"><head><meta charset=\"utf-8\">" +
        "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>" + WebUtility.HtmlEncode(title) + "</title>" +
        "<style>body{font-family:system-ui,sans-serif;background:#0f172a;color:#e2e8f0;margin:0;padding:24px}" +
        "main{max-width:480px;margin:0 auto}h1{font-size:22px}input,button{width:100%;box-sizing:border-box;font-size:17px;" +
        "padding:14px;border-radius:10px;border:1px solid #334155;margin-top:10px}input{background:#1e293b;color:#e2e8f0}" +
        "button{background:#6366f1;color:#fff;border:0;font-weight:600}.u{word-break:break-all;color:#94a3b8}a{color:#a5b4fc}</style>" +
        "</head><body><main>" + body + "</main></body></html>";

    // ---------------------------------------------------------------- connection handling

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }

            if (Interlocked.Increment(ref _active) > MaxConnections)
            {
                Interlocked.Decrement(ref _active);
                client.Dispose();
                continue;
            }
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        try
        {
            using (client)
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                deadline.CancelAfter(ReadTimeout);
                if (client.Client.RemoteEndPoint is not IPEndPoint remote || !_isAllowedClient(remote.Address)) return;

                await using Stream stream = _certificate == null ? client.GetStream() : new SslStream(client.GetStream());
                if (stream is SslStream handshake)
                    await handshake.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, deadline.Token);

                byte[]? response = await ProcessAsync(stream, deadline);
                if (response == null) return;
                await stream.WriteAsync(response, deadline.Token);
                if (stream is SslStream tls) await tls.ShutdownAsync().WaitAsync(deadline.Token);
                client.Client.Shutdown(SocketShutdown.Send);

                // Lingering close: swallow what the client still sends so the response is not lost to a TCP reset.
                deadline.CancelAfter(TimeSpan.FromSeconds(1));
                var sink = new byte[1024];
                for (int total = 0; total < 64 * 1024;)
                {
                    int n = await stream.ReadAsync(sink, deadline.Token);
                    if (n == 0) break;
                    total += n;
                }
            }
        }
        catch { /* client went away, timed out or server stopped: nothing to report */ }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private async Task<byte[]?> ProcessAsync(Stream stream, CancellationTokenSource deadline)
    {
        var ct = deadline.Token;
        // 1. Request line + headers, capped at MaxHeaderBytes.
        var buffer = new byte[MaxHeaderBytes];
        int length = 0, headerEnd = -1;
        while (headerEnd < 0)
        {
            if (length == buffer.Length) return Error(431, "Request Header Fields Too Large", "İstek çok büyük.");
            int n = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (n == 0) return null;
            int from = Math.Max(0, length - 3);
            length += n;
            int idx = buffer.AsSpan(from, length - from).IndexOf("\r\n\r\n"u8);
            if (idx >= 0) headerEnd = from + idx;
        }

        string[] lines = Encoding.Latin1.GetString(buffer, 0, headerEnd).Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || (requestLine[2] != "HTTP/1.1" && requestLine[2] != "HTTP/1.0"))
            return Error(400, "Bad Request", "Geçersiz istek.");
        string method = requestLine[0], target = requestLine[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) return Error(400, "Bad Request", "Geçersiz istek.");
            string name = lines[i][..colon].Trim();
            if (!headers.TryAdd(name, lines[i][(colon + 1)..].Trim())) return Error(400, "Bad Request", "Geçersiz istek.");
        }

        // DNS-rebinding guard: the browser must address us by the exact IP:port in the QR code.
        if (!headers.TryGetValue("Host", out var host) || host != _expectedHost) return Error(400, "Bad Request", "Geçersiz istek.");

        // 2. Path token: /s/{token}. 
        if (!target.StartsWith("/s/", StringComparison.Ordinal)) return NotFound();
        int queryStart = target.IndexOf('?');
        string path = queryStart < 0 ? target[3..] : target[3..queryStart];
        string query = queryStart < 0 ? "" : target[(queryStart + 1)..];
        int slash = path.IndexOf('/');
        string route = slash < 0 ? "" : path[(slash + 1)..];
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(slash < 0 ? path : path[..slash]), _tokenBytes))
            return NotFound();
        bool isFile = route.StartsWith("files/", StringComparison.Ordinal);
        if (route is not ("" or "files" or "upload") && !isFile) return NotFound();
        if (route == "upload" && _uploadFolder == null) return NotFound();

        if (method == "GET" && route == "")
        {
            string nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            return Respond(200, "OK", "text/html; charset=utf-8", BuildPage(Token, nonce), csp: $"{Csp}; script-src 'nonce-{nonce}'; connect-src 'self'");
        }
        if (method == "GET" && route == "files")
            return Respond(200, "OK", "application/json", JsonSerializer.Serialize(_outbox.Items.Select(i => new { id = i.Id, name = i.Name, size = i.Size })));
        if (method == "GET" && isFile) return await SendFileAsync(stream, route["files/".Length..], deadline);
        if (method != "POST" || route == "files" || isFile) return Respond(405, "Method Not Allowed", "text/plain; charset=utf-8", "", "Allow: GET, POST\r\n");

        if (headers.TryGetValue("Origin", out var origin) && origin != $"{_scheme}://{_expectedHost}")
            return Error(403, "Forbidden", "İzin verilmeyen kaynak.");

        // 3. Body, capped at MaxBodyBytes. No chunked encoding.
        if (headers.ContainsKey("Transfer-Encoding")) return Error(400, "Bad Request", "Geçersiz istek.");
        if (!headers.TryGetValue("Content-Length", out var clText)) return Error(411, "Length Required", "Geçersiz istek.");
        if (!long.TryParse(clText, System.Globalization.NumberStyles.None, null, out long declaredLength))
            return Error(400, "Bad Request", "Geçersiz istek.");
        string contentType = headers.GetValueOrDefault("Content-Type", "").Split(';')[0].Trim().ToLowerInvariant();

        if (route == "upload")
        {
            if (contentType != "application/octet-stream") return Error(415, "Unsupported Media Type", "Geçersiz istek.");
            if (declaredLength > MaxUploadBytes) return Error(413, "Content Too Large", "Dosya çok büyük.");
            return await ReceiveFileAsync(stream, ReadFormField(query, "name"), declaredLength, buffer.AsMemory(headerEnd + 4, length - (headerEnd + 4)), deadline);
        }

        if (declaredLength > MaxBodyBytes) return Error(413, "Content Too Large", "Bağlantı çok uzun.");
        int contentLength = (int)declaredLength;

        var body = new byte[contentLength];
        int have = Math.Min(length - (headerEnd + 4), contentLength);
        Array.Copy(buffer, headerEnd + 4, body, 0, have);
        await stream.ReadExactlyAsync(body.AsMemory(have), ct);

        bool json = contentType == "application/json";
        string? rawUrl;
        if (json)
        {
            try
            {
                using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 4 });
                rawUrl = doc.RootElement.ValueKind == JsonValueKind.Object &&
                         doc.RootElement.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            }
            catch (JsonException) { rawUrl = null; }
        }
        else if (contentType == "application/x-www-form-urlencoded")
        {
            rawUrl = ReadFormField(Encoding.UTF8.GetString(body), "url");
        }
        else return Error(415, "Unsupported Media Type", "Geçersiz istek.");

        if (!TryValidateUrl(rawUrl, out var url))
        {
            return json
                ? Respond(400, "Bad Request", "application/json", "{\"status\":\"invalid_url\"}")
                : Error(400, "Bad Request", "Yalnızca http:// veya https:// bağlantıları gönderilebilir.");
        }

        if (Volatile.Read(ref _disposed) != 0) return null;
        _onUrl(url);
        return json
            ? Respond(200, "OK", "application/json", "{\"status\":\"sent\",\"message\":\"Gönderildi, bilgisayarda onayla\"}")
            : Respond(200, "OK", "text/html; charset=utf-8", BuildSentPage(url, Token));
    }

    private async Task<byte[]?> ReceiveFileAsync(Stream stream, string? rawName, long length, ReadOnlyMemory<byte> first, CancellationTokenSource deadline)
    {
        string name = ZipEntryExtractor.GetSafeFileName(rawName ?? "");
        if (name.Length > 200)
        {
            string ext = Path.GetExtension(name);
            if (ext.Length > 20) ext = "";
            name = name[..(200 - ext.Length)] + ext; // leaves room for " (1)" and ".part" under NTFS's 255
        }

        string? part = null;
        SleepPreventer.StartPreventingSleep();
        try
        {
            string folder = _uploadFolder!();
            Directory.CreateDirectory(folder);
            // Written as .part first, so a file with its real name is always complete.
            var (partPath, file) = ZipEntryExtractor.CreateUniqueFile(folder, name + ".part");
            part = partPath;
            await using (file)
            {
                first = first[..(int)Math.Min(first.Length, length)];
                await file.WriteAsync(first, deadline.Token);
                var chunk = new byte[81920];
                for (long left = length - first.Length; left > 0;)
                {
                    deadline.CancelAfter(TransferIdleTimeout);
                    int n = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, left)), deadline.Token);
                    if (n == 0) return null; // phone went away
                    await file.WriteAsync(chunk.AsMemory(0, n), deadline.Token);
                    left -= n;
                }
            }

            string saved = ZipEntryExtractor.MoveToUniqueName(part, folder, name);
            part = null;
            _onFile?.Invoke(saved);
            deadline.CancelAfter(ReadTimeout);
            // Only the last two folders: enough to find the file, without telling the phone the whole path.
            string shown = Path.Combine(Path.GetFileName(Path.GetDirectoryName(folder)) ?? "", Path.GetFileName(folder));
            return Respond(200, "OK", "application/json", JsonSerializer.Serialize(new { name = Path.GetFileName(saved), folder = shown }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Error(507, "Insufficient Storage", "Dosya bilgisayara yazılamadı.");
        }
        finally
        {
            SleepPreventer.StopPreventingSleep();
            if (part != null) { try { File.Delete(part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    /// <summary>Streams the file itself and returns an empty rest, or an error response when there is nothing to send.</summary>
    private async Task<byte[]?> SendFileAsync(Stream stream, string id, CancellationTokenSource deadline)
    {
        if (_outbox.Find(id) is not { } item) return NotFound();
        FileStream file;
        try
        {
            file = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return NotFound(); }

        SleepPreventer.StartPreventingSleep();
        try
        {
            await using (file)
            {
                long left = file.Length;
                string ext = Path.GetExtension(item.Name);
                string fallback = "dosya" + (ext.Skip(1).All(char.IsAsciiLetterOrDigit) ? ext : "");
                deadline.CancelAfter(TransferIdleTimeout);
                await stream.WriteAsync(Head(200, "OK", "application/octet-stream", left, Csp,
                    $"Content-Disposition: attachment; filename=\"{fallback}\"; filename*=UTF-8''{Uri.EscapeDataString(item.Name)}\r\n"), deadline.Token);
                var chunk = new byte[81920];
                while (left > 0)
                {
                    int n = await file.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, left)), deadline.Token);
                    if (n == 0) return null; // the file shrank: end short of Content-Length so the phone sees a failed download
                    deadline.CancelAfter(TransferIdleTimeout);
                    await stream.WriteAsync(chunk.AsMemory(0, n), deadline.Token);
                    left -= n;
                }
            }
            return [];
        }
        finally { SleepPreventer.StopPreventingSleep(); }
    }

    private static string? ReadFormField(string form, string name)
    {
        foreach (var pair in form.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0 || !pair.AsSpan(0, eq).SequenceEqual(name)) continue;
            try { return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')); }
            catch (UriFormatException) { return null; }
        }
        return null;
    }

    private static byte[] NotFound() => Error(404, "Not Found", "Bulunamadı.");

    private static byte[] Error(int status, string reason, string message) =>
        Respond(status, reason, "text/html; charset=utf-8", BuildErrorPage(message));

    private static byte[] Respond(int status, string reason, string contentType, string body, string extraHeaders = "", string csp = Csp)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        byte[] headBytes = Head(status, reason, contentType, bodyBytes.Length, csp, extraHeaders);
        var result = new byte[headBytes.Length + bodyBytes.Length];
        headBytes.CopyTo(result, 0);
        bodyBytes.CopyTo(result, headBytes.Length);
        return result;
    }

    private static byte[] Head(int status, string reason, string contentType, long length, string csp, string extraHeaders) => Encoding.ASCII.GetBytes(
        $"HTTP/1.1 {status} {reason}\r\n" +
        $"Content-Type: {contentType}\r\n" +
        $"Content-Length: {length}\r\n" +
        "Connection: close\r\n" +
        "Cache-Control: no-store\r\n" +
        "X-Content-Type-Options: nosniff\r\n" +
        "Referrer-Policy: no-referrer\r\n" +
        $"Content-Security-Policy: {csp}\r\n" +
        extraHeaders + "\r\n");
}
