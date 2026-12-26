using System.Security.Cryptography;
using Keycloak.AuthServices.Authorization.AuthorizationServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SharedKernel.Infrastructure.Auth;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

#pragma warning disable CA1707 // The service suffix identifies the extraction witness.

namespace Orders.IntegrationTests;

/// <summary>Exercises the production-profile Orders JWT schemes independently of the Testing host.</summary>
public sealed class OrdersIssuerProfileTests
{
    private static readonly string[] ProtectedAudiences =
    [
        CommerceAuth.CustomerGatewayAudience,
        CommerceAuth.AdminGatewayAudience,
        CommerceAuth.CommerceCustomerGatewayAudience,
        CommerceAuth.CommerceAdminGatewayAudience,
        CommerceAuth.OrdersHttpAudience,
        CommerceAuth.OrdersGrpcAudience,
        CommerceAuth.LicensingGrpcAudience,
    ];

    /// <summary>An exchanged token must not carry a second protected Commerce audience.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task IssuerBoundSchemesRejectAdditionalProtectedAudiences_Orders()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddCommerceOrdersServiceAuth(OrdersAuthOptions());
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();

        await AssertAudienceProfileAsync(
            monitor.Get(CommerceAuth.CommerceCustomerHttpAuthenticationScheme),
            CommerceAuth.OrdersHttpAudience).ConfigureAwait(true);
        await AssertAudienceProfileAsync(
            monitor.Get(CommerceAuth.CommerceAdminHttpAuthenticationScheme),
            CommerceAuth.OrdersHttpAudience).ConfigureAwait(true);
        await AssertAudienceProfileAsync(
            monitor.Get(CommerceAuth.OrdersGrpcAuthenticationScheme),
            CommerceAuth.OrdersGrpcAudience).ConfigureAwait(true);
    }

    /// <summary>The saved bearer token and Keycloak permissions client must select the same trusted realm.</summary>
    /// <param name="policy">The business endpoint's declared policy.</param>
    /// <param name="scheme">The expected JWT handler.</param>
    /// <param name="realm">The expected Keycloak realm.</param>
    /// <returns>The routing assertions.</returns>
    [Theory]
    [InlineData(CommerceAuth.CustomerPolicy, CommerceAuth.CommerceCustomerHttpAuthenticationScheme, "commerce-customer")]
    [InlineData(CommerceAuth.OrdersReadPolicy, CommerceAuth.CommerceAdminHttpAuthenticationScheme, "commerce-admin")]
    [InlineData(CommerceAuth.OrdersDecidePolicy, CommerceAuth.CommerceAdminHttpAuthenticationScheme, "commerce-admin")]
    [InlineData(CommerceAuth.PlacementRecordPolicy, CommerceAuth.CommerceAdminHttpAuthenticationScheme, "commerce-admin")]
    public async Task KeycloakDecisionsUseTheEndpointRealm(string policy, string scheme, string realm)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddCommerceOrdersServiceAuth(OrdersAuthOptions());
        Uri? address = null;
        _ = services.AddHttpClient(nameof(IAuthorizationServerClient)).ConfigureHttpClient(client => address = client.BaseAddress);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.SetEndpoint(new Endpoint(requestDelegate: null, new EndpointMetadataCollection(new AuthorizeAttribute(policy)), policy));
        var accessor = provider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = context;
        try
        {
            var options = provider.GetRequiredService<IOptionsMonitor<PolicySchemeOptions>>().Get(CommerceAuth.OrdersHttpAuthenticationScheme);
            options.ForwardDefaultSelector!(context).ShouldBe(scheme);
            _ = scope.ServiceProvider.GetRequiredService<IAuthorizationServerClient>();
            address.ShouldBe(new Uri($"https://identity.edge.test/realms/{realm}/"));
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static CommerceAuthOptions OrdersAuthOptions() => new()
    {
        ServerUrl = new Uri("https://identity.edge.test"),
        Realm = "commerce-admin",
        PublicIssuer = new Uri("https://identity.edge.test/realms/commerce-admin"),
        Transport = IdentityTransport.Https,
        CustomerServerUrl = new Uri("https://identity.edge.test"),
        CustomerRealm = "commerce-customer",
        CustomerIssuer = new Uri("https://identity.edge.test/realms/commerce-customer"),
        AdminServerUrl = new Uri("https://identity.edge.test"),
        AdminRealm = "commerce-admin",
        AdminIssuer = new Uri("https://identity.edge.test/realms/commerce-admin"),
    };

    private static async Task AssertAudienceProfileAsync(JwtBearerOptions options, string expectedAudience)
    {
        (await ValidatesAsync(options, [expectedAudience]).ConfigureAwait(true)).ShouldBeTrue();
        (await ValidatesAsync(options, [expectedAudience, "account"]).ConfigureAwait(true)).ShouldBeTrue();
        foreach (var protectedAudience in ProtectedAudiences)
        {
            if (!string.Equals(protectedAudience, expectedAudience, StringComparison.Ordinal))
            {
                (await ValidatesAsync(options, [expectedAudience, protectedAudience]).ConfigureAwait(true)).ShouldBeFalse();
            }
        }

        (await ValidatesAsync(options, ["account"]).ConfigureAwait(true)).ShouldBeFalse();
    }

    private static async Task<bool> ValidatesAsync(JwtBearerOptions options, string[] audiences)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "audience-profile-test" };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.TokenValidationParameters.ValidIssuer
                ?? throw new InvalidOperationException("The issuer-bound scheme has no exact issuer."),
            Expires = DateTime.UtcNow.AddMinutes(5),
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            IssuedAt = DateTime.UtcNow,
            TokenType = "Bearer",
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["sub"] = "audience-profile-subject",
                ["azp"] = CommerceAuth.CustomerEdgeClientId,
            },
        };
        foreach (var audience in audiences)
        {
            descriptor.Audiences.Add(audience);
        }

        var parameters = options.TokenValidationParameters.Clone();
        parameters.IssuerSigningKeys = [key];
        parameters.ValidateIssuerSigningKey = true;
        var handler = new JsonWebTokenHandler();
        var result = await handler.ValidateTokenAsync(handler.CreateToken(descriptor), parameters).ConfigureAwait(true);
        return result.IsValid;
    }
}
