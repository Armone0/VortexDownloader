using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Threading;
using VortexDownloader.Core.Common;
using VortexDownloader.Core.Network;

namespace VortexDownloader.UI.Services;

/// <summary>
/// Keeps the phone page (<see cref="VortexSendServer"/>) running while the app runs, always over HTTPS and at the same
/// port and token, so the phone's home-screen shortcut keeps working. Off until the user turns it on. Use from the UI thread.
/// </summary>
public sealed class PhoneLink : IDisposable
{
    private readonly Action<string> _onUrl;
    private readonly Action<string> _onFile;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _networkSettled;
    private VortexSendServer? _server;
    private X509Certificate2? _certificate;
    private IPAddress? _address;

    /// <param name="onUrl">A link from the phone, on a worker thread; must still ask the user.</param>
    /// <param name="onFile">Full path of a received file, on the UI thread.</param>
    public PhoneLink(Action<string> onUrl, Action<string> onFile)
    {
        _onUrl = onUrl;
        _onFile = onFile;
        // Windows raises several address events per network switch; act once they stop.
        _networkSettled = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _networkSettled.Tick += (_, _) => { _networkSettled.Stop(); OnNetworkSettled(); };
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        if (AppSettings.Current.PhoneLinkEnabled) Start();
    }

    public PhoneOutbox Outbox { get; } = new();
    /// <summary>Files received since the app started, newest first.</summary>
    public ObservableCollection<FileInfo> Received { get; } = [];
    public string? Url => _server?.Url;
    public string? Fingerprint => _certificate == null ? null : PhoneCertificate.Fingerprint(_certificate);
    public string? Error { get; private set; }
    public static string InboxFolder => Path.Combine(AppSettings.Current.DefaultDownloadDirectory, "Telefon");

    public event Action? Changed;
    /// <summary>The page started at another address than last time (also across restarts), so the phone's shortcut may not reach it.</summary>
    public event Action? Moved;

    public void SetEnabled(bool enabled)
    {
        AppSettings.Current.PhoneLinkEnabled = enabled;
        AppSettings.Current.Save();
        Stop();
        if (enabled) Start();
        Changed?.Invoke();
    }

    /// <summary>New token and certificate: every phone has to scan the QR code again.</summary>
    public void Forget()
    {
        AppSettings.Current.PhoneLinkTokenProtected = null;
        AppSettings.Current.PhoneLinkCertificateProtected = null;
        AppSettings.Current.PhoneLinkLastAddress = null; // the new QR code is needed anyway
        Outbox.Clear();
        SetEnabled(AppSettings.Current.PhoneLinkEnabled);
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _networkSettled.Stop();
        Stop();
    }

    private void Start()
    {
        // Runs in the main window's constructor and in a timer: a failure here must not take the app and its downloads down.
        try { StartCore(); }
        catch (Exception ex) when (ex is Win32Exception or CryptographicException or ArgumentOutOfRangeException)
        {
            // Never move to another port on our own: the phone's shortcut would silently stop working.
            Error = ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }
                ? $"{AppSettings.Current.PhoneLinkPort} portu başka bir program tarafından kullanılıyor."
                : $"Telefon bağlantısı açılamadı: {ex.Message}";
        }
    }

    private void StartCore()
    {
        Error = null;
        _address = VortexSendServer.FindLanAddress();
        if (_address == null)
        {
            Error = "Yerel ağ (Wi-Fi/Ethernet) bağlantısı bulunamadı. Bilgisayar bir ağa bağlanınca kendiliğinden açılır.";
            return;
        }

        if (!LoadIdentity(out string token))
        {
            Error = "Güvenli anahtar saklanamadı; telefon bağlantısı açılmadı.";
            return;
        }

        var server = new VortexSendServer(_address, _onUrl, port: AppSettings.Current.PhoneLinkPort, token: token, certificate: _certificate,
            uploadFolder: () => InboxFolder, onFile: OnFileReceived, outbox: Outbox);
        try { server.Start(); }
        catch { server.Dispose(); throw; }
        _server = server;

        string address = _address.ToString();
        string? last = AppSettings.Current.PhoneLinkLastAddress;
        if (last == address) return;
        AppSettings.Current.PhoneLinkLastAddress = address;
        AppSettings.Current.Save();
        if (last != null) _dispatcher.BeginInvoke(() => Moved?.Invoke()); // later: at startup nobody has subscribed yet
    }

    private void Stop()
    {
        _server?.Dispose();
        _server = null;
        _certificate?.Dispose();
        _certificate = null;
        _address = null;
        Error = null;
    }

    private bool LoadIdentity(out string token)
    {
        var settings = AppSettings.Current;
        token = SecretProtector.Unprotect(settings.PhoneLinkTokenProtected) ?? "";
        _certificate = PhoneCertificate.Load(SecretProtector.Unprotect(settings.PhoneLinkCertificateProtected));
        if (token != "" && _certificate != null) return true;

        if (token == "")
        {
            token = PhoneCertificate.NewToken();
            settings.PhoneLinkTokenProtected = SecretProtector.Protect(token);
        }
        if (_certificate == null)
        {
            string pfx = PhoneCertificate.CreatePfx();
            settings.PhoneLinkCertificateProtected = SecretProtector.Protect(pfx);
            _certificate = PhoneCertificate.Load(pfx);
        }
        settings.Save();
        return _certificate != null && settings.PhoneLinkTokenProtected != null && settings.PhoneLinkCertificateProtected != null;
    }

    private void OnFileReceived(string path) => _dispatcher.BeginInvoke(() =>
    {
        Received.Insert(0, new FileInfo(path));
        _onFile(path);
    });

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(() =>
    {
        _networkSettled.Stop();
        _networkSettled.Start();
    });

    private void OnNetworkSettled()
    {
        if (!AppSettings.Current.PhoneLinkEnabled) return;
        if (_server != null && IsStillOurs(_address)) return;
        Stop();
        Start();
        Changed?.Invoke();
    }

    /// <summary>A VPN or second adapter coming up must not move the page while its own address still works.</summary>
    private static bool IsStillOurs(IPAddress? address)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic => nic.OperationalStatus == OperationalStatus.Up &&
                nic.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(address)));
        }
        catch (NetworkInformationException)
        {
            return true; // adapters are mid-change; Windows raises another event when they settle
        }
    }
}
