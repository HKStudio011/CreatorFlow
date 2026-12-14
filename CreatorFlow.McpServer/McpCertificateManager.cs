using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using CreatorFlow.Core.ExternalMcp;

namespace CreatorFlow.McpServer;

/// <summary>Creates or rotates the local RSA certificate used by private-network MCP hosting.</summary>
public sealed class McpCertificateManager
{
    private readonly object _sync = new();

    /// <summary>
    /// Reuses a valid PFX or replaces one whose SAN/lifetime no longer matches the selected listener.
    /// The returned value is the lowercase SHA-256 fingerprint; key material and passwords are never logged.
    /// </summary>
    public string EnsureCertificate(McpServerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_sync)
        {
            var path = GetCertificatePath(settings);
            var password = settings.TlsCertificatePassword;
            if (string.IsNullOrWhiteSpace(password))
                throw new ArgumentException("MCP TLS certificate password is required.", nameof(settings));
            var expectedNames = GetExpectedNames(settings);

            if (File.Exists(path))
            {
                using var existing = LoadCertificate(path, password);
                if (!existing.HasPrivateKey || existing.GetRSAPrivateKey() is null)
                    throw new InvalidOperationException("MCP TLS certificate does not contain an RSA private key.");
                if (IsCurrent(existing, expectedNames))
                {
                    RestrictToCurrentUser(path);
                    return Fingerprint(existing);
                }
            }

            return CreateCertificate(path, password, expectedNames);
        }
    }

    /// <summary>Creates a replacement PFX with a new key pair and current-user-only ACL.</summary>
    public string RotateCertificate(McpServerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_sync)
        {
            var path = GetCertificatePath(settings);
            var password = settings.TlsCertificatePassword;
            if (string.IsNullOrWhiteSpace(password))
                throw new ArgumentException("MCP TLS certificate password is required.", nameof(settings));
            return CreateCertificate(path, password, GetExpectedNames(settings));
        }
    }

    private static X509Certificate2 LoadCertificate(string path, string password)
    {
        try
        {
            return X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (Exception error) when (error is CryptographicException or IOException)
        {
            throw new InvalidOperationException("MCP TLS certificate could not be loaded with the configured credentials.");
        }
    }

    private static string CreateCertificate(string path, string password, CertificateNames names)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=CreatorFlow MCP", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false));
        var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
        foreach (var address in names.IpAddresses) subjectAlternativeNames.AddIpAddress(address);
        foreach (var dnsName in names.DnsNames) subjectAlternativeNames.AddDnsName(dnsName);
        request.CertificateExtensions.Add(subjectAlternativeNames.Build());

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(365));
        var bytes = certificate.Export(X509ContentType.Pfx, password);
        try
        {
            WriteRestrictive(path, bytes);
        }
        finally
        {
            Array.Clear(bytes);
        }

        return Fingerprint(certificate);
    }

    private static bool IsCurrent(X509Certificate2 certificate, CertificateNames expected)
    {
        if (certificate.NotBefore > DateTime.UtcNow.AddMinutes(5) ||
            certificate.NotAfter <= DateTime.UtcNow.AddDays(30)) return false;
        if (certificate.Extensions["2.5.29.17"] is not X509SubjectAlternativeNameExtension san)
            return false;

        var actualIps = san.EnumerateIPAddresses().Select(address => address.ToString()).ToHashSet(StringComparer.Ordinal);
        var expectedIps = expected.IpAddresses.Select(address => address.ToString()).ToHashSet(StringComparer.Ordinal);
        var actualDns = san.EnumerateDnsNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return actualIps.SetEquals(expectedIps) && actualDns.SetEquals(expected.DnsNames);
    }

    private static CertificateNames GetExpectedNames(McpServerSettings settings)
    {
        if (!IPAddress.TryParse(settings.BindAddress, out var bindAddress) || bindAddress.IsIPv4MappedToIPv6)
            throw new ArgumentException("MCP TLS certificate requires a valid selected IP address.", nameof(settings));

        var addresses = new Dictionary<string, IPAddress>(StringComparer.Ordinal)
        {
            [bindAddress.ToString()] = bindAddress,
        };
        var dnsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var configuredHost in settings.AllowedHosts ?? [])
        {
            var value = configuredHost?.Trim() ?? "";
            if (value.StartsWith('[') && value.EndsWith(']')) value = value[1..^1];
            if (IPAddress.TryParse(value, out var address) && !address.IsIPv4MappedToIPv6)
                addresses[address.ToString()] = address;
            else if (Uri.CheckHostName(value) == UriHostNameType.Dns)
                dnsNames.Add(value.ToLowerInvariant());
            else
                throw new ArgumentException("MCP TLS certificate SAN hosts are invalid.", nameof(settings));
        }

        return new CertificateNames(addresses.Values.ToArray(), dnsNames);
    }

    private static string GetCertificatePath(McpServerSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.TlsCertificatePath))
            throw new ArgumentException("MCP TLS certificate path is required.", nameof(settings));
        return Path.GetFullPath(settings.TlsCertificatePath);
    }

    private static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant();

    private static void WriteRestrictive(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("MCP TLS certificate path must include a directory.", nameof(path));
        Directory.CreateDirectory(directory);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                RestrictToCurrentUser(temporaryPath);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static void RestrictToCurrentUser(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var user = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("The current Windows user could not be identified.");
            var security = new FileSecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                user, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private sealed record CertificateNames(IReadOnlyCollection<IPAddress> IpAddresses, HashSet<string> DnsNames);
}
