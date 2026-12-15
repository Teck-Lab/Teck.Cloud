using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shouldly;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;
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
    private const string WrongCataloguePassword = "not-the-configured-password";
    private const string BasicChallenge = "Basic realm=\"commerce-api-catalogue\"";
    private const string CertificatePassword = "fixture-certificate-password";
    private const string TrustFingerprint = "fixture-upstream-trust";
    private const string RotatedTrustFingerprint = "fixture-upstream-trust-rotated";
    private const string OrdersETag = "\"orders-v1-etag\"";
    private const string StaleWarning = "110 \"Response is stale\"";
    private const string WrongDocumentIdMarker = "wrong-document-id-marker";
    private const string XmlInvalidMarker = "invalid-xml-marker";
    private const string HtmlInvalidMarker = "invalid-html-marker";
    private const string MalformedJsonMarker = "invalid-json-marker";
    private const string XmlOrdersDocument = "<openapi><info>" + XmlInvalidMarker + "</info></openapi>";
    private const string HtmlOrdersDocument = "<!doctype html><html><body>" + HtmlInvalidMarker + "</body></html>";
    private const string MalformedJsonOrdersDocument =
        "{\"openapi\":\"3.1.0\",\"info\":{\"title\":\"" + MalformedJsonMarker;

    private const string UpstreamFailureMarker = "upstream-failure-body-marker";
    private const string ReaddedOrdersMarker = "readded-orders-bytes";
    private const string OldTrustOrderMarker = "old-trust-bytes";
    private const string HeldRefreshOrderMarker = "held-refresh-bytes";
    private const string RotatedTrustOrderMarker = "rotated-trust-bytes";
    private const string ExtraOperationId = "purgeCommerceCatalogue";
    private const string OrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","servers":[{"url":"http://orders.internal"}],"paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog","servers":[{"url":"http://orders.internal"}]}}}}
        """;

    private const string ExtraOperationDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}},"/v1/commerce/catalog/purge":{"post":{"operationId":"purgeCommerceCatalogue"}}}}
        """;

    private const string OldTrustOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","x-fixture-marker":"old-trust-bytes","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}}}}
        """;

    private const string HeldRefreshOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","x-fixture-marker":"held-refresh-bytes","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}}}}
        """;

    private const string RotatedTrustOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","x-fixture-marker":"rotated-trust-bytes","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog","responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Catalog"}}}}}}}},"components":{"schemas":{"Catalog":{"type":"object","x-fixture-marker":"rotated-local-reference"}}}}
        """;

    private const string WrongMethodOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders wrong method","version":"1.0.0"},"x-teck-document-id":"orders-v1","paths":{"/v1/commerce/catalog":{"post":{"operationId":"getCommerceCatalog","x-fixture-marker":"ineffective-route-marker"}}}}
        """;

    private const string WrongPathOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders wrong path","version":"1.0.0"},"x-teck-document-id":"orders-v1","paths":{"/v1/commerce/catalog/purge":{"get":{"operationId":"getCommerceCatalog","x-fixture-marker":"ineffective-route-marker"}}}}
        """;

    private const string PathItemReferenceOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders path item reference","version":"1.0.0"},"x-teck-document-id":"orders-v1","paths":{"/v1/commerce/catalog":{"$ref":"#/components/pathItems/Catalog"}},"components":{"pathItems":{"Catalog":{"get":{"operationId":"getCommerceCatalog","x-fixture-marker":"effective-path-item"}}}}}
        """;

    private const string OrdersV2Document =
        """
        {"openapi":"3.1.0","info":{"title":"Orders v2","version":"2.0.0"},"x-teck-document-id":"orders-v2","servers":[{"url":"http://orders.internal"}],"paths":{"/v2/commerce/catalog":{"get":{"operationId":"getCommerceCatalogV2"}}}}
        """;

    private const string ReaddedOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders re-added","version":"1.0.0"},"x-teck-document-id":"orders-v1","servers":[{"url":"http://orders.internal"}],"paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog","x-fixture-marker":"readded-orders-bytes"}}}}
        """;

    private const string LicensingDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Licensing","version":"1.0.0"},"x-teck-document-id":"licensing-v1","servers":[{"url":"http://licensing.internal"}],"paths":{"/v1/licensing":{"get":{"operationId":"getLicense"}}}}
        """;

    private const string InvalidOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"wrong-document-id-marker","paths":{}}
        """;

    private const string LocalReferenceMarker = "local-reference-marker";

    private const string LocalLicenseReferenceMarker = "local-license-reference-marker";

    private const string ExternalReferenceMarker = "external-reference-marker";

    private const string BaseChangeMarker = "base-change-marker";

    private const string IneffectiveRouteMarker = "ineffective-route-marker";

    private const string ReferenceConfinedOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog","responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Catalog"}}}}}}}},"components":{"schemas":{"Catalog":{"type":"object","x-fixture-marker":"local-reference-marker"}}}}
        """;

    private const string ExternalReferenceLicensingDocumentTemplate =
        """
        {"openapi":"3.1.0","info":{"title":"Licensing","version":"1.0.0"},"x-teck-document-id":"licensing-v1","paths":{"/v1/licensing":{"get":{"operationId":"getLicense","responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"__OBSERVER__external.json"}}}}}}}},"components":{"schemas":{"Escaped":{"type":"object","x-fixture-marker":"external-reference-marker"}}}}
        """;

    private const string ReferenceConfinedLicensingDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Licensing","version":"1.0.0"},"x-teck-document-id":"licensing-v1","paths":{"/v1/licensing":{"get":{"operationId":"getLicense","responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/License"}}}}}}}},"components":{"schemas":{"License":{"type":"object","x-fixture-marker":"local-license-reference-marker"}}}}
        """;

    private const string BaseChangeLicensingDocumentTemplate =
        """
        {"openapi":"3.1.0","info":{"title":"Licensing","version":"1.0.0"},"x-teck-document-id":"licensing-v1","paths":{"/v1/licensing":{"get":{"operationId":"getLicense","responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/License"}}}}}}}},"components":{"schemas":{"License":{"$id":"__OBSERVER__license.json","type":"object","x-fixture-marker":"base-change-marker"}}}}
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
        using var logs = new HostLogCapture();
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
            configure: builder =>
            {
                _ = builder.Services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging
                    .SetMinimumLevel(LogLevel.Information)
                    .AddProvider(logs)));
            });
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
            AssertCredentialsNotLogged(logs);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>Each configured major version is served byte-for-byte from its own binding and cluster origin.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ServesEveryConfiguredDocumentVersionExactly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        await using var ordersV1Stub = await CatalogueStub.StartAsync(cancellationToken);
        ordersV1Stub.Serve("orders-v1", OrdersDocument, OrdersETag);
        await using var ordersV2Stub = await CatalogueStub.StartAsync(cancellationToken);
        ordersV2Stub.Serve("orders-v2", OrdersV2Document);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var documents = new CatalogueDocument[]
        {
            new("orders-v1", "orders", 1, "orders-v1", ordersV1Stub.Address, ["getCommerceCatalog"]),
            new("orders-v2", "orders", 2, "orders-v2", ordersV2Stub.Address, ["getCommerceCatalogV2"]),
        };
        var application = BuildCatalogueHost(
            "Testing",
            ordersV1Stub.Address,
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
            ordersV1Body.ShouldContain("\"title\":\"Orders\"");
            ordersV1Body.ShouldContain("\"version\":\"1.0.0\"");
            ordersV1Body.ShouldContain("\"x-teck-document-id\":\"orders-v1\"");
            ordersV1Body.ShouldNotContain("\"servers\"");
            ordersV1Body.ShouldNotContain("orders-v2");
            var ordersV2Body = await GetDocumentTextAsync(client, "/openapi/orders-v2.json", cancellationToken);
            ordersV2Body.ShouldContain("\"title\":\"Orders v2\"");
            ordersV2Body.ShouldContain("\"version\":\"2.0.0\"");
            ordersV2Body.ShouldContain("\"x-teck-document-id\":\"orders-v2\"");
            ordersV2Body.ShouldNotContain("\"servers\"");
            ordersV2Body.ShouldNotContain("orders-v1");
            using var scalar = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken);
            scalar.StatusCode.ShouldBe(HttpStatusCode.OK);
            var html = await scalar.Content.ReadAsStringAsync(cancellationToken);
            html.ShouldContain("""{"title":"orders-v1","url":"openapi/orders-v1.json"},{"title":"orders-v2","url":"openapi/orders-v2.json"}""");

            ordersV1Stub.Observations.Select(observation => observation.Path).ShouldBe(
            [
                "/openapi/orders-v1.json",
            ]);
            ordersV2Stub.Observations.Select(observation => observation.Path).ShouldBe(
            [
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

            clock.Advance(StaleWindow - FreshWindow - TimeSpan.FromSeconds(2));
            using var nearLimit = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            nearLimit.StatusCode.ShouldBe(HttpStatusCode.OK);
            var nearLimitBytes = await nearLimit.Content.ReadAsByteArrayAsync(cancellationToken);
            nearLimitBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeTrue();
            nearLimit.Headers.GetValues("Warning").ShouldHaveSingleItem().ShouldBe(StaleWarning);

            clock.Advance(TimeSpan.FromSeconds(2));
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
            new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", stub.Address, ["getCommerceCatalog"]),
            new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", stub.Address, ["getLicense"]),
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

    /// <summary>An invalid upstream document fails cold and keeps last good bytes when warm.</summary>
    /// <param name="document">The invalid upstream document.</param>
    /// <param name="marker">The marker that must never be served or leaked.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(InvalidOrdersDocument, WrongDocumentIdMarker)]
    [InlineData(XmlOrdersDocument, XmlInvalidMarker)]
    [InlineData(HtmlOrdersDocument, HtmlInvalidMarker)]
    [InlineData(MalformedJsonOrdersDocument, MalformedJsonMarker)]
    public async Task ReturnsSanitizedDependencyFailureForInvalidDocument(string document, string marker)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", document);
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
            timeProvider: clock);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            using var cold = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            cold.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            var coldBody = await cold.Content.ReadAsStringAsync(cancellationToken);
            coldBody.ShouldContain("dependency_unavailable");
            coldBody.ShouldNotContain(marker);

            stub.Serve("orders-v1", OrdersDocument);
            var goodBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            Encoding.UTF8.GetString(goodBytes).ShouldContain("\"x-teck-document-id\":\"orders-v1\"");

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            stub.Serve("orders-v1", document);
            using var warm = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            warm.StatusCode.ShouldBe(HttpStatusCode.OK);
            warm.Headers.GetValues("Warning").ShouldHaveSingleItem().ShouldBe(StaleWarning);
            var warmBytes = await warm.Content.ReadAsByteArrayAsync(cancellationToken);
            warmBytes.AsSpan().SequenceEqual(goodBytes).ShouldBeTrue();
            Encoding.UTF8.GetString(warmBytes).ShouldNotContain(marker);
            stub.BodyWrites.ShouldBe(3);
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

    /// <summary>Only actual loopback-to-loopback connections on the bound port are admitted.</summary>
    [Fact]
    public void RuntimeAdmitsOnlyLoopbackConnectionsOnTheBoundPort()
    {
        var runtime = new ApiCatalogueEndpointRuntime();
        runtime.Bind(new Uri("https://127.0.0.1:8443"));

        runtime.IsAllowedConnection(IPAddress.Loopback, IPAddress.Loopback, 8443).ShouldBeTrue();
        runtime.IsAllowedConnection(IPAddress.IPv6Loopback, IPAddress.IPv6Loopback, 8443).ShouldBeTrue();
        runtime.IsAllowedConnection(IPAddress.Loopback, IPAddress.Parse("10.0.0.1"), 8443).ShouldBeFalse();
        runtime.IsAllowedConnection(IPAddress.Any, IPAddress.Loopback, 8443).ShouldBeFalse();
        runtime.IsAllowedConnection(IPAddress.Loopback, IPAddress.Loopback, 8444).ShouldBeFalse();
        runtime.IsAllowedConnection(localAddress: null, remoteAddress: IPAddress.Loopback, localPort: 8443).ShouldBeFalse();
        runtime.IsAllowedConnection(localAddress: IPAddress.Loopback, remoteAddress: null, localPort: 8443).ShouldBeFalse();
        runtime.IsAllowedHost("127.0.0.1:8443").ShouldBeTrue();
        runtime.IsAllowedHost("example.invalid:8443").ShouldBeFalse();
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
            var document = new CatalogueDocument(id, service, majorVersion, id, new Uri("http://127.0.0.1:1"), ["getCommerceCatalog"]);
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

    /// <summary>Distinct document versions may never share one cluster identity.</summary>
    [Fact]
    public void RejectsDuplicateConfiguredClusterIdentity()
    {
        var certificate = CreateCertificate();
        try
        {
            var origin = new Uri("http://127.0.0.1:1");
            var v1 = new CatalogueDocument("orders-v1", "orders", 1, "orders-shared", origin, ["getCommerceCatalog"]);
            var v2 = new CatalogueDocument("orders-v2", "orders", 2, "orders-shared", origin, ["getCommerceCatalogV2"]);
            var exception = Should.Throw<InvalidOperationException>(() =>
                BuildCatalogueHost(
                    "Testing",
                    origin,
                    FreePort.Next(),
                    FreePort.Next(),
                    certificate.Path,
                    enabled: true,
                    CataloguePassword,
                    [v1, v2]));
            exception.Message.ShouldContain("ClusterId");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>A document origin outside the trusted versioned cluster registration is never accepted.</summary>
    [Fact]
    public void RejectsDocumentWithoutTrustedClusterRegistration()
    {
        var certificate = CreateCertificate();
        try
        {
            var exception = Should.Throw<InvalidOperationException>(() =>
            {
                var options = BaseArguments("Testing", new Uri("http://127.0.0.1:1"), FreePort.Next());
                options.Add("--Commerce:ApiCatalog:Enabled=true");
                options.Add("--Commerce:ApiCatalog:Password=" + CataloguePassword);
                options.Add(
                    "--Commerce:ApiCatalog:ListenUrl=https://127.0.0.1:"
                    + FreePort.Next().ToString(CultureInfo.InvariantCulture));
                options.Add("--Commerce:ApiCatalog:Certificate:Path=" + certificate.Path);
                options.Add("--Commerce:ApiCatalog:Certificate:Password=" + CertificatePassword);
                AddDocument(
                    options,
                    0,
                    new CatalogueDocument(
                        "orders-v1",
                        "orders",
                        1,
                        "orders-v1",
                        new Uri("http://127.0.0.1:1"),
                        ["getCommerceCatalog"]));
                options.Add("--Commerce:ApiCatalog:Documents:0:ClusterOrigin=http://127.0.0.1:1");
                _ = AdminGatewayHostApi.Build([.. options]);
            });
            exception.Message.ShouldContain("Clusters");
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
            var document = new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", new Uri("http://127.0.0.1:1"), ["getCommerceCatalog"]);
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

    /// <summary>A document that documents one operation outside its allowlist is rejected; cold is 503 and warm keeps the last good bytes.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task RejectsDocumentedOperationOutsideConfiguredAllowlist()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", ExtraOperationDocument);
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
            timeProvider: clock);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            using var cold = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            cold.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            var coldBody = await cold.Content.ReadAsStringAsync(cancellationToken);
            coldBody.ShouldContain("dependency_unavailable");
            coldBody.ShouldNotContain(ExtraOperationId);

            stub.Serve("orders-v1", OrdersDocument);
            var goodBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            var goodBody = Encoding.UTF8.GetString(goodBytes);
            goodBody.ShouldContain("\"operationId\":\"getCommerceCatalog\"");
            goodBody.ShouldNotContain(ExtraOperationId);

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            stub.Serve("orders-v1", ExtraOperationDocument);
            using var warm = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            warm.StatusCode.ShouldBe(HttpStatusCode.OK);
            var warmBytes = await warm.Content.ReadAsByteArrayAsync(cancellationToken);
            warmBytes.AsSpan().SequenceEqual(goodBytes).ShouldBeTrue();
            warm.Headers.GetValues("Warning").ShouldHaveSingleItem().ShouldBe(StaleWarning);
            var warmBody = Encoding.UTF8.GetString(warmBytes);
            warmBody.ShouldNotContain("\"operationId\":\"" + ExtraOperationId + "\"");
            warmBody.ShouldNotContain("/v1/commerce/catalog/purge");
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>
    /// An allowlisted operationId is still rejected when its effective method or path differs from the frozen
    /// orders-v1 route table, and the rejected document is never cached or rendered.
    /// </summary>
    /// <param name="document">The document whose effective operation location is outside the route contract.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(WrongMethodOrdersDocument)]
    [InlineData(WrongPathOrdersDocument)]
    public async Task RejectsOrdersOperationOutsideItsFrozenMethodOrPath(string document)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", document);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var rejected = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
                rejected.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                var rejectedBody = await rejected.Content.ReadAsStringAsync(cancellationToken);
                rejectedBody.ShouldContain("dependency_unavailable");
                rejectedBody.ShouldNotContain(IneffectiveRouteMarker);
            }

            stub.BodyWrites.ShouldBe(2);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>A path-item reference is resolved before the effective method, path and operation are validated.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ServesOperationFromAnEffectivePathItemReference()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", PathItemReferenceOrdersDocument);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            var body = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken);
            body.ShouldContain("\"operationId\":\"getCommerceCatalog\"");
            body.ShouldContain("#/components/pathItems/Catalog");
            body.ShouldNotContain("\"servers\"");
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>
    /// A same-origin TLS trust rotation retires the old transport, the active generation validates the rotated root
    /// on a new connection, and the held old refresh can neither replace cached bytes nor extend their freshness.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Fact]
#pragma warning disable MA0051 // The ordered trust-rotation scenario reads better as one sequence.
    public async Task CatalogueSameOriginTrustRotationFencesRetiredRefresh()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateCertificate();
        using var tls = new UpstreamTlsMaterial();
        await using var stub = await CatalogueStub.StartTlsAsync(
            tls.Server,
            requireClientCertificate: false,
            cancellationToken);
        stub.Serve("orders-v1", OldTrustOrdersDocument);
        var mutableConfiguration = new CatalogueConfigurationProvider();
        mutableConfiguration.SetTrust(TrustFingerprint, tls.AuthorityPath);
        mutableConfiguration.ReplaceDocuments(
        [
            new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", stub.Address, ["getCommerceCatalog"]),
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
            },
            caCertificatePath: tls.AuthorityPath);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            var oldBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            Encoding.UTF8.GetString(oldBytes).ShouldContain(OldTrustOrderMarker);
            stub.BodyWrites.ShouldBe(1);

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            var holdStarted = stub.HoldNextAsync("orders-v1");
            stub.Serve("orders-v1", HeldRefreshOrdersDocument);
            var retiredRefresh = SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
#pragma warning disable VSTHRD003 // The stub-owned hold is a test signal awaited under a bounded deadline.
            _ = await holdStarted.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cancellationToken);
#pragma warning restore VSTHRD003

            mutableConfiguration.SetTrust(RotatedTrustFingerprint, tls.RotatedAuthorityPath);
            configuration.Reload();
            stub.RotateServerCertificate(tls.RotatedServer);
            stub.Serve("orders-v1", RotatedTrustOrdersDocument);

            var activeBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            var activeBody = Encoding.UTF8.GetString(activeBytes);
            activeBody.ShouldContain(RotatedTrustOrderMarker);
            activeBody.ShouldContain("rotated-local-reference");
            activeBody.ShouldContain("#/components/schemas/Catalog");
            activeBody.ShouldNotContain(OldTrustOrderMarker);
            activeBody.ShouldNotContain(HeldRefreshOrderMarker);
            stub.BodyWrites.ShouldBe(2);

            var established = stub.Observations;
            established.Count.ShouldBe(3);
            string.Equals(established[0].ConnectionId, established[1].ConnectionId, StringComparison.Ordinal)
                .ShouldBeTrue("the held refresh must reuse the old-generation connection");
            string.Equals(established[2].ConnectionId, established[1].ConnectionId, StringComparison.Ordinal)
                .ShouldBeFalse("the active generation must fetch on a new trusted connection");

            using (var scalar = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken))
            {
                scalar.StatusCode.ShouldBe(HttpStatusCode.OK);
                var scalarHtml = await scalar.Content.ReadAsStringAsync(cancellationToken);
                scalarHtml.ShouldContain("orders-v1");
                scalarHtml.ShouldNotContain(HeldRefreshOrderMarker);
            }

            var rendered = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken);
            rendered.ShouldContain("rotated-local-reference");
            rendered.ShouldContain("#/components/schemas/Catalog");
            rendered.ShouldNotContain(HeldRefreshOrderMarker);

            var timeHeldAfterRotation = TimeSpan.FromSeconds(30);
            clock.Advance(timeHeldAfterRotation);
            stub.ReleaseHold();
            using var retired = await retiredRefresh;
            retired.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            var retiredBody = await retired.Content.ReadAsStringAsync(cancellationToken);
            AssertSanitizedDependencyUnavailable(retiredBody, stub.Address);
            retiredBody.ShouldNotContain(HeldRefreshOrderMarker);
            stub.BodyWrites.ShouldBe(3);

            using var cached = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            cached.StatusCode.ShouldBe(HttpStatusCode.OK);
            cached.Headers.Contains("Warning").ShouldBeFalse();
            var afterRelease = await cached.Content.ReadAsByteArrayAsync(cancellationToken);
            afterRelease.AsSpan().SequenceEqual(activeBytes)
                .ShouldBeTrue("the retired completion must not replace the active cache bytes");
            stub.Observations.Count.ShouldBe(3);
            stub.BodyWrites.ShouldBe(3);

            // The active entry will be 61 seconds old; a retired completion timestamped 30 seconds after the
            // active fetch would still be fresh.
            clock.Advance(FreshWindow - timeHeldAfterRotation + TimeSpan.FromSeconds(1));
            using var refreshed = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            refreshed.StatusCode.ShouldBe(HttpStatusCode.OK);
            refreshed.Headers.Contains("Warning").ShouldBeFalse();
            var refreshedBytes = await refreshed.Content.ReadAsByteArrayAsync(cancellationToken);
            refreshedBytes.AsSpan().SequenceEqual(activeBytes)
                .ShouldBeTrue("the refresh after the active TTL must return the rotated bytes");
            var afterExpiry = stub.Observations;
            afterExpiry.Count.ShouldBe(4);
            string.Equals(afterExpiry[3].ConnectionId, established[1].ConnectionId, StringComparison.Ordinal)
                .ShouldBeFalse("the next refresh must not reuse the retired connection");
            stub.BodyWrites.ShouldBe(4);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }
#pragma warning restore MA0051

    /// <summary>
    /// Through the authenticated staff catalogue surface, a permitted local reference is served while an external
    /// reference and a schema base change are rejected before they can be rendered or cached, with no egress.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Fact]
#pragma warning disable MA0051 // The confined-reference proof reads better as one ordered scenario.
    public async Task CatalogueStaffRenderConfinesReferences()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        await using var egress = await EgressObserver.StartAsync(cancellationToken);
        stub.Serve("orders-v1", ReferenceConfinedOrdersDocument);
        stub.Serve("licensing-v1", ExternalReferenceLicensingDocument(egress.Address));
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var documents = new CatalogueDocument[]
        {
            new("orders-v1", "orders", 1, "orders-v1", stub.Address, ["getCommerceCatalog"]),
            new("licensing-v1", "licensing", 1, "licensing-v1", stub.Address, ["getLicense"]),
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

            using var scalar = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken);
            scalar.StatusCode.ShouldBe(HttpStatusCode.OK);
            var scalarHtml = await scalar.Content.ReadAsStringAsync(cancellationToken);
            scalarHtml.ShouldContain("orders-v1");
            scalarHtml.ShouldContain("licensing-v1");
            scalarHtml.ShouldNotContain(ExternalReferenceMarker);
            scalarHtml.ShouldNotContain(BaseChangeMarker);

            var ordersBody = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken);
            ordersBody.ShouldContain("#/components/schemas/Catalog");
            ordersBody.ShouldContain(LocalReferenceMarker);
            ordersBody.ShouldNotContain(egress.Address.AbsoluteUri);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var rejected = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/licensing-v1.json", cancellationToken);
                rejected.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                var rejectedBody = await rejected.Content.ReadAsStringAsync(cancellationToken);
                rejectedBody.ShouldContain("dependency_unavailable");
                rejectedBody.ShouldNotContain(ExternalReferenceMarker);
                rejectedBody.ShouldNotContain(egress.Address.AbsoluteUri);
            }

            stub.Serve("licensing-v1", BaseChangeLicensingDocument(egress.Address));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var rejected = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/licensing-v1.json", cancellationToken);
                rejected.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                var rejectedBody = await rejected.Content.ReadAsStringAsync(cancellationToken);
                rejectedBody.ShouldContain("dependency_unavailable");
                rejectedBody.ShouldNotContain(BaseChangeMarker);
                rejectedBody.ShouldNotContain(egress.Address.AbsoluteUri);
            }

            using var renderedAgain = await SendAuthorizedAsync(client, HttpMethod.Get, "/scalar", cancellationToken);
            renderedAgain.StatusCode.ShouldBe(HttpStatusCode.OK);
            var renderedAgainHtml = await renderedAgain.Content.ReadAsStringAsync(cancellationToken);
            renderedAgainHtml.ShouldNotContain(ExternalReferenceMarker);
            renderedAgainHtml.ShouldNotContain(BaseChangeMarker);
            renderedAgainHtml.ShouldNotContain(egress.Address.AbsoluteUri);
            egress.Requests.ShouldBe(0);

            stub.Serve("licensing-v1", ReferenceConfinedLicensingDocument);
            var licensingBody = await GetDocumentTextAsync(client, "/openapi/licensing-v1.json", cancellationToken);
            licensingBody.ShouldContain("#/components/schemas/License");
            licensingBody.ShouldContain(LocalLicenseReferenceMarker);
            licensingBody.ShouldNotContain(ExternalReferenceMarker);
            licensingBody.ShouldNotContain(BaseChangeMarker);
            licensingBody.ShouldNotContain(egress.Address.AbsoluteUri);
            egress.Requests.ShouldBe(0);

            stub.Observations.Count.ShouldBe(6);
            stub.Observations.ShouldAllBe(observation => observation.Authorization == null);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }
#pragma warning restore MA0051

    /// <summary>A slow upstream consumes one fixed refresh budget across protocol attempts and body handling.</summary>
    /// <returns>The bounded-deadline assertion task.</returns>
    [Fact]
    public async Task SlowUpstreamUsesOneFixedRefreshBudget()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument, delay: TimeSpan.FromSeconds(3));
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken).ConfigureAwait(true);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2.5));
        }
        finally
        {
            await application.StopAsync(CancellationToken.None).ConfigureAwait(true);
            await application.DisposeAsync().ConfigureAwait(true);
            certificate.Dispose();
        }
    }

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
        var certificate = CreateCertificate();
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var documents = new CatalogueDocument[]
        {
            new("orders-v1", "orders", 1, "orders-v1", stack.OrdersHttpAddress, orderOperations),
            new("licensing-v1", "licensing", 1, "licensing-v1", stack.LicensingAddress, ["getLicense"]),
        };
        var application = BuildCatalogueHost(
            "Testing",
            stack.OrdersHttpAddress,
            adminPort,
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword,
            documents);
        await application.StartAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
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
            await application.StopAsync(CancellationToken.None).ConfigureAwait(true);
            await application.DisposeAsync().ConfigureAwait(true);
            certificate.Dispose();
        }
    }

    /// <summary>A removed binding is retired on reload and a held refresh cannot revive it when re-added.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
#pragma warning disable MA0051 // The removed-binding ordering proof reads better as one sequence.
    public async Task CatalogueRemovedBindingRetiresHeldRefresh()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateCertificate();
        await using var stub = await CatalogueStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument, OrdersETag);
        var mutableConfiguration = new CatalogueConfigurationProvider();
        mutableConfiguration.ReplaceDocuments(
        [
            new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", stub.Address, ["getCommerceCatalog"]),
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

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            var holdStarted = stub.HoldNextAsync("orders-v1");
            stub.Serve("orders-v1", HeldRefreshOrdersDocument);
            var heldRefresh = SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
#pragma warning disable VSTHRD003 // The stub-owned hold is a test signal awaited under a bounded deadline.
            _ = await holdStarted.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cancellationToken);
#pragma warning restore VSTHRD003

            mutableConfiguration.ReplaceDocuments([]);
            configuration.Reload();
            stub.ReleaseHold();

            using var removed = await heldRefresh;
            removed.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            var removedBody = await removed.Content.ReadAsStringAsync(cancellationToken);
            removedBody.ShouldNotContain(HeldRefreshOrderMarker);
            stub.BodyWrites.ShouldBe(2);

            stub.Serve("orders-v1", ReaddedOrdersDocument);
            mutableConfiguration.ReplaceDocuments(
            [
                new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", stub.Address, ["getCommerceCatalog"]),
            ]);
            configuration.Reload();

            var readdedBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            var readdedBody = Encoding.UTF8.GetString(readdedBytes);
            readdedBody.ShouldContain(ReaddedOrdersMarker);
            readdedBody.ShouldNotContain(HeldRefreshOrderMarker);
            readdedBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeFalse();
            stub.Observations.Count.ShouldBe(3);
            stub.BodyWrites.ShouldBe(3);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }
#pragma warning restore MA0051

    /// <summary>An enabled catalogue entry without an operation allowlist fails startup.</summary>
    [Fact]
    public void RefusesCatalogueDocumentWithoutOperationAllowlist()
    {
        var certificate = CreateCertificate();
        try
        {
            var document = new CatalogueDocument(
                "orders-v1",
                "orders",
                1,
                "orders-v1",
                new Uri("http://127.0.0.1:1"),
                []);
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
            exception.Message.ShouldContain("OperationIds");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>A duplicate operation allowlist entry fails startup.</summary>
    [Fact]
    public void RejectsDuplicateCatalogueOperationAllowlist()
    {
        var certificate = CreateCertificate();
        try
        {
            var document = new CatalogueDocument(
                "orders-v1",
                "orders",
                1,
                "orders-v1",
                new Uri("http://127.0.0.1:1"),
                ["getCommerceCatalog", "getCommerceCatalog"]);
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
            exception.Message.ShouldContain("duplicate");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>A configured trust material file that cannot be read fails startup instead of widening trust.</summary>
    [Fact]
    public void RefusesUnreadableTrustMaterial()
    {
        var certificate = CreateCertificate();
        try
        {
            var exception = Should.Throw<InvalidOperationException>(() =>
            {
                var options = BaseArguments("Testing", new Uri("http://127.0.0.1:1"), FreePort.Next());
                options.Add("--Commerce:ApiCatalog:Enabled=true");
                options.Add("--Commerce:ApiCatalog:Password=" + CataloguePassword);
                options.Add(
                    "--Commerce:ApiCatalog:ListenUrl=https://127.0.0.1:"
                    + FreePort.Next().ToString(CultureInfo.InvariantCulture));
                options.Add("--Commerce:ApiCatalog:Certificate:Path=" + certificate.Path);
                options.Add("--Commerce:ApiCatalog:Certificate:Password=" + CertificatePassword);
                options.Add(
                    "--Commerce:ApiCatalog:Trust:CaCertificatePath="
                    + Path.Combine(Path.GetTempPath(), "missing-trust-" + Guid.NewGuid().ToString("N") + ".pem"));
                AddDocument(
                    options,
                    0,
                    new CatalogueDocument(
                        "orders-v1",
                        "orders",
                        1,
                        "orders-v1",
                        new Uri("http://127.0.0.1:1"),
                        ["getCommerceCatalog"]));
                options.Add("--Commerce:ApiCatalog:Clusters:orders-v1:Origin=http://127.0.0.1:1");
                _ = AdminGatewayHostApi.Build([.. options]);
            });
            exception.Message.ShouldContain("readable");
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>An upstream TLS chain is accepted only when it chains to the configured custom root.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
#pragma warning disable MA0051 // The trusted and untrusted TLS verdicts read better as one ordered scenario.
    public async Task CatalogueValidatesUpstreamAgainstConfiguredCustomRoot()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        try
        {
            using var tls = new UpstreamTlsMaterial();
            await using var trustedStub = await CatalogueStub.StartTlsAsync(
                tls.Server,
                requireClientCertificate: false,
                cancellationToken);
            trustedStub.Serve("orders-v1", OrdersDocument);
            var trustedPort = FreePort.Next();
            var trustedApplication = BuildCatalogueHost(
                "Testing",
                trustedStub.Address,
                FreePort.Next(),
                trustedPort,
                certificate.Path,
                enabled: true,
                CataloguePassword,
                OrdersDocuments(trustedStub.Address),
                caCertificatePath: tls.AuthorityPath);
            await trustedApplication.StartAsync(cancellationToken);
            try
            {
                using var client = CreateClient(trustedPort, certificate.Thumbprint);
                var body = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken);
                body.ShouldContain("\"x-teck-document-id\":\"orders-v1\"");
                trustedStub.Observations.Count.ShouldBe(1);
            }
            finally
            {
                await trustedApplication.StopAsync(CancellationToken.None);
                await trustedApplication.DisposeAsync();
            }

            await using var untrustedStub = await CatalogueStub.StartTlsAsync(
                tls.Server,
                requireClientCertificate: false,
                cancellationToken);
            untrustedStub.Serve("orders-v1", OrdersDocument);
            var untrustedPort = FreePort.Next();
            var untrustedApplication = BuildCatalogueHost(
                "Testing",
                untrustedStub.Address,
                FreePort.Next(),
                untrustedPort,
                certificate.Path,
                enabled: true,
                CataloguePassword,
                OrdersDocuments(untrustedStub.Address),
                caCertificatePath: tls.WrongAuthorityPath);
            await untrustedApplication.StartAsync(cancellationToken);
            try
            {
                using var client = CreateClient(untrustedPort, certificate.Thumbprint);
                using var response = await SendAuthorizedAsync(
                    client,
                    HttpMethod.Get,
                    "/openapi/orders-v1.json",
                    cancellationToken);
                response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                body.ShouldContain("dependency_unavailable");
                untrustedStub.Observations.ShouldBeEmpty();
            }
            finally
            {
                await untrustedApplication.StopAsync(CancellationToken.None);
                await untrustedApplication.DisposeAsync();
            }
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>A trusted upstream leaf must also be valid for TLS server authentication.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task CatalogueRejectsUpstreamCertificateWithoutServerAuthenticationPurpose()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var certificate = CreateCertificate();
        using var tls = new UpstreamTlsMaterial();
        await using var stub = await CatalogueStub.StartTlsAsync(
            tls.WrongPurposeServer,
            requireClientCertificate: false,
            cancellationToken,
            presentWrongPurposeCertificate: true);
        stub.Serve("orders-v1", OrdersDocument);
        var cataloguePort = FreePort.Next();
        await using var application = BuildCatalogueHost(
            "Testing",
            stub.Address,
            FreePort.Next(),
            cataloguePort,
            certificate.Path,
            enabled: true,
            CataloguePassword,
            OrdersDocuments(stub.Address),
            caCertificatePath: tls.AuthorityPath);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateClient(cataloguePort, certificate.Thumbprint);
            using var response = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            AssertSanitizedDependencyUnavailable(body, stub.Address);
            body.ShouldNotContain(tls.WrongPurposeServer.Thumbprint);
            stub.Observations.ShouldBeEmpty();
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>A loaded trust policy keeps the certificate bytes it hashed even if the source path changes.</summary>
    [Fact]
    public void TrustPolicySnapshotsMaterialAtLoad()
    {
        using var tls = new UpstreamTlsMaterial();
        var path = Path.Combine(Path.GetTempPath(), "commerce-trust-snapshot-" + Guid.NewGuid().ToString("N") + ".pem");
        File.Copy(tls.AuthorityPath, path);
        try
        {
            using var configuration = new ConfigurationManager();
            configuration["Commerce:ApiCatalog:Trust:Fingerprint"] = "snapshot-rotation";
            configuration["Commerce:ApiCatalog:Trust:CaCertificatePath"] = path;
            var policy = ApiCatalogueTrustPolicy.Load(configuration.GetSection("Commerce:ApiCatalog:Trust"));
            var roots = policy.LoadRootCertificates();
            _ = roots.ShouldNotBeNull();
            try
            {
                roots[0].Thumbprint.ShouldBe(tls.Authority.Thumbprint);

                File.Copy(tls.WrongAuthorityPath, path, overwrite: true);
                var afterReplacement = policy.LoadRootCertificates();
                _ = afterReplacement.ShouldNotBeNull();
                try
                {
                    afterReplacement[0].Thumbprint.ShouldBe(tls.Authority.Thumbprint);
                }
                finally
                {
                    ApiCatalogueTrustPolicy.DisposeCertificates(afterReplacement);
                }

                var reloaded = ApiCatalogueTrustPolicy.Load(configuration.GetSection("Commerce:ApiCatalog:Trust"));
                reloaded.TrustFingerprint.ShouldNotBe(policy.TrustFingerprint, StringComparer.Ordinal);
            }
            finally
            {
                ApiCatalogueTrustPolicy.DisposeCertificates(roots);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
#pragma warning restore MA0051

    /// <summary>A configured client certificate is presented when the upstream demands mutual TLS.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
#pragma warning disable MA0051 // The mutual-TLS proof reads better as one ordered scenario.
    public async Task CataloguePresentsConfiguredClientCertificate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateCertificate();
        try
        {
            using var tls = new UpstreamTlsMaterial();
            await using var stub = await CatalogueStub.StartTlsAsync(
                tls.Server,
                requireClientCertificate: true,
                cancellationToken);
            stub.Serve("orders-v1", OrdersDocument);
            var withClientPort = FreePort.Next();
            var withClientCertificate = BuildCatalogueHost(
                "Testing",
                stub.Address,
                FreePort.Next(),
                withClientPort,
                certificate.Path,
                enabled: true,
                CataloguePassword,
                OrdersDocuments(stub.Address),
                caCertificatePath: tls.AuthorityPath,
                clientCertificatePath: tls.ClientPath,
                clientCertificatePassword: UpstreamTlsMaterial.ClientCertificatePassword);
            await withClientCertificate.StartAsync(cancellationToken);
            try
            {
                using var client = CreateClient(withClientPort, certificate.Thumbprint);
                var body = await GetDocumentTextAsync(client, "/openapi/orders-v1.json", cancellationToken);
                body.ShouldContain("\"x-teck-document-id\":\"orders-v1\"");
            }
            finally
            {
                await withClientCertificate.StopAsync(CancellationToken.None);
                await withClientCertificate.DisposeAsync();
            }

            var withoutClientPort = FreePort.Next();
            var withoutClientCertificate = BuildCatalogueHost(
                "Testing",
                stub.Address,
                FreePort.Next(),
                withoutClientPort,
                certificate.Path,
                enabled: true,
                CataloguePassword,
                OrdersDocuments(stub.Address),
                caCertificatePath: tls.AuthorityPath);
            await withoutClientCertificate.StartAsync(cancellationToken);
            try
            {
                using var client = CreateClient(withoutClientPort, certificate.Thumbprint);
                using var response = await SendAuthorizedAsync(
                    client,
                    HttpMethod.Get,
                    "/openapi/orders-v1.json",
                    cancellationToken);
                response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                body.ShouldContain("dependency_unavailable");
            }
            finally
            {
                await withoutClientCertificate.StopAsync(CancellationToken.None);
                await withoutClientCertificate.DisposeAsync();
            }
        }
        finally
        {
            certificate.Dispose();
        }
    }
#pragma warning restore MA0051

    private static void AssertSanitizedDependencyUnavailable(string body, Uri upstreamAddress)
    {
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().ShouldBe("dependency_unavailable");
        problem.RootElement.GetProperty("detail").GetString()
            .ShouldBe("A required dependency is temporarily unavailable; retry with backoff.");
        body.ShouldNotContain(upstreamAddress.AbsoluteUri);
    }

    private static void AssertCredentialsNotLogged(HostLogCapture logs)
    {
        var basicCredential = Convert.ToBase64String(Encoding.UTF8.GetBytes("catalogue:" + CataloguePassword));
        var wrongBasicCredential = Convert.ToBase64String(
            Encoding.UTF8.GetBytes("catalogue:" + WrongCataloguePassword));
        var messages = logs.AllMessages();
        messages.ShouldNotBeEmpty();
        messages.ShouldAllBe(message =>
            !message.Contains(CataloguePassword, StringComparison.Ordinal)
            && !message.Contains(WrongCataloguePassword, StringComparison.Ordinal)
            && !message.Contains(basicCredential, StringComparison.Ordinal)
            && !message.Contains(wrongBasicCredential, StringComparison.Ordinal));
    }

    private static async Task AssertRejectedCredentialsAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var missing = new HttpRequestMessage(HttpMethod.Get, "/openapi/orders-v1.json");
        using var missingResponse = await client.SendAsync(missing, cancellationToken);
        missingResponse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        missingResponse.Headers.WwwAuthenticate.ToString().ShouldBe(BasicChallenge);

        using var wrong = new HttpRequestMessage(HttpMethod.Get, "/openapi/orders-v1.json");
        AddBasic(wrong, WrongCataloguePassword);
        using var wrongResponse = await client.SendAsync(wrong, cancellationToken);
        wrongResponse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        wrongResponse.Headers.WwwAuthenticate.ToString().ShouldBe(BasicChallenge);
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
            new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", stub.Address, ["getLicense"]),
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
            new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", stub.Address, ["getCommerceCatalog"]),
            new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", stub.Address, ["getLicense"]),
        ]);
        configuration.Reload();

        var readdedBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
        var readdedBody = Encoding.UTF8.GetString(readdedBytes);
        readdedBody.ShouldContain(ReaddedOrdersMarker);
        readdedBody.ShouldNotContain("\"title\":\"Orders\"");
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
        Action<WebApplicationBuilder>? configure = null,
        string? caCertificatePath = null,
        string? clientCertificatePath = null,
        string? clientCertificatePassword = null)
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
            if (timeProvider is not null)
            {
                _ = builder.Services.RemoveAll<TimeProvider>();
                _ = builder.Services.AddSingleton<TimeProvider>(timeProvider);
            }

            configure?.Invoke(builder);
        });
    }

    private static IReadOnlyList<CatalogueDocument> OrdersDocuments(Uri origin) =>
    [
        new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", origin, ["getCommerceCatalog"]),
    ];

    private static IReadOnlyList<CatalogueDocument> DefaultDocuments(Uri origin) =>
    [
        new CatalogueDocument("orders-v1", "orders", 1, "orders-v1", origin, ["getCommerceCatalog"]),
        new CatalogueDocument("licensing-v1", "licensing", 1, "licensing-v1", origin, ["getLicense"]),
    ];

    private static string ExternalReferenceLicensingDocument(Uri observerAddress) =>
        ExternalReferenceLicensingDocumentTemplate.Replace(
            "__OBSERVER__",
            observerAddress.AbsoluteUri,
            StringComparison.Ordinal);

    private static string BaseChangeLicensingDocument(Uri observerAddress) =>
        BaseChangeLicensingDocumentTemplate.Replace(
            "__OBSERVER__",
            observerAddress.AbsoluteUri,
            StringComparison.Ordinal);

    private static List<string> BaseArguments(string environment, Uri stubAddress, int adminPort) =>
    [
        "--environment=" + environment,
        "--urls=http://127.0.0.1:" + adminPort.ToString(CultureInfo.InvariantCulture),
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

    private sealed record StubObservation(string Path, string ConnectionId, string? Authorization, string IfNoneMatch);

    private sealed record StubResponse(string? Document, string? ETag, HttpStatusCode? Status, TimeSpan Delay = default);

    private sealed class CatalogueStub : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly ServerCertificateSelection? _certificateSelection;
        private readonly ConcurrentDictionary<string, StubResponse> _responses = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<StubObservation> _observations = new();
        private readonly Lock _holdGate = new();
        private string? _heldDocumentId;
        private TaskCompletionSource<bool>? _holdStarted;
        private TaskCompletionSource<bool>? _holdRelease;
        private int _holdRemaining;
        private int _bodyWrites;

        private CatalogueStub(WebApplication application, ServerCertificateSelection? certificateSelection = null)
        {
            _application = application;
            _certificateSelection = certificateSelection;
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

        internal static async Task<CatalogueStub> StartTlsAsync(
            X509Certificate2 serverCertificate,
            bool requireClientCertificate,
            CancellationToken cancellationToken,
            bool presentWrongPurposeCertificate = false)
        {
            var certificateSelection = new ServerCertificateSelection(serverCertificate);
            var builder = WebApplication.CreateBuilder();
            _ = builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1;
                    _ = listen.UseHttps(https =>
                    {
                        https.ServerCertificateSelector = (_, _) => certificateSelection.Certificate;
                        if (presentWrongPurposeCertificate)
                        {
                            // Present the leaf to the gateway instead of letting Kestrel reject its EKU first.
                            https.OnAuthenticate = (_, options) =>
                                options.ServerCertificateSelectionCallback = (_, _) => certificateSelection.Certificate;
                        }

                        if (requireClientCertificate)
                        {
                            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                            https.ClientCertificateValidation = static (_, _, _) => true;
                        }
                    });
                });
            });
            var application = builder.Build();
            var stub = new CatalogueStub(application, certificateSelection);
            _ = application.MapGet("/openapi/{documentId}.json", stub.HandleAsync);
            await application.StartAsync(cancellationToken);
            var address = application.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            stub.Address = new Uri(address);
            return stub;
        }

        internal void RotateServerCertificate(X509Certificate2 serverCertificate) =>
            (_certificateSelection ?? throw new InvalidOperationException("Only TLS catalogue stubs can rotate certificates."))
                .Rotate(serverCertificate);

        internal void Serve(string documentId, string document, string? etag = null, TimeSpan delay = default) =>
            _responses[documentId] = new StubResponse(document, etag, Status: null, delay);

        internal void Fail(string documentId) =>
            _responses[documentId] = new StubResponse(Document: null, ETag: null, HttpStatusCode.InternalServerError);

        internal Task<bool> HoldNextAsync(string documentId)
        {
            lock (_holdGate)
            {
                _heldDocumentId = documentId;
                _holdStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _holdRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _holdRemaining = 1;
#pragma warning disable VSTHRD003 // The hold task is a test-owned signal awaited under a bounded deadline.
                return _holdStarted.Task;
#pragma warning restore VSTHRD003
            }
        }

        internal void ReleaseHold()
        {
            TaskCompletionSource<bool>? release;
            lock (_holdGate)
            {
                release = _holdRelease;
                _heldDocumentId = null;
                _holdStarted = null;
                _holdRelease = null;
                _holdRemaining = 0;
            }

            _ = release?.TrySetResult(true);
        }

        private async Task HandleAsync(HttpContext context, string documentId)
        {
            _observations.Enqueue(new StubObservation(
                context.Request.Path,
                context.Connection.Id,
                context.Request.Headers.Authorization,
                context.Request.Headers.IfNoneMatch.ToString()));
            _ = _responses.TryGetValue(documentId, out var response);

            TaskCompletionSource<bool>? started = null;
            TaskCompletionSource<bool>? release = null;
            lock (_holdGate)
            {
                if (_holdRemaining > 0 && string.Equals(_heldDocumentId, documentId, StringComparison.Ordinal))
                {
                    _holdRemaining--;
                    started = _holdStarted;
                    release = _holdRelease;
                }
            }

            if (started is not null && release is not null)
            {
                _ = started.TrySetResult(true);
                _ = await release.Task.WaitAsync(context.RequestAborted);
            }

            if (response is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (response.Delay > TimeSpan.Zero)
            {
                await Task.Delay(response.Delay, context.RequestAborted);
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

    private sealed class ServerCertificateSelection(X509Certificate2 certificate)
    {
        private X509Certificate2 _certificate = certificate;

        internal X509Certificate2 Certificate => Volatile.Read(ref _certificate);

        internal void Rotate(X509Certificate2 certificate) => Volatile.Write(ref _certificate, certificate);
    }

    private sealed class EgressObserver : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private int _requests;

        private EgressObserver(WebApplication application)
        {
            _application = application;
        }

        internal Uri Address { get; private set; } = null!;

        internal int Requests => Volatile.Read(ref _requests);

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await _application.StopAsync(CancellationToken.None);
            await _application.DisposeAsync();
        }

        internal static async Task<EgressObserver> StartAsync(CancellationToken cancellationToken)
        {
            var builder = WebApplication.CreateBuilder(["--urls=http://127.0.0.1:0"]);
            var application = builder.Build();
            var observer = new EgressObserver(application);
            application.Run(context =>
            {
                _ = Interlocked.Increment(ref observer._requests);
                context.Response.StatusCode = StatusCodes.Status418ImATeapot;
                return Task.CompletedTask;
            });
            await application.StartAsync(cancellationToken);
            var address = application.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            observer.Address = new Uri(address);
            return observer;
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
        private const string TrustCaCertificatePathKey = "Commerce:ApiCatalog:Trust:CaCertificatePath";

        private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);
        private string? _trustFingerprint;

        public override void Load()
        {
            var values = new Dictionary<string, string?>(_values, StringComparer.OrdinalIgnoreCase);
            if (_trustFingerprint is not null)
            {
                values["Commerce:ApiCatalog:Trust:Fingerprint"] = _trustFingerprint;
            }

            Data = values;
        }

        internal void SetTrust(string trustFingerprint, string? caCertificatePath)
        {
            _trustFingerprint = trustFingerprint;
            if (caCertificatePath is null)
            {
                _ = _values.Remove(TrustCaCertificatePathKey);
            }
            else
            {
                _values[TrustCaCertificatePathKey] = caCertificatePath;
            }
        }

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
                _values["Commerce:ApiCatalog:Clusters:" + document.ClusterId + ":Origin"] = document.Origin.AbsoluteUri;
                for (var operationIndex = 0; operationIndex < document.OperationIds.Count; operationIndex++)
                {
                    _values[prefix + "OperationIds:" + operationIndex.ToString(CultureInfo.InvariantCulture)] =
                        document.OperationIds[operationIndex];
                }

                index++;
            }
        }
    }

    private sealed class CatalogueConfigurationSource(CatalogueConfigurationProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }

    private sealed class UpstreamTlsMaterial : IDisposable
    {
        internal const string ClientCertificatePassword = "fixture-upstream-client-password";

        private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
        private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
        private readonly List<string> _paths = [];

        internal UpstreamTlsMaterial()
        {
            Authority = CreateAuthority();
            AuthorityPath = WriteCertificatePem(Authority, "fixture-upstream-ca-");
            using (var wrongAuthority = CreateAuthority())
            {
                WrongAuthorityPath = WriteCertificatePem(wrongAuthority, "fixture-wrong-ca-");
            }

            RotatedAuthority = CreateAuthority();
            RotatedAuthorityPath = WriteCertificatePem(RotatedAuthority, "fixture-rotated-ca-");
            Server = CreateServerCertificate(Authority);
            RotatedServer = CreateServerCertificate(RotatedAuthority);
            WrongPurposeServer = CreateServerCertificate(Authority, ClientAuthenticationOid);
            Client = CreateClientCertificate(Authority);
            ClientPath = WriteClientCertificate(Client, "fixture-client-");
        }

        internal X509Certificate2 Authority { get; }

        internal X509Certificate2 RotatedAuthority { get; }

        internal X509Certificate2 Server { get; }

        internal X509Certificate2 RotatedServer { get; }

        internal X509Certificate2 WrongPurposeServer { get; }

        internal X509Certificate2 Client { get; }

        internal string AuthorityPath { get; }

        internal string RotatedAuthorityPath { get; }

        internal string WrongAuthorityPath { get; }

        internal string ClientPath { get; }

        public void Dispose()
        {
            Server.Dispose();
            RotatedServer.Dispose();
            WrongPurposeServer.Dispose();
            Client.Dispose();
            Authority.Dispose();
            RotatedAuthority.Dispose();
            foreach (var path in _paths)
            {
                File.Delete(path);
            }
        }

        private static X509Certificate2 CreateAuthority()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=Fixture Upstream CA " + Guid.NewGuid().ToString("N"),
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
                certificateAuthority: true,
                hasPathLengthConstraint: true,
                pathLengthConstraint: 0,
                critical: true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                critical: true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
            return request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(1));
        }

        private static X509Certificate2 CreateServerCertificate(
            X509Certificate2 authority,
            string purposeOid = ServerAuthenticationOid)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=127.0.0.1",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: false));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                [new Oid(purposeOid)],
                critical: false));
            var notBefore = new DateTimeOffset(authority.NotBefore.ToUniversalTime(), TimeSpan.Zero).AddMinutes(1);
            var notAfter = new DateTimeOffset(authority.NotAfter.ToUniversalTime(), TimeSpan.Zero).AddMinutes(-1);
            using var publicCertificate = request.Create(
                authority,
                notBefore,
                notAfter,
                RandomNumberGenerator.GetBytes(16));
            return publicCertificate.CopyWithPrivateKey(key);
        }

        private static X509Certificate2 CreateClientCertificate(X509Certificate2 authority)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=fixture-upstream-client",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature,
                critical: false));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                [new Oid(ClientAuthenticationOid)],
                critical: false));
            var notBefore = new DateTimeOffset(authority.NotBefore.ToUniversalTime(), TimeSpan.Zero).AddMinutes(1);
            var notAfter = new DateTimeOffset(authority.NotAfter.ToUniversalTime(), TimeSpan.Zero).AddMinutes(-1);
            using var publicCertificate = request.Create(
                authority,
                notBefore,
                notAfter,
                [11, 12, 13, 14, 15, 16, 17, 18, 19, 20]);
            return publicCertificate.CopyWithPrivateKey(key);
        }

        private string WriteCertificatePem(X509Certificate2 certificate, string prefix)
        {
            var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N") + ".pem");
            File.WriteAllText(path, certificate.ExportCertificatePem());
            _paths.Add(path);
            return path;
        }

        private string WriteClientCertificate(X509Certificate2 certificate, string prefix)
        {
            var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N") + ".pfx");
            File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, ClientCertificatePassword));
            _paths.Add(path);
            return path;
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
