using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SharedKernel.Core.Database;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ApplyPaymentSnapshot.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckoutWork.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Xunit;

#pragma warning disable CA1707 // The suffix identifies the owning service in the extraction inventory.

namespace Orders.IntegrationTests;

/// <summary>Durable checkout, replay, reordering and generation fences over real infrastructure.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <param name="databases">Migrated databases cloned for each checkout.</param>
public sealed class DurableCheckoutTests(CommerceKeycloakFixture keycloak, OrdersDatabaseFixture databases) : IClassFixture<OrdersDatabaseFixture>
{
    /// <summary>One intent survives concurrency, restart and basket replacement.</summary>
    /// <returns>The durability assertion task.</returns>
    [Fact]
    public async Task ConcurrentRestartAndBasketReplacementKeepOneIntent_Orders()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var basket = await OrdersFlow.PutBasketAsync(
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var body = new JsonObject { ["basketRevision"] = basket.Revision };
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") };

        var orderId = await CreateConcurrentIntentAsync(customer, token, body, headers, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.CreateCount(orderId) == 1),
            TimeSpan.FromSeconds(20),
            "Concurrent identical intents created more than one provider session.",
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "TenantId" = $1 AND "SubjectId" = $2""",
            cancellationToken,
            keycloak.CustomerA.TenantId.ToString("D"),
            keycloak.CustomerA.SubjectId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders.\"IdempotencyReceipts\" WHERE \"OrderId\" = $1",
            cancellationToken,
            orderId).ConfigureAwait(true)).ShouldBe(1);

        await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
        var replay = await customer.PostAsync("/v1/commerce/orders", token, body, cancellationToken, headers).ConfigureAwait(true);
        replay.Status.ShouldBe(HttpStatusCode.Created, replay.Body);
        Guid.Parse(replay.Json()["order"]!["orderId"]!.GetValue<string>()).ShouldBe(orderId);
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);

        await AssertIdempotencyConflictsAsync(customer, token, body, headers, basket.Revision + 1, cancellationToken).ConfigureAwait(true);
        await AssertEmptyBasketRejectsOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Reordered and duplicated provider notifications cannot regress a paid period.</summary>
    /// <returns>The reordering assertion task.</returns>
    [Fact]
    public async Task PaidAndUnpaidNotificationsNeverRegressCurrentState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_reorder_paid_" + checkout.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var paidThrough = await Db.TimestampAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);

        stack.Stripe.MarkUnpaid(checkout.OrderId);
        var unpaidEvent = "evt_reorder_unpaid_" + checkout.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(stack, unpaidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, unpaidEvent, cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaymentStatus\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(2);
        (await Db.TimestampAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(paidThrough);

        var replay = stack.Stripe.WebhookPayload(paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session");
        await SendSignedWebhookAsync(stack, replay, cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT count(*) FROM orders.\"ProviderEventReceipts\" WHERE \"EventId\" = $1",
            cancellationToken,
            paidEvent).ConfigureAwait(true)).ShouldBe(1);
    }

#pragma warning disable MA0051 // Paid-proof scenarios read as one ordered provider sequence.

    /// <summary>Unpaid, rejected and unready orders never receive a license.</summary>
    /// <returns>The negative-gate assertion task.</returns>
    [Fact]
    public async Task UnpaidRejectedAndUnreadyOrdersNeverActivate_Orders()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var staffToken = await stack.AdminTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        using var admin = stack.Http();

        var unpaidToken = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        var unpaid = await OrdersFlow.CreatePayableOrderAsync(stack, customer, unpaidToken, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        var unpaidEvent = "evt_unpaid_negative_" + unpaid.OrderId.ToString("N");
        var paidClaim = stack.Stripe.PaidCheckoutSessionWebhookPayload(unpaidEvent, "checkout.session.completed", unpaid.OrderId);
        await SendSignedWebhookAsync(stack, paidClaim, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, unpaidEvent, cancellationToken).ConfigureAwait(true);
        const string paymentStatusSql = """SELECT "PaymentStatus" FROM orders."Orders" WHERE "Id" = $1""";
        const string paidThroughSql = """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""";
        var connection = stack.Postgres.Orders.ConnectionString;
        (await Db.ScalarAsync(connection, paymentStatusSql, cancellationToken, unpaid.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.TimestampAsync(connection, paidThroughSql, cancellationToken, unpaid.OrderId).ConfigureAwait(true)).ShouldBeNull();
        await AssertNoLicenseAsync(stack, customer, admin, keycloak.StaffFull, unpaidToken, staffToken, keycloak.CustomerA.TenantId, unpaid.OrderId, "pendingPayment", cancellationToken).ConfigureAwait(true);

        stack.Stripe.MarkPaid(unpaid.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_authoritative_paid_" + unpaid.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(stack, paidEvent, "checkout.session.completed", unpaid.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(stack, unpaid.OrderId, cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(connection, paymentStatusSql, cancellationToken, unpaid.OrderId).ConfigureAwait(true)).ShouldBe(2);
        _ = (await Db.TimestampAsync(connection, paidThroughSql, cancellationToken, unpaid.OrderId).ConfigureAwait(true)).ShouldNotBeNull();
        await AssertNoLicenseAsync(stack, customer, admin, keycloak.StaffFull, unpaidToken, staffToken, keycloak.CustomerA.TenantId, unpaid.OrderId, "pendingApproval", cancellationToken).ConfigureAwait(true);

        var rejectedToken = await stack.CustomerTokenAsync(keycloak.CustomerB, cancellationToken).ConfigureAwait(true);
        var rejected = await OrdersFlow.CreatePayableOrderAsync(stack, customer, rejectedToken, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(rejected.OrderId, stack.Stripe.Now.AddMonths(1));
        var rejectedEvent = "evt_rejected_" + rejected.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(stack, rejectedEvent, "checkout.session.completed", rejected.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, rejectedEvent, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(stack, rejected.OrderId, cancellationToken).ConfigureAwait(true);
        var adminOrder = await OrdersFlow.AdminOrderAsync(admin, staffToken, keycloak.CustomerB.TenantId, rejected.OrderId, cancellationToken).ConfigureAwait(true);
        var decision = await OrdersFlow.AdminDecisionAsync(
            admin,
            staffToken,
            keycloak.CustomerB.TenantId,
            rejected.OrderId,
            "reject",
            "fixture-rejected",
            adminOrder["revision"]!.GetValue<uint>(),
            cancellationToken).ConfigureAwait(true);
        decision.Status.ShouldBe(HttpStatusCode.OK, decision.Body);
        await AssertNoLicenseAsync(stack, customer, admin, keycloak.StaffFull, rejectedToken, staffToken, keycloak.CustomerB.TenantId, rejected.OrderId, "rejected", cancellationToken).ConfigureAwait(true);

        var unreadyToken = await stack.CustomerTokenAsync(keycloak.CustomerC, cancellationToken).ConfigureAwait(true);
        var unready = await OrdersFlow.CreatePayableOrderAsync(stack, customer, unreadyToken, CommerceTestConfiguration.SharedOfferId, [], cancellationToken).ConfigureAwait(true);
        stack.Stripe.MarkPaid(unready.OrderId, stack.Stripe.Now.AddMonths(1));
        var unreadyEvent = "evt_unready_" + unready.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(stack, unreadyEvent, "checkout.session.completed", unready.OrderId, "checkout.session", cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, unreadyEvent, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(stack, unready.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await OrdersFlow.ApproveAsync(stack, admin, staffToken, keycloak.CustomerC.TenantId, unready.OrderId, "fixture-unready", cancellationToken).ConfigureAwait(true);
        await AssertNoLicenseAsync(stack, customer, admin, keycloak.StaffFull, unreadyToken, staffToken, keycloak.CustomerC.TenantId, unready.OrderId, "pendingReadiness", cancellationToken).ConfigureAwait(true);
    }

    /// <summary>An expired bound checkout URL is withheld without replacing or recreating the order.</summary>
    /// <returns>The expired-URL assertion task.</returns>
    [Fact]
    public async Task ExpiredBoundCheckoutUrlIsWithheldWithoutSecondCreate_Orders()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = checkout.IdempotencyKey };
        var body = new JsonObject { ["basketRevision"] = checkout.BasketRevision };

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NOT NULL AND "CheckoutExpiresAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "The binding did not persist the provider session expiry.",
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        _ = await ExecuteAsync(
            stack,
            """WITH shifted AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = now() + interval '2 hours' WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM shifted""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        var usable = await customer.PostAsync("/v1/commerce/orders", token, body, cancellationToken, headers).ConfigureAwait(true);
        usable.Status.ShouldBe(HttpStatusCode.Created, usable.Body);
        Guid.Parse(usable.Json()["order"]!["orderId"]!.GetValue<string>()).ShouldBe(checkout.OrderId);
        _ = usable.Json()["checkoutUrl"].ShouldNotBeNull();

        _ = await ExecuteAsync(
            stack,
            """WITH shifted AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = now() - interval '1 hour' WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM shifted""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        var expired = await customer.PostAsync("/v1/commerce/orders", token, body, cancellationToken, headers).ConfigureAwait(true);
        expired.Status.ShouldBe(HttpStatusCode.Created, expired.Body);
        Guid.Parse(expired.Json()["order"]!["orderId"]!.GetValue<string>()).ShouldBe(checkout.OrderId);
        expired.Json()["checkoutUrl"].ShouldBeNull();
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    /// <summary>A stale clear and competing initial or subsequent writes never overwrite the winning basket.</summary>
    /// <returns>The basket conflict assertion task.</returns>
    [Fact]
    public async Task BasketConflictsPreserveTheWinningRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, ct, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, ct).ConfigureAwait(true);
        using var customer = stack.Http();
        const string path = "/v1/commerce/basket";
        var staleClear = await customer.PutAsync(
            path,
            token,
            new JsonObject { ["expectedRevision"] = 1, ["selection"] = null },
            ct).ConfigureAwait(true);
        OrdersFlow.AssertMutationProblem(staleClear, HttpStatusCode.Conflict, "stale_revision");

        var connectionString = stack.Postgres.Orders.ConnectionString;
        var inserted = await AssertRaceAsync(0).ConfigureAwait(true);
        var updated = await AssertRaceAsync(1).ConfigureAwait(true);
        updated.ShouldBe(inserted);

        var stale = await customer.PutAsync(path, token, OrdersFlow.BasketWrite(1, CommerceTestConfiguration.SharedOfferId), ct).ConfigureAwait(true);
        OrdersFlow.AssertMutationProblem(stale, HttpStatusCode.Conflict, "stale_revision");

        async Task<Guid> AssertRaceAsync(uint revision)
        {
            Task<ApiResponse> WriteAsync(string offerId)
            {
                return customer.PutAsync(path, token, OrdersFlow.BasketWrite(revision, offerId), ct);
            }

            var results = await OrdersFlow.RaceBasketWritesAsync(connectionString, revision == 0, WriteAsync, ct).ConfigureAwait(true);
            var winner = OrdersFlow.AssertBasketWinner(results, revision + 1);
            var current = await customer.GetAsync(path, token, ct).ConfigureAwait(true);
            current.Status.ShouldBe(HttpStatusCode.OK, current.Body);
            JsonNode.DeepEquals(current.Json(), winner).ShouldBeTrue();
            return await OrdersFlow.AssertCommittedBasketAsync(connectionString, keycloak.CustomerA, winner, ct).ConfigureAwait(true);
        }
    }

    /// <summary>A bound checkout verifies a paid provider session without any webhook delivery.</summary>
    /// <returns>The lost-delivery assertion task.</returns>
    [Fact]
    public async Task BoundCheckoutVerifiesPaidSessionWithoutWebhook()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;

        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.CreateCount(checkout.OrderId) == 1),
            TimeSpan.FromSeconds(30),
            "The provider checkout was not created.",
            cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "ProviderEventReceiptId" IS NULL AND "IsDeleted" = FALSE""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "Binding the checkout did not start durable payment verification.",
            cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "OrderId" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);

        stack.Stripe.MarkPaid(checkout.OrderId, DateTimeOffset.UtcNow.AddMonths(1));
        await OrdersFlow.WaitPaidAfterVerificationNudgeAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "IsDeleted" = FALSE""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 2""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(30),
            "The durable verification job did not settle and complete.",
            cancellationToken).ConfigureAwait(true);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "OrderId" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    /// <summary>An older observation committed after a newer one cannot regress payment state.</summary>
    /// <returns>The overlapping-observation assertion task.</returns>
    [Fact]
    public async Task OverlappingPaymentObservationsNeverRegressCommittedState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            probe => ProviderReconciliationLeaseTestHelpers.HasPendingRenewalAsync(dataSource, order.OrderId, probe),
            TimeSpan.FromSeconds(30),
            "The paid order did not persist its renewal job.",
            cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1""",
                probe,
                order.OrderId).ConfigureAwait(true) == 0,
            TimeSpan.FromSeconds(30),
            "The paid order still had an in-flight verification job.",
            cancellationToken).ConfigureAwait(true);
        var renewal = await ProviderReconciliationLeaseTestHelpers.ReadRenewalAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        await OrdersFlow.AssertNewerObservationWinsAsync(
            stack,
            dataSource,
            order.TenantId,
            order.OrderId,
            renewal.JobId,
            provider.SessionId,
            provider.SubscriptionId,
            DateTimeOffset.UtcNow,
            cancellationToken).ConfigureAwait(true);
    }

    /// <summary>A renewal job stays pending when funding is refunded while a renewal invoice remains open.</summary>
    /// <returns>The open-renewal reschedule assertion task.</returns>
    [Fact]
    public async Task RenewalJobReschedulesWhenFundingRefundLeavesOpenRenewal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await BoundedWait.UntilAsync(
            probe => ProviderReconciliationLeaseTestHelpers.HasPendingRenewalAsync(dataSource, order.OrderId, probe),
            TimeSpan.FromSeconds(30),
            "The paid order did not persist its renewal job.",
            cancellationToken).ConfigureAwait(true);
        var renewal = await ProviderReconciliationLeaseTestHelpers.ReadRenewalAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var periodEnd = stack.Stripe.State(order.OrderId).PeriodEnd;
        _ = periodEnd.ShouldNotBeNull();
        stack.Stripe.OpenLatestRenewal(
            order.OrderId,
            periodEnd.Value,
            periodEnd.Value.AddMonths(1),
            periodEnd.Value,
            periodEnd.Value.AddMonths(1));
        stack.Stripe.SetRefunded(order.OrderId, refunded: true);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var snapshot = await billing.ReconcileAsync(OrdersFlow.ToBillingOrder(facts), cancellationToken).ConfigureAwait(true);
        snapshot.Status.ShouldBe(BillingEvidenceStatus.Refunded);
        snapshot.HasOpenRenewal.ShouldBeTrue();
        var leaseToken = Guid.NewGuid();
        (await OrdersFlow.ForgeJobLeaseAsync(stack, renewal.JobId, leaseToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        const int retrySeconds = 300;
        var before = DateTimeOffset.UtcNow;
        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            order.TenantId,
            new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, renewal.JobId, leaseToken, snapshot) { RetrySeconds = retrySeconds },
            cancellationToken).ConfigureAwait(true);
        var after = DateTimeOffset.UtcNow;
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        var persistedDueAt = await Db.TimestampAsync(
            connectionString,
            """SELECT "DueAt" FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            renewal.JobId).ConfigureAwait(true);
        _ = persistedDueAt.ShouldNotBeNull();
        persistedDueAt.Value.ShouldBeGreaterThanOrEqualTo(before.AddSeconds(retrySeconds - 1));
        persistedDueAt.Value.ShouldBeLessThanOrEqualTo(after.AddSeconds(retrySeconds + 1));
        persistedDueAt.Value.ShouldBeLessThan(renewal.DueAt);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Id" = $1 AND "Status" = 1 AND "LeaseToken" IS NULL AND "LeaseUntil" IS NULL AND "CompletedAt" IS NULL AND "DueAt" > now()""",
            cancellationToken,
            renewal.JobId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.TimestampAsync(
            connectionString,
            """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true)).ShouldBeNull();
    }

    /// <summary>A stale observation reschedules its own job and leaves receipts actionable.</summary>
    /// <returns>The stale-settlement assertion task.</returns>
    [Fact]
    public async Task StalePaymentObservationLeavesVerificationJobAndReceiptsActionable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var verificationJobId = await OrdersFlow.EnsurePendingVerificationJobAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var receiptId = await OrdersFlow.InsertReceivedReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var token = Guid.NewGuid();
        (await OrdersFlow.ForgeJobLeaseAsync(stack, verificationJobId, token, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var observed = await Db.TimestampAsync(
            connectionString,
            """SELECT "PaymentObservedAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        _ = observed.ShouldNotBeNull();
        var before = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        var stale = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            provider.SessionId,
            provider.SubscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: facts.PaidThrough,
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: observed.Value.AddSeconds(-1),
            FailureCode: null);

        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            order.TenantId,
            new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, verificationJobId, token, stale)
            {
                ReceiptIds = [receiptId],
                RetrySeconds = 300,
            },
            cancellationToken).ConfigureAwait(true);
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(before);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT "Status" FROM orders."ProviderEventReceipts" WHERE "Id" = $1""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe((long)ProviderReceiptStatus.Received);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "ProcessedAt" IS NULL AND "LastErrorCategory" IS NULL""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT "Status" FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            verificationJobId).ConfigureAwait(true)).ShouldBe((long)ReconciliationStatus.Pending);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Id" = $1 AND "LeaseToken" IS NULL AND "CompletedAt" IS NULL AND "DueAt" > now()""",
            cancellationToken,
            verificationJobId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A fence-required command cannot settle a superseded payment attempt.</summary>
    /// <returns>The superseded-fence assertion task.</returns>
    [Fact]
    public async Task FenceRequiredCommandRejectsSupersededPaymentFence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var jobId = await OrdersFlow.EnsurePendingVerificationJobAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var receiptId = await OrdersFlow.InsertReceivedReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var leaseToken = Guid.NewGuid();
        (await OrdersFlow.ForgeJobLeaseAsync(stack, jobId, leaseToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var observed = await Db.TimestampAsync(
            connectionString,
            """SELECT "PaymentObservedAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        _ = observed.ShouldNotBeNull();
        var before = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await ExecuteAsync(
            stack,
            """WITH advanced AS (UPDATE orders."Orders" SET "PaymentFenceVersion" = "PaymentFenceVersion" + 1 WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM advanced""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        var superseding = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            provider.SessionId,
            provider.SubscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: observed.Value.AddMonths(1),
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: observed.Value.AddMinutes(1),
            FailureCode: null);
        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            order.TenantId,
            new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, jobId, leaseToken, superseding)
            {
                ReceiptIds = [receiptId],
                RetrySeconds = 300,
                RequirePaymentFence = true,
                ExpectedPaymentObservedAt = observed,
                ExpectedPaymentFenceVersion = facts.PaymentFenceVersion,
            },
            cancellationToken).ConfigureAwait(true);
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(before);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "Status" = 1 AND "ProcessedAt" IS NULL""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "Id" = $1 AND "Status" = 1 AND "LeaseToken" IS NULL AND "DueAt" > now()""",
            cancellationToken,
            jobId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A claimed snapshot for another account, mode or account-less evidence never mutates payment state.</summary>
    /// <returns>The account-and-mode binding assertion task.</returns>
    [Fact]
    public async Task MismatchedProviderAccountOrModeNeverMutatesPaymentState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var order = await ProviderReconciliationLeaseTestHelpers.SettleOrderAsync(keycloak, stack, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AwaitNoPendingVerificationAsync(stack, order.OrderId, cancellationToken).ConfigureAwait(true);
        var jobId = await OrdersFlow.EnsurePendingVerificationJobAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var receiptId = await OrdersFlow.InsertReceivedReceiptAsync(stack, order.TenantId, order.OrderId, cancellationToken).ConfigureAwait(true);
        var leaseToken = Guid.NewGuid();
        (await OrdersFlow.ForgeJobLeaseAsync(stack, jobId, leaseToken, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        var observed = await Db.TimestampAsync(
            connectionString,
            """SELECT "PaymentObservedAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true);
        _ = observed.ShouldNotBeNull();
        var before = await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true);
        var provider = stack.Stripe.State(order.OrderId);
        var valid = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            provider.SessionId,
            provider.SubscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: observed.Value.AddMonths(2),
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: observed.Value.AddMinutes(1),
            FailureCode: null);

        foreach (var rejected in new[]
                 {
                     valid with { AccountId = "acct_other_fixture" },
                     valid with { AccountId = null },
                     valid with { Mode = BillingProviderMode.Live },
                 })
        {
            var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
                stack,
                order.TenantId,
                new ApplyPaymentSnapshotCommand(order.TenantId, order.OrderId, jobId, leaseToken, rejected) { RetrySeconds = 300 },
                cancellationToken).ConfigureAwait(true);
            applied.IsError.ShouldBeFalse();
            applied.Value.ShouldBeFalse();
            (await ProviderReconciliationLeaseTestHelpers.OrderSnapshotAsync(dataSource, order.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(before);
        }

        (await Db.TextAsync(
            connectionString,
            """SELECT "ProviderAccountId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            order.OrderId).ConfigureAwait(true)).ShouldBe(StripeProviderFixture.AccountId);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ProviderEventReceipts" WHERE "Id" = $1 AND "Status" = 1 AND "ProcessedAt" IS NULL""",
            cancellationToken,
            receiptId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>An upgraded legacy binding without expiry is backfilled once and refreshed in place.</summary>
    /// <returns>The upgrade replay assertion task.</returns>
    [Fact]
    public async Task LegacyBoundSessionsWithoutExpiryRefreshAfterMigrationBackfill()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var retained = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var replaced = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var retainedSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, retained.OrderId, cancellationToken).ConfigureAwait(true);
        var replacedSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, replaced.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AwaitStoredCheckoutExpiryAsync(stack, retained.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AwaitStoredCheckoutExpiryAsync(stack, replaced.OrderId, cancellationToken).ConfigureAwait(true);
        var retainedUrl = await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true);
        retainedUrl.ShouldNotBeNullOrWhiteSpace();
        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        var staleUrl = "https://checkout.stripe.test/c/pay/legacy-" + replaced.OrderId.ToString("N");
        (await ExecuteAsync(
            stack,
            """WITH legacy AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = NULL WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM legacy""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """WITH legacy AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = NULL, "CheckoutUrl" = $2 WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM legacy""",
            cancellationToken,
            replaced.OrderId,
            staleUrl).ConfigureAwait(true)).ShouldBe(1);

        // The retained order keeps a pending checkout job so the backfill must dedupe.
        (await ExecuteAsync(
            stack,
            """WITH requeued AS (UPDATE orders."ReconciliationJobs" SET "Status" = 1, "DueAt" = now() + interval '1 hour', "LeaseToken" = NULL, "LeaseUntil" = NULL, "CompletedAt" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM requeued""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(1);

        // The replaced order has no pending checkout job, so the backfill must insert one.
        _ = await ExecuteAsync(
            stack,
            """WITH cleared AS (DELETE FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 RETURNING 1) SELECT count(*) FROM cleared""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true);

        // Replay the migration against the populated database that predates it.
        (await ExecuteAsync(
            stack,
            """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
            cancellationToken,
            "20261201000000_BackfillBoundCheckoutReconciliation").ConfigureAwait(true)).ShouldBe(1);
        await OrdersFlow.MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true)).ShouldBe(1);

        _ = await ExecuteAsync(
            stack,
            """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" IN ($1, $2) AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
            cancellationToken,
            retained.OrderId,
            replaced.OrderId).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" IN ($1, $2) AND "CheckoutExpiresAt" IS NOT NULL""",
                probe,
                retained.OrderId,
                replaced.OrderId).ConfigureAwait(true) == 2,
            TimeSpan.FromSeconds(90),
            "The legacy bound sessions were not refreshed with a provider expiry.",
            cancellationToken).ConfigureAwait(true);

        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(retainedUrl);
        var refreshedUrl = await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true);
        refreshedUrl.ShouldBe("https://checkout.stripe.test/c/pay/" + replacedSession);
        refreshedUrl.ShouldNotBe(staleUrl, StringComparer.Ordinal);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            retained.OrderId).ConfigureAwait(true)).ShouldBe(retainedSession);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            replaced.OrderId).ConfigureAwait(true)).ShouldBe(replacedSession);
        stack.Stripe.CreateCount(retained.OrderId).ShouldBe(1);
        stack.Stripe.CreateCount(replaced.OrderId).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" IN ($1, $2) AND "Kind" = 1 AND "Status" = 1""",
            cancellationToken,
            retained.OrderId,
            replaced.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    /// <summary>An expired legacy binding is refreshed to a clear, non-payable URL.</summary>
    /// <returns>The expired-binding assertion task.</returns>
    [Fact]
    public async Task ExpiredLegacyBoundSessionClearsStaleUrlAfterBackfill()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AwaitStoredCheckoutExpiryAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSessionExpired(checkout.OrderId);
        var staleUrl = "https://checkout.stripe.test/c/pay/expired-" + checkout.OrderId.ToString("N");
        (await ExecuteAsync(
            stack,
            """WITH legacy AS (UPDATE orders."Orders" SET "CheckoutExpiresAt" = NULL, "CheckoutUrl" = $2 WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM legacy""",
            cancellationToken,
            checkout.OrderId,
            staleUrl).ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """WITH cleared AS (DELETE FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 RETURNING 1) SELECT count(*) FROM cleared""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

        // Replay the migration against the populated database that predates it.
        (await ExecuteAsync(
            stack,
            """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
            cancellationToken,
            "20261201000000_BackfillBoundCheckoutReconciliation").ConfigureAwait(true)).ShouldBe(1);
        await OrdersFlow.MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The expired legacy binding was not refreshed by the backfilled checkout job.",
            cancellationToken).ConfigureAwait(true);

        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TimestampAsync(
            connectionString,
            """SELECT "CheckoutExpiresAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        // Refresh the same expired binding after its stale checkout details have already been cleared.
        (await ExecuteAsync(
            stack,
            """WITH requeued AS (UPDATE orders."ReconciliationJobs" SET "Status" = 1, "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL, "CompletedAt" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM requeued""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The requeued checkout job did not complete the unchanged expired binding refresh.",
            cancellationToken).ConfigureAwait(true);

        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutUrl" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TimestampAsync(
            connectionString,
            """SELECT "CheckoutExpiresAt" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A partial filtered list still finds the verified candidate in the first chunk; a restart resumes the persisted cursor and candidate before binding once.</summary>
    /// <returns>The resumable-scan assertion task.</returns>
    [Fact]
    public async Task InconclusiveCheckoutRecoveryResumesAcrossRestartAndBindsOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // The partial filtered list forces the scan. The real session is the
        // newest window entry, so the first page verifies it while twelve hundred
        // older noise sessions keep the ten-page chunk from finishing the window.
        try
        {
            var targetCreated = DateTimeOffset.UtcNow;
            stack.Stripe.SetSessionCreated(checkout.OrderId, targetCreated);
            _ = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 1200, targetCreated.AddMinutes(-30));
            await OrdersFlow.ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            await BoundedWait.UntilAsync(
            async probe => await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                probe,
                checkout.OrderId).ConfigureAwait(true) is not null,
            TimeSpan.FromSeconds(120),
            "The first recovery chunk did not persist its resumable cursor.",
            cancellationToken).ConfigureAwait(true);

            // The verified candidate and its known subscription survive the
            // interrupted chunk even though the filtered list stayed partial.
            var persistedCursor = await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            persistedCursor.ShouldNotBeNullOrWhiteSpace();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(subscriptionId);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 AND "LeaseToken" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionScanCursors()
                .Contains(persistedCursor["window:".Length..], StringComparer.Ordinal)
                .ShouldBeFalse();

            // Hiding search and completing the filtered list leaves lookup-only
            // scan recovery as the only path into the bound session.
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await ExecuteAsync(
                stack,
                """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => string.Equals(
                    await Db.TextAsync(
                        connectionString,
                        """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                        probe,
                        checkout.OrderId).ConfigureAwait(true),
                    boundSession,
                    StringComparison.Ordinal),
                TimeSpan.FromSeconds(120),
                "The restarted worker did not resume the fixed-window scan and bind the candidate.",
                cancellationToken).ConfigureAwait(true);

            // The restarted attempt requested the persisted cursor, and the
            // candidate was outside the remaining noise pages, so binding proves
            // the persisted candidate was used rather than rediscovered.
            stack.Stripe.SessionScanCursors()
                .Contains(persistedCursor["window:".Length..], StringComparer.Ordinal)
                .ShouldBeTrue();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" = $2""",
                cancellationToken,
                checkout.OrderId,
                boundSession).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

            stack.Stripe.MarkPaid(checkout.OrderId, DateTimeOffset.UtcNow.AddMonths(1));
            await OrdersFlow.WaitPaidAfterVerificationNudgeAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A matching session older than the ten-page chunk leaves a cursor and binds once after restart resumes the scan.</summary>
    /// <returns>The scan-continuation assertion task.</returns>
    [Fact]
    public async Task CheckoutRecoveryResumesBeyondTenPageScanBudgetAcrossRestart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // The matching session is older than twelve hundred newer provider
        // sessions, so the ten-page chunk stops before reaching it. A fixed
        // window six hours back keeps unrelated scenarios out of the page order.
        var targetCreated = DateTimeOffset.UtcNow.AddHours(-6);
        stack.Stripe.SetSessionCreated(checkout.OrderId, targetCreated);
        var noise = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 1200, targetCreated.AddSeconds(1));
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-26), End: targetCreated.AddMinutes(21));
        try
        {
            await OrdersFlow.ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) is not null,
                TimeSpan.FromSeconds(120),
                "The first recovery chunk did not persist its resumable cursor.",
                cancellationToken).ConfigureAwait(true);

            // The chunk exhausted its ten pages without the matching session:
            // the last serviceable page leaves the older noise cursor, no
            // candidate and no bound checkout behind.
            var persistedCursor = await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            persistedCursor.ShouldBe("window:" + noise[200]);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(subscriptionId);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

            // Completing the filtered list and hiding search leaves the
            // restarted fixed-window scan as the only path into the session.
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await ExecuteAsync(
                stack,
                """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => string.Equals(
                    await Db.TextAsync(
                        connectionString,
                        """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                        probe,
                        checkout.OrderId).ConfigureAwait(true),
                    boundSession,
                    StringComparison.Ordinal),
                TimeSpan.FromSeconds(120),
                "The restarted worker did not resume the scan and bind the original session.",
                cancellationToken).ConfigureAwait(true);

            // The restarted attempt requested the persisted cursor and reached
            // the session beyond the budget without another provider create.
            _ = persistedCursor.ShouldNotBeNull();
            stack.Stripe.SessionScanCursors()
                .Contains(persistedCursor["window:".Length..], StringComparer.Ordinal)
                .ShouldBeTrue();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" = $2""",
                cancellationToken,
                checkout.OrderId,
                boundSession).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A partial filtered session list never binds its visible session and becomes actionable once the list settles.</summary>
    /// <returns>The incomplete-filtered-list assertion task.</returns>
    [Fact]
    public async Task IncompleteFilteredSessionListKeepsRecoveryIncompleteAndActionable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // A fixed window owned only by this order keeps the verifying scan
        // independent of sessions left by other integration tests. The real
        // session is older than more filtered pages than one bounded claim
        // consumes, so the checkpoint must resume the provider pages rather
        // than a manually toggled partial flag.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-10);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        _ = stack.Stripe.SeedSubscriptionSessionPageNoise(checkout.OrderId, 120, windowStart.AddMinutes(10));
        var recovery = new CheckoutRecoveryState(
            windowStart,
            windowStart.AddHours(2),
            Cursor: null,
            CandidateSessionId: null,
            CandidateSubscriptionId: null);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(
            keycloak.CustomerA.TenantId.ToString("D"),
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = OrdersFlow.ToBillingOrder(facts) with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = subscriptionId,
            CheckoutRecovery = recovery,
        };

        try
        {
            var incomplete = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            incomplete.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
            incomplete.FailureCode.ShouldBe(BillingFailureCodes.CheckoutRecoveryIncomplete);
            incomplete.ProviderSessionId.ShouldBeNull();
            _ = incomplete.Recovery.ShouldNotBeNull();
            incomplete.Recovery.Cursor.ShouldNotBeNull().ShouldStartWith("filtered:");
            incomplete.Recovery.CandidateSessionId.ShouldBeNull();
            incomplete.Recovery.CandidateSubscriptionId.ShouldBe(subscriptionId);

            // The same checkpoint resumes the actual provider page cursor and
            // completes without a manual state change.
            var filteredCursor = incomplete.Recovery.Cursor["filtered:".Length..];
            var recovered = await billing.RecoverAsync(
                billingOrder with { CheckoutRecovery = incomplete.Recovery },
                cancellationToken).ConfigureAwait(true);
            recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
            recovered.ProviderSessionId.ShouldBe(boundSession);
            recovered.FailureCode.ShouldBeNull();
            stack.Stripe.FilteredSessionScanCursors().ShouldContain(filteredCursor, StringComparer.Ordinal);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>Search and filtered discovery both resume their real provider pages across worker restarts.</summary>
    /// <returns>The persisted discovery checkpoint assertion task.</returns>
    [Fact]
    public async Task SearchAndFilteredDiscoveryResumePersistedProviderPagesAcrossRestart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var subscriptionId = stack.Stripe.State(checkout.OrderId).SubscriptionId;

        // The real subscription is behind more search pages than one bounded
        // claim consumes, and the real session is behind more filtered pages
        // than the remaining discovery budget. Both checkpoints must come from
        // provider page cursors derived from actual response data.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-12);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        _ = stack.Stripe.SeedSubscriptionSearchNoise(checkout.OrderId, 120);
        _ = stack.Stripe.SeedSubscriptionSessionPageNoise(checkout.OrderId, 120, windowStart.AddMinutes(10));
        var window = (Start: windowStart.AddHours(-24), End: windowStart.AddHours(2));
        try
        {
            await OrdersFlow.ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window).ConfigureAwait(true);
            var searchCursor = await OrdersFlow.WaitForRecoveryCursorAsync(
                stack,
                checkout.OrderId,
                "search:",
                "The search discovery did not persist a provider page cursor.",
                cancellationToken).ConfigureAwait(true);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();

            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            var filteredCursor = await OrdersFlow.WaitForRecoveryCursorAsync(
                stack,
                checkout.OrderId,
                "filtered:",
                "The filtered-session discovery did not persist a provider page cursor.",
                cancellationToken).ConfigureAwait(true);
            stack.Stripe.SubscriptionSearchPages().ShouldContain(searchCursor["search:".Length..], StringComparer.Ordinal);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(subscriptionId);

            await stack.RestartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await OrdersFlow.AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            stack.Stripe.FilteredSessionScanCursors().ShouldContain(filteredCursor["filtered:".Length..], StringComparer.Ordinal);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A stalled provider page stays bounded and resumes from the persisted cursor once the provider advances.</summary>
    /// <returns>The stalled-cursor assertion task.</returns>
    [Fact]
    public async Task StalledSessionScanCursorReturnsBoundedIncompleteAndResumes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);

        // The candidate is newer than 150 noise sessions in a window owned only
        // by this order, so exactly one hundred entries fill the first page and
        // the noise session at position one hundred becomes the stall cursor.
        // The window uses its own past offset so sessions parked by the
        // filtered-list case never change this page boundary.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-20);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        var noise = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 150, windowStart.AddSeconds(2));
        var cursorSessionId = noise[noise.Count - 99];
        stack.Stripe.StallSessionScanAfter(cursorSessionId);
        var recovery = new CheckoutRecoveryState(
            windowStart,
            windowStart.AddHours(2),
            Cursor: null,
            CandidateSessionId: null,
            CandidateSubscriptionId: null);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(
            keycloak.CustomerA.TenantId.ToString("D"),
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = OrdersFlow.ToBillingOrder(facts) with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            CheckoutRecovery = recovery,
        };

        try
        {
            var stalled = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            stalled.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
            stalled.FailureCode.ShouldBe(BillingFailureCodes.CheckoutRecoveryIncomplete);
            stalled.ProviderSessionId.ShouldBeNull();
            _ = stalled.Recovery.ShouldNotBeNull();
            stalled.Recovery.Cursor.ShouldBe("window:" + cursorSessionId);
            stalled.Recovery.CandidateSessionId.ShouldBe(boundSession);
            stack.Stripe.SessionScanStallCount(cursorSessionId).ShouldBe(1);

            // Releasing the stall makes the same cursor advance, and the
            // candidate persisted from the first page binds without a create.
            stack.Stripe.ClearSessionScanStall(cursorSessionId);
            var resumed = await billing.RecoverAsync(
                billingOrder with { CheckoutRecovery = stalled.Recovery },
                cancellationToken).ConfigureAwait(true);
            resumed.Status.ShouldBe(BillingCheckoutStatus.Created);
            resumed.ProviderSessionId.ShouldBe(boundSession);
            resumed.FailureCode.ShouldBeNull();
            stack.Stripe.SessionScanStallCount(cursorSessionId).ShouldBe(1);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSessionScanStall(cursorSessionId);
            stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId, hidden: false);
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>A stored provider session outside the durable attempt window is never refreshed as this binding.</summary>
    /// <returns>The known-id window assertion task.</returns>
    [Fact]
    public async Task KnownProviderSessionOutsideAttemptWindowIsNotRefreshed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSessionCreated(checkout.OrderId, DateTimeOffset.UtcNow.AddDays(-30));

        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        var facts = await new OrderWorkStore(dataSource).LoadAsync(
            keycloak.CustomerA.TenantId.ToString("D"),
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = OrdersFlow.ToBillingOrder(facts);
        _ = billingOrder.CheckoutRecovery.ShouldNotBeNull();

        var result = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
        result.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
        result.FailureCode.ShouldBe(BillingFailureCodes.BindingMismatch);
        result.ProviderSessionId.ShouldBe(boundSession);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
    }

    /// <summary>After the create ambiguity window the worker recovers by lookup and never creates again.</summary>
    /// <returns>The lookup-only recovery assertion task.</returns>
    [Fact]
    public async Task AmbiguousCheckoutRecoversBoundProviderSessionWithoutSecondCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SetSubscriptionSearchHidden(checkout.OrderId);
        await OrdersFlow.ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => string.Equals(
                await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true),
                boundSession,
                StringComparison.Ordinal),
            TimeSpan.FromSeconds(90),
            "The worker did not recover the bound provider session by metadata lookup.",
            cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AssertRecoveredCheckoutCompletesOnceAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>A lookup checkpoint produced after worker create selection is persisted and resumes the lookup.</summary>
    /// <returns>The persisted create-selection checkpoint assertion task.</returns>
    [Fact]
    public async Task CreateSelectionLookupCheckpointPersistsAndResumesWithoutCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;

        // The worker still selects the create path (its own 24h window has not
        // elapsed), but the adapter's first-attempt deadline and safety margin
        // have. The only valid provider action is a lookup whose search chunk
        // cannot finish in one claim, producing a resumable checkpoint.
        var window = (Start: now.AddHours(-24).AddMinutes(-56), End: now.AddHours(1));
        _ = stack.Stripe.SeedSubscriptionSearchNoise(checkout.OrderId, 120);
        try
        {
            await OrdersFlow.ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window)
                .ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) is { } cursor &&
                    cursor.StartsWith("search:", StringComparison.Ordinal),
                TimeSpan.FromSeconds(120),
                "The create-selection lookup did not persist its provider search checkpoint.",
                cancellationToken).ConfigureAwait(true);
            var persistedCursor = await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            persistedCursor.ShouldNotBeNull().ShouldStartWith("search:");
            await OrdersFlow.WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.CheckoutRecoveryIncomplete,
                cancellationToken).ConfigureAwait(true);

            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoverySubscriptionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            await OrdersFlow.AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken)
                .ConfigureAwait(true);

            // The persisted provider cursor, not a fresh search, resumes the
            // lookup and binds the original session without a create send.
            var searchPagesBeforeResume = stack.Stripe.SubscriptionSearchPages().Count;
            _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await OrdersFlow.AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            stack.Stripe.SubscriptionSearchPages()
                .Skip(searchPagesBeforeResume)
                .ShouldContain(persistedCursor["search:".Length..], StringComparer.Ordinal);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBeNull();
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>An effective-account mismatch keeps lookup recovery retryable and resumes after account correction.</summary>
    /// <returns>The configuration-drift recovery assertion task.</returns>
    [Fact]
    public async Task EffectiveAccountMismatchKeepsLookupJobRetryableAndRecoversWithoutCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var window = (Start: now.AddHours(-27), End: now.AddHours(1));

        stack.Stripe.SetEffectiveAccountId("acct_other_fixture");
        try
        {
            await OrdersFlow.ExpireCheckoutAndRequeueCreateAsync(stack, checkout.OrderId, cancellationToken, window)
                .ConfigureAwait(true);
            await OrdersFlow.WaitForCheckoutJobAsync(
                stack,
                checkout.OrderId,
                (int)ReconciliationStatus.Pending,
                BillingFailureCodes.ProviderAccountMismatch,
                cancellationToken).ConfigureAwait(true);
            await OrdersFlow.AssertCheckoutUnboundWithoutSecondCreateAsync(stack, checkout.OrderId, cancellationToken)
                .ConfigureAwait(true);

            // Configuration drift never abandons the job; correcting the account
            // lets the same lookup recover the already-created session.
            stack.Stripe.SetEffectiveAccountId(StripeProviderFixture.AccountId);
            _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await OrdersFlow.AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.SetEffectiveAccountId(StripeProviderFixture.AccountId);
        }
    }

    /// <summary>A server subscription mismatch clears every recovery position so a fresh scan cannot trust stale evidence.</summary>
    /// <returns>The cleared-conflict assertion task.</returns>
    [Fact]
    public async Task AttemptWindowSubscriptionMismatchClearsRecoveryAndFreshScanAdoptsSession()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        // The saved candidate subscription is stale. Resuming after the older
        // noise session completes the window scan without re-seeing the
        // candidate, so the branch compares a fresh provider read against the
        // saved subscription value.
        var windowStart = DateTimeOffset.UtcNow.AddDays(-5);
        stack.Stripe.SetSessionCreated(checkout.OrderId, windowStart.AddMinutes(5));
        var noise = stack.Stripe.SeedSessionPageNoise(checkout.OrderId, 1, windowStart.AddMinutes(1));
        stack.Stripe.MarkPaid(checkout.OrderId, DateTimeOffset.UtcNow.AddMonths(1));
        var recovery = new CheckoutRecoveryState(
            windowStart,
            windowStart.AddHours(2),
            Cursor: "window:" + noise[0],
            CandidateSessionId: boundSession,
            CandidateSubscriptionId: "sub_stale_fixture");

        try
        {
            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            var scope = stack.Orders.Application.Services.CreateAsyncScope();
            await using var scopeLifetime = scope.ConfigureAwait(true);
            var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
            var facts = await new OrderWorkStore(dataSource).LoadAsync(
                keycloak.CustomerA.TenantId.ToString("D"),
                checkout.OrderId,
                cancellationToken).ConfigureAwait(true);
            _ = facts.ShouldNotBeNull();
            var billingOrder = OrdersFlow.ToBillingOrder(facts) with
            {
                CheckoutSessionId = null,
                ProviderSubscriptionId = null,
                CheckoutRecovery = recovery,
            };

            var conflict = await billing.RecoverAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            conflict.Status.ShouldBe(BillingCheckoutStatus.Unavailable);
            conflict.FailureCode.ShouldBe(BillingFailureCodes.CheckoutConflict);
            conflict.ProviderSessionId.ShouldBe(boundSession);
            _ = conflict.Recovery.ShouldNotBeNull();
            conflict.Recovery.Cursor.ShouldBeNull();
            conflict.Recovery.CandidateSessionId.ShouldBeNull();
            conflict.Recovery.CandidateSubscriptionId.ShouldBeNull();
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

            // With corrected provider data, the cleared checkpoint forces fresh
            // discovery, which adopts the same session without a create.
            stack.Stripe.MarkUnpaid(checkout.OrderId);
            var recovered = await billing.RecoverAsync(
                billingOrder with { CheckoutRecovery = conflict.Recovery },
                cancellationToken).ConfigureAwait(true);
            recovered.Status.ShouldBe(BillingCheckoutStatus.Created);
            recovered.ProviderSessionId.ShouldBe(boundSession);
            recovered.FailureCode.ShouldBeNull();
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        }
        finally
        {
            stack.Stripe.MarkUnpaid(checkout.OrderId);
            stack.Stripe.ClearSeededSessions(checkout.OrderId);
        }
    }

    /// <summary>An explicit provider veto survives the claim so later claims only look the create up.</summary>
    /// <returns>The forbidden-replay assertion task.</returns>
    [Fact]
    public async Task ProviderNoRetryGuidanceForbidsCreateOnLaterClaims()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        // The create is still inside its durable window: only the provider's
        // explicit veto forbids replaying it.
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 503, shouldRetry: false);
        await OrdersFlow.ExpireCheckoutAndRequeueCreateInsideWindowAsync(stack, checkout.OrderId, cancellationToken)
            .ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutCreateForbiddenAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The provider create-replay veto was not recorded durably.",
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        // The next claim must recover by lookup only: the marker stays set and
        // the original session is rebound without another POST.
        _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        var rebound = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        rebound.ShouldBe(boundSession);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutCreateForbiddenAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
    }

    /// <summary>A create that outlives its lease forces the next claim to resolve the send by lookup only.</summary>
    /// <returns>The expired-lease assertion task.</returns>
    [Fact]
    public async Task ExpiredCheckoutLeaseForcesLookupOnlyWithoutAnotherCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        // An uncleared checkout lease past its expiry is durable evidence that a
        // provider create may have escaped without its outcome being recorded.
        // Only lookup may resolve it; the create window is still open otherwise.
        _ = await ExecuteAsync(
            stack,
            string.Join(
                '\n',
                "WITH reset AS (",
                "    UPDATE orders.\"Orders\"",
                "    SET \"CheckoutProviderSessionId\" = NULL,",
                "        \"CheckoutUrl\" = NULL,",
                "        \"CheckoutExpiresAt\" = NULL,",
                "        \"CheckoutSessionBoundAt\" = NULL,",
                "        \"CheckoutRecoveryWindowStart\" = NULL,",
                "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                "        \"CheckoutRecoveryCursor\" = NULL,",
                "        \"CheckoutRecoverySessionId\" = NULL,",
                "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                "        \"CheckoutCreateAttempts\" = 1,",
                "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
                "        \"LastCheckoutAttemptAt\" = now() - interval '1 minute',",
                "        \"CheckoutCreateDeadline\" = now() + interval '23 hours',",
                "        \"CheckoutLookupOnlyAt\" = NULL,",
                "        \"CheckoutCreateForbiddenAt\" = NULL,",
                "        \"CheckoutLeaseToken\" = '00000000-0000-0000-0000-000000000001'::uuid,",
                "        \"CheckoutLeaseUntil\" = now() - interval '1 minute'",
                "    WHERE \"Id\" = $1",
                "    RETURNING 1",
                ")",
                "SELECT count(*) FROM reset"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        _ = await OrdersFlow.RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The expired checkout lease did not force lookup-only recovery.",
            cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutCreateForbiddenAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(0);
    }

    /// <summary>A create cutoff persisted under a shorter setting survives a restart with a longer one.</summary>
    /// <returns>The persisted-cutoff assertion task.</returns>
    [Fact]
    public async Task PersistedCreateDeadlineBlocksLongerAmbiguitySetting()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = (await Db.TimestampAsync(
            connectionString,
            """SELECT "CheckoutCreateDeadline" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldNotBeNull();

        // Model a cutoff fixed by a previous shorter setting. The live host runs
        // the default 24h window, which must not recompute and reopen it.
        _ = await ExecuteAsync(
            stack,
            string.Join(
                '\n',
                "WITH reset AS (",
                "    UPDATE orders.\"Orders\"",
                "    SET \"CheckoutProviderSessionId\" = NULL,",
                "        \"CheckoutUrl\" = NULL,",
                "        \"CheckoutExpiresAt\" = NULL,",
                "        \"CheckoutSessionBoundAt\" = NULL,",
                "        \"CheckoutRecoveryWindowStart\" = NULL,",
                "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                "        \"CheckoutRecoveryCursor\" = NULL,",
                "        \"CheckoutRecoverySessionId\" = NULL,",
                "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                "        \"CheckoutCreateAttempts\" = 1,",
                "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
                "        \"LastCheckoutAttemptAt\" = now() - interval '2 hours',",
                "        \"CheckoutCreateDeadline\" = now() - interval '1 minute',",
                "        \"CheckoutLookupOnlyAt\" = NULL,",
                "        \"CheckoutCreateForbiddenAt\" = NULL,",
                "        \"CheckoutLeaseToken\" = NULL,",
                "        \"CheckoutLeaseUntil\" = NULL",
                "    WHERE \"Id\" = $1",
                "    RETURNING 1",
                ")",
                "SELECT count(*) FROM reset"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true);
        _ = await OrdersFlow.RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1,
            TimeSpan.FromSeconds(90),
            "The persisted create cutoff did not force lookup-only recovery.",
            cancellationToken).ConfigureAwait(true);
        await OrdersFlow.AssertCheckoutBoundAsync(stack, checkout.OrderId, boundSession, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A cancellation before the create POST releases the expired lease so a later claim can create.</summary>
    /// <returns>The pre-dispatch assertion task.</returns>
    [Fact]
    public async Task PreDispatchLeaseExpiryReleasesUndispatchedCheckout()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        try
        {
            await OrdersFlow.RestartOrdersWithProviderWorkAsync(
                stack,
                leaseSeconds: 5,
                ambiguityHours: 24,
                cancellationToken).ConfigureAwait(true);
            await OrdersFlow.ResetToInnerWindowCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // The price verification account read passes; the create-verification
            // account read blocks until the five-second claim lease cancels it.
            // No checkout POST can be dispatched by the canceled attempt.
            stack.Stripe.PauseAccountReadAfter(skipCount: 1);
            _ = await OrdersFlow.RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await stack.Stripe.WaitForAccountPauseCanceledAsync(cancellationToken).ConfigureAwait(true);

            // Observe the counter at the abort instant: the worker is still
            // recording the failure under the current claim, so no later claim
            // can have dispatched its own create yet. A POST here would prove
            // the canceled attempt escaped before dispatch was supposed to occur.
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLeaseToken" IS NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The pre-dispatch cancellation did not release the expired checkout lease.",
                cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

            // No lookup-only marker means the released checkout may create on a
            // later claim; the replayed POST adopts the existing session.
            await BoundedWait.UntilAsync(
                _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 2),
                TimeSpan.FromSeconds(90),
                "The released checkout did not create on a later claim.",
                cancellationToken).ConfigureAwait(true);
            _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await OrdersFlow.RestartOrdersWithStandardWorkAsync(stack).ConfigureAwait(true);
        }
    }

    /// <summary>A stale undispatched cleanup never faults or overwrites the successor's checkout lease.</summary>
    /// <returns>The database-fence assertion task.</returns>
    [Fact]
    public async Task StaleUndispatchedReleaseCannotOverwriteSuccessorCheckoutLease()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        var tenantId = keycloak.CustomerA.TenantId.ToString("D");

        // A stale attempt owns the order's checkout lease before its claim ends.
        var staleToken = Guid.NewGuid();
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(true))
        {
            scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.ForTenant(tenantId));
            var orders = scope.ServiceProvider.GetRequiredService<IGenericWriteRepository<Order, Guid>>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var order = await orders.LoadForUpdateAsync(checkout.OrderId, cancellationToken).ConfigureAwait(true);
            _ = order.ShouldNotBeNull();
            var now = DateTimeOffset.UtcNow;
            order.TryBeginCheckoutLease(staleToken, now.AddMinutes(5), now).ShouldBeTrue();
            _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(true);
        }

        // The attempt's job lease has expired, so the known no-dispatch outcome
        // arrives through the real handler instead of the live worker.
        var jobId = Guid.Parse((await Db.TextAsync(
            connectionString,
            """SELECT "Id"::text FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true))!);
        (await ExecuteAsync(
            stack,
            """WITH expired AS (UPDATE orders."ReconciliationJobs" SET "LeaseToken" = $2, "LeaseUntil" = now() - interval '1 minute' WHERE "Id" = $1 RETURNING 1) SELECT count(*) FROM expired""",
            cancellationToken,
            jobId,
            staleToken).ConfigureAwait(true)).ShouldBe(1);

        // Hold the order row while the handler loads the stale token; its own
        // fenced UPDATE then races the successor's commit instead of observing
        // the released version.
        var successorToken = Guid.NewGuid();
        var locker = new NpgsqlConnection(connectionString);
        await using var lockerLifetime = locker.ConfigureAwait(true);
        await locker.OpenAsync(cancellationToken).ConfigureAwait(true);
        var lockerTransaction = await locker.BeginTransactionAsync(cancellationToken).ConfigureAwait(true);
        await using var lockerTransactionLifetime = lockerTransaction.ConfigureAwait(true);
        var lockerCommand = new NpgsqlCommand(
            """SELECT 1 FROM orders."Orders" WHERE "Id" = $1 FOR UPDATE""",
            locker,
            lockerTransaction);
        await using var lockerCommandLifetime = lockerCommand.ConfigureAwait(true);
        _ = lockerCommand.Parameters.AddWithValue(checkout.OrderId);
        _ = await lockerCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(true);

        var recorded = ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new RecordReconciliationFailureCommand(
                tenantId,
                checkout.OrderId,
                jobId,
                staleToken,
                BillingFailureCodes.CreateNotDispatched,
                DateTimeOffset.UtcNow.AddMinutes(1),
                Abandon: false)
            {
                Undispatched = true,
            },
            cancellationToken);

        await OrdersFlow.WaitForBlockedOrdersUpdateAsync(stack, cancellationToken).ConfigureAwait(true);

        // The successor takes the lease; the handler's already-dispatched
        // UPDATE still carries the old token and must affect no rows.
        lockerCommand.CommandText =
            """UPDATE orders."Orders" SET "CheckoutLeaseToken" = $2, "CheckoutLeaseUntil" = now() + interval '5 minutes' WHERE "Id" = $1""";
        lockerCommand.Parameters.Clear();
        _ = lockerCommand.Parameters.AddWithValue(checkout.OrderId);
        _ = lockerCommand.Parameters.AddWithValue(successorToken);
        (await lockerCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(true)).ShouldBe(1);
        await lockerTransaction.CommitAsync(cancellationToken).ConfigureAwait(true);

        // A conflict reset makes the host's trailing transactional save a true
        // no-op; without it the replayed stale UPDATE faults the command.
        var drained = await recorded.ConfigureAwait(true);
        drained.IsError.ShouldBeFalse();
        drained.Value.ShouldBeFalse();
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutLeaseToken"::text FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(successorToken.ToString("D"));
    }

    /// <summary>A known no-dispatch outcome persists through graceful shutdown and creates again after restart.</summary>
    /// <returns>The shutdown-cleanup assertion task.</returns>
    [Fact]
    public async Task GracefulShutdownPersistsUndispatchedCheckoutRelease()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        try
        {
            // A long claim lease makes the interruption unambiguous: host
            // shutdown, not lease expiry, cancels the create verification.
            await OrdersFlow.RestartOrdersWithProviderWorkAsync(
                stack,
                leaseSeconds: 60,
                ambiguityHours: 24,
                cancellationToken).ConfigureAwait(true);
            await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await OrdersFlow.ResetToInnerWindowCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // The price-verification account read passes; the create-
            // verification read blocks until host shutdown cancels it.
            stack.Stripe.PauseAccountReadAfter(skipCount: 1);
            _ = await OrdersFlow.RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // Shut down only after the create verification is confirmed blocked
            // inside its account read, so shutdown cancels preflight instead of
            // racing an attempt that never started.
            await stack.Stripe.WaitForAccountPauseEnteredAsync(cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLeaseToken" IS NOT NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The create attempt did not record its checkout lease before shutdown.",
                cancellationToken).ConfigureAwait(true);

            await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLeaseToken" IS NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The known no-dispatch outcome was not persisted through shutdown.",
                cancellationToken).ConfigureAwait(true);
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);

            // The released lease is not ambiguous evidence: a later claim may
            // create again and adopts the original session by idempotency key.
            await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
            _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await BoundedWait.UntilAsync(
                _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 2),
                TimeSpan.FromSeconds(90),
                "The released checkout did not create on the claim after restart.",
                cancellationToken).ConfigureAwait(true);
            _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await OrdersFlow.RestartOrdersWithStandardWorkAsync(stack).ConfigureAwait(true);
        }
    }

    /// <summary>A create whose response outlives its lease can only be resolved by lookup.</summary>
    /// <returns>The uncertain-dispatch assertion task.</returns>
    [Fact]
    public async Task UncertainDispatchLeaseExpiryForcesLookupOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        try
        {
            await OrdersFlow.RestartOrdersWithProviderWorkAsync(
                stack,
                leaseSeconds: 5,
                ambiguityHours: 24,
                cancellationToken).ConfigureAwait(true);
            await OrdersFlow.ResetToInnerWindowCreateAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            // The provider creates the session and then blocks its response
            // until the claim lease cancels the in-flight POST. The send may
            // have escaped, so the next claim may only look it up.
            stack.Stripe.PauseNextSessionCreateResponse();
            _ = await OrdersFlow.RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            await stack.Stripe.WaitForSessionCreatePauseCanceledAsync(cancellationToken).ConfigureAwait(true);

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(90),
                "The uncertain create did not force lookup-only recovery.",
                cancellationToken).ConfigureAwait(true);
            _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 2""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(30),
                "The lookup-only recovery did not complete the checkout job.",
                cancellationToken).ConfigureAwait(true);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(2);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await OrdersFlow.RestartOrdersWithStandardWorkAsync(stack).ConfigureAwait(true);
        }
    }

    /// <summary>An evidence-free predecessor attempt upgrades to lookup-only and an expired cutoff without another create.</summary>
    /// <returns>The migration-backfill assertion task.</returns>
    [Fact]
    public async Task PredecessorSchemaBackfillPreservesLookupOnlyRecovery()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await OrdersFlow.MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model an evidence-free two-hour-old predecessor attempt: the new
            // columns never existed, the binding and lease are gone, and no
            // cursor, candidate or ambiguity error proves what the create did.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = NULL,",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '2 hours'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutCreateDeadline";""",
                cancellationToken).ConfigureAwait(true);
            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutLookupOnlyAt";""",
                cancellationToken).ConfigureAwait(true);
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state can be asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
        }

        // Fail closed: every unbound predecessor attempt is lookup-only and its
        // unknown cutoff is the earliest supported bound, never the old 24h
        // maximum that would reopen the closed window.
        (await ExecuteAsync(
            stack,
            string.Join(
                '\n',
                "SELECT count(*) FROM orders.\"Orders\"",
                "WHERE \"Id\" = $1",
                "  AND \"CheckoutLookupOnlyAt\" IS NOT NULL",
                "  AND \"CheckoutCreateDeadline\" IS NOT NULL",
                "  AND \"CheckoutCreateDeadline\" = \"LastCheckoutAttemptAt\" + interval '1 hour'",
                "  AND \"CheckoutCreateDeadline\" < now()"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        // The deferred job resolves the attempt by lookup and rebinds the
        // original provider session without a second POST.
        _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
    }

    /// <summary>An ambiguous already-applied closure row keeps its marker through the later repair migration.</summary>
    /// <returns>The forward-correction assertion task.</returns>
    [Fact]
    public async Task EarlierRevisionMigrationIsCorrectedForward()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await OrdersFlow.MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model a database that already ran the broad closure: the ambiguous
            // unbound attempt carries its lookup-only marker and an open original
            // cutoff. The later repair migration has not run yet.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutLookupOnlyAt\" = date_trunc('second', now()),",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = NULL,",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '2 hours',",
                    "        \"CheckoutCreateDeadline\" = date_trunc('second', now()) + interval '20 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // Only the later repair migration is pending; the broad closure
            // stays recorded exactly as an already-applied database has it.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state is asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
        }

        // The repair migration ran before any claim, but the ambiguous row is
        // not provable: it keeps its marker while both migration IDs stay
        // recorded and no POST may have been dispatched.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        // The deferred claim resolves the attempt by lookup and rebinds the
        // original provider session without a second POST.
        _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
    }

    /// <summary>An already-applied broad closure is repaired forward so the provable no-dispatch attempt can create.</summary>
    /// <returns>The already-applied repair create assertion task.</returns>
    [Fact]
    public async Task AlreadyAppliedMigrationRestoresProvableNoDispatchCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await OrdersFlow.MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model a database that already ran the broad closure: the provable
            // no-dispatch attempt is unbound and marked lookup-only even though
            // its lease is released, no provider veto exists and the original
            // cutoff is still open. The later repair migration has not run yet.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutLookupOnlyAt\" = date_trunc('second', now()),",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = 'create_not_dispatched',",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '1 hour',",
                    "        \"CheckoutCreateDeadline\" = date_trunc('second', now()) + interval '20 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // Keep the old closure recorded and remove only the later repair so
            // the restart applies exactly the pending forward migration.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state is asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // The database still looks exactly like one that recorded the broad
            // closure: the old marker and old ID are present and the repair ID
            // is absent.
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(0);

            // A real provider with no session for the order: a later create is
            // a genuinely new POST instead of an idempotent replay.
            stack.Stripe.ForgetProviderSession(checkout.OrderId);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);
        }

        // The repair migration ran before any claim: the marker is cleared, the
        // old closure ID stays recorded, and the original open cutoff remains.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL AND "CheckoutCreateDeadline" > now()""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);

        // The deferred claim takes the real create path because the provider
        // has no session for the order; lookup cannot adopt anything.
        _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 1),
            TimeSpan.FromSeconds(90),
            "The provable no-dispatch upgrade did not create a provider session.",
            cancellationToken).ConfigureAwait(true);
        var createdSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.State(checkout.OrderId).SessionId.ShouldBe(createdSession);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A fixed recovery window alone keeps the already-applied lookup-only marker and is resolved by lookup.</summary>
    /// <returns>The recovery-window lookup assertion task.</returns>
    [Fact]
    public async Task RecoveryWindowOnlyStateStaysLookupOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await OrdersFlow.MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model an already-applied closure whose only durable lookup evidence
            // is one half of the fixed recovery window. The recorded attempt
            // reported a pre-dispatch failure and its cutoff is still open, so
            // only the window makes the attempt ambiguous and the repair must
            // keep the marker.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutLookupOnlyAt\" = date_trunc('second', now()),",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = 'create_not_dispatched',",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '2 hours',",
                    "        \"CheckoutCreateDeadline\" = date_trunc('second', now()) + interval '20 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // Only the later repair migration is pending; the old closure stays
            // recorded exactly as an already-applied database has it.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1 RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);

            // Keep the job outside the worker's claim window so the migrated
            // state can be asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // The database still looks exactly like one that recorded the broad
            // closure plus a recovery window: the marker and the old closure ID
            // are present and only the repair ID is absent.
            (await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(0);
        }

        // The repair migration ran before any claim, but the window alone makes
        // the attempt ambiguous: the marker and the old closure ID stay recorded.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(1);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209020000_CloseLegacyCheckoutCreateWindows").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);

        // The deferred claim resolves the attempt by lookup and rebinds the
        // original provider session without a second POST.
        _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>A database that began before the deadline migration re-runs the full closure and restores the provable create.</summary>
    /// <returns>The predecessor-sequence create assertion task.</returns>
    [Fact]
    public async Task FullPredecessorSequenceRestoresProvableNoDispatchCreate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
        var connectionString = stack.Postgres.Orders.ConnectionString;
        _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitForInitialVerificationToResettleAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
        await SeedPredecessorAsync().ConfigureAwait(true);
        await OrdersFlow.MigrateAndStartOrdersAsync(stack, cancellationToken).ConfigureAwait(true);

        async Task SeedPredecessorAsync()
        {
            // Model a database created before the deadline/lookup-only
            // migration: the two columns never existed, the single attempt
            // recorded a released pre-dispatch failure with no provider veto,
            // no recovery window and no scan evidence, and the cutoff derived
            // from its attempt instant is still open.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH reset AS (",
                    "    UPDATE orders.\"Orders\"",
                    "    SET \"CheckoutProviderSessionId\" = NULL,",
                    "        \"CheckoutUrl\" = NULL,",
                    "        \"CheckoutExpiresAt\" = NULL,",
                    "        \"CheckoutSessionBoundAt\" = NULL,",
                    "        \"CheckoutLeaseToken\" = NULL,",
                    "        \"CheckoutLeaseUntil\" = NULL,",
                    "        \"CheckoutCreateForbiddenAt\" = NULL,",
                    "        \"CheckoutCreateAttempts\" = 1,",
                    "        \"CheckoutRecoveryWindowStart\" = NULL,",
                    "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                    "        \"CheckoutRecoveryCursor\" = NULL,",
                    "        \"CheckoutRecoverySessionId\" = NULL,",
                    "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                    "        \"CheckoutLastErrorCategory\" = 'create_not_dispatched',",
                    "        \"CheckoutRequestedAt\" = date_trunc('second', now()) - interval '3 hours',",
                    "        \"LastCheckoutAttemptAt\" = date_trunc('second', now()) - interval '10 minutes'",
                    "    WHERE \"Id\" = $1",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM reset"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutCreateDeadline";""",
                cancellationToken).ConfigureAwait(true);
            _ = await Db.ExecuteAsync(
                connectionString,
                """ALTER TABLE orders."Orders" DROP COLUMN IF EXISTS "CheckoutLookupOnlyAt";""",
                cancellationToken).ConfigureAwait(true);

            // Remove only the three later IDs; the forbidden-create predecessor
            // and every earlier migration stay recorded so the restart re-runs
            // the whole closure sequence over the predecessor schema.
            (await ExecuteAsync(
                stack,
                """WITH removed AS (DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" IN ($1, $2, $3) RETURNING 1) SELECT count(*) FROM removed""",
                cancellationToken,
                "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly",
                "20261209020000_CloseLegacyCheckoutCreateWindows",
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(3);

            // Keep the job outside the worker's claim window so the migrated
            // state can be asserted before any recovery attempt starts.
            _ = await ExecuteAsync(
                stack,
                string.Join(
                    '\n',
                    "WITH requeued AS (",
                    "    UPDATE orders.\"ReconciliationJobs\"",
                    "    SET \"Status\" = 1,",
                    "        \"DueAt\" = now() + interval '1 hour',",
                    "        \"LeaseToken\" = NULL,",
                    "        \"LeaseUntil\" = NULL,",
                    "        \"CompletedAt\" = NULL",
                    "    WHERE \"OrderId\" = $1 AND \"Kind\" = 1 AND \"IsDeleted\" = FALSE",
                    "    RETURNING 1",
                    ")",
                    "SELECT count(*) FROM requeued"),
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);

            // A real provider with no session for the order: a later create is
            // a genuinely new POST instead of an idempotent replay.
            stack.Stripe.ForgetProviderSession(checkout.OrderId);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);

            // The predecessor schema carries none of the later IDs while the
            // forbidden-create migration remains recorded.
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" IN ($1, $2, $3)""",
                cancellationToken,
                "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly",
                "20261209020000_CloseLegacyCheckoutCreateWindows",
                "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(0);
            (await ExecuteAsync(
                stack,
                """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
                cancellationToken,
                "20261209000000_AddCheckoutCreateForbidden").ConfigureAwait(true)).ShouldBe(1);
        }

        // All three later migrations ran in order: the closure is recorded
        // forward, the earlier IDs survive, the repair cleared the marker and
        // the cutoff backfilled from the attempt instant is still open.
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" IN ($1, $2, $3)""",
            cancellationToken,
            "20261209010000_AddCheckoutCreateDeadlineAndLookupOnly",
            "20261209020000_CloseLegacyCheckoutCreateWindows",
            "20261209030000_RestoreProvableNoDispatchCheckout").ConfigureAwait(true)).ShouldBe(3);
        (await ExecuteAsync(
            stack,
            """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = $1""",
            cancellationToken,
            "20261209000000_AddCheckoutCreateForbidden").ConfigureAwait(true)).ShouldBe(1);
        (await Db.ScalarAsync(
            connectionString,
            string.Join(
                '\n',
                "SELECT count(*) FROM orders.\"Orders\"",
                "WHERE \"Id\" = $1",
                "  AND \"CheckoutLookupOnlyAt\" IS NULL",
                "  AND \"CheckoutCreateDeadline\" IS NOT NULL",
                "  AND \"CheckoutCreateDeadline\" = \"LastCheckoutAttemptAt\" + interval '1 hour'",
                "  AND \"CheckoutCreateDeadline\" > now()"),
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(0);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(0);

        // The deferred claim takes the real create path because the provider
        // has no session for the order; lookup cannot adopt anything.
        _ = await OrdersFlow.NudgeCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.SessionCreateAttemptCount(checkout.OrderId) == 1),
            TimeSpan.FromSeconds(90),
            "The predecessor-sequence upgrade did not create a provider session.",
            cancellationToken).ConfigureAwait(true);
        var createdSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
        stack.Stripe.State(checkout.OrderId).SessionId.ShouldBe(createdSession);
        (await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            checkout.OrderId).ConfigureAwait(true)).ShouldBe(createdSession);
    }

    /// <summary>A cutoff fixed under a short setting stays closed after a longer restart.</summary>
    /// <returns>The persisted short-cutoff assertion task.</returns>
    [Fact]
    public async Task ShortConfiguredCutoffSurvivesLongerRestart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var connectionString = stack.Postgres.Orders.ConnectionString;
        try
        {
            await OrdersFlow.RestartOrdersWithProviderWorkAsync(
                stack,
                leaseSeconds: 60,
                ambiguityHours: 1,
                cancellationToken).ConfigureAwait(true);
            var checkout = await CreateOrderAsync(customer, token, cancellationToken).ConfigureAwait(true);
            var boundSession = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

            var attemptAt = await Db.TimestampAsync(
                connectionString,
                """SELECT "LastCheckoutAttemptAt" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            var createDeadline = await Db.TimestampAsync(
                connectionString,
                """SELECT "CheckoutCreateDeadline" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true);
            _ = attemptAt.ShouldNotBeNull();
            _ = createDeadline.ShouldNotBeNull();
            var cutoff = createDeadline.Value - attemptAt.Value;
            cutoff.ShouldBeGreaterThan(TimeSpan.FromMinutes(55));
            cutoff.ShouldBeLessThan(TimeSpan.FromMinutes(65));
            cutoff.ShouldBeLessThan(TimeSpan.FromHours(2));

            await stack.StopOrdersAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                // Shift the persisted one-hour cutoff two hours back so it is
                // already expired; the restart's 24h setting must not reopen it.
                _ = await ExecuteAsync(
                    stack,
                    string.Join(
                        '\n',
                        "WITH shifted AS (",
                        "    UPDATE orders.\"Orders\"",
                        "    SET \"CheckoutProviderSessionId\" = NULL,",
                        "        \"CheckoutUrl\" = NULL,",
                        "        \"CheckoutExpiresAt\" = NULL,",
                        "        \"CheckoutSessionBoundAt\" = NULL,",
                        "        \"CheckoutLeaseToken\" = NULL,",
                        "        \"CheckoutLeaseUntil\" = NULL,",
                        "        \"CheckoutCreateForbiddenAt\" = NULL,",
                        "        \"CheckoutCreateAttempts\" = 1,",
                        "        \"CheckoutRecoveryWindowStart\" = NULL,",
                        "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                        "        \"CheckoutRecoveryCursor\" = NULL,",
                        "        \"CheckoutRecoverySessionId\" = NULL,",
                        "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                        "        \"CheckoutLookupOnlyAt\" = NULL,",
                        "        \"CheckoutRequestedAt\" = \"CheckoutRequestedAt\" - interval '2 hours',",
                        "        \"LastCheckoutAttemptAt\" = \"LastCheckoutAttemptAt\" - interval '2 hours',",
                        "        \"CheckoutCreateDeadline\" = \"CheckoutCreateDeadline\" - interval '2 hours'",
                        "    WHERE \"Id\" = $1",
                        "    RETURNING 1",
                        ")",
                        "SELECT count(*) FROM shifted"),
                    cancellationToken,
                    checkout.OrderId).ConfigureAwait(true);
                _ = await OrdersFlow.RequeueCheckoutJobAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
                await OrdersFlow.RestartOrdersWithProviderWorkAsync(
                    stack,
                    leaseSeconds: 60,
                    ambiguityHours: 24,
                    cancellationToken).ConfigureAwait(true);
            }
            catch
            {
                if (!stack.Orders.IsRunning)
                {
                    await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(true);
                }

                throw;
            }

            await BoundedWait.UntilAsync(
                async probe => await Db.ScalarAsync(
                    connectionString,
                    """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutLookupOnlyAt" IS NOT NULL""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) == 1,
                TimeSpan.FromSeconds(90),
                "The persisted short cutoff did not survive the longer restart.",
                cancellationToken).ConfigureAwait(true);
            _ = await OrdersFlow.AwaitBoundProviderSessionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
            stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
            stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
            (await Db.TextAsync(
                connectionString,
                """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                cancellationToken,
                checkout.OrderId).ConfigureAwait(true)).ShouldBe(boundSession);
        }
        finally
        {
            stack.Stripe.ResetPauses();
            await OrdersFlow.RestartOrdersWithStandardWorkAsync(stack).ConfigureAwait(true);
        }
    }

    /// <summary>A paid future renewal cannot mask loss of the dispute that funded the current period.</summary>
    /// <returns>The refund evidence assertion task.</returns>
    [Fact]
    public async Task SettledFutureRenewalCannotMaskLostFundingReversal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken, databases.Template).ConfigureAwait(true);
        var customerToken = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        var staffToken = await stack.AdminTokenAsync(keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        using var admin = stack.Http();
        var checkout = await OrdersFlow.ActivateAsync(
            stack,
            customer,
            admin,
            keycloak.CustomerA,
            customerToken,
            staffToken,
            "shared",
            [],
            cancellationToken).ConfigureAwait(true);
        var generation = await OrdersFlow.DesiredRevisionAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        generation.ShouldBeGreaterThan(0u);
        var active = await OrdersFlow.CustomerOrderAsync(customer, customerToken, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = active["license"].ShouldNotBeNull();

        var futureStart = DateTimeOffset.UtcNow.AddDays(2);
        var futureEnd = DateTimeOffset.UtcNow.AddMonths(1);
        stack.Stripe.OpenLatestRenewal(checkout.OrderId, futureStart, futureEnd, futureStart, futureEnd);
        stack.Stripe.MarkLatestRenewalPaid(checkout.OrderId);
        stack.Stripe.SetDisputeStatus(checkout.OrderId, "lost");
        var lostEvent = "evt_future_renewal_lost_" + checkout.OrderId.ToString("N");
        await OrdersFlow.WebhookAsync(
            stack,
            lostEvent,
            "charge.dispute.closed",
            checkout.OrderId,
            "dispute",
            cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, lostEvent, cancellationToken).ConfigureAwait(true);

        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT "PaymentStatus" FROM orders."Orders" WHERE "Id" = $1""",
                probe,
                checkout.OrderId).ConfigureAwait(true) == 1
                && await Db.TimestampAsync(
                    connectionString,
                    """SELECT "PaidThrough" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    checkout.OrderId).ConfigureAwait(true) is null,
            TimeSpan.FromSeconds(90),
            "The future renewal masked the stored funding reversal.",
            cancellationToken).ConfigureAwait(true);
    }

#pragma warning restore MA0051

    private static async Task SendSignedWebhookAsync(OrdersHarness stack, string payload, CancellationToken cancellationToken)
    {
        using var webhook = stack.Http();
        var response = await webhook.PostRawAsync(
            OrdersFlow.WebhookPath,
            payload,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Stripe-Signature"] = stack.Stripe.SignatureHeader(payload, DateTimeOffset.UtcNow),
            },
            cancellationToken).ConfigureAwait(true);
        response.Status.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.NoContent);
    }

    private static async Task<Checkout> CreateOrderAsync(
        CommerceHttp customer,
        string token,
        CancellationToken cancellationToken)
    {
        var basket = await OrdersFlow.PutBasketAsync(
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var key = Guid.NewGuid().ToString("D");
        var created = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = basket.Revision },
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(true);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        var json = created.Json();
        var order = json["order"]!.AsObject();
        return new Checkout(
            Guid.Parse(order["orderId"]!.GetValue<string>()),
            Guid.Parse(order["subscriptionId"]!.GetValue<string>()),
            order,
            json["checkoutUrl"]?.GetValue<string>(),
            basket.TotalMinor,
            key,
            basket.Revision);
    }

    private static Task<long> ExecuteAsync(
        OrdersHarness stack,
        string sql,
        CancellationToken cancellationToken,
        params object?[] parameters) =>
        Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, sql, cancellationToken, parameters);

    private static async Task<Guid> CreateConcurrentIntentAsync(
        CommerceHttp customer,
        string token,
        JsonObject body,
        Dictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => customer.PostAsync(
            "/v1/commerce/orders",
            token,
            body,
            cancellationToken,
            headers))).ConfigureAwait(true);
        foreach (var response in responses)
        {
            response.Status.ShouldBe(HttpStatusCode.Created, response.Body);
        }

        var orderIds = responses.Select(response => Guid.Parse(response.Json()["order"]!["orderId"]!.GetValue<string>())).Distinct().ToArray();
        orderIds.Length.ShouldBe(1);
        return orderIds.Single();
    }

    private static async Task AssertIdempotencyConflictsAsync(
        CommerceHttp customer,
        string token,
        JsonObject body,
        Dictionary<string, string> headers,
        uint changedRevision,
        CancellationToken cancellationToken)
    {
        var changed = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = changedRevision },
            cancellationToken,
            headers).ConfigureAwait(true);
        changed.Status.ShouldBe(HttpStatusCode.Conflict);
        changed.Code().ShouldBe("idempotency_conflict");

        var stale = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            body,
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") }).ConfigureAwait(true);
        stale.Status.ShouldBe(HttpStatusCode.Conflict);
        stale.Code().ShouldBe("stale_revision");
    }

    private static async Task AssertEmptyBasketRejectsOrderAsync(CommerceHttp customer, string token, CancellationToken cancellationToken)
    {
        var current = await customer.GetAsync("/v1/commerce/basket", token, cancellationToken).ConfigureAwait(true);
        current.Status.ShouldBe(HttpStatusCode.OK);
        var revision = current.Json()["revision"]!.GetValue<uint>();
        var cleared = await customer.PutAsync(
            "/v1/commerce/basket",
            token,
            new JsonObject { ["selection"] = null, ["expectedRevision"] = revision },
            cancellationToken).ConfigureAwait(true);
        cleared.Status.ShouldBe(HttpStatusCode.OK);
        cleared.Json()["selection"].ShouldBeNull();
        var emptyRevision = cleared.Json()["revision"]!.GetValue<uint>();
        var empty = await customer.PostAsync(
            "/v1/commerce/orders",
            token,
            new JsonObject { ["basketRevision"] = emptyRevision },
            cancellationToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") }).ConfigureAwait(true);
        empty.Status.ShouldBe(HttpStatusCode.Conflict);
        empty.Code().ShouldBe("invalid_transition");
    }

    private static async Task AssertNoLicenseAsync(
        OrdersHarness stack,
        CommerceHttp customer,
        CommerceHttp admin,
        StaffAccount staffAccount,
        string customerToken,
        string staffToken,
        Guid tenantId,
        Guid orderId,
        string expectedStatus,
        CancellationToken cancellationToken)
    {
        _ = staffAccount;
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(true);
        var projection = await OrdersFlow.CustomerOrderAsync(customer, customerToken, orderId, cancellationToken).ConfigureAwait(true);
        string.Equals((string?)projection["status"], expectedStatus, StringComparison.Ordinal).ShouldBeTrue(projection.ToJsonString());
        projection["license"].ShouldBeNull();
        var adminOrder = await OrdersFlow.AdminOrderAsync(admin, staffToken, tenantId, orderId, cancellationToken).ConfigureAwait(true);
        adminOrder["license"].ShouldBeNull();
        stack.Licenses.Calls(orderId).ShouldBeEmpty();
        var generation = await OrdersFlow.DesiredRevisionAsync(stack, orderId, cancellationToken).ConfigureAwait(true);
        var workload = await stack.LicensingWorkloadTokenAsync(cancellationToken).ConfigureAwait(true);
        (await OrdersFlow.CheckEntitlementAsync(stack, workload, tenantId, orderId, Guid.Parse(projection["subscriptionId"]!.GetValue<string>()), Math.Max(generation, 1u), cancellationToken).ConfigureAwait(true)).ShouldBeFalse();
    }
}
