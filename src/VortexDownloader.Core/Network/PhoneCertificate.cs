using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace VortexDownloader.Core.Network;

/// <summary>The phone link's own self-signed HTTPS identity. Phones warn once; the fingerprint lets the user check it.</summary>
public static class PhoneCertificate
{
    /// <summary>A new P-256 certificate as a base64 PFX. It holds the private key: store it only through SecretProtector.</summary>
    public static string CreatePfx()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=VortexDownloader", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server auth
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(820));
        return Convert.ToBase64String(cert.Export(X509ContentType.Pfx));
    }

    /// <summary>The certificate, or null when the blob is missing, corrupt or about to expire (create a new one then).</summary>
    public static X509Certificate2? Load(string? pfx)
    {
        if (string.IsNullOrEmpty(pfx)) return null;
        try
        {
            // Loading from a PFX also matters for Schannel: it rejects the in-memory key CreateSelfSigned returns.
            var cert = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(pfx), null);
            if (cert.HasPrivateKey && cert.NotAfter > DateTime.Now.AddDays(30)) return cert;
            cert.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>SHA-256 as AA:BB:…, the way phone browsers show it.</summary>
    public static string Fingerprint(X509Certificate2 cert) =>
        BitConverter.ToString(cert.GetCertHash(HashAlgorithmName.SHA256)).Replace('-', ':');

    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}
