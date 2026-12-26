#pragma warning disable MA0004, VSTHRD111
using System.Net;
using System.Text.Json;
using Grpc.Core;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.ReadModels;
using Teck.Cloud.Commerce.Licensing.Domain.Aggregates.LicenseGenerations;
using Teck.Cloud.Commerce.Licensing.Domain.Aggregates.LicenseGrants;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Xunit;

namespace Licensing.IntegrationTests;

/// <summary>Checks Licensing's owning document, private listener, and live RPC inventory.</summary>
/// <param name="keycloak">The disposable identity provider.</param>
public sealed class LicensingHostTests(CommerceKeycloakFixture keycloak)
{
    private const string DocumentPath = "/openapi/licensing-v1.json";
    private const string PrivatePrefix = "/teck.cloud.commerce.licensing.v2.Licensing/";

    /// <summary>Both contexts see the same tables and only the write side owns their schema.</summary>
    /// <returns>The database model check.</returns>
    [Fact]
    public async Task OnlyWriteContextOwnsLicensingMigrations()
    {
        await using var harness = await LicensingHarness.StartAsync(keycloak, TestContext.Current.CancellationToken);
        await using var scope = harness.Application.Services.CreateAsyncScope();
        var read = scope.ServiceProvider.GetRequiredService<LicensingReadDbContext>().GetService<IDesignTimeModel>().Model;
        var write = scope.ServiceProvider.GetRequiredService<LicensingWriteDbContext>().GetService<IDesignTimeModel>().Model;
        foreach (var (projection, entity) in new[]
        {
            (typeof(LicenseGrantReadModel), typeof(LicenseGrant)),
            (typeof(LicenseGenerationReadModel), typeof(LicenseGeneration)),
        })
        {
            var query = read.FindEntityType(projection).ShouldNotBeNull();
            var tracked = write.FindEntityType(entity).ShouldNotBeNull();
            query.GetSchemaQualifiedTableName().ShouldBe(tracked.GetSchemaQualifiedTableName());
            query.IsTableExcludedFromMigrations().ShouldBeTrue();
            tracked.IsTableExcludedFromMigrations().ShouldBeFalse();
            tracked.GetIndexes().ShouldContain(index => index.IsUnique);
        }

        write.FindEntityType(typeof(LicenseGeneration))!.FindProperty(nameof(LicenseGeneration.Fence))!.IsConcurrencyToken.ShouldBeTrue();
    }

    /// <summary>The versioned catalogue belongs to the Licensing private socket, not an edge proxy.</summary>
    /// <returns>The document assertion task.</returns>
    [Fact]
    public async Task LicensingHostPublishesItsVersionedDocumentDirectly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        using var client = CreateDocumentClient(harness.Address);
        using var response = await ReadDocumentAsync(client, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Version.ShouldBe(HttpVersion.Version20);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = document.RootElement;
        root.GetProperty("openapi").GetString().ShouldBe("3.0.0");
        root.GetProperty("info").GetProperty("version").GetString().ShouldBe("1.0.0");
        root.GetProperty("x-teck-document-id").GetString().ShouldBe("licensing-v1");
        root.GetProperty("paths").EnumerateObject().Any().ShouldBeFalse();
    }

    /// <summary>Only the two retained v2 methods are mapped; v1 and reflection are absent.</summary>
    /// <returns>The route inventory assertion task.</returns>
    [Fact]
    public async Task LicensingHostExposesOnlyTheTwoV2Rpcs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var endpoints = harness.Application.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        var routes = endpoints.OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .OfType<string>()
            .Where(pattern => !pattern.Contains('{', StringComparison.Ordinal)
                && (pattern.Contains(".v1.", StringComparison.Ordinal) || pattern.Contains(".v2.", StringComparison.Ordinal)
                    || pattern.Contains("reflection", StringComparison.OrdinalIgnoreCase)))
            .Order(StringComparer.Ordinal);
        routes.ShouldBe([PrivatePrefix + "GetCurrentLicense", PrivatePrefix + "VerifyLicense"]);
    }

    /// <summary>A live fallback listener cannot serve either the document or private calls.</summary>
    /// <returns>The listener admission assertion task.</returns>
    [Fact]
    public async Task LicensingDocumentIsNotPublishedWithoutConfiguredPrivateListener()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct, privateListener: false);
        using var client = CreateDocumentClient(harness.Address);
        using var response = await ReadDocumentAsync(client, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(ct)).ShouldBeEmpty();
        var binding = LicensingHarness.Binding.Create(keycloak.TenantOneId);
        var bearer = await harness.WorkloadTokenAsync(ct);
        var headers = LicensingHarness.Headers(bearer, binding, revision: 1);
        var read = await Should.ThrowAsync<RpcException>(() => harness.ReadAsync(binding, revision: 1, headers, ct));
        var verify = await Should.ThrowAsync<RpcException>(() => harness.VerifyAsync(binding, "not-a-document", headers, ct));
        read.StatusCode.ShouldBe(StatusCode.Unimplemented);
        verify.StatusCode.ShouldBe(StatusCode.Unimplemented);
        harness.Orders.CallCount.ShouldBe(0);
    }

    /// <summary>The explicit Commerce loopback profile accepts a real authorized, correctly bound request.</summary>
    /// <returns>The loopback profile assertion task.</returns>
    [Fact]
    public async Task LicensingHostComposesIndependentLoopbackCommerceProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await LicensingHarness.StartAsync(keycloak, ct);
        var binding = LicensingHarness.Binding.Create(keycloak.TenantOneId);
        await harness.IssueAsync(binding, revision: 1, ct);
        var bearer = await harness.WorkloadTokenAsync(ct);
        var headers = LicensingHarness.Headers(bearer, binding, revision: 1);
        var result = await harness.ReadAsync(binding, revision: 1, headers, ct);
        result.License.Document.ShouldNotBeNullOrWhiteSpace();
        harness.Orders.ReadAttempts().ShouldHaveSingleItem().Request.OrderId.ShouldBe(binding.OrderId.ToString("D"));
        harness.Address.Host.ShouldBe("127.0.0.1");
    }

    private static HttpClient CreateDocumentClient(Uri address) => new()
    {
        BaseAddress = address,
        Timeout = TimeSpan.FromSeconds(10),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
    };

    private static Task<HttpResponseMessage> ReadDocumentAsync(HttpClient client, CancellationToken cancellationToken) =>
        client.GetAsync(new Uri(DocumentPath, UriKind.Relative), cancellationToken);
}
