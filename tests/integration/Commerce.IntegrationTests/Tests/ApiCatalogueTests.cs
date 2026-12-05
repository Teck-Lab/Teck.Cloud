using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods must not use ConfigureAwait(false).

namespace Commerce.IntegrationTests.Tests;

/// <summary>Verifies the isolated Admin catalogue surface, its Basic challenge and its allowlist-only fetch.</summary>
public sealed class ApiCatalogueTests
{
    private const string CataloguePassword = "fixture-catalogue-password";
    private const string CertificatePassword = "fixture-certificate-password";
    private const string OrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","servers":[{"url":"http://orders.internal"}],"paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog","servers":[{"url":"http://orders.internal"}]}}}}
        """;

    private const string LicensingDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Licensing","version":"1.0.0"},"x-teck-document-id":"licensing-v1","servers":[{"url":"http://licensing.internal"}],"paths":{"/v1/licensing":{"get":{"operationId":"getLicense"}}}}
        """;

    private const string InvalidOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"wrong-document-id-marker","paths":{}}
        """;

    /// <summary>Only the allowlisted documents, Scalar and the exact Basic challenge are reachable.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ServesOnlyTheAllowlistedCatalogueSurface()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var observations = new ConcurrentBag<StubObservation>();
        var certificate = CreateCertificate();
        await using var stub = await StartStubAsync(observations, cancellationToken);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost("Testing", stub.Address, adminPort, cataloguePort, certificate.Path, enabled: true, CataloguePassword);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            await AssertRejectedCredentialsAsync(client, cancellationToken);
            await AssertAcceptedDocumentsAsync(client, cancellationToken);
            await AssertScalarSurfaceAsync(client, cancellationToken);
            await AssertUnknownSurfaceAsync(client, cancellationToken);
            await AssertNotOnPublicListenerAsync(adminPort, cancellationToken);
            observations.Count.ShouldBe(2);
            observations.ShouldAllBe(observation => observation.Authorization == null);
            observations.ShouldAllBe(observation => !observation.Path.Contains(CataloguePassword, StringComparison.Ordinal));
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>A cold cache with an invalid upstream document returns a sanitized dependency failure.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ReturnsSanitizedDependencyFailureForInvalidDocument()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var observations = new ConcurrentBag<StubObservation>();
        var certificate = CreateCertificate();
        await using var stub = await StartStubAsync(observations, cancellationToken, ordersDocument: InvalidOrdersDocument);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost("Testing", stub.Address, adminPort, cataloguePort, certificate.Path, enabled: true, CataloguePassword);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            using var response = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            body.ShouldContain("dependency_unavailable");
            body.ShouldNotContain("wrong-document-id-marker");
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>Enabling the catalogue outside Development and Testing fails before any listener starts.</summary>
    [Fact]
    public void RefusesCatalogueInProduction()
    {
        var certificate = CreateCertificate();
        try
        {
            var exception = Should.Throw<InvalidOperationException>(() =>
                BuildCatalogueHost("Production", new Uri("http://127.0.0.1:1"), FreePort.Next(), FreePort.Next(), certificate.Path, enabled: true, CataloguePassword));
            exception.Message.ShouldContain("Development");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>An enabled catalogue with no password fails startup.</summary>
    [Fact]
    public void RefusesCatalogueWithoutPassword()
    {
        var certificate = CreateCertificate();
        try
        {
            var exception = Should.Throw<InvalidOperationException>(() =>
                BuildCatalogueHost("Testing", new Uri("http://127.0.0.1:1"), FreePort.Next(), FreePort.Next(), certificate.Path, enabled: true, password: null));
            exception.Message.ShouldContain("Password");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>A catalogue listener that is not loopback-bound fails startup.</summary>
    [Fact]
    public void RefusesNonLoopbackCatalogueListener()
    {
        var certificate = CreateCertificate();
        try
        {
            var exception = Should.Throw<InvalidOperationException>(() =>
            {
                var options = BaseArguments("Testing", new Uri("http://127.0.0.1:1"), FreePort.Next());
                options.Add("--Commerce:ApiCatalog:Enabled=true");
                options.Add("--Commerce:ApiCatalog:Password=" + CataloguePassword);
                options.Add("--Commerce:ApiCatalog:ListenUrl=https://0.0.0.0:443");
                options.Add("--Commerce:ApiCatalog:Certificate:Path=" + certificate.Path);
                options.Add("--Commerce:ApiCatalog:Certificate:Password=" + CertificatePassword);
                _ = AdminGatewayHostApi.Build([.. options]);
            });
            exception.Message.ShouldContain("loopback");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    private static async Task AssertRejectedCredentialsAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var missing = new HttpRequestMessage(HttpMethod.Get, "/openapi/orders-v1.json");
        using var missingResponse = await client.SendAsync(missing, cancellationToken);
        missingResponse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        missingResponse.Headers.WwwAuthenticate.ToString().ShouldBe("Basic realm=\"commerce-api-catalogue\"");

        using var wrong = new HttpRequestMessage(HttpMethod.Get, "/openapi/orders-v1.json");
        AddBasic(wrong, "not-the-configured-password");
        using var wrongResponse = await client.SendAsync(wrong, cancellationToken);
        wrongResponse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static async Task AssertAcceptedDocumentsAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var orders = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
        orders.StatusCode.ShouldBe(HttpStatusCode.OK);
        var ordersBody = await orders.Content.ReadAsStringAsync(cancellationToken);
        ordersBody.ShouldContain("\"x-teck-document-id\":\"orders-v1\"");
        ordersBody.ShouldNotContain("\"servers\"");

        using var licensing = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/licensing-v1.json", cancellationToken);
        licensing.StatusCode.ShouldBe(HttpStatusCode.OK);
        var licensingBody = await licensing.Content.ReadAsStringAsync(cancellationToken);
        licensingBody.ShouldContain("\"x-teck-document-id\":\"licensing-v1\"");
        licensingBody.ShouldNotContain("\"servers\"");
    }

    private static async Task AssertScalarSurfaceAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var scalar = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken);
        scalar.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await scalar.Content.ReadAsStringAsync(cancellationToken);
        html.ShouldContain("orders-v1");
        html.ShouldContain("licensing-v1");

        using var asset = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar/scalar.js", cancellationToken);
        asset.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task AssertUnknownSurfaceAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var unknownDocument = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v2.json", cancellationToken);
        unknownDocument.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var unsupportedMethod = await SendAuthorizedAsync(client, HttpMethod.Post, "/openapi/orders-v1.json", cancellationToken);
        unsupportedMethod.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);

        using var unknownPath = await SendAuthorizedAsync(client, HttpMethod.Get, "/not-catalogue", cancellationToken);
        unknownPath.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var wrongHost = new HttpRequestMessage(HttpMethod.Get, "/openapi/orders-v1.json");
        wrongHost.Headers.Host = "example.invalid";
        AddBasic(wrongHost);
        using var wrongHostResponse = await client.SendAsync(wrongHost, cancellationToken);
        wrongHostResponse.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static async Task AssertNotOnPublicListenerAsync(int adminPort, CancellationToken cancellationToken)
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{adminPort}")),
        };
        using var document = await client.GetAsync("/openapi/orders-v1.json", cancellationToken);
        document.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var scalar = await client.GetAsync("/scalar", cancellationToken);
        scalar.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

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

    private static HttpClient CreateClient(int cataloguePort, string thumbprint)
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
            BaseAddress = new Uri(
                string.Create(CultureInfo.InvariantCulture, $"https://127.0.0.1:{cataloguePort}")),
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    private static async Task<StubServer> StartStubAsync(
        ConcurrentBag<StubObservation> observations,
        CancellationToken cancellationToken,
        string ordersDocument = OrdersDocument)
    {
        var builder = WebApplication.CreateBuilder(["--urls=http://127.0.0.1:0"]);
        var application = builder.Build();
        _ = application.MapGet("/openapi/orders-v1.json", context =>
        {
            observations.Add(new StubObservation(context.Request.Path, context.Request.Headers.Authorization));
            return WriteDocumentAsync(context, ordersDocument);
        });
        _ = application.MapGet("/openapi/licensing-v1.json", context =>
        {
            observations.Add(new StubObservation(context.Request.Path, context.Request.Headers.Authorization));
            return WriteDocumentAsync(context, LicensingDocument);
        });
        await application.StartAsync(cancellationToken);
        var address = application.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        return new StubServer(application, new Uri(address));
    }

    private static Task WriteDocumentAsync(HttpContext context, string document)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(document, context.RequestAborted);
    }

    private static WebApplication BuildCatalogueHost(
        string environment,
        Uri stubAddress,
        int adminPort,
        int cataloguePort,
        string certificatePath,
        bool enabled,
        string? password)
    {
        var arguments = BaseArguments(environment, stubAddress, adminPort);
        arguments.Add("--Commerce:ApiCatalog:Enabled=" + (enabled ? "true" : "false"));
        if (password is not null)
        {
            arguments.Add("--Commerce:ApiCatalog:Password=" + password);
        }

        if (enabled)
        {
            arguments.Add("--Commerce:ApiCatalog:ListenUrl=https://127.0.0.1:" + cataloguePort.ToString(CultureInfo.InvariantCulture));
            arguments.Add("--Commerce:ApiCatalog:Certificate:Path=" + certificatePath);
            arguments.Add("--Commerce:ApiCatalog:Certificate:Password=" + CertificatePassword);
            AddDocument(arguments, index: 0, "orders-v1", "orders", stubAddress);
            AddDocument(arguments, index: 1, "licensing-v1", "licensing", stubAddress);
        }

        return AdminGatewayHostApi.Build([.. arguments]);
    }

    private static List<string> BaseArguments(string environment, Uri stubAddress, int adminPort) =>
    [
        "--environment=" + environment,
        "--urls=http://127.0.0.1:" + adminPort.ToString(CultureInfo.InvariantCulture),
        "--Commerce:Transport=IsolatedDevelopment",
        "--Commerce:Orders:HttpAddress=" + stubAddress,
        "--Commerce:Identity:ServerUrl=http://127.0.0.1:1",
        "--Commerce:Identity:Realm=teck-local",
        "--Commerce:Identity:PublicIssuer=http://127.0.0.1:1/realms/teck-local",
        "--Commerce:Identity:Transport=IsolatedDevelopment",
        "--Commerce:Identity:TokenEndpoint=http://127.0.0.1:1/realms/teck-local/protocol/openid-connect/token",
        "--Commerce:Identity:ClientId=commerce-admin-gateway",
        "--Commerce:Identity:ClientSecret=fixture-edge-client-secret",
    ];

    private static void AddDocument(List<string> arguments, int index, string id, string service, Uri origin)
    {
        var prefix = "--Commerce:ApiCatalog:Documents:" + index.ToString(CultureInfo.InvariantCulture);
        arguments.Add(prefix + ":Id=" + id);
        arguments.Add(prefix + ":Service=" + service);
        arguments.Add(prefix + ":MajorVersion=1");
        arguments.Add(prefix + ":ClusterOrigin=" + origin);
        arguments.Add(prefix + ":ClusterId=" + id);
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

    private sealed record StubObservation(string Path, string? Authorization);

    private sealed class StubServer : IAsyncDisposable
    {
        private readonly WebApplication _application;

        internal StubServer(WebApplication application, Uri address)
        {
            _application = application;
            Address = address;
        }

        internal Uri Address { get; }

        public async ValueTask DisposeAsync()
        {
            await _application.StopAsync(CancellationToken.None);
            await _application.DisposeAsync();
        }
    }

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
