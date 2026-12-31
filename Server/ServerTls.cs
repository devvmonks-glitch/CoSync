using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CoSync.Server;

/// <summary>
/// HTTPS without Tailscale: a self-signed certificate kept in DATA_DIR/tls, which clients trust by its
/// SHA-256 fingerprint (pinned in their CoSync settings) instead of through a certificate authority.
/// </summary>
public static class ServerTls
{
    public static string CertificatePath(string dataDir) => Path.Combine(dataDir, "tls", "cosync.pfx");

    /// <summary>Loads the server certificate, creating it on first use.</summary>
    public static X509Certificate2 LoadOrCreate(string dataDir, out bool created)
    {
        var path = CertificatePath(dataDir);
        created = false;
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, CreateSelfSigned());
            File.Move(tmp, path, overwrite: false);
            created = true;
        }
        return X509CertificateLoader.LoadPkcs12FromFile(path, null);
    }

    /// <summary>Lowercase hex SHA-256 of the DER certificate, the same value the Unity package compares against.</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();

    /// <summary>"ab12cd…" → "AB:12:CD:…", easier to read aloud and compare.</summary>
    public static string Pretty(string fingerprint) =>
        string.Join(":", Enumerable.Range(0, fingerprint.Length / 2).Select(i => fingerprint.Substring(i * 2, 2).ToUpperInvariant()));

    static byte[] CreateSelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=CoSync Server", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    /// <summary>
    /// Plain http:// is only allowed on loopback (behind Tailscale Serve or for local testing). Listening on a
    /// public interface without TLS would send tokens and project files in the clear.
    /// </summary>
    public static IEnumerable<string> InsecurePublicUrls(string? urls)
    {
        foreach (var raw in (urls ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
            var host = raw.Substring("http://".Length).Split('/')[0];
            host = host.StartsWith('[') ? host.Substring(0, host.IndexOf(']') + 1) : host.Split(':')[0];
            bool loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
            if (!loopback) yield return raw;
        }
    }

    public static bool UsesHttps(string? urls) =>
        (urls ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
}
