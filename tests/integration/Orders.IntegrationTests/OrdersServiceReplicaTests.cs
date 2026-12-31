using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

#pragma warning disable MA0051 // The replica journey keeps one standby lifecycle and its authorization proof together.

namespace Orders.IntegrationTests;

/// <summary>Proves the basket read path follows Orders WAL replay, independently of placement.</summary>
/// <param name="keycloak">The assembly-owned identity provider.</param>
/// <param name="shared">One explicitly migrated primary for both read configurations.</param>
public sealed class OrdersServiceReplicaTests(CommerceKeycloakFixture keycloak, OrdersHarnessFixture shared) : IClassFixture<OrdersHarnessFixture>
{
    private const string HistorySql = """SELECT jsonb_agg(h ORDER BY h."MigrationId")::text FROM public."__EFMigrationsHistory" h""";

#pragma warning disable MA0051 // The replica lag proof keeps its physical, basket, and projected-order evidence together.
    /// <summary>Pausing the service standby keeps tenant-scoped GETs stale until replay resumes.</summary>
    /// <returns>The physical streaming replica proof.</returns>
    [Fact]
    public async Task ConfiguredBasketReadsStayOnTheStandbyDuringLag()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var primary = harness.Postgres.Orders;
        var history = await Db.TextAsync(primary.AdminConnectionString, HistorySql, ct).ConfigureAwait(true);
        history.ShouldNotBeNullOrWhiteSpace();
        var (standby, primaryReader) = await harness.Postgres.StartOrdersStandbyAsync(ct).ConfigureAwait(true);
        harness.Postgres.HasDedicatedStandby.ShouldBeFalse(
            "the placement standby is provisioned only where placement marker or replay behavior is asserted");
        standby.Port.ShouldNotBe(primary.Port);
        await AssertReplicaAsync(standby, primaryReader, history, ct).ConfigureAwait(true);
        await harness.RestartOrdersWithReadConnectionAsync(standby.ConnectionString, ct).ConfigureAwait(true);
        using var http = harness.Http();
        var a = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        var c = await harness.CustomerTokenAsync(keycloak.CustomerC, ct).ConfigureAwait(true);
        var initial = await OrdersFlow.PutBasketAsync(http, a, CommerceTestConfiguration.DedicatedOfferId, [], ct).ConfigureAwait(true);
        var other = await OrdersFlow.PutBasketAsync(http, c, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        initial.TotalMinor.ShouldNotBe(other.TotalMinor);
        var first = new BasketReader(harness, http, keycloak.CustomerA, a, standby);
        var second = new BasketReader(harness, http, keycloak.CustomerC, c, standby);
        await first.WaitForAsync(initial, ct).ConfigureAwait(true);
        await second.WaitForAsync(other, ct).ConfigureAwait(true);

        var paidOrderId = await CreatePaidOrderAsync(harness, http, keycloak.CustomerB, ct).ConfigureAwait(true);
        var issuer = CommerceStaffGrants.Issuer(keycloak);
        var readOnly = await harness.AdminTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);
        var full = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        _ = await WaitForQueueStatusAsync(http, readOnly, paidOrderId, "awaiting_approval", ct).ConfigureAwait(true);
        var detail = await OrdersFlow.AdminOrderAsync(http, full, keycloak.TenantOneId, paidOrderId, ct).ConfigureAwait(true);

        BasketState updated;
        var revokedTenantOne = false;
        try
        {
            await PauseReplayAsync(standby, ct).ConfigureAwait(true);
            updated = await OrdersFlow.PutBasketAsync(http, a, CommerceTestConfiguration.DedicatedOfferId, [], ct).ConfigureAwait(true);
            updated.Revision.ShouldBe(initial.Revision + 1);
            updated.TotalMinor.ShouldNotBe(other.TotalMinor);
            (await RevisionAsync(primaryReader, keycloak.CustomerA, ct).ConfigureAwait(true)).ShouldBe(updated.Revision);
            (await RevisionAsync(standby.ConnectionString, keycloak.CustomerA, ct).ConfigureAwait(true)).ShouldBe(initial.Revision);
            (await first.ReadAsync(ct).ConfigureAwait(true)).ShouldBe(initial);
            (await second.ReadAsync(ct).ConfigureAwait(true)).ShouldBe(other);

            var decision = await OrdersFlow.AdminDecisionAsync(
                http,
                full,
                keycloak.TenantOneId,
                paidOrderId,
                "approve",
                "replica-authorization",
                detail["revision"]!.GetValue<uint>(),
                ct).ConfigureAwait(true);
            decision.Status.ShouldBe(HttpStatusCode.OK, decision.Body);
            var (staleResponse, staleWork) = await harness.Store.ObserveHttpAsync(
                http,
                readOnly,
                "/v1/admin/commerce/order-work-queue?limit=100",
                body: null,
                ct).ConfigureAwait(true);
            staleResponse.Status.ShouldBe(HttpStatusCode.OK, staleResponse.Body);
            var staleRow = FindQueueRow(staleResponse, paidOrderId);
            _ = staleRow.ShouldNotBeNull();
            staleRow["queueStatus"]!.GetValue<string>().ShouldBe("awaiting_approval");
            staleWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(2);
            staleWork.Commands.Where(command => command.ReadContext && command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal))
                .ShouldAllBe(command => command.Port == standby.Port);

            _ = await CommerceStaffGrants.RevokeAsync(
                primary.ConnectionString,
                issuer,
                keycloak.StaffReadOnly.SubjectId,
                keycloak.TenantOneId,
                CommerceAuth.OrdersReadPermission,
                ct).ConfigureAwait(true);
            revokedTenantOne = true;
            var (revokedQueue, revokedWork) = await harness.Store.ObserveHttpAsync(
                http,
                readOnly,
                "/v1/admin/commerce/order-work-queue?limit=100",
                body: null,
                ct).ConfigureAwait(true);
            revokedQueue.Status.ShouldBe(HttpStatusCode.OK, revokedQueue.Body);
            FindQueueRow(revokedQueue, paidOrderId).ShouldBeNull();
            revokedQueue.Body.ShouldNotContain(keycloak.TenantOneId.ToString("D"), Case.Insensitive);
            revokedWork.Grants.ShouldHaveSingleItem().TenantCount.ShouldBe(1);

            var (deniedWorkspace, deniedWork) = await harness.Store.ObserveHttpAsync(
                http,
                readOnly,
                "/v1/admin/commerce/tenants/" + keycloak.TenantOneId.ToString("D") + "/workspace",
                body: null,
                ct).ConfigureAwait(true);
            deniedWorkspace.Status.ShouldBe(HttpStatusCode.Forbidden, deniedWorkspace.Body);
            deniedWorkspace.Code().ShouldBe(CommerceErrorCodes.Forbidden);
            deniedWork.DirectoryCalls.ShouldBe(0);
            deniedWork.Commands.ShouldBeEmpty();
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            _ = await Db.ExecuteAsync(standby.AdminConnectionString, "SELECT pg_wal_replay_resume()", cleanup.Token).ConfigureAwait(true);
            if (revokedTenantOne)
            {
                _ = await CommerceStaffGrants.GrantAsync(
                    primary.ConnectionString,
                    issuer,
                    keycloak.StaffReadOnly.SubjectId,
                    keycloak.TenantOneId,
                    CommerceAuth.OrdersReadPermission,
                    cleanup.Token).ConfigureAwait(true);
            }
        }

        await first.WaitForAsync(updated, ct).ConfigureAwait(true);
        (await RevisionAsync(standby.ConnectionString, keycloak.CustomerA, ct).ConfigureAwait(true)).ShouldBe(updated.Revision);
        (await second.ReadAsync(ct).ConfigureAwait(true)).ShouldBe(other);
        (await Db.TextAsync(primary.AdminConnectionString, HistorySql, ct).ConfigureAwait(true)).ShouldBe(history);
        (await Db.TextAsync(standby.AdminConnectionString, HistorySql, ct).ConfigureAwait(true)).ShouldBe(history);
        _ = await WaitForQueueStatusAsync(http, readOnly, paidOrderId, "paid_not_ready", ct).ConfigureAwait(true);

        // The independent read model projects captured order identity from the same standby.
        var order = await OrdersFlow.CreatePayableOrderAsync(
            harness,
            http,
            a,
            CommerceTestConfiguration.SharedOfferId,
            [],
            ct).ConfigureAwait(true);
        var readSequence = harness.Store.Sequence;
        JsonObject? customerDetail = null;
        await BoundedWait.UntilAsync(
            async token =>
            {
                var response = await http.GetAsync("/v1/commerce/orders/" + order.OrderId.ToString("D"), a, token).ConfigureAwait(false);
                if (response.Status != HttpStatusCode.OK)
                {
                    return false;
                }

                var json = response.Json().AsObject();
                if (!string.Equals((string?)json["productFamilyId"], CommerceTestConfiguration.FixtureProductFamilyId, StringComparison.Ordinal))
                {
                    return false;
                }

                customerDetail = json;
                return true;
            },
            TimeSpan.FromSeconds(30),
            "The order projection did not catch up through the replica.",
            ct).ConfigureAwait(true);
        var resolvedDetail = customerDetail.ShouldNotBeNull();
        resolvedDetail["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        var readerUser = new NpgsqlConnectionStringBuilder(standby.ConnectionString).Username;
        var reads = harness.Store.CorrelatedReads(readSequence, order.OrderId, OrdersStoreObserver.OrdersTable);
        reads.ShouldNotBeEmpty();
        reads.ShouldAllBe(command => command.IsRead && command.ReadContext && command.Port == standby.Port && command.User == readerUser);
    }
#pragma warning restore MA0051

    /// <summary>With no independent connection configured, the read context sees a primary write immediately.</summary>
    /// <returns>The unconfigured fallback proof.</returns>
    [Fact]
    public async Task UnconfiguredBasketReadsUseThePrimary()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = shared.Harness;
        var args = harness.Arguments().Where(arg => !arg.StartsWith("--ConnectionStrings:orders-read=", StringComparison.OrdinalIgnoreCase));
        await harness.Orders.RestartAsync([.. args], ct).ConfigureAwait(true);
        harness.Orders.Application.Configuration.GetConnectionString("orders-read").ShouldBeNull();
        using var http = harness.Http();
        var token = await harness.CustomerTokenAsync(keycloak.CustomerB, ct).ConfigureAwait(true);
        var written = await OrdersFlow.PutBasketAsync(http, token, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
        var primary = harness.Postgres.Orders;
        (await RevisionAsync(primary.ConnectionString, keycloak.CustomerB, ct).ConfigureAwait(true)).ShouldBe(written.Revision);
        var reader = new BasketReader(harness, http, keycloak.CustomerB, token, primary);
        (await reader.ReadAsync(ct).ConfigureAwait(true)).ShouldBe(written);
    }

    private static async Task AssertReplicaAsync(PostgresEndpoint standby, string primaryReader, string history, CancellationToken ct)
    {
        (await Db.ScalarAsync(primaryReader, "SELECT pg_is_in_recovery()", ct).ConfigureAwait(false)).ShouldBe(0);
        (await Db.ScalarAsync(standby.ConnectionString, "SELECT pg_is_in_recovery()", ct).ConfigureAwait(false)).ShouldBe(1);
        await BoundedWait.UntilAsync(
            async token => await Db.ScalarAsync(standby.AdminConnectionString, "SELECT count(*) FROM pg_stat_wal_receiver WHERE status = 'streaming'", token).ConfigureAwait(false) == 1,
            TimeSpan.FromSeconds(30),
            "The Orders standby did not start streaming WAL.",
            ct).ConfigureAwait(false);
        (await Db.TextAsync(standby.AdminConnectionString, HistorySql, ct).ConfigureAwait(false)).ShouldBe(history);
        const string read = "SELECT count(*) FROM orders.\"Baskets\"";
        (await Db.ScalarAsync(standby.ConnectionString, read, ct).ConfigureAwait(false)).ShouldBe(await Db.ScalarAsync(primaryReader, read, ct).ConfigureAwait(false));
        var denied = await Should.ThrowAsync<PostgresException>(() => Db.ExecuteAsync(
            primaryReader, """UPDATE orders."Baskets" SET "Revision" = "Revision" WHERE false""", ct)).ConfigureAwait(false);
        denied.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    private static async Task<JsonObject> WaitForQueueStatusAsync(
        CommerceHttp http,
        HttpBearer token,
        Guid orderId,
        string expectedStatus,
        CancellationToken ct)
    {
        JsonObject? row = null;
        await BoundedWait.UntilAsync(
            async deadline =>
            {
                var response = await http.GetAsync("/v1/admin/commerce/order-work-queue?limit=100", token, deadline).ConfigureAwait(false);
                if (response.Status != HttpStatusCode.OK)
                {
                    return false;
                }

                row = FindQueueRow(response, orderId);
                return row is not null
                    && string.Equals(row["queueStatus"]?.GetValue<string>(), expectedStatus, StringComparison.Ordinal);
            },
            TimeSpan.FromSeconds(30),
            $"Order {orderId:D} did not reach queue status {expectedStatus} through the standby.",
            ct).ConfigureAwait(false);
        return row!;
    }

    private static JsonObject? FindQueueRow(ApiResponse response, Guid orderId) =>
        response.Json()["items"]!.AsArray()
            .Select(static item => item!.AsObject())
            .FirstOrDefault(item => item["order"]!["orderId"]!.GetValue<Guid>() == orderId);

    private static async Task PauseReplayAsync(PostgresEndpoint standby, CancellationToken ct)
    {
        var admin = standby.AdminConnectionString;
        _ = await Db.ExecuteAsync(admin, "SELECT pg_wal_replay_pause()", ct).ConfigureAwait(false);
        await BoundedWait.UntilAsync(
            async token => string.Equals(await Db.TextAsync(admin, "SELECT pg_get_wal_replay_pause_state()", token).ConfigureAwait(false), "paused", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30),
            "Orders standby did not pause WAL replay.",
            ct).ConfigureAwait(false);
    }

    private static Task<long> RevisionAsync(string connection, CustomerAccount customer, CancellationToken ct) =>
        Db.ScalarAsync(
            connection,
            """SELECT "Revision" FROM orders."Baskets" WHERE "TenantId" = $1 AND "SubjectId" = $2""",
            ct,
            customer.TenantId.ToString("D"),
            customer.SubjectId);

    private static async Task<Guid> CreatePaidOrderAsync(
        OrdersHarness harness,
        CommerceHttp http,
        CustomerAccount account,
        CancellationToken ct)
    {
        var customer = await harness.CustomerTokenAsync(account, ct).ConfigureAwait(false);
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            harness,
            http,
            customer,
            CommerceTestConfiguration.SharedOfferId,
            [],
            ct).ConfigureAwait(false);
        harness.Stripe.MarkPaid(checkout.OrderId, harness.Stripe.Now.AddMonths(1));
        var eventId = "evt_replica_queue_" + checkout.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(harness, eventId, "checkout.session.completed", checkout.OrderId, "checkout.session", ct).ConfigureAwait(false);
        await OrdersFlow.WaitReceiptCompletedAsync(harness, eventId, ct).ConfigureAwait(false);
        await OrdersFlow.WaitPaymentAsync(harness, checkout.OrderId, ct).ConfigureAwait(false);
        return checkout.OrderId;
    }

    private sealed class BasketReader(OrdersHarness harness, CommerceHttp http, CustomerAccount customer, HttpBearer token, PostgresEndpoint endpoint)
    {
        private readonly string? _user = new NpgsqlConnectionStringBuilder(endpoint.ConnectionString).Username;

        internal Task WaitForAsync(BasketState expected, CancellationToken ct) => BoundedWait.UntilAsync(
            async deadline => await ReadAsync(deadline).ConfigureAwait(false) == expected,
            TimeSpan.FromSeconds(30),
            "The scoped Orders basket did not catch up through the replica.",
            ct);

        internal async Task<BasketState> ReadAsync(CancellationToken ct)
        {
            var (response, work) = await harness.Store.ObserveHttpAsync(http, token, "/v1/commerce/basket", body: null, ct).ConfigureAwait(false);
            response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
            work.Commands.ShouldNotBeEmpty();
            work.Commands.ShouldAllBe(command => command.IsRead && command.ReadContext && command.Port == endpoint.Port && command.User == _user);
            work.Commands.ShouldContain(command => command.CommandText.Contains("orders.\"Baskets\"", StringComparison.Ordinal)
                && command.ContainsParameter(customer.TenantId) && command.ParameterValues.Contains(customer.SubjectId, StringComparer.Ordinal));
            var basket = response.Json();
            return new BasketState(basket["revision"]!.GetValue<uint>(), basket["total"]?["amountMinor"]?.GetValue<long>() ?? 0, basket["selection"] is not null);
        }
    }
}
#pragma warning restore MA0051
