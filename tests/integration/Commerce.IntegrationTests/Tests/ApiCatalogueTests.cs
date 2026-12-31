using System.Globalization;
using System.Net;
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

/// <summary>Verifies the isolated Admin catalogue surface, anonymous reads and its allowlist-only fetch.</summary>
/// <param name="keycloak">The shared identity fixture that owns the real commerce stack.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class ApiCatalogueTests(CommerceKeycloakFixture keycloak)
{
    private const string CertificatePassword = "fixture-certificate-password";
    private const string TrustFingerprint = "fixture-upstream-trust";

    /// <summary>The catalogue fetches both versioned documents from the owning real hosts and renders them together.</summary>
    /// <returns>The assembled catalogue assertion task.</returns>
    [Fact]
    public async Task CatalogueStaffRenderUsesOwningHostDocuments()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = await keycloak.StackAsync(cancellationToken).ConfigureAwait(true);
        var orderOperations = await ReadTopologyOperationIdsAsync("orders-v1", cancellationToken).ConfigureAwait(true);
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
            documents);
        try
        {
            await application.StartAsync(cancellationToken).ConfigureAwait(true);
            using var client = CreateClient(CatalogueBoundAddress.Read(application), certificate.Thumbprint);
            var orders = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken).ConfigureAwait(true);
            orders.ShouldContain("\"x-teck-document-id\":\"orders-v1\"");
            orders.ShouldContain("\"operationId\"");
            using (var document = JsonDocument.Parse(orders))
            {
                var paths = document.RootElement.GetProperty("paths");
                AssertOperationInventory(paths, orderOperations);
                AssertAdminCatalogDocument(paths);
            }

            var licensing = await GetDocumentTextAsync(client, "/openapi/licensing-v1.json", cancellationToken).ConfigureAwait(true);
            licensing.ShouldContain("\"x-teck-document-id\":\"licensing-v1\"");

            using var scalar = await SendCatalogueRequestAsync(client, HttpMethod.Get, "/scalar", cancellationToken).ConfigureAwait(true);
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
        using var response = await SendCatalogueRequestAsync(client, HttpMethod.Get, path, cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private static async Task<string> GetDocumentTextAsync(
        HttpClient client,
        string path,
        CancellationToken cancellationToken) =>
        Encoding.UTF8.GetString(await GetDocumentBytesAsync(client, path, cancellationToken));

    private static async Task<HttpResponseMessage> SendCatalogueRequestAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        return await client.SendAsync(request, cancellationToken);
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
        IReadOnlyList<CatalogueDocument>? documents = null,
        TimeProvider? timeProvider = null,
        Action<WebApplicationBuilder>? configure = null,
        string? caCertificatePath = null,
        string? clientCertificatePath = null,
        string? clientCertificatePassword = null)
    {
        var arguments = BaseArguments(environment, stubAddress);
        arguments.Add("--Commerce:ApiCatalog:Enabled=" + (enabled ? "true" : "false"));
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

    private static async Task<string[]> ReadTopologyOperationIdsAsync(string clusterId, CancellationToken cancellationToken)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Contracts", "edge-topology.json");
        var topology = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(true);
        using var document = JsonDocument.Parse(topology);
        return
        [
            .. document.RootElement.GetProperty("routes").EnumerateArray()
                .Where(route => string.Equals(route.GetProperty("clusterId").GetString(), clusterId, StringComparison.Ordinal))
                .Select(route => route.GetProperty("operationId").GetString()!),
        ];
    }

    private static void AssertOperationInventory(JsonElement paths, string[] expectedOperations)
    {
        var published = paths.EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(operation => operation.Value.TryGetProperty("operationId", out _))
            .Select(operation => operation.Value.GetProperty("operationId").GetString()
                ?? throw new InvalidOperationException("Published operation has no operationId."))
            .ToArray();
        published.Length.ShouldBe(expectedOperations.Length);
        published.Order(StringComparer.Ordinal).SequenceEqual(expectedOperations.Order(StringComparer.Ordinal), StringComparer.Ordinal)
            .ShouldBeTrue("the published document must match the checked-in topology operation inventory");
    }

    private static void AssertAdminCatalogDocument(JsonElement paths)
    {
        var catalog = paths.GetProperty("/v1/admin/commerce/tenants/{tenantId}/catalog").GetProperty("get");
        catalog.GetProperty("operationId").GetString().ShouldBe("getAdminCommerceCatalog");
        catalog.TryGetProperty("requestBody", out _).ShouldBeFalse();
        var tenant = catalog.GetProperty("parameters").EnumerateArray()
            .Single(parameter => string.Equals(parameter.GetProperty("name").GetString(), "tenantId", StringComparison.Ordinal));
        tenant.GetProperty("in").GetString().ShouldBe("path");
        tenant.GetProperty("required").GetBoolean().ShouldBeTrue();
        var responses = catalog.GetProperty("responses");
        AssertMediaSchema(responses.GetProperty("200"), "application/json");
        foreach (var status in new[] { "400", "401", "403", "503" })
        {
            AssertMediaSchema(responses.GetProperty(status), "application/problem+json");
        }
    }

    private static void AssertMediaSchema(JsonElement response, string mediaType)
    {
        var media = response.GetProperty("content").GetProperty(mediaType);
        media.ValueKind.ShouldBe(JsonValueKind.Object);
        media.TryGetProperty("schema", out var schema).ShouldBeTrue(mediaType + " must publish schema metadata");
        schema.ValueKind.ShouldBe(JsonValueKind.Object);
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
