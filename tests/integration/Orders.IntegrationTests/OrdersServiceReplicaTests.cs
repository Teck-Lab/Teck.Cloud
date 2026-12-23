using System.Net;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Shouldly;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Proves the basket read path follows Orders WAL replay, independently of placement.</summary>
/// <param name="keycloak">The collection-owned identity provider.</param>
/// <param name="shared">One explicitly migrated primary for both read configurations.</param>
[Collection(OrdersSuite.Name)]
public sealed class OrdersServiceReplicaTests(CommerceKeycloakFixture keycloak, OrdersHarnessFixture shared) : IClassFixture<OrdersHarnessFixture>
{
    private const string HistorySql = """SELECT jsonb_agg(h ORDER BY h."MigrationId")::text FROM public."__EFMigrationsHistory" h""";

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
        BasketState updated;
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
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            _ = await Db.ExecuteAsync(standby.AdminConnectionString, "SELECT pg_wal_replay_resume()", cleanup.Token).ConfigureAwait(true);
        }

        await first.WaitForAsync(updated, ct).ConfigureAwait(true);
        (await RevisionAsync(standby.ConnectionString, keycloak.CustomerA, ct).ConfigureAwait(true)).ShouldBe(updated.Revision);
        (await second.ReadAsync(ct).ConfigureAwait(true)).ShouldBe(other);
        (await Db.TextAsync(primary.AdminConnectionString, HistorySql, ct).ConfigureAwait(true)).ShouldBe(history);
        (await Db.TextAsync(standby.AdminConnectionString, HistorySql, ct).ConfigureAwait(true)).ShouldBe(history);
    }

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

    private sealed class BasketReader(OrdersHarness harness, CommerceHttp http, CustomerAccount customer, string token, PostgresEndpoint endpoint)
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
