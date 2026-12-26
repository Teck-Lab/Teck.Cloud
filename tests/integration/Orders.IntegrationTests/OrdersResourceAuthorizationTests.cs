using System.Net;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Exercises the Orders resource server with delegated tokens and real Keycloak decisions.</summary>
/// <param name="keycloak">Shared disposable Keycloak server.</param>
public sealed class OrdersResourceAuthorizationTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>A tenant member with the correct client role still needs an independent resource grant.</summary>
    /// <returns>The resource authorization assertions.</returns>
    [Fact]
    public async Task KeycloakResourceDecisionIsRequiredEvenWithTheOrdersClientRole()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await OrdersHarness.StartAsync(keycloak, ct).ConfigureAwait(true);
        await using var lifetime = harness.ConfigureAwait(true);
        using var http = harness.Http();
        var deniedAccount = await harness.CustomerTokenAsync(keycloak.CustomerResourceDenied, ct).ConfigureAwait(true);
        var denied = await deniedAccount.IssueAsync(ct).ConfigureAwait(true);
        using var claims = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(denied.Split('.')[1]));
        claims.RootElement.GetProperty("azp").GetString().ShouldBe(CommerceAuth.CustomerEdgeClientId);
        claims.RootElement.GetProperty("resource_access").GetProperty(CommerceAuth.OrdersHttpAudience)
            .GetProperty("roles").EnumerateArray().Select(static role => role.GetString()).ShouldContain(CommerceAuth.CustomerPermission, StringComparer.Ordinal);

        const string orders = "/v1/commerce/orders";
        (await http.GetAsync(orders, denied, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.Forbidden);
        var customer = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        (await http.GetAsync(orders, customer, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.OK);
        (await http.GetAsync($"/v1/admin/commerce/tenants/{keycloak.TenantOneId:D}/orders", staff, ct).ConfigureAwait(true)).Status.ShouldBe(HttpStatusCode.OK);
    }
}
