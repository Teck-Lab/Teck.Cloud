using System.Net;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

#pragma warning disable CA1707 // The service suffix identifies the extraction witness.

namespace Orders.IntegrationTests;

/// <summary>Placement work leases, terminal probes, proof expiry and stalled durable delivery.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(OrdersSuite.Name)]
public sealed class PlacementDurabilityTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>A conclusive marker mismatch is terminal and never retried into a grant.</summary>
    /// <returns>The terminal-probe assertion task.</returns>
    [Fact]
    public async Task TerminalBindingMismatchNeverRetriesOrActivates_Orders()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerB, cancellationToken).ConfigureAwait(true);
        var staff = await stack.AdminTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        using var admin = stack.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(stack, customer, token, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_terminal_" + checkout.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await OrdersFlow.ApproveAsync(stack, admin, staff, keycloak.CustomerB.TenantId, checkout.OrderId, "terminal-approval", cancellationToken).ConfigureAwait(true);
        var approved = await OrdersFlow.AdminOrderAsync(admin, staff, keycloak.CustomerB.TenantId, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var evidence = await OrdersFlow.AdminEvidenceAsync(
            admin,
            staff,
            keycloak.CustomerB.TenantId,
            checkout.OrderId,
            CommerceTestConfiguration.SharedPlacementId,
            "missing-binding-evidence",
            approved["revision"]!.GetValue<uint>(),
            cancellationToken).ConfigureAwait(true);
        evidence.Status.ShouldBe(HttpStatusCode.OK, evidence.Body);
        await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async token2 =>
            {
                var order = await OrdersFlow.AdminOrderAsync(admin, staff, keycloak.CustomerB.TenantId, checkout.OrderId, token2).ConfigureAwait(false);
                return string.Equals((string?)order["fulfillment"]!["status"], "failed", StringComparison.Ordinal)
                    && string.Equals((string?)order["fulfillment"]!["failureCode"], "binding_mismatch", StringComparison.Ordinal);
            },
            TimeSpan.FromMinutes(2),
            "A conclusive binding mismatch was not committed as terminal.",
            cancellationToken).ConfigureAwait(true);
        var terminal = await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders.\"PlacementProbeWork\" WHERE \"OrderId\" = $1 AND \"Terminal\" = true AND \"DueAt\" IS NULL",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        terminal.ShouldBe(1);
        var projection = await OrdersFlow.CustomerOrderAsync(customer, token, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        projection["license"].ShouldBeNull();
        string.Equals((string?)projection["status"], "failed", StringComparison.Ordinal).ShouldBeTrue();
        stack.Licenses.Calls(checkout.OrderId).ShouldBeEmpty();
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "DesiredEnabled" = true""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);

        await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders.\"PlacementProbeWork\" WHERE \"OrderId\" = $1 AND \"Terminal\" = true",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A committed replacement proof stays nonactive until RabbitMQ recovers and Orders consumes the matching outcome.</summary>
    /// <returns>The broker stall and durable recovery witness.</returns>
    [Fact]
    public async Task StalledBrokerDeliveryKeepsCustomerUnreadyUntilRecovery_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct).ConfigureAwait(true);
        var customer = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var workload = await harness.LicensingWorkloadTokenAsync(ct).ConfigureAwait(true);
        var tenant = keycloak.TenantOneId;
        using var http = harness.Http();
        var checkout = await OrdersFlow.ActivateAsync(harness, http, http, keycloak.CustomerA, customer, staff, "shared", [], ct).ConfigureAwait(true);
        var generation = await OrdersFlow.DesiredRevisionAsync(harness, checkout.OrderId, ct).ConfigureAwait(true);
        (await OrdersFlow.CheckEntitlementAsync(harness, workload, tenant, checkout.OrderId, checkout.SubscriptionId, generation, ct).ConfigureAwait(true)).ShouldBeTrue();

        await harness.Rabbit.StopAsync(ct).ConfigureAwait(true);
        try
        {
            _ = await OrdersFlow.RecordEvidenceAsync(harness, http, staff, tenant, checkout.OrderId, checkout.SubscriptionId, "shared", "replacement-during-outage", ct).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => (await OrdersFlow.AdminOrderAsync(http, staff, tenant, checkout.OrderId, probe).ConfigureAwait(false))["fulfillment"]!["status"]!
                    .GetValue<string>().Equals("ready", StringComparison.Ordinal),
                TimeSpan.FromMinutes(2),
                "The real placement probe did not commit its result while RabbitMQ was stopped.",
                ct).ConfigureAwait(true);
            var pending = await OrdersFlow.CustomerOrderAsync(http, customer, checkout.OrderId, ct).ConfigureAwait(true);
            pending["status"]!.GetValue<string>().ShouldBe("pendingReadiness");
            pending["license"].ShouldBeNull();
            (await OrdersFlow.CheckEntitlementAsync(harness, workload, tenant, checkout.OrderId, checkout.SubscriptionId, generation, ct).ConfigureAwait(true)).ShouldBeFalse();
            (await Db.ScalarAsync(
                harness.Postgres.Orders.ConnectionString,
                "SELECT count(*) FROM orders_messaging.wolverine_outgoing_envelopes WHERE message_type LIKE '%LicenseDesiredEvent%'",
                ct).ConfigureAwait(true)).ShouldBeGreaterThan(0);
        }
        finally
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await harness.Rabbit.StartAsync(recovery.Token).ConfigureAwait(true);
        }

        await harness.RestartOrdersAsync(ct).ConfigureAwait(true);
        var outcome = await OrdersLicenseDelivery.ActivateAsync(harness, checkout, tenant, generation, ct).ConfigureAwait(true);
        outcome.DesiredRevision.ShouldBeGreaterThan(generation);
        customer = await harness.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var active = await OrdersFlow.WaitActiveAsync(harness, http, http, customer, staff, tenant, checkout.OrderId, ct).ConfigureAwait(true);
        _ = active["license"].ShouldNotBeNull();
        await AssertReplaysAsync(harness, checkout, outcome, generation, ct).ConfigureAwait(true);
    }

    private static async Task AssertReplaysAsync(OrdersHarness harness, Checkout checkout, LicenseStateEvent outcome, uint generation, CancellationToken ct)
    {
        var snapshot = await LicenseOutcomeAsync(harness, checkout.OrderId, ct).ConfigureAwait(false);
        snapshot.ShouldNotBeNullOrWhiteSpace();
        var incomplete = outcome with { State = CommerceMessaging.InactiveState, LicenseRevision = null, KeyId = null, ExpiresAt = null };
        var missing = Guid.NewGuid();
        foreach (var replay in new[]
        {
            incomplete with { MessageId = Guid.NewGuid(), OrderId = missing },
            incomplete with { MessageId = Guid.NewGuid(), SubscriptionId = Guid.NewGuid() },
            incomplete with { MessageId = Guid.NewGuid(), DesiredRevision = generation, Revision = generation },
            outcome,
        })
        {
            await OrdersLicenseDelivery.PublishAsync(harness, replay, ct).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    harness.Postgres.Orders.ConnectionString,
                    "SELECT count(*) FROM orders_messaging.wolverine_incoming_envelopes WHERE id = $1 AND status = 'Handled'",
                    probe,
                    replay.MessageId).ConfigureAwait(false) == 1,
                TimeSpan.FromSeconds(30),
                "The replayed broker envelope did not reach the durable inbox.",
                ct).ConfigureAwait(true);
            (await LicenseOutcomeAsync(harness, checkout.OrderId, ct).ConfigureAwait(true)).ShouldBe(snapshot);
        }

        (await LicenseOutcomeAsync(harness, missing, ct).ConfigureAwait(true)).ShouldBeNull();
    }

    private static Task<string?> LicenseOutcomeAsync(OrdersHarness harness, Guid orderId, CancellationToken ct) => Db.TextAsync(
        harness.Postgres.Orders.ConnectionString,
        """SELECT jsonb_build_array("SubscriptionId", "DesiredRevision", "AppliedDesiredRevision", "LicenseState", "LicenseRevision", "LicenseKeyId", "LicenseExpiresAt")::text FROM orders."Orders" WHERE "Id" = $1""",
        ct,
        orderId);
}
