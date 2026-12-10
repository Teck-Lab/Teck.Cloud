using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;
using Xunit;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods must not use ConfigureAwait(false).

namespace Commerce.IntegrationTests.Tests;

/// <summary>
/// Verifies the catalogue publication boundary: private-listener confinement, generation-fenced cache
/// publication, authoritative versioned cluster binding and the single refresh deadline.
/// </summary>
public sealed class ApiCatalogueIsolationTests
{
    private const string CataloguePassword = "fixture-catalogue-password";
    private const string CertificatePassword = "fixture-certificate-password";
    private const string TrustFingerprint = "fixture-upstream-trust";
    private const string OrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}}}}
        """;

    private const string HeldOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","x-fixture-marker":"held-refresh-bytes","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}}}}
        """;

    private const string FreshOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"1.0.0"},"x-teck-document-id":"orders-v1","x-fixture-marker":"fresh-generation-bytes","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}}}}
        """;

    private const string MisVersionedOrdersDocument =
        """
        {"openapi":"3.1.0","info":{"title":"Orders","version":"2.0.0"},"x-teck-document-id":"orders-v1","x-fixture-marker":"mis-versioned-bytes","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}}}}
        """;

    private const string HeldMarker = "held-refresh-bytes";
    private const string FreshMarker = "fresh-generation-bytes";
    private const string MisVersionedMarker = "mis-versioned-bytes";

    private static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The document route exists only on the private loopback listener; the real public Admin listener
    /// rejects the same path for every host, port and method combination.
    /// </summary>
    /// <returns>The confinement assertion task.</returns>
    [Fact]
#pragma warning disable MA0051 // The private/public confinement matrix reads better as one sequence.
    public async Task DocumentRouteIsServedOnlyByThePrivateCatalogueListener()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var certificate = CreateListenerCertificate();
        await using var stub = await DocumentStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            [OrdersDocumentBinding(stub.Address)]);
        await application.StartAsync(cancellationToken);
        try
        {
            using var privateClient = CreateCatalogueClient(cataloguePort, certificate.Thumbprint);
            using var publicClient = CreatePublicClient(adminPort);

            using var served = await SendAuthorizedAsync(privateClient, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            served.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await served.Content.ReadAsStringAsync(cancellationToken)).ShouldContain("\"x-teck-document-id\":\"orders-v1\"");

            using var wrongHost = await SendWithHostAsync(
                privateClient,
                "/openapi/orders-v1.json",
                "127.0.0.1:" + adminPort.ToString(CultureInfo.InvariantCulture),
                cancellationToken);
            wrongHost.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var wrongPortHost = await SendWithHostAsync(
                privateClient,
                "/openapi/orders-v1.json",
                "127.0.0.1:" + (cataloguePort + 1).ToString(CultureInfo.InvariantCulture),
                cancellationToken);
            wrongPortHost.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var post = await SendAuthorizedAsync(privateClient, HttpMethod.Post, "/openapi/orders-v1.json", cancellationToken);
            post.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
            post.Content.Headers.Allow.ShouldContain(HttpMethods.Get, StringComparer.Ordinal);

            using var head = await SendAuthorizedAsync(privateClient, HttpMethod.Head, "/openapi/orders-v1.json", cancellationToken);
            head.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);

            using var unknownDocument = await SendAuthorizedAsync(privateClient, HttpMethod.Get, "/openapi/orders-v2.json", cancellationToken);
            unknownDocument.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var unknownPath = await SendAuthorizedAsync(privateClient, HttpMethod.Get, "/not-catalogue", cancellationToken);
            unknownPath.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            // The same host proves this is the real Admin pipeline before asserting the catalogue is absent.
            using var adminRoute = await publicClient.GetAsync(
                "/v1/admin/commerce/tenants/00000000-0000-0000-0000-000000000001/orders",
                cancellationToken);
            adminRoute.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

            using var publicDocument = await SendAuthorizedAsync(publicClient, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            publicDocument.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var publicPost = await SendAuthorizedAsync(publicClient, HttpMethod.Post, "/openapi/orders-v1.json", cancellationToken);
            publicPost.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var publicScalar = await publicClient.GetAsync("/scalar", cancellationToken);
            publicScalar.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var publicSpoofedHost = await SendWithHostAsync(
                publicClient,
                "/openapi/orders-v1.json",
                "127.0.0.1:" + cataloguePort.ToString(CultureInfo.InvariantCulture),
                cancellationToken);
            publicSpoofedHost.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }
#pragma warning restore MA0051

    /// <summary>A reload while the old fetch is held retires that refresh before it can publish.</summary>
    /// <returns>The generation-fence assertion task.</returns>
    [Fact]
#pragma warning disable MA0051 // The ordered fence proof reads better as one sequence.
    public async Task ReloadDuringHeldRefreshCannotPopulateTheActiveSlot()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateListenerCertificate();
        await using var stub = await DocumentStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        IConfigurationRoot configuration = null!;
        var application = BuildHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            [OrdersDocumentBinding(stub.Address)],
            clock,
            builder => configuration = builder.Configuration);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateCatalogueClient(cataloguePort, certificate.Thumbprint);
            var firstBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            stub.BodyWrites.ShouldBe(1);

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            var holdStarted = stub.HoldNextAsync("orders-v1");
            stub.Serve("orders-v1", HeldOrdersDocument);
            var heldRefresh = SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
#pragma warning disable VSTHRD003 // The stub-owned hold is a test signal awaited under a bounded deadline.
            _ = await holdStarted.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cancellationToken);
#pragma warning restore VSTHRD003

            configuration.Reload();
            stub.ReleaseHold();

            using var retired = await heldRefresh;
            retired.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            var retiredBody = await retired.Content.ReadAsStringAsync(cancellationToken);
            retiredBody.ShouldNotContain(HeldMarker);

            stub.Serve("orders-v1", FreshOrdersDocument);
            var activeBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            var activeBody = Encoding.UTF8.GetString(activeBytes);
            activeBody.ShouldContain(FreshMarker);
            activeBody.ShouldNotContain(HeldMarker);
            activeBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeFalse();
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

    /// <summary>
    /// A reload after the fetch completed but before the entry assignment cannot publish the old
    /// generation's bytes into the replacement slot.
    /// </summary>
    /// <returns>The publication-fence assertion task.</returns>
    [Fact]
#pragma warning disable MA0051 // The ordered publication-race proof reads better as one sequence.
    public async Task ReloadAfterFetchCompletionBeforePublishCannotPopulateTheActiveSlot()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var clock = new PausableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateListenerCertificate();
        await using var stub = await DocumentStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", OrdersDocument);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        IConfigurationRoot configuration = null!;
        var application = BuildHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            [OrdersDocumentBinding(stub.Address)],
            clock,
            builder => configuration = builder.Configuration);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateCatalogueClient(cataloguePort, certificate.Thumbprint);
            var firstBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            stub.BodyWrites.ShouldBe(1);

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            stub.Serve("orders-v1", HeldOrdersDocument);
            clock.PauseAtCall(clock.Calls + 2);
            var refresh = SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
#pragma warning disable VSTHRD003 // The clock-owned pause is a test signal awaited under a bounded deadline.
            await clock.Paused.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cancellationToken);
#pragma warning restore VSTHRD003

            try
            {
                configuration.Reload();
            }
            finally
            {
                clock.Release();
            }

            using var retired = await refresh;
            retired.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            (await retired.Content.ReadAsStringAsync(cancellationToken)).ShouldNotContain(HeldMarker);

            stub.Serve("orders-v1", FreshOrdersDocument);
            var activeBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);
            var activeBody = Encoding.UTF8.GetString(activeBytes);
            activeBody.ShouldContain(FreshMarker);
            activeBody.ShouldNotContain(HeldMarker);
            activeBytes.AsSpan().SequenceEqual(firstBytes).ShouldBeFalse();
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

    /// <summary>A document may never select another registered versioned cluster identity.</summary>
    [Fact]
    public void RejectsDocumentBoundToAnotherRegisteredCluster()
    {
        using var configuration = CreateOptionsConfiguration(
            new Uri("http://127.0.0.1:15001"),
            [
                new CatalogueDocument(
                    "orders-v1",
                    "orders",
                    1,
                    "licensing-v1",
                    new Uri("http://127.0.0.1:15002"),
                    ["getCommerceCatalog"]),
            ]);
        var exception = Should.Throw<InvalidOperationException>(() =>
            ApiCatalogueOptions.Load(configuration, new TestHostEnvironment("Testing")));
        exception.Message.ShouldContain("own versioned ClusterId");
    }

    /// <summary>A document may never bind an unregistered versioned cluster.</summary>
    [Fact]
    public void RejectsMissingVersionedClusterRegistration()
    {
        using var configuration = CreateOptionsConfiguration(
            new Uri("http://127.0.0.1:15001"),
            [OrdersDocumentBinding(new Uri("http://127.0.0.1:15001"))],
            registerClusters: false);
        var exception = Should.Throw<InvalidOperationException>(() =>
            ApiCatalogueOptions.Load(configuration, new TestHostEnvironment("Testing")));
        exception.Message.ShouldContain("Clusters");
    }

    /// <summary>The orders cluster origin must come from the authoritative service topology.</summary>
    [Fact]
    public void RejectsOrdersClusterOriginOutsideServiceTopology()
    {
        using var configuration = CreateOptionsConfiguration(
            new Uri("http://127.0.0.1:15001"),
            [OrdersDocumentBinding(new Uri("http://127.0.0.1:15002"))]);
        var exception = Should.Throw<InvalidOperationException>(() =>
            ApiCatalogueOptions.Load(configuration, new TestHostEnvironment("Testing")));
        exception.Message.ShouldContain("Commerce:Orders:HttpAddress");
    }

    /// <summary>Only the isolated Testing fixture may register the orders-v2 document.</summary>
    /// <param name="environment">The host environment name.</param>
    /// <param name="documentId">The configured document identity.</param>
    /// <param name="service">The declared owning service.</param>
    /// <param name="majorVersion">The declared major version.</param>
    /// <param name="expectedMessage">The expected rejection fragment.</param>
    [Theory]
    [InlineData("Development", "orders-v2", "orders", 2, "Testing")]
    [InlineData("Testing", "orders-v3", "orders", 3, "major version")]
    [InlineData("Testing", "licensing-v2", "licensing", 2, "Testing")]
    [InlineData("Production", "orders-v2", "orders", 2, "Development")]
    public void RejectsNonFixtureCatalogueVersions(
        string environment,
        string documentId,
        string service,
        int majorVersion,
        string expectedMessage)
    {
        using var configuration = CreateOptionsConfiguration(
            new Uri("http://127.0.0.1:15001"),
            [
                new CatalogueDocument(
                    documentId,
                    service,
                    majorVersion,
                    documentId,
                    new Uri("http://127.0.0.1:15001"),
                    ["getCommerceCatalog"]),
            ]);
        var exception = Should.Throw<InvalidOperationException>(() =>
            ApiCatalogueOptions.Load(configuration, new TestHostEnvironment(environment)));
        exception.Message.ShouldContain(expectedMessage);
    }

    /// <summary>The isolated Testing fixture keeps the orders-v2 contract while v1 remains authoritative.</summary>
    [Fact]
    public void LoadsTheOrdersV2FixtureOnlyInTesting()
    {
        using var configuration = CreateOptionsConfiguration(
            new Uri("http://127.0.0.1:15001"),
            [
                new CatalogueDocument(
                    "orders-v2",
                    "orders",
                    2,
                    "orders-v2",
                    new Uri("http://127.0.0.1:15001"),
                    ["getCommerceCatalogV2"]),
            ]);
        var options = ApiCatalogueOptions.Load(configuration, new TestHostEnvironment("Testing"));
        options.Enabled.ShouldBeTrue();
        options.Documents.ShouldHaveSingleItem().Id.ShouldBe("orders-v2");
    }

    /// <summary>A mis-versioned document never replaces good bytes and a cold cache fails closed.</summary>
    /// <returns>The version-binding assertion task.</returns>
    [Fact]
    public async Task RejectsMisVersionedDocumentAndNeverReplacesGoodBytes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var certificate = CreateListenerCertificate();
        await using var stub = await DocumentStub.StartAsync(cancellationToken);
        stub.Serve("orders-v1", MisVersionedOrdersDocument);
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            [OrdersDocumentBinding(stub.Address)],
            clock);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateCatalogueClient(cataloguePort, certificate.Thumbprint);
            using var cold = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            cold.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            (await cold.Content.ReadAsStringAsync(cancellationToken)).ShouldNotContain(MisVersionedMarker);

            stub.Serve("orders-v1", OrdersDocument);
            var goodBytes = await GetDocumentBytesAsync(client, "/openapi/orders-v1.json", cancellationToken);

            clock.Advance(FreshWindow + TimeSpan.FromSeconds(1));
            stub.Serve("orders-v1", MisVersionedOrdersDocument);
            using var warm = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            warm.StatusCode.ShouldBe(HttpStatusCode.OK);
            warm.Headers.GetValues("Warning").ShouldHaveSingleItem().ShouldBe("110 \"Response is stale\"");
            var warmBytes = await warm.Content.ReadAsByteArrayAsync(cancellationToken);
            warmBytes.AsSpan().SequenceEqual(goodBytes).ShouldBeTrue();
            Encoding.UTF8.GetString(warmBytes).ShouldNotContain(MisVersionedMarker);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>A JSON document rejection is never retried as an HTTP-version protocol failure.</summary>
    /// <returns>The no-retry assertion task.</returns>
    [Fact]
    public async Task JsonDocumentRejectionIsNotRetriedAsProtocolFailure()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stub = await ProtocolStub.StartAsync(
            static context =>
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync("{}", context.RequestAborted);
            },
            cancellationToken);
        var certificate = CreateListenerCertificate();
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            [OrdersDocumentBinding(stub.Address)],
            caCertificatePath: stub.CaCertificatePath);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateCatalogueClient(cataloguePort, certificate.Thumbprint);
            using var response = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            stub.Protocols.ShouldBe(["HTTP/1.1"]);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }

    /// <summary>A single refresh deadline spans the HTTP/1 rejection, the HTTP/2 fallback and the body read.</summary>
    /// <returns>The shared-deadline assertion task.</returns>
    [Fact]
#pragma warning disable MA0051 // The protocol and body-read timeline reads better as one sequence.
    public async Task OneFixedRefreshDeadlineSpansProtocolFallbackAndBodyRead()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stub = await ProtocolStub.StartAsync(
            static async context =>
            {
                if (string.Equals(context.Request.Protocol, "HTTP/1.1", StringComparison.Ordinal))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1200), context.RequestAborted);
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    context.Response.ContentType = "text/plain";
                    await context.Response.WriteAsync("retry with h2", context.RequestAborted);
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/json";
                await context.Response.StartAsync(context.RequestAborted);
                await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
                await context.Response.WriteAsync("{}", context.RequestAborted);
            },
            cancellationToken);
        var certificate = CreateListenerCertificate();
        var adminPort = FreePort.Next();
        var cataloguePort = FreePort.Next();
        var application = BuildHost(
            "Testing",
            stub.Address,
            adminPort,
            cataloguePort,
            certificate.Path,
            [OrdersDocumentBinding(stub.Address)],
            caCertificatePath: stub.CaCertificatePath);
        await application.StartAsync(cancellationToken);
        try
        {
            using var client = CreateCatalogueClient(cataloguePort, certificate.Thumbprint);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await SendAuthorizedAsync(client, HttpMethod.Get, "/openapi/orders-v1.json", cancellationToken);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2.6));
            stub.Protocols.ShouldBe(["HTTP/1.1", "HTTP/2"]);
        }
        finally
        {
            await application.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }
#pragma warning restore MA0051

    /// <summary>The catalogue runtime rejects a non-loopback bound address instead of serving it.</summary>
    [Fact]
    public void RejectsNonLoopbackRuntimeBinding()
    {
        var runtime = new ApiCatalogueEndpointRuntime();
        var exception = Should.Throw<InvalidOperationException>(() => runtime.Bind(new Uri("https://0.0.0.0:8443")));
        exception.Message.ShouldContain("loopback");
    }

    /// <summary>Every reload publishes the generation and the validated settings as one immutable snapshot.</summary>
    [Fact]
    public void OptionsProviderPublishesGenerationAndSettingsAsOneSnapshot()
    {
        using var configuration = new ConfigurationManager
        {
            ["Commerce:Transport"] = "IsolatedDevelopment",
            ["Commerce:Orders:HttpAddress"] = "http://127.0.0.1:1234",
            ["Commerce:ApiCatalog:Enabled"] = "true",
            ["Commerce:ApiCatalog:Password"] = CataloguePassword,
            ["Commerce:ApiCatalog:ListenUrl"] = "https://127.0.0.1:18443",
            ["Commerce:ApiCatalog:Trust:Fingerprint"] = "initial-trust",
            ["Commerce:ApiCatalog:Documents:0:Id"] = "orders-v1",
            ["Commerce:ApiCatalog:Documents:0:Service"] = "orders",
            ["Commerce:ApiCatalog:Documents:0:MajorVersion"] = "1",
            ["Commerce:ApiCatalog:Documents:0:ClusterId"] = "orders-v1",
            ["Commerce:ApiCatalog:Documents:0:OperationIds:0"] = "getCommerceCatalog",
            ["Commerce:ApiCatalog:Clusters:orders-v1:Origin"] = "http://127.0.0.1:1234",
        };
        using var provider = new ApiCatalogueOptionsProvider(
            configuration,
            new TestHostEnvironment("Testing"),
            NullLogger<ApiCatalogueOptionsProvider>.Instance);

        var initial = provider.Capture();
        initial.Generation.ShouldBe(0);
        provider.Generation.ShouldBe(0);
        provider.Current.ShouldBeSameAs(initial.Options);
        initial.TryGetDocument("orders-v1", out _).ShouldBeTrue();

        configuration["Commerce:ApiCatalog:Trust:Fingerprint"] = "rotated-trust";
        ((IConfigurationRoot)configuration).Reload();
        var rotated = provider.Capture();
        rotated.Generation.ShouldBe(1);
        provider.Generation.ShouldBe(1);
        provider.Current.ShouldBeSameAs(rotated.Options);
        provider.IsCurrent(initial).ShouldBeFalse();
        provider.IsCurrent(rotated).ShouldBeTrue();
        rotated.Options.Trust.TrustFingerprint.ShouldNotBe(
            initial.Options.Trust.TrustFingerprint,
            StringComparer.Ordinal);

        configuration["Commerce:ApiCatalog:Trust:Fingerprint"] = string.Empty;
        ((IConfigurationRoot)configuration).Reload();
        var failed = provider.Capture();
        failed.Generation.ShouldBe(2);
        failed.Options.Enabled.ShouldBeFalse();
        provider.Generation.ShouldBe(2);
        provider.Current.ShouldBeSameAs(failed.Options);
        provider.IsCurrent(rotated).ShouldBeFalse();
        provider.IsCurrent(failed).ShouldBeTrue();
    }

    private static CatalogueDocument OrdersDocumentBinding(Uri origin) =>
        new("orders-v1", "orders", 1, "orders-v1", origin, ["getCommerceCatalog"]);

    private static WebApplication BuildHost(
        string environment,
        Uri ordersAddress,
        int adminPort,
        int cataloguePort,
        string certificatePath,
        IReadOnlyList<CatalogueDocument> documents,
        TimeProvider? timeProvider = null,
        Action<WebApplicationBuilder>? configure = null,
        bool registerClusters = true,
        Uri? topologyAddress = null,
        string? caCertificatePath = null)
    {
        var arguments = new List<string>
        {
            "--environment=" + environment,
            "--urls=http://127.0.0.1:" + adminPort.ToString(CultureInfo.InvariantCulture),
            "--Commerce:Transport=IsolatedDevelopment",
            "--Commerce:Orders:HttpAddress=" + (topologyAddress ?? ordersAddress).AbsoluteUri,
            "--Commerce:ApiCatalog:Enabled=true",
            "--Commerce:ApiCatalog:Password=" + CataloguePassword,
            "--Commerce:ApiCatalog:ListenUrl=https://127.0.0.1:"
            + cataloguePort.ToString(CultureInfo.InvariantCulture),
            "--Commerce:ApiCatalog:Certificate:Path=" + certificatePath,
            "--Commerce:ApiCatalog:Certificate:Password=" + CertificatePassword,
            "--Commerce:ApiCatalog:Trust:Fingerprint=" + TrustFingerprint,
            "--Commerce:Identity:ServerUrl=http://127.0.0.1:1",
            "--Commerce:Identity:Realm=teck-local",
            "--Commerce:Identity:PublicIssuer=http://127.0.0.1:1/realms/teck-local",
            "--Commerce:Identity:Transport=IsolatedDevelopment",
            "--Commerce:Identity:TokenEndpoint=http://127.0.0.1:1/realms/teck-local/protocol/openid-connect/token",
            "--Commerce:Identity:ClientId=commerce-admin-gateway",
            "--Commerce:Identity:ClientSecret=fixture-edge-client-secret",
        };
        if (caCertificatePath is not null)
        {
            arguments.Add("--Commerce:ApiCatalog:Trust:CaCertificatePath=" + caCertificatePath);
        }

        for (var index = 0; index < documents.Count; index++)
        {
            AddDocument(arguments, index, documents[index]);
        }

        if (registerClusters)
        {
            foreach (var cluster in documents.DistinctBy(document => document.ClusterId, StringComparer.Ordinal))
            {
                arguments.Add(
                    "--Commerce:ApiCatalog:Clusters:" + cluster.ClusterId + ":Origin=" + cluster.Origin.AbsoluteUri);
            }
        }

        return AdminGatewayHostApi.Build(
            [.. arguments],
            builder =>
            {
                if (timeProvider is not null)
                {
                    _ = builder.Services.RemoveAll<TimeProvider>();
                    _ = builder.Services.AddSingleton(timeProvider);
                }

                configure?.Invoke(builder);
            });
    }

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

    private static ConfigurationManager CreateOptionsConfiguration(
        Uri ordersAddress,
        IReadOnlyList<CatalogueDocument> documents,
        bool registerClusters = true)
    {
        var configuration = new ConfigurationManager
        {
            ["Commerce:Transport"] = "IsolatedDevelopment",
            ["Commerce:Orders:HttpAddress"] = ordersAddress.AbsoluteUri,
            ["Commerce:ApiCatalog:Enabled"] = "true",
            ["Commerce:ApiCatalog:Password"] = CataloguePassword,
            ["Commerce:ApiCatalog:ListenUrl"] = "https://127.0.0.1:443",
            ["Commerce:ApiCatalog:Trust:Fingerprint"] = TrustFingerprint,
        };
        for (var index = 0; index < documents.Count; index++)
        {
            var document = documents[index];
            var prefix = "Commerce:ApiCatalog:Documents:" + index.ToString(CultureInfo.InvariantCulture);
            configuration[prefix + ":Id"] = document.Id;
            configuration[prefix + ":Service"] = document.Service;
            configuration[prefix + ":MajorVersion"] = document.MajorVersion.ToString(CultureInfo.InvariantCulture);
            configuration[prefix + ":ClusterId"] = document.ClusterId;
            for (var operationIndex = 0; operationIndex < document.OperationIds.Count; operationIndex++)
            {
                configuration[prefix + ":OperationIds:" + operationIndex.ToString(CultureInfo.InvariantCulture)] =
                    document.OperationIds[operationIndex];
            }

            if (registerClusters)
            {
                configuration["Commerce:ApiCatalog:Clusters:" + document.ClusterId + ":Origin"] =
                    document.Origin.AbsoluteUri;
            }
        }

        return configuration;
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

    private static async Task<HttpResponseMessage> SendWithHostAsync(
        HttpClient client,
        string path,
        string host,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        AddBasic(request);
        return await client.SendAsync(request, cancellationToken);
    }

    private static void AddBasic(HttpRequestMessage request)
    {
        var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes("catalogue:" + CataloguePassword));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential);
    }

    private static HttpClient CreateCatalogueClient(int port, string thumbprint)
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
                string.Create(CultureInfo.InvariantCulture, $"https://127.0.0.1:{port}")),
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    private static HttpClient CreatePublicClient(int port) =>
        new()
        {
            BaseAddress = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}")),
            Timeout = TimeSpan.FromSeconds(10),
        };

    private static TestCertificate CreateListenerCertificate()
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

    private sealed record StubObservation(string Path, string Protocol, string? Authorization, string IfNoneMatch);

    private sealed record StubResponse(string? Document, string? ETag, HttpStatusCode? Status, TimeSpan Delay = default);

    private sealed class DocumentStub : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly ConcurrentDictionary<string, StubResponse> _responses = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<StubObservation> _observations = new();
        private readonly Lock _holdGate = new();
        private string? _heldDocumentId;
        private TaskCompletionSource<bool>? _holdStarted;
        private TaskCompletionSource<bool>? _holdRelease;
        private int _holdRemaining;
        private int _bodyWrites;

        private DocumentStub(WebApplication application)
        {
            _application = application;
        }

        internal Uri Address { get; private set; } = null!;

        internal int BodyWrites => Volatile.Read(ref _bodyWrites);

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await _application.StopAsync(CancellationToken.None);
            await _application.DisposeAsync();
        }

        internal static async Task<DocumentStub> StartAsync(CancellationToken cancellationToken)
        {
            var builder = WebApplication.CreateBuilder(["--urls=http://127.0.0.1:0"]);
            var application = builder.Build();
            var stub = new DocumentStub(application);
            _ = application.MapGet("/openapi/{documentId}.json", stub.HandleAsync);
            await application.StartAsync(cancellationToken);
            var address = application.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            stub.Address = new Uri(address);
            return stub;
        }

        internal void Serve(string documentId, string document, string? etag = null, TimeSpan delay = default) =>
            _responses[documentId] = new StubResponse(document, etag, Status: null, delay);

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
                context.Request.Protocol,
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
                await context.Response.WriteAsync("upstream-failure-body-marker", context.RequestAborted);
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

    private sealed class ProtocolStub : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly UpstreamTlsMaterial _tls;
        private readonly ConcurrentQueue<string> _protocols = new();

        private ProtocolStub(WebApplication application, UpstreamTlsMaterial tls)
        {
            _application = application;
            _tls = tls;
        }

        internal Uri Address { get; private set; } = null!;

        internal string CaCertificatePath => _tls.AuthorityPath;

        internal IReadOnlyList<string> Protocols => [.. _protocols];

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await _application.StopAsync(CancellationToken.None);
            await _application.DisposeAsync();
            _tls.Dispose();
        }

        internal static async Task<ProtocolStub> StartAsync(
            Func<HttpContext, Task> handler,
            CancellationToken cancellationToken)
        {
            var tls = new UpstreamTlsMaterial();
            var builder = WebApplication.CreateBuilder();
            _ = builder.Logging.ClearProviders();
            _ = builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1AndHttp2;
                    _ = listen.UseHttps(tls.Server);
                });
            });
            var application = builder.Build();
            var stub = new ProtocolStub(application, tls);
            application.Run(context =>
            {
                stub._protocols.Enqueue(context.Request.Protocol);
                return handler(context);
            });
            await application.StartAsync(cancellationToken);
            var address = application.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            stub.Address = new Uri(address);
            return stub;
        }
    }

    private sealed class UpstreamTlsMaterial : IDisposable
    {
        private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
        private readonly List<string> _paths = [];

        internal UpstreamTlsMaterial()
        {
            Authority = CreateAuthority();
            AuthorityPath = WritePem(Authority, "fixture-upstream-ca-");
            Server = CreateServerCertificate(Authority);
        }

        internal X509Certificate2 Authority { get; }

        internal X509Certificate2 Server { get; }

        internal string AuthorityPath { get; }

        public void Dispose()
        {
            Server.Dispose();
            Authority.Dispose();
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

        private static X509Certificate2 CreateServerCertificate(X509Certificate2 authority)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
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
                [new Oid(ServerAuthenticationOid)],
                critical: false));
            var notBefore = new DateTimeOffset(authority.NotBefore.ToUniversalTime(), TimeSpan.Zero).AddMinutes(1);
            var notAfter = new DateTimeOffset(authority.NotAfter.ToUniversalTime(), TimeSpan.Zero).AddMinutes(-1);
            using var publicCertificate = request.Create(
                authority,
                notBefore,
                notAfter,
                [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
            return publicCertificate.CopyWithPrivateKey(key);
        }

        private string WritePem(X509Certificate2 certificate, string prefix)
        {
            var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N") + ".pem");
            File.WriteAllText(path, certificate.ExportCertificatePem());
            _paths.Add(path);
            return path;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _utcTicks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }

    private sealed class PausableTimeProvider : TimeProvider, IDisposable
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);
        private readonly TaskCompletionSource<bool> _paused =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private long _utcTicks;
        private int _calls;
        private int _pauseAt;

        internal PausableTimeProvider(DateTimeOffset start)
        {
            _utcTicks = start.UtcTicks;
        }

        internal int Calls => Volatile.Read(ref _calls);

#pragma warning disable VSTHRD003 // The clock-owned signal is awaited under a bounded deadline.
        internal Task Paused => _paused.Task;
#pragma warning restore VSTHRD003

        public override DateTimeOffset GetUtcNow()
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == Volatile.Read(ref _pauseAt))
            {
                _ = _paused.TrySetResult(true);
                _ = _release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            }

            return new DateTimeOffset(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        }

        public void Dispose() => _release.Dispose();

        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);

        internal void PauseAtCall(int call) => Volatile.Write(ref _pauseAt, call);

        internal void Release() => _release.Set();
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Commerce.IntegrationTests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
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
