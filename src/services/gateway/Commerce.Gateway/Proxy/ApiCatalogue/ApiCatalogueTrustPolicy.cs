using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The trusted upstream trust policy; its stable fingerprint is part of every binding identity.</summary>
/// <param name="TrustFingerprint">The stable digest of the configured trust marker and every configured material file.</param>
/// <param name="CaCertificatePath">The absolute path of the configured custom root bundle, when present.</param>
/// <param name="ClientCertificatePath">The absolute path of the configured client certificate, when present.</param>
/// <param name="ClientCertificatePassword">The optional client certificate password; never logged or printed.</param>
/// <param name="CaCertificateBytes">The immutable custom root bundle snapshot for this generation.</param>
/// <param name="ClientCertificateBytes">The immutable client certificate snapshot for this generation.</param>
internal sealed record ApiCatalogueTrustPolicy(
    string TrustFingerprint,
    string? CaCertificatePath,
    string? ClientCertificatePath,
    string? ClientCertificatePassword,
    byte[]? CaCertificateBytes,
    byte[]? ClientCertificateBytes)
{
    private const string TrustKey = ApiCatalogueContracts.SectionName + ":Trust";
    private const string FingerprintKey = TrustKey + ":Fingerprint";
    private const string CaCertificatePathKey = TrustKey + ":CaCertificatePath";
    private const string ClientCertificatePathKey = TrustKey + ":ClientCertificatePath";
    private const string ClientCertificatePasswordKey = TrustKey + ":ClientCertificatePassword";

    /// <summary>Gets the placeholder used only while the catalogue is disabled.</summary>
    internal static ApiCatalogueTrustPolicy Disabled { get; } = new(
        TrustFingerprint: "disabled",
        CaCertificatePath: null,
        ClientCertificatePath: null,
        ClientCertificatePassword: null,
        CaCertificateBytes: null,
        ClientCertificateBytes: null);

    /// <summary>Gets the TLS key storage supported by Schannel on Windows and OpenSSL elsewhere.</summary>
    internal static X509KeyStorageFlags KeyStorage => OperatingSystem.IsWindows()
        ? X509KeyStorageFlags.DefaultKeySet
        : X509KeyStorageFlags.EphemeralKeySet;

    /// <inheritdoc/>
    public override string ToString() =>
        "ApiCatalogueTrustPolicy { TrustFingerprint = " + TrustFingerprint + " }";

    /// <summary>Loads the configured trust policy and hashes every configured material file.</summary>
    /// <param name="section">The trusted <c lang="text">Commerce:ApiCatalog:Trust</c> section.</param>
    /// <returns>The immutable trust policy with its stable fingerprint.</returns>
    /// <exception cref="InvalidOperationException">The trust marker is missing or a configured material file is unreadable.</exception>
    internal static ApiCatalogueTrustPolicy Load(IConfigurationSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var fingerprint = section["Fingerprint"];
        if (!IsCanonicalToken(fingerprint))
        {
            throw new InvalidOperationException(
                FingerprintKey + " is required and must be a non-empty canonical trust marker when the catalogue is enabled.");
        }

        var caCertificatePath = NormalizeConfiguredPath(
            section["CaCertificatePath"],
            CaCertificatePathKey);
        var clientCertificatePath = NormalizeConfiguredPath(
            section["ClientCertificatePath"],
            ClientCertificatePathKey);
        var clientCertificatePassword = section["ClientCertificatePassword"];
        if (!string.IsNullOrEmpty(clientCertificatePassword) && clientCertificatePath is null)
        {
            throw new InvalidOperationException(
                ClientCertificatePasswordKey + " requires " + ClientCertificatePathKey + ".");
        }

        var caCertificateBytes = ReadConfiguredFile(caCertificatePath, CaCertificatePathKey);
        var clientCertificateBytes = ReadConfiguredFile(clientCertificatePath, ClientCertificatePathKey);
        var canonical = string.Join(
            '\n',
            "commerce-api-catalogue-trust-v1",
            fingerprint,
            HashBytes(caCertificateBytes),
            HashBytes(clientCertificateBytes));
        var policy = new ApiCatalogueTrustPolicy(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))),
            caCertificatePath,
            clientCertificatePath,
            string.IsNullOrEmpty(clientCertificatePassword) ? null : clientCertificatePassword,
            caCertificateBytes,
            clientCertificateBytes);
        policy.ValidateMaterial();
        return policy;
    }

    /// <summary>Loads a fresh copy of every configured root certificate for one handler generation.</summary>
    /// <returns>The owned root collection, or null when no custom root is configured.</returns>
    /// <exception cref="InvalidOperationException">The configured root bundle is unreadable or contains no certificate.</exception>
    internal X509Certificate2Collection? LoadRootCertificates()
    {
        if (CaCertificateBytes is null)
        {
            return null;
        }

        var roots = new X509Certificate2Collection();
        try
        {
            var bytes = CaCertificateBytes;
            var text = Encoding.UTF8.GetString(bytes);
            if (text.Contains("-----BEGIN ", StringComparison.Ordinal))
            {
                roots.ImportFromPem(text);
            }
            else
            {
                _ = roots.Add(X509CertificateLoader.LoadCertificate(bytes));
            }
        }
        catch (Exception error) when (error is CryptographicException
            or IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or SecurityException)
        {
            DisposeCertificates(roots);
            throw new InvalidOperationException(
                CaCertificatePathKey + " must be a readable PEM or DER certificate bundle.",
                error);
        }

        if (roots.Count > 0)
        {
            return roots;
        }

        DisposeCertificates(roots);
        throw new InvalidOperationException(
            CaCertificatePathKey + " must contain at least one certificate.");
    }

    /// <summary>Loads a fresh copy of the configured client certificate for one handler generation.</summary>
    /// <returns>The owned client certificate, or null when no client certificate is configured.</returns>
    /// <exception cref="InvalidOperationException">The configured client certificate is unreadable or has no private key.</exception>
    internal X509Certificate2? LoadClientCertificate()
    {
        if (ClientCertificateBytes is null)
        {
            return null;
        }

        X509Certificate2? certificate = null;
        try
        {
            var bytes = ClientCertificateBytes;
            var text = Encoding.UTF8.GetString(bytes);
            certificate = text.Contains("-----BEGIN ", StringComparison.Ordinal)
                ? X509Certificate2.CreateFromPem(text)
                : X509CertificateLoader.LoadPkcs12(
                    bytes,
                    ClientCertificatePassword,
                    ApiCatalogueTrustPolicy.KeyStorage);
        }
        catch (Exception error) when (error is CryptographicException
            or IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or SecurityException)
        {
            certificate?.Dispose();
            throw new InvalidOperationException(
                ClientCertificatePathKey + " must be a readable PFX or PEM client certificate with a private key.",
                error);
        }

        if (certificate.HasPrivateKey)
        {
            return certificate;
        }

        certificate.Dispose();
        throw new InvalidOperationException(ClientCertificatePathKey + " must contain a private key.");
    }

    /// <summary>Disposes every certificate owned by a root collection.</summary>
    /// <param name="certificates">The root collection to dispose.</param>
    internal static void DisposeCertificates(X509Certificate2Collection? certificates)
    {
        if (certificates is null)
        {
            return;
        }

        foreach (var certificate in certificates)
        {
            certificate.Dispose();
        }
    }

    private void ValidateMaterial()
    {
        DisposeCertificates(LoadRootCertificates());
        using var clientCertificate = LoadClientCertificate();
    }

    private static string? NormalizeConfiguredPath(string? path, string key)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception error) when (error is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or SecurityException)
        {
            throw new InvalidOperationException(key + " must reference a readable file when configured.", error);
        }
    }

    private static byte[]? ReadConfiguredFile(string? path, string key)
    {
        if (path is null)
        {
            return null;
        }

        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or SecurityException)
        {
            throw new InvalidOperationException(
                key + " must reference a readable file when configured; the catalogue fails closed.",
                error);
        }
    }

    private static string HashBytes(byte[]? bytes) =>
        bytes is null ? "none" : Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool IsCanonicalToken(string? value) =>
        value is not null
        && value.Length is > 0 and <= 128
        && value.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':');
}
