using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SharedKernel.Infrastructure.Auth;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace CustomerGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods resume on xUnit's context.
#pragma warning disable CA1707 // Keep the requested suite-qualified migration witness name.

/// <summary>Isolates signature and audience validation using disposable keys and genuine edge authentication.</summary>
public sealed class CustomerEdgeSignatureTests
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

    /// <summary>A delegated token signed by a key not published by the configured issuer never reaches Orders.</summary>
    /// <returns>The signature-denial assertions.</returns>
    [Fact]
    public async Task InvalidSignatureDelegatedTokenIsRejectedBeforeForwarding()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await CustomerEdgeIdentity.StartAsync(cancellation, validDelegatedSignature: false);
        await using var edge = await CustomerEdgeHarness.StartAsync(identity.TenantId, identity.Settings, cancellation);
        edge.Respond("GET", CustomerEdgeHarness.DetailPath, 200, "{\"source\":\"orders\"}");
        using var request = CustomerEdgeHarness.Request(HttpMethod.Get, CustomerEdgeHarness.DetailPath, identity.IngressToken());

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, cancellation);
        edge.Exchanges.ShouldBe(1);
        edge.Requests.ShouldBeEmpty();
    }

    /// <summary>The same discovery and validation path forwards correctly signed delegation.</summary>
    /// <returns>The signature positive-control assertions.</returns>
    [Fact]
    public async Task ValidSignatureDelegatedTokenIsForwarded()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await CustomerEdgeIdentity.StartAsync(cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(identity.TenantId, identity.Settings, cancellation);
        edge.Respond("GET", CustomerEdgeHarness.DetailPath, 200, "{\"source\":\"orders\"}");
        var ingress = identity.IngressToken();
        using var request = CustomerEdgeHarness.Request(HttpMethod.Get, CustomerEdgeHarness.DetailPath, ingress);

        using var response = await edge.Client.SendAsync(request, cancellation);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        edge.Exchanges.ShouldBe(1);
        var forwarded = edge.Requests.ShouldHaveSingleItem();
        forwarded.Method.ShouldBe("GET");
        edge.RawTargets.ShouldHaveSingleItem().ShouldBe(CustomerEdgeHarness.DetailPath);
        var header = CustomerEdgeHarness.Header(forwarded, "Authorization").ShouldNotBeNull();
        header.ShouldStartWith("Bearer ");
        string.Equals(header, "Bearer " + ingress, StringComparison.Ordinal).ShouldBeFalse();
        new JsonWebToken(header["Bearer ".Length..]).Audiences.ShouldContain(audience => string.Equals(audience, CommerceAuth.OrdersHttpAudience, StringComparison.Ordinal));
    }

    /// <summary>A correctly signed token with the customer audience but a different authorized party fails before exchange.</summary>
    /// <returns>The ingress party assertions.</returns>
    [Fact]
    public async Task EdgeIngressRejectsWrongAuthorizedParty()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await CustomerEdgeIdentity.StartAsync(cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(identity.TenantId, identity.Settings, cancellation);
        using var request = CustomerEdgeHarness.Request(
            HttpMethod.Get,
            CustomerEdgeHarness.DetailPath,
            identity.IngressToken(authorizedParty: "admin"));

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.Unauthorized, CommerceErrorCodes.Unauthenticated, cancellation);
        edge.Exchanges.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
    }

    /// <summary>Issuer-bound delegated schemes reject each additional protected Commerce audience.</summary>
    /// <returns>The exact audience validation matrix, resolving only production JWT options and no service host.</returns>
    [Fact]
    public async Task IssuerBoundSchemesRejectAdditionalProtectedAudiences_CustomerGateway()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddCommerceOrdersServiceAuthV2(OrdersAuthOptions());
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();

        await AssertAudienceProfileAsync(monitor.Get(CommerceAuth.CommerceCustomerHttpAuthenticationScheme), CommerceAuth.OrdersHttpAudience);
        await AssertAudienceProfileAsync(monitor.Get(CommerceAuth.CommerceAdminHttpAuthenticationScheme), CommerceAuth.OrdersHttpAudience);
        await AssertAudienceProfileAsync(monitor.Get(CommerceAuth.OrdersGrpcAuthenticationScheme), CommerceAuth.OrdersGrpcAudience);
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
        (await ValidatesAsync(options, [expectedAudience])).ShouldBeTrue();
        (await ValidatesAsync(options, [expectedAudience, "account"])).ShouldBeTrue();
        foreach (var protectedAudience in ProtectedAudiences)
        {
            if (!string.Equals(protectedAudience, expectedAudience, StringComparison.Ordinal))
            {
                (await ValidatesAsync(options, [expectedAudience, protectedAudience])).ShouldBeFalse();
            }
        }

        (await ValidatesAsync(options, ["account"])).ShouldBeFalse();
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
        var result = await handler.ValidateTokenAsync(handler.CreateToken(descriptor), parameters);
        return result.IsValid;
    }
}
