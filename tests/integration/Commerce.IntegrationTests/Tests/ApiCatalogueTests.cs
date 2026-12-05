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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    private const string OrdersETag = "\"orders-v1-etag\"";
    private const string StaleWarning = "110 \"Response is stale\"";
    private const string UpstreamFailureMarker = "upstream-failure-body-marker";
    private const string ReaddedOrdersMarker = "readded-orders-bytes";
    private const string OrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","servers":[{"url":"http://orders.internal"}],"paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog","servers":[{"url":"http://orders.internal"}]}}}}
        """;

    private const string OrdersV2Document =
        """
        {"openapi":"3.1.0","info":{"title":"Orders v2","version":"2.0.0"},"x-teck-document-id":"orders-v2","servers":[{"url":"http://orders.internal"}],"paths":{"/v2/commerce/catalog":{"get":{"operationId":"getCommerceCatalogV2"}}}}
        """;

    private const string ReaddedOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders re-added","version":"1.0.0"},"x-teck-document-id":"orders-v1","servers":[{"url":"http://orders.internal"}],"paths":{"/v1/commerce/catalog/readded":{"get":{"operationId":"getCommerceCatalogReadded","x-fixture-marker":"readded-orders-bytes"}}}}
        """;

    private const string LicensingDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Licensing","version":"1.0.0"},"x-teck-document-id":"licensing-v1","servers":[{"url":"http://licensing.internal"}],"paths":{"/v1/licensing":{"get":{"operationId":"getLicense"}}}}
        """;

    private const string InvalidOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"wrong-document-id-marker","paths":{}}
        """;

    private static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan StaleWindow = TimeSpan.FromMinutes(10);

    /// <summary>Only the allowlisted documents, Scalar and the exact Basic challenge are reachable.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ServesOnlyTheAllowlistedCatalogueSurface()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument);
        stub.Serve("licensing-v1", LicensingDocument);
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
            var observations = stub.Observations;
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

    /// <summary>Each configured major version is served byte-for-byte from its own binding.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ServesEveryConfiguredDocumentVersionExactly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument, OrdersETag);
        stub.Serve("orders-v2", OrdersV2Document);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var documents = new CatalogueDocument[]
        {
            new("orders-v1", "orders", 1, "orders-v1", stub.Address),
            new("orders-v2", "orders", 2, "orders-v2", stub.Address),
        };
        var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword,
            documents);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            var ordersV1Body = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken);
            ordersV1Body.ShouldContain("\"x-teck-document-id\":\"orders-v1\"");
            ordersV1Body.ShouldNotContain("orders-v2");

            var ordersV2Body = await GetDocumentTextAsync(client, "/openapi/orders-v2.json", cancellationToken);
            ordersV2Body.ShouldContain("\"x-teck-document-id\":\"orders-v2\"");
            ordersV2Body.ShouldContain("\"version\":\"2.0.0\"");
            ordersV2Body.ShouldNotContain("orders-v1");

            using var scalar = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken);
            scalar.StatusCode.ShouldBe(HttpStatusCode.OK);
            var html = await scalar.Content.ReadAsStringAsync(cancellationToken);
            html.ShouldContain("orders-v1");
            html.ShouldContain("orders-v2");

            stub.Observations.Select(observation => observation.Path).ShouldBe(
            [
                "/openapi/orders-v1.json",
                "/openapi/orders-v2.json",
            ]);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>A 304 conditional refresh renews freshness without refetching the body.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task RevalidatesWithEtagAndRenewsFreshnessOnNotModified()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument, OrdersETag);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword,
            DefaultDocuments(stub.Address),
            timeProvider: clock);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            var firstBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            stub.BodyWrites.ShouldBe(1);
            stub.Observations.Count.ShouldBe(1);
            stub.Observations[0].IfNoneMatch.ShouldBeEmpty();

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            var secondBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            secondBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeTrue();
            stub.BodyWrites.ShouldBe(1);
            stub.Observations.Count.ShouldBe(2);
            stub.Observations[1].IfNoneMatch.ShouldBe(OrdersETag);

            clock.Advance(FreshWindow - TimeSpan.FromSeconds(30));
            var thirdBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            thirdBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeTrue();
            stub.BodyWrites.ShouldBe(1);
            stub.Observations.Count.ShouldBe(2);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>An upstream failure serves the exact stale warning until the stale window closes.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ServesStaleWarningUntilTheStaleLimitThenSanitizedUnavailable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument, OrdersETag);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword,
            DefaultDocuments(stub.Address),
            timeProvider: clock);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            var firstBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            stub.Fail("orders-v1");
            using var stale = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            stale.StatusCode.ShouldBe(HttpStatusCode.OK);
            var staleBytes = await stale.Content.ReadAsByteArrayAsync(cancellationToken);
            staleBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeTrue();
            stale.Headers.GetValues("Warning").ShouldHaveSingleItem().ShouldBe(StaleWarning);
            Encoding.UTF8.GetString(staleBytes).ShouldNotContain(UpstreamFailureMarker);

            clock.Advance(StaleWindow + TimeSpan.FromSeconds(1));
            using var unavailable = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            unavailable.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            var unavailableBody = await unavailable.Content.ReadAsStringAsync(cancellationToken);
            unavailableBody.ShouldContain("dependency_unavailable");
            unavailableBody.ShouldNotContain(UpstreamFailureMarker);
            unavailable.Headers.Contains("Warning").ShouldBeFalse();
            stub.BodyWrites.ShouldBe(1);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>A live configuration removal evicts the entry and a re-added key starts cold.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task RemovesReloadedDocumentAndStartsColdWhenReadded()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument, OrdersETag);
        stub.Serve("licensing-v1", LicensingDocument);
        var mutableConfiguration = new CatalogueConfigurationProvider();
        mutableConfiguration.ReplaceDocuments(
        [
            new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", stub.Address),
            new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", stub.Address),
        ]);
        IConfigurationRoot configuration = null!;
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword,
            documents: [],
            timeProvider: clock,
            configure: builder =>
            {
                _ = ((IConfigurationBuilder)builder.Configuration).Add(new CatalogueConfigurationSource(mutableConfiguration));
                configuration = builder.Configuration;
            });
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            var firstBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            stub.BodyWrites.ShouldBe(1);

            await RemoveConfiguredDocumentAsync(client, mutableConfiguration, configuration, stub, cancellationToken);
            var readdedBytes = await ReaddConfiguredDocumentAsync(client, mutableConfiguration, configuration, stub, cancellationToken);
            readdedBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeFalse();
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
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", InvalidOrdersDocument);
        stub.Serve("licensing-v1", LicensingDocument);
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

    /// <summary>Configured identities must be a configured service, canonical major version and matching declaration.</summary>
    /// <param name="id">The configured document identity.</param>
    /// <param name="service">The declared service.</param>
    /// <param name="majorVersion">The declared major version.</param>
    [Theory]
    [InlineData("orders-v0", "orders", 0)]
    [InlineData("orders-v01", "orders", 1)]
    [InlineData("orders-v1x", "orders", 1)]
    [InlineData("orders-v", "orders", 1)]
    [InlineData("payments-v1", "payments", 1)]
    [InlineData("orders-v1", "licensing", 1)]
    [InlineData("orders-v2", "orders", 1)]
    public void RejectsInvalidConfiguredDocumentIdentity(string id, string service, int majorVersion)
    {
        var certificate = CreateCertificate();
        try
        {
            var document = new CatalogueDocument(id, service, majorVersion, id, new Uri("http://127.0.0.1:1"));
            var exception = Should.Throw<InvalidOperationException>(() =>
                BuildCatalogueHost(
                    "Testing",
                    new Uri("http://127.0.0.1:1"),
                    FreePort.Next(),
                    FreePort.Next(),
                    certificate.Path,
                    enabled: true,
                    CataloguePassword,
                    [document]));
            exception.Message.ShouldContain("Documents");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>Two configured entries may never claim the same document identity.</summary>
    [Fact]
    public void RejectsDuplicateConfiguredDocumentIdentity()
    {
        var certificate = CreateCertificate();
        try
        {
            var document = new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", new Uri("http://127.0.0.1:1"));
            var exception = Should.Throw<InvalidOperationException>(() =>
                BuildCatalogueHost(
                    "Testing",
                    new Uri("http://127.0.0.1:1"),
                    FreePort.Next(),
                    FreePort.Next(),
                    certificate.Path,
                    enabled: true,
                    CataloguePassword,
                    [document, document]));
            exception.Message.ShouldContain("duplicate");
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

    private static async Task RemoveConfiguredDocumentAsync(
        HttpClient client,
        CatalogueConfigurationProvider mutableConfiguration,
        IConfigurationRoot configuration,
        CatalogueStub stub,
        CancellationToken cancellationToken)
    {
        mutableConfiguration.ReplaceDocuments(
        [
            new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", stub.Address),
        ]);
        configuration.Reload();

        using var removed = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
        removed.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        stub.BodyWrites.ShouldBe(1);
        stub.Observations.Count.ShouldBe(1);

        using var scalar = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken);
        scalar.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await scalar.Content.ReadAsStringAsync(cancellationToken);
        html.ShouldContain("licensing-v1");
        html.ShouldNotContain("orders-v1");
    }

    private static async Task<byte[]> ReaddConfiguredDocumentAsync(
        HttpClient client,
        CatalogueConfigurationProvider mutableConfiguration,
        IConfigurationRoot configuration,
        CatalogueStub stub,
        CancellationToken cancellationToken)
    {
        stub.Serve("orders-v1", ReaddedOrdersDocument);
        mutableConfiguration.ReplaceDocuments(
        [
            new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", stub.Address),
            new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", stub.Address),
        ]);
        configuration.Reload();

        var readdedBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
        var readdedBody = Encoding.UTF8.GetString(readdedBytes);
        readdedBody.ShouldContain(ReaddedOrdersMarker);
        readdedBody.ShouldNotContain("\"operationId\":\"getCommerceCatalog\"");
        stub.BodyWrites.ShouldBe(2);
        stub.Observations.Count.ShouldBe(2);
        return readdedBytes;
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

    private static WebApplication BuildCatalogueHost(
        string environment,
        Uri stubAddress,
        int adminPort,
        int cataloguePort,
        string certificatePath,
        bool enabled,
        string? password,
        IReadOnlyList<CatalogueDocument>? documents = null,
        TimeProvider? timeProvider = null,
        Action<WebApplicationBuilder>? configure = null)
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
            var configuredDocuments = documents ?? DefaultDocuments(stubAddress);
            for (var index = 0; index < configuredDocuments.Count; index++)
            {
                AddDocument(arguments, index, configuredDocuments[index]);
            }
        }

        return AdminGatewayHostApi.Build([.. arguments], builder =>
        {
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
        new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", origin),
        new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", origin),
    ];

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

    private static void AddDocument(List<string> arguments, int index, CatalogueDocument document)
    {
        var prefix = "--Commerce:ApiCatalog:Documents:" + index.ToString(CultureInfo.InvariantCulture);
        arguments.Add(prefix + ":Id=" + document.Id);
        arguments.Add(prefix + ":Service=" + document.Service);
        arguments.Add(prefix + ":MajorVersion=" + document.MajorVersion.ToString(CultureInfo.InvariantCulture));
        arguments.Add(prefix + ":ClusterOrigin=" + document.Origin);
        arguments.Add(prefix + ":ClusterId=" + document.ClusterId);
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

    private sealed record CatalogueDocument(string Id, string Service, int MajorVersion, string ClusterId, Uri Origin);

    private sealed record StubObservation(string Path, string? Authorization, string IfNoneMatch);

    private sealed record StubResponse(string? Document, string? ETag, HttpStatusCode? Status);

    private sealed class CatalogueStub : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly ConcurrentDictionary<string, StubResponse> _responses = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<StubObservation> _observations = new();
        private int _bodyWrites;

        private CatalogueStub(WebApplication application)
        {
            _application = application;
        }

        internal Uri Address { get; private set; } = null!;

        internal int BodyWrites => Volatile.Read(ref _bodyWrites);

        internal IReadOnlyList<StubObservation> Observations => [.. _observations];

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await _application.StopAsync(CancellationToken.None);
            await _application.DisposeAsync();
        }

        internal static async Task<CatalogueStub> StartAsync(CancellationToken cancellationToken)
        {
            var builder = WebApplication.CreateBuilder(["--urls=http://127.0.0.1:0"]);
            var application = builder.Build();
            var stub = new CatalogueStub(application);
            _ = application.MapGet("/openapi/{documentId}.json", stub.HandleAsync);
            await application.StartAsync(cancellationToken);
            var address = application.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            stub.Address = new Uri(address);
            return stub;
        }

        internal void Serve(string documentId, string document, string? etag = null) =>
            _responses[documentId] = new StubResponse(document, etag, Status: null);

        internal void Fail(string documentId) =>
            _responses[documentId] = new StubResponse(Document: null, ETag: null, HttpStatusCode.InternalServerError);

        private async Task HandleAsync(HttpContext context, string documentId)
        {
            _observations.Enqueue(new StubObservation(
                context.Request.Path,
                context.Request.Headers.Authorization,
                context.Request.Headers.IfNoneMatch.ToString()));
            if (!_responses.TryGetValue(documentId, out var response))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (response.Status is { } status)
            {
                context.Response.StatusCode = (int)status;
                await context.Response.WriteAsync(UpstreamFailureMarker, context.RequestAborted);
                return;
            }

            if (response.ETag is not null
                && string.Equals(context.Request.Headers.IfNoneMatch.ToString(), response.ETag, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                context.Response.Headers.ETag = response.ETag;
                return;
            }

            _ = Interlocked.Increment(ref _bodyWrites);
            context.Response.ContentType = "application/json";
            context.Response.Headers.ETag = response.ETag;
            await context.Response.WriteAsync(response.Document!, context.RequestAborted);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _utcTicks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }

    private sealed class CatalogueConfigurationProvider : ConfigurationProvider
    {
        private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

        public override void Load() =>
            Data = new Dictionary<string, string?>(_values, StringComparer.OrdinalIgnoreCase);

        internal void ReplaceDocuments(IEnumerable<CatalogueDocument> documents)
        {
            _values.Clear();
            var index = 0;
            foreach (var document in documents)
            {
                var prefix = "Commerce:ApiCatalog:Documents:" + index.ToString(CultureInfo.InvariantCulture) + ":";
                _values[prefix + "Id"] = document.Id;
                _values[prefix + "Service"] = document.Service;
                _values[prefix + "MajorVersion"] = document.MajorVersion.ToString(CultureInfo.InvariantCulture);
                _values[prefix + "ClusterId"] = document.ClusterId;
                _values[prefix + "ClusterOrigin"] = document.Origin.AbsoluteUri;
                index++;
            }
        }
    }

    private sealed class CatalogueConfigurationSource(CatalogueConfigurationProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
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
