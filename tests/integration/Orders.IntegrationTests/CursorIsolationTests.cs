using System.Net;
using System.Text.Json.Nodes;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Exercises opaque cursor isolation with real Keycloak principals, Orders HTTP and committed PostgreSQL orders.</summary>
/// <param name="keycloak">Shared disposable Keycloak server.</param>
[Collection(OrdersSuite.Name)]
public sealed class CursorIsolationTests(CommerceKeycloakFixture keycloak)
{
    private const string CustomerOrders = "/v1/commerce/orders";

    /// <summary>A cursor from another customer in the same organization cannot cross subject scope.</summary>
    /// <returns>The same-tenant scoped cursor witness.</returns>
    [Fact]
    public Task CustomerCursorCannotCrossSubject() => AssertIsolatedAsync(keycloak.CustomerB, admin: false);

    /// <summary>A cursor from another organization cannot cross customer tenant scope.</summary>
    /// <returns>The cross-tenant customer cursor witness.</returns>
    [Fact]
    public Task CustomerCursorCannotCrossTenant() => AssertIsolatedAsync(keycloak.CustomerC, admin: false);

    /// <summary>An administrative cursor cannot be reused under a different organization path.</summary>
    /// <returns>The cross-tenant admin cursor witness.</returns>
    [Fact]
    public Task AdminCursorCannotCrossTenant() => AssertIsolatedAsync(keycloak.CustomerC, admin: true);

    private static string AdminOrders(Guid tenant) => "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/orders";

    private static Guid GetId(JsonNode? item, string key) => Guid.Parse(item![key]!.GetValue<string>());

    private static async Task<JsonObject> GetPageAsync(CommerceHttp http, string path, string token, CancellationToken ct)
    {
        var response = await http.GetAsync(path, token, ct).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        return response.Json().AsObject();
    }

    private async Task AssertIsolatedAsync(CustomerAccount sourceAccount, bool admin)
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await OrdersHarness.StartAsync(keycloak, ct).ConfigureAwait(false);
        await using var lifetime = harness.ConfigureAwait(false);
        using var http = harness.Http();
        var source = await harness.CustomerTokenAsync(sourceAccount, ct).ConfigureAwait(false);
        var target = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(false);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(false);
        const string offer = CommerceTestConfiguration.SharedOfferId;
        var allowed = await OrdersFlow.CreatePayableOrderAsync(harness, http, target, offer, [], ct).ConfigureAwait(false);
        var first = await OrdersFlow.ActivateAsync(harness, http, http, sourceAccount, source, staff, "shared", [], ct).ConfigureAwait(false);
        var second = await OrdersFlow.ActivateAsync(harness, http, http, sourceAccount, source, staff, "shared", [], ct).ConfigureAwait(false);
        var sourcePath = admin ? AdminOrders(sourceAccount.TenantId) : CustomerOrders;
        var sourceToken = admin ? staff : source;
        var page = await GetPageAsync(http, sourcePath + "?limit=1", sourceToken, ct).ConfigureAwait(false);
        var original = page["items"]!.AsArray().ShouldHaveSingleItem();
        var cursor = Uri.EscapeDataString(page["nextCursor"].ShouldNotBeNull().GetValue<string>());
        var next = await GetPageAsync(http, sourcePath + "?limit=1&cursor=" + cursor, sourceToken, ct).ConfigureAwait(false);
        var continued = next["items"]!.AsArray().ShouldHaveSingleItem();
        new[] { GetId(original, "orderId"), GetId(continued, "orderId"), }.ShouldBe([first.OrderId, second.OrderId], ignoreOrder: true);
        new[] { GetId(original, "subscriptionId"), GetId(continued, "subscriptionId"), }.ShouldBe([first.SubscriptionId, second.SubscriptionId], ignoreOrder: true);
        if (!admin)
        {
            _ = original!["license"].ShouldNotBeNull();
            _ = continued!["license"].ShouldNotBeNull();
        }

        var targetPath = admin ? AdminOrders(keycloak.TenantOneId) : CustomerOrders;
        var targetToken = admin ? staff : target;
        var before = await GetPageAsync(http, targetPath, targetToken, ct).ConfigureAwait(false);
        GetId(before["items"]!.AsArray().ShouldHaveSingleItem(), "orderId").ShouldBe(allowed.OrderId);

        var denied = await http.GetAsync(targetPath + "?limit=1&cursor=" + cursor, targetToken, ct).ConfigureAwait(false);
        denied.Status.ShouldBe(HttpStatusCode.BadRequest, denied.Body);
        denied.IsProblem().ShouldBeTrue(denied.Body);
        denied.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        foreach (var id in new[] { first.OrderId, second.OrderId, first.SubscriptionId, second.SubscriptionId })
        {
            denied.Body.ShouldNotContain(id.ToString("D"));
        }

        denied.Body.ShouldNotContain(OrdersLicenseScript.Envelope().License.Document);
        var after = await GetPageAsync(http, targetPath, targetToken, ct).ConfigureAwait(false);
        var own = after["items"]!.AsArray().ShouldHaveSingleItem();
        GetId(own, "orderId").ShouldBe(allowed.OrderId);
        GetId(own, "subscriptionId").ShouldBe(allowed.SubscriptionId);
        own!["license"].ShouldBeNull();
    }
}
