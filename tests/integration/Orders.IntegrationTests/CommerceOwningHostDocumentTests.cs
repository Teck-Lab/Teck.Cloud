using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Host;
using Xunit;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods must not use ConfigureAwait(false).

namespace Orders.IntegrationTests;

/// <summary>Proves the real owning Commerce hosts publish their own versioned API documents directly.</summary>
/// <param name="keycloak">The shared disposable identity provider that owns the real commerce stack.</param>
/// <param name="shared">The shared Orders app fixture.</param>
public sealed class CommerceOwningHostDocumentTests(CommerceKeycloakFixture keycloak, OrdersHarnessFixture shared) : IClassFixture<OrdersHarnessFixture>
{
    private const string OrdersDocumentPath = "/openapi/orders-v1.json";

    /// <summary>Orders permits only the two literal addresses for its isolated configuration.</summary>
    /// <param name="host">The configured listener address.</param>
    /// <param name="allowed">Whether the address is a contract literal.</param>
    /// <returns>The startup boundary assertion task.</returns>
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("127.0.0.2", false)]
    [InlineData("[::ffff:127.0.0.1]", false)]
    [InlineData("127.1", false)]
    public async Task OrdersHostEnforcesIsolatedListenerAddresses(string host, bool allowed)
    {
        var stack = shared.Harness;
        var arguments = CommerceTestConfiguration.Orders(
            keycloak,
            stack.Postgres,
            stack.Rabbit,
            stack.Redis,
            stack.Stripe,
            stack.OrdersAddress,
            stack.OrdersHttpAddress,
            stack.LicensingAddress);

        // Keep the original text so URI normalization cannot turn an alias into the allowed literal.
        var index = Array.FindIndex(arguments, static value => value.StartsWith("--CommerceOrders:Listen:HttpUrl=", StringComparison.Ordinal));
        arguments[index] = $"--CommerceOrders:Listen:HttpUrl=http://{host}:15080";
        if (!allowed)
        {
            var error = Should.Throw<InvalidOperationException>(() => _ = OrdersHost.Build(arguments));
            error.Message.ShouldContain("CommerceOrders:Listen:HttpUrl", Case.Sensitive);
            return;
        }

        var application = OrdersHost.Build(arguments);
        await application.DisposeAsync().ConfigureAwait(true);
    }

    /// <summary>Both Orders listeners reject HTTPS bindings that cannot match a protected socket.</summary>
    /// <param name="binding">The configured HTTPS origin.</param>
    /// <param name="allowed">Whether the origin identifies a specific socket.</param>
    /// <returns>The startup validation assertion.</returns>
    [Theory]
    [InlineData("https://0.0.0.0:15080", false)]
    [InlineData("https://[::]:15080", false)]
    [InlineData("https://127.0.0.1:0", false)]
    [InlineData("https://127.0.0.1:15080", true)]
    public async Task OrdersHostValidatesHttpsListenerBindings(string binding, bool allowed)
    {
        var stack = shared.Harness;
        foreach (var name in new[] { "HttpUrl", "GrpcUrl" })
        {
            var key = "CommerceOrders:Listen:" + name;
            var arguments = CommerceTestConfiguration.Orders(
                keycloak,
                stack.Postgres,
                stack.Rabbit,
                stack.Redis,
                stack.Stripe,
                stack.OrdersAddress,
                stack.OrdersHttpAddress,
                stack.LicensingAddress);
            var prefix = "--" + key + "=";
            var index = Array.FindIndex(arguments, value => value.StartsWith(prefix, StringComparison.Ordinal));
            arguments[index] = prefix + binding;
            if (allowed)
            {
                await OrdersHost.Build(arguments).DisposeAsync().ConfigureAwait(true);
            }
            else
            {
                var error = Should.Throw<InvalidOperationException>(() => _ = OrdersHost.Build(arguments));
                error.Message.ShouldContain(key, Case.Sensitive);
            }
        }
    }

    /// <summary>The private audience publications match the complete public contracts independently.</summary>
    /// <param name="audience">Selected gateway.</param>
    /// <returns>The document publication assertion task.</returns>
    [Theory]
    [InlineData("customer")]
    [InlineData("admin")]
    public async Task AudienceDocumentMatchesPublishedContract(string audience)
    {
        var id = "orders-" + audience + "-v1";
        var response = await SendDocumentRequestAsync(
            shared.Harness.OrdersHttpAddress,
            "/openapi/" + id + ".json",
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionOrLower,
            host: null,
            forwarded: false,
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        response.Status.ShouldBe(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(response.Body);
        AssertOwningHostDocument(document, id);
        var paths = document.RootElement.GetProperty("paths");
        var expected = CommerceOpenApi.Operations(audience).ToArray();
        AssertOperationInventory(paths, [.. expected.Select(operation => operation.Id)]);
        foreach (var (operation, path, method) in expected)
        {
            paths.GetProperty(path).GetProperty(method.ToLowerInvariant()).GetProperty("operationId").GetString().ShouldBe(operation);
        }
    }

    /// <summary>The real Orders host serves its own v1 document directly on the private HTTP listener.</summary>
    /// <returns>The document publication assertion task.</returns>
    [Fact]
    public async Task OrdersHostPublishesItsVersionedDocumentDirectly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = shared.Harness;

        var response = await SendDocumentRequestAsync(
            stack.OrdersHttpAddress,
            OrdersDocumentPath,
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionOrLower,
            host: null,
            forwarded: false,
            cancellationToken).ConfigureAwait(true);

        response.Status.ShouldBe(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(response.Body);
        AssertOwningHostDocument(document, "orders-v1");
        var paths = document.RootElement.GetProperty("paths");
        var expectedOperations = CommerceOpenApi.OperationIds();
        AssertOperationInventory(paths, expectedOperations);
        AssertAdminCatalogDocument(paths);
        paths.GetProperty("/v1/commerce/catalog").GetProperty("get").ValueKind.ShouldBe(JsonValueKind.Object);
        var basket = paths.GetProperty("/v1/commerce/basket").GetProperty("put");
        basket.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema").ValueKind.ShouldBe(JsonValueKind.Object);
        basket.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").ValueKind.ShouldBe(JsonValueKind.Object);
        var orders = paths.GetProperty("/v1/commerce/orders");
        var create = orders.GetProperty("post");
        var header = create.GetProperty("parameters").EnumerateArray().Single(p =>
            string.Equals(p.GetProperty("name").GetString(), "Idempotency-Key", StringComparison.OrdinalIgnoreCase));
        header.GetProperty("in").GetString().ShouldBe("header");
        header.GetProperty("required").GetBoolean().ShouldBeTrue();
        var responses = create.GetProperty("responses");
        responses.TryGetProperty("200", out _).ShouldBeFalse();
        responses.GetProperty("201").GetProperty("content").GetProperty("application/json").GetProperty("schema").ValueKind.ShouldBe(JsonValueKind.Object);
        foreach (var status in new[] { "400", "404", "409", "503" })
        {
            responses.GetProperty(status).GetProperty("content").GetProperty("application/problem+json").ValueKind.ShouldBe(JsonValueKind.Object);
        }

        foreach (var route in new[] { "/v1/commerce/orders", "/v1/admin/commerce/tenants/{tenantId}/orders" })
        {
            var parameters = paths.GetProperty(route).GetProperty("get").GetProperty("parameters").EnumerateArray()
                .Where(p => string.Equals(p.GetProperty("in").GetString(), "query", StringComparison.Ordinal))
                .ToDictionary(p => p.GetProperty("name").GetString()!, StringComparer.Ordinal);
            foreach (var name in new[] { "limit", "cursor" })
            {
                (parameters[name].TryGetProperty("required", out var required) && required.GetBoolean()).ShouldBeFalse();
            }
        }

        paths.EnumerateObject().All(path => path.Name.StartsWith("/v1/", StringComparison.Ordinal)).ShouldBeTrue();
    }

    /// <summary>
    /// The Orders document is admitted only by the actual HTTP service listener; the private gRPC listener
    /// rejects it even when the caller supplies the admitted Host and forwarded headers, and the HTTP
    /// listener still admits it with the gRPC Host and forwarded headers.
    /// </summary>
    /// <returns>The listener admission assertion task.</returns>
    [Fact]
    public async Task OrdersHostAdmitsTheDocumentOnlyOnItsHttpListener()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = shared.Harness;

        var rejected = await SendDocumentRequestAsync(
            stack.OrdersAddress,
            OrdersDocumentPath,
            HttpVersion.Version20,
            HttpVersionPolicy.RequestVersionExact,
            host: stack.OrdersHttpAddress.Authority,
            forwarded: true,
            cancellationToken).ConfigureAwait(true);
        rejected.Status.ShouldBe(HttpStatusCode.NotFound);
        rejected.Body.ShouldNotContain("x-teck-document-id", Case.Sensitive);

        var misplacedBusiness = await SendDocumentRequestAsync(
            stack.OrdersAddress,
            "/v1/commerce/basket",
            HttpVersion.Version20,
            HttpVersionPolicy.RequestVersionExact,
            host: stack.OrdersHttpAddress.Authority,
            forwarded: true,
            cancellationToken).ConfigureAwait(true);
        misplacedBusiness.Status.ShouldBe(HttpStatusCode.NotFound);
        var unauthenticatedBusiness = await SendDocumentRequestAsync(
            stack.OrdersHttpAddress,
            "/v1/commerce/basket",
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionExact,
            host: stack.OrdersAddress.Authority,
            forwarded: true,
            cancellationToken).ConfigureAwait(true);
        unauthenticatedBusiness.Status.ShouldBe(HttpStatusCode.Unauthorized);

        var admitted = await SendDocumentRequestAsync(
            stack.OrdersHttpAddress,
            OrdersDocumentPath,
            HttpVersion.Version11,
            HttpVersionPolicy.RequestVersionOrLower,
            host: stack.OrdersAddress.Authority,
            forwarded: true,
            cancellationToken).ConfigureAwait(true);
        admitted.Status.ShouldBe(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(admitted.Body);
        AssertOwningHostDocument(document, "orders-v1");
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
            .ShouldBeTrue("the Orders document must publish exactly the published OpenAPI operation inventory");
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

    private static void AssertOwningHostDocument(JsonDocument document, string expectedDocumentId)
    {
        var root = document.RootElement;
        var openApiVersion = root.GetProperty("openapi").GetString().ShouldNotBeNull();
        Version.Parse(openApiVersion).Major.ShouldBe(3);
        root.GetProperty("x-teck-document-id").GetString().ShouldBe(expectedDocumentId);
        var infoVersion = root.GetProperty("info").GetProperty("version").GetString().ShouldNotBeNull();
        Version.Parse(infoVersion).Major.ShouldBe(1);
    }

    private static async Task<DocumentResponse> SendDocumentRequestAsync(
        Uri origin,
        string path,
        Version version,
        HttpVersionPolicy versionPolicy,
        string? host,
        bool forwarded,
        CancellationToken cancellationToken)
    {
#pragma warning disable CA5399 // The disposable owning hosts are loopback HTTP listeners; TLS revocation is not applicable.
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
#pragma warning restore CA5399
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path))
        {
            Version = version,
            VersionPolicy = versionPolicy,
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        if (forwarded)
        {
            _ = request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            _ = request.Headers.TryAddWithoutValidation("X-Forwarded-Host", origin.Authority);
            _ = request.Headers.TryAddWithoutValidation("X-Forwarded-Port", origin.Port.ToString(CultureInfo.InvariantCulture));
        }

        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(true);
        return new DocumentResponse(
            response.StatusCode,
            await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true));
    }

    private sealed record DocumentResponse(HttpStatusCode Status, string Body);
}
