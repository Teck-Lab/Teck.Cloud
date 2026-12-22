using System.Net;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

#pragma warning disable CA1707 // The suffix identifies the owning service in the extraction inventory.

namespace Orders.IntegrationTests;

/// <summary>Durable checkout, replay, reordering and generation fences over real infrastructure.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
[Collection(OrdersSuite.Name)]
public sealed class DurableCheckoutTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>One intent survives concurrency, restart and basket replacement.</summary>
    /// <returns>The durability assertion task.</returns>
    [Fact]
    public async Task ConcurrentRestartAndBasketReplacementKeepOneIntent_Orders()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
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
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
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
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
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
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);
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
