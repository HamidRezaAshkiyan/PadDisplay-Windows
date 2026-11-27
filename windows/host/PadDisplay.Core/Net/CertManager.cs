using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PadDisplay.Core;

/// <summary>
/// Pure .NET Local Root CA + SAN leaf TLS certificate manager for PadDisplay's HTTPS/WSS 60fps server.
/// Generates a persistent Root CA and an Apple .mobileconfig profile for 1-tap iPadOS trust.
/// </summary>
public sealed class CertManager
{
    private const string PfxPassword = "paddisplay-local";
    private readonly object _gate = new();

    public CertManager(string? baseDirectory = null)
    {
        CertsDirectory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PadDisplay",
            "certs");
    }

    public string CertsDirectory { get; }
    public string CaPfxPath => Path.Combine(CertsDirectory, "ca.pfx");
    public string CaDerPath => Path.Combine(CertsDirectory, "ca.der");
    public string ServerPfxPath => Path.Combine(CertsDirectory, "server.pfx");
    private string SanMarkerPath => Path.Combine(CertsDirectory, "san-marker.txt");

    /// <summary>
    /// Ensures a persistent Root CA and a SAN leaf certificate covering <paramref name="ips"/>
    /// and <paramref name="hostnames"/> exist, returning an <see cref="X509Certificate2"/> ready for SslStream.
    /// </summary>
    public X509Certificate2 EnsureServerCertificate(IEnumerable<string> ips, IEnumerable<string> hostnames)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(CertsDirectory);

            using var ca = EnsureRootCa();

            var uniqueIps = ips
                .Append("127.0.0.1")
                .Where(ip => IPAddress.TryParse(ip, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(ip => ip, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var uniqueHosts = hostnames
                .Append("localhost")
                .Append("paddisplay.local")
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Select(h => h.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var marker = string.Join(",", uniqueIps) + "|" + string.Join(",", uniqueHosts);
            var existingMarker = File.Exists(SanMarkerPath) ? File.ReadAllText(SanMarkerPath) : string.Empty;

            if (!File.Exists(ServerPfxPath) || existingMarker != marker || !IsCertValidNow(ServerPfxPath))
            {
                GenerateLeafCertificate(ca, uniqueIps, uniqueHosts);
                File.WriteAllText(SanMarkerPath, marker, Encoding.UTF8);
            }

            return LoadPfxForTls(ServerPfxPath);
        }
    }

    /// <summary>
    /// Builds an Apple .mobileconfig configuration profile containing the PadDisplay Local Root CA.
    /// Installing this profile on iPadOS and enabling Full Trust unlocks 60fps HEVC/H.264 WebCodecs over HTTPS/WSS.
    /// </summary>
    public byte[] GetMobileConfigBytes()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(CertsDirectory);
            if (!File.Exists(CaDerPath) || !File.Exists(CaPfxPath))
            {
                using var _ = EnsureRootCa();
            }

            var der = File.ReadAllBytes(CaDerPath);
            var certBase64 = WrapBase64(Convert.ToBase64String(der), 64);

            var xml = $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>PayloadContent</key>
                <array>
                    <dict>
                        <key>PayloadCertificateFileName</key>
                        <string>PadDisplayLocalCA.cer</string>
                        <key>PayloadContent</key>
                        <data>
            {{certBase64}}
                        </data>
                        <key>PayloadDescription</key>
                        <string>Enables trusted local HTTPS for PadDisplay 60fps HEVC/H.264 streaming on your iPad.</string>
                        <key>PayloadDisplayName</key>
                        <string>PadDisplay Local CA</string>
                        <key>PayloadIdentifier</key>
                        <string>com.paddisplay.windows.local-ca.cert</string>
                        <key>PayloadType</key>
                        <string>com.apple.security.root</string>
                        <key>PayloadUUID</key>
                        <string>B2C3D4E5-6F70-48B9-AC1D-2E3F4A5B6C7D</string>
                        <key>PayloadVersion</key>
                        <integer>1</integer>
                    </dict>
                </array>
                <key>PayloadDescription</key>
                <string>Installs the PadDisplay Local Root CA so Safari on your iPad trusts your Windows PC for 60fps WebCodecs display streaming.</string>
                <key>PayloadDisplayName</key>
                <string>PadDisplay Local HTTPS (Windows)</string>
                <key>PayloadIdentifier</key>
                <string>com.paddisplay.windows.local-ca.profile</string>
                <key>PayloadRemovalDisallowed</key>
                <false/>
                <key>PayloadType</key>
                <string>Configuration</string>
                <key>PayloadUUID</key>
                <string>E1F2A3B4-C5D6-4987-9123-456789ABCDEF</string>
                <key>PayloadVersion</key>
                <integer>1</integer>
            </dict>
            </plist>
            """;

            return Encoding.UTF8.GetBytes(xml);
        }
    }

    private X509Certificate2 EnsureRootCa()
    {
        if (File.Exists(CaPfxPath) && IsCertValidNow(CaPfxPath))
        {
            var loaded = LoadPfxForSigning(CaPfxPath);
            if (!File.Exists(CaDerPath))
            {
                File.WriteAllBytes(CaDerPath, loaded.Export(X509ContentType.Cert));
            }
            return loaded;
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            "CN=PadDisplay Local CA, O=PadDisplay",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: true,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
            critical: true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));

        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var pfx = cert.Export(X509ContentType.Pfx, PfxPassword);
        File.WriteAllBytes(CaPfxPath, pfx);
        File.WriteAllBytes(CaDerPath, cert.Export(X509ContentType.Cert));
        return LoadPfxForSigning(CaPfxPath);
    }

    private void GenerateLeafCertificate(X509Certificate2 ca, string[] ips, string[] hostnames)
    {
        using var rsa = RSA.Create(2048);
        var primaryHost = hostnames.FirstOrDefault(h => h != "localhost") ?? "paddisplay.local";
        var req = new CertificateRequest(
            $"CN={primaryHost}, O=PadDisplay",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], // Server Authentication
            critical: false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));

        var san = new SubjectAlternativeNameBuilder();
        foreach (var host in hostnames)
        {
            san.AddDnsName(host);
        }
        foreach (var ip in ips)
        {
            if (IPAddress.TryParse(ip, out var addr))
            {
                san.AddIpAddress(addr);
            }
        }
        req.CertificateExtensions.Add(san.Build());

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F; // positive ASN.1 integer
        var now = DateTimeOffset.UtcNow;
        // Apple iPadOS/Safari rejects leaf certs valid for > 825 days
        using var leaf = req.Create(ca, now.AddDays(-1), now.AddDays(800), serial);
        using var leafWithKey = leaf.CopyWithPrivateKey(rsa);
        var pfx = leafWithKey.Export(X509ContentType.Pfx, PfxPassword);
        File.WriteAllBytes(ServerPfxPath, pfx);
    }

    private static bool IsCertValidNow(string pfxPath)
    {
        try
        {
            using var cert = new X509Certificate2(pfxPath, PfxPassword, X509KeyStorageFlags.EphemeralKeySet);
            var now = DateTime.UtcNow;
            return cert.NotBefore.ToUniversalTime() <= now && cert.NotAfter.ToUniversalTime() > now.AddDays(7);
        }
        catch
        {
            return false;
        }
    }

    private static X509Certificate2 LoadPfxForSigning(string pfxPath) =>
        new(pfxPath, PfxPassword, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);

    private static X509Certificate2 LoadPfxForTls(string pfxPath)
    {
        // Windows SChannel requires a non-ephemeral key set for SslStream server auth.
        var flags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet;
        return new X509Certificate2(pfxPath, PfxPassword, flags);
    }

    private static string WrapBase64(string base64, int width)
    {
        var sb = new StringBuilder(base64.Length + base64.Length / width * 2);
        for (var i = 0; i < base64.Length; i += width)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(base64.AsSpan(i, Math.Min(width, base64.Length - i)));
        }
        return sb.ToString();
    }
}
