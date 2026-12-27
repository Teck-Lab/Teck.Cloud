using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Teck.Cloud.AppHost.Commerce;

internal static class RunCertificates
{
    internal static X509Certificate2 Create(string directory, X509Certificate2? developmentCertificate = null, Preview? preview = null)
    {
        using var key = RSA.Create(3072);
        var root = new CertificateRequest("CN=Commerce Run " + Guid.NewGuid().ToString("N"), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, 0, critical: true));
        root.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        var now = DateTimeOffset.UtcNow;
        using var authority = root.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(2));
        File.WriteAllText(Path.Combine(directory, "ca.crt"), authority.ExportCertificatePem());
        foreach (var name in new[] { "keycloak", "postgres", "gateway" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(directory, name)).FullName;
            using var generated = Issue(authority, now);
            var leaf = string.Equals(name, "keycloak", StringComparison.Ordinal) ? developmentCertificate ?? generated : generated;
            using var privateKey = leaf.GetRSAPrivateKey()!;
            File.WriteAllText(Path.Combine(folder, "server.key"), privateKey.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(Path.Combine(folder, "server.crt"), leaf.ExportCertificatePem());
            File.WriteAllText(Path.Combine(folder, "ca.crt"), authority.ExportCertificatePem());
        }

        if (preview is not null)
        {
            using var front = Issue(authority, now, preview);
            using var frontKey = front.GetRSAPrivateKey()!;
            File.WriteAllText(Path.Combine(directory, "preview.crt"), front.ExportCertificatePem());
            File.WriteAllText(Path.Combine(directory, "preview.key"), frontKey.ExportPkcs8PrivateKeyPem());
            File.AppendAllText(Path.Combine(directory, "ca.crt"), Environment.NewLine + developmentCertificate!.ExportCertificatePem());
        }

        return Issue(authority, now);
    }

    private static X509Certificate2 Issue(X509Certificate2 authority, DateTimeOffset now, Preview? preview = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        if (preview is not null)
        {
            foreach (var resource in new[] { "auth", "storefront", "admin", "aspire", "customer-gateway", "admin-gateway" })
            {
                names.AddDnsName(new Uri(preview.Origin(resource)).Host);
            }
        }

        names.AddDnsName("dedicated");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.Create(authority, now.AddMinutes(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }
}
