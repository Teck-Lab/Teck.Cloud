using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Billing;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Stripe Billing request and settlement conformance over the real adapter and signed fixture.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <param name="shared">The shared Orders app fixture.</param>
[Collection(OrdersSuite.Name)]
public sealed class StripeBillingConformanceTests(CommerceKeycloakFixture keycloak, OrdersHarnessFixture shared) : IClassFixture<OrdersHarnessFixture>
{
    /// <summary>The provider rejects options Stripe forbids in subscription mode.</summary>
    /// <returns>The fixture conformance assertion task.</returns>
    [Fact]
    public async Task ProviderRejectsUnsupportedSubscriptionCheckoutOptions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stripe = new StripeProviderFixture();
        await stripe.InitializeAsync().ConfigureAwait(true);
        using var client = new HttpClient { BaseAddress = stripe.BaseUrl, Timeout = TimeSpan.FromSeconds(20) };
        await AssertRejectedAsync(client, "payment_intent_data[metadata][orderId]", "payment_intent_data", cancellationToken).ConfigureAwait(true);
        await AssertRejectedAsync(client, "invoice_creation[enabled]", "invoice_creation", cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Subscription Checkout carries only options Stripe accepts in subscription mode.</summary>
    /// <returns>The checkout request assertion task.</returns>
    [Fact]
    public async Task SubscriptionCheckoutSendsOnlySubscriptionSupportedOptions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = shared.Harness;
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);

        var form = stack.Stripe.LastSessionCreateForm(checkout.OrderId);
        form.ShouldNotBeEmpty();
        form.Keys.ShouldNotContain(key => key.StartsWith("payment_intent_data", StringComparison.Ordinal));
        form.Keys.ShouldNotContain(key => key.StartsWith("invoice_creation", StringComparison.Ordinal));
        form["mode"].ShouldBe("subscription");
        form.ContainsKey("metadata[orderId]").ShouldBeTrue();
        form.ContainsKey("subscription_data[metadata][orderId]").ShouldBeTrue();
        form.ContainsKey("subscription_data[metadata][tenantId]").ShouldBeTrue();
        form.ContainsKey("subscription_data[metadata][subscriptionId]").ShouldBeTrue();
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A paid invoice funded by a PaymentIntent reconciles through its latest charge.</summary>
    /// <returns>The PaymentIntent settlement assertion task.</returns>
    [Fact]
    public async Task PaymentIntentBackedInvoiceReconcilesToPaid()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = shared.Harness;
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        stack.Stripe.UsePaymentIntentBackedPayment(checkout.OrderId);
        var paidThrough = FuturePaidThrough();
        stack.Stripe.MarkPaid(checkout.OrderId, paidThrough);
        await SettleCheckoutAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true);

        (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(2);
        (await PaidThroughAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(paidThrough);
        (await ProviderChargeIdAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true))
            .ShouldBe("ch_" + checkout.OrderId.ToString("N"));
        (await ProviderPaymentIntentIdAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true))
            .ShouldBe("pi_" + checkout.OrderId.ToString("N"));
        stack.Stripe.PaymentIntentReadCount(checkout.OrderId).ShouldBeGreaterThan(0);
    }

    /// <summary>A retry after the first attempt's retention must use lookup-only recovery, not a new POST.</summary>
    /// <returns>The bounded first-attempt assertion task.</returns>
    [Fact]
    public async Task FirstAttemptBeyondRetentionDoesNotPostAgain()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = shared.Harness;
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.CustomerA.TenantId.ToString("D");
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(tenant, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var now = DateTimeOffset.UtcNow;
        var billingOrder = new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            CheckoutSessionId: null,
            ProviderSubscriptionId: null,
            RequestedAt: now.AddHours(-25),
            ProviderInvoiceId: facts.ProviderInvoiceId,
            PaidThrough: facts.PaidThrough)
        {
            AttemptedAt = now.AddHours(-25),
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();

        var recovered = await billing.CreateAsync(billingOrder, cancellationToken).ConfigureAwait(true);

        recovered.ProviderSessionId.ShouldBe(stack.Stripe.State(checkout.OrderId).SessionId);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(1);
    }

    /// <summary>A transient 409 conflict is retried once through the same idempotency key inside the deadline.</summary>
    /// <returns>The conflict retry assertion task.</returns>
    [Fact]
    public async Task ProviderConflictRetriesOnceInsideTheDurableDeadline()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = shared.Harness;
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var billingOrder = await LoadBillingOrderAsync(
            stack,
            keycloak.CustomerA.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(true);
        var now = DateTimeOffset.UtcNow;
        var candidate = billingOrder with
        {
            CheckoutSessionId = null,
            ProviderSubscriptionId = null,
            AttemptedAt = now,
        };
        var scope = stack.Orders.Application.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(true);
        var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
        stack.Stripe.FailNextSessionCreate(checkout.OrderId, statusCode: 409);

        var created = await billing.CreateAsync(candidate, cancellationToken).ConfigureAwait(true);

        created.Status.ShouldBe(BillingCheckoutStatus.Created);
        created.ProviderSessionId.ShouldBe(stack.Stripe.State(checkout.OrderId).SessionId);
        stack.Stripe.SessionCreateAttemptCount(checkout.OrderId).ShouldBe(3);
        stack.Stripe.CreateCount(checkout.OrderId).ShouldBe(1);

        // The retry must replay the exact same create; a fresh or empty key
        // would let the provider create a second session.
        var idempotencyKeys = stack.Stripe.SessionCreateIdempotencyKeys(checkout.OrderId);
        idempotencyKeys.Count.ShouldBe(3);
        idempotencyKeys.ShouldAllBe(key => !string.IsNullOrEmpty(key));
        idempotencyKeys.Distinct(StringComparer.Ordinal).Count().ShouldBe(1);
    }

    /// <summary>Provider evidence from a different effective account is unusable.</summary>
    /// <returns>The effective-account assertion task.</returns>
    [Fact]
    public async Task EffectiveAccountMismatchFailsClosed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var stack = shared.Harness;
        var token = await stack.CustomerTokenAsync(keycloak.CustomerA, cancellationToken).ConfigureAwait(true);
        using var customer = stack.Http();
        var checkout = await OrdersFlow.CreatePayableOrderAsync(
            stack,
            customer,
            token,
            CommerceTestConfiguration.SharedOfferId,
            [],
            cancellationToken).ConfigureAwait(true);
        var tenant = keycloak.CustomerA.TenantId.ToString("D");
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource).LoadAsync(tenant, checkout.OrderId, cancellationToken).ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        var billingOrder = new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            facts.SessionId,
            facts.ProviderSubscriptionId,
            facts.CheckoutRequestedAt,
            facts.ProviderInvoiceId,
            facts.PaidThrough)
        {
            AttemptedAt = facts.LastCheckoutAttemptAt,
        };
        using var provider = WireMockServer.Start();
        var accountRequest = Request.Create().WithPath("/v1/account").UsingGet();
        provider.Given(accountRequest).RespondWith(Response.Create().WithStatusCode(200)
            .WithHeader("Content-Type", "application/json")
            .WithBody("""{"id":"acct_other_fixture","object":"account"}"""));
        await stack.Orders.RestartAsync(
            [.. stack.Arguments(), "--CommerceOrders:Stripe:ApiBaseUrl=" + provider.Url,],
            cancellationToken).ConfigureAwait(true);
        try
        {
            var scope = stack.Orders.Application.Services.CreateAsyncScope();
            await using var scopeLifetime = scope.ConfigureAwait(true);
            var billing = scope.ServiceProvider.GetRequiredService<ICommerceBilling>();
            var reconciliation = await billing.ReconcileAsync(billingOrder, cancellationToken).ConfigureAwait(true);
            reconciliation.Status.ShouldBe(BillingEvidenceStatus.Unavailable);
            reconciliation.FailureCode.ShouldBe(BillingFailureCodes.ProviderAccountMismatch);
            reconciliation.AccountId.ShouldBeNull();
            (await PaymentStatusAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(true)).ShouldBe(1);
            provider.FindLogEntries(accountRequest).ShouldNotBeEmpty();
            provider.FindLogEntries(Request.Create().WithPath("/v1/checkout/sessions/*")).ShouldBeEmpty();
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await stack.Orders.RestartAsync(stack.Arguments(), restore.Token).ConfigureAwait(true);
        }
    }

    /// <summary>A first provider attempt after a long-pending order still uses same-key create recovery.</summary>
    private static DateTimeOffset FuturePaidThrough()
    {
        var future = DateTimeOffset.UtcNow.AddMonths(1);
        return DateTimeOffset.FromUnixTimeSeconds(future.ToUnixTimeSeconds());
    }

    private static async Task AssertRejectedAsync(
        HttpClient client,
        string forbiddenField,
        string parameter,
        CancellationToken cancellationToken)
    {
        var orderId = Guid.NewGuid();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mode"] = "subscription",
            ["client_reference_id"] = orderId.ToString("D"),
            [forbiddenField] = string.Equals(parameter, "invoice_creation", StringComparison.Ordinal)
                ? "true"
                : orderId.ToString("D"),
        };
        using var content = new FormUrlEncodedContent(fields);
        using var response = await client.PostAsync(
            new Uri(client.BaseAddress!, "/v1/checkout/sessions"),
            content,
            cancellationToken).ConfigureAwait(false);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        body.ShouldContain("invalid_request_error");
        body.ShouldContain(parameter);
    }

    private static async Task SettleCheckoutAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var eventId = "evt_conformance_paid_" + orderId.ToString("N");
        await OrdersFlow.WebhookAsync(stack, eventId, "checkout.session.completed", orderId, "checkout.session", cancellationToken)
            .ConfigureAwait(true);
        await OrdersFlow.WaitReceiptCompletedAsync(stack, eventId, cancellationToken).ConfigureAwait(true);
        await OrdersFlow.WaitPaymentAsync(stack, orderId, cancellationToken).ConfigureAwait(true);
    }

    private static Task<long> PaymentStatusAsync(OrdersHarness stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaymentStatus\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

    private static Task<DateTimeOffset?> PaidThroughAsync(OrdersHarness stack, Guid orderId, CancellationToken cancellationToken) =>
        Db.TimestampAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"PaidThrough\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

    private static Task<string?> ProviderChargeIdAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"ProviderChargeId\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

    private static Task<string?> ProviderPaymentIntentIdAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"ProviderPaymentIntentId\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId);

#pragma warning disable MA0004 // NpgsqlDataSource is disposed deterministically by await using.
    private static async Task<BillingOrder> LoadBillingOrderAsync(
        OrdersHarness stack,
        Guid tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(stack.Postgres.Orders.ConnectionString);
        var facts = await new OrderWorkStore(dataSource)
            .LoadAsync(tenantId.ToString("D"), orderId, cancellationToken)
            .ConfigureAwait(true);
        _ = facts.ShouldNotBeNull();
        return new BillingOrder(
            Guid.Parse(facts.TenantId),
            facts.OrderId,
            facts.SubscriptionId,
            facts.OfferId,
            facts.Tier == (int)Teck.Cloud.Commerce.Orders.Domain.Common.Tier.Dedicated ? "dedicated" : "shared",
            PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
            facts.SessionId,
            facts.ProviderSubscriptionId,
            facts.CheckoutRequestedAt,
            facts.ProviderInvoiceId,
            facts.PaidThrough);
    }
#pragma warning restore MA0004
}
