using System.Net;
using System.Text.Json.Nodes;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Exercises opaque cursor isolation with real Keycloak principals, Orders HTTP and committed PostgreSQL orders.</summary>
/// <param name="keycloak">Shared disposable Keycloak server.</param>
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

    /// <summary>Customer and admin cursors advance and terminate with either an update or a creation timestamp.</summary>
    /// <returns>The continuation assertion task.</returns>
    [Fact]
    public async Task CustomerAndAdminContinueAcrossTwoIndependentOrders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await OrdersHarness.StartAsync(keycloak, ct).ConfigureAwait(true);
        await using var lifetime = harness.ConfigureAwait(true);
        using var http = harness.Http();
        var customer = await harness.CustomerTokenAsync(keycloak.CustomerC, ct).ConfigureAwait(true);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        const string offer = CommerceTestConfiguration.SharedOfferId;
        var leading = await OrdersFlow.CreatePayableOrderAsync(harness, http, customer, offer, [], ct).ConfigureAwait(true);
        var other = await OrdersFlow.CreatePayableOrderAsync(harness, http, customer, offer, [], ct).ConfigureAwait(true);
        leading.OrderId.ShouldNotBe(other.OrderId);
        var connectionString = harness.Postgres.Orders.ConnectionString;

        // A late checkout binding save could overwrite the timestamps this test sets.
        await WaitForCommittedCheckoutBindingsAsync(connectionString, leading.OrderId, other.OrderId, ct).ConfigureAwait(true);

        var adminRoute = AdminOrders(keycloak.TenantTwoId);
        var leadingUpdatedOn = new DateTimeOffset(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
        (await SetUpdatedOnAsync(connectionString, leading.OrderId, leadingUpdatedOn, ct).ConfigureAwait(true)).ShouldBe(1);
        (await SetUpdatedOnAsync(connectionString, other.OrderId, leadingUpdatedOn.AddDays(-1), ct).ConfigureAwait(true)).ShouldBe(1);
        await AssertTwoPageContinuationAsync(http, CustomerOrders, customer, leading.OrderId, other.OrderId, ct).ConfigureAwait(true);
        await AssertTwoPageContinuationAsync(http, adminRoute, staff, leading.OrderId, other.OrderId, ct).ConfigureAwait(true);

        var leadingCreatedAt = await Db.TimestampAsync(
            connectionString,
            """SELECT "CreatedAt" FROM orders."Orders" WHERE "Id" = $1""",
            ct,
            leading.OrderId).ConfigureAwait(true);
        _ = leadingCreatedAt.ShouldNotBeNull();
        (await SetUpdatedOnAsync(connectionString, leading.OrderId, updatedOn: null, ct).ConfigureAwait(true)).ShouldBe(1);
        (await SetUpdatedOnAsync(connectionString, other.OrderId, leadingCreatedAt.Value.AddHours(-1), ct).ConfigureAwait(true)).ShouldBe(1);
        await AssertTwoPageContinuationAsync(http, CustomerOrders, customer, leading.OrderId, other.OrderId, ct).ConfigureAwait(true);
        await AssertTwoPageContinuationAsync(http, adminRoute, staff, leading.OrderId, other.OrderId, ct).ConfigureAwait(true);
    }

    private static string AdminOrders(Guid tenant) => "/v1/admin/commerce/tenants/" + tenant.ToString("D") + "/orders";

    private static Guid GetId(JsonNode? item, string key) => Guid.Parse(item![key]!.GetValue<string>());

    private static async Task<JsonObject> GetPageAsync(CommerceHttp http, string path, HttpBearer token, CancellationToken ct)
    {
        var response = await http.GetAsync(path, token, ct).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        return response.Json().AsObject();
    }

    private static Task WaitForCommittedCheckoutBindingsAsync(
        string connectionString,
        Guid leadingOrderId,
        Guid otherOrderId,
        CancellationToken ct) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" IN ($1, $2) AND "CheckoutUrl" IS NOT NULL AND btrim("CheckoutUrl") <> ''""",
                probe,
                leadingOrderId,
                otherOrderId).ConfigureAwait(false) == 2,
            TimeSpan.FromSeconds(30),
            $"Nonblank checkout URLs were not committed for both orders ({leadingOrderId:D}, {otherOrderId:D}).",
            ct);

    private static Task<int> SetUpdatedOnAsync(
        string connectionString,
        Guid orderId,
        DateTimeOffset? updatedOn,
        CancellationToken ct) =>
        Db.ExecuteAsync(
            connectionString,
            """UPDATE orders."Orders" SET "UpdatedOn" = $1 WHERE "Id" = $2""",
            ct,
            updatedOn,
            orderId);

    private static async Task AssertTwoPageContinuationAsync(
        CommerceHttp http,
        string route,
        HttpBearer token,
        Guid leadingOrderId,
        Guid otherOrderId,
        CancellationToken ct)
    {
        var first = await GetPageAsync(http, route + "?limit=1", token, ct).ConfigureAwait(false);
        GetId(first["items"]!.AsArray().ShouldHaveSingleItem(), "orderId").ShouldBe(leadingOrderId);
        var cursor = first["nextCursor"].ShouldNotBeNull().GetValue<string>();
        cursor.ShouldNotBeNullOrWhiteSpace();

        var second = await GetPageAsync(http, route + "?limit=1&cursor=" + Uri.EscapeDataString(cursor), token, ct).ConfigureAwait(false);
        GetId(second["items"]!.AsArray().ShouldHaveSingleItem(), "orderId").ShouldBe(otherOrderId);
        second["nextCursor"].ShouldBeNull();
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
        denied.Json()["errors"]![0]!["reason"]!.GetValue<string>().ShouldBe("The cursor is invalid for this scope.");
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
