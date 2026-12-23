using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Xunit;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods must not use ConfigureAwait(false).

namespace Commerce.IntegrationTests.Tests;

/// <summary>Verifies the isolated Admin catalogue surface, its Basic challenge and its allowlist-only fetch.</summary>
/// <param name="keycloak">The shared identity fixture that owns the real commerce stack.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class ApiCatalogueTests(CommerceKeycloakFixture keycloak)
{
    private const string CataloguePassword = "fixture-catalogue-password";
    private const string CertificatePassword = "fixture-certificate-password";
    private const string TrustFingerprint = "fixture-upstream-trust";

    /// <summary>The catalogue fetches both versioned documents from the owning real hosts and renders them together.</summary>
    /// <returns>The assembled catalogue assertion task.</returns>
    [Fact]
    public async Task CatalogueStaffRenderUsesOwningHostDocuments()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var orderOperations = await ReadOperationIdsAsync(
            stack.OrdersHttpAddress,
            "/openapi/orders-v1.json",
            cancellationToken).ConfigureAwait(true);
        using var certificate = CreateCertificate();
        var documents = new CatalogueDocument[]
        {
            new("orders-v1", "orders", 1, "orders-v1", stack.OrdersHttpAddress, orderOperations),
            new("licensing-v1", "licensing", 1, "licensing-v1", stack.LicensingAddress, ["getLicense"]),
        };
        var application = BuildCatalogueHost(
            "Testing",
            stack.OrdersHttpAddress,
            certificate.Path,
            enabled: true,
            CataloguePassword,
            documents);
        try
        {
            await application.StartAsync(cancellationToken).ConfigureAwait(true);
            using var client = CreateClient(CatalogueBoundAddress.Read(application), certificate.Thumbprint);
            var orders = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken).ConfigureAwait(true);
            orders.ShouldContain("\"x-teck-document-id\":\"orders-v1\"");
            orders.ShouldContain("\"operationId\"");

            var licensing = await GetDocumentTextAsync(client, "/openapi/licensing-v1.json", cancellationToken).ConfigureAwait(true);
            licensing.ShouldContain("\"x-teck-document-id\":\"licensing-v1\"");

            using var scalar = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken).ConfigureAwait(true);
            scalar.StatusCode.ShouldBe(HttpStatusCode.OK);
            var html = await scalar.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true);
            html.ShouldContain("orders-v1");
            html.ShouldContain("licensing-v1");
        }
        finally
        {
            await CommerceFixtureCleanup.StopAndDisposeAsync(application, CancellationToken.None).ConfigureAwait(true);
        }
    }

    private static async Task<byte[]> GetDocumentBytesAsync(
        HttpClient client,
        string path,
        CancellationToken cancellationToken)
    {
        using var response = await SendAuthorizedAsync(client, HttpMethod.Get, path, cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private static async Task<string> GetDocumentTextAsync(
        HttpClient client,
        string path,
        CancellationToken cancellationToken) =>
        Encoding.UTF8.GetString(await GetDocumentBytesAsync(client, path, cancellationToken));

    private static async Task<HttpResponseMessage> SendAuthorizedAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        AddBasic(request);
        return await client.SendAsync(request, cancellationToken);
    }

    private static void AddBasic(HttpRequestMessage request) => AddBasic(request, CataloguePassword);

    private static void AddBasic(HttpRequestMessage request, string password)
    {
        var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes("catalogue:" + password));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential);
    }

    private static HttpClient CreateClient(Uri address, string thumbprint)
    {
#pragma warning disable CA2000, MA0039 // The returned HttpClient owns the handler and accepts only its disposable loopback thumbprint.
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                certificate is not null
                && string.Equals(certificate.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase),
        };
#pragma warning restore CA2000, MA0039
        return new HttpClient(handler)
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    private static WebApplication BuildCatalogueHost(
        string environment,
        Uri stubAddress,
        string certificatePath,
        bool enabled,
        string? password,
        IReadOnlyList<CatalogueDocument>? documents = null,
        TimeProvider? timeProvider = null,
        Action<WebApplicationBuilder>? configure = null,
        string? caCertificatePath = null,
        string? clientCertificatePath = null,
        string? clientCertificatePassword = null)
    {
        var arguments = BaseArguments(environment, stubAddress);
        arguments.Add("--Commerce:ApiCatalog:Enabled=" + (enabled ? "true" : "false"));
        if (password is not null)
        {
            arguments.Add("--Commerce:ApiCatalog:Password=" + password);
        }

        if (enabled)
        {
            arguments.Add("--Commerce:ApiCatalog:ListenUrl=https://127.0.0.1:0");
            arguments.Add("--Commerce:ApiCatalog:Certificate:Path=" + certificatePath);
            arguments.Add("--Commerce:ApiCatalog:Certificate:Password=" + CertificatePassword);
            if (caCertificatePath is not null)
            {
                arguments.Add("--Commerce:ApiCatalog:Trust:CaCertificatePath=" + caCertificatePath);
            }

            if (clientCertificatePath is not null)
            {
                arguments.Add("--Commerce:ApiCatalog:Trust:ClientCertificatePath=" + clientCertificatePath);
            }

            if (clientCertificatePassword is not null)
            {
                arguments.Add("--Commerce:ApiCatalog:Trust:ClientCertificatePassword=" + clientCertificatePassword);
            }

            var configuredDocuments = documents ?? DefaultDocuments(stubAddress);
            for (var index = 0; index < configuredDocuments.Count; index++)
            {
                AddDocument(arguments, index, configuredDocuments[index]);
            }

            AddClusters(arguments, configuredDocuments);
        }

        return AdminGatewayHostApi.Build([.. arguments], builder =>
        {
            CommerceEdgeTls.Configure(builder);
            CatalogueBoundAddress.Attach(builder.Services);
            if (timeProvider is not null)
            {
                _ = builder.Services.RemoveAll<TimeProvider>();
                _ = builder.Services.AddSingleton<TimeProvider>(timeProvider);
            }

            configure?.Invoke(builder);
        });
    }

    private static IReadOnlyList<CatalogueDocument> DefaultDocuments(Uri origin) =>
    [
        new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", origin, ["getCommerceCatalog"]),
        new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", origin, ["getLicense"]),
    ];

    private static List<string> BaseArguments(string environment, Uri stubAddress) =>
    [
        "--environment=" + environment,
        "--urls=https://127.0.0.1:0",
        "--Commerce:Transport=IsolatedDevelopment",
        "--Commerce:Orders:HttpAddress=" + stubAddress,
        "--Commerce:ApiCatalog:Trust:Fingerprint=" + TrustFingerprint,
        "--Commerce:Identity:ServerUrl=http://127.0.0.1:1",
        "--Commerce:Identity:Realm=teck-local",
        "--Commerce:Identity:PublicIssuer=http://127.0.0.1:1/realms/teck-local",
        "--Commerce:Identity:Transport=IsolatedDevelopment",
        "--Commerce:Identity:TokenEndpoint=http://127.0.0.1:1/realms/teck-local/protocol/openid-connect/token",
        "--Commerce:Identity:ClientId=commerce-admin-gateway",
        "--Commerce:Identity:ClientSecret=fixture-edge-client-secret",
    ];

    private static void AddDocument(List<string> arguments, int index, CatalogueDocument document)
    {
        var prefix = "--Commerce:ApiCatalog:Documents:" + index.ToString(CultureInfo.InvariantCulture);
        arguments.Add(prefix + ":Id=" + document.Id);
        arguments.Add(prefix + ":Service=" + document.Service);
        arguments.Add(prefix + ":MajorVersion=" + document.MajorVersion.ToString(CultureInfo.InvariantCulture));
        arguments.Add(prefix + ":ClusterId=" + document.ClusterId);
        for (var operationIndex = 0; operationIndex < document.OperationIds.Count; operationIndex++)
        {
            arguments.Add(
                prefix + ":OperationIds:" + operationIndex.ToString(CultureInfo.InvariantCulture)
                + "=" + document.OperationIds[operationIndex]);
        }
    }

    private static void AddClusters(List<string> arguments, IReadOnlyList<CatalogueDocument> documents)
    {
        foreach (var cluster in documents.DistinctBy(document => document.ClusterId, StringComparer.Ordinal))
        {
            arguments.Add(
                "--Commerce:ApiCatalog:Clusters:" + cluster.ClusterId + ":Origin=" + cluster.Origin);
        }
    }

    /// <summary>Reads the operation ids published by one owning host document.</summary>
    /// <param name="origin">The owning host origin.</param>
    /// <param name="path">The fixed versioned document path.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The ordered operation ids in the document.</returns>
    /// <exception cref="InvalidOperationException">The owning host did not publish the required document shape.</exception>
    private static async Task<IReadOnlyList<string>> ReadOperationIdsAsync(
        Uri origin,
        string path,
        CancellationToken cancellationToken)
    {
#pragma warning disable CA5399 // The owning host is a loopback HTTP fixture; revocation is not applicable.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
#pragma warning restore CA5399
        using var response = await client.GetAsync(new Uri(origin, path), cancellationToken).ConfigureAwait(true);
        _ = response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true);
        using var document = JsonDocument.Parse(body);
        var paths = document.RootElement.TryGetProperty("paths", out var published)
            && published.ValueKind == JsonValueKind.Object
                ? published
                : throw new InvalidOperationException("The owning host document has no paths.");

        return
        [
            .. paths.EnumerateObject()
                .SelectMany(pathItem => pathItem.Value.EnumerateObject())
                .Where(operation => operation.Value.TryGetProperty("operationId", out _))
                .Select(operation => operation.Value.GetProperty("operationId").GetString()!),
        ];
    }

    private static TestCertificate CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: false));
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        var path = Path.Combine(Path.GetTempPath(), "commerce-catalogue-" + Guid.NewGuid().ToString("N") + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, CertificatePassword));
        return new TestCertificate(path, certificate.Thumbprint);
    }

    private sealed record CatalogueDocument(
        string Id,
        string Service,
        int MajorVersion,
        string ClusterId,
        Uri Origin,
        IReadOnlyList<string> OperationIds);

    private sealed class TestCertificate : IDisposable
    {
        internal TestCertificate(string path, string thumbprint)
        {
            Path = path;
            Thumbprint = thumbprint;
        }

        internal string Path { get; }

        internal string Thumbprint { get; }

        public void Dispose()
        {
            File.Delete(Path);
            GC.SuppressFinalize(this);
        }
    }
}
