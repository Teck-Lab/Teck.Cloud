using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Grpc.Core;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

#pragma warning disable CA1707 // The service suffix identifies the extraction witness.

namespace Orders.IntegrationTests;

/// <summary>Proves the real Orders listing freezes page membership and its opaque cursor before entitlement resolution.</summary>
/// <param name="keycloak">Shared disposable Keycloak server.</param>
[Collection(OrdersSuite.Name)]
public sealed class OrdersPagingProjectionTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>A refreshed item can move within its fixed page without changing the original cursor.</summary>
    /// <returns>The nonfinal-page witness.</returns>
    [Fact]
    public Task PagedRereadReordersFixedPageWithoutRefillOrCursorChange_Orders() => VerifyPageAsync(hasExtra: true, tie: false);

    /// <summary>Rereading an item on the final page retains an explicit null cursor.</summary>
    /// <returns>The final-page witness.</returns>
    [Fact]
    public Task PagedRereadPreservesNullCursor_Orders() => VerifyPageAsync(hasExtra: false, tie: false);

    /// <summary>Equal final timestamps sort by ascending order id after the scoped reread.</summary>
    /// <returns>The stable tie break witness.</returns>
    [Fact]
    public Task EqualUpdatedTimestampUsesOrderIdTieBreak_Orders() => VerifyPageAsync(hasExtra: true, tie: true);

    private static Task<int> SetUpdatedAsync(OrdersHarness harness, Guid id, DateTimeOffset updated, CancellationToken ct) => Db.ExecuteAsync(
        harness.Postgres.Orders.ConnectionString,
        """UPDATE orders."Orders" SET "UpdatedOn" = $2 WHERE "Id" = $1""",
        ct,
        id,
        updated);

    private static async Task<JsonObject> PageAsync(CommerceHttp http, string token, string query, CancellationToken ct)
    {
        var response = await http.GetAsync("/v1/commerce/orders?" + query, token, ct).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        return response.Json().AsObject();
    }

    private static string[] OrderIds(JsonObject page) =>
        [.. page["items"]!.AsArray().Select(item => item!["orderId"]!.GetValue<string>())];

    private static void AssertProjections(JsonObject original, JsonObject resolved, DateTimeOffset updated)
    {
        var items = resolved["items"]!.AsArray();
        var latest = items[0]!.AsObject();
        latest["status"]!.GetValue<string>().ShouldBe("pendingReadiness");
        latest["license"].ShouldBeNull();
        latest["revision"]!.GetValue<uint>().ShouldBe(original["items"]![1]!["revision"]!.GetValue<uint>() + 1);
        DateTimeOffset.Parse(latest["updatedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture).ShouldBe(updated);
        items[1]!["status"]!.GetValue<string>().ShouldBe("active");
        _ = items[1]!["license"].ShouldNotBeNull();
    }

    private static async Task AssertContinuationAsync(OrdersHarness harness, CommerceHttp http, string customer, string cursor, Checkout excluded, CancellationToken ct)
    {
        var next = await PageAsync(http, customer, "limit=2&cursor=" + Uri.EscapeDataString(cursor), ct).ConfigureAwait(false);
        OrderIds(next).ShouldBe([excluded.OrderId.ToString("D")]);
        harness.Licenses.Calls(excluded.OrderId).ShouldBeEmpty();
    }

    private async Task VerifyPageAsync(bool hasExtra, bool tie)
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = await OrdersHarness.StartAsync(keycloak, ct).ConfigureAwait(false);
        await using var lifetime = harness.ConfigureAwait(false);
        using var http = harness.Http();
        var account = keycloak.CustomerA;
        var customer = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(false);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(false);
        var first = await OrdersFlow.ActivateAsync(harness, http, http, account, customer, staff, "shared", [], ct).ConfigureAwait(false);
        var second = await OrdersFlow.ActivateAsync(harness, http, http, account, customer, staff, "shared", [], ct).ConfigureAwait(false);
        var (stable, refreshed) = !tie || string.CompareOrdinal(first.OrderId.ToString("D"), second.OrderId.ToString("D")) > 0
            ? (first, second)
            : (second, first);
        var before = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var after = tie ? before : before.AddSeconds(1);
        (await SetUpdatedAsync(harness, stable.OrderId, before, ct).ConfigureAwait(false)).ShouldBe(1);
        (await SetUpdatedAsync(harness, refreshed.OrderId, before.AddSeconds(-1), ct).ConfigureAwait(false)).ShouldBe(1);
        var stableId = stable.OrderId.ToString("D");
        var refreshedId = refreshed.OrderId.ToString("D");
        Checkout? excluded = null;
        if (hasExtra)
        {
            excluded = await OrdersFlow.CreatePayableOrderAsync(harness, http, customer, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(false);
            (await SetUpdatedAsync(harness, excluded.OrderId, before.AddSeconds(-2), ct).ConfigureAwait(false)).ShouldBe(1);
        }

        var original = await PageAsync(http, customer, "limit=2", ct).ConfigureAwait(false);
        OrderIds(original).ShouldBe([stableId, refreshedId]);
        var cursor = original["nextCursor"]?.GetValue<string>();
        (cursor is not null).ShouldBe(hasExtra);
        var start = harness.Store.Sequence;
        var stableCalls = harness.Licenses.Calls(stable.OrderId).Count;
        var refreshedCalls = harness.Licenses.Calls(refreshed.OrderId).Count;
        harness.Licenses.OnLookup(refreshed.OrderId, async (_, context) =>
        {
            // Make the committed projection change inside the first Licensing call, not on a timer.
            (await Db.ExecuteAsync(
                harness.Postgres.Orders.ConnectionString,
                """UPDATE orders."Orders" SET "UpdatedOn" = $2, "DesiredEnabled" = false, "Revision" = "Revision" + 1 WHERE "Id" = $1""",
                context.CancellationToken,
                refreshed.OrderId,
                after).ConfigureAwait(false)).ShouldBe(1);
            throw OrdersLicenseScript.Failure(StatusCode.NotFound, CommerceErrorCodes.NotFound);
        });
        var resolved = await PageAsync(http, customer, "limit=2", ct).ConfigureAwait(false);
        OrderIds(resolved).ShouldBe([refreshedId, stableId]);
        resolved.ContainsKey("nextCursor").ShouldBeTrue();
        resolved["nextCursor"]?.GetValue<string>().ShouldBe(cursor);
        AssertProjections(original, resolved, after);
        harness.Licenses.Calls(stable.OrderId).Count.ShouldBe(stableCalls + 1);
        harness.Licenses.Calls(refreshed.OrderId).Count.ShouldBe(refreshedCalls + 1);
        _ = harness.Store.CorrelatedReads(start, refreshed.OrderId, OrdersStoreObserver.OrdersTable).ShouldHaveSingleItem();
        if (excluded is not null)
        {
            await AssertContinuationAsync(harness, http, customer, cursor.ShouldNotBeNull(), excluded, ct).ConfigureAwait(false);
        }
    }
}
