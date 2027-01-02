using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Shouldly;
using Xunit;

namespace SharedKernel.Infrastructure.UnitTests;

/// <summary>Tests Keycloak organization claim interpretation at the operation boundary.</summary>
public sealed partial class IngressTests
{
    /// <summary>Missing UUIDs, multiple memberships and malformed JSON cannot initialize tenant scope.</summary>
    /// <param name="organization">The signed claim payload being evaluated.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"alpha\":{}}")]
    [InlineData("{\"alpha\":{\"id\":\"alpha\"},\"beta\":{\"id\":\"beta\"}}")]
    [InlineData("{invalid-json")]
    [InlineData("[\"alpha\"]")]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("\"not-a-guid\"")]
    [InlineData("not-a-guid")]
    [InlineData("[\"11111111-1111-1111-1111-111111111111\",\"22222222-2222-2222-2222-222222222222\"]")]
    [InlineData("[{\"id\":\"11111111-1111-1111-1111-111111111111\"},{\"id\":\"22222222-2222-2222-2222-222222222222\"}]")]
    [InlineData("{\"11111111-1111-1111-1111-111111111111\":{},\"22222222-2222-2222-2222-222222222222\":{}}")]
    [InlineData("[{\"id\":\"not-a-guid\"}]")]
    [InlineData("[{\"other\":\"11111111-1111-1111-1111-111111111111\"}]")]
    [InlineData("[5]")]
    public async Task AmbiguousOrMalformedOrganizationFailsClosed(string organization)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        var directory = Substitute.For<ITenantDirectory>();
        _ = services.AddSingleton(directory);
        await using var provider = services.BuildServiceProvider();
        var called = false;
        var middleware = new OperationScopeMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("organization", organization, "JSON"), new Claim("tenant_id", "alpha")], "validated-test-jwt")),
        };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(OperationScope.Tenant), "tenant"));
        http.Request.Headers["x-tenant-id"] = "alpha";
        var operation = new OperationContext();
        await middleware.InvokeAsync(http, operation).ConfigureAwait(true);
        called.ShouldBeFalse();
        http.Response.StatusCode.ShouldBe(403);
        _ = Should.Throw<InvalidOperationException>(() => operation.Scope);
        _ = await directory.DidNotReceive().IsActiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ConfigureAwait(true);
    }

    /// <summary>Cross-realm organization claim formats resolve exactly one valid tenant UUID.</summary>
    /// <param name="organization">The signed claim payload being evaluated.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111")]
    [InlineData("\"11111111-1111-1111-1111-111111111111\"")]
    [InlineData("[\"11111111-1111-1111-1111-111111111111\"]")]
    [InlineData("[{\"id\":\"11111111-1111-1111-1111-111111111111\"}]")]
    [InlineData("[{\"id\":\"11111111-1111-1111-1111-111111111111\"},\"not-a-guid\",5]")]
    [InlineData("[\"not-a-guid\",{\"id\":\"11111111-1111-1111-1111-111111111111\"}]")]
    [InlineData("{\"alpha\":{},\"11111111-1111-1111-1111-111111111111\":{\"id\":\"11111111-1111-1111-1111-111111111111\"}}")]
    public async Task SingleValidOrganizationClaimFormatsInitializeTenant(string organization)
    {
        const string ActiveTenant = "11111111-1111-1111-1111-111111111111";
        var services = new ServiceCollection();
        _ = services.AddLogging();
        var directory = Substitute.For<ITenantDirectory>();
        _ = directory.IsActiveAsync(ActiveTenant, Arg.Any<CancellationToken>()).Returns(returnThis: true);
        _ = services.AddSingleton(directory);
        await using var provider = services.BuildServiceProvider();
        var called = false;
        var middleware = new OperationScopeMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("organization", organization, "JSON"), new Claim("sub", "actor")], "validated-test-jwt")),
        };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(OperationScope.Tenant), "tenant"));
        var operation = new OperationContext();
        await middleware.InvokeAsync(http, operation).ConfigureAwait(true);
        called.ShouldBeTrue();
        operation.Scope.TenantId.ShouldBe(ActiveTenant);
        operation.ActorId.ShouldBe("actor");
        _ = await directory.Received(1).IsActiveAsync(ActiveTenant, Arg.Any<CancellationToken>()).ConfigureAwait(true);
    }

    /// <summary>A tenant endpoint without a registered tenant directory fails instead of trusting identity data.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task TenantEndpointWithoutTenantDirectoryFails()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var called = false;
        var middleware = new OperationScopeMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("organization", "11111111-1111-1111-1111-111111111111", "JSON"), new Claim("sub", "actor")], "validated-test-jwt")),
        };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(OperationScope.Tenant), "tenant"));
        var error = await Should.ThrowAsync<InvalidOperationException>(() => middleware.InvokeAsync(http, new OperationContext())).ConfigureAwait(true);
        error.Message.ShouldBe("Tenant endpoints require a registered ITenantDirectory.");
        called.ShouldBeFalse();
    }

    /// <summary>An unauthenticated identity cannot initialize tenant scope.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task UnauthenticatedIdentityOnTenantEndpointFailsClosed()
    {
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        var called = false;
        var middleware = new OperationScopeMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext { RequestServices = provider, User = new ClaimsPrincipal(new ClaimsIdentity()) };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(OperationScope.Tenant), "tenant"));
        await middleware.InvokeAsync(http, new OperationContext()).ConfigureAwait(true);
        called.ShouldBeFalse();
        http.Response.StatusCode.ShouldBe(403);
    }

    /// <summary>A legacy tenant claim or alias-only organization does not replace a selected organization UUID.</summary>
    /// <param name="claimType">The identity claim type.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData("tenant_id")]
    [InlineData("organization")]
    public async Task LegacyClaimsAndAliasesCannotGrantTenantScope(string claimType)
    {
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        var called = false;
        var middleware = new OperationScopeMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext { RequestServices = provider, User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(claimType, "alpha")], "validated-test-jwt")) };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(OperationScope.Tenant), "tenant"));
        await middleware.InvokeAsync(http, new OperationContext()).ConfigureAwait(true);
        called.ShouldBeFalse();
        http.Response.StatusCode.ShouldBe(403);
    }
}
